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
        var fam = new string[n];
        var w = TakeWalk(n);
        for (int i = 0; i < n; i++) { var c = candidates[i]; fam[i] = family(c); w.Xs[i] = x(c); w.Ys[i] = y(c); }
        w.Run(n, fam);
        for (int k = 0; k < n; k++)
        {
            int i = w.Order[k];
            if (w.Group[i] == result.Count) result.Add(new List<T>());
            result[w.Group[i]].Add(candidates[i]);
        }
        _walk = w;
        return result;
    }

    // The group of each candidate only (the index its group has in Components), for callers that need no lists.
    public static int[] ComponentIds<T>(IList<T> candidates, Func<T, int> family, Func<T, int> x, Func<T, int> y)
    {
        int n = candidates.Count;
        var fam = new int[n];   // the families on the way in, the groups on the way out
        if (n == 0) return fam;
        var w = TakeWalk(n);
        for (int i = 0; i < n; i++) { var c = candidates[i]; fam[i] = family(c); w.Xs[i] = x(c); w.Ys[i] = y(c); }
        w.Run(n, fam);
        Array.Copy(w.Group, fam, n);
        _walk = w;
        return fam;
    }

    [ThreadStatic] private static GroupWalk _walk;
    private static GroupWalk TakeWalk(int n) { var w = _walk ?? new GroupWalk(); _walk = null; w.Room(n); return w; }

    // The grouping itself: Order lists the candidates group after group (each group in its walk's order), Group gives each its group.
    private sealed class GroupWalk
    {
        public int[] Xs = Array.Empty<int>(), Ys = Array.Empty<int>(), Group = Array.Empty<int>(), Order = Array.Empty<int>();
        private int[] _next = Array.Empty<int>();                                      // the next candidate in the same cell
        private readonly Dictionary<long, int> _cells = new Dictionary<long, int>();   // a cell's last candidate
        private readonly List<int> _near = new List<int>();

        public void Room(int n)
        {
            if (Xs.Length >= n) return;
            int size = Math.Max(n, Xs.Length * 2);
            Xs = new int[size]; Ys = new int[size]; Group = new int[size]; Order = new int[size]; _next = new int[size];
        }

        public void Run<F>(int n, F[] family)
        {
            var same = EqualityComparer<F>.Default;
            _cells.Clear();
            for (int i = 0; i < n; i++)
            {
                long k = CellKey(Xs[i], Ys[i]);
                _next[i] = _cells.TryGetValue(k, out int last) ? last : -1;
                _cells[k] = i;
                Group[i] = -1;
            }
            int groups = 0, tail = 0;
            for (int i = 0; i < n; i++)
            {
                if (Group[i] >= 0) continue;
                int head = tail;
                Order[tail++] = i; Group[i] = groups;
                while (head < tail)
                {
                    int at = Order[head++];
                    _near.Clear();
                    for (long dx = -1; dx <= 1; dx++)
                        for (long dy = -1; dy <= 1; dy++)
                        {
                            long cx = Xs[at] + dx, cy = Ys[at] + dy;
                            if (cx < int.MinValue || cx > int.MaxValue || cy < int.MinValue || cy > int.MaxValue) continue;
                            if (!_cells.TryGetValue(CellKey((int)cx, (int)cy), out int j)) continue;
                            for (; j >= 0; j = _next[j]) if (Group[j] < 0 && same.Equals(family[at], family[j])) _near.Add(j);
                        }
                    _near.Sort();
                    foreach (int j in _near) { Group[j] = groups; Order[tail++] = j; }
                }
                groups++;
            }
        }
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
