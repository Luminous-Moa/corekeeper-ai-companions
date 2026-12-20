// AIUnusedMove — 안 쓰는 물건 정리 X7a · X7b (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 3-3 · 5장; 묶음 ③): the marked gear moved, slot by
// slot — Unity-free (core-tests UNUSED-X7A · UNUSED-X7B). The game side: AIPlanner.UnusedMove.cs (the bag moves into the tidy steps and rows, the
// ledger after a move), AIShare.ChestSortIdle.cs (the chest pieces carried by the sort, K7).
//   GearMove        one bag piece to move: its ledger key, the four (slot · item · variation · durability when shown) and the chest it goes to
//   UnusedRoom      the [안 씀] chests with room for gear at the main base in one look (each move takes a slot), the nearest first
//   AIUnusedMove    BagMoves (5-1: the four the same → a move; a plan uses it → later, M4; a guarded piece → the mark goes; 안씀 → [안 씀],
//                   나눔 → the gear chest, never [안 씀]), PickSpare (3-3: an empty spare becomes [안 씀] — far from the stations, more slots, key),
//                   HasRoom (Q5 (a)), SharedPiece (2-7: the chest piece a 나눔 became), CarrySlot (5-2: the carrier's slot of the three), words
//   UnusedSpareBoard 3-3 (검수 B11): one spare taken as [안 씀] per base at a time (another member waits 60 s)
//   UnusedWaitBoard Q5 (a): how many 안씀 pieces of a base wait for room (no [안 씀] room, no empty spare) — the place check reads it
// The ledger's own rules (marks followed by the H4 rule, taken back when used, cleared when gone) are GearJudged.Look.
using System;
using System.Collections.Generic;

public sealed class GearMove
{
    public string Key = "", Item = "", Kind = ""; public int Variation, Slot, Dur, Max;
    public Judge Value;
    public string To = "";       // the chest's where (chest:x,y)
    public string ToKey = "";    // an [안 씀] target's table key ("" for a share target: DepositChestIn's chest)
    public string Text => $"{Item} 칸 {Slot} {(Value == Judge.Unused ? "안씀" : "나눔")} → {To}";
}

// one chest piece marked 안씀 (X7b): its ledger key, the chest (table key) and the three
public sealed class GearMark { public string Key = "", Chest = "", Item = ""; public int Slot, Variation, Dur; }

public sealed class UnusedRoom
{
    readonly List<SortChest> _chests = new List<SortChest>();
    readonly Dictionary<string, int> _used = new Dictionary<string, int>(StringComparer.Ordinal);
    readonly float _x, _y;
    readonly Func<int, int, int> _wayRank;
    public UnusedRoom(IList<SortChest> rows, ChestRoleTable roles, float fromX, float fromY, Func<int, int, int> wayRank = null)
    {
        _x = fromX; _y = fromY; _wayRank = wayRank;
        if (rows != null && roles != null) foreach (var c in rows) if (c != null && roles.IsUnused(c.Key)) _chests.Add(c);
    }
    // a gear piece takes one slot; a chest not seen takes one piece (its room is not known — Expand's rule, review-k12 C4)
    public int Left(SortChest c) => Math.Max(0, (c.Opened ? c.Free : 1) - (_used.TryGetValue(c.Key, out int u) ? u : 0));
    public SortChest Next()
    {
        SortChest best = null; int br = int.MaxValue; float bd = 0;
        foreach (var c in _chests)
        {
            if (Left(c) <= 0) continue;
            int rank = _wayRank != null ? _wayRank(c.X, c.Y) : 0;
            float d = (c.X - _x) * (c.X - _x) + (c.Y - _y) * (c.Y - _y);
            if (best == null || rank < br || rank == br && (d < bd || d == bd && string.CompareOrdinal(c.Key, best.Key) < 0))
            {
                best = c; br = rank; bd = d;
            }
        }
        return best;
    }
    public void Take(SortChest c) { if (c != null) _used[c.Key] = (_used.TryGetValue(c.Key, out int u) ? u : 0) + 1; }
    public void Add(SortChest c) { if (c != null && !_chests.Exists(x => x.Key == c.Key)) _chests.Add(c); }
    public int Count => _chests.Count;
}

