// AIFightSpan — one stretch of a character being engaged with enemies, as the experience record and the report's recent fights count
// it. Unity-free (Tools/core-tests). AIExperience looks once a second and gives the enemies engaged at that moment:
//   - an engaged enemy opens a span; each look that is engaged moves its moment, its enemies and the health on;
//   - 5 s without one closes it. A span with a boss in it closes after 5 s without a boss: the enemies still there open the next;
//   - damage, downs, the enemies that fell and the end health are the span's own. Only an enemy engaged in it counts as fallen.
using System;
using System.Collections.Generic;

public sealed class AIFightSpan
{
    public const float QuietSec = 5f;

    public struct Foe
    {
        public int Index, Version;   // the entity
        public string Id;            // its kind
        public bool IsBoss;
        public string Mark;          // a boss's entity mark (the same for every character)
        public int[] Tile;           // a boss's tile while it is on screen; null: not on screen now
    }

    public float Start { get; private set; }          // the caller's clock
    public float Last { get; private set; }           // last engaged
    public ExpMoment First { get; private set; }
    public ExpMoment At { get; private set; }         // the moment last engaged
    public string Boss { get; private set; } = "";    // the boss last engaged ("": none in the span), its mark and its last tile on screen
    public string BossMark { get; private set; } = "";
    public int[] BossTile { get; private set; }
    public int Damage { get; private set; }
    public int Downs { get; private set; }            // set when the span closes
    public int EndHp { get; private set; }            // when last engaged
    public int MaxHp { get; private set; }
    public readonly Dictionary<string, int> Enemies = new Dictionary<string, int>(StringComparer.Ordinal);   // kind -> most at once
    public readonly Dictionary<string, int> Fell = new Dictionary<string, int>(StringComparer.Ordinal);      // kind -> fell in the span
    public readonly List<string> With = new List<string>();                                                  // the people near while engaged

    readonly Dictionary<(int index, int version), string> _foes = new Dictionary<(int, int), string>();      // engaged here and not fallen
    readonly int _downs0;
    float _bossLast;

    AIFightSpan(float now, ExpMoment at, int downs) { Start = now; First = at; _downs0 = downs; }

    public float Secs => Last - Start;

    /// <summary>One look at now. engaged: the enemies engaged at this moment; at: the moment (read only when there are some); downs: the
    /// character's downs so far. Returns the span this look closed (null: none); current is the one that goes on or opens.</summary>
    public static AIFightSpan Look(ref AIFightSpan current, float now, IReadOnlyList<Foe> engaged, ExpMoment at, int hp, int maxHp, int downs)
    {
        AIFightSpan closed = null;
        if (current != null && current.Quiet(now, engaged))
        {
            closed = current; current = null;
            closed.Downs = Math.Max(0, downs - closed._downs0);
        }
        if (engaged.Count == 0) return closed;
        if (current == null) current = new AIFightSpan(now, at, downs);
        current.Engage(now, engaged, at, hp, maxHp);
        return closed;
    }

    bool Quiet(float now, IReadOnlyList<Foe> engaged)
    {
        if (Boss == "") return engaged.Count == 0 && now - Last >= QuietSec;
        for (int i = 0; i < engaged.Count; i++) if (engaged[i].IsBoss) return false;
        return now - _bossLast >= QuietSec;
    }

    void Engage(float now, IReadOnlyList<Foe> engaged, ExpMoment at, int hp, int maxHp)
    {
        Last = now; At = at; EndHp = hp; MaxHp = maxHp;
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in engaged)
        {
            _foes[(e.Index, e.Version)] = e.Id;
            count.TryGetValue(e.Id, out int n); count[e.Id] = n + 1;
            if (!e.IsBoss) continue;
            _bossLast = now;
            if (e.Mark != BossMark) BossTile = null;
            Boss = e.Id; BossMark = e.Mark ?? "";
            if (e.Tile != null) BossTile = e.Tile;
        }
        foreach (var kv in count) { Enemies.TryGetValue(kv.Key, out int most); Enemies[kv.Key] = Math.Max(most, kv.Value); }
        if (at?.With != null) foreach (var p in at.With) if (!With.Contains(p)) With.Add(p);
    }

    public void Hurt(int damage) { Damage += damage; }

    /// <summary>The enemies engaged in this span that have not fallen, as a copy.</summary>
    public List<(int index, int version)> Standing() => new List<(int, int)>(_foes.Keys);

    /// <summary>An enemy of this span fell: counted once; one never engaged here is not counted.</summary>
    public void Fall(int index, int version)
    {
        if (!_foes.TryGetValue((index, version), out string id)) return;
        _foes.Remove((index, version));
        Fell.TryGetValue(id, out int n); Fell[id] = n + 1;
    }

    /// <summary>An enemy of this span left without falling.</summary>
    public void Leave(int index, int version) => _foes.Remove((index, version));
}
