// Unity-free core rules and persistence for base-hub expedition item skip policy and world_facts.hub data.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class HubSkipRule
{
    public string Item = "";
    public int ResumeBelow;
}

public sealed class WorldHubFacts
{
    public int AppliedRev;
    public List<string> Released = new List<string>();
    public bool StockReady;
    public Dictionary<string, int> SharedStock;
    public List<string> GearNeeded = new List<string>();
    public List<string> MainStations = new List<string>();
}

public enum HubPolicyLoadResult
{
    None = 0,
    Ok = 1,
    Corrupt = 2,
    FutureVersion = 3,
}

public sealed class HubPolicyState
{
    public int Rev;
    public readonly Dictionary<string, HubSkipRule> Skip = new Dictionary<string, HubSkipRule>(StringComparer.Ordinal);
    public readonly List<string> SkipOrder = new List<string>();
    public readonly HashSet<string> Released = new HashSet<string>(StringComparer.Ordinal);

    public bool InitialHubOn => Rev > 0;

    public int ActiveCount
    {
        get
        {
            if (Rev <= 0 || SkipOrder.Count == 0) return 0;
            int count = 0;
            for (int i = 0; i < SkipOrder.Count; i++)
            {
                if (!Released.Contains(SkipOrder[i])) count++;
            }
            return count;
        }
    }

    public bool HasActiveSkip(bool hubOn)
    {
        if (!hubOn || Rev <= 0 || SkipOrder.Count == 0) return false;
        for (int i = 0; i < SkipOrder.Count; i++)
        {
            if (!Released.Contains(SkipOrder[i])) return true;
        }
        return false;
    }

    public bool IsSkippedItem(bool hubOn, string item) =>
        hubOn
        && Rev > 0
        && !string.IsNullOrEmpty(item)
        && Skip.ContainsKey(item)
        && !Released.Contains(item);

    public List<string> SortedReleased()
    {
        var list = new List<string>(Released.Count);
        foreach (var item in Released)
        {
            if (!string.IsNullOrEmpty(item) && Skip.ContainsKey(item))
                list.Add(item);
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    public bool ApplyBridge(int rev, IReadOnlyList<HubSkipRule> rules, bool keepSkip)
    {
        if (rev <= 0 || rev <= Rev) return false;
        if (keepSkip)
        {
            if (rules != null)
            {
                SetNormalizedRules(rules);
                PruneReleasedToSkip();
            }
            else
            {
                PruneReleasedToSkip();
            }
            Rev = rev;
            return true;
        }

        SetNormalizedRules(rules);
        Released.Clear();
        Rev = rev;
        return true;
    }

    internal void SetNormalizedRules(IReadOnlyList<HubSkipRule> rules)
    {
        Skip.Clear();
        SkipOrder.Clear();
        if (rules == null || rules.Count == 0) return;
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (r == null) continue;
            string item = (r.Item ?? "").Trim();
            if (item.Length == 0 || r.ResumeBelow < 1) continue;
            if (Skip.ContainsKey(item))
                SkipOrder.Remove(item);
            Skip[item] = new HubSkipRule { Item = item, ResumeBelow = r.ResumeBelow };
            SkipOrder.Add(item);
        }
    }

    internal void PruneReleasedToSkip()
    {
        if (Released.Count == 0) return;
        List<string> stale = null;
        foreach (var k in Released)
        {
            if (!Skip.ContainsKey(k))
                (stale ?? (stale = new List<string>())).Add(k);
        }
        if (stale != null)
        {
            for (int i = 0; i < stale.Count; i++)
                Released.Remove(stale[i]);
        }
    }
}

public static class HubPolicyStore
{
    public const string FileName = "hub-policy.json";
    public const int CurrentVersion = 1;

