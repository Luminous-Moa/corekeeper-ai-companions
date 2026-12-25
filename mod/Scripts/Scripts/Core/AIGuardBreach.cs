// Pure Unity-free planner and rules for mate-guard breach approaches (doors, natural walls, verified no-detour base walls).
using System;
using System.Collections.Generic;

public enum GuardWayKind : byte
{
    None = 0,
    Open = 1,
    Door = 2,
    DigNatural = 3,
    DigBase = 4,
}

public enum GuardBreachCellKind : byte
{
    Blocked = 0,
    Unknown = 1,
    CooldownDoor = 2,
    ShutOtherDoor = 3,
    Open = 4,
    PassDoor = 5,
    NaturalWall = 6,
    BaseWall = 7,
}

public struct GuardBreachCell
{
    public GuardBreachCellKind Kind;
    public int Hits;
    public int WallObjId;
    public int Tileset;
    public bool IsBaseDoor;
}

public struct BreachCellInput
{
    public bool Observed;
    public bool HasDoor;
    public bool DoorOpen;
    public bool DoorOnCooldown;
    public bool CanPassDoor;
    public bool IsBaseDoor;
    public bool HasWall;
    public bool IsDoorSide;
    public bool CanDig;
    public bool WallOnCooldown;
    public bool HasImmune;
    public bool WallDataOk;
    public int EstMiningDamage;
    public int WallReduction;
    public int CurrentTileHp;
    public int PrefabMaxHp;
    public bool IsExplosive;
    public bool IsProtectedBoundary;
    public bool IsPlacedWall;
    public int WallObjId;
    public int Tileset;
    public bool Walkable;
    public bool BlockedByObject;
}

public struct GuardReach49Hint
{
    public ReachKind Kind;
    public int Steps;
    public (int x, int y) Door;
    public bool HasDoorAlt;
    public int DoorAltSteps;
    public (int x, int y) DoorAltTile;
}

public sealed class GuardBreachWall
{
    public int X, Y, WallObjId, Tileset, StandX, StandY;
    public bool IsBaseWall;
    // First closed door encountered strictly before this wall segment (null if none).
    public (int x, int y)? DoorBefore;
}

public sealed class GuardBreachPlan
{
    public GuardWayKind Kind;
    public CombatEntityKey Foe = CombatEntityKey.Null;   // the enemy this plan goes to, written when the plan is taken up
    public float EstimatedSeconds;
    public (int x, int y)? FirstDoor;
    // First closed door encountered after the last wall segment (or overall when Walls is empty).
    public (int x, int y)? DoorAfterLastWall;
    public (int x, int y) GoalStand;
    public readonly List<GuardBreachWall> Walls = new List<GuardBreachWall>();
}

public sealed class GuardBreachParams
{
    public static readonly GuardBreachParams Default = new GuardBreachParams();
    public int Radius = 12;
    public float WalkSpeed = AIMoveEstimate.WalkSpeed;
    public float SecondsPerHit = AIMoveEstimate.SecondsPerHit;
    public float BaseDoorExtraSeconds = 1.8f;
    public float OutDoorExtraSeconds = 1.0f;
    public float SwapOverheadSeconds = 0.7f;
    public float NaturalDigMarginSeconds = 0.5f;
    public int FastPathOpenSlack = 6;
    public int MaxBaseWallsPerFight = 2;
    public float MaxApproachSeconds = 10.0f;
    public float DigNoProgressSeconds = 2.5f;
    public float MaxSingleWallSwingSeconds = 6.0f;
    public float TileCooldownSeconds = 15.0f;
    public int MaxFoeAttempts = 2;
    public float FoeCooldownSeconds = 30.0f;
}

public sealed class GuardBreachGrid
{
    public readonly int Cx, Cy, Radius, Size;
    public readonly GuardBreachCell[] Cells;

    public GuardBreachGrid(int cx, int cy, int radius = 12)
    {
        Cx = cx; Cy = cy; Radius = radius; Size = radius * 2 + 1;
        Cells = new GuardBreachCell[Size * Size];
    }

    public bool In(int x, int y) => x >= Cx - Radius && x <= Cx + Radius && y >= Cy - Radius && y <= Cy + Radius;
    public bool OnBorder(int x, int y) => x == Cx - Radius || x == Cx + Radius || y == Cy - Radius || y == Cy + Radius;
    public int Idx(int x, int y) => (x - (Cx - Radius)) * Size + (y - (Cy - Radius));
    public ref GuardBreachCell AtRef(int x, int y) => ref Cells[Idx(x, y)];
    public GuardBreachCell At(int x, int y) => In(x, y) ? Cells[Idx(x, y)] : new GuardBreachCell { Kind = GuardBreachCellKind.Unknown };
}

