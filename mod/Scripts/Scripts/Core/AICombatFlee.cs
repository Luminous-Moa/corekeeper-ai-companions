// AICombatFlee — 전투 스크립트 2a-2: running away (design 5.6), "cannot flee" (3.1), and which event a fight's end sends
// (5.3, 9.6-7). Unity-free (core-tests CSN, CSE). The body that walks is S/AICombatFlee.cs (the combat skill holds an
// AIWalkStep itself and plans with AITunnel.Plan in walk-only mode).
//
// Where to (design 5.6's table). The move side's Heading(member) is NOT in this tree, so only the last row is reachable:
// "no heading → the retreat point or an open tile away from the enemy, end Released(Escaped), never Deferred". Route()
// already holds the other rows so that the caller's ONE heading spot (S/AICombatFlee.cs, "HEADING SPOT") only has to
// fill CombatFleeRouteIn when Heading arrives.
using System;
using System.Collections.Generic;

public enum CombatFleeRow
{
    BackNoHeading,   // no heading (or the function is not there): the retreat point / an open tile away — Released(Escaped)
    KeepVia,         // the way does not pass the enemy: on to the heading's Via — Released(Escaped)
    PassBy,          // the way passes it and it is slower (chase ≤ FleeSlowerShare × my walk, not ranged): past it to Via, dodging — Released(Escaped)
    BackDefer,       // the way passes it and it is fast or ranged: back off (retreat point / open tile away) — Released(Deferred, Via or the blocked tile)
}

public struct CombatFleeRouteIn
{
    public bool HasHeading;          // the move side's Heading(member) is valid (always false until it is in this tree)
    public bool WayPassesFoe;        // the heading's way passes the enemy's zone / sight
    public float FoeChase;           // its chase speed, tiles/s (the game facts' chaseTilesPerSec; < 0 unknown)
    public bool FoeRanged;           // it attacks from range
    public float MyWalk;             // my walk, tiles/s
}

public struct CombatFleeRoute
{
    public CombatFleeRow Row;
    public CombatReleaseWhy EndWhy;  // the Released this flight ends with when it ends by itself
    public bool ToVia;               // walk to the heading's Via (else: the retreat point / an open tile away)
    public string Why;
}

// 실기 뒤 고침: where a flight goes (AICombatFlee.PlanFlight) and how it ends (one `flee end` line, CombatEpisode.EndFlight)
public enum CombatFlightKind { None, Retreat, Toward, Away }
public enum CombatFlightEnd { Escaped, Dropped, FoughtOn, Down }
public enum CombatFleeAnchorKind { None, LlmGoal, BossEntry, Base }

// Read-only active combat flee snapshot exposed for upper-layer reporting.
public struct CombatFleeStatus
{
    public bool Active;
    public int FightN;
    public string Cause;
    public CombatFleeAnchorKind AnchorKind;
    public int AnchorX;
    public int AnchorY;
    public string AnchorLabel;
    public int DestX;
    public int DestY;
    public CombatFlightKind FlightKind;
    public bool ThroughHazard;
    public bool EmergencyOppositeDetour;
    public float ElapsedSec;
    public float UpdatedAt;
}

public struct CombatFlightIn
{
    public (int x, int y) Start; public float MeX, MeY;           // my stand tile and position
    public IList<KeepAwayFoe> Foes; public Func<int, int, bool> Open;   // the enemies' zones (+ pad); a tile a walk may step on (known walkable, no object)
    public float ChaserDist, ChaserZone;                         // the enemy after me (contact: InContact)
    public bool PreferRetreat;                                   // C: it is not slower — the retreat point before the open tile away
    public bool HasRetreat; public (int x, int y) RetreatTile; public string RetreatLabel;
    public IList<(int x, int y)> RetreatWay; public string RetreatFail;   // AITunnel.Plan walk-only's open way there, or why there is none
    public bool AwayOnly, RetreatOnly;                           // the next open tile away while it is still near / the dead end's re-target
    // 2a 실기 2 (user: aggro drops when far enough — the base is not the goal): after the retreat point's leg the open tile away
    // never goes nearer to it (HasAvoid / AvoidTile: the base / facility side); AwayWide: the one-time away try after a dead end on
    // the retreat point's way looks FleeTowardSteps far (the 7-step candidate already failed in the same plan)
    public bool HasAvoid, AwayWide; public (int x, int y) AvoidTile;
    // 2d-1a flee 고침 (c): the enemy after me is a charging beast (CombatScriptSkill.CommitKind) — where it stands. No leg (the
    // retreat way, a leg toward it, the open tile away) that comes nearer to it than my body now (AICombatFlee.NearerCharger)
    public bool HasCharger; public float ChargerX, ChargerY;
    public bool RequireExit;         // require destinations to leave enemy zones with open continuation
    public Func<int, int, int> HomeDist;
    public int HomeStartCost;
    public Func<int, int, bool> Hazard;
    public bool NoHazardFallback;
    public Func<int, int, bool> Visited;
    public bool HasAnchorDir;
    public float AnchorDirX, AnchorDirY;
    public bool BossContext;
    public float AnchorDirWeight;
    public bool HasLlmGoalDir;
    public float LlmGoalDirX, LlmGoalDirY;
    public string LlmGoalLabel;
    public bool AllowStagedFallback, HasBossPos, HasLastStagedFrom;
    public float BossX, BossY;
    public int LastStagedFromX, LastStagedFromY;
}

public sealed class CombatFlightPlan
{
    public bool Ok; public CombatFlightKind Kind; public (int x, int y) Dest; public List<(int x, int y)> Way; public bool Final;
    public string Label = "", Why = "", Tried = "";
    public bool Contact; public int BackIdx;   // B: in contact, the way's tile the back-step walks to first (0: none)
    public int ContactSteps;                   // 검수 F1: the steps a walk may take inside a zone (0: not in contact) — ContactSteps
    public int FightN = -1; public float At = -1f;
    public bool BossContext;
    public int Frame = -1; public double PlanMs, RetreatMs;   // 모드성능 S0 (COMBAT-REACT): the frame it was planned in, its time and its retreat search's
    public bool HasRetreat; public (int x, int y) RetreatTile;   // the retreat point this plan saw (the body keeps it: the last leg's place)
    // 모드성능 S3: the retreat way came from the home distance map (Home: ready / wait / unreach / capped / exact — the old whole search, run
    // only when the map was not ready and no other leg was found); HomeWait: planned while the map was not ready for this tile, so
    // the retreat row was not tried: the flight takes the retreat leg as soon as the map is (CombatScriptSkill FleeUpgrade)
    public string Home = ""; public bool HomeWait; public double HomeMs;
    // 모드성능 검수 3 M4: no leg because the last way (exact) is still searched — a short wait (CombatScriptState.LatchFleePending), not 'cannot flee'
    public bool Pending;
    public bool HasDoor; public (int x, int y) DoorTile;   // first passable door tile on Way, if the planned escape goes through a door
    public bool FollowWay;                                 // when true, flee walks Way tiles step-by-step instead of enemy-blind A*
    public bool ThroughHazard;                             // when true, no hazard-free route existed and this plan crosses a hazard
    public bool HazardRejected;                            // when true, pass 1 rejected at least one walkable tile or retreat leg due to Hazard
    public CombatFleeAnchorKind AnchorKind;
    public bool AnchorIsBase;
    public (int x, int y) AnchorTile;
    public string AnchorLabel = "";
    public string LlmGoalLabel = "";
    public bool EmergencyOppositeDetour;
    public bool StagedFallback;
}

// "cannot flee" ④ (AICombatFlee.RangedPursuitCost): a ranged chaser's numbers and what a flight from it costs
public struct RangedPursuitIn
{
    public float Dist, MyWalk;       // its distance now, my walk (tiles/s, my slow conditions in)
    public float Chase, RangeMax;    // its chase (tiles/s) and its shot's reach, from the record
    public float GiveUpMax;          // its chase gives up after at most this (s); ≤ 0: never, or not in the record
    public float ShotEvery;          // seconds between its shots (its wind-up + its mean cooldown); ≤ 0: no shot read
    public int OneHit;               // its one hit on me
    public int Threats;              // active threats targeting me (0 or 1 = 1v1, >= 2 = multi-foe)
}
public struct RangedPursuit
{
    public float Seconds, Shots, Hits, Damage;   // the flight's time in its reach, its shots then, those that hit, their damage
    public bool OutRuns;                         // the flight leaves its reach before its chase gives up
}

// The no-gain watch of "cannot flee" ③ (design 3.1): 5 s of running away and the nearest threat not 1 tile farther.
public sealed class CombatFleeWatch
{
    public float WinAt = -1f, WinDist = -1f;
    public void Reset() { WinAt = -1f; WinDist = -1f; }
    // true once a window of FleeNoGainSeconds ended with the distance grown less than FleeNoGainTiles (a new window starts)
    public bool NoGain(float now, float dist, CombatScriptParams P)
    {
        if (dist < 0f) return false;
        if (WinAt < 0f) { WinAt = now; WinDist = dist; return false; }
        if (now - WinAt < P.FleeNoGainSeconds) return false;
        bool none = dist - WinDist < P.FleeNoGainTiles;
        WinAt = now; WinDist = dist;
        return none;
    }
}

public static class AICombatFlee
{
    public const float DefaultBossRetreatDangerRadius = 20f;

    public static bool BossInRetreatDanger(
        bool bossRetreat, bool bossAlive, float bossDist,
        bool hasArena, float meX, float meY, float arenaX, float arenaY, float resetRadius)
    {
        if (!bossRetreat || !bossAlive) return false;
        float dangerR = resetRadius > 0f ? resetRadius : DefaultBossRetreatDangerRadius;
        if (bossDist <= dangerR) return true;
        if (!hasArena) return false;
        float dx = meX - arenaX, dy = meY - arenaY;
        return dx * dx + dy * dy <= dangerR * dangerR;
    }

    public const float BossEntryBossBlockRadius = 6f;
    public const float BossEntryAddSwarmRadius = 4f;
    public const int BossEntryAddSwarmMax = 2;
    public const float CrowdCheckRadius = 10f;
    public const float CrowdConeMinDot = 0.35f;
    public const float CrowdPenaltyPerWeight = 1.25f;
    public const float CrowdPenaltyCap = 6f;
    public const float EmergencyClearSafetyTierTol = 0.35f;
    public const float DefaultAnchorDirWeight = 0.6f;
    public const float BossEntryAnchorDirWeight = 1.4f;

