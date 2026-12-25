// AIBasePlanSlots — 기지 설계 ①단계 B9 (설계 2026-11-15-기지설계-1단계 design.md 2.3 · 4.1 · 6.1 · 9장 B9 줄): placing a base item
// (a crafting station, a chest, a cooking pot) in the main base on the design's slots. Unity-free (core-tests BASEPLANSLOTS).
//   (InMainBase, 2.3 M7: moved — 기지범위-판정-통일 2026-11-26 — to the shared judgement AIShareBases.MainAt, read by AIBasePlanPlace.InMain.
//                Its range is true on the moat's water too (S4 96e8c65e · 51b674d3: the moat counted outside the wall); that is the
//                base by the user's decision, and no slot is ever on water (the slot filler's '.' ',' '=' 'g' only, 고침 6 · 9).)
//   Fits · Pick  (2.3 SlotFor, G2) a free slot for the item: its own item first, then a generic one of its kind ("station" · "chest")
//                of the same size, then a bigger generic one (a 1x1 pot in a 2x2 station slot); the design's order within each (the
//                filler's: near the base point first). Not a slot another member holds (60 s, held on while its walk goes on), not
//                one left out for this member for a while (no way there: 3 min, 6.3), not placed · blocked · bad.
//   Decide       (6.1 · 4.1 · 3판 2.4) the hook's answer: Old (as before: off, not a base item, outside the main base), Place (the
//                slot in reach), Walk (the slot far: the walk to it), Wait (no design yet and the first one on its way — 3 min a world ·
//                base point · design generation, 3판 N6b; slots of the size there but busy: 3 min; the slot's tiles being dug: 3 min with
//                no progress), Defer (3판: the item is not placed now and the step ends blocked — the planner plans again: no design and
//                none coming or the wait over, the design failed, no slot of the size (at once, the S-slot signal), busy 3 min, digging 3
//                min with no progress, stuck · claude down) — never placed elsewhere (확정 Q3′, 사용자 결정 1, 3판 "기지 밖에 놓는거 별로").
using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>The slots held by members (2.3 G2): slot id → the member and until when (ms). One a world (the game keeps it).</summary>
public sealed class PlanSlotHolds
{
    public const long HoldMs = 60_000;          // 2.3: a slot picked is held 60 s; held on while the member's walk to it goes on
    public const long NoWayMs = 3 * 60_000;     // 6.3: a slot with no way there (review-b9 확인 6: or that cannot take the item from beside it) is left out 3 min for that member
    readonly Dictionary<string, (string member, long until)> _held = new Dictionary<string, (string member, long until)>(StringComparer.Ordinal);
    readonly Dictionary<string, long> _noWay = new Dictionary<string, long>(StringComparer.Ordinal);   // "member|slot" → until
    readonly Dictionary<string, string> _noWayWhy = new Dictionary<string, string>(StringComparer.Ordinal);
    readonly HashSet<string> _slotSide = new HashSet<string>(StringComparer.Ordinal);                // review-b9-fix2 확인 3: "member|slot" left out for the slot's own cause
    object _design;                            // review-b9 좋음 11: the design (its slots list) the holds and left-outs are of