public sealed class GuardBreachCooldowns
{
    public sealed class FoeAttempt
    {
        public int Fails;
        public float CooldownUntil;
        public bool Reported;
    }

    const int MaxTileEntries = 64;
    public readonly Dictionary<(int x, int y), float> DoorsUntil = new Dictionary<(int x, int y), float>();
    public readonly Dictionary<(int x, int y), float> WallsUntil = new Dictionary<(int x, int y), float>();
    public readonly Dictionary<CombatEntityKey, FoeAttempt> Foes = new Dictionary<CombatEntityKey, FoeAttempt>();
    public readonly Dictionary<CombatEntityKey, float> ApproachHoldsUntil = new Dictionary<CombatEntityKey, float>();

    public void Clear()
    {
        DoorsUntil.Clear();
        WallsUntil.Clear();
        Foes.Clear();
        ApproachHoldsUntil.Clear();
    }

    // Registers a temporary hold for voluntary mate-guard against a foe whose detour alternatives were exhausted.
    public void NoteApproachHold(CombatEntityKey foe, float now, float seconds)
    {
        if (foe.IsNull || seconds <= 0f) return;
        PruneExpiredHolds(now);
        ApproachHoldsUntil[foe] = now + seconds;
    }

    // Returns true while voluntary mate-guard against this foe is held without extending expiry.
    public bool IsApproachHeld(CombatEntityKey foe, float now)
        => !foe.IsNull && ApproachHoldsUntil.TryGetValue(foe, out float until) && now < until;

    void PruneExpiredHolds(float now)
    {
        if (ApproachHoldsUntil.Count == 0) return;
        List<CombatEntityKey> drop = null;
        foreach (var kv in ApproachHoldsUntil)
        {
            if (now >= kv.Value)
            {
                if (drop == null) drop = new List<CombatEntityKey>();
                drop.Add(kv.Key);
            }
        }
        if (drop != null) foreach (var k in drop) ApproachHoldsUntil.Remove(k);
    }

    public void MarkDoor((int x, int y) tile, float now, GuardBreachParams P = null)
    {
        P = P ?? GuardBreachParams.Default;
        PruneExpiredTiles(DoorsUntil, now);
        EvictOldestIfFull(DoorsUntil, tile);
        DoorsUntil[tile] = now + P.TileCooldownSeconds;
    }

    public bool IsDoorBlocked((int x, int y) tile, float now)
        => DoorsUntil.TryGetValue(tile, out float until) && now < until;

    public List<(int x, int y)> ActiveDoors(float now)
    {
        PruneExpiredTiles(DoorsUntil, now);
        var list = new List<(int x, int y)>(DoorsUntil.Count);
        foreach (var kv in DoorsUntil) if (now < kv.Value) list.Add(kv.Key);
        return list;
    }

    public void MarkWall((int x, int y) tile, float now, GuardBreachParams P = null)
    {
        P = P ?? GuardBreachParams.Default;
        PruneExpiredTiles(WallsUntil, now);
        EvictOldestIfFull(WallsUntil, tile);
        WallsUntil[tile] = now + P.TileCooldownSeconds;
    }

    public bool IsWallBlocked((int x, int y) tile, float now)
        => WallsUntil.TryGetValue(tile, out float until) && now < until;

    public bool IsFoeBlocked(CombatEntityKey foe, float now)
        => Foes.TryGetValue(foe, out var a) && now < a.CooldownUntil;

    public bool IsFoeBlocked(int foeId, float now)
        => IsFoeBlocked(new CombatEntityKey(foeId, 0), now);

    public void RecordFoeFailure(CombatEntityKey foe, float now, GuardBreachParams P, out bool shouldReport)
    {
        P = P ?? GuardBreachParams.Default;
        shouldReport = false;
        if (!Foes.TryGetValue(foe, out var a)) Foes[foe] = a = new FoeAttempt();
        if (a.CooldownUntil > 0f && now >= a.CooldownUntil)
        {
            a.Fails = 0;
            a.CooldownUntil = 0f;
            a.Reported = false;
        }
        a.Fails++;
        if (a.Fails >= P.MaxFoeAttempts)
        {
            a.CooldownUntil = now + P.FoeCooldownSeconds;
            if (!a.Reported)
            {
                a.Reported = true;
                shouldReport = true;
            }
        }
    }

