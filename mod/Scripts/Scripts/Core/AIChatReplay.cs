// 기억 SQLite B11 검수 중요-1 (HEAD 2026-11-24; design work/2026-11/2026-11-24-B묶음6-LINKS-DB/review.md): a line of the world
// chat file (chat.jsonl, written by AIChatFile) as an utterance the way the bridge's file path reads it — shared by the attach snapshot's
// talk part (AIMemApply.Talk: the lines written before the database had them) and the core-tests replay (MemDbReplay).
// Who heard it is the bridge's time line rule (memderive.mjs heardRow, the small fix's D2): a member whose play then (plays,
// else play when play_of is it) agrees with its own events.jsonl time line. Unity-free (Core).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

public static class AIChatReplay
{
    private static object Get(object o, string k) => o is Dictionary<string, object> d && d.TryGetValue(k, out var v) ? v : null;
    private static List<object> Arr(object o, string k) => Get(o, k) as List<object> ?? new List<object>();
    private static long L(object v) => v is double d ? (long)d : v is string s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0;
    private static string Str(object v) => v as string;
    private static double D(object v, double dflt = -1) => v is double d ? d : dflt;
    private static double Num(object v) { double n = v is double d ? d : v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) ? p : v is bool b ? (b ? 1 : 0) : 0; return double.IsNaN(n) ? 0 : n; }

    // the member's event files as the bridge's MemIndex.refresh reads them: events-*.jsonl sorted by name (ordinal), then events.jsonl
    public static List<string> EventFiles(string dir)
    {
        var l = Directory.Exists(dir) ? Directory.GetFiles(dir, "events-*.jsonl").Where(f => Regex.IsMatch(Path.GetFileName(f), @"^events-.*.jsonl$")).OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList() : new List<string>();
        string main = Path.Combine(dir, "events.jsonl");
        if (File.Exists(main)) l.Add(main);
        return l;
    }

    // the lines of a file another thread may be appending to (the game's record writer): read shared; a missing file: none
    public static IEnumerable<string> SharedLines(string path)
    {
        foreach (var (line, _) in SharedLinesUpTo(path, long.MaxValue)) yield return line;
    }

    // B11 재검수 (HEAD 2026-11-24): the lines of the first `limit` bytes only — each whole line ending ("\n") inside them, with its
    // number in the file (0 = the first, as the bridge splits the file on "\n"; a "\r" before it and the first line's BOM taken
    // off, as File.ReadLines and the bridge do). The attach snapshot's talk part reads up to the file's size at the attach: what
    // is appended after it is the live path's (W9).
    // chatinc (memsql 읽기 기본 켬 준비 2.3, HEAD 2026-11-25): from `start` (0, or a line's start: just after a "\n") and the
    // number `startLine` that line has — the talk part's cursor. (0, 0): the file from its beginning, as before
    public static IEnumerable<(string line, int n)> SharedLinesUpTo(string path, long limit, long start = 0, int startLine = 0)
    {
        foreach (var s in SharedLineSpans(path, limit, start, startLine)) yield return (s.Line, s.N);
    }

    // chatinc: one whole line as SharedLinesUpTo reads it, with where it ends (End: the byte just after its "\n") and its bytes
    // as written (Raw: the "\n" left out; a "\r" and the first line's BOM kept) — the talk part's cursor and its check (TailBefore)
    public struct LineSpan { public string Line; public int N; public long End; public byte[] Raw; }

    public static IEnumerable<LineSpan> SharedLineSpans(string path, long limit, long start = 0, int startLine = 0)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path) || limit <= start || start < 0) yield break;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (start > 0) fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[1 << 16]; var acc = new MemoryStream(); long pos = start; int n = startLine; bool first = start == 0;
            while (pos < limit)
            {
                int got = fs.Read(buf, 0, (int)Math.Min(buf.Length, limit - pos));
                if (got <= 0) break;
                int from = 0;
                for (int i = 0; i < got; i++)
                {
                    if (buf[i] != (byte)'\n') continue;
                    acc.Write(buf, from, i - from); from = i + 1;
                    var bytes = acc.ToArray(); acc.SetLength(0);
                    int off = first && bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0; first = false;
                    int len = bytes.Length - off; if (len > 0 && bytes[off + len - 1] == (byte)'\r') len--;
                    yield return new LineSpan { Line = System.Text.Encoding.UTF8.GetString(bytes, off, len), N = n++, End = pos + i + 1, Raw = bytes };
                }
                acc.Write(buf, from, got - from);
                pos += got;
            }
        }
    }

    // chatinc: the cursor's check window — the bytes of the whole line that ends just before `end` (its "\n" at end - 1; the "\n"
    // left out), its last TailMax bytes when it is longer (review-chatinc 중요-1: a line past 64 KB is checked by its end, never
    // "changed" for being long — a chunk ending on it would else be read again for ever); null when the byte at end - 1 is not
    // a "\n" (the file changed under the cursor) or the file cannot be read. end 0: empty (nothing before the cursor).
    // TailWindow: the same window of a line's bytes as read (LineSpan.Raw)
    public const int TailMax = 1 << 16;
    public static byte[] TailBefore(string path, long end)
    {
        if (end <= 0) return new byte[0];
        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length < end) return null;
                long from = Math.Max(0, end - 1 - TailMax);
                var b = new byte[end - from];
                fs.Seek(from, SeekOrigin.Begin);
                int got = 0; while (got < b.Length) { int k = fs.Read(b, got, b.Length - got); if (k <= 0) return null; got += k; }
                if (b[b.Length - 1] != (byte)'\n') return null;
                int i = b.Length - 2; while (i >= 0 && b[i] != (byte)'\n') i--;
                var line = new byte[b.Length - 2 - i]; Array.Copy(b, i + 1, line, 0, line.Length);
                return line;
            }
        }
        catch { return null; }
    }

    public static byte[] TailWindow(byte[] raw)
    {
        if (raw == null) return new byte[0];
        if (raw.Length <= TailMax) return raw;
        var w = new byte[TailMax]; Array.Copy(raw, raw.Length - TailMax, w, 0, TailMax);
        return w;
    }

    // FNV-1a 64 (the batch hash's, AIMemBatch.Hash) of a line's bytes, as 16 hex digits
    public static string LineHash(byte[] b)
    {
        ulong h = 14695981039346656037UL;
        foreach (var x in b) { h ^= x; h *= 1099511628211UL; }
        return h.ToString("x16");
    }

    // A member's time line as the bridge's FileStore keeps it (memstore.mjs MemIndex.add, timeline()): its events lines that
    // parse with a numeric id, the first of an id only, the join-end ones left out (session_end; an order closed by the join's
    // end), t = +t || 0, play = +play || 0, an old meal line (eat with d.play0 in (0, play]) late; then those with t > 0 and not
    // late, in t order (stable: the file's order on a tie)
    public static List<(double t, double play)> TimeLine(List<string> eventFiles)
    {
        var rows = new List<(double t, double play)>();
        var ids = new HashSet<double>();
        foreach (var line in eventFiles.SelectMany(SharedLines))
        {
            object e; try { e = AIMemRules.Js.Parse(line); } catch { continue; }
            if (!(e is Dictionary<string, object>)) continue;
            string kind = Str(Get(e, "kind")); var d = Get(e, "d");
            bool joinEnd = kind == "session_end" || (kind == "order" && d != null && (Str(Get(d, "trigger")) == "session_end" || Str(Get(d, "now")) == "접속끝"));
            if (joinEnd || !(Get(e, "id") is double id) || !ids.Add(id)) continue;
            double t = Num(Get(e, "t")), play = Num(Get(e, "play"));
            bool late = false;
            if (kind == "eat") { double p0 = Num(Get(d, "play0")); if (p0 > 0 && p0 <= play) { play = p0; late = true; } }
            if (t > 0 && !late) rows.Add((t, play));
        }
        return rows.Select((r, i) => (r, i)).OrderBy(x => x.r.t).ThenBy(x => x.i).Select(x => x.r).ToList();
    }

    // chatinc (memsql 읽기 기본 켬 준비 2.5): a member's time line read once for each state of its event files (their names,
    // sizes and write times) — the talk part's chunks of one attach read the events once; a file grown since: read again.
    // On the writer thread (AIMemDb's own). Reads: how often event files were read (every cache, the tests)
    public sealed class TimeLineCache
    {
        private readonly Dictionary<string, (string key, List<(double t, double play)> tl)> _m = new Dictionary<string, (string, List<(double, double)>)>(StringComparer.Ordinal);
        private static int _reads;
        public static int Reads => System.Threading.Volatile.Read(ref _reads);
        public List<(double t, double play)> Get(string dir)
        {
            var files = EventFiles(dir);
            var sb = new System.Text.StringBuilder();
            foreach (var f in files) { var fi = new FileInfo(f); sb.Append(f).Append('|').Append(fi.Length.ToString(CultureInfo.InvariantCulture)).Append('|').Append(fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n'); }
            string key = sb.ToString();
            if (_m.TryGetValue(dir, out var c) && c.key == key) return c.tl;
            var tl = TimeLine(files);
            System.Threading.Interlocked.Increment(ref _reads);
            _m[dir] = (key, tl);
            return tl;
        }
    }

    // W9 (N1) and the B13 fix: a member's play clock runs — in the world (AIExperience.Tick holds it; /ai off, a leave clear it)
    // and its body not held (/ai hold: AIBody.HeldTick skips the planner, so AIExperience.Tick and the play clock stop). Only a
    // member whose clock runs is in a live line's audience (AIExperience.ChatExtra -> ChatFileExtra.Live): the file's time line
    // rule (HeardPresent) calls a stopped clock away, so a held member is not there for the line, as a turned-off one
    public static bool ClockRuns(bool inWorld, bool held) => inWorld && !held;

    // heardRow's present (memderive.mjs; HEARD_SLACK_S 60, HEARD_SLACK_SHARE 0.25): pm known, t > 0, an event at or before t (b:
    // the last; a: the first after) and |pm - (b.play + t - b.t)| <= max(60, 0.25 (t - b.t)) and, with a, pm <= a.play + 60
    public static bool HeardPresent(List<(double t, double play)> tl, double t, double? pm)
    {
        if (pm == null || !(t > 0) || tl == null) return false;
        int lo = 0, hi = tl.Count;
        while (lo < hi) { int m = (lo + hi) >> 1; if (tl[m].t <= t) lo = m + 1; else hi = m; }
        if (lo == 0) return false;
        var b = tl[lo - 1];
        double exp = b.play + (t - b.t), slack = Math.Max(60, 0.25 * (t - b.t));
        return Math.Abs(pm.Value - exp) <= slack && (lo >= tl.Count || pm.Value <= tl[lo].play + 60);
    }

    // One chat file line -> its utterance (null: not a line the bridge reads — no JSON, no id, another role), line_json the line
    // itself, the text as written (cut already), the audience: the members `attached` gives whose time line (timeline) says they
    // were there. A line of no role (v1) is read as the bridge reads it (host / member by from_id). live: the members put in the
    // audience.
    // liveState (B13 fix, core-tests scene replay): (line id, member) -> (in the world, held) as the game had them when the line was
    // written; given (non-null), the audience is the live W9 one (ClockRuns) in place of the time line rule
    public static AIMemUtterance FromFileLine(string line, Func<string, bool> attached, Func<string, List<(double t, double play)>> timeline, out List<string> live,
        Func<string, string, (bool inWorld, bool held)?> liveState = null)
    {
        live = new List<string>();
        if (string.IsNullOrWhiteSpace(line)) return null;
        object c; try { c = AIMemRules.Js.Parse(line); } catch { return null; }
        string id = Str(Get(c, "id")), role = Str(Get(c, "role"));
        if (role == null) role = Str(Get(c, "from_id")) == "host" ? "host" : "member";
        if (role != "host" && role != "member" && role != "notice") return null;
        var to = Arr(c, "to").Select(x => x as string).ToList();
        string text = Str(Get(c, "text")) ?? "";
        int[] tile = Get(c, "tile") is List<object> t && t.Count == 2 ? new[] { (int)L(t[0]), (int)L(t[1]) } : null;
        var plays = new List<KeyValuePair<string, double>>(); var here = new List<string>();
        if (Get(c, "plays") is Dictionary<string, object> pd)
            foreach (var p in pd)
            {
                plays.Add(new KeyValuePair<string, double>(p.Key, D(p.Value)));
                if (attached == null || !attached(p.Key)) continue;
                double? pm = p.Value is double v && v >= 0 ? v : Str(Get(c, "play_of")) == p.Key && D(Get(c, "play")) >= 0 ? D(Get(c, "play")) : (double?)null;
                var ls = liveState?.Invoke(id, p.Key);
                if (ls != null ? ClockRuns(ls.Value.inWorld, ls.Value.held) : HeardPresent(timeline?.Invoke(p.Key), D(Get(c, "t"), 0), pm)) here.Add(p.Key);
            }
        var names = Arr(c, "to_names").Select(n => n as string).ToList();
        // the text as the file has it (cut already: cut when it ends as AIChatFile.TextOf cuts)
        var u = Utterance(id, role, Str(Get(c, "notice_kind")), (int)L(Get(c, "seq")), Str(Get(c, "from_id")), Str(Get(c, "from")), to, Get(c, "to_all") is bool b && b,
            text, Regex.IsMatch(text, @"…\(\d+자 생략\)$"), L(Get(c, "t")), tile, plays, here, i => { int k = to.IndexOf(i); return k >= 0 && k < names.Count ? names[k] : i; },
            attached ?? (_ => false), out _, out _, null, line);
        if (u == null) return null;
        live = here;
        return u;
    }

    // The utterance of one chat line (AIChatFile.ToUtterance gives the live one's values; FromFileLine a file line's): the id's
    // session and the talk's seq ("<sess>.<seq>"), the names it was to (JSON array; null: none), the speaker's tile, and its
    // audience — each member of plays that is attached (else counted notAttached) and in live (else notRunning): said = the
    // member's own line (role member), addressed = named / to all (never on a notice), present otherwise. (B11: in Core with no
    // other file than the memory batch types — the writer's set, Tools/core-tests/monocheck/memdb.rsp)
    public static AIMemUtterance Utterance(string id, string role, string noticeKind, int seqNum, string fromId, string from, List<string> to, bool toAll, string text, bool cut, long unix,
        int[] tile, List<KeyValuePair<string, double>> plays, List<string> live, Func<string, string> nameOf, Func<string, bool> attached,
        out int notAttached, out int notRunning, List<string> notAttachedIds = null, string lineJson = null)
    {
        notAttached = 0; notRunning = 0;
        if (string.IsNullOrEmpty(id)) return null;
        int dot = id.IndexOf('.');
        string sess = dot > 0 ? id.Substring(0, dot) : null;
        long seq = seqNum > 0 && id == sess + "." + seqNum.ToString(CultureInfo.InvariantCulture) ? seqNum : 0;   // a line of the talk ("<sess>.<seq>")
        to = to ?? new List<string>();
        var names = new List<string>(to.Count);
        foreach (var x in to) names.Add(nameOf != null ? nameOf(x) : x);
        var u = new AIMemUtterance
        {
            UtteranceId = id, Space = "world", From = from, To = names.Count > 0 ? AIMemJson.Arr(names) : null, Role = role, Text = text ?? "", Cut = cut, AtUtc = unix,
            SrcSession = sess, SrcSeq = seq, NoticeKind = role == "notice" ? noticeKind ?? "" : null, LineJson = lineJson,
        };
        if (tile != null && tile.Length == 2) { u.HasTile = true; u.X = tile[0]; u.Y = tile[1]; }
        if (plays != null)
            foreach (var p in plays)
            {
                if (string.IsNullOrEmpty(p.Key)) continue;
                if (attached == null || !attached(p.Key)) { notAttached++; notAttachedIds?.Add(p.Key); continue; }
                if (live == null || !live.Contains(p.Key)) { notRunning++; continue; }
                string rel = role == "member" && fromId == p.Key ? "said"
                    : role != "notice" && (toAll || to.Contains(p.Key)) ? "addressed" : "present";
                u.Audience.Add(new AIMemUtterance.Hearer { Member = p.Key, Relation = rel, Play = p.Value });
            }
        return u;
    }
}