    public bool HeldByOther(string id, string member, long now) => _held.TryGetValue(id ?? "", out var h) && h.until > now && h.member != member;
    public string Holder(string id, long now) => _held.TryGetValue(id ?? "", out var h) && h.until > now ? h.member : null;
    /// <summary>The slot this member holds now (null none) — the hook keeps to it while it is still free.</summary>
    public string HeldBy(string member, long now) { foreach (var kv in _held) if (kv.Value.member == member && kv.Value.until > now) return kv.Key; return null; }
    public void Hold(string id, string member, long now)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(member)) return;
        foreach (var k in new List<string>(_held.Keys)) if (k != id && _held[k].member == member) _held.Remove(k);   // one slot a member
        _held[id] = (member, now + HoldMs);
    }
    /// <summary>The member's slot let go (placed, the step skipped by the share check, the step ended). Returns the slot id or null.</summary>
    public string Release(string member)
    {
        foreach (var kv in _held) if (kv.Value.member == member) { _held.Remove(kv.Key); return kv.Key; }
        return null;
    }
    public void ReleaseSlot(string id) { if (id != null) _held.Remove(id); }
    /// <summary>
    /// The slot left out 3 min for this member. slotSide (review-b9-fix2 확인 3, HEAD): the cause is the slot's own — something on it,
    /// its tiles blocked (beside it, it cannot take the item); false: the member's — no way there, walls on the way, shut in, the search
    /// cap. Only a slot-side left-out counts toward busy → bad; a member-side one leaves the slot out for that member alone.
    /// </summary>
    public void NoWay(string id, string member, long now, bool slotSide = false, string why = null)
    {
        if (id == null || member == null) return;
        string k = member + "|" + id;
        _noWay[k] = now + NoWayMs;
        if (slotSide) _slotSide.Add(k); else _slotSide.Remove(k);
        if (!string.IsNullOrEmpty(why)) _noWayWhy[k] = why; else _noWayWhy.Remove(k);
    }
    public void ClearNoWay(string id, string member)
    {
        if (id == null || member == null) return;
        string k = member + "|" + id;
        _noWay.Remove(k); _slotSide.Remove(k); _noWayWhy.Remove(k);
    }
    public bool LeftOut(string id, string member, long now) => _noWay.TryGetValue(member + "|" + id, out long u) && u > now;
    public bool LeftOutInfo(string id, string member, long now, out long leftMs, out string why)
    {
        string k = member + "|" + id;
        if (_noWay.TryGetValue(k, out long u) && u > now)
        {
            leftMs = u - now;
            why = _noWayWhy.TryGetValue(k, out var w) ? w : "";
            return true;
        }
        leftMs = 0; why = ""; return false;
    }
    /// <summary>review-b9-fix2 확인 3: left out now for the slot's own cause (a busy stop counts on it).</summary>
    public bool LeftOutForSlot(string id, string member, long now) => LeftOut(id, member, now) && _slotSide.Contains(member + "|" + id);
    /// <summary>
    /// review-b9-fix 확인 B (HEAD): a busy stop (slots there, none usable — 3 min over) counted on each slot this member found it could not
    /// go to or place on (left out for it, not one another member holds). The count of that slot now; BusyBadAfter (3) in a row → the
    /// game writes it bad (then no free slot of the size: the S-slot way). A slot picked (placed in reach or walked to) starts again.
    /// </summary>
    public const int BusyBadAfter = 3;
    readonly Dictionary<string, int> _busy = new Dictionary<string, int>(StringComparer.Ordinal);
    public int BusyStop(string id) { if (string.IsNullOrEmpty(id)) return 0; _busy.TryGetValue(id, out int n); _busy[id] = ++n; return n; }
    public void BusyReset(string id) { if (id != null) _busy.Remove(id); }
    public int BusyCount(string id) => _busy.TryGetValue(id ?? "", out int n) ? n : 0;
    readonly Dictionary<string, long> _busyWait = new Dictionary<string, long>(StringComparer.Ordinal);   // "member|item" → the wait counted
    /// <summary>
    /// review-b9-fix 확인 B · review-b9-fix2 좋음 4 (Core, tested): a busy stop of this member's wait (waitSince: when the wait began) —
    /// counted once a wait (the stop is read each build), on each slot BusyOn gives (free, fitting, left out for its own cause, not held
    /// by another). The third in a row: the slot written bad (State), its hold and count let go. Returns the slots counted with their n.
    /// </summary>
    public List<(BasePlanSlot slot, int n)> CountBusy(IList<BasePlanSlot> slots, string item, int w, int h, string member, long now, long waitSince, string onlyId = null, ICollection<(int x, int y)> dig = null)
    {
        var res = new List<(BasePlanSlot slot, int n)>();
        if (slots == null || string.IsNullOrEmpty(member)) return res;
        string ek = member + "|" + item;
        if (_busyWait.TryGetValue(ek, out long since) && since == waitSince) return res;   // this wait counted already
        _busyWait[ek] = waitSince;
        foreach (var s in AIBasePlanSlots.BusyOn(slots, item, w, h, member, now, this, onlyId, dig))
        {
            int n = BusyStop(s.Id);
            if (n >= BusyBadAfter) { s.State = BasePlanSlot.Bad; ReleaseSlot(s.Id); BusyReset(s.Id); }
            res.Add((s, n));
        }
        return res;
    }
    readonly Dictionary<string, (string demand, int progress, long since)> _digWait = new Dictionary<string, (string demand, int progress, long since)>(StringComparer.Ordinal);
    /// <summary>백로그를 처리하는 데 필요한 굴착·봉쇄가 진척되면 대기 시간을 다시 잰다.</summary>
    public long DigWaited(string member, string demand, int progress, long now)
    {
        member = member ?? "";
        long since = !_digWait.TryGetValue(member, out var v) || v.demand != demand || progress > v.progress ? now : v.since;
        _digWait[member] = (demand, progress, since);
        return now - since;
    }
    public void ClearDigWait(string member) => _digWait.Remove(member ?? "");
    public void Clear() { _held.Clear(); _noWay.Clear(); _noWayWhy.Clear(); _slotSide.Clear(); _busy.Clear(); _busyWait.Clear(); _digWait.Clear(); _design = null; _judge = 0; }
    int _judge;                                // 3판 2.2-8: the judgement the design is of (0: not known)
    /// <summary>
    /// review-b9 좋음 11: a new design (another slots list: P1 · P2 · P4 · P5, ids from s1 again) — the holds and left-outs of the old one
    /// let go; true when it was new (the game clears its refusal counts then). null (no design now) changes nothing.
    /// 3판 2.2-8 (N2): judge — the judgement it is of; the same judgement's turn 2 replacing its turn 1 keeps each hold on the new slot of
    /// the same tile and kind (only a hold with none such is let go).
    /// </summary>
    public bool NewDesign(object design, int judge = 0)
    {
        if (design == null || ReferenceEquals(design, _design)) return false;
        bool had = _design != null;
        var held = new Dictionary<string, (string member, long until)>(_held);
        var oldSlots = _design as IList<BasePlanSlot>;
        bool sameJudge = had && judge != 0 && judge == _judge;
        _held.Clear(); _noWay.Clear(); _noWayWhy.Clear(); _slotSide.Clear(); _busy.Clear(); _busyWait.Clear(); _digWait.Clear(); _design = design; _judge = judge;
        if (sameJudge && oldSlots != null && design is IList<BasePlanSlot> newSlots)
            foreach (var kv in held)
            {
                BasePlanSlot o = null, n = null;
                foreach (var s in oldSlots) if (s.Id == kv.Key) { o = s; break; }
                if (o != null) foreach (var s in newSlots) if (s.X == o.X && s.Y == o.Y && s.State == BasePlanSlot.Free && AIBasePlanSlots.KindOf(s.Item) == AIBasePlanSlots.KindOf(o.Item)) { n = s; break; }
                if (n != null) _held[n.Id] = kv.Value;
            }
        return had;
    }
}

public enum PlanPlaceAct { Old, Place, Walk, Wait, Defer }

/// <summary>review-b9-fix 꼭 1 · 확인 D: Old — as before; Hook — the design's slots; WalkBack — the member walks back into the main base
/// first; Defer (3판 2.4-5) — a base item made ready outside the main base while a design is there (or coming): not placed there.</summary>
public enum PlanScope { Old, Hook, WalkBack, Defer }

public enum PlanNoSlotState { Requested = 0, Capped = 1, NotRequested = 2 }

public sealed class PlanPlaceAnswer
{
    public PlanPlaceAct Act = PlanPlaceAct.Old;
    public BasePlanSlot Slot;
    public string Why = "";
    public string Key = "";                     // the S-slot key (slot:station1x1 …) when no slot
    // 3판 2.4-4: why it is deferred — NoSlot · Busy · Digging · Hold (stuck, claude down) · NoDesign (none, failed, the wait over) · Outside
    public string Reason = "";
    public PlanNoSlotState NoSlotState;
    public int CapWaitMin;
    public const string NoSlot = "noslot", Busy = "busy", NamedFailed = "namedfailed", Digging = "digging", Hold = "hold", NoDesign = "nodesign", Outside = "outside";
    public static readonly PlanPlaceAnswer Old = new PlanPlaceAnswer();
}

/// <summary>What the hook knows when it asks (the game fills it; Decide reads only this).</summary>
public sealed class PlanPlaceAsk
{
    public bool On;                             // baseplan on (no baseplan.off)
    public bool BaseItem;                       // a crafting station, a chest or a cooking pot
    public bool InMainBase;                     // the place it is for is inside the main base (InMainBase)
    public bool HasPlan;                        // a design of the base point now
    public bool FirstPending;                   // no design (or one of another point) and the first one on its way (3판 2.4-1: brain.FirstComing)
    public bool FirstOver;                      // 3판 N6b: this generation's first-design wait (3 min) is over — no wait, deferred at once
    public long WaitedMs;                       // how long this member has waited for this item (0 the first look)
    public string Item = ""; public int W = 1, H = 1;
    public string Use = "";
    public BasePlanSlot Slot;                   // the slot picked (null none)
    public bool Near;                           // the slot is in reach to place from here (else the walk)
    public bool HoldStop; public string HoldWhy = "";   // brain.Hold: stuck · claude down → stop (사용자 결정 1)
    // review-b9 꼭 2 · 확인 6: free slots of this item's size are there but none can be used now (another member holds them, no way
    // there, nothing can be placed there now) — not an S-slot: no widening is waited for, the words say so
    public bool SlotsBusy;
    public bool NamedFailed;
    // 기지 넓히기 W1 (plan 2.4): no usable slot, but free ones of the item's size lie on tiles an open dig job still digs — the widening
    // is on its way: wait on it (no busy count, no bad), its words say the dig's progress (DigDug of DigAll). WaitedMs is then the time
    // since the required dig queue last made progress (PlanSlotHolds.DigWaited).
    public bool Digging; public int DigDug, DigAll;
    public PlanNoSlotState NoSlotState;
    public int CapWaitMin;
}