    public void RecordFoeFailure(int foeId, float now, GuardBreachParams P, out bool shouldReport)
        => RecordFoeFailure(new CombatEntityKey(foeId, 0), now, P, out shouldReport);

    public void ClearFoe(CombatEntityKey foe) { Foes.Remove(foe); ApproachHoldsUntil.Remove(foe); }
    public void ClearFoe(int foeId) { var k = new CombatEntityKey(foeId, 0); Foes.Remove(k); ApproachHoldsUntil.Remove(k); }

    static void PruneExpiredTiles(Dictionary<(int x, int y), float> map, float now)
    {
        if (map.Count == 0) return;
        List<(int x, int y)> drop = null;
        foreach (var kv in map)
        {
            if (now >= kv.Value)
            {
                if (drop == null) drop = new List<(int x, int y)>();
                drop.Add(kv.Key);
            }
        }
        if (drop != null) foreach (var k in drop) map.Remove(k);
    }

    static void EvictOldestIfFull(Dictionary<(int x, int y), float> map, (int x, int y) incoming)
    {
        if (map.Count < MaxTileEntries || map.ContainsKey(incoming)) return;
        bool hasOldest = false;
        (int x, int y) oldestKey = default;
        float oldestUntil = float.PositiveInfinity;
        foreach (var kv in map)
        {
            if (kv.Value < oldestUntil)
            {
                oldestUntil = kv.Value;
                oldestKey = kv.Key;
                hasOldest = true;
            }
        }
        if (hasOldest) map.Remove(oldestKey);
    }
}

public static class AIGuardBreach
{
    static readonly (int dx, int dy)[] Dir4 = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    // Single-tile mining tools only (Sledge has SwingSpread 2 and is excluded).
    public static bool CanUseToolForBreach(string objectType, string objectId)
        => AIHandCapabilities.MinesTarget(objectType, objectId, wall: true) && AIRail.SwingSpread(objectType) == 0;

    public static GuardBreachCell ClassifyBreachCell(in BreachCellInput c)
    {
        if (!c.Observed) return new GuardBreachCell { Kind = GuardBreachCellKind.Unknown };
        if (c.HasDoor)
        {
            if (c.DoorOpen) return new GuardBreachCell { Kind = GuardBreachCellKind.Open };
            if (c.DoorOnCooldown) return new GuardBreachCell { Kind = GuardBreachCellKind.CooldownDoor };
            if (c.CanPassDoor) return new GuardBreachCell { Kind = GuardBreachCellKind.PassDoor, IsBaseDoor = c.IsBaseDoor };
            return new GuardBreachCell { Kind = GuardBreachCellKind.ShutOtherDoor };
        }
        if (c.HasWall)
        {
            if (c.IsDoorSide) return new GuardBreachCell { Kind = GuardBreachCellKind.Blocked };
            if (!c.CanDig || c.WallOnCooldown || c.HasImmune || !c.WallDataOk || c.EstMiningDamage <= c.WallReduction || c.IsExplosive)
                return new GuardBreachCell { Kind = GuardBreachCellKind.Blocked };
            int remHp = c.CurrentTileHp > 0 ? c.CurrentTileHp : c.PrefabMaxHp;
            int hits = Math.Max(1, AIPathBreak.Hits(true, remHp, c.WallReduction, c.EstMiningDamage));
            bool isBase = c.IsProtectedBoundary || c.IsPlacedWall;
            return new GuardBreachCell
            {
                Kind = isBase ? GuardBreachCellKind.BaseWall : GuardBreachCellKind.NaturalWall,
                Hits = hits,
                WallObjId = c.WallObjId,
                Tileset = c.Tileset,
            };
        }
        if (c.Walkable && !c.BlockedByObject) return new GuardBreachCell { Kind = GuardBreachCellKind.Open };
        return new GuardBreachCell { Kind = GuardBreachCellKind.Blocked };
    }

    public static bool CanAllowBaseDig(
        ReachKind reach49Kind,
        bool openDoorFound,
        bool natFound,
        bool openOrNatTouchedBorder,
        bool openOrNatSawUnverified,
        int baseWallsUsedOrReserved,
        bool debtBookWritable,
        GuardBreachParams P = null)
    {
        P = P ?? GuardBreachParams.Default;
        return reach49Kind == ReachKind.None
            && !openDoorFound
            && !natFound
            && !openOrNatTouchedBorder
            && !openOrNatSawUnverified
            && baseWallsUsedOrReserved < P.MaxBaseWallsPerFight
            && debtBookWritable;
    }

    public static bool ShouldSkipDoorClose(bool isBaseDoor) => !isBaseDoor;

