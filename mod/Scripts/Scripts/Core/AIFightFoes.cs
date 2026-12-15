// AIFightFoes — the enemies of a character's many-enemy fights, per character (Index, Version): when one comes back alone the many
// body takes it again. Unity-free (core-tests WM-F). Memory only: lost with the game, cleared when the world id changes. Not a
// failure — kept apart from the failure memory.
using System;
using System.Collections.Generic;

public sealed class AIFightFoes
{
    static readonly Dictionary<string, AIFightFoes> _by = new Dictionary<string, AIFightFoes>(StringComparer.Ordinal);
    public static AIFightFoes For(string member, string world)
    {
        member = member ?? ""; world = world ?? "";
        if (!_by.TryGetValue(member, out var m) || m.World != world) { m = new AIFightFoes { World = world }; _by[member] = m; }
        return m;
    }
    public static void ClearForTests() => _by.Clear();

    public string World = "";
    readonly Dictionary<(int, int), float> _foes = new Dictionary<(int, int), float>();

    public void NoteFoes(IEnumerable<(int index, int version)> foes, float now)
    {
        Expire(now, FightSpotParams.Default);
        foreach (var f in foes) _foes[(f.index, f.version)] = now;
    }
    public bool KnowsFoe(int index, int version, float now, FightSpotParams P)
        => _foes.TryGetValue((index, version), out float at) && now - at <= P.LifeSeconds;
    // the foes not seen in a fight for LifeSeconds are let go
    public void Expire(float now, FightSpotParams P)
    {
        if (_foes.Count == 0) return;
        var old = new List<(int, int)>();
        foreach (var kv in _foes) if (now - kv.Value > P.LifeSeconds) old.Add(kv.Key);
        foreach (var k in old) _foes.Remove(k);
    }
}
