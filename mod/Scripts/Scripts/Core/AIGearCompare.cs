// AIGearCompare — the five ways of keeping worn gear going, as numbers the upper LLM compares before it decides (공용생활 설계
// design.md 6-3 · 6-4, 합의 6 "수리 / 분해 뒤 수리 / 분해 뒤 새로 / 새로 / 수리대 짓기의 비용은 코드가 계산해 LLM에게 보인다";
// 근거 장비수리조사 report.md E10; session 코어키퍼-AI-캐릭터). Unity-free (core-tests GC); the game reads are in AIMaintenance.
//
// - ① repair: the game's own cost read at a known repair station (AIMaintenance.ReadCosts), else the formula of the knowledge
//   data item-durability: ceil(max(1, round(level × 2 × repairCostMultiplier)) × (1 − durability / max)).
// - the ScrapPart had: the bag + what I may use of the shared base (UsableNow + mine) + my graves (lost on a down).
// - ② salvage first, then repair: the bag's salvage candidates, picked one after another (I13 as corrected: picking one lowers
//   the count of usable picks / weapons the 'only usable one' rule reads, so with two usable picks only one is a candidate),
//   broken first, then the least durability left, then the lower level; three at most.
// - ③ salvage this piece, then a new one: what its salvage gives back (worn armor is taken off first).
// - ④ a new one: the recipe and, per material, the bag + what I may use of the shared stock (+ processing).
// - ⑤ build a repair station: only when none is known.
// Each worn piece gets one complete line. A gear trigger, a state change or a maintenance request shows the comparison.
using System;
using System.Collections.Generic;
using System.Text;

public sealed class GearCase
{
    public string Id = "", Place = "";        // CopperHelm, "머리 착용" / "슬롯 12"
    public int Amount, Max;
    public bool Armor;                        // worn armor: taken off before a salvage
    public bool OfSet;                        // … a gear set's: another one is put in its place first
    public int RepairScrap = -1;              // ① ScrapPart of a repair (-1 not known: not repairable)
    public bool RepairByGame;                 // read from the game at a station (else the formula)
    public string RepairAt = "";              // the repair station's where ("" none known)
    public int SalvageScrap = -1;             // ③ ScrapPart its own salvage gives (-1 not salvageable)
    public string SalvageBack = "";           // ③ materials back ("CopperBar 1~2")
    public string NewCost = "";               // ④ "CopperBar 6(가방 3·상자 몫 4)" ("" no recipe known)
    public string NewAt = "";                 // ④ where it is made
    public int Percent => Max <= 0 ? 0 : (int)Math.Max(0L, (long)Amount * 100 / Max);
}
public sealed class ScrapHave { public int Bag, Shared, Graves; public string GraveAt = ""; }
public sealed class SalvageOption
{
    public string Id = ""; public int Slot, Percent, Level, Scrap;
    public bool Broken, Mines, Weapon;
}

public static partial class AIGearCompare
{
    public const int Candidates = 3;

    // ① the knowledge data's repair cost: the full repair (max(1, round(level × 2 × multiplier))) times what is missing, rounded up
    public static int FullRepair(int level, float multiplier) => (int)Math.Max(1.0, Math.Round((double)((float)(level * 2) * multiplier), MidpointRounding.ToEven));
    public static int RepairScrap(int full, int amount, int max)
    {
        if (max <= 0 || full <= 0) return -1;
        long missing = Math.Max(0L, (long)max - Math.Max(0, amount));
        return (int)(((long)full * missing + max - 1) / max);
    }

    // ② the bag's salvage candidates, picked one after another (I13 as corrected): a usable pick / weapon is a candidate only
    // while another usable one would be left; picking it lowers that count. usableMiners / usableWeapons: every usable pick /
    // weapon carried (held included). Broken first, then the least left, then the lower level; Candidates at most.
    public static List<SalvageOption> Pick(IList<SalvageOption> all, int usableMiners, int usableWeapons, int max = Candidates)
    {
        var l = new List<SalvageOption>(all ?? new List<SalvageOption>());
        l.Sort((a, b) => a.Broken != b.Broken ? (a.Broken ? -1 : 1) : a.Percent != b.Percent ? a.Percent - b.Percent : a.Level != b.Level ? a.Level - b.Level : a.Slot - b.Slot);
        var res = new List<SalvageOption>();
        foreach (var c in l)
        {
            if (res.Count >= max) break;
            if (!c.Broken && AIMaintenanceRules.SalvageLastTool(c.Mines, c.Weapon, false, usableMiners - 1, usableWeapons - 1) != null) continue;
            res.Add(c);
            if (!c.Broken) { if (c.Mines) usableMiners--; if (c.Weapon) usableWeapons--; }
        }
        return res;
    }
    public static int ScrapOf(IList<SalvageOption> cands) { int n = 0; if (cands != null) foreach (var c in cands) n += Math.Max(0, c.Scrap); return n; }