    // Verifies that an aimed axis swing from (px, py) along (faceX, faceY) with server orientation (serverFaceX, serverFaceY) lands strictly on (wallX, wallY).
    public static bool SwingHitsTargetTile(float px, float py, float faceX, float faceY, float serverFaceX, float serverFaceY, int wallX, int wallY)
    {
        var cells = AIRail.SwingCells(px, py, faceX, faceY, aim: true, faceX, faceY, serverFaceX, serverFaceY);
        if (cells.Count == 0) return false;
        for (int i = 0; i < cells.Count; i++)
            if (cells[i].x != wallX || cells[i].y != wallY) return false;
        return true;
    }

    public static bool SwingHitsTargetTile(float px, float py, float faceX, float faceY, int wallX, int wallY)
        => SwingHitsTargetTile(px, py, faceX, faceY, faceX, faceY, wallX, wallY);

    public static bool ShouldRecordBaseDebt(bool isBaseWall, bool observedSwingOnTarget, bool tileLoaded, bool tileStillHasWall, bool alreadySettled)
        => isBaseWall && observedSwingOnTarget && tileLoaded && !tileStillHasWall && !alreadySettled;

    public static bool ShouldUseFastPath(ReachKind reachKind, bool walks, int reachSteps, int manhattan, GuardBreachParams P = null)
    {
        P = P ?? GuardBreachParams.Default;
        return reachKind == ReachKind.Open && walks && reachSteps > 0 && (reachSteps - 1) - manhattan <= P.FastPathOpenSlack;
    }

    struct PassResult
    {
        public bool Found;
        public float Cost;
        public bool TouchedBorder;
        public bool SawUnverified;
        public (int x, int y)? FirstDoor;
        public (int x, int y)? DoorAfterLastWall;
        public (int x, int y) GoalStand;
        public List<GuardBreachWall> Walls;
    }

    struct WayCandidate
    {
        public bool Valid;
        public GuardWayKind Kind;
        public float Cost;
        public (int x, int y)? FirstDoor;
        public (int x, int y) GoalStand;
    }

