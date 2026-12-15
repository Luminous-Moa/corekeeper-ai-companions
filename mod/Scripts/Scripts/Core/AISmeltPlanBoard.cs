// AISmeltPlanBoard — 제련 겹침 2-1 (가): the plans' smelt steps as a small board, outside the 공용 code (AIShare* is read only).
// Unity-free (core-tests SO). Each member puts its own row from its own planner tick (AIPlanner.SmeltOverlap.cs) — when it gets a
// plan, when its step changes and every 10 s (the times move on) — and reads the others' rows to count its own takes' waits.
//  - a row: the member, its plan source and step now, when it was put, and each smelt step of the plan from the step now: put /
//    take, the station (a step with no where: the station that member's AISmelt.Resolve picks, in its own scope), the result and
//    its material, the count (a put: what it will put — the P1 walk's shortage and the input slot cut off; the put running now:
//    what it still has to put), whether code put it in (P2 prep: 사용자 결정 '공용 계획 포함' = the code's steps too), and when it
//    starts (seconds after the row was put; not known after a step whose time is not known — explore, follow, a smelt take …).
//  - Version moves only when a row's steps change (source, step now, the steps' words and counts), not when only the times move.
using System;
using System.Collections.Generic;
using System.Text;

public sealed class SmeltPlanStep
{
    public int StepIndex;                  // 0-based in that plan
    public string Mode = "";               // put | take
    public string Station = "", Output = "", Input = "";
    public int Count;                      // put: results' worth it will put; take: its count (0: none)
    public bool IsCode;                    // a step code put in
    public double EtaSec;                  // seconds after the row's PublishedMs it starts (negative: it started already)
    public bool EtaKnown;                  // false after a step whose time is not known
    public string Text = "";
}
public sealed class SmeltPlanRow
{
    public string Member = "", Source = "";
    public int Index = -1, Total;          // the step now (0-based), the plan's length
    public long PublishedMs;
    public readonly List<SmeltPlanStep> Steps = new List<SmeltPlanStep>();
    public string Sig()
    {
        var sb = new StringBuilder();
        sb.Append(Source).Append('@').Append(Index).Append('/').Append(Total).Append('|');
        foreach (var s in Steps) sb.Append(s.StepIndex).Append(':').Append(s.Mode).Append(' ').Append(s.Output).Append(' ').Append(s.Count).Append(' ').Append(s.Station).Append(s.EtaKnown ? "" : "?").Append(';');
        return sb.ToString();
    }
}

public sealed class SmeltPlanBoard
{
    readonly Dictionary<string, SmeltPlanRow> _rows = new Dictionary<string, SmeltPlanRow>(StringComparer.Ordinal);
    readonly Dictionary<string, string> _sig = new Dictionary<string, string>(StringComparer.Ordinal);
    readonly Dictionary<string, int> _rev = new Dictionary<string, int>(StringComparer.Ordinal);
    public int Version { get; private set; }
    public IEnumerable<SmeltPlanRow> Rows => _rows.Values;
    public SmeltPlanRow Row(string member) => member != null && _rows.TryGetValue(member, out var r) ? r : null;

    // true: the row's steps changed (Version moved)
    public bool Put(SmeltPlanRow r)
    {
        if (r == null || string.IsNullOrEmpty(r.Member)) return false;
        string sig = r.Sig();
        _rows[r.Member] = r;
        if (_sig.TryGetValue(r.Member, out var old) && old == sig) return false;
        _sig[r.Member] = sig; _rev[r.Member] = (_rev.TryGetValue(r.Member, out int n) ? n : 0) + 1; Version++;
        return true;
    }
    public void Remove(string member)
    {
        if (member == null || !_rows.Remove(member)) return;
        _sig.Remove(member); _rev[member] = (_rev.TryGetValue(member, out int n) ? n : 0) + 1; Version++;
    }
    public void Clear() { _rows.Clear(); _sig.Clear(); _rev.Clear(); Version++; }
    // the other members' rows as one value: it changes when another member's plan (its steps) changed
    public string OthersSig(string me)
    {
        var keys = new List<string>(_rev.Keys); keys.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var k in keys) if (k != me) sb.Append(k).Append('=').Append(_rev[k]).Append(';');
        return sb.ToString();
    }
    // the members whose rows changed between two OthersSig values (for the words: "같은 용광로에 Grok의 계획이 새로 들어와")
    public static List<string> Changed(string before, string after)
    {
        var a = Parse(before); var res = new List<string>();
        foreach (var kv in Parse(after)) if (!a.TryGetValue(kv.Key, out int n) || n != kv.Value) res.Add(kv.Key);
        return res;
    }
    static Dictionary<string, int> Parse(string sig)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in (sig ?? "").Split(';')) { int i = p.IndexOf('='); if (i > 0 && int.TryParse(p.Substring(i + 1), out int n)) d[p.Substring(0, i)] = n; }
        return d;
    }

    // The plans' puts of output at station with a known time (unix seconds) for the line; those whose time is not known and puts of
    // another material at that station go to the words only (L3: one slot, one material — brief.md:86).
    public List<SmeltPut> Puts(string station, string output, out List<string> unknown, out List<string> otherMaterial)
    {
        var res = new List<SmeltPut>(); unknown = new List<string>(); otherMaterial = new List<string>();
        foreach (var r in _rows.Values)
            foreach (var s in r.Steps)
            {
                if (s.Mode != "put" || s.Station != station || s.Count <= 0) continue;
                if (s.Output != output) { otherMaterial.Add($"{r.Member}의 계획 {s.StepIndex + 1}단계 put {s.Output} {s.Count}개분"); continue; }
                if (!s.EtaKnown) { unknown.Add($"{r.Member}의 계획 {s.StepIndex + 1}단계 put {s.Count}개분(넣는 때 모름)"); continue; }
                res.Add(new SmeltPut { Who = r.Member, At = r.PublishedMs / 1000.0 + s.EtaSec, N = s.Count, StepIndex = s.StepIndex });
            }
        return res;
    }
}

