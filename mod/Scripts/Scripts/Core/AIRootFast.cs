using System;
using System.Collections.Generic;
using System.Text;

// rootfast (2026-11-15, work/2026-11/2026-11-15-나무채집느림/impl.md; investigate-2.md 5장 (가)·(나), 사용자 결정 "가나만"):
// big roots are cut without standing for the wood, and a root group goes on to the root nearest the one just cut.
//  (가) A tile the player's own swing breaks drops its loot pulled to that player: PlayerAttackSystem marks the hit
//      pullAnyLootToPlayer, the drop is made with PickUpItemCD.state = ForcePickUp, targetEntity = the player
//      (EntityUtility.DropNewEntity / DropLoot), and once its pull started (IsBeingPickedUp) it follows the player to the
//      end, whatever the distance (PickUpItemSystem 1263-1307); only a full bag or a dead player stops it. So the old stand
//      of RootSkill (up to 3 s until the bag changes; about 0.6 s a root, the pull's 0.3 s wait + flight) and the group's
//      walk to a drop already flying in (+ a fixed 3 s) wait for nothing. What the root gave is read from its own drops
//      (their entity: new near the root, flying to this player) and noted when they reach the bag (AIRootTimes below).
//  (나) The group's next root is the one in reach of the body (no walk; RootSkill swings at once and the game's cooldown
//      times it), else the nearest to the root just cut; a same-kind root that comes into view touching the group joins it.
public static class AIRootFast
{
    public const float Reach = 1.4f;               // RootSkill's reach (d <= 1.4 from the root tile's centre: the pick's hit box, investigate-2 2.1)
    public const float DropSeeSeconds = 0.2f;      // after the root went, its drops are looked for this long (they come with the tile's removal)
    public const float PickupWaitSeconds = 3f;     // the old stand after a cut (RootSkill) and after a group's recovery walk
    public const float BagWaitSeconds = 3f;        // a pulled drop not in the bag this long after the end is not waited for (bag=-)
    public const float NextWaitSeconds = 3f;       // a cut with no next target start this long after its end is written without one (next=-)
    public const float OpenSeconds = 40f;          // a record never ended (a skill dropped without its cleanup) is written after this
    public const float DropRadius = 1f;            // a new drop this near the root tile's centre came out of it (DropLoot maxPositionOffset 0.3 × size)
    public const int AppendMax = 12;               // roots one group takes in as they come into view (beside the selection)

    // A group takes the new ways only when every target is a big root (walls and ores as before).
    public static bool AllRoots(IEnumerable<string> kinds)
    {
        bool any = false;
        foreach (var k in kinds) { if (k != "root") return false; any = true; }
        return any;
    }

    // A dropped item's pull as the game keeps it (PickUpItemCD), seen from this player (검수 F2, review.md):
    //  Flying  IsBeingPickedUp toward me: the game took the pull; it follows me to the end (PickUpItemSystem 1263-1307)
    //  Forced  ForcePickUp toward me: not checked yet — the next tick takes it (Flying) or, when the bag or the sight says no,
    //          drops it to None with no target (PickUpItemSystem 529-549, 590-617); so it is no promise yet
    //  Other   lying (None), another one's, or picked up
    public enum Pull { Other, Forced, Flying }
    public static Pull PullOf(bool toMe, bool forced, bool beingPicked) => !toMe ? Pull.Other : beingPicked ? Pull.Flying : forced ? Pull.Forced : Pull.Other;
    // a drop near a group target the group still walks to (the old recovery test without the ones flying into this bag)
    public static bool LeftForRecovery(bool pickedUp, Pull pull) => !pickedUp && pull != Pull.Flying;

