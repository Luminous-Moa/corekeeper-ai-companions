// AIFightLog — what the upper LLM is told about fights (자연어 명령, 2026-11-05 user decisions 3·4). Unity-free
// (Tools/core-tests). The fight itself (hit, dodge, retreat, eat) is the action model's; the upper LLM decides what to
// do after it. One log per character:
//   - every fight AIExperience records (one stretch of being engaged: AIFightSpan) with its enemies, the enemies that fell in
//     it (who hit them is not known), downs, damage taken, health when it was last engaged;
//   - a tally per enemy kind over the character's whole record in this world (fights, fights with a down), filled
//     from the saved fight events once and then from each new fight.
// ShouldReport: a fight that ended below half health or with a down calls the upper LLM once (fight_end); other
// fights do not. ReportJson: the recent fights, one line each, facts only.
using System.Collections.Generic;
using System.Linq;
using System.Text;

public sealed class FightRecord
{
    public long Id;
    public long Unix;                                  // wall-clock UTC seconds when it was last engaged (0 for legacy records)
    public long TimelineSeq;                           // process-wide sequence when recorded (0 for legacy records)
    public float At;                                   // when it was last engaged (the caller's clock)
    public Dictionary<string, int> Enemies = new Dictionary<string, int>();   // kind -> most seen at once
    public Dictionary<string, int> Fell = new Dictionary<string, int>();      // kind -> fell in view during the fight
    public int Downs, Damage, EndHp, MaxHp;
    public float Secs;
}

public sealed class AIFightLog
{
    private readonly List<FightRecord> _recent = new List<FightRecord>();
    private readonly Dictionary<string, (int fights, int downs)> _tally = new Dictionary<string, (int, int)>();
    private long _seq;
    public bool TallyLoaded;
    public IReadOnlyList<FightRecord> Recent => _recent;

    public static bool ShouldRecord(float secs, int downs, string boss, int endHp, int maxHp)
        => secs >= 2f || downs > 0 || !string.IsNullOrEmpty(boss) || (maxHp > 0 && endHp * 2 < maxHp);

    public static bool ShouldReport(FightRecord f) => ShouldReport(f, false);
    // downReported: the down of this fight already went to the upper LLM (back_up sent or waiting, AIPlanner): then the
    // fight does not call again (검수 F4: one down called back_up and fight_end). Health at the end of a fight with a
    // down is the health after getting back up, so it does not count either.
    public static bool ShouldReport(FightRecord f, bool downReported)
        => f.Downs > 0 ? !downReported : (f.MaxHp > 0 && f.EndHp * 2 < f.MaxHp);

    // A saved fight event (from the events file): kinds and whether it had a down.
    public void Count(IEnumerable<string> kinds, bool down)
    {
        foreach (var k in kinds.Distinct())
        {
            _tally.TryGetValue(k, out var t);
            _tally[k] = (t.fights + 1, t.downs + (down ? 1 : 0));
        }
    }

    public void Add(FightRecord f)
    {
        if (f == null) return;
        if (f.Id <= 0) f.Id = ++_seq;
        Count(f.Enemies.Keys, f.Downs > 0);
        _recent.Add(f);
    }

    public (int fights, int downs) Tally(string kind) => _tally.TryGetValue(kind, out var t) ? t : (0, 0);

    public Dictionary<string, (int fights, int downs)> TallySnapshot()
        => new Dictionary<string, (int fights, int downs)>(_tally, System.StringComparer.Ordinal);

