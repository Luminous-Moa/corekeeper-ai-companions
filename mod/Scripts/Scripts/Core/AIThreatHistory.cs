using System.Collections.Generic;

// Previous assessments, scoped by the owning character state. Out-of-range observations do not call Record.
// cannotCome: the last assessment was no combat threat (whatever the reason: not targeting, no way). noWay: the last
// assessment found no way here (EnemyReach.comes false and no hit across within reach). The two are kept apart.
public sealed class AIThreatHistory<T>
{
    private readonly HashSet<T> cannotCome = new HashSet<T>();
    private readonly HashSet<T> noWay = new HashSet<T>();
    public void Record(T enemy, bool isThreat)
    {
        if (cannotCome.Count > 64) cannotCome.Clear();
        if (isThreat) cannotCome.Remove(enemy); else cannotCome.Add(enemy);
    }
    public void Record(T enemy, bool isThreat, bool wayComes)
    {
        Record(enemy, isThreat);
        if (noWay.Count > 64) noWay.Clear();
        if (wayComes) noWay.Remove(enemy); else noWay.Add(enemy);
    }
    public bool LastAssessedCannotCome(T enemy) => cannotCome.Contains(enemy);
    public bool LastAssessedNoWay(T enemy) => noWay.Contains(enemy);
}
