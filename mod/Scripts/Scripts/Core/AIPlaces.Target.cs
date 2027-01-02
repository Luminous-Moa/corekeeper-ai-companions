// Pure goto target validity and arrival-first evaluation rules.
using System;

public enum GoalTargetStatus { Valid, Arrived, Lost }

public readonly struct GoalTargetVerdict
{
    public readonly GoalTargetStatus Status;
    public readonly string Detail;
    public readonly StepWhy Why;
    public readonly string RelatedItem;
    public readonly bool HasCenter;
    public readonly int CenterX;
    public readonly int CenterY;
    public readonly string Label;

    public GoalTargetVerdict(
        GoalTargetStatus status,
        string detail,
        StepWhy why,
        string relatedItem,
        bool hasCenter,
        int centerX,
        int centerY,
        string label)
    {
        Status = status;
        Detail = detail ?? "";
        Why = why;
        RelatedItem = relatedItem ?? "";
        HasCenter = hasCenter;
        CenterX = centerX;
        CenterY = centerY;
        Label = label ?? "";
    }

    public static GoalTargetVerdict Valid()
        => new GoalTargetVerdict(GoalTargetStatus.Valid, "", StepWhy.None, "", false, 0, 0, "");

    public static GoalTargetVerdict Valid(int cx, int cy, string label)
        => new GoalTargetVerdict(GoalTargetStatus.Valid, "", StepWhy.None, "", true, cx, cy, label);

    public static GoalTargetVerdict Arrived(string detail)
        => new GoalTargetVerdict(GoalTargetStatus.Arrived, detail, StepWhy.None, "", false, 0, 0, "");

    public static GoalTargetVerdict Lost(string detail, StepWhy why, string relatedItem)
        => new GoalTargetVerdict(GoalTargetStatus.Lost, detail, why, relatedItem, false, 0, 0, "");
}

public static partial class AIPlaces
{
    public static float DefaultArriveRadius(string kind, float stationRange, float homeArrive)
    {
        switch (kind)
        {
            case "here": return float.MaxValue;
            case "base":
            case "core": return homeArrive;
            case "farm": return 2f;
            case "station":
            case "chest":
            case "pot": return stationRange;
            case "warp": return AIWarpRules.UnlockRadius;
            case "boss": return 10f;
            default: return 1.5f;
        }
    }

    public static string FallbackTargetLabel(PlaceRef r)
    {
        if (r == null) return "";
        switch (r.Kind)
        {
            case "ore": return $"광석 {r.Item} ({r.X},{r.Y})";
            case "water": return $"물 ({r.X},{r.Y})";
            case "boss": return $"보스 {r.Item} ({r.X},{r.Y})";
            case "station":
            case "chest":
            case "pot": return $"{r.Item} ({r.X},{r.Y})";
            case "tile": return $"칸 ({r.X},{r.Y})";
            default: return Format(r);
        }
    }

    public static bool WarpArrived(bool requireWarpUnlock, int liveAmount, float distance)
        => liveAmount >= 0 && distance <= AIWarpRules.UnlockRadius && (!requireWarpUnlock || liveAmount >= AIWarpRules.ChargeFull);

    public static GoalTargetVerdict EvaluateGotoTarget(
        bool parsed, string parseErr, PlaceRef r,
        bool resolved, string resolveErr, bool definiteLoss, bool itemValid,
        bool arrivedResolved, float distResolved, int resolvedCenterX, int resolvedCenterY, string labelResolved, bool rangeArrivedExtra,
        bool hasFallbackPos, float distToFallback, float minStandDist, float fallbackArriveR, string fallbackLabel,
        bool requireWarpUnlock = false, int liveAmount = -1, string warpNote = "")
    {
        if (!parsed || r == null)
            return GoalTargetVerdict.Lost(string.IsNullOrEmpty(parseErr) ? "목적지 형식을 읽을 수 없음" : parseErr, StepWhy.WrongWhere, "");

        if (resolved)
        {
            if (r.Kind == "warp" && WarpArrived(requireWarpUnlock, liveAmount, distResolved))
                return GoalTargetVerdict.Arrived($"{labelResolved} 도착(" + (string.IsNullOrEmpty(warpNote) ? $"{distResolved:F1}칸" : warpNote) + ")");
            if (arrivedResolved && r.Kind != "warp")
                return GoalTargetVerdict.Arrived(rangeArrivedExtra
                    ? AIFarDest.RangeDoneText(labelResolved, distResolved)
                    : $"{labelResolved} 도착({distResolved:F1}칸)");
            return GoalTargetVerdict.Valid(resolvedCenterX, resolvedCenterY, labelResolved);
        }

        if (hasFallbackPos && itemValid && (r.Kind == "warp"
            ? WarpArrived(requireWarpUnlock, liveAmount, distToFallback)
            : ArrivedAt(distToFallback, fallbackArriveR, minStandDist)))
        {
            string label = string.IsNullOrEmpty(fallbackLabel) ? FallbackTargetLabel(r) : fallbackLabel;
            return GoalTargetVerdict.Arrived($"{label} 도착({distToFallback:F1}칸)");
        }

        if (!definiteLoss)
            return GoalTargetVerdict.Valid();

        string relatedItem = (r.Kind == "ore" || r.Kind == "station" || r.Kind == "chest" || r.Kind == "pot" || r.Kind == "boss") && itemValid
            ? r.Item
            : "";
        string detail = string.IsNullOrEmpty(resolveErr)
            ? $"{Format(r)} — 목적지 대상이 사라짐"
            : resolveErr;
        return GoalTargetVerdict.Lost(detail, StepWhy.WrongWhere, relatedItem);
    }
}
