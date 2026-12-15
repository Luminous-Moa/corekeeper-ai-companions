using System;
using System.Collections.Generic;

// Spatial grouping only: eligibility and value remain with the observation/action producers and the model.
public static class AIGatheringRules
{
    public static string LimitForm(string action, int target, int maximum, int order = -1)
    {
        if (order != -1 && order < 1) return "max_order는 생략하거나 원래 HostOrder의 양의 정수 ID여야 함";
        if (order >= 1 && maximum == -1) return "max_order는 max_count와 함께만 사용";
        if (maximum == -1) return null;
        if (action != "gather") return "max_count는 gather의 명시 상한에만 사용";
        if (maximum < 1) return "max_count는 생략하거나 양의 정수여야 함";
        if (target > maximum) return "채집 목표량이 명시 상한보다 큼";
        return null;
    }
    public static string LimitReason(int maximum, long acquired, int nextMaximum)
    {
        if (maximum < 0) return null;
        long left = (long)maximum - acquired;
        if (left <= 0) return $"명시 확보 상한 {maximum}개에 도달함(관측 {acquired}). 새 채집 대상 시작 보류";
        if (nextMaximum < 0) return $"명시 상한까지 {left}개 남음. 다음 단일 채집의 최대 산출량을 확인하지 못해 초과하지 않는다고 보장할 수 없음: 실행 보류";
        if (nextMaximum > left) return $"명시 상한까지 {left}개 남지만 다음 단일 물품은 최대 {nextMaximum}개. 부분 회수가 보장되지 않아 실행 보류";
        return null;
    }
    public static string LimitReasonShape(int maximum, long acquired, int nextMaximum)
    {
        if (maximum < 0) return null;
        long left = (long)maximum - acquired;
        if (left <= 0) return "명시 확보 상한 #개에 도달함(관측 #). 새 채집 대상 시작 보류";
        if (nextMaximum < 0) return "명시 상한까지 #개 남음. 다음 단일 채집의 최대 산출량을 확인하지 못해 초과하지 않는다고 보장할 수 없음: 실행 보류";
        if (nextMaximum > left) return "명시 상한까지 #개 남지만 다음 단일 물품은 최대 #개. 부분 회수가 보장되지 않아 실행 보류";
        return null;
    }
    // Same or touching grid cells of one family form one visible patch, including diagonal neighbours. The groups come in the
    // order of their first candidate, each group's members in breadth-first order from it, a member's unseen neighbours in
    // ascending candidate order (AIGathering re-sorts a group by distance with an unstable sort, so this order is kept exactly).
    // 모드성능 2차 R1 P1 (design-2.md 3-①): each family is read once (was twice per pair: an enum ToString each, O(N²) — Claude's
    // 205 remembered ores were the "cands:breakables>cands:memores" step of 20-40 ms) and a member's neighbours are found through
    // the cells around it (a cell → candidate index list), sorted ascending: the same groups, the same members in the same order
    // as the pairwise scan (core-tests GR1-GR3 against that scan).
    public static List<List<T>> Components<T>(IList<T> candidates, Func<T, string> family, Func<T, int> x, Func<T, int> y)
    {
        int n = candidates.Count;
        var result = new List<List<T>>();
        if (n == 0) return result;
        var fam = new string[n]; var xs = new int[n]; var ys = new int[n];
        var cells = new Dictionary<long, List<int>>(n);
        for (int i = 0; i < n; i++)
        {
            var c = candidates[i];
            fam[i] = family(c); xs[i] = x(c); ys[i] = y(c);
            long k = CellKey(xs[i], ys[i]);
            if (!cells.TryGetValue(k, out var l)) cells[k] = l = new List<int>(1);
            l.Add(i);   // ascending: i grows
        }
        var seen = new bool[n];
        var near = new List<int>();
        var pending = new Queue<int>();
        for (int i = 0; i < n; i++)
        {
            if (seen[i]) continue;
            var cluster = new List<T>();
            pending.Enqueue(i); seen[i] = true;
            while (pending.Count > 0)
            {
                int at = pending.Dequeue(); cluster.Add(candidates[at]);
                near.Clear();
                for (long dx = -1; dx <= 1; dx++)
                    for (long dy = -1; dy <= 1; dy++)
                    {
                        long cx = xs[at] + dx, cy = ys[at] + dy;
                        if (cx < int.MinValue || cx > int.MaxValue || cy < int.MinValue || cy > int.MaxValue) continue;
                        if (!cells.TryGetValue(CellKey((int)cx, (int)cy), out var l)) continue;
                        foreach (int j in l) if (!seen[j] && string.Equals(fam[at], fam[j])) near.Add(j);
                    }
                near.Sort();
                foreach (int j in near) { seen[j] = true; pending.Enqueue(j); }
            }
            result.Add(cluster);
        }
        return result;
    }
    private static long CellKey(int x, int y) => ((long)x << 32) ^ (uint)y;

    // Positive observed inventory deltas are distinct from completed target counts, and survive later spending.
    public static void Observe<T>(Dictionary<T, int> previous, IDictionary<T, int> current, Dictionary<T, long> received)
    {
        foreach (var kv in current)
        {
            previous.TryGetValue(kv.Key, out int before);
            long add = (long)kv.Value - before;
            if (add > 0) { received.TryGetValue(kv.Key, out long old); received[kv.Key] = old + add; }
        }
        previous.Clear(); foreach (var kv in current) previous[kv.Key] = kv.Value;
    }
}