    // What RootSkill does on a tick after its root went.
    //  Old     the old rule decides (OldStand): when the drops cannot go into the bag
    //  Wait    stand: the drops have not been seen yet, or one is still Forced (the game decides it the next tick; DropSeeSeconds)
    //  Pulled  done now: the root's drops are flying into this bag (noted when they arrive). 검수 하4 (rootfix3): also when only
    //          drops still ForcePickUp toward me are left after DropSeeSeconds (RootSkill claims them, NewPulled's held, and
    //          roomForFlying is their room) — not NoDrops, whose words ('none pulled to me') would be untrue
    //  NoDrops done now: nothing of it flies to this player (another one cut it, or its drop lies out of sight) — nothing to stand for
    public enum Gone { Old, Wait, Pulled, NoDrops }
    public static Gone AfterGone(float sinceGone, int flying, int forced, bool roomForFlying, bool roomForWood)
    {
        if (forced > 0 && sinceGone < DropSeeSeconds) return Gone.Wait;
        if (flying > 0 || forced > 0) return roomForFlying ? Gone.Pulled : Gone.Old;
        if (sinceGone < DropSeeSeconds) return Gone.Wait;
        return roomForWood ? Gone.NoDrops : Gone.Old;
    }
    // the old rule of RootSkill (as it was): stand while the bag has not changed, at most PickupWaitSeconds after the cut
    public static bool OldStand(bool bagChanged, float sinceGone) => !bagChanged && sinceGone < PickupWaitSeconds;