    public static GuardBreachPlan Plan(
        GuardBreachGrid grid,
        (int x, int y) start,
        (int x, int y) enemyTile,
        GuardReach49Hint reach49,
        bool canDig,
        int baseWallsUsedOrReserved,
        bool debtBookWritable,
        Func<(int x, int y), bool> isDoorOnCooldown = null,
        GuardBreachParams P = null)
    {
        P = P ?? GuardBreachParams.Default;
        var none = new GuardBreachPlan { Kind = GuardWayKind.None, EstimatedSeconds = float.PositiveInfinity, GoalStand = enemyTile };
        if (grid == null || !grid.In(start.x, start.y)) return none;

        var goals = BuildGoals(grid, enemyTile);

        // Pass A: Open + PassDoor only.
        var passA = RunPass(grid, start, goals, allowNat: false, maxBase: 0, P);

        // Pass B: Open + PassDoor + NaturalWall (tracks border/unverified independently so natural-behind-border blocks base dig).
        var passB = canDig
            ? RunPass(grid, start, goals, allowNat: true, maxBase: 0, P)
            : new PassResult { Found = false, Cost = float.PositiveInfinity };

        // Collect all non-digging candidates (Local Pass A, 49x49 Open, 49x49 Door / DoorAlt) and pick cheapest valid.
        var bestWay = new WayCandidate { Valid = false, Cost = float.PositiveInfinity };
        if (passA.Found)
        {
            bestWay = new WayCandidate
            {
                Valid = true,
                Kind = passA.FirstDoor.HasValue ? GuardWayKind.Door : GuardWayKind.Open,
                Cost = passA.Cost,
                FirstDoor = passA.FirstDoor,
                GoalStand = passA.GoalStand,
            };
        }
        if (reach49.Kind == ReachKind.Open && reach49.Steps > 0)
        {
            float open49Cost = Math.Max(0f, reach49.Steps - 1) / P.WalkSpeed;
            if (open49Cost < bestWay.Cost)
            {
                bestWay = new WayCandidate
                {
                    Valid = true,
                    Kind = GuardWayKind.Open,
                    Cost = open49Cost,
                    FirstDoor = null,
                    GoalStand = enemyTile,
                };
            }
        }
        if (reach49.Kind == ReachKind.Door && reach49.Steps > 0)
        {
            bool cd = isDoorOnCooldown != null && isDoorOnCooldown(reach49.Door);
            if (!cd)
            {
                float door49Cost = Math.Max(0f, reach49.Steps - 1) / P.WalkSpeed + P.OutDoorExtraSeconds;
                if (door49Cost < bestWay.Cost)
                {
                    bestWay = new WayCandidate
                    {
                        Valid = true,
                        Kind = GuardWayKind.Door,
                        Cost = door49Cost,
                        FirstDoor = reach49.Door,
                        GoalStand = enemyTile,
                    };
                }
            }
        }
        if (reach49.HasDoorAlt && reach49.DoorAltSteps > 0)
        {
            bool cd = isDoorOnCooldown != null && isDoorOnCooldown(reach49.DoorAltTile);
            if (!cd)
            {
                float altCost = Math.Max(0f, reach49.DoorAltSteps - 1) / P.WalkSpeed + P.OutDoorExtraSeconds;
                if (altCost < bestWay.Cost)
                {
                    bestWay = new WayCandidate
                    {
                        Valid = true,
                        Kind = GuardWayKind.Door,
                        Cost = altCost,
                        FirstDoor = reach49.DoorAltTile,
                        GoalStand = enemyTile,
                    };
                }
            }
        }

        // Compare NaturalWall dig against cheapest valid Open/Door candidate.
        bool natHasWalls = passB.Found && passB.Walls != null && passB.Walls.Count > 0;
        if (natHasWalls && passB.Cost <= P.MaxApproachSeconds
            && (!bestWay.Valid || passB.Cost + P.NaturalDigMarginSeconds < bestWay.Cost))
        {
            var plan = new GuardBreachPlan
            {
                Kind = GuardWayKind.DigNatural,
                EstimatedSeconds = passB.Cost,
                FirstDoor = passB.FirstDoor,
                DoorAfterLastWall = passB.DoorAfterLastWall,
                GoalStand = passB.GoalStand,
            };
            plan.Walls.AddRange(passB.Walls);
            return plan;
        }

        if (bestWay.Valid && bestWay.Cost <= P.MaxApproachSeconds)
        {
            var plan = new GuardBreachPlan
            {
                Kind = bestWay.Kind,
                EstimatedSeconds = bestWay.Cost,
                FirstDoor = bestWay.FirstDoor,
                DoorAfterLastWall = bestWay.FirstDoor,
                GoalStand = bestWay.GoalStand,
            };
            return plan;
        }

        // Pass C: BaseWall dig only when all 6 safety gates pass.
        bool touchedBorder = passA.TouchedBorder || passB.TouchedBorder;
        bool sawUnverified = passA.SawUnverified || passB.SawUnverified;
        if (canDig && CanAllowBaseDig(reach49.Kind, passA.Found, passB.Found, touchedBorder, sawUnverified, baseWallsUsedOrReserved, debtBookWritable, P))
        {
            int remain = P.MaxBaseWallsPerFight - baseWallsUsedOrReserved;
            var passC = RunPass(grid, start, goals, allowNat: true, maxBase: remain, P);
            if (passC.Found && passC.Cost <= P.MaxApproachSeconds && passC.Walls != null && passC.Walls.Count > 0)
            {
                var plan = new GuardBreachPlan
                {
                    Kind = GuardWayKind.DigBase,
                    EstimatedSeconds = passC.Cost,
                    FirstDoor = passC.FirstDoor,
                    DoorAfterLastWall = passC.DoorAfterLastWall,
                    GoalStand = passC.GoalStand,
                };
                plan.Walls.AddRange(passC.Walls);
                return plan;
            }
        }

        return none;
    }

    static HashSet<int> BuildGoals(GuardBreachGrid grid, (int x, int y) enemyTile)
    {
        var goals = new HashSet<int>();
        void TryAdd(int x, int y)
        {
            if (!grid.In(x, y)) return;
            var k = grid.At(x, y).Kind;
            if (k == GuardBreachCellKind.Open || k == GuardBreachCellKind.PassDoor) goals.Add(grid.Idx(x, y));
        }
        TryAdd(enemyTile.x, enemyTile.y);
        foreach (var d in Dir4) TryAdd(enemyTile.x + d.dx, enemyTile.y + d.dy);
        return goals;
    }

