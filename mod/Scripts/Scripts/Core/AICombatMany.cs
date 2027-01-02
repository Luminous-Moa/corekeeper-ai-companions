// AICombatMany — 여러 마리 원거리 ⑥r (2026-11-26; design: session 코어키퍼-AI-캐릭터 work/2026-11/2026-11-26-여러마리-원거리/design.md 3.1판,
// reviews design-review-1.md / design-review-2.md). Unity-free (core-tests CMY).
//
// Two or more enemies target me and I hold a straight-shot ranged weapon (사용자 결정 2026-11-26: D1 a fast one in the group too — "다가오면
// 달아나며 회피하며 계속 공격", D2 no head count limit, D3 "물러날곳이 없으면 근접으로 바꿔서 공격", D4 the charging and the straight-shot kinds
// too). One frame of the body is Frame below — the skill (S/AICombatScriptSkill.Many.cs) and the test model call the same function:
//   1. dodge   any threat whose own body says "out now" (a melee wind-up within its zone, a jump's landing that moves me, a charge's back /
//              side step, a straight shot) takes the frame: DodgePick walks the urgent one's way, checked against every other threat's area
//   2. kite    a threat inside its band (hysteresis: in < Band, out > Band + BandExit) — walk away (AwayDir: all threats, walls, slow cells),
//              a shot only when the shot's slow-down keeps every threat out of its danger (KiteShotOk); a FAST one inside its band: stand,
//              shoot and dodge (walking cannot open the gap); the mode is held ModeHold at least
//   3. stand   all outside their bands: shoot when every threat's gate is open (ShotGateOk — the R1 gate of each), else bait
//   cornered  AwayDir finds no way under melee pressure for ManyCornerSeconds → the melee weapon (the skill's ToMelee "many-corner");
//              back to the ranged one when the way away is open ReopenRun for ManyReopenSeconds (ManyReopen)
// Target: the line open first, a charging kind outside its window last, the fewest shots left, the nearest; held ManyHoldSeconds.
// With no ranged weapon (⑥m) the frame starts in melee (InMelee, ArmOk false: no way back to a shot); with no melee weapon either the
// skill holds with NoStrike (the dodge + away branch). A kind no body reads is a guessed melee kind (Guess): a target too, after a read
// one when equal; its zone and chase are the skill's guessed values.
using System;
using System.Collections.Generic;

public enum ManyKind { Melee, Jump, Charge, Shooter, Unknown, Guess }   // Guess: a kind no body reads, fought as a melee one with guessed values; Unknown: kept out of only (a charge kind with combatcommit.off, a boss)
public enum ManyMode { Stand, StandFast, Kite, Dodge, Melee, Cornered }

// One threat of a ⑥r frame. The reads of its own body are the caller's (the skill: the jump / charge / range bodies in DodgeOnly; the model: its
// enemy model); this file only combines them.
public struct ManyThreat
{
    public int Id; public string Name;
    public ManyKind Kind;
    public bool NoMelee;         // known to lack a melee, jump, charge or contact attack
    public float X, Y, Dist;
    public float Zone;           // the circle its attack reaches (melee / shooter: the melee zone; jump: its start range; charge: KeepChargeMin)
    public float Danger;         // the kite shot's danger distance (design 3.3: melee Zone, jump J.Range, charge KeepShotMinTiles, shooter Zone)
    public float Band;           // the keep-off band: ManyBand(...)
    public float Chase;          // its run, tiles/s
    public int Hp, HitsLeft;     // my shots left to kill it (ceil(hp / a shot's damage); int.MaxValue unknown)
    public bool LineOpen, TargetsMe;
    public bool NoTarget;        // dodged and kept off like the others, never picked to strike (a guard fight: not one to help against)
    public bool Window;          // a charging kind: its vulnerable window (or no damage cap) — the target pick puts it last outside the window
    // this frame
    public bool Hazard;          // its own body says dodge now
    public bool StandClear;      // body chose to stand clear off the hazard line without moving
    public bool ByShot;          // a hazard for its shot in flight alone (ApplyRangeDodgeThreat)
    public float HitIn;          // seconds to its hit (the urgent one is the smallest); large when none
    public bool HitInConfirmed;  // true only when HitIn comes from a live game timer/phase rather than a fallback estimate
    public float StrikeIn;       // a melee wind-up whose rest was read: seconds to its end (0: none, or not read)
    public float PreferX, PreferY, Need;   // its body's dodge way and the free run it needs
    public float AreaX, AreaY, AreaR;      // its danger area for the other threats' dodge check (a circle; AreaR ≤ 0: none)
    public bool HasLane; public float LaneX, LaneY, LaneDX, LaneDY, LaneW;   // a charge lane / a shot line: the start, the unit way, the half width
    public bool ShotGateOk;      // my shot may start as far as this one is concerned (the R1 gate: not targeting me, or its lead ≥ the gate; its own shot gate)
    public bool HasGlobalGate;   // true when GlobalShotGateOk gates shots against other targets independently of ShotGateOk
    public bool GlobalShotGateOk;
    public bool NoOneShot;       // excludes special-mechanic Guess foes (jump/shot/charge) from one-shot finish bypass
    public bool MeleeQuiet;      // its next hit is later than my melee strike gate (a swing at another may start)
    public bool StrikeOpen;      // melee mode: my strike gate at it is open (the melee target pick)
}

public struct ManyFrameIn
{
    public float Now, MeX, MeY, WalkEff;
    public float DodgeWalk;      // my real speed now, tiles/s — for a dodge's way only (0: I cannot walk; below 0: not read, WalkEff)
    public float SwingLeft;      // the rest of my running swing (0: none)
    public IReadOnlyList<AIHazardStep.NonCombatTellThreat> Tells;   // every attack foretold near me with its one hit — for a dodge's way only (null: not read)
    public Func<float, float, int> ShotCost;   // what the shots coming at me take on a dodge's way (dx, dy) (null: nothing)
    public Func<int, float, float, bool> LineFrom;   // line-of-sight check from a candidate cell (targetId, fromX, fromY) (null: use CombatGround.IsLineShut)
    public IReadOnlyList<ManyThreat> T;
    public CombatGround G;
    public bool CanShoot;        // the hand holds the ranged weapon, its cooldown is over, the recoil is clear, no eat
    public float ShootMax;
    public bool InMelee;         // the melee weapon is in the hand (a "many-corner" switch)
    public bool HasMelee, ArmOk; // a melee weapon to switch to; the ranged weapon is usable (the reopen)
    public int SwitchBacks; public float SinceSwap;
    public bool NoStrike;        // the flight is tried again (FleeRetry) or no ranged weapon left: no shot, walk away and dodge only
    public bool MeleeWalking;    // 검수 3: the melee body asked for a walk last frame (approach / step) — only then a no-move counts toward NoReach (a bait's stand does not)
    public bool NoCornerMelee;   // 검수 1 중요 5: the health flight's rest (Hold) — it shoots (design 3.8) but takes no melee switch
    public bool Reposition;      // actively moving toward an open direction to break encirclement
    public bool SafeRetreat;     // low-hit cannot-flee defensive mode: prioritize retreat and safe openings
    public int HitsICanTake;     // confirmed hits I can survive now (0 = unknown / GuardOnly / disabled)
}

public struct ManyFrameOut
{
    public ManyMode Mode;
    public float MoveX, MoveY;
    public bool Shoot; public string ShotWhy;
    public int TargetId;
    public bool Dodging; public int DodgeBy; public bool Forced; public string Pick;
    public bool DodgeAsIs;       // the dodge's way was picked by where it ends: walked as it is or not at all
    public bool MoveAsIs;        // non-dodge verified direction: walk as-is without alternate turn bending
    public bool ToMelee, ToRanged;
    public float Run; public int NearN, FastN; public float BandMin;
    public bool MeleeStrikeOk;   // melee mode: every other threat is quiet (a new swing may start) — or relaxed (MeleeRelaxed)
    public bool MeleeRelaxed;    // HEAD 결정 D3: no strict window for ManyMeleeRelaxSeconds — the target's own gate alone
    public bool Stuck;           // 재검수 2 중요 1: the walk asked for has not moved ManyStuckTiles in ManyStuckSeconds (as no way: the corner; the stand's shot gate)
    public bool NoReach;         // HEAD 결정: the melee body cannot close in and no threat is within the sword's reach — back to the bow
    public string CornerWhy;     // the corner's reason when cornered: none (no way) | shortWay | noGain | stuck
    // 결함 1 (design-orbit-2.md): the longest way away not deeper (the corner's bestRun), the walk's way kind (WayWord), its turn from the way away,
    // the free runs looked this frame (the cost count)
    public float BestRun; public int WayKind; public float WayDeg; public int FreeRuns;
    public bool Kited; public int LastWayKind; public float LastWayDeg;   // 검수 4 사소 1: this frame took the kite walk; else the fight's last kite walk (for the line)
    public bool Repositioning;
    public bool SafeRetreatStep; // melee safe-combat: in reach with all threats strictly quiet
}

public sealed class ManyMemory
{
    public sealed class Foe { public bool Near, Fast; public float FastLowSince = -1f; public int LastHp = -1; public bool Seen; public float SeenAt = -1f; }
    public readonly Dictionary<int, Foe> Foes = new Dictionary<int, Foe>();
    public ManyMode Mode = ManyMode.Stand; public float ModeAt = -99f;
    public int TargetId = -1; public float TargetAt = -99f;
    public float CornerSince = -1f, ReopenSince = -1f, DodgeTrapSince = -1f; public int DodgeChain;
    public float KiteRefAt = -1f, KiteRefDist;   // gain clock and reference distance for nearby melee pressure
    // 재검수 2 중요 1: a walk asked for that does not move — since when (-1 not walking), from where; Stuck: ManyStuckSeconds under ManyStuckTiles
    public float WalkSince = -1f, WalkFromX, WalkFromY, StuckAt = -1f, MeleeWalkSince = -1f, MeleeFromX, MeleeFromY; public bool LastMoved, Stuck; public int StuckFrames;
    public float MeleeOkAt = -1f;   // HEAD 결정 D3: the last melee frame whose strict window ('every other quiet') was open (-1 not in melee)
    // 검수 1 중요 4: the ranged no-progress clock — the first shot after the last damage seen (-1 none since), the shots since, the damage time it is for
    public float StretchAt = -1f; public int StretchShots, ShotsSeen = -1; public float StretchDmgAt = -2f;
    // the shots fired (the skill's st.Shots): a new shot after the last progress starts the stretch. gainAt: when that was
    // (null: the last damage on any threat)
    public void NoteShots(int shotsTotal, float now, float? gainAt = null)
    {
        float at = gainAt ?? DmgAt;
        if (at != StretchDmgAt) { StretchDmgAt = at; StretchAt = -1f; StretchShots = 0; }
        if (ShotsSeen >= 0 && shotsTotal > ShotsSeen) { if (StretchAt < 0f) StretchAt = now; StretchShots += shotsTotal - ShotsSeen; }
        ShotsSeen = shotsTotal;
    }
    // design 3.8 / 검수 1 중요 4: RangedStuckSeconds from the first shot after the last damage, at least one shot, none still flying
    public bool RangedStuck(float now, bool inFlight, CombatScriptParams P) => StretchShots > 0 && StretchAt >= 0f && !inFlight && now - StretchAt >= P.RangedStuckSeconds - 1e-4f;
    // Consumes the ranged no-progress stretch (used on FightOn recovery so the next real shot starts a fresh 8s clock).
    public void ResetRangedStuck(int shotsTotal)
    {
        StretchAt = -1f;
        StretchShots = 0;
        ShotsSeen = shotsTotal;
        StretchDmgAt = DmgAt;
    }
    // Exit-closing memory: count of open escape directions from the previous short-window evaluation near this spot.
    public int PrevOpenExits = -1;
    public float PrevOpenExitX, PrevOpenExitY;
    public float RepositionUntil = -1f;
    public bool SafeCornered;    // latched while in melee SafeRetreat with no open retreat direction
    public float SafeCorneredUntil = -1f, SafeCorneredFromX, SafeCorneredFromY;
    public bool IsRepositioning(float now) => RepositionUntil > 0f && now < RepositionUntil;
    public void StartReposition(float now, CombatScriptParams P) => RepositionUntil = now + P.ManyRepositionMaxSeconds;
    public void ClearReposition() => RepositionUntil = -1f;
    public float LastDodgeX, LastDodgeY; public int LastDodgeBy = -1;
    public int DodgeShut; public float DodgeShutAt = -99f;   // the dodge ways (WayBit) whose walk did not move, and when the last was added
    // the progress (design 3.8, N3): damage seen on any threat (the sum of health drops; a threat coming into the sense or leaving it changes nothing)
    public long DamageSum; public float DmgAt = -1f;
    // a threat of this stretch killed (gone from the sense, its health 0 — the sense never reads that frame's 0): its last health seen
    // is damage too (at least 1), and the kill is progress; a threat not in the memory is not counted
    public int Kills;
    public void Killed(int id, float now)
    {
        if (!Foes.TryGetValue(id, out var f)) return;
        DamageSum += Math.Max(1, f.LastHp); DmgAt = now; Kills++;
        Foes.Remove(id);
    }
    // the counts of the end line
    public int ModeFlips, Cornered, ForcedDodges, Dodges; public float DodgeTime, Time, LastAt = -1f; public int FoesMax;
    // 결함 1 (design-orbit-2.md): the 16 ways around the way away (angle order, +22.5° counter-clockwise) and their runs looked once a frame;
    // the orbit's turn (+1 counter-clockwise around the nearest, 0 unset), when it last changed, the last orbit frame and its way
    public readonly float[] WayRun = new float[16], WayX = new float[16], WayY = new float[16], WayScore = new float[16];
    public int OrbitSign; public float OrbitSignAt = -99f, OrbitAt = -99f, OrbitLastX, OrbitLastY; public int OrbitTurns, OrbitFrames;
    public int KiteWayKind = -1; public float KiteWayDeg;   // 검수 4 사소 1: the last kite walk's way (−1: none yet)
    public float[] ThreatDm = new float[16];                 // 검수 4 사소 8: my distance to each threat, once a frame in OrbitDir (grows only past 16 threats)
    public bool LineSpotOn; public int LineSpotId = -1, LineSpotX, LineSpotY, LineSpotStepX, LineSpotStepY; public float LineSpotAt = -99f;
    public float LineSeekFailAt = -99f; public int LineSeekFailTileX = int.MinValue, LineSeekFailTileY = int.MinValue;

