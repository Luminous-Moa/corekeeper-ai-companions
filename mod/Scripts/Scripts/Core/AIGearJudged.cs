// GearJudged — 안 쓰는 물건 정리 X4 (design.md 개정 3.4, 4-4 · 2-7 · 3-4 · 5-3; 묶음 ②): the world's ledger of what the LLM judged of each gear
// piece, so a piece is not asked again and again. Unity-free (core-tests UNUSED-X4). One file per world, AIPlayers/<world>/unused-gear.json
// (a file of another form is left unread and never saved over — the game side, X6). Shared by every member (a chest piece is judged by the
// asking member, a bag piece by its own member).
//
// A piece's key is where it is, never its durability (a tool's amount is its durability — one use would make it a 'new piece'):
//   bag:<member>|<slot>|<item>|<variation>     chest:<chest key>|<slot>|<item>|<variation>
// Each record has a ledger number (N, given once and never used again) and the durability last seen (Dur, a fact). Unix: when the piece was first
// seen or last judged.
// Values: 안씀 (to [안 씀]) · 나눔 (to the gear chests, a bag piece) · 씀 · 씀(나눔) (put into a chest by a 나눔) · 씀(꺼내 씀) (taken out of
// [안 씀] on purpose) · 씀(답 없음) · and 물음 (seen, not judged: Asks counts the reports that showed it with no answer).
// When a piece is asked: not shown yet → now; shown with no answer → once more after 30 minutes, then 씀(답 없음); the kind's best value rose →
// the 씀 · 씀(나눔) · 씀(답 없음) pieces once (씀(꺼내 씀) never).
// How a record follows its piece: a confirmed store / take moves it (Move), a confirmed salvage / drop / give ends it (Forget), a confirmed repair
// raises its durability (RaiseDur). For every other move LookNotes matches the records of one place (a member's bag and worn slots, or one chest)
// with the pieces seen there: a record with no piece goes, a piece with no record is a new 물음 (in an [안 씀] chest: 안씀, it is there already).
// The confirmed ones name the piece by its slot, so the game side matches right before it sends such a request (AIPlanner.UnusedMatch). A 안씀 /
// 나눔 piece worn or used since is 씀.
// A record not seen for 30 days goes.
// Src says who judged it: "" the surface's answer (or the code), Deep the deep thought's (Why: its words). While the member's deep thought is on, a piece
// it judged is not asked of the surface; a 안씀 / 나눔 piece worn or used since is nobody's judgment again. Per member the file keeps what its deep
// thought was shown last (DeepSeen), and for the base when a deep thought last said how many of its chests' gear stay, and whose (StockUnix, StockBy).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public enum Judge { Asked, Unused, Share, Use, UseShared, UseTaken, UseNoAnswer }

public sealed class JudgedEntry
{
    public Judge Value = Judge.Asked;
    public int N;                  // the ledger number (0: a file with no numbers, given at the next match)
    public int Dur;                // the durability last seen (a fact; never part of the key)
    public string Kind = "";
    public int Best = -1;          // the kind's best value when judged (Q2 (a): asked again once when it rises)
    public int Asks;               // Asked: how many times shown with no answer
    public long AskedUnix, Unix, SeenUnix;
    public string By = "";
    public string Src = "", Why = "";   // who judged it ("" the surface, GearJudged.Deep) and the deep thought's words for it
}

// what a member's deep thought was shown and answered: At: the last batch of its judgments applied (ms) · Seen: when the list it saw was made (s) ·
// Next: the ledger's next number then (a record numbered from there on was never shown to it)
public sealed class DeepSeen { public long At, Seen; public int Next; }

public sealed class GearJudged
{
    public const string FileName = "unused-gear.json";
    public const long AgainSeconds = 1800, ForgetSeconds = 30L * 24 * 3600;
    public static readonly string[] Words = { "물음", "안씀", "나눔", "씀", "씀(나눔)", "씀(꺼내 씀)", "씀(답 없음)" };
    public static string Word(Judge j) => Words[(int)j];
    public const string Deep = "심층";   // JudgedEntry.Src of a deep judgment
    public static bool IsDeep(JudgedEntry e) => e != null && e.Src == Deep;
    // a piece the deep thought keeps (any judgment of its but 안씀)
    public static bool DeepKept(JudgedEntry e) => IsDeep(e) && e.Value != Judge.Unused;
    // a piece a batch salvage may take out of its chest: in [안 씀] any but one the deep thought keeps, in another chest only one recorded 안씀
    public static bool SalvageOk(JudgedEntry e, bool inUnused) => inUnused ? !DeepKept(e) : e != null && e.Value == Judge.Unused;

