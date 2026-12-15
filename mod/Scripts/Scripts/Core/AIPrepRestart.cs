// New perimeter damage always restarts preparation. Other changes within the same
// fight keep it. Outside a fight or at its boundary, restart at most twice.
public enum PrepChange { None, Breach, CombatFlip, HealthDrop, EmergencyReason, NewEnemy, EnemyGone, ThreatSet }

public static class AIPrepRestart
{
    public const int MaxRestarts = 2;

    public static bool Restart(PrepChange change, bool fightPrep, int restarts)
    {
        if (change == PrepChange.None) return false;
        if (change == PrepChange.Breach) return true;
        if (fightPrep && change != PrepChange.CombatFlip) return false;
        return restarts < MaxRestarts;
    }

    // Which change the preparation check sees first (the order of the old single condition, most urgent first).
    public static PrepChange Danger(bool breachPending, bool prepBreach, bool observed, bool prepCombat, bool inCombat,
        bool healthDropped, bool emergencyPending, bool reasonChanged)
    {
        if (breachPending && !prepBreach) return PrepChange.Breach;
        if (observed && prepCombat != inCombat) return PrepChange.CombatFlip;
        if (observed && healthDropped) return PrepChange.HealthDrop;
        if (emergencyPending && reasonChanged) return PrepChange.EmergencyReason;
        return PrepChange.None;
    }
}
