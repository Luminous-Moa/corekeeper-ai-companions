// AIQuickStackRules — the rules of the main base's quick stack while waiting (the slot lock way). Unity-free.
// One press of the game's 'quick stack to nearby chests' sends every unlocked carried slot whose (item, variation) a chest within
// 10 tiles holds. The rules here decide, slot by slot, what is locked before the press, repeat the game's own send for the gain and
// the landing, run the lock → press → unlock states, and settle what landed.
//   FirstHits           the entities the press sends to: the game's own order of what its query found, the first 20
//   Classify / Plan     each carried slot: Send / Lock / Leave, the game's send repeated, the extra locks for a chest's real room
//   StartWhy / BeginWhy why a round may not start (null: it may) — at the look, and again right before it starts
//   QsState.Step        the states; the game side posts the one request a step asks for and reports what it read
//   Land                the landing: my decrease and each chest's increase per (item, variation), the ledger rows, the event's counts
// A round is Busy while it holds the wait (a phase); it Owns its locks from the start until they are read all off with no request
// in flight. The two end together, except when the unlock's upper limit gives the wait back first: then the locks are still taken
// off in the background and a save still writes them unlocked.
using System;
using System.Collections.Generic;

public enum QsClass { Leave, Lock, Send }
public enum QsPhase { None, Locking, Pressing, SettleAndUnlock, UnlockOnly }
public enum QsRequest { None, Lock, Unlock, QuickStack }
public enum QsPressGate { Go, Hold, GiveUp }

// one hit of the game's query round the player: the entity it hit (Key: its own number), the hit's distance, where the entity stands
public struct QsHit { public int Key; public float Distance, X, Z; }

// one carried slot that holds something
public sealed class QsSlot
{
    public int Slot; public string Item = ""; public int Variation, Amount; public bool Stackable = true;
    public bool Main;                           // in the main bag (hotbar included); false: a pouch
    public ShareKind Kind; public bool Foretold;   // Foretold: a torch shown in a report within the foretold time
    public bool OwedOthers, UnusedCarry, Hand;
    public bool Locked;                         // the slot's lock as read now
}
// one slot of a receiving entity (Item "": empty)
public sealed class QsChestSlot { public string Item = ""; public int Variation, Amount; public bool Stackable = true; }
// one entity the game's press may send to, in the game's order (nearest first)
public sealed class QsChest
{
    public string Id = "";       // the entity's own id (never shown)
    public string Where = "";    // its board key (chest:<ID>@x,y); "" when it has none
    public bool Approved;        // a role chest of the main base whose every content is in place
    public float X, Y;
    public readonly List<QsChestSlot> Slots = new List<QsChestSlot>();
}
public sealed class QsSend { public int Slot, Chest; public string Item = ""; public int Variation, Amount; public bool Main; }
public sealed class QsPlan
{
    public readonly Dictionary<int, QsClass> Class = new Dictionary<int, QsClass>();
    public readonly Dictionary<int, string> Why = new Dictionary<int, string>();   // why a slot is kept ("" for a pure surplus slot)
    public readonly List<int> LockSlots = new List<int>();   // class Lock, ascending
    public readonly List<QsSend> Sends = new List<QsSend>();
    public readonly List<int> RoomLocked = new List<int>();  // locked only because a chest's real room would overflow
    public int Gain;
}
public sealed class QsStartFacts
{
    public bool SortActive, InMainBase, InCharge, Combat, ReportBusy, TidyBusy, DepositRunning, TidyWaitRunning, SkillRunning, OthersBusy, RoundDone, Busy, Owns;
    public int Enemies, LockedSlots, OwedRows, TidyRows;
}
// another joined member as the serialization reads it
public sealed class QsOther
{
    public bool QuickStackBusy, ChestSkillRunning, InMainBase;
    public float X, Y;
}
public struct QsStepOut
{
    public QsRequest Post; public int Slot;   // post this one request (None: none this tick)
    public bool Press;                        // re-read and post the press now
    public bool Settle;                       // read the landing now
    public bool Ended, Timeout;               // the round gave the wait back this tick (Timeout: by the unlock's upper limit — it still owns its locks)
    public bool Released;                     // the locks a round still owned after its upper limit are read all off now
}
public sealed class QsTickFacts
{
    public float Now;
    public bool InFlightConsumed;             // the request in flight was applied by the server
    // the slots of the round's lock scope (the carried ones and those it posted a toggle for) whose lock reads true — empty slots too, ascending
    public IList<int> LockedNow = new List<int>();
    public string Abort;                      // while locking: why the round may not press (null: it may)
}
public sealed class QsSnapKey { public string Item = ""; public int Variation, Before; }
public sealed class QsLandFacts
{
    public IList<QsSnapKey> Sent = new List<QsSnapKey>();                                  // the keys sent and my count of each before
    public Func<string, int, int> BagNow = (i, v) => 0;                                    // my count of a key now
    public IList<QsChest> Chests = new List<QsChest>();                                    // R as pressed
    public Func<string, IDictionary<(string, int), int>> ChestBefore = _ => null, ChestNow = _ => null;   // a chest's counts by key
    public ICollection<string> Overlap = new HashSet<string>();                            // chests another chest skill worked at meanwhile
    public bool TimedOut;
}
public sealed class QsLanding
{
    public bool Done, Any;
    public readonly List<(string chest, string where, string item, int n)> Stored = new List<(string, string, string, int)>();
    public readonly List<(string item, string where)> TidyPuts = new List<(string, string)>();
    public int Kinds, Count, Chests, UnknownKinds, UnknownCount;
}