    public static HubPolicyLoadResult LoadPolicy(string json, out HubPolicyState state)
    {
        state = new HubPolicyState();
        if (string.IsNullOrWhiteSpace(json)) return HubPolicyLoadResult.None;
        var d = ExpJson.Parse(json) as Dictionary<string, object>;
        if (d == null) return HubPolicyLoadResult.Corrupt;
        if (!d.TryGetValue("v", out var rawV) || !ExpJson.TryInt32(rawV, out int v) || v < 1)
            return HubPolicyLoadResult.Corrupt;
        if (v > CurrentVersion)
            return HubPolicyLoadResult.FutureVersion;

        int rev = 0;
        if (d.TryGetValue("rev", out var rawRev))
        {
            if (!ExpJson.TryInt32(rawRev, out rev) || rev < 0)
                return HubPolicyLoadResult.Corrupt;
        }
        state.Rev = rev;

        if (d.TryGetValue("skip", out var rawSkip) && rawSkip != null)
        {
            if (!(rawSkip is List<object> skipList))
                return HubPolicyLoadResult.Corrupt;
            var parsedRules = new List<HubSkipRule>(skipList.Count);
            for (int i = 0; i < skipList.Count; i++)
            {
                if (!(skipList[i] is Dictionary<string, object> e)) continue;
                string item = ExpJson.GetS(e, "item").Trim();
                if (item.Length == 0) continue;
                if (!e.TryGetValue("resume_below", out var rbRaw) || !ExpJson.TryInt32(rbRaw, out int rb) || rb < 1) continue;
                parsedRules.Add(new HubSkipRule { Item = item, ResumeBelow = rb });
            }
            if (rev > 0)
                state.SetNormalizedRules(parsedRules);
        }

        if (d.TryGetValue("released", out var rawRel) && rawRel != null)
        {
            if (!(rawRel is List<object> relList))
                return HubPolicyLoadResult.Corrupt;
            if (rev > 0)
            {
                for (int i = 0; i < relList.Count; i++)
                {
                    if (!(relList[i] is string s)) continue;
                    string item = s.Trim();
                    if (item.Length > 0 && state.Skip.ContainsKey(item))
                        state.Released.Add(item);
                }
            }
        }

        return HubPolicyLoadResult.Ok;
    }

    public static string WriteJson(HubPolicyState state)
    {
        var st = state ?? new HubPolicyState();
        var sb = new StringBuilder(128);
        sb.Append("{\"v\":").Append(CurrentVersion.ToString(CultureInfo.InvariantCulture))
          .Append(",\"rev\":").Append(Math.Max(0, st.Rev).ToString(CultureInfo.InvariantCulture))
          .Append(",\"skip\":[");
        bool first = true;
        for (int i = 0; i < st.SkipOrder.Count; i++)
        {
            string key = st.SkipOrder[i];
            if (!st.Skip.TryGetValue(key, out var rule) || rule == null || string.IsNullOrEmpty(rule.Item) || rule.ResumeBelow < 1)
                continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"item\":").Append(ExpJson.S(rule.Item))
              .Append(",\"resume_below\":").Append(rule.ResumeBelow.ToString(CultureInfo.InvariantCulture))
              .Append('}');
        }
        sb.Append("],\"released\":[");
        var rel = st.SortedReleased();
        for (int i = 0; i < rel.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(ExpJson.S(rel[i]));
        }
        sb.Append("]}");
        return sb.ToString();
    }
}

public struct HubAutoReleaseStamp
{
    public bool HubOn;
    public int StockVer;
    public int PolicyRev;
    public int UnopenedMainCount;
    public int OpenedMainCount;
    public int NoWayStamp;
}

public struct HubSkipCheckInput
{
    public bool ValidContext;
    public bool IsActiveSkip;
    public bool AgentInMainBase;
    public bool DropInMainBase;
    public bool IsActiveGiveToMe;
    public bool IsOwnBoatRecovery;
    public bool IsOwnGraveOriginDrop;
    public string ItemName;
    public float DropX;
    public float DropZ;
    public bool HasRealGoal;
    public GoalKind GoalKind;
    public string GoalItem;
    public string GoalSecond;
    public bool GoalHasTile;
    public int GoalX;
    public int GoalY;
    public bool TrackedGraveProtected;
    public bool IsWantedNow;
    public bool IsBaseMissing;
    public bool IsInKeepsPlan;
    public bool IsUnfilledExtraGoal;
    public bool IsUnderActiveLimit;
    public bool IsFollowedHostOrderItem;
    public bool IsBagLocked;
    public bool IsHotbarPinned;
    public bool AgentNeedsGearSetItem;
    public bool NeedsHungerFoodNow;
    public bool IsEdibleHungerFood;
}

