// AIPreStrike — the first strike while gathering (② 채집 중 먼저 치기). Unity-free (Tools/core-tests ApproachTests).
// While the gather rules are in charge, an enemy that can come and is within PreStrikeTiles is fought before it targets this
// character, when it is the only enemy with a way here, a kind the combat script's bodies take (KindOk), not a boss, one that
// chases (the record does not switch its chase off), my health is over the line and one of its hits cannot down me.
// The decision model's options keep AIFirstStrike's rule (no first strike on an enemy that has not noticed this AI).
public struct PreStrikeIn
{
    public bool Gathering;        // the gather rules are in charge
    public float Dist;
    public bool Comes;            // it has a way to me (EnemyReach.comes)
    public bool TargetsMe;        // already targets me: the usual entry, not this rule
    public int OtherWayFoes;      // other enemies in the sense with a way to me
    public bool KindOk;           // AICombatScript.KindOk
    public bool Boss;
    public bool ChaseDisabled;    // the record says it does not chase
    public float HpFrac;
    public bool OneHitDown;       // one of its hits can down me (the leave check's HitsICanTake ≤ OneHitDown)
}

public static class AIPreStrike
{
    public static bool Decide(in PreStrikeIn i, ApproachParams A, out string why)
    {
        if (!i.Gathering) { why = "채집 중 아님"; return false; }
        if (i.TargetsMe) { why = "이미 나를 노림"; return false; }
        if (i.Dist > A.PreStrikeTiles) { why = $"{A.PreStrikeTiles:0}칸 밖"; return false; }
        if (!i.Comes) { why = "올 길 없음"; return false; }
        if (i.OtherWayFoes > 0) { why = $"다른 적 {i.OtherWayFoes}마리"; return false; }
        if (!i.KindOk) { why = "스크립트가 맡지 않는 종"; return false; }
        if (i.Boss) { why = "보스"; return false; }
        if (i.ChaseDisabled) { why = "쫓지 않는 종"; return false; }
        if (i.HpFrac <= A.PreStrikeHpLine) { why = $"체력 {i.HpFrac * 100f:0}% ≤ {A.PreStrikeHpLine * 100f:0}%"; return false; }
        if (i.OneHitDown) { why = "한 대에 쓰러질 수 있음"; return false; }
        why = $"채집 중 {i.Dist:0.0}칸";
        return true;
    }
}