    readonly SortedDictionary<string, JudgedEntry> _m = new SortedDictionary<string, JudgedEntry>(StringComparer.Ordinal);
    readonly SortedDictionary<string, DeepSeen> _deep = new SortedDictionary<string, DeepSeen>(StringComparer.Ordinal);   // by member
    public int Next { get; private set; } = 1;   // the next ledger number
    public long StockUnix { get; private set; }  // the last judgment of the base's chest gear as a whole ("" StockBy: none yet)
    public string StockBy { get; private set; } = "";
    public bool StockDone { get; private set; }   // every item of it was judged once
    bool _changed;
    public int Count => _m.Count;
    public JudgedEntry Get(string key) => key != null && _m.TryGetValue(key, out var e) ? e : null;
    public IEnumerable<KeyValuePair<string, JudgedEntry>> All => _m;

    public static string BagKey(string member, int slot, string item, int variation) => $"bag:{member}|{slot}|{item}|{variation}";
    public static string ChestKey(string chest, int slot, string item, int variation) => $"chest:{chest}|{slot}|{item}|{variation}";
    // a record was made, moved, removed, numbered, given another value or repaired since the last call (a durability gone down or a seen time alone is
    // not one: it is written with the next save)
    public bool TakeChanged() { bool c = _changed; _changed = false; return c; }
    void Number(JudgedEntry e) { if (e.N == 0) { e.N = Next++; _changed = true; } }

    public static bool IsBagOf(string key, string member) => key.StartsWith("bag:" + member + "|", StringComparison.Ordinal);
    static string[] Parts(string key) { int c = key.IndexOf(':'); return c < 0 ? new string[0] : key.Substring(c + 1).Split('|'); }
    // the chest key of a chest record ("" for a bag record)
    public static string ChestOf(string key) { if (!key.StartsWith("chest:", StringComparison.Ordinal)) return ""; var p = Parts(key); return p.Length >= 4 ? string.Join("|", p, 0, p.Length - 3) : ""; }

    // ---- the deep thought's side
    public DeepSeen DeepOf(string member) => member != null && _deep.TryGetValue(member, out var d) ? d : null;   // null: it was shown nothing yet
    DeepSeen DeepFor(string member) { if (!_deep.TryGetValue(member, out var d)) _deep[member] = d = new DeepSeen(); return d; }
    public void SetSeen(string member, long unix, int next) { var d = DeepFor(member); if (d.Seen == unix && d.Next == next) return; d.Seen = unix; d.Next = next; _changed = true; }
    public void SetStock(string member, long unix) { StockBy = member ?? ""; StockUnix = unix; _changed = true; }
    public void SetStockDone() { if (StockDone) return; StockDone = true; _changed = true; }
    public void SetApplied(string member, long at) { var d = DeepFor(member); if (d.At == at) return; d.At = at; _changed = true; }
    // the record of that ledger number and its key (null: none)
    public JudgedEntry ByNumber(int n, out string key)
    {
        key = null; if (n <= 0) return null;
        foreach (var kv in _m) if (kv.Value.N == n) { key = kv.Key; return kv.Value; }
        return null;
    }
    // the deep thought judged the piece numbered n, whose item it named; false: no such number, or it is another item. Unix always moves on: a later
    // judgment of the same piece is told from the one before by it. kindBest: the kind's best value now (Due)
    public bool DeepPiece(int n, string item, Judge v, string why, string by, long unix, int kindBest = -1)
    {
        var e = ByNumber(n, out string key); if (e == null) return false;
        KeyOf(key, out string at, out _, out _); if (at != item) return false;
        e.Value = v; e.Src = Deep; e.Why = why ?? ""; e.By = by ?? ""; e.Unix = Math.Max(unix, e.Unix + 1); e.Asks = 0; e.Best = kindBest;
        _changed = true; return true;
    }