public enum GearDeferKind { PlanUse = 0, ShareNoRoom = 1 }

// Immutable structured fact for a deferred gear move event.
public sealed class GearMoveDeferredNote : IEventPayload
{
    public GearDeferKind DeferKind { get; }
    public string Item { get; }
    public int Slot { get; }
    public GearPlanUse PlanUse { get; }

    public GearMoveDeferredNote(GearDeferKind deferKind, string item, int slot, GearPlanUse planUse = null)
    {
        DeferKind = deferKind;
        Item = item ?? "";
        Slot = slot;
        PlanUse = planUse ?? GearPlanUse.None;
    }
}

public static class AIUnusedMove
{
    // Q5 (a): the g a checked place leaves for its tile when the chest is for [안 씀] (AIChestRoles.Sync makes the new chest Unused)
    public const int PlacedMark = 100;
    // 5-2: the take errand's failure words when the marked piece is in none of the chest's slots (the sort clears the mark then)
    public const string SlotGone = "표시한 조각이 상자에 없음";
    public static string Where(SortChest c) => c == null ? "" : $"chest:{c.X},{c.Y}";

    // 5-1 (X7a): the moves of member's marked bag pieces now. pieces: what the facts reader saw (GearJudged.Look ran first: a mark is at its
    // piece's slot, with its durability ≤ the shown one). A move only when the four are the same (the durability = the shown one). A plan uses
    // it (M4) → it waits (deferred, the mark stays); a guarded piece (the hand, the chosen hands, the only tool, a carry: 2-7) → the mark goes
    // (it is asked again when it is no longer guarded); 안씀 → unusedTo() (null: none — waiting, Q5 (a)); 나눔 → shareTo(piece) (null: no gear
    // chest room — it stays in the bag, never [안 씀]). failed: items this plan / wait could not store (left out). ev: the events
    public static string FormatDeferred(GearMoveDeferredNote n)
    {
        if (n == null) return "";
        string at = $"{n.Item} 가방 칸 {n.Slot}";
        return n.DeferKind == GearDeferKind.PlanUse
            ? $"gear: {at} 옮김 미룸 — {n.PlanUse.Text}(그 계획이 끝난 뒤 옮김)"
            : $"gear: {at} 나눔 — 장비 상자 자리 없음, 가방에 둠";
    }

    public static List<GearMove> BagMoves(GearJudged j, IList<GearPiece> pieces, string member, Func<SortChest> unusedTo, Func<GearPiece, string> shareTo,
        ICollection<string> failed, List<string> ev, out int waiting, List<string> deferred = null)
    {
        var evNotes = ev != null ? new List<GearMarkClearedNote>() : null;
        var defNotes = deferred != null ? new List<GearMoveDeferredNote>() : null;
        var res = BagMovesStructured(j, pieces, member, unusedTo, shareTo, failed, evNotes, out waiting, defNotes);
        if (ev != null && evNotes != null) for (int i = 0; i < evNotes.Count; i++) ev.Add(GearJudged.FormatCleared(evNotes[i]));
        if (deferred != null && defNotes != null) for (int i = 0; i < defNotes.Count; i++) deferred.Add(FormatDeferred(defNotes[i]));
        return res;
    }

