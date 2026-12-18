// Pre-execution 1-time confirmation gate for autonomous planting of root-spreading seeds outside farm_plan.Crops.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public readonly struct FarmRootPlantRequest
{
    public readonly string Seed;
    public readonly string Where;
    public readonly int Count;

    public FarmRootPlantRequest(string seed, string where, int count)
    {
        Seed = seed ?? "";
        Where = where ?? "";
        Count = count;
    }
}

public readonly struct FarmRootConfirmDecision
{
    public static readonly FarmRootConfirmDecision Allow = new FarmRootConfirmDecision(false, null, Array.Empty<string>());

    public readonly bool Hold;
    public readonly string Reason;
    public readonly IReadOnlyList<string> Seeds;

    public FarmRootConfirmDecision(bool hold, string reason, IReadOnlyList<string> seeds)
    {
        Hold = hold;
        Reason = reason;
        Seeds = seeds ?? Array.Empty<string>();
    }
}

public sealed class FarmRootConfirmGate
{
    public const int MaxReasksPerRound = 3;

    private readonly HashSet<string> _warnedSeeds = new HashSet<string>(StringComparer.Ordinal);
    private int _roundReasks;

    public bool HasWarned => _warnedSeeds.Count > 0;
    public int RoundReasks => _roundReasks;

    public void Clear()
    {
        _warnedSeeds.Clear();
        _roundReasks = 0;
    }

    public static List<FarmRootPlantRequest> CollectRootPlantRequests(
        IList<PlanStep> steps,
        int maxCount,
        Func<string, string> resolveRootSeed,
        ICollection<string> planCrops)
    {
        var found = new List<FarmRootPlantRequest>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (steps == null || steps.Count == 0 || maxCount <= 0 || resolveRootSeed == null) return found;
        int limit = Math.Min(steps.Count, maxCount);
        for (int i = 0; i < limit; i++)
        {
            var st = steps[i];
            if (st == null || !string.Equals(st.Do, "farm", StringComparison.Ordinal)) continue;
            string mode = (st.Mode ?? "").Trim().ToLowerInvariant();
            if (mode.Length > 0 && mode != "plant") continue;
            string rawItem = (st.Item ?? "").Trim();
            if (rawItem.Length == 0) continue;
            string seed = resolveRootSeed(rawItem);
            if (string.IsNullOrEmpty(seed)) continue;
            if (planCrops != null && planCrops.Contains(seed)) continue;
            if (!seen.Add(seed)) continue;
            string where = (st.Where ?? "").Trim();
            if (string.Equals(where, "null", StringComparison.OrdinalIgnoreCase)) where = "";
            found.Add(new FarmRootPlantRequest(seed, where, st.Count));
        }
        return found;
    }