    public void Reset()
    {
        OrbitSign = 0; OrbitSignAt = -99f; OrbitAt = -99f; OrbitTurns = 0; OrbitFrames = 0; KiteWayKind = -1; KiteWayDeg = 0f;
        LineSpotOn = false; LineSpotId = -1; LineSpotX = 0; LineSpotY = 0; LineSpotStepX = 0; LineSpotStepY = 0; LineSpotAt = -99f;
        LineSeekFailAt = -99f; LineSeekFailTileX = int.MinValue; LineSeekFailTileY = int.MinValue;
        Foes.Clear(); Mode = ManyMode.Stand; ModeAt = -99f; TargetId = -1; TargetAt = -99f; CornerSince = -1f; ReopenSince = -1f; DodgeTrapSince = -1f; DodgeChain = 0; LastDodgeBy = -1; DodgeShut = 0; DodgeShutAt = -99f;
        MeleeOkAt = -1f; DamageSum = 0; DmgAt = -1f; Kills = 0; StretchAt = -1f; StretchShots = 0; ShotsSeen = -1; StretchDmgAt = -2f; PrevOpenExits = -1; RepositionUntil = -1f; SafeCornered = false; SafeCorneredUntil = -1f; KiteRefAt = -1f; ModeFlips = 0; Cornered = 0; ForcedDodges = 0; Dodges = 0; DodgeTime = 0f; Time = 0f; LastAt = -1f; FoesMax = 0;
    }
    public float DodgeShare => Time > 1e-4f ? DodgeTime / Time : 0f;
}

public static class AICombatMany
{
    static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    public static bool IsNoMelee(bool known, bool melee, bool meleeDisabled, bool jump, bool charge, bool touch)
        => known && (!melee || meleeDisabled) && !jump && !charge && !touch;

    public static bool IsNoMelee(in CombatThreatInfo t)
        => IsNoMelee(t.Known, t.Melee, t.MeleeDisabled, t.Jump, t.Charge, t.Touch);

    public static bool CornerMeleePressure(in ManyThreat t)
        => t.Kind != ManyKind.Unknown && !t.NoMelee && (t.Kind != ManyKind.Shooter || t.Dist <= t.Zone);

    // design 3.1: the band of one threat — AICombatFire.KeepMin of its kind + KiteSafe (a straight shooter by its melee zone)
    public static float ManyBand(ManyKind k, float zone, float jumpRange, CombatScriptParams P)
    {
        if (k == ManyKind.Unknown) return P.UnknownAvoid;
        float keep = AICombatFire.KeepMin(k == ManyKind.Jump, k == ManyKind.Charge, zone, jumpRange, P);
        return keep + P.KiteSafe;
    }

    // design 3.3: a shot may start while I walk away — every threat stays out of its danger over the shot's slow-down
    //   Dist_i + ShotLen × (KBow × walk − Chase_i) ≥ Danger_i + KiteShotPad
    public static bool KiteShotOk(IReadOnlyList<ManyThreat> t, float walkEff, CombatScriptParams P, out int worst, int skip = -1)
    {
        worst = -1; float least = float.MaxValue;
        for (int i = 0; i < t.Count; i++)
        {
            if (i == skip || t[i].Kind == ManyKind.Unknown) continue;
            float m = t[i].Dist + P.ShotLen * (P.KBow * walkEff - t[i].Chase) - (t[i].Danger + P.KiteShotPad);
            if (m < least) { least = m; worst = i; }
        }
        return least >= 0f;
    }

    // design 3.4: one melee-attacking threat's R1 gate (AICombatBody.RangedStep's): open when it has not targeted me NotTargetingOpenSeconds,
    // or its next wind-up (its cooldown / its walk to its start range) minus the running shot's rest is not sooner than the shot gate.
    // gateValue: the swing / shot length the gate is for (a shot: ShotGate; melee: a swing's gate — the caller's value or −1 for the shot's)
    public static bool MeleeGateOk(in CombatFoeRead r, float d, float zone, float reach, float chase, float shotLeft, bool notTargetingMe, CombatScriptParams P, float gateValue = -1f)
    {
        if (notTargetingMe) return true;
        float next = AICombatFire.NextThreat(r, d, reach, chase, out _, out bool walking);
        if (next < 0f) return false;
        float gate = gateValue >= 0f ? gateValue : AICombatFire.ShotGate(walking ? Math.Min(d, reach) : d, zone, r.Anticipation, P);
        return next - Math.Max(0f, shotLeft) >= gate;
    }

    // Foes without melee block a shot only while winding up at me.
    public static bool GuessShotGateOk(RangePhase phase, bool notTargetingMe)
        => notTargetingMe || phase != RangePhase.Windup;

    // Returns whether a one-shot melee/plain-Guess target may safely bypass its own shot/kite gate while all other threats are safe.
    public static bool OneShotFinishOk(in ManyFrameIn i, int tg, CombatScriptParams P)
    {
        if (tg < 0 || i.T == null || tg >= i.T.Count) return false;
        if (i.NoStrike || i.SafeRetreat || i.Reposition || !i.CanShoot) return false;
        if (i.HitsICanTake <= P.CarefulHits) return false;
        var tgt = i.T[tg];
        bool meleeTarget = tgt.Kind == ManyKind.Melee || (tgt.Kind == ManyKind.Guess && !tgt.NoOneShot);
        if (!meleeTarget || tgt.HitsLeft != 1) return false;
        if (!tgt.LineOpen || tgt.Dist > i.ShootMax) return false;
        if (tgt.Hazard || tgt.HasLane) return false;
        if (i.ShotCost != null && i.ShotCost(0f, 0f) > 0) return false;
        if (!AllGate(i.T, out _, tg, skip: tg)) return false;
        for (int k = 0; k < i.T.Count; k++)
        {
            if (k == tg || i.T[k].Kind == ManyKind.Unknown) continue;
            if (i.T[k].TargetsMe && i.T[k].Dist <= i.T[k].Danger) return false;
        }
        return true;
    }

    // Evaluates the shot gate across threats (excluding Unknown and optional skip); uses GlobalShotGateOk for non-target threats with HasGlobalGate.
    public static bool AllGate(IReadOnlyList<ManyThreat> t, out int shut, int targetIdx = -1, int skip = -1)
    {
        shut = -1;
        for (int i = 0; i < t.Count; i++)
        {
            if (i == skip || t[i].Kind == ManyKind.Unknown) continue;
            bool ok = (t[i].HasGlobalGate && targetIdx >= 0 && i != targetIdx)
                ? t[i].GlobalShotGateOk
                : t[i].ShotGateOk;
            if (!ok) { shut = i; return false; }
        }
        return true;
    }

    // the 16 ways around `bx, by` in the order of their turn from it: 0, +22.5, −22.5, … , 180
    internal static void Way(float bx, float by, int k, out float x, out float y)
    {
        int step = (k + 1) / 2; float deg = (k % 2 == 1 ? 1f : -1f) * 22.5f * step; if (k == 0) deg = 0f;
        double r = deg * Math.PI / 180.0; float c = (float)Math.Cos(r), s = (float)Math.Sin(r);
        x = bx * c - by * s; y = bx * s + by * c;
    }
    internal const int Ways = 16;

    static bool Norm(ref float x, ref float y)
    {
        float l = (float)Math.Sqrt(x * x + y * y);
        if (l < 1e-5f) return false;
        x /= l; y /= l; return true;
    }

    // design 3.3: the way away from every threat — the weighted sum of the unit ways from them to me (weight 1 / max(0.3, d − band + 1));
    // a way is taken when its free run ≥ CornerRun and the point 2 tiles on does not go deeper into a threat's zone + FleeZonePad (an
    // Unknown's 3-tile circle); slow cells last. pick "none": no way (run = the longest free run then).
    public static bool AwayDir(float meX, float meY, IReadOnlyList<ManyThreat> t, CombatGround g, CombatScriptParams P, out float dx, out float dy, out float run, out string pick, float look = 2f)
        => AwayDir(meX, meY, t, g, P, out dx, out dy, out run, out pick, out _, look);
    // 검수 1 중요 2: bestRun — the longest free run of the ways that do not go deeper into a threat's zone (any run, slow or not): the corner
    // reads it, not the run of the way picked (a side open → no corner)
    public static bool AwayDir(float meX, float meY, IReadOnlyList<ManyThreat> t, CombatGround g, CombatScriptParams P, out float dx, out float dy, out float run, out string pick, out float bestRun, float look = 2f)
    {
        float bx = 0f, by = 0f; int near = -1; float nd = float.MaxValue;
        for (int i = 0; i < t.Count; i++)
        {
            float ux = meX - t[i].X, uy = meY - t[i].Y; float d = (float)Math.Sqrt(ux * ux + uy * uy);
            if (d < nd) { nd = d; near = i; }
            if (d < 1e-4f) continue;
            float w = 1f / Math.Max(0.3f, d - t[i].Band + 1f);
            bx += ux / d * w; by += uy / d * w;
        }
        if (!Norm(ref bx, ref by)) { bx = near >= 0 ? meX - t[near].X + 1e-3f : 1f; by = near >= 0 ? meY - t[near].Y : 0f; if (!Norm(ref bx, ref by)) { bx = 1f; by = 0f; } }
        dx = bx; dy = by; run = look; pick = "0"; bestRun = look;
        if (g == null || !g.Built) return true;
        bestRun = 0f;
        for (int k = 0; k < Ways; k++) { Way(bx, by, k, out float qx, out float qy); float q = g.FreeRun(meX, meY, qx, qy, look); if (q > bestRun && !Deeper(meX + qx * 2f, meY + qy * 2f, meX, meY, t, P)) bestRun = q; }
        float anyRun = -1f, brx = bx, bry = by;
        for (int pass = 0; pass < 2; pass++)
            for (int k = 0; k < Ways; k++)
            {
                Way(bx, by, k, out float wx, out float wy);
                float r = g.FreeRun(meX, meY, wx, wy, look);
                if (r > anyRun) { anyRun = r; brx = wx; bry = wy; }
                if (r < P.CornerRun - 1e-3f) continue;
                float px = meX + wx * 2f, py = meY + wy * 2f;
                if (pass == 0 && g.IsSlowAt(px, py)) continue;
                if (Deeper(px, py, meX, meY, t, P)) continue;
                dx = wx; dy = wy; run = r; pick = DegWord[k]; return true;
            }
        dx = brx; dy = bry; run = Math.Max(0f, anyRun); pick = "none";
        return false;
    }
    // 검수 4 사소 6: the way k's angle word from a table (the same text Deg(k).ToString("0.#") made, without a string a frame)
    static readonly string[] DegWord = { "0", "22.5", "-22.5", "45", "-45", "67.5", "-67.5", "90", "-90", "112.5", "-112.5", "135", "-135", "157.5", "-157.5", "180" };
    // the point goes into a threat's zone + FleeZonePad (an Unknown's circle) AND nearer to it than I stand now
    static bool Deeper(float px, float py, float meX, float meY, IReadOnlyList<ManyThreat> t, CombatScriptParams P)
    {
        for (int i = 0; i < t.Count; i++)
        {
            float r = t[i].Kind == ManyKind.Unknown ? P.UnknownAvoid : t[i].Zone + P.FleeZonePad;
            float dp = Dist(px, py, t[i].X, t[i].Y), dm = Dist(meX, meY, t[i].X, t[i].Y);
            if (dp < r && dp < dm - 1e-3f) return true;
        }
        return false;
    }
    static float Dist(float ax, float ay, float bx, float by) { float x = ax - bx, y = ay - by; return (float)Math.Sqrt(x * x + y * y); }
    // Deeper with my distance to each threat given (dm[i] = Dist(me, t[i]), OrbitDir's points — 검수 4 사소 8)
    static bool DeeperAt(float px, float py, IReadOnlyList<ManyThreat> t, float[] dm, CombatScriptParams P)
    {
        for (int i = 0; i < t.Count; i++)
        {
            float r = t[i].Kind == ManyKind.Unknown ? P.UnknownAvoid : t[i].Zone + P.FleeZonePad;
            float dp = Dist(px, py, t[i].X, t[i].Y);
            if (dp < r && dp < dm[i] - 1e-3f) return true;
        }
        return false;
    }

