// GearJudged — 안 쓰는 물건 정리 X4 (design.md 개정 3.4, 4-4 · 2-7 · 3-4 · 5-3; 묶음 ②): the world's ledger of what the LLM judged of each gear
// piece, so a piece is not asked again and again. Unity-free (core-tests UNUSED-X4). One file per world, AIPlayers/<world>/unused-gear.json
// (a file of another form is left unread and never saved over — the game side, X6). Shared by every member (a chest piece is judged by the
// asking member, a bag piece by its own member).
//
// A piece's key is its slot, never its durability (검수 H4: a tool's amount is its durability — one use made it a 'new piece' before):
//   bag:<member>|<slot>|<item>|<variation>     chest:<chest key>|<slot>|<item>|<variation>
// Each record keeps the durability when it was shown (Dur, a fact). The same piece: the same key and durability now ≤ Dur; higher → another
// piece came into that slot (or a repair): the record goes and it is a new piece.
// Values (결정 N3): 안씀 (to [안 씀], X7a moves it) · 나눔 (to the gear chests, a bag piece) · 씀 · 씀(나눔) (put into a gear chest by a 나눔) ·
// 씀(꺼내 씀) (taken out of [안 씀] on purpose) · 씀(답 없음) · and 물음 (shown, no answer yet).
// When it is asked again (결정 Q2 (a), only these two): no answer → once more after 30 minutes, then 씀(답 없음); the kind's best value rose →
// the 씀 · 씀(나눔) · 씀(답 없음) pieces once (씀(꺼내 씀) never, L5). Always: a 안씀 / 나눔 bag piece used since (durability down) is taken back
// as 씀 (no move); a 씀 record follows its piece to another slot of the same member (L3-2); a [안 씀] chest's pieces' records go; a record
// not seen for 30 days goes. X7a (HEAD 결정, H4): a 안씀 / 나눔 mark follows its piece the same way (durability ≤ the shown one; lower → 씀),
// one found nowhere goes with an event (asked again at the next report); a chest 안씀 mark follows within its chest, else goes.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum Judge { Asked, Unused, Share, Use, UseShared, UseTaken, UseNoAnswer }

public sealed class JudgedEntry
{
    public Judge Value = Judge.Asked;
    public int Dur;                // the durability when shown (a fact; never part of the key)
    public string Kind = "";
    public int Best = -1;          // the kind's best value when judged (Q2 (a): asked again once when it rises)
    public int Asks;               // Asked: how many times shown with no answer
    public long AskedUnix, Unix, SeenUnix;
    public string By = "";
}

public sealed class GearJudged
{
    public const string FileName = "unused-gear.json";
    public const long AgainSeconds = 1800, ForgetSeconds = 30L * 24 * 3600;
    public static readonly string[] Words = { "물음", "안씀", "나눔", "씀", "씀(나눔)", "씀(꺼내 씀)", "씀(답 없음)" };
    public static string Word(Judge j) => Words[(int)j];

    readonly SortedDictionary<string, JudgedEntry> _m = new SortedDictionary<string, JudgedEntry>(StringComparer.Ordinal);
    public int Count => _m.Count;
    public JudgedEntry Get(string key) => key != null && _m.TryGetValue(key, out var e) ? e : null;
    public IEnumerable<KeyValuePair<string, JudgedEntry>> All => _m;

    public static string BagKey(string member, int slot, string item, int variation) => $"bag:{member}|{slot}|{item}|{variation}";
    public static string ChestKey(string chest, int slot, string item, int variation) => $"chest:{chest}|{slot}|{item}|{variation}";
    public static bool IsBagOf(string key, string member) => key.StartsWith("bag:" + member + "|", StringComparison.Ordinal);
    static string[] Parts(string key) { int c = key.IndexOf(':'); return c < 0 ? new string[0] : key.Substring(c + 1).Split('|'); }
    // the chest key of a chest record ("" for a bag record)
    public static string ChestOf(string key) { if (!key.StartsWith("chest:", StringComparison.Ordinal)) return ""; var p = Parts(key); return p.Length >= 4 ? string.Join("|", p, 0, p.Length - 3) : ""; }

    // ---- is this piece asked about now (Q2 (a))? kindBest: the kind's best value now (AIUnusedGear.KindBest)
    public bool Due(GearPiece p, int kindBest, long unix)
    {
        if (p == null) return false;
        var e = Get(p.Key);
        if (e == null || p.Amount > e.Dur && p.Max > 0) return true;                        // a new piece (or one whose durability rose: another piece)
        switch (e.Value)
        {
            case Judge.Asked: return e.Asks < 2 && unix - e.AskedUnix >= AgainSeconds;       // no answer: once more after 30 minutes
            case Judge.Use: case Judge.UseShared: case Judge.UseNoAnswer: return kindBest > e.Best && kindBest >= 0;   // the best rose: once
            default: return false;                                                           // 씀(꺼내 씀) never; 안씀 / 나눔 wait for the move
        }
    }

