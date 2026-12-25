// AIBasePlanMoveFlow — 기지 설계 ②단계 N6 (설계 2026-11-16-기지설계-2단계 design.md 3.1 · 3.3 · 3.3-2 · 3.4 · 4.3~4.7 · 2.7 for_move,
// 6장 N6): what happens to a move between the design that chose it and the object standing at its target — the rules only (the
// game's AIBasePlanMove.cs, N8, runs them). Unity-free: core-tests BASEPLANMOVE · BASEPLANNEAR (for_move).
//   ApplyMoves   (4.7) an accepted design: the moves going on come over (doing · carry · ok_kept · paused, and an asked / ok move whose
//                object and target tile are the same — its question and yes go with it); every other open move of the record before
//                ends (dropped: 'redesign'); the new moves' state by owner (AI → ok: told only; a person's or not known → planned: to be
//                asked; released by the host ('옮겨도 돼' → asked_objects ok) → ok, H27). Old for_move marks are not copied (7 · 2.7)
//   BaseMoved    (P2) the open moves dropped, the open questions closed (moved), a doing move not struck yet dropped, one struck or
//                carried put back to its tile (phase restore)
//   SwitchOff    (5.1 · 4.6) baseplan-move.off: the same as the base moved, closed why 'switch'
//   Claim · Recheck · Stands · NeighborHit · Picked · Placed · Restored · Failed · Lost (4.3 · 4.4 · 4.5): the steps of one move —
//                a person's yes is for its first try within 60 min (later: ok_kept, H27), the recheck right before striking (the
//                tile, the item, the yes, the inside empty, the target still the move's), the stand tiles (the four sides reached,
//                H28 kept), a neighbour's hp falling stops it (H28), the carry, the place (a person's object stays a person's:
//                origin user · moved, 꼭1), the way back (a person's target gone → put back, asked again once: H27)
//   Search       (4.6 꼭5) the ground round its tile, another member's bag, a chest, else lost
//   Resume       (4.6 확인11) after a restart: carrying and in the bag → go on; the object back on its tile too → a duplicate (told);
//                struck and in neither → search
//   asked once   (3.3-2 고침 4, H26 · H27) a question closed: no (kept) → asked_objects no, shown with no answer → none, yielded or not
//                shown → not asked (the move dropped, its times not counted); Release (the host's '옮겨도 돼' or '/ai base 옮기기 다시')
//   for_move     (2.7 · H24) cleared at: kept, closed (dropped), failed · lost · cancelled · base moved, done · restored, yielded,
//                the switch off, a redesign (not copied) — and the read safety (N1)
//   P7           (3.1 확인4) all the moves of the design ended and some object not fitting it was left out: one more judgement, once
using System;
using System.Collections.Generic;

// what the game sees right before striking (4.4 다시 보기)
public sealed class MoveSight
{
    public bool EntSeen;                 // an entity stands where the move read it (its tile = ent)
    public string ItemThere = "";        // its ObjectID name
    public bool InnerKnown; public int Inner;   // the inside read (a chest · furnace · pot): known and how many items
    public bool TargetMine;              // the target slot is still this move's (for_move or held by its worker)
}

// what the game sees while looking for a lost object (4.6 찾기)
public sealed class MoveSearchSight
{
    public bool OnGround;                // a dropped item of it within 4 tiles of its tile
    public string MemberWithIt = "";     // another member whose bag gained it ("" none)
    public string ChestWithIt = "";      // a base chest holding it ("" none)
    public bool HostHasIt;               // the host's bag (told: 'picked up')
}

public static partial class AIBasePlanMove
{
    public const long OkFirstTrySeconds = 60 * 60;    // 꼭3: a person's yes — the first try within 60 min (later: ok_kept, H27)
    public const long AskOpenSeconds = 24 * 3600;     // 3.3: a question open a day at most
    public const long ReaskSeconds = 10 * 60;         // 꼭2 · 확인6: one 'which number?' / 'did you mean yes?' a question per 10 min
    public const long PauseSeconds = 30 * 60;         // 3.4: waiting (in use, the host using it, inner) over 30 min → paused
    public const long GroundSearchSeconds = 30;       // 4.6: the ground looked at 30 s
    public const long GroundWaitSeconds = 60;         // review-D 확인1: a drop seen on the ground waited for 60 s (it comes to the bag by itself, m0 B3r)
    public const string CancelWhy = "cancelled", Redesign = "redesign", MovedWhy = "moved", SwitchWhy = "switch", Yielded = "yielded", Stale = "stale", SessionEnd = "session_end";
    static readonly string[] OpenStates = { BasePlanMove.Planned, BasePlanMove.Asked, BasePlanMove.Ok, BasePlanMove.OkKept, BasePlanMove.Paused };

    public static bool IsOpen(BasePlanMove m) => Array.IndexOf(OpenStates, m.State) >= 0;
    public static bool Going(BasePlanMove m) => m.State == BasePlanMove.Doing || m.State == BasePlanMove.Carry;
    /// <summary>review-CD2 꼭3: struck or carried, or in the grave of its carrier — the object is out of its tile for this move.</summary>
    public static bool Held(BasePlanMove m) => Going(m) || m.State == BasePlanMove.Grave;
    static bool Struck(BasePlanMove m) => m.State == BasePlanMove.Carry || m.State == BasePlanMove.Grave || m.State == BasePlanMove.Doing && (m.Phase == "break" || m.Phase == "collect" || m.Phase == "search" || m.Phase == "place" || m.Phase == "restore");

    /// <summary>2.7: the target slot's for_move mark of this move cleared (any slot naming it).</summary>
    public static void ClearForMove(BasePlanRecord r, BasePlanMove m)
    {
        if (r == null || m == null) return;
        foreach (var s in r.Slots) if (s.ForMove == m.Id) s.ForMove = "";
    }

    static int NextId(BasePlanRecord r)
    {
        int n = 0;
        foreach (var m in r.Moves) if (m.Id.StartsWith("m", StringComparison.Ordinal) && int.TryParse(m.Id.Substring(1), out int k) && k > n) n = k;
        return n + 1;
    }

    static BasePlanSlot SlotOf(BasePlanRecord r, string id) => r?.Slots.Find(s => s.Id == id);

    // ------------------------------------------------------------------ 4.7 a design accepted