    // 뿌리 남은 결함 ② (2026-11-15 rootfix2, live-result.md 6절 2: Wood 9999 and no empty slot — the next roots ended
    // end=nodrops in 0.2 s, their wood left on the ground): the room AfterGone is told (roomForFlying / roomForWood) is read
    // by the units the bag can still take (RoomUnits: a stack of the item full at 9999 takes none), not by the slots alone
    // (AIBody.BagHasRoomFor: an empty slot or any stack of the item — rootfast's own call sites only; the shared function is
    // not changed). units -1 (not read): the slot rule, as before
    public static bool HasRoom(int units, bool slotRoom) => units < 0 ? slotRoom : units > 0;
    // 검수 하1 (rootfix3, 2026-11-16, work/2026-11/2026-11-15-뿌리남은결함/impl-fix.md): RootPull.Room / RootPull.WoodRoom are these
    // (run by core-tests RF13): the drops claimed at the cut — each by its units read at NewPulled (Drop.Room), the slot rule of
    // its item (slotRoom: AIBody.BagHasRoomFor) asked only when they were not read (-1) —, and one item by its units now
    public static bool DropsRoom(IEnumerable<AIRootTimes.Drop> drops, Func<int, bool> slotRoom)
    {
        foreach (var d in drops) if (!HasRoom(d.Room, d.Room >= 0 || slotRoom(d.Item))) return false;
        return true;
    }
    public static bool UnitsRoom(int units, Func<bool> slotRoom) => HasRoom(units, units >= 0 || slotRoom());
    // 검수 하3 (rootfix3): the gather script's 'bag full' (GatherFacts.BagFull: R5-가방가득, the keep-going's bag end) also includes the goal item having no remaining capacity (a stack of it full at 9999 and no empty slot: the slot rule says room, the
    // roots stood 3 s each, live-result.md 6절 2). Units not read (-1): not full by this (the slot rule alone, as before)
    public static bool BagFullByUnits(int units) => units == 0;
    // 결함 ① · 하6: the units of an item the bag can still take (RootPull.RoomUnits reads the slots 0 .. AIBody.MainEnd: the
    // hotbar and the bag): an empty slot a stack (Stack, the game's 9999, as AIInventory.ChestRoom) or one unstackable thing,
    // a stack of the same item and variation the rest up to Stack
    public const int Stack = 9999;
    public struct Slot { public bool Empty; public int Id, Variation, Amount; }
    public static int RoomUnits(IList<Slot> slots, int id, int variation, bool stackable)
    {
        long room = 0;
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (s.Empty) room += stackable ? Stack : 1;
            else if (stackable && s.Id == id && s.Variation == variation) room += Math.Max(0, Stack - s.Amount);
        }
        return (int)Math.Min(room, int.MaxValue);
    }

    // (나) 재검수 N1: why a root that came into view may not join — with this member's own base plan, the shape's reading
    // (AIBaseGuard.RootJoinRefusal: inside, or an edge tile in the candidate's words); without one (only one member may have
    // picked the edge plan of the shared base), any tile within a shared base's radius (AIShare.InSharedBase: the main base
    // or an outpost, BaseChestRadius) — the base comes first, a root not taken in is only the old way. null when it may
    public const string NoPlanSharedBase = "공용 기지 반경 안(이 멤버는 기지 둘레 계획이 없음)";
    public static string JoinRefusal(bool planActive, string shapeRefusal, bool inSharedBase)
        => planActive ? shapeRefusal : inSharedBase ? NoPlanSharedBase : null;

    // 목표 넘침 (2026-11-15 impl-fix.md, live-result.md 3절: after the goal's last root the group cut two more roots 3 times
    // in 9 while that root's wood flew in, 0.55-0.79 s): whether an all-roots group holds the start of its next root. Only the
    // start is held: the goal is still completed by the wood in the bag (AIGoals.CheckDone) — the wood flying in is never
    // counted as had, so a craft step after the goal finds it in the bag.
    //  count     the measured step's count (a gather goal of the root's wood; 0 or less: no goal, never held)
    //  progress  what the step's completion is measured by now (AIGoals.StepProgress: the bag / the gain since the step started)
    //  flying    the wood the cut roots' drops still bring (claimed IsBeingPickedUp toward this player, AIRootTimes.FlyingAmount)
    //  holding   held since the last start; sinceHold, sinceNoFlying (flying 0 while held), sinceFull (progress >= count)
    // Held: progress + flying reaches the count while wood flies; once it landed, a moment for the bag to show it
    // (LandSettleSeconds) — when it did not come in (a full bag cut the pull, another one took it, it went) progress stays
    // short and the group cuts again; with the count in the bag, a moment for the goal check (GoalGraceSeconds: CheckSoon →
    // the next brain tick ends the step; in a fight the check waits, then the group goes on as before); never longer than
    // HoldMaxSeconds (the flying drops are let go BagWaitSeconds after their cut anyway).
    public const float LandSettleSeconds = 0.25f, GoalGraceSeconds = 0.6f, HoldMaxSeconds = 4f;
    public static bool HoldNext(long count, long progress, long flying, bool holding, float sinceHold, float sinceNoFlying, float sinceFull)
    {
        if (count <= 0) return false;
        if (holding && sinceHold >= HoldMaxSeconds) return false;
        if (progress >= count) return sinceFull < GoalGraceSeconds;
        if (flying > 0) return progress + flying >= count;
        return holding && sinceNoFlying < LandSettleSeconds;
    }
    // the hold's line (Player.log, both ends of a hold) and the group's facts
    public static string HoldLine(string state, string item, long count, long progress, long flying, float waited)
        => "SKILL 묶음 채집 HOLD: state=" + state + " item=" + item + " goal=" + count + " have=" + progress + " flying=" + flying + (waited < 0f ? "" : " waited=" + AIFmt.F(waited, 2));
    public static string HoldWords(string item, long count, long progress, long flying)
        => "rootfast: 목표 " + item + " " + count + "개 — 가방 셈 " + progress + " + 끌려오는 중 " + flying + "이면 닿으므로 다음 뿌리를 시작하지 않고 들어오기를 기다림(목표 완료는 가방에 들어온 수로만 정함)";
    // 하2 (review-fix.md): why the group cuts again — the 4 s cap only when it was reached (waited = the hold's sinceHold, the
    // value HoldNext's cap reads); wood still flying under the cap means some of it fell out (the bag + the rest fall short)
    public static string ResumeWords(string item, long count, long progress, long flying, float waited)
        => "rootfast: " + AIFmt.F(waited, 2) + "초 기다린 뒤 다시 벰 — 목표 " + item + " " + count + "개에 가방 셈 " + progress + ", 끌려오는 중 " + flying
           + (progress >= count ? "(목표 수는 찼지만 단계가 끝나지 않음)" : waited >= HoldMaxSeconds ? "(" + AIFmt.F(HoldMaxSeconds, 0) + "초 넘게 기다림)"
              : flying > 0 ? "(끌려오던 나무 일부가 들어오지 않아 가방 셈 + 끌려오는 중이 목표에 모자람)" : "(끌려오던 나무가 다 들어오지 않음)");

    // A root group leaves the recovery site when the timeout expires or no drops there still need collection.
    public static bool SettleOver(bool dropLeft, float now, float until) => now >= until || !dropLeft;

    // (나) the next of the targets left: one in reach of the body first (no walk), the nearest to the tile just cut;
    // ties by the distance from the body, then the order given. -1 when none is left.
    public static int Next(IList<(int x, int y)> left, (int x, int y) cut, (float x, float y) me)
    {
        int best = -1; bool bestIn = false; double bestCut = 0, bestMe = 0;
        for (int i = 0; i < left.Count; i++)
        {
            double dc = Dist(left[i].x, left[i].y, cut.x, cut.y), dm = Dist(left[i].x, left[i].y, me.x, me.y);
            bool inReach = dm <= Reach;
            bool better = best < 0 || inReach && !bestIn || inReach == bestIn && (dc < bestCut - 1e-6 || Math.Abs(dc - bestCut) <= 1e-6 && dm < bestMe - 1e-6);
            if (better) { best = i; bestIn = inReach; bestCut = dc; bestMe = dm; }
        }
        return best;
    }
    static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    // (나) a root that came into view joins the group when it is of the group's kind (tileset) and touches one of its
    // targets, diagonals too (the neighbourhood of AIGatheringRules.Components), while fewer than AppendMax were taken in.
    public static bool Joins(int x, int y, int tileset, int groupTileset, IEnumerable<(int x, int y)> group, int taken)
    {
        if (tileset != groupTileset || taken >= AppendMax) return false;
        foreach (var g in group)
        {
            if (g.x == x && g.y == y) return false;   // already a target
        }
        foreach (var g in group)
            if (Math.Abs((long)g.x - x) <= 1 && Math.Abs((long)g.y - y) <= 1) return true;
        return false;
    }

    // Root groups can take in nearby roots. Other groups use their fixed selection.
    public const string OldGroupWords = "아래에 지정한 대상에 접근·채집·회수를 이어감. 새 대상은 포함하지 않음. 대상 수와 실제 확보량은 다름. 다른 행동으로 전환 가능.";
    public static string GroupWords(bool fastRoots) => !fastRoots ? OldGroupWords
        : "아래에 지정한 대상에 접근·채집을 이어감(방금 벤 자리에서 가까운 순, 끌려오는 나무는 서서 기다리지 않음). 묶음에 붙은 같은 종류 뿌리가 새로 보이면 최대 " + AppendMax + "개까지 이어서 포함. 대상 수와 실제 확보량은 다름. 다른 행동으로 전환 가능.";
    public static string StartWords(int n) => "선택 당시 대상 " + n + "개(뿌리: 방금 벤 자리에서 가까운 순, 묶음에 붙은 같은 종류 뿌리가 새로 보이면 최대 " + AppendMax
        + "개 덧붙임, 끌려오는 나무는 서서 기다리지 않음). 대상 수와 실제 가방 확보량을 별도로 기록.";
    // the group's summary on (the old one: AIGatherSkill.Summary): the wood still flying in is said apart from the bag's gain
    public static string SummaryWords(int completed, int targets, int taken, int skipped, string gained, string flying)
        => "완료 대상 " + completed + "/" + targets + "(새로 보여 덧붙인 뿌리 " + taken + " 포함), 사라짐/변경 " + skipped + ", 관측 가방 증가 [" + gained + "]"
           + (string.IsNullOrEmpty(flying) ? "" : ", 끌려오는 중 [" + flying + "]") + ". 묶음에 붙은 같은 종류 뿌리는 새로 보이면 이어서 포함(최대 " + AppendMax + ")";
    public static string SummaryWordsShape(string gainedShape, string flyingShape)
        => "완료 대상 #/#(새로 보여 덧붙인 뿌리 # 포함), 사라짐/변경 #, 관측 가방 증가 [" + gainedShape + "]"
           + (string.IsNullOrEmpty(flyingShape) ? "" : ", 끌려오는 중 [" + flyingShape + "]") + ". 묶음에 붙은 같은 종류 뿌리는 새로 보이면 이어서 포함(최대 #)";

    // "Wood+2,Mushroom+1" (item names in the order given, amounts > 0)
    public static string Items(IEnumerable<KeyValuePair<string, int>> items)
    {
        var parts = new List<string>();
        foreach (var kv in items) if (kv.Value > 0) parts.Add(kv.Key + "+" + kv.Value);
        return parts.Count == 0 ? "-" : string.Join(",", parts);
    }
}

