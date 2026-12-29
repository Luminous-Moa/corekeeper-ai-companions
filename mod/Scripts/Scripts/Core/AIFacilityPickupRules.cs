// Unity-free rules for selective auto-pickup suppression during base facility recovery and expedition item skip.
using System;
using System.Collections.Generic;

public enum SuppressMode
{
    FacilityRecovery = 0,
    ExpeditionSkip = 1,
}

public enum FacilitySuppressReason
{
    None = 0,
    PlaceNeedDrop = 1,
    PlaceCarrying = 2,
    PlaceToNextRecovery = 3,
    PlanPrep = 4,
    PlanTransition = 5,
}

public enum SelfDropBlockState
{
    None = 0,
    Start = 1,
    HasMovedAway = 2,
}

public struct FacilityPickupInput
{
    public bool Joined;
    public bool EntityAlive;
    public bool InCombatOrSurvival;
    public bool SkillDisqualified;
    public GoalKind GoalKind;
    public bool IsShapePlace;
    public bool PlacingDoneOrContents;
    public bool GoalMatchesRecoveryLine;
    public int RemainingToPlace;
    public int RemainingToPickUp;
    public bool ImmediateNextRecoveryPlace;
    public bool HasPrepPathToRecovery;
    public bool IsRecoveryPlanTransition;
}

public struct FacilityPickupDecision
{
    public bool Suppress;
    public bool AllowTargetFacilityPickup;
    public int MaxTargetPickups;
    public FacilitySuppressReason Reason;
}

public struct FacilityPickupCandidate
{
    public float DistSq;
    public int AgentIndex;
}

public static class FacilityPickupRules
{
    public const int IncreasedPickUpRadiusIndex = 181;
    public const int SuppressConditionValue = -200;
    public const float BasePickupDistance = 1.4f;
    public const float ReEnterDistSq = 2.25f;
    public const float DigFillDropRadius = 2.5f;
    public const float ActiveRootDropRadius = 3.5f;
    public const float ClientAllowedDropSpotRadius = 0.75f;

    // Matches PickUpItemSystem's 10 Hz update cadence on a 20 Hz simulation tick (offset=2, rate=10f).
    public static bool IsPickUpTick(bool tickValid, uint tickIndex) => !tickValid || (tickIndex % 2u) == 0u;

    private static readonly HashSet<string> DisqualifiedSkills = new HashSet<string>(StringComparer.Ordinal)
    {
        "CombatScriptSkill",
        "CombatEmergencyBackSkill",
        "RetreatSkill",
        "KeepAwaySkill",
        "DodgeSkill",
        "HazardStepSkill",
        "DetonateSkill",
        "DetProbeSkill",
        "AIGatherSkill",
        "PickupSkill",
        "FarmSkill",
        "GroundFixSkill",
        "BaseMoveSkill",
        "BaseDigSkill",
        "BaseStepSkill",
        "CraftSkill",
        "CookSkill",
        "SmeltSkill",
        "SleepSkill",
        "FollowSkill",
        "TravelSkill",
        "MaintenanceStationSkill",
    };

    public static float CalcPickupDistance(int condValue) => BasePickupDistance * (1f + condValue / 100f);

    public static bool IsPrepGoalKind(GoalKind kind) =>
        kind == GoalKind.Store || kind == GoalKind.Take || kind == GoalKind.Drop || kind == GoalKind.Goto || kind == GoalKind.Home;

    public static bool IsPrepStepDo(string stepDo) =>
        !string.IsNullOrEmpty(stepDo) && AIGoalKinds.TryWire(stepDo, out var kind) && IsPrepGoalKind(kind);

    public static bool IsSkillDisqualified(string runningSkillTypeName, bool isGiveInventory)
    {
        if (isGiveInventory) return true;
        if (string.IsNullOrEmpty(runningSkillTypeName)) return false;
        return DisqualifiedSkills.Contains(runningSkillTypeName);
    }

    public static FacilityPickupDecision Evaluate(in FacilityPickupInput input)
    {
        if (!input.Joined || !input.EntityAlive || input.InCombatOrSurvival || input.SkillDisqualified)
            return default;
        if (input.GoalKind == GoalKind.Place && input.PlacingDoneOrContents)
            return default;
        if (input.GoalKind == GoalKind.Place && !input.IsShapePlace && input.GoalMatchesRecoveryLine && input.RemainingToPlace > 0)
        {
            if (input.RemainingToPickUp > 0)
            {
                return new FacilityPickupDecision
                {
                    Suppress = true,
                    AllowTargetFacilityPickup = true,
                    MaxTargetPickups = input.RemainingToPickUp,
                    Reason = FacilitySuppressReason.PlaceNeedDrop,
                };
            }
            return new FacilityPickupDecision
            {
                Suppress = true,
                AllowTargetFacilityPickup = false,
                MaxTargetPickups = 0,
                Reason = FacilitySuppressReason.PlaceCarrying,
            };
        }
        if (input.GoalKind == GoalKind.Place && !input.PlacingDoneOrContents && input.RemainingToPlace == 0 && input.ImmediateNextRecoveryPlace)
        {
            return new FacilityPickupDecision
            {
                Suppress = true,
                AllowTargetFacilityPickup = false,
                MaxTargetPickups = 0,
                Reason = FacilitySuppressReason.PlaceToNextRecovery,
            };
        }
        if (IsPrepGoalKind(input.GoalKind) && input.HasPrepPathToRecovery)
        {
            return new FacilityPickupDecision
            {
                Suppress = true,
                AllowTargetFacilityPickup = false,
                MaxTargetPickups = 0,
                Reason = FacilitySuppressReason.PlanPrep,
            };
        }
        if (input.GoalKind == GoalKind.None && input.IsRecoveryPlanTransition)
        {
            return new FacilityPickupDecision
            {
                Suppress = true,
                AllowTargetFacilityPickup = false,
                MaxTargetPickups = 0,
                Reason = FacilitySuppressReason.PlanTransition,
            };
        }
        return default;
    }