    /// <summary>
    /// 4.7: an accepted design's moves into its record r (made from v); prev: the record before of this base (null: none); samePoint: prev is
    /// of the same base point. Returns the lines to log (one per move: new, kept, inherited, ended).
    /// review-C 꼭3: another base point — only a move struck or carried comes over, to be put back on its own tile (no target), with the
    /// host's answers by tile (asked_objects); nothing else of the old point. review-C 꼭1: a new move of a host's object — released (free)
    /// → ok; a yes (ok row) for this very target tile → ok_kept (the pair's yes lives on); else planned (asked; a yes for another tile is
    /// asked again once, H27). review-C 확인5 · 11: a move going on keeps its target only where the new design still holds it (no path or
    /// farm over it, nothing else there, the kind fits) — the slot marked for it (an AI's move too, review-D 확인6); else put back (struck)
    /// or ended (not struck). review-C 확인3: a paused move does not come over unless the same pair comes again.
    /// </summary>
    public static List<string> ApplyMoves(BasePlanRecord prev, BasePlanRecord r, BasePlanVerdict v, long unix, int misfitLeft = 0, bool samePoint = true)
    {
        var said = new List<string>();
        // the new moves' ids after the record before's (two steps: the answer's m1… may name a move of the record before)
        int k = prev == null ? 1 : NextId(prev);
        foreach (var n in v.Moves) { foreach (var s in r.Slots) if (s.ForMove == n.Id) s.ForMove = "\u0001" + n.Id; }
        foreach (var n in v.Moves)
        {
            string old = n.Id; n.Id = "m" + (k++).ToString(System.Globalization.CultureInfo.InvariantCulture); n.Unix = unix;
            foreach (var s in r.Slots) if (s.ForMove == "\u0001" + old) s.ForMove = n.Id;
        }
        var heir = new Dictionary<string, string>(StringComparer.Ordinal);   // a move of the record before → the new one that takes its question
        // an object struck or carried already: no second move of it (its target mark let go first, so the move going on keeps its own target)
        if (prev != null)
            foreach (var n in v.Moves.ToArray())
                if (prev.Moves.Exists(o => Held(o) && o.Item == n.Item && o.EntX == n.EntX && o.EntY == n.EntY))
                { ClearForMove(r, n); v.Moves.Remove(n); said.Add($"move plan {n.Id} {n.Item} ent({n.EntX},{n.EntY}) left out: moving already"); }
        if (prev != null && !samePoint)
        {
            r.AskedObjects.AddRange(prev.AskedObjects);
            foreach (var m in prev.Moves)
            {
                if (!Held(m)) continue;
                m.Phase = "restore"; m.To = ""; if (m.Fail == "") m.Fail = MovedWhy;
                r.Moves.Add(m);
                said.Add($"move {m.Id} goes on to its own tile (another base point, {m.State})");
            }
        }
        else if (prev != null)
        {
            r.AskedObjects.AddRange(prev.AskedObjects);
            // planned · asked · ok · ok_kept · paused: the new answer decides; one whose object and target tile come again keeps its question and yes
            foreach (var m in prev.Moves)
            {
                if (m.State != BasePlanMove.Asked && m.State != BasePlanMove.Ok && m.State != BasePlanMove.OkKept && m.State != BasePlanMove.Paused) continue;
                var same = v.Moves.Find(n => n.Item == m.Item && n.EntX == m.EntX && n.EntY == m.EntY && SameTarget(prev, m, v, n) && !heir.ContainsValue(n.Id));
                if (same == null) continue;
                same.State = m.State; same.Ask = m.Ask; same.OkUnix = m.OkUnix; same.Times = m.Times; same.Tries = m.Tries; same.Retry = m.Retry; same.NextTry = m.NextTry;
                if (m.State == BasePlanMove.Paused) { same.Unix = m.Unix; same.Fail = m.Fail; }
                heir[m.Id] = same.Id;
                said.Add($"move {m.Id} → {same.Id}: the same object and target — {m.State} kept");
            }
            // a question none of whose moves comes again closes (shown: its objects asked once — none)
            foreach (var q in prev.Asks)
            {
                if (q.State != BasePlanMoveAsk.Open) { r.Asks.Add(q); continue; }
                if (q.Moves.Exists(id => heir.ContainsKey(id)))
                {
                    // review-C 확인4: a move of it not coming again — the host saw it (shown): asked once, none; its number stays (an ended move)
                    foreach (var id in q.Moves)
                    {
                        if (heir.ContainsKey(id)) continue;
                        var gone = prev.Moves.Find(x => x.Id == id);
                        if (gone != null && gone.State == BasePlanMove.Asked && q.Shown) { Asked(r, gone, AskedObject.None, unix); said.Add($"ask {q.Id}: {id} not in the new design (asked once: none)"); }
                    }
                    for (int i = 0; i < q.Moves.Count; i++) if (heir.TryGetValue(q.Moves[i], out var nid)) q.Moves[i] = nid;
                    r.Asks.Add(q); continue;
                }
                Close(r, q, Redesign, unix, prev);
                r.Asks.Add(q);
                said.Add($"ask {q.Id} closed (redesign)");
            }
            foreach (var m in prev.Moves)
            {
                if (heir.ContainsKey(m.Id)) continue;
                if (m.Ended) { if (unix - m.Unix < RecentSeconds) r.Moves.Add(m); continue; }   // the day's ended moves kept (history)
                // a move going on, and a kept yes the new design does not move elsewhere, come over (their target checked)
                if (Held(m) || m.State == BasePlanMove.OkKept && !v.Moves.Exists(n => n.Item == m.Item && n.EntX == m.EntX && n.EntY == m.EntY)) { said.Add(Carry(prev, r, m, unix)); continue; }
                m.State = BasePlanMove.Dropped; m.Fail = Redesign; m.Unix = unix; m.Phase = "";
                r.Moves.Add(m);
                said.Add($"move {m.Id} dropped (redesign)");
            }
        }
        foreach (var n in v.Moves)
        {
            // the object is being moved already (struck or carried, or that move's kept yes came over): no second move of it
            if (n.State == BasePlanMove.Planned && r.Moves.Exists(o => !o.Ended && o.State != BasePlanMove.Paused && o.Item == n.Item && o.EntX == n.EntX && o.EntY == n.EntY))
            {
                ClearForMove(r, n);
                said.Add($"move plan {n.Id} {n.Item} ent({n.EntX},{n.EntY}) left out: moving already");
                continue;
            }
            if (n.State == BasePlanMove.Planned)
            {
                if (n.Owner == BasePlanMove.OwnerAi) n.State = BasePlanMove.Ok;
                else
                {
                    var row = r.AskedObjects.Find(o => o.X == n.EntX && o.Y == n.EntY && o.Item == n.Item);
                    var t = SlotOf(r, n.To);
                    if (row != null && row.Answer == AskedObject.Free) { n.State = BasePlanMove.Ok; n.OkUnix = unix; }   // released: '옮겨도 돼' (H27)
                    else if (row != null && row.Answer == AskedObject.Yes && row.HasTarget && t != null && t.X == row.TX && t.Y == row.TY) { n.State = BasePlanMove.OkKept; n.OkUnix = Math.Max(1, row.Unix); }   // its yes, the same pair
                }
            }
            r.Moves.Add(n);
            said.Add($"move plan {n.Id} {n.Item} ent({n.EntX},{n.EntY}) → {n.To} owner={n.Owner} origin={n.Origin} state={n.State}");
        }
        r.MovesLeft = Math.Max(0, misfitLeft);
        r.P7 = false;
        return said;
    }

    static bool SameTarget(BasePlanRecord prev, BasePlanMove m, BasePlanVerdict v, BasePlanMove n)
    {
        var a = SlotOf(prev, m.To); var b = v.Slots.Find(s => s.Id == n.To);
        return a != null && b != null && a.X == b.X && a.Y == b.Y;
    }

    /// <summary>review-C 확인5: why the target t of a move going on may not stay in the new design r ("" it may): a path or farm zone over
    /// it, outside every zone of its kind, a slot there taken, kept for another move or not fitting it, or another slot over its tiles.</summary>
    public static string TargetBad(BasePlanRecord r, BasePlanMove m, BasePlanSlot t)
    {
        if (t == null) return "no target";
        int w = Math.Max(1, t.W), h = Math.Max(1, t.H);
        foreach (var z in r.Zones)
            if (z.Kind == "path" || z.Kind == "farm")
                for (int x = t.X; x < t.X + w; x++) for (int y = t.Y; y < t.Y + h; y++) if (z.Contains(x, y)) return z.Kind;
        string kind = AIBasePlanRules.KindOf(m.Item);
        if (r.Zones.Count > 0 && !r.Zones.Exists(z => (z.Kind == kind || kind == "store" && z.Kind == "craft") && z.Contains(t.X, t.Y))) return "zone";
        var here = r.Slots.Find(s => s.X == t.X && s.Y == t.Y);
        if (here != null)
        {
            if (here.State != BasePlanSlot.Free) return "taken";
            if (here.ForMove != "" && here.ForMove != m.Id) return "another move's";
            string use = kind == "store" ? null : AIBasePlanRules.RowKindByName(m.Item);
            var match = AIBasePlanSlots.RuntimeMatchProvider != null
                ? AIBasePlanSlots.RuntimeMatchProvider(null, r.Slots, m.Item, m.W, m.H, use, false)
                : AIBasePlanSlots.OptionsForRecord(r, AIBasePlanSlots.Key(m.Item, m.W, m.H, use));
            if (!AIBasePlanSlots.CanUseSlot(here, m.Item, m.W, m.H, use, match, out _, out _)) return "kind";
            return "";
        }
        foreach (var s in r.Slots)
            if (s.X < t.X + w && t.X < s.X + Math.Max(1, s.W) && s.Y < t.Y + h && t.Y < s.Y + Math.Max(1, s.H)) return "overlap";
        return "";
    }