    public static bool SeedRequestedInText(string text, string seed, string koreanName = null)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(seed)) return false;
        if (text.IndexOf("뿌리", StringComparison.Ordinal) >= 0) return true;
        if (text.IndexOf("root", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (text.IndexOf(seed, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (!string.IsNullOrWhiteSpace(koreanName))
        {
            if (text.IndexOf(koreanName, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            string normText = AIHostItemNames.NormalizeKoreanKey(text);
            string normKo = AIHostItemNames.NormalizeKoreanKey(koreanName);
            if (normKo.Length > 0 && normText.IndexOf(normKo, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    public static List<string> PreviewFollowedOrderTexts(
        AIHostOrders list,
        int reqOrderSeq,
        string order,
        IDictionary<int, string> earlier)
    {
        var texts = new List<string>();
        if (list == null) return texts;
        var latest = list.Latest;
        if (latest != null && latest.Open)
        {
            bool followLatest;
            if (AIPlanRules.OrderApplies(reqOrderSeq, latest.Id))
            {
                string st = AIPlanRules.OrderState(order);
                followLatest = st == "따름" || (st == null && latest.State == "따름");
            }
            else
            {
                followLatest = latest.State == "따름";
            }
            if (followLatest && !string.IsNullOrWhiteSpace(latest.Text)) texts.Add(latest.Text);
        }

        foreach (var o in list.OpenAll())
        {
            if (o == null || ReferenceEquals(o, latest)) continue;
            bool follow;
            if (earlier != null && earlier.TryGetValue(o.Id, out string ev) && AIPlanRules.EarlierOrderApplies(o.Id, reqOrderSeq))
            {
                string st = AIPlanRules.OrderState(ev);
                follow = st == "따름" || (st == null && o.State == "따름");
            }
            else
            {
                follow = o.State == "따름";
            }
            if (follow && !string.IsNullOrWhiteSpace(o.Text)) texts.Add(o.Text);
        }
        return texts;
    }

    public static List<FarmRootPlantRequest> FilterUnrequestedRequests(
        IList<FarmRootPlantRequest> requests,
        IEnumerable<string> hostOrderTexts,
        Func<string, string> koreanNameOf = null)
    {
        var res = new List<FarmRootPlantRequest>();
        if (requests == null || requests.Count == 0) return res;
        List<string> texts = null;
        if (hostOrderTexts != null)
        {
            foreach (var t in hostOrderTexts)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (texts == null) texts = new List<string>();
                texts.Add(t);
            }
        }
        for (int i = 0; i < requests.Count; i++)
        {
            var req = requests[i];
            if (string.IsNullOrWhiteSpace(req.Seed)) continue;
            bool requested = false;
            if (texts != null)
            {
                string ko = koreanNameOf != null ? koreanNameOf(req.Seed) : null;
                for (int j = 0; j < texts.Count; j++)
                {
                    if (SeedRequestedInText(texts[j], req.Seed, ko)) { requested = true; break; }
                }
            }
            if (!requested) res.Add(req);
        }
        return res;
    }

    public FarmRootConfirmDecision Evaluate(
        IList<PlanStep> steps,
        int maxCount,
        Func<string, string> resolveRootSeed,
        BasePlanFarm farmPlan,
        IEnumerable<string> hostOrderTexts,
        Func<string, string> koreanNameOf = null)
    {
        HashSet<string> planCrops = null;
        if (farmPlan != null && farmPlan.Crops != null && farmPlan.Crops.Count > 0)
        {
            planCrops = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < farmPlan.Crops.Count; i++)
            {
                var c = farmPlan.Crops[i];
                if (c != null && c.Tiles > 0 && !string.IsNullOrEmpty(c.Seed)) planCrops.Add(c.Seed);
            }
        }

        var rootReqs = CollectRootPlantRequests(steps, maxCount, resolveRootSeed, planCrops);
        if (rootReqs.Count == 0) return FarmRootConfirmDecision.Allow;

        var unrequested = FilterUnrequestedRequests(rootReqs, hostOrderTexts, koreanNameOf);
        if (unrequested.Count == 0) return FarmRootConfirmDecision.Allow;

        bool allWarned = _warnedSeeds.Count > 0;
        if (allWarned)
        {
            for (int i = 0; i < unrequested.Count; i++)
            {
                if (!_warnedSeeds.Contains(unrequested[i].Seed)) { allWarned = false; break; }
            }
        }

        if (allWarned || _roundReasks >= MaxReasksPerRound)
        {
            Clear();
            return FarmRootConfirmDecision.Allow;
        }

        var seeds = new List<string>(unrequested.Count);
        for (int i = 0; i < unrequested.Count; i++)
        {
            _warnedSeeds.Add(unrequested[i].Seed);
            seeds.Add(unrequested[i].Seed);
        }
        _roundReasks++;
        return new FarmRootConfirmDecision(true, BuildReason(unrequested, farmPlan), seeds);
    }

    public static string BuildReason(IList<FarmRootPlantRequest> requests, BasePlanFarm farmPlan)
    {
        var reqParts = new List<string>(requests != null ? requests.Count : 0);
        if (requests != null)
        {
            for (int i = 0; i < requests.Count; i++)
            {
                var r = requests[i];
                bool hasWhere = !string.IsNullOrEmpty(r.Where);
                bool hasCount = r.Count > 0;
                if (hasWhere && hasCount)
                    reqParts.Add($"{r.Seed}(위치 {r.Where}, {r.Count.ToString(CultureInfo.InvariantCulture)}칸)");
                else if (hasWhere)
                    reqParts.Add($"{r.Seed}(위치 {r.Where})");
                else if (hasCount)
                    reqParts.Add($"{r.Seed}({r.Count.ToString(CultureInfo.InvariantCulture)}칸)");
                else
                    reqParts.Add(r.Seed);
            }
        }
        string reqList = reqParts.Count > 0 ? string.Join(", ", reqParts) : "";
        var sb = new StringBuilder();
        sb.Append("큰 뿌리 번식 씨앗(").Append(reqList).Append(") 직접 심기를 실행 전 1회 확인합니다: ");
        sb.Append("자라면서 주변 칸으로 큰 뿌리가 번식해 기지 통로·시설·다른 작물 구역을 막을 수 있습니다.");

        if (farmPlan != null)
        {
            bool inKeep = false;
            if (requests != null && farmPlan.KeepSeeds != null)
            {
                for (int i = 0; i < requests.Count; i++)
                    if (farmPlan.KeepSeeds.Contains(requests[i].Seed)) { inKeep = true; break; }
            }
            var crops = new List<string>();
            if (farmPlan.Crops != null)
            {
                for (int i = 0; i < farmPlan.Crops.Count; i++)
                {
                    var c = farmPlan.Crops[i];
                    if (c != null && c.Tiles > 0 && !string.IsNullOrEmpty(c.Seed))
                        crops.Add($"{c.Seed} {c.Tiles.ToString(CultureInfo.InvariantCulture)}칸");
                }
            }
            if (inKeep || crops.Count > 0)
            {
                sb.Append(" (");
                if (inKeep) sb.Append("현재 본 기지 밭 계획에서 상자에 남길 씨앗으로 분류됨");
                if (inKeep && crops.Count > 0) sb.Append("; ");
                if (crops.Count > 0) sb.Append("밭 계획 작물: ").Append(string.Join(", ", crops));
                sb.Append(')');
            }
        }

        sb.Append(" 평소 기지 밭에는 심지 말고 상자에 보관하거나 현재 밭 계획 작물을 심어 주세요. ");
        sb.Append("만약 막혀도 괜찮은 별도 구역(기지·전초기지 농사 가능 범위 안)에 뿌리를 심어 수확할 목적 등으로 의도적으로 심으려는 것이라면, 다음 답에서 같은 씨앗 심기를 다시 내면(기지·전초기지 농사 가능 범위 안으로 위치·수량 조정 포함) 이번에는 그대로 실행합니다.");
        return sb.ToString();
    }
}