    public static List<FightRecord> Slice(IReadOnlyList<FightRecord> records, float now, bool slim, out int more, long preserveAfterSeq = -1)
    {
        var res = new List<FightRecord>();
        more = 0;
        if (records == null || records.Count == 0) return res;
        if (!slim) { res.AddRange(records); return res; }
        if (preserveAfterSeq < 0)
        {
            for (int i = 0; i < records.Count; i++)
            {
                var f = records[i];
                if (i >= records.Count - SlimLast || now - f.At <= SlimSec) res.Add(f);
            }
            more = records.Count - res.Count;
            return res;
        }
        var prevIndices = new List<int>();
        for (int i = 0; i < records.Count; i++)
        {
            var f = records[i];
            if (f != null && f.TimelineSeq <= preserveAfterSeq) prevIndices.Add(i);
        }
        var keep = new bool[records.Count];
        for (int pi = 0; pi < prevIndices.Count; pi++)
        {
            int idx = prevIndices[pi];
            if (pi >= prevIndices.Count - SlimLast || now - records[idx].At <= SlimSec) keep[idx] = true;
        }
        for (int i = 0; i < records.Count; i++)
        {
            var f = records[i];
            if (f == null) continue;
            if (f.TimelineSeq > preserveAfterSeq || keep[i]) res.Add(f);
        }
        more = records.Count - res.Count;
        return res;
    }

    // The historical field name is kept; every recorded fight remains available, oldest first.
    public string ReportJson(float now, System.Func<string, string> esc)
    {
        var sb = new StringBuilder("[");
        bool first = true;
        foreach (var f in _recent)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(esc(Line(f, now))).Append('"');
        }
        sb.Append(']');
        return sb.ToString();
    }

    // 보고 줄이기 M1 (AITestSwitches.ReportSlim, Core/AIReportSlim): the last SlimLast fights and those ended within SlimSec, each
    // line as in ReportJson (the per-kind tally on each line keeps the totals). more: the fights left out (검수 K1: said
    // beside the list as recent_fights_more, so the last element stays the latest fight)
    public const int SlimLast = 4;
    public const float SlimSec = 600f;
    public string ReportJsonSlim(float now, System.Func<string, string> esc, out int more)
    {
        var sb = new StringBuilder("[");
        int n = 0;
        for (int i = 0; i < _recent.Count; i++)
        {
            var f = _recent[i];
            if (!(i >= _recent.Count - SlimLast || now - f.At <= SlimSec)) continue;
            if (n++ > 0) sb.Append(',');
            sb.Append('"').Append(esc(Line(f, now))).Append('"');
        }
        more = _recent.Count - n;
        sb.Append(']');
        return sb.ToString();
    }

    public string Line(FightRecord f, float now) => Line(f, now, Tally);

    public static string Line(FightRecord f, float now, System.Func<string, (int fights, int downs)> tally)
        => FormatLine(f.At, f.Secs, f.Enemies, f.Fell, f.Downs, f.Damage, f.EndHp, f.MaxHp, now, tally);

    public static string Line(FightFact f, float now, System.Func<string, (int fights, int downs)> tally)
        => FormatLine(f.At, f.Secs, f.Enemies, f.Fell, f.Downs, f.Damage, f.EndHp, f.MaxHp, now, tally);

    private static string FormatLine(
        float at,
        float secs,
        IDictionary<string, int> enemies,
        IDictionary<string, int> fellMap,
        int downs,
        int damage,
        int endHp,
        int maxHp,
        float now,
        System.Func<string, (int fights, int downs)> tally)
    {
        var foeParts = new List<string>();
        var pastParts = new List<string>();
        if (enemies != null)
        {
            foreach (var kv in enemies)
            {
                foeParts.Add(kv.Value > 1 ? $"{kv.Key} {kv.Value}" : kv.Key);
                (int fights, int downs) t = tally != null ? tally(kv.Key) : (0, 0);
                pastParts.Add($"{kv.Key} 싸움 {t.fights}번 중 쓰러짐 {t.downs}번");
            }
        }
        string foes = string.Join(", ", foeParts);
        string fell;
        if (fellMap == null || fellMap.Count == 0)
        {
            fell = "쓰러진 적 없음";
        }
        else
        {
            var fellParts = new List<string>();
            foreach (var kv in fellMap) fellParts.Add($"{kv.Key} {kv.Value}");
            fell = "쓰러진 적 " + string.Join(", ", fellParts) + "(누가 쳤는지 모름)";
        }
        string past = string.Join(", ", pastParts);
        return $"{(int)(now - at)}초 전 끝, {secs:F0}초: {foes}. {fell}. 나 쓰러짐 {downs}번, 받은 피해 {damage}, 끝 체력 {endHp}/{maxHp}. 이 월드 전적: {past}";
    }
}

