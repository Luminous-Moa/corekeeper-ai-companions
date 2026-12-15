// AIHomeSlots (Core) — 모드성능 검수 2 M1 (HEAD 결정): a member's two home distance maps.
//   - Far: toward the far origin, the retreat point that does not depend on where the member stands (with a base: the walkable
//     inside tile nearest the base's seed, the point every retreat from outside the base's reach window gets; without one: a fixed
//     tile beside the core's spawn pad). Built ahead of time (at join, when the base or the core changes) and kept warm.
//   - Near: toward any other retreat point (near the base: the entrance tile a member within the reach window walks to), small
//     (NearMaxTiles: the member is near it), built when asked or ahead.
// A slot's origin that changes is built BESIDE (Fresh) and swapped in when it is complete — a warm map is never dropped in place;
// an ask for the new origin is answered from the fresh map's final tiles meanwhile (near home first), the old one keeps answering
// its own origin. An ask from far away (more than FarAsk tiles) whose point lies within SameHome tiles of the far origin (the
// spawn pad's ring) is answered by the far map (its way ends a few tiles off: the same place).
// Every map of the member gets every cost change (TileChanged); Step runs them in work units: the far map, the near map, then the
// fresh ones (swapped when done). Unity-free (core-tests HS*).
using System;

public sealed class AIHomeSlots
{
    public const int NearMaxTiles = 16384, SameHome = 4, FarAsk = 32;   // (16384 tiles: about 64 tiles round a point near the base, 100~200 KB)
    public sealed class Slot
    {
        public AIHomeMap Map, Fresh;
        public string Why = "", FreshWhy = "";
        public bool HasSource => Map != null && Map.HasSource;
        public (int x, int y) Source => Map.Source;
        public bool FreshFor((int x, int y) o) => Fresh != null && Fresh.HasSource && Fresh.Source == o;
        public bool MapFor((int x, int y) o) => HasSource && Source == o;
    }
    public readonly Slot Far = new Slot(), Near = new Slot();
    private readonly Func<int, int, int> _cost;
    private readonly int _farMax, _nearMax;
    public int Swaps, Builds;

    public AIHomeSlots(Func<int, int, int> cost, int farMaxTiles = AIHomeMap.DefaultMaxTiles, int nearMaxTiles = NearMaxTiles)
    { _cost = cost; _farMax = farMaxTiles; _nearMax = nearMaxTiles; }

    // 모드성능2 R1 (design-2.md R4-2): the member's maps share one block pool; a map dropped here gives its blocks back (Drop)
    public readonly AIHomeMap.BlockPool Pool = new AIHomeMap.BlockPool();
    private AIHomeMap New(Slot s, (int x, int y) o) { var m = new AIHomeMap(_cost, ReferenceEquals(s, Far) ? _farMax : _nearMax, Pool); m.Begin(o); Builds++; return m; }
    private static void Drop(AIHomeMap m) { m?.Release(); }
    // the slot's origin: the first map is built in place; another origin (or rebuild: the same one again) beside, swapped when done
    public void Set(Slot s, (int x, int y) o, string why, bool rebuild = false)
    {
        if (!s.HasSource) { Drop(s.Map); Drop(s.Fresh); s.Map = New(s, o); s.Why = why; s.Fresh = null; return; }
        if (s.MapFor(o) && !rebuild) { if (s.Fresh != null && !s.FreshFor(o)) { Drop(s.Fresh); s.Fresh = null; } return; }   // (a fresh one for an origin left: dropped)
        if (s.FreshFor(o)) return;
        Drop(s.Fresh);
        s.Fresh = New(s, o); s.FreshWhy = why;
    }
    public void SetFar((int x, int y) o, string why) => Set(Far, o, why);
    public void SetNear((int x, int y) o, string why) => Set(Near, o, why);
    public void Rebuild(string why) { if (Far.HasSource) Set(Far, Far.Source, why, true); if (Near.HasSource) Set(Near, Near.Source, why, true); }

    // the map that answers an ask from me toward o (null: none yet); far: it is the far slot's (the caller says "capped" is a wait
    // on a near map)
    public AIHomeMap For((int x, int y) me, (int x, int y) o, out bool far)
    {
        far = true;
        if (Far.MapFor(o)) return Far.Map;
        if (Far.FreshFor(o)) return Far.Fresh;
        far = false;
        if (Near.MapFor(o)) return Near.Map;
        if (Near.FreshFor(o)) return Near.Fresh;
        far = true;
        if (Far.HasSource && AIWindowLeg.Chebyshev(o, Far.Source) <= SameHome && AIWindowLeg.Chebyshev(me, o) > FarAsk) return Far.Map;
        far = false;
        return null;
    }
    // an ask's map: the one for o, else a near map toward o begun (beside a warm one)
    public AIHomeMap Ask((int x, int y) me, (int x, int y) o, out bool far)
    {
        var m = For(me, o, out far);
        if (m != null) return m;
        SetNear(o, "ask");
        return For(me, o, out far);
    }

    public bool TileChanged(int x, int y)
    {
        bool c = false;
        if (Far.Map != null) c |= Far.Map.TileChanged(x, y);
        if (Far.Fresh != null) c |= Far.Fresh.TileChanged(x, y);
        if (Near.Map != null) c |= Near.Map.TileChanged(x, y);
        if (Near.Fresh != null) c |= Near.Fresh.TileChanged(x, y);
        return c;
    }
    public bool Idle => Done(Far) && Done(Near);
    static bool Done(Slot s) => (s.Map == null || s.Map.Idle) && s.Fresh == null;
    public bool Repairing => Far.Map != null && Far.Map.Repairing || Near.Map != null && Near.Map.Repairing || Far.Fresh != null && Far.Fresh.Repairing || Near.Fresh != null && Near.Fresh.Repairing;
    // up to units of work (the warm maps first, then the fresh ones; a finished fresh map is swapped in); true when all is done
    public bool Step(int units)
    {
        if (Far.Map != null && !Far.Map.Idle) { Far.Map.Step(units); return Idle; }
        if (Near.Map != null && !Near.Map.Idle) { Near.Map.Step(units); return Idle; }
        if (Far.Fresh != null) { StepFresh(Far, units); return Idle; }
        if (Near.Fresh != null) { StepFresh(Near, units); return Idle; }
        return true;
    }
    void StepFresh(Slot s, int units) { if (s.Fresh.Step(units)) { Drop(s.Map); s.Map = s.Fresh; s.Why = s.FreshWhy; s.Fresh = null; Swaps++; } }
    public long Bytes => B(Far.Map) + B(Far.Fresh) + B(Near.Map) + B(Near.Fresh);
    public long FarBytes => B(Far.Map) + B(Far.Fresh);
    public long NearBytes => B(Near.Map) + B(Near.Fresh);
    static long B(AIHomeMap m) => m == null ? 0 : m.Bytes;
    public void Clear() { Drop(Far.Map); Drop(Far.Fresh); Drop(Near.Map); Drop(Near.Fresh); Far.Map = Far.Fresh = Near.Map = Near.Fresh = null; }
}