    public static bool IsBossEntryAnchorUsable(float meX, float meY, float entryX, float entryY,
        IReadOnlyList<(float x, float y, bool boss)> foes)
    {
        if (Dist(meX, meY, entryX, entryY) <= 2f) return false;
        int adds = 0;
        for (int i = 0; foes != null && i < foes.Count; i++)
        {
            var f = foes[i];
            float d = Dist(entryX, entryY, f.x, f.y);
            if (f.boss && d <= BossEntryBossBlockRadius) return false;
            if (!f.boss && d <= BossEntryAddSwarmRadius && ++adds > BossEntryAddSwarmMax) return false;
        }
        return true;
    }

    public static float DirectionalCrowdPenalty(in CombatFlightIn a, float x, float y)
    {
        var foes = a.Foes;
        if (!a.BossContext || foes == null || foes.Count < 2) return 0f;
        float dx = x - a.MeX, dy = y - a.MeY;
        float len = Dist(a.MeX, a.MeY, x, y);
        if (len < 1e-5f) return 0f;
        float sum = 0f;
        for (int i = 0; i < foes.Count; i++)
        {
            var f = foes[i];
            float dCand = Dist(x, y, f.x, f.y);
            if (dCand > CrowdCheckRadius) continue;
            float dStart = Dist(a.MeX, a.MeY, f.x, f.y);
            if (dStart < 1e-5f || dStart >= CrowdCheckRadius) continue;
            float dot = (dx * (f.x - a.MeX) + dy * (f.y - a.MeY)) / (len * dStart);
            if (dot > CrowdConeMinDot || dCand < dStart - 0.25f)
                sum += Math.Max(0f, 1f - dStart / CrowdCheckRadius);
        }
        return Math.Min(CrowdPenaltyCap, sum * CrowdPenaltyPerWeight);
    }

