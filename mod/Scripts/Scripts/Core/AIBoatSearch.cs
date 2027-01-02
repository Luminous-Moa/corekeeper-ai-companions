using System;
using System.Collections.Generic;

public static class AIBoatSearch
{
    public sealed class WaterFillGuard
    {
        private HashSet<(int x, int y)> _banned;
        public bool SeaBlocked { get; private set; }
        public bool Banned(int x, int y) => _banned?.Contains((x, y)) == true;
        public enum Verdict { Accept, Retry, Blocked }

        public static bool Violates(IReadOnlyList<(int x, int y)> path, FillCaps caps, Func<int, int, bool> waterFill,
            out (int x, int y) fourth)
            => AIBoatRules.FindConsecutiveWaterFillViolation(path, waterFill,
                (x, y) => caps.HasBagBoat || caps.RidingBoat || caps.IsSeaWater?.Invoke(x, y) == true,
                AIBoatRules.SeaWaterMaxFillWidth, out fourth, AIBoatRules.SeaWaterMaxFillWidth - caps.RemainingSeaFillBudget,
                caps.AlreadyBridged);

        public Verdict Review(IReadOnlyList<(int x, int y)> path, FillCaps caps, Func<int, int, bool> waterFill,
            out (int x, int y) fourth)
        {
            if (!Violates(path, caps, waterFill, out fourth)) return Verdict.Accept;
            SeaBlocked |= caps.IsSeaWater?.Invoke(fourth.x, fourth.y) == true;
            if (_banned == null) _banned = new HashSet<(int, int)>();
            return _banned.Count < 6 && _banned.Add(fourth) ? Verdict.Retry : Verdict.Blocked;
        }
        public AITunnelSearch.PlanBlockKind Classify(bool wideSea, bool capped, bool protectedWall, bool explosive,
            bool toolShort, bool immune, bool hasBoat, bool riding)
            => AIBoatRules.SeaBlocked(SeaBlocked || wideSea, capped, protectedWall, explosive, toolShort, immune, hasBoat, riding)
                ? AITunnelSearch.PlanBlockKind.SeaNeedsBoat : AITunnelSearch.PlanBlockKind.Other;
    }

    public sealed class BoatRoute
    {
        public readonly List<(int x, int y)> path = new List<(int, int)>();
        public readonly List<bool> pathOnBoat = new List<bool>();
        public readonly List<(int x, int y)> shoreMineWalls = new List<(int, int)>();
        public int Cost;
    }

    public sealed class Options
    {
        public bool HasBagBoat, RidingBoat;
        public Func<int, int, bool> Water, Own, CanLaunch, Wall, CanLand;
    }

    public class BoatGlobalMap
    {
        private readonly Options _opt;
        private readonly Func<int, int, bool> _waterAllowed;
        private readonly Func<int, int, int> _cost;
        private readonly int _limit;
        private readonly (int x, int y, bool boat) _start;
        private readonly SortedSet<(int cost, int x, int y, bool boat)> _queue = new SortedSet<(int, int, int, bool)>();
        private readonly Dictionary<(int x, int y, bool boat), int> _dist = new Dictionary<(int, int, bool), int>();
        private readonly Dictionary<(int x, int y, bool boat), (int x, int y, bool boat)> _prev =
            new Dictionary<(int, int, bool), (int, int, bool)>();
        private readonly Dictionary<(int x, int y), (bool boat, bool sailed)> _settled = new Dictionary<(int, int), (bool, bool)>();
        private static readonly (int x, int y)[] Directions = { (1, 0), (-1, 0), (0, 1), (0, -1) };
        public int Tiles => _settled.Count;
        public long Bytes => _dist.Count * 112L + _queue.Count * 64L;
        public bool Capped { get; private set; }
        public int Frontier => _queue.Count == 0 ? int.MaxValue : _queue.Min.cost;
        protected Func<int, int, bool, bool> Goal;
        public BoatRoute Result { get; private set; }
        public bool Done { get; private set; }

        public BoatGlobalMap((int x, int y) start, Func<int, int, int> cost, Options options, int limit = int.MaxValue, Func<int, int, bool> waterAllowed = null)
        {
            _opt = options;
            _waterAllowed = waterAllowed;
            _cost = cost;
            _limit = limit;
            _start = (start.x, start.y, options.RidingBoat);
            _queue.Add((0, start.x, start.y, options.RidingBoat));
            _dist[_start] = 0;
        }