public sealed class SlotMatchOptions
{
    public bool HasPowerSource;
    public bool AllowUnpoweredFallback;
    public Func<BasePlanSlot, bool> IsPowered;
    public HashSet<string> ReservedUses;
    public bool UsedUnpoweredFallback;
}

public static class AIBasePlanSlots
{
    // 3판 2.4-2 (N6b): base items wait at most 3 min for the first design, a world · base point · design generation (11-22: start 13:02 →
    // the first design 13:03:12~48 + turn 1 at high 104 s at most + the queue)
    public const long FirstWaitMs = 3 * 60_000;
    public const long JudgeWaitMs = 3 * 60_000;    // 6.1 '한도': the busy slots / the dig waited 3 min → deferred
    public const long DeferMs = 20 * 60_000;       // 3판 2.4-4: a deferred item comes back after 20 min at most (AIBasePlanFlow.AutoGapMs)
    public const string Station = "station", Chest = "chest";

    /// <summary>3판 2.4: a base item's word for the members' lines (AIBasePlanAsk.NameOf: the host's words; else 상자 / 시설).</summary>
    public static string ItemWord(string item)
    {
        string n = AIBasePlanAsk.NameOf(item);
        return n != "" && n != item ? n : AIBasePlanRules.KindOf(item) == "store" ? "상자" : "시설";
    }
    /// <summary>3판 2.4-2: the first-design wait's line (said once a generation by the first member who waits).</summary>
    public static string FirstWaitText(string item) => $"기지 배치를 정하는 중이라 1분쯤 기다릴게요. 정해지면 {AIBasePlanAsk.With(ItemWord(item), "를")} 그 자리에 놓을게요.";
    /// <summary>3판 2.4-4 (N6d): the no-slot deferral's line (once a world · slot key).</summary>
    public static string NoSlotText(string item) => $"{ItemWord(item)} 놓을 설계 자리가 없어서 기지 설계를 다시 요청했어요. 자리가 생기면 놓을게요.";
    /// <summary>Chat line when no-slot deferral hits the hourly base_plan cap.</summary>
    public static string NoSlotCapText(string item, int waitMin) => $"{ItemWord(item)} 놓을 설계 자리가 없는데 이번 한 시간 기지 설계 한도를 다 써서 약 {Math.Max(1, waitMin)}분 뒤에 다시 요청할게요.";
    /// <summary>3판 2.4-5 (검수 중요 2, A안): the outside deferral's why — not placed out here; placed on the design's slot once the member is back
    /// in the main base (nothing walks it there: going back is the member's own next plan).</summary>
    public static string OutsideWhy(string item) => $"{ItemWord(item)}({item}): 본 기지 밖이라 여기에는 놓지 않음 — 본 기지에 돌아가면 기지 설계 자리에 놓음 — 여기에 놓으려면 place로 자리를 정함";

    /// <summary>
    /// review-b9 꼭 2 · 확인 5 · review-b9-fix 꼭 1 · 확인 D (HEAD): who takes a base item's placing.
    /// No target (the station of a craft, a chest, a pot — where the member stands): the hook when the member is in the main base or
    /// holds a free slot of the design (its walk to a slot past 20 tiles, beside it at the end — not dropped at the 20 tile line); else
    /// as before. A target (a place goal): outside the main base → as before; in it and the member in it or holding a free slot → the
    /// hook; in it and the member outside (deep in a cave) → WalkBack: the member walks back first as before B9 (no 'no wall to break'
    /// way asked of it there), never placed on the area's spots by the old rules on the way (the hook takes it once inside).
    /// </summary>
    /// atTarget (review-b9-fix2 확인 2, HEAD): a place goal's member within its target's arrive radius — arrived (the hook), even when
    /// the stand it came to lies outside the main base (a station at the base's edge): the walk back ends there, not again and again.
    /// designOrComing (3판 2.4-5, 사용자 결정 "추천대로"): the main base has a design or its first one is on its way — a base item with no
    /// target made ready outside the main base is deferred (not placed there: placed on the design's slot back in the base).
    public static PlanScope Scope(bool forTarget, bool targetIn, bool memberIn, bool holdsFreeSlot, bool atTarget = false, bool designOrComing = false)
    {
        bool inOrHolds = memberIn || holdsFreeSlot;
        if (!forTarget) return inOrHolds ? PlanScope.Hook : designOrComing ? PlanScope.Defer : PlanScope.Old;
        if (!targetIn) return PlanScope.Old;
        return inOrHolds || atTarget ? PlanScope.Hook : PlanScope.WalkBack;
    }

    /// <summary>
    /// review-b9-fix 꼭 1 · review-b9-fix2 좋음 7 (HEAD): the member holds a free slot that is this item's slot (Fits) — so a hook with
    /// no target takes it over the 20 tile line only for the item it walks to place, not another item while the hold lasts.
    /// </summary>
    public static bool HoldsFree(IList<BasePlanSlot> slots, string heldId, string item, int w, int h)
    {
        if (slots == null || heldId == null) return false;
        foreach (var s in slots) if (s.Id == heldId) return s.State == BasePlanSlot.Free && Fits(s, item, w, h) > 0;
        return false;
    }

    /// <summary>The kind of a base item: store (a chest), else craft (a station, a pot).</summary>
    public static string KindOf(string item) => AIBasePlanRules.KindOf(item);
    /// <summary>The S-slot key of an item (4.3): slot:chest1x1, slot:station1x1, slot:power_use1x1 …</summary>
    public static string Key(string item, int w, int h) => SignalNow.SlotKey(item, w, h);
    public static string Key(string item, int w, int h, string use) => SignalNow.SlotKey(item, w, h, use);

    /// <summary>0 not this item's slot · 1 its own item · 2 a generic one of its kind and size · 3 a bigger generic one of its kind.</summary>
    public static int Fits(BasePlanSlot s, string item, int w, int h)
    {
        if (s == null || string.IsNullOrEmpty(item)) return 0;
        if (string.Equals(s.Item, item, StringComparison.OrdinalIgnoreCase)) return 1;
        string generic = KindOf(item) == "store" ? Chest : Station;
        if (!string.Equals(s.Item, generic, StringComparison.OrdinalIgnoreCase)) return 0;
        if (s.W == w && s.H == h) return 2;
        return w <= s.W && h <= s.H ? 3 : 0;
    }