    public static bool HasOpenRecoveryLine(AIPlacedObjects ledger, string item, string baseId, string member, Func<int, int, string> baseOf)
    {
        if (ledger == null || string.IsNullOrEmpty(item) || baseId == null) return false;
        for (int i = 0; i < ledger.Gone.Count; i++)
        {
            if (AIFacilityLines.IsMemberWaitLine(ledger.Gone[i], item, baseId, member, baseOf))
                return true;
        }
        return false;
    }

    public static bool HasFollowingRecoveryPlace(IReadOnlyList<PlanStep> steps, int fromIndex, AIPlacedObjects ledger, string member, Func<PlanStep, FacilityPlace> placeOf, Func<int, int, string> baseOf)
    {
        if (steps == null || ledger == null || placeOf == null || fromIndex < 0) return false;
        for (int k = fromIndex + 1; k < steps.Count; k++)
        {
            var st = steps[k];
            if (st == null) return false;
            if (st.Do == "place")
            {
                var p = placeOf(st);
                return p != null && !string.IsNullOrEmpty(p.Item) && HasOpenRecoveryLine(ledger, p.Item, p.Base, member, baseOf);
            }
            if (IsPrepStepDo(st.Do)) continue;
            return false;
        }
        return false;
    }

    public static bool IsRecoveryTransitionStep(IReadOnlyList<PlanStep> steps, int startIndex, AIPlacedObjects ledger, string member, Func<PlanStep, FacilityPlace> placeOf, Func<int, int, string> baseOf)
    {
        if (steps == null || ledger == null || placeOf == null || startIndex < 0 || startIndex >= steps.Count) return false;
        var st = steps[startIndex];
        if (st == null) return false;
        if (st.Do == "place")
        {
            var p = placeOf(st);
            return p != null && !string.IsNullOrEmpty(p.Item) && HasOpenRecoveryLine(ledger, p.Item, p.Base, member, baseOf);
        }
        if (IsPrepStepDo(st.Do))
            return HasFollowingRecoveryPlace(steps, startIndex, ledger, member, placeOf, baseOf);
        return false;
    }

    public static SelfDropBlockState NextSelfDropBlock(SelfDropBlockState current, float distSq, float origPickupDist)
    {
        if (current == SelfDropBlockState.None) return SelfDropBlockState.None;
        float origDistSq = origPickupDist > 0f ? origPickupDist * origPickupDist : 0f;
        if (current == SelfDropBlockState.Start)
        {
            if (distSq < ReEnterDistSq) return SelfDropBlockState.Start;
            if (distSq > origDistSq) return SelfDropBlockState.None;
            return SelfDropBlockState.HasMovedAway;
        }
        if (current == SelfDropBlockState.HasMovedAway)
        {
            if (distSq < ReEnterDistSq) return SelfDropBlockState.None;
            if (distSq > origDistSq) return SelfDropBlockState.None;
            return SelfDropBlockState.HasMovedAway;
        }
        return SelfDropBlockState.None;
    }

    public static bool IsDropperBlockedThisTick(SelfDropBlockState blockState, float dropperPlayerDistSq, float dropperOrigDist) =>
        blockState != SelfDropBlockState.None
        && NextSelfDropBlock(blockState, dropperPlayerDistSq, dropperOrigDist) != SelfDropBlockState.None;

    public static int SelectContentionWinner(IReadOnlyList<FacilityPickupCandidate> candidates)
    {
        if (candidates == null || candidates.Count == 0) return -1;
        int best = 0;
        for (int i = 1; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var b = candidates[best];
            if (c.DistSq < b.DistSq || (c.DistSq == b.DistSq && c.AgentIndex < b.AgentIndex))
                best = i;
        }
        return best;
    }

    public static bool ShouldYieldToNonSuppressedRule(
        SuppressMode mode,
        bool isDigFill,
        float otherDistSq,
        float bestAiDistSq,
        float otherOrigDistSq)
    {
        if (mode == SuppressMode.ExpeditionSkip && !isDigFill)
            return otherDistSq <= otherOrigDistSq;
        return otherDistSq < bestAiDistSq && otherDistSq < otherOrigDistSq;
    }

    public static bool IsWithinClientAllowedSpot(
        float dropX,
        float dropZ,
        float spotX,
        float spotZ,
        float radius = ClientAllowedDropSpotRadius)
    {
        float dx = dropX - spotX;
        float dz = dropZ - spotZ;
        return dx * dx + dz * dz <= radius * radius;
    }
}
