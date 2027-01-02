// AIExploreJudge — the map verdicts of an exploration goal (탐험 지도 판정 2026-11-11; work notes 2026-11-11-반복오류/sim-1
// and 2026-11-11-탐험판정). Unity-free (core-tests EXJ).
//
// The code works over the map this character has observed (AITravel's walk map: walkable / blocked / never observed)
// and puts only the VERDICT on the choices — the decision model is not given the map (사용자 결정: "정보를 주는 게 아니라
// 계산모델을 따로 두고 판정만 주입"):
//  - a walking exit: "걸어서 갈 수 있는 새 곳 — 안 본 영역까지 경로 N칸" or "가 본 곳으로 돌아감 — …",
//  - a dig choice only for ground that is NOT reached on foot, through the fewest walls the pick breaks now,
//  - on the dig choice the whole-map sentence: is there new ground on foot at all.
//
// What is "known" and what is "new" is judged by SIGHT (사용자 지시 2026-11-11: "시야 기준으로 … 4x4 구조는 지형을 읽어서
// 가 본 곳인지 안 가 본 곳인지 상태를 주입하기 이전에 제시된 것"): the stood-on 4x4 memory is not read here.
//  - known: every cell the character has observed, whether it stood there or not;
//  - new ground on foot: a walkable cell next to a cell never observed (the walk can go on into what was not seen);
//  - new ground behind walls: ground not reached on foot that holds such a cell (or runs out of the window);
//  - ground behind walls that was seen to its end is known ground: a way out only (when the no-progress watch asks, or
//    when there is no new ground at all — then it is where the view moves on).
// With the 4x4 memory the scraps of zones beside walked ground counted as new: 80 of the 134 scenes of the first live
// run's closed room had "new ground on foot" inside the room, and 91 % of the exits outside the base (07:19 run) were new.
//
// The wording's ground is the decision-model simulation (sim-1 V3b / V3c, sim-2, sim-3): the action form "벽을 파서 새
// 곳으로 나아가기 — …" was chosen in the closed-base calls and not when a walking exit led to new ground; the
// conditional form "…파면 닿는 새 곳" 0 %.
//
// Window: the (2*Radius+1)^2 cells around the character, as arrays (the cost does not grow with the map). A walk that
// would leave the window is not followed; the verdict then says what it covers (Capped / WalkUnsure).
//
// The numbers (근거):
//  - an exit's walk is followed to the window edge (검수 2: cut at 40 steps, an exit whose new ground lay farther read
//    "가 본 곳으로 돌아감" and the dig choices went in front of it).
//  - what a way behind walls may cross is what the dig walk breaks on its way (AITunnel): walls the pick breaks and
//    big roots (검수 2: in the 07:19 run a cave of 87-146 cells behind ONE big-root cell was never a target in 114 of
//    the 119 scenes outside the base). Water, objects, walls the tool is short for are not crossed.
//  - DigMaxWalls 4 / DigMaxSteps 30: sim-1 offered dig targets within 30 steps (1-3 walls in its scenes); its variant
//    that offered "벽 11~16칸 뒤부터 안 본 영역" drew the model whatever the wall count, so far targets and a bare wall
//    with nothing seen behind it are not offered.
//  - WayOutCells 12: seen ground behind walls is a way out only when it is at least this large (a pocket of a few
//    cells leads nowhere).
using System;
using System.Collections.Generic;

public static class AIExploreJudge
{
    public const int Radius = 64;
    public const int DigMaxWalls = 4;
    public const int DigMaxSteps = 30;
    public const int DigChoices = 2;
    public const int WayOutCells = 12;
    public const float DigOppositeMarginTiles = 0.5f;
    public const float DigCostWeightTilesPerSec = 0.75f;

    public static bool IsOppositeDig(float tx, float ty, float destX, float destY, float fromX, float fromY)
    {
        float dTarget = (float)Math.Sqrt((tx - destX) * (tx - destX) + (ty - destY) * (ty - destY));
        float dFrom = (float)Math.Sqrt((fromX - destX) * (fromX - destX) + (fromY - destY) * (fromY - destY));
        return dTarget > dFrom + DigOppositeMarginTiles;
    }

    public static int CompareDigToward(
        float ax, float ay, float aEstSec, int aObs, int aSteps,
        float bx, float by, float bEstSec, int bObs, int bSteps,
        float destX, float destY, float fromX, float fromY, bool hasFrom)
    {
        float da = (float)Math.Sqrt((ax - destX) * (ax - destX) + (ay - destY) * (ay - destY));
        float db = (float)Math.Sqrt((bx - destX) * (bx - destX) + (by - destY) * (by - destY));
        if (hasFrom)
        {
            bool aOpp = IsOppositeDig(ax, ay, destX, destY, fromX, fromY);
            bool bOpp = IsOppositeDig(bx, by, destX, destY, fromX, fromY);
            if (aOpp != bOpp) return aOpp ? 1 : -1;
        }
        float sa = da + DigCostWeightTilesPerSec * Math.Max(0f, aEstSec);
        float sb = db + DigCostWeightTilesPerSec * Math.Max(0f, bEstSec);
        if (Math.Abs(sa - sb) > 0.05f) return sa.CompareTo(sb);
        if (aObs != bObs) return aObs.CompareTo(bObs);
        if (aSteps != bSteps) return aSteps.CompareTo(bSteps);
        if (Math.Abs(da - db) > 1e-4f) return da.CompareTo(db);
        if (Math.Abs(ax - bx) > 1e-4f) return ax.CompareTo(bx);
        return ay.CompareTo(by);
    }