    public static bool IsDedicatedUse(string u) => u == "make" || u == "smelt" || u == "cook" || u == "power_src" || u == "power_use";
    public static bool IsPowerSlotUse(string u) => u == "power_src" || u == "power_use";

    public static bool SlotIsPowered(PowerNetReport net, BasePlanSlot s)
    {
        if (net == null || s == null) return false;
        int w = Math.Max(1, s.W), h = Math.Max(1, s.H);
        for (int x = s.X; x < s.X + w; x++)
            for (int y = s.Y; y < s.Y + h; y++)
                if (net.IsPowered(x, y)) return true;
        return false;
    }

    public static bool PowerFallbackAllowed(BasePlanRecord rec, string forKey = null)
    {
        if (rec == null) return false;
        if (!string.IsNullOrEmpty(forKey))
        {
            var sig = rec.Signal(forKey);
            if (sig != null && (sig.Stuck || sig.Tries >= AIBasePlanFlow.StuckTries)) return true;
        }
        foreach (var sig in rec.Signals)
        {
            if (sig == null || !sig.Key.StartsWith("slot:power_use", StringComparison.Ordinal)) continue;
            if (sig.Stuck || sig.Tries >= AIBasePlanFlow.StuckTries) return true;
        }
        return false;
    }

    public static HashSet<string> CollectReservedUses(BasePlanRecord rec, IList<BasePlanSlot> slots = null, IEnumerable<string> extraUses = null)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        void AddUse(string u)
        {
            if (IsDedicatedUse(u)) reserved.Add(u);
        }
        if (extraUses != null) foreach (var u in extraUses) AddUse(u);
        var list = slots ?? rec?.Slots;
        if (list != null)
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (s == null || s.State != BasePlanSlot.Free || s.ForMove != "" || string.IsNullOrEmpty(s.Item)) continue;
                if (string.Equals(s.Item, Station, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Item, Chest, StringComparison.OrdinalIgnoreCase)) continue;
                string u = !string.IsNullOrEmpty(s.Use) ? s.Use : AIBasePlanRules.RowKindByName(s.Item);
                AddUse(u);
            }
        if (rec != null)
            foreach (var sig in rec.Signals)
            {
                if (sig == null) continue;
                var parsed = AIBasePlanRules.SlotSignal(sig.Key);
                if (parsed.ok && IsDedicatedUse(parsed.item)) AddUse(parsed.item);
            }
        return reserved;
    }

    public static SlotMatchOptions OptionsForRecord(BasePlanRecord rec, string forKey = null, IEnumerable<string> extraReservedUses = null, bool forSignalCheck = false)
    {
        if (rec == null && extraReservedUses == null) return null;
        var nodes = new List<PowerNode>();
        if (rec?.Slots != null)
            foreach (var s in rec.Slots)
            {
                if (s == null || s.State != BasePlanSlot.Placed) continue;
                string name = !string.IsNullOrEmpty(s.Seen) ? s.Seen : s.Item;
                var role = s.Use == "power_src" ? PowerRole.Source : AIFacilityRules.PowerRoleByName(name);
                if (role == PowerRole.Source)
                    nodes.Add(new PowerNode { X = s.X, Y = s.Y, Id = name, Role = PowerRole.Source, WalkablePower = AIFacilityRules.WalkablePowerByName(name) });
            }
        var pNet = AIFacilityRules.EvaluatePower(nodes);
        bool hasPower = pNet.GeneratorCount > 0;
        var reserved = CollectReservedUses(rec, rec?.Slots, extraReservedUses);
        return new SlotMatchOptions
        {
            HasPowerSource = hasPower,
            AllowUnpoweredFallback = !hasPower || (!forSignalCheck && PowerFallbackAllowed(rec, forKey)),
            IsPowered = hasPower ? (Func<BasePlanSlot, bool>)(sl => SlotIsPowered(pNet, sl)) : null,
            ReservedUses = reserved.Count > 0 ? reserved : null,
        };
    }

    // Hook registered by AIBasePlan (Unity runtime) so Unity-free Core and PlacePlanScene compile without ECS types.
    public static Func<object, IList<BasePlanSlot>, string, int, int, string, bool, SlotMatchOptions> RuntimeMatchProvider;

    public static SlotMatchOptions MatchFor(object server, IList<BasePlanSlot> slots, string item, int w, int h, string use, bool forSignalCheck = false)
    {
        if (RuntimeMatchProvider != null)
            return RuntimeMatchProvider(server, slots, item, w, h, use, forSignalCheck);
        if (slots == null) return null;
        var reserved = CollectReservedUses(null, slots);
        var nodes = new List<PowerNode>();
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            if (s == null || s.State != BasePlanSlot.Placed) continue;
            string name = !string.IsNullOrEmpty(s.Seen) ? s.Seen : s.Item;
            var role = s.Use == "power_src" ? PowerRole.Source : AIFacilityRules.PowerRoleByName(name);
            if (role == PowerRole.Source)
                nodes.Add(new PowerNode { X = s.X, Y = s.Y, Id = name, Role = PowerRole.Source, WalkablePower = AIFacilityRules.WalkablePowerByName(name) });
        }
        var pNet = AIFacilityRules.EvaluatePower(nodes);
        bool hasPower = pNet.GeneratorCount > 0;
        return new SlotMatchOptions
        {
            HasPowerSource = hasPower,
            AllowUnpoweredFallback = !hasPower,
            IsPowered = hasPower ? (Func<BasePlanSlot, bool>)(sl => SlotIsPowered(pNet, sl)) : null,
            ReservedUses = reserved.Count > 0 ? reserved : null,
        };
    }

    // Unified slot matching (flexible power protection + dedicated make/smelt/cook reserve protection):
    // Shared by Ordered, AIBasePlanPlace.Usable, PlanDefers.Stands, and AIBasePlanFlow.DigMatchesSignal.
    public static bool CanUseSlot(BasePlanSlot s, string item, int w, int h, string use, SlotMatchOptions opts, out int pref, out bool unpoweredFallback)
    {
        pref = 3;
        unpoweredFallback = false;
        if (s == null || string.IsNullOrEmpty(item) || s.W < w || s.H < h) return false;
        bool isGenericQuery = string.Equals(item, Station, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(item, Chest, StringComparison.OrdinalIgnoreCase);
        bool isUseQuery = IsDedicatedUse(item);
        string su = s.Use ?? "";
        string effUse = !string.IsNullOrEmpty(use)
            ? use
            : (KindOf(item) == "store" ? "" : (isUseQuery ? item : AIBasePlanRules.RowKindByName(item)));
        int fit = Fits(s, item, w, h);
        if (fit <= 0)
        {
            // A generic slot signal (slot:station1x1 / slot:chest1x1) or dedicated use signal (slot:power_use1x1 / slot:make1x1 ...)
            // is also satisfied by a free named slot of the same kind and size (for a dedicated use signal, its use must match).
            if ((!isGenericQuery && !isUseQuery) || KindOf(s.Item) != KindOf(item)) return false;
            if (isUseQuery)
            {
                string slotEffUse = !string.IsNullOrEmpty(su) ? su : AIBasePlanRules.RowKindByName(s.Item);
                if (slotEffUse != effUse) return false;
            }
            fit = 2;
        }

        // Explicit named slot for this exact item (never treat generic "station"/"chest" or dedicated use queries as explicit named matches)
        if (fit == 1 && !isGenericQuery && !isUseQuery)
        {
            if (effUse == "power_use" && opts != null && opts.IsPowered != null && !opts.IsPowered(s))
            {
                if (opts.HasPowerSource && !opts.AllowUnpoweredFallback) return false;
                unpoweredFallback = true;
                pref = 1;
                return true;
            }
            pref = 0;
            return true;
        }

        // Non-electric facilities NEVER steal power_src or power_use slots
        if (su == "power_src")
        {
            if (effUse != "power_src") return false;
            pref = 0;
            return true;
        }
        if (su == "power_use")
        {
            if (effUse != "power_use") return false;
            if (opts == null || opts.IsPowered == null || opts.IsPowered(s)) { pref = 0; return true; }
            if (opts.HasPowerSource && !opts.AllowUnpoweredFallback) return false;
            unpoweredFallback = true;
            pref = 1;
            return true;
        }

        // Electric consumer (power_use) looking at non-power_use slots: flexible power protection
        if (effUse == "power_use")
        {
            bool reservedOther = (su == "make" || su == "smelt" || su == "cook") && opts?.ReservedUses != null && opts.ReservedUses.Contains(su);
            if (reservedOther) return false;
            if (su == "" || su == "station")
            {
                if (opts != null && opts.IsPowered != null && opts.IsPowered(s)) { pref = 1; return true; }
                if (opts != null && opts.HasPowerSource && !opts.AllowUnpoweredFallback) return false;
                unpoweredFallback = opts != null;
                pref = 2;
                return true;
            }
            if (opts != null && opts.HasPowerSource && !opts.AllowUnpoweredFallback) return false;
            unpoweredFallback = opts != null;
            pref = 3;
            return true;
        }

        // Dedicated make / smelt / cook slots: protect when demand/reserve exists
        if (su == "make" || su == "smelt" || su == "cook")
        {
            if (effUse == su) { pref = 0; return true; }
            if (opts?.ReservedUses != null && opts.ReservedUses.Contains(su)) return false;
            pref = 2;
            return true;
        }

        // Generic slot ("" or "station")
        if (!string.IsNullOrEmpty(use) && su == use) { pref = 0; return true; }
        if (su == "") { pref = string.IsNullOrEmpty(use) ? 0 : 1; return true; }
        pref = su == "station" ? 1 : 2;
        return true;
    }

    public static bool HasUsableSlot(IList<BasePlanSlot> slots, string item, int w, int h, string use = null, ICollection<(int x, int y)> dig = null, SlotMatchOptions match = null)
        => Ordered(slots, item, w, h, null, 0, null, null, use, null, dig, null, match).Count > 0;

    /// <summary>
    /// 2.3 SlotFor: the free slot for the item (own item → generic same size → generic bigger; the design's order within each),
    /// held by no other member, not left out for this member. onlyId: that slot alone (a plan: place, 6.1 G7). The member's held
    /// slot first while it still fits and is free.
    /// </summary>
    public static BasePlanSlot Pick(IList<BasePlanSlot> slots, string item, int w, int h, string member, long now, PlanSlotHolds holds, string onlyId = null, string use = null, string moveId = null, ICollection<(int x, int y)> dig = null, SlotMatchOptions match = null)
    {
        var l = Ordered(slots, item, w, h, member, now, holds, onlyId, use, moveId, dig, null, match);
        return l.Count > 0 ? l[0] : null;
    }

    /// <summary>Every usable slot for the item in Pick's order (the game tries the next when one cannot take it now).</summary>
    // ②단계 N2 (2.7 자리 고르기): use — the item's use (a station: smelt · cook · make · power_src · power_use) or group (a chest: 광물 …), null: not known;
    // moveId — the move this member carries out (N6). Within each Fits rank: the same use first, then a slot with none, then another
    // use (use not known: a slot with a use goes last). A slot marked for a move (for_move) is that move's alone. No slot with a use or
    // a mark (the near fill off, an old file): the order of ①.
    // 수리대 챙기기 S1 (설계 1.2, 중-3): near — the tiles (the design's seen / placed workbench and anvil slots) the item goes nearest to within
    // each Fits · Pref group (AIFirstRepair gives them for SalvageAndRepairStation only); null or none: the order as before
    public static List<BasePlanSlot> Ordered(IList<BasePlanSlot> slots, string item, int w, int h, string member, long now, PlanSlotHolds holds, string onlyId = null, string use = null, string moveId = null, ICollection<(int x, int y)> dig = null, IList<(int x, int y)> near = null, SlotMatchOptions match = null)
    {
        var res = new List<BasePlanSlot>();
        if (slots == null) return res;
        if (match != null) match.UsedUnpoweredFallback = false;
        var prefs = new Dictionary<BasePlanSlot, int>();
        var fallbacks = new HashSet<BasePlanSlot>();
        bool Usable(BasePlanSlot s, bool ignoreLeftOut = false)
        {
            if (s.State != BasePlanSlot.Free || Digging(s, dig) || (s.ForMove != "" && s.ForMove != moveId)) return false;
            if (holds != null && (holds.HeldByOther(s.Id, member, now) || (!ignoreLeftOut && holds.LeftOut(s.Id, member, now)))) return false;
            if (!CanUseSlot(s, item, w, h, use, match, out int pref, out bool fb)) return false;
            prefs[s] = pref;
            if (fb) fallbacks.Add(s);
            return true;
        }
        if (onlyId != null) { foreach (var s in slots) if (s.Id == onlyId && Usable(s, ignoreLeftOut: true)) res.Add(s); if (match != null && res.Count > 0 && fallbacks.Contains(res[0])) match.UsedUnpoweredFallback = true; return res; }
        string mine = holds?.HeldBy(member, now);
        if (moveId != null) foreach (var s in slots) if (s.ForMove == moveId && Usable(s) && !res.Contains(s)) res.Add(s);   // N2: the move's own target first
        if (mine != null) foreach (var s in slots) if (s.Id == mine && Usable(s)) res.Add(s);
        if (near != null && near.Count > 0)
        {
            for (int rank = 1; rank <= 3; rank++) for (int pref = 0; pref <= 3; pref++) res.AddRange(NearFirst(slots, s => Fits(s, item, w, h) == rank && Usable(s) && prefs[s] == pref && !res.Contains(s), near));
            if (match != null && res.Count > 0 && fallbacks.Contains(res[0])) match.UsedUnpoweredFallback = true;
            return res;
        }
        for (int rank = 1; rank <= 3; rank++) for (int pref = 0; pref <= 3; pref++) foreach (var s in slots) if (Fits(s, item, w, h) == rank && Usable(s) && prefs[s] == pref && !res.Contains(s)) res.Add(s);
        if (match != null && res.Count > 0 && fallbacks.Contains(res[0])) match.UsedUnpoweredFallback = true;
        return res;
    }

    // S1: the slots that pass, nearest to any of near first (the slot's middle; ties: the design's order)
    static List<BasePlanSlot> NearFirst(IList<BasePlanSlot> slots, Func<BasePlanSlot, bool> pass, IList<(int x, int y)> near)
    {
        var l = new List<(BasePlanSlot s, double d, int i)>();
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i]; if (!pass(s)) continue;
            double best = double.MaxValue, cx = s.X + (s.W - 1) / 2.0, cy = s.Y + (s.H - 1) / 2.0;
            foreach (var p in near) { double dx = cx - p.x, dy = cy - p.y, d = dx * dx + dy * dy; if (d < best) best = d; }
            l.Add((s, best, i));
        }
        l.Sort((a, b) => a.d != b.d ? a.d.CompareTo(b.d) : a.i.CompareTo(b.i));
        return l.ConvertAll(x => x.s);
    }

    /// <summary>
    /// review-b9-fix 확인 B: the slots a busy stop is counted on — free, fitting the item, left out for this member (no way there or it
    /// could not take the item), not held by another member (that one lets go in 60 s).
    /// </summary>
    public static List<BasePlanSlot> BusyOn(IList<BasePlanSlot> slots, string item, int w, int h, string member, long now, PlanSlotHolds holds, string onlyId = null, ICollection<(int x, int y)> dig = null)
    {
        var res = new List<BasePlanSlot>();
        if (slots == null || holds == null) return res;
        foreach (var s in slots)
            if ((onlyId == null || s.Id == onlyId) && s.State == BasePlanSlot.Free && Fits(s, item, w, h) > 0 && !Digging(s, dig) && holds.LeftOutForSlot(s.Id, member, now) && !holds.HeldByOther(s.Id, member, now)) res.Add(s);
        return res;
    }

    /// <summary>
    /// 기지 넓히기 W1 (plan 2.4 '캐기 전 자리'): the slot's footprint lies on a tile an open dig job still has to dig (Apply made the slots
    /// on the map with the job dug) — not picked, not counted busy; the hook waits on the dig instead. dig null: none (① as before).
    /// </summary>
    public static bool Digging(BasePlanSlot s, ICollection<(int x, int y)> dig)
    {
        if (s == null || dig == null || dig.Count == 0) return false;
        for (int x = s.X; x < s.X + s.W; x++) for (int y = s.Y; y < s.Y + s.H; y++) if (dig.Contains((x, y))) return true;
        return false;
    }

    /// <summary>The slot whose footprint has this anchor and fits the item (a placing seen there: placed).</summary>
    public static BasePlanSlot At(IList<BasePlanSlot> slots, string item, int x, int y, int w, int h)
    {
        if (slots == null) return null;
        foreach (var s in slots) if (s.X == x && s.Y == y && Fits(s, item, w, h) > 0) return s;
        return null;
    }

    /// <summary>
    /// The slot at (x, y) of a base facility gone from there. named: free and of that item alone (its own slot when it is placed again, no
    /// other item's); else free, and a slot the design made generic of its kind again — a slot made for a facility that stood there (By
    /// "seen") keeps its item. Null: no such slot, or nothing to change.
    /// </summary>
    public static BasePlanSlot FacilitySlot(IList<BasePlanSlot> slots, string item, int x, int y, bool named)
    {
        if (slots == null || string.IsNullOrEmpty(item)) return null;
        foreach (var s in slots)
        {
            if (s.X != x || s.Y != y || s.ForMove != "" || s.State != BasePlanSlot.Free && s.State != BasePlanSlot.Placed) continue;
            bool own = string.Equals(s.Item, item, StringComparison.OrdinalIgnoreCase), stood = s.State == BasePlanSlot.Placed;
            if (named ? Fits(s, item, 1, 1) == 0 : !own && !(stood && s.Seen == item)) continue;
            string name = named ? item : s.By == "seen" ? s.Item : KindOf(item) == "store" ? Chest : Station;
            if (!stood && name == s.Item) continue;
            s.Item = name;
            s.State = BasePlanSlot.Free; s.Seen = ""; s.PlacedBy = ""; s.Origin = ""; s.Moved = 0;
            return s;
        }
        return null;
    }

    /// <summary>
    /// The hook's answer (6.1 · 4.1 · 3판 2.4). Old: as before; Place · Walk: the slot; Wait: no pick now (the step waits); Defer: not placed
    /// now — the step ends blocked with its why ("자리가 생기면 놓음"), the planner plans again, the item left out of can_do.place.
    /// </summary>
    public static PlanPlaceAnswer Decide(PlanPlaceAsk a)
    {
        if (a == null || !a.On || !a.BaseItem || !a.InMainBase) return PlanPlaceAnswer.Old;
        string key = Key(a.Item, a.W, a.H, a.Use), word = ItemWord(a.Item);
        PlanPlaceAnswer Defer(string reason, string why, string k = null) => new PlanPlaceAnswer { Act = PlanPlaceAct.Defer, Key = k ?? key, Reason = reason, Why = $"{word}({a.Item}): {why}, 미룸 — 자리가 생기면 놓음" };
        if (!a.HasPlan)
        {
            // 3판 2.4-2: the first design on its way — base items wait (3 min a generation); none coming (none, failed) or the wait over:
            // deferred (never placed by the old way in the main base)
            if (a.FirstPending && !a.FirstOver && a.WaitedMs < FirstWaitMs)
                return new PlanPlaceAnswer { Act = PlanPlaceAct.Wait, Key = key, Why = $"첫 기지 설계 판단 기다림({Sec(a.WaitedMs)}/{FirstWaitMs / 1000}초) — 설계가 오면 {a.Item}을(를) 계획 자리에 놓음" };
            return Defer(PlanPlaceAnswer.NoDesign, a.FirstPending ? $"첫 기지 설계를 {FirstWaitMs / 60_000}분 기다려도 오지 않음" : "기지 설계가 아직 없음(설계 실패·대기 — 다시 요청함)");
        }
        if (a.Slot != null) return new PlanPlaceAnswer { Act = a.Near ? PlanPlaceAct.Place : PlanPlaceAct.Walk, Slot = a.Slot, Key = key };
        if (a.SlotsBusy)
        {
            if (a.NamedFailed) return Defer(PlanPlaceAnswer.NamedFailed, "지정 설계 자리에 지금 가거나 놓을 수 없음", "");
            // review-b9 꼭 2 · 확인 6: slots there, none usable now — waited for 3 min (not placed elsewhere, 확정 Q3′), then deferred
            if (a.WaitedMs >= JudgeWaitMs) return Defer(PlanPlaceAnswer.Busy, $"설계 자리에 {JudgeWaitMs / 60_000}분 동안 가거나 놓을 수 없음(다른 멤버가 잡음·갈 길 없음·자리에 물건)", "");
            return new PlanPlaceAnswer { Act = PlanPlaceAct.Wait, Why = $"{a.Item} 계획 자리에 지금 가거나 놓을 수 없음 — 기다림({Sec(a.WaitedMs)}/{JudgeWaitMs / 1000}초)" };
        }
        if (a.Digging)
        {
            if (a.WaitedMs >= JudgeWaitMs) return Defer(PlanPlaceAnswer.Digging, $"기지 넓히기 굴착·봉쇄가 {JudgeWaitMs / 60_000}분 동안 진척 없음({a.DigDug}/{a.DigAll}칸)");
            return new PlanPlaceAnswer { Act = PlanPlaceAct.Wait, Key = key, Why = $"{a.Item} 계획 자리 — 기지 넓히기 굴착·봉쇄 대기 {a.DigDug}/{a.DigAll}칸(진척 후 {Sec(a.WaitedMs)}/{JudgeWaitMs / 1000}초)" };
        }
        if (a.HoldStop) return Defer(PlanPlaceAnswer.Hold, a.HoldWhy);
        string noSlotWhy = a.NoSlotState == PlanNoSlotState.Capped
            ? $"설계 자리 없음({key}, 한 시간 기지 설계 한도 도달 — 약 {Math.Max(1, a.CapWaitMin)}분 뒤 재설계 가능)"
            : a.NoSlotState == PlanNoSlotState.NotRequested
                ? $"설계 자리 없음({key}, 재설계 대기 — 아직 요청되지 않음)"
                : $"설계 자리 없음({key}, 재설계 요청함)";
        var noSlot = Defer(PlanPlaceAnswer.NoSlot, noSlotWhy);
        noSlot.NoSlotState = a.NoSlotState;
        noSlot.CapWaitMin = a.CapWaitMin;
        return noSlot;
    }

    static string Sec(long ms) => (Math.Max(0L, ms) / 1000).ToString(CultureInfo.InvariantCulture);

    /// <summary>A slot's words for an option ("계획 자리 s1 craft (−6,4) 2x2").</summary>
    public static string Text(BasePlanSlot s) => s == null ? "" : $"계획 자리 {s.Id} {s.Zone} ({s.X.ToString(CultureInfo.InvariantCulture)},{s.Y.ToString(CultureInfo.InvariantCulture)}) {s.W.ToString(CultureInfo.InvariantCulture)}x{s.H.ToString(CultureInfo.InvariantCulture)}";

    // Checks whether a plain approach route to an in-base placement target is blocked solely by non-protected big roots with 0 fills, and returns the first visible root to cut.
    public static bool TryRootCutStep(
        int fillCount,
        IList<(int x, int y, bool isRootTile, bool isProtectedRoot, bool inView)> breaks,
        out (int x, int y) firstRoot)
    {
        firstRoot = default;
        if (fillCount != 0 || breaks == null || breaks.Count == 0) return false;
        for (int i = 0; i < breaks.Count; i++)
            if (!breaks[i].isRootTile || breaks[i].isProtectedRoot) return false;
        if (!breaks[0].inView) return false;
        firstRoot = (breaks[0].x, breaks[0].y);
        return true;
    }

    // Enumerates the 4-directional cardinal side tiles around a placement footprint [ax..ax+w-1, ay..ay+h-1].
    public static List<(int x, int y)> PlaceSideTiles(int ax, int ay, int w, int h)
    {
        int sw = Math.Max(1, w), sh = Math.Max(1, h);
        var res = new List<(int x, int y)>(2 * (sw + sh));
        for (int dx = 0; dx < sw; dx++) { res.Add((ax + dx, ay - 1)); res.Add((ax + dx, ay + sh)); }
        for (int dy = 0; dy < sh; dy++) { res.Add((ax - 1, ay + dy)); res.Add((ax + sw, ay + dy)); }
        return res;
    }
}