public sealed class QsState
{
    public QsPhase Phase { get; private set; }
    public readonly List<int> PlanLockSlots = new List<int>();
    public QsRequest InFlight { get; private set; }
    public float StartX, StartY;
    public float PhaseDeadline { get; private set; }
    public float UnlockDeadline { get; private set; }
    public float LandDeadline { get; private set; }
    public bool Pressed { get; private set; }   // the press was applied by the server
    public bool Landed { get; private set; }
    // the round's locks may still be on, or a request of its is not applied yet: from the start until the locks are read all off
    // with nothing in flight
    public bool Owns { get; private set; }
    // every slot the round posted a toggle for. With the carried slots it is where the round's locks are looked for and what a
    // save masks: a pouch taken off in the middle leaves the carried slots, its locked slots do not leave this
    public readonly HashSet<int> PostedSlots = new HashSet<int>();
    public bool RoundDone;                      // this wait already ran its round
    public bool LockedSaid;                     // 'slots already locked' was logged for this wait
    public string EndWhy { get; private set; } = "";

    // the round holds the wait (and the other members' rounds): the one definition every reader uses
    public bool Busy => Phase != QsPhase.None;
    // from the first lock until the press is applied: no idle reflex may swap the bag
    public bool HoldsReflex => Phase == QsPhase.Locking || Phase == QsPhase.Pressing;

    public void NewRound() { RoundDone = false; LockedSaid = false; }

    public void Begin(IList<int> lockSlots, float x, float y, float now)
    {
        PlanLockSlots.Clear(); if (lockSlots != null) PlanLockSlots.AddRange(lockSlots);
        PostedSlots.Clear();
        StartX = x; StartY = y;
        Phase = QsPhase.Locking; Owns = true; RoundDone = true; Pressed = false; Landed = false; EndWhy = "";
        PhaseDeadline = now + AIQuickStackRules.LockSeconds(PlanLockSlots.Count);
    }
    public void Posted(QsRequest kind, int slot, float now)
    {
        InFlight = kind;
        if (kind == QsRequest.QuickStack) PhaseDeadline = now + AIQuickStackRules.PressSeconds;
        else if (slot >= 0) PostedSlots.Add(slot);
    }
    // the press was not posted (the re-read failed, or the queue refused): the locks are taken off, nothing is pressed
    public void ToUnlockOnly(string why, float now)
    {
        if (Phase == QsPhase.None || Phase == QsPhase.UnlockOnly || Phase == QsPhase.SettleAndUnlock) return;
        Phase = QsPhase.UnlockOnly; EndWhy = why ?? ""; UnlockDeadline = now + AIQuickStackRules.UnlockMaxSeconds;
    }
    public void LandedNow() => Landed = true;
    // everything of the round is forgotten: its end with the locks read off, or the character is another
    public void Reset() { Phase = QsPhase.None; InFlight = QsRequest.None; Owns = false; Pressed = false; Landed = false; PlanLockSlots.Clear(); PostedSlots.Clear(); }