    // What a walk from one cell reaches. New: a walkable cell next to never-observed cells (the four sides; a cell that
    // touches one only at a corner is not: the walk does not go on from it), Steps away. Capped: the walk left the window
    // before everything was looked at.
    public struct ExitVerdict
    {
        public bool Judged, New, Capped;
        public int Steps;
        public AITravelRules.Cell Cell;
    }

    public enum DigStepKind : byte { Blocked = 0, Wall = 1, Root = 2, FillWater = 3, FillPit = 4, FillLava = 5 }

    public readonly struct DigStep
    {
        public readonly DigStepKind Kind;
        public readonly int Hits;
        public DigStep(DigStepKind kind, int hits = 0) { Kind = kind; Hits = hits; }
        public bool IsFill => Kind == DigStepKind.FillWater || Kind == DigStepKind.FillPit || Kind == DigStepKind.FillLava;
    }

    // Ground not reached on foot, behind cells the dig walk breaks or fills now.
    public sealed class Dig
    {
        public AITravelRules.Cell Target;
        public int Walls, Roots, Steps, Cells;
        public int WaterFills, PitFills, LavaFills, TotalHits;
        public bool New;
        public bool WalkUnsure;   // the character's own walk left the window and this ground does too: "not on foot" holds inside the window only
        public int TotalFills => WaterFills + PitFills + LavaFills;
        public int Obstacles => Walls + Roots + TotalFills;
        public float EstimatedSeconds => AIMoveEstimate.Seconds(Steps + TotalFills * (AIFillCross.FillCost - 1), TotalHits);
    }

    public sealed class Look
    {
        public readonly AITravelRules.Cell At;
        public readonly int Ox, Oy, W;
        readonly sbyte[] _st;      // 1 walkable, 0 blocked, -1 never observed
        readonly bool _forceNothingNew;
        readonly short[] _walk;    // steps on foot from At (-1: not reached)
        // Work arrays of one walk, shared by every look of the thread (a look keeps only its window: the map and
        // the walk from At — about 50 KB; the four work arrays are another 270 KB, made once). A walk's
        // result is read before the next walk starts, so sharing them is safe on one thread; the choice builds run on
        // the game's main thread.
        [ThreadStatic] static int[] _mark, _dist, _queue, _best, _prev, _fillPack;
        [ThreadStatic] static int _stamp;
        public int Reached;        // cells reached on foot from At (inside the window)
        public bool WalkComplete;  // that walk did not touch the window edge
        public ExitVerdict Walk;   // the whole-map verdict: new ground on foot from At, any way
        public int Work;           // cells looked at so far (cost)
        List<Dig> _digs; int _digsKey = int.MinValue; bool _digsWithFill;
        readonly Dictionary<long, ExitVerdict> _exits = new Dictionary<long, ExitVerdict>();

        private readonly sbyte[] _water;
        private readonly bool _hasBoat;
        public bool WaterFront { get; private set; }
        public AITravelRules.Cell WaterEnd { get; private set; }
        private bool Water(int i) => _water != null && _water[i] > 0;
        private bool Open(int i) => _st[i] == 1 || Water(i);

        internal Look(AITravelRules.Cell at, sbyte[] st, int radius, bool forceNothingNew = false, sbyte[] water = null, bool hasBoat = false)
        {
            _water = water; _hasBoat = hasBoat;
            At = at; W = radius * 2 + 1; Ox = at.X - radius; Oy = at.Y - radius; _st = st; _forceNothingNew = forceNothingNew;
            int n = W * W;
            _walk = new short[n];
            for (int i = 0; i < n; i++) _walk[i] = -1;
            int start = Idx(at);
            Walk = Flood(start, null, int.MaxValue, out int tail, out bool complete);
            for (int i = 0; i < tail; i++) _walk[_queue[i]] = (short)Math.Min(_dist[_queue[i]], short.MaxValue);
            Reached = tail; WalkComplete = complete;
            if (_water != null && !_forceNothingNew)
                for (int i = 0; i < tail; i++)
                {
                    int q = _queue[i];
                    if (q != start && Water(q) && Frontier(q)) { WaterFront = true; WaterEnd = CellOf(q); break; }
                }
        }

