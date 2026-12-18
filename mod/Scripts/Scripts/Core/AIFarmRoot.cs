// AIFarmRoot — a big root over a plot of the field (Unity-free, Tools/core-tests FARMROOT). A plot in view with a big root on it is
// neither watered nor planted (the presses there change nothing): it is a tile to cut. The farm goal cuts it with the root cut
// (RootSkill) and goes on with the plot. A plot with a crop on it stays a crop plot (no cut there; the end words name the root). A cut
// that fails, a body that cannot hold what cuts a root, or a plot covered again after MaxCuts cuts in one goal step, is left out of the
// counts for that step and named in the end words.
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public static class AIFarmRootRule
{
    public const int MaxCuts = 3;   // cuts of one plot in one goal step; covered again after them: left out
    public const int OuterSearchMaxDepth = 4;
    static readonly int2[] Dirs4 = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };

    /// <summary>A plot read in view is a tile to cut (not to water or plant) when a big root lies on it and no crop does (a crop plot stays
    /// one: harvested and watered as it is, not cut).</summary>
    public static bool Covered(bool inView, bool root, bool crop) => inView && root && !crop;

    /// <summary>Whether a tile in a mode-specified range step is blocked by a big root that must be cut first.</summary>
    public static bool RangeCovers(string mode, string item, bool inView, bool hasRoot, bool isPlot, bool hasDug, bool hasCrop, bool watered, bool blocked, bool groundHoeable, bool hasStand)
    {
        if (!inView || !hasRoot) return false;
        if (mode == "plant") return isPlot && !hasCrop;
        if (mode == "water") return isPlot && !hasCrop && !watered && (string.IsNullOrEmpty(item) || item == "all" || item == "ground");
        if (mode == "hoe") return !isPlot && !hasDug && !blocked && groundHoeable && hasStand;
        return false;
    }

    /// <summary>Resolves candidate roots to reachable outer cuttable roots: keeps directly reachable candidates,
    /// expands unreachable inner roots via 4-way BFS (up to maxDepth) through adjacent cuttable roots to find reachable outer roots,
    /// and excludes completely isolated roots (optionally recording them in isolated).</summary>
    public static List<int2> ResolveOuterCuttable(
        IEnumerable<int2> candidates,
        Func<int2, bool> isCuttableRoot,
        Func<int2, bool> isReachableRoot,
        int maxDepth = OuterSearchMaxDepth,
        List<int2> isolated = null)
    {
        var result = new List<int2>();
        if (candidates == null || isReachableRoot == null) return result;
        var added = new HashSet<int2>();
        var isolatedAdded = isolated != null ? new HashSet<int2>() : null;
        int limit = maxDepth < 0 ? 0 : maxDepth;
        foreach (var c in candidates)
        {
            if (isCuttableRoot != null && !isCuttableRoot(c)) continue;
            if (isReachableRoot(c))
            {
                if (added.Add(c)) result.Add(c);
                continue;
            }
            bool foundForC = false;
            if (limit > 0 && isCuttableRoot != null)
            {
                var visited = new HashSet<int2> { c };
                var queue = new Queue<(int2 tile, int depth)>();
                queue.Enqueue((c, 0));
                while (queue.Count > 0)
                {
                    var (cur, depth) = queue.Dequeue();
                    if (depth >= limit) continue;
                    for (int i = 0; i < 4; i++)
                    {
                        var nxt = cur + Dirs4[i];
                        if (!visited.Add(nxt) || !isCuttableRoot(nxt)) continue;
                        if (isReachableRoot(nxt))
                        {
                            foundForC = true;
                            if (added.Add(nxt)) result.Add(nxt);
                        }
                        else if (depth + 1 < limit)
                        {
                            queue.Enqueue((nxt, depth + 1));
                        }
                    }
                }
            }
            if (!foundForC && isolated != null && isolatedAdded.Add(c))
                isolated.Add(c);
        }
        return result;
    }
}

/// <summary>One member's cuts of field roots in one goal step (a new goal revision starts it over): the cuts done and the failed ones,
/// and what leaves a covered plot out of the counts.</summary>
public sealed class FarmRootBook
{
    int _rev = int.MinValue;
    readonly Dictionary<int2, int> _cuts = new Dictionary<int2, int>();
    readonly Dictionary<int2, string> _failed = new Dictionary<int2, string>();
    readonly HashSet<int2> _offered = new HashSet<int2>();
    void Rev(int revision) { if (revision != _rev) { _rev = revision; _cuts.Clear(); _failed.Clear(); _offered.Clear(); } }

