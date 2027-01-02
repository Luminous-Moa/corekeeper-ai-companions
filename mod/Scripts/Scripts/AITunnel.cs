// AITunnel — extracted from the existing implementation; behavior and state ownership are unchanged.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// --------------------------------------------------------------------------------------------- tunnel planning

public class TunnelPlan
{
    public List<int2> path = new List<int2>();          // tiles after the start, ending at the target
    public List<(int2 p, ObjectID obj, int hits)> walls = new List<(int2, ObjectID, int)>();
    // 2026-11-08 (AIPathBreak): route tiles in walls that are a big root (RootSkill) or a natural object (BreakSkill), not a wall
    public Dictionary<int2, (PathBreak kind, Entity e)> breaks = new Dictionary<int2, (PathBreak, Entity)>();
    public int totalHits;
    public int damageFloorTiles;
    public int toolShortSeen;                           // undiggable walls observed by this search
    public bool sharedSearch;                           // diagnostic counts cover the shared search, not a target prefix
    public int toolShortRed;                            // lowest damage reduction among them (the easiest blocking wall; 0 = none)
    public ObjectID toolShortExample = ObjectID.None;
    public int damage, miningEffect;
    public string damageNote = "";
    public bool edgeRoute;      // 검수 E1: no way without mining the base edge (the second pass); the options say so
    public int edgeClosed;      // edge walls closed in the first pass
    public float searchMs;      // the search time (both passes)
    public int passes = 1;      // searches run (1 or 2)
    public bool firstCapped;    // first pass (edge closed) stopped at its search cap
    public bool walkOnly;       // planned over open tiles only (no wall, root or object to break); walls is empty
    public bool noExplosive;    // 폭발 벽 2차 C4 (detonate2-design 3절): planned with explosive walls closed (a way round them)
    // 모드성능 S4 (설계 2-A, AIWindowLeg): the target is outside the decision window (81×81 round the start). path is the exact first
    // leg to the window's edge tile gate; the rest is estimated: estRestTiles, the straight 4-way distance from the gate (B1). Not
    // proof of a way to the target — that is known only by going (사용자 결정 pol.choice-no-cut: a far target stays a choice).
    public bool partial;
    public int2 gate;
    public int estRestTiles;
    public bool legTurned;      // S5: the gate is off the last leg's direction (a better one by more than AIWindowLeg.TurnGain)
    public int legTaboo;        // S5: the window's edge tiles that carried the taboo cost (places this walk backed out of)
    // S4: a target inside the window with no way in it while the search reached the window's edge (a way round outside is not
    // looked at; the reason says so)
    public bool windowCut;
    // farleg (design-3-farleg 4-1, 6-5): the front gate (AIWindowLeg.FrontJob, the (c) rule) computed on the same finished search, beside
    // the old gate; it decides the leg (F1). frontRun: it was computed;
    // front: its gate (Found false: none closer); frontFacts: what stops the known ground on the target's side; frontWords: them said
    // (AIWindowLeg.BlockWords); startH: the start's straight-line distance; planDrift: the leg's largest straight-line distance past
    // the walk's closest (the old gate's leg too). gateScore: the old gate's g + h + taboo.
    public bool frontRun;
    public AIWindowLeg.Gate front;
    public AIWindowLeg.Facts frontFacts;
    public string frontWords = "";
    public string frontWordsShape = "";
    public double startH, planDrift;
    public long gateScore;
    // farleg F1 (사용자 결정 D1~D5): gateFront — the leg's gate is the front gate (else the old edge gate);
    // nearFront — a target inside the window with no way and unseen ground on its side, the leg to the known ground's end (D5);
    // noCloser — a far target with no front gate: the old gate's leg kept as the option's (D3: still a choice, the facts said) and
    // a dig walk stops at once (D2, TunnelSkill.TripLeg); FrontAtEdge — the front gate is on the window's edge (the rest is past the
    // window, not unseen ground)
    public bool gateFront, nearFront, noCloser, FrontAtEdge;
    public bool oldAway;   // 검수 M5: noCloser — the old gate is farther from the target than the start (the leg goes away)
    // crossfill X2 (2026-11-24 물건너기 설계 3-4, B1): the route tiles filled with a block on the way (water, pit, lava; PathBreak.Fill), in
    // route order — apart from walls: walls / totalHits / BlockSummary keep their meaning (what is dug or broken) for every consumer.
    // Empty unless the batch had fill caps. noFill: planned with the fill tiles closed (3-3: the blocks short).
    // fillNote: the blocks-short fact of this plan (3-3, X4; "" none)
    // 검수 S10 (HEAD: 끔 할당 줄임 — 0은 아님: TunnelPlan·PlanJob에 참조 필드 하나씩, 재검수 확인): one shared empty list until the first fill tile (FillNext makes the plan its own) — never added to
    internal static readonly List<(int2 p, FillKind kind)> NoFills = new List<(int2, FillKind)>(0);
    // (검수 S10: the fill fields live in one object made only when a plan has any)
    private sealed class FillExtra { public List<(int2 p, FillKind kind)> fills = NoFills; public bool noFill; public string note = ""; public int bag; }
    private FillExtra _fx;
    private FillExtra Fx => _fx ?? (_fx = new FillExtra());
    public List<(int2 p, FillKind kind)> fills { get => _fx?.fills ?? NoFills; set { if (_fx != null || !ReferenceEquals(value, NoFills)) Fx.fills = value; } }
    public bool noFill { get => _fx != null && _fx.noFill; set { if (value || _fx != null) Fx.noFill = value; } }
    public string fillNote { get => _fx?.note ?? ""; set { if (!string.IsNullOrEmpty(value) || _fx != null) Fx.note = value ?? ""; } }
    public int FillsOf(FillKind k) { int n = 0; foreach (var f in fills) if (f.kind == k) n++; return n; }
    // True when the route requires only walking.
    public List<bool> pathOnBoat;
    public List<int2> shoreMineWalls;
    public bool usesBoat;
    public bool Open => walls.Count == 0 && fills.Count == 0 && !usesBoat;
    // crossfill2 F1 (실기 3 P1:2410→2416): a front gate's leg that ends in a pocket — the known ground stops at shut ground (water not
    // filled, tool-short walls, blocked tiles), no unseen ground and no window edge next to its end (Gate.Open false). Nothing past its end is
    // known to walk
    public bool ShutLeg => partial && gateFront && !front.Open;
    // crossfill2 F1: the walking retreat's open way — the open plan (OpenPlanC), not a pocket's leg unless the home map (the way the retreat
    // walks, RetreatSkill.NextLeg) has my open way to the point (homeReady)
    public static bool WalkOpen(TunnelPlan open, bool homeReady) => open != null && (!open.ShutLeg || homeReady);
    // crossfill2 검수5 I1 (HEAD 결정 2026-11-25): a pocket's leg (ShutLeg) keeps beside it the old edge gate's leg of the same search
    // (PlanJob.FrontDone, built at the job's end with its walls / fills); null: no old edge gate (or not a pocket's leg). shutEdge:
    // this plan is that leg (its front gate, front / frontWords, is the pocket's end; the retreat walks to its gate)
    public TunnelPlan edgeLeg;
    public bool shutEdge;
    // the retreats' leg: a pocket's leg goes back to the old edge leg when that leg mines and breaks nothing (the fill retreat may fill on it),
    // else the pocket's leg as it is
    public TunnelPlan RetreatLeg => ShutLeg && edgeLeg != null && edgeLeg.walls.Count == 0 && edgeLeg.breaks.Count == 0 ? edgeLeg : this;
    // the walking retreat's leg from OpenPlanC's answer (the same rule for the option and RetreatSkill.OldLeg): a pocket's leg → the old edge
    // leg when it walks open; a dig plan's (open, but its old leg mines or fills) → the walk-only plan's (walkOnly: asked only then, null: none —
    // the pocket's leg stays: no open way)
    public static TunnelPlan RetreatWalk(TunnelPlan open, Func<TunnelPlan> walkOnly)
    {
        if (open == null || !open.ShutLeg) return open;
        var e = open.RetreatLeg;
        if (!ReferenceEquals(e, open) && e.Open) return e;
        if (open.walkOnly) return open;
        var w = walkOnly?.Invoke();
        if (w == null) return open;
        var we = w.RetreatLeg;
        return we.Open ? we : w;
    }
    // RetreatSkill.OldLeg: its dig plan asks the walk-only plan too — not open, or an open pocket's leg whose old leg
    // does not walk open
    public static bool RetreatWantsWalk(TunnelPlan dig) => dig != null && (!dig.Open || dig.ShutLeg && !dig.walkOnly && ReferenceEquals(RetreatWalk(dig, null), dig));
    // crossfill2 F2: the retreat that fills (digFillOnly) — the plan fills water / pits, mines no wall and breaks nothing, and is quicker than the
    // walking retreat's open way (null: none, WalkOpen false)
    public static bool FillRetreat(TunnelPlan fill, TunnelPlan open) => fill != null && fill.fills.Count > 0 && fill.walls.Count == 0 && fill.breaks.Count == 0
        && (open == null || fill.EstimatedSeconds < open.EstimatedSeconds);
    // the blocks of a way that is not open, said: BlockCount and the fill tiles ("" none)
    public string BlockCountFill() => BlockCount() + (fills.Count > 0 ? $"·{AIFillCross.Label} {fills.Count}개" : "");
    public string BlockCountFillShape() => BlockCountShape() + (fills.Count > 0 ? $"·{AIFillCross.Label} #개" : "");
    public int fillBag { get => _fx?.bag ?? 0; set { if (value != 0 || _fx != null) Fx.bag = value; } }   // crossfill X4: the bag's fill items when planned
    private World _riskWorld;
    private int _riskWallCount;
    private string _riskText;
    internal void SetRiskText(World server, string text)
    {
        _riskWorld = server; _riskWallCount = walls.Count; _riskText = text;
    }
    // (S4: a first leg counts the estimated rest as walking tiles)
    // crossfill2 X8 (설계 S7): a fill tile takes FillCost walking tiles (1 of them its step, in path.Count already); no fill tile: as before
    public int TotalEst => partial ? path.Count + estRestTiles : path.Count;
    public float ConfirmedSeconds => AIMoveEstimate.Seconds(path.Count + fills.Count * (AIFillCross.FillCost - 1), totalHits);
    public float EstimatedSeconds => AIMoveEstimate.Seconds(path.Count + (partial ? estRestTiles : 0) + fills.Count * (AIFillCross.FillCost - 1), totalHits);
    public string RiskText(World server)
    {
        if (_riskText != null && ReferenceEquals(_riskWorld, server) && _riskWallCount == walls.Count) return _riskText;
        var seen = new HashSet<ObjectID>();
        foreach (var w in walls)
            if (seen.Add(w.obj))
            {
                string risk = AIWallData.RiskText(server, w.obj);
                if (risk != "") return risk;
            }
        return "";
    }
    public string WallSummary()
    {
        var d = new Dictionary<ObjectID, int>();
        foreach (var w in walls) { d.TryGetValue(w.obj, out int c); d[w.obj] = c + 1; }
        var s = new List<string>();
        foreach (var kv in d) s.Add($"{kv.Key} {kv.Value}");
        return s.Count == 0 ? "벽 없음" : string.Join(", ", s);
    }
    // 2026-11-08 검수 작은 것 8: what the route breaks, by kind — "벽 2개(DirtWall 2)·뿌리 1개(BigRoot 1)·물체 1개(Pot 1)"
    // (walls holds the big root tiles and the natural objects too; they are not walls). No ids: BlockCount.
    public string BlockSummary() => Blocks(true);
    public string BlockCount() => Blocks(false);
    private string Blocks(bool ids)
    {
        var groups = new[] { (PathBreak.None, "벽"), (PathBreak.RootTile, "뿌리"), (PathBreak.Object, "물체") };
        var parts = new List<string>();
        foreach (var (kind, word) in groups)
        {
            var d = new Dictionary<ObjectID, int>(); int n = 0;
            foreach (var w in walls)
            {
                var k = breaks.TryGetValue(w.p, out var b) ? b.kind : PathBreak.None;
                if (k != kind) continue;
                n++; d.TryGetValue(w.obj, out int c); d[w.obj] = c + 1;
            }
            if (n == 0) continue;
            var s = new List<string>();
            foreach (var kv in d) s.Add($"{kv.Key} {kv.Value}");
            parts.Add(ids ? $"{word} {n}개({string.Join(", ", s)})" : $"{word} {n}개");
        }
        return parts.Count == 0 ? "벽 0개" : string.Join("·", parts);
    }
    public string BlockCountShape()
    {
        var groups = new[] { (PathBreak.None, "벽"), (PathBreak.RootTile, "뿌리"), (PathBreak.Object, "물체") };
        var parts = new List<string>();
        foreach (var (kind, word) in groups)
        {
            bool any = false;
            foreach (var w in walls)
            {
                var k = breaks.TryGetValue(w.p, out var b) ? b.kind : PathBreak.None;
                if (k == kind) { any = true; break; }
            }
            if (any) parts.Add($"{word} #개");
        }
        return parts.Count == 0 ? "벽 #개" : string.Join("·", parts);
    }
}