    static PassResult RunPass(GuardBreachGrid grid, (int x, int y) start, HashSet<int> goals, bool allowNat, int maxBase, GuardBreachParams P)
    {
        var res = new PassResult { Found = false, Cost = float.PositiveInfinity };
        int n = grid.Size * grid.Size;
        int baseStates = maxBase + 1;
        int strideDug = baseStates;
        int totalStates = n * 2 * baseStates;

        var dist = new float[totalStates];
        var prev = new int[totalStates];
        var visited = new bool[totalStates];
        for (int i = 0; i < totalStates; i++) { dist[i] = float.PositiveInfinity; prev[i] = -1; }

        int StateId(int cellIdx, int dug, int bUsed) => (cellIdx * 2 + dug) * strideDug + bUsed;

        int sIdx = grid.Idx(start.x, start.y);
        int sState = StateId(sIdx, 0, 0);
        dist[sState] = 0f;

        // Small grid (<= 625 cells * 6 states <= 3750); binary min-heap keeps Dijkstra fast and deterministic.
        var heap = new List<(float cost, int state)>(128);
        void Push(float c, int st)
        {
            heap.Add((c, st));
            int i = heap.Count - 1;
            while (i > 0)
            {
                int p = (i - 1) >> 1;
                if (heap[p].cost <= heap[i].cost) break;
                var tmp = heap[p]; heap[p] = heap[i]; heap[i] = tmp;
                i = p;
            }
        }
        (float cost, int state) Pop()
        {
            var top = heap[0];
            int last = heap.Count - 1;
            heap[0] = heap[last];
            heap.RemoveAt(last);
            int i = 0;
            while (true)
            {
                int l = i * 2 + 1, r = l + 1, m = i;
                if (l < heap.Count && heap[l].cost < heap[m].cost) m = l;
                if (r < heap.Count && heap[r].cost < heap[m].cost) m = r;
                if (m == i) break;
                var tmp = heap[m]; heap[m] = heap[i]; heap[i] = tmp;
                i = m;
            }
            return top;
        }

        Push(0f, sState);
        int bestGoalState = -1;
        float bestGoalCost = float.PositiveInfinity;
        float stepCost = 1f / P.WalkSpeed;
        int loX = grid.Cx - grid.Radius, loY = grid.Cy - grid.Radius;

        while (heap.Count > 0)
        {
            var cur = Pop();
            if (visited[cur.state]) continue;
            visited[cur.state] = true;
            if (cur.cost > bestGoalCost) break;

            int bUsed = cur.state % strideDug;
            int rem = cur.state / strideDug;
            int dug = rem & 1;
            int cellIdx = rem >> 1;
            int cx = loX + cellIdx / grid.Size;
            int cy = loY + cellIdx % grid.Size;

            if (grid.OnBorder(cx, cy)) res.TouchedBorder = true;

            if (goals.Contains(cellIdx) && cur.cost < bestGoalCost)
            {
                bestGoalCost = cur.cost;
                bestGoalState = cur.state;
                continue;
            }

            for (int d = 0; d < 4; d++)
            {
                int nx = cx + Dir4[d].dx, ny = cy + Dir4[d].dy;
                if (!grid.In(nx, ny)) { res.TouchedBorder = true; continue; }
                int nIdx = grid.Idx(nx, ny);
                var cell = grid.Cells[nIdx];
                if (cell.Kind == GuardBreachCellKind.Unknown || cell.Kind == GuardBreachCellKind.CooldownDoor || cell.Kind == GuardBreachCellKind.ShutOtherDoor)
                {
                    res.SawUnverified = true;
                    continue;
                }
                if (cell.Kind == GuardBreachCellKind.Blocked) continue;

                float add = stepCost;
                int nDug = dug, nBase = bUsed;
                if (cell.Kind == GuardBreachCellKind.PassDoor)
                {
                    add += cell.IsBaseDoor ? P.BaseDoorExtraSeconds : P.OutDoorExtraSeconds;
                }
                else if (cell.Kind == GuardBreachCellKind.NaturalWall)
                {
                    if (!allowNat) continue;
                    if (nDug == 0) { add += P.SwapOverheadSeconds; nDug = 1; }
                    add += Math.Max(1, cell.Hits) * P.SecondsPerHit;
                }
                else if (cell.Kind == GuardBreachCellKind.BaseWall)
                {
                    if (maxBase <= 0 || nBase >= maxBase) continue;
                    if (nDug == 0) { add += P.SwapOverheadSeconds; nDug = 1; }
                    nBase++;
                    add += Math.Max(1, cell.Hits) * P.SecondsPerHit;
                }

                float nc = cur.cost + add;
                int nState = StateId(nIdx, nDug, nBase);
                if (nc < dist[nState])
                {
                    dist[nState] = nc;
                    prev[nState] = cur.state;
                    Push(nc, nState);
                }
            }
        }

        if (bestGoalState < 0) return res;

        // Reconstruct path, walls, first door, and waypoints.
        var pathCells = new List<(int x, int y)>();
        for (int st = bestGoalState; st >= 0; st = prev[st])
        {
            int cIdx = (st / strideDug) >> 1;
            pathCells.Add((loX + cIdx / grid.Size, loY + cIdx % grid.Size));
        }
        pathCells.Reverse();

        res.Found = true;
        res.Cost = bestGoalCost;
        res.GoalStand = pathCells[pathCells.Count - 1];
        res.Walls = new List<GuardBreachWall>();

        (int x, int y)? pendingDoor = null;
        for (int i = 1; i < pathCells.Count; i++)
        {
            var pt = pathCells[i];
            var cell = grid.At(pt.x, pt.y);
            if (cell.Kind == GuardBreachCellKind.PassDoor)
            {
                if (!res.FirstDoor.HasValue) res.FirstDoor = pt;
                if (!pendingDoor.HasValue) pendingDoor = pt;
            }
            else if (cell.Kind == GuardBreachCellKind.NaturalWall || cell.Kind == GuardBreachCellKind.BaseWall)
            {
                var stand = pathCells[i - 1];
                res.Walls.Add(new GuardBreachWall
                {
                    X = pt.x, Y = pt.y, WallObjId = cell.WallObjId, Tileset = cell.Tileset,
                    IsBaseWall = cell.Kind == GuardBreachCellKind.BaseWall,
                    StandX = stand.x, StandY = stand.y,
                    DoorBefore = pendingDoor,
                });
                pendingDoor = null;
            }
        }
        res.DoorAfterLastWall = pendingDoor;
        return res;
    }
}