    // ---- 결함 1 (design-orbit-2.md): the ways looked once a frame, A (wide first) and B (the orbit). P.ManyWay 0 never comes here.
    // 검수 4 사소 7: field initializers, no static constructor (beforefieldinit kept — no class-init check on each static call under Mono)
    static readonly float[] Cos16 = Trig16(true), Sin16 = Trig16(false);
    static readonly int[] WayAt = WayAtTable();   // Way's order k (0, +22.5, −22.5, …, 180) → the angle index j (+22.5° × j)
    static float[] Trig16(bool cos) { var a = new float[16]; for (int j = 0; j < 16; j++) { double r = j * 22.5 * Math.PI / 180.0; a[j] = (float)(cos ? Math.Cos(r) : Math.Sin(r)); } return a; }
    static int[] WayAtTable() { var a = new int[16]; for (int k = 0; k < 16; k++) { int step = (k + 1) / 2; a[k] = k == 0 ? 0 : k % 2 == 1 ? step : (16 - step) % 16; } return a; }
    public static float AngleOf(int j) => j <= 8 ? j * 22.5f : (j - 16) * 22.5f;
    // 결함 1 (진단 추천): where the body stands on a many switch / fight line — the longest way away, me, the nearest threat, the walk's way
    public static string WhereText(float meX, float meY, IReadOnlyList<ManyThreat> t, in ManyFrameOut o)
    {
        int ni = -1; for (int i = 0; i < t.Count; i++) if (t[i].Kind != ManyKind.Unknown && (ni < 0 || t[i].Dist < t[ni].Dist)) ni = i;
        string ne = ni >= 0 ? "(" + t[ni].X.ToString("F1", Inv) + "," + t[ni].Y.ToString("F1", Inv) + ")" : "-";
        // 검수 4 사소 1: a frame that did not kite (a switch, a stand, a dodge) names the fight's last kite walk as last:<way>, none yet '-'
        return "bestRun=" + o.BestRun.ToString("F1", Inv) + " me=(" + meX.ToString("F1", Inv) + "," + meY.ToString("F1", Inv) + ") nearE=" + ne + " way="
            + (o.Kited ? WayText(o.WayKind, o.WayDeg) : o.LastWayKind >= 0 ? "last:" + WayText(o.LastWayKind, o.LastWayDeg) : "-");
    }
    static string WayText(int kind, float deg) => WayWord(kind) + (kind == 2 ? ":" + deg.ToString("0.#", Inv) : "");
    public static string WayWord(int kind) => kind == 1 ? "wide" : kind == 2 ? "orbit" : kind == 3 ? "narrow" : kind == 4 ? "back" : "away";

    // AwayDir with the 16 runs looked once at lookMax (≥ look) into m.WayRun: run(look) = min(run(lookMax), look), FreeRun walking to its first block,
    // so the answer is AwayDir(look)'s. wide (A): first a way within ±90° whose run is WideRun or more (not slow, not deeper), then AwayDir's passes.
    public static bool AwayShared(float meX, float meY, IReadOnlyList<ManyThreat> t, CombatGround g, CombatScriptParams P, ManyMemory m, float look, float lookMax, bool wide,
        out float dx, out float dy, out float run, out string pick, out float bestRun, out bool wideTaken, out float bx, out float by, out int freeRuns)
    {
        bx = 0f; by = 0f; int near = -1; float nd = float.MaxValue; wideTaken = false; freeRuns = 0;
        for (int i = 0; i < t.Count; i++)
        {
            float ux = meX - t[i].X, uy = meY - t[i].Y; float d = (float)Math.Sqrt(ux * ux + uy * uy);
            if (d < nd) { nd = d; near = i; }
            if (d < 1e-4f) continue;
            float w = 1f / Math.Max(0.3f, d - t[i].Band + 1f);
            bx += ux / d * w; by += uy / d * w;
        }
        if (!Norm(ref bx, ref by)) { bx = near >= 0 ? meX - t[near].X + 1e-3f : 1f; by = near >= 0 ? meY - t[near].Y : 0f; if (!Norm(ref bx, ref by)) { bx = 1f; by = 0f; } }
        for (int j = 0; j < 16; j++) { m.WayX[j] = bx * Cos16[j] - by * Sin16[j]; m.WayY[j] = bx * Sin16[j] + by * Cos16[j]; }
        dx = bx; dy = by; run = look; pick = "0"; bestRun = look;
        if (g == null || !g.Built) { for (int j = 0; j < 16; j++) m.WayRun[j] = lookMax; return true; }
        for (int j = 0; j < 16; j++) m.WayRun[j] = g.FreeRun(meX, meY, m.WayX[j], m.WayY[j], lookMax);
        freeRuns = 16;
        bestRun = 0f;
        for (int k = 0; k < 16; k++) { int j = WayAt[k]; float q = Math.Min(m.WayRun[j], look); if (q > bestRun && !Deeper(meX + m.WayX[j] * 2f, meY + m.WayY[j] * 2f, meX, meY, t, P)) bestRun = q; }
        if (wide)
            for (int k = 0; k <= 8; k++)
            {
                int j = WayAt[k]; float r = Math.Min(m.WayRun[j], look);
                if (r < P.WideRun - 1e-3f) continue;
                float px = meX + m.WayX[j] * 2f, py = meY + m.WayY[j] * 2f;
                if (g.IsSlowAt(px, py) || Deeper(px, py, meX, meY, t, P)) continue;
                dx = m.WayX[j]; dy = m.WayY[j]; run = r; pick = DegWord[k]; wideTaken = true; return true;
            }
        float anyRun = -1f, brx = bx, bry = by;
        for (int pass = 0; pass < 2; pass++)
            for (int k = 0; k < 16; k++)
            {
                int j = WayAt[k]; float wx = m.WayX[j], wy = m.WayY[j];
                float r = Math.Min(m.WayRun[j], look);
                if (r > anyRun) { anyRun = r; brx = wx; bry = wy; }
                if (r < P.CornerRun - 1e-3f) continue;
                float px = meX + wx * 2f, py = meY + wy * 2f;
                if (pass == 0 && g.IsSlowAt(px, py)) continue;
                if (Deeper(px, py, meX, meY, t, P)) continue;
                dx = wx; dy = wy; run = r; pick = DegWord[k]; return true;
            }
        dx = brx; dy = bry; run = Math.Max(0f, anyRun); pick = "none";
        return false;
    }

    // B (design-orbit-2.md 2): the kite's way by a score over the 16 ways of m.WayRun (AwayShared this frame, b = the way away). False: a narrow
    // place (kind 3 — the caller walks AwayDir's way, D3) or no way passes the filters (kind 4, the same). No allocation.
    public static bool OrbitDir(float meX, float meY, IReadOnlyList<ManyThreat> t, CombatGround g, CombatScriptParams P, ManyMemory m, float now, float walk, float bx, float by,
        out float dx, out float dy, out int kind, out float deg, out float room, ref int freeRuns)
    {
        dx = bx; dy = by; kind = 4; deg = 0f; room = 0f;
        // narrow (중요 3): an axis whose both ways are short — a tunnel, a passage (one wall beside is not narrow); by the ways, not the threats
        for (int j = 0; j < 8; j++) if (Math.Min(m.WayRun[j], P.ReopenLook) < P.OrbitNarrow - 1e-3f && Math.Min(m.WayRun[j + 8], P.ReopenLook) < P.OrbitNarrow - 1e-3f) { kind = 3; return false; }
        int ni = -1; float nd = float.MaxValue;
        for (int i = 0; i < t.Count; i++) if (t[i].Kind != ManyKind.Unknown && t[i].Dist < nd) { nd = t[i].Dist; ni = i; }
        if (ni < 0) return false;
        float nx = meX - t[ni].X, ny = meY - t[ni].Y; if (!Norm(ref nx, ref ny)) { nx = bx; ny = by; }
        // the turn (중요 4): kept over the fight; set again only after OrbitSignForget out of the orbit
        if (m.OrbitSign == 0 || now - m.OrbitAt > P.OrbitSignForget)
        {
            float cr = bx * ny - by * nx, dt = bx * nx + by * ny; float phi = (float)(Math.Atan2(cr, dt) * 180.0 / Math.PI);
            int jp = (((int)Math.Round((phi + 90f) / 22.5f)) % 16 + 16) % 16, jm = (((int)Math.Round((phi - 90f) / 22.5f)) % 16 + 16) % 16;
            m.OrbitSign = m.WayRun[jp] >= m.WayRun[jm] ? 1 : -1; m.OrbitSignAt = now;
        }
        bool keep = now - m.OrbitAt <= P.OrbitKeepGap;   // the last orbit way — not after a dodge, a melee, a stand
        float maxRun = 0f; for (int j = 0; j < 16; j++) maxRun = Math.Max(maxRun, m.WayRun[j]);
        // 검수 4 사소 8: my distance to each threat once (Deeper's dm, the same sum) — the walk's points below read it
        if (m.ThreatDm.Length < t.Count) m.ThreatDm = new float[Math.Max(t.Count, 2 * m.ThreatDm.Length)];
        for (int i = 0; i < t.Count; i++) m.ThreatDm[i] = Dist(meX, meY, t[i].X, t[i].Y);
        int valid = 0;
        // 검수 4 중요 3: slow cells as C (AwayDir's pass 0 / 1) — first a way whose point 2 tiles on is slow is not taken; only when no way is left, they come back (with the wSlow mark)
        for (int pass = 0; pass < 2 && valid == 0; pass++)
            for (int j = 0; j < 16; j++)
            {
                float run = m.WayRun[j], wx = m.WayX[j], wy = m.WayY[j];
                if (run < P.OrbitMinRun - 1e-3f || run < P.OrbitRunShare * maxRun - 1e-3f) continue;
                float gain = wx * bx + wy * by;
                if (gain < P.OrbitMinGain) continue;
                bool slow = g.IsSlowAt(meX + wx * 2f, meY + wy * 2f);
                if (pass == 0 && slow) continue;
                float reach = Math.Min(run, 2.5f); bool deeper = false, area = false;
                for (float s = 0.5f; s <= reach + 1e-3f && !deeper; s += 0.5f)
                {
                    float px = meX + wx * s, py = meY + wy * s;
                    if (DeeperAt(px, py, t, m.ThreatDm, P)) deeper = true;
                    else if (!area) for (int i = 0; i < t.Count; i++) if (InArea(t[i], px, py, P)) { area = true; break; }
                }
                if (deeper) continue;
                bool elig = true;
                for (int i = 0; i < t.Count && elig; i++)
                {
                    if (t[i].Kind == ManyKind.Unknown || t[i].Dist > t[i].Band + P.BandExit) continue;
                    float ux = meX - t[i].X, uy = meY - t[i].Y; if (!Norm(ref ux, ref uy)) continue;
                    if (walk * (ux * wx + uy * wy) < t[i].Chase + P.OrbitSpeedPad) elig = false;
                }
                float side = nx * wy - ny * wx;
                float sc = P.OrbitWGain * gain + P.OrbitWOpen * Math.Min(run, P.OrbitLook) / P.OrbitLook + (keep ? P.OrbitWKeep * (wx * m.OrbitLastX + wy * m.OrbitLastY) : 0f)
                    + (elig ? P.OrbitWSide * Math.Max(0f, side * m.OrbitSign) : 0f) - (slow ? P.OrbitWSlow : 0f) - (area ? P.OrbitWArea : 0f);
                m.WayScore[j] = sc; valid |= 1 << j;
            }
        // the room at the way's end for the best partial scores only (a pruned upper bound: partial + wRoom)
        int best = -1; float bestSc = float.MinValue, bestRoom = 0f;
        for (int n = 0; n < P.OrbitRoomTop && valid != 0; n++)
        {
            int top = -1; for (int j = 0; j < 16; j++) if ((valid & (1 << j)) != 0 && (top < 0 || m.WayScore[j] > m.WayScore[top])) top = j;
            valid &= ~(1 << top);
            if (m.WayScore[top] + P.OrbitWRoom <= bestSc) break;
            float step = Math.Min(m.WayRun[top], P.OrbitRoomStep); float ex = meX + m.WayX[top] * step, ey = meY + m.WayY[top] * step;
            float r = (g.FreeRun(ex, ey, 1f, 0f, P.OrbitRoomLook) + g.FreeRun(ex, ey, -1f, 0f, P.OrbitRoomLook) + g.FreeRun(ex, ey, 0f, 1f, P.OrbitRoomLook) + g.FreeRun(ex, ey, 0f, -1f, P.OrbitRoomLook)) / (4f * P.OrbitRoomLook);
            freeRuns += 4;
            float total = m.WayScore[top] + P.OrbitWRoom * r;
            if (total > bestSc) { bestSc = total; best = top; bestRoom = r; }
        }
        if (best < 0) return false;
        dx = m.WayX[best]; dy = m.WayY[best]; room = bestRoom; deg = AngleOf(best); kind = 2;
        float sd = nx * dy - ny * dx;
        if (sd * m.OrbitSign < -P.OrbitTurnSide && now - m.OrbitSignAt >= P.OrbitTurnHold - 1e-4f) { m.OrbitSign = -m.OrbitSign; m.OrbitSignAt = now; m.OrbitTurns++; }
        m.OrbitLastX = dx; m.OrbitLastY = dy; m.OrbitAt = now; m.OrbitFrames++;
        return true;
    }

