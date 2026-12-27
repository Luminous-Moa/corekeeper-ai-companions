// AIBaseStock — 기지 자원 동기화 K1 (2026-11-14, work/2026-11/2026-11-14-기지자원동기화/design.md 1·3·4-2 · 7장 K1,
// share-review.md R5 · R6 · R7 · R8, 10-1 채집 기지범위와 맞춘 것; session 코어키퍼-AI-캐릭터). Unity-free (core-tests BSTK).
//
// The base chests' contents are one table read from the server, the same for every member: the shared board's chest rows
// (AIShare.Board.Chests) inside a base. This file holds the rules only — the game side (K2: S\AIBaseStock.cs) queries the
// chests, decides whether a base is loaded and when to read, and calls these.
// - Apply: one base's read list → its rows. New row / changed row (Rev +1) / a row in the base not in the read is Missed, and
//   gone after 2 reads in a row that had its tile loaded (R5: per row, by the caller's tileLoaded — not by remembered entities).
//   A base not loaded at all keeps every row and its last read time (Stale; 사용자 Q2 (a): planned with the last values).
//   R6: every row inside the base is the table's, a member-memory row from before as well (adopted by a read of its key,
//   else Missed). A chest read at a tile another key's row holds replaces that row at once.
// - ApplyOne: one chest read again right after a member used it (R3); the other rows are not touched.
// - Seed (R8): a base never read yet is filled from the members' memories (the latest opening wins, as PutChest); the first
//   real read takes them over.
// - Prune (R6): table rows no longer in any base are dropped (a member's memory upload brings back what it remembers there);
//   a row whose base changed moves with it, and every base is read at the next R1 / R2 (Forced).
// - Due: whether a base is to be read now (never asked, Forced, or its last Apply 2 s old — RepublishSeconds).
// - Head: the line head "공용 상자 3개(12초 전 읽음)" / "(25분 전 읽은 값 — 기지가 멀어 지금 못 읽음)" / "(기억 값 — 아직 못 읽음)".
// - Known: KnownChests' merge — a memory chest outside the table's tiles stays memory; at a table tile the table row is it,
//   and the memory chest of the same tile (and key) only lends its own facts (placed, seen time). Matched by tile.
// - BaseOf: which base a tile is of (R7: one base per chest; 10-1: per base, its area's inside or edge tiles when it has an
//   area, else the radius 20 round it; the nearest when two claim it, the main base on a tie — AIShareBases.IndexAt's order).
//   Apply / Seed / Prune take the rule as an argument (Func<int, int, string>: tile → base id, null outside every base).
using System;
using System.Collections.Generic;
using System.Text;