public static partial class SmeltOverlap
{
    // 2-2: a step's seconds (null: not known). add: what a gather still adds (a total gather by the bag: NeedToAdd; -1: its count);
    // putTiles: a put's straight tiles from where the step before ends (more than 15: + tiles ÷ 4)
    public static float? StepSeconds(PlanStep s, int add = -1, double putTiles = 0)
    {
        if (s == null) return 0f;
        switch (s.Do)
        {
            case "gather":
            {
                int n = add >= 0 ? add : Math.Max(0, s.Count);
                string it = AILifeGoalForm.Text(s.Item) ?? "";
                return n * (it.EndsWith("Ore", StringComparison.Ordinal) ? SmeltOverlapParams.OreSec : it == "Wood" ? SmeltOverlapParams.WoodSec : SmeltOverlapParams.OtherGatherSec);
            }
            case "home": return SmeltOverlapParams.HomeSec;
            case "smelt": return s.Mode == "put" ? SmeltOverlapParams.PutSec + (putTiles > SmeltOverlapParams.PutFarTiles ? (float)(putTiles / SmeltOverlapParams.PutTilesPerSec) : 0f) : (float?)null;   // a take: its wait is what is counted
            case "craft": return SmeltOverlapParams.CraftSec;
            case "maintain": return SmeltOverlapParams.MaintainSec;
            case "equip": case "unequip": case "hold": case "store": case "take": case "place": case "give": case "drop": return SmeltOverlapParams.ShortSec;
            default: return null;   // explore · follow · goto · farm · cook · recover_grave …: not known
        }
    }

    // 2-3 3: each step's start (unix seconds) from the step now (started at startedAt; its end not before now); null from the step after
    // one whose time is not known. seconds(step, index): null = not known.
    public static double?[] StartTimes(IList<PlanStep> steps, int index, double startedAt, double now, Func<PlanStep, int, float?> seconds)
    {
        var r = new double?[steps?.Count ?? 0];
        if (steps == null || index < 0) return r;
        double t = startedAt;
        for (int i = index; i < steps.Count; i++)
        {
            r[i] = i == index ? startedAt : Math.Max(t, now);
            float? d = seconds?.Invoke(steps[i], i);
            if (d == null) break;
            t = r[i].Value + d.Value;
            if (i == index) t = Math.Max(t, now);
        }
        return r;
    }

    // L3 · SO4: what a put will put — its count less the P1 walk's shortage (results), no more than the input slot takes
    public static int PutCount(int want, int shortResults, int inputRoomResults)
        => Math.Max(0, Math.Min(Math.Max(0, want) - Math.Max(0, shortResults), inputRoomResults < 0 ? int.MaxValue : inputRoomResults));

    // the line in a log line: "Gemini 20@22:10:34→22:12:54 | Claude 12@22:12:36→22:14:18" (clock of the local time zone not used:
    // the unix seconds' time of day, UTC)
    public static string LineLog(IList<SmeltPut> q)
    {
        var parts = new List<string>();
        if (q != null) foreach (var p in q) parts.Add(!double.IsNaN(p.FixedEnd) ? $"(시설 내용)→{Clock(p.End)}" : $"{(p.Who == "" ? "?" : p.Who)} {p.N}@{Clock(p.At)}→{Clock(p.End)}");
        return string.Join(" | ", parts);
    }
    public static string Clock(double unix)
    {
        long t = (long)Math.Round(unix); long d = ((t % 86400) + 86400) % 86400;
        return $"{d / 3600}:{d % 3600 / 60:00}:{d % 60:00}";
    }
}