    // a move going on (or a kept yes) comes over with its target slot where the new design still holds it — marked for it (review-C 확인11,
    // an AI's move too: review-D 확인6); else a struck one is put back to its own tile, one not struck ends (its yes row stays: H27)
    static string Carry(BasePlanRecord prev, BasePlanRecord r, BasePlanMove m, long unix)
    {
        r.Moves.Add(m);
        if (m.Phase == "restore") { m.To = ""; return $"move {m.Id} goes on ({m.State}, put back to its tile)"; }
        var t = SlotOf(prev, m.To);
        string bad = TargetBad(r, m, t);
        if (bad == "")
        {
            var here = r.Slots.Find(s => s.X == t.X && s.Y == t.Y);
            if (here == null)
            {
                int n = 0;
                foreach (var s in r.Slots) if (s.Id.StartsWith("s", StringComparison.Ordinal) && int.TryParse(s.Id.Substring(1), out int k) && k > n) n = k;
                t.Id = "s" + (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                r.Slots.Add(t); here = t;
            }
            m.To = here.Id; here.ForMove = m.Id;
            return $"move {m.Id} goes on ({m.State}) → {here.Id}";
        }
        if (Struck(m)) { m.Phase = "restore"; m.Fail = "target: " + bad; m.To = ""; return $"move {m.Id} target gone ({bad}) — put back to its tile"; }
        m.State = BasePlanMove.Dropped; m.Fail = Redesign + " target: " + bad; m.Unix = unix; m.Phase = "";
        return $"move {m.Id} target gone ({bad}) — ended";
    }

    // ------------------------------------------------------------------ P2 · the switch off

    /// <summary>P2 (the base moved) and the move switch off: open moves dropped, questions closed, a doing move not struck dropped, a
    /// struck or carried one put back to its tile (phase restore). Returns the move ids changed.</summary>
    public static List<string> EndAll(BasePlanRecord r, string why, long unix)
    {
        var ids = new List<string>();
        if (r == null) return ids;
        // TPC R2 (결함 후보 6): a move ended by its question's closing is counted too
        foreach (var q in r.Asks)
        {
            if (q.State != BasePlanMoveAsk.Open) continue;
            foreach (var id in q.Moves) { var am = r.Moves.Find(x => x.Id == id); if (am != null && am.State == BasePlanMove.Asked && !ids.Contains(id)) ids.Add(id); }
            Close(r, q, why, unix);
        }
        foreach (var m in r.Moves)
        {
            if (m.Ended) continue;
            if (IsOpen(m) || m.State == BasePlanMove.Doing && !Struck(m)) { m.State = BasePlanMove.Dropped; m.Fail = why; m.Unix = unix; m.Phase = ""; ClearForMove(r, m); ids.Add(m.Id); continue; }
            if (Struck(m)) { m.Phase = "restore"; m.Fail = why; ClearForMove(r, m); ids.Add(m.Id); }
        }
        return ids;
    }
    public static List<string> BaseMoved(BasePlanRecord r, long unix) => EndAll(r, MovedWhy, unix);
    public static List<string> SwitchOff(BasePlanRecord r, long unix) => EndAll(r, SwitchWhy, unix);

    // ------------------------------------------------------------------ the steps of one move (4.3 · 4.4)

    /// <summary>A worker takes a move (ok · ok_kept): doing, check. A person's ok past its 60 min first try: ok_kept, not claimed now
    /// (H27: tried again later, not asked again) — returns the why then.</summary>
    public static string Claim(BasePlanMove m, string worker, long unix)
    {
        if (m.State != BasePlanMove.Ok && m.State != BasePlanMove.OkKept) return $"state {m.State}";
        if (m.State == BasePlanMove.Ok && m.Owner == BasePlanMove.OwnerUnknown && m.OkUnix > 0 && unix - m.OkUnix > OkFirstTrySeconds && m.Tries == 0)
        { m.State = BasePlanMove.OkKept; return $"ok expired {(unix - m.OkUnix) / 60}m (kept)"; }
        m.State = BasePlanMove.Doing; m.Phase = "check"; m.Worker = worker; m.Tries++; m.Unix = unix;
        return "";
    }

    /// <summary>4.4 다시 보기 right before striking: "" all five hold, else why (the move then fails: 'object changed' …).</summary>
    public static string Recheck(BasePlanMove m, MoveSight s, long unix)
    {
        if (s == null || !s.EntSeen) return "tile";
        if (s.ItemThere != m.Item) return $"id {m.Item}≠{s.ItemThere}";
        if (m.State != BasePlanMove.Doing) return $"state {m.State}";
        if (m.Owner == BasePlanMove.OwnerUnknown && m.OkUnix <= 0) return "no yes";
        if (!s.InnerKnown) return "inner_unread";
        if (s.Inner > 0) return $"inner {s.Inner}";
        if (!s.TargetMine) return "target";
        return "";
    }

    /// <summary>4.4 (H28 kept): the stand tiles beside the object, each with the way to face it; reached(x, y): walkable and reached.</summary>
    public static List<(int x, int y, string face)> Stands(BasePlanMove m, Func<int, int, bool> reached)
    {
        var l = new List<(int x, int y, string face)>();
        if (reached == null) return l;
        for (int x = m.EntX; x < m.EntX + m.W; x++) { if (reached(x, m.EntY - 1)) l.Add((x, m.EntY - 1, "N")); if (reached(x, m.EntY + m.H)) l.Add((x, m.EntY + m.H, "S")); }
        for (int y = m.EntY; y < m.EntY + m.H; y++) { if (reached(m.EntX - 1, y)) l.Add((m.EntX - 1, y, "E")); if (reached(m.EntX + m.W, y)) l.Add((m.EntX + m.W, y, "W")); }
        return l;
    }

    /// <summary>4.4 (H28 kept): the four neighbours' hp before and now — the first neighbour whose hp fell (null: none). A neighbour gone
    /// (no hp now) counts as fallen.</summary>
    public static (int x, int y)? NeighborHit(IDictionary<(int x, int y), int> before, IDictionary<(int x, int y), int> now)
    {
        if (before == null || now == null) return null;
        foreach (var kv in before) if (!now.TryGetValue(kv.Key, out int hp) || hp < kv.Value) return kv.Key;
        return null;
    }

    /// <summary>4.3: the bag +1 seen — carry, the carrier (4.6: saved right after by the game, in the carrier's own tick). review-D 꼭3: a move
    /// turned to restore while it was struck stays restore (put back on its own tile, never on the target).</summary>
    public static void Picked(BasePlanMove m, string carrier, long unix) { m.State = BasePlanMove.Carry; m.Phase = m.Phase == "restore" ? "restore" : "place"; m.Carrier = carrier; m.Unix = unix; }

    /// <summary>4.3 · 4.5: placed on its target — done; the slot placed, a person's object stays a person's there (origin user, moved:
    /// 꼭1; placed_by not the member), an AI's keeps placed_by = its first placer; the mark cleared.</summary>
    public static void Placed(BasePlanRecord r, BasePlanMove m, long unix)
    {
        m.State = BasePlanMove.Done; m.Phase = ""; m.Unix = unix;
        var t = SlotOf(r, m.To);
        if (t != null)
        {
            t.State = BasePlanSlot.Placed; t.Moved = unix; t.Unix = unix;
            if (m.Origin == BasePlanMove.OwnerUnknown) { t.Origin = "user"; t.PlacedBy = ""; }
        }
        // TPC R1 (결함 후보 3): the design slot it was taken from is free again (the next station may go there)
        foreach (var s in r.Slots)
            if (s.State == BasePlanSlot.Placed && s.X == m.EntX && s.Y == m.EntY && s.Id != m.To) { s.State = BasePlanSlot.Free; s.Seen = ""; s.PlacedBy = ""; s.Origin = ""; s.Moved = 0; s.Unix = unix; }
        // review-CD2 확인2: its yes / release is used — a new object on the old tile later is a new object (asked)
        r.AskedObjects.RemoveAll(o => o.X == m.EntX && o.Y == m.EntY && o.Item == m.Item && (o.Answer == AskedObject.Yes || o.Answer == AskedObject.Free));
        ClearForMove(r, m);
    }

    /// <summary>4.3: put back on its own tile (the target lost, the switch off, the base moved) — a person's move ends 'dropped' with the
    /// target's why (asked again once: H27, not counted asked), an AI's 'failed'.</summary>
    public static void Restored(BasePlanRecord r, BasePlanMove m, string why, long unix)
    {
        m.State = m.Owner == BasePlanMove.OwnerUnknown ? BasePlanMove.Dropped : BasePlanMove.Failed;
        m.Phase = ""; m.Fail = string.IsNullOrEmpty(why) ? "restore" : why; m.Unix = unix;
        ClearForMove(r, m);
    }

    /// <summary>A move ended failed (the recheck, no stand, a neighbour hit, cancelled) — not asked again (a new design makes a new move).</summary>
    public static void Failed(BasePlanRecord r, BasePlanMove m, string why, long unix) { m.State = BasePlanMove.Failed; m.Phase = ""; m.Fail = why ?? ""; m.Unix = unix; ClearForMove(r, m); }

    /// <summary>4.6: found nowhere — lost (the host told once by the game).</summary>
    public static void Lost(BasePlanRecord r, BasePlanMove m, long unix) { m.State = BasePlanMove.Lost; m.Phase = ""; m.Unix = unix; ClearForMove(r, m); }

    /// <summary>3.4 · review-C 확인3 (HEAD): a move paused (its tries used up, review-D 꼭2) for 30 min is cancelled — dropped, its target
    /// mark let go (a new design may choose it again). A move waiting for a member outside the base to come in has no end. True when it
    /// ended now.</summary>
    public static bool PauseIfLong(BasePlanRecord r, BasePlanMove m, long unix)
    {
        if (m == null || m.State != BasePlanMove.Paused || unix - m.Unix < PauseSeconds) return false;
        if (m.Fail.StartsWith(MemberWaitWhy, StringComparison.Ordinal)) return false;
        m.State = BasePlanMove.Dropped; m.Fail = "paused " + (PauseSeconds / 60) + " min" + (m.Fail != "" ? ": " + m.Fail : ""); m.Unix = unix; m.Phase = ""; m.Worker = "";
        ClearForMove(r, m);
        return true;
    }

    // ------------------------------------------------------------------ 4.6 the search · a restart

    public enum SearchAct { Ground, Member, Chest, Lost, Wait }

    /// <summary>4.6 찾기 (review-D 확인1), in order: the ground (a drop of it near its tile, waited for 60 s — it comes to the bag by itself),
    /// another member's bag that gained it (that member carries it on), a base chest that gained it (told), nothing for 30 s → lost (a drop
    /// still on the ground after its 60 s: lost, told 'on the ground'). since: seconds since the search began.</summary>
    public static (SearchAct act, string who) Search(MoveSearchSight s, long since)
    {
        if (s == null) return (SearchAct.Lost, "");
        if (s.OnGround && since < GroundWaitSeconds) return (SearchAct.Ground, "");
        if (s.MemberWithIt != "") return (SearchAct.Member, s.MemberWithIt);
        if (s.ChestWithIt != "") return (SearchAct.Chest, s.ChestWithIt);
        if (s.OnGround) return (SearchAct.Lost, "ground");
        if (since < GroundSearchSeconds) return (SearchAct.Wait, "");
        return (SearchAct.Lost, s.HostHasIt ? "host" : "");
    }

    public enum ResumeAct { None, Place, Duplicate, Search, Restore, Restored }

    /// <summary>4.6 확인11, after a restart (the carrier back): carry and in its bag → place; and the object stands on its tile again too
    /// (the world was not saved, the character was) → a duplicate (told), place the bag's; struck (break · collect) and in neither → search;
    /// a restore phase → put back (review-D: back on its tile and not in the bag → nothing to put back: Restored). inBag: the bag holds more
    /// of the item than right before the first swing (Bag0, review-D 확인2 — a spare one of a member is no sign).</summary>
    public static ResumeAct Resume(BasePlanMove m, bool inBag, bool backOnTile)
    {
        if (m.State == BasePlanMove.Grave) return inBag ? (m.Phase == "restore" ? ResumeAct.Restore : ResumeAct.Place) : ResumeAct.None;
        if (!Going(m)) return ResumeAct.None;
        if (m.Phase == "restore") return inBag ? ResumeAct.Restore : backOnTile ? ResumeAct.Restored : ResumeAct.Search;
        if (m.State == BasePlanMove.Carry || m.Phase == "place" || m.Phase == "collect" || m.Phase == "break" || m.Phase == "search")
        {
            if (inBag) return backOnTile ? ResumeAct.Duplicate : ResumeAct.Place;
            if (backOnTile) return ResumeAct.None;   // not struck after all (the world went back): nothing lost, the move starts over
            return ResumeAct.Search;
        }
        return ResumeAct.None;   // check · walk: nothing struck yet
    }

    // ------------------------------------------------------------------ its object gone before it is struck

    public const string SalvageItem = "SalvageAndRepairStation";
    public const string ChestWaitWhy = "chest ", MemberWaitWhy = "member ";
    public const int GroundTiles = 4;      // a dropped item of it this many tiles round its tile (each axis) is its drop
    public const int SeekSeeTiles = 3;     // a seek stands this close to its tile (each axis) to look round it
    public enum GoneAct { Other, Hand, Away, ChestWait, Host, Ground, Seek }

    /// <summary>How many of item a bag must hold to count as holding the move's object when no rise was seen: 2 of the salvage and repair
    /// station, else 1.</summary>
    public static int PickedMin(string item) => item == SalvageItem ? 2 : 1;

    /// <summary>How many of item the open moves other than except hold (or are about to) for member: going (doing or carry, not in a
    /// grave), its carrier — or its worker while no one carries it — that member, past the check, walk and seek.</summary>
    public static int Reserved(BasePlanRecord r, string item, string member, BasePlanMove except)
    {
        if (r == null || string.IsNullOrEmpty(member)) return 0;
        int n = 0;
        foreach (var m in r.Moves)
            if (m != except && m.Item == item && Going(m) && (m.Carrier != "" ? m.Carrier : m.Worker) == member && m.Phase != "check" && m.Phase != "walk" && m.Phase != "seek") n++;
        return n;
    }

    /// <summary>A member's count of the move's item: its bag less the other moves' share and less the moves waiting in its grave, never
    /// below 0.</summary>
    public static int Own(BasePlanRecord r, BasePlanMove m, string member, int bag) => Math.Max(0, bag - Reserved(r, m.Item, member, m) - InGrave(r, m.Item, member, m));

    /// <summary>How many moves of item other than except wait in the grave of member (carried when it went down): what of item comes
    /// into that bag goes to them first.</summary>
    public static int InGrave(BasePlanRecord r, string item, string member, BasePlanMove except)
    {
        if (r == null || string.IsNullOrEmpty(member)) return 0;
        int n = 0;
        foreach (var m in r.Moves) if (m != except && m.Item == item && m.State == BasePlanMove.Grave && m.Carrier == member) n++;
        return n;
    }

    /// <summary>member holds the move's object by the bag alone (no rise seen): its own count at least PickedMin.</summary>
    public static bool Holds(BasePlanRecord r, BasePlanMove m, MoveHolder h) => h != null && Own(r, m, h.Member, h.N) >= PickedMin(m.Item);

    /// <summary>
    /// The object is not on its tile (s: the tile read now; w: the watch, null none; now: the counts now; holders: each member in the world
    /// with its bag count and whether it is near — in the main base or within NearTiles of the tile; groundNow: a dropped item of it
    /// within GroundTiles of the tile, read on the server; me: the member asking; near, hostNear: as for Gain). In order:
    /// another object stands there → Other. The watch saw it go: a member's rise → Hand, a main base chest's → ChestWait, the host's →
    /// Host; none → Ground (a drop there) or Seek. Not seen go (no watch, Missed, or no counts when it went): a near member holding it →
    /// Hand (me first), only one outside → Away; else Ground or Seek.
    /// </summary>
    public static (GoneAct act, string who) Gone(BasePlanRecord r, BasePlanMove m, MoveSight s, MoveWatch w, GoneCount now,
                                                IList<MoveHolder> holders, bool groundNow, string me, Func<string, bool> near, bool hostNear)
    {
        if (s != null && s.EntSeen && s.ItemThere != m.Item) return (GoneAct.Other, s.ItemThere);
        if (w != null && w.Gone && w.Base != null)
        {
            var g = SeenGain(r, m, w, now, holders, near, hostNear);
            if (g.act == GainAct.Member) return (GoneAct.Hand, g.who);
            if (g.act == GainAct.Chest) return (GoneAct.ChestWait, g.who);
            if (g.act == GainAct.Host) return (GoneAct.Host, "");
            return groundNow ? (GoneAct.Ground, "") : (GoneAct.Seek, "");
        }
        if (holders != null)
        {
            MoveHolder nearOne = null, away = null;
            foreach (var h in holders)
            {
                if (!Holds(r, m, h)) continue;
                if (h.Near) { if (nearOne == null || h.Member == me) nearOne = h; }
                else if (away == null) away = h;
            }
            if (nearOne != null) return (GoneAct.Hand, nearOne.Member);
            if (away != null) return (GoneAct.Away, away.Member);
        }
        return groundNow ? (GoneAct.Ground, "") : (GoneAct.Seek, "");
    }

    /// <summary>The move handed to member, who holds its object: carry (a put back stays a put back, else place), member its carrier and
    /// worker, bag0 its Bag0 (HandBag0), tried at once.</summary>
    public static void HandOver(BasePlanMove m, string member, int bag0, long unix)
    {
        m.State = BasePlanMove.Carry; m.Phase = m.Phase == "restore" ? "restore" : "place";
        m.Carrier = member ?? ""; m.Worker = member ?? ""; m.Bag0 = Math.Max(0, bag0); m.NextTry = 0; m.Fail = ""; m.Unix = unix;
    }
    /// <summary>The Bag0 of a move handed over: the bag less the other moves' share less this one (in the bag = more than this).</summary>
    public static int HandBag0(int bag, int reserved) => Math.Max(0, bag - reserved - 1);

    /// <summary>Its object is in the main base chest at (x, y): paused till a member takes it out (30 min, then PauseIfLong); its target
    /// mark kept.</summary>
    public static void ChestWait(BasePlanMove m, int x, int y, long unix)
    {
        m.State = BasePlanMove.Paused; m.Phase = ""; m.Fail = ChestWaitWhy + x.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + y.ToString(System.Globalization.CultureInfo.InvariantCulture);
        m.Worker = ""; m.Carrier = ""; m.Bag0 = 0; m.NextTry = 0; m.Unix = unix;
    }
    /// <summary>Its object is in the bag of member, outside the base: paused till that member comes in (no end); its target mark kept.</summary>
    public static void MemberWait(BasePlanMove m, string member, long unix)
    {
        m.State = BasePlanMove.Paused; m.Phase = ""; m.Fail = MemberWaitWhy + (member ?? ""); m.Worker = ""; m.Carrier = ""; m.Bag0 = 0; m.NextTry = 0; m.Unix = unix;
    }
    /// <summary>The move waits for its object to come out of a chest or in with a member.</summary>
    public static bool Waiting(BasePlanMove m) => m != null && m.State == BasePlanMove.Paused && (m.Fail.StartsWith(ChestWaitWhy, StringComparison.Ordinal) || m.Fail.StartsWith(MemberWaitWhy, StringComparison.Ordinal));
    /// <summary>The chest a waiting move waits on.</summary>
    public static bool ChestOf(BasePlanMove m, out int x, out int y)
    {
        x = y = 0;
        if (m == null || m.State != BasePlanMove.Paused || !m.Fail.StartsWith(ChestWaitWhy, StringComparison.Ordinal)) return false;
        var p = m.Fail.Substring(ChestWaitWhy.Length).Split(',');
        return p.Length == 2 && int.TryParse(p[0], out x) && int.TryParse(p[1], out y);
    }
    /// <summary>The member a waiting move waits for ("" none).</summary>
    public static string WaitMember(BasePlanMove m) => m != null && m.State == BasePlanMove.Paused && m.Fail.StartsWith(MemberWaitWhy, StringComparison.Ordinal) ? m.Fail.Substring(MemberWaitWhy.Length) : "";

    /// <summary>
    /// A chest wait: the member that took the object out — waitBase (each member's count when the wait began; null after a restart) and
    /// now; inBase(member): in the main base now. A member in the base whose count rose → that member (one of the station is enough); a
    /// rise outside the base moves its count. With no waitBase: the first member in the base holding it (Holds). "" none.
    /// </summary>
    public static string ChestTaken(BasePlanRecord r, BasePlanMove m, GoneCount waitBase, GoneCount now, Func<string, bool> inBase, IList<MoveHolder> holders)
    {
        if (waitBase != null)
        {
            var g = Gain(waitBase, new GoneCount { Bags = now?.Bags ?? new Dictionary<string, int>(StringComparer.Ordinal) }, inBase, false);
            return g.act == GainAct.Member ? g.who : "";
        }
        if (holders != null) foreach (var h in holders) if (h.Near && Holds(r, m, h)) return h.Member;
        return "";
    }

    public enum MemberWaitAct { Keep, Hand, Back }
    /// <summary>A member wait: x the waited member (null: not in the world). In and near, still holding it → Hand; gone, or not holding it
    /// any more → Back (ok again); else Keep.</summary>
    public static MemberWaitAct MemberWaitNow(BasePlanRecord r, BasePlanMove m, MoveHolder x)
    {
        if (x == null || !Holds(r, m, x)) return MemberWaitAct.Back;
        return x.Near ? MemberWaitAct.Hand : MemberWaitAct.Keep;
    }
    /// <summary>A member wait given back: ok again, no worker.</summary>
    public static void WaitBack(BasePlanMove m, long unix) { m.State = BasePlanMove.Ok; m.Fail = ""; m.Worker = ""; m.Carrier = ""; m.Unix = unix; }

    /// <summary>(x, y) is within GroundTiles of the move's tile (a drop there is its drop).</summary>
    public static bool InGroundTiles(BasePlanMove m, float x, float y) => Math.Abs(x - m.EntX) <= GroundTiles && Math.Abs(y - m.EntY) <= GroundTiles;
    /// <summary>A member at (x, y) sees round the move's tile: within SeekSeeTiles of it.</summary>
    public static bool SeekSees(BasePlanMove m, float x, float y) => Math.Abs(x - m.EntX) <= SeekSeeTiles && Math.Abs(y - m.EntY) <= SeekSeeTiles;
    /// <summary>A seek the watch did not see go: a chest counts as holding the object from PickedMin up (its count before is this).</summary>
    public static int SeekChestsBefore(string item) => PickedMin(item) - 1;
}

/// <summary>A member in the world with its bag's count of a move's item (N) and whether it is near (the main base, or within NearTiles of
/// the move's tile).</summary>
public sealed class MoveHolder
{
    public string Member = "";
    public int N;
    public bool Near;
}

public static partial class AIBasePlanMove
{
    // ------------------------------------------------------------------ 3.3-2 asked once (고침 4)