// one base's read state (design.md 1-1 BaseStockState)
public sealed class BaseStockBase
{
    public string Id = "";
    public long ReadMs;          // the last full read of this base (0: never read — Seed's rows, if any)
    public long CheckedMs;       // the last Apply, loaded or not (Due ages from it: an unloaded base is not asked every frame)
    public bool Loaded;          // the last Apply found it loaded
    public bool Stale;           // the last Apply found it not loaded: its rows are the values of ReadMs
    public int Rev;              // +1 each time a read changed the rows (log, BindShown comparison)
    public int Rows;             // its rows on the board after the last Apply / ApplyOne / Seed
    public bool Read => ReadMs > 0;   // design 개정 1 EverRead
    public bool EverRead => Read;
    public bool Forced;          // the bases changed since its last read (R6): read at the next R1 / R2 whatever its age
    public int ZeroReads;        // share-review-k2 N1: loaded reads in a row that found no chest of it while it had rows
    public bool NoneFound;       // the last Apply kept its rows by the safety (loaded, no chest found): the line head says so
    public int OldRows; public long OldestMs;   // review-indep 4 (a): rows the last full read kept unread (tile not loaded, missed once) and the oldest's read / open time
    public long OneReadMs;       // review-indep 4 (b): the last single-chest read (ApplyOne) — a base never read in full shows it is partly read
}
// the table's facts of one board row (kept here, not on BoardChest: K1 leaves the shared file alone)
public sealed class BaseStockRow
{
    public string Key = "", Base = "";
    public bool Live;            // read from the server (else: a member-memory row — from Seed, or uploaded before the switch)
    public bool Seeded;          // put by Seed from a member's memory
    public long ReadMs;          // when this row was last read (Live)
    public int Missed;           // reads in a row, its tile loaded, that did not find it; 2 → the row goes
    public bool GoneSeen;        // a member saw it gone (NoteGone → GoneReread) since it was last read: missed even when its base shows no chest
}
public sealed class BaseStockState
{
    public readonly Dictionary<string, BaseStockBase> Bases = new Dictionary<string, BaseStockBase>(StringComparer.Ordinal);
    public readonly Dictionary<string, BaseStockRow> Rows = new Dictionary<string, BaseStockRow>(StringComparer.Ordinal);
    public int Rev;              // all bases: +1 with every base Rev step
    public int Ver;              // +1 at every Apply / ApplyOne / Seed / Prune / DropTable / Clear, never back (review-indep 2: KnownChests' cache key — read times and Stale too)
    public BaseStockBase Of(string id)
    {
        id = id ?? "";
        if (!Bases.TryGetValue(id, out var b)) Bases[id] = b = new BaseStockBase { Id = id };
        return b;
    }
    public BaseStockBase Get(string id) => id != null && Bases.TryGetValue(id, out var b) ? b : null;
    public bool IsLive(string key) => key != null && Rows.TryGetValue(key, out var r) && r.Live;
    public BaseStockRow Row(string key) => key != null && Rows.TryGetValue(key, out var r) ? r : null;
    public void Clear() { Bases.Clear(); Rows.Clear(); Rev = 0; Ver++; }   // with Board.Clear (a world left; design 9-9, review G6)
}
// what one Apply / ApplyOne / Seed did
public sealed class BaseStockResult
{
    public string Base = "";
    public bool Unloaded;        // Apply: the base was not loaded — nothing read, rows kept
    public bool NoneFound;       // Apply: loaded by the circles but not one chest of it in the query (share-review-k2 고칠 것 1): rows kept, Stale
    public int ReadN;            // chests in the read that are of this base
    public int Ignored;          // chests in the read of another base / none
    public List<string> Added = new List<string>(), Changed = new List<string>(), Removed = new List<string>(), Missed = new List<string>();
    public List<string> Diffs = new List<string>();   // "CopperBar 3→0 chest:Chest@-80,37"
    public int KeptUnloadedTiles;                      // rows not in the read whose tile was not loaded (not counted as missed)
    public int Seeded;
    public bool RevUp; public int Rev;
    public string Log = "";
}
// K2b (#35, review G3): one table row as the readers outside the board see it (AIBaseStock.Rows)
public sealed class BaseStockRowView
{
    public BoardChest Row;       // a copy of the board's row
    public string Base = "";
    public bool Live, Seeded;    // read from the server / filled from a member's memory before the base's first read
    public int Missed; public long ReadMs;
    public bool Stale, BaseRead; // its base: not loaded at the last ask / read at least once
    public bool Fresh;           // read in the latest full or single-chest read of its loaded base with zero misses
}
// G-6a-1 (공용 확인 6aaf67d8): a version stamp never given twice in the process — a member's chest memory takes a new one at every
// change and when its state is made, so a member who left and came back (a new state) never matches a cache entry of its old one
public static class AIStamp
{
    private static int _n;
    public static int Next() => System.Threading.Interlocked.Increment(ref _n);
}
// KnownChests' cache (review-indep 2 · G-6a-1): one entry per member, hit only while both stamps are the ones it was made with
public sealed class StampCache<T> where T : class
{
    private readonly Dictionary<string, (int a, int b, T v)> _at = new Dictionary<string, (int, int, T)>(StringComparer.Ordinal);
    public bool TryGet(string who, int a, int b, out T v)
    {
        v = null;
        if (!_at.TryGetValue(who ?? "", out var e) || e.a != a || e.b != b) return false;
        v = e.v; return true;
    }
    public void Put(string who, int a, int b, T v) { if (_at.Count > 16) _at.Clear(); _at[who ?? ""] = (a, b, v); }
    public void Forget(string who) => _at.Remove(who ?? "");
    public void Clear() => _at.Clear();          // 기지범위 C8 + basestock: every entry (the base judgement changed)
    public int Count => _at.Count;
}
public sealed class KnownChest<T>
{
    public int X, Y;
    public T Mem;                // the member's memory of it (outside the table's tiles: the whole fact; at a table tile: only its own facts)
    public bool HasMem;
    public BoardChest Row;       // the table's row (null: memory only)
    public bool FromTable => Row != null;
}

public static class AIBaseStock
{
    public const int MissedToRemove = 2;   // as the in-view 'goneSeen >= 2' (S\AIBase.cs:297)
    public const int ZeroReadsToTrust = 3;  // share-review-k2 N1: settled and no chest found this many reads in a row (2 s apart: > 6 s) — the base is empty

    // ---- the rows
    private static bool SameContents(BoardChest a, BoardChest b)
    {
        if (a == null || b == null) return a == b;
        if (a.Opened != b.Opened || a.Free != b.Free || a.Slots != b.Slots) return false;
        foreach (var kv in a.Items) { int n = kv.Value; b.Items.TryGetValue(kv.Key, out int m); if (Math.Max(0, n) != Math.Max(0, m)) return false; }
        foreach (var kv in b.Items) { int m = kv.Value; a.Items.TryGetValue(kv.Key, out int n); if (Math.Max(0, n) != Math.Max(0, m)) return false; }
        return true;
    }
    // "CopperBar 3→0, Wood 0→4, 빈 칸 2→1" (items by ordinal name; nothing changed: "")
    public static string Diff(BoardChest was, BoardChest now)
    {
        var parts = new List<string>();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (was != null) foreach (var k in was.Items.Keys) names.Add(k);
        if (now != null) foreach (var k in now.Items.Keys) names.Add(k);
        foreach (var k in names)
        {
            int a = 0, b = 0;
            if (was != null && was.Items.TryGetValue(k, out int x)) a = Math.Max(0, x);
            if (now != null && now.Items.TryGetValue(k, out int y)) b = Math.Max(0, y);
            if (a != b) parts.Add($"{k} {a}→{b}");
        }
        int fa = was?.Free ?? 0, fb = now?.Free ?? 0;
        if (was != null && now != null && fa != fb) parts.Add($"빈 칸 {fa}→{fb}");
        return string.Join(", ", parts);
    }
    // the row a read makes: opened, read now, by no member (design.md 1-1: SeenBy "", SeenMs = OpenedMs = ReadMs)
    public static BoardChest RowOf(BoardChest read, long nowMs)
    {
        var r = new BoardChest { Key = read.Key ?? "", X = read.X, Y = read.Y, Opened = true, Free = read.Free, Slots = read.Slots, Stacks = read.Stacks, Odd = read.Odd, SeenBy = "", SeenMs = nowMs, OpenedMs = nowMs };
        if (read.Items != null) foreach (var kv in read.Items) if (kv.Value > 0) r.Items[kv.Key] = kv.Value;
        return r;
    }
    private static string KeyAt(ShareBoard b, int x, int y, string except)
    {
        foreach (var c in b.Chests.Values) if (c.X == x && c.Y == y && c.Key != except) return c.Key;
        return null;
    }
    private static void Remove(ShareBoard b, BaseStockState st, string key)
    {
        b.Chests.Remove(key); st.Rows.Remove(key);
    }
    private static void Bump(BaseStockState st, BaseStockBase s, BaseStockResult res)
    {
        s.Rev++; st.Rev++; res.RevUp = true;
    }
    private static int CountRows(ShareBoard b, string baseId, Func<int, int, string> baseOf)
    {
        int n = 0;
        foreach (var c in b.Chests.Values) if (baseOf(c.X, c.Y) == baseId) n++;
        return n;
    }
    // one chest read into the table (shared by Apply and ApplyOne): replaces another key's row at its tile, a gone mark of it
    // (a member saw it gone, review G2: the read is newer) and adopts a memory row of its key (R6)
    private static void Put(ShareBoard b, BaseStockState st, string baseId, BoardChest read, long nowMs, BaseStockResult res)
    {
        var row = RowOf(read, nowMs);
        string other;
        while ((other = KeyAt(b, row.X, row.Y, row.Key)) != null) { Remove(b, st, other); res.Removed.Add(other); }
        b.Gone.Remove(row.Key);
        b.Chests.TryGetValue(row.Key, out var old);
        if (old == null) res.Added.Add(row.Key);
        else if (!SameContents(old, row)) { res.Changed.Add(row.Key); string d = Diff(old, row); if (d != "") res.Diffs.Add($"{d} {row.Key}"); }
        b.Chests[row.Key] = row;
        st.Rows[row.Key] = new BaseStockRow { Key = row.Key, Base = baseId, Live = true, ReadMs = nowMs, Missed = 0 };
    }