    // ---- is this piece asked about now (Q2 (a))? kindBest: the kind's best value now (AIUnusedGear.KindBest). deepOn: the asked member's deep thought is on
    public bool Due(GearPiece p, int kindBest, long unix, bool deepOn = false)
    {
        if (p == null) return false;
        var e = Get(p.Key);
        if (e == null || p.Amount > e.Dur && p.Max > 0) return true;                        // a new piece (or one whose durability rose: another piece)
        if (deepOn && IsDeep(e)) return false;
        switch (e.Value)
        {
            case Judge.Asked: return e.Asks == 0 || e.Asks < 2 && unix - e.AskedUnix >= AgainSeconds;   // not shown yet: now; no answer: once more after 30 minutes
            case Judge.Use: case Judge.UseShared: case Judge.UseNoAnswer: return kindBest > e.Best && kindBest >= 0;   // the best rose: once
            default: return false;                                                           // 씀(꺼내 씀) never; 안씀 / 나눔 wait for the move
        }
    }

    // ---- a report carrying the piece got an answer: the piece's value (taken) …
    public void Answer(GearPiece p, Judge v, int kindBest, string by, long unix)
    {
        if (p == null) return;
        var e = Get(p.Key) ?? new JudgedEntry();
        e.Value = v; e.Dur = p.Amount; e.Kind = p.Kind; e.Best = kindBest; e.By = by ?? ""; e.Unix = unix; e.SeenUnix = unix; e.Asks = 0; e.Src = ""; e.Why = "";
        Number(e); _m[p.Key] = e; _changed = true;
    }
    // … or none for it: the first time 물음 (asked once more after 30 minutes), then 씀(답 없음); a 씀 piece asked again for a risen best keeps
    // its value and takes the new best (asked once only); a piece the deep thought judged keeps its judgment
    public void NoAnswer(GearPiece p, int kindBest, long unix)
    {
        if (p == null) return;
        var e = Get(p.Key);
        bool fresh = e == null || p.Max > 0 && p.Amount > e.Dur;
        if (!fresh && (e.Value == Judge.Use || e.Value == Judge.UseShared || e.Value == Judge.UseNoAnswer)) { e.Best = kindBest; e.SeenUnix = unix; return; }
        if (IsDeep(e)) { e.SeenUnix = unix; return; }
        if (fresh || e.Value != Judge.Asked) e = new JudgedEntry { N = e?.N ?? 0, Value = Judge.Asked, Dur = p.Amount, Kind = p.Kind, Best = kindBest, Unix = unix };
        e.Asks++; e.AskedUnix = unix; e.SeenUnix = unix; e.Dur = Math.Max(e.Dur, p.Amount);
        if (e.Asks >= 2) { e.Value = Judge.UseNoAnswer; e.Best = kindBest; e.Unix = unix; e.By = "답 없음"; }
        Number(e); _m[p.Key] = e; _changed = true;
    }
    // the piece at fromKey went to toKey (null: out of the ledger's sight): its record goes along as it is; a record left at toKey is another
    // piece's and goes. Returns the record of fromKey (null: none)
    public JudgedEntry Move(string fromKey, string toKey)
    {
        var e = Get(fromKey);
        Forget(fromKey);
        if (toKey == null) return e;
        Forget(toKey);
        if (e != null) { _m[toKey] = e; _changed = true; }
        return e;
    }
    // 3-4 (X7b): a piece taken out of [안 씀] on purpose — 씀(꺼내 씀), never asked again
    public void TakenOut(GearPiece p, int kindBest, long unix) => Answer(p, Judge.UseTaken, kindBest, "꺼내 씀", unix);
    // a 안씀 chest piece taken out for [안 씀]: its record goes to the bag slot it came into (bagKey; null: not known, the record only goes) with the
    // durability read there. One no more 안씀 (judged anew on the way) is a plain bag piece. false: no such chest record
    public bool MoveToBag(string chestKey, string bagKey, int dur)
    {
        if (Get(chestKey) == null) return false;
        var e = Move(chestKey, bagKey);
        if (e.Value == Judge.Unused) e.By = AIUnusedMove.MovingBy;
        e.Dur = dur;
        return true;
    }
    public void Forget(string key) { if (key != null && _m.Remove(key)) _changed = true; }
    // the 안씀 marks of the pieces in that chest go (it is [안 씀] no more: what lies in it stays there)
    public void ForgetMarks(string chest) { foreach (var k in new List<string>(_m.Keys)) if (_m[k].Value == Judge.Unused && ChestOf(k) == chest) Forget(k); }
    // the piece at key was repaired or reinforced to dur: the same piece, its judgment kept
    public void RaiseDur(string key, int dur) { var e = Get(key); if (e != null && dur > e.Dur) { e.Dur = dur; _changed = true; } }
    // the key e lies at now (null: it is no more in the ledger)
    public string KeyFor(JudgedEntry e) { if (e != null) foreach (var kv in _m) if (ReferenceEquals(kv.Value, e)) return kv.Key; return null; }