    // 중요 1: KiteShotOk for a walk that is not straight away — each threat gains only my walk's part away from it (gain_i ≥ 0)
    public static bool KiteShotOkDir(IReadOnlyList<ManyThreat> t, float meX, float meY, float wx, float wy, float walkEff, CombatScriptParams P, out int worst, int skip = -1)
    {
        worst = -1; float least = float.MaxValue;
        if (!Norm(ref wx, ref wy)) return KiteShotOk(t, walkEff, P, out worst, skip);
        for (int i = 0; i < t.Count; i++)
        {
            if (i == skip || t[i].Kind == ManyKind.Unknown) continue;
            float ux = meX - t[i].X, uy = meY - t[i].Y; float gn = Norm(ref ux, ref uy) ? Math.Max(0f, ux * wx + uy * wy) : 1f;
            float mm = t[i].Dist + P.ShotLen * (P.KBow * walkEff * gn - t[i].Chase) - (t[i].Danger + P.KiteShotPad);
            if (mm < least) { least = mm; worst = i; }
        }
        return least >= 0f;
    }

    // whether a point is inside another threat's danger: its area circle, its lane (a charge's way / a shot's line, ahead of its start)
    public static bool InArea(in ManyThreat t, float px, float py, CombatScriptParams P)
    {
        if (t.Kind == ManyKind.Unknown) return Dist(px, py, t.X, t.Y) < P.UnknownAvoid;
        if (t.AreaR > 0f && Dist(px, py, t.AreaX, t.AreaY) < t.AreaR) return true;
        if (t.HasLane)
        {
            float vx = px - t.LaneX, vy = py - t.LaneY; float along = vx * t.LaneDX + vy * t.LaneDY;
            if (along > 0f) { float side = Math.Abs(vx * t.LaneDY - vy * t.LaneDX); if (side < t.LaneW) return true; }
        }
        return false;
    }

    // design 3.2: the dodge of the urgent threat u checked against every other threat's area. Candidates: its body's way, then the 16 ways
    // around it; taken when the free run ≥ need and the walk's points (every 0.5 tile to its end) are in no other area. None: the fewest
    // areas, then the longest run (forced). With my walk given, a melee wind-up whose end is known is dodged by where each way ends (StrikePick);
    // so is a shot while there is such a wind-up (StrikeOf), its own way looked at first.
    // shotCost: what the shots coming at me take on a way, one more part of what is left; an attack whose end is not read is dodged only on ways
    // where it is nothing; none: (0, 0).
    public static void DodgePick(float meX, float meY, IReadOnlyList<ManyThreat> t, int u, CombatGround g, CombatScriptParams P, out float dx, out float dy, out bool forced, out string pick, float walk = -1f, float swingLeft = 0f, int shut = 0, IReadOnlyList<AIHazardStep.NonCombatTellThreat> tells = null, Func<float, float, int> shotCost = null)
    {
        if (t[u].StandClear) { dx = 0f; dy = 0f; forced = false; pick = "stand"; return; }
        float px = t[u].PreferX, py = t[u].PreferY;
        if (!Norm(ref px, ref py)) { px = meX - t[u].X; py = meY - t[u].Y; if (!Norm(ref px, ref py)) { px = 1f; py = 0f; } }
        int strike = walk >= 0f ? StrikeOf(t, u, shotCost != null) : -1;
        if (strike >= 0) { StrikePick(meX, meY, t, strike, px, py, g, P, walk, swingLeft, shut, tells, shotCost, out dx, out dy, out forced, out pick); return; }
        float need = Math.Max(1f, t[u].Need);
        bool byTells = walk >= 0f && TellsWeighed(t[u], tells, shotCost != null); int bestLeft = int.MaxValue;
        int bestBad = int.MaxValue; float bestRun = -1f; dx = px; dy = py; forced = false; pick = "prefer";
        for (int k = 0; k < Ways; k++)
        {
            Way(px, py, k, out float wx, out float wy);
            int left = shotCost != null ? shotCost(wx, wy) : 0;
            if (byTells)
            {
                if (g != null && g.Built && !g.StepOk(meX, meY, wx, wy, P.StepLook, out _, out _, out _)) continue;
                left += AIHazardStep.Remains(meX, meY, wx, wy, walk, swingLeft, g, tells, P);
            }
            else if (left > 0) continue;
            float run = g != null && g.Built ? g.FreeRun(meX, meY, wx, wy, need + 0.5f) : need + 0.5f;
            int bad = AreasOn(meX, meY, wx, wy, need, t, u, false, byTells ? tells : null, shotCost != null, P);
            if (run >= need - 1e-3f && bad == 0 && left == 0) { dx = wx; dy = wy; forced = false; pick = k == 0 ? "prefer" : DegWord[k]; return; }
            int score = bad + (run >= need - 1e-3f ? 0 : 1);
            if (left < bestLeft || left == bestLeft && (score < bestBad || score == bestBad && run > bestRun)) { bestLeft = left; bestBad = score; bestRun = run; dx = wx; dy = wy; pick = (k == 0 ? "prefer" : DegWord[k]) + "!"; }
        }
        if (bestBad == int.MaxValue) { dx = 0f; dy = 0f; pick = "shot!"; }
        forced = true;
    }
    // a shot's dodge is weighed against the attacks foretold near me, those of enemies that are none of the threats too
    static bool TellsWeighed(in ManyThreat u, IReadOnlyList<AIHazardStep.NonCombatTellThreat> tells, bool shotsWeighed) => u.ByShot && shotsWeighed && tells != null && tells.Count > 0;
    // how many threats other than u have an area on the way's first `len` tiles (attacking: only those that attack now; those among the tells
    // are left out — where they reach is judged by AIHazardStep.Remains; shotsWeighed: nor is the line of a shot I walk out of, judged by shotCost)
    static int AreasOn(float meX, float meY, float wx, float wy, float len, IReadOnlyList<ManyThreat> t, int u, bool attacking, IReadOnlyList<AIHazardStep.NonCombatTellThreat> tells, bool shotsWeighed, CombatScriptParams P)
    {
        int n = 0;
        for (int j = 0; j < t.Count; j++)
        {
            if (j == u || attacking && !t[j].Hazard && t[j].StrikeIn <= 0f || Told(tells, t[j].Id)) continue;
            var a = t[j]; if (shotsWeighed && a.ByShot) a.HasLane = false;
            for (float s = 0.5f; s <= len + 1e-3f; s += 0.5f) if (InArea(a, meX + wx * s, meY + wy * s, P)) { n++; break; }
        }
        return n;
    }
    static bool Told(IReadOnlyList<AIHazardStep.NonCombatTellThreat> tells, int id)
    {
        if (tells != null) for (int i = 0; i < tells.Count; i++) if (tells[i].EntityId == id) return true;
        return false;
    }

    // a melee wind-up whose end is read from the game: its dodge is picked by where my walk is then
    public static bool StrikeKnown(in ManyThreat t) => t.Hazard && StrikeTold(t);
    static bool StrikeTold(in ManyThreat t) => t.HitInConfirmed && t.StrikeIn > 0f && !t.StandClear;
    // the threat a dodge is for: the hazard whose hit is the first (-1: none)
    public static int Urgent(IReadOnlyList<ManyThreat> t)
    {
        int u = -1;
        for (int k = 0; k < t.Count; k++) if (t[k].Hazard && t[k].HitIn < (u >= 0 ? t[u].HitIn : float.MaxValue)) u = k;
        return u;
    }
    // The threat whose wind-up the dodge of u is picked by (StrikePick), -1: none. u's own; for a shot, which is weighed on every way whoever shot
    // it (shotsWeighed), the wind-up that asks for a dodge itself before one that only reaches where I would walk, then the one that ends first.
    public static int StrikeOf(IReadOnlyList<ManyThreat> t, int u, bool shotsWeighed)
    {
        if (u < 0) return -1;
        if (StrikeKnown(t[u])) return u;
        if (!t[u].ByShot || !shotsWeighed) return -1;
        int s = -1;
        for (int k = 0; k < t.Count; k++)
            if (StrikeTold(t[k]) && (s < 0 || (t[k].Hazard != t[s].Hazard ? t[k].Hazard : t[k].HitIn < t[s].HitIn))) s = k;
        return s;
    }
    // my real speed: the measured walk × the game's summed movement effect × the slow-down of a weapon wound up (1: none); held (snared,
    // stunned): none
    public static float RealWalk(int moveEffect, float windup, CombatScriptParams P, bool held = false) => held ? 0f : P.Walk * Math.Max(0.1f, 1f + moveEffect / 1000f) * Math.Max(0f, windup);
    // the seconds of `left` that I walk: the start's delay and the running swing's share lost
    public static float WalkSeconds(float left, float swingLeft, CombatScriptParams P)
        => Math.Max(0f, left - P.StartDelay - P.K * Math.Min(Math.Max(0f, swingLeft), Math.Max(0f, left)));
    // how much of a walk of d tiles along the unit way (wx, wy) there is before what is shut
    public static float OpenWalk(float meX, float meY, float wx, float wy, float d, CombatGround g)
        => d <= 0f ? 0f : g != null && g.Built ? Math.Min(d, g.FreeRun(meX, meY, wx, wy, d + 0.25f)) : d;
    // Whether a walk of `seconds` at `walk` along the unit way (wx, wy) ends outside the circle (cx, cy, r); only what is shut shortens the
    // walk. dist: how far from the circle's centre it ends.
    public static bool EndsOutside(float meX, float meY, float wx, float wy, float walk, float seconds, CombatGround g, float cx, float cy, float r, out float dist)
    {
        float d = OpenWalk(meX, meY, wx, wy, walk * seconds, g);
        dist = Dist(meX + wx * d, meY + wy * d, cx, cy);
        return dist >= r;
    }
    // the bit of a way in ManyMemory.DodgeShut: sixteen directions of the world
    public static int WayBit(float wx, float wy) => 1 << (((int)Math.Round(Math.Atan2(wy, wx) * 8.0 / Math.PI) % 16 + 16) % 16);