    public static List<GearMove> BagMovesStructured(GearJudged j, IList<GearPiece> pieces, string member, Func<SortChest> unusedTo, Func<GearPiece, string> shareTo,
        ICollection<string> failed, List<GearMarkClearedNote> ev, out int waiting, List<GearMoveDeferredNote> deferred = null, Func<GearPiece, bool> unusedRankSkipped = null, Func<bool> shareRankSkipped = null)
    {
        waiting = 0; var res = new List<GearMove>();
        if (j == null || pieces == null) return res;
        var keys = new List<string>();
        foreach (var kv in j.All) if (GearJudged.IsBagOf(kv.Key, member) && (kv.Value.Value == Judge.Unused || kv.Value.Value == Judge.Share)) keys.Add(kv.Key);
        foreach (var k in keys)
        {
            var e = j.Get(k); if (e == null) continue;
            var p = FindBag(pieces, k, member);
            if (p == null || p.Max > 0 && p.Amount != e.Dur) continue;
            if (p.Guard) { j.Forget(k); ev?.Add(new GearMarkClearedNote(GearClearReason.Guarded, p.Item, true, p.Slot)); continue; }
            if (p.PlanUse.Any) { deferred?.Add(new GearMoveDeferredNote(GearDeferKind.PlanUse, p.Item, p.Slot, p.PlanUse)); continue; }
            if (failed != null && failed.Contains(p.Item)) continue;
            var mv = new GearMove { Key = k, Item = p.Item, Kind = p.Kind, Variation = p.Variation, Slot = p.Slot, Dur = p.Amount, Max = p.Max, Value = e.Value };
            if (e.Value == Judge.Unused)
            {
                var c = unusedTo?.Invoke();
                if (c == null)
                {
                    if (unusedRankSkipped == null || !unusedRankSkipped(p)) waiting++;
                    continue;
                }
                mv.To = Where(c); mv.ToKey = c.Key;
            }
            else
            {
                string to = shareTo?.Invoke(p);
                if (string.IsNullOrEmpty(to))
                {
                    if (shareRankSkipped == null || !shareRankSkipped())
                        deferred?.Add(new GearMoveDeferredNote(GearDeferKind.ShareNoRoom, p.Item, p.Slot));
                    continue;
                }
                mv.To = to;
            }
            res.Add(mv);
        }
        return res;
    }
    static GearPiece FindBag(IList<GearPiece> pieces, string key, string member)
    {
        foreach (var p in pieces) if (p != null && p.At == GearAt.Bag && p.Owner == member && p.Key == key) return p;
        return null;
    }
    // the [안 씀] target of one look: the nearest with room, else an empty spare made [안 씀] (spare(): the game side takes it — its roles, the
    // board), else null
    public static Func<SortChest> UnusedTo(UnusedRoom room, Func<SortChest> spare) => () =>
    {
        var c = room?.Next();
        if (c == null && spare != null) { var s = spare(); if (s != null) { room?.Add(s); c = room != null ? room.Next() : s; } }
        if (c != null) room?.Take(c);
        return c;
    };

    // 고침 2 (code-review-3 중-1 · 중-2, HEAD 결정): a gear move's tidy step about to start (T1 · T2 · ① · ②) — null: put it; else why not (the
    // step is passed over, nothing put). now: the piece in the move's slot as read now (null: none, or the bag not read). The four must still be
    // the same (slot · item · variation · the shown durability) — else the ledger's H4 rule settles the mark (GearJudged.Look); a guarded piece
    // (the hand, a chosen hand …) or one a plan uses now is not put; an 안씀 move goes into its own [안 씀] chest only — no room there (unusedRoom
    // false) → not put, the mark stays (never re-picked into another chest: the event and the chest it went to are always the same)
    public enum StepWhy { Go, Gone, Changed, Guarded, PlanUse, UnusedFull }
    public static StepWhy StepCheck(GearMove mv, GearPiece now, bool unusedRoom)
    {
        if (mv == null) return StepWhy.Gone;
        if (now == null || now.At != GearAt.Bag || now.Slot != mv.Slot || now.Item != mv.Item || now.Variation != mv.Variation) return StepWhy.Gone;
        if (now.Max > 0 && now.Amount != mv.Dur) return StepWhy.Changed;
        if (now.Guard) return StepWhy.Guarded;
        if (now.PlanUse.Any) return StepWhy.PlanUse;
        if (mv.Value == Judge.Unused && !unusedRoom) return StepWhy.UnusedFull;
        return StepWhy.Go;
    }
    // 중-2: whether the start gate may re-pick a gear move step's chest (CodeStoreRecheck) — a 나눔 step may go to another gear chest; an 안씀 step
    // never (it stays for its [안 씀] or is not put)
    public static bool Repick(GearMove mv) => mv == null || mv.Value != Judge.Unused;
    public static string StepWord(StepWhy w) => w == StepWhy.Gone ? "그 칸에 그 조각이 없음" : w == StepWhy.Changed ? "내구도가 표시 때와 다름" : w == StepWhy.Guarded ? "손·고른 손·하나뿐인 도구·정리 운반"
        : w == StepWhy.PlanUse ? "계획이 씀" : w == StepWhy.UnusedFull ? "[안 씀] 상자에 자리 없음" : "";

