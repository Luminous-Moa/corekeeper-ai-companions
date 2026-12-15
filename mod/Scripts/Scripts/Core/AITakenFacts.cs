// AITakenFacts — the "damage this enemy kind did to me" facts (전투-동료보호 2026-11-10; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-10-전투동료보호/1-구현.md). Unity-free (Tools/core-tests MateGuardTests).
// Live run 3 (2026-11-10, 1c8217d4) down #1: the old attack option said "이 종류에게 받은 피해(관찰 2번) 약 1/번" for a
// Caveling that then took the AI from 102 to 0 in one hit. The two "hits" of 1 were drops credited to the kind only because
// one Caveling stood within 2.5 tiles, and two observations were said as if they were the kind's damage, with "N번 맞으면
// 쓰러짐" from them.
//  - Credit: a health drop is this kind's hit only when exactly one kind is within 2.5 tiles, that enemy has this AI as its
//    attack target (AIEdge.TargetsMe), and nothing else explains it (a damage-over-time condition on the AI, a projectile
//    near while the kind is not a ranged one, another kind's ranged attacker in view — review G2).
//  - Words (review G1): fewer than MinObs observations give no per-hit number at all; a one-hit down seen from this kind
//    gives no "N번 맞으면 쓰러짐" whatever the average (the caller says the one-hit down itself).
//  - Memory (review G1): the observations are kept under a new record code (LearnedCode); the code-2 records made by the
//    old attribution are dropped on load (AIVitals.ImportLearned), the other learned numbers stay.
// 전투-근접결함 re-review 3: a one-hit record's defense / max health at the hit (recDef -1, recMax 0: not kept — an old record)
// and the AI's now (nowDef -1, nowMax 0: not read)
public struct LethalCtx
{
    public int recDef, recMax, nowDef, nowMax;
    public bool set;   // default(LethalCtx) = nothing known (it is not "defense 0")
    public LethalCtx(int recDef, int recMax, int nowDef, int nowMax) { this.recDef = recDef; this.recMax = recMax; this.nowDef = nowDef; this.nowMax = nowMax; set = true; }
    public static LethalCtx None => new LethalCtx(-1, 0, -1, 0);
}

public static class AITakenFacts
{
    public const int MinObs = 3;
    public const int LearnedCode = 5;   // memory record code of these observations (2 = before 2026-11-10, dropped)
    public const int OldLearnedCode = 2;

    public static bool Credit(int kindsNear, bool targetsMe, bool explainedElsewhere) => kindsNear == 1 && targetsMe && !explainedElsewhere;

    // hits: the hits until down said in the words (-1 when not said)
    public static string Words(int n, float per, int lethal, int myHp, out int hits, LethalCtx ctx = default)
    {
        hits = -1;
        if (lethal > 0) return $" {OneHit(n, per, lethal, ctx)}, 내 체력 지금 {myHp}";   // no period: the callers end the sentence (review fix 6)
        if (n <= 0) return " 이 종류에게 받는 피해는 모름(맞고 버틴 기록 없음).";
        if (n < MinObs) return $" 이 종류에게 받은 피해는 아직 적게 봄(관찰 {n}번) — 한 번 피해량도, 몇 번 맞으면 쓰러지는지도 모름";
        hits = (int)System.Math.Ceiling(myHp / System.Math.Max(1f, per));
        return $" 이 종류에게 받은 피해(관찰 {n}번) 약 {AIFmt.F(per, 0)}/번 → 내 체력 {myHp}이면 약 {hits}번 맞으면 쓰러짐";
    }

    // 전투-근접결함 F3 (2026-11-10): a one-hit down is said here in one sentence and never next to "피해량 모름" (the melee live
    // run said "아직 적게 봄 — 한 번 피해량도 모름" and "103에서 한 번 맞고 바로 쓰러진 적 있음" in the same option); the
    // observed average only with enough observations. The callers no longer add their own one-hit sentence.
    // F3b (F4/F5 optimization sim, sim/opt/report.md: the "한 방에 H 이상을 줄 수 있음 … 셈하지 않음" form scored 151.5 against
    // the official 164.0 and brought the attack back at low health): the sentence says the result — one hit can down me —
    // with the record in brackets; no "셈하지 않음". No final period (Words / Short end it once).
    // Re-review 3: the record outlives the armor — its defense / max health at the hit and the ones now are said inside the
    // brackets when they differ (a record with no defense kept is said as such once the AI has armor).
    public static string OneHit(int n, float per, int lethal, LethalCtx ctx = default)
    {
        if (!ctx.set) ctx = LethalCtx.None;
        string rec = ctx.recDef >= 0 ? $"방어력 {ctx.recDef}·체력 {lethal}" : $"체력 {lethal}";
        string now = "";
        if (ctx.recDef >= 0 && ctx.nowDef > ctx.recDef) now += $", 지금 방어력 {ctx.nowDef}";
        else if (ctx.recDef < 0 && ctx.nowDef > 0) now += $", 기록 때 방어력 모름·지금 방어력 {ctx.nowDef}";
        if (ctx.recMax > 0 && ctx.nowMax > ctx.recMax) now += $", 지금 최대 체력 {ctx.nowMax}(기록 때 {ctx.recMax})";
        return $"이 종류에게 한 번 맞으면 쓰러질 수 있음(기록: {rec}에서 한 방에 쓰러짐 — 한 번에 {lethal} 이상{now}{(n >= MinObs ? $", 맞고 버틴 관찰 {n}번 평균 약 {AIFmt.F(per, 0)}/번" : "")})";
    }

    // The short form for an option (no own health): the same cases; lethal > 0 is the one-hit sentence.
    public static string Short(bool known, int n, float per, int lethal = 0, LethalCtx ctx = default)
    {
        if (lethal > 0) return OneHit(known ? n : 0, per, lethal, ctx) + ".";
        if (!known || n <= 0) return "이 종류의 피해량 모름.";
        if (n < MinObs) return $"이 종류에게 받은 피해는 아직 적게 봄(관찰 {n}번, 한 번 피해량 모름).";
        return $"이 종류에게 받은 피해(관찰 {n}번) 약 {AIFmt.F(per, 0)}/번.";
    }

    // Whether a learned record of this code is kept on load (only the taken-damage code changed).
    public static bool KeepOnLoad(int code) => code != OldLearnedCode;
}
