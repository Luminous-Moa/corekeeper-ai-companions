// AIFarmGroundWords — the words of a plant step whose empty tiles are not the named seed's ground (Unity-free, Tools/core-tests
// FarmPlanTests): ", 빈 칸 6칸은 Dirt — CarrockSeed는 Stone에서만 자람 — 화면 안 밭 계획 칸 중 일굴 수 있는 Stone 땅 2칸(3,4 5,4)", or for a
// seed that is no crop of the farm plan ", … — CarrockSeed는 밭 계획 작물이 아니라 일굴 계획 칸 없음 — <how to ask for the plan again>".
using System.Collections.Generic;
using Unity.Mathematics;

public static class AIFarmGroundWords
{
    public const string PlanRoom = "밭 계획 칸", BaseRoom = "기지 밭 자리";   // where a hoe step tills: the plan's tiles, else the base's farm room

    /// <summary>The plant step's words inside "범위 안 심을 빈 칸 0(…)" over one meaning of 빈 칸, the empty plots in view (empty, each
    /// with its ground): those in the step's range (inRange) by count, the seeds in the bag, then note(the range's tiles) — the ground
    /// words of the range's tiles the seed does not grow on; when some empty plot in view lies outside the range, how many and by
    /// ground (the seed's grounds as one count, every other ground by name; grounds null: not known, the count only).
    /// "빈 밭 칸 6, 씨앗 가방 28, 빈 칸 6칸은 Crystal — …" / "범위 안 빈 밭 칸 0, 씨앗 가방 24, 범위 밖 보이는 빈 밭 칸 9칸(이 씨앗이 자라는
    /// 땅 3칸, Crystal 6칸)".</summary>
    public static string EmptyWords(IReadOnlyList<(int x, int y, string ground)> empty, System.Func<int, int, bool> inRange, IReadOnlyList<string> grounds, int seedsBag, System.Func<List<int2>, string> note)
    {
        var mine = new List<int2>();
        int outside = 0, fit = 0;
        var other = new SortedDictionary<string, int>(System.StringComparer.Ordinal);
        if (empty != null)
            foreach (var t in empty)
            {
                if (inRange == null || inRange(t.x, t.y)) { mine.Add(new int2(t.x, t.y)); continue; }
                outside++;
                string g = t.ground ?? "";
                if (grounds == null) continue;
                bool grows = false; foreach (var s in grounds) if (s == g) { grows = true; break; }
                if (grows) fit++; else other[g] = (other.TryGetValue(g, out int c) ? c : 0) + 1;
            }
        string text = $"{(outside == 0 ? "빈 밭 칸" : "범위 안 빈 밭 칸")} {mine.Count}, 씨앗 가방 {seedsBag}{note?.Invoke(mine) ?? ""}";
        if (outside == 0) return text;
        var parts = new List<string>();
        if (grounds != null && fit > 0) parts.Add($"이 씨앗이 자라는 땅 {fit}칸");
        foreach (var kv in other) parts.Add($"{(kv.Key == "" ? "땅 모름" : kv.Key)} {kv.Value}칸");
        return text + $", 범위 밖 보이는 빈 밭 칸 {outside}칸{(parts.Count == 0 ? "" : $"({string.Join(", ", parts)})")}";
    }

    /// <summary>cut: the cut tiles by their ground; grounds: the seed's; tillable: the tiles of that ground a hoe step would till now in
    /// view (null: not known), at: a few of them; room: where the hoe step tills (PlanRoom, BaseRoom); fixLeft: the farm plan's fix tiles
    /// still to turn to those grounds (the ground fix; 0: no words).</summary>
    public static string Note(int cutCount, IReadOnlyDictionary<string, int> cut, string seed, IReadOnlyList<string> grounds, int? tillable, IReadOnlyList<int2> at, string room, int fixLeft = 0)
    {
        string g = Grounds(grounds);
        string where = tillable == null ? "모름" : tillable.Value == 0 ? "0칸" : $"{tillable.Value}칸({Tiles(at)})";
        return $"{Head(cutCount, cut, seed, g)} — 화면 안 {room} 중 일굴 수 있는 {g} 땅 {where}" + (fixLeft > 0 ? $" — 바닥 고르기 남은 {fixLeft}칸({g}으로 바꿀 칸)" : "");
    }

    /// <summary>A seed that is no crop of the farm plan: the hoe tills the plan's tiles only, so none is tilled for it — ask: how to ask for
    /// the plan made again (or that it was made again for these seeds already).</summary>
    public static string OutOfPlan(int cutCount, IReadOnlyDictionary<string, int> cut, string seed, IReadOnlyList<string> grounds, string ask)
        => $"{Head(cutCount, cut, seed, Grounds(grounds))} — {seed}는 밭 계획 작물이 아니라 일굴 계획 칸 없음 — {ask}";

    static string Head(int cutCount, IReadOnlyDictionary<string, int> cut, string seed, string g)
    {
        var kinds = new List<string>();
        if (cut != null) { var keys = new List<string>(cut.Keys); keys.Sort(System.StringComparer.Ordinal); foreach (var k in keys) kinds.Add(cut.Count > 1 ? $"{k} {cut[k]}" : k); }
        return $", 빈 칸 {cutCount}칸은 {(kinds.Count == 0 ? "?" : string.Join(", ", kinds))} — {seed}는 {g}에서만 자람";
    }

    static string Grounds(IReadOnlyList<string> grounds) => grounds == null || grounds.Count == 0 ? "?" : string.Join("·", grounds);

    static string Tiles(IReadOnlyList<int2> at)
    {
        var l = new List<string>();
        if (at != null) foreach (var t in at) l.Add($"{t.x},{t.y}");
        return string.Join(" ", l);
    }
}