    /// <summary>
    /// A move question closed (3.3 · 3.3-2): why = "answered" (its moves already set by the answer), stale (a day) · session_end · moved
    /// · switch · redesign (no answer), yielded (the base area question first). Shown and no answer: each object still asked →
    /// asked_objects none, its move dropped. Yielded or not shown: not asked (dropped, times not counted). for_move cleared.
    /// prev: the record the moves are in (the redesign: the record before).
    /// </summary>
    public static void Close(BasePlanRecord r, BasePlanMoveAsk q, string why, long unix, BasePlanRecord prev = null)
    {
        if (q == null || q.State != BasePlanMoveAsk.Open) return;
        q.State = BasePlanMoveAsk.Closed; q.Why = why ?? "";
        var src = prev ?? r;
        foreach (var id in q.Moves)
        {
            var m = src.Moves.Find(x => x.Id == id);
            if (m == null || m.State != BasePlanMove.Asked) continue;
            bool counts = q.Shown && why != Yielded;
            if (counts) Asked(r, m, AskedObject.None, unix);
            else if (m.Times > 0) m.Times--;   // yielded / not shown: not asked
            m.State = BasePlanMove.Dropped; m.Fail = why ?? ""; m.Unix = unix;
            ClearForMove(src, m); if (src != r) ClearForMove(r, m);
        }
    }

