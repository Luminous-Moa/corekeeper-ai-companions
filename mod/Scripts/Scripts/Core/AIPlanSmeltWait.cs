// AIPlanSmeltWait — how long a received plan will stand beside a smelting station (실행층 정비 ① 설계 5-7, 커밋 8). Unity-free
// (core-tests SW). A fact for the upper LLM only: the plan is taken as it is (nothing is cut, 위쪽 LLM 원칙).
// For each smelt put the plan writes, the first later smelt take of the same station and result: W = the seconds until what
// that take is to take is out (its count, else all of the put and what was in the input; what is in the output already
// counted off; a station out of view by its last observation, RemainingNow) − what the steps between fill. The steps between:
// craft · give · place · equip · hold · store · take · home · drop count 0 s (short, the careful side); a gather counts 0 s only
// when it has nothing to add (fillNeed 0: total, already had); a gather / explore / farm / any other long step — not counted
// (no W). W over TellSeconds → one event when the plan is received.
using System;
using System.Collections.Generic;
using System.Globalization;

public sealed class SmeltWait
{
    public int PutIndex = -1, TakeIndex = -1;      // 0-based steps of the plan
    public string Station = "", Output = "";
    public int Count;                              // the results the take waits for
    public float PerSecond;                        // seconds per result
    public float NowLeft;                          // seconds left of what was in the input before the put
    public int Coming, OutNow;                     // results still in the input before the put / in the output now
    public float W = -1f;                          // seconds standing at the take (-1: not counted)
    public string NotCounted = "";                 // the long step between (W not counted)
    public string Line => $"smelt wait: {Station} {Output} take at step {TakeIndex + 1} ~{(W < 0 ? "?" : W.ToString("F0", CultureInfo.InvariantCulture))}s (now {NowLeft:F0}s + {Count}×{PerSecond:F0}s − out {OutNow})";
}

public sealed class SmeltWaitCanDoItem
{
    private static readonly IReadOnlyList<(string Item, int Need)> EmptyCosts = Array.AsReadOnly(new (string, int)[0]);

    public string Do { get; }
    public string Item { get; }
    public int Count { get; }
    public IReadOnlyList<(string Item, int Need)> Costs { get; }

    public SmeltWaitCanDoItem(string doName, string item, int count, IReadOnlyList<(string Item, int Need)> costs)
    {
        Do = doName ?? "";
        Item = item ?? "";
        Count = Math.Max(1, count);
        if (costs == null || costs.Count == 0)
        {
            Costs = EmptyCosts;
        }
        else
        {
            var arr = new (string, int)[costs.Count];
            for (int i = 0; i < costs.Count; i++) arr[i] = (costs[i].Item ?? "", costs[i].Need);
            Costs = Array.AsReadOnly(arr);
        }
    }
}

public static class AIPlanSmeltWait
{
    public const float TellSeconds = 60f;          // 수치 한곳 (design 11장): a wait over this is told
    static readonly HashSet<string> Short = new HashSet<string>(StringComparer.Ordinal) { "craft", "give", "place", "equip", "hold", "unequip", "store", "take", "home", "drop" };

    // perSec(station, output): seconds per result (≤ 0 unknown → not counted); now(station, output): (seconds left, results
    // coming) of what is in the input now; outNow(station, output): results in the output now; fillNeed(gather step): what it
    // still adds (-1 unknown)
    public static List<SmeltWait> Waits(IList<PlanStep> steps, Func<string, string, float> perSec, Func<string, string, (float left, int coming)> now,
        Func<string, string, int> outNow, Func<PlanStep, int> fillNeed)
    {
        var res = new List<SmeltWait>();
        if (steps == null) return res;
        for (int i = 0; i < steps.Count; i++)
        {
            var put = steps[i];
            if (put == null || put.Do != "smelt" || put.Mode != "put") continue;
            int j = -1;
            for (int k = i + 1; k < steps.Count; k++)
                if (steps[k] != null && steps[k].Do == "smelt" && steps[k].Mode == "take" && steps[k].Where == put.Where && steps[k].Item == put.Item) { j = k; break; }
            if (j < 0) continue;
            var w = new SmeltWait { PutIndex = i, TakeIndex = j, Station = put.Where ?? "", Output = put.Item ?? "" };
            for (int k = i + 1; k < j; k++)
            {
                var b = steps[k];
                if (b == null || Short.Contains(b.Do ?? "")) continue;
                if (b.Do == "gather" && fillNeed != null && fillNeed(b) == 0) continue;
                w.NotCounted = b.Text; break;
            }
            w.PerSecond = perSec(w.Station, w.Output);
            var (left, coming) = now(w.Station, w.Output);
            w.NowLeft = Math.Max(0f, left); w.Coming = Math.Max(0, coming); w.OutNow = Math.Max(0, outNow(w.Station, w.Output));
            var take = steps[j];
            int all = w.Coming + Math.Max(0, put.Count);
            int want = take.Count > 0 ? Math.Min(take.Count, w.OutNow + all) : w.OutNow + all;
            w.Count = Math.Max(0, want - w.OutNow);
            if (w.NotCounted == "" && w.PerSecond > 0f)
            {
                // what was in the input comes first (its own time), then the put's results one by one
                if (w.Count <= w.Coming) w.W = w.Coming == 0 ? 0f : Math.Max(0f, w.NowLeft - (w.Coming - w.Count) * w.PerSecond);
                else w.W = w.NowLeft + (w.Count - w.Coming) * w.PerSecond;
            }
            res.Add(w);
        }
        return res;
    }

