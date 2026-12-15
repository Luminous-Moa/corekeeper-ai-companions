// AIBaseAreaRecheck — a base range judged again quietly (entering a world with a record of an older prompt rev, or one whose drop pins
// hold the base point) or because the upper LLM answered a host's line with base area_redo: whether the range changed against the
// record before, by the zones of the new map, and the one or two lines the mod says of it. Unity-free: core-tests BASEAREARECHECK.
// The game side (AIBaseArea.Apply · Redo) asks Quiet / Diff / Lines / SaysNow here.
//   Diff      a zone of the new map (not '*') is in a range when more than half its tiles are; lost: in the range before, not now;
//             gained: the other way; far: tiles of the range before outside the new map's window (more than FarTiles: lost too).
//             Zone ids and tile counts are not compared (a map's ids are new each time, a neck or a rim tile is no change).
//   Lines     the notice (the two biggest places named, the rest '그 밖 n곳'; 80 chars a line, two lines at most); its head by why (a
//             redo; a record that dropped the base point's room, the map having that room; else a new prompt), its tail by the
//             speaking member (the upper LLM usable: answer in words; else: no LLM takes words now, and the host's range commands
//             when the two lines hold them); a redo unchanged: '그대로(n칸)'.
//   words     the host's '여기 빼기' on the core room refused; a pin answer that fell back to the disk of 20.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class RecheckDiff
{
    public readonly List<AreaZone> Lost = new List<AreaZone>(), Gained = new List<AreaZone>();
    public int FarLost;
    public bool Changed;
}

public static class AIBaseAreaRecheck
{
    public const int FarTiles = 64;              // tiles of the range before past the new window counted a change above this
    public const int MaxNamed = 2;               // places named in a notice; the rest '그 밖 n곳'
    public const int MaxLines = 2;
    public const string QuietHead = "판단 기준이 새로 나와 기지 범위를 다시 봤어.";
    public const string RedoHead = "다시 봤어.";
    public const string CoreRoomHead = "옛 기록이 기지점 방을 빼 두어서 다시 봤어.";
    public const string TailUpper = "다르면 말해 줘.";
    public const string TailNoUpper = "지금은 받아 줄 LLM이 없어 말로는 기지 범위·설계를 고칠 수 없어.";
    public const string TailNoUpperCommand = TailNoUpper + " '/ai base 범위 여기 넣기'·'빼기'는 돼.";

    /// <summary>The drop pins of a record hold its base point (a record with the core room dropped).</summary>
    public static bool BaseDropped(AreaRecord rec) =>
        rec != null && rec.Pins != null && rec.Pins.Drop.Count > 0 && AreaTileRuns.Tiles(rec.Pins.Drop).Contains((rec.X, rec.Y));

    /// <summary>
    /// A quiet judgement again: on entering (First), of the judge's record of the same base point, for an older prompt rev or a drop
    /// pin over the base point. No question is opened after it; the mod tells the range only when it changed.
    /// </summary>
    public static bool Quiet(AreaRecord prev, JudgeWhy why, int x, int y) =>
        why == JudgeWhy.First && prev != null && prev.Source == "llm" && prev.X == x && prev.Y == y
        && (prev.PromptRev < AIBaseAreaMap.PromptRev || BaseDropped(prev));

    public static RecheckDiff Diff(AreaMap m, AreaRecord prev, AreaRange now) => Diff(m, prev?.ToRange(), now);

    /// <summary>The change of the range by the new map's zones (before: the record before as a range, the disk's tiles for a disk).</summary>
    public static RecheckDiff Diff(AreaMap m, AreaRange before, AreaRange now)
    {
        var d = new RecheckDiff();
        var p = before?.Inside ?? new HashSet<(int x, int y)>();
        var n = now?.Inside ?? new HashSet<(int x, int y)>();
        if (m != null)
            foreach (var z in m.Zones)
            {
                if (z.id == "*" || z.Area == 0) continue;
                int inN = 0, inP = 0;
                foreach (var t in z.tiles) { if (n.Contains(t)) inN++; if (p.Contains(t)) inP++; }
                bool nowIn = 2 * inN > z.Area, wasIn = 2 * inP > z.Area;
                if (wasIn && !nowIn) d.Lost.Add(z);
                else if (!wasIn && nowIn) d.Gained.Add(z);
            }
        foreach (var t in p) if ((m == null || !m.Input.In(t.x, t.y)) && !n.Contains(t)) d.FarLost++;
        d.Lost.Sort((a, b) => b.Area.CompareTo(a.Area)); d.Gained.Sort((a, b) => b.Area.CompareTo(a.Area));
        d.Changed = d.Lost.Count > 0 || d.Gained.Count > 0 || d.FarLost > FarTiles;
        return d;
    }

    /// <summary>
    /// The notice's tails in the order tried, by the speaking member: the upper LLM reads an answer in words; else no LLM takes words
    /// now, with the host's range commands first and without them when the two lines do not hold them.
    /// </summary>
    static string[] Tails(bool upper) => upper ? new[] { TailUpper } : new[] { TailNoUpperCommand, TailNoUpper };

