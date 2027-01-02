// AIWayMemory.Basis — read-only failure memory provenance lookup for step results (IStepBasis). Unity-free.
using System;
using System.Collections.Generic;

public static partial class WayNotes
{
    public static bool WhereTile(string where, out int x, out int y)
    {
        x = y = 0;
        if (string.IsNullOrEmpty(where)) return false;
        string tail = null;
        if (where.StartsWith("tile:", StringComparison.Ordinal)) tail = where.Substring(5);
        else if (where.StartsWith("chest:", StringComparison.Ordinal)) tail = where.Substring(6);
        else if (where.StartsWith("ore:", StringComparison.Ordinal)) tail = where.Substring(4);
        else if (where.StartsWith("water:", StringComparison.Ordinal)) tail = where.Substring(6);
        else if (where.StartsWith("station:", StringComparison.Ordinal) || where.StartsWith("pot:", StringComparison.Ordinal))
        {
            int at = where.LastIndexOf('@');
            if (at > 0 && at + 1 < where.Length) tail = where.Substring(at + 1);
        }
        return !string.IsNullOrEmpty(tail) && Cell(tail, out x, out y);
    }
}

public sealed class StepBasisWay : IStepBasis
{
    readonly Func<AIWayMemory> _memOf;
    public StepBasisWay(Func<AIWayMemory> memOf) { _memOf = memOf; }

    public StepBasis Of(in StepEndIn x)
    {
        if (x.Path == StepPath.Finished || x.Path == StepPath.UpperStop || x.Path == StepPath.EmptyPass
            || x.Path == StepPath.Defer || x.Path == StepPath.Cleared)
            return new StepBasis { Words = x.Basis ?? "", BaseWords = x.Basis ?? "" };

        if (x.Why == StepWhy.MaterialShort || ((x.GoalDo == "craft" || x.GoalDo == "smelt") && x.Path != StepPath.AreaEnd))
            return default;

        var mem = _memOf?.Invoke();
        if (mem == null) return new StepBasis { Words = x.Basis ?? "", BaseWords = x.Basis ?? "" };

        if (x.Path == StepPath.AreaEnd)
        {
            if (x.GroundCut > 0 && x.CutTiles != null && x.CutTiles.Count > 0)
            {
                var basis = AreaGroundBasis(mem, x);
                if (!string.IsNullOrEmpty(basis.Words)) return basis;
            }
            if (x.GoalDo == "farm" && x.HeldCut > 0 && x.HeldTiles != null && x.HeldTiles.Count > 0)
            {
                var basis = AreaHeldBasis(mem, x);
                if (!string.IsNullOrEmpty(basis.Words)) return basis;
            }
            return new StepBasis { Words = x.Basis ?? "", BaseWords = x.Basis ?? "" };
        }

        if (x.Path == StepPath.ExecBlocked || x.Path == StepPath.CannotStart)
        {
            if ((x.GoalDo == "store" || x.GoalDo == "take") && WayNotes.WhereTile(x.Where, out int cx, out int cy))
            {
                var r = FindTile(mem, cx, cy, WayReason.PlanNone, WayReason.Failed);
                if (r != null) return FromRecord(r, x.Unix, x.Detail);
            }
            if ((x.GoalDo == "goto" || x.GoalDo == "explore" || x.GoalDo == "gather" || x.GoalDo == "home" || x.GoalDo == "recover_grave")
                && WayNotes.WhereTile(x.Where, out int gx, out int gy))
            {
                var r = FindTile(mem, gx, gy, WayReason.TripStop, WayReason.PlanNone);
                if (r != null) return FromRecord(r, x.Unix, x.Detail);
            }
        }

        return new StepBasis { Words = x.Basis ?? "", BaseWords = x.Basis ?? "" };
    }

    static StepBasis AreaGroundBasis(AIWayMemory mem, in StepEndIn x)
    {
        var tiles = new HashSet<(int x, int y)>();
        foreach (var t in x.CutTiles) tiles.Add((t.x, t.y));
        string seed = x.Ended?.Item ?? "";
        var matched = new List<WayFail>();
        foreach (var r in mem.Live)
        {
            if (r.Reason != WayReason.GroundMismatch || r.Place.Kind != WayPlaceKind.Tile) continue;
            if (!tiles.Contains((r.Place.X, r.Place.Y))) continue;
            if (seed != "" && r.Sub != seed) continue;
            matched.Add(r);
        }
        return AggregateArea(matched, x.Basis, x.Unix, "땅이 씨앗과 안 맞음", "GroundMismatch");
    }