    // the received plan's event (1-1): over TellSeconds only; canDo: what the plan's later steps can do now (may be "")
    public static string EventText(SmeltWait w, string canDo)
    {
        if (w == null || w.W <= TellSeconds) return null;
        return FormatEvent(w.TakeIndex, w.Output, w.W, w.Count, w.PerSecond, canDo);
    }

    public static string FormatEvent(int takeIndex, string output, float waitSec, int count, float perSec, string canDo)
        => $"받은 계획: {takeIndex + 1}단계 'smelt take {output}'에서 약 {waitSec:F0}초 시설 곁에서 기다리게 됨({output} {count}개, 1개 {perSec:F0}초).{(string.IsNullOrEmpty(canDo) ? "" : " 지금 할 수 있는 일: " + canDo + ".")}";

    public static string FormatEvent(int takeIndex, string output, float waitSec, int count, float perSec, int bagOut, bool canDoReadOk, IReadOnlyList<SmeltWaitCanDoItem> canDo)
        => FormatEvent(takeIndex, output, waitSec, count, perSec, FormatCanDo(output, bagOut, canDoReadOk, canDo));

    // Key identifying one take batch (station + result + put timestamp, scoped by fallback when putUnix is 0).
    public static string TakeKey(string station, string output, long putUnix) => $"{station}|{output}|{putUnix}";

    public static string TakeKey(string station, string output, long putUnix, string fallbackScope)
        => putUnix > 0 || string.IsNullOrEmpty(fallbackScope)
            ? TakeKey(station, output, putUnix)
            : $"{station}|{output}|0:{fallbackScope}";

    // Later craft steps evaluated in order on a single bag snapshot; each doable step deducts its materials before the next.
    public static List<SmeltWaitCanDoItem> ComputeCanDo(IList<(string doName, string item, int count, IList<(string item, int need)> costs)> crafts, IDictionary<string, int> bag)
    {
        var left = new Dictionary<string, int>(StringComparer.Ordinal);
        if (bag != null) foreach (var kv in bag) left[kv.Key] = kv.Value;
        var res = new List<SmeltWaitCanDoItem>();
        if (crafts == null) return res;
        foreach (var c in crafts)
        {
            if (c.costs == null || c.costs.Count == 0) continue;
            bool ok = true;
            var costs = new List<(string, int)>(c.costs.Count);
            foreach (var x in c.costs)
            {
                if ((left.TryGetValue(x.item, out int n) ? n : 0) < x.need) ok = false;
                costs.Add((x.item, x.need));
            }
            if (!ok) continue;
            foreach (var x in c.costs) left[x.item] -= x.need;
            res.Add(new SmeltWaitCanDoItem(c.doName, c.item, Math.Max(1, c.count), costs));
        }
        return res;
    }

    public static string FormatCanDo(string output, int bagOutput, bool readOk, IReadOnlyList<SmeltWaitCanDoItem> canDo)
    {
        if (!readOk) return "";
        if (canDo == null || canDo.Count == 0)
            return $"가방 {output} {bagOutput} — 뒤 단계 가운데 지금 할 수 있는 것 없음";
        var can = new string[canDo.Count];
        for (int i = 0; i < canDo.Count; i++)
        {
            var c = canDo[i];
            var parts = new string[c.Costs.Count];
            for (int j = 0; j < c.Costs.Count; j++) parts[j] = $"{c.Costs[j].Item} {c.Costs[j].Need}";
            can[i] = $"{c.Do} {c.Item} {Math.Max(1, c.Count)} 가능({string.Join(", ", parts)})";
        }
        return $"가방 {output} {bagOutput} — 앞 단계부터 차례로 한 가방에서 셈: {string.Join(", ", can)}";
    }
}