    /// <summary>3.3-2: a host's object asked once — its row (tile · ObjectID) with the answer (ok · no · none), one per object.</summary>
    public static void Asked(BasePlanRecord r, BasePlanMove m, string answer, long unix)
    {
        r.AskedObjects.RemoveAll(o => o.X == m.EntX && o.Y == m.EntY && o.Item == m.Item);
        r.AskedObjects.Add(new AskedObject { X = m.EntX, Y = m.EntY, Item = m.Item, Unix = unix, Answer = answer });
    }

    /// <summary>The host's answer to one asked move: yes → ok (its first try within 60 min, H27) and asked_objects ok; no → kept,
    /// asked_objects no, the mark cleared.</summary>
    public static void Answered(BasePlanRecord r, BasePlanMove m, bool yes, long unix)
    {
        if (m.State != BasePlanMove.Asked) return;
        if (yes)
        {
            m.State = BasePlanMove.Ok; m.OkUnix = unix; Asked(r, m, AskedObject.Yes, unix);
            // review-C 꼭1: the yes is for this object → this target tile only
            var t = SlotOf(r, m.To); var row = r.AskedObjects.Find(o => o.X == m.EntX && o.Y == m.EntY && o.Item == m.Item);
            if (t != null && row != null) { row.HasTarget = true; row.TX = t.X; row.TY = t.Y; }
        }
        else { m.State = BasePlanMove.Kept; m.Unix = unix; Asked(r, m, AskedObject.No, unix); ClearForMove(r, m); }
    }

    /// <summary>3.3-2 풀림 (review-C 꼭1 · 확인7, HEAD): the host's '@member (item) 옮겨도 돼' — that one row (its tile and item) free: moved without
    /// asking at the next design that picks it, at any target; or '/ai base 옮기기 다시' (item null: every no · none row gone — asked once
    /// more; ok · free rows stay). Returns the rows changed.</summary>
    public static int Release(BasePlanRecord r, string item, long unix, int? x = null, int? y = null)
    {
        if (r == null) return 0;
        if (item == null) return r.AskedObjects.RemoveAll(o => o.Answer == AskedObject.No || o.Answer == AskedObject.None);
        var rows = r.AskedObjects.FindAll(o => string.Equals(o.Item, item, StringComparison.OrdinalIgnoreCase) && (x == null || o.X == x && o.Y == y));
        if (rows.Count != 1) return 0;   // 확인7: that object only — two of a name are not guessed
        rows[0].Answer = AskedObject.Free; rows[0].HasTarget = false; rows[0].Unix = unix;
        return 1;
    }

    /// <summary>'/ai … base 옮기기 취소' (review-C 확인6 · review-D 확인3, HEAD): every yes taken back — the ok · free rows turn no (not asked
    /// again till '옮기기 다시'), then every open move ends as at the switch off (a struck or carried one put back to its own tile). Returns
    /// the move ids changed.</summary>
    public static List<string> Cancel(BasePlanRecord r, long unix)
    {
        if (r == null) return new List<string>();
        // TPC R3 B3: only the objects of the moves cancelled (open now) — another object's yes or release stays
        foreach (var o in r.AskedObjects)
            if ((o.Answer == AskedObject.Yes || o.Answer == AskedObject.Free) && r.Moves.Exists(m => !m.Ended && m.EntX == o.X && m.EntY == o.Y && m.Item == o.Item))
            { o.Answer = AskedObject.No; o.HasTarget = false; o.Unix = unix; }
        foreach (var m in r.Moves)
            if (!m.Ended && m.Owner == BasePlanMove.OwnerUnknown && m.OkUnix > 0 && !Struck(m) && !r.AskedObjects.Exists(o => o.X == m.EntX && o.Y == m.EntY && o.Item == m.Item))
                Asked(r, m, AskedObject.No, unix);   // a yes with no row (none written yet): taken back too
        return EndAll(r, CancelWhy, unix);
    }

    // ------------------------------------------------------------------ P7