    // ---- every look at a member's bag (bagOf) and, for the asking member, the chests read (chestsRead: their keys, null for none): the records follow and
    // are checked. pieces: what was read, the [안 씀] chests' too (GearFacts.LedgerPieces). unread: the members the reader could not read this time. The
    // records of a member or a chest not read (far away, not loaded) are left as they are, never taken as 'gone'. unusedChests: the keys of the [안 씀] ones
    // (a piece gone from there is no event). Returns the events ("gear: …")
    public List<string> Look(IList<GearPiece> pieces, string bagOf, ICollection<string> chestsRead, long unix, ICollection<string> unread = null, ICollection<string> unusedChests = null)
    {
        var notes = LookNotes(pieces, bagOf, chestsRead, unix, unread, unusedChests);
        var ev = new List<string>(notes.Count);
        for (int i = 0; i < notes.Count; i++) ev.Add(FormatCleared(notes[i]));
        return ev;
    }

    public List<GearMarkClearedNote> LookNotes(IList<GearPiece> pieces, string bagOf, ICollection<string> chestsRead, long unix, ICollection<string> unread = null, ICollection<string> unusedChests = null)
    {
        var ev = new List<GearMarkClearedNote>();
        bool bagRead = bagOf != null && (unread == null || !unread.Contains(bagOf));
        var bag = new Place(); var chests = new SortedDictionary<string, Place>(StringComparer.Ordinal);
        if (chestsRead != null) foreach (var c in chestsRead) chests[c] = new Place { Unused = unusedChests != null && unusedChests.Contains(c) };
        foreach (var k in _m.Keys)
        {
            if (bagRead && IsBagOf(k, bagOf)) bag.Keys.Add(k);
            else if (chests.TryGetValue(ChestOf(k), out var c)) c.Keys.Add(k);
        }
        if (pieces != null)
            foreach (var p in pieces)
            {
                if (p == null) continue;
                if (p.At == GearAt.Chest) { if (chests.TryGetValue(p.Chest, out var c)) c.Pieces.Add(p); }
                else if (bagRead && p.Owner == bagOf) bag.Pieces.Add(p);
            }
        if (bagRead) Match(bag, true, unix, ev);
        foreach (var kv in chests) Match(kv.Value, false, unix, ev);
        // 30 days unseen
        foreach (var k in new List<string>(_m.Keys)) if (unix - _m[k].SeenUnix > ForgetSeconds) Forget(k);
        return ev;
    }

    // one place looked at: a member's bag and worn slots, or one chest — its records' keys and its pieces
    sealed class Place { public bool Unused; public readonly List<string> Keys = new List<string>(); public readonly List<GearPiece> Pieces = new List<GearPiece>(); }
    static bool Marked(JudgedEntry e) => e.Value == Judge.Unused || e.Value == Judge.Share;