/// <summary>
/// 3판 2.4-4 (J4 · N5 · N6a · N6c · N6d): the deferred base items — (member, item id, slot key, why, when). A deferred item is left out of
/// that member's can_do.place till it comes back:
///   no slot · no design · claude down / stuck · digging — the item placed, a usable free slot of its kind and size there when a design is
///                    taken (Design: the slots list seen changed) or a slot is freed (Recheck), or 20 min (DeferMs)
///   outside          (검수 중요 2, A안) the member back in the main base (Entered), the item placed, or 20 min — not a slot coming (the
///                    member is still out there); while it lasts the crafts whose way is placing that item are held too (HoldsCraft)
///   busy             (N6a: its slots are free all along) the holds and left-outs of the slots it was busy on over (60 s · 3 min), one of
///                    them bad, or the item placed
/// The no-slot ones keep their key in the S-slot count (the brain's signal stays standing while they are deferred, N5); its line is said
/// once a world · slot key (N6d) — again only after a new design.
/// </summary>
public sealed class PlanDefers
{
    public sealed class Entry
    {
        public string Member = "", Item = "", Key = "", Reason = ""; public int W = 1, H = 1; public long At;
        public readonly List<string> Slots = new List<string>();   // busy: the slots it was busy on
    }
    readonly List<Entry> _l = new List<Entry>();
    readonly HashSet<string> _said = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlyList<Entry> All => _l;
    object _design;   // the slots list seen last (Design)
    public void Clear() { _l.Clear(); _said.Clear(); _design = null; }