    // ---- a report carrying the piece got an answer: the piece's value (taken) …
    public void Answer(GearPiece p, Judge v, int kindBest, string by, long unix)
    {
        if (p == null) return;
        var e = Get(p.Key) ?? new JudgedEntry();
        e.Value = v; e.Dur = p.Amount; e.Kind = p.Kind; e.Best = kindBest; e.By = by ?? ""; e.Unix = unix; e.SeenUnix = unix; e.Asks = 0;
        _m[p.Key] = e;
    }
    // … or none for it: the first time 물음 (asked once more after 30 minutes), then 씀(답 없음); a 씀 piece asked again for a risen best keeps
    // its value and takes the new best (asked once only)
    public void NoAnswer(GearPiece p, int kindBest, long unix)
    {
        if (p == null) return;
        var e = Get(p.Key);
        bool fresh = e == null || p.Max > 0 && p.Amount > e.Dur;
        if (!fresh && (e.Value == Judge.Use || e.Value == Judge.UseShared || e.Value == Judge.UseNoAnswer)) { e.Best = kindBest; e.SeenUnix = unix; return; }
        if (fresh || e.Value != Judge.Asked) e = new JudgedEntry { Value = Judge.Asked, Dur = p.Amount, Kind = p.Kind, Best = kindBest };
        e.Asks++; e.AskedUnix = unix; e.SeenUnix = unix; e.Dur = Math.Max(e.Dur, p.Amount);
        if (e.Asks >= 2) { e.Value = Judge.UseNoAnswer; e.Best = kindBest; e.Unix = unix; e.By = "답 없음"; }
        _m[p.Key] = e;
    }
    // 2-7 · 4-4 (X7a): a 나눔 bag piece went into a gear chest — its bag record goes, the chest's first piece of the same item, variation and
    // durability is 씀(나눔) (not asked again until the best rises)
    public void SharedInto(string bagKey, GearPiece chestPiece, int kindBest, long unix)
    {
        if (bagKey != null) _m.Remove(bagKey);
        if (chestPiece != null) Answer(chestPiece, Judge.UseShared, kindBest, "나눔", unix);
    }
    // 3-4 (X7b): a piece taken out of [안 씀] on purpose — 씀(꺼내 씀), never asked again
    public void TakenOut(GearPiece p, int kindBest, long unix) => Answer(p, Judge.UseTaken, kindBest, "꺼내 씀", unix);
    // a 안씀 chest piece taken out for [안 씀]: its chest record goes, and the bag slot it came into (bagKey; null: not known) is 안씀 with the
    // durability read there. false: no such chest record
    public bool MoveToBag(string chestKey, string bagKey, int dur, long unix)
    {
        var e = Get(chestKey); if (e == null) return false;
        _m.Remove(chestKey);
        if (bagKey != null) _m[bagKey] = new JudgedEntry { Value = Judge.Unused, By = AIUnusedMove.MovingBy, Dur = dur, Kind = e.Kind, Best = e.Best, Unix = unix, SeenUnix = unix };
        return true;
    }
    public void Forget(string key) { if (key != null) _m.Remove(key); }

    // ---- every look at a member's bag (bagOf) and, for the asking member, the base chests (chestsRead): the records follow and are checked.
    // pieces: what was read; unusedChests: the [안 씀] chests (their pieces' records go). Returns the events ("gear: …")
    // 고침 2 (code-review-3 하-1): unread — the members and chest keys the reader could not read this time (GearFacts.Unread, UnreadChests):
    // their records are left as they are (looked at again next time), never taken as 'gone'
    public List<string> Look(IList<GearPiece> pieces, string bagOf, bool chestsRead, ICollection<string> unusedChests, long unix, ICollection<string> unread = null)
    {
        var notes = LookNotes(pieces, bagOf, chestsRead, unusedChests, unix, unread);
        var ev = new List<string>(notes.Count);
        for (int i = 0; i < notes.Count; i++) ev.Add(FormatCleared(notes[i]));
        return ev;
    }