        int Idx(AITravelRules.Cell c) { int x = c.X - Ox, y = c.Y - Oy; return x < 0 || y < 0 || x >= W || y >= W ? -1 : y * W + x; }
        AITravelRules.Cell CellOf(int i) => new AITravelRules.Cell(Ox + i % W, Oy + i / W);
        public int State(AITravelRules.Cell c) { int i = Idx(c); return i < 0 ? -1 : _st[i]; }
        // steps on foot from At (-1: not reached on foot inside the window)
        public int WalkSteps(AITravelRules.Cell c) { int i = Idx(c); return i < 0 ? -1 : _walk[i]; }

        bool Frontier(int i)
        {
            if (_forceNothingNew) return false;
            int x = i % W, y = i / W;
            return x > 0 && _st[i - 1] < 0 || x < W - 1 && _st[i + 1] < 0 || y > 0 && _st[i - W] < 0 || y < W - 1 && _st[i + W] < 0;
        }

        // A walk from `start` over walkable cells (not through `forbidden`), at most maxSteps: the nearest new ground.
        // The queue holds the reached cells in walking order (tail of them).
        ExitVerdict Flood(int start, Func<int, bool> forbidden, int maxSteps, out int tail, out bool complete)
        {
            var v = new ExitVerdict { Judged = true };
            tail = 0; complete = true;
            if (start < 0) { v.Judged = false; return v; }
            Scratch();
            int stamp = ++_stamp;
            _queue[tail++] = start; _mark[start] = stamp; _dist[start] = 0;
            for (int head = 0; head < tail; head++)
            {
                int i = _queue[head], d = _dist[i], x = i % W, y = i / W;
                if (x == 0 || y == 0 || x == W - 1 || y == W - 1) complete = false;
                for (int k = 0; k < 4; k++)
                {
                    int nb = k == 0 ? (x < W - 1 ? i + 1 : -1) : k == 1 ? (x > 0 ? i - 1 : -1) : k == 2 ? (y < W - 1 ? i + W : -1) : (y > 0 ? i - W : -1);
                    if (nb < 0 || !Open(nb) || Water(nb) && !Water(i) && !_hasBoat && _water[nb] != 2 || _mark[nb] == stamp || forbidden != null && forbidden(nb)) continue;
                    if (d >= maxSteps) { complete = false; continue; }
                    _mark[nb] = stamp; _dist[nb] = d + 1; _queue[tail++] = nb;
                }
            }
            Work += tail;
            // the nearest new ground, in walking order: a walkable cell next to never-observed cells
            for (int qi = 0; qi < tail; qi++)
            {
                int i = _queue[qi];
                if (!Open(i)) continue;   // the start itself may be a cell held as blocked (standing on an object's cell)
                if (Frontier(i)) { v.New = true; v.Steps = _dist[i]; v.Cell = CellOf(i); break; }
            }
            v.Capped = !v.New && !complete;
            return v;
        }
        void Scratch()
        {
            int n = W * W;
            if (_mark != null && _mark.Length == n) return;
            _mark = new int[n]; _dist = new int[n]; _queue = new int[n]; _best = new int[n]; _prev = new int[n]; _fillPack = new int[n]; _stamp = 0;
        }
        // One walking exit: what a walk from its gate reaches without coming back through `forbidden` (the cells of the
        // space the exits were asked for; for a corridor way the cell the character stands on). areaKey tells apart two
        // spaces that hold the same gate cell.
        public ExitVerdict Exit(AITravelRules.Cell gate, Func<AITravelRules.Cell, bool> forbidden, int areaKey = 0)
        {
            int g = Idx(gate);
            if (g < 0 || !Open(g)) return new ExitVerdict();
            long key = ((long)areaKey << 32) | (uint)g;
            if (_exits.TryGetValue(key, out var v)) return v;
            v = Flood(g, forbidden == null ? (Func<int, bool>)null : i => i != g && forbidden(CellOf(i)), int.MaxValue, out _, out _);
            if (!Walk.New && WalkComplete) v.Capped = false;   // the whole walk from At found nothing new: no exit leads to any, however far it was followed
            _exits[key] = v;
            return v;
        }

