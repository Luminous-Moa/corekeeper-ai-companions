// AIBasePlanPlace — 기지 설계 ①단계 B9 (설계 2026-11-15-기지설계-1단계 design.md 2.3 · 4.1 · 6.1 · 6.3 · 9장 B9 줄): placing a base item
// (a crafting station, a chest, a cooking pot) inside the main base on the base design's slots — the hook in AIPlaceSpot.Candidates
// (the station of a craft AIBrain.Prep, the chest AIBase, the pot AICook) and the place goal (AIPlaceGoal: base · here · none · core ·
// farm · station: · chest: · pot: · plan:, 6.1 '장소별 표'). The design itself is read through AIBasePlan (its one game file).
//   off · outside   baseplan.off, not a base item, or the place outside the main base (InMain: the shared judgement AIShareBases.MainAt —
//                   S4's range with its moat, else within 20 of its point — the moat's water counts as base, no slot is on water): null,
//                   the options as before byte for byte
//   Place           the slot (Core Ordered: own item → generic same size → generic bigger) in reach: one place option on its anchor
//                   (AIPlaceSpot.ForTile), held for the member 60 s (2.3 G2: another member skips it)
//   Walk            the slot far: the walk to a stand beside it (role PlanSlotWalk, label WalkLabel) — only a way with no wall to
//                   break, found by the walk-only search (6.1: inside the base, 벽 뚫기 0 walkOnly; review-b9 꼭 3); none: the slot left
//                   out 3 min for the member, the next one (6.3). A slot in reach that cannot take the item now: left out 3 min too
//                   (review-b9 확인 6). A member outside the main base: as before — it walks back first (review-b9 꼭 2; a place goal
//                   for the base: LastWalkBack, no old spot on the way, review-b9-fix 확인 D); a member holding a free slot counts as in
//                   the base for every hook (its walk to a slot past 20 tiles, review-b9 확인 5 · review-b9-fix 꼭 1). The walk itself
//                   keeps to walk-only ways (TunnelSkill.WalkOnly, review-b9-fix 꼭 2). Busy stops counted on their slots: the third in a
//                   row → bad (review-b9-fix 확인 B)
//   Wait · Stop     no design and the first one on its way (2 min; not while claude is down, review-b9 꼭 4), no slot (3 min: the
//                   S-slot written in the record, recorded only — P3 is B13; review-b9 꼭 1 H6), slots of the size there but none usable
//                   now (busy: 3 min, no widening words), stuck or claude down (Hold) → no option; the ① rules read it (ScriptFacts:
//                   PlanWait — wait in the step, not blocked; PlanStop — blocked with the words) and the 'no spot' sentence carries it for
//                   the decision model. A new design: the holds, left-outs and refusals of the old one gone (review-b9 좋음 11)
//   3판 2.4          the first design's wait is 3 min a world · base point · design generation (its line said once by the first member
//                   who waits); no design and none coming, the wait over, a failed design, no slot of the size (at once), busy 3 min,
//                   stuck · claude down → Defer: the step ends blocked (the planner plans again), the item out of the member's can_do.place
//                   (PlanDefers: back when it is placed, a usable slot comes — a design taken, seen by the hook or can_do; a slot freed —
//                   20 min; busy: its slots' holds end); no slot: its line once a world · slot key. A base item made ready outside the main
//                   base while a design is there or coming: deferred too — back when the member is in the main base, and till then the
//                   crafts whose way is placing it are held in the craft check (검수 중요 2, A안)
//   NotePlaced      PlaceSkill saw the item placed: the slot there placed (placed_by the member), the hold let go, the record saved
//   Refused         the game refused the slot's anchor (3 presses): a third refusal → bad (2.2 'bad: 칸 탓 실패 3번')
// Player.log lines start with "BASEPLAN place".
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIBasePlanPlace
{
    public const string WalkLabel = "기지 설계 계획 자리";
    /// <summary>
    /// review-b9-fix 확인 D: the last Options call (null back) was for a place in the main base with the member outside — the place goal
    /// walks it back into the area (AreaGo) and offers no spot of the old rules on the way. Reset by every Options call.
    /// </summary>
    public static bool LastWalkBack { get; private set; }
    static readonly PlanSlotHolds _holds = new PlanSlotHolds();
    static string _world;
    static readonly Dictionary<string, (string key, long since)> _wait = new Dictionary<string, (string key, long since)>(StringComparer.Ordinal);
    static readonly Dictionary<string, (int rev, float at, string wait, string stop)> _note = new Dictionary<string, (int rev, float at, string wait, string stop)>(StringComparer.Ordinal);
    static readonly Dictionary<string, int> _refused = new Dictionary<string, int>(StringComparer.Ordinal);
    static readonly Dictionary<string, string> _logged = new Dictionary<string, string>(StringComparer.Ordinal);
    static readonly Dictionary<string, (string key, float at, bool digging)> _waitKey = new Dictionary<string, (string key, float at, bool digging)>(StringComparer.Ordinal);
    static readonly PlanDefers _defers = new PlanDefers();                                        // 3판 2.4-4
    static readonly Dictionary<string, long> _firstSince = new Dictionary<string, long>(StringComparer.Ordinal);   // 3판 N6b: generation key → its first wait's start
    static readonly HashSet<string> _firstSaid = new HashSet<string>(StringComparer.Ordinal);                        // … its line said
    static readonly HashSet<string> _slotOpenNotified = new HashSet<string>(StringComparer.Ordinal);                 // dedup key per design/slot open event
    static object _slotOpenDesign;
    static int _slotOpenJudgeId;
    static long NowMs => (long)(Time.realtimeSinceStartup * 1000.0);
    static string Me => AIAgent.Cur?.Name ?? "";

    /// <summary>A base item (2.3 · 6.1): a crafting station, a chest or a cooking pot — and the repair station while firstrepair is on.</summary>
    // 수리대 챙기기 고침 (합본 ⑪ 실기): the repair station has no recipe (not IsCraftStation) — left out here, the hook returned null at once
    // and S1 · S2 (its named slot) were never reached. firstrepair.off: not a base item, as before
    public static bool BaseItem(World server, ObjectID id) => id != ObjectID.None && (AIBase.IsChestItem(server, id) || AICook.IsPotItem(server, id) || AIPlaceGoal.IsCraftStation(server, id) || AISmelt.IsProcessStation(server, id) || AIPlaceGoal.IsPowerSourceFacility(server, id) || (id == AIFirstRepair.Station && AIFirstRepair.On));

    // Distinguishes live occupancy of an existing plan slot (includes all shared base facilities) from BaseItem routing eligibility.
    internal static bool SlotOccupantItem(World server, ObjectID id)
        => id != ObjectID.None && (BaseItem(server, id) || AIPlaceGoal.IsSharedBaseFacility(server, id));

    static IList<(int x, int y)> NearSlotsFor(World server, ObjectID item, IList<BasePlanSlot> slots)
    {
        var repair = AIFirstRepair.NearSlots(item, slots);
        if (repair != null && repair.Count > 0) return repair;
        if (slots == null || !AIFacilityRules.NearElectricalAnchor(AIPlaceGoal.IsPowerSourceFacility(server, item), AIPlaceGoal.RequiresElectricity(server, item))) return null;
        var anchors = AIFacilityRules.ElectricalNearSlots(slots, name => Enum.TryParse(name, out ObjectID sid) && sid != ObjectID.None && AIFacilityRules.NearElectricalAnchor(AIPlaceGoal.IsPowerSourceFacility(server, sid), AIPlaceGoal.RequiresElectricity(server, sid)));
        return anchors.Count > 0 ? anchors : null;
    }

    /// <summary>The walk or root-clearing step to a design slot (role PlanSlotWalk).</summary>
    public static bool IsWalk(AICandidate c) => c != null && (c.kind == "dig" || c.kind == "root") && c.targetLabel == WalkLabel && c.itemId != ObjectID.None;

    // a new world: nothing held, waited or noted carries over (slot ids are the world's design's)
    static void Fresh()
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        if (w == _world) return;
        ResetState(w);
    }

    // Clears per-session placement holds, deferrals, and slot-open dedup state on world exit, toggle, clear, or reload.
    public static void ResetSession() => ResetState(null);

    static void ResetState(string world)
    {
        _world = world; _holds.Clear(); _wait.Clear(); _note.Clear(); _refused.Clear(); _logged.Clear(); _waitKey.Clear(); _defers.Clear(); _firstSince.Clear(); _firstSaid.Clear(); _slotOpenNotified.Clear(); _slotOpenDesign = null; _slotOpenJudgeId = 0;
    }

    /// <summary>
    /// The hook (6.1): the options for placing item, or null — as before (off, not a base item, outside the main base, no design and
    /// none coming, the first design's 2 min over). at: the place the item is for (a place goal's target); null: where the member
    /// stands. onlyId: a plan: place's slot. reachR: the target's arrive radius (a member within it has arrived, review-b9-fix2 확인 2).
    /// An empty list: no option now (none says why: wait or stop).
    /// </summary>
    public static List<AICandidate> Options(World server, Entity player, ObjectID item, string head, string why, bool progress, bool toBlocks, out string none, int2? at = null, string onlyId = null, float reachR = 0f)
    {
        none = null; LastWalkBack = false;
        if (!AIBasePlan.On) return null;   // baseplan.off: as before, nothing read
        string member = Me;
        try
        {
            Fresh();
            if (!BaseItem(server, item)) return null;
            // 기지 설계 ②단계 N8 (4.6): the one carried for a move is not another placing's — none left in the bag past it: no option now
            int carried = AIBasePlan.Carried(member, item.ToString());
            if (carried > 0) { AIBody.InventoryCounts(server, player).TryGetValue(item, out int inBag); if (inBag <= carried) { none = $"{head}: {item}는 기지 정리로 옮기는 중"; return new List<AICandidate>(); } }
            // review-D 확인6: another member carries one of item for a move — no second one placed meanwhile (it waits for that move)
            else if (AIBasePlan.MovingNow(item.ToString(), member)) { none = $"{head}: 다른 멤버가 {item}를 기지 정리로 옮기는 중 — 기다림"; return new List<AICandidate>(); }
            float3 me = AIBody.Pos(server, player);
            int2 mine = AIBody.TileOf(me);
            long now = NowMs;
            var slots = AIBasePlan.PlanSlots(out bool pending, out int judge);
            if (slots != null && _holds.NewDesign(slots, judge)) { _refused.Clear(); _wait.Clear(); }   // review-b9 좋음 11: a new design — old holds, left-outs, busy counts, refusals gone (3판 2.2-8: a turn 2 keeps the holds)
            DesignSeen(slots, now);   // 3판 2.4-4: a design taken — the deferrals with a slot now end
            int2 size = AIPlaceSpot.SizeOf(item);
            // review-b9 꼭 2 · 확인 5 (HEAD): the place it is for (a place goal's target, else the member's tile) in the main base, and the
            // member in it too or holding a free slot of this item (its walk to a slot past 20 tiles; review-b9-fix2 좋음 7: this item's
            // slot only); outside: as before (walks back first)
            string heldId = _holds.HeldBy(member, now);
            bool holdsFree = AIBasePlanSlots.HoldsFree(slots, heldId, item.ToString(), size.x, size.y);
            bool memberIn = InMain(mine);
            if (memberIn) EnteredBase(member);   // 검수 중요 1: back in the main base — its outside deferrals end
            // review-b9-fix2 확인 2 (HEAD): a place goal's member within its target's arrive radius has arrived (the stand at the base's edge)
            bool atTarget = at != null && reachR > 0f && math.distance(me.xz, (float2)at.Value) <= reachR;
            // review-b9-fix 꼭 1 · 확인 D (HEAD): no target (craft · cook · chest) — the member in the base or holding a free slot; a target in
            // the base and the member outside — it walks back first (the place goal reads LastWalkBack), never the area's spots on the way
            var scope = AIBasePlanSlots.Scope(at != null, at != null && InMain(at.Value), memberIn, holdsFree, atTarget, slots != null || pending);
            if (scope == PlanScope.Defer)
            {
                // 3판 2.4-5 (사용자 결정 "추천대로"): made ready outside the main base while a design is there or coming — not placed there.
                // 검수 중요 2 (A안): the member goes on with other work; back in the main base the deferral ends (EnteredBase) and the item
                // goes on the design's slot; meanwhile the crafts whose way is placing it are held (CraftHeld)
                string outUse = AIBasePlan.PlaceUse(server, player, item);
                var od = new PlanPlaceAnswer { Act = PlanPlaceAct.Defer, Reason = PlanPlaceAnswer.Outside, Key = AIBasePlanSlots.Key(item.ToString(), size.x, size.y, outUse),
                    Why = AIBasePlanSlots.OutsideWhy(item.ToString()) };
                return Deferred(server, player, item, od, size, head, toBlocks, slots, now, null, null, out none);
            }
            if (scope == PlanScope.WalkBack && (slots != null || pending))
            {
                LastWalkBack = true; Clear(member);
                LogOnce(member + "|" + item, "walkback", $"BASEPLAN place {member}: {item} for a place in the main base — outside it: walks back first (then the design's slot)");
                return null;
            }
            if (scope != PlanScope.Hook) { Clear(member); return null; }
            var ask = new PlanPlaceAsk { On = true, BaseItem = true, InMainBase = true, HasPlan = slots != null, FirstPending = pending, Item = item.ToString(), W = size.x, H = size.y };
            ask.WaitedMs = Waited(member, item.ToString() + "|" + AIGoals.GoalRevision + "|" + (slots != null ? "slot" : "first"), now);   // the slot's wait (busy · digging)
            if (slots == null)
            {
                // 3판 N6b: the first design's wait — one clock a world · base point · design generation (not a goal's), its 3 min for all
                string gk = AIBasePlan.FirstWaitKey();
                if (pending && !_firstSince.ContainsKey(gk)) _firstSince[gk] = now;
                ask.WaitedMs = _firstSince.TryGetValue(gk, out long since) ? now - since : 0;
                ask.FirstOver = ask.WaitedMs >= AIBasePlanSlots.FirstWaitMs;
            }
            AIPlaceSpot.Spot spot = null; AICandidate walk = null;
            // TPC R1 (결함 후보 3): a placed slot near this member whose object is gone (taken away, picked up) is free again — read on the server
            if (slots != null)
                foreach (var s in slots)
                    if (s.State == BasePlanSlot.Placed && math.distance(me.xz, new float2(s.X, s.Y)) <= AIPlaceSpot.SearchR && !HasBaseItemAt(server, new int2(s.X, s.Y)))
                    { s.State = BasePlanSlot.Free; s.Seen = ""; s.PlacedBy = ""; s.Origin = ""; s.Moved = 0; AIBasePlan.SlotChanged($"{s.Id} ({s.X},{s.Y}) free again: its object is gone", freed: true); }   // 검수 중요 1: the deferrals with a slot now end
            string use = slots != null ? AIBasePlan.PlaceUse(server, player, item) : null;   // 3판 2.5: the row kind (a station), null a chest
            ask.Use = use ?? "";
            var dig = slots != null ? AIBasePlan.DigTodo() : null;   // 기지 넓히기 W2 (2.4): the slots on tiles still to dig are waited on, not picked
            var match = slots != null ? AIBasePlanSlots.MatchFor(server, slots, item.ToString(), size.x, size.y, use) : null;
   // review-B 확인1: a chest by its group, a station by its use (the near switch on)
            var tried = new List<string>();
            var accessBlocked = new HashSet<BasePlanSlot>();
            if (slots != null)
                foreach (var s in AIBasePlanSlots.Ordered(slots, item.ToString(), size.x, size.y, member, now, _holds, onlyId, use, dig: dig, match: match, near: NearSlotsFor(server, item, slots)))
                {
                    if (tried.Count >= 4) break;   // the ones tried are left out 3 min: the next build looks at the slots after them (review-b9 확인 6)
                    var anchor = new int2(s.X, s.Y);
                    float d = math.distance(me.xz, (float2)anchor);
                    if (d <= AIPlaceSpot.SearchR + 1f)
                    {
                        if (AIPlaceSpot.ForTile(server, player, item, anchor, false, null, null, out spot, out string note, out bool noStand)) { ask.Slot = s; ask.Near = true; break; }
                        spot = null;
                        if (noStand && TryBasePlaceRootCut(server, player, item, anchor, out int2 nearRoot, out _))
                        {
                            walk = RootCutCandidate(nearRoot, item, progress);
                            ask.Slot = s;
                            break;
                        }
                        if (noStand && AIBasePlan.DiggingAccess(s)) { accessBlocked.Add(s); continue; }
                        Seen(server, player, me, s, item);
                        if (s.State == BasePlanSlot.Free) _holds.NoWay(s.Id, member, now, slotSide: true, why: note);
                        tried.Add($"{s.Id}: {note}");
                        continue;
                    }
                    walk = Walk(server, player, item, s, d, head, why, progress, out string noWay);
                    if (walk != null) { ask.Slot = s; break; }
                    if (AIBasePlan.DiggingAccess(s)) { accessBlocked.Add(s); continue; }
                    _holds.NoWay(s.Id, member, now, why: noWay);   // 6.3: no way there (or only through walls) — this slot left out 3 min for this member (the member's cause: not counted toward bad)
                    tried.Add($"{s.Id}: {noWay}");
                }
            string key = AIBasePlanSlots.Key(item.ToString(), size.x, size.y, use);
            // review-b9 꼭 2 · 확인 6: free slots of the size there (held by others, left out, tried now) — busy, not an S-slot
            if (slots != null && ask.Slot == null) ask.SlotsBusy = AIBasePlanSlots.Ordered(slots, item.ToString(), size.x, size.y, member, now, null, onlyId, use, dig: dig, match: match).Count > 0;
            ask.NamedFailed = onlyId != null && tried.Count > 0 && ask.Slot == null && accessBlocked.Count == 0;
            // 기지 넓히기 W2 (2.4): no usable slot but one of the size on tiles an open dig job still digs — the widening is on its way: wait on the dig
            // (its 3 min starts again as the queue digs or seals), no busy count, no S-slot
            if (slots != null && ask.Slot == null && (accessBlocked.Count > 0 || dig != null && !ask.SlotsBusy))
            {
                var blocked = AIBasePlanSlots.Ordered(slots, item.ToString(), size.x, size.y, member, now, null, onlyId, use, match: match);
                if (blocked.Count > 0)
                {
                    var p = AIBasePlan.SlotDigProgress(blocked, accessBlocked);
                    ask.Digging = true; ask.SlotsBusy = false; ask.DigDug = p.dug; ask.DigAll = p.all;
                    ask.WaitedMs = _holds.DigWaited(member, item + "|" + AIGoals.GoalRevision + "|" + onlyId, p.progress, now);
                    _wait.Remove(member);
                }
            }
            if (!ask.Digging) _holds.ClearDigWait(member);
            if (slots != null && ask.Slot == null && !ask.SlotsBusy && !ask.Digging) { ask.HoldStop = AIBasePlan.PlaceStops(key, item.ToString(), out string hw); ask.HoldWhy = hw; }
            // review-b9 꼭 1 (H6): the S-slot recorded (brain.Stopped reads it: can_do.place leaves the item out while claude is down); a slot of the size again: dropped
            if (slots != null) AIBasePlan.NoteSlot(key, ask.Slot == null && !ask.SlotsBusy && !ask.Digging, ask.Digging);   // 기지 넓히기 W3: a new S-slot counted at once (P3); digging: no change
            if (slots != null && ask.Slot == null && !ask.SlotsBusy && !ask.Digging && !ask.HoldStop)
            {
                ask.NoSlotState = AIBasePlan.NoSlotStatus(out int waitMin);
                ask.CapWaitMin = waitMin;
            }
            var a = AIBasePlanSlots.Decide(ask);
            string triedText = tried.Count > 0 ? " (지금 못 쓰는 자리: " + string.Join("; ", tried) + ")" : "";
            switch (a.Act)
            {
                case PlanPlaceAct.Old:
                    Clear(member);
                    return null;
                case PlanPlaceAct.Defer:
                    if (a.Reason == PlanPlaceAnswer.Busy) BusyStopped(slots, item, size, member, now, now - ask.WaitedMs, onlyId, dig);
                    return Deferred(server, player, item, a, size, head, toBlocks, slots, now, triedText, a.Reason == PlanPlaceAnswer.Busy ? AIBasePlanSlots.BusyOn(slots, item.ToString(), size.x, size.y, member, now, _holds, onlyId, dig).ConvertAll(x => x.Id) : null, out none);
                case PlanPlaceAct.Place:
                {
                    var s = a.Slot;
                    _holds.Hold(s.Id, member, now); _holds.BusyReset(s.Id); _holds.ClearNoWay(s.Id, member); Clear(member);   // review-b9-fix 확인 B: it takes the item now — its busy count starts again
                    if (match != null && AIBasePlanSlots.CanUseSlot(s, item.ToString(), size.x, size.y, use, match, out _, out bool unpoweredPlace) && unpoweredPlace)
                        LogOnce(member + "|unpowered|" + item, s.Id, $"BASEPLAN place {member}: {item} → slot {s.Id} ({s.X},{s.Y}) 미통전 일반 자리 폴백({(match.HasPowerSource ? "재설계 2회 후 통전 자리 없음" : "기지 내 발전기 없음")})");
                    LogOnce(member + "|" + item, "place " + s.Id, $"BASEPLAN place {member}: {item} → slot {s.Id} ({s.X},{s.Y}) in reach{triedText}");
                    return new List<AICandidate> { new AICandidate
                    {
                        kind = "place", key = $"place:{item}@{s.X},{s.Y}", itemId = item, tile = new int2(s.X, s.Y), placeAt = true, placePlanSlot = true, progress = progress, placeStand = spot.stand,
                    } };
                }
                case PlanPlaceAct.Walk:
                    _holds.Hold(a.Slot.Id, member, now); _holds.ClearNoWay(a.Slot.Id, member); Clear(member);   // held on while the walk goes on (asked again each build)
                    if (match != null && AIBasePlanSlots.CanUseSlot(a.Slot, item.ToString(), size.x, size.y, use, match, out _, out bool unpoweredWalk) && unpoweredWalk)
                        LogOnce(member + "|unpowered|" + item, a.Slot.Id, $"BASEPLAN place {member}: {item} → slot {a.Slot.Id} ({a.Slot.X},{a.Slot.Y}) 미통전 일반 자리 폴백({(match.HasPowerSource ? "재설계 2회 후 통전 자리 없음" : "기지 내 발전기 없음")})");
                    LogOnce(member + "|" + item, "walk " + a.Slot.Id, $"BASEPLAN place {member}: {item} → slot {a.Slot.Id} ({a.Slot.X},{a.Slot.Y}) far — walk{triedText}");
                    return new List<AICandidate> { walk };
                default:   // Wait
                {
                    if (a.Key != "") _waitKey[member] = (a.Key, Time.realtimeSinceStartup, ask.Digging);
                    else _waitKey.Remove(member);
                    _note[member] = (AIGoals.GoalRevision, Time.realtimeSinceStartup, a.Why + triedText, "");
                    none = $"{head}: {a.Why}{triedText}";
                    if (toBlocks) AIPlaceSpot.NoteBlocked(player, none);
                    // 3판 N6b: the first design's wait said once a generation (the first member who waits); the others: the log line only
                    if (slots == null && _firstSaid.Add(AIBasePlan.FirstWaitKey())) AIPlanner.SayFor(AIAgent.Cur, AIBasePlanSlots.FirstWaitText(item.ToString()));
                    LogOnce(member + "|" + item, "wait " + (slots != null) + a.Key, $"BASEPLAN place {member}: {item} waits: {a.Why}{triedText}");
                    return new List<AICandidate>();
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: place hook failed (placed as before)", e); Clear(member); return null; }
    }

    // review-b9-fix 확인 B (HEAD): a busy stop (3 min over, slots there but none usable) counted once a wait on each slot that could not take
    // the item for its own cause (review-b9-fix2 확인 3: not a member's no way); the third in a row → bad (the S-slot way when no free slot of
    // the size is left). Not a slot another holds. The count itself is Core's (PlanSlotHolds.CountBusy, review-b9-fix2 좋음 4: tested).
    internal static bool ClaimPlacement(ObjectID item, int2 tile, World server = null)
    {
        Fresh();
        var slots = AIBasePlan.PlanSlots(out _, out _);
        if (slots == null) return false;
        if (_holds.NewDesign(slots)) { _refused.Clear(); _wait.Clear(); }
        var size = AIPlaceSpot.SizeOf(item);
        var now = NowMs;
        var member = Me;
        string use = AIBasePlanSlots.KindOf(item.ToString()) == "store" ? null : AIBasePlan.RowKindOf(item.ToString(), server);
        var match = AIBasePlanSlots.MatchFor(server, slots, item.ToString(), size.x, size.y, use);
        var slot = slots.Find(s => s.X == tile.x && s.Y == tile.y && s.State == BasePlanSlot.Free &&
            s.ForMove == "" && AIBasePlanSlots.CanUseSlot(s, item.ToString(), size.x, size.y, use, match, out _, out _));
        if (slot == null || _holds.HeldByOther(slot.Id, member, now)) return false;
        _holds.Hold(slot.Id, member, now);
        return true;
    }

    static void BusyStopped(List<BasePlanSlot> slots, ObjectID item, int2 size, string member, long now, long waitSince, string onlyId, HashSet<(int x, int y)> dig)
    {
        foreach (var (s, n) in _holds.CountBusy(slots, item.ToString(), size.x, size.y, member, now, waitSince, onlyId, dig))
        {
            AIPlayerSpikeMod.Log($"BASEPLAN place {member}: slot {s.Id} ({s.X},{s.Y}) could not take {item} — busy stop {n}/{PlanSlotHolds.BusyBadAfter}");
            if (s.State == BasePlanSlot.Bad) AIBasePlan.SlotChanged($"{s.Id} ({s.X},{s.Y}) bad: it could not take {item} {PlanSlotHolds.BusyBadAfter} times in a row ({member})");
        }
    }

    // 3판 2.4-4: a deferral — the step blocked with its why (the planner plans again: goal_stalled), the item out of the member's
    // can_do.place till it comes back (PlanDefers), the no-slot line once a world · slot key (N6d)
    static List<AICandidate> Deferred(World server, Entity player, ObjectID item, PlanPlaceAnswer a, int2 size, string head, bool toBlocks, List<BasePlanSlot> slots, long now, string tried, List<string> busySlots, out string none)
    {
        string member = Me;
        if (a.Reason != PlanPlaceAnswer.NamedFailed) _defers.Note(member, item.ToString(), size.x, size.y, a.Key, a.Reason, now, busySlots);
        _waitKey.Remove(member);
        _note[member] = (AIGoals.GoalRevision, Time.realtimeSinceStartup, "", a.Why + tried);
        none = $"{head}: {a.Why}{tried}";
        if (toBlocks) AIPlaceSpot.NoteBlocked(player, none);
        if (a.Reason == PlanPlaceAnswer.NoSlot)
        {
            if (a.NoSlotState == PlanNoSlotState.Requested && _defers.Say(a.Key))
                AIPlanner.SayFor(AIAgent.Cur, AIBasePlanSlots.NoSlotText(item.ToString()));
            else if (a.NoSlotState == PlanNoSlotState.Capped && _defers.Say(a.Key + "|cap"))
                AIPlanner.SayFor(AIAgent.Cur, AIBasePlanSlots.NoSlotCapText(item.ToString(), a.CapWaitMin));
        }
        LogOnce(member + "|" + item, "defer " + a.Reason + a.Key, $"BASEPLAN place {member}: {item} deferred ({a.Reason}): {a.Why}{tried}");
        return new List<AICandidate>();
    }

    static bool BusyStill(string id, string member, List<BasePlanSlot> slots, long now)
    {
        var s = slots?.Find(x => x.Id == id);
        return s != null && s.State == BasePlanSlot.Free && (_holds.HeldByOther(id, member, now) || _holds.LeftOut(id, member, now));
    }

    // a usable free slot of the item's kind, size, and use in the design now (not on a tile still to dig); uses the unified slot matching helper
    static Func<string, int, int, bool> Usable(List<BasePlanSlot> slots, long now)
    {
        HashSet<(int x, int y)> dig = null; bool read = false;
        return (item, w, h) =>
        {
            if (slots == null) return false;
            if (!read) { dig = AIBasePlan.DigTodo(); read = true; }
            string use = AIBasePlanSlots.KindOf(item) == "store" ? null : AIBasePlan.RowKindOf(item);
            var match = AIBasePlanSlots.MatchFor(null, slots, item, w, h, use);
            return AIBasePlanSlots.HasUsableSlot(slots, item, w, h, use, dig, match);
        };
    }

    // 3판 2.4-4 · 검수 중요 1: the slots list seen now (the hook, can_do.place, the craft check) other than the one seen last — a design taken:
    // the deferrals whose item has a usable free slot now end (as for a new design: the lines may be said again)
    static void DesignSeen(List<BasePlanSlot> slots, long now, int judgeId = 0)
    {
        if (slots != null && !ReferenceEquals(slots, _slotOpenDesign))
        {
            _slotOpenDesign = slots;
            if (judgeId <= 0 || judgeId != _slotOpenJudgeId) { _slotOpenJudgeId = judgeId; _slotOpenNotified.Clear(); }
        }
        foreach (var e in _defers.Design(slots, Usable(slots, now)))
        {
            AIPlayerSpikeMod.Log($"BASEPLAN place {e.Member}: {e.Item} back (a slot now, new design)");
            NotifySlotOpen(e.Member, e.Item, redesigned: true);
        }
    }

    // 검수 중요 1 · 2: the member in the main base — its outside deferrals end (the item offered again: the design's slot next)
    static void EnteredBase(string member)
    {
        foreach (var e in _defers.Entered(member))
            AIPlayerSpikeMod.Log($"BASEPLAN place {member}: {e.Item} back (in the main base now — its design slot next)");
    }

    /// <summary>3판 2.4-4 · 검수 중요 1: a slot became usable (AIBasePlan.SlotChanged freed: an object gone; a move's end; a dig's progress) — the
    /// deferrals with a slot now end.</summary>
    public static void SlotFreed()
    {
        try
        {
            if (_defers.All.Count == 0) return;
            long now = NowMs;
            foreach (var e in _defers.Recheck(Usable(AIBasePlan.PlanSlots(out _, out _), now), false))
            {
                AIPlayerSpikeMod.Log($"BASEPLAN place {e.Member}: {e.Item} back (a slot now)");
                NotifySlotOpen(e.Member, e.Item, redesigned: false);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: defer recheck failed", e); }
    }

    // Called when a base_plan design is accepted: lifts deferrals immediately and notifies waiting members (bag or chest-stored unresolved main-base no_spot).
    public static void OnDesignAccepted(World server, List<BasePlanSlot> slots, int judgeId)
    {
        if (!AIBasePlan.On || slots == null) return;
        try
        {
            Fresh();
            long now = NowMs;
            DesignSeen(slots, now, judgeId);
            if (server == null || !server.IsCreated) return;
            var usable = Usable(slots, now);
            foreach (var m in AIAgent.All)
            {
                if (!AIPlayerSpikeMod.IsJoined(m)) continue;
                using (AIAgent.Enter(m))
                {
                    foreach (var itemName in AIExperience.UnresolvedPlaceNoSpotItems())
                    {
                        if (!Enum.TryParse(itemName, out ObjectID id) || !BaseItem(server, id)) continue;
                        int2 sz = AIPlaceSpot.SizeOf(id);
                        if (usable(itemName, sz.x, sz.y)) NotifySlotOpen(m.Name, itemName, redesigned: true);
                    }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: design accepted notify failed", e); }
    }

    // Returns main-base plan slot state for a place goal (-1 if not targeting main-base base_plan, 0 if no usable free slot, 1 if usable).
    public static int GoalMainPlanSlotState(World server, Entity player, ObjectID item, string where)
    {
        if (!AIBasePlan.On || server == null || !server.IsCreated || player == Entity.Null || !BaseItem(server, item)) return -1;
        try
        {
            if (!TargetsMainBase(server, player, where)) return -1;
            return PlaceSlotState(server, item);
        }
        catch { return -1; }
    }

    static bool TargetsMainBase(World server, Entity player, string where)
    {
        string w = (where ?? "").Trim();
        if (w == "" || string.Equals(w, "base", StringComparison.OrdinalIgnoreCase))
            return AIBase.StandingBase(AIBody.Pos(server, player)).main;
        if (AIBasePick.Parse(w, out bool pickMain, out _, out _))
            return pickMain;
        if (string.Equals(w, "core", StringComparison.OrdinalIgnoreCase)
            || string.Equals(w, "farm", StringComparison.OrdinalIgnoreCase)
            || w.StartsWith("plan:", StringComparison.OrdinalIgnoreCase)
            || w.StartsWith("base:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(w, "here", StringComparison.OrdinalIgnoreCase))
            return InMain(AIBody.TileOf(AIBody.Pos(server, player)));
        if (AIPlanCode.TileOf(w, out int tx, out int ty))
            return InMain(new int2(tx, ty));
        return false;
    }

    // Returns -1 when base plan does not apply to item (or no design), 1 when a usable non-digging free slot exists, 0 when still none.
    public static int PlaceSlotState(World server, ObjectID item)
    {
        if (!AIBasePlan.On || server == null || !server.IsCreated || !BaseItem(server, item)) return -1;
        try
        {
            Fresh();
            var slots = AIBasePlan.PlanSlots(out _, out _);
            if (slots == null) return -1;
            int2 sz = AIPlaceSpot.SizeOf(item);
            return Usable(slots, NowMs)(item.ToString(), sz.x, sz.y) ? 1 : 0;
        }
        catch { return -1; }
    }

    static void NotifySlotOpen(string member, string item, bool redesigned)
    {
        if (string.IsNullOrEmpty(member) || string.IsNullOrEmpty(item)) return;
        string key = member + "|" + item + "|" + (redesigned ? "d" : "f");
        if (!_slotOpenNotified.Add(key)) return;
        foreach (var m in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(m) || !string.Equals(m.Name, member, StringComparison.Ordinal)) continue;
            try
            {
                using (AIAgent.Enter(m)) AIPlanner.AddEventRecord(EventRecord.BaseWorldPlanSlotOpen(item, redesigned), force: true);
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: slot open event failed", e); }
            break;
        }
    }

    /// <summary>
    /// 검수 중요 1 · 2: before can_do is read for the member (can_do.place, the craft check) — a design taken since the last look rechecks the
    /// deferrals, the member in the main base ends its outside ones. Returns whether the member is in the main base.
    /// </summary>
    public static bool Refresh(World server, Entity player)
    {
        if (!AIBasePlan.On) return false;
        try
        {
            Fresh();
            DesignSeen(AIBasePlan.PlanSlots(out _, out _), NowMs);
            bool memberIn = InMain(AIBody.TileOf(AIBody.Pos(server, player)));
            if (memberIn) EnteredBase(Me);
            return memberIn;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: defer refresh failed", e); return false; }
    }

    /// <summary>3판 N6c: the member's (now) deferred item — can_do.place leaves it out (this item only: the other 1×1 stations stay).
    /// 검수 중요 1: a design taken since the last look ends the deferrals with a slot now first.</summary>
    public static bool Deferred(ObjectID item)
    {
        if (!AIBasePlan.On) return false;
        Fresh();
        long now = NowMs; var slots = AIBasePlan.PlanSlots(out _, out _);
        DesignSeen(slots, now);
        return _defers.Deferred(Me, item.ToString(), now, (id, m) => BusyStill(id, m, slots, now));
    }

    /// <summary>
    /// 검수 중요 2 (A안): the craft check (AIPlanner.CheckGoal craft) — a craft whose way is placing a station (none by hand, in view or
    /// remembered: the station in the bag that makes it, placed by the craft's prep) that this member deferred as outside the main base is
    /// held while it is still outside: the words why, else null. Back in the main base: null (the station goes on its design slot).
    /// </summary>
    public static string CraftHeld(World server, Entity player, ObjectID item)
    {
        if (!AIBasePlan.On) return null;
        try
        {
            bool memberIn = Refresh(server, player);
            string member = Me; long now = NowMs; var slots = AIBasePlan.PlanSlots(out _, out _);
            Func<string, string, bool> busy = (id, m) => BusyStill(id, m, slots, now);
            if (memberIn || !_defers.AnyOutside(member, now, busy)) return null;
            if (AICraft.HandRecipes(server, player).Contains(item)) return null;
            if (AICraft.StationsInView(server, player).Exists(s => s.recipes.Contains(item))) return null;
            if (AICraft.RememberedStationFor(server, player, item).HasValue) return null;   // the walk to the remembered one is its way
            ObjectID sid = AICraft.BagStationFor(server, player, item);
            if (sid == ObjectID.None || !_defers.HoldsCraft(member, sid.ToString(), memberIn, now, busy)) return null;
            string why = PlanDefers.CraftHeldText(item.ToString(), sid.ToString());
            LogOnce(member + "|craft|" + item, "held " + sid, $"BASEPLAN place {member}: craft {item} held — {sid} deferred outside the main base");
            return why;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: craft hold check failed (not held)", e); return null; }
    }

    /// <summary>3판 N5: the S-slot keys no-slot deferrals keep standing in the count, and whether a member has one of key (the widen worker).</summary>
    public static HashSet<string> DeferKeys()
    {
        long now = NowMs; var slots = AIBasePlan.PlanSlots(out _, out _);
        return _defers.NoSlotKeys(now, (id, m) => BusyStill(id, m, slots, now));
    }
    public static bool DefersKey(string member, string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        long now = NowMs; var slots = AIBasePlan.PlanSlots(out _, out _);
        return _defers.Live(now, (id, m) => BusyStill(id, m, slots, now)).Exists(e => e.Member == member && e.Key == key && e.Reason == PlanPlaceAnswer.NoSlot);
    }

    public static string DeferredSigFor(string member)
    {
        if (!AIBasePlan.On || _defers.All.Count == 0) return "";
        return _defers.SigFor(member);
    }

    internal static string DeferredSigForUnchecked(string member)
        => _defers.All.Count == 0 ? "" : _defers.SigFor(member);

    public static List<string> DeferredItemsFor(string member)
    {
        if (!AIBasePlan.On || string.IsNullOrEmpty(member)) return new List<string>();
        Fresh();
        if (_defers.All.Count == 0) return new List<string>();
        long now = NowMs;
        var slots = AIBasePlan.PlanSlots(out _, out int judge);
        DesignSeen(slots, now, judge);
        return _defers.ItemsFor(member, now, (id, m) => BusyStill(id, m, slots, now));
    }

    // 2.3 InMainBase at a tile (B10 review 확인 4: the farm's chests too). 기지범위-판정-통일 (2026-11-26, 사용자 결정): the shared base
    // judgement itself (AIShareBases.MainAt — the main base's judged range: inside, edge, moat, an outpost nearer or not; no range: within
    // 20 of its point and no outpost nearer). Before it, StandingBase.main and AIBasePlan.Covers (or 20) — a test of its own.
    internal static bool InMain(int2 p) => AIShareBases.MainAt(AIShare.SharedBases(), p.x, p.y);

    // the walk to a stand beside the slot's footprint (the station's stand ring) — a way with no wall to break, or null with why.
    // review-b9 꼭 3: looked for with the walk-only search (6.1 '기지 안이라 벽 뚫기 0 walkOnly'), not the path that may break a wall
    static AICandidate Walk(World server, Entity player, ObjectID item, BasePlanSlot s, float d, string head, string why, bool progress, out string noWay)
    {
        noWay = "";
        var anchor = new int2(s.X, s.Y);
        var stands = AICraft.StandTilesFor(server, player, new AIMemory.Station { id = item, tile = anchor });
        var plan = AIApproachSearch.FirstOfThree<int2, TunnelPlan>(stands, (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: true), out int2 stand, out string w, AIBrain.CanUseApproachPlan, AIBrain.ApproachRouteRejectWhy);
        if (plan == null)
        {
            if (TryBasePlaceRootCut(server, player, item, anchor, out int2 rootTile, out _)) return RootCutCandidate(rootTile, item, progress);
            noWay = "갈 길 없음(" + w + ")"; return null;
        }
        if (plan.walls.Count > 0)
        {
            if (TryBasePlaceRootCut(server, player, item, anchor, out int2 rootTile, out _)) return RootCutCandidate(rootTile, item, progress);
            noWay = $"벽을 부숴야 갈 수 있음({plan.walls.Count}개) — 기지 안은 벽 뚫기 0"; return null;
        }
        var c = AIApproach.WalkCandidate(stand, WalkLabel, progress);
        c.itemId = item;
        c.digWalkOnly = true;
        return c;
    }

    static AICandidate RootCutCandidate(int2 rootTile, ObjectID item, bool progress)
        => new AICandidate { kind = "root", key = $"root:{rootTile.x},{rootTile.y}", tile = rootTile, itemId = item, targetLabel = WalkLabel, progress = progress };

    // Finds the first visible, non-protected big root to clear before an in-base walk-only placement along 4-directional placement stands, requiring 0 fills, 0 walls, and 0 objects on the plain route.
    internal static bool TryBasePlaceRootCut(World server, Entity player, ObjectID item, int2 anchor, out int2 rootTile, out int routeSteps)
    {
        rootTile = default;
        routeSteps = -1;
        if (AIFarmRoots.NoHand(server, player) != null) return false;
        float3 me = AIBody.Pos(server, player);
        var tr = new AITileReader(server);
        int2 sz = AIPlaceSpot.SizeOf(item);
        var sideCoords = AIBasePlanSlots.PlaceSideTiles(anchor.x, anchor.y, sz.x, sz.y);
        sideCoords.Sort((a, b) => math.distancesq(me.xz, new float2(a.x, a.y)).CompareTo(math.distancesq(me.xz, new float2(b.x, b.y))));
        var walkSides = new List<int2>(sideCoords.Count);
        var rootSides = new List<int2>(sideCoords.Count);
        Dictionary<int2, AIFarm.Crop> crops = null;
        for (int i = 0; i < sideCoords.Count; i++)
        {
            var t = new int2(sideCoords[i].x, sideCoords[i].y);
            if (tr.HasWall(t, out _, out _, out _)) continue;
            if (AIVision.CanSee(me, t) && RootSkill.IsRoot(tr, t))
            {
                if (AIEdge.IsProtectedRoot(t)) continue;
                if (crops == null) crops = AIFarm.CropsInView(server, me);
                if (crops != null && crops.ContainsKey(t)) continue;
                rootSides.Add(t);
            }
            else if (tr.Walkable(t))
            {
                walkSides.Add(t);
            }
        }
        bool TryPlanRootCut(List<int2> targets, out int2 cutRoot, out int steps)
        {
            cutRoot = default;
            steps = -1;
            if (targets.Count == 0) return false;
            var plan = AIApproachSearch.FirstOfThree<int2, TunnelPlan>(
                targets,
                (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: false),
                out _, out _, AIBrain.CanUseApproachPlan, AIBrain.ApproachRouteRejectWhy);
            if (!AIBrain.CanUseApproachPlan(plan) || plan.walls == null || plan.walls.Count == 0) return false;
            var breaks = new List<(int x, int y, bool isRootTile, bool isProtectedRoot, bool inView)>(plan.walls.Count);
            for (int i = 0; i < plan.walls.Count; i++)
            {
                var w = plan.walls[i];
                bool isRoot = plan.breaks != null && plan.breaks.TryGetValue(w.p, out var bk) && bk.kind == PathBreak.RootTile;
                bool prot = isRoot && AIEdge.IsProtectedRoot(w.p);
                bool inView = AIVision.CanSee(me, w.p) && RootSkill.IsRoot(tr, w.p);
                breaks.Add((w.p.x, w.p.y, isRoot, prot, inView));
            }
            if (!AIBasePlanSlots.TryRootCutStep(plan.fills?.Count ?? 0, breaks, out var first)) return false;
            cutRoot = new int2(first.x, first.y);
            steps = plan.path != null && plan.path.Count > 0 ? plan.path.Count : 1;
            return true;
        }
        if (TryPlanRootCut(walkSides, out rootTile, out routeSteps)) return true;
        return TryPlanRootCut(rootSides, out rootTile, out routeSteps);
    }

    static bool HasBaseItemAt(World server, int2 t)
        => AIEdge.PlacedMatchAt(server, t, id => SlotOccupantItem(server, id)) != Entity.Null;

    // a slot in reach that cannot take the item now: the item itself there (seen) → placed; anything else stays free (a body, a
    // dropped thing, a wall someone put — looked at again next time, 6.3)
    static void Seen(World server, Entity player, float3 me, BasePlanSlot s, ObjectID item)
    {
        if (!AIVision.CanSee(me, new float2(s.X, s.Y))) return;
        if (!AIObjects.ObjectAt(player, new int2(s.X, s.Y), out ObjectID there) || there == ObjectID.None) return;
        if (!SlotOccupantItem(server, there)) return;
        int2 sz = AIPlaceSpot.SizeOf(there);
        if (AIBasePlanSlots.Fits(s, there.ToString(), sz.x, sz.y) == 0) return;
        SeenThere(s, there);
    }
    static void SeenThere(BasePlanSlot s, ObjectID there)
    {
        s.State = BasePlanSlot.Placed; s.Seen = there.ToString(); s.Unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _holds.ReleaseSlot(s.Id);
        AIBasePlan.SlotChanged($"{s.Id} ({s.X},{s.Y}) placed: {there} seen there");
    }

    /// <summary>The base facility that stands at (x, y) now (AIFacilityBook): the free design slot there that fits it is placed, one placed by
    /// another facility is placed by this one, and what was kept of the other's owner and move goes.</summary>
    internal static void Stands(ObjectID item, int x, int y)
    {
        if (!AIBasePlan.On) return;
        Fresh();
        int2 sz = AIPlaceSpot.SizeOf(item);
        var s = AIBasePlanSlots.At(AIBasePlan.PlanSlots(out _, out _), item.ToString(), x, y, sz.x, sz.y);
        if (s == null) return;
        if (s.State == BasePlanSlot.Free && s.ForMove == "") SeenThere(s, item);
        else if (s.State == BasePlanSlot.Placed && s.Seen != item.ToString()) { s.Seen = item.ToString(); s.PlacedBy = ""; s.Origin = ""; s.Moved = 0; AIBasePlan.SlotChanged($"{s.Id} ({s.X},{s.Y}) placed: {item} now"); }
    }

    /// <summary>PlaceSkill saw item placed with its corner at anchor: the design slot there (fitting it) placed by this member.</summary>
    public static void NotePlaced(World server, ObjectID item, int2 anchor)
    {
        try
        {
            if (!AIBasePlan.On || !BaseItem(server, item)) return;
            var slots = AIBasePlan.PlanSlots(out _, out _);
            int2 sz = AIPlaceSpot.SizeOf(item);
            var s = AIBasePlanSlots.At(slots, item.ToString(), anchor.x, anchor.y, sz.x, sz.y);
            string member = Me;
            _holds.Release(member); Clear(member);
            _defers.Placed(member, item.ToString());   // 3판 2.4-4: placed — its deferral ends
            if (s == null || s.State == BasePlanSlot.Placed) return;
            s.State = BasePlanSlot.Placed; s.Seen = item.ToString(); s.PlacedBy = member; s.Unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _refused.Remove(s.Id);
            AIBasePlan.SlotChanged($"{s.Id} ({s.X},{s.Y}) placed: {item} by {member}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: placed note failed", e); }
    }

    /// <summary>The game refused item at anchor (AIPlaceSpot.NoteRefused): a design slot there refused a third time → bad (2.2).</summary>
    public static void Refused(ObjectID item, int2 anchor)
    {
        try
        {
            if (!AIBasePlan.On) return;
            var slots = AIBasePlan.PlanSlots(out _, out _);
            int2 sz = AIPlaceSpot.SizeOf(item);
            var s = AIBasePlanSlots.At(slots, item.ToString(), anchor.x, anchor.y, sz.x, sz.y);
            if (s == null || s.State != BasePlanSlot.Free) return;
            _refused.TryGetValue(s.Id, out int n); _refused[s.Id] = ++n;
            AIPlayerSpikeMod.Log($"BASEPLAN place: slot {s.Id} ({s.X},{s.Y}) refused for {item} ({n}/3)");
            if (n < 3) return;
            s.State = BasePlanSlot.Bad; _holds.ReleaseSlot(s.Id);
            AIBasePlan.SlotChanged($"{s.Id} ({s.X},{s.Y}) bad: the game refused {item} there 3 times");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: refused note failed", e); }
    }

    /// <summary>A place goal's step skipped by the share check (공용생활 PlaceCheck; K3's ChestPlaceCheck before it): its held slot let go at once.</summary>
    public static void Release(string why)
    {
        string member = Me;
        string id = _holds.Release(member); Clear(member);
        if (id != null) AIPlayerSpikeMod.Log($"BASEPLAN place {member}: slot {id} let go ({why})");
    }

    /// <summary>
    /// The ① rules' facts of this build (AIBrain.CraftScript): wait — the step waits in itself (no pick, not blocked); stop — the step is
    /// blocked with these words. Only what the hook said this goal, in the last 3 s (a build is a few frames).
    /// </summary>
    public static void ScriptFacts(out string wait, out string stop)
    {
        wait = stop = "";
        if (!AIBasePlan.On || !_note.TryGetValue(Me, out var n)) return;
        if (n.rev != AIGoals.GoalRevision || Time.realtimeSinceStartup - n.at > 3f) return;
        wait = n.wait ?? ""; stop = n.stop ?? "";
    }

    /// <summary>H6: the item's placing stops now (its slot key stuck, or claude down) — the report's can_do.place leaves it out.</summary>
    public static bool PlaceStopped(World server, ObjectID item)
    {
        if (!AIBasePlan.On || !BaseItem(server, item)) return false;
        var keys = AIBasePlan.StoppedKeys();
        if (keys.Count == 0) return false;
        int2 sz = AIPlaceSpot.SizeOf(item);
        string use = AIBasePlanSlots.KindOf(item.ToString()) == "store" ? null : AIBasePlan.RowKindOf(item.ToString(), server);
        bool stopped = keys.Contains(AIBasePlanSlots.Key(item.ToString(), sz.x, sz.y, use))
                    || keys.Contains(AIBasePlanSlots.Key(item.ToString(), sz.x, sz.y));
        if (!stopped) return false;
        if (use == "power_use" && PlaceSlotState(server, item) == 1) return false;
        return true;
    }

    /// <summary>The design slot a plan: place names (its anchor and size), or null.</summary>
    public static BasePlanSlot Slot(string id)
    {
        if (!AIBasePlan.On || string.IsNullOrEmpty(id)) return null;
        var slots = AIBasePlan.PlanSlots(out _, out _);
        if (slots == null) return null;
        foreach (var s in slots) if (s.Id == id) return s;
        return null;
    }

    /// <summary>A placing of item at anchor that a design slot took (the place goal counts it in, 6.1 장소별 표).</summary>
    public static bool PlacedInPlan(ObjectID item, int2 anchor)
    {
        if (!AIBasePlan.On) return false;
        var slots = AIBasePlan.PlanSlots(out _, out _);
        int2 sz = AIPlaceSpot.SizeOf(item);
        var s = AIBasePlanSlots.At(slots, item.ToString(), anchor.x, anchor.y, sz.x, sz.y);
        return s != null && s.State == BasePlanSlot.Placed;
    }

    static long Waited(string member, string key, long now)
    {
        if (_wait.TryGetValue(member, out var w) && w.key == key) return now - w.since;
        _wait[member] = (key, now);
        return 0;
    }
    static void Clear(string member) { _wait.Remove(member); _note.Remove(member); _waitKey.Remove(member); _holds.ClearDigWait(member); }
    /// <summary>기지 넓히기 W2 (H1): the S-slot key this member waited on in the last 10 s (no slot of the size, or its slot being dug) — "" none.</summary>
    public static string WaitKey(string member, bool judgementOnly = false) =>
        member != null && _waitKey.TryGetValue(member, out var w) && Time.realtimeSinceStartup - w.at <= 10f && (!judgementOnly || !w.digging) ? w.key : "";
    // one line a change: same is what the line says without its times
    static void LogOnce(string key, string same, string line)
    {
        if (_logged.TryGetValue(key, out string old) && old == same) return;
        if (_logged.Count > 256) _logged.Clear();
        _logged[key] = same;
        AIPlayerSpikeMod.Log(line);
    }
}