// The cut roots of one character for the live-run timing line and the late note of what a root gave (rootfast). One
// record a RootSkill: its start, who started it (src: group#N / group#N+join / single / tunnel), the first tick in reach
// and the swing cooldown left then (cd), the first swing seen (AIMotion.SwingSeq), the tile gone, the skill's end, the bag
// (its pulled drops all arrived; with the old stand: the end, when the bag changed), what of the pulled drops arrived
// (in) and what fell out of the pull or did not arrive in BagWaitSeconds (lost), and the next target's start. Written as
// one line once the bag and the next start are known or waited for.
public sealed class AIRootTimes
{
    // Room: the units of its item the bag could still take, read the last frame the drop was still flying (-1: not read)
    public sealed class Drop { public long Id; public int Item, Variation; public string Name; public int Amount; public int Room = -1; }
    // 결함 ① (live-result.md 6절 1, impl-fix.md): what of a landed drop went into the bag. The game moves what fits and drops
    // the rest on the ground (PickUpItemSystem → InventoryUtility.MoveOrDropAllItems: TryMoveAll, then DropItem a new
    // entity), and the drop itself is marked picked up either way — so it is not 'all in': what fits of it is the room the
    // bag had just before (shared by the drops landing in the same frame, in turn). room -1 (not read): the whole drop
    public static int InOf(int amount, int room) => room < 0 ? amount : Math.Max(0, Math.Min(amount, room));
    public sealed class Rec
    {
        public int X, Y; public float T0, D0; public int Seq0, Swings;
        public float Reach = -1f, Swing = -1f, Gone = -1f, Done = -1f, Bag = -1f, Next = -1f, Cd = -1f;
        public string End = "", NextWhat = "", Got = "", Src = "";
        public bool Claimed;                                       // drops were claimed (in= / lost= are counted)
        public readonly List<Drop> Lost = new List<Drop>();        // claimed drops that fell out of the pull or did not arrive
        public bool NotePending;                                  // the late note waits for the drops below
        public readonly List<Drop> Flying = new List<Drop>();     // claimed drops still on their way
        public readonly List<Drop> Arrived = new List<Drop>();
    }
    private readonly List<Rec> _open = new List<Rec>();
    private readonly HashSet<long> _claimed = new HashSet<long>();
    private readonly Queue<long> _claimOrder = new Queue<long>();
    private const int ClaimKeep = 256;
    public IReadOnlyList<Rec> Open => _open;