        // Steps on foot from one walkable cell to another inside the window (-1: not reached). 갈래 유지 2026-11-12: the gather
        // script's head — the steps from an exit's gate to the new ground it set out for (Core/AIGatherHead.cs).
        // forbidden (실기 10판 B3, 2026-11-13): cells the walk does not go through (the target itself may be one) — the gate's way
        // to the head without coming back through the space the exit is offered for, as the exit's verdict walks (Exit).
        public int StepsBetween(AITravelRules.Cell from, AITravelRules.Cell to, Func<AITravelRules.Cell, bool> forbidden = null)
        {
            int s = Idx(from), t = Idx(to);
            if (s < 0 || t < 0 || _st[s] != 1 || _st[t] != 1) return -1;
            if (s == t) return 0;
            Scratch();
            int stamp = ++_stamp, tail = 0;
            _queue[tail++] = s; _mark[s] = stamp; _dist[s] = 0;
            for (int head = 0; head < tail; head++)
            {
                int i = _queue[head], d = _dist[i], x = i % W, y = i / W;
                for (int k = 0; k < 4; k++)
                {
                    int nb = k == 0 ? (x < W - 1 ? i + 1 : -1) : k == 1 ? (x > 0 ? i - 1 : -1) : k == 2 ? (y < W - 1 ? i + W : -1) : (y > 0 ? i - W : -1);
                    if (nb < 0 || _st[nb] != 1 || _mark[nb] == stamp) continue;
                    if (nb == t) { Work += tail; return d + 1; }
                    if (forbidden != null && forbidden(CellOf(nb))) continue;
                    _mark[nb] = stamp; _dist[nb] = d + 1; _queue[tail++] = nb;
                }
            }
            Work += tail;
            return -1;
        }

        // Ground not reached on foot, by the way with the fewest broken/filled obstacles from At.
        public List<Dig> Digs(Func<AITravelRules.Cell, int> breakHits, int key = 0)
        {
            return DigsCore(c =>
            {
                int h = breakHits == null ? 0 : breakHits(c);
                return h > 0 ? new DigStep(DigStepKind.Wall, h) : h < 0 ? new DigStep(DigStepKind.Root, -h) : default;
            }, null, key, withFill: false);
        }

        // Ground not reached on foot, crossing walls, big roots, and fillable water/pit/lava tiles within DigMaxWalls obstacles.
        public List<Dig> Digs(Func<AITravelRules.Cell, DigStep> stepOf, FillCaps fillCaps, int key = 0)
            => DigsCore(stepOf, fillCaps, key, withFill: true);