    public static string FormatStepSkipped(string item, int slot, StepWhy why, bool bagRead)
    {
        bool kept = why == StepWhy.UnusedFull || why == StepWhy.PlanUse || !bagRead;
        string word = StepWord(why) + (kept ? "(표시 남김, 다음 정리 때 다시)" : "");
        return $"gear: {item} 가방 칸 {slot} 넣지 않음 — {word}";
    }
    // 중-2: the move's [안 씀] chest (its table key) still has room for one piece (a chest not seen: room unknown — counted as room)
    public static bool RoomAt(IList<SortChest> rows, string key)
    {
        if (rows == null || string.IsNullOrEmpty(key)) return false;
        foreach (var c in rows) if (c != null && c.Key == key) return !c.Opened || c.Free > 0;
        return false;
    }

    // 3-3: the spare an 안씀 piece makes [안 씀] — seen, empty, no role, not kept, and not reserved in this tidy pass; outside the stations' 10 tiles first, then more slots, then key
    public static SortChest PickSpare(IList<SortChest> rows, ChestRoleTable roles, ChestSlotReserve reserve = null)
    {
        SortChest best = null;
        if (rows == null || roles == null) return null;
        foreach (var c in rows)
        {
            if (c == null || !c.Opened || !c.Empty || roles.Keep(c.Key) || !roles.Spare(c.Key)) continue;
            if (reserve != null && reserve.HasReservation(Where(c))) continue;
            if (best == null || Better(c, best)) best = c;
        }
        return best;
    }
    static bool Better(SortChest a, SortChest b)
    {
        if (a.NearStation != b.NearStation) return !a.NearStation;
        if (a.Slots != b.Slots) return a.Slots > b.Slots;
        return string.CompareOrdinal(a.Key, b.Key) < 0;
    }
    // Q5 (a): an [안 씀] chest at the base with room for a gear piece (one not seen counts as room)
    public static bool HasRoom(IList<SortChest> rows, ChestRoleTable roles)
    {
        if (rows == null || roles == null) return false;
        foreach (var c in rows) if (c != null && roles.IsUnused(c.Key) && (!c.Opened || c.Free > 0)) return true;
        return false;
    }
    public static bool HasAnyUnusedChest(IList<SortChest> rows, ChestRoleTable roles)
    {
        if (rows == null || roles == null) return false;
        foreach (var c in rows) if (c != null && roles.IsUnused(c.Key)) return true;
        return false;
    }
    public static string WaitEvent(int n) => $"unused: 안 쓰는 장비 상자에 자리 없음(빈 상자 없음) — {n}개 옮기지 못함, 상자 1개 놓기 허용";
    public static string WaitEvent(int n, bool hasUnusedChest)
        => hasUnusedChest
            ? WaitEvent(n) + " 또는 분해 가능한 장비가 있으면 maintain salvage from:\"unused\"로 일괄 분해 정리 가능"
            : WaitEvent(n);

    // 2-7 · 4-4: the chest piece a 나눔 became — in the chest at (x, y), the same item and variation and durability, no record of its own first
    public static GearPiece SharedPiece(IList<GearPiece> pieces, int x, int y, string item, int variation, int dur, GearJudged j)
    {
        GearPiece any = null;
        if (pieces == null) return null;
        foreach (var p in pieces)
        {
            if (p == null || p.At != GearAt.Chest || p.X != x || p.Y != y || p.Item != item || p.Variation != variation || p.Max > 0 && p.Amount != dur) continue;
            if (j == null || j.Get(p.Key) == null) return p;
            if (any == null) any = p;
        }
        return any;
    }