    // The dodge of the wind-up of u by where each way ends when it is over. The ways whose first step is shut, whose walk did not move
    // (shut) are left out. The way on which the least of all the attacks foretold still hits me (AIHazardStep.Remains; tells not read: u alone);
    // then one that ends outside u's zone; then DodgePick's order over the tiles really walked: outside, the fewest areas and what is shut, the
    // longest run; inside, the fewest areas of the others that attack now, the farthest from u. Even: the nearer to the unit way (px, py). Not
    // forced: nothing hits me and no area is crossed. No way at all: stand.
    static void StrikePick(float meX, float meY, IReadOnlyList<ManyThreat> t, int u, float px, float py, CombatGround g, CombatScriptParams P, float walk, float swingLeft, int shut, IReadOnlyList<AIHazardStep.NonCombatTellThreat> tells, Func<float, float, int> shotCost, out float dx, out float dy, out bool forced, out string pick)
    {
        float secs = WalkSeconds(t[u].StrikeIn, swingLeft, P);
        float len = Math.Max(0.5f, (float)Math.Ceiling(walk * secs * 2f - 1e-3f) / 2f);   // the walk, in the half tiles AreasOn looks at
        bool built = g != null && g.Built, bestOut = false;
        int bestLeft = int.MaxValue, best = int.MaxValue; float bestBy = -1f;
        dx = 0f; dy = 0f; forced = true; pick = "shut!";
        for (int k = 0; k < Ways; k++)
        {
            Way(px, py, k, out float wx, out float wy);
            if (shut != 0 && (shut & WayBit(wx, wy)) != 0) continue;
            if (built && !g.StepOk(meX, meY, wx, wy, P.StepLook, out _, out _, out _)) continue;
            bool outside = EndsOutside(meX, meY, wx, wy, walk, secs, g, t[u].X, t[u].Y, t[u].Zone, out float dist);
            int left = tells != null ? AIHazardStep.Remains(meX, meY, wx, wy, walk, swingLeft, g, tells, P) : outside ? 0 : 1;
            if (shotCost != null) left += shotCost(wx, wy);
            float run = built ? g.FreeRun(meX, meY, wx, wy, len + 0.5f) : len + 0.5f, by = outside ? run : dist;
            int score = AreasOn(meX, meY, wx, wy, len, t, u, !outside, tells, shotCost != null, P) + (outside && run < len - 1e-3f ? 1 : 0);
            if (left == 0 && outside && score == 0) { dx = wx; dy = wy; forced = false; pick = k == 0 ? "prefer" : DegWord[k]; return; }
            bool better = left != bestLeft ? left < bestLeft : outside != bestOut ? outside : score != best ? score < best : by > bestBy + 1e-4f;
            if (better) { bestLeft = left; bestOut = outside; best = score; bestBy = by; dx = wx; dy = wy; pick = (k == 0 ? "prefer" : DegWord[k]) + "!"; }
        }
    }

    // design 3.7 (ranged): the line open > a charging kind outside its window last > the fewest shots left > the nearest; held ManyHoldSeconds
    // (dead or gone: at once). design 3.6 (melee): the strike gate open > the nearest. Unknown never; a guessed kind after a read one when equal.
    public static int PickTarget(IReadOnlyList<ManyThreat> t, ManyMemory m, float now, bool melee, CombatScriptParams P)
    {
        int held = -1;
        for (int i = 0; i < t.Count; i++) if (t[i].Id == m.TargetId && t[i].Kind != ManyKind.Unknown && !t[i].NoTarget && t[i].Hp != 0) held = i;
        if (held >= 0 && now - m.TargetAt < P.ManyHoldSeconds) return held;
        int best = -1;
        for (int i = 0; i < t.Count; i++)
        {
            if (t[i].Kind == ManyKind.Unknown || t[i].NoTarget) continue;
            if (best < 0 || Better(t[i], t[best], melee)) best = i;
        }
        if (best >= 0 && t[best].Id != m.TargetId) { m.TargetId = t[best].Id; m.TargetAt = now; }
        else if (best >= 0 && held < 0) m.TargetAt = now;
        else if (best >= 0) m.TargetAt = now;   // re-picked the same one: held again
        return best;
    }
    static bool Better(in ManyThreat a, in ManyThreat b, bool melee)
    {
        if (melee)
        {
            if (a.StrikeOpen != b.StrikeOpen) return a.StrikeOpen;
            if ((a.Kind == ManyKind.Guess) != (b.Kind == ManyKind.Guess)) return b.Kind == ManyKind.Guess;
            return a.Dist < b.Dist;
        }
        if (a.LineOpen != b.LineOpen) return a.LineOpen;
        if ((a.Kind == ManyKind.Guess) != (b.Kind == ManyKind.Guess)) return b.Kind == ManyKind.Guess;
        bool aLast = a.Kind == ManyKind.Charge && !a.Window, bLast = b.Kind == ManyKind.Charge && !b.Window;
        if (aLast != bLast) return !aLast;
        if (a.HitsLeft != b.HitsLeft) return a.HitsLeft < b.HitsLeft;
        return a.Dist < b.Dist;
    }

    // the near / fast hysteresis of each threat (design 3.3, I4) and the damage seen (3.8, N3); the threats gone are forgotten
    public static void Update(IReadOnlyList<ManyThreat> t, ManyMemory m, float now, float walkEff, CombatScriptParams P)
    {
        foreach (var f in m.Foes.Values) f.Seen = false;
        for (int i = 0; i < t.Count; i++)
        {
            if (!m.Foes.TryGetValue(t[i].Id, out var f)) { f = new ManyMemory.Foe(); m.Foes[t[i].Id] = f; }
            f.Seen = true; f.SeenAt = now;
            float band = t[i].Band;
            f.Near = f.Near ? t[i].Dist <= band + P.BandExit : t[i].Dist < band;
            if (t[i].Chase >= walkEff) { f.Fast = true; f.FastLowSince = -1f; }
            else if (f.Fast)
            {
                if (t[i].Chase < P.ManyFastExit * walkEff) { if (f.FastLowSince < 0f) f.FastLowSince = now; if (now - f.FastLowSince >= P.ManyFastExitSeconds) f.Fast = false; }
                else f.FastLowSince = -1f;
            }
            if (f.LastHp >= 0 && t[i].Hp >= 0 && t[i].Hp < f.LastHp) { m.DamageSum += f.LastHp - t[i].Hp; m.DmgAt = now; }
            if (t[i].Hp >= 0) f.LastHp = t[i].Hp;
        }
        List<int> gone = null;
        foreach (var kv in m.Foes) if (!kv.Value.Seen && now - kv.Value.SeenAt >= 1.5f) (gone ?? (gone = new List<int>())).Add(kv.Key);   // 검수 1 사소 2: kept 1.5 s (a blinking target keeps its hysteresis and its health)
        if (gone != null) foreach (int k in gone) m.Foes.Remove(k);
        int n = 0; for (int i = 0; i < t.Count; i++) if (t[i].Kind != ManyKind.Unknown) n++;
        if (n > m.FoesMax) m.FoesMax = n;
    }

    // design 3.6: back to the ranged weapon — the way away open ReopenRun for ManyReopenSeconds, no dodge, the arm usable, the back count
    // and the swap's gap (AICombatFire.ManyBackOk)
    public static bool ReopenDue(float run, bool dodging, ManyMemory m, float now, bool armOk, int backs, float sinceSwap, CombatScriptParams P)
    {
        if (dodging || run < P.ReopenRun - 1e-3f) { m.ReopenSince = -1f; return false; }
        if (m.ReopenSince < 0f) m.ReopenSince = now;
        return now - m.ReopenSince >= P.ManyReopenSeconds - 1e-4f && AICombatFire.ManyBackOk(armOk, backs, sinceSwap, P);
    }