public sealed class PendingBaseWallCheck
{
    public string WorldId = "";
    public string Who = "";
    public int FightN;
    public int X;
    public int Y;
    public int WallObjId;
    public float CreatedAt;
    // Set when transferred on forced exit before swing or break confirmation completes within the claim window.
    public bool RequireSwingConfirmation;
    public int SwingSeqBefore;
    public float ClaimWindowUntil;
}

// Single-owner pure queue for swung base walls awaiting chunk load or post-exit claim-window settlement.
public sealed class PendingBaseWallQueue
{
    public const int MaxPerMember = 8;
    public const float TtlSeconds = 30f;

    private readonly List<PendingBaseWallCheck> _items = new List<PendingBaseWallCheck>();

    public int Count => _items.Count;

    public bool Enqueue(
        string worldId, string who, int fightN, int x, int y, int wallObjId, float now,
        out PendingBaseWallCheck evicted,
        bool requireSwingConfirmation = false, int swingSeqBefore = 0, float claimWindowUntil = 0f)
    {
        evicted = null;
        if (string.IsNullOrEmpty(worldId) || string.IsNullOrEmpty(who)) return false;
        for (int i = 0; i < _items.Count; i++)
        {
            var it = _items[i];
            if (it.FightN == fightN && it.X == x && it.Y == y
                && string.Equals(it.WorldId, worldId, StringComparison.Ordinal)
                && string.Equals(it.Who, who, StringComparison.Ordinal))
                return false;
        }
        int memberCount = 0;
        int oldestIdx = -1;
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Who, who, StringComparison.Ordinal))
            {
                memberCount++;
                if (oldestIdx < 0) oldestIdx = i;
            }
        }
        if (memberCount >= MaxPerMember && oldestIdx >= 0)
        {
            evicted = _items[oldestIdx];
            _items.RemoveAt(oldestIdx);
        }
        _items.Add(new PendingBaseWallCheck
        {
            WorldId = worldId,
            Who = who,
            FightN = fightN,
            X = x,
            Y = y,
            WallObjId = wallObjId,
            CreatedAt = now,
            RequireSwingConfirmation = requireSwingConfirmation,
            SwingSeqBefore = swingSeqBefore,
            ClaimWindowUntil = claimWindowUntil,
        });
        return true;
    }

    // Drains entries against the confirmed worldNow. Never reads tiles for a different or unconfirmed world.
    public void Drain(
        string worldNow,
        float now,
        Func<int, int, (bool ok, bool loaded, bool hasWall)> readWall,
        Action<PendingBaseWallCheck, string> onDropped,
        Action<PendingBaseWallCheck, bool> onResolved,
        Func<string, int> readSwingSeq = null)
    {
        if (_items.Count == 0) return;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            if (!string.IsNullOrEmpty(worldNow) && !string.Equals(worldNow, it.WorldId, StringComparison.Ordinal))
            {
                _items.RemoveAt(i);
                onDropped?.Invoke(it, "world-changed");
                continue;
            }
            if (now - it.CreatedAt >= TtlSeconds)
            {
                _items.RemoveAt(i);
                onDropped?.Invoke(it, "ttl-30s");
                continue;
            }
            if (it.RequireSwingConfirmation)
            {
                if (now > it.ClaimWindowUntil)
                {
                    _items.RemoveAt(i);
                    onDropped?.Invoke(it, "swing-window-expired");
                    continue;
                }
                int curSeq = readSwingSeq != null ? readSwingSeq(it.Who) : 0;
                if (curSeq <= it.SwingSeqBefore) continue;
                it.RequireSwingConfirmation = false;
            }
            if (string.IsNullOrEmpty(worldNow) || readWall == null) continue;
            var r = readWall(it.X, it.Y);
            if (!r.ok || !r.loaded) continue;
            if (r.hasWall && it.ClaimWindowUntil > 0f && now <= it.ClaimWindowUntil) continue;
            _items.RemoveAt(i);
            onResolved?.Invoke(it, r.hasWall);
        }
    }

    public List<PendingBaseWallCheck> ClearAll()
    {
        var copy = new List<PendingBaseWallCheck>(_items);
        _items.Clear();
        return copy;
    }
}