    /// <summary>
    /// What the mod says (each line 80 chars at most, two at most): redo — the area_redo's (or '/ai base 범위 다시') result, said
    /// unchanged too ('그대로(n칸)', no tail); else the quiet judgement's notice, nothing when unchanged. tilesNow: the range in use.
    /// coreRoom: a quiet judgement of a record whose drop pins held the base point's room (its head says so; a redo's head comes first).
    /// Each tail in turn is tried with two places named, then one; the first that fits two lines is said.
    /// </summary>
    public static List<string> Lines(RecheckDiff d, AreaMap m, bool redo, bool upper, int tilesNow, bool coreRoom = false)
    {
        if (d == null) return new List<string>();
        if (!d.Changed) return redo ? new List<string> { $"다시 봤는데 기지 범위는 그대로야({N(tilesNow)}칸)." } : new List<string>();
        var tails = Tails(upper);
        foreach (var tail in tails)
            for (int named = MaxNamed; named >= 1; named--)
            {
                var s = Sentences(d, m, redo, named, coreRoom);
                s.Add(tail);
                var l = Wrap(s);
                if (l.Count <= MaxLines) return l;
            }
        // still too long: the body's first line and the last tail on its own (the tail is never cut)
        var body = Wrap(Sentences(d, m, redo, 1, coreRoom));
        return new List<string> { body[0], tails[tails.Length - 1] };
    }

    // the head, what went out and what came in (named places), the far tiles
    static List<string> Sentences(RecheckDiff d, AreaMap m, bool redo, int named, bool coreRoom)
    {
        var s = new List<string> { redo ? RedoHead : coreRoom ? CoreRoomHead : QuietHead };
        var lost = Group(m, d.Lost, named); var gained = Group(m, d.Gained, named);
        if (lost.text != "" && gained.text != "") s.Add($"{lost.text}{Eul(lost.last)} 빼 두었고 {gained.text}{Eul(gained.last)} 넣었어.");
        else if (lost.text != "") s.Add($"{lost.text}{Eul(lost.last)} 범위에서 빼 두었어.");
        else if (gained.text != "") s.Add($"{gained.text}{Eul(gained.last)} 넣었어.");
        if (d.FarLost > FarTiles) s.Add($"기지점에서 먼 곳({N(d.FarLost)}칸)은 범위에서 빼 두었어.");
        return s;
    }

    // "기지 남쪽 굴(156칸)·동쪽 창고(40칸)와 그 밖 2곳" and the last word before the josa
    static (string text, string last) Group(AreaMap m, List<AreaZone> zs, int named)
    {
        if (zs == null || zs.Count == 0) return ("", "");
        var parts = new List<string>(); string last = "";
        for (int i = 0; i < zs.Count && i < named; i++)
        {
            last = m != null ? AIBaseAreaAsk.Words(m, zs[i]).Short : zs[i].id;
            parts.Add($"{last}({N(zs[i].Area)}칸)");
        }
        string text = string.Join("·", parts);
        int rest = zs.Count - parts.Count;
        if (rest > 0) { text += $"{Wa(last)} 그 밖 {N(rest)}곳"; last = "곳"; }
        return (text, last);
    }

    // greedy lines of 80 at the spaces
    static List<string> Wrap(IList<string> sentences)
    {
        var l = new List<string>(); var cur = new StringBuilder();
        foreach (var s in sentences)
            foreach (var w in s.Split(' '))
            {
                if (w == "") continue;
                if (cur.Length > 0 && cur.Length + 1 + w.Length > AIBaseAreaAsk.LineChars) { l.Add(cur.ToString()); cur.Clear(); }
                if (cur.Length > 0) cur.Append(' ');
                cur.Append(w.Length > AIBaseAreaAsk.LineChars ? w.Substring(0, AIBaseAreaAsk.LineChars) : w);
            }
        if (cur.Length > 0) l.Add(cur.ToString());
        return l;
    }

    static bool Final(string word)
    {
        if (string.IsNullOrEmpty(word)) return true;
        char c = word[word.Length - 1];
        return c >= 0xAC00 && c <= 0xD7A3 ? (c - 0xAC00) % 28 != 0 : true;
    }
    static string Eul(string word) => Final(word) ? "을" : "를";
    static string Wa(string word) => Final(word) ? "과" : "와";
    static string N(int n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>
    /// The redo's result is said by this judgement: the one the area_redo reached (redoJob), or, when that one was sent already
    /// (after: it was asked once more after it), only a later one — the one that reads the note. The same rule drops it with a
    /// judgement that ends with nothing (failed, the stand-in).
    /// </summary>
    public static bool SaysNow(int redoJob, bool after, int jobId) => after ? jobId > redoJob : jobId == redoJob;

    /// <summary>The host's '/ai base 범위 여기 빼기' on the core room: refused (nothing pinned), two lines.</summary>
    public static List<string> CoreRefused(string place, int tiles) => new List<string>
    {
        $"기지 범위: 선 곳({place}, {N(tiles)}칸)은 기지점이 있는 방이라 늘 기지야 — 범위는 그대로 둠.",
        "다른 곳을 기지로 하려면 거기서 /ai base 여기",
    };

    /// <summary>The host's drop that left no zone (a base with no core room): the disk of 20 stands in.</summary>
    public static string DiskPinned(string place, int area, int tiles) =>
        $"기지 범위: 선 곳({place}, {N(area)}칸)을 범위에서 빼 두었어 — 고른 곳이 없어 둘레 {AIBaseAreaMap.DiskR}칸({N(tiles)}칸)으로 봐";
}
