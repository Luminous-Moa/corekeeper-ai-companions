// AIDownLog — in-memory per-character deaths.log store with structured entries and legacy disk compatibility.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

public sealed class DownEntry
{
    public long Id;
    public bool IsReportable;
    public string RawLine = "";
    public string ReportLine = "";
    public bool HasExactUnix;
    public long Unix;
    public long TimelineSeq;
    public string WallText = "";
    public string DisplayWallToken = "";
    public bool HasWall;
    public DateTime WallTime;
    public bool HasSpot;
    public double X, Z;
    public string SpotXText = "";
    public string SpotZText = "";
    public string CauseText = "";
    public string Killer = "";
    public string GoalText = "";
    public List<string> Enemies = new List<string>();
}

public sealed class BuiltDown
{
    public DownEntry Entry;
    public DownCauseFact CauseFact;
    public string VitalsLogLine = "";
    public string ChatLine = "";
    public string DiskLine = "";
    public string InfoCause = "";
    public string GoalText = "";
    public List<string> Seen = new List<string>();
}

public sealed class AIDownLog
{
    public const string FileName = "deaths.log";
    public const long MinUnixSeconds = 0L;
    public const long MaxUnixSeconds = 253402300799L;
    private static readonly Regex ExactUnixRx = new Regex(@"; running skill: .*?; goal: .*?; last choices: \[[^\]\r\n]*\]; unix: (\d+)$", RegexOptions.CultureInvariant);
    private static readonly Regex SeenEnemyRx = new Regex(@"([A-Za-z]\w*) [\d.]+ hp-?\d+", RegexOptions.CultureInvariant);
    private static readonly Regex WordRx = new Regex(@"^\w+$", RegexOptions.CultureInvariant);

    public static bool IsValidUnixSeconds(long unix) => unix >= MinUnixSeconds && unix <= MaxUnixSeconds;

    private static bool HasSingleDownMarker(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        int first = s.IndexOf(" DOWN #", StringComparison.Ordinal);
        if (first < 0) return false;
        return s.IndexOf(" DOWN #", first + 7, StringComparison.Ordinal) < 0;
    }

    public readonly string Path;
    private readonly List<string> _lines = new List<string>();
    private readonly List<DownEntry> _entries = new List<DownEntry>();
    private long _entrySeq;
    private bool _open;
    private bool _cr;
    private Dictionary<string, int> _counts;

    public long Bytes { get; private set; }
    public int Count => _lines.Count;
    public IReadOnlyList<string> Lines => _lines;
    public bool Loaded { get; private set; }
    private readonly List<string> _sinceFail = new List<string>();
    private AIRecordWriter _writer;
    private long _lastSeq;

    public AIDownLog(string path) { Path = path; }

    public static AIDownLog Load(string path, Func<string, byte[]> read)
    {
        var log = new AIDownLog(path);
        log.FillFrom(read?.Invoke(path));
        return log;
    }

    public static AIDownLog LoadOrEmpty(string path, Func<string, byte[]> read, out Exception err)
    {
        err = null;
        try { return Load(path, read); }
        catch (Exception e) { err = e; return new AIDownLog(path); }
    }