public enum BaseWallSettleOutcome : byte
{
    KeepWaiting = 0,
    ClearNoDebt = 1,
    RecordDebt = 2,
    EnqueuePending = 3,
    EnqueuePendingAwaitSwing = 4,
}

public sealed class SwungBaseWallRecord
{
    public string WorldId = "";
    public string Who = "";
    public int FightN;
    public int X;
    public int Y;
    public int WallObjId;
    public int Tileset;
    public bool PendingEmitArmed;
    public int PendingEmitSeq;
    public int SwingSeqAtFirstSend;
    public int PrimaryTicksSent;
    public int SwingSeqBefore;
    public float ClaimWindowUntil;
    public bool Settled;
}

public static class AIGuardBreachAttribution
{
    public const float ClaimWindowSeconds = 0.45f;

    public static void ArmSend(SwungBaseWallRecord w, int currentPrimaryEmitSeq, int currentSwingSeq)
    {
        if (w == null || w.Settled) return;
        w.PendingEmitArmed = true;
        w.PendingEmitSeq = currentPrimaryEmitSeq;
        if (w.PrimaryTicksSent == 0) w.SwingSeqAtFirstSend = currentSwingSeq;
    }

    // Confirms whether a valid server tick buffer actually recorded Interact_HeldDown=true and opens the 0.45s claim window from send time.
    public static bool ObserveEmit(SwungBaseWallRecord w, int currentPrimaryEmitSeq, float sendAt)
    {
        if (w == null || !w.PendingEmitArmed) return false;
        w.PendingEmitArmed = false;
        if (currentPrimaryEmitSeq > w.PendingEmitSeq)
        {
            w.PrimaryTicksSent++;
            if (w.PrimaryTicksSent == 1) w.SwingSeqBefore = w.SwingSeqAtFirstSend;
            w.ClaimWindowUntil = sendAt + ClaimWindowSeconds;
            return true;
        }
        return false;
    }

    // Strict attribution decision: preserves markers across 1-frame swing lag and hands off in-window pending markers on forced exit.
    public static BaseWallSettleOutcome Evaluate(
        SwungBaseWallRecord w,
        string worldNow,
        int currentSwingSeq,
        float now,
        bool forceFinalize,
        bool tileLoaded,
        bool tileHasWall)
    {
        if (w == null || w.Settled) return BaseWallSettleOutcome.ClearNoDebt;
        if (string.IsNullOrEmpty(worldNow) || !string.Equals(worldNow, w.WorldId, StringComparison.Ordinal))
            return BaseWallSettleOutcome.ClearNoDebt;

        bool withinWindow = now <= w.ClaimWindowUntil;
        bool observedSwing = w.PrimaryTicksSent > 0 && currentSwingSeq > w.SwingSeqBefore && withinWindow;
        if (observedSwing)
        {
            if (AIGuardBreach.ShouldRecordBaseDebt(true, true, tileLoaded, tileHasWall, w.Settled))
                return BaseWallSettleOutcome.RecordDebt;
            if (!tileLoaded) return BaseWallSettleOutcome.EnqueuePending;
            return forceFinalize ? BaseWallSettleOutcome.EnqueuePending : BaseWallSettleOutcome.KeepWaiting;
        }

        if (w.PrimaryTicksSent > 0 && withinWindow)
            return forceFinalize ? BaseWallSettleOutcome.EnqueuePendingAwaitSwing : BaseWallSettleOutcome.KeepWaiting;

        return BaseWallSettleOutcome.ClearNoDebt;
    }
}