    // Only validated routes contribute to the safety threshold.
    internal static int PickEmergencyGap(bool bossContext,
        IReadOnlyList<(float minClear, float score, List<(int x, int y)> way)> candidates)
    {
        float maxMinClear = float.NegativeInfinity;
        if (bossContext)
            for (int i = 0; i < candidates.Count; i++)
                maxMinClear = Math.Max(maxMinClear, candidates[i].minClear);
        int best = -1;
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (bossContext && candidate.minClear < maxMinClear - EmergencyClearSafetyTierTol) continue;
            if (best < 0 || candidate.score > candidates[best].score) best = i;
        }
        return best;
    }

    // design 5.6 / 3.2 F4: the enemy is slower when its chase is at most FleeSlowerShare (0.8, [확인 대기]) of my walk and
    // it is not ranged. An unknown chase speed is not "slower" (back off — the safe side). The Caveling: 5 / 5.7 = 0.88 → fast.
    public static bool Slower(float chase, float myWalk, bool ranged, CombatScriptParams P)
        => !ranged && chase >= 0f && myWalk > 0f && chase <= P.FleeSlowerShare * myWalk + 1e-4f;

    // design 5.6's table. Without a heading: the last row, always Escaped — never Deferred (the deferred place is not known).
    public static CombatFleeRoute Route(in CombatFleeRouteIn i, CombatScriptParams P)
    {
        if (!i.HasHeading) return new CombatFleeRoute { Row = CombatFleeRow.BackNoHeading, EndWhy = CombatReleaseWhy.Escaped, ToVia = false, Why = "가던 곳 없음(Heading 없음): 물러날 곳 또는 적 반대쪽" };
        if (!i.WayPassesFoe) return new CombatFleeRoute { Row = CombatFleeRow.KeepVia, EndWhy = CombatReleaseWhy.Escaped, ToVia = true, Why = "가던 길이 몬스터 옆을 안 지남: 가던 중간 지점으로" };
        if (Slower(i.FoeChase, i.MyWalk, i.FoeRanged, P)) return new CombatFleeRoute { Row = CombatFleeRow.PassBy, EndWhy = CombatReleaseWhy.Escaped, ToVia = true, Why = "몬스터가 느림: 옆을 달려 지나침" };
        return new CombatFleeRoute { Row = CombatFleeRow.BackDefer, EndWhy = CombatReleaseWhy.Deferred, ToVia = false, Why = i.FoeRanged ? "몬스터가 원거리: 물러나 미룸" : "몬스터가 빠름: 물러나 미룸" };
    }

    public static int AdvanceDetourWayIdx(float meX, float meY, List<(int x, int y)> path, int wayIdx)
    {
        if (path == null || path.Count == 0) return 0;
        wayIdx = Math.Max(0, wayIdx);
        while (wayIdx < path.Count && Dist(meX, meY, path[wayIdx].x, path[wayIdx].y) <= 0.45f)
            wayIdx++;
        if (wayIdx >= path.Count) return wayIdx;

        // Prefer the furthest nearby waypoint that is clearly closer than the current one.
        float current = Dist(meX, meY, path[wayIdx].x, path[wayIdx].y);
        int last = Math.Min(wayIdx + 3, path.Count - 1);
        for (int k = wayIdx + 1; k <= last; k++)
        {
            float ahead = Dist(meX, meY, path[k].x, path[k].y);
            if (ahead <= 0.95f && ahead + 0.05f < current) wayIdx = k;
        }
        while (wayIdx < path.Count && Dist(meX, meY, path[wayIdx].x, path[wayIdx].y) <= 0.45f)
            wayIdx++;
        return wayIdx;
    }

    // The distance from (x, y) to the way (tile centres, the start first) from segment `from` on (LookSegs ahead), and the
    // segment it is nearest to (the progress; never behind `from`). An empty way: +Infinity.
    public const int LookSegs = 12;
    public static float OffPath(float x, float y, IList<(int x, int y)> path, int from, out int seg)
    {
        seg = Math.Max(0, from);
        if (path == null || path.Count == 0) return float.PositiveInfinity;
        if (path.Count == 1) { seg = 0; return Dist(x, y, path[0].x, path[0].y); }
        float best = float.PositiveInfinity;
        int start = Math.Min(Math.Max(0, from), path.Count - 2);
        seg = start;
        for (int k = start; k < path.Count - 1 && k <= start + LookSegs; k++)
        {
            float d = DistToSeg(x, y, path[k].x, path[k].y, path[k + 1].x, path[k + 1].y);
            if (d <= best + 1e-4f) { best = d; seg = k; }
        }
        return best;
    }

    // design 5.6: after a dodge the navigator is made anew when the body is more than FleeOffPathTiles off the way (1.5);
    // within that it is ticked on (its Steer takes the nearest piece again). A dodge during an own-door step always makes it
    // anew (the step was left half way: the door stays owed, the tail / the next walk closes it).
    // 검수 5 중-1: against a charging beast also when the way left (from my body now) comes nearer to where it stands NOW
    // (WayNearerCharger) — a charge dodged to the side on a leg that runs away from it leaves it stopped on the way ahead
    public static bool Rebuild(bool dodgeEnded, bool dodgedInDoorStep, float offPath, CombatScriptParams P, bool nearerCharger = false)
        => dodgeEnded && (dodgedInDoorStep || offPath > P.FleeOffPathTiles || nearerCharger);
    // 검수 5 중-1: the RuleSeconds look between dodges — a charging beast, no dodge running (its end looks itself), and the
    // way left comes nearer to it → the flight is planned again
    public static bool ChargerRecheck(bool charger, bool dodging, float meX, float meY, IList<(int x, int y)> path, int seg, float cx, float cy, CombatScriptParams P)
        => charger && !dodging && WayNearerCharger(meX, meY, path, seg, cx, cy, P);
    // the way left of a flight (from my body to path[seg + 1], then on — seg is OffPath's progress) comes more than
    // FleeChargerNearTol nearer to the beast at (cx, cy) than my body now
    public static bool WayNearerCharger(float meX, float meY, IList<(int x, int y)> path, int seg, float cx, float cy, CombatScriptParams P)
        => NearerFrom(meX, meY, cx, cy, path, Math.Max(1, seg + 1), P);

    // 검수 S2: the body's Dodge state while the enemy's attack is on but I am outside its zone is a STANDING dodge (no step —
    // 1b-2 B1: never walk toward an attacking enemy). While running away that is no dodge: it does not end a dodge (no
    // off-way check, no new navigator), and a navigator step toward the attacking enemy is not taken (straight away instead).
    public static bool DodgeEnds(bool dodgeMoving, bool attackOn, bool wasDodging) => wasDodging && !dodgeMoving && !attackOn;
    public static bool UseNav(float navX, float navY, float toFoeX, float toFoeY, bool attackOn)
        => navX * navX + navY * navY > 1e-6f && (!attackOn || navX * toFoeX + navY * toFoeY <= 0f);

    // 검수 S1: the end of a stretch left open by the takeover of a new fight
    public static CombatReleaseWhy StaleWhy(bool escaped, bool fleeing, bool allKilled)
        => fleeing || escaped ? CombatReleaseWhy.Escaped : allKilled ? CombatReleaseWhy.AllKilled : CombatReleaseWhy.ModeEnded;

    // design 6: the same enemy taken again within FleeReentrySeconds (30) of an escape from it — counted (cs-flee)
    public static bool Reentry(int lastFoe, float lastAt, int foe, float now, CombatScriptParams P)
        => foe >= 0 && foe == lastFoe && lastAt >= 0f && now - lastAt <= P.FleeReentrySeconds;

    // ---- P1a (전투 전종 설계 개정 2, 3.5.1-6, R2-I3): the escapes of HEALTH flights from one enemy — ONE count both take paths read
    // (the engage's and the leave of a fight the script does not hold). A health flight escaped from `foe` at `now`: the count
    // of escapes from it within HealthEscWindowSeconds (a new enemy, or the window over, starts it at 1).
    public static void NoteHealthEscape(ref int escFoe, ref float firstAt, ref int count, int foe, float now, CombatScriptParams P)
    {
        if (foe >= 0 && foe == escFoe && firstAt >= 0f && now - firstAt <= P.HealthEscWindowSeconds) count++;
        else { escFoe = foe; firstAt = now; count = 1; }
    }
    // … whether a new health flight from `foe` now is the HealthEscRetreatFlight-th (the third) within the window: it walks to the
    // retreat point (RetreatToEnd — the core side; P1c makes it the base)
    public static bool RetreatFlight(int escFoe, float firstAt, int count, int foe, float now, CombatScriptParams P)
        => foe >= 0 && foe == escFoe && firstAt >= 0f && now - firstAt <= P.HealthEscWindowSeconds && count + 1 >= P.HealthEscRetreatFlight;
    // 검수 4 B4: the ONE order of a flight's ends each frame — the time limit; the walk away from a ranged enemy that still has me in
    // range and line (also on the very frame the aggro / 10-tile end is reached: the body walks, it never stands); its end once it
    // is out; else the aggro end, the 10-tile end; Go = no end this frame
    public enum FlightEndStep { Go, Limit, RangedWalk, RangedClear, AggroEnd, ClearEnd }
    public static FlightEndStep EndStep(bool rangedWalking, bool rangedNear, bool limitOver, bool aggroOff, bool clearDue)
    {
        if (limitOver) return FlightEndStep.Limit;
        if (rangedWalking) return rangedNear ? FlightEndStep.RangedWalk : FlightEndStep.RangedClear;
        if (aggroOff) return rangedNear ? FlightEndStep.RangedWalk : FlightEndStep.AggroEnd;
        if (clearDue) return rangedNear ? FlightEndStep.RangedWalk : FlightEndStep.ClearEnd;
        return FlightEndStep.Go;
    }
    public static float RangedWalkOtherRadius(float zone, float rangeMax, bool blocked, CombatScriptParams P)
    {
        float baseR = zone + P.FleeZonePad;
        return rangeMax > 0f && !blocked ? Math.Max(baseR, Math.Min(rangeMax, P.RangedWalkAvoidRangedTiles)) : baseR;
    }

    // Try forward and sideways steps before turning back. Equal clearances keep the smaller turn.
    private static readonly float[] RangedWalkTurns = { 0f, 30f, -30f, 60f, -60f, 90f, -90f, 120f, -120f };
    public static V2 RangedWalkDir(float meX, float meY, float awayX, float awayY, IList<KeepAwayFoe> others, float look, out float turn,
        Func<float, float, bool> stepOk = null)
    {
        float l = (float)Math.Sqrt(awayX * awayX + awayY * awayY);
        var away = l > 1e-5f ? new V2(awayX / l, awayY / l) : new V2(1f, 0f);
        turn = 0f;
        int count = others?.Count ?? 0;
        if (count == 0 && stepOk == null) return away;
        float bestClearance = float.NegativeInfinity;
        var best = away;
        foreach (float t in RangedWalkTurns)
        {
            double r = t * Math.PI / 180.0; float c = (float)Math.Cos(r), s = (float)Math.Sin(r);
            var d = new V2(away.x * c - away.y * s, away.x * s + away.y * c);
            if (stepOk != null && !stepOk(d.x, d.y)) continue;
            float px = meX + d.x * look, py = meY + d.y * look;
            bool safe = true;
            float clearance = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                var o = others[i];
                float after = Dist(px, py, o.x, o.y);
                clearance = Math.Min(clearance, after - o.r);
                if (after >= o.r) continue;
                float current = Dist(meX, meY, o.x, o.y);
                if (current >= o.r || after < current + 0.15f) safe = false;
            }
            if (safe) { turn = t; return d; }
            if (clearance > bestClearance) { bestClearance = clearance; best = d; turn = t; }
        }
        // With every sampled step blocked, give the walking fallback the original escape heading.
        if (stepOk != null && bestClearance == float.NegativeInfinity)
            return RangedWalkDir(meX, meY, awayX, awayY, others, look, out turn);
        return best;
    }
    // ace247e3 실기 결함 2 · 4: why a ranged enemy does not hold a flight (the end line): not in the sense, the 10 s memory over, its line
    // shut, out of its range + pad; "" while it still holds (RangedThreat and the memory)
    public static string RangedOutWhy(bool inSense, float sinceAfter, bool blocked, float dist, float rangeMax, CombatScriptParams P)
    {
        if (!inSense) return "감각 밖";
        if (sinceAfter > P.RangedMemorySeconds) return $"{P.RangedMemorySeconds:F0}초 기억 지남";
        if (!(rangeMax > 0f)) return "원거리 공격 없음";
        if (blocked) return "탄 줄 막힘";
        if (dist > rangeMax + P.RangedClearPad) return $"사거리 밖 {dist:F1}칸";
        return "";
    }
    // TPC 실기 결함 1: a ranged enemy still has me — within its range (the record's) + RangedClearPad and nothing between (its line open)
    public static bool RangedThreat(float dist, bool blocked, float rangeMax, CombatScriptParams P) => rangeMax > 0f && !blocked && dist >= 0f && dist <= rangeMax + P.RangedClearPad;
    // RetreatToEnd (R2-S5): the 3 s aggro end and the 10-tile clear end do not end the flight before the retreat point is reached
    public static bool RetreatHolds(bool retreatToEnd, bool retreatDone, bool hasRetreat) => retreatToEnd && hasRetreat && !retreatDone;

    // "cannot flee" ② (design 3.1): a threat that targets me within FleeFastNearTiles (3) whose speed is at least my walk.
    // An unknown speed does not make it.
    public static bool FastNear(float dist, bool targetsMe, float chase, CombatScriptParams P)
        => targetsMe && dist >= 0f && dist <= P.FleeFastNearTiles && chase >= 0f && chase >= P.Walk - 1e-4f;

    // "cannot flee" ④ (a ranged chaser, from its record, whose chase is more than FleeSlowerShare × my walk — slower ones and those that
    // do not chase cost nothing): the flight lasts until it is out of the chaser's range — my flight's pace
    // (FleeRunShare × my walk: the dodges and the legs) against its chase — or until its chase gives up (the record's longest; never:
    // FleeMaxSeconds), at most FleeMaxSeconds. Its shots in that time (one every wind-up + mean cooldown) × FleeShotHitShare × its one hit
    // on me is the flight's cost; at least my health: the flight downs me (Pursued)
    // Ranged pursuit block applies only to close 1v1 chases; multi-foe or already-distant chasers allow fleeing.
    public static bool PursuitInScope(float dist, int threats, CombatScriptParams P)
        => threats <= P.PursuitMaxThreats && dist < P.PursuitFreeDist;

    public static RangedPursuitIn PursuitIn(float dist, float myWalk, float chase, float rangeMax, float giveUpMax, bool neverGivesUp, RangeProfile shot, int oneHit, int threats = 1)
        => new RangedPursuitIn
        {
            Dist = dist, MyWalk = myWalk, Chase = chase, RangeMax = rangeMax, GiveUpMax = neverGivesUp ? -1f : giveUpMax, OneHit = oneHit, Threats = threats,
            ShotEvery = shot != null ? Math.Max(0f, shot.Tell) + 0.5f * (Math.Max(0f, shot.CooldownMin) + Math.Max(0f, shot.CooldownMax)) : 0f,
        };
    public static RangedPursuit RangedPursuitCost(in RangedPursuitIn i, CombatScriptParams P)
    {
        var r = new RangedPursuit();
        if (!PursuitInScope(i.Dist, i.Threats, P)) return r;
        if (!FastChaser(i.Chase, i.MyWalk, P) || i.RangeMax <= 0f || i.ShotEvery <= 1e-3f || i.OneHit <= 0) return r;   // a slower chaser (≤ FleeSlowerShare × my walk) or none (a turret): walked away from, no cost
        float gain = Math.Max(0f, i.MyWalk) * P.FleeRunShare - Math.Max(0f, i.Chase);
        float outIn = gain > 1e-3f ? Math.Max(0f, i.RangeMax - Math.Max(0f, i.Dist)) / gain : float.PositiveInfinity;
        float give = i.GiveUpMax > 0f ? Math.Min(i.GiveUpMax, P.FleeMaxSeconds) : P.FleeMaxSeconds;
        r.OutRuns = outIn <= give;
        r.Seconds = Math.Min(outIn, give);
        r.Shots = r.Seconds / i.ShotEvery;
        r.Hits = r.Shots * P.FleeShotHitShare;
        r.Damage = r.Hits * i.OneHit;
        return r;
    }
    // ④'s chaser: more than FleeSlowerShare × my walk (my slow conditions in); none (a turret, not in the record) is not one
    public static bool FastChaser(float chase, float myWalk, CombatScriptParams P) => chase > 0f && chase > P.FleeSlowerShare * Math.Max(0f, myWalk) + 1e-4f;
    // ④'s latch holds while it lasts, its chaser is still present/targeting/fast, and the 1v1 close scope still holds.
    public static bool PursuitHolds(bool latched, bool present, bool onMe, float chase, float myWalk, CombatScriptParams P, float dist = 0f, int threats = 1)
        => latched && present && onMe && FastChaser(chase, myWalk, P) && PursuitInScope(dist, threats, P);
    public static bool Pursued(in RangedPursuit c, int hp) => c.Damage > 0f && hp > 0 && c.Damage >= hp;
    public static string PursuitText(in RangedPursuit c, int oneHit, int hp, CombatScriptParams P)
        => $"달아나는 {c.Seconds:F1}초({(c.OutRuns ? "사거리 밖으로" : "추격 포기까지")}) 탄 {c.Shots:F1}발 × 맞음 {P.FleeShotHitShare:0.##} × 한 대 {oneHit} = {c.Damage:F0} ≥ 체력 {hp}";

    // ---- which Released a combat skill's end sends (from its Cleanup). none: the hook's own restart, an outside stop it
    // will restart (not the host's), a first exception (restarted) — the fight goes on.
    public static bool EndEvent(CombatEndCause cause, bool released, bool escaped, bool fleeing, bool allKilled, out CombatReleaseWhy why)
    {
        why = CombatReleaseWhy.Dropped;
        switch (cause)
        {
            case CombatEndCause.HookRestart: return false;
            case CombatEndCause.OutsideStop:
            case CombatEndCause.Exception: if (!released) return false; why = CombatReleaseWhy.Dropped; return true;
            case CombatEndCause.Down: why = CombatReleaseWhy.Down; return true;
            case CombatEndCause.Released: why = escaped ? CombatReleaseWhy.Escaped : CombatReleaseWhy.Dropped; return true;
            case CombatEndCause.SwitchOff: why = CombatReleaseWhy.Dropped; return true;
            case CombatEndCause.ModeEnded: why = fleeing || escaped ? CombatReleaseWhy.Escaped : allKilled ? CombatReleaseWhy.AllKilled : CombatReleaseWhy.ModeEnded; return true;
        }
        return false;
    }

    // ---- the hook's sweep (design 9.6-7): an episode still open while no combat skill of ours runs and the fight is over for
    // the script — released by the hook (the restart limit), the combat mode ended or a new one began (the skill was cleared
    // without its Cleanup: AIBody.Reset), or the hook failed. The skill's own end goes through its Cleanup instead.
    public static bool SweepDue(bool open, bool skillRunning, bool fightOn, bool sameFight, bool released, bool escaped, bool fleeing, bool allKilled, out CombatReleaseWhy why)
    {
        why = CombatReleaseWhy.Dropped;
        if (!open || skillRunning) return false;
        if (released) { why = escaped ? CombatReleaseWhy.Escaped : CombatReleaseWhy.Dropped; return true; }
        if (!fightOn || !sameFight) { why = fleeing || escaped ? CombatReleaseWhy.Escaped : allKilled ? CombatReleaseWhy.AllKilled : CombatReleaseWhy.ModeEnded; return true; }
        return false;
    }

    // ==== 실기 뒤 고침 (measure-2a-result 9-1..5) =================================================================================
    // A. ONE judgement: PlanFlight is where a flight's place is found — called where the leave is decided (the engage at the
    //    takeover, the skill's Leave during a fight) and its plan handed to the body (CombatScriptState.FleePlanned), whose first
    //    plan is that one. No plan → 'cannot flee' ① already there (the engage sees cannotFlee=1, nothing is taken to run).
    // B. In contact (the chaser within its zone or FleeContactTiles): the first ContactSteps steps (from the zone) may be inside a zone while
    //    each goes AWAY from the nearest enemy (≥ AwayStepMin farther than the step before) — a back-step, never past it; beyond
    //    them the zone shuts as before. The body walks that back-step straight first (BackIdx), then the navigator.
    //    Unseen tiles on the retreat point's way (AITunnel.Plan walk-only: "아직 못 본 곳을 지나야 함") do not by themselves make
    //    fleeing impossible: the next candidate is a leg over KNOWN tiles toward the retreat point (Toward, FleeTowardSteps, at
    //    least FleeTowardMinGain nearer; planned again on arrival — the walk sees more on the way).
    // C. A chaser that is not slower (chase > FleeSlowerShare × my walk, or unknown, or ranged): the retreat point first
    //    (its way, else Toward), the open tile away only when neither exists. A slower one: the retreat way, the open tile, Toward.
    public const float AwayStepMin = 0.2f;
    public const int ExitProbeCap = 512;

    private sealed class FleeScratch
    {
        public readonly Dictionary<(int x, int y), int> ReachDist = new Dictionary<(int x, int y), int>(256);
        public readonly Dictionary<(int x, int y), (int x, int y)> ReachParent = new Dictionary<(int x, int y), (int x, int y)>(256);
        public readonly Queue<(int x, int y)> Queue = new Queue<(int x, int y)>(256);
        public readonly HashSet<(int x, int y)> ExitReachable = new HashSet<(int x, int y)>();
        public readonly HashSet<(int x, int y)> OuterVisited = new HashSet<(int x, int y)>();
        public readonly HashSet<(int x, int y)> OuterClear = new HashSet<(int x, int y)>();
        public readonly HashSet<(int x, int y)> DeadEnd = new HashSet<(int x, int y)>();
        public readonly List<(float minClear, float score, List<(int x, int y)> way)> Gaps
            = new List<(float, float, List<(int, int)>)>();
        public readonly Queue<(int x, int y)> OuterQueue = new Queue<(int x, int y)>(256);
        public readonly List<string> Notes = new List<string>(8);
    }

    [ThreadStatic]
    private static FleeScratch _scratch;

    public static bool InContact(float dist, float zone, CombatScriptParams P) => dist >= 0f && dist <= Math.Max(zone, P.FleeContactTiles);

    static float NearestFoe(float x, float y, IList<KeepAwayFoe> foes)
    {
        float near = float.MaxValue;
        if (foes != null)
            for (int i = 0; i < foes.Count; i++)
                near = Math.Min(near, Dist(x, y, foes[i].x, foes[i].y));
        return near;
    }
    // 검수 F1: the steps a contact start may take inside a zone — enough to leave the deepest zone it stands in along a DIAGONAL
    // staircase (a 4-way walk needs √2 × the straight distance), plus one; at least FleeContactSteps, at most FleeContactStepsMax.
    // The live Caveling (zone 2.9 + pad 0.5 = 3.4) at 0.2 tiles: ceil(3.2 × 1.415) + 1 = 6.
    public static int ContactSteps((int x, int y) start, IList<KeepAwayFoe> foes, bool contact, CombatScriptParams P)
    {
        if (!contact || foes == null) return 0;
        int need = P.FleeContactSteps;
        for (int i = 0; i < foes.Count; i++)
        {
            var f = foes[i];
            float depth = f.r - Dist(start.x, start.y, f.x, f.y);
            if (depth > 0f) need = Math.Max(need, (int)Math.Ceiling(depth * 1.415f) + 1);
        }
        return Math.Min(need, P.FleeContactStepsMax);
    }
    // a step from `from` to `to` that is the k-th of a walk (1 = the first): allowed in a zone only in contact, within the first
    // contactSteps (0: not in contact — AICombatFlee.ContactSteps), and going away from the nearest enemy
    public static bool StepOk((int x, int y) from, (int x, int y) to, int k, IList<KeepAwayFoe> foes, int contactSteps)
    {
        if (!AIKeepAwayPick.InZone(to.x, to.y, foes)) return true;
        return k <= contactSteps && NearestFoe(to.x, to.y, foes) >= NearestFoe(from.x, from.y, foes) + AwayStepMin;
    }
    // the tiles a walk reaches over open tiles in maxSteps with StepOk -> steps (and the BFS parents)
    public static Dictionary<(int x, int y), int> Reach((int x, int y) start, Func<int, int, bool> open, IList<KeepAwayFoe> foes, int contactSteps, int maxSteps,
        out Dictionary<(int x, int y), (int x, int y)> parent)
    {
        var dist = new Dictionary<(int x, int y), int>();
        parent = new Dictionary<(int x, int y), (int x, int y)>();
        var q = new Queue<(int x, int y)>();
        ReachInto(start, open, foes, contactSteps, maxSteps, dist, parent, q);
        return dist;
    }
    static void ReachInto(
        (int x, int y) start, Func<int, int, bool> open, IList<KeepAwayFoe> foes, int contactSteps, int maxSteps,
        Dictionary<(int x, int y), int> dist, Dictionary<(int x, int y), (int x, int y)> parent, Queue<(int x, int y)> q)
    {
        dist.Clear();
        parent.Clear();
        q.Clear();
        dist[start] = 0;
        q.Enqueue(start);
        while (q.Count > 0)
        {
            var p = q.Dequeue();
            int s = dist[p];
            if (s >= maxSteps) continue;
            for (int d = 0; d < EmergencyDirs.Length; d++)
            {
                var n = (x: p.x + EmergencyDirs[d].dx, y: p.y + EmergencyDirs[d].dy);
                if (dist.ContainsKey(n) || open == null || !open(n.x, n.y) || !StepOk(p, n, s + 1, foes, contactSteps)) continue;
                dist[n] = s + 1;
                parent[n] = p;
                q.Enqueue(n);
            }
        }
    }

    // the way (start first) enters a zone where StepOk does not allow it, within its first FleeZoneLookTiles tiles
    public static bool WayCrosses(IList<(int x, int y)> way, IList<KeepAwayFoe> foes, int contactSteps, CombatScriptParams P)
    {
        if (way == null) return false;
        for (int k = 1; k < way.Count && k <= P.FleeZoneLookTiles; k++) if (!StepOk(way[k - 1], way[k], k, foes, contactSteps)) return true;
        return false;
    }

    // Checks whether the destination (when within look horizon) or remaining live path tiles are invaded by current enemy zones or hazards.
    public static bool RemainingWayBlocked(
        (int x, int y) start,
        IList<(int x, int y)> remainingFromStart,
        (int x, int y) dest,
        IList<KeepAwayFoe> foes, CombatScriptParams P,
        bool destWithinLook = true,
        Func<int, int, bool> hazard = null)
    {
        bool hasFoes = foes != null && foes.Count > 0;
        if (!hasFoes && hazard == null) return false;
        if (hasFoes && destWithinLook && AIKeepAwayPick.InZone(dest.x, dest.y, foes)) return true;
        if (hazard != null && destWithinLook && hazard(dest.x, dest.y)) return true;
        if (remainingFromStart == null || remainingFromStart.Count < 2) return false;
        if (hasFoes)
        {
            bool inContact = AIKeepAwayPick.InZone(start.x, start.y, foes)
                || NearestFoe(start.x, start.y, foes) <= P.FleeContactTiles;
            int contactSteps = ContactSteps(start, foes, inContact, P);
            if (WayCrosses(remainingFromStart, foes, contactSteps, P)) return true;
        }
        if (hazard != null)
        {
            for (int k = 1; k < remainingFromStart.Count && k <= P.FleeZoneLookTiles; k++)
                if (hazard(remainingFromStart[k].x, remainingFromStart[k].y)) return true;
        }
        return false;
    }

    public static CombatFlightPlan PlanFlight(in CombatFlightIn i, CombatScriptParams P)
    {
        var r = PlanFlightCore(i, P, avoidHazard: i.Hazard != null, out bool hazardRejected);
        r.HazardRejected = hazardRejected;
        if (r.Ok || i.Hazard == null || !hazardRejected || i.NoHazardFallback) return r;
        var fb = PlanFlightCore(i, P, avoidHazard: false, out _);
        if (fb.Ok) fb.ThroughHazard = true;
        return fb;
    }

    static CombatFlightPlan PlanFlightCore(in CombatFlightIn i, CombatScriptParams P, bool avoidHazard, out bool hazardRejected)
    {
        var a = i;
        bool rejected = false;
        if (avoidHazard && a.Hazard != null)
        {
            var baseOpen = a.Open;
            var hz = a.Hazard;
            if (baseOpen != null)
            {
                a.Open = (x, y) =>
                {
                    if (!baseOpen(x, y)) return false;
                    if (hz(x, y)) { rejected = true; return false; }
                    return true;
                };
            }
            a.Hazard = (x, y) =>
            {
                if (hz(x, y)) { rejected = true; return true; }
                return false;
            };
        }
        else
        {
            a.Hazard = null;
        }
        var r = new CombatFlightPlan { Contact = InContact(a.ChaserDist, a.ChaserZone, P), HasRetreat = a.HasRetreat, RetreatTile = a.RetreatTile };
        r.ContactSteps = ContactSteps(a.Start, a.Foes, r.Contact, P);
        var scratch = _scratch ?? (_scratch = new FleeScratch());
        var notes = scratch.Notes;
        notes.Clear();
        int maxSteps = Math.Max(P.FleeTowardSteps, AIKeepAwayPick.MaxSteps);
        ReachInto(a.Start, a.Open, a.Foes, r.ContactSteps, maxSteps, scratch.ReachDist, scratch.ReachParent, scratch.Queue);
        HashSet<(int x, int y)> exitReachable = a.RequireExit ? ComputeExitReachable(a, P, maxSteps, scratch) : null;
        bool done = false;
        var order = a.PreferRetreat ? new[] { 0, 1, 2 } : new[] { 0, 2, 1 };   // 0 the retreat way, 1 toward it over known tiles, 2 the open tile away
        foreach (int c in order)
        {
            done = c == 0 ? TryRetreat(a, P, r, notes)
                : c == 1 ? TryToward(a, P, r, notes, scratch.ReachDist, scratch.ReachParent, exitReachable)
                : TryAway(a, P, r, notes, scratch.ReachDist, scratch.ReachParent, exitReachable);
            if (done) break;
        }
        // 2nd-tier emergency gap escape & boss staged 1-step separation share one emergency reach BFS.
        if (!done && !a.RetreatOnly && a.Open != null && a.Foes != null && (a.Foes.Count >= 2 || (a.AllowStagedFallback && a.Foes.Count >= 1)))
        {
            int emergMax = a.Foes.Count >= 2 && a.AwayWide ? P.FleeTowardSteps : AIKeepAwayPick.MaxSteps;
            BuildEmergencyReach(in a, emergMax, out var emergSteps, out var emergClear, out var emergParent);
            if (a.Foes.Count >= 2)
                done = TryEmergencyGap(a, P, r, notes, scratch, emergSteps, emergClear, emergParent);
            if (!done && a.AllowStagedFallback && a.Foes.Count >= 1)
                done = TryBossStagedStepFallback(a, P, r, notes, emergSteps, emergClear, emergParent);
        }
        hazardRejected = rejected;
        r.Tried = string.Join(" · ", notes);
        if (!done) { r.Ok = false; r.Kind = CombatFlightKind.None; r.Why = r.Tried == "" ? "빠질 곳 없음" : r.Tried; return r; }
        r.Ok = true;
        // B: the back-step — the first tile of the way out of every zone within the contact steps (else the last of them);
        // skipped for FollowWay emergency gap plans which walk Way step-by-step.
        if (!r.FollowWay && r.BackIdx <= 0)
        {
            r.BackIdx = 0;
            if (r.Contact && r.Way != null && r.Way.Count > 1)
            {
                int lim = Math.Min(r.ContactSteps, r.Way.Count - 1);
                for (int k = 1; k <= lim; k++) { r.BackIdx = k; if (!AIKeepAwayPick.InZone(r.Way[k].x, r.Way[k].y, a.Foes)) break; }
            }
        }
        return r;
    }

    // 모드성능 S3 (설계 4-2 2, Q4 (a)): the flight's plan with the retreat way read from the home distance map (AIHomePath) instead
    // of a whole walk search to the retreat point in this frame.
    //   Ready       its first leg (the start not in it, as the plan path) — the same cost as the whole search's way
    //   Unreachable the map is complete and no open known way reaches the retreat point from here (why)
    //   Wait        the map is not ready for this tile (building, repairing, the point moved, a leg tile shut now): the plan
    //               goes on without the retreat way — the leg toward it over known tiles / the open tile away (4-2 2 (b)), and
    //               HomeWait says the retreat row waits. Only when neither gives a leg, exact() runs the old whole search here
    //               (the decision as before: the retreat way was the only leg; the time as before: PLAN-SYNC)
    public enum HomeWayKind { Ready, Unreachable, Wait }
    // 검수 3 M4: pending (null: never) — after exact(), true when its search is not done yet (the combat lane goes on with it): a plan
    // with no leg then is Pending, a short wait, not 'cannot flee'
    public static CombatFlightPlan PlanFlightHome(CombatFlightIn fi, CombatScriptParams P, HomeWayKind home, IList<(int x, int y)> way, string why,
        Func<(IList<(int x, int y)> way, string fail)> exact, out bool usedExact, Func<bool> pending = null)
    {
        usedExact = false;
        fi.RetreatWay = home == HomeWayKind.Ready ? way : null;
        fi.RetreatFail = home == HomeWayKind.Ready ? null : why;
        var r = PlanFlight(fi, P);
        if (home != HomeWayKind.Wait) return r;
        if (!r.Ok && exact != null)
        {
            var e = exact();
            fi.RetreatWay = e.way; fi.RetreatFail = e.fail;
            r = PlanFlight(fi, P);
            usedExact = true;
            if (!r.Ok && pending != null && pending()) r.Pending = true;
            return r;
        }
        r.HomeWait = !fi.AwayOnly && fi.HasRetreat;
        return r;
    }

    static int HomeStartCostOf(in CombatFlightIn a)
    {
        if (a.HomeDist == null) return -1;
        if (a.HomeStartCost > 0 && a.HomeStartCost < AIHomeMap.None) return a.HomeStartCost;
        int d = a.HomeDist(a.Start.x, a.Start.y);
        return d >= 0 && d < AIHomeMap.None ? d : -1;
    }

    // Finds all non-zone tiles in reachDist that have a monotone exit path to a tile with NearestFoe >= FleeClearTiles.
    static HashSet<(int x, int y)> ComputeExitReachable(in CombatFlightIn a, CombatScriptParams P, int maxSteps, FleeScratch scratch)
    {
        var reachDist = scratch.ReachDist;
        scratch.ExitReachable.Clear();
        scratch.Queue.Clear();
        scratch.OuterVisited.Clear();
        scratch.OuterClear.Clear();
        scratch.OuterQueue.Clear();

        foreach (var kv in reachDist)
        {
            var t = kv.Key;
            int s = kv.Value;
            if (s <= 0 || AIKeepAwayPick.InZone(t.x, t.y, a.Foes)) continue;
            if (NearestFoe(t.x, t.y, a.Foes) >= P.FleeClearTiles)
            {
                if (scratch.ExitReachable.Add(t)) scratch.Queue.Enqueue(t);
            }
            else if (s == maxSteps && a.Open != null)
            {
                for (int d = 0; d < EmergencyDirs.Length; d++)
                {
                    if (scratch.OuterVisited.Count >= ExitProbeCap) break;
                    var n = (t.x + EmergencyDirs[d].dx, t.y + EmergencyDirs[d].dy);
                    if (reachDist.ContainsKey(n) || !a.Open(n.Item1, n.Item2) || AIKeepAwayPick.InZone(n.Item1, n.Item2, a.Foes)) continue;
                    if (scratch.OuterVisited.Add(n)) scratch.OuterQueue.Enqueue(n);
                }
            }
        }

        // Expand beyond reach boundary over open non-zone tiles to check true FleeClearTiles reachability.
        while (scratch.OuterQueue.Count > 0)
        {
            var w = scratch.OuterQueue.Dequeue();
            if (NearestFoe(w.x, w.y, a.Foes) >= P.FleeClearTiles)
                scratch.OuterClear.Add(w);
            for (int d = 0; d < EmergencyDirs.Length; d++)
            {
                if (scratch.OuterVisited.Count >= ExitProbeCap) break;
                var n = (w.x + EmergencyDirs[d].dx, w.y + EmergencyDirs[d].dy);
                if (reachDist.ContainsKey(n) || scratch.OuterVisited.Contains(n)) continue;
                if (!a.Open(n.Item1, n.Item2) || AIKeepAwayPick.InZone(n.Item1, n.Item2, a.Foes)) continue;
                scratch.OuterVisited.Add(n);
                scratch.OuterQueue.Enqueue(n);
            }
        }

        // Propagate clear status back through the outer connected components to boundary reach tiles.
        if (scratch.OuterClear.Count > 0)
        {
            scratch.OuterQueue.Clear();
            foreach (var c in scratch.OuterClear) scratch.OuterQueue.Enqueue(c);
            while (scratch.OuterQueue.Count > 0)
            {
                var w = scratch.OuterQueue.Dequeue();
                for (int d = 0; d < EmergencyDirs.Length; d++)
                {
                    var n = (w.x + EmergencyDirs[d].dx, w.y + EmergencyDirs[d].dy);
                    if (scratch.OuterVisited.Contains(n) && scratch.OuterClear.Add(n))
                        scratch.OuterQueue.Enqueue(n);
                }
            }
            foreach (var kv in reachDist)
            {
                if (kv.Value != maxSteps || AIKeepAwayPick.InZone(kv.Key.x, kv.Key.y, a.Foes)) continue;
                for (int d = 0; d < EmergencyDirs.Length; d++)
                {
                    var n = (kv.Key.x + EmergencyDirs[d].dx, kv.Key.y + EmergencyDirs[d].dy);
                    if (scratch.OuterClear.Contains(n))
                    {
                        if (scratch.ExitReachable.Add(kv.Key)) scratch.Queue.Enqueue(kv.Key);
                        break;
                    }
                }
            }
        }

        // Reverse-propagate within reach along non-increasing step distances so dead corners are not seeded.
        while (scratch.Queue.Count > 0)
        {
            var v = scratch.Queue.Dequeue();
            int dv = reachDist[v];
            for (int d = 0; d < EmergencyDirs.Length; d++)
            {
                var u = (x: v.x + EmergencyDirs[d].dx, y: v.y + EmergencyDirs[d].dy);
                if (reachDist.TryGetValue(u, out int du) && du > 0 && du <= dv
                    && !AIKeepAwayPick.InZone(u.x, u.y, a.Foes) && scratch.ExitReachable.Add(u))
                {
                    scratch.Queue.Enqueue(u);
                }
            }
        }
        return scratch.ExitReachable;
    }

    // Verifies that an emergency gap exit tile can continue through open non-zone tiles to NearestFoe >= FleeClearTiles.
    // Caches verified enclosed dead-end components in scratch.DeadEnd so subsequent candidates skip them in O(1).
    static bool HasExitContinuationFrom((int x, int y) tile, (int x, int y) parentTile, in CombatFlightIn a, CombatScriptParams P, FleeScratch scratch)
    {
        if (a.Open == null || scratch.DeadEnd.Contains(tile)) return false;
        scratch.OuterVisited.Clear();
        scratch.OuterQueue.Clear();
        scratch.OuterVisited.Add(tile);
        scratch.OuterQueue.Enqueue(tile);
        bool hitParOrStart = false;
        bool hitCap = false;
        while (scratch.OuterQueue.Count > 0)
        {
            var p = scratch.OuterQueue.Dequeue();
            if (!p.Equals(tile) && NearestFoe(p.x, p.y, a.Foes) >= P.FleeClearTiles) return true;
            for (int d = 0; d < EmergencyDirs.Length; d++)
            {
                if (scratch.OuterVisited.Count >= ExitProbeCap) { hitCap = true; break; }
                var n = (x: p.x + EmergencyDirs[d].dx, y: p.y + EmergencyDirs[d].dy);
                if (scratch.OuterVisited.Contains(n) || scratch.DeadEnd.Contains(n)) continue;
                if (n.Equals(parentTile) || n.Equals(a.Start))
                {
                    if (a.Open(n.x, n.y) && !AIKeepAwayPick.InZone(n.x, n.y, a.Foes)) hitParOrStart = true;
                    continue;
                }
                if (!a.Open(n.x, n.y) || AIKeepAwayPick.InZone(n.x, n.y, a.Foes)) continue;
                scratch.OuterVisited.Add(n);
                scratch.OuterQueue.Enqueue(n);
            }
        }
        if (!hitCap)
        {
            bool globalDead = !hitParOrStart;
            if (hitParOrStart)
            {
                // Expand through parentTile/Start as well; if the entire connected component still has no clear tile, cache it all.
                bool anyClear = false;
                if (a.Open(parentTile.x, parentTile.y) && !AIKeepAwayPick.InZone(parentTile.x, parentTile.y, a.Foes) && scratch.OuterVisited.Add(parentTile))
                    scratch.OuterQueue.Enqueue(parentTile);
                if (a.Open(a.Start.x, a.Start.y) && !AIKeepAwayPick.InZone(a.Start.x, a.Start.y, a.Foes) && scratch.OuterVisited.Add(a.Start))
                    scratch.OuterQueue.Enqueue(a.Start);
                while (scratch.OuterQueue.Count > 0)
                {
                    var p = scratch.OuterQueue.Dequeue();
                    if (NearestFoe(p.x, p.y, a.Foes) >= P.FleeClearTiles) { anyClear = true; break; }
                    for (int d = 0; d < EmergencyDirs.Length; d++)
                    {
                        if (scratch.OuterVisited.Count >= ExitProbeCap) { hitCap = true; break; }
                        var n = (x: p.x + EmergencyDirs[d].dx, y: p.y + EmergencyDirs[d].dy);
                        if (scratch.OuterVisited.Contains(n) || scratch.DeadEnd.Contains(n)) continue;
                        if (!a.Open(n.x, n.y) || AIKeepAwayPick.InZone(n.x, n.y, a.Foes)) continue;
                        scratch.OuterVisited.Add(n);
                        scratch.OuterQueue.Enqueue(n);
                    }
                    if (hitCap) break;
                }
                globalDead = !anyClear && !hitCap;
            }
            if (globalDead)
                foreach (var v in scratch.OuterVisited) scratch.DeadEnd.Add(v);
        }
        return false;
    }

    static bool TryRetreat(CombatFlightIn a, CombatScriptParams P, CombatFlightPlan r, List<string> notes)
    {
        if (a.AwayOnly || !a.HasRetreat) return false;
        string label = a.RetreatLabel ?? "물러날 곳";
        if (Dist(a.Start.x, a.Start.y, a.RetreatTile.x, a.RetreatTile.y) <= 2f) { notes.Add($"{label}에 이미 있음"); return false; }
        if (a.RetreatWay == null || a.RetreatWay.Count == 0) { notes.Add($"{label}: {(string.IsNullOrEmpty(a.RetreatFail) ? "열린 길 없음" : a.RetreatFail)}"); return false; }
        var path = new List<(int x, int y)>();
        foreach (var t in a.RetreatWay) if (path.Count > 0 || !t.Equals(a.Start)) path.Add(t);   // the planner's way may begin on my own tile
        if (path.Count == 0) { notes.Add($"{label}에 이미 있음"); return false; }
        int leg = Math.Min(P.FleeLegTiles, path.Count);
        var way = new List<(int x, int y)> { a.Start };
        for (int k = 0; k < leg; k++) way.Add(path[k]);
        if (WayCrosses(way, a.Foes, r.ContactSteps, P)) { notes.Add($"{label} 가는 길이 적 구역을 지남"); return false; }
        if (a.Hazard != null)
        {
            for (int k = 1; k < way.Count; k++)
                if (a.Hazard(way[k].x, way[k].y)) { notes.Add($"{label} 가는 길이 지속 피해·위험 바닥을 지남"); return false; }
        }
        if (a.RequireExit && AIKeepAwayPick.InZone(path[leg - 1].x, path[leg - 1].y, a.Foes)) { notes.Add($"{label} 목적지가 적 구역 안"); return false; }
        if (NearerCharger(a, way, P)) { notes.Add($"{label} 가는 길이 돌진하는 적에게 다가감"); return false; }   // flee 고침 (c)
        // 2a 실기 2: the retreat point's leg is the LAST one (a way longer than FleeLegTiles is cut there, still final): no further
        // legs on toward the base / facilities (live b3 ran on from (-31,58) to (-28,34) beside the facilities)
        r.Kind = CombatFlightKind.Retreat; r.Way = way; r.Dest = path[leg - 1]; r.Final = true; r.Label = label + (leg == path.Count ? "" : $" 쪽 {leg}칸(마지막 다리)");
        return true;
    }

    static bool TryToward(CombatFlightIn a, CombatScriptParams P, CombatFlightPlan r, List<string> notes, Dictionary<(int x, int y), int> reach, Dictionary<(int x, int y), (int x, int y)> parent, HashSet<(int x, int y)> exitReachable)
    {
        if (a.AwayOnly || !a.HasRetreat) return false;
        string label = a.RetreatLabel ?? "물러날 곳";
        float d0 = Dist(a.Start.x, a.Start.y, a.RetreatTile.x, a.RetreatTile.y);
        if (d0 <= 2f) return false;
        int hd0 = HomeStartCostOf(a);
        float nearNow = a.Foes != null && a.Foes.Count > 0 ? NearestFoe(a.MeX, a.MeY, a.Foes) : float.MaxValue;
        float best = float.MinValue; (int x, int y) to = a.Start; bool ok = false; int cut = 0;
        foreach (var kv in reach)
        {
            float g;
            if (hd0 >= 0)
            {
                int hd = a.HomeDist(kv.Key.x, kv.Key.y);
                if (hd < 0 || hd >= AIHomeMap.None) continue;
                g = hd0 - hd;
            }
            else g = d0 - Dist(kv.Key.x, kv.Key.y, a.RetreatTile.x, a.RetreatTile.y);
            if (g < P.FleeTowardMinGain || AIKeepAwayPick.InZone(kv.Key.x, kv.Key.y, a.Foes)) continue;   // B: a leg never ends inside a zone
            if (a.RequireExit)
            {
                float near = NearestFoe(kv.Key.x, kv.Key.y, a.Foes);
                if (near < P.FleeClearTiles)
                {
                    if (near < P.FleeMinTiles || near - nearNow < P.FleeTowardMinGain) continue;
                    if (exitReachable == null || !exitReachable.Contains(kv.Key)) continue;
                }
            }
            float score = g - 0.1f * kv.Value;
            if (score <= best) continue;
            if (a.HasCharger && NearerCharger(a, AIKeepAwayPick.PathTo(a.Start, kv.Key, parent), P)) { cut++; continue; }   // flee 고침 (c)
            best = score; to = kv.Key; ok = true;
        }
        if (!ok) { notes.Add(cut > 0 ? $"{label} 쪽 아는 칸은 모두 돌진하는 적에게 다가감" : $"{label} 쪽으로 {P.FleeTowardMinGain:F0}칸 넘게 다가갈 아는 칸 없음"); return false; }
        var way = AIKeepAwayPick.PathTo(a.Start, to, parent);
        if (way == null || way.Count < 2) { notes.Add($"{label} 쪽 길을 못 이음"); return false; }
        r.Kind = CombatFlightKind.Toward; r.Way = way; r.Dest = to; r.Final = false; r.Label = label + " 쪽(아는 칸까지)";
        return true;
    }

    static bool TryAway(CombatFlightIn a, CombatScriptParams P, CombatFlightPlan r, List<string> notes, Dictionary<(int x, int y), int> reach, Dictionary<(int x, int y), (int x, int y)> parent, HashSet<(int x, int y)> exitReachable)
    {
        if (a.RetreatOnly) return false;
        if (a.Foes == null || a.Foes.Count == 0) { notes.Add("피할 적이 안 보임"); return false; }
        float nearNow = NearestFoe(a.MeX, a.MeY, a.Foes);
        float best = float.MinValue, bestNear = 0f, cap = AwayCap(P); (int x, int y) to = a.Start; bool ok = false; int cut = 0;
        if (nearNow >= cap) { notes.Add(AIKeepAwayPick.NoTileReason); return false; }
        foreach (var kv in reach)
        {
            if (kv.Value <= 0) continue;
            if (kv.Value > (a.AwayWide ? P.FleeTowardSteps : AIKeepAwayPick.MaxSteps) || AIKeepAwayPick.InZone(kv.Key.x, kv.Key.y, a.Foes)) continue;   // the old pick's reach (wide: the dead end's try); B: not a tile still inside a zone
            if (a.HasAvoid && Dist(kv.Key.x, kv.Key.y, a.AvoidTile.x, a.AvoidTile.y) < Dist(a.Start.x, a.Start.y, a.AvoidTile.x, a.AvoidTile.y) - 0.5f) continue;   // 2a 실기 2: never toward the base side
            float near = NearestFoe(kv.Key.x, kv.Key.y, a.Foes);
            if (near - nearNow <= AIKeepAwayPick.MinGain) continue;
            if (a.RequireExit)
            {
                if (near < P.FleeClearTiles)
                {
                    if (near < P.FleeMinTiles || near - nearNow < P.FleeTowardMinGain) continue;
                    if (exitReachable == null || !exitReachable.Contains(kv.Key)) continue;
                }
            }
            float score = Math.Min(near, cap) - 0.1f * kv.Value;   // flee 고침 (a): the cap is past the escape distance
            if (a.Visited != null) score += a.Visited(kv.Key.x, kv.Key.y) ? 0.75f : -0.25f;
            if (a.BossContext) score -= DirectionalCrowdPenalty(in a, kv.Key.x, kv.Key.y);
            if (a.HasAnchorDir)
            {
                float dx = kv.Key.x - a.Start.x, dy = kv.Key.y - a.Start.y;
                float dl = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dl > 1e-5f) score += ((dx / dl) * a.AnchorDirX + (dy / dl) * a.AnchorDirY) * (a.AnchorDirWeight > 0f ? a.AnchorDirWeight : DefaultAnchorDirWeight);
            }
            if (score <= best) continue;
            if (a.HasCharger && NearerCharger(a, AIKeepAwayPick.PathTo(a.Start, kv.Key, parent), P)) { cut++; continue; }   // flee 고침 (c)
            best = score; bestNear = near; to = kv.Key; ok = true;
        }
        if (!ok || bestNear - nearNow <= AIKeepAwayPick.MinGain) { notes.Add(AIKeepAwayPick.NoTileReason + (cut > 0 ? $"; 돌진하는 적에게 다가가는 길 {cut}개 뺌" : "") + (InContact(a.ChaserDist, a.ChaserZone, P) ? $"; 붙어 있어 처음 {r.ContactSteps}걸음은 물러나는 칸만 허용" : "")); return false; }
        var way = AIKeepAwayPick.PathTo(a.Start, to, parent);
        if (way == null || way.Count < 2) { notes.Add(AIKeepAwayPick.NoTileReason); return false; }
        r.Kind = CombatFlightKind.Away; r.Way = way; r.Dest = to; r.Final = true; r.Label = "적 반대쪽 열린 칸";
        return true;
    }

    // flee 고침 (a) (2026-11-20, live-2d1a-5 rest: 7 flights stood at 9.0~9.7 tiles and re-planned to '더 멀어질 열린 칸 없음' → ①):
    // the open tile away is scored up to this far from the nearest enemy. It was FleeAwayTiles + 1 (9), short of the escape
    // distance FleeClearTiles (10) — a body standing 9.x tiles off had its own tile best and no gain. Now 1 tile past whichever is
    // larger (11), so a re-plan inside 10 tiles finds the tile past the escape line and the flight's ends (arrival / 10 tiles for 2 s)
    // can come
    public static float AwayCap(CombatScriptParams P) => Math.Max(P.FleeAwayTiles, P.FleeClearTiles) + 1f;

    // flee 고침 (c) (live-2d1a-5 low2: at 9.2 tiles the re-target walked 13 tiles back to the south wall the brute stood at, hit
    // there 29→4): a leg comes nearer to the charging beast — its nearest point (from where my body stands, then tile to tile as
    // the way runs) is more than FleeChargerNearTol nearer to it than my body now. Only with HasCharger (any other enemy: false)
    public static bool NearerCharger(in CombatFlightIn a, IList<(int x, int y)> way, CombatScriptParams P)
        => a.HasCharger && NearerFrom(a.MeX, a.MeY, a.ChargerX, a.ChargerY, way, 1, P);
    // my body (meX, meY) → way[from] → … on: its nearest point to (cx, cy) is more than FleeChargerNearTol nearer than my body
    static bool NearerFrom(float meX, float meY, float cx, float cy, IList<(int x, int y)> way, int from, CombatScriptParams P)
    {
        if (way == null || from >= way.Count) return false;
        float lim = Dist(meX, meY, cx, cy) - P.FleeChargerNearTol;
        float px = meX, py = meY;
        for (int k = from; k < way.Count; k++)
        {
            if (DistToSeg(cx, cy, px, py, way[k].x, way[k].y) < lim) return true;
            px = way[k].x; py = way[k].y;
        }
        return false;
    }

    // 검수 5 중-2: a re-plan that failed anywhere in a flight (the arrival, a navigator failure, the rebuild after a dodge) —
    // escaped when nobody is within FleeClearTiles (or none in view), else 'cannot flee' ①. Past 11 tiles (AwayCap) a re-plan of
    // open tiles away always fails (its own tile scores the cap): this is where that flight ends
    public static Arrival OnReplanFail(bool stillNear) => stillNear ? Arrival.CannotFlee : Arrival.Escaped;

    // flee 고침 (b) (live-2d1a-5 rest1 #8 / rest4 #13: a leg toward the retreat point arrived with the chaser 11~13 tiles off, or
    // none in view, and its failed re-plan made ①): what an arrival does. An open tile away reached with nobody near ends at
    // once (as before); otherwise the next leg is planned; with no next leg the flight is ESCAPED when nobody is within
    // FleeClearTiles — whatever the leg was — and 'cannot flee' ① only while the chaser is still near
    public enum Arrival { Escaped, Replanned, CannotFlee }
    public static Arrival OnArrival(bool awayLeg, bool stillNear, Func<bool> replan)
    {
        if (awayLeg && !stillNear) return Arrival.Escaped;
        if (replan()) return Arrival.Replanned;
        return OnReplanFail(stillNear);
    }

    // A: the engage's call would take the fight to run away (the hook's flee = acts && !cannotFlee && !NoFlee): plan it now
    public static bool WouldFlee(in CombatCall call, bool acts, bool cannotFlee) => call.Decided && !call.Fight && acts && !cannotFlee && !call.NoFlee;

    // C: a failed re-plan of a flight to the open tiles away (a dead end) re-targets to the retreat point once in the flight —
    // not after the navigator failed too often (that is ① by itself)
    public static bool Retarget(bool awayOnly, bool retargeted, bool replansOut) => awayOnly && !retargeted && !replansOut;
    // 2a 실기 2 (live b4): the mirror — a dead end on the way to the retreat point (its leg / the leg toward it failed, a newly
    // seen object) tries the open tile away ONCE in a flight (wide: FleeTowardSteps) before ①
    public static bool AwayRetry(bool awayOnly, bool awayRetried, bool replansOut) => !awayOnly && !awayRetried && !replansOut;
    // 2a 실기 2: the retreat point is reached — its (final) leg arrived, or a leg toward it ended within FleeRetreatNearTiles of it
    public static bool RetreatReached(CombatFlightKind kind, bool final, float x, float y, (int x, int y) rt, bool hasRt, CombatScriptParams P)
        => kind == CombatFlightKind.Retreat && final || kind == CombatFlightKind.Toward && hasRt && Dist(x, y, rt.x, rt.y) <= P.FleeRetreatNearTiles;
    // 2a 실기 2 (user: "충분히 멀어지면 어그로 풀려서 안따라와"): the flight's goal is the aggro drop — no enemy in the sense has
    // targeted or hit me for FleeAggroOffSeconds (3 s: longer than the Caveling's target flicker, the hook's TargetHoldSeconds),
    // counted from the flight's start at the earliest. lastAt: the latest TargetsMeAt / HitMeAt over the enemies read.
    public static bool AggroOff(float now, float lastAt, float flightAt, CombatScriptParams P)
        => flightAt >= 0f && now - Math.Max(lastAt, flightAt) >= P.FleeAggroOffSeconds;

    // A: the plan made where the leave was decided is the body's first plan when it is of this fight and of this moment
    public static bool UsePlanned(CombatFlightPlan p, int fightN, float now) => p != null && p.Ok && p.FightN == fightN && now >= p.At && now - p.At <= PlannedSeconds;
    public const float PlannedSeconds = 0.5f;

    // D: how a flight ends when its stretch is released (the same mapping as the event's Why: Escaped / Down / the rest Dropped)
    public static CombatFlightEnd FlightEndFor(CombatReleaseWhy why) => why == CombatReleaseWhy.Escaped ? CombatFlightEnd.Escaped : why == CombatReleaseWhy.Down ? CombatFlightEnd.Down : CombatFlightEnd.Dropped;
    public static bool RoundFled(bool taken, CombatEpisode ep, int fightN)
        => taken && ep != null && ep.FightN == fightN && (ep.Fled || ep.FightFled);
    public static bool RoundEscaped(bool taken, CombatEpisode ep, int fightN)
        => taken && ep != null && ep.FightN == fightN && (ep.Escaped || ep.FightEscaped);
    public static int RoundFlights(CombatEpisode ep, int fightN)
        => ep != null && ep.FightN == fightN ? ep.Flights + ep.FightFlights : 0;
    public static bool StretchFled(bool taken, CombatEpisode ep, int fightN)
        => taken && ep != null && ep.FightN == fightN && (ep.Fled || ep.KeptFled);
    public static bool StretchEscaped(bool taken, CombatEpisode ep, int fightN)
        => taken && ep != null && ep.FightN == fightN && (ep.Escaped || ep.KeptEscaped);
    public static string FlightEndLine(CombatEpisode ep, CombatFlightEnd end, string why, float now, float x, float y, string from)
        => $"COMBAT-SCRIPT flee end fight=#{ep.FightN} outcome={end} why='{why}' after {(ep.FlightAt >= 0f ? now - ep.FlightAt : 0f):F1}s ran={Dist(x, y, ep.FlightX, ep.FlightY):F1} tiles fromTake={Dist(x, y, ep.TakeX, ep.TakeY):F1} plans={ep.FlightPlans} to='{ep.FlightTo}' from={from}";

    public const float EmergencyBodyClear = 1.5f;
    public const int EmergencyMaxInZoneStreak = 4;
    static readonly (int dx, int dy)[] EmergencyDirs = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    // Verifies that every remaining step way[k-1] -> way[k] obeys EmergencyStepOk and consecutive in-zone streak <= 4.
    public static bool ValidateEmergencyWay(IList<(int x, int y)> way, int startIdx, IList<KeepAwayFoe> foes)
    {
        if (way == null || way.Count < 2 || foes == null || foes.Count == 0) return false;
        int from = Math.Max(1, startIdx);
        if (from >= way.Count) return true;
        int streak = 0;
        for (int k = from; k < way.Count; k++)
        {
            var prev = way[k - 1];
            var cur = way[k];
            if (!EmergencyStepOk(prev, cur, foes, out _)) return false;
            if (AIKeepAwayPick.InZone(cur.x, cur.y, foes))
            {
                streak++;
                if (streak > EmergencyMaxInZoneStreak) return false;
            }
            else streak = 0;
        }
        return true;
    }

    // Shared emergency BFS enforcing EmergencyStepOk, consecutive in-zone streak <= 4, and lexicographical minClear/steps relaxation.
    static void BuildEmergencyReach(
        in CombatFlightIn a, int maxSteps,
        out Dictionary<(int x, int y), int> bestSteps,
        out Dictionary<(int x, int y), float> bestMinClear,
        out Dictionary<(int x, int y), (int x, int y)> parent)
    {
        bestSteps = new Dictionary<(int x, int y), int> { [a.Start] = 0 };
        bestMinClear = new Dictionary<(int x, int y), float> { [a.Start] = float.MaxValue };
        var bestInZoneStreak = new Dictionary<(int x, int y), int> { [a.Start] = 0 };
        parent = new Dictionary<(int x, int y), (int x, int y)>();
        var q = new Queue<(int x, int y)>();
        q.Enqueue(a.Start);

        while (q.Count > 0)
        {
            var p = q.Dequeue();
            int s = bestSteps[p];
            if (s >= maxSteps) continue;
            float curMinClear = bestMinClear[p];
            int curStreak = bestInZoneStreak[p];

            for (int d = 0; d < EmergencyDirs.Length; d++)
            {
                var n = (p.x + EmergencyDirs[d].dx, p.y + EmergencyDirs[d].dy);
                if (!a.Open(n.Item1, n.Item2)) continue;
                if (!EmergencyStepOk(p, n, a.Foes, out float stepClear)) continue;
                bool inZone = AIKeepAwayPick.InZone(n.Item1, n.Item2, a.Foes);
                int nextStreak = inZone ? curStreak + 1 : 0;
                if (nextStreak > EmergencyMaxInZoneStreak) continue;
                float nextMinClear = Math.Min(curMinClear, stepClear);
                int nextSteps = s + 1;

                if (bestSteps.TryGetValue(n, out int oldS))
                {
                    float oldClear = bestMinClear[n];
                    bool strictlyBetter = nextMinClear > oldClear + 1e-4f
                        || (Math.Abs(nextMinClear - oldClear) <= 1e-4f && nextSteps < oldS);
                    if (!strictlyBetter) continue;
                }
                bestSteps[n] = nextSteps;
                bestMinClear[n] = nextMinClear;
                bestInZoneStreak[n] = nextStreak;
                parent[n] = p;
                q.Enqueue(n);
            }
        }
    }

    // 2nd-tier emergency gap escape when strict 1st-tier routes fail.
    static bool TryEmergencyGap(
        CombatFlightIn a, CombatScriptParams P, CombatFlightPlan r, List<string> notes, FleeScratch scratch,
        Dictionary<(int x, int y), int> bestSteps,
        Dictionary<(int x, int y), float> bestMinClear,
        Dictionary<(int x, int y), (int x, int y)> parent)
    {
        if (a.Open == null || a.Foes == null || a.Foes.Count < 2) return false;
        float nearNow = NearestFoe(a.MeX, a.MeY, a.Foes);
        float cap = AwayCap(P);
        if (nearNow >= cap) return false;

        var gaps = scratch.Gaps;
        gaps.Clear();
        float bestScore = float.NegativeInfinity;
        scratch.DeadEnd.Clear();
        foreach (var kv in bestSteps)
        {
            if (kv.Value <= 0) continue;
            var t = kv.Key;
            if (AIKeepAwayPick.InZone(t.x, t.y, a.Foes)) continue;
            float near = NearestFoe(t.x, t.y, a.Foes);
            if (near - nearNow <= AIKeepAwayPick.MinGain) continue;
            if (a.HasAvoid && Dist(t.x, t.y, a.AvoidTile.x, a.AvoidTile.y) < Dist(a.Start.x, a.Start.y, a.AvoidTile.x, a.AvoidTile.y) - 0.5f) continue;

            int openNbrs = 0;
            for (int d = 0; d < EmergencyDirs.Length; d++)
                if (a.Open(t.x + EmergencyDirs[d].dx, t.y + EmergencyDirs[d].dy)) openNbrs++;
            if (openNbrs < 2) continue;
            if (a.RequireExit && near < P.FleeClearTiles)
            {
                if (near < P.FleeMinTiles || near - nearNow < P.FleeTowardMinGain) continue;
                var par = parent.TryGetValue(t, out var pt) ? pt : a.Start;
                if (!HasExitContinuationFrom(t, par, a, P, scratch)) continue;
            }

            float minClear = bestMinClear[t];
            if (minClear == float.MaxValue) minClear = near;
            float score = minClear * 3.0f + Math.Min(near, cap) - 0.15f * kv.Value;
            if (a.Visited != null) score += a.Visited(t.x, t.y) ? 0.75f : -0.25f;
            if (a.BossContext) score -= DirectionalCrowdPenalty(in a, t.x, t.y);
            if (a.HasAnchorDir)
            {
                float dx = t.x - a.Start.x, dy = t.y - a.Start.y;
                float dl = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dl > 1e-5f) score += ((dx / dl) * a.AnchorDirX + (dy / dl) * a.AnchorDirY) * (a.AnchorDirWeight > 0f ? a.AnchorDirWeight : DefaultAnchorDirWeight);
            }
            if (!a.BossContext && score <= bestScore) continue;

            var candWay = AIKeepAwayPick.PathTo(a.Start, t, parent);
            if (candWay == null || candWay.Count < 2) continue;
            if (!ValidateEmergencyWay(candWay, 1, a.Foes)) continue;
            if (a.HasCharger && NearerCharger(a, candWay, P)) continue;

            gaps.Add((minClear, score, candWay));
            bestScore = score;
        }

        int picked = PickEmergencyGap(a.BossContext, gaps);
        if (picked < 0) { notes.Add("비상 틈새 탈출로 없음"); return false; }
        var bestWay = gaps[picked].way;
        var bestTo = bestWay[bestWay.Count - 1];
        gaps.Clear();

        r.Kind = CombatFlightKind.Away;
        r.Way = bestWay;
        r.Dest = bestTo;
        r.Final = true;
        r.FollowWay = true;
        r.BackIdx = 0;
        r.Label = "비상 틈새 탈출로";
        return true;
    }

    static int CountZones(float x, float y, IList<KeepAwayFoe> foes)
    {
        if (foes == null) return 0;
        int n = 0;
        for (int i = 0; i < foes.Count; i++)
        {
            var f = foes[i];
            if (Dist(x, y, f.x, f.y) < f.r) n++;
        }
        return n;
    }

    // Staged 1-step separation fallback for boss FleeRetry when strict exit routes fail.
    static bool TryBossStagedStepFallback(
        CombatFlightIn a, CombatScriptParams P, CombatFlightPlan r, List<string> notes,
        Dictionary<(int x, int y), int> bestSteps,
        Dictionary<(int x, int y), float> bestMinClear,
        Dictionary<(int x, int y), (int x, int y)> parent)
    {
        if (a.Open == null || a.Foes == null || a.Foes.Count == 0) return false;
        int maxSteps = AIKeepAwayPick.MaxSteps;
        int startZones = CountZones(a.Start.x, a.Start.y, a.Foes);
        float startNear = NearestFoe(a.MeX, a.MeY, a.Foes);
        float startBossDist = a.HasBossPos ? Dist(a.MeX, a.MeY, a.BossX, a.BossY) : 0f;

        float bestScore = float.NegativeInfinity;
        (int x, int y) bestTo = a.Start;
        List<(int x, int y)> bestWay = null;
        foreach (var kv in bestSteps)
        {
            if (kv.Value <= 0 || kv.Value > maxSteps) continue;
            var t = kv.Key;
            if (Dist(t.x, t.y, a.MeX, a.MeY) < P.BossStagedMinMoveTiles) continue;

            int openNbrs = 0;
            for (int d = 0; d < EmergencyDirs.Length; d++)
                if (a.Open(t.x + EmergencyDirs[d].dx, t.y + EmergencyDirs[d].dy)) openNbrs++;
            if (openNbrs < 2) continue;

            int candZones = CountZones(t.x, t.y, a.Foes);
            float near = NearestFoe(t.x, t.y, a.Foes);
            if (a.HasLastStagedFrom && Dist(t.x, t.y, a.LastStagedFromX, a.LastStagedFromY) < 1.5f
                && !(candZones == 0 && near >= 4.0f))
                continue;

            float candBossDist = a.HasBossPos ? Dist(t.x, t.y, a.BossX, a.BossY) : 0f;
            bool improves =
                (candZones < startZones && (candZones == 0 || near >= startNear - 0.1f) && (!a.HasBossPos || candBossDist >= startBossDist - 0.5f))
                || (candZones == startZones && near >= startNear + 0.5f)
                || (candZones == startZones && a.HasBossPos && candBossDist >= startBossDist + 1.0f && near >= startNear - 0.1f);
            if (!improves) continue;

            float minClear = bestMinClear[t];
            if (minClear == float.MaxValue) minClear = near;
            float anchorDot = 0f;
            if (a.HasAnchorDir)
            {
                float dx = t.x - a.Start.x, dy = t.y - a.Start.y;
                float dl = (float)Math.Sqrt(dx * dx + dy * dy);
                if (dl > 1e-5f) anchorDot = (dx / dl) * a.AnchorDirX + (dy / dl) * a.AnchorDirY;
            }
            float score = -candZones * 10f + minClear * 3.0f + Math.Min(near, 6f)
                + (a.HasBossPos ? (candBossDist - startBossDist) * 1.2f : 0f)
                + anchorDot * 0.6f - 0.15f * kv.Value;
            if (score <= bestScore) continue;

            var candWay = AIKeepAwayPick.PathTo(a.Start, t, parent);
            if (candWay == null || candWay.Count < 2) continue;
            if (!ValidateEmergencyWay(candWay, 1, a.Foes)) continue;
            if (a.HasCharger && NearerCharger(a, candWay, P)) continue;

            bestScore = score;
            bestTo = t;
            bestWay = candWay;
        }

        if (bestWay == null) { notes.Add("보스 포위 1단 이격 경로 없음"); return false; }

        r.Kind = CombatFlightKind.Away;
        r.StagedFallback = true;
        r.Way = bestWay;
        r.Dest = bestTo;
        r.Final = false;
        r.FollowWay = true;
        r.BackIdx = 0;
        r.Label = "보스 포위 1단 이격";
        return true;
    }

    static bool EmergencyStepOk((int x, int y) from, (int x, int y) to, IList<KeepAwayFoe> foes, out float minDist)
    {
        minDist = float.MaxValue;
        for (int i = 0; i < foes.Count; i++)
        {
            var f = foes[i];
            float dFrom = Dist(from.x, from.y, f.x, f.y);
            float dTo = Dist(to.x, to.y, f.x, f.y);
            if (dTo < minDist) minDist = dTo;
            // Safety bound 1: never step within 1.5 tiles of any enemy (unless already inside and moving strictly away).
            if (dTo < EmergencyBodyClear)
            {
                if (!(dFrom < EmergencyBodyClear && dTo >= dFrom + AwayStepMin)) return false;
            }
            // Safety bound 2: never enter an actively attacking enemy's zone (unless already inside and moving strictly away).
            if (f.attacking && dTo < f.r)
            {
                if (!(dFrom < f.r && dTo >= dFrom + AwayStepMin)) return false;
            }
        }
        return true;
    }

    // Returns true when the chosen escape direction opposes the original LLM retreat goal direction.
    public static bool IsOppositeDetour(bool hasLlmGoalDir, float gx, float gy, float startX, float startY, int destX, int destY)
    {
        if (!hasLlmGoalDir) return false;
        float mx = destX - startX;
        float my = destY - startY;
        float len = (float)Math.Sqrt(mx * mx + my * my);
        if (len < 0.5f) return false;
        float gl = (float)Math.Sqrt(gx * gx + gy * gy);
        if (gl < 1e-5f) return false;
        float dot = (mx / len) * (gx / gl) + (my / len) * (gy / gl);
        return dot < -0.25f;
    }

    static float Dist(float ax, float ay, float bx, float by) =>(float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    static float DistToSeg(float px, float py, float ax, float ay, float bx, float by)
    {
        float abx = bx - ax, aby = by - ay, l2 = abx * abx + aby * aby;
        float t = l2 > 1e-6f ? Math.Max(0f, Math.Min(1f, ((px - ax) * abx + (py - ay) * aby) / l2)) : 0f;
        return Dist(px, py, ax + t * abx, ay + t * aby);
    }
}