// mainfile (2026-11-16, 주스레드-파일작업 sweep.md C13 / 6): the per-kind tally's first read — every events*.jsonl of the
// character's folder, the "fight" lines' enemy kinds and whether the fight had a down — the loop AIExperience.FightsOf ran
// on the main thread, here so the join's read ahead (ReadOff, on a pool thread) and the old way (Read) are one code. The
// files are opened for reading with ReadWrite | Delete sharing: the writer may append or rotate events.jsonl meanwhile. The same pass
// gives the pair of every saved item_from line (AIItemSource.KeyOf).
public sealed class FightTallyRead
{
    public readonly List<(List<string> kinds, bool down)> Fights = new List<(List<string>, bool)>();
    public readonly List<string> Items = new List<string>();   // the item_from pairs
    public System.Exception Error;   // what stopped the read (the fights before it are kept, as the old loop kept its counts)
}
public static class AIFightTally
{
    // count(kinds, down) for every saved fight line, item(pair) for every saved item_from line (a cut line: ExpJson.Parse gives null, skipped); the number counted. An
    // exception (an IO error) stops it: error, and the fights counted before it stay counted.
    public static int Read(string dir, System.Action<IEnumerable<string>, bool> count, out System.Exception error, System.Action<string> item = null)
    {
        int n = 0; error = null;
        try
        {
            if (System.IO.Directory.Exists(dir))
                foreach (var file in System.IO.Directory.GetFiles(dir, "events*.jsonl"))
                    using (var fs = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    using (var rd = new System.IO.StreamReader(fs, Encoding.UTF8))
                    {
                        string line;
                        while ((line = rd.ReadLine()) != null)
                        {
                            bool from = item != null && line.IndexOf("\"kind\":\"item_from\"", System.StringComparison.Ordinal) >= 0;
                            if (!from && line.IndexOf("\"kind\":\"fight\"", System.StringComparison.Ordinal) < 0) continue;
                            var ev = ExpJson.Parse(line) as Dictionary<string, object>;
                            var d = ExpJson.GetO(ev, "d");
                            if (from) { string pair = d == null ? null : AIItemSource.KeyOf(d); if (pair != null) item(pair); continue; }
                            var enemies = ExpJson.GetO(d, "enemies");
                            if (enemies == null) continue;
                            bool down = d.TryGetValue("downs", out var dv) && dv is double dd && dd > 0;
                            count(enemies.Keys, down); n++;
                        }
                    }
        }
        catch (System.Exception e) { error = e; }
        return n;
    }

    private static string Names(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) return "";
        var l = System.IO.Directory.GetFiles(dir, "events*.jsonl").Select(System.IO.Path.GetFileName).ToList(); l.Sort(System.StringComparer.Ordinal);
        return string.Join("|", l);
    }

    // On a pool thread (AIReadAhead.StartWork): Read into a list. An IO error, or the set of events files changing during
    // the read (a rotation: a file might be read twice or not at all), reads again (tries in all). An error that stays is
    // kept in Error, with the fights read before it (logged at the take).
    public static FightTallyRead ReadOff(string dir, int tries = 3, System.Action afterRead = null)   // afterRead: tests (a rotation during the read)
    {
        for (int i = 1; ; i++)
        {
            var r = new FightTallyRead();
            bool same = false;
            try
            {
                string before = Names(dir);
                Read(dir, (k, down) => r.Fights.Add((new List<string>(k), down)), out r.Error, r.Items.Add);
                afterRead?.Invoke();
                same = Names(dir) == before;
            }
            catch (System.Exception e) when (e is System.IO.IOException || e is System.UnauthorizedAccessException) { r.Error = e; }
            bool io = r.Error is System.IO.IOException || r.Error is System.UnauthorizedAccessException;
            if (same && !io) return r;
            if (i < tries) continue;
            if (!io) r.Error = new System.IO.IOException("the events files changed while they were read");
            return r;
        }
    }
}