    /// <summary>The item deferred for the member (one entry a member and item: the newest kept). Returns it.</summary>
    public Entry Note(string member, string item, int w, int h, string key, string reason, long now, IEnumerable<string> busySlots = null)
    {
        _l.RemoveAll(e => e.Member == member && e.Item == item);
        var n = new Entry { Member = member ?? "", Item = item ?? "", W = w, H = h, Key = key ?? "", Reason = reason ?? "", At = now };
        if (busySlots != null) n.Slots.AddRange(busySlots);
        _l.Add(n);
        return n;
    }

    /// <summary>N6d: the no-slot line not said yet for this key (true once: the caller says it).</summary>
    public bool Say(string key) => !string.IsNullOrEmpty(key) && _said.Add(key);

    /// <summary>The member placed the item: its deferral ends.</summary>
    public void Placed(string member, string item) => _l.RemoveAll(e => e.Member == member && e.Item == item);

    /// <summary>
    /// A design taken (newDesign: its lines may be said again) or a slot freed: the deferrals (not busy) whose item has a usable free slot
    /// now end. usable(item, w, h): a free slot of its kind and size there (not one being dug). Returns the ones ended.
    /// </summary>
    public List<Entry> Recheck(Func<string, int, int, bool> usable, bool newDesign)
    {
        if (newDesign) _said.Clear();
        var gone = _l.FindAll(e => e.Reason != PlanPlaceAnswer.Busy && e.Reason != PlanPlaceAnswer.Outside && usable != null && usable(e.Item, e.W, e.H));
        foreach (var e in gone) _l.Remove(e);
        return gone;
    }