    void Match(Place place, bool bag, long unix, List<GearMarkClearedNote> ev)
    {
        var at = new Dictionary<string, GearPiece>(StringComparer.Ordinal); foreach (var p in place.Pieces) at[p.Key] = p;
        var found = new Dictionary<string, GearPiece>(StringComparer.Ordinal); var used = new HashSet<GearPiece>();   // the record's key → its piece
        bool Same(JudgedEntry e, GearPiece p) => p.Max <= 0 || p.Amount == e.Dur;
        bool Less(JudgedEntry e, GearPiece p) => p.Max > 0 && p.Amount < e.Dur;
        void Found(string k, GearPiece p) { found[k] = p; used.Add(p); }
        void InPlace(Func<string, JudgedEntry, GearPiece, bool> fits)
        {
            foreach (var k in place.Keys) if (!found.ContainsKey(k) && at.TryGetValue(k, out var p) && !used.Contains(p) && fits(k, _m[k], p)) Found(k, p);
        }
        // another slot: the bag before the worn slots, then the nearest slot, then the lower one; a mark never goes onto a guarded piece
        void Elsewhere(Func<JudgedEntry, GearPiece, bool> fits)
        {
            foreach (var k in place.Keys)
            {
                if (found.ContainsKey(k)) continue;
                var e = _m[k]; KeyOf(k, out string item, out int variation, out int slot);
                GearPiece to = null;
                foreach (var p in place.Pieces)
                    if (p.Item == item && p.Variation == variation && p.Key != k && !used.Contains(p) && !(p.Guard && Marked(e)) && fits(e, p) && (to == null || Nearer(p, to, slot))) to = p;
                if (to != null) Found(k, to);
            }
        }
        // the piece at k is no other record's still to be found (that one would fit it exactly: the two changed places)
        bool Alone(string k, GearPiece p)
        {
            foreach (var o in place.Keys)
            {
                if (o == k || found.ContainsKey(o)) continue;
                KeyOf(o, out string item, out int variation, out _);
                if (item == p.Item && variation == p.Variation && Same(_m[o], p)) return false;
            }
            return true;
        }
        InPlace((k, e, p) => Same(e, p));
        if (bag) InPlace((k, e, p) => Less(e, p) && Alone(k, p));   // used in its slot since, before a new one of the item elsewhere can take its record
        Elsewhere(Same);
        if (bag) { InPlace((k, e, p) => Less(e, p)); Elsewhere(Less); }   // a chest piece's durability never falls

        var kept = new List<KeyValuePair<string, JudgedEntry>>();
        foreach (var k in place.Keys)
        {
            var e = _m[k]; KeyOf(k, out string item, out _, out int slot);
            if (!found.TryGetValue(k, out var p))
            {
                if (Marked(e) && !place.Unused) ev.Add(new GearMarkClearedNote(at.TryGetValue(k, out var other) && other.Max > 0 && other.Amount > e.Dur ? GearClearReason.OtherPiece : GearClearReason.Gone, item, bag, slot));
                continue;
            }
            if (Marked(e) && (p.At == GearAt.Worn || Less(e, p)))
            {
                ev.Add(new GearMarkClearedNote(GearClearReason.UsedSinceMark, item, bag, p.At == GearAt.Worn ? slot : p.Slot));
                e.Value = Judge.Use; e.By = "표시 뒤 씀"; e.Src = ""; e.Why = ""; e.Unix = unix; _changed = true;
            }
            e.Dur = p.Amount; e.SeenUnix = unix; Number(e);
            if (p.Key != k) _changed = true;
            kept.Add(new KeyValuePair<string, JudgedEntry>(p.Key, e));
        }
        if (kept.Count < place.Keys.Count) _changed = true;
        // all at once: two that changed places never overwrite each other
        foreach (var k in place.Keys) _m.Remove(k);
        foreach (var kv in kept) _m[kv.Key] = kv.Value;
        foreach (var p in place.Pieces)
        {
            if (used.Contains(p) || p.At == GearAt.Worn) continue;
            var e = new JudgedEntry { Value = p.InUnused ? Judge.Unused : Judge.Asked, Dur = p.Amount, Kind = p.Kind, Unix = unix, SeenUnix = unix };
            Number(e); _m[p.Key] = e;
        }
    }
    static bool Nearer(GearPiece a, GearPiece b, int slot)
    {
        if ((a.At == GearAt.Worn) != (b.At == GearAt.Worn)) return b.At == GearAt.Worn;
        int da = Math.Abs(a.Slot - slot), db = Math.Abs(b.Slot - slot);
        return da != db ? da < db : a.Slot < b.Slot;
    }