    /// <summary>3.1 확인4: P7 — every move of this design ended, some object not fitting it was left out of the moves, and P7 not asked for
    /// this design yet. The caller marks P7 when it starts the judgement.</summary>
    /// review-C 꼭4 (HEAD): only the moves that ended after this design was applied count (the ended ones it took over, the day's history,
    /// and those it dropped are of the batch before) — a P7 design that makes no new move never starts P7 again: one P7 a batch of moves.
    public static bool P7Due(BasePlanRecord r) => r != null && !r.P7 && r.MovesLeft > 0 && r.Moves.Exists(m => m.Ended && m.Unix > r.Unix) && r.Moves.TrueForAll(m => m.Ended);
}

public static partial class AIBasePlanMove
{
    /// <summary>4.5 (고침 2 확인4, H25): the placing at (x, y) of item is a person's object being moved — a move in its place (the target
    /// slot's anchor) or restore (its own tile) phase, that item, origin unknown. Then PlaceSkill's four records are written as a
    /// person's (not this member's); anything else (the same item to another tile, an AI's object) as before.</summary>
    public static bool MovedOrigin(BasePlanRecord r, int x, int y, string item) => Placing(r, x, y, item, m => m.Origin == BasePlanMove.OwnerUnknown);
    /// <summary>The placing at (x, y) of item is a move's own (its target or its own tile), whoever's the object is.</summary>
    public static bool PlacedByMove(BasePlanRecord r, int x, int y, string item) => Placing(r, x, y, item, m => true);
    /// <summary>The move's object is on its own tile (EntX, EntY) or was taken off it just now: not carried or in a grave yet (a carried one's
    /// tile can be another one it is to be put down on).</summary>
    public static bool FromItsTile(BasePlanMove m) => m.State != BasePlanMove.Carry && m.State != BasePlanMove.Grave;
    static bool Placing(BasePlanRecord r, int x, int y, string item, Func<BasePlanMove, bool> which)
    {
        if (r == null || string.IsNullOrEmpty(item)) return false;
        foreach (var m in r.Moves)
        {
            if (!which(m) || m.Item != item || !Held(m)) continue;
            if (m.Phase == "restore" && m.EntX == x && m.EntY == y) return true;
            if (m.Phase == "place") { var t = SlotOf(r, m.To); if (t != null && t.X == x && t.Y == y) return true; }
        }
        return false;
    }
}

public static partial class AIBasePlanMove
{
    /// <summary>②단계 N9 test command ('/ai baseplan move', testcmds.on): a move put in by hand as if the judge chose it — the object item at
    /// (x, y), its owner by the ledger and the record (Owner), the target a free slot fitting it in zone (or any zone of its kind). AI → ok,
    /// a person's / not known → planned (asked by N7), its target kept (for_move). null with why: no slot, or the object moving already.</summary>
    public static BasePlanMove Inject(BasePlanRecord r, string item, int x, int y, int w, int h, string zone, AIPlacedObjects ledger, long unix, out string why)
    {
        why = "";
        if (r.Moves.Exists(m => !m.Ended && m.EntX == x && m.EntY == y)) { why = "이미 옮기는 중"; return null; }
        string kind = AIBasePlanRules.KindOf(item);
        string use = kind == "store" ? null : AIBasePlanRules.RowKindByName(item);
        var match = AIBasePlanSlots.RuntimeMatchProvider != null
            ? AIBasePlanSlots.RuntimeMatchProvider(null, r.Slots, item, w, h, use, false)
            : AIBasePlanSlots.OptionsForRecord(r, AIBasePlanSlots.Key(item, w, h, use));
        var zones = r.Zones.FindAll(z => z.Kind == kind && (string.IsNullOrEmpty(zone) || z.Id == zone));
        BasePlanSlot slot = null;
        foreach (var z in zones) { slot = AIBasePlanSlots.Pick(r.Slots.FindAll(s => s.Zone == z.Id && !(s.X == x && s.Y == y) && !r.Moves.Exists(o => !o.Ended && o.To == s.Id)), item, w, h, "", 0, null, use: use, match: match); if (slot != null) break; }   // not another open move's target
        if (slot == null) { why = $"{kind} 구역에 {item} {w}×{h} 빈 자리가 없음"; return null; }
        var own = Owner(item, x, y, ledger, r.Slots, null);
        // review-D 확인10: a host's object keeps the asked-once rules — asked once with no yes: not put in; released or a yes for this target:
        // as a design would set it (ApplyMoves)
        var row = own.owner == BasePlanMove.OwnerUnknown ? r.AskedObjects.Find(o => o.X == x && o.Y == y && o.Item == item) : null;
        if (row != null && (row.Answer == AskedObject.No || row.Answer == AskedObject.None)) { why = "한 번 물었음(호스트) — '/ai base 옮기기 다시' 뒤에 넣을 수 있음"; return null; }
        var m = new BasePlanMove { Id = "m" + NextId(r).ToString(System.Globalization.CultureInfo.InvariantCulture), Item = item, FromX = x, FromY = y, EntX = x, EntY = y, W = w, H = h, ToZone = slot.Zone, To = slot.Id,
                                   Owner = own.owner, Origin = own.origin, State = own.owner == BasePlanMove.OwnerAi ? BasePlanMove.Ok : BasePlanMove.Planned, Why = "시험 명령", By = "test", Unix = unix };
        if (row != null && row.Answer == AskedObject.Free) { m.State = BasePlanMove.Ok; m.OkUnix = unix; }
        else if (row != null && row.Answer == AskedObject.Yes && row.HasTarget && row.TX == slot.X && row.TY == slot.Y) { m.State = BasePlanMove.OkKept; m.OkUnix = Math.Max(1, row.Unix); }
        slot.ForMove = m.Id;   // review-D 확인6: the target kept for the move, an AI's too
        r.Moves.Add(m);
        return m;
    }
}

// ②단계 review-D (2026-11-17, HEAD 결정 D꼭1~5 · D확인1 · 2 · 4 · 5 · 11): the game's choices of the move run, here as rules the core-tests
// can run — who takes a move and when (one look a second for each member, not one for all: 꼭4), what a member does with a move skill
// running (in combat or down it lets go and keeps the move's state: 꼭1), the waits before a claim and before each swing (꼭5 · 확인4),
// the tries after a failure (3 with a growing gap, then paused, cancelled 30 min later; a carried one never let go: 꼭2), the host's
// stop and a member gone (꼭3 · 확인5).
public sealed class TidyLook
{
    public string Me = "";
    public bool On, MoveOn, Here;            // baseplan on; baseplan-move on; the record is the main base's of this base point
    public bool Combat, Down;                // this member in a fight (or its emergency) · down (health 0)
    public bool Danger;                      // review-CD2 꼭3 · 확인6: an enemy near, hit lately or health low — no new move; carrying: put down first
    public Func<BasePlanMove, bool> InBag;   // review-CD2 꼭3: the move's object back in this member's bag (above its Bag0) — a grave move goes on
    public Func<BasePlanMove, bool> OnTile;  // TPC R2 B7ⓐ: the move's object still stands on its tile (read only for a gone member's move)
    public bool Running, RunningMine;        // a skill of this member runs · it is this member's move skill
    public bool RunningTake;                 // this member's chest-take skill runs
    public bool AnyTakeRunning;              // another member's chest-take skill runs
    public float Now; public long Unix;
    public Func<BasePlanMove, bool> Nearest; // this member is the joined member in the base nearest the move's object (null: yes)
    public Func<string, bool> Joined;        // a member is in the world (null: all)
    public Func<BasePlanMove, bool> CanTakeChest; // null: disabled; checks whether this member may start taking the move's object from its chest
}

public static partial class AIBasePlanMove
{
    public const float LookSeconds = 1f;                       // a member looks for a move to take once a second (its own clock: 꼭4)
    public static readonly long[] RetryGaps = { 60, 180, 600 }; // 꼭2: the gaps before the 1st · 2nd · 3rd try again
    public const int MaxRetries = 3;
    // 사용자 결정 2026-11-17: no '3 tiles of the host' wait any more — the host using it (AIHostUse) waits as another member's use does
    public enum TidyAct { None, Hold, Pause, Resume, Claim, Free, TakeChest }

    /// <summary>The carrier went down with the object — grave (its tile written), not lost; its phase kept (place: back in the bag it goes
    /// to the design's slot; restore: to its own tile; none: place).</summary>
    public static void Graved(BasePlanMove m, int x, int y, long unix) { m.State = BasePlanMove.Grave; if (m.Phase != "restore") m.Phase = "place"; m.GraveX = x; m.GraveY = y; m.Unix = unix; m.NextTry = 0; }

    static bool GoneWorker(BasePlanMove m, TidyLook k) => k.Joined != null && (m.Carrier != "" ? !k.Joined(m.Carrier) : m.Worker != "" && !k.Joined(m.Worker));