        List<Dig> DigsCore(Func<AITravelRules.Cell, DigStep> stepOf, FillCaps fillCaps, int key, bool withFill)
        {
            if (_digs != null && _digsKey == key && _digsWithFill == withFill) return _digs;
            var res = new List<Dig>();
            int S1 = DigMaxSteps + 1, n = W * W;
            Scratch();
            var best = _best; for (int i = 0; i < n; i++) best[i] = int.MaxValue;
            var buckets = new List<int>[(DigMaxWalls + 1) * S1];
            var steps = new Dictionary<int, DigStep>();
            int start = Idx(At);
            best[start] = 0; _prev[start] = -1; _fillPack[start] = 0; (buckets[0] = new List<int>()).Add(start);
            var reached = new List<int>();
            for (int bk = 0; bk < buckets.Length; bk++)
            {
                var b = buckets[bk]; if (b == null) continue;
                int w = bk / S1, s = bk % S1;
                for (int bi = 0; bi < b.Count; bi++)
                {
                    int i = b[bi];
                    if (best[i] != bk) continue;
                    reached.Add(i); Work++;
                    if (s >= DigMaxSteps) continue;
                    int x = i % W, y = i / W;
                    int fpack = _fillPack[i];
                    for (int k = 0; k < 4; k++)
                    {
                        int nb = k == 0 ? (x < W - 1 ? i + 1 : -1) : k == 1 ? (x > 0 ? i - 1 : -1) : k == 2 ? (y < W - 1 ? i + W : -1) : (y > 0 ? i - W : -1);
                        if (nb < 0 || nb == start || _st[nb] < 0) continue;
                        int nw = w, nfpack = fpack;
                        if (_st[nb] == 0)
                        {
                            if (w >= DigMaxWalls) continue;
                            if (!steps.TryGetValue(nb, out var step)) { step = stepOf == null ? default : stepOf(CellOf(nb)); steps[nb] = step; }
                            if (step.Kind == DigStepKind.Blocked) continue;
                            if (step.IsFill)
                            {
                                if (fillCaps == null) continue;
                                if (step.Kind == DigStepKind.FillWater)
                                {
                                    var t = CellOf(nb);
                                    if (!AIFillCross.Fillable(fillCaps, FillKind.Water, t.X, t.Y)) continue;
                                    if (fillCaps.HasBagBoat || fillCaps.RidingBoat || fillCaps.IsSeaWater?.Invoke(t.X, t.Y) == true)
                                    {
                                        int count = 0, parent = i;
                                        while (count < fillCaps.RemainingSeaFillBudget && parent != start && _st[parent] == 0
                                            && steps.TryGetValue(parent, out var prevStep) && prevStep.Kind == DigStepKind.FillWater)
                                        { count++; parent = _prev[parent]; }
                                        if (count >= fillCaps.RemainingSeaFillBudget) continue;
                                    }
                                }
                                int nnw = (fpack & 0xF) + (step.Kind == DigStepKind.FillWater ? 1 : 0);
                                int nnp = ((fpack >> 4) & 0xF) + (step.Kind == DigStepKind.FillPit ? 1 : 0);
                                int nnl = ((fpack >> 8) & 0xF) + (step.Kind == DigStepKind.FillLava ? 1 : 0);
                                if (!AIFillCross.Enough(fillCaps.Items, nnw, nnp, nnl, out _)) continue;
                                nfpack = nnw | (nnp << 4) | (nnl << 8);
                            }
                            nw = w + 1;
                        }
                        int nk = nw * S1 + s + 1;
                        if (nk >= best[nb]) continue;
                        best[nb] = nk; _prev[nb] = i; _fillPack[nb] = nfpack; (buckets[nk] ?? (buckets[nk] = new List<int>())).Add(nb);
                    }
                }
            }
            // the walled-off grounds the search reached: each whole (inside the window), judged once
            int stamp = ++_stamp;
            foreach (int r in reached)
            {
                if (_st[r] != 1 || _walk[r] >= 0 || _mark[r] == stamp) continue;
                int tail = 0, bestAny = int.MaxValue, cellAny = -1; bool edge = false, leads = false;
                _queue[tail++] = r; _mark[r] = stamp;
                for (int head = 0; head < tail; head++)
                {
                    int c = _queue[head], x = c % W, y = c / W;
                    if (x == 0 || y == 0 || x == W - 1 || y == W - 1) edge = true;
                    if (!leads && Frontier(c)) leads = true;
                    if (best[c] < bestAny) { bestAny = best[c]; cellAny = c; }
                    for (int k = 0; k < 4; k++)
                    {
                        int nb = k == 0 ? (x < W - 1 ? c + 1 : -1) : k == 1 ? (x > 0 ? c - 1 : -1) : k == 2 ? (y < W - 1 ? c + W : -1) : (y > 0 ? c - W : -1);
                        if (nb < 0 || _st[nb] != 1 || _walk[nb] >= 0 || _mark[nb] == stamp) continue;
                        _mark[nb] = stamp; _queue[tail++] = nb;
                    }
                }
                Work += tail;
                bool isNew = leads;
                if (!isNew && tail < WayOutCells && !edge) continue;   // a small pocket seen to its end: no way out
                int walls = 0, roots = 0, wf = 0, pf = 0, lf = 0, totalHits = 0;
                for (int c = cellAny; c >= 0 && c != start; c = _prev[c])
                {
                    if (_st[c] != 0 || !steps.TryGetValue(c, out var sc)) continue;
                    switch (sc.Kind)
                    {
                        case DigStepKind.Wall: walls++; totalHits += Math.Max(0, sc.Hits); break;
                        case DigStepKind.Root: roots++; totalHits += Math.Max(0, sc.Hits); break;
                        case DigStepKind.FillWater: wf++; break;
                        case DigStepKind.FillPit: pf++; break;
                        case DigStepKind.FillLava: lf++; break;
                    }
                }
                res.Add(new Dig
                {
                    Target = CellOf(cellAny), Walls = walls, Roots = roots, WaterFills = wf, PitFills = pf, LavaFills = lf,
                    TotalHits = totalHits, Steps = bestAny % S1, Cells = tail, New = isNew, WalkUnsure = !WalkComplete && edge
                });
            }
            int fillObsMask = 0;
            for (int i = 0; i < res.Count; i++)
                if (res[i].TotalFills > 0 && res[i].Obstacles < 31) fillObsMask |= 1 << res[i].Obstacles;
            res.Sort((a, b) =>
            {
                if (a.Obstacles != b.Obstacles) return a.Obstacles.CompareTo(b.Obstacles);
                bool byTime = a.Obstacles < 31 && (fillObsMask & (1 << a.Obstacles)) != 0;
                if (byTime && a.EstimatedSeconds != b.EstimatedSeconds) return a.EstimatedSeconds.CompareTo(b.EstimatedSeconds);
                if (a.Steps != b.Steps) return a.Steps.CompareTo(b.Steps);
                return a.Target.Y != b.Target.Y ? a.Target.Y.CompareTo(b.Target.Y) : a.Target.X.CompareTo(b.Target.X);
            });
            _digs = res; _digsKey = key; _digsWithFill = withFill;
            return res;
        }
    }

    public static Look LookFrom(AITravelRules.Cell at, ObservedGrid grid, int radius = Radius, bool forceNothingNew = false, sbyte[] water = null, bool hasBoat = false)
    {
        int W = radius * 2 + 1;
        var st = new sbyte[W * W];
        grid.Fill(at.X - radius, at.Y - radius, W, st);
        return new Look(at, st, radius, forceNothingNew, water, hasBoat);
    }
    // The same from per-cell answers (tests, small maps): state 1 walkable / 0 blocked / -1 never observed.
    public static Look LookFrom(AITravelRules.Cell at, Func<AITravelRules.Cell, int> state, int radius = Radius, bool forceNothingNew = false)
    {
        int W = radius * 2 + 1, ox = at.X - radius, oy = at.Y - radius;
        var st = new sbyte[W * W];
        for (int iy = 0; iy < W; iy++)
            for (int ix = 0; ix < W; ix++) { int v = state(new AITravelRules.Cell(ox + ix, oy + iy)); st[iy * W + ix] = v > 0 ? (sbyte)1 : v == 0 ? (sbyte)0 : (sbyte)-1; }
        return new Look(at, st, radius, forceNothingNew);
    }