    // the item, variation and slot of a key ("" / 0 / -1: not of a key's form)
    public static void KeyOf(string key, out string item, out int variation, out int slot)
    {
        item = ""; variation = 0; slot = -1;
        var p = Parts(key); if (p.Length < 4) return;
        item = p[p.Length - 2];
        int.TryParse(p[p.Length - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out variation);
        if (!int.TryParse(p[p.Length - 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out slot)) slot = -1;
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

    // ---- the file: {"v":1,"next":302,"pieces":{"<key>":{"n":301,"v":"씀","dur":12,"kind":"MiningPick","best":40,"asks":0,"asked":0,"unix":0,"seen":0,"by":"","src":"심층","why":""}},
    // "deep":{"<member>":{"at":0,"seen":0,"next":302}},"stock":{"unix":0,"by":"<member>","done":true}}; n, next, src, why, deep and stock may be missing
    public string Write()
    {
        var sb = new StringBuilder("{\"v\":1,\"next\":").Append(Next.ToString(CultureInfo.InvariantCulture)).Append(",\"pieces\":{"); bool first = true;
        foreach (var kv in _m)
        {
            var e = kv.Value; if (!first) sb.Append(','); first = false;
            sb.Append(ExpJson.S(kv.Key)).Append(":{\"n\":").Append(e.N.ToString(CultureInfo.InvariantCulture)).Append(",\"v\":").Append(ExpJson.S(Word(e.Value))).Append(",\"dur\":").Append(e.Dur.ToString(CultureInfo.InvariantCulture))
              .Append(",\"kind\":").Append(ExpJson.S(e.Kind)).Append(",\"best\":").Append(e.Best.ToString(CultureInfo.InvariantCulture)).Append(",\"asks\":").Append(e.Asks.ToString(CultureInfo.InvariantCulture))
              .Append(",\"asked\":").Append(e.AskedUnix.ToString(CultureInfo.InvariantCulture)).Append(",\"unix\":").Append(e.Unix.ToString(CultureInfo.InvariantCulture))
              .Append(",\"seen\":").Append(e.SeenUnix.ToString(CultureInfo.InvariantCulture)).Append(",\"by\":").Append(ExpJson.S(e.By))
              .Append(",\"src\":").Append(ExpJson.S(e.Src)).Append(",\"why\":").Append(ExpJson.S(e.Why)).Append('}');
        }
        sb.Append("},\"deep\":{"); first = true;
        foreach (var kv in _deep)
        {
            if (!first) sb.Append(','); first = false;
            sb.Append(ExpJson.S(kv.Key)).Append(":{\"at\":").Append(kv.Value.At.ToString(CultureInfo.InvariantCulture)).Append(",\"seen\":").Append(kv.Value.Seen.ToString(CultureInfo.InvariantCulture))
              .Append(",\"next\":").Append(kv.Value.Next.ToString(CultureInfo.InvariantCulture)).Append('}');
        }
        sb.Append('}');
        if (StockBy != "") sb.Append(",\"stock\":{\"unix\":").Append(StockUnix.ToString(CultureInfo.InvariantCulture)).Append(",\"by\":").Append(ExpJson.S(StockBy)).Append(StockDone ? ",\"done\":true}" : "}");
        return sb.Append('}').ToString();
    }
    // null: not this file's form (the caller keeps the file and never saves over it)
    public static GearJudged Parse(string text)
    {
        var g = new GearJudged();
        if (string.IsNullOrWhiteSpace(text)) return g;
        var d = ExpJson.Parse(text) as Dictionary<string, object>;
        if (d == null || ExpJson.GetI(d, "v") != 1) return null;
        var pieces = ExpJson.GetO(d, "pieces"); if (pieces == null) return null;
        g.Next = Math.Max(1, ExpJson.GetI(d, "next"));
        foreach (var kv in pieces)
        {
            if (!(kv.Value is Dictionary<string, object> o)) return null;
            int v = Array.IndexOf(Words, ExpJson.GetS(o, "v")); if (v < 0) return null;
            g._m[kv.Key] = new JudgedEntry { N = ExpJson.GetI(o, "n"), Value = (Judge)v, Dur = ExpJson.GetI(o, "dur"), Kind = ExpJson.GetS(o, "kind"), Best = o.ContainsKey("best") ? ExpJson.GetI(o, "best") : -1, Asks = ExpJson.GetI(o, "asks"),
                AskedUnix = ExpJson.GetL(o, "asked"), Unix = ExpJson.GetL(o, "unix"), SeenUnix = ExpJson.GetL(o, "seen"), By = ExpJson.GetS(o, "by"),
                Src = ExpJson.GetS(o, "src"), Why = ExpJson.GetS(o, "why") };
            g.Next = Math.Max(g.Next, ExpJson.GetI(o, "n") + 1);
        }
        var deep = ExpJson.GetO(d, "deep");
        if (deep != null)
            foreach (var kv in deep)
                if (kv.Value is Dictionary<string, object> o) g._deep[kv.Key] = new DeepSeen { At = ExpJson.GetL(o, "at"), Seen = ExpJson.GetL(o, "seen"), Next = ExpJson.GetI(o, "next") };
        var stock = ExpJson.GetO(d, "stock");
        if (stock != null) { g.StockUnix = ExpJson.GetL(stock, "unix"); g.StockBy = ExpJson.GetS(stock, "by"); g.StockDone = stock.TryGetValue("done", out var done) && done is bool yes && yes; }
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