    /// <summary>
    /// review-D 꼭1 · 꼭4 · 확인5 · 확인11: what this member does about the base's moves this frame (AIBaseTidyRun.Owns runs it after the
    /// brain's self-defence, down, emergency, goal end and combat script lines).
    /// - Its move skill runs: in a fight or down → Pause (the skill stopped, the move's state kept: it goes on after); else Hold (the
    ///   brain waits this frame).
    /// - Down or in a fight: nothing starts.
    /// - A move not struck yet whose worker left the world: Free (back to its yes, another member may take it); one carried by a member
    ///   who left waits for that member (it is in that bag) and does not hold the base's other moves.
    /// - Its own move going on (a restart, a cut skill): Resume at its step boundary, once its next try is due.
    /// - Else, the switches on and this base point: once a second for this member (nextLook by member), at its step boundary, no other
    ///   move going on in the base (of a member in the world): the first ok · ok_kept move due whose worker is this member, or no one and
    ///   this member is the nearest → Claim.
    /// </summary>
    public static (TidyAct act, BasePlanMove m) Tidy(BasePlanRecord r, TidyLook k, IDictionary<string, float> nextLook)
    {
        if (k.RunningMine || k.RunningTake) return (k.Combat || k.Down || k.Danger ? TidyAct.Pause : TidyAct.Hold, null);
        if (r == null || k.Down || k.Combat) return (TidyAct.None, null);
        // TPC R2 B7ⓐ: phase break with the object still on its tile (no swing landed) counts as not struck
        var orphan = r.Moves.Find(m => Going(m) && GoneWorker(m, k) && (!Struck(m) || m.State == BasePlanMove.Doing && m.Phase == "break" && k.OnTile != null && k.OnTile(m))
                                       || IsOpen(m) && m.Worker != "" && k.Joined != null && !k.Joined(m.Worker));
        if (orphan != null) return (TidyAct.Free, orphan);
        var mine = r.Moves.Find(m => Going(m) && (m.Carrier == k.Me || m.Carrier == "" && m.Worker == k.Me));
        if (mine != null) return !k.Running && !k.Danger && mine.NextTry <= k.Unix ? (TidyAct.Resume, mine) : (TidyAct.None, null);
        // review-CD2 꼭3: its object back from the grave into this bag — goes on (put back on its own tile)
        var grave = r.Moves.Find(m => m.State == BasePlanMove.Grave && m.Carrier == k.Me && k.InBag != null && k.InBag(m));
        if (grave != null) return !k.Running && !k.Danger ? (TidyAct.Resume, grave) : (TidyAct.None, null);
        if (!k.On || !k.MoveOn || !k.Here) return (TidyAct.None, null);
        if (nextLook != null) { nextLook.TryGetValue(k.Me ?? "", out float at); if (k.Now < at) return (TidyAct.None, null); nextLook[k.Me ?? ""] = k.Now + LookSeconds; }
        if (k.Running || k.Danger) return (TidyAct.None, null);   // review-CD2 꼭3 (a): no enemy near, health enough
        if (r.Moves.Exists(m => Going(m) && !GoneWorker(m, k)) || k.AnyTakeRunning) return (TidyAct.None, null);
        foreach (var m in r.Moves)
        {
            if (m.State != BasePlanMove.Ok && m.State != BasePlanMove.OkKept || m.NextTry > k.Unix) continue;
            if (m.Worker == k.Me) return (TidyAct.Claim, m);
            if (m.Worker == "" && (k.Nearest == null || k.Nearest(m))) return (TidyAct.Claim, m);
        }
        if (k.CanTakeChest != null)
        {
            foreach (var m in r.Moves)
            {
                if (!ChestOf(m, out _, out _)) continue;
                if (k.CanTakeChest(m)) return (TidyAct.TakeChest, m);
            }
        }
        return (TidyAct.None, null);
    }

    /// <summary>A move not struck given back (its worker left, the brain let go of it): its yes as it was, no worker; nothing counted.
    /// onTile (TPC R2 B7ⓐ): phase break but the object still stands on its tile (no swing landed) — given back too.</summary>
    public static void Unclaim(BasePlanMove m, bool onTile = false)
    {
        if (m != null && onTile && m.State == BasePlanMove.Doing && m.Phase == "break") { m.Phase = ""; m.Bag0 = 0; }
        if (m == null || Struck(m)) return;
        if (m.State == BasePlanMove.Doing) m.State = m.Owner == BasePlanMove.OwnerUnknown && m.OkUnix > 0 && m.Tries > 0 ? BasePlanMove.OkKept : BasePlanMove.Ok;
        m.Phase = ""; m.Worker = "";
    }

    /// <summary>review-D 꼭2 · 확인4 (사용자 결정 2026-11-17): why to wait before claiming: the bag full, the inside not empty or not read, the host
    /// using it (AIHostUse: its window open on it), another member using it (its plan or goal there). "" none.</summary>
    public static string WaitWhy(int bagRoom, MoveSight s, bool hostUsing, int usedBy)
    {
        if (bagRoom < 1) return "bag full";
        if (s != null && s.EntSeen && !s.InnerKnown) return "inner_unread";
        if (s != null && s.EntSeen && s.Inner > 0) return $"inner {s.Inner}";
        if (hostUsing) return "host using";
        if (usedBy > 0) return "in use";
        return "";
    }

    public enum RetryOut { Again, Paused, Held, HeldQuiet }
    public const long HostWaitGap = 60;   // 기지 넓히기 1차 X5 (3.10 B): the host using it — looked at again in 60 s, no try counted
    /// <summary>기지 넓히기 1차 X5 (3.10 A8 · B): the host using the move's object — false once its wait passed 30 min (then claimed / struck anyway).</summary>
    public static bool HostUsingNow(BasePlanMove m, bool hostUsing, long unix) => hostUsing && !(m != null && AIHostUse.UseWait(m.HostWait, unix));

    public const float PlaceSeconds = 20f;   // TPC R2 A9: a place (or put back) not seen done in 20 s has failed
    /// <summary>TPC R2 A9: the place skill has failed when its tile is taken (a wall or another object there), or it has pressed 20 s.</summary>
    public static string PlaceStuck(float since, bool tileTaken) => tileTaken ? "tile taken" : since > PlaceSeconds ? "not placed in 20 s" : "";
    public enum RestoreNext { Near, Hold }
    /// <summary>TPC R2 A9: a put back that failed — first the nearest free base tile by its own tile (once), then held (told once).</summary>
    public static RestoreNext AfterRestoreFail(bool triedNear, bool nearFound) => !triedNear && nearFound ? RestoreNext.Near : RestoreNext.Hold;
    /// <summary>TPC R2 A9: held at once (told once, tried again every 30 min) — the tries before are skipped.</summary>
    public static RetryOut HoldNow(BasePlanRecord r, BasePlanMove m, string why, long unix) { if (m.Retry < MaxRetries) m.Retry = MaxRetries; return RetryAfter(r, m, why, unix); }

    /// <summary>TPC R2 B6: put down safe (danger) on another tile — the move ends 'dropped' (safe), the object a person's or an AI's as
    /// before on that tile; a new design may choose it again (a person's by its yes pair). The design slot it left is free.</summary>
    public static void SafeDown(BasePlanRecord r, BasePlanMove m, int fromX, int fromY, long unix)
    {
        m.State = BasePlanMove.Dropped; m.Phase = ""; m.Fail = $"safe: put down at ({m.EntX},{m.EntY})"; m.Unix = unix;
        foreach (var s in r.Slots)
            if (s.State == BasePlanSlot.Placed && s.X == fromX && s.Y == fromY) { s.State = BasePlanSlot.Free; s.Seen = ""; s.PlacedBy = ""; s.Origin = ""; s.Moved = 0; s.Unix = unix; }
        ClearForMove(r, m);
    }

    /// <summary>TPC R2 B4: before a claim — the object changed (another item, or none) fails at once, before any wait.</summary>
    public static (bool fail, string why) ClaimWhy(BasePlanMove m, int bagRoom, MoveSight s, bool hostUsing, int usedBy)
    {
        if (s != null && !s.EntSeen) return (true, "tile");
        if (s != null && s.ItemThere != m.Item) return (true, $"id {m.Item}≠{s.ItemThere}");
        return (false, WaitWhy(bagRoom, s, hostUsing, usedBy));
    }


    /// <summary>
    /// review-D 꼭2 (HEAD): a wait or a failure of a move — tried again up to 3 times, the gap growing (1 · 3 · 10 min, its next_try); then
    /// a move not struck is paused (cancelled 30 min later by PauseIfLong, review-C 확인3); a carried one is never let go (it would be
    /// lost) — tried again every 30 min, told once (Held; HeldQuiet after). The chat and the log say a change of state only (the caller).
    /// </summary>
    public static RetryOut RetryAfter(BasePlanRecord r, BasePlanMove m, string why, long unix)
    {
        // 기지 넓히기 1차 X5 (plan-6 3.10 B, 사용자 결정 B): the host using it is no try — looked at again in 60 s, its own 30 min clock (A8:
        // then hostUsing is taken as false by the caller, HostWaitOver)
        if (why == "wait host using")
        {
            if (m.HostWait == 0) m.HostWait = unix;
            m.Fail = why;
            if (m.State != BasePlanMove.Carry) { if (m.State == BasePlanMove.Doing && m.Phase != "search" && m.Phase != "restore") { m.Phase = ""; m.Bag0 = 0; } Unclaim(m); }
            m.NextTry = unix + HostWaitGap;
            return RetryOut.Again;
        }
        m.HostWait = 0;
        m.Retry++; m.Fail = why ?? "";
        // review-CD2 꼭2: only an object in the bag is held — a swing that did not take it (still on its tile) is an ordinary failure
        if (m.State != BasePlanMove.Carry)
        {
            if (m.State == BasePlanMove.Doing && m.Phase != "search" && m.Phase != "restore") { m.Phase = ""; m.Bag0 = 0; }
            Unclaim(m);
            if (m.Retry <= MaxRetries) { m.NextTry = unix + RetryGaps[m.Retry - 1]; return RetryOut.Again; }
            m.State = BasePlanMove.Paused; m.Unix = unix; m.NextTry = 0;
            return RetryOut.Paused;
        }
        if (m.Retry <= MaxRetries) { m.NextTry = unix + RetryGaps[m.Retry - 1]; return RetryOut.Again; }
        m.NextTry = unix + PauseSeconds;
        return m.Retry == MaxRetries + 1 ? RetryOut.Held : RetryOut.HeldQuiet;
    }