public static class AIHubPolicy
{
    public const float PickupGoalDropRadius = 3.5f;

    public static bool CanSkipAutoReleaseTick(in HubAutoReleaseStamp cur, in HubAutoReleaseStamp last, bool hasLast) =>
        hasLast
        && cur.HubOn == last.HubOn
        && cur.StockVer == last.StockVer
        && cur.PolicyRev == last.PolicyRev
        && cur.UnopenedMainCount == last.UnopenedMainCount
        && cur.OpenedMainCount == last.OpenedMainCount
        && cur.NoWayStamp == last.NoWayStamp;

    public static bool IsStockReady(bool basesLoaded, BaseStockBase st, int unopenedMainCount, int openedMainCount = -1) =>
        basesLoaded
        && st != null
        && st.Read
        && !st.NoneFound
        && st.Rows > 0
        && st.OldRows == 0
        && unopenedMainCount == 0
        && (openedMainCount < 0 || openedMainCount > 0);

    public static bool EvaluateAutoRelease(
        HubPolicyState state,
        bool hubOn,
        bool stockReady,
        IReadOnlyDictionary<string, int> sharedStock,
        List<(string Item, int Current, int ResumeBelow)> newlyReleased = null)
    {
        if (state == null || !hubOn || state.Rev <= 0 || !stockReady || sharedStock == null)
            return false;
        bool changed = false;
        for (int i = 0; i < state.SkipOrder.Count; i++)
        {
            string item = state.SkipOrder[i];
            if (state.Released.Contains(item) || !state.Skip.TryGetValue(item, out var rule) || rule == null)
                continue;
            int cur = sharedStock.TryGetValue(item, out int n) && n > 0 ? n : 0;
            if (cur < rule.ResumeBelow)
            {
                state.Released.Add(item);
                newlyReleased?.Add((item, cur, rule.ResumeBelow));
                changed = true;
            }
        }
        return changed;
    }

    public static bool ParseGoalTile(string where, out int gx, out int gy)
    {
        gx = 0;
        gy = 0;
        if (string.IsNullOrEmpty(where)) return false;
        if (!AIPlaces.Parse(where, out PlaceRef pr, out _) || pr == null || !pr.HasTile)
            return false;
        gx = pr.X;
        gy = pr.Y;
        return true;
    }

    public static bool PickupGoalProtected(
        bool isPickupGoal,
        string goalItem,
        string dropItem,
        bool goalHasTile,
        int goalX,
        int goalY,
        float dropX,
        float dropZ)
    {
        if (!isPickupGoal) return false;
        if (!string.IsNullOrEmpty(goalItem) && !string.Equals(goalItem, "None", StringComparison.Ordinal)
            && string.Equals(goalItem, dropItem, StringComparison.Ordinal))
            return true;
        if (goalHasTile && DistSq(dropX, dropZ, goalX, goalY) <= PickupGoalDropRadius * PickupGoalDropRadius)
            return true;
        return false;
    }

    public static bool GraveGoalProtected(
        bool isGraveGoal,
        bool goalHasTile,
        int goalX,
        int goalY,
        float dropX,
        float dropZ)
    {
        if (!isGraveGoal || !goalHasTile) return false;
        return DistSq(dropX, dropZ, goalX, goalY) <= AIGraveRules.SameGraveTiles * AIGraveRules.SameGraveTiles;
    }

    public static bool TrackedGraveDropProtected(DownLoss loss, string itemName, float dropX, float dropZ)
    {
        if (loss == null) return false;
        if (loss.Gone && !AIDownLossRules.GroundLeft(loss)) return false;
        if (DistSq(dropX, dropZ, loss.GraveX, loss.GraveZ) > AIGraveRules.SameGraveTiles * AIGraveRules.SameGraveTiles)
            return false;
        if (loss.BagUnknown) return true;
        return loss.Items != null
            && !string.IsNullOrEmpty(itemName)
            && loss.Items.TryGetValue(itemName, out int count)
            && count > 0;
    }