    public Rec Begin(int x, int y, float t, float d0, int seq, string src = "")
    {
        var r = new Rec { X = x, Y = y, T0 = t, D0 = d0, Seq0 = seq, Src = src ?? "" };
        _open.Add(r);
        return r;
    }
    // the source a group names for the root cut it starts now (taken by that cut's Begin in the same tick)
    private string _src; private float _srcAt = float.NaN;
    public void SourceNext(string src, float t) { _src = src; _srcAt = t; }
    public string TakeSource(float t) { string s = _src != null && _srcAt == t ? _src : null; _src = null; return s; }
    // the first tick in reach, with the swing cooldown left then (the wait the cooldown made, apart from turning to aim)
    public static void InReach(Rec r, float t, float cooldownLeft = -1f) { if (r != null && r.Reach < 0f) { r.Reach = t; r.Cd = cooldownLeft; } }
    // a tick of the cut before the root went: in reach or not, the swing counter and the cooldown left
    public static void Track(Rec r, bool inReach, int seq, float cooldownLeft, float t)
    {
        if (r == null || r.Gone >= 0f) return;
        if (inReach) InReach(r, t, cooldownLeft);
        SwingSeen(r, seq, t);
    }
    // the swing counter now (before the root went): the first change is the first swing
    public static void SwingSeen(Rec r, int seq, float t)
    {
        if (r == null || r.Gone >= 0f || seq == r.Seq0) return;
        if (r.Swing < 0f) r.Swing = t;
        r.Swings = seq - r.Seq0;
    }
    public static void WentAt(Rec r, float t) { if (r != null && r.Gone < 0f) r.Gone = t; }
    // the skill's end. bagAt: when the bag changed for the old stand (-1: not, or not known); got: what it reported
    public static void Ended(Rec r, float t, string end, float bagAt, string got)
    {
        if (r == null || r.Done >= 0f) return;
        r.Done = t; r.End = end; r.Got = got ?? "";
        if (bagAt >= 0f) r.Bag = bagAt;
    }
    public bool Claimed(long id) => _claimed.Contains(id);
    // the drops this root gave, flying into the bag: noted when they arrive (NotePending), each claimed once
    public void Claim(Rec r, IEnumerable<Drop> drops)
    {
        foreach (var d in drops)
        {
            if (!_claimed.Add(d.Id)) continue;
            _claimOrder.Enqueue(d.Id);
            while (_claimOrder.Count > ClaimKeep) _claimed.Remove(_claimOrder.Dequeue());
            r.Flying.Add(d);
        }
        r.NotePending = r.Flying.Count > 0;
        r.Claimed |= r.Flying.Count > 0;
    }
    // one of the flying drops: arrived (in the bag) or fell out of the pull (left lying). True when that was the last one:
    // the bag time is now if any arrived, and the caller writes the late note (then NotePending is cleared)
    public static bool Landed(Rec r, int i, bool arrived, float t) => Landed(r, i, arrived, t, -1, out _);
    // 결함 ①: arrived with the bag's room just before (InOf): what fits is in (Arrived, its amount), the rest is lost (left on
    // the ground). got: the units that went in
    public static bool Landed(Rec r, int i, bool arrived, float t, int room, out int got)
    {
        var d = r.Flying[i]; r.Flying.RemoveAt(i);
        got = arrived ? InOf(d.Amount, room) : 0;
        if (got >= d.Amount) r.Arrived.Add(d);
        else
        {
            if (got > 0) r.Arrived.Add(new Drop { Id = d.Id, Item = d.Item, Variation = d.Variation, Name = d.Name, Amount = got, Room = d.Room });
            r.Lost.Add(new Drop { Id = d.Id, Item = d.Item, Variation = d.Variation, Name = d.Name, Amount = d.Amount - got, Room = d.Room });
        }
        if (r.Flying.Count > 0) return false;
        if (r.Arrived.Count > 0 && r.Bag < 0f) r.Bag = t;
        return true;
    }
    // the next target started: every ended record without one gets it
    public void NextStart(float t, string what)
    {
        foreach (var r in _open) if (r.Done >= 0f && r.Next < 0f) { r.Next = t; r.NextWhat = what ?? ""; }
    }
    // what is still flying in (item name -> amount), for a group's summary
    public List<KeyValuePair<string, int>> FlyingItems()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal); var order = new List<string>();
        foreach (var r in _open) foreach (var f in r.Flying) { if (!d.ContainsKey(f.Name)) { d[f.Name] = 0; order.Add(f.Name); } d[f.Name] += f.Amount; }
        var l = new List<KeyValuePair<string, int>>();
        foreach (var n in order) l.Add(new KeyValuePair<string, int>(n, d[n]));
        return l;
    }
    // 목표 넘침: the units of one item still flying in (the group's hold, AIRootFast.HoldNext)
    public long FlyingAmount(int item) => FlyingAmount(item, null);
    // 하1 (review-fix.md): only the drops stillFlying says are still on their way (null: every claimed one) — the body's skill
    // ticks before RootPull.Frame, so in the frame a drop lands the bag already has it while the record still says flying;
    // read from the drop itself it is not counted twice (the bag + the record) and no hold of one frame is made
    public long FlyingAmount(int item, Func<Drop, bool> stillFlying)
    {
        long n = 0;
        foreach (var r in _open) foreach (var f in r.Flying) if (f.Item == item && (stillFlying == null || stillFlying(f))) n += f.Amount;
        return n;
    }

    // 하6 (review-fix.md): where a claimed drop is this frame, as RootPull.Look reads its entity — still pulled to this player
    // (IsBeingPickedUp, or ForcePickUp not decided yet), in (picked up, or the entity gone), or out of the pull (left lying)
    public enum Seen { Flying, Arrived, Dropped }
    // 결함 ① · 하6: one frame of the claimed drops (RootPull.Frame calls it once a frame; core-tests RF13 runs it). A drop still
    // flying keeps the bag's room for its item read now (room(item, variation), read once an item a frame); one that arrived
    // is in by the room read the frame before, less what the drops landing before it in this frame took (in turn, InOf); one
    // out of the pull is lost whole. arrived: some drop arrived (the goal check is asked for). Returns the records whose last
    // drop landed now (the caller writes their late note)
    public List<Rec> Frame(Func<Drop, Seen> look, Func<int, int, int> room, float now, out bool arrived)
    {
        arrived = false;
        var landed = new List<Rec>();
        var rooms = new Dictionary<long, int>(); var used = new Dictionary<long, int>();
        foreach (var r in _open)
            for (int i = r.Flying.Count - 1; i >= 0; i--)
            {
                var d = r.Flying[i];
                var seen = look(d);
                long key = ((long)d.Item << 32) | (uint)d.Variation;
                if (seen == Seen.Flying)
                {
                    if (!rooms.TryGetValue(key, out int roomNow)) { roomNow = room(d.Item, d.Variation); rooms[key] = roomNow; }
                    d.Room = roomNow; continue;
                }
                bool isIn = seen == Seen.Arrived;
                used.TryGetValue(key, out int took);
                int left = isIn && d.Room >= 0 ? Math.Max(0, d.Room - took) : -1;
                if (isIn) arrived = true;
                bool last = Landed(r, i, isIn, now, left, out int got);
                if (isIn) used[key] = took + got;
                if (last) landed.Add(r);
            }
        return landed;
    }
    // the arrived drops of a record, item id -> amount (the late note)
    public static Dictionary<int, int> ArrivedCounts(Rec r)
    {
        var d = new Dictionary<int, int>();
        foreach (var a in r.Arrived) { d.TryGetValue(a.Item, out int n); d[a.Item] = n + a.Amount; }
        return d;
    }
    // Records due now, taken out of the open list: the bag is known (or BagWaitSeconds after the end passed: the rest of
    // the flying drops is let go) and the next start is known (or NextWaitSeconds passed); a record never ended after
    // OpenSeconds. The caller writes the late note (NotePending) and the line.
    public List<Rec> Close(float now)
    {
        var due = new List<Rec>();
        for (int i = 0; i < _open.Count; i++)
        {
            var r = _open[i];
            if (r.Done < 0f) { if (now - r.T0 < AIRootFast.OpenSeconds) continue; r.Done = now; r.End = "open"; }
            bool bagWait = now - r.Done >= AIRootFast.BagWaitSeconds;
            bool bagKnown = r.Bag >= 0f || r.Flying.Count == 0 && !r.NotePending || bagWait;
            bool nextKnown = r.Next >= 0f || now - r.Done >= AIRootFast.NextWaitSeconds;
            if (!bagKnown || !nextKnown) continue;
            r.Lost.AddRange(r.Flying); r.Flying.Clear();
            due.Add(r); _open.RemoveAt(i); i--;
        }
        return due;
    }
    static string Rel(Rec r, float t) => t < 0f ? "-" : "+" + AIFmt.F(t - r.T0, 2);
    static int Sum(List<Drop> l) { int n = 0; foreach (var d in l) n += d.Amount; return n; }
    // SKILL 뿌리 캐기 TIME: (x,y) t= src= mode= d0= reach= cd= swing= swings= gone= done= bag= next=(what) got= in= lost= end=
    public static string Line(Rec r)
    {
        var sb = new StringBuilder("SKILL 뿌리 캐기 TIME: (");
        sb.Append(r.X).Append(',').Append(r.Y).Append(") t=").Append(AIFmt.F(r.T0, 2)).Append(" src=").Append(r.Src == "" ? "-" : r.Src)
          .Append(" mode=fast")
          .Append(" d0=").Append(AIFmt.F(r.D0, 2)).Append(" reach=").Append(Rel(r, r.Reach)).Append(" cd=").Append(r.Cd < 0f ? "-" : AIFmt.F(r.Cd, 2))
          .Append(" swing=").Append(Rel(r, r.Swing))
          .Append(" swings=").Append(r.Swings).Append(" gone=").Append(Rel(r, r.Gone)).Append(" done=").Append(Rel(r, r.Done))
          .Append(" bag=").Append(Rel(r, r.Bag)).Append(" next=").Append(Rel(r, r.Next));
        if (r.Next >= 0f && r.NextWhat != "") sb.Append('(').Append(r.NextWhat).Append(')');
        sb.Append(" got=").Append(r.Got == "" ? "-" : r.Got);
        if (r.Claimed) sb.Append(" in=").Append(Sum(r.Arrived)).Append(" lost=").Append(Sum(r.Lost)); else sb.Append(" in=- lost=-");
        sb.Append(" end=").Append(r.End == "" ? "-" : r.End);
        return sb.ToString();
    }
}