    // ---- one frame (design 3: the layers in order)
    public static ManyFrameOut Frame(in ManyFrameIn i, ManyMemory m, CombatScriptParams P)
    {
        var o = new ManyFrameOut { ShotWhy = "", TargetId = -1, DodgeBy = -1, Pick = "" };
        var t = i.T;
        float dt = m.LastAt >= 0f ? Math.Max(0f, Math.Min(0.25f, i.Now - m.LastAt)) : 0f; m.LastAt = i.Now; m.Time += dt;
        Update(t, m, i.Now, i.WalkEff, P);
        // 재검수 2 중요 1: a walk asked for last frame that does not move (a body, a corner the map calls open, a slope) is no way
        if (m.LastMoved)
        {
            if (m.WalkSince < 0f || Dist(i.MeX, i.MeY, m.WalkFromX, m.WalkFromY) >= P.ManyStuckTiles) { m.WalkSince = i.Now; m.WalkFromX = i.MeX; m.WalkFromY = i.MeY; m.Stuck = false; }
            else if (i.Now - m.WalkSince >= P.ManyStuckSeconds - 1e-4f) { if (!m.Stuck) m.StuckAt = i.Now; m.Stuck = true; }
        }
        else if (!m.Stuck) m.WalkSince = -1f;
        else if (i.Now - m.StuckAt >= 2f * P.ManyStuckSeconds) { m.Stuck = false; m.WalkSince = -1f; }   // standing since: the walk is tried again
        o.Stuck = m.Stuck; if (m.Stuck) m.StuckFrames++;
        o.CornerWhy = "";
        o.BandMin = float.MaxValue;
        int cornerNearN = 0;
        float nearestCorner = float.MaxValue, nd = float.MaxValue;
        for (int k = 0; k < t.Count; k++)
        {
            if (!m.Foes.TryGetValue(t[k].Id, out var f)) continue;
            if (t[k].Kind != ManyKind.Unknown) o.BandMin = Math.Min(o.BandMin, t[k].Dist - t[k].Band);
            if (f.Near) { o.NearN++; if (f.Fast && t[k].Kind != ManyKind.Unknown) o.FastN++; }
            if (!CornerMeleePressure(t[k])) continue;
            nearestCorner = Math.Min(nearestCorner, t[k].Dist);
            if (f.Near) { cornerNearN++; nd = Math.Min(nd, t[k].Dist); }
        }
        int tg = PickTarget(t, m, i.Now, i.InMelee, P);
        o.TargetId = tg >= 0 ? t[tg].Id : -1;
        // the way away (the kite, the corner, the reopen): looked at every frame
        float ax, ay, arun, bestRun, wbx = 0f, wby = 0f; string apick;
        if (P.ManyWay == 0) AwayDir(i.MeX, i.MeY, t, i.G, P, out ax, out ay, out arun, out apick, out bestRun, P.ReopenLook);   // the run looked at ReopenLook (the corner's no-gain and the reopen read the same)
        else
        {
            AwayShared(i.MeX, i.MeY, t, i.G, P, m, P.ReopenLook, Math.Max(P.ReopenLook, P.OrbitLook), P.ManyWay == 1, out ax, out ay, out arun, out apick, out bestRun, out bool wideTaken, out wbx, out wby, out int fr);
            o.FreeRuns = fr; if (wideTaken) o.WayKind = 1;
        }
        o.Run = arun; o.BestRun = bestRun; o.LastWayKind = m.KiteWayKind; o.LastWayDeg = m.KiteWayDeg;
        bool canMoveAway = apick != "none" && bestRun >= P.ManyShortWay - 1e-3f && !m.Stuck;

        // 1. dodge
        int u = Urgent(t), hazardN = 0;
        for (int k = 0; k < t.Count; k++) if (t[k].Hazard) hazardN++;
        if (u >= 0)
        {
            // a dodge's walk that does not move: its way is shut until I move or the walk is tried again
            if (!m.Stuck) m.DodgeShut = 0;
            else if (m.LastMoved && m.LastDodgeBy >= 0 && i.Now - m.DodgeShutAt >= P.ManyStuckSeconds - 1e-4f) { m.DodgeShut |= WayBit(m.LastDodgeX, m.LastDodgeY); m.DodgeShutAt = i.Now; }
            DodgePick(i.MeX, i.MeY, t, u, i.G, P, out float dx, out float dy, out bool forced, out string pick, i.DodgeWalk >= 0f ? i.DodgeWalk : i.WalkEff, i.SwingLeft, m.DodgeShut, i.Tells, i.ShotCost);
            int strike = StrikeOf(t, u, i.ShotCost != null);
            o.DodgeAsIs = strike >= 0 || TellsWeighed(t[u], i.Tells, i.ShotCost != null);
            o.Mode = ManyMode.Dodge; o.Dodging = true; o.DodgeBy = strike >= 0 ? strike : u; o.Forced = forced; o.Pick = pick; o.MoveX = dx; o.MoveY = dy; o.ShotWhy = "dodge";
            // the memory keeps the urgent one, whoever the way was picked by
            if (m.LastDodgeBy != t[u].Id) { m.Dodges++; m.DodgeChain++; if (forced) m.ForcedDodges++; }
            m.LastDodgeBy = t[u].Id; m.LastDodgeX = dx; m.LastDodgeY = dy; m.DodgeTime += dt;
            if (m.KiteRefAt >= 0f) m.KiteRefAt += dt;   // 검수 1 중요 2: the dodge's time is not the kite's
            m.ReopenSince = -1f;
            if (i.InMelee) { o.MeleeStrikeOk = false; m.DodgeTrapSince = -1f; }
            else
            {
                if (cornerNearN == 0) { m.CornerSince = -1f; m.KiteRefAt = -1f; }
                bool dodgeShortWay = bestRun < P.ManyShortWay - 1e-3f;
                bool hardTrap = (apick == "none" || m.Stuck) && (hazardN >= 2 || m.DodgeChain >= 2);
                bool shortTrap = dodgeShortWay && m.DodgeChain >= 2;
                bool trapNow = o.NearN >= 2 && cornerNearN > 0 && (hardTrap || shortTrap) && nearestCorner <= P.SwingReach - P.ApproachInside;
                if (trapNow)
                {
                    if (m.DodgeTrapSince < 0f) m.DodgeTrapSince = i.Now;
                    if (i.Now - m.DodgeTrapSince >= P.ManyCornerSeconds - 1e-4f && i.HasMelee && !i.NoStrike && !i.NoCornerMelee)
                    {
                        o.ToMelee = true;
                        o.CornerWhy = "dodgeTrap";
                        m.Cornered++;
                        m.CornerSince = -1f;
                        m.DodgeTrapSince = -1f;
                        m.KiteRefAt = -1f;
                    }
                }
                else m.DodgeTrapSince = -1f;
            }
            m.LineSpotOn = false;
            m.LastMoved = dx * dx + dy * dy > 1e-6f;
            return o;
        }
        m.LastDodgeBy = -1;
        m.DodgeTrapSince = -1f;
        m.DodgeChain = 0;

        // the melee weapon (cornered): the skill's 1:1 melee body at the target; a new swing only while every other threat is quiet
        if (i.InMelee)
        {
            m.LineSpotOn = false;
            if (i.SafeRetreat)
            {
                if (!m.SafeCornered)
                {
                    if (!canMoveAway)
                    {
                        m.SafeCornered = true;
                        if (m.Stuck)
                        {
                            m.SafeCorneredUntil = i.Now + 2f * P.ManyStuckSeconds;
                            m.SafeCorneredFromX = i.MeX;
                            m.SafeCorneredFromY = i.MeY;
                        }
                        else m.SafeCorneredUntil = -1f;
                    }
                }
                else if (apick != "none" && arun >= P.ReopenRun - 1e-3f
                    && (m.SafeCorneredUntil < 0f || i.Now >= m.SafeCorneredUntil || Dist(i.MeX, i.MeY, m.SafeCorneredFromX, m.SafeCorneredFromY) >= P.ManyStuckTiles))
                {
                    m.SafeCornered = false;
                    m.SafeCorneredUntil = -1f;
                    m.Stuck = false;
                    m.WalkSince = -1f;
                }
                if (!m.SafeCornered)
                {
                    o.Mode = ManyMode.Melee;
                    o.ToRanged = apick != "none" && ReopenDue(arun, false, m, i.Now, i.ArmOk, i.SwitchBacks, i.SinceSwap, P);
                    bool allQuiet = true;
                    for (int k = 0; k < t.Count; k++)
                        if (t[k].Kind != ManyKind.Unknown && !t[k].MeleeQuiet) { allQuiet = false; break; }
                    bool inReach = tg >= 0 && t[tg].Dist <= P.SwingReach;
                    if (allQuiet && inReach)
                    {
                        o.MeleeStrikeOk = true;
                        o.SafeRetreatStep = true;
                        o.MoveX = ax;
                        o.MoveY = ay;
                        m.CornerSince = -1f;
                        m.LastMoved = false;
                        return o;
                    }
                    o.Repositioning = true;
                    o.MoveX = ax;
                    o.MoveY = ay;
                    o.MeleeStrikeOk = false;
                    m.CornerSince = -1f;
                    m.LastMoved = true;
                    return o;
                }
            }
            else
            {
                m.SafeCornered = false;
                m.SafeCorneredUntil = -1f;
                if (i.Reposition)
                {
                    if (canMoveAway)
                    {
                        o.Mode = ManyMode.Melee;
                        o.Repositioning = true;
                        o.MoveX = ax;
                        o.MoveY = ay;
                        o.MeleeStrikeOk = false;
                        m.CornerSince = -1f;
                        m.LastMoved = true;
                        return o;
                    }
                    m.ClearReposition();
                }
            }
            o.Mode = ManyMode.Melee;
            o.MeleeStrikeOk = true;
            for (int k = 0; k < t.Count; k++) if (k != tg && t[k].Kind != ManyKind.Unknown && !t[k].MeleeQuiet) { o.MeleeStrikeOk = false; break; }
            // HEAD 결정 (D3 "물러날곳이 없으면 근접으로 바꿔서 공격"): two attacking in turn are never both quiet — after ManyMeleeRelaxSeconds with no
            // strict window the swing goes on the target's own strike gate alone (trades allowed); a foretold attack is still dodged first (above)
            if (m.MeleeOkAt < 0f) m.MeleeOkAt = i.Now;
            if (o.MeleeStrikeOk) m.MeleeOkAt = i.Now;
            else if (i.Now - m.MeleeOkAt >= P.ManyMeleeRelaxSeconds - 1e-4f) { o.MeleeStrikeOk = true; o.MeleeRelaxed = true; }
            o.ToRanged = apick != "none" && ReopenDue(arun, false, m, i.Now, i.ArmOk, i.SwitchBacks, i.SinceSwap, P);
            // HEAD 결정 (b58d4956 뒤): melee only while the sword can reach — no threat within SwingReach and the body has not closed in (moved under
            // ManyStuckTiles in ManyStuckSeconds): back to the bow (the switch-back count and gap as ever)
            float nearM = float.MaxValue; for (int k = 0; k < t.Count; k++) if (t[k].Kind != ManyKind.Unknown) nearM = Math.Min(nearM, t[k].Dist);
            if (nearM > P.SwingReach - P.ApproachInside && i.MeleeWalking)   // 검수 3: a stand on purpose (bait, waiting for its gate) is no stuck walk
            {
                if (m.MeleeWalkSince < 0f || Dist(i.MeX, i.MeY, m.MeleeFromX, m.MeleeFromY) >= P.ManyStuckTiles) { m.MeleeWalkSince = i.Now; m.MeleeFromX = i.MeX; m.MeleeFromY = i.MeY; }
                else if (i.Now - m.MeleeWalkSince >= P.ManyStuckSeconds - 1e-4f && AICombatFire.ManyBackOk(i.ArmOk, i.SwitchBacks, i.SinceSwap, P)) { o.ToRanged = true; o.NoReach = true; }
            }
            else m.MeleeWalkSince = -1f;
            m.CornerSince = -1f; m.LastMoved = false; m.Stuck = false; m.WalkSince = -1f;
            return o;
        }

        m.SafeCornered = false;
        m.SafeCorneredUntil = -1f;
        m.MeleeOkAt = -1f; m.MeleeWalkSince = -1f;
        // 2./3. the kite and the stand
        var want = o.FastN > 0 ? ManyMode.StandFast : o.NearN > 0 ? ManyMode.Kite : ManyMode.Stand;
        bool walkMode(ManyMode x) => x == ManyMode.Kite;
        if (want != m.Mode)
        {
            bool held = (m.Mode == ManyMode.Kite || m.Mode == ManyMode.Stand || m.Mode == ManyMode.StandFast) && i.Now - m.ModeAt < P.ModeHold;
            if (!held || m.Mode == ManyMode.Dodge || m.Mode == ManyMode.Cornered || m.Mode == ManyMode.Melee)
            {
                if (walkMode(want) != walkMode(m.Mode)) m.ModeFlips++;
                m.Mode = want; m.ModeAt = i.Now;
            }
        }
        o.Mode = m.Mode;
        // A blocked kite stands and shoots. Only nearby melee pressure starts the corner clock.
        // HEAD 결정 D3 (짧은 굴): every way that does not go deeper is shorter than ManyShortWay — no place to fall back to, as no way at all
        bool shortWay = bestRun < P.ManyShortWay - 1e-3f;
        bool blocked = apick == "none" || shortWay || m.Stuck;
        bool noWay = blocked && o.NearN > 0;
        bool cornerBlocked = blocked && cornerNearN > 0;
        if (cornerBlocked) { if (m.CornerSince < 0f) m.CornerSince = i.Now; } else m.CornerSince = -1f;
        // In a narrow pocket the kite can keep moving without gaining distance from melee threats inside the band.
        bool noGain = false;
        if (o.Mode == ManyMode.Kite && cornerNearN > 0)
        {
            if (m.KiteRefAt < 0f || nd >= m.KiteRefDist + P.KiteGain) { m.KiteRefAt = i.Now; m.KiteRefDist = nd; }
            else if (nd < m.KiteRefDist) m.KiteRefDist = nd;
            noGain = bestRun < P.ReopenRun - 1e-3f && i.Now - m.KiteRefAt >= P.KiteNoGainSeconds - 1e-4f;   // only where every way away is short (검수 1 중요 2: the longest, not the one picked)
        }
        else m.KiteRefAt = -1f;
        if (noGain || cornerBlocked && i.Now - m.CornerSince >= P.ManyCornerSeconds - 1e-4f)
        {
            o.Mode = ManyMode.Cornered; o.CornerWhy = m.Stuck ? "stuck" : apick == "none" ? "none" : shortWay ? "shortWay" : "noGain";
            // When stuck, switch only if the sword can reach a melee threat.
            bool reach = !m.Stuck || nearestCorner <= P.SwingReach - P.ApproachInside;   // the melee body strikes from ApproachInside within its reach
            if (!reach) o.CornerWhy += ":noReach";
            if (i.HasMelee && !i.NoStrike && !i.NoCornerMelee && reach) { o.ToMelee = true; m.Cornered++; m.CornerSince = -1f; m.KiteRefAt = -1f; m.ReopenSince = -1f; m.LineSpotOn = false; m.LastMoved = false; m.Stuck = false; m.WalkSince = -1f; return o; }
            noWay = true;   // no melee weapon: shoot where it stands (no zigzag)
        }
        bool gate = AllGate(t, out int shut, tg);
        bool oneShot = OneShotFinishOk(i, tg, P);
        if (!gate && oneShot && shut == tg) gate = true;
        bool line = tg >= 0 && t[tg].LineOpen, far = tg >= 0 && t[tg].Dist > i.ShootMax;
        if (o.Mode != ManyMode.Stand || line || o.NearN > 0 || i.NoStrike || i.SafeRetreat || i.Reposition || m.Stuck || tg < 0)
        {
            m.LineSpotOn = false;
            if (line) m.LineSeekFailAt = -99f;
        }
        string why = tg < 0 ? "noTarget" : i.NoStrike ? "retry" : !gate ? "gate:" + t[shut].Name : !line ? "line" : far ? "far" : !i.CanShoot ? "hand" : "";
        if (o.Mode == ManyMode.Kite && !noWay)
        {
            float kx = ax, ky = ay;
            if (P.ManyWay == 2 && i.G != null && i.G.Built)
            {
                int fr = o.FreeRuns;
                if (OrbitDir(i.MeX, i.MeY, t, i.G, P, m, i.Now, i.WalkEff, wbx, wby, out float ox, out float oy, out int kind, out float odeg, out float oroom, ref fr))
                {
                    kx = ox; ky = oy; o.WayDeg = odeg;
                    if (m.KiteRefAt >= 0f && oroom >= P.OrbitRoomOk) m.KiteRefAt = i.Now;   // an orbit with room resets an active no-gain clock
                }
                o.WayKind = kind; o.FreeRuns = fr;
            }
            o.MoveX = kx; o.MoveY = ky;
            o.Kited = true; m.KiteWayKind = o.WayKind; m.KiteWayDeg = o.WayDeg;   // 검수 4 사소 1: the last kite walk, for the lines of frames that do not kite
            // 중요 1: A·B by the way walked; 검수 4 중요 2: B walking AwayDir's way (narrow / back / no ground) keeps C's gate, as C walks it
            bool kiteOk = P.ManyWay == 0 || P.ManyWay == 2 && o.WayKind != 2 ? KiteShotOk(t, i.WalkEff, P, out int kw) : KiteShotOkDir(t, i.MeX, i.MeY, kx, ky, i.WalkEff, P, out kw);
            if (!kiteOk && oneShot && kw == tg)
                kiteOk = P.ManyWay == 0 || P.ManyWay == 2 && o.WayKind != 2 ? KiteShotOk(t, i.WalkEff, P, out _, tg) : KiteShotOkDir(t, i.MeX, i.MeY, kx, ky, i.WalkEff, P, out _, tg);
            if (why == "" && !m.Stuck && !kiteOk) why = "kite:" + t[kw].Name;   // 재검수 2 중요 1: not moving — the stand's gate (AllGate, above) alone
        }
        else if (i.NoStrike && o.NearN > 0 && !noWay) { o.MoveX = ax; o.MoveY = ay; }
        else if (o.Mode == ManyMode.StandFast && (i.SafeRetreat || i.Reposition))
        {
            if (!noWay && canMoveAway)
            {
                o.MoveX = ax; o.MoveY = ay;
                if (i.Reposition) o.Repositioning = true;
                bool kiteOk = P.ManyWay == 0 || P.ManyWay == 2 && o.WayKind != 2 ? KiteShotOk(t, i.WalkEff, P, out int kw) : KiteShotOkDir(t, i.MeX, i.MeY, ax, ay, i.WalkEff, P, out kw);
                if (why == "" && !m.Stuck && !kiteOk) why = "kite:" + t[kw].Name;
            }
            else if (i.Reposition) m.ClearReposition();
        }
        else if (o.Mode == ManyMode.Stand && (far || !line) && i.ShootMax > 0f && o.NearN == 0 && !i.NoStrike && !i.SafeRetreat && !i.Reposition && !m.Stuck && tg >= 0)
        {
            if (!line)
            {
                var g = i.G;
                var shotCost = i.ShotCost;
                var lineFromCb = i.LineFrom;
                float meX = i.MeX, meY = i.MeY;
                bool standCellSafe(int nx, int ny)
                {
                    if (g.IsDamageFloor(nx, ny)) return false;
                    for (int k = 0; k < t.Count; k++)
                    {
                        float safeR = t[k].Kind == ManyKind.Unknown ? P.UnknownAvoid : Math.Max(t[k].Band, t[k].Zone);
                        if (Dist(nx, ny, t[k].X, t[k].Y) < safeR || InArea(t[k], nx, ny, P)) return false;
                    }
                    return true;
                }
                bool standStepOk(float dx, float dy)
                {
                    if (g != null && g.Built)
                    {
                        if (!g.StepOk(meX, meY, dx, dy, P.StepLook, out _, out _, out _)) return false;
                        if (g.IsDamageFloor(CombatGround.TileOf(meX + dx * P.StepLook), CombatGround.TileOf(meY + dy * P.StepLook))) return false;
                    }
                    if (shotCost != null && shotCost(dx, dy) > 0) return false;
                    return true;
                }
                bool movedLine = false;
                if (m.LineSpotOn)
                {
                    bool valid = m.LineSpotId == t[tg].Id
                        && i.Now - m.LineSpotAt < P.LineSeekSeconds
                        && Dist(meX, meY, m.LineSpotX, m.LineSpotY) > 0.4f
                        && g != null && g.Built && g.IsOpen(m.LineSpotX, m.LineSpotY)
                        && standCellSafe(m.LineSpotX, m.LineSpotY);
                    if (valid)
                    {
                        bool stepArrived = Dist(meX, meY, m.LineSpotStepX, m.LineSpotStepY) <= 0.4f;
                        if (!stepArrived && g.IsOpen(m.LineSpotStepX, m.LineSpotStepY) && standCellSafe(m.LineSpotStepX, m.LineSpotStepY))
                        {
                            float dx = m.LineSpotStepX - meX, dy = m.LineSpotStepY - meY;
                            if (Norm(ref dx, ref dy) && standStepOk(dx, dy))
                            {
                                o.MoveX = dx; o.MoveY = dy; o.MoveAsIs = true;
                                movedLine = true;
                            }
                        }
                        if (!movedLine)
                        {
                            float dx = m.LineSpotX - meX, dy = m.LineSpotY - meY;
                            if (Norm(ref dx, ref dy) && standStepOk(dx, dy))
                            {
                                m.LineSpotStepX = m.LineSpotX; m.LineSpotStepY = m.LineSpotY;
                                o.MoveX = dx; o.MoveY = dy; o.MoveAsIs = true;
                                movedLine = true;
                            }
                            else m.LineSpotOn = false;
                        }
                    }
                    else m.LineSpotOn = false;
                }
                int meTx = CombatGround.TileOf(meX), meTy = CombatGround.TileOf(meY);
                bool seekCooling = m.LineSeekFailTileX == meTx && m.LineSeekFailTileY == meTy && i.Now - m.LineSeekFailAt < 0.25f;
                if (!movedLine && !m.LineSpotOn && !seekCooling && g != null && g.Built)
                {
                    int tid = t[tg].Id;
                    float tx = t[tg].X, ty = t[tg].Y;
                    Func<float, float, bool> lineFrom = lineFromCb != null
                        ? (Func<float, float, bool>)((x, y) => lineFromCb(tid, x, y))
                        : ((x, y) => AICombatFire.FireLine(x, y, tx, ty, (cx, cy) => g.IsLineShut(cx, cy) ? FireCell.Wall : FireCell.Clear, null, P).Open);
                    if (AICombatFire.FindLineSpot(g, meX, meY, tx, ty, t[tg].Zone, t[tg].Band, i.ShootMax, lineFrom, P, out int sx, out int sy, out _, out int fx, out int fy, standCellSafe))
                    {
                        float dx = fx - meX, dy = fy - meY;
                        int stepX = fx, stepY = fy;
                        bool stepOk = Norm(ref dx, ref dy) && standStepOk(dx, dy);
                        if (!stepOk && (fx != sx || fy != sy))
                        {
                            dx = sx - meX; dy = sy - meY;
                            stepX = sx; stepY = sy;
                            stepOk = Norm(ref dx, ref dy) && standStepOk(dx, dy);
                        }
                        if (stepOk)
                        {
                            m.LineSpotOn = true; m.LineSpotId = tid; m.LineSpotX = sx; m.LineSpotY = sy; m.LineSpotStepX = stepX; m.LineSpotStepY = stepY; m.LineSpotAt = i.Now;
                            m.LineSeekFailAt = -99f;
                            o.MoveX = dx; o.MoveY = dy; o.MoveAsIs = true;
                            movedLine = true;
                        }
                    }
                    if (!movedLine) { m.LineSeekFailAt = i.Now; m.LineSeekFailTileX = meTx; m.LineSeekFailTileY = meTy; }
                }
                if (!movedLine && far && PickStandApproachDir(meX, meY, t[tg].X, t[tg].Y, t, g, shotCost, P, out float smx, out float smy))
                {
                    o.MoveX = smx;
                    o.MoveY = smy;
                    o.MoveAsIs = true;
                }
            }
            else if (PickStandApproachDir(i.MeX, i.MeY, t[tg].X, t[tg].Y, t, i.G, i.ShotCost, P, out float smx, out float smy))
            {
                o.MoveX = smx;
                o.MoveY = smy;
                o.MoveAsIs = true;
            }
        }
        else if (why.StartsWith("gate", StringComparison.Ordinal) && !noWay)
        {
            // the bait (design 3.4): a threat within BaitMinTiles — one step away
            for (int k = 0; k < t.Count; k++) if (t[k].Kind != ManyKind.Unknown && t[k].Dist < P.BaitMinTiles) { o.MoveX = ax; o.MoveY = ay; break; }
        }
        o.Shoot = why == "";
        o.ShotWhy = why;
        m.LastMoved = o.MoveX * o.MoveX + o.MoveY * o.MoveY > 1e-6f;
        return o;
    }