    // ---- which dig choices a build gets
    // Every build of an exploration goal; under any goal while the no-progress watch asks for the way out through walls
    // (AINoProgress.DigOutWanted).
    public static bool DigsOffered(bool exploreGoal, bool wayOutWanted) => exploreGoal || wayOutWanted;
    // At most DigChoices of them, the fewest walls first: new ground; ground seen to its end only as a way out — while
    // there is room when the watch asks for one (wayOut), and when there is no new ground at all, neither on foot
    // (walkNew false) nor behind walls (a closed place inside seen country: the way out is where the view moves on).
    // skip: a choice that is not offered now (the running action, one left out after failures).
    public static List<Dig> Pick(List<Dig> digs, bool wayOut, bool walkNew, Func<Dig, bool> skip = null, (int x, int y)? toward = null, (int x, int y)? from = null)
    {
        var source = digs;
        if (toward.HasValue && digs != null && digs.Count > 1)
        {
            int tx = toward.Value.x, ty = toward.Value.y;
            source = new List<Dig>(digs);
            if (from.HasValue)
            {
                int fx = from.Value.x, fy = from.Value.y;
                source.Sort((a, b) => CompareDigToward(
                    a.Target.X, a.Target.Y, a.EstimatedSeconds, a.Obstacles, a.Steps,
                    b.Target.X, b.Target.Y, b.EstimatedSeconds, b.Obstacles, b.Steps,
                    tx, ty, fx, fy, hasFrom: true));
            }
            else
            {
                source.Sort((a, b) =>
                {
                    long da = (long)(a.Target.X - tx) * (a.Target.X - tx) + (long)(a.Target.Y - ty) * (a.Target.Y - ty);
                    long db = (long)(b.Target.X - tx) * (b.Target.X - tx) + (long)(b.Target.Y - ty) * (b.Target.Y - ty);
                    if (da != db) return da.CompareTo(db);
                    if (a.Obstacles != b.Obstacles) return a.Obstacles.CompareTo(b.Obstacles);
                    if (a.Steps != b.Steps) return a.Steps.CompareTo(b.Steps);
                    return a.Target.Y != b.Target.Y ? a.Target.Y.CompareTo(b.Target.Y) : a.Target.X.CompareTo(b.Target.X);
                });
            }
        }
        var res = new List<Dig>();
        if (source == null) return res;
        if (toward.HasValue && from.HasValue)
        {
            int tx = toward.Value.x, ty = toward.Value.y;
            int fx = from.Value.x, fy = from.Value.y;
            bool allowOut = wayOut || !walkNew;
            foreach (var d in source)
                if (d.New && res.Count < DigChoices && (skip == null || !skip(d)) && !IsOppositeDig(d.Target.X, d.Target.Y, tx, ty, fx, fy))
                    res.Add(d);
            if (allowOut && (wayOut || res.Count == 0))
                foreach (var d in source)
                    if (!d.New && res.Count < DigChoices && (skip == null || !skip(d)) && !IsOppositeDig(d.Target.X, d.Target.Y, tx, ty, fx, fy))
                        res.Add(d);
            foreach (var d in source)
                if (d.New && res.Count < DigChoices && (skip == null || !skip(d)) && IsOppositeDig(d.Target.X, d.Target.Y, tx, ty, fx, fy))
                    res.Add(d);
            if (wayOut || (!walkNew && res.Count == 0))
                foreach (var d in source)
                    if (!d.New && res.Count < DigChoices && (skip == null || !skip(d)) && IsOppositeDig(d.Target.X, d.Target.Y, tx, ty, fx, fy))
                        res.Add(d);
            return res;
        }
        foreach (var d in source) if (d.New && res.Count < DigChoices && (skip == null || !skip(d))) res.Add(d);
        if (wayOut || !walkNew && res.Count == 0) foreach (var d in source) if (!d.New && res.Count < DigChoices && (skip == null || !skip(d))) res.Add(d);
        return res;
    }
    public static string DigKey(Dig d) => $"dig:{d.Target.X},{d.Target.Y}";
    // sim-5 (2026-11-11): with two dig choices the one that breaks the fewest cells says so. -1 with one choice, and
    // when another choice breaks as few (then it would not be a fact).
    public static int FewestIndex(List<Dig> picked)
    {
        if (picked == null || picked.Count < 2) return -1;
        int at = 0, ties = 0;
        for (int i = 1; i < picked.Count; i++) if (picked[i].Obstacles < picked[at].Obstacles) at = i;
        foreach (var d in picked) if (d.Obstacles == picked[at].Obstacles) ties++;
        return ties == 1 ? at : -1;
    }
    public const string FewestFact = " 부술 칸이 가장 적은 길.";
    // 검수 1 고칠 것 1: the dig walk of a map-verdict choice ends only on the ground it was offered for. The dig walk's own
    // "arrived" is 1.2 tiles from the target (AIPlaces.TunnelArrive); a target diagonally across an inner corner is 1.41
    // tiles from the cell the character stands on and nearer than 1.2 when the body leans into the corner — the walk then
    // ended at once with the wall still there. 0.7 (the stand distance) is reached only on the target cell's own ground.
    public const float DigArrive = 0.7f;   // = AIPlaces.StandArrive (core-tests checks it; no reference, so the travel-tests bundle links this file alone)
    // 검수 1 고칠 것 3: a route whose hazard text is not empty (AIWallRisk: an explosive wall on it) is refused by the dig
    // walk of a map-verdict choice; the reason it ends with.
    public static bool RouteRefused(string routeRiskText) => !string.IsNullOrEmpty(routeRiskText);
    public const string ExplosiveStopText = "계획한 길이 폭발성 벽을 지나 시작하지 않음(이 선택지는 폭발성 벽을 지나지 않는 길로 낸 것). 다른 길·다른 행동을 선택.";
    // One dig choice as plain values (the brain copies them into its candidate): the key's cell IS the cell walked to.
    public struct Choice { public string Key, Label; public int X, Y, Mark; public bool Front, Progress, HasFill; public float Arrive, EstSeconds; }
    public static Choice ChoiceOf(Dig d, AITravelRules.Cell at, bool wayOut, bool exploreGoal) => new Choice
    {
        Key = DigKey(d), X = d.Target.X, Y = d.Target.Y, Mark = d.New ? DigNew : DigOut, Front = wayOut, Progress = exploreGoal,
        Arrive = DigArrive, EstSeconds = d.EstimatedSeconds, HasFill = d.TotalFills > 0, Label = DigLabel(d, at)
    };