    public List<GearMarkClearedNote> LookNotes(IList<GearPiece> pieces, string bagOf, bool chestsRead, ICollection<string> unusedChests, long unix, ICollection<string> unread = null)
    {
        var ev = new List<GearMarkClearedNote>();
        pieces = pieces ?? new List<GearPiece>();
        var at = new Dictionary<string, GearPiece>(StringComparer.Ordinal);
        foreach (var p in pieces) if (p != null && p.At != GearAt.Worn) at[p.Key] = p;
        var keys = new List<string>(_m.Keys);
        var taken = new HashSet<string>(StringComparer.Ordinal); foreach (var k in keys) taken.Add(k);
        bool bagRead = bagOf != null && (unread == null || !unread.Contains(bagOf));
        GearPiece Follow(string k, JudgedEntry e, bool bag, bool mark, string notSlotKey)
        {
            var kp = Parts(k); if (kp.Length < 4) return null;
            string item = kp[kp.Length - 2]; int.TryParse(kp[kp.Length - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int variation);
            GearPiece to = null;
            if (bag)
            {
                foreach (var c in pieces)
                    if (c != null && c.At == GearAt.Bag && c.Owner == bagOf && c.Item == item && c.Variation == variation && (c.Max <= 0 || c.Amount <= e.Dur) && !taken.Contains(c.Key) && c.Key != notSlotKey && !(mark && c.Guard)
                        && (to == null || Math.Abs(e.Dur - c.Amount) < Math.Abs(e.Dur - to.Amount))) to = c;
            }
            else
            {
                string box = ChestOf(k);
                foreach (var c in pieces)
                    if (c != null && c.At == GearAt.Chest && c.Chest == box && c.Item == item && c.Variation == variation && (c.Max <= 0 || c.Amount == e.Dur) && !taken.Contains(c.Key) && c.Key != notSlotKey) { to = c; break; }
            }
            return to;
        }
        foreach (var k0 in keys)
        {
            string k = k0;
            bool bag = bagRead && IsBagOf(k, bagOf), chest = chestsRead && k.StartsWith("chest:", StringComparison.Ordinal) && (unread == null || !unread.Contains(ChestOf(k)));
            if (!bag && !chest) continue;
            var e = _m[k];
            if (chest && unusedChests != null && unusedChests.Contains(ChestOf(k))) { _m.Remove(k); continue; }
            bool mark = e.Value == Judge.Unused || e.Value == Judge.Share;
            bool use = e.Value == Judge.Use || e.Value == Judge.UseShared || e.Value == Judge.UseTaken || e.Value == Judge.UseNoAnswer;
            bool follows = bag && (use || mark) || chest && e.Value == Judge.Unused;
            if (!at.TryGetValue(k, out var p))
            {
                if (!follows) continue;
                var to = Follow(k, e, bag, mark, null);
                if (to == null)
                {
                    if (mark)
                    {
                        var kp = Parts(k);
                        TryKeySlot(k, out bool atBag, out int slot);
                        ev.Add(new GearMarkClearedNote(GearClearReason.Gone, kp.Length >= 4 ? kp[kp.Length - 2] : "", atBag, slot));
                        _m.Remove(k); taken.Remove(k);
                    }
                    continue;
                }
                _m.Remove(k); taken.Remove(k); _m[to.Key] = e; taken.Add(to.Key); e.SeenUnix = unix;
                if (!mark) continue;
                p = to; k = to.Key;
            }
            e.SeenUnix = unix;
            if (p.Max > 0 && p.Amount > e.Dur)
            {
                var to = mark && follows ? Follow(k, e, bag, true, k) : null;
                if (to == null)
                {
                    if (mark)
                    {
                        TryKeySlot(k, out bool atBag, out int slot);
                        ev.Add(new GearMarkClearedNote(GearClearReason.OtherPiece, p.Item, atBag, slot));
                    }
                    _m.Remove(k); continue;
                }
                _m.Remove(k); taken.Remove(k); _m[to.Key] = e; taken.Add(to.Key);
                p = to; k = to.Key;
            }
            if (p.Max > 0 && p.Amount < e.Dur && mark && bag)
            {
                TryKeySlot(k, out bool atBag, out int slot);
                ev.Add(new GearMarkClearedNote(GearClearReason.UsedSinceMark, p.Item, atBag, slot));
                e.Value = Judge.Use; e.By = "표시 뒤 씀"; e.Unix = unix;
            }
        }
        // 30 days unseen
        foreach (var k in new List<string>(_m.Keys)) if (unix - _m[k].SeenUnix > ForgetSeconds) _m.Remove(k);
        return ev;
    }

    static void TryKeySlot(string key, out bool atBag, out int slot)
    {
        var p = Parts(key);
        if (p.Length < 4) { atBag = false; slot = -1; return; }
        atBag = key.StartsWith("bag:", StringComparison.Ordinal);
        string raw = atBag ? p[1] : p[p.Length - 3];
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot)) slot = -1;
    }

    public static string FormatCleared(GearMarkClearedNote n)
    {
        if (n == null) return "";
        string where = n.Slot < 0 ? "" : (n.AtBag ? $"가방 칸 {n.Slot}" : $"상자 칸 {n.Slot}");
        switch (n.Reason)
        {
            case GearClearReason.Gone:
                return $"gear: {n.Item} {where} 표시 지움 — 그 칸에도 다른 칸에도 없음(다음 보고에서 다시 물음)";
            case GearClearReason.OtherPiece:
                return $"gear: {n.Item} {where} 표시 지움 — 다른 조각";
            case GearClearReason.UsedSinceMark:
                return $"gear: {n.Item} {where} 표시 뒤 씀 — 옮기지 않음";
            case GearClearReason.Guarded:
                return $"gear: {n.Item} {where} 표시 지움 — 손·고른 손·하나뿐인 도구라 옮기지 않음";
            default:
                return "";
        }
    }

    // ---- the file: {"v":1,"pieces":{"<key>":{"v":"씀","dur":12,"kind":"MiningPick","best":40,"asks":0,"asked":0,"unix":0,"seen":0,"by":""}}}
    public string Write()
    {
        var sb = new StringBuilder("{\"v\":1,\"pieces\":{"); bool first = true;
        foreach (var kv in _m)
        {
            var e = kv.Value; if (!first) sb.Append(','); first = false;
            sb.Append(ExpJson.S(kv.Key)).Append(":{\"v\":").Append(ExpJson.S(Word(e.Value))).Append(",\"dur\":").Append(e.Dur.ToString(CultureInfo.InvariantCulture))
              .Append(",\"kind\":").Append(ExpJson.S(e.Kind)).Append(",\"best\":").Append(e.Best.ToString(CultureInfo.InvariantCulture)).Append(",\"asks\":").Append(e.Asks.ToString(CultureInfo.InvariantCulture))
              .Append(",\"asked\":").Append(e.AskedUnix.ToString(CultureInfo.InvariantCulture)).Append(",\"unix\":").Append(e.Unix.ToString(CultureInfo.InvariantCulture))
              .Append(",\"seen\":").Append(e.SeenUnix.ToString(CultureInfo.InvariantCulture)).Append(",\"by\":").Append(ExpJson.S(e.By)).Append('}');
        }
        return sb.Append("}}").ToString();
    }
    // null: not this file's form (the caller keeps the file and never saves over it)
    public static GearJudged Parse(string text)
    {
        var g = new GearJudged();
        if (string.IsNullOrWhiteSpace(text)) return g;
        var d = ExpJson.Parse(text) as Dictionary<string, object>;
        if (d == null || ExpJson.GetI(d, "v") != 1) return null;
        var pieces = ExpJson.GetO(d, "pieces"); if (pieces == null) return null;
        foreach (var kv in pieces)
        {
            if (!(kv.Value is Dictionary<string, object> o)) return null;
            int v = Array.IndexOf(Words, ExpJson.GetS(o, "v")); if (v < 0) return null;
            g._m[kv.Key] = new JudgedEntry { Value = (Judge)v, Dur = ExpJson.GetI(o, "dur"), Kind = ExpJson.GetS(o, "kind"), Best = o.ContainsKey("best") ? ExpJson.GetI(o, "best") : -1, Asks = ExpJson.GetI(o, "asks"),
                AskedUnix = ExpJson.GetL(o, "asked"), Unix = ExpJson.GetL(o, "unix"), SeenUnix = ExpJson.GetL(o, "seen"), By = ExpJson.GetS(o, "by") };
        }
        return g;
    }
}

// 고침 2 (code-review-2 중-3): the world's judged ledger as the game side keeps it — the ledger, its world, a file of another form (kept in memory
// only, never saved over), a change not saved yet, the next read after a failure, and the asking member's lease. Reset: another world (or
// the same one read again after a failure) starts every per-world value again — a memory-only or dirty mark of one world never reaches another
public enum GearClearReason { Gone = 0, OtherPiece = 1, UsedSinceMark = 2, Guarded = 3 }

// Immutable structured fact for a cleared gear mark event.
public sealed class GearMarkClearedNote : IEventPayload
{
    public GearClearReason Reason { get; }
    public string Item { get; }
    public bool AtBag { get; }
    public int Slot { get; }

    public GearMarkClearedNote(GearClearReason reason, string item, bool atBag, int slot)
    {
        Reason = reason;
        Item = item ?? "";
        AtBag = atBag;
        Slot = slot;
    }
}

public sealed class GearJudgedSlot
{
    public GearJudged J; public string World; public bool MemoryOnly, Dirty; public long RetryMs;
    public readonly UnusedAskLease Lease = new UnusedAskLease();
    public void Reset(string world) { World = world; J = null; MemoryOnly = false; Dirty = false; }
}