    static readonly float[] StandApproachDeg = { 0f, 30f, -30f, 60f, -60f };

    // Picks a safe unit direction toward an out-of-range target when standing outside all enemy bands.
    static bool PickStandApproachDir(
        float meX, float meY, float targetX, float targetY,
        IReadOnlyList<ManyThreat> t, CombatGround g,
        Func<float, float, int> shotCost, CombatScriptParams P,
        out float mx, out float my)
    {
        mx = 0f; my = 0f;
        float tx = targetX - meX, ty = targetY - meY;
        if (!Norm(ref tx, ref ty)) return false;
        float look = P.StepLook;
        for (int a = 0; a < StandApproachDeg.Length; a++)
        {
            double rad = StandApproachDeg[a] * Math.PI / 180.0;
            float cs = (float)Math.Cos(rad), sn = (float)Math.Sin(rad);
            float cx = tx * cs - ty * sn;
            float cy = tx * sn + ty * cs;
            if (g != null && g.Built && !g.StepOk(meX, meY, cx, cy, look, out _, out _, out _)) continue;
            if (shotCost != null && shotCost(cx, cy) > 0) continue;
            float px = meX + cx * look, py = meY + cy * look;
            if (g != null && g.Built && g.IsDamageFloor(CombatGround.TileOf(px), CombatGround.TileOf(py))) continue;
            bool safe = true;
            for (int k = 0; k < t.Count; k++)
            {
                float safeR = t[k].Kind == ManyKind.Unknown ? P.UnknownAvoid : Math.Max(t[k].Band, t[k].Zone);
                if (Dist(px, py, t[k].X, t[k].Y) < safeR || InArea(t[k], px, py, P)) { safe = false; break; }
            }
            if (!safe) continue;
            mx = cx; my = cy;
            return true;
        }
        return false;
    }

    public static string ModeWord(ManyMode m)
    {
        switch (m)
        {
            case ManyMode.Kite: return "kite";
            case ManyMode.StandFast: return "standFast";
            case ManyMode.Dodge: return "dodge";
            case ManyMode.Melee: return "melee";
            case ManyMode.Cornered: return "cornered";
            default: return "stand";
        }
    }
    // 검수 1 중요 1: a ⑥r take's engage leave is a pass only when a flight can start (no way to run: taken, the fight's rows answer cannot-flee)
    public static bool EngagePass(bool leave, bool canFlee) => leave && canFlee;

