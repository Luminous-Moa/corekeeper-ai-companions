// Natural floor hoeing rules: protection checks, k x k to 1 x 1 size reduction, and safe-stand ordering.
// Unity-free (Unity.Mathematics only).
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public struct HoeFloorPressCtx
{
    public int FilterItemId;                 // 0 = any natural floor, >0 = specified ObjectID only
    public int MaxGain;                      // -1 = unlimited, 0 = limit reached, >0 = max tiles removed in one press
    public Func<int2, bool> InArea;          // null = unrestricted (gather), non-null = clear_floor area only
}

public struct HoeFloorPressVerdict
{
    public bool Ok;
    public int Gain;
    public string Why;
    public string BlockTag;
}

public struct HoeFloorChoice
{
    public bool Found;
    public int Size;
    public int2 Start;
    public int Gain;
    public string Why;
    public string BlockTag;
}

public struct StandOption
{
    public int2 Tile;
    public bool IsUnsafeFloor;
    public bool IsTarget;
    public float DistFromMe;
    public bool Diagonal;
}

public static class AIHoeFloorRules
{
    public const float CombatHoeSuccessCooldownSeconds = 1.5f;
    public const float CombatHoeFailCooldownSeconds = 2.0f;
    public const float CombatHoeEquipTimeoutSeconds = 0.18f;
    public const float CombatHoeAimVerifyTimeoutSeconds = 0.18f;
    public const float CombatHoePressTimeoutSeconds = 0.25f;
    public const float PlacementMaxReachDistance = 1.5f;

    public static bool IsStartInHoeBounds(float2 mePos, int2 start, int k)
    {
        float halfOff = (k - 1) * 0.5f;
        float halfSpan = (k + PlacementMaxReachDistance) * 0.5f;
        return k >= 1 && math.all(math.abs((float2)start + halfOff - mePos) <= halfSpan);
    }

    public static bool CanTriggerCombatHoe(CombatGround ground, float2 me, float2 want,
        BossAction action, bool isHardHazardEvade, bool eatActive, bool phaseInvuln, bool rangedLock,
        float now, float cooldownUntil, float hpFrac, float minSafeHpFrac, out int2 targetTile)
    {
        targetTile = default;
        if (action == BossAction.Retreat || action == BossAction.EvadeAndHeal || isHardHazardEvade
            || eatActive || phaseInvuln || now < cooldownUntil || !(hpFrac > minSafeHpFrac)
            || ground == null || !ground.Built || ground.NaturalFloorCount == 0) return false;
        if (ground.IsNaturalFloorAt(me.x, me.y))
        {
            targetTile = (int2)math.round(me);
            return true;
        }
        if (rangedLock || (action != BossAction.OrbitAttack && action != BossAction.AttackPriority)) return false;
        float2 dir = math.normalizesafe(want);
        if (math.lengthsq(dir) < 1e-6f) return false;
        for (int i = 0; i < 2; i++)
        {
            int2 t = (int2)math.round(me + dir * (i == 0 ? 1f : 1.5f));
            if (!IsStartInHoeBounds(me, t, 1) || !ground.IsNaturalFloor(t.x, t.y)) continue;
            targetTile = t;
            return true;
        }
        return false;
    }

    public static HoeFloorChoice PickCombatStart(AIFarmRange.Cell[] box, int2 boxStart, int boxSide,
        int2 target, float2 mePos, int k)
    {
        var best = new HoeFloorChoice { Size = k, BlockTag = "range" };
        int2 center = AIFarmRange.Start((float2)target, k);
        float bestCenter = float.MaxValue, bestAim = float.MaxValue;
        var ctx = new HoeFloorPressCtx { FilterItemId = 0, MaxGain = -1, InArea = null };
        for (int y = target.y - k + 1; y <= target.y; y++)
            for (int x = target.x - k + 1; x <= target.x; x++)
            {
                var start = new int2(x, y);
                if (!IsStartInHoeBounds(mePos, start, k)) continue;
                var cells = AIFarmRange.Slice(box, boxStart, boxSide, start, k);
                var v = JudgePress(cells, start, k, target, ctx);
                if (!v.Ok)
                {
                    if (!best.Found) { best.BlockTag = v.BlockTag; best.Why = v.Why; }
                    continue;
                }
                float dc = math.distancesq((float2)center, (float2)start);
                float da = math.distancesq(AIFarmRange.AimFor(start, k), mePos);
                if (v.Gain < best.Gain || (v.Gain == best.Gain && (dc > bestCenter || (dc == bestCenter && da >= bestAim)))) continue;
                bestCenter = dc;
                bestAim = da;
                best = new HoeFloorChoice { Found = true, Size = k, Start = start, Gain = v.Gain, BlockTag = "", Why = "" };
            }
        return best;
    }

    public static bool IsNaturalFloor(AIFarmRange.Cell x) => x.Slime || x.Chrysalis;

    public static bool IsArtificialFloor(AIFarmRange.Cell x) => AIFarmRange.Floor(x) && !x.Chrysalis;

    private static HoeFloorPressVerdict Deny(string tag, string why)
        => new HoeFloorPressVerdict { Ok = false, Gain = 0, BlockTag = tag, Why = why };