public static partial class AITunnel
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    private sealed class State
    {
        public readonly Dictionary<ObjectID, int> ToolBonus = new Dictionary<ObjectID, int>();
        public int LastToolShortRed;
        public AITunnelSearch.PlanBlockKind LastBlockKind;
        public bool LastUnseenBlocked;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Tunnel);
    private static State S => StateOf(AIAgent.Cur);

    // Mining-effect bonus remembered per held object (filled when the AI holds it); used to plan with the best tool
    // in the hotbar even while it is not held.
    public static Dictionary<ObjectID, int> ToolBonus => S.ToolBonus;
    public static int LastToolShortRed { get => S.LastToolShortRed; set => S.LastToolShortRed = value; }   // reduction of the easiest tool-short wall met by the last Plan (0 = none)
    public static AITunnelSearch.PlanBlockKind LastBlockKind { get => S.LastBlockKind; set => S.LastBlockKind = value; }
    public static bool LastUnseenBlocked { get => S.LastUnseenBlocked; set => S.LastUnseenBlocked = value; }

    public static void RecordHeld(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasComponent<EquippedObjectCD>(player)) return;
        var held = em.GetComponentData<EquippedObjectCD>(player).containedObject.objectID;
        AIWallData.EstimateMiningDamage(server, player, out int eff);
        if (held == ObjectID.None) return;
        if (!ToolBonus.TryGetValue(held, out int old) || old != eff)
        {
            ToolBonus[held] = eff;
            AIMemory.MarkDirty();
            AIPlayerSpikeMod.Log($"TUNNEL: mining bonus while holding {held} = {eff}");
        }
    }

    internal static Func<World, ObjectID, int, int?> ExtraDataMiningBonus;

    // Reads game-data MiningIncrease for a mining tool or mining weapon until RecordHeld measures it while held.
    // Delegates to ExtraDataMiningBonus (AIMiningData); false (unknown) when it is not wired.
    public static bool DataMiningBonus(World server, ObjectID id, int variation, out int bonus)
    {
        bonus = 0;
        var extra = ExtraDataMiningBonus;
        if (extra != null)
        {
            int? val = extra(server, id, variation);
            if (val.HasValue && val.Value > 0) { bonus = val.Value; return true; }
        }
        return false;
    }
    // the remembered bonus, else a mining weapon's game-data one (the note says which)
    public static bool KnownBonus(World server, ObjectID id, int variation, out int bonus, out string note)
    {
        note = "";
        if (ToolBonus.TryGetValue(id, out bonus)) { note = $"기억한 캐기 +{bonus}"; return true; }
        if (DataMiningBonus(server, id, variation, out bonus)) { note = $"게임 자료 캐기 +{bonus}(아직 들어 보지 않음)"; return true; }
        return false;
    }
    // Damage the AI will do when MineSkill picks its tool (best pick in the hotbar, else bare hands).
    // wall (가방상자 실기결함 1): false prices a big root — cut with a mining tool, never the beam weapon a wall may use
    public static int PlannedDamage(World server, Entity player, out int eff, out string note, bool wall = true)
        => PlannedDamage(server, player, out eff, out note, out _, wall);

    // tool: the item HandSlot will take, or "맨손" (bare hands, also when that item is broken). Held now: the game's own summed mining
    // damage; carried: base + its game-data bonus (that slot's variation) + the lasting bonus, else base + the effect remembered while
    // it was held (RecordHeld: the lasting bonus is in it); bare hands: base + the lasting bonus.
    public static int PlannedDamage(World server, Entity player, out int eff, out string note, out string tool, bool wall = true)
    {
        AIMemory.Load(); // remembered tool bonuses come with the per-world memory
        int cur = AIWallData.EstimateMiningDamage(server, player, out eff);
        // the tool HandSlot will take (a pick only in the bag is moved into the hotbar when mining starts)
        if (!AIBody.PlannedMiningTool(server, player, wall, out tool, out ObjectID toolId, out int variation, out bool held, out bool broken, out int lasting)) { tool = "맨손"; toolId = ObjectID.None; }
        if (toolId == ObjectID.None || broken)
        {
            note = broken ? $"도구 맨손({toolId} 부서짐)" : $"도구 {tool}";
            if (broken) tool = "맨손";
            eff = lasting;
            return AIHandCapabilities.Gross(AIMiningData.Bare, 0, lasting);
        }
        tool = toolId.ToString();
        note = $"도구 {tool}";
        if (held) return cur;
        if (DataMiningBonus(server, toolId, variation, out int b)) { eff = b; note += $"(게임 자료 캐기 +{b})"; return AIHandCapabilities.Gross(AIMiningData.Bare, b, lasting); }
        if (ToolBonus.TryGetValue(toolId, out int measured)) { eff = measured; note += $"(기억한 캐기 +{measured})"; return AIHandCapabilities.Gross(AIMiningData.Bare, 0, measured); }
        note += "(캐기 보너스 모름, 맨손 기준 추정)";
        eff = lasting;
        return AIHandCapabilities.Gross(AIMiningData.Bare, 0, lasting);
    }

    // 2026-11-08 검수 작은 것 7: the damage BreakSkill breaks a natural object on the route with — the attack weapon it
    // swings (AIBody.WeaponSlotForAttack takes the first working melee weapon), not the pick the walls are priced with
    public static int PlannedBreakDamage(World server, Entity player, int miningDamage, out string note)
    {
        int wd = 0; bool works = false; ObjectID w = ObjectID.None;
        try
        {
            w = AIBody.FindWeapon(server, player, out bool broken);
            works = w != ObjectID.None && !broken && !AIBody.IsBeamWeapon(w) && AIVitals.WeaponData(server, w, out wd, out _);
        }
        catch { works = false; }
        int d = AIPathBreak.ObjectDamage(miningDamage, wd, works);
        // 가방상자 실기결함 1: a beam weapon is not swung at an object (BreakSkill takes the pick; miningDamage is the root / pick damage)
        note = works ? $"물체는 무기 {w}(피해 {wd})" : AIBody.IsBeamWeapon(w) ? $"물체는 광선 무기 {w} 대신 곡괭이 캐기 피해로 추정" : "물체는 쓸 수 있는 무기가 없어 캐기 피해로 추정";
        return d;
    }

    internal class Heap
    {
        private readonly List<(int f, int2 p)> _a = new List<(int, int2)>();
        public int Count => _a.Count;
        public void Push(int f, int2 p)
        {
            _a.Add((f, p));
            int i = _a.Count - 1;
            while (i > 0) { int up = (i - 1) / 2; if (_a[up].f <= _a[i].f) break; (_a[up], _a[i]) = (_a[i], _a[up]); i = up; }
        }
        public (int f, int2 p) Pop()
        {
            var top = _a[0];
            var last = _a[_a.Count - 1];
            _a.RemoveAt(_a.Count - 1);
            if (_a.Count > 0)
            {
                _a[0] = last;
                int i = 0;
                while (true)
                {
                    int l = 2 * i + 1, r = l + 1, m = i;
                    if (l < _a.Count && _a[l].f < _a[m].f) m = l;
                    if (r < _a.Count && _a[r].f < _a[m].f) m = r;
                    if (m == i) break;
                    (_a[m], _a[i]) = (_a[i], _a[m]); i = m;
                }
            }
            return top;
        }
        public void Clear() => _a.Clear();
    }

    public readonly struct FrontierBlockedCounts
    {
        public readonly int Explosive, BaseEdge, Placed, FillLimit, FillShort, RangeCap;
        public FrontierBlockedCounts(int explosive, int baseEdge, int placed, int fillLimit, int fillShort, int rangeCap = 0)
        {
            Explosive = explosive;
            BaseEdge = baseEdge;
            Placed = placed;
            FillLimit = fillLimit;
            FillShort = fillShort;
            RangeCap = rangeCap;
        }
    }

    // Resumable remembered-frontier search over observed tiles, stepped a few hundred tiles per frame on the main thread.
    // Collects direct unobserved-boundary ends (tier 1) and forward outer-wall advance ends (tier 2) with walk-reachability flags.
    public sealed class FrontierJob : IDisposable
    {
        internal struct FrontierNode
        {
            public int Cost;
            public int EvalCost;
            public int2 Parent;
            public short Walls;
            public byte FillW, FillP, FillL;
            public FillKind EvalFillKind;
            public byte Flags;
        }
        private const byte FlagHasEval = 1;
        private const byte FlagEvalBreaks = 2;
        private const byte FlagWalkReach = 4;
        private const byte FlagHasCost = 8;
        private const byte FlagEvalWall = 16;

        internal sealed class FrontierScratch
        {
            internal static readonly string[] DirNames = { "동", "서", "북", "남" };
            internal readonly Dictionary<int2, (int2 t, byte dirIdx, int nov, int cost)> Best = new Dictionary<int2, (int2, byte, int, int)>();
            internal readonly Dictionary<int2, (int2 t, byte dirIdx, int nov, int cost)> DeepBest = new Dictionary<int2, (int2, byte, int, int)>();
            internal readonly Dictionary<int2, FrontierNode> Nodes = new Dictionary<int2, FrontierNode>();
            internal readonly HashSet<int2> ExplosiveBlocked = new HashSet<int2>();
            internal readonly HashSet<int2> EdgeBlocked = new HashSet<int2>();
            internal readonly HashSet<int2> PlacedBlocked = new HashSet<int2>();
            internal readonly HashSet<(int, int)> FillLimitClusters = new HashSet<(int, int)>();
            internal readonly HashSet<(int, int)> FillShortClusters = new HashSet<(int, int)>();
            internal readonly HashSet<(int, int)> RangeCapClusters = new HashSet<(int, int)>();
            internal readonly Heap Heap = new Heap();
            internal readonly Queue<int2> WalkQueue = new Queue<int2>();

            internal const int PoolMax = 4, KeepMaxNodes = 1 << 17;
            static readonly Stack<FrontierScratch> _pool = new Stack<FrontierScratch>();
            internal static int Pooled => _pool.Count;
            internal static long Taken, Reused;

            internal static FrontierScratch Take()
            {
                Taken++;
                if (_pool.Count > 0) { Reused++; return _pool.Pop(); }
                return new FrontierScratch();
            }

            internal static void Give(FrontierScratch s)
            {
                int n = s.Nodes.Count;
                s.Best.Clear();
                s.DeepBest.Clear();
                s.Nodes.Clear();
                s.ExplosiveBlocked.Clear();
                s.EdgeBlocked.Clear();
                s.PlacedBlocked.Clear();
                s.FillLimitClusters.Clear();
                s.FillShortClusters.Clear();
                s.RangeCapClusters.Clear();
                s.Heap.Clear();
                s.WalkQueue.Clear();
                if (n > KeepMaxNodes || _pool.Count >= PoolMax || _pool.Contains(s)) return;
                _pool.Push(s);
            }

            internal static void ClearPool() => _pool.Clear();
        }

        private readonly PlanBatch _batch;
        public readonly int2 Start;
        public readonly int FillSig;
        private readonly int _maxFills;
        private readonly Func<int2, ObjectID, bool> _closeWall;
        private readonly bool _allowEdge;
        private FrontierScratch _scratch;
        private Dictionary<int2, (int2 t, byte dirIdx, int nov, int cost)> _best;
        private Dictionary<int2, (int2 t, byte dirIdx, int nov, int cost)> _deepBest;
        private Dictionary<int2, FrontierNode> _nodes;
        private HashSet<int2> _explosiveBlocked;
        private HashSet<int2> _edgeBlocked;
        private HashSet<int2> _placedBlocked;
        private HashSet<(int, int)> _fillLimitClusters;
        private HashSet<(int, int)> _fillShortClusters;
        private HashSet<(int, int)> _rangeCapClusters;
        private Heap _heap;
        private Queue<int2> _walkQueue;
        private bool _walkDone;
        private bool _walkComplete;
        private int _walkExpanded;
        private bool _disposed;
        private const int WalkReachSafetyCap = 200000;
        private const int DeepForwardRaySteps = 16;
        private const int DeepMaxManhattan = MoveBlindRules.UnlimitedWallsMaxManhattan;
        private const int DeepMaxWalls = 16;
        private const int DeepScanWorkWeight = 16;
        private static readonly int2[] Dirs = { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) };
        public readonly bool UnlimitedWalls;
        public int Expanded;
        public bool Done;
        public bool WalkComplete => _walkComplete;
        public FrontierBlockedCounts Blocked { get; private set; }
        public List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)> Result;
        public readonly System.Diagnostics.Stopwatch Time = new System.Diagnostics.Stopwatch();

        private static (int, int) ClusterKey(int2 t) => (t.x >= 0 ? t.x / 6 : (t.x - 5) / 6, t.y >= 0 ? t.y / 6 : (t.y - 5) / 6);

        public FrontierJob(World server, Entity player, Func<int2, ObjectID, bool> closeWall, bool allowEdge, int maxFills = MoveRunParams.DefaultDigBlindMaxFills, int fillSig = 0, FillCaps existingFillCaps = null, bool unlimitedWalls = false)
        {
            _closeWall = closeWall; _allowEdge = allowEdge;
            _maxFills = Math.Max(0, maxFills);
            FillSig = fillSig;
            UnlimitedWalls = unlimitedWalls;
            _batch = PlanBatch.ForFrontier(server, player, allowEdge, useFillCaps: _maxFills > 0, existingFillCaps: existingFillCaps);
            _scratch = FrontierScratch.Take();
            _best = _scratch.Best;
            _deepBest = _scratch.DeepBest;
            _nodes = _scratch.Nodes;
            _explosiveBlocked = _scratch.ExplosiveBlocked;
            _edgeBlocked = _scratch.EdgeBlocked;
            _placedBlocked = _scratch.PlacedBlocked;
            _fillLimitClusters = _scratch.FillLimitClusters;
            _fillShortClusters = _scratch.FillShortClusters;
            _rangeCapClusters = _scratch.RangeCapClusters;
            _heap = _scratch.Heap;
            _walkQueue = _scratch.WalkQueue;
            Start = _batch.Start;
            _nodes[Start] = new FrontierNode { Cost = 0, Flags = FlagWalkReach | FlagHasCost };
            _walkQueue.Enqueue(Start);
            _heap.Push(0, Start);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _batch.Release();
            var s = _scratch;
            if (s != null)
            {
                _scratch = null;
                _best = null; _deepBest = null; _nodes = null;
                _explosiveBlocked = null; _edgeBlocked = null; _placedBlocked = null;
                _fillLimitClusters = null; _fillShortClusters = null; _rangeCapClusters = null;
                _heap = null; _walkQueue = null;
                FrontierScratch.Give(s);
            }
        }

        private int EvalCost(int2 t, out bool breaks, out bool isWall, out FillKind fillKind)
        {
            if (_nodes.TryGetValue(t, out var node) && (node.Flags & FlagHasEval) != 0)
            {
                breaks = (node.Flags & FlagEvalBreaks) != 0;
                isWall = (node.Flags & FlagEvalWall) != 0;
                fillKind = node.EvalFillKind;
                return node.EvalCost;
            }
            breaks = false;
            isWall = false;
            fillKind = FillKind.None;
            var f = _batch.Fact(t);
            int cost = _batch.CostOf(f, _batch.Damage);
            if (cost < 0)
            {
                if (!f.Walkable && !f.Wall && f.Break == PathBreak.None && f.Fill != FillKind.None
                    && _batch.FillCaps != null
                    && !(_batch.FillCaps.InBase?.Invoke(t.x, t.y) == true)
                    && !(_batch.FillCaps.KindOff?.Invoke(f.Fill) == true)
                    && _batch.FillCaps.Count(f.Fill) <= 0)
                {
                    _fillShortClusters.Add(ClusterKey(t));
                }
                node.EvalCost = -1;
                node.Flags |= FlagHasEval;
                _nodes[t] = node;
                return -1;
            }
            if (f.Wall && f.Explosive)
            {
                _explosiveBlocked.Add(t);
                node.EvalCost = -1;
                node.Flags |= FlagHasEval;
                _nodes[t] = node;
                return -1;
            }
            if (!_allowEdge && ((f.Wall && _batch.OpensEdge(t)) || _batch.IsProtectedRoot(t, f)))
            {
                _edgeBlocked.Add(t);
                node.EvalCost = -1;
                node.Flags |= FlagHasEval;
                _nodes[t] = node;
                return -1;
            }
            if (f.Wall && _closeWall != null && _closeWall(t, f.Object))
            {
                _placedBlocked.Add(t);
                node.EvalCost = -1;
                node.Flags |= FlagHasEval;
                _nodes[t] = node;
                return -1;
            }
            breaks = f.Wall || f.Break != PathBreak.None;
            isWall = f.Wall;
            fillKind = f.Break == PathBreak.Fill ? f.Fill : FillKind.None;
            cost += _batch.AvoidPenalty(t.x, t.y);
            node.EvalCost = cost;
            node.EvalFillKind = fillKind;
            node.Flags |= FlagHasEval;
            if (breaks) node.Flags |= FlagEvalBreaks;
            if (isWall) node.Flags |= FlagEvalWall;
            _nodes[t] = node;
            return cost;
        }

        private bool TryDeepNovelty(int2 c, in FrontierNode cNode, out int rectNov, out bool scanned)
        {
            rectNov = 0;
            scanned = false;
            int walkN = 0;
            int2 walkNb = default;
            foreach (var d in Dirs)
            {
                if ((d.x > 0 && c.x == int.MaxValue) || (d.x < 0 && c.x == int.MinValue) || (d.y > 0 && c.y == int.MaxValue) || (d.y < 0 && c.y == int.MinValue)) continue;
                int2 nb = c + d;
                if (_nodes.TryGetValue(nb, out var nbn) && (nbn.Flags & FlagWalkReach) != 0) { walkN++; walkNb = nb; }
            }
            if (walkN > 1) return false;
            int2 stepDir;
            if (walkN == 1) stepDir = c - walkNb;
            else if (!c.Equals(Start) && (cNode.Flags & FlagHasCost) != 0) stepDir = c - cNode.Parent;
            else return false;
            if (stepDir.x == 0 && stepDir.y == 0) return false;
            // Reject internal partitions or water-backed rays before unseen ground.
            int2 ray = c;
            for (int s = 1; s <= DeepForwardRaySteps; s++)
            {
                if ((stepDir.x > 0 && ray.x == int.MaxValue) || (stepDir.x < 0 && ray.x == int.MinValue) ||
                    (stepDir.y > 0 && ray.y == int.MaxValue) || (stepDir.y < 0 && ray.y == int.MinValue)) break;
                ray += stepDir;
                if (!AITravel.Known(ray)) break;
                if ((_nodes.TryGetValue(ray, out var rn) && (rn.Flags & FlagWalkReach) != 0)
                    || (s == 1 && AITravel.MapState(ray) == AITravel.MapWalk)) return false;
                if (EvalCost(ray, out _, out _, out FillKind rayFill) < 0 || rayFill != FillKind.None) return false;
            }
            scanned = true;
            rectNov = AITravel.DeepForwardNovelty(c, stepDir);
            return rectNov > 0;
        }

        // Expands up to n more tiles (stopping once maxMs elapsed in this call when maxMs > 0); true when finished.
        public bool Step(int n, double maxMs = 0)
        {
            if (Done || _disposed) return true;
            long stepT0 = maxMs > 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            long maxTicks = maxMs > 0 ? Math.Max(1L, (long)(maxMs * System.Diagnostics.Stopwatch.Frequency / 1000.0)) : 0;
            Time.Start();
            try
            {
                _batch.BeginReadStep();
                int work = 0;
                while (!_walkDone && work < n)
                {
                    if (work > 0 && maxTicks > 0 && System.Diagnostics.Stopwatch.GetTimestamp() - stepT0 >= maxTicks) break;
                    if (_walkQueue.Count == 0) { _walkDone = true; _walkComplete = true; break; }
                    if (_walkExpanded >= WalkReachSafetyCap) { _walkDone = true; _walkComplete = false; break; }
                    var c = _walkQueue.Dequeue();
                    _walkExpanded++;
                    work++;
                    foreach (var d in Dirs)
                    {
                        if ((d.x > 0 && c.x == int.MaxValue) || (d.x < 0 && c.x == int.MinValue) || (d.y > 0 && c.y == int.MaxValue) || (d.y < 0 && c.y == int.MinValue)) continue;
                        int2 nb = c + d;
                        if (!MoveBlindRules.FrontierInRange(Start.x, Start.y, nb.x, nb.y)) continue;
                        if (_nodes.TryGetValue(nb, out var nbn) && (nbn.Flags & FlagWalkReach) != 0) continue;
                        int k = EvalCost(nb, out bool breaks, out _, out _);
                        if (k < 0 || breaks) continue;
                        nbn = _nodes[nb];
                        nbn.Flags |= FlagWalkReach;
                        _nodes[nb] = nbn;
                        _walkQueue.Enqueue(nb);
                    }
                }
                int pops = 0;
                while (_walkDone && _heap.Count > 0 && work < n)
                {
                    if ((work > 0 || (pops & 63) == 63) && maxTicks > 0 && System.Diagnostics.Stopwatch.GetTimestamp() - stepT0 >= maxTicks) break;
                    var (f, c) = _heap.Pop();
                    if (!_nodes.TryGetValue(c, out var cNode) || (cNode.Flags & FlagHasCost) == 0 || f > cNode.Cost) { pops++; continue; }
                    Expanded++;
                    work++;
                    int2 v = c - Start;
                    byte dirIdx = math.abs(v.x) >= math.abs(v.y) ? (v.x > 0 ? (byte)0 : (byte)1) : (v.y > 0 ? (byte)2 : (byte)3);
                    if (!_best.ContainsKey(c) && cNode.EvalFillKind == FillKind.None)
                    {
                        int directNov = AITravel.ConnectedUnknown(c);
                        if (directNov > 0) _best[c] = (c, dirIdx, directNov, f);
                        else if (_walkComplete && (cNode.Flags & FlagWalkReach) == 0
                            && (UnlimitedWalls || cNode.Walls <= DeepMaxWalls)
                            && (Math.Abs((long)c.x - Start.x) + Math.Abs((long)c.y - Start.y)) <= DeepMaxManhattan
                            && !_deepBest.ContainsKey(c))
                        {
                            if (TryDeepNovelty(c, in cNode, out int rectNov, out bool scanned))
                                _deepBest[c] = (c, dirIdx, rectNov, f);
                            if (scanned) work += DeepScanWorkWeight;
                        }
                    }
                    short curWalls = cNode.Walls;
                    foreach (var d in Dirs)
                    {
                        if ((d.x > 0 && c.x == int.MaxValue) || (d.x < 0 && c.x == int.MinValue) || (d.y > 0 && c.y == int.MaxValue) || (d.y < 0 && c.y == int.MinValue)) continue;
                        int2 nb = c + d;
                        if (!MoveBlindRules.FrontierInRange(Start.x, Start.y, nb.x, nb.y))
                        {
                            if (AITravel.Known(nb)) _rangeCapClusters.Add(ClusterKey(nb));
                            continue;
                        }
                        int k = EvalCost(nb, out _, out bool isWall, out FillKind fillKind);
                        if (k < 0) continue;
                        int ng = f + k;
                        var nbn = _nodes[nb];
                        if ((nbn.Flags & FlagHasCost) != 0 && nbn.Cost <= ng) continue;
                        byte nw = cNode.FillW, np = cNode.FillP, nl = cNode.FillL;
                        if (fillKind != FillKind.None)
                        {
                            int inw = nw + (fillKind == FillKind.Water ? 1 : 0);
                            int inp = np + (fillKind == FillKind.Pit ? 1 : 0);
                            int inl = nl + (fillKind == FillKind.Lava ? 1 : 0);
                            int nf = inw + inp + inl;
                            if (nf > _maxFills) { _fillLimitClusters.Add(ClusterKey(nb)); continue; }
                            if (_batch.FillCaps == null || !AIFillCross.Enough(_batch.FillCaps.Items, inw, inp, inl, out _)) { _fillShortClusters.Add(ClusterKey(nb)); continue; }
                            nw = (byte)Math.Min(255, inw); np = (byte)Math.Min(255, inp); nl = (byte)Math.Min(255, inl);
                        }
                        nbn.Cost = ng;
                        nbn.Parent = c;
                        nbn.Walls = isWall && curWalls < short.MaxValue ? (short)(curWalls + 1) : curWalls;
                        nbn.FillW = nw; nbn.FillP = np; nbn.FillL = nl;
                        nbn.Flags |= FlagHasCost;
                        _nodes[nb] = nbn;
                        _heap.Push(ng, nb);
                    }
                }
            }
            finally { Time.Stop(); }
            if (!_walkDone || _heap.Count > 0) return false;
            Done = true;
            Blocked = new FrontierBlockedCounts(_explosiveBlocked.Count, _edgeBlocked.Count, _placedBlocked.Count, _fillLimitClusters.Count, _fillShortClusters.Count, _rangeCapClusters.Count);
            var direct = new List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)>(_best.Count);
            foreach (var kv in _best)
            {
                bool walkReachable = _nodes.TryGetValue(kv.Key, out var rn) && (rn.Flags & FlagWalkReach) != 0;
                direct.Add((kv.Value.t, FrontierScratch.DirNames[kv.Value.dirIdx], kv.Value.nov, kv.Value.cost, false, walkReachable));
            }
            direct.Sort((a, b) => a.cost.CompareTo(b.cost));
            var deep = new List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)>(_deepBest.Count);
            foreach (var kv in _deepBest) if (!_best.ContainsKey(kv.Key)) deep.Add((kv.Value.t, FrontierScratch.DirNames[kv.Value.dirIdx], kv.Value.nov, kv.Value.cost, true, false));
            deep.Sort((a, b) => a.cost.CompareTo(b.cost));
            Result = new List<(int2 t, string dir, int novelty, int cost, bool deep, bool walkReachable)>(direct.Count + deep.Count);
            Result.AddRange(direct);
            Result.AddRange(deep);
            Dispose();
            return true;
        }
    }

    // Cheapest route from the AI's tile to `target` through known tiles (seen now or before). A walkable tile costs 1,
    // a diggable wall 1 + 2*hits. Returns null with `reason` when there is none.
    // damageOverride > 0: TEST ONLY (/ai plan x z N) — plan as if the next hit did N damage, to see tool-short avoidance.
    public const int DoorStepCost = AITunnelSearch.DoorStepCost;   // 실게임 D1: an own / my door tile on a dig route
    // allowEdge (우회 사실): plan with the edge walls open (one pass, the old search) — the "mine the edge" option's walk
    public static int Calls, TwoPass;   // Plan calls and two-pass searches since the last reset (AIBrain counts them per build)
    // walkOnly: an open known route only — no wall to mine and no root / object to break. For the
    // consumers that only walk (the retreat) or that ask "is there an open way" (the dig options): the dig plan may
    // prefer breaking a jar to a longer open detour, and its walls count is then no answer to "is there an open way".
    // One local search (never the shared trees); the edge policy does not apply (no wall is opened).
    // 3-지연.md: timed for the frame profiler (AIFrameProf); a whole route search in one call
    // noExplosive (폭발 벽 2차 C4): an explosive wall is no way (cost -1): the way round them, or none. One local search.
    // closeWall (이동탐험 커밋 5 재검수 K3): a wall it returns true for is no way (cost -1), like noExplosive; null: none (as before)
    // 모드성능 S0 (PLAN-SYNC): each call is counted by its call site (the caller's file and line, or the site a wrapper passes on)
    // 모드성능 S4: in the decision window round the body's tile (PlanBatch.WindowRadius); a far target gets its first leg (partial)
    public static string LastReasonShape = "";
    public static TunnelPlan Plan(World server, Entity player, int2 target, out string reason, int damageOverride = -1, bool allowEdge = false, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null,
        AILegHint legHint = null, Func<int2, FillKind, bool> banFill = null, bool strictEdge = false, int maxFills = -1, (int x, int y, int r)[] extraAvoidZones = null,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "", [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
        => PlanImpl(server, player, target, out reason, callerFile, callerLine, null, damageOverride, allowEdge, walkOnly, noExplosive, closeWall, legHint, banFill, strictEdge, maxFills, extraAvoidZones);

    internal static TunnelPlan PlanMaterial(World server, Entity player, int2 target, out string reason, MaterialPlans materialPlans, string callerFile, int callerLine)
        => PlanImpl(server, player, target, out reason, callerFile, callerLine, materialPlans);

    private static TunnelPlan PlanImpl(World server, Entity player, int2 target, out string reason, string callerFile, int callerLine, MaterialPlans materialPlans,
        int damageOverride = -1, bool allowEdge = false, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null,
        AILegHint legHint = null, Func<int2, FillKind, bool> banFill = null, bool strictEdge = false, int maxFills = -1, (int x, int y, int r)[] extraAvoidZones = null)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using (AIFrameProf.S("tunnel.plan"))
            {
                PlanJob job;
                if (materialPlans != null) job = materialPlans.Run(server, player, target);
                else
                {
                    job = new PlanJob(new PlanBatch(server, player, null, true, pooled: true), target, damageOverride, allowEdge, true, false, walkOnly, noExplosive, closeWall, legHint, false, banFill, strictEdge, maxFills, ownsBatch: true, extraAvoidZones: extraAvoidZones);
                    try { job.RunUntilDone(); }
                    finally { job.Abandon(); }
                }
                reason = job.Reason;
                LastReasonShape = job.ReasonShape;
                LastBlockKind = job.BlockKind;
                LastUnseenBlocked = job.Result == null && job.UnseenBlocked;
                return job.Result;
            }
        }
        finally { AIFrameProf.PlanSyncAdd(callerFile, callerLine, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency); }
    }

    public static PlanJob BeginPlan(World server, Entity player, int2 target, int damageOverride = -1, bool allowEdge = false, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null, AILegHint legHint = null, Func<int2, FillKind, bool> banFill = null, bool strictEdge = false, int maxFills = -1) =>
        new PlanJob(server, player, target, damageOverride, allowEdge, walkOnly, noExplosive, closeWall, legHint, banFill, strictEdge, maxFills);

    public static PlanJob BeginBodyPlan(World server, Entity player, float3 at, int2 target, int damageOverride = -1, bool allowEdge = false, bool walkOnly = false, bool noExplosive = false, Func<int2, ObjectID, bool> closeWall = null, AILegHint legHint = null, Func<int2, FillKind, bool> banFill = null, int maxFills = -1, (int x, int y, int r)[] extraAvoidZones = null) =>
        new PlanJob(new PlanBatch(server, player, at, false, pooled: true), target, damageOverride, allowEdge, true, false, walkOnly, noExplosive, closeWall, legHint, false, banFill, false, maxFills, ownsBatch: true, extraAvoidZones: extraAvoidZones);

    // Pooled batch for synchronous multi-stand callers sharing one capture and continued merge expansion within a frame.
    internal static PlanBatch BeginSyncBatch(World server, Entity player) =>
        new PlanBatch(server, player, null, true, pooled: true);

    internal static TunnelPlan PlanInBatch(ref PlanBatch batch, World server, Entity player, int2 target, out string reason, bool walkOnly = false,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "", [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
    {
        if (batch == null || batch.Changed || batch.Released)
        {
            batch?.Release();
            batch = null;
            return Plan(server, player, target, out reason, walkOnly: walkOnly, callerFile: callerFile, callerLine: callerLine);
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool changed;
        TunnelPlan res;
        try
        {
            using (AIFrameProf.S("tunnel.plan"))
            {
                var job = batch.BeginValidatedSyncPlan(target, walkOnly);
                try { job.RunUntilDone(); }
                finally { job.Abandon(); }
                changed = job.Changed || batch.Changed;
                reason = job.Reason;
                LastReasonShape = job.ReasonShape;
                LastBlockKind = job.BlockKind;
                LastUnseenBlocked = job.Result == null && job.UnseenBlocked;
                res = job.Result;
            }
        }
        finally { AIFrameProf.PlanSyncAdd(callerFile, callerLine, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency); }
        if (changed)
        {
            batch.Release();
            batch = null;
            return Plan(server, player, target, out reason, walkOnly: walkOnly, callerFile: callerFile, callerLine: callerLine);
        }
        return res;
    }

    // Verifies whether every tried stand of a target (up to 3) is blocked specifically by confirmed target-side tool-short walls.
    internal static ToolShortSealInfo CheckToolShortSeal(World server, Entity player, IList<int2> stands)
    {
        if (server == null || stands == null || stands.Count == 0) return default;
        int prevRed = LastToolShortRed;
        var prevBlock = LastBlockKind;
        bool prevUnseen = LastUnseenBlocked;
        string prevShape = LastReasonShape;
        try
        {
            int tries = math.min(3, stands.Count);
            int minRed = 0;
            int testedDamage = -1;
            var tileSet = new HashSet<(int x, int y)>();
            var tiles = new List<(int x, int y)>(16);
            for (int i = 0; i < tries; i++)
            {
                var job = new PlanJob(new PlanBatch(server, player, null, true, pooled: true), stands[i], -1, false, true, false, false, false, null, null, false, null, false, -1, ownsBatch: true);
                try
                {
                    job.RunUntilDone();
                    if (job.Changed || job.Result != null || !job.ConfirmedToolShort || job.ConfirmedToolShortRed <= 0)
                        return default;
                    minRed = minRed == 0 ? job.ConfirmedToolShortRed : math.min(minRed, job.ConfirmedToolShortRed);
                    testedDamage = job.PlannedDamageUsed;
                    if (job.ConfirmedToolShortTiles != null)
                    {
                        for (int k = 0; k < job.ConfirmedToolShortTiles.Length && tiles.Count < 16; k++)
                            if (tileSet.Add(job.ConfirmedToolShortTiles[k])) tiles.Add(job.ConfirmedToolShortTiles[k]);
                    }
                }
                finally { job.Abandon(); }
            }
            if (minRed <= 0) return default;
            return new ToolShortSealInfo(true, minRed, testedDamage, tiles.Count > 0 ? tiles.ToArray() : null);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("tunnel: tool-short seal check failed", e); return default; }
        finally
        {
            LastToolShortRed = prevRed;
            LastBlockKind = prevBlock;
            LastUnseenBlocked = prevUnseen;
            LastReasonShape = prevShape;
        }
    }

    // Pooled batch for decision preparations; the caller releases its tile tables and expansions when done.
    public static PlanBatch BeginBatch(World server, Entity player, float3? capturedPos = null) =>
        new PlanBatch(server, player, capturedPos, false, pooled: true);

    internal static void ClearPools()
    {
        PlanBatch.TileScratch.ClearPool();
        FrontierJob.FrontierScratch.ClearPool();
        PlanJob.JobScratch.ClearPool();
        AITunnelSearch.FindJob.Scratch.ClearPool();
    }

}