    /// <summary>
    /// 검수 중요 1: the design's slots list as seen now (the place hook, can_do.place) — another list than the one seen last (a design taken,
    /// a new one): the deferrals rechecked as for a new design. Null (no design) changes nothing. Returns the ones ended (none: the same list).
    /// </summary>
    public List<Entry> Design(object slots, Func<string, int, int, bool> usable)
    {
        if (slots == null || ReferenceEquals(slots, _design)) return new List<Entry>();
        _design = slots;
        return Recheck(usable, true);
    }

    /// <summary>검수 중요 1 · 2: the member is in the main base — its outside deferrals end (the item is offered again, placed on the design's slot).</summary>
    public List<Entry> Entered(string member)
    {
        var gone = _l.FindAll(e => e.Member == member && e.Reason == PlanPlaceAnswer.Outside);
        foreach (var e in gone) _l.Remove(e);
        return gone;
    }

    /// <summary>
    /// 검수 중요 2 (A안): a craft whose way is placing station is held for the member while it is outside the main base with station
    /// deferred as outside (the planner would choose it again and the placing be deferred again); in the base: not held.
    /// </summary>
    public bool HoldsCraft(string member, string station, bool memberIn, long now, Func<string, string, bool> busy) =>
        !memberIn && !string.IsNullOrEmpty(station) && Live(now, busy).Exists(e => e.Member == member && e.Item == station && e.Reason == PlanPlaceAnswer.Outside);