    public QsStepOut Step(QsTickFacts f)
    {
        var o = new QsStepOut { Slot = -1 };
        if (f == null) return o;
        int locked = f.LockedNow?.Count ?? 0;
        if (Phase == QsPhase.None && !Owns) return o;
        if (InFlight != QsRequest.None && f.InFlightConsumed)
        {
            if (InFlight == QsRequest.QuickStack)
            {
                Pressed = true; LandDeadline = f.Now + AIQuickStackRules.LandSeconds;
                if (Phase == QsPhase.Pressing) { Phase = QsPhase.SettleAndUnlock; UnlockDeadline = f.Now + AIQuickStackRules.UnlockMaxSeconds; }
            }
            InFlight = QsRequest.None;
        }
        if (Phase == QsPhase.None)
        {
            // the wait was given back at the upper limit and the round still owns locks: they come off in the background — never a
            // new toggle over a request the server has not applied
            if (InFlight != QsRequest.None) return o;
            if (locked > 0) { o.Post = QsRequest.Unlock; o.Slot = f.LockedNow[0]; return o; }
            Owns = false; PostedSlots.Clear(); o.Released = true;
            return o;
        }
        if (Phase == QsPhase.Locking)
        {
            if (f.Abort != null || f.Now > PhaseDeadline) ToUnlockOnly(f.Abort ?? "잠그는 시간 초과", f.Now);
            else
            {
                if (InFlight != QsRequest.None) return o;
                foreach (int s in PlanLockSlots)
                    if (!Has(f.LockedNow, s)) { o.Post = QsRequest.Lock; o.Slot = s; return o; }
                Phase = QsPhase.Pressing; PhaseDeadline = f.Now + AIQuickStackRules.PressSeconds;
            }
        }
        if (Phase == QsPhase.Pressing)
        {
            if (InFlight == QsRequest.None) { o.Press = true; return o; }
            // posted and not applied within its time: the locks stay until the server applies it or the upper limit ends the round
            if (f.Now > PhaseDeadline) { Phase = QsPhase.SettleAndUnlock; UnlockDeadline = f.Now + AIQuickStackRules.UnlockMaxSeconds; }
            return o;
        }
        // UnlockOnly / SettleAndUnlock
        if (f.Now > UnlockDeadline)
        {
            // the upper limit gives back only the wait (and the other members' turn): the request in flight, the slots toggled and
            // the ownership of the locks stay, so the unlock goes on above and a save still masks them
            o.Ended = o.Timeout = true; EndWhy = "해제 상한";
            Phase = QsPhase.None; Pressed = false; Landed = false; PlanLockSlots.Clear();
            return o;
        }
        if (InFlight != QsRequest.None) return o;   // never judged or ended over a request the server has not applied
        bool settle = Phase == QsPhase.SettleAndUnlock;
        if (settle && !Landed) o.Settle = true;
        if (locked > 0) { o.Post = QsRequest.Unlock; o.Slot = f.LockedNow[0]; return o; }
        if (!settle || Landed) { o.Ended = true; Reset(); }
        return o;
    }
    static bool Has(IList<int> l, int v) { if (l != null) for (int i = 0; i < l.Count; i++) if (l[i] == v) return true; return false; }
}

public static class AIQuickStackRules
{
    public const float Radius = 10f;            // the game's reach for the press
    public const int MaxChests = 20;            // and the most entities it sends to
    public const int StackMax = 9999;           // the game's stack size in the press's own arithmetic
    public const float LockBaseSeconds = 2f, LockPerSlotSeconds = 0.15f, PressSeconds = 6f, LandSeconds = 6f, UnlockMaxSeconds = 30f, MoveAwayTiles = 0.5f;
    public const int MinGain = 2;
    public const float ChestSkillReach = 3f;    // a member's chest skill works within this many tiles of the member
    public const string DoingText = "근처 기지 상자에 빠른 쌓기 중";