    // one worn piece, e.g. "CopperHelm[머리 착용] 13%(12/90) — ①수리 ScrapPart 5(수리대 @-4,1, 게임 비용) · 가진 ScrapPart 가방 0·상자 몫 0·무덤 2(tile:-30,12) → 3 모자람 ②분해 뒤 수리: WoodSword[12] 부서짐 +2 → 모자람 채움 ③이것 분해(먼저 벗음) 뒤 새로: ScrapPart +10, CopperBar 1~2 ④새로 CopperBar 6(가방 3·상자 몫 4)"
    public static string Line(GearCase g, ScrapHave have, IList<SalvageOption> cands, string buildStation)
    {
        if (g == null) return "";
        have = have ?? new ScrapHave();
        var sb = new StringBuilder();
        sb.Append($"{g.Id}[{g.Place}] {(g.Amount <= 0 ? "부서짐" : g.Percent + "%")}({g.Amount}/{g.Max}) — ");
        int lack = 0;
        if (g.RepairScrap >= 0)
        {
            var v = AIStockJudge.Judge(g.RepairScrap, Math.Max(0, have.Bag), (long)Math.Max(0, have.Shared) + Math.Max(0, have.Graves));   // the bag, then the chest share and the graves
            lack = v.Kind == AIStockJudge.Kind.Short ? v.Lack : 0;
            sb.Append($"①수리 ScrapPart {g.RepairScrap}({(g.RepairAt == "" ? "아는 수리대 없음" : "수리대 " + g.RepairAt)}, {(g.RepairByGame ? "게임 비용" : "식으로 계산")}) · 가진 ScrapPart {AIRepairFacts.Have(have.Bag, have.Shared, have.Graves, true)}{(have.Graves > 0 && have.GraveAt != "" ? "(" + have.GraveAt + ")" : "")} → {(lack > 0 ? lack + " 모자람" : "충분")}");
            if (lack > 0)
            {
                var c = cands ?? new List<SalvageOption>();
                if (c.Count == 0) sb.Append(" ②분해 뒤 수리: 분해할 후보 없음");
                else
                {
                    int got = ScrapOf(c);
                    sb.Append(" ②분해 뒤 수리: ").Append(string.Join(", ", new List<SalvageOption>(c).ConvertAll(x => $"{x.Id}[{x.Slot}] {(x.Broken ? "부서짐" : x.Percent + "%")} +{x.Scrap}")));
                    sb.Append(got >= lack ? " → 모자람 채움" : $" → 그래도 {lack - got} 모자람");
                }
            }
        }
        else sb.Append("①수리 대상 아님");
        if (g.SalvageScrap >= 0) sb.Append($" ③이것 분해{(!g.Armor ? "" : g.OfSet ? "(먼저 다른 것으로 갈아 끼움)" : "(먼저 벗음)")} 뒤 새로: ScrapPart +{g.SalvageScrap}{(g.SalvageBack == "" ? "" : ", " + g.SalvageBack)}");
        if (g.NewCost != "") sb.Append($" ④새로 {g.NewCost}{(g.NewAt == "" ? "" : " @" + g.NewAt)}");
        if (g.RepairAt == "" && !string.IsNullOrEmpty(buildStation)) sb.Append($" ⑤수리대 짓기 {buildStation}");
        return sb.ToString();
    }
    // the bundle line when more than one piece is worn: "묶음: 닳은 3부위 수리 ScrapPart 15(가진 ScrapPart 가방 0·상자 몫 0·무덤 2) · 분해로 얻을 수 있는 것 +15(투구 분해 포함)"
    public static string SetLine(IList<GearCase> worn, ScrapHave have, IList<SalvageOption> cands)
    {
        if (worn == null || worn.Count < 2) return "";
        int repair = 0, own = 0; var ownIds = new List<string>();
        foreach (var g in worn) { if (g.RepairScrap > 0) repair += g.RepairScrap; if (g.SalvageScrap > 0) { own += g.SalvageScrap; ownIds.Add(g.Id); } }
        int bag = ScrapOf(cands); var h = have ?? new ScrapHave();
        return $"묶음: 닳은 {worn.Count}부위 수리 ScrapPart {repair}(가진 ScrapPart {AIRepairFacts.Have(h.Bag, h.Shared, h.Graves, true)}) · 분해로 얻을 수 있는 것 +{bag}(가방 후보){(own > 0 ? $" · 닳은 것 분해 +{own}({string.Join("·", ownIds)})" : "")}";
    }
    // the one short line when the full comparison is not carried: "닳은 장비 3개(CopperHelm 13%·…) — 비교는 장비 계기 때 실음"
    public static string Brief(IList<GearCase> worn)
    {
        if (worn == null || worn.Count == 0) return "";
        var parts = new List<string>();
        foreach (var g in worn) { if (parts.Count >= 3) { parts.Add("…"); break; } parts.Add($"{g.Id} {(g.Amount <= 0 ? "부서짐" : g.Percent + "%")}"); }
        return $"닳은 장비 {worn.Count}개({string.Join("·", parts)}) — 비교는 장비 계기 때 실음";
    }
    // Shows full maintenance options on a gear trigger, gear state change, queued gear alert, maintenance goal/plan, or host speech mentioning maintenance.
    public static bool Full(string trigger, bool stateChanged, bool hasGearAlert, bool maintainGoalOrPlan, string hostSpeechText)
        => (trigger ?? "").StartsWith("gear", StringComparison.Ordinal) || stateChanged || hasGearAlert || maintainGoalOrPlan
           || System.Text.RegularExpressions.Regex.IsMatch(hostSpeechText ?? "", "maintain|수리|업그레이드|repair|upgrade|부서|닳|분해|salvage|폐품|ScrapPart", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    // a state change: the worn pieces and their level (worn / broken) are not what the last report said
    public static string StateSig(IList<GearCase> worn)
    {
        var l = new List<string>();
        if (worn != null) foreach (var g in worn) l.Add($"{g.Id}@{g.Place}:{(g.Amount <= 0 ? "b" : "w")}");
        l.Sort(string.CompareOrdinal);
        return string.Join(",", l);
    }
}
