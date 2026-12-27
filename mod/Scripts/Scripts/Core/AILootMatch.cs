// AILootMatch — which dead thing an item that appeared on the ground came from. Unity-free (Tools/core-tests). A dead thing can be the
// source when the item lies in one of the places it drops to and is one of the things it could drop. One such thing: that one. Several of
// one kind: the kind alone, and nothing when who it was matters (a grave, a boss). Several of different kinds, or none: nothing.
//   Refall   an item that went into a bag without room for it and fell again as a new thing: which new thing keeps which origin
//   Laid     the things on the ground told an origin, with what each held and its tile: the origin of one picked up after the game merged
//            others of its item on that tile into it
using System;
using System.Collections.Generic;
using System.Linq;

public static class AILootMatch
{
    /// <summary>A square on the ground a drop falls in.</summary>
    public struct Box { public float X, Z, Half; }

    public sealed class Dead
    {
        public string Kind = "";
        public bool One;           // it is a source only as itself, never as "one of its kind"
        public Box[] Boxes = new Box[0];
        public HashSet<(int id, int variation)> Items = new HashSet<(int, int)>();   // what it could drop
    }

    const float Slack = 0.02f;   // the place is read back as a float
    /// <summary>The drop's spread: 0.3 tiles for each tile of the body's width, 0.3 at least.</summary>
    public static float HalfOf(int width) => 0.3f * Math.Max(1, width);

    /// <summary>one: the source's index in dead (-1: not one). kind: its kind, also when several of that kind fit; null: no source.
    /// fit: every index that fits.</summary>
    public static void Match(IReadOnlyList<Dead> dead, float x, float z, (int id, int variation) item, List<int> fit, out int one, out string kind)
    {
        one = -1; kind = null; fit.Clear();
        int n = 0; bool same = true, self = false;
        for (int i = 0; i < dead.Count; i++)
        {
            var d = dead[i];
            if (!d.Items.Contains(item) || !Array.Exists(d.Boxes, b => Math.Abs(x - b.X) <= b.Half + Slack && Math.Abs(z - b.Z) <= b.Half + Slack)) continue;
            fit.Add(i);
            if (n++ == 0) { one = i; kind = d.Kind; } else same &= d.Kind == kind;
            self |= d.One;
        }
        if (n <= 1) return;
        one = -1;
        if (!same || self) kind = null;
    }

    /// <summary>One item that fell again in one step, out of all the bags that had no room for it. A new thing of it that lies where one of
    /// the things picked up lay keeps that one's origin, when the new ones are together as many as fell and at no place more than lay there;
    /// two origins at one place that are not the same: none.</summary>
    public sealed class Refall<TThing, TOrigin> where TOrigin : class
    {
        readonly Func<TOrigin, TOrigin, bool> _same;
        readonly List<(float x, float z, int n, TOrigin of)> _from = new List<(float, float, int, TOrigin)>();
        readonly List<(TThing thing, float x, float z, int n, TOrigin of)> _back = new List<(TThing, float, float, int, TOrigin)>();
        public int Fell { get; private set; }
        public Refall(Func<TOrigin, TOrigin, bool> same) { _same = same; }

        /// <summary>fell of it fell again, out of things that lay at these places and gave up n each (of null: its origin is not known).</summary>
        public void Add(int fell, IEnumerable<(float x, float z, int n, TOrigin of)> from) { Fell += fell; _from.AddRange(from); }

        /// <summary>A new thing on the ground with n of the item; false: it lies at none of the places.</summary>
        public bool Back(TThing thing, float x, float z, int n)
        {
            var here = _from.FindAll(f => At(f.x, f.z, x, z));
            if (here.Count == 0) return false;
            var of = here[0].of;
            _back.Add((thing, x, z, n, of != null && here.TrueForAll(f => f.of != null && _same(of, f.of)) ? of : null));
            return true;
        }
        static bool At(float ax, float az, float bx, float bz) => Math.Abs(ax - bx) <= Slack && Math.Abs(az - bz) <= Slack;

        /// <summary>The new things that keep an origin, with where they lie and how many each holds.</summary>
        public List<(TThing thing, TOrigin of, float x, float z, int n)> Settled()
        {
            bool fits = _back.Sum(b => b.n) == Fell && _from.TrueForAll(p => _back.Where(b => At(b.x, b.z, p.x, p.z)).Sum(b => b.n) <= _from.Where(f => At(f.x, f.z, p.x, p.z)).Sum(f => f.n));
            return _back.Where(b => fits && b.of != null).Select(b => (b.thing, b.of, b.x, b.z, b.n)).ToList();
        }
    }

