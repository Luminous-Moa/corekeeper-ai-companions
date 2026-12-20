// The journals of a play (scene replay 설계 3판 2.3 기억·지도, 2.4 모드 상태, 3.5; S0w): a key → canonical text map
// with revisions. A scene names a revision (W.memRev, W.tiles.rev); the replay reads the value a key had at the end
// of that revision, so long-lived state is written once per change instead of in every scene.
//   mem   one per agent: the M fields of AIWFields (memory.json, known.json, the travel map, growing sets) and the static
//         mod caches; key "<field>|<entry>" (a collection entry; "" for a plain value), value the entry's canonical text
//   tile  one per world: the tile layers the AI saw in view or read through the window; key "x,y", value "type.set,…"
//   state one per agent: the S fields of AIWFields as captured at each observation; key "s:<field>" (a field at its
//         default is absent: {"j":"sdef"} has the defaults); a big field is split (AIWStateParts): "s:<field>" holds
//         its shape marker (#d #s #l #o) and "s:<field>|<entry>" each entry
// A line of the play file is one revision: {"j":"mem","a":agent,"rev":r,"ch":[[key,value|null],…]} (null = removed);
// {"j":"mem",…,"reset":true} starts the agent's journal again (a new world or a resync: the full state follows).
// Hash: SHA-256 over the entries in ordinal key order — the same on every runtime (3.5 completeness check).
// S0 code review fixes:
//  F9  a content hash kept as the journal changes (XOR of FNV-1a 64 of "keyvalue" over the entries, so it costs
//      O(1) per change) and its value at the end of every revision (HashAt): the game puts the hashes of its own
//      journals at the scene's revisions into W.hash, the replay compares them with the journals it built from the file.
//  F3  revisions are numbered without holes (a line is written only when a revision closes): a line whose revision is
//      past the next one means lines were lost — the journal does not know the revisions from the hole until its next
//      reset (KnownAt false: the replay says missing, never an old value).
//  F6  KeepRevs > 0 (the game's live journals and the writer's mirror) keeps only the history the open windows can ask
//      for: a key's values older than Rev - KeepRevs are dropped as it changes again (the last one before stays), and
//      revisions before that are not known any more.
// S0 formal run: in the replay (KeepRevs 0) a reset ends a stretch of known revisions instead of forgetting it — an
//      agent turned off and on in a play (a reset line) made its 26 earlier scenes journal-gap(mem/state).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AIJournal
{
    public const int Version = 1;
    private struct NowEntry
    {
        public long Rev;
        public string Val;
        public NowEntry(long rev, string val) { Rev = rev; Val = val; }
    }

    // per key: its values in revision order (a removal is a null value)
    readonly Dictionary<string, List<KeyValuePair<long, string>>> _hist = new Dictionary<string, List<KeyValuePair<long, string>>>(StringComparer.Ordinal);
    readonly Dictionary<string, NowEntry> _now = new Dictionary<string, NowEntry>(StringComparer.Ordinal);
    // Keys of history per field (text before first '|') maintained for KeepRevs == 0 replay lookups.
    readonly Dictionary<string, List<string>> _byField = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    public long Rev { get; private set; }
    /// <summary>The revision this journal started at (a reset): values before it are unknown.</summary>
    public long Base { get; private set; } = -1;
    /// <summary>F3: the first revision lost lines may have touched (-1: none); unknown from there until the next reset.</summary>
    public long GapFrom { get; private set; } = -1;
    /// <summary>F6: how many revisions of history to keep (0: all, the replay).</summary>
    public long KeepRevs;
    // F9: the content hash now and at the end of each revision
    ulong _hash;
    readonly List<KeyValuePair<long, ulong>> _hashAt = new List<KeyValuePair<long, ulong>>();
    public ulong ContentHash => _hash;
    public long HistoryEntries { get; private set; }
    long _lastPruneRev = -1;
    List<string> _pruneKeys;

    /// <summary>FNV-1a 64 over the UTF-16 code units of key, U+0001, value: the same on every runtime.</summary>
    public static ulong EntryHash(string key, string value)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in key) { h ^= c; h *= 1099511628211UL; }
        h ^= 1; h *= 1099511628211UL;
        foreach (char c in value) { h ^= c; h *= 1099511628211UL; }
        return h;
    }
    public static string HashText(ulong h) => h.ToString("x16", CultureInfo.InvariantCulture);

    void NoteHash(long rev)
    {
        if (_hashAt.Count > 0 && _hashAt[_hashAt.Count - 1].Key == rev) _hashAt[_hashAt.Count - 1] = new KeyValuePair<long, ulong>(rev, _hash);
        else _hashAt.Add(new KeyValuePair<long, ulong>(rev, _hash));
        if (KeepRevs > 0 && _hashAt.Count > 2 * KeepRevs + 8) _hashAt.RemoveRange(0, _hashAt.Count - (int)KeepRevs - 1);
    }

    /// <summary>The content hash at the end of rev; false when the journal does not know rev.</summary>
    public bool HashAt(long rev, out ulong h)
    {
        h = 0;
        if (!KnownAt(rev)) return false;
        int lo = 0, hi = _hashAt.Count - 1, found = -1;
        while (lo <= hi) { int mid = (lo + hi) >> 1; if (_hashAt[mid].Key <= rev) { found = mid; lo = mid + 1; } else hi = mid - 1; }
        if (found < 0) return false;
        h = _hashAt[found].Value;
        return true;
    }

    /// <summary>F3: lines were lost; nothing is known from revision from on until a reset.</summary>
    public void MarkGap(long from) { if (GapFrom < 0 || from < GapFrom) GapFrom = from; }

    /// <summary>The oldest revision the kept history still answers (F6).</summary>
    public long MinKnown => KeepRevs > 0 ? Math.Max(Base, Rev - KeepRevs) : Base;
    public int Count => _now.Count;

    // S0 formal run: the revisions known before each reset (the replay keeps all history, KeepRevs 0): a reset ends the
    // journal's current stretch, it does not unlearn it — a scene before an agent's /ai off and on still replays
    readonly List<KeyValuePair<long, long>> _before = new List<KeyValuePair<long, long>>();

    /// <summary>Starts again (a new world or a resync): every key is gone from rev on.</summary>
    public void Reset(long rev)
    {
        if (KeepRevs > 0) { _hist.Clear(); _byField.Clear(); HistoryEntries = 0; _lastPruneRev = -1; }   // F6: the live side never asks before its reset
        else
        {
            if (Base >= 0)
            {
                // the stretch [Base, its last known revision] stays known: up to the revision before this reset and
                // before a hole the stretch had (F3)
                long to = Math.Min(Rev, rev - 1);
                if (GapFrom >= 0) to = Math.Min(to, GapFrom - 1);
                if (to >= Base) _before.Add(new KeyValuePair<long, long>(Base, to));
            }
            foreach (var kv in _hist) { kv.Value.Add(new KeyValuePair<long, string>(rev, null)); HistoryEntries++; }
        }
        _now.Clear();
        Rev = rev; Base = rev; GapFrom = -1;
        _hash = 0; NoteHash(rev);
    }

    void MaybePrune(long rev)
    {
        if (_lastPruneRev < 0) { _lastPruneRev = rev; return; }
        if (rev - _lastPruneRev < KeepRevs) return;
        _lastPruneRev = rev;
        if (_hist.Count == 0) return;
        long cut = rev - KeepRevs;
        if (_pruneKeys == null) _pruneKeys = new List<string>();
        foreach (var kv in _hist)
        {
            var h = kv.Value;
            if (h.Count == 0 || h[h.Count - 1].Key <= cut)
            {
                _pruneKeys.Add(kv.Key);
                HistoryEntries -= h.Count;
                continue;
            }
            if (h.Count > 2)
            {
                int drop = 0;
                while (drop + 1 < h.Count && h[drop + 1].Key <= cut) drop++;
                if (drop > 0) { h.RemoveRange(0, drop); HistoryEntries -= drop; }
            }
        }
        for (int i = 0; i < _pruneKeys.Count; i++) _hist.Remove(_pruneKeys[i]);
        _pruneKeys.Clear();
    }

    /// <summary>Sets (value) or removes (null) a key at rev (rev ≥ the last one). Returns false when nothing changed.</summary>
    public bool Apply(long rev, string key, string value)
    {
        if (rev < Rev) throw new ArgumentException("journal: revision " + rev + " before " + Rev);
        Rev = rev;
        if (Base < 0) Base = rev;
        if (KeepRevs > 0) MaybePrune(rev);
        bool hadNow = _now.TryGetValue(key, out var cur);
        string curVal = hadNow ? cur.Val : null;
        if (curVal == value) { NoteHash(rev); return false; }
        if (KeepRevs > 0)
        {
            if (!_hist.TryGetValue(key, out var h))
            {
                if (!hadNow)
                {
                    _hash ^= EntryHash(key, value);
                    _now[key] = new NowEntry(rev, value);
                    NoteHash(rev);
                    return true;
                }
                if (cur.Rev == rev)
                {
                    _hash ^= EntryHash(key, curVal);
                    if (value != null)
                    {
                        _hash ^= EntryHash(key, value);
                        _now[key] = new NowEntry(rev, value);
                    }
                    else
                    {
                        _now.Remove(key);
                    }
                    NoteHash(rev);
                    return true;
                }
                _hist[key] = h = new List<KeyValuePair<long, string>>(2)
                {
                    new KeyValuePair<long, string>(cur.Rev, curVal),
                    new KeyValuePair<long, string>(rev, value),
                };
                HistoryEntries += 2;
            }
            else
            {
                if (h.Count > 0 && h[h.Count - 1].Key == rev) h[h.Count - 1] = new KeyValuePair<long, string>(rev, value);
                else { h.Add(new KeyValuePair<long, string>(rev, value)); HistoryEntries++; }
            }
            if (h.Count > 2)
            {
                // Drop values older than the kept window (the last one at or before the cut stays).
                long cut = rev - KeepRevs; int drop = 0;
                while (drop + 1 < h.Count && h[drop + 1].Key <= cut) drop++;
                if (drop > 0) { h.RemoveRange(0, drop); HistoryEntries -= drop; }
            }
        }
        else
        {
            if (!_hist.TryGetValue(key, out var h))
            {
                _hist[key] = h = new List<KeyValuePair<long, string>>(1);
                int bar = key.IndexOf('|');
                if (bar >= 0)
                {
                    string field = key.Substring(0, bar);
                    if (!_byField.TryGetValue(field, out var keys)) _byField[field] = keys = new List<string>();
                    keys.Add(key);
                }
            }
            if (h.Count > 0 && h[h.Count - 1].Key == rev) h[h.Count - 1] = new KeyValuePair<long, string>(rev, value);
            else { h.Add(new KeyValuePair<long, string>(rev, value)); HistoryEntries++; }
        }
        if (curVal != null) _hash ^= EntryHash(key, curVal);
        if (value != null) _hash ^= EntryHash(key, value);
        if (value == null) _now.Remove(key); else _now[key] = new NowEntry(rev, value);
        NoteHash(rev);
        return true;
    }

    public string Current(string key) => _now.TryGetValue(key, out var v) ? v.Val : null;
    public bool Has(string key) => _now.ContainsKey(key);

    /// <summary>The value at the end of rev (null: absent then); KnownAt says whether the journal covers rev at all.</summary>
    public string At(string key, long rev)
    {
        if (_hist.TryGetValue(key, out var h))
        {
            // the last change at or before rev (binary search over the revisions)
            int lo = 0, hi = h.Count - 1, found = -1;
            while (lo <= hi) { int mid = (lo + hi) >> 1; if (h[mid].Key <= rev) { found = mid; lo = mid + 1; } else hi = mid - 1; }
            return found < 0 ? null : h[found].Value;
        }
        if (_now.TryGetValue(key, out var cur) && cur.Rev <= rev) return cur.Val;
        return null;
    }

    public bool KnownAt(long rev)
    {
        if (Base >= 0 && rev >= MinKnown && rev <= Rev && (GapFrom < 0 || rev < GapFrom)) return true;
        foreach (var s in _before) if (rev >= s.Key && rev <= s.Value) return true;   // a stretch before a reset (replay)
        return false;
    }

    /// <summary>The current keys (no order; the caller must not change the journal while it walks them).</summary>
    public IEnumerable<string> Keys => _now.Keys;

    /// <summary>The current entries whose key starts with prefix (ordinal order).</summary>
    public List<KeyValuePair<string, string>> Entries(string prefix = "")
    {
        var l = new List<KeyValuePair<string, string>>();
        foreach (var kv in _now)
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                l.Add(new KeyValuePair<string, string>(kv.Key, kv.Value.Val));
        l.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return l;
    }

    /// <summary>The entries at the end of rev whose key starts with prefix (ordinal order).</summary>
    public List<KeyValuePair<string, string>> EntriesAt(long rev, string prefix = "")
    {
        var l = new List<KeyValuePair<string, string>>();
        if (KeepRevs == 0)
        {
            int bar = prefix.IndexOf('|');
            if (bar >= 0 && bar == prefix.Length - 1)
            {
                if (_byField.TryGetValue(prefix.Substring(0, bar), out var keys))
                    foreach (var k in keys)
                    {
                        string v = At(k, rev);
                        if (v != null) l.Add(new KeyValuePair<string, string>(k, v));
                    }
            }
            else
                foreach (var kv in _hist)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    string v = At(kv.Key, rev);
                    if (v != null) l.Add(new KeyValuePair<string, string>(kv.Key, v));
                }
        }
        else
        {
            foreach (var kv in _hist)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string v = At(kv.Key, rev);
                if (v != null) l.Add(new KeyValuePair<string, string>(kv.Key, v));
            }
            foreach (var kv in _now)
            {
                if (kv.Value.Rev > rev || _hist.ContainsKey(kv.Key)) continue;
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                l.Add(new KeyValuePair<string, string>(kv.Key, kv.Value.Val));
            }
        }
        l.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        return l;
    }

    /// <summary>SHA-256 of "key\u0001value\u0002" over the entries (ordinal key order).</summary>
    public static string Hash(IEnumerable<KeyValuePair<string, string>> sortedEntries)
    {
        var sb = new StringBuilder();
        foreach (var kv in sortedEntries) sb.Append(kv.Key).Append('\u0001').Append(kv.Value).Append('\u0002');
        return AIScene.Sha256(sb.ToString());
    }

    // ---- the play file lines

    /// <summary>One revision of a journal: kind "mem" (agent) or "tile" (agent ""), changes (key, value | null).</summary>
    public sealed class Line
    {
        public string Kind = "", Agent = "";
        public long Rev;
        public bool Reset;
        public readonly List<KeyValuePair<string, string>> Changes = new List<KeyValuePair<string, string>>();

        public string ToJson()
        {
            var sb = new StringBuilder(64 + Changes.Count * 24);
            sb.Append("{\"j\":"); AISceneJson.Str(sb, Kind);
            if (Agent != "") { sb.Append(",\"a\":"); AISceneJson.Str(sb, Agent); }
            sb.Append(",\"v\":").Append(Version.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"rev\":"); AISceneJson.Num(sb, Rev);
            if (Reset) sb.Append(",\"reset\":true");
            sb.Append(",\"ch\":[");
            for (int i = 0; i < Changes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('['); AISceneJson.Str(sb, Changes[i].Key); sb.Append(',');
                if (Changes[i].Value == null) sb.Append("null"); else AISceneJson.Str(sb, Changes[i].Value);
                sb.Append(']');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static Line FromJson(Dictionary<string, object> o)
        {
            int v = AISceneJson.GetI(o, "v", 1);
            if (v > Version) throw new FormatException("journal: version " + v + " is newer than this code (" + Version + ")");
            var l = new Line { Kind = AISceneJson.GetS(o, "j"), Agent = AISceneJson.GetS(o, "a"), Rev = AISceneJson.GetL(o, "rev"), Reset = AISceneJson.GetB(o, "reset") };
            var ch = AISceneJson.GetA(o, "ch");
            if (ch != null)
                foreach (var x in ch)
                    if (x is List<object> p && p.Count == 2) l.Changes.Add(new KeyValuePair<string, string>(p[0] as string ?? "", p[1] as string));
            return l;
        }

        /// <summary>Applies this line to a journal.</summary>
        public void ApplyTo(AIJournal j)
        {
            // F3: a lost line before this one (a hole in the numbers), or a journal that did not start with a reset
            if (!Reset && (j.Base < 0 || Rev > j.Rev + 1)) j.MarkGap(j.Base < 0 ? Rev : j.Rev + 1);
            if (Reset) j.Reset(Rev);
            foreach (var c in Changes) j.Apply(Rev, c.Key, c.Value);
            if (Changes.Count == 0 && !Reset && Rev > j.Rev) j.Apply(Rev, "\u0000rev", null);   // an empty revision still moves the counter
        }
    }
}

/// <summary>
/// The journals of one play as the replay sees them (built line by line from the play file, AIScenePlay): the tile
/// journal of the world and one memory journal per agent, plus the calculation records by id.
/// </summary>
public sealed class AIJournals
{
    public readonly AIJournal Tiles = new AIJournal();
    /// <summary>The S fields' defaults ("s:<field>" → text; {"j":"sdef"}): a scene leaves out a field equal to its default.</summary>
    public readonly AIJournal SDef = new AIJournal();
    public readonly Dictionary<string, AIJournal> Mem = new Dictionary<string, AIJournal>(StringComparer.Ordinal);
    /// <summary>The S fields per agent (kind "state", key "s:<field>"): a scene names its observation's revision (W.stateRev).</summary>
    public readonly Dictionary<string, AIJournal> State = new Dictionary<string, AIJournal>(StringComparer.Ordinal);
    public readonly Dictionary<string, AICalcRecord> Calcs = new Dictionary<string, AICalcRecord>(StringComparer.Ordinal);
    public long Lines;
    long _keep;
    /// <summary>F6: the history every journal of this set keeps (0: all — the replay; the game's writer mirror keeps its window).</summary>
    public long KeepRevs { get => _keep; set { _keep = value; Tiles.KeepRevs = value; foreach (var j in Mem.Values) j.KeepRevs = value; foreach (var j in State.Values) j.KeepRevs = value; } }

    public AIJournal MemOf(string agent)
    {
        if (!Mem.TryGetValue(agent ?? "", out var j)) Mem[agent ?? ""] = j = new AIJournal { KeepRevs = _keep };
        return j;
    }

    public AIJournal StateOf(string agent)
    {
        if (!State.TryGetValue(agent ?? "", out var j)) State[agent ?? ""] = j = new AIJournal { KeepRevs = _keep };
        return j;
    }

    public void Apply(AIJournal.Line l)
    {
        Lines++;
        if (l.Kind == "tile") l.ApplyTo(Tiles);
        else if (l.Kind == "mem") l.ApplyTo(MemOf(l.Agent));
        else if (l.Kind == "state") l.ApplyTo(StateOf(l.Agent));
        else if (l.Kind == "sdef") foreach (var c in l.Changes) SDef.Apply(SDef.Rev, c.Key, c.Value);
    }
}

/// <summary>Current-value-only mirror for scene file headers (tiles, mem, state, and recent calculation records without per-key history).</summary>
public sealed class AIJournalMirror
{
    public sealed class Table
    {
        readonly Dictionary<string, string> _now = new Dictionary<string, string>(StringComparer.Ordinal);
        public long Rev { get; private set; }
        public long Base { get; private set; } = -1;
        public int Count => _now.Count;

        public void Apply(AIJournal.Line l)
        {
            if (l.Reset)
            {
                _now.Clear();
                Rev = l.Rev;
                Base = l.Rev;
            }
            for (int i = 0; i < l.Changes.Count; i++)
            {
                if (l.Rev < Rev) throw new ArgumentException("journal: revision " + l.Rev + " before " + Rev);
                Rev = l.Rev;
                if (Base < 0) Base = l.Rev;
                var c = l.Changes[i];
                if (c.Value == null) _now.Remove(c.Key);
                else _now[c.Key] = c.Value;
            }
            if (l.Changes.Count == 0 && !l.Reset && l.Rev > Rev)
            {
                Rev = l.Rev;
                if (Base < 0) Base = l.Rev;
            }
        }

        public List<KeyValuePair<string, string>> Entries()
        {
            var l = new List<KeyValuePair<string, string>>(_now.Count);
            foreach (var kv in _now) l.Add(kv);
            l.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            return l;
        }
    }

    public readonly Table Tiles = new Table();
    public readonly Dictionary<string, Table> Mem = new Dictionary<string, Table>(StringComparer.Ordinal);
    public readonly Dictionary<string, Table> State = new Dictionary<string, Table>(StringComparer.Ordinal);
    public readonly Dictionary<string, AICalcRecord> Calcs = new Dictionary<string, AICalcRecord>(StringComparer.Ordinal);

    Table MemOf(string agent)
    {
        string k = agent ?? "";
        if (!Mem.TryGetValue(k, out var t)) Mem[k] = t = new Table();
        return t;
    }

    Table StateOf(string agent)
    {
        string k = agent ?? "";
        if (!State.TryGetValue(k, out var t)) State[k] = t = new Table();
        return t;
    }

    public void Apply(AIJournal.Line l)
    {
        if (l.Kind == "tile") Tiles.Apply(l);
        else if (l.Kind == "mem") MemOf(l.Agent).Apply(l);
        else if (l.Kind == "state") StateOf(l.Agent).Apply(l);
    }
}