    public bool TryReload(Func<string, byte[]> read, out Exception err)
    {
        err = null;
        if (Loaded) return true;
        if (string.IsNullOrEmpty(Path)) return false;
        if (_writer != null && !_writer.IsDone(_lastSeq)) return false;
        byte[] b;
        try { b = read?.Invoke(Path); }
        catch (Exception e) { err = e; return false; }
        var fresh = new AIDownLog(Path);
        fresh.FillFrom(b);
        string fileText = string.Join("\n", fresh._lines);
        foreach (string t in _sinceFail)
        {
            var one = new AIDownLog(null); one.Feed(t);
            string body = string.Join("\n", one._lines);
            if (body.Length > 0 && fileText.Contains(body)) continue;
            if (fresh._open) { fresh._open = false; fresh._cr = false; }
            fresh.Feed(t); fresh.Bytes += AIRecordWriter.Utf8.GetByteCount(t);
        }
        var live = new List<DownEntry>();
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e != null && e.TimelineSeq > 0) live.Add(e);
        }
        if (live.Count > 0)
        {
            var matched = new bool[live.Count];
            for (int i = 0; i < fresh._entries.Count; i++)
            {
                var fe = fresh._entries[i];
                if (fe == null) continue;
                int hit = -1;
                for (int j = 0; j < live.Count; j++)
                {
                    if (!matched[j] && string.Equals(fe.RawLine, live[j].RawLine, StringComparison.Ordinal))
                    {
                        hit = j;
                        break;
                    }
                }
                if (hit < 0)
                {
                    for (int j = 0; j < live.Count; j++)
                    {
                        if (!matched[j] && !string.IsNullOrEmpty(live[j].RawLine)
                            && fe.RawLine.EndsWith(live[j].RawLine, StringComparison.Ordinal))
                        {
                            hit = j;
                            break;
                        }
                    }
                }
                if (hit >= 0)
                {
                    matched[hit] = true;
                    fe.TimelineSeq = live[hit].TimelineSeq;
                    if (!string.IsNullOrEmpty(live[hit].GoalText)) fe.GoalText = live[hit].GoalText;
                }
            }
            // Assign monotonic IDs: past disk entries (TimelineSeq == 0) 1..K, then live session entries K+1..
            long nextId = 0;
            for (int i = 0; i < fresh._entries.Count; i++)
            {
                var fe = fresh._entries[i];
                if (fe != null && fe.TimelineSeq <= 0) fe.Id = ++nextId;
            }
            for (int i = 0; i < fresh._entries.Count; i++)
            {
                var fe = fresh._entries[i];
                if (fe != null && fe.TimelineSeq > 0) fe.Id = ++nextId;
            }
            fresh._entrySeq = nextId;
        }
        _lines.Clear(); _lines.AddRange(fresh._lines);
        _entries.Clear(); _entries.AddRange(fresh._entries);
        _entrySeq = Math.Max(_entrySeq, fresh._entrySeq);
        _open = fresh._open; _cr = fresh._cr; Bytes = fresh.Bytes; _counts = null;
        _sinceFail.Clear();
        Loaded = true;
        return true;
    }

    private void FillFrom(byte[] b)
    {
        Loaded = true;
        if (b == null || b.Length == 0) return;
        string text;
        using (var sr = new StreamReader(new MemoryStream(b, false), Encoding.UTF8, true)) text = sr.ReadToEnd();
        Feed(text);
        Bytes = b.Length;
    }

    public static byte[] ReadFile(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

    public static BuiltDown BuildDown(
        int downs,
        DateTimeOffset atUtc,
        double x,
        double z,
        int hunger,
        IList<string> hpHistory,
        IList<DownBy> by,
        string nearKind,
        string cause,
        string lastEnemies,
        string runningSkill,
        string goalText,
        IList<string> lastChoices)
    {
        long unix = atUtc.ToUnixTimeSeconds();
        DateTime local = atUtc.ToLocalTime().DateTime;
        DateTime wallTime = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, DateTimeKind.Unspecified);
        string when = wallTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        string sx = x.ToString("F1", CultureInfo.InvariantCulture);
        string sz = z.ToString("F1", CultureInfo.InvariantCulture);
        double px = double.TryParse(sx, NumberStyles.Float, CultureInfo.InvariantCulture, out double dx) ? dx : x;
        double pz = double.TryParse(sz, NumberStyles.Float, CultureInfo.InvariantCulture, out double dz) ? dz : z;
        string causeStr = cause ?? "";
        string nearStr = nearKind ?? "";
        string curStr = runningSkill ?? "없음";
        string goalStr = goalText ?? "";
        string hpStr = hpHistory != null ? string.Join(", ", hpHistory) : "";
        string byLog = AIDownCause.ByLog(by, nearStr);
        string choicesStr = lastChoices != null ? string.Join(" | ", lastChoices) : "";

        string vitalsBody = $"DOWN #{downs} at ({sx},{sz}) hunger {hunger}; health [{hpStr}]; {byLog}; cause: {causeStr}; running skill: {curStr}; goal: {goalStr}; last choices: [{choicesStr}]";
        string rawBase = $"{when} {vitalsBody}";
        bool isMultiLine = rawBase.IndexOf('\n') >= 0 || rawBase.IndexOf('\r') >= 0;
        bool canExactUnix = !isMultiLine
            && HasSingleDownMarker(rawBase)
            && choicesStr.IndexOf(']') < 0
            && IsValidUnixSeconds(unix);
        string rawLine = canExactUnix ? $"{rawBase}; unix: {unix}" : rawBase;
        string reportLine = FormatReportLine(when, true, sx, sz, px, pz, causeStr);

        string capturedGoal = !string.IsNullOrEmpty(goalStr) && goalStr != AIDownCause.NoGoal ? goalStr : "";
        var enemies = EnemiesFromBy(by, nearStr);
        DownEntry entry = null;
        if (canExactUnix)
        {
            entry = new DownEntry
            {
                IsReportable = true,
                RawLine = rawLine,
                ReportLine = reportLine,
                HasExactUnix = true,
                Unix = unix,
                WallText = when,
                DisplayWallToken = when,
                HasWall = true,
                WallTime = wallTime,
                HasSpot = true,
                X = px,
                Z = pz,
                SpotXText = sx,
                SpotZText = sz,
                CauseText = causeStr,
                Killer = ExtractKiller(reportLine),
                GoalText = capturedGoal,
                Enemies = enemies,
            };
        }

        string primaryKind = by != null && by.Count > 0 && by[0] != null ? by[0].Kind : "";
        string primaryName = by != null && by.Count > 0 && by[0] != null ? by[0].Name : "";
        var seen = new List<string>();
        foreach (Match m in SeenEnemyRx.Matches(lastEnemies ?? ""))
        {
            string name = m.Groups[1].Value;
            if (!seen.Contains(name)) seen.Add(name);
        }

        return new BuiltDown
        {
            Entry = entry,
            CauseFact = new DownCauseFact(primaryKind, primaryName, nearStr, causeStr),
            VitalsLogLine = "VITALS: " + vitalsBody,
            ChatLine = $"AI 쓰러짐 #{downs}: ({x.ToString("F0", CultureInfo.InvariantCulture)},{z.ToString("F0", CultureInfo.InvariantCulture)}), {causeStr}",
            DiskLine = rawLine + "\n",
            InfoCause = $"{when} ({sx},{sz}) {causeStr}",
            GoalText = capturedGoal,
            Seen = seen,
        };
    }

    public static string TruncateCause(string cause)
    {
        string c = cause ?? "";
        return c.Length > AIDownCause.CauseMax ? c.Substring(0, AIDownCause.CauseMax) + "…" : c;
    }

    public static string FormatReportLine(string wallText, bool hasSpot, string spotXText, string spotZText, double x, double z, string causeText)
    {
        string c = TruncateCause(causeText);
        if (!string.IsNullOrEmpty(spotXText) && !string.IsNullOrEmpty(spotZText))
            return $"{wallText} ({spotXText},{spotZText}) {c}";
        if (hasSpot)
        {
            string sx = !string.IsNullOrEmpty(spotXText) ? spotXText : x.ToString("F1", CultureInfo.InvariantCulture);
            string sz = !string.IsNullOrEmpty(spotZText) ? spotZText : z.ToString("F1", CultureInfo.InvariantCulture);
            return $"{wallText} ({sx},{sz}) {c}";
        }
        return string.IsNullOrEmpty(wallText) ? c : $"{wallText} {c}";
    }

    public static string FormatReportLine(DownEntry e)
    {
        if (e == null) return "";
        if (!string.IsNullOrEmpty(e.SpotXText) || !string.IsNullOrEmpty(e.SpotZText) || !string.IsNullOrEmpty(e.CauseText))
        {
            string wallDisplay = !string.IsNullOrEmpty(e.DisplayWallToken) ? e.DisplayWallToken : (e.WallText ?? "");
            return FormatReportLine(wallDisplay, e.HasSpot, e.SpotXText, e.SpotZText, e.X, e.Z, e.CauseText);
        }
        return e.ReportLine ?? "";
    }

    public long Add(string text, AIRecordWriter writer, Action<string> log = null)
        => Add(null, text, writer, out _, log, 0);

    public long Add(DownEntry entry, string text, AIRecordWriter writer, Action<string> log = null)
        => Add(entry, text, writer, out _, log, 0);

    public long Add(DownEntry entry, string text, AIRecordWriter writer, out long downId, Action<string> log = null, long timelineSeq = 0, string goalText = null)
    {
        text = text ?? "";
        byte[] bytes = AIRecordWriter.Utf8.GetBytes(text);
        string back = AIRecordWriter.Utf8.GetString(bytes);
        string resolvedGoal = !string.IsNullOrEmpty(goalText) ? goalText : (entry?.GoalText ?? "");
        if (entry != null && !_open && !_cr && string.Equals(back, text, StringComparison.Ordinal) && TryStripSingleLine(back, out string stripped))
        {
            _lines.Add(stripped);
            var added = CloneEntry(entry, ++_entrySeq, stripped);
            if (timelineSeq > 0) added.TimelineSeq = timelineSeq;
            if (!string.IsNullOrEmpty(resolvedGoal)) added.GoalText = resolvedGoal;
            downId = added.Id;
            _entries.Add(added);
            _counts = null;
        }
        else
        {
            int before = _entries.Count;
            bool wasOpen = _open;
            DownEntry openPrev = wasOpen && before > 0 ? _entries[before - 1] : null;
            downId = 0;
            Feed(back);
            int startIdx = wasOpen ? Math.Max(0, before - 1) : before;
            for (int i = startIdx; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e == null) continue;
                if (wasOpen && i == before - 1 && openPrev != null && openPrev.TimelineSeq > 0)
                {
                    e.Id = openPrev.Id;
                    e.TimelineSeq = openPrev.TimelineSeq;
                    if (!string.IsNullOrEmpty(openPrev.GoalText)) e.GoalText = openPrev.GoalText;
                    continue;
                }
                if (timelineSeq > 0) e.TimelineSeq = timelineSeq;
                if (!string.IsNullOrEmpty(resolvedGoal) && string.IsNullOrEmpty(e.GoalText)) e.GoalText = resolvedGoal;
                if (e.IsReportable) downId = e.Id;
            }
        }
        Bytes += bytes.Length;
        if (!Loaded) _sinceFail.Add(back);
        if (writer == null) return 0;
        if (string.IsNullOrEmpty(Path)) return 0;
        string path = Path;
        _writer = writer;
        return _lastSeq = writer.Append(path, text, AIRecordWriter.Utf8, 0, null, null, _ =>
        {
            log?.Invoke($"VITALS: {FileName} append failed ({ShortPath(path)}); posted once more");
            writer.Append(path, text, AIRecordWriter.Utf8, 0, null, null,
                __ => log?.Invoke($"VITALS: {FileName} append failed again ({ShortPath(path)}); this down is in memory for this join (recent_downs) but not in the file"));
        });
    }

    public List<string> Recent(int n)
    {
        var res = new List<string>();
        for (int i = Math.Max(0, _entries.Count - n); i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e != null && e.IsReportable) res.Add(FormatReportLine(e));
        }
        return res;
    }

    public List<DownEntry> RecentEntries(int n)
    {
        var res = new List<DownEntry>();
        for (int i = Math.Max(0, _entries.Count - n); i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e != null && e.IsReportable) res.Add(e);
        }
        return res;
    }

    public static DownEntry ParseRawLine(string rawLine)
    {
        if (!AIDownCause.TryParseRawLine(rawLine, out string wall, out string sx, out string sz, out string fullCause))
            return null;
        string reportLine = FormatReportLine(wall, false, sx, sz, 0, 0, fullCause);
        var entry = ParseReportLine(reportLine);
        entry.IsReportable = true;
        entry.RawLine = rawLine ?? "";
        entry.DisplayWallToken = wall ?? "";
        entry.SpotXText = sx;
        entry.SpotZText = sz;
        entry.CauseText = fullCause;
        entry.ReportLine = reportLine;
        entry.Enemies = AIDownCause.LineEnemies(rawLine);
        if (HasSingleDownMarker(rawLine))
        {
            var um = ExactUnixRx.Match(rawLine ?? "");
            if (um.Success
                && long.TryParse(um.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long exactUnix)
                && IsValidUnixSeconds(exactUnix))
            {
                entry.HasExactUnix = true;
                entry.Unix = exactUnix;
            }
        }
        return entry;
    }

    public static DownEntry ParseReportLine(string reportLine)
    {
        var e = new DownEntry { IsReportable = true, ReportLine = reportLine ?? "" };
        if (string.IsNullOrEmpty(reportLine) || reportLine.Length < 19) return e;
        string wall = reportLine.Substring(0, 19);
        if (DateTime.TryParseExact(wall, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
        {
            e.HasWall = true;
            e.WallTime = dt;
            e.WallText = wall;
            try { e.Unix = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local)).ToUnixTimeSeconds(); }
            catch { e.Unix = 0; }
        }
        if (reportLine[0] != ' ')
        {
            int sp1 = reportLine.IndexOf(' ');
            int sp2 = sp1 > 0 ? reportLine.IndexOf(' ', sp1 + 1) : -1;
            if (sp2 > sp1 + 1 && sp2 + 1 < reportLine.Length && reportLine[sp2 + 1] == '(')
            {
                int close = reportLine.IndexOf(')', sp2 + 2);
                int comma = close > sp2 + 2 ? reportLine.IndexOf(',', sp2 + 2) : -1;
                if (comma > sp2 + 2 && comma < close)
                {
                    string sx = reportLine.Substring(sp2 + 2, comma - (sp2 + 2));
                    string sz = reportLine.Substring(comma + 1, close - (comma + 1));
                    if (IsSpotNum(sx) && IsSpotNum(sz)
                        && double.TryParse(sx, NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                        && double.TryParse(sz, NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
                    {
                        e.HasSpot = true;
                        e.X = x;
                        e.Z = z;
                        e.SpotXText = sx;
                        e.SpotZText = sz;
                        if (close + 2 <= reportLine.Length && reportLine[close + 1] == ' ')
                            e.CauseText = reportLine.Substring(close + 2);
                    }
                }
            }
        }
        e.Killer = ExtractKiller(reportLine);
        return e;
    }

    private static bool IsSpotNum(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        int i = s[0] == '-' ? 1 : 0;
        if (i >= s.Length) return false;
        for (; i < s.Length; i++) if (!((s[i] >= '0' && s[i] <= '9') || s[i] == '.')) return false;
        return true;
    }

    private static string ExtractKiller(string s)
    {
        int idx = 0;
        while ((idx = s.IndexOf("적 ", idx, StringComparison.Ordinal)) >= 0)
        {
            int start = idx + 2;
            if (start < s.Length && ((s[start] >= 'A' && s[start] <= 'Z') || (s[start] >= 'a' && s[start] <= 'z')))
            {
                int end = start + 1;
                while (end < s.Length && ((s[end] >= 'A' && s[end] <= 'Z') || (s[end] >= 'a' && s[end] <= 'z') || (s[end] >= '0' && s[end] <= '9') || s[end] == '_'))
                    end++;
                if (end + 4 <= s.Length && string.CompareOrdinal(s, end, "의 공격", 0, 4) == 0)
                    return s.Substring(start, end - start);
            }
            idx = start;
        }
        return "";
    }

    public Dictionary<string, int> Counts()
    {
        if (_counts != null) return _counts;
        var c = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (e == null || e.Enemies == null) continue;
            for (int j = 0; j < e.Enemies.Count; j++)
            {
                string name = e.Enemies[j];
                c.TryGetValue(name, out int k);
                c[name] = k + 1;
            }
        }
        return _counts = c;
    }

    public int EnemiesCount(string name) => name != null && Counts().TryGetValue(name, out int n) ? n : 0;

    private DownEntry ParseDiskLine(string rawLine)
    {
        var entry = ParseRawLine(rawLine);
        if (entry != null)
        {
            entry.Id = ++_entrySeq;
            return entry;
        }
        var enemies = AIDownCause.LineEnemies(rawLine);
        if (enemies.Count == 0) return null;
        return new DownEntry
        {
            Id = ++_entrySeq,
            IsReportable = false,
            RawLine = rawLine ?? "",
            Enemies = enemies,
        };
    }

    private void Feed(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _counts = null;
        var sb = new StringBuilder();
        if (_open) { sb.Append(_lines[_lines.Count - 1]); _lines.RemoveAt(_lines.Count - 1); _entries.RemoveAt(_entries.Count - 1); _open = false; }
        int i = 0;
        if (_cr && text[0] == '\n') i = 1;
        _cr = false;
        for (; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\n') { string s = sb.ToString(); _lines.Add(s); _entries.Add(ParseDiskLine(s)); sb.Clear(); }
            else if (ch == '\r')
            {
                string s = sb.ToString(); _lines.Add(s); _entries.Add(ParseDiskLine(s)); sb.Clear();
                if (i + 1 < text.Length) { if (text[i + 1] == '\n') i++; }
                else _cr = true;
            }
            else sb.Append(ch);
        }
        if (sb.Length > 0) { string s = sb.ToString(); _lines.Add(s); _entries.Add(ParseDiskLine(s)); _open = true; }
    }

    private static bool TryStripSingleLine(string text, out string stripped)
    {
        stripped = "";
        if (string.IsNullOrEmpty(text)) return false;
        int end = text.Length;
        if (text[end - 1] == '\n')
        {
            end--;
            if (end > 0 && text[end - 1] == '\r') end--;
        }
        else if (text[end - 1] == '\r')
        {
            return false;
        }
        else
        {
            return false;
        }
        for (int i = 0; i < end; i++)
            if (text[i] == '\n' || text[i] == '\r') return false;
        stripped = text.Substring(0, end);
        return true;
    }

    private static DownEntry CloneEntry(DownEntry src, long id, string rawLine)
    {
        var copy = new DownEntry
        {
            Id = id,
            IsReportable = src.IsReportable,
            RawLine = rawLine ?? "",
            HasExactUnix = src.HasExactUnix,
            Unix = src.Unix,
            TimelineSeq = src.TimelineSeq,
            WallText = src.WallText ?? "",
            DisplayWallToken = src.DisplayWallToken ?? "",
            HasWall = src.HasWall,
            WallTime = src.WallTime,
            HasSpot = src.HasSpot,
            X = src.X,
            Z = src.Z,
            SpotXText = src.SpotXText ?? "",
            SpotZText = src.SpotZText ?? "",
            CauseText = src.CauseText ?? "",
            Killer = src.Killer ?? "",
            GoalText = src.GoalText ?? "",
            Enemies = src.Enemies != null ? new List<string>(src.Enemies) : new List<string>(),
        };
        copy.ReportLine = copy.IsReportable ? FormatReportLine(copy) : "";
        return copy;
    }

    private static List<string> EnemiesFromBy(IList<DownBy> by, string nearKind)
    {
        var res = new List<string>();
        if (by != null)
        {
            for (int i = 0; i < by.Count; i++)
            {
                var b = by[i];
                if (b != null && b.Kind == "enemy")
                {
                    string safe = (b.Name ?? "").Replace(' ', '_').Replace(',', '_').Replace(']', '_').Replace(';', '_');
                    if (WordRx.IsMatch(safe) && !res.Contains(safe)) res.Add(safe);
                }
            }
        }
        if (res.Count == 0 && !string.IsNullOrEmpty(nearKind))
        {
            string safeNear = nearKind.Replace(' ', '_').Replace(';', '_');
            if (WordRx.IsMatch(safeNear)) res.Add(safeNear);
        }
        return res;
    }

    private static string ShortPath(string path)
    {
        try { return System.IO.Path.Combine(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)) ?? "", System.IO.Path.GetFileName(path)); } catch { return path; }
    }
}