    /// <summary>The things on the ground told an origin, each with what it held then and its tile. The game merges two things of one item
    /// that lie still on one tile: one takes what the other held, the emptied one goes. A thing picked up holding more than it was told is
    /// made up of those of its item gone from its tile without being picked up.</summary>
    public sealed class Laid<TThing, TOrigin> where TOrigin : class
    {
        sealed class One { public TOrigin Of; public (int id, int variation) Item; public int N, X, Z; }
        readonly Dictionary<TThing, One> _all = new Dictionary<TThing, One>();
        readonly Func<TOrigin, TOrigin, bool> _fit;
        readonly Func<TOrigin, TOrigin, TOrigin> _together;
        /// <summary>fit: two origins that can be told as one; together: that one.</summary>
        public Laid(Func<TOrigin, TOrigin, bool> fit, Func<TOrigin, TOrigin, TOrigin> together) { _fit = fit; _together = together; }

        public void Clear() => _all.Clear();
        public bool Has(TThing thing) => _all.ContainsKey(thing);
        public bool Told(TThing thing, out TOrigin of) { bool has = _all.TryGetValue(thing, out var it); of = has ? it.Of : null; return has; }
        /// <summary>A thing told this origin, holding n of the item at this tile.</summary>
        public void Tell(TThing thing, TOrigin of, (int id, int variation) item, int n, int x, int z) => _all[thing] = new One { Of = of, Item = item, N = n, X = x, Z = z };

        /// <summary>The origin of a thing as it is picked up (side: its counts in that step; there: on the ground now). Holding as many as it
        /// was told: its own. More: one origin of them all when the things gone from its tile make up the rest exactly and all their origins
        /// fit its own. Otherwise null, and why ("": it was told none).</summary>
        public TOrigin Picked(TThing thing, AIBagMatch.Side side, Func<TThing, bool> there, out string why)
        {
            why = "";
            if (!_all.TryGetValue(thing, out var it)) return null;
            side.Before.TryGetValue(it.Item, out int n);
            if (n == it.N) return it.Of;
            if (n < it.N) { why = $"{n} on the ground, {it.N} when its origin was told"; return null; }
            int known = it.N; var of = it.Of; bool fit = true;
            foreach (var kv in _all)
            {
                if (!Gone(kv.Key, kv.Value, thing, it, there)) continue;
                known += kv.Value.N;
                fit &= _fit(it.Of, kv.Value.Of);
                if (fit) of = _together(of, kv.Value.Of);
            }
            if (fit && known == n) return of;
            why = fit ? $"merged on the ground with others: {n}, {known} of them known" : $"merged on the ground with things of another origin: {n}";
            return null;
        }

        /// <summary>A thing a bag took from in a step: forgotten. One that held more than it was told takes with it the things gone from its
        /// tile (they went into it, or cannot be told from those that did).</summary>
        public void Taken(TThing thing, AIBagMatch.Side side, Func<TThing, bool> there)
        {
            if (!_all.TryGetValue(thing, out var it) || !side.Lost && side.Down(it.Item) <= 0) return;
            _all.Remove(thing);
            side.Before.TryGetValue(it.Item, out int n);
            if (n <= it.N) return;
            foreach (var k in _all.Where(kv => Gone(kv.Key, kv.Value, thing, it, there)).Select(kv => kv.Key).ToList()) _all.Remove(k);
        }

        /// <summary>The things not on the ground any more are kept while a thing of their item on their tile is there; the others are forgotten.</summary>
        public void Forget(Func<TThing, bool> there)
        {
            var here = new List<One>(); var gone = new List<KeyValuePair<TThing, One>>();
            foreach (var kv in _all) if (there(kv.Key)) here.Add(kv.Value); else gone.Add(kv);
            foreach (var g in gone) if (!here.Exists(o => Same(o, g.Value))) _all.Remove(g.Key);
        }

        static bool Same(One a, One b) => a.Item.Equals(b.Item) && a.X == b.X && a.Z == b.Z;
        static bool Gone(TThing k, One o, TThing thing, One it, Func<TThing, bool> there) => !EqualityComparer<TThing>.Default.Equals(k, thing) && Same(o, it) && !there(k);
    }

    /// <summary>The one of now that was not there before; false: none is new, or more than one.</summary>
    public static bool Appeared<T>(ICollection<T> before, IReadOnlyList<T> now, out T one)
    {
        one = default; int n = 0;
        foreach (var x in now) if (!before.Contains(x)) { one = x; n++; }
        if (n != 1) one = default;
        return n == 1;
    }
}