    public static HoeFloorPressVerdict JudgePress(AIFarmRange.Cell[] c, int2 start, int k, int2 primaryTarget, HoeFloorPressCtx ctx)
    {
        if (ctx.MaxGain == 0) return Deny("max_gain", "명시 확보 상한에 도달함");
        if (c == null || k < 1 || c.Length != k * k) return Deny("unknown", "영역을 읽지 못함");
        if (c[0].Immune) return Deny("immune", $"원점 면역 칸 ({start.x},{start.y})");
        if (!AIFarmRange.Inside(start, k, primaryTarget)) return Deny("no_target", $"대상 칸 ({primaryTarget.x},{primaryTarget.y})이 범위에 없음");

        var tiles = AIFarmRange.Tiles(start, k);
        int gain = 0;
        bool primaryIsTarget = false;

        for (int i = 0; i < c.Length; i++)
        {
            var x = c[i];
            var t = tiles[i];
            if (x.Unknown) return Deny("unknown", $"미확인 칸 ({t.x},{t.y})");
            if (x.Immune) return Deny("immune", $"면역 칸 ({t.x},{t.y})");
            if (x.HasCrop && x.Ripe) return Deny("ripe", $"익은 작물 ({t.x},{t.y})");
            if (x.HasCrop) return Deny("unripe", $"덜 자란 작물 ({t.x},{t.y})");
            if (x.Rail) return Deny("rail", $"레일 ({t.x},{t.y})");
            if (IsArtificialFloor(x)) return Deny("artificial_floor", $"인공 바닥 ({t.x},{t.y})");
            if (x.DigObject) return Deny("dig_object", $"파낼 물체 ({t.x},{t.y})");
            if (x.Object) return Deny("object", $"설치물 ({t.x},{t.y})");
            if (IsNaturalFloor(x))
            {
                if (ctx.InArea != null && !ctx.InArea(t)) return Deny("outside_area", $"구역 밖 자연 바닥 ({t.x},{t.y})");
                if (ctx.FilterItemId > 0 && x.FloorItemId != ctx.FilterItemId) return Deny("other_natural", $"다른 자연 바닥 ({t.x},{t.y})");
                gain++;
                if (t.Equals(primaryTarget)) primaryIsTarget = true;
            }
        }

        if (!primaryIsTarget || gain <= 0) return Deny("no_target", $"대상 자연 바닥 없음 ({primaryTarget.x},{primaryTarget.y})");
        if (ctx.MaxGain > 0 && gain > ctx.MaxGain) return Deny("max_gain", $"제거 칸 수 {gain} > 상한 {ctx.MaxGain}");
        if (AIFarmRange.PredictHoe(c, true) != AIFarmRange.Hoe.DigUp || AIFarmRange.PredictHoe(c, false) != AIFarmRange.Hoe.DigUp)
            return Deny("wrong_action", "예측 괭이 동작이 바닥 캐내기가 아님");

        return new HoeFloorPressVerdict { Ok = true, Gain = gain, BlockTag = "", Why = "" };
    }

    public static HoeFloorChoice ChoosePress(AIFarmRange.Cell[] box, int2 boxStart, int boxSide, int2 target, int maxK, bool resizable, HoeFloorPressCtx ctx)
    {
        int hi = math.max(1, maxK);
        int lo = resizable ? 1 : hi;
        HoeFloorPressVerdict last = default;
        int2 lastStart = AIFarmRange.Start((float2)target, lo);

        for (int k = hi; k >= lo; k--)
        {
            var s = AIFarmRange.Start((float2)target, k);
            var sl = AIFarmRange.Slice(box, boxStart, boxSide, s, k);
            var v = JudgePress(sl, s, k, target, ctx);
            if (v.Ok)
                return new HoeFloorChoice { Found = true, Size = k, Start = s, Gain = v.Gain, Why = "", BlockTag = "" };
            last = v;
            lastStart = s;
        }

        return new HoeFloorChoice { Found = false, Size = lo, Start = lastStart, Gain = 0, Why = last.Why ?? "", BlockTag = last.BlockTag ?? "" };
    }

    public static bool CanApproach(IReadOnlyList<int2> remaining, Func<int2, bool> unsafeTile)
    {
        if (remaining != null)
            for (int i = 0; i < remaining.Count; i++)
                if (unsafeTile(remaining[i])) return false;
        return true;
    }

    public static List<StandOption> OrderStands(IList<StandOption> stands)
    {
        var list = stands == null ? new List<StandOption>() : new List<StandOption>(stands);
        list.Sort((a, b) =>
        {
            int c = a.IsUnsafeFloor.CompareTo(b.IsUnsafeFloor);
            if (c != 0) return c;
            c = a.IsTarget.CompareTo(b.IsTarget);
            if (c != 0) return c;
            c = a.DistFromMe.CompareTo(b.DistFromMe);
            if (c != 0) return c;
            c = a.Diagonal.CompareTo(b.Diagonal);
            if (c != 0) return c;
            c = a.Tile.x.CompareTo(b.Tile.x);
            return c != 0 ? c : a.Tile.y.CompareTo(b.Tile.y);
        });
        return list;
    }

    public static List<int2> OrderTargetsSafeFirst(IList<int2> targets, Func<int2, bool> hasSafeStand, float2 me)
    {
        if (targets == null || targets.Count == 0) return new List<int2>();
        var items = new List<(int2 tile, int rank, float distSq)>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            int rank = hasSafeStand != null && hasSafeStand(t) ? 0 : 1;
            items.Add((t, rank, math.distancesq(me, (float2)t)));
        }
        items.Sort((a, b) =>
        {
            int c = a.rank.CompareTo(b.rank);
            if (c != 0) return c;
            c = a.distSq.CompareTo(b.distSq);
            if (c != 0) return c;
            c = a.tile.x.CompareTo(b.tile.x);
            return c != 0 ? c : a.tile.y.CompareTo(b.tile.y);
        });
        var res = new List<int2>(items.Count);
        for (int i = 0; i < items.Count; i++) res.Add(items[i].tile);
        return res;
    }
}