    /// <summary>
    /// One base's full read. read: the chests the query found (Key, X, Y, Free, Slots, Items; any base — those not of baseId are
    /// ignored). loaded: the caller's judgement from this query (R5: e.g. a chest entity found in the base, or the base tile
    /// loaded) — false keeps every row and the last read time (Stale). tileLoaded: whether a row's tile was loaded for this
    /// query (null: every tile of a loaded base); a row not read whose tile was not loaded is kept and not counted as missed.
    /// baseOf: tile → base id (null: no base), the one rule of which base a chest is of (BaseOf). disabled (K5 결함 2A): how many
    /// of the read chests the game had Disabled (far from every player; the query takes them) — for the read line only.
    /// ledgerRows: how many chests of this base the facility ledger has standing — with none found, they keep the safety on as the
    /// board's rows do (a world just entered has an empty board).
    /// </summary>
    public static BaseStockResult Apply(ShareBoard b, BaseStockState st, string baseId, IList<BoardChest> read, bool loaded,
        Func<int, int, bool> tileLoaded, Func<int, int, string> baseOf, long nowMs, bool settled = false, int disabled = 0, int ledgerRows = 0)
    {
        // settled (share-review-k2 N1, the loading delay): the base disk has been inside an immediate circle for LoadHold.HoldMs — its
        // chunks are loaded, so 'no chest found' ZeroReadsToTrust times in a row means none is there (the safety lets go)
        var res = new BaseStockResult { Base = baseId ?? "" };
        if (b == null || st == null || baseOf == null) return res;
        var s = st.Of(baseId); st.Ver++;
        if (!loaded)
        {
            res.Unloaded = true;
            s.Loaded = false; s.Stale = true; s.CheckedMs = nowMs; s.Forced = false; s.ZeroReads = 0; s.NoneFound = false;
            s.Rows = CountRows(b, s.Id, baseOf);
            res.Rev = s.Rev;
            res.Log = $"BASESTOCK base {s.Id}: unloaded, {(s.Read ? $"last read {AgoShort(nowMs, s.ReadMs)} ago" : "never read")}, {s.Rows} rows kept";
            return res;
        }
        // share-review-k2 고칠 것 1 (the safety): loaded by the load circles, yet the query found not one chest of this base while the table
        // has rows of it — the entities are not there (a chunk still loading, a load test that is wrong); all of a base's chests gone at
        // once is rare. Nothing is read, every row kept and the base Stale ("N분 전 읽은 값"), as unloaded. Only a row a member saw
        // gone in view (GoneSeen) is counted missed — so chests that really went still go.
        int found = 0;
        if (read != null) foreach (var r in read) if (r != null && !string.IsNullOrEmpty(r.Key) && baseOf(r.X, r.Y) == s.Id) found++;
        bool rowsThere = ledgerRows > 0 || CountRows(b, s.Id, baseOf) > 0;
        if (found == 0 && rowsThere && settled) s.ZeroReads++; else s.ZeroReads = 0;   // K4N-1 · review-indep 3: only settled reads count
        if (found == 0 && rowsThere && !(settled && s.ZeroReads >= ZeroReadsToTrust))
        {
            res.Unloaded = true; res.NoneFound = true; s.NoneFound = true;
            var gk = new List<string>(b.Chests.Keys); gk.Sort(StringComparer.Ordinal);
            foreach (var k in gk)
            {
                var c = b.Chests[k];
                if (baseOf(c.X, c.Y) != s.Id || !st.Rows.TryGetValue(k, out var m) || !m.GoneSeen) continue;
                if (tileLoaded != null && !tileLoaded(c.X, c.Y)) continue;
                if (++m.Missed >= MissedToRemove) { Remove(b, st, k); res.Removed.Add(k); } else res.Missed.Add(k);
            }
            if (res.Removed.Count > 0) Bump(st, s, res);
            s.Loaded = true; s.Stale = true; s.CheckedMs = nowMs; s.Forced = false;
            s.Rows = CountRows(b, s.Id, baseOf);
            res.Rev = s.Rev;
            res.Log = $"BASESTOCK base {s.Id}: loaded but no chest of it found, {(s.Read ? $"last read {AgoShort(nowMs, s.ReadMs)} ago" : "never read")}, {s.Rows} rows kept"
                + (res.Missed.Count + res.Removed.Count > 0 ? $" (seen gone: missed {string.Join(" ", res.Missed)}{(res.Removed.Count > 0 ? $", gone {string.Join(" ", res.Removed)}" : "")})" : "");
            return res;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (read != null)
            foreach (var r in read)
            {
                if (r == null || string.IsNullOrEmpty(r.Key)) continue;
                if (baseOf(r.X, r.Y) != s.Id) { res.Ignored++; continue; }
                if (!seen.Add(r.Key)) continue;
                res.ReadN++;
                Put(b, st, s.Id, r, nowMs, res);
            }
        // R6: every row of this base is the table's — Live or a memory row; one not read is missed when its tile was loaded
        var keys = new List<string>(b.Chests.Keys); keys.Sort(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            var c = b.Chests[k];
            if (seen.Contains(k) || baseOf(c.X, c.Y) != s.Id) continue;
            if (tileLoaded != null && !tileLoaded(c.X, c.Y)) { res.KeptUnloadedTiles++; continue; }
            if (!st.Rows.TryGetValue(k, out var m)) st.Rows[k] = m = new BaseStockRow { Key = k, Base = s.Id };
            m.Base = s.Id;
            if (++m.Missed >= MissedToRemove) { Remove(b, st, k); res.Removed.Add(k); }
            else res.Missed.Add(k);
        }
        // the table's facts of rows no longer on the board (a member marked one gone) go with them
        foreach (var k in new List<string>(st.Rows.Keys)) if (st.Rows[k].Base == s.Id && !b.Chests.ContainsKey(k)) st.Rows.Remove(k);
        // review-indep 4 (a): the rows of this base this read did not read keep older values — the line head says how many and how old
        s.OldRows = 0; s.OldestMs = 0;
        foreach (var c in b.Chests.Values)
        {
            if (seen.Contains(c.Key) || baseOf(c.X, c.Y) != s.Id) continue;
            long t = st.Rows.TryGetValue(c.Key, out var om) && om.Live ? om.ReadMs : c.Opened ? c.OpenedMs : c.SeenMs;
            if (s.OldRows++ == 0 || t < s.OldestMs) s.OldestMs = t;
        }
        if (res.Added.Count + res.Changed.Count + res.Removed.Count > 0) Bump(st, s, res);
        s.ReadMs = s.CheckedMs = nowMs; s.Loaded = true; s.Stale = false; s.Forced = false; s.NoneFound = false;
        s.Rows = CountRows(b, s.Id, baseOf);
        res.Rev = s.Rev;
        var sb = new StringBuilder($"BASESTOCK base {s.Id}: read {res.ReadN} chests{(disabled > 0 ? $" ({disabled} disabled)" : "")}, {s.Rows} rows, rev {s.Rev}");
        if (res.RevUp || res.Missed.Count > 0 || res.KeptUnloadedTiles > 0)
        {
            var p = new List<string>();
            if (res.Added.Count > 0) p.Add($"new {string.Join(" ", res.Added)}");
            if (res.Diffs.Count > 0) p.Add(string.Join("; ", res.Diffs));
            else if (res.Changed.Count > 0) p.Add($"changed {string.Join(" ", res.Changed)}");
            if (res.Missed.Count > 0) p.Add($"missed once {string.Join(" ", res.Missed)}");
            if (res.Removed.Count > 0) p.Add($"gone {string.Join(" ", res.Removed)}");
            if (res.KeptUnloadedTiles > 0) p.Add($"{res.KeptUnloadedTiles} kept, tile not loaded");
            sb.Append($" ({string.Join("; ", p)})");
        }
        res.Log = sb.ToString();
        return res;
    }

    /// <summary>
    /// One chest read again right after a member used it (design.md 2-1 R3). Only that row changes (and another key's row at
    /// its tile goes); the base's read time stays the last full read's. A chest of no base is ignored (Ignored = 1).
    /// </summary>
    public static BaseStockResult ApplyOne(ShareBoard b, BaseStockState st, BoardChest read, Func<int, int, string> baseOf, long nowMs)
    {
        var res = new BaseStockResult();
        if (b == null || st == null || baseOf == null || read == null || string.IsNullOrEmpty(read.Key)) return res;
        string id = baseOf(read.X, read.Y);
        if (id == null) { res.Ignored = 1; return res; }
        var s = st.Of(id); res.Base = s.Id; res.ReadN = 1; st.Ver++; s.OneReadMs = nowMs;
        Put(b, st, s.Id, read, nowMs, res);
        if (res.Added.Count + res.Changed.Count + res.Removed.Count > 0) Bump(st, s, res);
        s.Rows = CountRows(b, s.Id, baseOf);
        res.Rev = s.Rev;
        res.Log = res.RevUp ? $"BASESTOCK one {read.Key}: {(res.Diffs.Count > 0 ? string.Join("; ", res.Diffs) : res.Added.Count > 0 ? "new" : "changed")}, rev {s.Rev}" : "";
        return res;
    }

    /// <summary>
    /// R8: a base never read yet gets the members' memory rows of it (the latest opening wins — ShareBoard.PutChest's rule,
    /// a gone mark newer than the sighting keeps it out), marked Seeded; a Live row is never overwritten. Nothing once the base
    /// was read (the read is the table from then on).
    /// </summary>
    public static BaseStockResult Seed(ShareBoard b, BaseStockState st, string baseId, IEnumerable<BoardChest> memory, Func<int, int, string> baseOf)
    {
        var res = new BaseStockResult { Base = baseId ?? "" };
        if (b == null || st == null || baseOf == null || memory == null) return res;
        var s = st.Of(baseId);
        if (s.Read) { res.Rev = s.Rev; return res; }
        st.Ver++;
        var before = new Dictionary<string, BoardChest>(StringComparer.Ordinal);   // each key's row before this Seed (null: none)
        var keys = new List<string>();
        foreach (var m in memory)
        {
            if (m == null || string.IsNullOrEmpty(m.Key) || baseOf(m.X, m.Y) != s.Id) continue;
            if (st.IsLive(m.Key)) continue;
            if (!before.ContainsKey(m.Key)) { b.Chests.TryGetValue(m.Key, out var old); before[m.Key] = old; }
            var copy = new BoardChest { Key = m.Key, X = m.X, Y = m.Y, Opened = m.Opened, Free = m.Free, Slots = m.Slots, Stacks = m.Stacks, SeenBy = m.SeenBy ?? "", SeenMs = m.SeenMs, OpenedMs = m.OpenedMs };
            foreach (var kv in m.Items) copy.Items[kv.Key] = kv.Value;
            b.PutChest(copy);
            if (!b.Chests.TryGetValue(m.Key, out var now) || now != copy) continue;   // the board's row stayed (newer opening, or gone)
            if (!keys.Contains(m.Key)) keys.Add(m.Key);
            if (!st.Rows.TryGetValue(m.Key, out var row)) st.Rows[m.Key] = row = new BaseStockRow { Key = m.Key };
            row.Base = s.Id; row.Seeded = true; row.Live = false;
        }
        foreach (var k in keys)
        {
            var old = before[k];
            if (old == null) res.Added.Add(k); else if (!SameContents(old, b.Chests[k])) res.Changed.Add(k);
        }
        res.Seeded = keys.Count;
        if (res.Added.Count + res.Changed.Count > 0) Bump(st, s, res);
        s.Rows = CountRows(b, s.Id, baseOf);
        res.Rev = s.Rev;
        if (res.Seeded > 0) res.Log = $"BASESTOCK base {s.Id}: not read yet, {res.Seeded} rows from memory, rev {s.Rev}";
        return res;
    }

    /// <summary>
    /// R6: after the bases changed (and before a read): a table row now of no base is dropped (board and state), a row now of
    /// another base moves to it (its Missed count starts again there); the facts of rows the board no longer has go.
    /// Returns the keys dropped.
    /// </summary>
    public static List<string> Prune(ShareBoard b, BaseStockState st, Func<int, int, string> baseOf)
    {
        var gone = new List<string>();
        if (b == null || st == null || baseOf == null) return gone;
        st.Ver++;
        var keys = new List<string>(st.Rows.Keys); keys.Sort(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            var m = st.Rows[k];
            if (!b.Chests.TryGetValue(k, out var c)) { st.Rows.Remove(k); continue; }
            string id = baseOf(c.X, c.Y);
            if (id == null)
            {
                Remove(b, st, k); gone.Add(k);
                var s = st.Get(m.Base); if (s != null) { s.Rev++; st.Rev++; }
                continue;
            }
            if (id != m.Base) { m.Base = id; m.Missed = 0; st.Of(id); }
        }
        foreach (var s in st.Bases.Values) { s.Rows = CountRows(b, s.Id, baseOf); s.Forced = true; }   // R6: a base list change reads every base at the next R1 / R2
        return gone;
    }

    /// <summary>
    /// Switch on → off (design.md 6): the table's Live and Seeded rows leave the board (the members' next memory uploads put
    /// back what they remember) and the state is cleared. Returns the keys removed.
    /// </summary>
    public static List<string> DropTable(ShareBoard b, BaseStockState st)
    {
        var gone = new List<string>();
        if (b == null || st == null) return gone;
        foreach (var m in st.Rows.Values) if ((m.Live || m.Seeded) && b.Chests.Remove(m.Key)) gone.Add(m.Key);
        gone.Sort(StringComparer.Ordinal);
        st.Clear();
        return gone;
    }

    /// <summary>
    /// Whether base id is to be read at R1 / R2 (design.md 2-1): never asked, the bases changed since (Forced, R6), or its last Apply
    /// (CheckedMs) is RepublishSeconds (2 s) old or more — so members reporting within the same 2 s see one read. A base not loaded
    /// is asked again at the same pace (Apply with loaded false keeps its rows and sets CheckedMs, not ReadMs).
    /// </summary>
    public static bool Due(BaseStockState st, string id, long nowMs, float seconds = AIShareRules.RepublishSeconds)
    {
        var s = st?.Get(id);
        return s == null || s.CheckedMs <= 0 || s.Forced || nowMs - s.CheckedMs >= (long)(seconds * 1000f);
    }

    // ---- K2b: the board's other writers and the read API (design.md 개정 1 #28 · #32 · #35)
    public enum UploadWay { Put, Seed, Skip }
    /// <summary>
    /// #28 (R8): what a member's memory upload (AIShare.UploadMemory) does with its row of the chest at (x, y): a chest of no base →
    /// Put (ShareBoard.PutChest as before); of a base never read → Seed (fills the table until the first read); of a base read once →
    /// Skip (the table is that chest's one source, so no memory row competes with a read one).
    /// </summary>
    public static UploadWay UploadWayOf(BaseStockState st, Func<int, int, string> baseOf, int x, int y, out string baseId)
    {
        baseId = baseOf?.Invoke(x, y);
        if (baseId == null || st == null) return UploadWay.Put;
        var s = st.Get(baseId);
        return s != null && s.Read ? UploadWay.Skip : UploadWay.Seed;
    }
    /// <summary>
    /// #32 (review G2): a member saw the thing of key gone (AIShare.NoteGone). A chest of a base is not dropped from the board: its
    /// base is read at the next R1 / R2 (Forced), where a loaded tile without it counts as missed. True then; false: anything else
    /// (a station, a chest of no base) — ShareBoard.MarkGone as before.
    /// </summary>
    public static bool GoneReread(BaseStockState st, string key, Func<int, int, string> baseOf, out string baseId)
    {
        baseId = null;
        if (st == null || baseOf == null || string.IsNullOrEmpty(key) || !key.StartsWith("chest:", StringComparison.Ordinal) || !AIPlanCode.TileOf(key, out int x, out int y)) return false;
        baseId = baseOf(x, y);
        if (baseId == null) return false;
        st.Of(baseId).Forced = true;
        if (!st.Rows.TryGetValue(key, out var row)) st.Rows[key] = row = new BaseStockRow { Key = key, Base = baseId };
        row.GoneSeen = true;   // counted missed even if its base then shows no chest at all (Apply's safety)
        return true;
    }
    /// <summary>
    /// #35 (review G3): the table's rows — copies of the board's chest rows of a base (BaseOf), with the table's facts, by key. What
    /// the readers outside the board (KnownChests, the test command, logs) read instead of AIShare.Board.Chests.
    /// </summary>
    public static List<BaseStockRowView> Rows(ShareBoard b, BaseStockState st, Func<int, int, string> baseOf)
    {
        var l = new List<BaseStockRowView>();
        if (b == null || baseOf == null) return l;
        var keys = new List<string>(b.Chests.Keys); keys.Sort(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            var c = b.Chests[k]; string id = baseOf(c.X, c.Y);
            if (id == null) continue;
            var copy = new BoardChest { Key = c.Key, X = c.X, Y = c.Y, Opened = c.Opened, Free = c.Free, Slots = c.Slots, Stacks = c.Stacks, Odd = c.Odd, SeenBy = c.SeenBy, SeenMs = c.SeenMs, OpenedMs = c.OpenedMs };
            foreach (var kv in c.Items) copy.Items[kv.Key] = kv.Value;
            var m = st?.Row(k); var s = st?.Get(id);
            bool fresh = m != null && m.Live && m.Missed == 0 && s != null && s.Read && !s.Stale && m.ReadMs >= s.ReadMs;
            l.Add(new BaseStockRowView { Row = copy, Base = id, Live = m != null && m.Live, Seeded = m != null && m.Seeded, Missed = m?.Missed ?? 0, ReadMs = m?.ReadMs ?? 0, Stale = s != null && s.Stale, BaseRead = s != null && s.Read, Fresh = fresh });
        }
        return l;
    }

    // ---- K3
    // the kind in a chest key "chest:<kind>@x,y" (false: no such key)
    public static bool KindOf(string key, out string kind)
    {
        kind = null;
        if (string.IsNullOrEmpty(key) || !key.StartsWith("chest:", StringComparison.Ordinal)) return false;
        int at = key.LastIndexOf('@');
        if (at <= 6) return false;
        kind = key.Substring(6, at - 6);
        return kind.Length > 0;
    }
    /// <summary>
    /// K3: ContentsWhen's words for a table copy (AIBase.ChestMem.fromTable): ago "3분 전" (AIMemory.Ago of its read time). Live: read
    /// from the server; stale: its base was not loaded at the last ask; else a member's memory row before the base's first read.
    /// </summary>
    public static string ContentsWords(string ago, bool live, bool stale)
        => !live ? $"{ago}에 멤버가 열었을 때(기지 상자 표의 기억 값 — 아직 못 읽음)"
        : stale ? $"{ago}에 기지 상자 표로 읽었을 때(기지가 멀어 그 뒤로 못 읽음)"
        : $"{ago}에 기지 상자 표로 읽었을 때";

    // K4: the chars of a JSON array field "<name>":[ … ] in s (from its '[' to its matching ']', strings skipped); 0 when absent
    public static int FieldChars(string s, string head)
    {
        if (string.IsNullOrEmpty(s) || string.IsNullOrEmpty(head)) return 0;
        int i = s.IndexOf(head, StringComparison.Ordinal); if (i < 0) return 0;
        int start = i + head.Length - 1, depth = 0;
        for (int j = start; j < s.Length; j++)
        {
            char ch = s[j];
            if (ch == '"') { for (j++; j < s.Length && s[j] != '"'; j++) if (s[j] == '\\') j++; continue; }
            if (ch == '[' || ch == '{') depth++;
            else if ((ch == ']' || ch == '}') && --depth == 0) return j - start + 1;
        }
        return s.Length - start;
    }

    // ---- the words
    // "12초 전" / "25분 전" / "3시간 전" (AIMemory.Ago's words, from ms)
    public static string Ago(long nowMs, long thenMs)
    {
        long s = Math.Max(0L, (nowMs - thenMs) / 1000L);
        return s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전";
    }
    // "12s" / "25m" / "3h" (the log's)
    public static string AgoShort(long nowMs, long thenMs)
    {
        long s = Math.Max(0L, (nowMs - thenMs) / 1000L);
        return s < 60 ? $"{s}s" : s < 3600 ? $"{s / 60}m" : $"{s / 3600}h";
    }
    /// <summary>
    /// The team.base chest line head (design.md 3 표시, R8): n chests of base s.
    /// read and loaded: "공용 상자 3개(12초 전 읽음)"; not loaded: "공용 상자 3개(25분 전 읽은 값 — 기지가 멀어 지금 못 읽음)";
    /// never read (Seed's rows, or none): "공용 상자 3개(기억 값 — 아직 못 읽음)".
    /// </summary>
    public static string Head(int n, BaseStockBase s, long nowMs)
    {
        string head = $"공용 상자 {Math.Max(0, n)}개";
        if (s != null && !s.Read && s.OneReadMs > 0) return $"{head}(일부만 {Ago(nowMs, s.OneReadMs)} 읽음, 나머지는 기억 값)";   // review-indep 4 (b)
        if (s == null || !s.Read) return $"{head}(기억 값 — 아직 못 읽음)";
        if (s.NoneFound) return $"{head}({Ago(nowMs, s.ReadMs)} 읽은 값 — 방금 읽었지만 상자를 하나도 못 찾아 다시 봄)";   // share-review-k2 N1: not 'far'
        if (!s.Stale && s.OldRows > 0) return $"{head}({Ago(nowMs, s.ReadMs)} 읽음 — 그중 {s.OldRows}개는 {Ago(nowMs, s.OldestMs)}까지의 값)";   // review-indep 4 (a)
        if (s.Stale) return $"{head}({Ago(nowMs, s.ReadMs)} 읽은 값 — 기지가 멀어 지금 못 읽음)";
        return $"{head}({Ago(nowMs, s.ReadMs)} 읽음)";
    }

    // K5b N1 (live-k5b-result P2: ChatGPT's chest_ids kept A chest:-80,37, which the table had dropped as gone; the upper plan stored
    // to it and the executor — KnownChestWhere, on KnownChests — refused it 3 times '알고 있는 상자 식별자가 아님'): the memory chests the
    // report's chest_ids carry with basestock.on — those at a tile the executor knows (knownTiles: KnownChests' tiles), so a memory base
    // chest the table has no row for is left out. Nothing is added (a table-only chest stays out of chest_ids as before; team.base names
    // it), the memory order and words are kept. Off: the caller does not ask (the memory as before).
    public static List<T> ReportChests<T>(IEnumerable<T> memory, Func<T, (int x, int y)> tile, IEnumerable<(int x, int y)> knownTiles)
    {
        var l = new List<T>();
        if (memory == null || tile == null) return l;
        var known = new HashSet<(int, int)>();
        if (knownTiles != null) foreach (var t in knownTiles) known.Add(t);
        foreach (var m in memory) if (m != null && known.Contains(tile(m))) l.Add(m);
        return l;
    }

    // ---- KnownChests (design.md 4-2 '새로 만들 것')
    /// <summary>
    /// The chests a member plans with: its memory chests whose tile is not the table's (tableTile false) as they are, then the
    /// table's rows at table tiles (one per tile — the latest seen; key ordinal on a tie), sorted by key. A memory chest at a
    /// table tile is not listed by itself: when the table has a row at its tile (and, with keyOf, the same key) it rides on that
    /// entry as Mem (the caller copies placed / seen time from it, the contents from Row); else it is dropped (the table says no
    /// chest there — a base never read is filled by Seed first). Board rows at tiles not the table's are not listed (outside the
    /// bases each member goes by its own memory). tableTile: e.g. tile is of a base (BaseOf != null).
    /// </summary>
    public static List<KnownChest<T>> Known<T>(IEnumerable<T> memory, Func<T, int> memX, Func<T, int> memY, Func<T, string> keyOf,
        IEnumerable<BoardChest> rows, Func<int, int, bool> tableTile)
    {
        var l = new List<KnownChest<T>>();
        if (tableTile == null || memX == null || memY == null) return l;
        var atTile = new Dictionary<(int, int), T>();
        if (memory != null)
            foreach (var m in memory)
            {
                if (m == null) continue;
                int x = memX(m), y = memY(m);
                if (!tableTile(x, y)) l.Add(new KnownChest<T> { X = x, Y = y, Mem = m, HasMem = true });
                else if (!atTile.ContainsKey((x, y))) atTile[(x, y)] = m;
            }
        var best = new Dictionary<(int, int), BoardChest>();
        if (rows != null)
            foreach (var r in rows)
            {
                if (r == null || string.IsNullOrEmpty(r.Key) || !tableTile(r.X, r.Y)) continue;
                if (!best.TryGetValue((r.X, r.Y), out var o) || r.SeenMs > o.SeenMs || r.SeenMs == o.SeenMs && string.CompareOrdinal(r.Key, o.Key) < 0) best[(r.X, r.Y)] = r;
            }
        var table = new List<BoardChest>(best.Values);
        table.Sort((p, q) => string.CompareOrdinal(p.Key, q.Key));
        foreach (var r in table)
        {
            var e = new KnownChest<T> { X = r.X, Y = r.Y, Row = r };
            if (atTile.TryGetValue((r.X, r.Y), out var m) && (keyOf == null || keyOf(m) == r.Key)) { e.Mem = m; e.HasMem = true; }
            l.Add(e);
        }
        return l;
    }

    // ---- which base a tile is of (R7, 10-1)
    /// <summary>
    /// The base tile (x, y) is of: each base by its own rule — area(base, x, y) true / false when that base has an area (its
    /// inside zone tiles or its edge tiles; a wall's outer tile is outside), null when it has none → AIShareBases.InBase (the shared
    /// hook if set, else the radius r)
    /// (BaseChestRadius 20) of it. Of the bases that claim the tile, the nearest; the main base on a tie, then the list order
    /// (AIShareBases.IndexAt's). A tile the main base's area says yes to is the main base's first, nearer outpost or not (C8 검수 L7,
    /// IndexAt's first line). area null: AIShareBases.InBase / InByArea for every base (= IndexAt). null when no base claims it.
    /// </summary>
    // 기지범위-판정-통일 (2026-11-26): the rule is AIShareBases.IndexAt's own (no copy here) — area given: it first, then the shared hook
    public static string BaseOf(IList<ShareBase> bases, Func<ShareBase, int, int, bool?> area, int x, int y, float r = AIShareRules.BaseChestRadius)
    {
        if (bases == null) return null;
        int i = area == null ? AIShareBases.IndexAt(bases, x, y, r)
            : AIShareBases.IndexAt(bases, x, y, r, (b, fx, fy) => area(b, (int)fx, (int)fy) ?? AIShareBases.Area?.Invoke(b, fx, fy));
        return i < 0 ? null : bases[i].Id;
    }
}

// 기지 자원 원칙 ③-1 · ③-2 (나) (2026-11-15 HEAD 결정; 검수 live-k5/review-fix.md 중-1 · 중-3 · 중-4): the take rules of the base stock
// table that the executor (S\AIInventory.cs ChestWhere) and the plan walk (AIPlanMaterials.Walk, P1) ask. Unity-free (core-tests BSTP).
public static class AIBaseStockTake
{
    // ③-1: a take's "base" / "base:area:" where holds this chest — a base stock table chest inside the main base (bases: the world's,
    // AIShare.SharedBases); a store (take false) has no table rule — its base is every chest in the main base's range (AIInventory.
    // BaseWhereChest, 보관base-통합 2026-11-26), a member's memory chest as before. Off: false.
    public static bool BaseTableTake(bool on, bool take, bool chestTable, IList<ShareBase> bases, int x, int y) => on && take && chestTable && AIShareBases.InMain(bases, x, y);
    // True when an out-of-view table chest row is confirmed by the latest loaded read of its base.
    public static bool ConfirmedTable(bool fromTable, bool tableFresh, long openedUnix) => fromTable && tableFresh && openedUnix > 0;
    // K5b N2 (live-k5b-result P3r: 'take Wood 2 base' took 2/2 at the table chest (-76,38), 6 tiles off the base's centre, and was not
    // done — the next errand took the chest's other 9 and the step ended blocked): a store / take whose where is "base" / "base:area:" is
    // done only once the member stands at the base's centre (AIInventory.GoalDone) — except, with basestock.on, a take: its base holds
    // every main-base table chest (③-1, the errand walks to it from anywhere), so the count it reached there is done there. Off: the
    // gate as before.
    // 보관base-통합 (2026-11-26, 사용자 결정 "기지라고만 하면 코어쪽 우선" · 안 1 "한 곳으로 모으기"): the one 'at the base' rule of the base
    // words (AIInventory.AtBaseFor asks only this). A store has no gate at all — its base is every chest in the main base's range, put
    // into from wherever (no stand at the core, neither to be done nor to list its chests). A take keeps it: to list its chests (the chest
    // in reach at the base, forDone false) always; to be done (forDone) unless basestock.on.
    public static bool BaseGate(bool on, bool take, bool forDone) => take && !(forDone && on);
    public static bool BaseArrivalGates(bool on, bool take) => BaseGate(on, take, true);
    // the count a take goal's errand takes from a chest seen holding seen of the item: the goal's rest (goalCount − moved) up to seen; a
    // goal with no count, or (as before) no rest left, all seen. K5b N2: with basestock.on a take whose count is met takes none (0: no
    // errand row) — P3r took the chest's whole 9 after its 2/2. Off: as before.
    public static int ErrandTakeCount(bool on, int goalCount, int moved, int seen)
    {
        int left = goalCount > 0 ? Math.Max(0, goalCount - moved) : 0;
        if (on && goalCount > 0 && left == 0) return 0;
        return left > 0 ? Math.Min(left, seen) : seen;
    }
    // Returns the requested remainder when a direct-named take targets an unconfirmed chest so the errand walks there and opens it.
    // Returns -1 when this chest is not directly named or its contents are already confirmed.
    public static int UnseenNamedTakeCount(bool namedHere, bool confirmed, int goalCount, int moved)
    {
        if (!namedHere || confirmed) return -1;
        return goalCount > 0 ? Math.Max(0, goalCount - moved) : 1;
    }
    // 보관base-통합 (3차 검수 E): a store goal with a count that is met has no errand row — the rest left (goalCount − moved) as the
    // move's limit; 0: none (no row). A goal with no count: -1 (no limit, MoveCount's 0). The take's ErrandTakeCount for the store
    public static int ErrandStoreLeft(int goalCount, int moved) => goalCount > 0 ? Math.Max(0, goalCount - moved) : -1;
}
