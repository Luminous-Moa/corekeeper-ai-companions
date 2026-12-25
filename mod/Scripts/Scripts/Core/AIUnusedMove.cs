// AIUnusedMove — 안 쓰는 물건 정리 X7a · X7b (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 3-3 · 5장; 묶음 ③): the marked gear moved, slot by
// slot — Unity-free (core-tests UNUSED-X7A · UNUSED-X7B). The game side: AIPlanner.UnusedMove.cs (the bag moves into the tidy steps and rows, the
// ledger after a move), AIPlanner.UnusedCarry.cs (the chest pieces moved one at a time by the idle work).
//   GearMove        one bag piece to move: its ledger key, the four (slot · item · variation · durability when shown) and the chest it goes to
//   UnusedRoom      the [안 씀] chests with room for gear at the main base in one look (each move takes a slot), the nearest first
//   AIUnusedMove    BagMoves (5-1: the four the same → a move; a plan uses it → later, M4; a guarded piece → the mark goes; 안씀 → [안 씀],
//                   나눔 → the gear chest, never [안 씀]), PickSpare (3-3: an empty spare becomes [안 씀] — far from the stations, more slots, key),
//                   HasRoom, SharedPiece (2-7: the chest piece a 나눔 became), NextTake · UnusedSkips (the next marked chest piece), Moving, words
//   UnusedSpareBoard 3-3 (검수 B11): one spare taken as [안 씀] per base at a time (another member waits 60 s)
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
    public const long TakeRestMs = 600_000;   // a marked chest piece whose take failed is not taken again for this long
    public const string MovingBy = "상자에서 옮김";   // JudgedEntry.By of a bag piece on its way from a chest to [안 씀]
    // 5-2: the take errand's failure words when the marked piece is in none of the chest's slots (the mark goes then)
    public const string SlotGone = "표시한 조각이 상자에 없음";
    public static string Where(SortChest c) => c == null ? "" : $"chest:{c.X},{c.Y}";

    // 5-1 (X7a): the moves of member's marked bag pieces now. pieces: what the facts reader saw (GearJudged.Look ran first: a mark is at its
    // piece's slot, with its durability ≤ the shown one). A move only when the four are the same (the durability = the shown one). A plan uses
    // it (M4) → it waits (deferred, the mark stays); a guarded piece (the hand, the chosen hands, the only tool: 2-7) → the mark goes
    // (it is asked again when it is no longer guarded); 안씀 → unusedTo() (null: none — waiting); 나눔 → shareTo(piece) (null: no gear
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
    public static string StepWord(StepWhy w) => w == StepWhy.Gone ? "그 칸에 그 조각이 없음" : w == StepWhy.Changed ? "내구도가 표시 때와 다름" : w == StepWhy.Guarded ? "손·고른 손·하나뿐인 도구"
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
    // an [안 씀] chest at the base with room for a gear piece (one not seen counts as room)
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
    // the marked pieces no [안 씀] chest takes. inBag: they are in this member's bag (else in the base's chests)
    public static string WaitEvent(int n, bool hasUnusedChest, bool inBag = false)
        => $"unused: 안 쓰는 장비 {n}개는 [안 씀] 상자에 빈칸이 없어 지금 {(inBag ? "가방" : "상자")}에 그대로 있음"
            + (hasUnusedChest ? ". 분해 가능한 장비는 maintain salvage from:\"unused\"로 일괄 분해 정리 가능" : "");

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

    // the ledger's chest pieces marked 안씀 — key, chest, slot, item, variation, the shown durability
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
    // member's bag piece on its way from a chest to [안 씀] (the first ledger key; null: none)
    public static string Moving(GearJudged j, string member)
    {
        if (j == null) return null;
        foreach (var kv in j.All) if (kv.Value.Value == Judge.Unused && kv.Value.By == MovingBy && GearJudged.IsBagOf(kv.Key, member)) return kv.Key;
        return null;
    }
    // the marked piece to take out next: in a seen chest that is not [안 씀] nor left alone (skipChests: keys, skipPairs: "key|item"), the
    // nearest chest first, then the chest key, then the slot. null: none, or no [안 씀] room
    public static GearMark NextTake(IList<GearMark> marks, IList<SortChest> rows, ChestRoleTable roles, ICollection<string> skipChests, ICollection<string> skipPairs, float fromX, float fromY)
    {
        if (marks == null || !HasRoom(rows, roles)) return null;
        GearMark best = null; float bd = 0;
        foreach (var c in rows)
        {
            if (c == null || !c.Opened || roles.IsUnused(c.Key) || skipChests.Contains(c.Key)) continue;
            float d = (c.X - fromX) * (c.X - fromX) + (c.Y - fromY) * (c.Y - fromY);
            foreach (var k in marks)
            {
                if (k == null || k.Chest != c.Key || skipPairs.Contains(c.Key + "|" + k.Item)) continue;
                int o = best == null ? -1 : d.CompareTo(bd);
                if (o == 0) o = string.CompareOrdinal(c.Key, best.Chest);
                if (o == 0) o = k.Slot.CompareTo(best.Slot);
                if (o < 0) { best = k; bd = d; }
            }
        }
        return best;
    }
    // the chest keys and "key|item" pairs a take leaves alone, and why (for the log: "-2,0 남의 계획 · 2,-2 X 맡긴 몫")
    public static void UnusedSkips(UnusedSkipFacts f, HashSet<string> chests, HashSet<string> pairs, List<string> why)
    {
        if (f == null || f.Rows == null) return;
        string Tile(int x, int y) => x + "," + y;
        var byTile = new Dictionary<string, SortChest>(StringComparer.Ordinal);
        foreach (var c in f.Rows) if (c != null) byTile[Tile(c.X, c.Y)] = c;
        void Skip(string where, string what)
        {
            if (!AIPlanCode.TileOf(where, out int x, out int y) || !byTile.TryGetValue(Tile(x, y), out var c)) return;
            if (chests.Add(c.Key)) why?.Add($"{x},{y} {what}");
        }
        foreach (var w in f.OtherWheres) Skip(w, "남의 계획");
        foreach (var w in f.Busy) Skip(w, "남이 꺼내는 중");
        foreach (var (x, y) in f.OpenByOthers) Skip(Tile(x, y), "남이 열어 둠");
        foreach (var (where, item) in f.Shares)
            if (AIPlanCode.TileOf(where, out int x, out int y) && byTile.TryGetValue(Tile(x, y), out var c) && pairs.Add(c.Key + "|" + item)) why?.Add($"{x},{y} {item} 맡긴 몫");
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

// what the takes of marked chest gear leave alone (the game side reads it)
public sealed class UnusedSkipFacts
{
    public IList<SortChest> Rows = new List<SortChest>();
    public IList<string> OtherWheres = new List<string>();     // another member's plan step wheres left and its goal's where
    public IList<string> Busy = new List<string>();            // another member's take under way (ShareRegistry.BusyWheres)
    public IList<(int x, int y)> OpenByOthers = new List<(int, int)>();   // a chest another member has open
    public IList<(string where, string item)> Shares = new List<(string, string)>();   // ShareRegistry.ChestShares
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