    static StepBasis AreaHeldBasis(AIWayMemory mem, in StepEndIn x)
    {
        var tiles = new HashSet<(int x, int y)>(x.HeldTiles);
        string mode = x.Ended?.Mode ?? "";
        var matched = new List<WayFail>();
        foreach (var r in mem.Live)
        {
            if (!AIWayMemory.IsFarmTileReason(r.Reason) || r.Place.Kind != WayPlaceKind.Tile) continue;
            if (!tiles.Contains((r.Place.X, r.Place.Y))) continue;
            if (r.Reason != WayReason.NoStand && mode != "" && r.Sub != mode) continue;
            matched.Add(r);
        }
        return AggregateArea(matched, x.Basis, x.Unix, "보류 칸", matched.Count > 0 ? matched[0].Reason.ToString() : "");
    }

    static StepBasis AggregateArea(List<WayFail> matched, string existingBasis, long nowUnix, string fallbackHead, string reason)
    {
        if (matched.Count == 0) return default;
        long since = 0; int maxCount = 0;
        var seenTiles = new HashSet<(int x, int y)>();
        var seenBlocks = new HashSet<string>(StringComparer.Ordinal);
        var blockList = new List<string>();
        foreach (var r in matched)
        {
            if (r.Place.Kind == WayPlaceKind.Tile) seenTiles.Add((r.Place.X, r.Place.Y));
            if (r.FirstUnix > 0 && (since == 0 || r.FirstUnix < since)) since = r.FirstUnix;
            if (r.Count > maxCount) maxCount = r.Count;
            string bl = !string.IsNullOrEmpty(r.Ev.Blocks) ? r.Ev.Blocks : WayNotes.Say(r.Reason);
            if (!string.IsNullOrEmpty(bl) && seenBlocks.Add(bl)) blockList.Add(bl);
        }
        int tileCount = seenTiles.Count > 0 ? seenTiles.Count : matched.Count;
        string blocks = string.Join(", ", blockList);
        string rel = since > 0 ? AIClockWords.Rel(since, nowUnix) : "";
        string words;
        string baseWords = "";
        if (!string.IsNullOrEmpty(existingBasis))
        {
            string tail = rel != "" ? $"실패 기억 {tileCount}칸, 최대 {maxCount}회, 첫 기록 {rel}" : $"실패 기억 {tileCount}칸, 최대 {maxCount}회";
            words = $"{existingBasis} ({tail})";
            baseWords = existingBasis;
        }
        else
        {
            string meta = rel != "" ? $"최대 {maxCount}회, 첫 기록 {rel}" : $"최대 {maxCount}회";
            words = blocks != "" ? $"{fallbackHead} {tileCount}칸({blocks}, {meta})" : $"{fallbackHead} {tileCount}칸({meta})";
        }
        return new StepBasis { Words = words, BaseWords = baseWords, Blocks = blocks, SinceUnix = since, Count = maxCount, Reason = reason };
    }

    static WayFail FindTile(AIWayMemory mem, int x, int y, WayReason primary, WayReason secondary)
    {
        WayFail p = null, s = null;
        foreach (var r in mem.Live)
        {
            if (r.Place.Kind != WayPlaceKind.Tile || r.Place.X != x || r.Place.Y != y) continue;
            if (r.Reason == primary && (p == null || r.LastUnix > p.LastUnix || (r.LastUnix == p.LastUnix && r.Id > p.Id))) p = r;
            else if (r.Reason == secondary && (s == null || r.LastUnix > s.LastUnix || (r.LastUnix == s.LastUnix && r.Id > s.Id))) s = r;
        }
        return p ?? s;
    }

    static StepBasis FromRecord(WayFail r, long nowUnix, string detail) => new StepBasis
    {
        Words = FormatProvenance(r, nowUnix, detail),
        Blocks = r.Ev.Blocks ?? "",
        SinceUnix = r.FirstUnix,
        Count = r.Count,
        Reason = r.Reason.ToString(),
    };

    static string FormatProvenance(WayFail r, long nowUnix, string detail)
    {
        string say = WayNotes.Say(r.Reason);
        string rel = r.FirstUnix > 0 ? AIClockWords.Rel(r.FirstUnix, nowUnix) : "";
        string head = rel != "" ? $"{say} {r.Count}회(첫 기록 {rel})" : $"{say} {r.Count}회";
        string blocks = (r.Ev.Blocks ?? "").Trim();
        if (blocks == "" || (!string.IsNullOrEmpty(detail) && detail.IndexOf(blocks, StringComparison.Ordinal) >= 0))
            return head;
        return $"{head} — {blocks}";
    }
}
