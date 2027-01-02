// AIBody — the AI body's basic skills (look, inv, goto, mine, stop, walktest) and the single
// input executor. Design: work/2026-11/2026-11-03-몸-기본-기술-설계.md (session 코어키퍼-AI-캐릭터).
//
// - One skill runs at a time. A new skill cancels the previous one ("cancelled").
// - The executor (AIBody.Tick) is the only place that decides the AI's ClientInput each tick. With no skill the
//   AI stands still (no movement, no buttons). The old STEP3 walking pattern runs only via "/ai walktest".
// - Skills judge progress/completion/failure from observed server state (position, tiles, enemy health,
//   inventory), not from "the command was accepted".
// - What the AI may "see" is decided in one place: AIVision. First rule: the same rectangle a human player sees
//   on this host's screen (measured from the host's game camera), including tiles behind walls as on screen.
//   Light/darkness is not applied yet (flagged in every look).
using System;
using System.Collections.Generic;
using System.Text;
using Pug.UnityExtensions;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIBody
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    private sealed class State
    {
        public AISkill Current;
        public float2 _lastFace = new float2(0f, -1f);
        public int _slot = 0;
        public int _preset = -1;   // 2026-11-08 B3: the equipment preset the AI input keeps (-1 = read the current one first)
        public bool _primaryWasDown;
        public bool _secondaryWasDown;
        public bool _secHeldPrev;
        public float _lastTestGiveCheck;
        public int runSeq;   // the last run number given (AIRunGate)
        // interact-with-object press (단계 2): the asked id, the id sent, the server tick it is sent on (0 = not yet)
        public readonly PressQueue use = new PressQueue();   // 합치기 전 수정 C2: the rules (asked, sent, dropped) in Core
        public bool interactNoted;                           // 검수 D7: the "CanInteract not read" line was logged
        public readonly TickNudge nudger = new TickNudge();  // 검수 M1: a correction goes out for one server tick
        public int nudgeAsk; public int nudgeLogged;         // this frame's correction id (BodyInput.nudge); the last one logged
        // Active door-step observation state for reporting.
        public float navAt = -1f; public DoorPassState navStep; public int2 navDoor; public bool navOpen;
        public bool canInteract = true;   // 실측결함수정3 N5: the player's state takes an interact press now (read each frame)
        // farmflow C3 (farmrange-design-34.md 2.1): the rotate press (a farm tool's size) — PressQueue's rules, its gate, the
        // tick it went on (Core AIRotateGate); rotNote = what the server held at the last gate read (its log line)
        public readonly AIRotateGate rot = new AIRotateGate();
        public string rotNote = "";
        // live-run fix 3: the closing tail of a skill that ended next to an own door it left open (its real end kept)
        public bool tailOn; public SkillStatus tailStatus; public string tailReason = ""; public SkillEnd tailEnd; public FailureReasonFact tailFailure;
        // Per-member suppression of TrackDoor for non-base own doors during guard-breach entry (held until body leaves door tile).
        public int2? suppressOwnDoorTrackTile;
        public bool suppressOwnDoorActive;
        public int primaryEmitSeq;
        public uint primaryEmitTick;
        public float primaryEmitAt;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Body);
    private static State S => StateOf(AIAgent.Cur);

    internal static AISkill Current { get => S.Current; set => S.Current = value; }
    internal static int PrimaryEmitSeq => S.primaryEmitSeq;
    internal static float PrimaryEmitAt => S.primaryEmitAt;
    // Records a valid server-tick buffer write carrying Interact_HeldDown=true once per distinct server tick. A running
    // inventory skill's use reads the same written input first (its slot and buttons, InventorySkill.NoteUseEmitted).
    internal static void NoteEmittedPrimary(in ClientInput ci, uint serverTick, float now)
    {
        if (serverTick == 0) return;
        if (Current is InventorySkill use) use.NoteUseEmitted(ci.equippedSlotIndex, ci.IsButtonStateSet(CommandInputButtonStateNames.Interact_HeldDown), ci.IsButtonStateSet(CommandInputButtonStateNames.SecondInteract_HeldDown));
        if (!ci.IsButtonStateSet(CommandInputButtonStateNames.Interact_HeldDown)) return;
        var s = S;
        if (s.primaryEmitTick == serverTick) return;
        s.primaryEmitTick = serverTick;
        s.primaryEmitSeq++;
        s.primaryEmitAt = now;
    }
    // Reads the currently running skill without creating per-character body state.
    internal static AISkill PeekCurrent()
    {
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.Body < cur.Slots.Length ? cur.Slots[AISlot.Body] as State : null;
        return s != null ? s.Current : null;
    }
    internal const float WalkSpeed = AIMoveEstimate.WalkSpeed;   // tiles/s on open ground (measured, movetrace 2026-11-04: p50 5.72)
    internal static int HeldSlot => _slot;
    private static float2 _lastFace { get => S._lastFace; set => S._lastFace = value; }
    private static int _slot { get => S._slot; set => S._slot = value; }
    private static bool _primaryWasDown { get => S._primaryWasDown; set => S._primaryWasDown = value; }
    private static bool _secondaryWasDown { get => S._secondaryWasDown; set => S._secondaryWasDown = value; }
    private static float _lastTestGiveCheck { get => S._lastTestGiveCheck; set => S._lastTestGiveCheck = value; }

    // ---- interact-with-object press (코어-안전지대 단계 2, 6-문-여닫기.md): the bit InteractWithObject_Pressed is read
    // by the game once per server tick; a frame of a tick can overwrite another (AddCommandData keeps the last input of
    // a tick), so the bit is set on every frame of one ServerTick and cleared from the next. One press per asked id.
    internal static int UseDone => S.use.done;
    internal static int UseAsked => S.use.asked;
    internal static int NextUseId => S.use.asked + 1;   // the id a new press gets (a skill keeps sending it until UseDone reaches it)
    // 합치기 전 수정 C2: the sentence of a press the body dropped unsent ("" when id was not dropped)
    internal static string UseDroppedWhy(int id) => S.use.DroppedWhy(id);
    internal static string UseDroppedWhyShape(int id) => S.use.DroppedWhyShape(id);
    internal static void DropPress(string why, float now)
    {
        string l = S.use.Drop(why, now);
        if (l != null) AIPlayerSpikeMod.Log(l);
        DropRotate(why, now);   // farmflow C3 (design 2.1): the five places that drop the press drop a rotate not sent yet too
    }
    // Records active door-step observation state for reporting.
    internal static void NoteDoorStep(DoorPassState step, int2 door, bool open)
    {
        var s = S;
        s.navAt = Time.realtimeSinceStartup;
        s.navStep = step;
        s.navDoor = door;
        s.navOpen = open;
    }
    private static void ResetDoorObs(State s)
    {
        s.navStep = null;
        s.navAt = -1f;
        s.navOpen = false;
    }
    // Clears door-step observation only when the caller owns the currently recorded step.
    internal static void ClearDoorObs(DoorPassState expected)
    {
        if (expected == null) return;
        var s = S;
        if (!ReferenceEquals(s.navStep, expected)) return;
        ResetDoorObs(s);
    }
    // Unconditionally clears door-step observation at skill end or body reset.
    internal static void ForceClearDoorObs() => ResetDoorObs(S);

    internal static bool HasOwnDoorTrackSuppression => S.suppressOwnDoorTrackTile.HasValue;

    internal static void SetSuppressOwnDoorTrack(int2 tile)
    {
        var s = S;
        s.suppressOwnDoorTrackTile = tile;
        s.suppressOwnDoorActive = true;
    }

    internal static void ReleaseSuppressOwnDoorTrack()
    {
        S.suppressOwnDoorActive = false;
    }

    // Cancels any unsent interact-with-object press queued for a blocked or failed door step without touching rotate presses.
    internal static void CancelDoorUsePress(string why, float now)
    {
        string l = S.use.Drop(why, now);
        if (l != null) AIPlayerSpikeMod.Log(l);
    }

    internal static bool IsOwnDoorTrackSuppressed(int2 tileOfPos, int2 standTile)
    {
        var s = S;
        if (!s.suppressOwnDoorTrackTile.HasValue) return false;
        var sup = s.suppressOwnDoorTrackTile.Value;
        if (math.all(tileOfPos == sup) || math.all(standTile == sup)) return true;
        if (!s.suppressOwnDoorActive) s.suppressOwnDoorTrackTile = null;
        return false;
    }
    // Ensures a host door opened before an external cancel or tail start registers its close owe once.
    internal static void EnsureHostDoorOwed(World server, Entity player)
    {
        var step = S.navStep;
        if (step != null && server != null && server.IsCreated)
            AIWalkStep.EnsureHostDoorOwedFor(step, server, player);
    }
    private static bool DoorStepNow(State s) => s.navStep != null && Current != null && Current.Status == SkillStatus.Running && Time.realtimeSinceStartup - s.navAt <= 0.5f;
    private static bool WaitsSwing => Current is PickupSkill;
    // 검수 F7: the door step of the running action's walk, as a fact ("" when none ran in the last 0.5 s)
    internal static string DoorStepNote
    {
        get
        {
            var s = S;
            if (!DoorStepNow(s)) return "";
            return AIDoorPass.StepNote(s.navStep, s.navDoor.x, s.navDoor.y, s.navOpen, WaitsSwing);
        }
    }
    // 실측결함수정3 N2: the door the running action's door step is on (its close is part of that action: no separate
    // close option for it)
    // 검수 D1: only while the step holds the door (pressed, passing, closing) — a step that just failed holds nothing, so
    // the close option of that door comes back at once (it was gone for the 0.5 s the failed step stayed recent)
    internal static bool DoorStepOn(int2 t) { var s = S; return DoorStepNow(s) && AIDoorPass.HoldsDoor(s.navStep) && math.all(s.navDoor == t); }
    // 실측결함수정3 N3: what the body holds and its state, for a door step's trace (the slow / failed steps all held an
    // empty hand; whether that matters is to be seen)
    internal static string HandNote(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            string held = em.HasComponent<EquippedObjectCD>(player) ? em.GetComponentData<EquippedObjectCD>(player).containedObject.objectID.ToString() : "?";
            string st = em.HasComponent<PlayerState.PlayerStateCD>(player) ? em.GetComponentData<PlayerState.PlayerStateCD>(player).AllStates().ToString() : "?";
            return $"slot={_slot} held={held} state={st} canInteract={S.canInteract}";
        }
        catch (Exception e) { return "hand ?" + e.GetType().Name; }
    }

    // 실측결함수정3 N5: the game takes the interact press only when the player's state allows interacting
    // (PlayerController.CurrentStateAllowInteractions, isTryingToInteractWithObject: false in Release — the state after a
    // melee swing — and in death, spawning, teleporting...; ResolveInteractorActiveSystem turns the interactor off then).
    // The tail close right after a kill pressed in that state (t=1564.1). A press waits for a state that takes it (the
    // door step stands and watches meanwhile; its own time limits stay).
    internal static bool CanInteract(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.HasComponent<PlayerState.PlayerStateCD>(player) || !em.HasComponent<PlayerGhost>(player) || !em.HasComponent<PlayerEquipment.EquipmentSlotCD>(player)
                || !em.HasComponent<ClientInput>(player) || !em.HasComponent<PlayerState.PlayerSleepStateCD>(player))
            {
                // 검수 D7: said once — the wait for a state that takes the press is off then (canInteract=True in the trace)
                NoteInteractUnread($"component missing (PlayerStateCD {em.HasComponent<PlayerState.PlayerStateCD>(player)}, PlayerGhost {em.HasComponent<PlayerGhost>(player)}, EquipmentSlotCD {em.HasComponent<PlayerEquipment.EquipmentSlotCD>(player)}, ClientInput {em.HasComponent<ClientInput>(player)}, PlayerSleepStateCD {em.HasComponent<PlayerState.PlayerSleepStateCD>(player)})");
                return true;
            }
            WorldInfoCD wi = default;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<WorldInfoCD>())) if (q.CalculateEntityCount() == 1) wi = q.GetSingleton<WorldInfoCD>();
            var pg = em.GetComponentData<PlayerGhost>(player); var ps = em.GetComponentData<PlayerState.PlayerStateCD>(player);
            var es = em.GetComponentData<PlayerEquipment.EquipmentSlotCD>(player); var ci = em.GetComponentData<ClientInput>(player);
            var sl = em.GetComponentData<PlayerState.PlayerSleepStateCD>(player);
            return PlayerController.CurrentStateAllowInteractions(in wi, in pg, in ps, in es, false, in ci, in sl, true);
        }
        catch (Exception e) { NoteInteractUnread("exception " + e.GetType().Name); return true; }
    }
    private static void NoteInteractUnread(string why)
    {
        if (S.interactNoted) return;
        S.interactNoted = true;
        AIPlayerSpikeMod.Log($"BODY: CanInteract not read ({why}); taken as true — the interact press does not wait for the player state (logged once)");
    }
    // 검수 M1: called by the input sender with the tick the input goes to: a settle correction (BodyInput.nudge) moves
    // the body one server tick — its move on every frame of the first tick, none after (TickNudge). zeroAhead: write
    // the next two ticks without a move too (a tick with no frame reuses the last older input).
    internal static void NudgeFor(uint tick, ref ClientInput ci, out bool zeroAhead)
    {
        var s = S;
        float mx = ci.movementDirection.x, my = ci.movementDirection.y;
        s.nudger.Move(s.nudgeAsk, ref mx, ref my, tick, out zeroAhead);
        ci.movementDirection = new float2(mx, my);
        if (zeroAhead && s.nudgeLogged != s.nudger.id) { s.nudgeLogged = s.nudger.id; AIPlayerSpikeMod.Log($"BODY: settle nudge #{s.nudger.id} ({mx:F2},{my:F2}) on server tick {tick} only"); }
    }

    // called by the input sender with the tick the input goes to: whether to set the bit on it
    internal static bool UseBitFor(uint tick)
    {
        var s = S;
        bool bit = s.use.Bit(tick, s.canInteract, out bool first);   // 실측결함수정3 N5: waits for a state the game takes it in
        if (first) AIPlayerSpikeMod.Log($"BODY: interact-with-object press #{s.use.asked} on server tick {tick}");
        return bit;
    }

    // ---- farmflow C3 (2026-11-15, farmrange-design-34.md 2.1-2.5): the rotate press (Rotate_Pressed) — a farm tool's size one
    // step on. Asked by BodyInput.rotatePress (a new id) for rotateTool; sent on one whole server tick like the interact
    // press (Core AIRotateGate = PressQueue's rules), only on a frame whose reads say the game turns that tool (the gate,
    // RotateGateRead -> Core AIToolSize.CanRotate); while it is out the body sends no use press and keeps the hand while
    // its tick is sent (AIRotateGate.Shield). The asker checks the result by the tool's size buffer (AIToolSize.Turner).
    // Without a rotate asked the body's input is the same as before (core-tests FF37).
    // called by the input sender with the tick the input goes to: whether to set the rotate bit on it
    internal static bool RotateBitFor(uint tick)
    {
        var s = S;
        bool bit = s.rot.Bit(tick, out bool first);
        if (first) AIPlayerSpikeMod.Log($"BODY: rotate press #{s.rot.q.asked} on server tick {tick} ({s.rotNote})");
        return bit;
    }
    // a rotate press not sent yet is dropped with the interact press (DropPress: its skill ended, a new one started, stop,
    // reset): it never goes out later on another hand
    internal static void DropRotate(string why, float now)
    {
        string l = S.rot.Drop(why, now);
        if (l != null) AIPlayerSpikeMod.Log(l);
    }
    // the asker's view (AIToolSize.Turner): the id a new one gets, whether an id went out and on which tick, why it was dropped
    internal static int NextRotateId => S.rot.NextId;
    internal static bool RotateSent(int id, out uint tick) => S.rot.Sent(id, out tick);
    internal static string RotateDroppedWhy(int id) => S.rot.DroppedWhy(id);
    // the server's NetworkTime.ServerTick (the same read as route B's), for the asker's check
    internal static bool ServerTickNow(World server, out uint tick)
    {
        tick = 0;
        try
        {
            using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
            {
                if (q.CalculateEntityCount() != 1) return false;
                var nt = q.GetSingleton<Unity.NetCode.NetworkTime>();
                if (!nt.ServerTick.IsValid) return false;
                tick = nt.ServerTick.TickIndexForValidTick;
                return true;
            }
        }
        catch { return false; }
    }
    // the gate's reads on a frame the rotate waits (design 2.2): the server's hand (EquippedObjectCD: the item, its slot
    // index), its slot type (HoeSlot / WaterCanSlot / SeederSlot turn a size; EquipmentUpdateSystem 154-172), whether the
    // state takes a tool use (CurrentStateAllowInteractions as EquipmentUpdateSystem 143 asks it with no use held: N2), the
    // size buffer for the log. askSlot = this frame's BodyInput.slot. null = the rotate may go out on this frame
    private static string RotateGateRead(World server, Entity player, int askSlot)
    {
        var s = S;
        try
        {
            var em = server.EntityManager;
            if (!em.HasComponent<EquippedObjectCD>(player) || !em.HasComponent<PlayerEquipment.EquipmentSlotCD>(player) || !em.HasComponent<PlayerState.PlayerStateCD>(player)
                || !em.HasComponent<PlayerGhost>(player) || !em.HasComponent<ClientInput>(player) || !em.HasComponent<PlayerState.PlayerSleepStateCD>(player))
            { s.rotNote = "hand not read"; return "the hand or the state is not read"; }
            var eq = em.GetComponentData<EquippedObjectCD>(player);
            var es = em.GetComponentData<PlayerEquipment.EquipmentSlotCD>(player);
            var st = es.slotType;
            bool sized = st == PlayerEquipment.EquipmentSlotType.ShovelSlot || st == PlayerEquipment.EquipmentSlotType.HoeSlot || st == PlayerEquipment.EquipmentSlotType.WaterCanSlot || st == PlayerEquipment.EquipmentSlotType.SeederSlot;
            int v = -1;
            if (sized && em.HasBuffer<PlacementSizeByEquipmentTypeBuffer>(player))
            {
                // PlacementSizeByEquipmentTypeBufferExtensions: Shovel 0, WaterCan 1, Hoe 2, Seeder 4
                var buf = em.GetBuffer<PlacementSizeByEquipmentTypeBuffer>(player, true);
                int index = st == PlayerEquipment.EquipmentSlotType.ShovelSlot ? 0 : st == PlayerEquipment.EquipmentSlotType.WaterCanSlot ? 1 : st == PlayerEquipment.EquipmentSlotType.HoeSlot ? 2 : 4;
                if (buf.Length > index) v = buf[index].sizeVariationToPlace;
            }
            WorldInfoCD wi = default;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<WorldInfoCD>())) if (q.CalculateEntityCount() == 1) wi = q.GetSingleton<WorldInfoCD>();
            var pg = em.GetComponentData<PlayerGhost>(player); var ps = em.GetComponentData<PlayerState.PlayerStateCD>(player);
            var ci = em.GetComponentData<ClientInput>(player); var sl = em.GetComponentData<PlayerState.PlayerSleepStateCD>(player);
            bool stateOk = PlayerController.CurrentStateAllowInteractions(in wi, in pg, in ps, in es, false, in ci, in sl, false);
            s.rotNote = $"held {eq.containedObject.objectID}, {st}, var {v}";
            return AIToolSize.CanRotate((int)eq.containedObject.objectID, eq.equippedSlotIndex, _slot, askSlot, s.rot.tool, sized, stateOk);
        }
        catch (Exception e) { s.rotNote = "hand read failed"; return "the hand read failed: " + e.GetType().Name; }
    }

    public static bool WalkTestActive => Current is WalkTestSkill && Current.Status == SkillStatus.Running;

    public static void Reset()
    {
        AIBoat.Reset();
        AIInventory.Reset();
        AIBodyPlans.Reset();
        AIWalkStep.ClearFailedDoorCacheFor(AIAgent.Cur?.Id);
        DropPress("AI 초기화", Time.realtimeSinceStartup);   // 합치기 전 수정 C2
        ForceClearDoorObs();
        S.suppressOwnDoorTrackTile = null;
        S.suppressOwnDoorActive = false;
        Current = null;
        // review S4: a closing tail does not outlive the skill it belonged to (the next skill would end at once with the old end)
        S.tailOn = false;
        try { AIEdge.TailAbort(); } catch { }
        _lastFace = new float2(0f, -1f);
        _slot = 0;
        S._preset = -1;   // review L4: read the (re-)joined character's own active preset again; never re-send an old one
        _primaryWasDown = false;
    }

    // Called once per frame while the AI is present. Returns the one input for this tick.
    public static ClientInput Tick(World server, Entity player, float now)
    {
        BodyInput bi = BodyInput.Idle;
        AIBoat.Frame(server, player, now);
        AIDetonate.Frame(server, player, now);   // 폭발 벽 터뜨리기 1차: the lock's guards, the blast zone, the probe
        // TEST ONLY /ai hold — 폭발 벽 R1: not while the detonation lock holds (the body backs off first; the hold then applies)
        if (AITestControl.HoldsBody) return HeldTick(server, player, now);
        var em0 = server.EntityManager;
        int myHp = em0.Exists(player) && em0.HasComponent<HealthCD>(player) ? em0.GetComponentData<HealthCD>(player).health : 1;
        // 호스트 문 모든 걸음 (사용자 결정 2026-11-16): the doors someone else placed in view are noted for every walk (any skill, any goal, a fight)
        AIBrain.HostDoorFrame(server, player, now);
        // live-run fix 3: an own door the AI goes into is owed a close
        try { AIEdge.TrackDoor(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: door track failed", e); }
        if (Current != null && Current.Status == SkillStatus.Running && myHp <= 0)
        {
            // The AI is down (death / respawn at the core): no skill can continue from where it was.
            Current.Status = SkillStatus.Failed;
            Current.SetFailure(FailureReasonFact.Fixed("AI가 쓰러짐(체력 0)", "AI가 쓰러짐(체력 #)"));
            Current.End = SkillEnd.Down;
            EndSkill(server, player, now);
        }
        // 실기 c972ecc8 결함 1: items a full bag left near an opened grave, picked up again, leave the record's missing
        if (myHp > 0) { try { AIGrave.GroundTick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("grave: ground pickup look failed", e); } }
        if (myHp > 0 && AIBoat.NeedsForeignDisembark && !(Current is BoatTransitionSkill foreign && foreign.Foreign))
            StartSkill(server, player, BoatTransitionSkill.ForeignBoatDisembark(), now);
        Current?.BeginObservationTick();
        AISkill ranSkill = null;
        bool ranTail = false;
        if (Current != null && Current.Status == SkillStatus.Running && S.tailOn)
        {
            ranSkill = Current;
            ranTail = true;
            if (TickClosingTail(server, player, now, out bi)) ranSkill = null;
        }
        else if (Current != null && Current.Status == SkillStatus.Running)
        {
            ranSkill = Current;
            try
            {
                bi = Current.Tick(server, player, now);
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError($"SKILL {Current.Name}: exception; failing the skill", e);
                Current.Status = SkillStatus.Failed;
                Current.SetFailure(FailureReasonFact.Fixed("오류: " + e.GetType().Name));
                bi = BodyInput.Idle;
            }
            // 레일 보호 검수 M4: a skill whose swings have been held back at a rail cell for AIRail.RailHoldSeconds ends with the rail reason
            string railEnd = Current != null && Current.Status == SkillStatus.Running ? AIRailRead.HoldEnd(player, Current, now) : null;
            if (railEnd != null) { Current.Status = SkillStatus.Failed; Current.SetFailure(FailureReasonFact.Fixed(railEnd, AIRailRead.LastHoldEndShape ?? railEnd, AIRailRead.LastHoldEndTarget)); }
            if (Current != null && Current.Status != SkillStatus.Running)   // 폭발 벽 F1: a stop applied inside the tick may have ended it
            {
                CompleteOrStartTail(server, player, now, myHp <= 0);
                bi = BodyInput.Idle;
                ranSkill = null;
            }
        }

        if (now - _lastTestGiveCheck >= 2f)
        {
            _lastTestGiveCheck = now;
            AICharacterStore.TestOnlyGiveFromFile(server, player);
            // an item left on the cursor (crafting output slot) blocks every tool and weapon: put it into the bag
            if (!(Current is CraftSkill && Current.Status == SkillStatus.Running))
            {
                try
                {
                    var stowed = AICraft.StowCursorItem(server, player, out int stowAmt);
                    if (stowed != ObjectID.None) AIPlayerSpikeMod.Log($"BODY: item on the cursor (crafting output slot): {stowed} x{stowAmt}; moving it into the bag (client MoveOrDropItem)");
                }
                catch (Exception e) { AIPlayerSpikeMod.LogError("body: stow cursor item failed", e); }
            }
            try { AITunnel.RecordHeld(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("tunnel: tool bonus record failed", e); }
        }
        try { AITravel.ObserveView(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("travel: observe failed", e); }
        try { AIMemory.Observe(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("memory: observe failed", e); }
        try { RootPull.Frame(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("root pull: frame failed", e); }   // rootfast: the cut roots' drops landing, their late note and timing lines
        try { using (AIFrameProf.S("vitals")) AIVitals.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: tick failed", e); }
        try { AIInventory.WatchSlots(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("inventory: slot watch failed", e); }
        try { AIGearSets.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("gear sets: tick failed", e); }
        try { using (AIFrameProf.S("planner")) AIPlanner.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("planner: tick failed", e); }
        try { using (AIFrameProf.S("share")) AIShare.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("share: tick failed", e); }   // 공용생활 (design.md 1-6, M6): publish right after the planner

        // Discard frame input if the skill that produced it was stopped, replaced, or moved into a closing tail during this tick.
        if (AIWalkStepRules.ShouldDropFrameInput(ranSkill != null, ReferenceEquals(Current, ranSkill), Current != null && Current.Status == SkillStatus.Running, ranTail, S.tailOn))
            bi = BodyInput.Idle;
        if (bi.usePress > 0 && AIBoat.IsRiding(server, player) && !AIBoat.IsTransitionActive) bi.usePress = 0;
        float2 rawMove = bi.move;
        bi.move = AIBrain.FilterNonCombatProjectileMove(server, player, bi.move, now);
        bi.move = AIDetonate.FilterMove(server, player, bi.move, now);   // 폭발 벽 R2: no step into an open blast zone's reach
        if (AIWalkStepRules.ShouldNotifyMoveHeld(rawMove.x, rawMove.y, bi.move.x, bi.move.y))
            AIWalkStep.NotifyMoveHeld(AIAgent.Cur?.Id);
        return Emit(server, player, bi, now);
    }

    // TEST ONLY (AITestControl /ai hold): no skill (one started by a test command is stopped at once), no door close, no
    // cursor stow and no planner tick (no upper report, periodic look or plan step); memory and vitals keep reading so
    // the release starts from the real state. The input is the stand-still one.
    private static ClientInput HeldTick(World server, Entity player, float now)
    {
        if (Current != null && Current.Status == SkillStatus.Running) Stop(server, player, now, "/ai hold", hard: true);
        try { AITravel.ObserveView(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("travel: observe failed", e); }
        try { AIMemory.Observe(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("memory: observe failed", e); }
        try { AIVitals.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: tick failed", e); }
        try { AIShare.Tick(server, player, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("share: tick failed", e); }   // 공용생활 M6: a held member keeps publishing (no TTL)
        // TEST ONLY (원거리 R0 측정): a held member's body driven by /ai <m> rprobe (testcmds.on; idle unless started)
        if (AIRangeProbe.Active) return Emit(server, player, AIRangeProbe.Tick(server, player, now), now);
        return Emit(server, player, BodyInput.Idle, now);
    }

    // Sends SecondInteract_Released on secondary release or while EquipmentSlotCD still blocks secondary (e.g. after CastingItemSlot).
    internal static void ApplySecondaryRelease(World server, Entity player, ref ClientInput ci)
    {
        var s = S;
        bool held = ci.IsButtonStateSet(CommandInputButtonStateNames.SecondInteract_HeldDown);
        if (!held)
        {
            var em = server.EntityManager;
            if (s._secHeldPrev || (em.Exists(player) && em.HasComponent<PlayerEquipment.EquipmentSlotCD>(player)
                && em.GetComponentData<PlayerEquipment.EquipmentSlotCD>(player).secondInteractBlockedUntilRelease))
                ci.SetButtonState(CommandInputButtonStateNames.SecondInteract_Released, true);
        }
        s._secHeldPrev = held;
    }

    // The equipment preset every input asks for (-1: not read yet); only AIGearSets asks for another one.
    internal static int PresetSent => S._preset;
    internal static void AskPreset(int preset) { S._preset = preset; }

    // The one ClientInput of this tick from the body's input (press wait, face, slot, buttons, camera).
    private static ClientInput Emit(World server, Entity player, BodyInput bi, float now)
    {
        if (bi.usePress > 0) S.use.Ask(bi.usePress, now);
        if (S.use.asked > S.use.done) S.canInteract = CanInteract(server, player);   // 실측결함수정3 N5 (read only while a press waits)
        if (S.use.Waiting) { string dl = S.use.CheckWait(now, HandNote(server, player)); if (dl != null) AIPlayerSpikeMod.Log(dl); }   // C2: the wait's limit
        // farmflow C3 (design 2.1/2.2): a rotate press asked; while it waits the frame's gate is read and its wait limited;
        // while it is out no use press goes, nor a hand change while its tick is sent (no line here runs without a rotate)
        if (bi.rotatePress > 0) S.rot.Ask(bi.rotatePress, bi.rotateTool, now);
        if (S.rot.q.Waiting) { S.rot.Gate(RotateGateRead(server, player, bi.slot)); string rl = S.rot.CheckWait(now); if (rl != null) AIPlayerSpikeMod.Log(rl); }
        S.rot.Shield(ref bi.primary, ref bi.secondary, ref bi.slot, _slot);
        if (math.lengthsq(bi.face) > 1e-4f) _lastFace = math.normalize(bi.face);
        else if (math.lengthsq(bi.move) > 1e-4f) _lastFace = math.normalize(bi.move);
        if (bi.slot >= 0 && bi.slot <= 9) _slot = bi.slot;

        S.nudgeAsk = bi.nudge;   // 검수 M1: the input sender keeps a correction to one server tick (NudgeFor)
        ClientInput ci = default;
        ci.movementDirection = math.lengthsq(bi.move) > 1e-4f ? math.normalize(bi.move) : float2.zero;
        ci.facingDirection = Direction.FromVector(new Vector3(_lastFace.x, 0f, _lastFace.y), 0.01f);
        ci.targetingDirection = _lastFace;
        ci.aimDirection = _lastFace;
        ci.wasAiming = bi.aim;
        ci.equippedSlotIndex = (byte)_slot;
        // ClientInput.equipmentPresetIndex sets ActiveEquipmentPresetCD every input (SelectedEquipmentChangeSystem): the preset
        // the body wore first, else the one AIGearSets asked for.
        if (S._preset < 0 && AIInventory.TryActivePreset(server, player, out int preset)) S._preset = preset;
        ci.equipmentPresetIndex = (byte)math.max(0, S._preset);
        var em = server.EntityManager;
        if (em.Exists(player) && em.HasComponent<LocalTransform>(player))
        {
            float3 p = em.GetComponentData<LocalTransform>(player).Position;
            ci.mouseOrJoystickWorldPoint = bi.hasPoint ? bi.point : p.xz + _lastFace;
            // A real client sends its camera position every input (SendClientInputSystem: FollowPlayer camera =
            // the player's own position). The server copies it to PlayerGhost.cameraPosition and uses it for ghost
            // relevancy, DisableEntitiesSystem (entities far from every camera are disabled) and DistanceToPlayer.
            // Left unset it stayed (0,0) = the core, so entities near a far-away AI (e.g. a damaged wall) were
            // disabled and mining there lost its damage (U.far-mining).
            ci.cameraPosition = p.xz;
        }
        // 레일 보호 (조각 R, design-s4.md 14.3 6번): a swing with no weapon / pickaxe whose hit can land on a rail cell is held back
        if (bi.primary && !AIRailRead.SwingOk(server, player, bi, ci, _slot, _lastFace, now)) bi.primary = false;
        if (bi.primary)
        {
            ci.SetButtonState(CommandInputButtonStateNames.Interact_HeldDown, true);
            if (!_primaryWasDown) ci.SetButtonState(CommandInputButtonStateNames.Interact_Pressed, true);
        }
        _primaryWasDown = bi.primary;
        if (bi.secondary)
        {
            ci.SetButtonState(CommandInputButtonStateNames.SecondInteract_HeldDown, true);
            if (!_secondaryWasDown) ci.SetButtonState(CommandInputButtonStateNames.SecondInteract_Pressed, true);
        }
        _secondaryWasDown = bi.secondary;
        return ci;
    }

    public static void StartSkill(World server, Entity player, AISkill s, float now)
    {
        // 폭발 벽 터뜨리기 1차 (2-3): while the detonation lock holds a new skill is refused, never queued
        if (AIWarpRuntime.RefuseStart(s, now)) return;
        if (AIDetonate.RefuseStart(s, now)) return;
        if (Current != null && Current.Status == SkillStatus.Running)
        {
            Current.Status = SkillStatus.Cancelled;
            Current.Reason = "새 기술 " + s.Name + "(으)로 바뀜";
            EndSkill(server, player, now);
        }
        DropPress($"새 기술 {s.Name} 시작", now);   // 합치기 전 수정 C2 (one left with no running skill: a cut tail, a reset)
        var em = server.EntityManager;
        s.StartTime = now;
        s.Run = ++S.runSeq;
        s.ExternalMoveCancel = false;
        s.BindObservationGoal();
        s.StartPos = em.Exists(player) ? em.GetComponentData<LocalTransform>(player).Position : float3.zero;
        AIPlayerSpikeMod.Log($"SKILL {s.Name} START at ({s.StartPos.x:F2},{s.StartPos.z:F2})");
        RootPull.NextStart(now, s.Name);   // rootfast: the 'next' of the timing line of a root cut that ended
        bool ok;
        try { ok = s.Start(server, player, now); }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"SKILL {s.Name}: start threw", e);
            ok = false;
            s.Status = SkillStatus.Failed;
            s.SetFailure(FailureReasonFact.Fixed("시작 오류: " + e.GetType().Name));
        }
        Current = s;
        if (!ok || s.Status != SkillStatus.Running)
        {
            if (s.Status == SkillStatus.Running)
            {
                s.Status = SkillStatus.Failed;
                if (!s.Failure.HasValue) s.Failure = string.IsNullOrEmpty(s.Reason) ? FailureReasonFact.Empty : FailureReasonFact.Fixed(s.Reason);
            }
            EndSkill(server, player, now);
        }
    }

    // Runs the active closing tail and restores the skill's original end status and reason once closed.
    private static bool TickClosingTail(World server, Entity player, float now, out BodyInput bi)
    {
        bi = BodyInput.Idle;
        string fact = ""; string factShape = ""; string factTarget = null; bool done = false;
        try { bi = AIEdge.TailTick(server, player, now, out done, out fact, out factShape, out factTarget); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("edge: door tail failed", e); done = true; fact = "지난 문 닫기 오류: " + e.GetType().Name; factShape = fact; }
        if (!done) return false;
        Current.Status = S.tailStatus; Current.End = S.tailEnd;
        var baseFact = S.tailFailure.HasValue ? S.tailFailure : FailureReasonFact.Fixed(S.tailReason);
        if (!string.IsNullOrEmpty(fact))
        {
            var merged = baseFact.AppendBodyTail(" · ", FailureReasonFact.Fixed(fact, factShape, reasonTarget: factTarget));
            Current.SetFailure(merged);
            Current.Facts.Add(fact);
        }
        else
        {
            Current.SetFailure(baseFact);
        }
        S.tailOn = false;
        EndSkill(server, player, now);
        bi = BodyInput.Idle;
        return true;
    }

    // Preserves the finished skill's status/reason while a closing tail runs, or finishes the skill immediately.
    private static void CompleteOrStartTail(World server, Entity player, float now, bool down)
    {
        try { EnsureHostDoorOwed(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: host door owe check failed", e); }
        bool tail = false;
        try { tail = AIEdge.TailStart(server, player, Current, down); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: door tail start failed", e); }
        DropPress($"기술 {Current.Name} 끝남", now);
        if (tail)
        {
            S.tailOn = true; S.tailStatus = Current.Status; S.tailReason = Current.Reason; S.tailEnd = Current.End; S.tailFailure = Current.ResolveFailure();
            Current.Status = SkillStatus.Running;
        }
        else EndSkill(server, player, now);
    }

    // the closing tail runs now (the skill's own work is over; its end waits for the close of the own door it passed)
    internal static bool TailRunning => S.tailOn && Current != null && Current.Status == SkillStatus.Running;

    // Review F2 (2026-11-06): a stop the program makes (goal done / stalled / cleared, self-defence over, the upper LLM's
    // hold, call failures, cost cap, free time over) does not cut open -> through -> close: a running closing tail
    // finishes (at most ~6 s, the Close step's timeout) and a skill stopped next to an owed open own door closes it
    // first. hard = the host's /ai stop or the AI leaving: those cut it (the door stays owed; the close option says so).
    // A new choice of the script cuts it too (StartSkill).
    public static void Stop(World server, Entity player, float now, string reason, bool hard = false)
    {
        if (Current == null || Current.Status != SkillStatus.Running) return;
        // 폭발 벽 터뜨리기 1차 (2-3): a stop (hard too) waits for the detonation lock's end; the AI leaving goes through
        if (AIWarpRuntime.DeferStop(server, player, now, reason, hard)) return;
        if (AIDetonate.DeferStop(server, player, now, reason, hard)) return;
        var s = S;
        if ((!s.tailOn || s.tailStatus == SkillStatus.Cancelled) && AIBrain.IsExternalMoveCancelActive)
            Current.ExternalMoveCancel = true;
        switch (AIBaseGuard.OnStop(hard, s.tailOn))
        {
            case AIBaseGuard.TailOnStop.KeepTail:
            {
                string addText = $"{reason}(지난 문 닫기는 마저 함)";
                string nextReason = AIBaseGuard.AddReason(s.tailReason, addText);
                if (!string.Equals(nextReason, s.tailReason, StringComparison.Ordinal))
                {
                    var baseFact = s.tailFailure.HasValue ? s.tailFailure : FailureReasonFact.Fixed(s.tailReason);
                    var addFact = FailureReasonFact.Fixed(addText);
                    s.tailFailure = string.IsNullOrEmpty(s.tailReason) ? addFact : baseFact.AppendBodyTail("; ", addFact);
                }
                s.tailReason = nextReason;
                AIPlayerSpikeMod.Log($"SKILL {Current.Name}: stop '{reason}' while closing the own door it passed; the close goes on (open -> through -> close is one bundle)");
                return;
            }
            case AIBaseGuard.TailOnStop.TryTail:
            {
                Current.Status = SkillStatus.Cancelled;
                Current.Reason = reason;
                try { EnsureHostDoorOwed(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: host door owe check (stop) failed", e); }
                bool tail = false;
                try { tail = AIEdge.TailStart(server, player, Current, IsDown(server, player)); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: door tail start (stop) failed", e); }
                DropPress($"멈춤({reason})", now);   // 합치기 전 수정 C2
                if (tail)
                {
                    s.tailOn = true; s.tailStatus = Current.Status; s.tailReason = Current.Reason; s.tailEnd = Current.End; s.tailFailure = FailureReasonFact.Fixed(Current.Reason);
                    Current.Status = SkillStatus.Running;
                    AIPlayerSpikeMod.Log($"SKILL {Current.Name}: stop '{reason}' next to an own door it left open; closing it before the end is reported");
                    return;
                }
                EndSkill(server, player, now);
                return;
            }
            default:
                Current.Status = SkillStatus.Cancelled;
                Current.Reason = reason;
                EndSkill(server, player, now);
                return;
        }
    }

    private static bool IsDown(World server, Entity player)
    {
        var em = server.EntityManager;
        return em.Exists(player) && em.HasComponent<HealthCD>(player) && em.GetComponentData<HealthCD>(player).health <= 0;
    }

    private static void EndSkill(World server, Entity player, float now)
    {
        var s = Current;
        if (s == null) return;
        try { EnsureHostDoorOwed(server, player); } catch (Exception e) { AIPlayerSpikeMod.LogError("edge: host door owe check (end) failed", e); }
        DropPress($"기술 {s.Name} 끝남", now);   // 합치기 전 수정 C2
        if (S.tailOn)
        {
            // the closing tail cut (a new skill, stop, down): the skill's own end stands, with the cut as a fact; the door
            // stays owed (the close option says so)
            var cutFact = s.ResolveFailure();
            string cut = s.Reason;
            s.Status = S.tailStatus; s.End = s.End == SkillEnd.Down ? SkillEnd.Down : S.tailEnd;
            var baseFact = S.tailFailure.HasValue ? S.tailFailure : FailureReasonFact.Fixed(S.tailReason);
            var cutTail = FailureReasonFact.Fixed($"지난 문 닫기 끊김({cut}) — 문이 열린 채일 수 있음", $"지난 문 닫기 끊김({cutFact.Shape}) — 문이 열린 채일 수 있음", reasonTarget: cutFact.ReasonTarget);
            s.SetFailure(baseFact.AppendBodyTail(" · ", cutTail));
            S.tailOn = false;
            try { AIEdge.TailAbort(); } catch { }
        }
        try { s.Cleanup(server); } catch (Exception e) { AIPlayerSpikeMod.LogError($"SKILL {s.Name}: cleanup failed", e); }
        AIHotbarPinGame.RestoreAllBorrows(server, player, "skill-end");
        ForceClearDoorObs();
        var em = server.EntityManager;
        float3 end = em.Exists(player) ? em.GetComponentData<LocalTransform>(player).Position : float3.zero;
        string status = s.Status == SkillStatus.Done ? "완료" : s.Status == SkillStatus.Failed ? "실패" : s.Status == SkillStatus.Cancelled ? "취소" : "진행 중";
        string facts = string.Join("; ", s.Facts);
        AIPlayerSpikeMod.Log($"SKILL {s.Name} {s.Status.ToString().ToUpperInvariant()} after {now - s.StartTime:F1}s: reason='{s.Reason}' start=({s.StartPos.x:F2},{s.StartPos.z:F2}) end=({end.x:F2},{end.z:F2}) facts=[{facts}]");
        if (!(s is LookSkill) && !(s is InvSkill))
        {
            AIPlayerSpikeMod.Reply($"AI {s.Name} {status}{(string.IsNullOrEmpty(s.Reason) ? "" : ": " + s.Reason)} ({now - s.StartTime:F1}초)", ChatKind.Status);
        }
        Current = null;
        try { AIBrain.OnSkillEnded(s, now); } catch (Exception e) { AIPlayerSpikeMod.LogError("brain: OnSkillEnded failed", e); }
    }

    // Test-only commands (2026-11-04): everything except goal and stop is a direct order or a test/diagnostic tool, which
    // normal play must not show (the host sets goals). They work only while the switch
    // file AIPlayers/testcmds.on exists (checked at each command); nothing is deleted.
    public static readonly string[] TestCommands =
    {
        "look", "보기", "inv", "가방", "goto", "가기", "mine", "캐기", "walktest", "dig", "파기", "mem", "기억",
        "where", "tiles", "plan", "hostto", "nonew", "heals", "give", "hp", "bridge", "craftinfo", "breaktest", "craft",
        "place", "take", "findwall", "rmstation", "route", "buff", "arena", "hunger", "baseprobe", "edge",
        "placetile", "placetilearea", "removetile", "removetilearea", "spawn", "hold", "tp",
        // 치트모드-전투보완 (2026-11-10)
        "equip", "fill", "hand", "upper", "nodeath", "invincible", "hostsafe", "mark", "run",
        "chestscan", "maintcost", "maintlost", "bossstate", "bossretreat",
        // 분해대 되찾기 실기 꾸밈 (2026-11-26): an item put into the salvage station and left there (AIMaintenance.TestPut.cs)
        "salvput",
        // the gear sets (AIGearSets.Command): load <name> of AIPlayers/scripts, show, clear
        "gearset",
        // 폭발 벽 터뜨리기 1차 (2026-11-12)
        "detonate", "detprobe",
        // 원거리 R0 측정 (2026-11-23): AIRangeProbe
        "rprobe",
        // 공용생활 (2026-11-12): the shared claims and the board
        "share",
        // 기지범위LLM S2 (2026-11-14): the area-input dump round the main base (AIBaseAreaRead)
        "basearea",
        // 기지 설계 B8a (2026-11-15): /ai baseplan judge · show · clear · reload (AIBasePlan.Command)
        "baseplan",
        // 기지 자원 동기화 K2b (2026-11-14): the base stock table
        "basestock",
        // 상자분류정리 K2 (2026-11-15): the facts of the six chest groups (AIChestSortFacts)
        "sort", "unused",
        // 기지 빠른 쌓기 G0 잠금 탐침 (AIQuickStack.Probe.cs)
        "qsprobe",
    };

    // Reads the local host player's NetCode NetworkId from Manager.main.player (or -1 if unavailable).
    private static int LocalHostNetworkId()
    {
        try
        {
            var pc = Manager.main != null ? Manager.main.player : null;
            if (pc == null || pc.world == null || !pc.world.IsCreated) return -1;
            var cem = pc.world.EntityManager;
            if (pc.entity != Entity.Null && cem.Exists(pc.entity) && cem.HasComponent<Unity.NetCode.GhostOwner>(pc.entity))
            {
                int id = cem.GetComponentData<Unity.NetCode.GhostOwner>(pc.entity).NetworkId;
                if (id >= 0) return id;
            }
            using (var q = cem.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkId>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    int id = q.GetSingleton<Unity.NetCode.NetworkId>().Value;
                    if (id >= 0) return id;
                }
            }
        }
        catch { }
        return -1;
    }

    // True when entity e is the active local host PlayerGhost on server (not Disabled, not AI, matching local NetworkId when known).
    internal static bool IsHostEntity(World server, Entity e)
    {
        if (server == null || !server.IsCreated || e == Entity.Null) return false;
        var em = server.EntityManager;
        if (!em.Exists(e) || em.HasComponent<Disabled>(e) || !em.HasComponent<PlayerGhost>(e) || AIPlayerSpikeMod.IsAiPlayer(e)) return false;
        int localNetId = LocalHostNetworkId();
        if (localNetId >= 0)
            return em.HasComponent<Unity.NetCode.GhostOwner>(e) && em.GetComponentData<Unity.NetCode.GhostOwner>(e).NetworkId == localNetId;
        return true;
    }

    // The local human host's active player entity on the server (matched by local GhostOwner.NetworkId when available), or Entity.Null.
    internal static Entity HostEntity(World server)
    {
        if (server == null || !server.IsCreated) return Entity.Null;
        var em = server.EntityManager;
        int localNetId = LocalHostNetworkId();
        Entity sole = Entity.Null;
        int count = 0;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (AIPlayerSpikeMod.IsAiPlayer(e) || em.HasComponent<Disabled>(e)) continue;
                if (localNetId >= 0)
                {
                    if (em.HasComponent<Unity.NetCode.GhostOwner>(e) && em.GetComponentData<Unity.NetCode.GhostOwner>(e).NetworkId == localNetId)
                        return e;
                }
                else
                {
                    sole = e;
                    count++;
                }
            }
        return localNetId < 0 && count == 1 ? sole : Entity.Null;
    }

    internal static bool TryHostPosition(World server, out float3 pos)
    {
        if (server == null || !server.IsCreated) { pos = float3.zero; return false; }
        Entity host = HostEntity(server);
        if (host == Entity.Null) { pos = float3.zero; return false; }
        pos = server.EntityManager.GetComponentData<LocalTransform>(host).Position;
        return true;
    }

    internal static float3 HostPosition(World server, Entity aiPlayer)
    {
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                // the human host: not this AI and not any other AI character (several AIs: AIAgents.cs)
                if (e == aiPlayer || AIPlayerSpikeMod.IsAiPlayer(e)) continue;
                return em.GetComponentData<LocalTransform>(e).Position;
            }
        }
        return float3.zero;
    }

    // The human host's character name (호스트-기억): what the AIs call the host and how the memory names it. The local
    // player's own name, read each time (the host plays on this machine: Manager.main.player; the same name the game
    // puts before the host's chat lines, review F1), so joining the same world as another character names that one
    // (re-review R3). Only while it cannot be read: the name before the host's last chat line in this world. Never
    // guessed from the list of players (another person, or an AI joining or leaving, would be named). "" while neither
    // is known.
    private static string _hostName = "", _hostWorld = "";
    internal static void NoteHostSpeaker(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length > 0) { _hostName = name; _hostWorld = AIPlayerSpikeMod.WorldId ?? ""; }
    }
    internal static string HostName()
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        try
        {
            var pc = Manager.main != null ? Manager.main.player : null;
            string n = pc != null ? (pc.playerName ?? "").Trim() : "";
            if (n.Length > 0) { _hostName = n; _hostWorld = w; return n; }
        }
        catch { }
        return _hostName != "" && _hostWorld == w ? _hostName : "";
    }

    // --------------------------------------------------------------- shared helpers for skills

    internal static float3 Pos(World server, Entity player)
    {
        if (AIFrameProf.EcsFirstPending) using (AIFrameProf.EcsFirst()) return server.EntityManager.GetComponentData<LocalTransform>(player).Position;   // waitdiag: the tick's first position read is timed (ecs.first)
        return server.EntityManager.GetComponentData<LocalTransform>(player).Position;
    }

    internal static int2 TileOf(float3 p)
    {
        return new int2((int)math.round(p.x), (int)math.round(p.z));
    }

    private static bool TryReadMiningCandidate(World server, DynamicBuffer<ContainedObjectsBuffer> buf, int slot, bool isHeld, bool isBag, bool wall, out MiningToolCandidate cand)
    {
        cand = default;
        if (slot < 0 || slot >= buf.Length) return false;
        var item = buf[slot];
        if (item.objectID == ObjectID.None || PlayerController.ItemIsBroken(item.objectData)) return false;
        ObjectInfo info = PugDatabase.GetObjectInfo(item.objectID, item.variation);
        if (info == null || !AIHandCapabilities.MinesTarget(info.objectType.ToString(), item.objectID.ToString(), wall)) return false;
        int bonus = 0;
        float cd = AIHandCapabilities.DefaultPickCooldownSec;
        if (AIMiningData.ItemMiningData(server, item.objectID, item.variation, out int db, out float dcd, out _))
        {
            bonus = db;
            cd = dcd;
        }
        if (bonus <= 0 && AITunnel.ToolBonus.TryGetValue(item.objectID, out int tb) && tb > 0)
            bonus = tb;
        cand = new MiningToolCandidate
        {
            Slot = slot,
            MiningBonus = bonus,
            CooldownSec = cd,
            IsHeld = isHeld,
            IsBag = isBag,
        };
        return true;
    }

    // Hotbar slot (0..9) to hold: highest wall-mining efficiency tool for mining, a weapon for attacking, else an empty slot
    // (bare hands). -1 when none fits. wall: false excludes beam weapons (roots / objects).
    internal static int ChooseSlot(World server, Entity player, bool forMining, out string what, bool wall = true, int wallReduction = -1)
    {
        if (AIInventory.TryChosenHand(server, player, forMining, out int chosen, out what, out _, wall)) return chosen;
        what = "맨손";
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int held = HeldHotbarSlot(em, player);
        if (!forMining && held >= 0 && held < 10 && held < buf.Length && buf[held].objectID != ObjectID.None && !PlayerController.ItemIsBroken(buf[held].objectData))
        {
            ObjectInfo hi = PugDatabase.GetObjectInfo(buf[held].objectID, buf[held].variation);
            if (hi != null && AIHandCapabilities.IsWeapon(hi.objectType.ToString())) { what = buf[held].objectID.ToString(); return held; }
        }
        bool hasBest = false;
        MiningToolCandidate bestCand = default;
        int empty = -1, brokenPick = -1, brokenWeapon = -1;
        for (int i = 0; i < 10 && i < buf.Length; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) { if (empty < 0) empty = i; continue; }
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            if (info == null) continue;
            if (forMining)
            {
                bool mines = AIHandCapabilities.MinesTarget(info.objectType.ToString(), id.ToString(), wall);
                if (!mines) continue;
                if (PlayerController.ItemIsBroken(buf[i].objectData)) { if (brokenPick < 0) brokenPick = i; continue; }
                if (TryReadMiningCandidate(server, buf, i, i == held, false, wall, out var cand)
                    && (!hasBest || AIHandCapabilities.IsBetterMining(AIMiningData.Bare, cand, bestCand, wallReduction)))
                {
                    bestCand = cand;
                    hasBest = true;
                }
            }
            else
            {
                if (AIHandCapabilities.IsWeapon(info.objectType.ToString()) && PlayerController.ItemIsBroken(buf[i].objectData)) { if (brokenWeapon < 0) brokenWeapon = i; continue; }
                if (AIHandCapabilities.IsWeapon(info.objectType.ToString())) { what = id.ToString(); return i; }
            }
        }
        if (forMining)
        {
            if (hasBest) { what = buf[bestCand.Slot].objectID.ToString(); return bestCand.Slot; }
            if (brokenPick >= 0) { what = buf[brokenPick].objectID + "(부서짐, 내구도 0)"; return brokenPick; }
            return empty;
        }
        if (brokenWeapon >= 0) { what = buf[brokenWeapon].objectID.ToString(); return brokenWeapon; }
        return empty;
    }

    // ---- holding a tool the way a player does (2026-11-04 막힘-멈춤-정리, U.no-pick-full-hotbar)
    // ChatGPT had no pick and slots 0-9 full of dirt and seeds: ChooseSlot found neither a pick nor an empty hand slot,
    // every dig failed at once ("손에 들 빈 칸이나 곡괭이가 없음") and dig options were still offered. A player drags
    // a pick from the bag into the hotbar, or drags a hotbar item into the bag to have an empty hand. HandSlot does
    // that (as the weapon swap in WeaponSlotForAttack); CanHold says beforehand whether it is possible (candidates).

    // End of the main inventory (hotbar 0-9 + bag): InventoryBuffer[0] size (bag upgrades included).
    internal static int MainEnd(EntityManager em, Entity player, int bufLen)
    {
        try
        {
            if (em.HasBuffer<InventoryBuffer>(player))
            {
                var ib = em.GetBuffer<InventoryBuffer>(player, true);
                if (ib.Length > 0 && ib[0].size > 10) return math.min(bufLen, ib[0].startIndex + ib[0].size);
            }
        }
        catch { }
        return math.min(bufLen, 40);
    }

    private static bool IsTool(ContainedObjectsBuffer item) { var info = PugDatabase.GetObjectInfo(item.objectID, item.variation); return info != null && AIHandCapabilities.IsHandTool(info.objectType.ToString(), item.objectID.ToString()); }
    private static bool IsGear(ContainedObjectsBuffer item) { var info = PugDatabase.GetObjectInfo(item.objectID, item.variation); return info != null && AIHandCapabilities.IsGearKind(info.objectType.ToString()); }
    // The hotbar slot the hand holds (EquippedObjectCD), -1 when unknown.
    internal static int HeldHotbarSlot(EntityManager em, Entity player) => em.Exists(player) && em.HasComponent<EquippedObjectCD>(player) ? em.GetComponentData<EquippedObjectCD>(player).equippedSlotIndex : -1;
    // V6 6 (2026-11-10): a hotbar slot a weapon or tool may be swapped into, besides an empty one — never the held item's
    // slot nor a slot holding gear (helm, armor, ring, shield, bag, lantern, pouch, pet …), nor another weapon / tool.
    // farmfix R3: keep = a slot the caller keeps (FarmSkill's hoe), -1 = none (Core AIHandCapabilities.SwapTargetOk)
    private static bool SwapTarget(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int i, int pinnedMask, int keep = -1)
        => (pinnedMask & (1 << i)) == 0 && AIHandCapabilities.SwapTargetOk(buf[i].objectID != ObjectID.None, i == HeldHotbarSlot(em, player), buf[i].objectID != ObjectID.None && (IsTool(buf[i]) || IsGear(buf[i])), i == keep);
    // The hotbar slot a bag item may be moved into: an empty one, else the last swap target (excluding kept slot).
    private static int HotbarRoom(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int keep = -1)
    {
        int pinnedMask = AIHotbarPinGame.ProtectedMask(em.World, player, buf);
        for (int i = 0; i < 10 && i < buf.Length; i++) if (buf[i].objectID == ObjectID.None) return i;
        for (int i = math.min(9, buf.Length - 1); i >= 0; i--) if (SwapTarget(em, player, buf, i, pinnedMask, keep)) return i;
        return -1;
    }
    // Returns a reason string when no hotbar slot can accept a bag tool because remaining slots are held, gear, tools, or kept.
    private static string GearOnlyHotbar(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, string tool, int keep = -1)
    {
        if (HotbarRoom(em, player, buf, keep) >= 0 || AIHotbarPinGame.CanBorrowHotbarSlot(
            em.World, player, buf, keep, -1, HeldHotbarSlot(em, player), true)) return null;
        bool gearOrHand = false, tools = false; for (int i = 0; i < 10 && i < buf.Length; i++) { if (!IsTool(buf[i])) gearOrHand = true; else if (i != HeldHotbarSlot(em, player)) tools = true; }
        return gearOrHand ? $"가방의 {tool}을(를) 가져올 핫바 칸이 없음 — 남은 핫바 칸이 손에 든 물품{(tools ? ", 장비(투구·갑옷·반지·방패 등), 다른 무기·도구" : "과 장비(투구·갑옷·반지·방패 등)")}뿐이라 맞바꾸지 않음(핫바 칸 하나를 비우면 됨)" : null;
    }
    private static int BagEmpty(DynamicBuffer<ContainedObjectsBuffer> buf, int end)
    {
        for (int i = 10; i < end; i++) if (buf[i].objectID == ObjectID.None) return i;
        return -1;
    }

    private static bool TryBestBagMining(World server, DynamicBuffer<ContainedObjectsBuffer> buf, int end, bool wall, int wallReduction, out MiningToolCandidate best)
    {
        best = default;
        bool found = false;
        for (int i = 10; i < end; i++)
        {
            if (TryReadMiningCandidate(server, buf, i, false, true, wall, out var cand)
                && (!found || AIHandCapabilities.IsBetterMining(AIMiningData.Bare, cand, best, wallReduction)))
            {
                best = cand;
                found = true;
            }
        }
        return found;
    }

    // Read only: the best carried wall-mining tool (hotbar 0-9 and the main bag; broken ones and sort carries left out) for a wall
    // of this reduction — the item, its slot and its mining bonus. Moves nothing. false: no carried mining tool. skip (id,
    // variation): items left out.
    internal static bool BestMiningFor(World server, Entity player, int wallReduction, out int slot, out ObjectID id, out int bonus, Func<ObjectID, int, bool> skip = null)
    {
        slot = -1; id = ObjectID.None; bonus = 0;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = MainEnd(em, player, buf.Length), held = HeldHotbarSlot(em, player);
        bool found = false;
        MiningToolCandidate best = default;
        for (int i = 0; i < end && i < buf.Length; i++)
        {
            if (TryReadMiningCandidate(server, buf, i, i == held, i >= 10, true, out var cand)
                && (skip == null || !skip(buf[i].objectID, buf[i].variation))
                && (!found || AIHandCapabilities.IsBetterMining(AIMiningData.Bare, cand, best, wallReduction)))
            {
                best = cand;
                found = true;
            }
        }
        if (!found) return false;
        slot = best.Slot; id = buf[best.Slot].objectID; bonus = best.MiningBonus;
        return true;
    }

    private static int BagTool(DynamicBuffer<ContainedObjectsBuffer> buf, int end, ObjectType type, bool wall = true)
    {
        for (int i = 10; i < end; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info != null && (type == ObjectType.MeleeWeapon ? AIHandCapabilities.IsWeapon(info.objectType.ToString()) : type == ObjectType.MiningPick ? AIHandCapabilities.MinesTarget(info.objectType.ToString(), buf[i].objectID.ToString(), wall) : info.objectType == type) && !PlayerController.ItemIsBroken(buf[i].objectData)) return i;
        }
        return -1;
    }

    // Read only: what the AI would hold to mine (forMining) or fight, and whether it can hold anything at all.
    // what = the tool's name or "맨손"; false with why when there is no tool and no hand slot can be made empty.
    internal static bool CanHold(World server, Entity player, bool forMining, out string what, out string why, bool wall = true, int wallReduction = -1, int keep = -1)
        => CanHoldAt(server, player, forMining, out what, out why, out _, wall, wallReduction, keep);
    // slot: the carried slot of what it would hold (-1: bare hands from a slot it empties, or none)
    internal static bool CanHoldAt(World server, Entity player, bool forMining, out string what, out string why, out int slot, bool wall = true, int wallReduction = -1, int keep = -1)
    {
        if (AIInventory.TryChosenHand(server, player, forMining, out int chosen, out what, out why, wall)) { slot = chosen; return chosen >= 0; }
        why = "";
        int s = ChooseSlot(server, player, forMining, out what, wall, wallReduction);
        slot = s;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return s >= 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = MainEnd(em, player, buf.Length);
        int pinnedMask = AIHotbarPinGame.ProtectedMask(server, player, buf);
        bool Room() => HotbarRoom(em, player, buf, keep) >= 0
            || AIHotbarPinGame.CanBorrowHotbarSlot(server, player, buf, keep, -1, HeldHotbarSlot(em, player), true);
        bool working = s >= 0 && buf[s].objectID != ObjectID.None && !PlayerController.ItemIsBroken(buf[s].objectData);
        if (working)
        {
            if (forMining
                && TryBestBagMining(server, buf, end, wall, wallReduction, out var bagCand)
                && Room()
                && (!TryReadMiningCandidate(server, buf, s, s == HeldHotbarSlot(em, player), false, wall, out var hotCand)
                    || AIHandCapabilities.IsBetterMining(AIMiningData.Bare, bagCand, hotCand, wallReduction)))
            { what = buf[bagCand.Slot].objectID.ToString(); slot = bagCand.Slot; }
            return true;
        }
        int bt = forMining
            ? (TryBestBagMining(server, buf, end, wall, wallReduction, out var bagOnly) ? bagOnly.Slot : -1)
            : BagTool(buf, end, ObjectType.MeleeWeapon, wall);
        if (bt >= 0 && (s >= 0 && ((pinnedMask & (1 << s)) == 0 || buf[s].objectID == buf[bt].objectID) || Room()))
        { what = buf[bt].objectID.ToString(); slot = bt; return true; }
        if (s >= 0) return true;   // a broken tool in the hotbar, or an empty hand slot (bare hands)
        slot = -1;
        if (PeekFreeHand(em, player, buf, end, out _, keep) >= 0) { what = "맨손"; return true; }
        what = "";
        if (bt >= 0) { string gearOnly = GearOnlyHotbar(em, player, buf, buf[bt].objectID.ToString(), keep); if (gearOnly != null) { why = gearOnly; return false; } }
        why = $"{(forMining ? "캐는 도구" : "무기")}가 없고 손 칸 10칸이 모두 차 있으며 가방에도 빈 칸이 없어 {(forMining ? "맨손으로도 캘" : "맨손으로도 칠")} 수 없음(가방이나 손 칸을 비우면 됨)";
        return false;
    }

    // Read only: the mining tool the hand would take to mine (CanHoldAt's slot): its item and variation (None: bare hands), whether
    // the hand holds it now, whether it is broken (a broken one mines as bare hands), and the member's lasting mining bonus
    // (AIBasePlan.LastingMining: skill · talents · worn gear, not timed buffs, not the hand's item). false: nothing can be held.
    internal static bool PlannedMiningTool(World server, Entity player, bool wall, out string tool, out ObjectID id, out int variation, out bool held, out bool broken, out int lasting)
    {
        id = ObjectID.None; variation = 0; held = false; broken = false;
        lasting = AIBasePlan.LastingMining(server, player);
        bool can = CanHoldAt(server, player, true, out tool, out _, out int slot, wall);
        var em = server.EntityManager;
        if (!can || slot < 0 || !em.HasBuffer<ContainedObjectsBuffer>(player)) return can;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot >= buf.Length || buf[slot].objectID == ObjectID.None) return true;
        id = buf[slot].objectID; variation = buf[slot].variation;
        broken = PlayerController.ItemIsBroken(buf[slot].objectData);
        held = slot == HeldHotbarSlot(em, player);
        return true;
    }

    // Read only: whether an item lying on the ground could go into the bag (hotbar + bag, the extension included): an
    // empty slot, or a stack of the same stackable item (variation not known for a seen item: any stack of that id).
    // A full bag made "pick up the WoodMiningPick" the chosen option 28 times in a row, each walk ending at once with
    // nothing picked up (2026-11-04 막힘-멈춤-정리 2단계, test 2 with the bag full).
    internal static bool BagHasRoomFor(World server, Entity player, ObjectID id)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return true;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = MainEnd(em, player, buf.Length);
        ObjectInfo info = PugDatabase.GetObjectInfo(id, 0);
        bool stackable = info != null && info.isStackable;
        for (int i = 0; i < end; i++)
        {
            if (buf[i].objectID == ObjectID.None) return true;
            if (stackable && buf[i].objectID == id) return true;
        }
        return false;
    }

    // 채집 손 규칙 Q2 (handrule-design 1-2): the empty slots of the main inventory — the same range as BagHasRoomFor (0 ..
    // MainEnd: the hotbar and the bag; BagEmpty below counts from 10). -1 without an inventory. Read only.
    internal static int BagEmptySlots(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = MainEnd(em, player, buf.Length), n = 0;
        for (int i = 0; i < end; i++) if (buf[i].objectID == ObjectID.None) n++;
        return n;
    }

    // The slot to mine with, moving items as a player would: best mining tool in hotbar or bag (swapping into a free/non-tool/non-kept
    // hotbar slot when the bag tool beats the hotbar tool), else a broken pick or empty hand slot, else freeing a hand slot.
    internal static int HandSlot(World server, Entity player, bool forMining, out string what, out string swap, bool bareBeforeBroken = false, bool wall = true, int wallReduction = -1, int keep = -1)
    {
        swap = "";
        if (AIInventory.TryChosenHand(server, player, forMining, out int chosen, out what, out string chosenWhy, wall)) { swap = chosenWhy; return chosen; }
        string beamNote = !wall && chosenWhy == AIHandCapabilities.BeamNotForTarget(what) ? chosenWhy : "";
        int slot = DefaultHandSlot(server, player, forMining, out what, out swap, bareBeforeBroken, wall, wallReduction, keep);
        if (beamNote != "") swap = swap == "" ? beamNote : beamNote + "; " + swap;
        return slot;
    }
    // HandSlot without a chosen hand record (or with one that does not serve this target).
    private static int DefaultHandSlot(World server, Entity player, bool forMining, out string what, out string swap, bool bareBeforeBroken, bool wall, int wallReduction = -1, int keep = -1, int selectedBagSlot = -1)
    {
        swap = "";
        if (forMining && bareBeforeBroken) return PickupHandSlot(server, player, out what, out swap);
        if (!forMining) return WeaponSlotForAttack(server, player, out what, out swap, keep);
        what = "맨손";
        int s = selectedBagSlot >= 0 ? -1 : ChooseSlot(server, player, true, out what, wall, wallReduction);
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return s;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int end = MainEnd(em, player, buf.Length);
        if (selectedBagSlot >= 0 && (selectedBagSlot < 10 || selectedBagSlot >= end)) return -1;
        bool hotPick = s >= 0 && buf[s].objectID != ObjectID.None;
        bool hotWorking = hotPick && !PlayerController.ItemIsBroken(buf[s].objectData);
        MiningToolCandidate bagCand = default;
        bool hasBag = selectedBagSlot >= 0 || TryBestBagMining(server, buf, end, wall, wallReduction, out bagCand);
        if (hotWorking)
        {
            bool bagBeats = hasBag
                && (!TryReadMiningCandidate(server, buf, s, s == HeldHotbarSlot(em, player), false, wall, out var hotCand)
                    || AIHandCapabilities.IsBetterMining(AIMiningData.Bare, bagCand, hotCand, wallReduction));
            if (!bagBeats) return s;
        }
        if (hasBag)
        {
            int bag = selectedBagSlot >= 0 ? selectedBagSlot : bagCand.Slot;
            int pinnedMask = AIHotbarPinGame.ProtectedMask(server, player, buf);
            int hot = !hotWorking && hotPick && ((pinnedMask & (1 << s)) == 0 || buf[s].objectID == buf[bag].objectID)
                ? s : HotbarRoom(em, player, buf, keep);
            if (hot < 0 && AIHotbarPinGame.TryBorrowHotbarSlot(server, player, buf, bag, keep, -1,
                HeldHotbarSlot(em, player), true, "mining", out int borrowed))
            {
                what = buf[borrowed].objectID.ToString();
                swap = $"borrowed hotbar slot {borrowed} for {what}";
                return borrowed;
            }
            if (hot >= 0)
            {
                var a = buf[hot]; var b = buf[bag];
                AIQuickStack.SwapSlots(em, player, buf, hot, bag);
                AIMaintenance.NoteSwap(hot, a, bag, b);
                what = b.objectID.ToString();
                swap = $"swapped {b.objectID} from bag slot {bag} into hotbar slot {hot} (moved {(a.objectID == ObjectID.None ? "nothing" : a.objectID.ToString())} to slot {bag})";
                AIPlayerSpikeMod.Log($"BODY: pick for mining: {swap}");
                return hot;
            }
            if (hotWorking) return s;
        }
        if (s >= 0) return s;
        return FreeHand(em, player, buf, end, out what, out swap, keep);
    }

    // 단계 3 review S3, picking a placed object up: a working pick (moved from the bag as HandSlot does), else the empty
    // hand, a broken pick only when no hand slot can be made empty (AIBaseGuard.PickupHoldChoice)
    private static int PickupHandSlot(World server, Entity player, out string what, out string swap)
    {
        swap = "";
        int s = ChooseSlot(server, player, true, out what, false);   // 실기결함 1: an object is hit with a pick, not a beam
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return s;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = MainEnd(em, player, buf.Length);
        bool working = s >= 0 && buf[s].objectID != ObjectID.None && !PlayerController.ItemIsBroken(buf[s].objectData);
        bool brokenHot = s >= 0 && buf[s].objectID != ObjectID.None && !working;
        if (!working && BagTool(buf, end, ObjectType.MiningPick, false) >= 0) return DefaultHandSlot(server, player, true, out what, out swap, false, false);   // a working pick from the bag (HandSlot says the beam note once)
        int empty = -1; for (int i = 0; i < 10 && i < buf.Length; i++) if (buf[i].objectID == ObjectID.None) { empty = i; break; }
        bool canFree = BagEmpty(buf, end) >= 0;
        string brokenName = brokenHot ? what : "";
        switch (AIBaseGuard.PickupHoldChoice(working, empty >= 0, canFree, brokenHot))
        {
            case AIBaseGuard.PickupHold.WorkingPick: return s;
            case AIBaseGuard.PickupHold.EmptyHand: what = "맨손"; return empty;
            case AIBaseGuard.PickupHold.FreeHand:
            {
                int h = FreeHand(em, player, em.GetBuffer<ContainedObjectsBuffer>(player), end, out what, out swap);
                if (h >= 0 || !brokenHot) return h;
                what = brokenName; return s;
            }
            case AIBaseGuard.PickupHold.BrokenPick: return s;
        }
        return -1;
    }

    internal static int SingleHitHand(World server, Entity player)
    {
        var em = server.EntityManager;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int end = MainEnd(em, player, buf.Length), empty = -1;
        for (int i = 0; i < end; i++)
        {
            var obj = buf[i];
            if (obj.objectID == ObjectID.None)
            {
                if (i < 10 && empty < 0) empty = i;
                continue;
            }
            var type = PugDatabase.GetObjectInfo(obj.objectID, obj.variation)?.objectType;
            if (type != ObjectType.MiningPick && type != ObjectType.DrillTool || PlayerController.ItemIsBroken(obj.objectData)) continue;
            if (i < 10) return i;
            return DefaultHandSlot(server, player, true, out _, out _, false, false, selectedBagSlot: i);
        }
        return empty >= 0 ? empty : FreeHand(em, player, buf, end, out _, out _);
    }

    // Read-only lookup matching FreeHand: finds a swappable hotbar slot and an empty bag slot without moving items.
    internal static int PeekFreeHand(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int end, out int bagSlot, int keep = -1)
    {
        bagSlot = BagEmpty(buf, end);
        if (bagSlot < 0) return -1;
        int pinnedMask = AIHotbarPinGame.ProtectedMask(em.World, player, buf);
        int hot = AIHandCapabilities.LastSwapTarget(buf.Length, i => SwapTarget(em, player, buf, i, pinnedMask, keep));
        return hot >= 0 || pinnedMask == 0 ? hot : AIHotbarPinGame.BorrowSlot(em.World, player, buf, keep, -1, HeldHotbarSlot(em, player), false);
    }

    // A hotbar item (not a pick or weapon) into an empty bag slot, so an empty hand slot exists (bare hands).
    internal static int FreeHand(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int end, out string what, out string swap, int keep = -1)
    {
        what = "맨손"; swap = "";
        int h = PeekFreeHand(em, player, buf, end, out int j, keep);   // V6 6: not the held item, not gear; farmfix R3: not the kept slot
        if (j < 0 || h < 0) return -1;
        var a = buf[h];
        if (AIHotbarPinGame.IsSlotProtected(em.World, player, h))
        {
            if (!AIHotbarPinGame.TryBorrowHotbarSlot(em.World, player, buf, j, keep, -1,
                HeldHotbarSlot(em, player), false, "free-hand", out h)) return -1;
        }
        else AIQuickStack.SwapSlots(em, player, buf, h, j);
        swap = $"moved {a.objectID} x{a.amount} from hotbar slot {h} into bag slot {j} for an empty hand";
        AIPlayerSpikeMod.Log($"BODY: {swap}");
        return h;
    }

    // For fighting (user decision 2026-11-04: never fight bare-handed when a weapon is in the bag): a melee weapon in
    // the hotbar (slots 0-9) is used as is; a weapon only in the bag is swapped into the hotbar (an empty hotbar slot,
    // else the last hotbar slot that holds neither a pick nor a weapon), like a player dragging it there. Without any
    // weapon: an empty hotbar slot (bare hands), or -1.
    // farmfix R3: keep = a hotbar slot never moved to make room (FarmSkill keeps its hoe), -1 = none
    internal static int WeaponSlotForAttack(World server, Entity player, out string what, out string swap, int keep = -1)
    {
        swap = "";
        if (AIInventory.TryChosenHand(server, player, false, out int chosen, out what, out string chosenWhy)) { swap = chosenWhy; return chosen; }
        int s = ChooseSlot(server, player, false, out what);
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return s;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        bool hotWeapon = s >= 0 && s < buf.Length && buf[s].objectID != ObjectID.None;
        bool hotBroken = hotWeapon && PlayerController.ItemIsBroken(buf[s].objectData);
        if (hotWeapon && !hotBroken) return s; // a working weapon in the hotbar
        int bag = -1;
        for (int i = 10; i < buf.Length; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || !AIHandCapabilities.IsWeapon(info.objectType.ToString())) continue;
            bool br = PlayerController.ItemIsBroken(buf[i].objectData);
            if (!br) { bag = i; break; }
            if (bag < 0 && !hotWeapon) bag = i;   // a broken one only when the hotbar has no weapon at all
        }
        if (bag < 0) return s >= 0 ? s : FreeHand(em, player, buf, MainEnd(em, player, buf.Length), out what, out swap, keep);   // no weapon, no empty hand slot: bare hands after moving a hotbar item into the bag
        int pinnedMask = AIHotbarPinGame.ProtectedMask(server, player, buf);
        int hot = hotBroken && ((pinnedMask & (1 << s)) == 0 || buf[s].objectID == buf[bag].objectID)
            ? s : HotbarRoom(em, player, buf, keep);
        if (hot < 0 && AIHotbarPinGame.TryBorrowHotbarSlot(server, player, buf, bag, keep, -1,
            HeldHotbarSlot(em, player), true, "weapon-attack", out int borrowed))
        {
            what = buf[borrowed].objectID.ToString();
            swap = $"borrowed hotbar slot {borrowed} for {what}";
            return borrowed;
        }
        if (hot < 0) { swap = GearOnlyHotbar(em, player, buf, buf[bag].objectID.ToString(), keep) ?? ""; return s; }
        var a = buf[hot]; var b = buf[bag];
        AIQuickStack.SwapSlots(em, player, buf, hot, bag);
        AIMaintenance.NoteSwap(hot, a, bag, b);
        what = b.objectID.ToString();
        swap = $"swapped {b.objectID} from bag slot {bag} into hotbar slot {hot} (moved {(a.objectID == ObjectID.None ? "nothing" : a.objectID.ToString())} to slot {bag})";
        AIPlayerSpikeMod.Log($"SKILL 공격: {swap}");
        return hot;
    }

    // Finds a working melee weapon in hotbar or bag (swapping into hotbar only when execute is true, respecting keep).
    private static bool TryMeleeObjectSlot(World server, Entity player, bool execute, out int slot, out string what, out string meleeSwap, int keep = -1)
    {
        slot = -1; what = ""; meleeSwap = "";
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, !execute);
        int end = MainEnd(em, player, buf.Length);
        int hotEnd = math.min(10, end);
        for (int i = 0; i < hotEnd; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None || PlayerController.ItemIsBroken(buf[i].objectData)) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            if (info != null && info.objectType == ObjectType.MeleeWeapon)
            {
                slot = i; what = id.ToString();
                return true;
            }
        }
        int bag = -1;
        for (int i = 10; i < end; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None || PlayerController.ItemIsBroken(buf[i].objectData)) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            if (info != null && info.objectType == ObjectType.MeleeWeapon) { bag = i; break; }
        }
        if (bag < 0) return false;
        int hot = HotbarRoom(em, player, buf, keep);
        if (hot < 0)
        {
            int held = HeldHotbarSlot(em, player);
            if (!AIHotbarPinGame.CanBorrowHotbarSlot(server, player, buf, keep, -1, held, true)) return false;
            if (execute)
            {
                if (!AIHotbarPinGame.TryBorrowHotbarSlot(server, player, buf, bag, keep, -1, held, true, "melee", out slot)) return false;
                what = buf[slot].objectID.ToString();
                meleeSwap = $"borrowed hotbar slot {slot} for {what}";
                return true;
            }
        }
        if (!execute)
        {
            slot = bag; what = buf[bag].objectID.ToString();
            return true;
        }
        var a = buf[hot]; var b = buf[bag];
        AIQuickStack.SwapSlots(em, player, buf, hot, bag);
        AIMaintenance.NoteSwap(hot, a, bag, b);
        what = b.objectID.ToString();
        meleeSwap = $"swapped {b.objectID} from bag slot {bag} into hotbar slot {hot} (moved {(a.objectID == ObjectID.None ? "nothing" : a.objectID.ToString())} to slot {bag})";
        AIPlayerSpikeMod.Log($"BODY: melee for object hit: {meleeSwap}");
        slot = hot;
        return true;
    }

    // Read-only check matching WeaponSlotForAttack: returns true when the attack weapon that would be chosen is a non-melee weapon.
    private static bool TryAttackNonMelee(World server, Entity player, out string nonMelee, out ObjectID nonMeleeId)
    {
        nonMelee = ""; nonMeleeId = ObjectID.None;
        if (AIInventory.TryChosenHand(server, player, false, out int chosen, out string cw, out _))
        {
            if (chosen < 0) return false;
            var cid = SlotItem(server, player, chosen, out _);
            if (!IsNonMeleeWeapon(cid)) return false;
            nonMelee = cw; nonMeleeId = cid;
            return true;
        }
        int s = ChooseSlot(server, player, false, out string sw);
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = MainEnd(em, player, buf.Length);
        bool hotWeapon = s >= 0 && s < buf.Length && buf[s].objectID != ObjectID.None;
        bool hotBroken = hotWeapon && PlayerController.ItemIsBroken(buf[s].objectData);
        if (hotWeapon && !hotBroken)
        {
            var id = buf[s].objectID;
            if (!IsNonMeleeWeapon(id)) return false;
            nonMelee = sw; nonMeleeId = id;
            return true;
        }
        int bag = -1;
        for (int i = 10; i < end; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || !AIHandCapabilities.IsWeapon(info.objectType.ToString())) continue;
            bool br = PlayerController.ItemIsBroken(buf[i].objectData);
            if (!br) { bag = i; break; }
            if (bag < 0 && !hotWeapon) bag = i;
        }
        if (bag >= 0)
        {
            var id = buf[bag].objectID;
            if (!IsNonMeleeWeapon(id)) return false;
            nonMelee = id.ToString(); nonMeleeId = id;
            return true;
        }
        if (hotWeapon)
        {
            var id = buf[s].objectID;
            if (!IsNonMeleeWeapon(id)) return false;
            nonMelee = sw; nonMeleeId = id;
            return true;
        }
        return false;
    }

    // Selects the hand used to hit a non-wall object (crate, crop): uses the attack weapon unless it is a non-melee weapon
    // (beam or ranged), in which case it prefers a working melee weapon, then falls back to a non-beam mining tool or bare hands.
    internal static int ObjectHitSlot(World server, Entity player, out string what, out string swap, out string beamFact, int keep = -1)
    {
        beamFact = "";
        swap = "";
        if (!TryAttackNonMelee(server, player, out string nonMelee, out ObjectID nonMeleeId))
            return WeaponSlotForAttack(server, player, out what, out swap, keep);
        if (TryMeleeObjectSlot(server, player, true, out int meleeSlot, out string meleeWhat, out string meleeSwap, keep))
        {
            what = meleeWhat;
            swap = meleeSwap;
            beamFact = IsBeamWeapon(nonMeleeId) ? AIHandCapabilities.BeamObjectText(nonMelee, what) : AIHandCapabilities.NonMeleeObjectText(nonMelee, what);
            return meleeSlot;
        }
        int s = HandSlot(server, player, true, out what, out string pickSwap, wall: false, keep: keep);
        swap = pickSwap;
        beamFact = IsBeamWeapon(nonMeleeId) ? AIHandCapabilities.BeamObjectText(nonMelee, s >= 0 ? what : "") : AIHandCapabilities.NonMeleeObjectText(nonMelee, s >= 0 ? what : "");
        return s;
    }
    // Read only (as CanHold): whether ObjectHitSlot finds a hand; what = the hand it would take.
    internal static bool CanHitObject(World server, Entity player, out string what, out string why)
    {
        if (!TryAttackNonMelee(server, player, out _, out _))
            return CanHold(server, player, false, out what, out why);
        if (TryMeleeObjectSlot(server, player, false, out _, out what, out _)) { why = ""; return true; }
        return CanHold(server, player, true, out what, out why, wall: false);
    }

    // The first melee weapon anywhere in the inventory (for candidate descriptions), None if none.
    internal static ObjectID FindWeapon(World server, Entity player) => FindWeapon(server, player, out _);

    // The melee weapon the attack skill will use: a working one first, else a broken one (durability 0,
    // PlayerController.ItemIsBroken). broken = only broken ones in the inventory.
    internal static ObjectID FindWeapon(World server, Entity player, out bool broken)
    {
        broken = false;
        if (AIInventory.TryChosenHand(server, player, false, out int chosen, out _, out _)) return SlotItem(server, player, chosen, out broken);
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return ObjectID.None;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        ObjectID brokenOne = ObjectID.None;
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || !AIHandCapabilities.IsWeapon(info.objectType.ToString())) continue;
            if (!PlayerController.ItemIsBroken(buf[i].objectData)) return buf[i].objectID;
            if (brokenOne == ObjectID.None) brokenOne = buf[i].objectID;
        }
        broken = brokenOne != ObjectID.None;
        return brokenOne;
    }

    // What a slot holds now (None: empty or no such slot) and whether it is broken (durability 0).
    // 가방상자 실기결함 1: a beam weapon (its ray passes over roots and objects; AIHandCapabilities.MinesTarget)
    internal static bool IsBeamWeapon(ObjectID id) { if (id == ObjectID.None) return false; var info = PugDatabase.GetObjectInfo(id, 0); return info != null && info.objectType == ObjectType.BeamWeapon; }
    internal static bool IsNonMeleeWeapon(ObjectID id)
    {
        if (id == ObjectID.None) return false;
        var info = PugDatabase.GetObjectInfo(id, 0);
        return info != null && AIHandCapabilities.IsDistanceWeapon(info.objectType.ToString());
    }
    internal static ObjectID SlotItem(World server, Entity player, int slot, out bool broken)
    {
        broken = false;
        var em = server.EntityManager;
        if (slot < 0 || !em.HasBuffer<ContainedObjectsBuffer>(player)) return ObjectID.None;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot >= buf.Length) return ObjectID.None;
        broken = buf[slot].objectID != ObjectID.None && PlayerController.ItemIsBroken(buf[slot].objectData);
        return buf[slot].objectID;
    }

    internal static void FillInventoryCounts(World server, Entity player, Dictionary<ObjectID, int> dst)
    {
        dst.Clear();
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        for (int i = 0; i < buf.Length; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            int n = info != null && !info.isStackable ? 1 : buf[i].amount;
            dst.TryGetValue(id, out int c);
            dst[id] = c + n;
        }
    }

    internal static Dictionary<ObjectID, int> InventoryCounts(World server, Entity player)
    {
        var d = new Dictionary<ObjectID, int>();
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return d;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        for (int i = 0; i < buf.Length; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            int n = info != null && !info.isStackable ? 1 : buf[i].amount;
            d.TryGetValue(id, out int c);
            d[id] = c + n;
        }
        return d;
    }

    // N8 (재실기 2026-11-09): the main inventory only (AIInventory.MainStart..MainEnd: hotbar + bag), the same slots the
    // store / take / craft / eat actions use — the input's 가방 line and the upper report's me.bag
    internal static Dictionary<ObjectID, int> MainCounts(World server, Entity player)
    {
        var d = new Dictionary<ObjectID, int>();
        for (int i = AIInventory.MainStart(server, player); i < AIInventory.MainEnd(server, player); i++)
        {
            if (!AIInventory.Read(server, player, i, out var item) || item.objectID == ObjectID.None) continue;
            d.TryGetValue(item.objectID, out int c);
            d[item.objectID] = c + AIInventory.Quantity(item);
        }
        return d;
    }

    // Read-only count of empty and total slots in the main bag range (AIInventory.MainStart..MainEnd).
    internal static (int free, int total) MainBagSlots(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return (0, 0);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int start = math.max(0, math.min(AIInventory.MainStart(server, player), buf.Length));
        int end = math.max(0, math.min(AIInventory.MainEnd(server, player), buf.Length));
        if (end <= start) return (0, 0);
        int free = 0;
        for (int i = start; i < end; i++)
            if (buf[i].objectID == ObjectID.None) free++;
        return (free, end - start);
    }

    // N8: things in the other slots that are neither worn gear (the 착용 line says those) nor a pouch's (counted there),
    // e.g. what the test command give put past the bag: (item, count, slot)
    internal static List<(string item, int count, int slot)> OutsideMain(World server, Entity player)
    {
        var l = new List<(string, int, int)>();
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return l;
        int len = em.GetBuffer<ContainedObjectsBuffer>(player, true).Length;
        var ofSets = new HashSet<int>();   // the slots of a preset that holds a gear set
        foreach (var g in AIInventory.SlotsFor(server, player, SlotAct.WearSet)) if (AIGearSets.HasSet(g.preset)) ofSets.Add(g.slot);
        for (int i = 0; i < len; i++)
        {
            if (AIInventory.IsMain(server, player, i) || !AIInventory.Read(server, player, i, out var item) || item.objectID == ObjectID.None) continue;
            if (AIInventory.Can(server, player, i, SlotAct.Wear) || AIInventory.IsPouch(server, player, i)) continue;
            if (ofSets.Contains(i)) continue;
            l.Add((item.objectID.ToString(), AIInventory.Quantity(item), i));
        }
        return l;
    }

    internal static string InventoryDiff(Dictionary<ObjectID, int> before, Dictionary<ObjectID, int> after)
    {
        var parts = new List<string>();
        foreach (var kv in after)
        {
            before.TryGetValue(kv.Key, out int b);
            if (kv.Value != b) parts.Add($"{kv.Key} {(kv.Value - b > 0 ? "+" : "")}{kv.Value - b}");
        }
        foreach (var kv in before)
        {
            if (!after.ContainsKey(kv.Key)) parts.Add($"{kv.Key} -{kv.Value}");
        }
        return parts.Count == 0 ? "변화 없음" : string.Join(", ", parts);
    }

    internal static float2 DirTo(float3 from, float2 to)
    {
        float2 d = to - from.xz;
        return math.lengthsq(d) > 1e-6f ? math.normalize(d) : float2.zero;
    }
}
