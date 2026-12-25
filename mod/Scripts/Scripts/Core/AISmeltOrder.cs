// AISmeltOrder — 공용 용광로 몫을 넣은 순서로 나누기 (2026-11-19 design.md v5, session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-19-공용용광로-순서). Unity-free (core-tests SORD); AISmelt / AIShare write and read it on the one main thread.
//
// - One book for every member (AIShare.Order): per station and result, the puts in the order they went in (one line per put; a put
//   right after the same member's own line joins it). A line knows what its member took (Taken), what another moved out of the
//   station for it (Moved: the owner's reservation in a chest or another's bag), what another took while it was public (Freed) and
//   what left the station outside the book (Trimmed: confirmed only on strict terms, 4-2).
// - Allocate is a read: the station's output and input pieces split over the lines in that order (one piece in one line only);
//   what is in flight to a member counts as its taking before it is confirmed; an excess of the lines over the station is cut
//   inside the read only. What no line holds (U) is at the back and public.
// - A line's state (Here / Away / Public) is never stored: the owner's signal (4-4) says which (station, result) its plan still
//   takes out and whether it takes beside the station now.
// - smeltorder.off: the book is still written (a shadow), never read for a decision (AIShare.SmeltOrderOn).
using System;
using System.Collections.Generic;
using System.Globalization;

public enum SmeltLineState { Here, Away, Public }

public sealed class SmeltOrderEntry
{
    public string Station = "", Output = "", Input = "", Member = "";
    public long PutMs; public int Seq; public int Per = 1;   // Per: material units per result (the input pieces of a look)
    public int Results;       // results' worth put in this line
    public int Taken;         // the owner took them out
    public int Moved;         // another moved them out for the owner (its reservation)
    public int MovedClosed;   // of Moved, what became public when the owner's hold closed (4-7)
    public int PickedUp;      // of Moved, what the owner took back out of a chest (its pickup)
    public int Freed;         // another took them while the line was public
    public int Trimmed;       // confirmed gone outside the book (4-2)
    public bool Gone;         // the owner left the world (public, its place kept)
    public int Left => Math.Max(0, Results - Taken - Moved - Freed - Trimmed);
    public int MovedOpen => Math.Max(0, Moved - MovedClosed - PickedUp);
    public string Key => SmeltOrderBook.KeyOf(Station, Output);
}

// 4-4: a deferred take's hold (미룸 보유) — the owner answered nothing yet about a take its plan put off (K1Defer)
public sealed class SmeltHold { public string Owner = "", Station = "", Output = ""; public long AtMs; public bool Told; }

// 4-4: what one member says of itself every tick (before its publish gate): the (station, result) its plan still takes out of the
// station (a smelt take, or an open SmeltHold — 시설 보유), the (station, result) a pickup step of its plan continues (옮김 보유), the
// results of both (Keep) and the (station, result) it takes beside now (HereAt)
public sealed class SmeltOrderSignal
{
    public string Member = "";
    public readonly HashSet<string> Holds = new HashSet<string>(StringComparer.Ordinal);
    public readonly HashSet<string> Picks = new HashSet<string>(StringComparer.Ordinal);
    public readonly HashSet<string> Keep = new HashSet<string>(StringComparer.Ordinal);
    public string Here = "";   // SmeltOrderBook.KeyOf(station, output) or "" (a take with no result named: station|*)
    public bool HereAt(string station, string output) => Here != "" && (Here == SmeltOrderBook.KeyOf(station, output) || Here == SmeltOrderBook.KeyOf(station, "*"));
    public bool Same(SmeltOrderSignal o)
        => o != null && Member == o.Member && Here == o.Here && Same(Holds, o.Holds) && Same(Picks, o.Picks) && Same(Keep, o.Keep);
    private static bool Same(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var x in a) if (!b.Contains(x)) return false;
        return true;
    }
    public void Clear() { Member = ""; Here = ""; Holds.Clear(); Picks.Clear(); Keep.Clear(); }
    public string Sig()
    {
        var l = new List<string>(Holds); l.Sort(StringComparer.Ordinal);
        var p = new List<string>(Picks); p.Sort(StringComparer.Ordinal);
        return string.Join(",", l) + "|" + string.Join(",", p) + "|" + Here;
    }
}

public sealed class SmeltAllocRow { public SmeltOrderEntry E; public int Left, Now, Coming; public SmeltLineState State; public bool Mine; }
public sealed class SmeltAlloc
{
    public int Out, In, T, U, UNow;
    public readonly List<SmeltAllocRow> Rows = new List<SmeltAllocRow>();
    public int MineLeft, MineNow, MineComing;                 // my lines my plan holds
    public int HereNow, HereComing, AwayNow, AwayComing;      // the others' held lines
    public int PublicNow, PublicComing;                       // public lines (any member's, mine with no hold too) and U
    public int CutInRead;                                     // the lines' excess over the station cut inside this read only
    public bool Any => Rows.Count > 0;
    public int OthersNow => HereNow + AwayNow;
    public int OthersComing => HereComing + AwayComing;
    public string Text(string me)
    {
        var parts = new List<string>();
        foreach (var r in Rows) parts.Add($"{r.E.Member}#{r.E.Seq} {r.Left}{(r.Mine ? "" : " " + r.State)}");
        return $"[{string.Join(", ", parts)}] now [{string.Join(", ", Rows.ConvertAll(r => $"{r.E.Member} {r.Now}"))}, 공용 {UNow}] out {Out} in {In}";
    }
}