    public const float DistanceMargin = 0.05f;  // the game's margin for two hit distances that count as one
    public const float EnemyLookSeconds = 0.25f;   // while locking: how often the enemies in view are looked at again (the press looks itself)

    public static float LockSeconds(int slots) => LockBaseSeconds + Math.Max(0, slots) * LockPerSlotSeconds;
    // a save writes the round's slots unlocked while it holds the wait and while it still owns locks after giving the wait back
    public static bool MasksSave(bool busy, bool owns) => busy || owns;
    // where a round's locks are looked for and what a save masks: the carried slots and every slot the round posted a toggle for
    public static bool InLockScope(int slot, ICollection<int> carried, ICollection<int> posted)
        => carried != null && carried.Contains(slot) || posted != null && posted.Contains(slot);
    // the chests near a running chest skill are noted from the press's posting until the landing is read — the tick that reads
    // the press applied reads the landing at once, so the watch must not begin only after that
    public static bool WatchOverlap(QsPhase phase, QsRequest inFlight, bool pressed, bool landed)
        => phase == QsPhase.Pressing && inFlight == QsRequest.QuickStack || phase == QsPhase.SettleAndUnlock && !landed && (pressed || inFlight == QsRequest.QuickStack);
    // right before the press: a request that changes the bag (the cursor's item put away, …) is not applied yet — the press waits
    // for it and reads the classes again, and gives up when its time is over
    public static QsPressGate PressGate(bool bagRequestPending, float now, float pressDeadline)
        => !bagRequestPending ? QsPressGate.Go : now <= pressDeadline ? QsPressGate.Hold : QsPressGate.GiveUp;

    // ---- the entities the press sends to
    // the game's order of two hits (InventoryUtility.EntityDistance.CompareTo): distances within the margin of each other count as
    // one and go by x, then z; else the nearer first
    public static int CompareHits(QsHit a, QsHit b)
    {
        if ((float)Math.Abs(a.Distance - b.Distance) <= DistanceMargin) { int c = a.X.CompareTo(b.X); return c != 0 ? c : a.Z.CompareTo(b.Z); }
        return a.Distance.CompareTo(b.Distance);
    }
    // The first `max` hits in the game's order, as indexes into hits. The game's comparison is not transitive (a chain of distances
    // each within the margin of the next), so the order its sort gives is only known when every pair of the result is in order:
    // then any sort gives this one list. false: no such order — the entities the game would send to are not known (the caller
    // gives the round up). Two hits of one entity may stand either way.
    public static bool FirstHits(IList<QsHit> hits, int max, List<int> into)
    {
        if (into == null) return false;
        into.Clear();
        if (hits == null) return false;
        var order = new List<int>(hits.Count);
        for (int i = 0; i < hits.Count; i++)
        {
            int j = order.Count;
            while (j > 0 && CompareHits(hits[i], hits[order[j - 1]]) < 0) j--;
            order.Insert(j, i);
        }
        for (int i = 0; i < order.Count; i++)
            for (int j = i + 1; j < order.Count; j++)
            {
                int c = CompareHits(hits[order[i]], hits[order[j]]);
                if (c > 0 || c == 0 && hits[order[i]].Key != hits[order[j]].Key) return false;
            }
        for (int i = 0; i < order.Count && i < max; i++) into.Add(order[i]);
        return true;
    }

    public static bool MovedAway(float x, float y, float sx, float sy) { float dx = x - sx, dy = y - sy; return dx * dx + dy * dy >= MoveAwayTiles * MoveAwayTiles; }
    // ⑥ stays open while a round runs; its every-second wake waits for the round to end
    public static bool KeepsWait(bool hasPut, bool busy) => hasPut || busy;
    public static bool WakeWait(bool hasPut, bool busy, bool running, bool reportBusy, bool inCharge) => hasPut && !busy && !running && !reportBusy && inCharge;

