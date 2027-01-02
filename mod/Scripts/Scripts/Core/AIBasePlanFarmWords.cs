// BasePlanFarmWords — what a farm plan made of some seeds, in the words a member reads (Unity-free, Tools/core-tests FarmPlanTests).
using System;
using System.Collections.Generic;

public static class BasePlanFarmWords
{
    public const string NoSeeds = "가방·기지 상자에서 씨앗을 찾지 못했고 밭에 심긴 작물도 확인되지 않아 밭을 정할 수 없음";

    /// <summary>Each seed with what the plan made of it: "계획 작물" (a crop with tiles), "상자에 남길 씨앗" (keep_seeds), else
    /// "계획에 없음"; joined with ", ". The plan null: every seed "계획에 없음".</summary>
    public static string SeedsOnPlan(BasePlanFarm plan, IEnumerable<string> seeds) => SeedsText(SeedPlaces(plan, seeds));

    /// <summary>Each seed (empty ones left out, in the given order) with what the plan made of it.</summary>
    public static List<FarmSeedPlace> SeedPlaces(BasePlanFarm plan, IEnumerable<string> seeds)
    {
        var l = new List<FarmSeedPlace>();
        if (seeds == null) return l;
        foreach (var seed in seeds)
        {
            if (string.IsNullOrEmpty(seed)) continue;
            bool crop = false;
            if (plan != null) foreach (var c in plan.Crops) if (c.Tiles > 0 && string.Equals(c.Seed, seed, StringComparison.Ordinal)) { crop = true; break; }
            l.Add(new FarmSeedPlace(seed, crop ? FarmSeedRole.Crop : plan != null && plan.KeepSeeds.Contains(seed) ? FarmSeedRole.Keep : FarmSeedRole.None));
        }
        return l;
    }

    public static string SeedsText(IReadOnlyList<FarmSeedPlace> seeds)
    {
        var parts = new List<string>();
        foreach (var s in seeds ?? new FarmSeedPlace[0]) parts.Add($"{s.Seed}는 {(s.Role == FarmSeedRole.Crop ? "계획 작물" : s.Role == FarmSeedRole.Keep ? "상자에 남길 씨앗" : "계획에 없음")}");
        return string.Join(", ", parts);
    }

    /// <summary>What a member's "farm_plan": "again" came to, as the member reads it.</summary>
    public static string AskText(FarmAskReply r)
    {
        switch (r.Kind)
        {
            case FarmAskReplyKind.Off: return "밭 계획 다시: 기지 설계가 꺼져 있거나 아직 읽지 못함";
            case FarmAskReplyKind.NoDesign: return "밭 계획 다시: 본 기지에 기지 설계가 아직 없음";
            case FarmAskReplyKind.NoSeeds: return "밭 계획 다시: " + NoSeeds;
            case FarmAskReplyKind.Same: return $"밭 계획 다시: 안 함 — {r.AgoMin}분 전 다시 정한 계획이 이미 이 씨앗들을 보고 정했음: {SeedsText(r.Seeds)}";
            case FarmAskReplyKind.NoField: return "밭 계획 다시: 기지에 아직 밭 구역이 없음 — 밭 일을 고르면 프로그램이 첫 밭 자리를 요청함";
            case FarmAskReplyKind.FieldWait: return "밭 계획 다시: 첫 밭 자리를 파는 중이거나 흙을 아직 읽지 못함 — 첫 밭이 생기면 씨앗을 보고 계획을 정함";
        }
        return r.Trig == JudgeTrig.Later ? $"밭 계획 다시: 요청함 — 방금 판단해서 {r.LeftSec}초 뒤 정함" : r.Trig == JudgeTrig.Merged ? "밭 계획 다시: 이미 정하는 중"
            : r.Trig == JudgeTrig.Limited ? $"밭 계획 다시: 이번 한 시간 판단 {AIBasePlanFlow.HourJudges}번을 다 써서 지금은 못 함" : r.Trig == JudgeTrig.Refused ? "밭 계획 다시: 판단을 받지 못함"
            : "밭 계획 다시: 요청함 — 기지 설계가 지금 씨앗으로 밭 계획을 다시 정함";
    }
}

public enum FarmSeedRole { Crop, Keep, None }

// One seed and what a farm plan made of it: a crop with tiles, a seed kept in the chests, or not in the plan.
public sealed class FarmSeedPlace
{
    public string Seed { get; }
    public FarmSeedRole Role { get; }
    public FarmSeedPlace(string seed, FarmSeedRole role) { Seed = seed ?? ""; Role = role; }
}

public enum FarmAskReplyKind { Off, NoDesign, NoSeeds, Same, NoField, FieldWait, Asked }

// What a member's "farm_plan": "again" came to: the design off or not here, no seeds, the same seeds judged already (minutes ago and
// the asking member's seeds on that plan), no field yet or the first field on its way, or asked (the judgement trigger and the
// seconds until the next allowed one).
public sealed class FarmAskReply
{
    public FarmAskReplyKind Kind { get; }
    public long AgoMin { get; }
    public IReadOnlyList<FarmSeedPlace> Seeds { get; }
    public JudgeTrig Trig { get; }
    public long LeftSec { get; }
    public FarmAskReply(FarmAskReplyKind kind, long agoMin = 0, IReadOnlyList<FarmSeedPlace> seeds = null, JudgeTrig trig = JudgeTrig.Queued, long leftSec = 0)
    {
        Kind = kind; AgoMin = agoMin; Trig = trig; LeftSec = leftSec;
        var a = new FarmSeedPlace[seeds?.Count ?? 0];
        for (int i = 0; i < a.Length; i++) a[i] = seeds[i];
        Seeds = Array.AsReadOnly(a);
    }
}