// what a confirmed take / clear was written as (4-3): the deposit part per owner (Moved) and as public (Freed); Unknown: beyond every line
public sealed class SmeltOrderTook
{
    public int Mine, MineFreed, Unknown, Freed, UnknownDeposit;   // UnknownDeposit: the deposit part beyond every line (public: the claims order)
    public readonly List<(string Member, int N)> Moved = new List<(string, int)>();
    public int MovedAll { get { int n = 0; foreach (var m in Moved) n += m.N; return n; } }
}

public sealed class SmeltOrderBook
{
    public const long TrimHoldMs = 10000;   // 4-2: the same excess seen this long (SentWindow; longer than GraceMs) before it is confirmed
    private readonly Dictionary<string, List<SmeltOrderEntry>> _lines = new Dictionary<string, List<SmeltOrderEntry>>(StringComparer.Ordinal);
    private readonly Dictionary<string, (int excess, long since)> _over = new Dictionary<string, (int, long)>(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _emptySeen = new Dictionary<string, long>(StringComparer.Ordinal);
    public readonly List<SmeltHold> Holds = new List<SmeltHold>();
    public readonly Dictionary<string, SmeltOrderSignal> Signals = new Dictionary<string, SmeltOrderSignal>(StringComparer.Ordinal);
    private int _seq;

    public static string KeyOf(string station, string output) => (station ?? "") + "|" + (output ?? "");
    private readonly Dictionary<string, SmeltPickLinks> _pickups = new Dictionary<string, SmeltPickLinks>(StringComparer.Ordinal);
    public SmeltPickLinks Pickups(string member)
    {
        member = member ?? "";
        if (!_pickups.TryGetValue(member, out var links)) _pickups[member] = links = new SmeltPickLinks();
        return links;
    }
    public void Clear() { _pickups.Clear(); _lines.Clear(); _over.Clear(); _emptySeen.Clear(); Holds.Clear(); Signals.Clear(); _seq = 0; }
    public IEnumerable<string> Keys => _lines.Keys;
    public List<SmeltOrderEntry> Lines(string station, string output) => _lines.TryGetValue(KeyOf(station, output), out var l) ? l : new List<SmeltOrderEntry>();
    public List<SmeltOrderEntry> LinesOf(string member)
    {
        var res = new List<SmeltOrderEntry>();
        LinesOf(member, res);
        return res;
    }
    public void LinesOf(string member, List<SmeltOrderEntry> into)
    {
        foreach (var l in _lines.Values) for (int i = 0; i < l.Count; i++) if (l[i].Member == member) into.Add(l[i]);
    }
    public int LeftOf(string member, string station, string output) { int n = 0; foreach (var e in Lines(station, output)) if (e.Member == member) n += e.Left; return n; }
    public int MovedOpenOf(string member, string station, string output) { int n = 0; foreach (var e in Lines(station, output)) if (e.Member == member) n += e.MovedOpen; return n; }

    // ---- writes (always, also with smeltorder.off: the shadow)
    // a confirmed put of results' worth: a new line at the back, or onto the member's own last line when no other line came after it
    public SmeltOrderEntry NotePut(string member, string station, string output, string input, int results, long ms, int per = 1)
    {
        if (results <= 0 || string.IsNullOrEmpty(member) || string.IsNullOrEmpty(station) || string.IsNullOrEmpty(output)) return null;
        string k = KeyOf(station, output);
        if (!_lines.TryGetValue(k, out var l)) _lines[k] = l = new List<SmeltOrderEntry>();
        _emptySeen.Remove(k);
        var last = l.Count > 0 ? l[l.Count - 1] : null;
        if (last != null && last.Member == member && !last.Gone && last.Left > 0) { last.Results += results; return last; }
        var e = new SmeltOrderEntry { Station = station, Output = output, Input = input ?? "", Member = member, PutMs = ms, Seq = ++_seq, Results = results, Per = Math.Max(1, per) };
        l.Add(e);
        return e;
    }

    // ---- 4-2: Allocate — a read. outN: the result in the output now; inPieces: the pieces the input still makes; myInProcess: my piece
    // between the input and the output (SmeltComingGrace, mine only); inFlight: takes sent and not confirmed (member, n) at this station;
    // stateOf: a line's state by its owner's signal (the caller: Public for an owner not in the registry, a Gone line, no hold)
    public SmeltAlloc Allocate(string station, string output, int outN, int inPieces, string me, int myInProcess, IEnumerable<(string member, int n)> inFlight, Func<SmeltOrderEntry, SmeltLineState> stateOf)
    {
        var a = new SmeltAlloc { Out = Math.Max(0, outN), In = Math.Max(0, inPieces) };
        a.T = a.Out + a.In + Math.Max(0, myInProcess);
        var lines = Lines(station, output);
        var left = new List<int>(); foreach (var e in lines) left.Add(e.Left);
        // 1. what is on its way to a member counts as its taking (its lines from the front), not written
        if (inFlight != null)
            foreach (var (who, n0) in inFlight)
            {
                int n = n0;
                for (int i = 0; i < lines.Count && n > 0; i++) { if (lines[i].Member != who) continue; int c = Math.Min(n, left[i]); left[i] -= c; n -= c; }
            }
        // 3. more in the lines than the station holds: cut from the front inside this read only
        int sum = 0; foreach (int x in left) sum += x;
        int over = sum - a.T;
        for (int i = 0; i < left.Count && over > 0; i++) { int c = Math.Min(over, left[i]); left[i] -= c; over -= c; a.CutInRead += c; sum -= c; }
        // 4. the output by the order they went in
        int outLeft = a.Out;
        for (int i = 0; i < lines.Count; i++)
        {
            var e = lines[i];
            var r = new SmeltAllocRow { E = e, Left = left[i] };
            r.Now = Math.Min(r.Left, outLeft); outLeft -= r.Now; r.Coming = r.Left - r.Now;
            r.State = e.Gone ? SmeltLineState.Public : stateOf != null ? stateOf(e) : SmeltLineState.Public;
            r.Mine = e.Member == me && r.State != SmeltLineState.Public;
            a.Rows.Add(r);
            if (r.Mine) { a.MineLeft += r.Left; a.MineNow += r.Now; a.MineComing += r.Coming; }
            else if (r.State == SmeltLineState.Here) { a.HereNow += r.Now; a.HereComing += r.Coming; }
            else if (r.State == SmeltLineState.Away) { a.AwayNow += r.Now; a.AwayComing += r.Coming; }
            else { a.PublicNow += r.Now; a.PublicComing += r.Coming; }
        }
        // 5. what no line holds is at the back and public
        a.U = Math.Max(0, a.T - sum); a.UNow = Math.Max(0, outLeft);
        a.PublicNow += a.UNow; a.PublicComing += Math.Max(0, a.U - a.UNow);
        return a;
    }
    // every line's state by the signals: Public for a Gone line, an owner not present (TTL, left) or one whose signal holds no take of it
    public SmeltLineState StateOf(SmeltOrderEntry e, Func<string, bool> present)
    {
        if (e == null || e.Gone || present != null && !present(e.Member)) return SmeltLineState.Public;
        if (!Signals.TryGetValue(e.Member, out var s) || !s.Holds.Contains(e.Key)) return SmeltLineState.Public;
        return s.HereAt(e.Station, e.Output) ? SmeltLineState.Here : SmeltLineState.Away;
    }

    // ---- 4-3: a confirmed take / clear of received out of the output (outBefore: the output before it; mine: my share of it — the
    // step's Mine). Mine first to my own lines (Taken), the rest of mine out of public lines (Freed: mine to use); the deposit part
    // by the output's order: an Away line → Moved, a public one → Freed; never a Here line (hereToo: a clear after its 30 s wait)
    // plan (고침 1, 중1): the deposit part as split when sent (SmeltOrderPlan.Deposit) — written by it, the back of it shrinking first when fewer
    // came; null: by the output's order now (smeltorder.off: the shadow, as before)
    public SmeltOrderTook NoteTake(string me, string station, string output, int received, int mine, int outBefore, int inPieces, Func<SmeltOrderEntry, SmeltLineState> stateOf, bool hereToo = false, IList<SmeltOrderPlanned> plan = null)
    {
        var res = new SmeltOrderTook();
        received = Math.Max(0, received); mine = Math.Max(0, Math.Min(mine < 0 ? received : mine, received));
        if (received <= 0) return res;
        var lines = Lines(station, output);
        // the output as it was: each line's part of it (its Now) by the order they went in
        var a = Allocate(station, output, Math.Max(outBefore, received), inPieces, me, 0, null, stateOf);
        var now = new Dictionary<SmeltOrderEntry, int>(); foreach (var r in a.Rows) now[r.E] = r.Now;
        int k = mine;
        // 1. mine: my own lines from the front (their part in the output first, then what is still to come — the read may lag)
        foreach (var e in lines) { if (k <= 0) break; if (e.Member != me || e.Gone) continue; int c = Math.Min(k, e.Left); e.Taken += c; k -= c; res.Mine += c; if (now.ContainsKey(e)) now[e] = Math.Max(0, now[e] - c); }
        // the rest of mine out of public lines (the pool I may use)
        foreach (var r in a.Rows) { if (k <= 0) break; if (r.Mine || r.State != SmeltLineState.Public) continue; int c = Math.Min(k, Math.Min(now[r.E], r.E.Left)); r.E.Freed += c; now[r.E] -= c; k -= c; res.MineFreed += c; }
        res.Unknown += k;
        // 2. the deposit part by the output's order
        int d = received - mine;
        if (plan != null)
            foreach (var p in plan)
            {
                if (d <= 0) break;
                if (p?.E == null || p.E.Member == me && !p.E.Gone) continue;
                int c = Math.Min(d, Math.Min(p.N, p.E.Left)); if (c <= 0) continue;
                if (p.Move) { p.E.Moved += c; Add(res.Moved, p.E.Member, c); } else { p.E.Freed += c; res.Freed += c; }
                d -= c;
            }
        else
        foreach (var r in a.Rows)
        {
            if (d <= 0) break;
            if (r.E.Member == me && !r.E.Gone) continue;
            bool here = r.State == SmeltLineState.Here && !hereToo;
            if (here) continue;
            int c = Math.Min(d, Math.Min(now[r.E], r.E.Left)); if (c <= 0) continue;
            if (r.State == SmeltLineState.Public) { r.E.Freed += c; res.Freed += c; }
            else { r.E.Moved += c; Add(res.Moved, r.E.Member, c); }
            now[r.E] -= c; d -= c;
        }
        res.Unknown += d; res.UnknownDeposit = d;   // 3. beyond every line: out of U (said in the log only)
        Tidy(station, output);
        return res;
    }
    private static void Add(List<(string Member, int N)> l, string who, int n) { for (int i = 0; i < l.Count; i++) if (l[i].Member == who) { l[i] = (who, l[i].N + n); return; } l.Add((who, n)); }

    // ---- 4-2 Trimmed: the lines hold more than the station by `excess` (a look in view, no take on its way to anyone): confirmed and
    // cut from the front once the same excess has stood longer than TrimHoldMs; returns what was cut now (0: not yet / nothing)
    public int ObserveExcess(string station, string output, int outN, int inPieces, bool visible, bool anyInFlight, long ms)
    {
        string k = KeyOf(station, output);
        if (!visible) return 0;                                     // a remembered value never confirms
        if (anyInFlight) { _over.Remove(k); return 0; }
        var lines = Lines(station, output);
        int sum = 0; foreach (var e in lines) sum += e.Left;
        int excess = sum - Math.Max(0, outN) - Math.Max(0, inPieces);
        if (excess <= 0) { _over.Remove(k); return 0; }
        if (!_over.TryGetValue(k, out var o)) { _over[k] = (excess, ms); return 0; }
        int ex = Math.Min(o.excess, excess);
        if (ms - o.since <= TrimHoldMs) { _over[k] = (ex, o.since); return 0; }
        _over.Remove(k);
        int cut = 0;
        foreach (var e in lines) { if (ex <= 0) break; int c = Math.Min(ex, e.Left); e.Trimmed += c; ex -= c; cut += c; }
        Tidy(station, output);
        return cut;
    }
    // 4-2 줄 지우기: a look in view with nothing of the result (out and input both none) twice, more than GraceMs apart — lines with no
    // moved share open go; one with a moved share open keeps it (its Left trimmed). Returns how many lines went.
    public int ObserveEmpty(string station, string output, bool visible, bool none, long ms, long graceMs = SmeltComingGrace.GraceMs)
    {
        string k = KeyOf(station, output);
        if (!visible) return 0;
        if (!none) { _emptySeen.Remove(k); return 0; }
        if (!_emptySeen.TryGetValue(k, out long at)) { _emptySeen[k] = ms; return 0; }
        if (ms - at <= graceMs) return 0;
        _emptySeen.Remove(k);
        int n = 0;
        foreach (var e in Lines(station, output)) if (e.Left > 0) { e.Trimmed += e.Left; n++; }
        Tidy(station, output);
        return n;
    }
    // a line with nothing left and no moved share open goes
    public void Tidy(string station, string output)
    {
        string k = KeyOf(station, output);
        if (!_lines.TryGetValue(k, out var l)) return;
        l.RemoveAll(e => e.Left <= 0 && e.MovedOpen <= 0);
        if (l.Count == 0) { _lines.Remove(k); _over.Remove(k); }
    }

    // ---- moved shares (4-7 · 6-2)
    // the owner's hold of item closed: every moved share of it still open is public now (MovedClosed); returns how many
    public int CloseMoved(string owner, string item)
    {
        int n = 0;
        foreach (var l in _lines.Values) foreach (var e in l) if (e.Member == owner && e.Output == item && e.MovedOpen > 0) { int c = e.MovedOpen; e.MovedClosed += c; n += c; }
        foreach (var k in new List<string>(_lines.Keys)) { var p = k.Split('|'); if (p.Length == 2 && p[1] == item) Tidy(p[0], p[1]); }
        return n;
    }
    // the same for one station and result (6-2: moved, nothing of it left to find — done-short)
    public int CloseMovedAt(string owner, string station, string output)
    {
        int n = 0;
        foreach (var e in Lines(station, output)) if (e.Member == owner && e.MovedOpen > 0) { int c = e.MovedOpen; e.MovedClosed += c; n += c; }
        Tidy(station, output);
        return n;
    }
    // the owner took n of its moved share back out of a chest (its pickup step)
    public int PickedUp(string owner, string station, string output, int n)
    {
        int done = 0;
        foreach (var e in Lines(station, output)) { if (n <= 0) break; if (e.Member != owner) continue; int c = Math.Min(n, e.MovedOpen); e.PickedUp += c; n -= c; done += c; }
        Tidy(station, output);
        return done;
    }

    // ---- 8: leave / come back / save
    public void Withdraw(string member) { foreach (var l in _lines.Values) foreach (var e in l) if (e.Member == member) e.Gone = true; Signals.Remove(member); _pickups.Remove(member); }
    // the member came in again: Gone lines of it in the book win (they are newer) — only Gone is taken off; else its saved lines go in
    // by their put time. Returns "book" / "saved" / "none".
    public string Rejoin(string member, IList<SmeltOrderEntry> saved, IList<SmeltHold> holds)
    {
        bool any = false;
        foreach (var l in _lines.Values) foreach (var e in l) if (e.Member == member) { e.Gone = false; any = true; }
        if (any) return "book";
        if (saved == null || saved.Count == 0) { if (holds != null) foreach (var h in holds) OpenHold(member, h.Station, h.Output, h.AtMs); return holds != null && holds.Count > 0 ? "saved" : "none"; }   // 고침 1 (하1): the member's own holds
        foreach (var s in saved)
        {
            if (s == null || s.Left <= 0 && s.MovedOpen <= 0) continue;
            string k = KeyOf(s.Station, s.Output);
            if (!_lines.TryGetValue(k, out var l)) _lines[k] = l = new List<SmeltOrderEntry>();
            s.Member = member; s.Gone = false; s.Seq = ++_seq;
            int at = l.FindIndex(x => x.PutMs > s.PutMs); if (at < 0) l.Add(s); else l.Insert(at, s);
        }
        if (holds != null) foreach (var h in holds) OpenHold(member, h.Station, h.Output, h.AtMs);
        return "saved";
    }
    // memory.json (smeltOrderText / smeltOrderNum): a line is [station, output, input] and [putMs, results, taken, moved, movedClosed,
    // pickedUp, freed, trimmed, per]; a hold is ["#hold", station, output] and [atMs, 0 …]
    public const int StringsPer = 3, NumbersPer = 9; public const string HoldMark = "#hold";
    public void Export(string member, out string[] text, out long[] num)
    {
        var t = new List<string>(); var n = new List<long>();
        foreach (var e in LinesOf(member))
        {
            if (e.Left <= 0 && e.MovedOpen <= 0) continue;
            t.Add(e.Station); t.Add(e.Output); t.Add(e.Input);
            n.AddRange(new long[] { e.PutMs, e.Results, e.Taken, e.Moved, e.MovedClosed, e.PickedUp, e.Freed, e.Trimmed, e.Per });
        }
        foreach (var h in Holds) if (h.Owner == member) { t.Add(HoldMark); t.Add(h.Station); t.Add(h.Output); n.AddRange(new long[] { h.AtMs, 0, 0, 0, 0, 0, 0, 0, 0 }); }
        text = t.ToArray(); num = n.ToArray();
    }
    public static void FromSaved(string[] text, long[] num, out List<SmeltOrderEntry> lines, out List<SmeltHold> holds)
    {
        lines = new List<SmeltOrderEntry>(); holds = new List<SmeltHold>();
        if (text == null || num == null) return;
        int count = text.Length / StringsPer;
        for (int i = 0; i < count; i++)
        {
            int si = i * StringsPer, ni = i * NumbersPer;
            if (ni + NumbersPer > num.Length || string.IsNullOrEmpty(text[si])) break;
            if (text[si] == HoldMark) { holds.Add(new SmeltHold { Station = text[si + 1] ?? "", Output = text[si + 2] ?? "", AtMs = num[ni] }); continue; }
            lines.Add(new SmeltOrderEntry { Station = text[si], Output = text[si + 1] ?? "", Input = text[si + 2] ?? "", PutMs = num[ni], Results = (int)num[ni + 1], Taken = (int)num[ni + 2], Moved = (int)num[ni + 3], MovedClosed = (int)num[ni + 4], PickedUp = (int)num[ni + 5], Freed = (int)num[ni + 6], Trimmed = (int)num[ni + 7], Per = (int)Math.Max(1, num[ni + 8]) });
        }
    }
    // an old save (no smeltOrder fields): the lines again from the put records (what is left of them is cut by the look later)
    public static List<SmeltOrderEntry> FromLoads(IEnumerable<SmeltLoad> loads)
    {
        var res = new List<SmeltOrderEntry>();
        if (loads != null) foreach (var l in loads) if (l != null && l.Expected - l.Taken > 0) res.Add(new SmeltOrderEntry { Station = l.Key, Output = l.Output, Input = l.Input, PutMs = l.PutUnix * 1000, Results = l.Expected, Taken = l.Taken, Per = Math.Max(1, l.PerOutput) });
        res.Sort((x, y) => x.PutMs.CompareTo(y.PutMs));
        return res;
    }

    // ---- 미룸 보유 (4-4 (b), 4-7)
    public SmeltHold OpenHold(string owner, string station, string output, long ms)
    {
        var h = Holds.Find(x => x.Owner == owner && x.Station == station && x.Output == output);
        if (h == null) Holds.Add(h = new SmeltHold { Owner = owner, Station = station ?? "", Output = output ?? "", AtMs = ms });
        return h;
    }
    public List<SmeltHold> HoldsOf(string owner) => Holds.FindAll(h => h.Owner == owner);
    public void HoldsOf(string owner, List<SmeltHold> into) { for (int i = 0; i < Holds.Count; i++) if (Holds[i].Owner == owner) into.Add(Holds[i]); }
    public int CloseHolds(string owner, Func<SmeltHold, bool> which) => Holds.RemoveAll(h => h.Owner == owner && (which == null || which(h)));

    // the log line of one station and result (11장)
    public string Line(string station, string output, Func<SmeltOrderEntry, SmeltLineState> stateOf)
    {
        var parts = new List<string>();
        foreach (var e in Lines(station, output)) parts.Add($"{e.Member}#{e.Seq} {e.Results}→{e.Left}{(e.MovedOpen > 0 ? $" moved {e.MovedOpen}" : "")}{(e.Gone ? " Gone" : stateOf != null ? " " + stateOf(e) : "")}");
        return $"entries [{string.Join(", ", parts)}]";
    }
}

// 4-4 · 4-1 보유 목록: the (station, result) a member's plan holds — the smelt takes still ahead (a), its open SmeltHolds (b) and the pickup
// steps still ahead (c). A take naming no result holds the results of its own lines at that station (no station named: every station
// with its line) — as AIShare.PlanTakes reads a take, never every item (하7).
public static class SmeltOrderRules
{
    // into: a signal nobody reads any more, filled again (null: a new one)
    public static SmeltOrderSignal Signal(string member, IList<PlanStep> steps, int index, IList<SmeltOrderEntry> myLines, IList<SmeltHold> myHolds,
        Func<PlanStep, (string station, string output)?> pickupOf, string hereStation, string hereOutput, SmeltOrderSignal into = null)
    {
        var s = into ?? new SmeltOrderSignal();
        s.Clear(); s.Member = member ?? "";
        if (steps != null)
            for (int i = Math.Max(0, index); i < steps.Count; i++)
            {
                var st = steps[i]; if (st == null) continue;
                var pk = pickupOf?.Invoke(st);
                if (pk.HasValue) { s.Picks.Add(SmeltOrderBook.KeyOf(pk.Value.station, pk.Value.output)); s.Keep.Add(pk.Value.output); continue; }
                if (st.Do != "smelt" || st.Mode != "take") continue;
                string item = AILifeGoalForm.Text(st.Item), where = AILifeGoalForm.Text(st.Where);
                if (item != null && where != null) { s.Holds.Add(SmeltOrderBook.KeyOf(where, item)); s.Keep.Add(item); continue; }
                if (myLines != null) for (int k = 0; k < myLines.Count; k++) { var e = myLines[k]; if ((item == null || e.Output == item) && (where == null || e.Station == where)) { s.Holds.Add(e.Key); s.Keep.Add(e.Output); } }
            }
        if (myHolds != null) for (int k = 0; k < myHolds.Count; k++) { var h = myHolds[k]; s.Holds.Add(SmeltOrderBook.KeyOf(h.Station, h.Output)); s.Keep.Add(h.Output); }
        if (!string.IsNullOrEmpty(hereStation)) s.Here = SmeltOrderBook.KeyOf(hereStation, string.IsNullOrEmpty(hereOutput) ? "*" : hereOutput);
        return s;
    }
}

// 5-1: the waits the order book adds (on only) — herewait: a clear of an output holding another member's share while it takes beside the
// station (put or take step, 30 s at most, then the clear moves it into a chest for it); pickupwait: the owner back at its take with its
// share moved and still in another's bag (30 s for that member to deposit it)
public static class SmeltOrderWait
{
    public const long HoldMs = 30000; public const int StepSeconds = 10;
    public const string Here = "herewait", Pickup = "pickupwait";
    // the seconds of the next wait choice since the wait began (0: the 30 s are over — clear / end now)
    public static int Seconds(long sinceMs, long nowMs)
    {
        long left = HoldMs - Math.Max(0, nowMs - sinceMs);
        return left <= 0 ? 0 : (int)Math.Min(StepSeconds, (left + 999) / 1000);
    }
}

// 6-2: how a smelt take ends when my share was moved out of the station (on only). mineHere: my share still in the station (takeable now or
// coming; none → the end below); movedLed: the book's moved share of mine there still open (MovedOpen); inChest / inBag: what is really
// there of my order reservations now (my FromOrder DepositFor cut to the chests' counts / what others carry for me); waitOver: the
// pickupwait's 30 s are over. AsBefore: the end as it was (mine left, or nothing was moved).
// Unsure (고침 1, review-impl 꼭1): nothing of it found yet, but not for LostHoldMs — a deposit just made may not be on the board, a look
// may lag: not done yet (the take waits, as a pickupwait)
public enum SmeltBackEnd { AsBefore, Moved, PickupWait, LostShort, Unsure }
public static class SmeltOrderBack
{
    // inChest: my order deposits there WHOLE (not cut to the board's chest count — the board shows a deposit up to a table read later);
    // zeroStood: "nothing of it anywhere" has stood longer than LostHoldMs (SmeltZeroWatch) — only then 행방 모름
    public const long LostHoldMs = 2500;   // longer than one base stock table read (RepublishSeconds 2 s) and the D6 gap
    public static SmeltBackEnd End(int mineHere, int movedLed, int inChest, int inBag, bool waitOver, bool zeroStood = true)
    {
        if (mineHere > 0 || movedLed <= 0) return SmeltBackEnd.AsBefore;
        if (inBag > 0 && !waitOver) return SmeltBackEnd.PickupWait;
        return inChest + inBag > 0 ? SmeltBackEnd.Moved : zeroStood ? SmeltBackEnd.LostShort : SmeltBackEnd.Unsure;
    }
    // 6-2 보지 않고 끝내기 (하8): out of view the end is taken only when the book has nothing of mine left there, nothing in another's bag and
    // something in a chest (else the station is gone to as before)
    public static bool EndUnseen(int bookLeft, int inBag, int inChest) => bookLeft <= 0 && inBag <= 0 && inChest > 0;
    public static string MovedText(string station, string output, int movedLed, int inChest, int inBag, int got, int count)
        => $"{station}의 내 {output} 몫 {movedLed}개는 남이 공용 상자로 옮김(넣은 순서) — 상자에서 꺼내는 단계를 이어 넣음(상자 {inChest}개{(inBag > 0 ? $", 아직 남의 가방 {inBag}개" : "")})"
           + (count > 0 && got + inChest + inBag < count ? $"; 목표 {count}개 중 이번 단계 {got}개 + 옮겨진 {inChest + inBag}개" : "") + $"; 이번 단계 가방 확보 {got}개";
    public static string LostText(string station, string output, int movedLed, int got)
        => $"{station}의 내 {output} 몫 {movedLed}개는 옮겨진 뒤 행방 모름(상자에도 남의 가방에도 없음 — 호스트가 썼거나 다시 접속으로 기록을 잃음); 이번 단계 가방 확보 {got}개";
    // 6-3: the end of a pickup step whose chest has no more of my reservation (② — some or none of it was there)
    public static string PickupShortText(string item, int want, int got) => $"상자에서 내 몫 {item} {want}개 중 {got}개만 있었음(나머지는 공용으로 풂)";
}

// 고침 1 (review-impl 꼭1): "nothing of it" confirmed only when the same zero has stood longer than a hold (as Trimmed): per key, since when
public sealed class SmeltZeroWatch
{
    private readonly Dictionary<string, long> _since = new Dictionary<string, long>(StringComparer.Ordinal);
    // true when zero has stood longer than holdMs at key; a non-zero look starts it over
    public bool Stood(string key, bool zero, long nowMs, long holdMs = SmeltOrderBack.LostHoldMs)
    {
        key = key ?? "";
        if (!zero) { _since.Remove(key); return false; }
        if (!_since.TryGetValue(key, out long at)) { if (_since.Count > 64) _since.Clear(); _since[key] = nowMs; return false; }
        return nowMs - at > holdMs;
    }
    // Non-mutating check of whether zero has stood longer than holdMs at key.
    public bool PeekStood(string key, bool zero, long nowMs, long holdMs = SmeltOrderBack.LostHoldMs)
    {
        if (!zero) return false;
        return _since.TryGetValue(key ?? "", out long at) && nowMs - at > holdMs;
    }
    // the ms left before zero would stand (0 when it stands or no zero is watched)
    public long Left(string key, long nowMs, long holdMs = SmeltOrderBack.LostHoldMs) => _since.TryGetValue(key ?? "", out long at) ? Math.Max(0, holdMs - (nowMs - at)) : 0;
    public void Forget(string key) => _since.Remove(key ?? "");
}

// 6-2 (고침 1, review-impl 꼭1 · 하4 · 하8): the facts of a take's end when my share was moved, from what the game side reads — moved: the book's
// moved share of this station still open; chests: my order deposits from this station per chest (cut to the board, and whole); bag: what
// others carry for me from it; bookLeft: the book's Left of mine there; mineSeen: my share there by the look (takeable + coming; -1 none);
// waitOver: the pickupwait's 30 s. Presence counts the WHOLE deposits (the board may show a chest before the deposit for up to a table read);
// 행방 모름 only once nothing of it has stood LostHoldMs (zero, key). Steps: the chest pickups' counts, no more than moved.
public sealed class SmeltBackFacts
{
    public int Moved, InChest, Bag, BookLeft, MineHere; public bool Visible; public long ZeroLeftMs;
    public SmeltBackEnd End;
    public readonly List<(string chest, int n)> Steps = new List<(string, int)>();
}
public static class SmeltOrderBackJudge
{
    public static SmeltBackFacts Judge(int moved, IList<(string chest, int cut, int whole)> chests, int bag, int bookLeft, bool visible, int mineSeen, bool waitOver, SmeltZeroWatch zero, string key, long nowMs, bool readOnly = false)
    {
        var b = new SmeltBackFacts { Moved = Math.Max(0, moved), BookLeft = Math.Max(0, bookLeft), Visible = visible };
        int whole = 0; if (chests != null) foreach (var c in chests) whole += Math.Max(0, c.whole);
        b.InChest = Math.Min(b.Moved, whole); b.Bag = Math.Min(Math.Max(0, bag), Math.Max(0, b.Moved - b.InChest));
        if (b.Moved <= 0) { if (!readOnly) zero?.Forget(key); b.End = SmeltBackEnd.AsBefore; return b; }
        if (!visible && !SmeltOrderBack.EndUnseen(b.BookLeft, b.Bag, b.InChest)) { b.End = SmeltBackEnd.AsBefore; return b; }
        b.MineHere = visible && mineSeen >= 0 ? mineSeen : b.BookLeft;
        bool isZero = b.MineHere <= 0 && b.InChest + b.Bag <= 0;
        bool stood = zero == null || (readOnly ? zero.PeekStood(key, isZero, nowMs) : zero.Stood(key, isZero, nowMs));
        b.ZeroLeftMs = zero?.Left(key, nowMs) ?? 0;
        b.End = SmeltOrderBack.End(b.MineHere, b.Moved, b.InChest, b.Bag, waitOver, stood);
        if (b.End == SmeltBackEnd.Moved && chests != null)
        {
            int left = b.InChest;
            foreach (var c in chests) { int n = Math.Min(left, c.whole); if (n > 0) { b.Steps.Add((c.chest, n)); left -= n; } }
        }
        return b;
    }
    // 6-3 ② (고침 1): a pickup's chest holds no more of my reservation — the whole deposit there 0, or the board's count of it 0 — standing LostHoldMs
    public static bool PickupGone(int whole, int cut, SmeltZeroWatch zero, string key, long nowMs) => zero.Stood(key, whole <= 0 || cut <= 0, nowMs);
}

// 고침 1 (review-impl 중1): the deposit part of a take / clear per line as it was split when sent — the read it was split by (with my piece in
// process, the Here / Away of that moment); the confirm writes what came by it, not by a read again (a member that came beside meanwhile, the
// piece in process the confirm's read leaves out)
public sealed class SmeltOrderPlanned { public SmeltOrderEntry E; public int N; public bool Move; }
public static class SmeltOrderPlan
{
    public static List<SmeltOrderPlanned> Deposit(SmeltAlloc a, string me, int mine, int deposit, bool hereToo)
    {
        var res = new List<SmeltOrderPlanned>();
        if (a == null || deposit <= 0) return res;
        var now = new Dictionary<SmeltOrderEntry, int>(); foreach (var r in a.Rows) now[r.E] = r.Now;
        int k = Math.Max(0, mine);
        foreach (var r in a.Rows) { if (k <= 0) break; if (r.E.Member != me || r.E.Gone) continue; int c = Math.Min(k, now[r.E]); now[r.E] -= c; k -= c; }
        foreach (var r in a.Rows) { if (k <= 0) break; if (r.Mine || r.State != SmeltLineState.Public || r.E.Member == me && !r.E.Gone) continue; int c = Math.Min(k, now[r.E]); now[r.E] -= c; k -= c; }
        int d = deposit;
        foreach (var r in a.Rows)
        {
            if (d <= 0) break;
            if (r.E.Member == me && !r.E.Gone) continue;
            if (r.State == SmeltLineState.Here && !hereToo) continue;
            int c = Math.Min(d, now[r.E]); if (c <= 0) continue;
            res.Add(new SmeltOrderPlanned { E = r.E, N = c, Move = r.State != SmeltLineState.Public });
            now[r.E] -= c; d -= c;
        }
        return res;
    }
}

// 고침 1 (review-impl 중3): one member's pickup links (a pickup step code put in → its station and result). A step that ended or left the plan
// goes (Prune); over Cap the oldest dead one goes first — a live one never (the cap may be passed for live ones)
public sealed class SmeltPickLinks
{
    public const int Cap = 64;
    private readonly Dictionary<PlanStep, (string station, string output)> _m = new Dictionary<PlanStep, (string, string)>();
    private readonly List<PlanStep> _order = new List<PlanStep>();
    public int Count => _m.Count;
    public void Add(PlanStep s, string station, string output, Func<PlanStep, bool> live = null)
    {
        if (s == null) return;
        if (!_m.ContainsKey(s)) _order.Add(s);
        _m[s] = (station ?? "", output ?? "");
        for (int i = 0; i < _order.Count && _m.Count > Cap; i++)
        {
            var o = _order[i];
            if (ReferenceEquals(o, s) || live != null && live(o)) continue;
            _m.Remove(o); _order.RemoveAt(i); i--;
        }
    }
    public bool TryGet(PlanStep s, out (string station, string output) link) { link = default; return s != null && _m.TryGetValue(s, out link); }
    // every link whose step is not live any more (ended, passed over, the plan replaced); returns how many went
    public int Prune(Func<PlanStep, bool> live)
    {
        int n = 0;
        for (int i = _order.Count - 1; i >= 0; i--) { var o = _order[i]; if (live != null && live(o)) continue; _m.Remove(o); _order.RemoveAt(i); n++; }
        return n;
    }
}

// 고침 1 (review-impl 중2, HEAD 결정): the owner's own chest take of a result it has a moved share of open — `take <item> n chest:…`, written by
// the upper LLM in its answer to the deferred hold or set by any plan — is its answer to take it out (사용자 규칙 "계획에 남은 몫은 보존"): it
// holds that (station, result) as a pickup does (옮김 보유 c) while it is ahead in the plan; it ends or leaves → the hold closes as for a pickup
public static class SmeltOrderChestTake
{
    public static (string station, string output)? Of(PlanStep s, IList<SmeltOrderEntry> myLines)
    {
        if (s == null || s.Do != "take" || string.IsNullOrEmpty(s.Item) || s.Item == "null" || string.IsNullOrEmpty(s.Where) || !s.Where.StartsWith("chest:", StringComparison.Ordinal) || myLines == null) return null;
        for (int k = 0; k < myLines.Count; k++) { var e = myLines[k]; if (e.Output == s.Item && e.MovedOpen > 0) return (e.Station, e.Output); }
        return null;
    }
}

// 고침 2 (review-impl-2 하-1): the order log's pace — one line per head (the text before ':') no oftener than every HoldMs; a text is marked said
// only when it is said; a text held back by the pace waits as that head's last and is said once the pace allows (Flush), so the state the
// log ends on is always in it
public sealed class SmeltOrderLogGate
{
    public const long HoldMs = 10000;
    private readonly HashSet<string> _said = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _at = new Dictionary<string, long>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _held = new Dictionary<string, string>(StringComparer.Ordinal);
    public static string Head(string text) { int c = (text ?? "").IndexOf(':'); return c > 0 ? text.Substring(0, c) : text ?? ""; }
    // the lines to say now for this text (none: said before, or held back by the pace)
    public List<string> Offer(string text, long nowMs)
    {
        var res = Flush(nowMs);
        if (string.IsNullOrEmpty(text) || _said.Contains(text)) return res;
        string head = Head(text);
        if (_at.TryGetValue(head, out long at) && nowMs - at < HoldMs) { _held[head] = text; return res; }
        Say(head, text, nowMs, res);
        return res;
    }
    // the held texts whose pace is over (each head's last once)
    public List<string> Flush(long nowMs)
    {
        var res = new List<string>();
        foreach (var kv in new List<KeyValuePair<string, string>>(_held))
            if (!_at.TryGetValue(kv.Key, out long at) || nowMs - at >= HoldMs) { _held.Remove(kv.Key); if (!_said.Contains(kv.Value)) Say(kv.Key, kv.Value, nowMs, res); }
        return res;
    }
    private void Say(string head, string text, long nowMs, List<string> res)
    {
        if (_said.Count > 256) _said.Clear();
        if (_at.Count > 64) _at.Clear();
        _said.Add(text); _at[head] = nowMs; _held.Remove(head); res.Add(text);
    }
}