    // ---- the words (sim-1 V3b)
    public static string ExitText(ExitVerdict v, int gateSteps)
    {
        if (!v.Judged) return "";
        if (v.New) return $"걸어서 갈 수 있는 새 곳 — 안 본 영역까지 경로 {gateSteps + v.Steps}칸.";
        return v.Capped ? $"가 본 곳으로 돌아감 — 이 길로 둘레 {Radius}칸 안에는 걸어서 닿는 새 곳 없음." : "가 본 곳으로 돌아감 — 이 길로 걸어서 닿는 새 곳은 없음.";
    }
    public const string DigHeadNew = "벽을 파서 새 곳으로 나아가기";
    public const string DigHeadOut = "벽을 파서 이곳에서 나가기";
    // 검수 2 고칠 것 1: the way says what it breaks — walls, big roots (AIPathBreak.Label's word), or both. The head of a
    // way through roots only is "막힌 곳을 파서 …" (sim-4, three scenes with the root way first and a wall way second, the
    // root way's share of the answers' weight: "큰 뿌리를 부수고 …" 3-12 %, "큰 뿌리를 파서 …" 2-3 %, "파서 …" 6-10 %,
    // "길을 뚫어 …" 11-22 %, "벽·뿌리를 파서 …" 11-25 %, "막힌 곳을 파서 …" 13-30 %; the wall way 20-44 %).
    public const string RootHeadNew = "막힌 곳을 파서 새 곳으로 나아가기";
    public const string RootHeadOut = "막힌 곳을 파서 이곳에서 나가기";
    public static string Broken(Dig d) => d.Roots == 0 ? $"벽 {d.Walls}칸" : d.Walls == 0 ? $"큰 뿌리 {d.Roots}칸" : $"벽 {d.Walls}칸·큰 뿌리 {d.Roots}칸";
    static string BrokenWord(Dig d) => d.Roots == 0 ? "벽" : d.Walls == 0 ? "큰 뿌리" : "벽·큰 뿌리";
    public static string Bearing(AITravelRules.Cell at, AITravelRules.Cell to) => AIAreaRules.SectorNames[AIAreaRules.SectorOf(at, to)] + "쪽";
    // The dig choice's words.
    // sim-5 (the root way first and a wall way second, 4 scenes x 6 calls each): "… 큰 뿌리 1칸 뒤 …" 19 of 24 answers dug,
    // 8 of them the root way; with the root said as what it takes ("…으로 큰 뿌리 1칸만 베면 닿는, …") and "부술 칸이 가장
    // 적은 길." on the first choice 24 of 24, all the root way. A way through walls (or walls and roots) keeps "… 뒤 …".
    public static string DigText(Dig d, AITravelRules.Cell at, bool fewest = false, int fillBag = 0)
    {
        string unsure = d.WalkUnsure ? $"(걸어서 가는 길은 둘레 {Radius}칸 안에 없음)" : "";
        string ground = d.New ? "안 본 영역으로 이어지는 땅" : "이미 본 땅";
        if (d.TotalFills == 0)
        {
            bool rootsOnly = d.Roots > 0 && d.Walls == 0;
            string way = rootsOnly ? $"{Bearing(at, d.Target)}으로 큰 뿌리 {d.Roots}칸만 베면 닿는, {ground}" : $"{Bearing(at, d.Target)} {Broken(d)} 뒤 {ground}";
            string head = d.New ? (rootsOnly ? RootHeadNew : DigHeadNew) : (rootsOnly ? RootHeadOut : DigHeadOut);
            return $"{head} — {way} ({d.Target.X},{d.Target.Y}), 여기서 {d.Steps}칸.{(fewest ? FewestFact : "")}{(d.New ? "" : " 걸어서는 못 감.")}{unsure}";
        }
        string fillKindObj = AIFillCross.FillKindsWordObj(d.WaterFills > 0, d.PitFills > 0, d.LavaFills > 0);
        string fillWords = AIFillCross.KindsText(d.WaterFills, d.PitFills, d.LavaFills);
        string fillTail = AIFillCross.CrossSentence(d.WaterFills, d.PitFills, d.LavaFills, fillBag);
        string fHead, fWay;
        if (d.Walls == 0 && d.Roots == 0)
        {
            fHead = $"{fillKindObj} 메워 {(d.New ? "새 곳으로 나아가기" : "이곳에서 나가기")}";
            fWay = $"{Bearing(at, d.Target)} {fillWords} 뒤 {ground}";
        }
        else
        {
            fHead = $"{(d.Walls > 0 ? "벽을 파고 " : "막힌 곳을 파고 ")}{fillKindObj} 메워 {(d.New ? "새 곳으로 나아가기" : "이곳에서 나가기")}";
            fWay = $"{Bearing(at, d.Target)} {Broken(d)}·{fillWords} 뒤 {ground}";
        }
        return $"{fHead} — {fWay} ({d.Target.X},{d.Target.Y}), 여기서 {d.Steps}칸.{(fewest ? FewestFact : "")}{(d.New ? "" : " 걸어서는 못 감.")}{unsure}{fillTail}";
    }
    public static string DigLabel(Dig d, AITravelRules.Cell at)
    {
        string ground = d.New ? "안 본 영역으로 이어지는 땅" : "이미 본 땅";
        if (d.TotalFills == 0) return $"{Bearing(at, d.Target)} {BrokenWord(d)} 뒤 {ground}";
        string fw = AIFillCross.FillKindsWord(d.WaterFills > 0, d.PitFills > 0, d.LavaFills > 0);
        string obs = d.Walls == 0 && d.Roots == 0 ? fw : $"{BrokenWord(d)}·{fw}";
        return $"{Bearing(at, d.Target)} {obs} 뒤 {ground}";
    }