    /// <summary>The farm goal offered the cut of this plot (only those are counted when a root cut ends).</summary>
    public void Offered(int revision, int2 t) { Rev(revision); _offered.Add(t); }
    public bool WasOffered(int revision, int2 t) => revision == _rev && _offered.Contains(t);
    public void Cut(int revision, int2 t) { Rev(revision); _cuts[t] = Cuts(revision, t) + 1; _failed.Remove(t); }
    public void Fail(int revision, int2 t, string why) { Rev(revision); _failed[t] = string.IsNullOrEmpty(why) ? "까닭 기록 없음" : why; }
    public int Cuts(int revision, int2 t) => revision == _rev && _cuts.TryGetValue(t, out int n) ? n : 0;

    public const string ProtectedRootWhy = "기지 둘레·문 옆 큰 뿌리 보호";

    /// <summary>The covered plots in view by this step: to cut, or left out with why — protected perimeter/door-side roots, a cut that failed,
    /// covered again after MaxCuts cuts, or noHand (why the body cannot hold what cuts a root now; null: it can). The one count the end and the cut options read.</summary>
    public void Sort(int revision, IEnumerable<int2> covered, string noHand, List<int2> cut, List<(int2 t, string why)> left, Func<int2, bool> isProtected = null)
    {
        if (covered == null) return;
        foreach (var t in covered)
        {
            string why = (isProtected != null && isProtected(t))
                ? ProtectedRootWhy
                : (LeftOut(revision, t) ?? (noHand != null ? $"캐기 못 함({noHand})" : null));
            if (why == null) cut?.Add(t); else left?.Add((t, why));
        }
    }

    /// <summary>Why a covered plot is left out of this step's counts — the cut failed, or it was covered again after MaxCuts cuts; null:
    /// it is to cut.</summary>
    public string LeftOut(int revision, int2 t)
    {
        if (revision != _rev) return null;
        if (_failed.TryGetValue(t, out var why)) return $"캐기 실패({why})";
        int n = Cuts(revision, t);
        return n >= AIFarmRootRule.MaxCuts ? $"캔 뒤 다시 덮임({n}번 캠)" : null;
    }
}

public static class FarmRootWords
{
    public const int MaxChars = 160;
    /// <summary>The covered plots left out, for the end words: ", 큰 뿌리 덮인 밭 칸 (16,-5) 캐기 실패(곡괭이 없음) — 이 단계 셈에서 뺌"; "" with none.
    /// Over MaxChars the last plots go whole, counted ("외 n칸"); the first is always said.</summary>
    public static string Left(IReadOnlyList<(int2 t, string why)> left)
    {
        if (left == null || left.Count == 0) return "";
        var parts = new List<string>();
        foreach (var x in left) parts.Add($"({x.t.x},{x.t.y}) {x.why}");
        string S(int n) => string.Join(", ", parts.GetRange(0, n)) + (n < parts.Count ? $" 외 {parts.Count - n}칸" : "");
        int shown = parts.Count; while (shown > 1 && S(shown).Length > MaxChars) shown--;
        return $", 큰 뿌리 덮인 밭 칸 {S(shown)} — 이 단계 셈에서 뺌";
    }

    public static string RangeBlocked(IReadOnlyList<(int2 t, string why)> left)
    {
        if (left == null || left.Count == 0) return "";
        var parts = new List<string>();
        foreach (var x in left) parts.Add($"({x.t.x},{x.t.y}) {x.why}");
        string S(int n) => string.Join(", ", parts.GetRange(0, n)) + (n < parts.Count ? $" 외 {parts.Count - n}칸" : "");
        int shown = parts.Count; while (shown > 1 && S(shown).Length > MaxChars) shown--;
        return $", 큰 뿌리 못 캔 칸 {S(shown)}";
    }

    /// <summary>Crop plots a big root lies on (cut not offered, the crop tended as it is): ", 작물 위 큰 뿌리 (3,4) — 캐지 않음"; "" with none.</summary>
    public static string OnCrop(IReadOnlyList<int2> tiles)
    {
        if (tiles == null || tiles.Count == 0) return "";
        var parts = new List<string>();
        foreach (var t in tiles) { if (parts.Count >= 4) { parts.Add("…"); break; } parts.Add($"({t.x},{t.y})"); }
        return $", 작물 위 큰 뿌리 {string.Join(" ", parts)} — 캐지 않음";
    }
}
