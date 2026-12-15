// Core way value, unified block classification, and wording rules (Unity-free).
using System;
using System.Collections.Generic;

public readonly struct WayWalls
{
    public readonly int Natural;
    public readonly int Placed;
    public readonly int Root;
    public readonly int Objects;

    public int Total => Natural + Placed + Root + Objects;
    public int WallsOnly => Natural + Placed;
    public bool Any => Total > 0;

    public WayWalls(int natural, int placed = 0, int root = 0, int objects = 0)
    {
        Natural = natural < 0 ? 0 : natural;
        Placed = placed < 0 ? 0 : placed;
        Root = root < 0 ? 0 : root;
        Objects = objects < 0 ? 0 : objects;
    }
}

public enum WayCut
{
    None = 0,
    WindowEdge = 1,
    UnseenFront = 2,
}

public readonly struct WayValue
{
    public readonly bool Reaches;
    public readonly int KnownTiles;
    public readonly WayWalls KnownWalls;
    public readonly float KnownSeconds;
    public readonly WayCut Cut;
    public readonly int? EstTiles;
    public readonly float? EstSeconds;
    public readonly float At;

    public bool HasEstimate => Cut != WayCut.None && EstTiles.HasValue && EstTiles.Value > 0;
    public bool IsPartial => Cut != WayCut.None;

    public WayValue(bool reaches, int knownTiles, WayWalls knownWalls, float knownSeconds, WayCut cut, int? estTiles, float? estSeconds, float at)
    {
        Reaches = reaches;
        KnownTiles = knownTiles < 0 ? 0 : knownTiles;
        KnownWalls = knownWalls;
        KnownSeconds = knownSeconds < 0f ? 0f : knownSeconds;
        Cut = cut;
        EstTiles = estTiles;
        EstSeconds = estSeconds;
        At = at;
    }
}

public static partial class AIWayRules
{
    public const float WalkSpeed = AIMoveEstimate.WalkSpeed;

    public static WayValue FromKnown(int knownTiles, WayWalls walls, float knownDigSeconds, int fillCount, float fillSecEach, float at)
    {
        int tiles = knownTiles < 0 ? 0 : knownTiles;
        float dig = knownDigSeconds < 0f ? 0f : knownDigSeconds;
        int fills = fillCount < 0 ? 0 : fillCount;
        float fillSec = fillSecEach < 0f ? 0f : fillSecEach;
        float sec = tiles / WalkSpeed + dig + fills * fillSec;
        return new WayValue(true, tiles, walls, sec, WayCut.None, null, null, at);
    }

    public static WayValue FromPartial(int knownTiles, WayWalls walls, float knownDigSeconds, int fillCount, float fillSecEach, WayCut cut, int estRestTiles, float at)
    {
        int tiles = knownTiles < 0 ? 0 : knownTiles;
        float dig = knownDigSeconds < 0f ? 0f : knownDigSeconds;
        int fills = fillCount < 0 ? 0 : fillCount;
        float fillSec = fillSecEach < 0f ? 0f : fillSecEach;
        float sec = tiles / WalkSpeed + dig + fills * fillSec;
        bool hasEst = cut != WayCut.None && estRestTiles > 0;
        int? estT = hasEst ? estRestTiles : (int?)null;
        float? estS = hasEst ? estRestTiles / WalkSpeed : (float?)null;
        return new WayValue(false, tiles, walls, sec, cut, estT, estS, at);
    }
}

public static class WayWords
{
    static int RoundSec(float seconds) => Math.Max(0, (int)Math.Round(seconds, MidpointRounding.AwayFromZero));

    static string WallsClause(WayWalls w)
    {
        if (!w.Any) return "";
        var parts = new List<string>(3);
        if (w.WallsOnly > 0)
            parts.Add(w.Placed > 0 ? $"부술 벽 {w.WallsOnly}개(놓인 벽 {w.Placed}개 포함)" : $"부술 벽 {w.WallsOnly}개");
        if (w.Root > 0) parts.Add($"뿌리 {w.Root}개");
        if (w.Objects > 0) parts.Add($"물체 {w.Objects}개");
        return parts.Count == 0 ? "" : ", " + string.Join(", ", parts);
    }

    public static string Describe(in WayValue w)
    {
        string walls = WallsClause(w.KnownWalls);
        int knownSec = RoundSec(w.KnownSeconds);
        if (w.Cut == WayCut.None)
            return $"아는 길 {w.KnownTiles}칸{walls}, 약 {knownSec}초";
        if (w.HasEstimate)
        {
            int estSec = RoundSec(w.EstSeconds ?? 0f);
            if (w.Cut == WayCut.UnseenFront)
                return $"미탐 앞 확인 {w.KnownTiles}칸{walls}(약 {knownSec}초), 남은 거리 어림 {w.EstTiles.Value}칸·약 {estSec}초";
            return $"확인 {w.KnownTiles}칸{walls}(약 {knownSec}초), 창 밖 남은 거리 어림 {w.EstTiles.Value}칸·약 {estSec}초";
        }
        return $"확인 {w.KnownTiles}칸{walls}(약 {knownSec}초)";
    }

    public static string InRangePlanNoneLine(string blocks)
    {
        string b = (blocks ?? "").Trim();
        return b.Length > 0 ? $"직전 범위 안에서 길 없음 확인({b})" : "직전 범위 안에서 길 없음 확인";
    }
}