    // the body kind of one threat by the safety valve's reading (AICombatScript.KindOk's order: charge, jump, straight shooter, melee; else
    // Guess — a boss stays Unknown)
    public static ManyKind KindOf(in CombatThreatInfo t)
    {
        if (!AICombatScript.KindOk(t, out _, out _)) return t.Boss ? ManyKind.Unknown : ManyKind.Guess;
        if (AICombatScript.CommitOk(t)) return ManyKind.Charge;
        if (AICombatKind.JumpOk(t)) return ManyKind.Jump;
        if (AICombatRange.Ok(t)) return ManyKind.Shooter;
        return ManyKind.Melee;
    }
    // a guessed kind whose hazard the jump body reads (its record's only attack is a jump; refused only by the wind-up gate, JumpTellOk):
    // its jump is read and dodged as a jump kind's, its strike is the fighting body's with the next jump as its cooldown (GuessJumpNext)
    public static bool GuessJump(in CombatThreatInfo t) => KindOf(t) == ManyKind.Guess && AICombatKind.JumpRead(t);
    // a guessed kind with no melee whose one attack is a straight shot (AICombatRange.Ok without the melee): its shot is read and dodged as a
    // straight shooter's (the shot's lane, the dodge's hazard), its strike is the fighting body's with the next shot as its cooldown (GuessShotNext)
    public static bool GuessShot(in CombatThreatInfo t)
        => KindOf(t) == ManyKind.Guess && !t.Melee && t.Range && t.RangeKnown && t.Facts == GameFactsHit.Found && (t.OtherAttacks ?? "") == "range" && !t.Jump && !t.Charge && !t.Touch && !t.Boss;
    // a guessed non-boss kind that also has a charge attack (BombScarab, GoldenBombScarab, DesertBrute, VoidCavelingBrute, RobotMiner, ...):
    // its charge anticipation/run is dodged sideways with AICombatCommit.Step(DodgeOnly) while non-charging behavior uses its Guess/melee body
    public static bool GuessCharge(in CombatThreatInfo t)
        => KindOf(t) == ManyKind.Guess && t.Charge && !t.Boss;
    // Allows blind-guess melee strike only for non-shot, non-jump guessed foes that do not self-explode.
    public static bool BlindGuessAllowed(ManyKind k, bool isBlind, bool isShot, bool isJump, string otherAttacks)
        => k == ManyKind.Guess && isBlind && !isShot && !isJump
            && (string.IsNullOrEmpty(otherAttacks) || otherAttacks.IndexOf("explode", StringComparison.Ordinal) < 0);
    // Tracks swing confirmation after a blind-guess primary press and starts the post-swing back-off once per real melee swing.
    public static bool GuessBlindStep(float now, int swingSeq, ref int lastSeq, ref float pressAt, ref float backUntil, bool primaryWanted, bool handReady, bool countsAsSwing, CombatScriptParams P)
    {
        bool swung = swingSeq != lastSeq;
        lastSeq = swingSeq;
        if (swung && countsAsSwing && pressAt >= 0f && now - pressAt <= 0.4f)
        {
            backUntil = now + P.GuessBackSeconds;
            pressAt = -99f;
            return false;
        }
        if (primaryWanted && handReady) pressAt = now;
        return primaryWanted;
    }
    // Returns whether a watched charger is currently open to take full damage (never when unread).
    public static bool ChargeWindow(ChargeView v, CommitProfile cp)
        => v != null && (!cp.NeedsCapOff || v.capOff || (!v.capKnown && v.phase == ChargePhase.Vulnerable));
    // Returns whether a ranged shot is allowed against a charger in many-combat without bypassing unread or capped-window gates.
    public static bool ChargeShotGateOk(CommitBodyState s, ChargeView v, CommitProfile cp, float dist, bool lineOpen, float shootMax, CombatScriptParams P)
    {
        bool live = v != null && (v.phase == ChargePhase.Anticipation || v.phase == ChargePhase.Charging);
        bool window = ChargeWindow(v, cp);
        return AICombatFire.CommitShot(s, v, dist, false, lineOpen, shootMax, P, out _, out _)
            || (!cp.NeedsCapOff && window && !live && lineOpen && dist <= shootMax);
    }
    // Returns whether a charger threat permits firing at other targets independently of its own target shot gate.
    public static bool ChargeGlobalShotGateOk(ChargeView v, CommitProfile cp, float dist, bool notTargetingMe, bool lineOpen, CombatScriptParams P, bool chargePassed = false)
    {
        float safeStart = cp != null && cp.SafeStart > 0f ? cp.SafeStart : CommitProfile.Brute.SafeStart;
        if (v == null) return notTargetingMe || !lineOpen || dist > safeStart;
        if (v.phase == ChargePhase.Anticipation) return !(v.aimAtMe && (lineOpen || dist <= safeStart));
        if (v.phase == ChargePhase.Charging) return chargePassed || !(v.aimAtMe && lineOpen);
        if (notTargetingMe || !lineOpen || dist >= safeStart) return true;
        float earliest = v.phase == ChargePhase.Vulnerable ? v.vulnLeft + P.ChargeCooldown
            : v.phase == ChargePhase.Recover ? v.recoverLeft + P.ChargeCooldown
            : v.phase == ChargePhase.Ready ? v.cooldownLeft : -1f;
        return earliest >= P.ShotLen + P.KeepShotSide + P.KeepShotPad;
    }
    // seconds until a straight shooter's next wind-up can start (the fighting body's CooldownLeft; -1 unknown). The game starts its cooldown
    // (AttackCooldownTimerCD, minCooldown~maxCooldown) once the shot's attack and end are over: in the wind-up 0 (one runs now); from the shot
    // to the end of the attack the cooldown's low end (it has not started); after it the timer's rest; a timer that never ran is started at
    // the next look (its low end). Timer not read: the low end after the last shot seen (sinceShot < 0: none seen → unknown). src: windup /
    // attack+low / timer / ready / new-timer / shot+low / unknown
    public static float GuessShotNext(RangePhase phase, bool cdRead, bool cdRunning, float cdLeft, float sinceShot, float cooldownMin, out string src)
    {
        float low = Math.Max(0f, cooldownMin);
        if (phase == RangePhase.Windup) { src = "windup"; return 0f; }
        if (phase == RangePhase.Shot || phase == RangePhase.After) { src = "attack+low"; return low; }
        if (cdRead)
        {
            if (!cdRunning) { src = "new-timer"; return low; }
            src = cdLeft > 0f ? "timer" : "ready"; return Math.Max(0f, cdLeft);
        }
        if (sinceShot < 0f) { src = "unknown"; return -1f; }
        src = "shot+low"; return Math.Max(0f, low - sinceShot);
    }
    // seconds until a GuessJump kind's next wind-up can start (the fighting body's CooldownLeft; -1 unknown). The game starts its cooldown
    // (AttackCooldownTimerCD, minCooldown~maxCooldown) when the landing's pause is over and its next jump waits for it: in the wind-up and
    // in the air 0 (it hits all through the air: no closing in); landed the pause's rest (stateLeft; 0 not read) + the low end; after it the
    // timer's rest (0 ready, or a timer that never ran). Timer not read: the low end after the landing seen (sinceLand < 0: none seen →
    // unknown). src: windup / air / land+low / timer / ready / landed+low / unknown
    public static float GuessJumpNext(CombatJumpPhase phase, float stateLeft, bool cdRead, bool cdRunning, float cdLeft, float sinceLand, float cooldownMin, out string src)
    {
        float low = Math.Max(0f, cooldownMin), left = Math.Max(0f, stateLeft);
        if (phase == CombatJumpPhase.Windup) { src = "windup"; return 0f; }
        if (phase == CombatJumpPhase.Air) { src = "air"; return 0f; }
        if (phase == CombatJumpPhase.Landed) { src = "land+low"; return left + low; }
        if (cdRead)
        {
            src = cdRunning && cdLeft > 0f ? "timer" : "ready";
            return cdRunning ? Math.Max(0f, cdLeft) : 0f;
        }
        if (sinceLand < 0f) { src = "unknown"; return -1f; }
        src = "landed+low"; return Math.Max(0f, low - sinceLand);
    }
    // the hit-and-run's back-off after a swing at a guessed kind with no attack to read: out of its guessed zone + DodgeEdgeHold
    public static float GuessBackTiles(float guessZone, CombatScriptParams P) => guessZone + P.DodgeEdgeHold;
    public static string KindWord(ManyKind k) => k == ManyKind.Melee ? "melee" : k == ManyKind.Jump ? "jump" : k == ManyKind.Charge ? "charge" : k == ManyKind.Shooter ? "shooter" : k == ManyKind.Guess ? "guess" : "unknown";
    // the kinds of the take line: melee:a,jump:b,charge:c,shooter:d,guess:g,unknown:u
    public static string KindsText(IReadOnlyList<ManyThreat> t)
    {
        int a = 0, b = 0, c = 0, d = 0, e = 0, gs = 0;
        foreach (var x in t) { if (x.Kind == ManyKind.Melee) a++; else if (x.Kind == ManyKind.Jump) b++; else if (x.Kind == ManyKind.Charge) c++; else if (x.Kind == ManyKind.Shooter) d++; else if (x.Kind == ManyKind.Guess) gs++; else e++; }
        return $"melee:{a},jump:{b},charge:{c},shooter:{d},guess:{gs},unknown:{e}";
    }

    // True only when a ranged dodge requests actual movement rather than a stationary Wait/Hold.
    public static bool RangeDodgeMoves(bool rangeDodgeActive, bool isShooter, bool waits, float moveX, float moveY)
        => rangeDodgeActive && isShooter && !waits && (moveX * moveX + moveY * moveY) > 1e-6f;

    // Applies an active moving ranged dodge onto a shooter threat; stationary waits leave Hazard and ShotGateOk intact.
    public static void ApplyRangeDodgeThreat(ref ManyThreat t, bool rangeDodgeActive, bool isShooter, bool waits, float moveX, float moveY)
    {
        if (!RangeDodgeMoves(rangeDodgeActive, isShooter, waits, moveX, moveY)) return;
        if (!t.Hazard) { t.Hazard = true; t.PreferX = moveX; t.PreferY = moveY; t.Need = 1f; t.HitIn = 0.2f; t.StrikeIn = 0f; t.ByShot = true; }
        t.ShotGateOk = false;
    }

    // Stops a non-dodge move that would step back into a shooter's clear lane or safe distance.
    public static bool FilterClearMove(bool dodging, bool keepsClear, ref float moveX, ref float moveY)
    {
        if (dodging || (moveX * moveX + moveY * moveY) <= 1e-6f || keepsClear) return false;
        moveX = 0f; moveY = 0f;
        return true;
    }

    // Evaluates multi-threat short-window overlap lethality and exit closing using confirmed timing and live actionLockSeconds.
    // Ignores fallback sentinel HitIn (>= 90s) and unknown damage (<= 0) so uncertainty never fabricates lethality.
    public static void EvaluateShortWindow(
        float meX, float meY, float walkEff, CombatGround g,
        IReadOnlyList<ManyThreat> threats, IReadOnlyList<int> oneHits,
        int myHp, int dotInWindow, float actionLockSeconds,
        ManyMemory mem, CombatScriptParams P,
        out bool overlapFatal, out bool exitClosing, out int overlapDmg, out int openExitsNow)
    {
        overlapFatal = false;
        exitClosing = false;
        overlapDmg = 0;
        openExitsNow = 0;
        if (threats == null || threats.Count < 2 || myHp <= 0 || walkEff <= 0.1f) return;

        float window = Math.Max(0.05f, actionLockSeconds) + Math.Max(0f, P.StartDelay);
        int dot = Math.Max(0, dotInWindow);
        int activeHits = 0;
        int sumDmg = dot;

        for (int i = 0; i < threats.Count; i++)
        {
            var t = threats[i];
            if (!t.TargetsMe || t.Kind == ManyKind.Unknown) continue;
            if (!t.Hazard || !t.HitInConfirmed) continue;
            if (t.HitIn < 0f || t.HitIn >= 89f) continue;
            if (!t.LineOpen && t.Kind == ManyKind.Shooter) continue;
            int dmg = (oneHits != null && i < oneHits.Count) ? oneHits[i] : 0;
            if (dmg <= 0) continue;
            if (t.HitIn <= window + 0.15f)
            {
                sumDmg += dmg;
                activeHits++;
            }
        }
        overlapDmg = sumDmg;

        // Count 8 cardinal/diagonal escape directions that have walkable clearance and are not closed by incoming threat zones/lanes.
        const float exitNeed = 2.0f;
        float[] dirsX = { 1f, 0.7071f, 0f, -0.7071f, -1f, -0.7071f, 0f, 0.7071f };
        float[] dirsY = { 0f, 0.7071f, 1f, 0.7071f, 0f, -0.7071f, -1f, -0.7071f };
        int openAfter = 0;
        bool hasSharedSafeStep = false;
        float stepDist = Math.Max(0.8f, Math.Min(2.2f, walkEff * Math.Max(0.20f, window)));

        for (int d = 0; d < 8; d++)
        {
            float dx = dirsX[d], dy = dirsY[d];
            if (g != null && g.Built && g.FreeRun(meX, meY, dx, dy, exitNeed) < 1.2f) continue;
            float sx = meX + dx * stepDist;
            float sy = meY + dy * stepDist;
            bool clearNow = true;
            bool clearAfter = true;
            int stepDmg = dot;
            for (int i = 0; i < threats.Count; i++)
            {
                var t = threats[i];
                if (!t.TargetsMe || t.Kind == ManyKind.Unknown) continue;
                float r = t.AreaR > 0f ? t.AreaR : t.Zone;
                float adx = sx - t.AreaX, ady = sy - t.AreaY;
                float dArea = (float)Math.Sqrt(adx * adx + ady * ady);
                bool inLane = false;
                if (t.HasLane)
                {
                    float lx = sx - t.LaneX, ly = sy - t.LaneY;
                    float proj = lx * t.LaneDX + ly * t.LaneDY;
                    if (proj >= -0.5f && proj <= 12f)
                    {
                        float perp = Math.Abs(lx * (-t.LaneDY) + ly * t.LaneDX);
                        if (perp <= t.LaneW + 0.25f) inLane = true;
                    }
                }
                if (dArea < r + 0.15f || inLane) clearNow = false;
                float close = Math.Max(0f, t.Chase) * window;
                if (dArea < r + close + 0.25f || inLane) clearAfter = false;
                if (t.Hazard && t.HitInConfirmed && t.HitIn >= 0f && t.HitIn < 89f && t.HitIn <= window + 0.15f && (dArea < r + 0.15f || inLane))
                {
                    int dmg = (oneHits != null && i < oneHits.Count) ? oneHits[i] : 0;
                    if (dmg > 0) stepDmg += dmg;
                }
            }
            if (clearNow) openExitsNow++;
            if (clearAfter) openAfter++;
            if (stepDmg < myHp && clearNow) hasSharedSafeStep = true;
        }

        if (activeHits >= 2 && sumDmg >= myHp && !hasSharedSafeStep)
            overlapFatal = true;

        if (mem != null)
        {
            bool sameSpot = mem.PrevOpenExits >= 0
                && (meX - mem.PrevOpenExitX) * (meX - mem.PrevOpenExitX) + (meY - mem.PrevOpenExitY) * (meY - mem.PrevOpenExitY) <= 4.0f;
            if (sameSpot && mem.PrevOpenExits >= 2 && openExitsNow == 1 && openAfter == 0)
                exitClosing = true;
            mem.PrevOpenExits = openExitsNow;
            mem.PrevOpenExitX = meX;
            mem.PrevOpenExitY = meY;
        }
    }
}