        public int DistAt(int x, int y) => _settled.TryGetValue((x, y), out var state) ? _dist[(x, y, state.boat)] : int.MaxValue;
        public bool SailedTo(int x, int y) => _settled.TryGetValue((x, y), out var state) && state.sailed;

        public bool Step(int units)
        {
            if (Done) return true;
            while (units-- > 0 && _queue.Count > 0)
            {
                if (Tiles >= _limit) { Capped = true; return Done = true; }
                var u = _queue.Min;
                _queue.Remove(u);
                bool sailed = u.boat || _start.boat || _prev.TryGetValue((u.x, u.y, u.boat), out var parent) && SailedTo(parent.x, parent.y);
                _settled[(u.x, u.y)] = (u.boat, sailed);
                if (Goal != null && Goal(u.x, u.y, u.boat))
                {
                    Result = Route(u.x, u.y);
                    return Done = true;
                }
                foreach (var d in Directions)
                {
                    if (d.x > 0 && u.x == int.MaxValue || d.x < 0 && u.x == int.MinValue ||
                        d.y > 0 && u.y == int.MaxValue || d.y < 0 && u.y == int.MinValue) continue;
                    int x = u.x + d.x, y = u.y + d.y;
                    if (_settled.ContainsKey((x, y))) continue;
                    bool water = _opt.Water(x, y);
                    int c;
                    if (water)
                    {
                        if (_waterAllowed?.Invoke(x, y) == false) continue;
                        if (u.boat) c = AIBoatRules.WaterStepCost;
                        else if (_opt.Own?.Invoke(x, y) == true) c = AIBoatRules.BoardOnlyCost;
                        else if ((_opt.HasBagBoat || _start.boat) && _opt.CanLaunch?.Invoke(x, y) != false) c = AIBoatRules.LaunchCost;
                        else continue;
                    }
                    else
                    {
                        c = _cost(x, y);
                        if (c < 1) continue;
                        if (u.boat)
                        {
                            if (_opt.CanLand?.Invoke(x, y) == false) continue;
                            c = AIBoatRules.DisembarkRecoverCost + (_opt.Wall?.Invoke(x, y) == true ? c : 0);
                        }
                    }
                    if (u.cost > int.MaxValue - c) continue;
                    int next = u.cost + c;
                    var key = (x, y, water);
                    if (_dist.TryGetValue(key, out int old))
                    {
                        if (next >= old) continue;
                        _queue.Remove((old, x, y, water));
                    }
                    _dist[key] = next;
                    _prev[key] = (u.x, u.y, u.boat);
                    _queue.Add((next, x, y, water));
                }
            }
            return Done = _queue.Count == 0;
        }

        public BoatRoute Route(int x, int y)
        {
            if (!_settled.TryGetValue((x, y), out var state)) return null;
            var route = new BoatRoute { Cost = DistAt(x, y) };
            var n = (x, y, boat: state.boat);
            while (!n.Equals(_start))
            {
                route.path.Add((n.x, n.y));
                route.pathOnBoat.Add(n.boat);
                var before = _prev[n];
                if (before.boat && !n.boat && _opt.Wall?.Invoke(n.x, n.y) == true) route.shoreMineWalls.Add((n.x, n.y));
                n = before;
            }
            route.path.Reverse();
            route.pathOnBoat.Reverse();
            route.shoreMineWalls.Reverse();
            return route;
        }

        public void Release()
        {
            _queue.Clear();
            _dist.Clear();
            _prev.Clear();
            _settled.Clear();
            Done = true;
        }
    }

    public sealed class BoatFindJob : BoatGlobalMap
    {
        public BoatFindJob((int x, int y) start, Func<int, int, bool, bool> goal, Func<int, int, int> cost,
            Options options, int limit = 16384) : base(start, cost, options, limit) { Goal = goal; }
    }

    public static BoatRoute FindBoatRoute((int x, int y) start, (int x, int y) end, Func<int, int, int> cost, Options options)
    {
        var job = new BoatFindJob(start, (x, y, boat) => x == end.x && y == end.y, cost, options);
        try { job.Step(int.MaxValue); return job.Result; }
        finally { job.Release(); }
    }
}
