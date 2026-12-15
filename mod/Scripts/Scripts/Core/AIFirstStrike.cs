public enum MateTarget { None, Host, Ally }

public static class AIFirstStrike
{
    // 검수 고칠 것 1 (2026-11-09): "hurt by it just now" only for an enemy that could have been the one hitting, not every
    // enemy in the same open space. The existing judgments: its tile joins the AI's (EnemyReach.flyReach, recheck R1) and it
    // hits from where it is — within AIBaseGuard.HitReach and hitting across (AIBaseGuard.HitsAcross: nothing between, a
    // breaker, or a ranged attacker), or a ranged attacker farther off (a shot crosses the open space). No new distance.
    public static bool MayHaveHurt(bool hurt, EnemyReach r, float dist)
        => hurt && r.flyReach && (dist <= AIBaseGuard.HitReach && AIBaseGuard.HitsAcross(r) || (r.move & EnemyMove.Ranged) != 0);

    public static bool MayOpen(bool targetsMe, bool hurtByIt, MateTarget mate = MateTarget.None, bool inView = false)
        => targetsMe || hurtByIt || GuardsMate(mate, inView);

    public static bool GuardsMate(MateTarget mate, bool inView) => mate != MateTarget.None && inView;
}
