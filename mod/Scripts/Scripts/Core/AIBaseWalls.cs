// AIBaseWalls — Counts placed walls within a world base scope for reporting and K3/gather diagnostics.
using System;
using System.Collections.Generic;

public struct BaseWallCount
{
    public int Placed;
    public int Any;
    public int Plan;
    public int Made, Mine;
    public BaseWallCount(int placed, int any, int plan = 0, int made = 0, int mine = 0) { Placed = placed; Any = any; Plan = plan; Made = made; Mine = mine; }
    public string By => $"plan{Plan}.made{Made}.mine{Mine}";
    public override string ToString() => $"placed {Placed} any {Any} ({By})";
}

public static class AIBaseWalls
{
    public const string FactKey = "bwall", AnyKey = "bwallAny", PlanKey = "bwallPlan", ByKey = "bwallBy";   // SCRIPT-HAND facts의 이름

    // the reasons a wall within a base's radius is a placed wall (WhyPlaced)
    public const int NotPlaced = 0, ByMade = 1, ByMine = 2;
    // 검수 M1 (review.md): wall items some workbench makes whose tileset is also a natural wall — the snow block (Snow:wall, the
    // glacier's common wall; ChristmasWorkbench) and the two natural explosive walls (ExplosiveForest:wall, ExplosiveDesert:wall;
    // LaboratoryWorkbench). Not placed walls by (1). (AIDetonate.BuiltWall keeps them: there it is the careful side, left as is.)
    public static readonly HashSet<string> NaturalMadeWalls = new HashSet<string>(StringComparer.Ordinal) { "WallSnowBlock", "WallForestExplosiveBlock", "WallDesertExplosiveBlock" };
    // (2) remembered as placed by this character, else (1) its wall item is made by some recipe and not a natural wall's
    // (objName: the wall item's ObjectID name, asked only when craftable)
    public static int WhyPlaced(bool remembered, bool craftable, Func<string> objName)
    {
        if (remembered) return ByMine;
        if (!craftable) return NotPlaced;
        string n = objName?.Invoke() ?? "";
        return NaturalMadeWalls.Contains(n) ? NotPlaced : ByMade;
    }
    // the way's walls to break: a big root or a natural object on the way (TunnelPlan.breaks) is not a wall
    public static IEnumerable<T> WallsToBreak<T>(IEnumerable<T> walls, Func<T, bool> isBreak)
    {
        if (walls == null) yield break;
        foreach (var w in walls) if (isBreak == null || !isBreak(w)) yield return w;
    }
    // the way a dig row walks: the way round explosive walls when the dig is offered on it and that plan is there, else its own
    // (as the rows' Walk / Walls / Hits: AIBrain.GatherScript.cs, AIBrain.GatherHand.cs)
    public static T WayOf<T>(T planned, T round, bool avoidExplosive) where T : class => avoidExplosive && round != null ? round : planned;

    // walls: 길의 벽(부술 칸; 뿌리·물체는 WallsToBreak로 뺌). bases: 월드 기지들의 칸. r: 반경(그 값 이하면 안).
    // why: 기지 반경 안의 벽에만, 그리고 둘레 계획 경계가 아닌 벽에만 부릅니다(판별 자료를 처음 읽는 비용을 기지 근처 길에만 씀) —
    // NotPlaced / ByMade / ByMine. planWalls: 기지 경계 벽 좌표 집합(null·빈: 없음).
    public static BaseWallCount Count<T>(IEnumerable<T> walls, Func<T, (int x, int y)> at, Func<T, int> why, IList<(int x, int y)> bases, float r, ICollection<(int x, int y)> planWalls = null)
    {
        int any = 0, plan = 0, made = 0, mine = 0;
        bool hasBases = bases != null && bases.Count > 0, hasPlans = planWalls != null && planWalls.Count > 0;
        if (walls == null || !hasBases && !hasPlans) return new BaseWallCount(0, 0);
        foreach (var w in walls)
        {
            var t = at(w);
            bool onPlan = hasPlans && planWalls.Contains((t.x, t.y));
            bool inR = hasBases && InAny(t.x, t.y, bases, r);
            if (!onPlan && !inR) continue;
            any++;
            if (onPlan) { plan++; continue; }
            int y = why != null ? why(w) : NotPlaced;
            if (y == ByMade) made++; else if (y == ByMine) mine++;
        }
        return new BaseWallCount(plan + made + mine, any, plan, made, mine);
    }
    // a yes / no placed test (counted as made)
    public static BaseWallCount Count<T>(IEnumerable<T> walls, Func<T, (int x, int y)> at, Func<T, bool> placed, IList<(int x, int y)> bases, float r, ICollection<(int x, int y)> planWalls = null)
        => Count(walls, at, placed == null ? (Func<T, int>)null : w => placed(w) ? ByMade : NotPlaced, bases, r, planWalls);

    // 기지범위-판정-통일 (2026-11-26): 공용 기지 판정(AIShareBases.InBaseAt) — 본 기지는 Claude 기지범위(안쪽·가장자리·해자), 범위가 없거나
    // 전초기지면 반경 r(유클리드, 반경 포함). 전에는 여기서 반경만 따로 셌음(C8 뒤 AIWorldBaseSet.InAnyBase와 어긋남)
    public static bool InAny(int x, int y, IList<(int x, int y)> bases, float r)
    {
        for (int i = 0; i < bases.Count; i++)
            if (AIShareBases.InBaseAt(bases[i].x, bases[i].y, x, y, r)) return true;
        return false;
    }

    // 기록 값: -1(읽지 않음)은 "-"
    public static string Text(int n) => n >= 0 ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
}