    // ---- the slot classes
    // why a slot is kept whatever the tidy's count says (null: the tidy's count decides)
    public static string FixedWhy(QsSlot s)
    {
        if (s == null) return "칸 없음";
        if (!s.Main) return "파우치";
        if (s.Variation != 0) return "변형";
        if (s.Kind == ShareKind.Food) return "음식";
        if (s.Kind == ShareKind.Healing) return "치료품";
        if (s.Kind == ShareKind.Station) return "시설";
        if (s.OwedOthers) return "남의 몫";
        if (s.UnusedCarry) return "안 쓰는 장비 운반";
        if (s.Hand) return "손";
        if (!s.Stackable) return "안 쌓이는 물건";
        if (s.Kind == ShareKind.Torch && !s.Foretold) return "예고 전 횃불";
        return null;
    }
    // the slots kept in the bag: the fixed ones, and per item the first slots (hotbar, then the bag, ascending) that hold what the
    // tidy does not put — the slot the count ends in stays whole
    public static Dictionary<int, string> Kept(IList<QsSlot> slots, IDictionary<string, int> put)
    {
        var kept = new Dictionary<int, string>();
        var free = new Dictionary<string, List<QsSlot>>(StringComparer.Ordinal);
        if (slots == null) return kept;
        foreach (var s in slots)
        {
            if (s == null || string.IsNullOrEmpty(s.Item)) continue;
            string why = FixedWhy(s);
            if (why != null) { kept[s.Slot] = why; continue; }
            if (!free.TryGetValue(s.Item, out var l)) free[s.Item] = l = new List<QsSlot>();
            l.Add(s);
        }
        foreach (var kv in free)
        {
            var l = kv.Value; l.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            int sum = 0; foreach (var s in l) sum += Math.Max(0, s.Amount);
            int need = Math.Max(0, sum - Math.Max(0, put != null && put.TryGetValue(kv.Key, out int p) ? p : 0));
            int acc = 0;
            foreach (var s in l)
            {
                if (acc >= need) break;
                kept[s.Slot] = "남길 수량"; acc += Math.Max(0, s.Amount);
            }
        }
        return kept;
    }
    static bool HasKey(QsChest c, string item, int variation)
    {
        if (c != null) foreach (var x in c.Slots) if (x != null && x.Item == item && x.Variation == variation) return true;
        return false;
    }
    // each carried slot's class by the keys the receiving entities hold: a kept slot any entity could take is locked; a surplus slot
    // goes only when every entity that holds its key is approved
    public static QsPlan Classify(IList<QsSlot> slots, IDictionary<string, int> put, IList<QsChest> chests)
    {
        var plan = new QsPlan();
        if (slots == null) return plan;
        var kept = Kept(slots, put);
        foreach (var s in slots)
        {
            if (s == null || string.IsNullOrEmpty(s.Item)) continue;
            bool any = false, unapproved = false;
            if (chests != null) foreach (var c in chests) if (HasKey(c, s.Item, s.Variation)) { any = true; if (!c.Approved) unapproved = true; }
            bool keep = kept.TryGetValue(s.Slot, out string why);
            plan.Why[s.Slot] = keep ? why : "";
            plan.Class[s.Slot] = !any ? QsClass.Leave : keep || unapproved ? QsClass.Lock : QsClass.Send;
            if (!keep && unapproved) plan.Why[s.Slot] = "승인되지 않은 상자와 같은 종류";
        }
        return plan;
    }