    /// <summary>Whether the member has an outside deferral now (the craft check's quick way out).</summary>
    public bool AnyOutside(string member, long now, Func<string, string, bool> busy) => Live(now, busy).Exists(e => e.Member == member && e.Reason == PlanPlaceAnswer.Outside);

    /// <summary>검수 중요 2 (A안): the craft check's words for a held craft.</summary>
    public static string CraftHeldText(string item, string station) =>
        $"{item}은(는) {station}에서 만드는데 {station}은(는) 본 기지 밖이라 놓지 않고 미뤄 둠 — 본 기지에 돌아가면 기지 설계 자리에 놓고 만들 수 있음 — 여기에 놓으려면 place로 자리를 정함";

    /// <summary>
    /// The live deferrals now: 20 min over → ended; busy ones whose slots are no longer held by another or left out for the member (busy(id,
    /// member): still so), or one of them bad / gone → ended.
    /// </summary>
    public List<Entry> Live(long now, Func<string, string, bool> busy)
    {
        _l.RemoveAll(e => now - e.At >= AIBasePlanSlots.DeferMs || now < e.At);
        _l.RemoveAll(e => e.Reason == PlanPlaceAnswer.Busy && (e.Slots.Count == 0 ? now - e.At >= PlanSlotHolds.HoldMs : busy == null || !e.Slots.TrueForAll(id => busy(id, e.Member))));
        return new List<Entry>(_l);
    }

    /// <summary>N6c: the member's deferred item ids now (can_do.place leaves them out).</summary>
    public bool Deferred(string member, string item, long now, Func<string, string, bool> busy) => Live(now, busy).Exists(e => e.Member == member && e.Item == item);

    /// <summary>N5: the slot keys a no-slot deferral keeps in the S-slot count now.</summary>
    public HashSet<string> NoSlotKeys(long now, Func<string, string, bool> busy)
    {
        var s = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in Live(now, busy)) if (e.Reason == PlanPlaceAnswer.NoSlot && e.Key != "") s.Add(e.Key);
        return s;
    }

    /// <summary>Main-base deferred items currently held for member (Outside excluded, deduplicated).</summary>
    public List<string> ItemsFor(string member, long now, Func<string, string, bool> busy)
    {
        var items = new List<string>();
        if (string.IsNullOrEmpty(member)) return items;
        foreach (var e in Live(now, busy))
            if (e.Member == member && e.Reason != PlanPlaceAnswer.Outside && !string.IsNullOrEmpty(e.Item) && !items.Contains(e.Item))
                items.Add(e.Item);
        return items;
    }

    /// <summary>Read-only signature of main-base deferred items for member (does not mutate deferrals).</summary>
    public string SigFor(string member)
    {
        if (string.IsNullOrEmpty(member) || _l.Count == 0) return "";
        List<string> items = null;
        foreach (var e in _l)
            if (e.Member == member && e.Reason != PlanPlaceAnswer.Outside && !string.IsNullOrEmpty(e.Item))
            {
                if (items == null) items = new List<string>();
                if (!items.Contains(e.Item)) items.Add(e.Item);
            }
        return items == null ? "" : string.Join(",", items);
    }

    /// <summary>N5: whether the S-slot key stands by the record now — true: no free slot of its kind and size; false: one free (not on a
    /// tile being dug); null: free ones only on tiles a dig job still digs (left as it is, as the hook does while digging).</summary>
    public static bool? Stands(IList<BasePlanSlot> slots, string key, ICollection<(int x, int y)> dig, SlotMatchOptions match = null)
    {
        var k = AIBasePlanRules.SlotSignal(key);
        if (!k.ok || slots == null) return false;
        string use = AIBasePlanSlots.IsDedicatedUse(k.item) ? k.item : null;
        if (match == null && AIBasePlanSlots.RuntimeMatchProvider != null)
            match = AIBasePlanSlots.RuntimeMatchProvider(null, slots, k.item, k.w, k.h, use, true);
        bool dug = false;
        foreach (var s in slots)
        {
            if (s.State != BasePlanSlot.Free || s.ForMove != "" || s.W < k.w || s.H < k.h || AIBasePlanSlots.KindOf(s.Item) != k.kind) continue;
            if (!AIBasePlanSlots.CanUseSlot(s, k.item, k.w, k.h, use, match, out _, out _)) continue;
            if (AIBasePlanSlots.Digging(s, dig)) { dug = true; continue; }
            return false;
        }
        return dug ? (bool?)null : true;
    }
}