    /// <summary>review-D 꼭5 (HEAD): right before every swing (in reach, after the walk) — the object still that item and its inside known
    /// empty (Q2 (가): a chest filled while the worker walked is not struck), the host not using it (사용자 결정 2026-11-17). "" strike; else
    /// why: "inner …" / "host using" wait, anything else the move failed.</summary>
    public static string StrikeGate(BasePlanMove m, bool entThere, string itemThere, bool innerKnown, int inner, bool hostUsing)
    {
        if (!entThere) return "";   // gone: struck already (the pickup collects it)
        if (itemThere != m.Item) return $"id {m.Item}≠{itemThere}";
        if (!innerKnown) return "inner_unread";
        if (inner > 0) return $"inner {inner}";
        if (hostUsing) return "host using";
        return "";
    }

    /// <summary>review-D 꼭3: the host's '/ai stop' (or its member leaving the base's move to the host) — a move not struck is let go
    /// (dropped: stopped; a person's yes row stays), one struck or carried is put back to its own tile (restore). True when changed.</summary>
    public static bool HostStop(BasePlanRecord r, BasePlanMove m, long unix)
    {
        if (m == null || m.Ended) return false;
        if (Struck(m)) { if (m.Phase == "restore") return false; m.Phase = "restore"; m.Fail = "stopped"; m.NextTry = 0; ClearForMove(r, m); return true; }
        m.State = BasePlanMove.Dropped; m.Fail = "stopped"; m.Phase = ""; m.Unix = unix; m.Worker = ""; ClearForMove(r, m);
        return true;
    }

    /// <summary>review-D 꼭3: what the running move skill does with what the record says now (read at the start of every tick): Go on, Stop
    /// (the move ended before anything was struck: switch off, cancel, stop), PutBack (it turned to restore: the switch, a cancel, the base
    /// moved, a stop — put back on its own tile, never on the target).</summary>
    public enum SkillAct { Go, Stop, PutBack }
    public static SkillAct SkillNow(BasePlanMove m, bool restoring)
    {
        if (m == null || m.Ended) return SkillAct.Stop;
        if (m.Phase == "restore" && !restoring) return SkillAct.PutBack;
        return SkillAct.Go;
    }
}

public enum BasePlanTakeStatus { Running = 0, Done = 1, Failed = 2, Cancelled = 3 }

public sealed class BasePlanTakeRun
{
    public object Handle;
    public string WorldId = "", BaseId = "", MoveId = "", MoveKey = "", Item = "";
    public int BaseX, BaseY;
    public int ChestX, ChestY;
    public float StartAt;
    public bool StopSent;
    public int HostStopRev = int.MinValue;
}

public sealed class BasePlanTakeTracker
{
    public static readonly long[] TakeFailLadder = { 60, 180, 600 };
    public const float TakeLimitSeconds = 30f;
    public const long TakeHandoverGraceSeconds = 5;
    public const long TakeMemWaitBackoffSeconds = 5;

    private readonly Dictionary<string, BasePlanTakeRun> _takes = new Dictionary<string, BasePlanTakeRun>(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _takeBackoff = new Dictionary<string, long>(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _takeFails = new Dictionary<string, int>(StringComparer.Ordinal);

    public BasePlanTakeRun TakeOf(string member)
    {
        string key = member ?? "";
        if (!_takes.TryGetValue(key, out var r)) _takes[key] = r = new BasePlanTakeRun();
        return r;
    }

    public static string TakeKey(string worldId, BasePlanRecord rec, BasePlanMove m)
        => (worldId ?? "") + "|" + (rec?.BaseId ?? "") + "|" + (m?.Id ?? "");

    public bool IsBackedOff(string tk, long unix) => !string.IsNullOrEmpty(tk) && _takeBackoff.TryGetValue(tk, out long until) && unix < until;

    public void SetBackoff(string tk, long until)
    {
        if (!string.IsNullOrEmpty(tk)) _takeBackoff[tk] = until;
    }

    public void RecordFail(string tk, long unix)
    {
        if (string.IsNullOrEmpty(tk)) return;
        _takeFails.TryGetValue(tk, out int n);
        long wait = TakeFailLadder[Math.Min(n, TakeFailLadder.Length - 1)];
        _takeFails[tk] = n + 1;
        _takeBackoff[tk] = unix + wait;
    }

    public static void ClearTakeRun(BasePlanTakeRun tr)
    {
        if (tr == null) return;
        tr.Handle = null;
        tr.WorldId = tr.BaseId = tr.MoveId = tr.MoveKey = tr.Item = "";
        tr.BaseX = tr.BaseY = 0;
        tr.ChestX = tr.ChestY = 0;
        tr.StartAt = 0f;
        tr.StopSent = false;
    }

    public void SettleTakeRun(BasePlanTakeRun tr, string worldId, BasePlanTakeStatus st, string reason, long unix, Action<string> log = null)
    {
        if (tr == null || tr.Handle == null) return;
        if (tr.WorldId == (worldId ?? ""))
        {
            if (st == BasePlanTakeStatus.Done)
            {
                if (!string.IsNullOrEmpty(tr.MoveKey))
                {
                    _takeBackoff[tr.MoveKey] = unix + TakeHandoverGraceSeconds;
                    _takeFails.Remove(tr.MoveKey);
                }
                log?.Invoke($"BASEPLAN take done {tr.MoveId} ({tr.Item}) — grace {TakeHandoverGraceSeconds}s");
            }
            else if (st == BasePlanTakeStatus.Failed && !tr.StopSent)
            {
                RecordFail(tr.MoveKey, unix);
                log?.Invoke($"BASEPLAN take failed {tr.MoveId} ({tr.Item}): {reason}");
            }
        }
        ClearTakeRun(tr);
    }

    public static bool TakeMoveValid(BasePlanRecord rec, BasePlanTakeRun tr, string member)
    {
        if (rec == null || tr == null) return false;
        var mv = rec.Moves.Find(x => x.Id == tr.MoveId);
        if (mv == null) return false;
        bool stillChest = AIBasePlanMove.ChestOf(mv, out int cx, out int cy)
            && cx == tr.ChestX && cy == tr.ChestY && mv.Item == tr.Item;
        bool handedToMe = mv.State == BasePlanMove.Carry && mv.Carrier == member && mv.Item == tr.Item;
        return stillChest || handedToMe;
    }

    public static bool SameScopeAndMoveValid(string worldId, BasePlanRecord rec, bool here, bool planOn, bool moveOn, BasePlanTakeRun tr, string member)
        => tr != null
           && (worldId ?? "") == tr.WorldId
           && rec != null && here
           && rec.BaseId == tr.BaseId && rec.AtPoint(tr.BaseX, tr.BaseY)
           && planOn && moveOn
           && TakeMoveValid(rec, tr, member);

    public bool AnyTakeRunning(string me, string worldId, BasePlanRecord rec, bool here, bool planOn, bool moveOn, long unix,
        Func<string, bool> joined, Func<object, BasePlanTakeStatus> statusOf, Func<object, string> reasonOf, Action<string> log = null)
    {
        bool other = false;
        foreach (var kv in _takes)
        {
            string member = kv.Key;
            var tr = kv.Value;
            if (tr == null || tr.Handle == null) continue;
            bool isJoined = joined == null || joined(member);
            if (tr.WorldId != (worldId ?? ""))
            {
                if (member == me || !isJoined) ClearTakeRun(tr);
                continue;
            }
            var st = statusOf(tr.Handle);
            if (st != BasePlanTakeStatus.Running)
            {
                SettleTakeRun(tr, worldId, st, reasonOf != null ? reasonOf(tr.Handle) : "", unix, log);
                continue;
            }
            bool invalid = !isJoined
                || rec == null || !here
                || tr.BaseId != rec.BaseId || !rec.AtPoint(tr.BaseX, tr.BaseY)
                || !planOn || !moveOn
                || !TakeMoveValid(rec, tr, member);
            if (invalid)
            {
                if (member == me || !isJoined) ClearTakeRun(tr);
                continue;
            }
            if (member != me) other = true;
        }
        return other;
    }
}