    // ---- the order
    // The exits of one space under an exploration goal: those that lead to new ground first (the way in last among
    // them, then the shorter way), then the others in the order they came in (AITravelRules.ExitOrder).
    public static int[] ExitOrder(IList<(bool isNew, int path, bool entrance)> exits)
    {
        var order = new int[exits.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => exits[a].isNew != exits[b].isNew ? exits[b].isNew.CompareTo(exits[a].isNew)
            : !exits[a].isNew ? a.CompareTo(b)
            : exits[a].entrance != exits[b].entrance ? exits[a].entrance.CompareTo(exits[b].entrance)
            : exits[a].path != exits[b].path ? exits[a].path.CompareTo(exits[b].path) : a.CompareTo(b));
        return order;
    }

    public const int ExitNew = 1, ExitKnown = 2;   // exitMark of a walking exit with a verdict (0: not such a choice)
    public const int DigNew = 1, DigOut = 2;       // digMark of a dig choice made here (0: not such a choice)
    // The end of a choice build: walking exits to new ground → dig to new ground → exits back to known ground. The
    // dig choices are put behind the last exit that leads to new ground, or before the first exit when none does; with
    // no exit choice in the list they stay where they are. Order only; nothing is removed. Returns the number of dig choices.
    public static int Arrange<T>(List<T> list, Func<T, int> exitMark, Func<T, int> digMark)
    {
        var digs = list.FindAll(c => digMark(c) != 0);
        if (digs.Count == 0) return 0;
        bool anyNew = list.Exists(c => exitMark(c) == ExitNew);
        if (!list.Exists(c => exitMark(c) != 0)) return digs.Count;
        var ordered = digs.FindAll(c => digMark(c) == DigNew); ordered.AddRange(digs.FindAll(c => digMark(c) != DigNew));   // new ground first, each kind in its order
        digs = ordered;
        list.RemoveAll(c => digMark(c) != 0);
        int at = anyNew ? list.FindLastIndex(c => exitMark(c) == ExitNew) + 1 : list.FindIndex(c => exitMark(c) != 0);
        list.InsertRange(at, digs);
        return digs.Count;
    }
}
