// AIBlockCarry — 블록 200개 들고 다니기 (2026-11-24 사용자 "가방에 항상 블록을 200개 정도는 들고다니게"; work/2026-11/2026-11-24-물건너기-설계
// design.md 4절 · 12절). Unity-free (core-tests XF BC). The game side: AIShare.Tidy.cs (the tidy keeps them), AIPlanner.Share.cs (the take
// before leaving a base and at the plan's end T1), AIFillCrossGame (which items fill water).
//
// The rules (사용자 결정 11절 · 12절):
//   - the fill blocks (wall blocks that fill water and make ground; bridges not counted) together, Keep (200) in the bag at every tidy —
//     the first kinds of the bag take the keep (the widen keep's KeepShare), the widen's own keep on top (its PlanNeed);
//   - the LLM's stash (true / a number) or store / drop below it is followed (12절 3): a stash names the item → its keep is the stash's;
//     and that plan does not take blocks again when it leaves (no in-and-out); the next plan keeps 200 again;
//   - below RefillBelow (150) when leaving a base (and at the plan's end T1 at the main base): taken from the base chests up to Keep,
//     never mined on purpose; no chest holds one → a fact, nothing taken;
//   - the kind: the most of the walls seen round the destination whose block a base chest holds, else the most in the base chests; a
//     kind already in the bag is not changed (only the shortfall is taken).
using System;
using System.Collections.Generic;

public static class AIBlockCarry
{
    public const int Keep = 200, RefillBelow = 150, AroundR = 16;

    /// <summary>How many to take now: 0 at RefillBelow or more, else up to Keep.</summary>
    public static int Want(int have) => have < RefillBelow ? Keep - Math.Max(0, have) : 0;

    /// <summary>Design 4-2: the keep of one fill-block row of the bag at a tidy — the first rows take what they hold of Keep, the next the
    /// rest (left: -1 before the first). The widen keep's rule (AIBaseWiden.KeepShare).</summary>
    public static int KeepShare(int bag, ref int left)
    {
        if (bag <= 0) return 0;
        if (left < 0) left = Keep;
        int k = Math.Min(left, bag); left -= k;
        return k;
    }

    /// <summary>12절 3: the plan said to put a fill block (a stash true / a number, or a store / drop step of one) — it takes none again
    /// while it lasts.</summary>
    public static bool PlanPutsBlocks(IEnumerable<(string doKind, string item)> steps, IEnumerable<(string item, int stash)> stash, Func<string, bool> isFillBlock)
    {
        // 검수 S1: a store with no item (or "none") puts everything storable — blocks too
        if (steps != null) foreach (var s in steps) if ((s.doKind == "store" || s.doKind == "drop") && isFillBlock(s.item ?? "") || s.doKind == "store" && (string.IsNullOrEmpty(s.item) || s.item == "none" || s.item == "null")) return true;
        if (stash != null) foreach (var s in stash) if (s.stash >= 0 && isFillBlock(s.item ?? "")) return true;
        return false;
    }

    /// <summary>Design 4-4: the kind to take — the fill block of the walls seen most round the destination (nearWalls: block item → tiles)
    /// that the chests hold (stock: item → may take), else the most in the chests; "" none. Ties: the item name (one order).</summary>
    public static string PickKind(IDictionary<string, int> nearWalls, IDictionary<string, int> stock)
    {
        string best = ""; int bn = 0;
        if (nearWalls != null && stock != null)
            foreach (var kv in nearWalls)
                if (kv.Value > 0 && stock.TryGetValue(kv.Key, out int s) && s > 0 && (kv.Value > bn || kv.Value == bn && string.CompareOrdinal(kv.Key, best) < 0)) { best = kv.Key; bn = kv.Value; }
        if (best != "") return best;
        if (stock != null)
            foreach (var kv in stock)
                if (kv.Value > bn || kv.Value == bn && kv.Value > 0 && string.CompareOrdinal(kv.Key, best) < 0) { best = kv.Key; bn = kv.Value; }
        return bn > 0 ? best : "";
    }

    /// <summary>The take rows for `want` of `item`: the chests nearest first (rows: x, y, item, may — BlocksTakeable's), each its count.</summary>
    public static List<(int x, int y, int n)> Takes(IList<(int x, int y, string item, int may)> rows, string item, int want)
    {
        var l = new List<(int x, int y, int n)>();
        if (rows == null || want <= 0) return l;
        foreach (var r in rows)
        {
            if (r.item != item || r.may <= 0) continue;
            int k = Math.Min(want, r.may); l.Add((r.x, r.y, k)); want -= k;
            if (want <= 0) break;
        }
        return l;
    }


    /// <summary>검수 I2: the destination tile of a leaving step's where (4-4) — the place form AIPlaces.Parse reads (tile / water / an object
    /// @x,y / ore: its tile; rect / line: the centre), else the first "x,y" in it (a chest:x,y take, a free form). false: a named place with no
    /// tile (base, core, farm, here, a plan slot) or none — the kind is then the most in the chests.</summary>
    public static bool DestTile(string where, out int x, out int y)
    {
        x = 0; y = 0;
        if (string.IsNullOrWhiteSpace(where)) return false;
        if (AIPlaces.Parse(where, out var r, out _) && r != null)
        {
            if (r.HasTile) { x = r.X; y = r.Y; return true; }
            if (r.IsShape) { x = (int)Math.Floor((r.X + r.X2) / 2.0); y = (int)Math.Floor((r.Y + r.Y2) / 2.0); return true; }
            return false;
        }
        var m = System.Text.RegularExpressions.Regex.Match(where, @"(-?\d+)\s*,\s*(-?\d+)");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out x) || !int.TryParse(m.Groups[2].Value, out y)) { x = 0; y = 0; return false; }
        return true;
    }

    // the words (5절): the PLAN insert line's part and the report event
    // 검수 S8: have — the bag before this row (the rows before it added), so several chests add up
    public static string TakeWords(string item, int have, int n, int x, int y) => $"메우기 블록 {have}→{have + n} 채움({item} {n}개, 상자 {x},{y})";
    public static string NoneWords(int have) => $"메우기 블록 가방 {have}개, 기지 상자에 꺼낼 메우기 블록 없음(일부러 캐러 가지 않음)";
}