    public static bool KeepsPlanUsesItem(AIPlanQueue plan, string itemName)
    {
        if (plan == null || !plan.Keeps || string.IsNullOrEmpty(itemName)) return false;
        var steps = plan.KeepsSteps();
        int start = Math.Max(0, plan.KeepsIndex);
        for (int i = start; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step == null) continue;
            if (string.Equals(step.Item, itemName, StringComparison.Ordinal)
                || string.Equals(step.Second, itemName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool HasUnfilledExtraGoal(IReadOnlyList<ExtraGoalView> extras, string itemName)
    {
        if (extras == null || string.IsNullOrEmpty(itemName)) return false;
        for (int i = 0; i < extras.Count; i++)
        {
            var ex = extras[i];
            if (!ex.Filled && string.Equals(ex.Item, itemName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static bool IsUnderActiveLimit(IReadOnlyList<ExpeditionLimit> limits, string itemName)
    {
        if (limits == null || string.IsNullOrEmpty(itemName)) return false;
        for (int i = 0; i < limits.Count; i++)
        {
            var lim = limits[i];
            if (lim != null && string.Equals(lim.Item, itemName, StringComparison.Ordinal) && lim.Acquired < lim.Maximum)
                return true;
        }
        return false;
    }

    public static bool HasFollowedHostOrderItem(AIHostOrders orders, string itemName)
    {
        if (orders == null || string.IsNullOrEmpty(itemName)) return false;
        var all = orders.All;
        for (int i = 0; i < all.Count; i++)
        {
            var ord = all[i];
            if (ord != null
                && string.Equals(ord.State, "따름", StringComparison.Ordinal)
                && ord.Goal != null
                && string.Equals(ord.Goal.Item, itemName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // Drops are seen and none of them will come into the bag: each is left by the policy or has no room.
    public static bool NoDropComesIn<T>(IList<T> seen, Func<T, bool> skipped, Func<T, bool> room, out bool sawSkipped, out bool sawNonSkipped)
    {
        sawSkipped = false; sawNonSkipped = false;
        bool comes = false;
        for (int i = 0; i < seen.Count; i++)
        {
            if (skipped(seen[i])) { sawSkipped = true; continue; }
            sawNonSkipped = true;
            if (!comes) comes = room(seen[i]);
        }
        return seen.Count > 0 && !comes;
    }

    public static bool ShouldSkipPure(in HubSkipCheckInput x)
    {
        if (!x.ValidContext) return false;
        if (!x.IsActiveSkip) return false;
        if (x.AgentInMainBase || x.DropInMainBase) return false;
        if (x.IsActiveGiveToMe) return false;
        if (x.IsOwnBoatRecovery) return false;
        if (x.IsOwnGraveOriginDrop) return false;

        if (x.HasRealGoal && x.GoalKind == GoalKind.Pickup
            && PickupGoalProtected(true, x.GoalItem, x.ItemName, x.GoalHasTile, x.GoalX, x.GoalY, x.DropX, x.DropZ))
            return false;

        if (x.HasRealGoal && x.GoalKind == GoalKind.Grave
            && GraveGoalProtected(true, x.GoalHasTile, x.GoalX, x.GoalY, x.DropX, x.DropZ))
            return false;

        if (x.TrackedGraveProtected) return false;

        if (x.HasRealGoal && x.GoalKind != GoalKind.Pickup
            && (!string.IsNullOrEmpty(x.ItemName))
            && (string.Equals(x.GoalItem, x.ItemName, StringComparison.Ordinal)
                || string.Equals(x.GoalSecond, x.ItemName, StringComparison.Ordinal)))
            return false;

        if (x.IsWantedNow || x.IsBaseMissing) return false;
        if (x.IsInKeepsPlan) return false;
        if (x.IsUnfilledExtraGoal) return false;
        if (x.IsUnderActiveLimit) return false;
        if (x.IsFollowedHostOrderItem) return false;
        if (x.IsBagLocked) return false;
        if (x.IsHotbarPinned) return false;
        if (x.AgentNeedsGearSetItem) return false;
        if (x.NeedsHungerFoodNow && x.IsEdibleHungerFood) return false;

        return true;
    }

    private static float DistSq(float x0, float z0, float x1, float z1)
    {
        float dx = x0 - x1;
        float dz = z0 - z1;
        return dx * dx + dz * dz;
    }
}