    // 5-2 (X7b): the ledger's chest pieces marked 안씀 (the sort carries them into [안 씀]) — key, chest, slot, item, variation, the shown durability
    public static List<GearMark> ChestMarks(GearJudged j)
    {
        var res = new List<GearMark>();
        if (j == null) return res;
        foreach (var kv in j.All)
        {
            if (kv.Value.Value != Judge.Unused || !kv.Key.StartsWith("chest:", StringComparison.Ordinal)) continue;
            var p = kv.Key.Substring(6).Split('|'); if (p.Length < 4) continue;
            if (!int.TryParse(p[p.Length - 3], out int slot) || !int.TryParse(p[p.Length - 1], out int variation)) continue;
            res.Add(new GearMark { Key = kv.Key, Chest = GearJudged.ChestOf(kv.Key), Slot = slot, Item = p[p.Length - 2], Variation = variation, Dur = kv.Value.Dur });
        }
        return res;
    }
    // 5-2 (X7b): the carrier's bag slot of a carried piece — the same item, variation and durability, not the hand nor a chosen hand; -1 none.
    // slots: (slot, item, variation, amount) of the main inventory; hands: the hand and the chosen hands
    public static int CarrySlot(IList<(int slot, string item, int variation, int amount)> slots, ICollection<int> hands, string item, int variation, int dur)
    {
        if (slots == null) return -1;
        foreach (var s in slots) if (s.item == item && s.variation == variation && s.amount == dur && (hands == null || !hands.Contains(s.slot))) return s.slot;
        return -1;
    }
    // 5-2: the chest slot a take names, else another of the same chest with the three the same (the chest's slots: (slot, item, variation,
    // amount), the slot relative to the chest's start); -1: none (the mark goes)
    public static int TakeSlot(IList<(int slot, string item, int variation, int amount)> chest, int slot, string item, int variation, int dur)
    {
        if (chest == null) return -1;
        foreach (var s in chest) if (s.slot == slot && s.item == item && s.variation == variation && s.amount == dur) return slot;
        foreach (var s in chest) if (s.item == item && s.variation == variation && s.amount == dur) return s.slot;
        return -1;
    }
}

// 3-3 (검수 B11): one [안 씀] spare take per base at a time — the member taking one holds the base 60 s; another member waits (a full
// [안 씀] of its own then waits for the next look)
public sealed class UnusedSpareBoard
{
    public const long HoldMs = 60_000;
    public static readonly UnusedSpareBoard Shared = new UnusedSpareBoard();
    sealed class E { public string Member = ""; public long UntilMs; }
    readonly Dictionary<string, E> _m = new Dictionary<string, E>(StringComparer.Ordinal);
    public bool Try(string baseId, string member, long nowMs)
    {
        if (_m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs && e.Member != member) return false;
        _m[baseId ?? ""] = new E { Member = member ?? "", UntilMs = nowMs + HoldMs }; return true;
    }
    public void Clear() => _m.Clear();
}

// Q5 (a): how many 안씀 pieces wait for room at a base (each member's last count, 10 minutes) — the place check's want
public sealed class UnusedWaitBoard
{
    public const long KeepMs = 10L * 60 * 1000;
    public static readonly UnusedWaitBoard Shared = new UnusedWaitBoard();
    readonly Dictionary<string, (int n, long ms)> _m = new Dictionary<string, (int, long)>(StringComparer.Ordinal);
    public void Set(string baseId, string member, int n, long nowMs) { string k = (baseId ?? "") + "|" + (member ?? ""); if (n <= 0) _m.Remove(k); else _m[k] = (n, nowMs); }
    public int Waiting(string baseId, long nowMs)
    {
        int n = 0; string head = (baseId ?? "") + "|";
        foreach (var kv in _m) if (kv.Key.StartsWith(head, StringComparison.Ordinal) && nowMs - kv.Value.ms <= KeepMs) n += kv.Value.n;
        return n;
    }
    public void Clear() => _m.Clear();
}