    // ---- the game's send (InventoryUtility.QuickStackToNearbyChests): slots ascending, entities nearest first, an entity's room read
    // once and kept in the game's own way — a new stack's room is added whole and what went into it is not taken off
    sealed class Room
    {
        public readonly Dictionary<(string, int), int> Space = new Dictionary<(string, int), int>(), Real = new Dictionary<(string, int), int>();
        public int Free, RealFree;
    }
    static Room RoomOf(QsChest c)
    {
        var r = new Room();
        foreach (var x in c.Slots)
        {
            if (x == null || string.IsNullOrEmpty(x.Item)) { r.Free++; r.RealFree++; continue; }
            int room = x.Stackable ? StackMax - x.Amount : 0;
            var k = (x.Item, x.Variation);
            r.Space[k] = (r.Space.TryGetValue(k, out int a) ? a : 0) + room;
            r.Real[k] = (r.Real.TryGetValue(k, out int b) ? b : 0) + Math.Max(0, room);
        }
        return r;
    }
    // skip: the slots the press passes over (locked). spill: the slots whose send would not fit an entity's real room
    public static List<QsSend> Simulate(IList<QsSlot> slots, ICollection<int> skip, IList<QsChest> chests, ICollection<int> spill = null)
    {
        var sends = new List<QsSend>();
        if (slots == null || chests == null) return sends;
        var order = new List<QsSlot>(slots); order.RemoveAll(s => s == null || string.IsNullOrEmpty(s.Item));
        order.Sort((a, b) => a.Main != b.Main ? (a.Main ? -1 : 1) : a.Slot.CompareTo(b.Slot));
        var rooms = new Room[chests.Count];
        foreach (var s in order)
        {
            if (skip != null && skip.Contains(s.Slot)) continue;
            int left = s.Amount; var k = (s.Item, s.Variation);
            for (int i = 0; i < chests.Count && left > 0; i++)
            {
                var r = rooms[i] ?? (rooms[i] = RoomOf(chests[i]));
                if (!r.Space.TryGetValue(k, out int space) || space == 0 && r.Free <= 0) continue;
                int amount;
                if (s.Stackable)
                {
                    int n1 = Math.Min(left, space), rest = left - n1;
                    int stacks = Math.Min(r.Free, (int)Math.Ceiling(rest / (double)StackMax));
                    int n2 = Math.Min(stacks * StackMax, rest);
                    amount = n1 + n2;
                    r.Space[k] = space + stacks * StackMax - n1; r.Free -= stacks;
                    // what really fits: the stacks there first, then whole free slots
                    int fill = Math.Min(amount, r.Real.TryGetValue(k, out int real) ? real : 0), over = amount - fill;
                    int need = (int)Math.Ceiling(over / (double)StackMax);
                    if (need > r.RealFree) spill?.Add(s.Slot);
                    else { r.Real[k] = real - fill + need * StackMax - over; r.RealFree -= need; }
                }
                else
                {
                    amount = left; r.Free--;
                    if (r.RealFree <= 0) spill?.Add(s.Slot); else r.RealFree--;
                }
                if (amount > 0) sends.Add(new QsSend { Slot = s.Slot, Chest = i, Item = s.Item, Variation = s.Variation, Amount = amount, Main = s.Main });
                left -= amount;
            }
        }
        return sends;
    }
    // the classes, then the send repeated with a slot more locked each time one would overflow an entity's real room; the gain is how
    // many of the tidy's rows the press empties whole
    public static QsPlan Plan(IList<QsSlot> slots, IDictionary<string, int> put, IList<QsChest> chests, IList<(string item, int count)> tidy)
    {
        var plan = Classify(slots, put, chests);
        var skip = new HashSet<int>();
        if (slots != null) foreach (var s in slots) if (s != null && (s.Locked || plan.Class.TryGetValue(s.Slot, out var c) && c == QsClass.Lock)) skip.Add(s.Slot);
        for (int guard = 0; guard <= (slots?.Count ?? 0); guard++)
        {
            var spill = new HashSet<int>();
            var sends = Simulate(slots, skip, chests, spill);
            if (spill.Count == 0) { plan.Sends.AddRange(sends); break; }
            foreach (int s in spill) { skip.Add(s); plan.Class[s] = QsClass.Lock; plan.Why[s] = "상자의 실제 자리 초과"; plan.RoomLocked.Add(s); }
        }
        foreach (var kv in plan.Class) if (kv.Value == QsClass.Lock) plan.LockSlots.Add(kv.Key);
        plan.LockSlots.Sort((a, b) => a.CompareTo(b));
        plan.Gain = Gain(plan.Sends, tidy);
        return plan;
    }
    public static int Gain(IList<QsSend> sends, IList<(string item, int count)> tidy)
    {
        if (sends == null || tidy == null) return 0;
        var sent = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in sends) if (s.Main && s.Variation == 0) sent[s.Item] = (sent.TryGetValue(s.Item, out int n) ? n : 0) + s.Amount;
        var seen = new HashSet<string>(StringComparer.Ordinal); int gain = 0;
        foreach (var t in tidy)
            if (!string.IsNullOrEmpty(t.item) && t.count > 0 && seen.Add(t.item) && sent.TryGetValue(t.item, out int n) && n >= t.count) gain++;
        return gain;
    }
    // a slot classed Lock that reads unlocked: the press would send it
    public static bool LockMissing(QsPlan plan, IList<QsSlot> slots)
    {
        if (plan == null || slots == null) return false;
        foreach (var s in slots) if (s != null && !s.Locked && plan.Class.TryGetValue(s.Slot, out var c) && c == QsClass.Lock) return true;
        return false;
    }

    // ---- the start
    public static string StartWhy(QsStartFacts f)
    {
        if (f == null) return "사실 없음";
        if (!f.SortActive) return "상자 분류 꺼짐";
        if (f.Busy) return "이미 진행 중";
        if (f.Owns) return OwnsWhy;
        if (f.RoundDone) return "이번 대기에 이미 함";
        if (!f.InMainBase) return "본 기지 밖";
        if (!f.InCharge) return "대기 중이 아님";
        if (f.Combat) return "전투 중";
        if (f.Enemies > 0) return "적이 보임";
        if (f.ReportBusy) return "보고 답 기다림";
        if (f.TidyBusy || f.DepositRunning || f.TidyWaitRunning) return "정리·맡기기 진행 중";
        if (f.SkillRunning) return "다른 행동이 진행 중";
        if (f.OwedRows > 0) return "남의 몫 맡기기가 남음";
        if (f.TidyRows < MinGain) return "정리 줄 부족";
        if (f.LockedSlots > 0) return LockedWhy;
        if (f.OthersBusy) return OthersWhy;
        return null;
    }
    public const string LockedWhy = "이미 잠긴 칸이 있음", OthersWhy = "다른 멤버가 기지 상자를 쓰는 중", OwnsWhy = "앞 회차의 잠금을 아직 푸는 중";
    // Right before a round starts. The look that found it was a frame ago, so what may have changed since is read again here:
    // another member started its round (or a chest skill) meanwhile, a slot got locked. null: it starts, and is Busy from then on.
    public static string BeginWhy(bool found, bool busy, bool owns, bool othersBlock, int lockedSlots)
        => !found ? "찾아 둔 회차 없음" : busy ? "이미 진행 중" : owns ? OwnsWhy : othersBlock ? OthersWhy : lockedSlots > 0 ? LockedWhy : null;
    // the deposits still to make before a round: the items of the member's owed entries that go into a chest of the base it stands
    // in and are in the bag now (each item once)
    public static int OwedRows(IEnumerable<(string item, int count, bool here)> owed, Func<string, int> inBag)
    {
        if (owed == null || inBag == null) return 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in owed) if (o.here && o.count > 0 && !string.IsNullOrEmpty(o.item) && inBag(o.item) > 0) seen.Add(o.item);
        return seen.Count;
    }
    // while locking: why the round may not press (null: it may) — the locks are then taken off without a press
    public static string AbortWhy(bool combat, int enemies, bool goalOrPlan, bool hostHeld, bool inMainBase, bool reportBusy, bool skillRunning, bool moved)
        => combat ? "전투" : enemies > 0 ? "적이 보임" : goalOrPlan ? "목표·계획이 생김" : hostHeld ? "호스트가 멈춤" : !inMainBase ? "본 기지를 벗어남"
            : reportBusy ? "보고 답 기다림" : skillRunning ? "다른 행동이 시작됨" : moved ? "시작 자리에서 벗어남" : null;
    // another member's round in the same base, or its running chest skill in the main base or within the press's reach of me
    public static bool OthersBlock(IList<QsOther> others, float x, float y)
    {
        if (others == null) return false;
        foreach (var o in others)
        {
            if (o == null) continue;
            if (o.QuickStackBusy) return true;
            if (o.ChestSkillRunning && (o.InMainBase || Within(o.X, o.Y, x, y, Radius + ChestSkillReach))) return true;
        }
        return false;
    }
    public static bool Within(float x, float y, float cx, float cy, float r) { float dx = x - cx, dy = y - cy; return dx * dx + dy * dy <= r * r; }
    // the chests a chest skill running at (x, y) may be working at
    public static void NoteOverlap(ICollection<string> overlap, IList<QsChest> chests, float x, float y)
    {
        if (overlap == null || chests == null) return;
        foreach (var c in chests) if (c != null && Within(c.X, c.Y, x, y, ChestSkillReach)) overlap.Add(c.Id);
    }

    // ---- the landing
    public static Dictionary<(string, int), int> Counts(QsChest c)
    {
        var d = new Dictionary<(string, int), int>();
        if (c != null) foreach (var x in c.Slots) if (x != null && !string.IsNullOrEmpty(x.Item)) { var k = (x.Item, x.Variation); d[k] = (d.TryGetValue(k, out int n) ? n : 0) + (x.Stackable ? x.Amount : 1); }
        return d;
    }
    public static QsLanding Land(QsLandFacts f)
    {
        var res = new QsLanding();
        if (f == null) return res;
        var dec = new Dictionary<(string, int), int>(); int total = 0;
        foreach (var k in f.Sent)
        {
            if (k == null) continue;
            int d = Math.Max(0, k.Before - f.BagNow(k.Item, k.Variation));
            dec[(k.Item, k.Variation)] = d; total += d;
        }
        if (total == 0) { res.Done = true; return res; }
        // each chest's increase per key, and whether a key I did not send grew there
        var inc = new List<Dictionary<(string, int), int>>(); var foreign = new List<bool>();
        var sum = new Dictionary<(string, int), int>();
        foreach (var c in f.Chests)
        {
            var d = new Dictionary<(string, int), int>(); bool other = false;
            var before = c == null ? null : f.ChestBefore(c.Id); var now = c == null ? null : f.ChestNow(c.Id);
            if (now != null)
                foreach (var kv in now)
                {
                    int grew = Math.Max(0, kv.Value - (before != null && before.TryGetValue(kv.Key, out int b) ? b : 0));
                    if (grew <= 0) continue;
                    if (dec.TryGetValue(kv.Key, out int mine) && mine > 0) { d[kv.Key] = grew; sum[kv.Key] = (sum.TryGetValue(kv.Key, out int s) ? s : 0) + grew; }
                    else other = true;
                }
            inc.Add(d); foreign.Add(other);
        }
        bool all = true;
        foreach (var kv in dec) if (kv.Value > 0 && (sum.TryGetValue(kv.Key, out int s) ? s : 0) < kv.Value) all = false;
        if (!all && !f.TimedOut) return res;
        res.Done = true; res.Any = true; res.Count = total;
        var best = new Dictionary<string, (string where, int n)>(StringComparer.Ordinal);
        var chestsSeen = new HashSet<string>(StringComparer.Ordinal); int clean = 0;
        foreach (var kv in dec)
        {
            if (kv.Value <= 0) continue;
            res.Kinds++;
            int left = kv.Value, stored = 0;
            bool over = (sum.TryGetValue(kv.Key, out int s) ? s : 0) > kv.Value;   // more grew than I sent: someone else put the same kind in
            for (int i = 0; i < f.Chests.Count; i++)
            {
                var c = f.Chests[i];
                if (c == null || !inc[i].TryGetValue(kv.Key, out int grew) || grew <= 0) continue;
                chestsSeen.Add(c.Id);
                if (over || foreign[i] || f.Overlap != null && f.Overlap.Contains(c.Id) || !c.Approved) continue;
                int n = Math.Min(grew, left); if (n <= 0) continue;
                res.Stored.Add((c.Id, c.Where, kv.Key.Item1, n)); left -= n; stored += n;
                if (!best.TryGetValue(kv.Key.Item1, out var b) || n > b.n) best[kv.Key.Item1] = (c.Where, n);
            }
            clean += stored;
            if (stored < kv.Value) { res.UnknownKinds++; res.UnknownCount += kv.Value - stored; }
        }
        foreach (var kv in best) res.TidyPuts.Add((kv.Key, kv.Value.where));
        res.TidyPuts.Sort((a, b) => string.CompareOrdinal(a.item, b.item));
        res.Chests = chestsSeen.Count;
        return res;
    }
    public static string EventText(int kinds, int count, int chests, int unknownKinds, int unknownCount)
        => $"tidy: 빠른 쌓기 {kinds}종 {count}개 → 기지 상자 {chests}곳{(unknownCount > 0 ? $"({unknownKinds}종 {unknownCount}개는 착지 확인 못 함)" : "")}";
}
