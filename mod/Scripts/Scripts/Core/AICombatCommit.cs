// AICombatCommit — 전투 스크립트 2d-1a (2026-11-19): the charge body — 좌우 회피 against a charging kind (design: session
// 코어키퍼-AI-캐릭터 work/2026-11/2026-11-15-원거리스크립트-설계/design-2d.md 개정 2, 4절; 사용자 결정 2026-11-19 9.0).
// Unity-free: a pure step (one frame's reads + the memory → the input to give), so core-tests plug the same function into a
// charge duel model (CMT). The fighting body for melee kinds (Core/AICombatBody.cs) is not touched.
//
// The kinds it takes (Takes): MushroomBrute only (제안 1 — Shrooman and the cicadas are 2d-1b, each after its measurement).
// The numbers are the brute's measured ones (design 2.1): anticipation 0.50 s, the aim follows until 0.45 s, charge 6.0
// tiles/s, after it hits something it is vulnerable 3.6 s (maxDamagePerHit 0 — the only time my swings count), cooldown 1.0 s.
//
// States (design 4.2):
//   Keep      Ready / out of the window: KeepMin 3.0 ~ KeepMax 4.5 tiles from it, no swing. Where my spot has no side room
//             (both ways at a right angle to its line ≤ 1.5 tiles), an open spot within KeepSeekSteps (the same search as
//             Relocate) is walked to.
//   Back      its anticipation aims at me and it is nearer than SafeStart 2.5: straight away (the dodge's turns when blocked)
//   Hold      its anticipation aims at me from SafeStart or farther: stand (the aim follows until 0.45 s)
//   Side      the first frame it CHARGES (at me, or its locked line passes me): the side picked with AIChargeMath.Predict
//             (PickSide: ±90°, ±120°, ±60° from the way to it; free run ≥ 1.5, not hit, not 'short of me' with a hit if the
//             stop does not happen; the largest passGap). None passes: the largest passGap anyway, forced. The walk goes on to
//             the run's end; shut on the way it is picked again from there — except while running away (DodgeOnly, 달아남 중
//             맞음 고침 2026-11-20, 검수 6): shut StandGapNeed (1.65) or more off its line it stands there (SideStands), nearer
//             it is picked again, keeping to the side of the line it is on (back across: forced only).
//   Close     the window is open (capOff) and dist/Walk + 0.4 + 0.2 ≤ vulnLeft: walk to swing reach
//   Punish    in swing reach in the window: the primary — a new swing only while vulnLeft ≥ 0.5
//   Leave     the window is over (or cannot be reached): back out to KeepMin
//   Recover   it charged into nothing: as Keep
//   Relocate  (제안 7, 정함 2026-11-19) the second forced pick of a fight: the place cannot be dodged in — walk to an open spot
//             (FindOpen: a breadth-first search on the walk map, at most SearchSteps; a cell at least SearchFoeMin from it whose
//             side room at a right angle to its line is over RoomNeed). Back / Side still come first; a window that opens on the
//             way is struck as any window (review-2d1a A1, 사용자 결정 2026-11-19: the Close reckoning, no rest cap), then on. Arrived:
//             the forced count starts over. None (or the relocations of the fight used up): NoPlace — the caller runs away
//             (a non-health leave; with no way to run it fights on: 제안 6 NonHealthCannotFlee).
//             옮김 결함 고침 (2026-11-20, live-2d1a-4 narrow): the search starts where its charge stopped, often beside it — a step
//             AWAY from it may pass within SearchPathFoeMin (AwayStep); a first search shut by the cells beside it is made
//             again every RetrySeconds while its charge gap lasts (until RetryEndCooldown before its next charge may start —
//             review-2d1a-4 중-2; at most RetryMax), then NoPlace once, in the gap. The first step is judged from my body (중-1).
// Modes: Fight; Rest (제안 6, 정함: the health flight's rest — Close / Punish only when it is within RestCloseMax 3.0 tiles and
// the window reaches it; the caller ends the rest at a hit or after 8 s); DodgeOnly (제안 5: while running away — only Back
// and Side give a move, everything else is left to the flight).
using System;
using System.Collections.Generic;

public enum CommitMode { Fight, Rest, DodgeOnly }
public enum CommitBodyState { Idle, Keep, Back, Hold, Side, Close, Punish, Leave, Recover, Relocate }

// one charging kind's body numbers (2d-1a: the brute's; design 2.1 / 4.2)
public sealed class CommitProfile
{
    public float KeepMin = 3.0f, KeepMax = 4.5f;        // 제안 3: out of the window keep this far (its walk 0.5 tiles/s)
    public float SafeStart = 2.5f;                      // 제안 4: nearer than this at its anticipation → back first (side measured from 2.29 up)
    public float SwingReach = 1.3f, ApproachInside = 0.1f;
    public float CloseSwing = 0.4f, ClosePad = 0.2f;    // design 4.2: dist / Walk + one swing + a pad ≤ vulnLeft
    public float SwingMinLeft = 0.5f;                   // a new swing only with this much of the window left
    public float SideStep = 1.5f, SideFreeNeed = 1.5f, SideMargin = 0.35f;  // side walk distance, minimum free run, and clearance margin
    public float LineNear = 0.6f;                       // a charge not aimed at me: dodged when its locked line passes within HitReach + this
    public float RestCloseMax = 3.0f;                   // 제안 6 (정함): in the rest, the window is gone for only this near
    public int ForcedLimit = 2;                         // 제안 7 (정함): forced picks of a fight → the place cannot be dodged in
    public float RoomNeed = 1.5f;                       // design 4.2 / 4.8: side room over this
    public int SearchSteps = 10, KeepSeekSteps = 4;     // design 4.8 [HEAD]: the open-spot search (walk map steps)
    public float SearchFoeMin = 3.0f, SearchPathFoeMin = 1.5f, SearchMinMove = 1.0f;
    public float RelocateSeconds = 10f; public int MaxRelocations = 3;
    public float ArriveTiles = 0.6f, StuckSeconds = 1.0f, StuckTiles = 0.3f;
    public float KeepSeekSeconds = 0.5f;                // the keep's open-spot search at most this often
    // 옮김 결함 고침 (2026-11-20, live-2d1a-4 narrow): a first search cut by the cells beside it is made again while its charge
    // gap lasts (until its next charge begins) — every RetrySeconds (the walk map's read: 0.25 s), at most RetryMax times
    // (6 s ≥ the measured gap: vulnerable 3.6 + cooldown 1.0)
    public float RetrySeconds = 0.25f; public int RetryMax = 24;
    // review-2d1a-4 중-2: the gap is over this long before its next charge may start (Ready with cooldownLeft ≤ this, or not known):
    // the measured cooldown is 1.05 s — ~0.55 s of it to back off out of its 1.5 tiles (Leave at 5.7 tiles/s) before the last
    // search, and the flight then has this 0.5 s + its anticipation 0.5 s before the charge runs
    public float RetryEndCooldown = 0.5f;
    public float EndHitSeconds = 0.25f;                 // a hit within this after the charge's run ends is still its hit
    public float Walk = AIChargeMath.Walk, StartDelay = 0.05f;
    public float GapTie = 0.05f;                         // live-2d1a 결함 2: passGaps this close are equal (the longer walkable side is taken)
    public float WalkLookMargin = 0.45f;                 // live-2d1a 결함 2: free run − this = what the walk covers (look-ahead 0.7 − the run's 0.25 step)
    public float KeepHoldSeconds = 10f;                  // live-2d1a 결함 3: a held brute alive within LightTiles keeps the fight this long after it last targeted / hit me
    // per-kind charge kinematics & timing (defaults match MushroomBrute 3180)
    public float Anticipation = AIChargeMath.Anticipation;
    public float LockAt = AIChargeMath.LockAt;
    public float ChargeSpeed = AIChargeMath.Speed;
    public bool SpeedRead;                               // ChargeSpeed is this kind's own, not the default
    public float MaxRun = AIChargeMath.MaxRun;
    public float HitReach = AIChargeMath.HitReach;
    public float Vulnerable = AIChargeMath.Vulnerable;
    public float CollidePause = 0.8f;
    public float CooldownAfter = AIChargeMath.CooldownAfter;
    public bool NeedsCapOff = true;
    public string Source = "default:brute";
    public static readonly CommitProfile Brute = new CommitProfile();

    // Per-kind charge profile from AIGameFacts (falls back to Brute defaults for missing fields).
    public static CommitProfile FromFacts(GameFactsMonster gm)
    {
        var p = new CommitProfile();
        if (gm == null) return p;
        GameFactsAttack ca = null;
        foreach (var a in gm.attacks) { if (a.kind == "charge") { ca = a; break; } }
        if (ca == null) return p;
        if (ca.tell.HasValue && ca.tell.Value > 0f)
        {
            p.Anticipation = ca.tell.Value;
            p.LockAt = Math.Max(0f, ca.tell.Value - 0.05f);
        }
        if (gm.walkTilesPerSec.HasValue && gm.walkTilesPerSec.Value > 0f && ca.chargeSpeedMultiplier.HasValue && ca.chargeSpeedMultiplier.Value > 0f)
        {
            p.ChargeSpeed = gm.walkTilesPerSec.Value * ca.chargeSpeedMultiplier.Value;
            p.SpeedRead = true;
        }
        if (ca.active.HasValue && ca.active.Value >= 0f)
            p.MaxRun = ca.active.Value;
        if (ca.hitRadius.HasValue && ca.hitRadius.Value > 0f)
            p.HitReach = ca.hitRadius.Value + 0.3f;
        float col = ca.chargeCollideSec.HasValue && ca.chargeCollideSec.Value >= 0f ? ca.chargeCollideSec.Value : 0f;
        float vul = ca.chargeVulnerableSec.HasValue && ca.chargeVulnerableSec.Value >= 0f ? ca.chargeVulnerableSec.Value : 0f;
        float end = ca.chargeEndAttackSec.HasValue && ca.chargeEndAttackSec.Value >= 0f ? ca.chargeEndAttackSec.Value : 0f;
        if (ca.chargeCollideSec.HasValue || ca.chargeVulnerableSec.HasValue || ca.chargeEndAttackSec.HasValue)
        {
            p.CollidePause = col;
            p.Vulnerable = vul > 0f ? col + vul + end : 0f;
        }
        if (gm.objectId == 3180)
            p.CooldownAfter = AIChargeMath.CooldownAfter;
        else if (ca.cooldownMin.HasValue && ca.cooldownMin.Value > 0f)
            p.CooldownAfter = ca.cooldownMin.Value;
        p.NeedsCapOff = gm.hasDamageCap == true && gm.maxDamagePerHit.HasValue && gm.maxDamagePerHit.Value > 0;
        p.SideStep = gm.objectId == 3180 ? 1.5f : Math.Max(1.5f, p.HitReach + p.SideMargin + 0.5f);
        float tClear = p.StartDelay + (p.HitReach + p.SideMargin) / AIChargeMath.Walk;
        float needStart = AIChargeMath.Run(tClear, p.ChargeSpeed) + p.HitReach + 0.15f;
        p.SafeStart = gm.objectId == 3180 ? 2.5f : Math.Max(2.5f, needStart);
        p.Source = "facts:" + gm.objectId;
        return p;
    }

    public string Text() => $"ant={Anticipation:0.00} spd={ChargeSpeed:0.0} run={MaxRun:0.0} reach={HitReach:0.00} vuln={Vulnerable:0.0} col={CollidePause:0.0} cd={CooldownAfter:0.0} cap={(NeedsCapOff ? 1 : 0)} src={Source}";
}

public struct CommitBodyIn
{
    public float Now;
    public V2 Me;
    public bool HasTarget; public V2 Foe;
    public ChargeView View;          // AIChargeWatch.View (null: not read — the body keeps its distance only)
    public int ChargeN;              // its charge number (AIChargeWatch)
    public bool CapOff;              // its maxDamagePerHit is 0: my swings count (the window)
    public CombatGround Ground;      // the walk map (null: everything is open)
    public bool HandReady;           // the melee weapon is in the hand
    public bool HurtNow;             // my health dropped this frame
    public CommitMode Mode;
    public bool SafeRetreat;         // suppress approach/close and KeepMax walk-in when low-hit cannot-flee
    public int FoeId;                // 검수 6 사소-2: the brute (entity index) — DodgeOnly keeps a stand for its own charge only (the duel leaves it 0)
    public float SwingReachOverride; // > 0 overrides P.SwingReach for this frame
}

public struct CommitBodyOut
{
    public CommitBodyState State;
    public float MoveX, MoveY, FaceX, FaceY;
    public bool Primary;
    public bool Dodge; public string DodgeKind;          // DodgeOnly: Back / Side gives this move ("back" | "side")
    // events of this frame (the lines)
    public bool ChargeGo; public float GoDist, GoFree; public string GoPick, GoPred; public bool GoForced;
    // 달아남 중 맞음 고침 / 검수 6 중-2: the side picked again because its walk was shut — said when the pick changes (Repick*:
    // the walk along the old side, the line gap then); the fleeing stand (Stand*), once a charge
    public bool SideRepick, RepickForced; public string RepickPick, RepickPred; public float RepickWalked, RepickGap;
    public bool SideStandStart; public float StandWalked, StandGap;
    public bool ChargeEnd; public int EndN; public bool EndHit, EndConnected; public float EndPassGap, EndRun, EndStopDist; public V2 EndStopAt;
    public int EndRepicks;                               // 검수 6 중-2: the side picked again during the ended charge (every time, said or not)
    public bool RelocateStart, RelocateArrived, RelocateAgain, NoPlace, RelocateRetry, RetryDropped; public string RelWhy; public int RelSteps; public float RelRoom; public int RelX, RelY;
    public bool PunishEnd; public string PunishEndBy;
}

// the body's memory of one fight (kept in CombatScriptState: a restarted skill keeps the counts)
public sealed class CommitBodyMemory
{
    public CommitBodyState State = CommitBodyState.Idle; public float Since;
    public int BackN = -1; public int BackFoe = -1;      // charge number and foe id the back-off belongs to
    public int SideN = -1; public V2 SideDir; public bool SideForced;
    // 달아남 중 맞음 고침 (2026-11-20, live-2d1a-6 rest1 #7) / 검수 6: where the side walk of this pick began, the stand (fleeing:
    // the walk shut with the line far enough), the picks again of this charge (SideRepicks; SidePick: the sides taken in it, "|+90|-60|") and
    // whose charge the stand is (SideFoe — 사소-2: another brute with the same charge number does not inherit it)
    public V2 SideFrom; public bool SideStand; public int SideRepicks; public string SidePick = ""; public int SideFoe = -1;
    public int TrackN = -1; public bool TrackHurt; public V2 TrackFrom; public float TrackEndAt = -1f; public bool TrackConnected; public V2 TrackStopAt; public float TrackGap;
    public int Forced, ForcedTotal, Relocations, ChargeEnds, ChargeHits, Gos;
    public bool Relocating; public int RelX, RelY; public List<(int x, int y)> RelPath; public int RelIdx; public float RelAt = -1f, RelMoveAt = -1f; public V2 RelMoveFrom;
    public bool Seeking; public int SeekX, SeekY; public List<(int x, int y)> SeekPath; public int SeekIdx; public float SeekAt = -99f;
    public bool InWindow; public float ArriveVuln = -1f;
    public float StartDist = -1f; public bool WindowOnRelocate;   // review-2d1a 꼭-2: the distance the window's walk started from; A1: the window came while relocating
    public float RelPausedAt = -1f;                       // review A1: the relocation paused for a window (its 10 s clock stops meanwhile)
    // 옮김 결함 고침 (2026-11-20): the first search found nothing for the cells beside it — searched again in its charge gap
    public bool Retrying; public int RetryN, RetryTries, RetryCut; public float RetryFrom = -1f, RetryAt = -1f;
    // review-2d1a 좋음-3: a retake keeps the counts (H15) and drops what was under way (an old path, an old close, an old window)
    public void ClearTransient()
    {
        State = CommitBodyState.Idle; Since = 0f; BackN = -1; BackFoe = -1; SideN = -1; SideFoe = -1; SideForced = false; SideStand = false; TrackN = -1; TrackHurt = false; TrackEndAt = -1f; TrackConnected = false;
        Relocating = false; RelPath = null; RelIdx = 0; RelAt = -1f; RelMoveAt = -1f; RelPausedAt = -1f; Seeking = false; SeekPath = null; SeekAt = -99f;
        InWindow = false; ArriveVuln = -1f; StartDist = -1f; WindowOnRelocate = false; Retrying = false; RetryTries = 0;
    }
    public void Reset()
    {
        State = CommitBodyState.Idle; Since = 0f; BackN = -1; BackFoe = -1; SideN = -1; SideFoe = -1; SideForced = false; SideStand = false; TrackN = -1; TrackHurt = false; TrackEndAt = -1f; TrackConnected = false;
        Forced = 0; ForcedTotal = 0; Relocations = 0; ChargeEnds = 0; ChargeHits = 0; Gos = 0;
        Relocating = false; RelPath = null; RelIdx = 0; RelAt = -1f; RelMoveAt = -1f; Seeking = false; SeekPath = null; SeekAt = -99f; InWindow = false; ArriveVuln = -1f;
        RelPausedAt = -1f; StartDist = -1f; WindowOnRelocate = false; Retrying = false; RetryTries = 0;
    }
}

// one open spot (FindOpen)
public struct CommitSpot
{
    public bool Found; public int X, Y, Steps; public float Room, FoeDist;
    public List<(int x, int y)> Path;   // the cells to walk, the first step first, the spot last
    public int ZoneCut;                 // 옮김 결함 고침: open cells never reached because they are within SearchPathFoeMin of it and not away from it
}

public static class AICombatCommit
{
    // Damage-cap window exists only on MushroomBrute (DamageReductionCD.maxDamagePerHit = 1 outside vulnerable).
    public static bool HasCapWindow(string kind) => kind == "MushroomBrute";
    // Named pure-charge kinds handled by the charge body (also extended dynamically via PureCharge).
    public static bool Takes(string kind) => kind == "MushroomBrute" || kind == "MushroomEnemy" || kind == "Mimite";
    public static bool PureCharge(bool charge, bool melee, bool jump, bool range, bool touch, bool boss, GameFactsHit facts, string otherAttacks)
        => charge && !melee && !jump && !range && !touch && !boss && facts == GameFactsHit.Found && (otherAttacks ?? "") == "charge";

    // a point the charge stops at on the walk map: a tile that cannot be walked, an object, a shut door (beyond the map: not known — open)
    public static Func<V2, bool> Blocked(CombatGround g)
    {
        if (g == null || !g.Built) return null;
        return p => { byte c = g.Cell(CombatGround.TileOf(p.x), CombatGround.TileOf(p.y)); return c == CombatGround.Tile || c == CombatGround.Object || c == CombatGround.Door; };
    }

    static V2 Rot(V2 v, float deg) { double r = deg * Math.PI / 180.0; float c = (float)Math.Cos(r), s = (float)Math.Sin(r); return new V2(v.x * c - v.y * s, v.x * s + v.y * c); }
    static float Run(CombatGround g, V2 p, V2 d, float max) => g == null || !g.Built ? max : g.FreeRun(p.x, p.y, d.x, d.y, max);

    // design 4.3 [HEAD]: the side's order (degrees from the way to it): ±90 first, ±120 (leaning back), ±60 (leaning in)
    public static readonly float[] SideAngles = { 90f, -90f, 120f, -120f, 60f, -60f };

    // design 4.3: the side to step to when it charges. A candidate passes: free run ≥ SideFreeNeed, the prediction of walking
    // SideStep there (StartDelay late) is no hit, and not 'short of me' with a hit if that stop does not happen (S2 ② R2 #1).
    // Of those the largest passGap. None: the largest passGap of all (a candidate with some free run first) — forced.
    // 검수 6 의견 2: keepSide (+1 / -1: the side of its line my body is on, by Cross(its way, me - it); 0: any) — a side that
    // goes back across the line does not pass (only the forced fallback may take it): the pick again of a shut walk while running away
    public static V2 PickSide(ChargeView v, V2 me, CombatGround g, CommitProfile P, out string pick, out float free, out string pred, out bool forced, int keepSide = 0)
    {
        V2 d = v != null && v.dir.Len > 0.5f ? v.dir : (v != null ? (me - v.pos).Norm : new V2(1f, 0f));
        if (d.Len < 0.5f) d = new V2(1f, 0f);
        V2 toFoe = d * -1f;
        var blocked = Blocked(g);
        int best = -1, fb = -1; float bestGap = -1f, bestRun = -1f, bestRoom = -1f, fbGap = -2f, fbRun = -1f;
        var runs = new float[SideAngles.Length]; var preds = new ChargePrediction[SideAngles.Length];
        for (int k = 0; k < SideAngles.Length; k++)
        {
            V2 c = Rot(toFoe, SideAngles[k]);
            // live-2d1a 결함 2: the walk stops where its look-ahead (StepLook 0.7) meets a shut cell, ~0.45 short of the free run
            // the cells show — the side is reckoned with the distance the body can really walk (the live run's -90 had 1.5 free,
            // walked ~0.8 and was hit in 7 of 9 while the prediction said miss1.5)
            float run = Walkable(Run(g, me, c, P.SideStep + 0.5f + P.WalkLookMargin), P);
            runs[k] = run;
            var pr = v != null ? AIChargeMath.PredictWith(v, me, me + c * Math.Max(0.25f, Math.Min(P.SideStep, run)), P.StartDelay, blocked, P.Anticipation, P.LockAt, P.ChargeSpeed, P.MaxRun, P.HitReach) : default;
            preds[k] = pr;
            bool ok = SideOk(run, pr, P) && !(keepSide != 0 && V2.Dot(c, d.Left) * keepSide < -1e-3f);
            float gap = pr.hitsMe ? -1f : pr.passGap;
            // live-2d1a 결함 2: passGaps within GapTie are one — the side with more room to walk wins (the ±90 order alone sent the
            // body toward a near wall on one side only: a left-right asymmetry)
            // then the side with more room beyond (the walk map's free run, up to its edge) — a wall nearer on one side sends the
            // step the other way, mirrored places pick mirrored sides
            float room = ok ? Run(g, me, c, g != null && g.Built ? g.Half : 7f) : 0f;
            bool tie = Math.Abs(gap - bestGap) <= P.GapTie;
            if (ok && (best < 0 || gap > bestGap + P.GapTie || tie && room > bestRoom + 1e-4f || tie && Math.Abs(room - bestRoom) <= 1e-4f && run > bestRun + 1e-4f)) { best = k; bestGap = gap; bestRun = run; bestRoom = room; }
            // forced: a side with some free run (0.5) first, then the larger passGap, then the longer run
            bool fbBetter;
            if (fb < 0) fbBetter = true;
            else if ((run >= 0.5f) != (fbRun >= 0.5f)) fbBetter = run >= 0.5f;
            else fbBetter = gap > fbGap + 1e-4f || (Math.Abs(gap - fbGap) <= 1e-4f && run > fbRun + 1e-4f);
            if (fbBetter) { fb = k; fbGap = gap; fbRun = run; }
        }
        forced = best < 0;
        int pickK = forced ? fb : best;
        pick = (SideAngles[pickK] > 0f ? "+" : "") + SideAngles[pickK].ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        free = runs[pickK];
        pred = AIChargeMath.Code(preds[pickK]);
        return Rot(toFoe, SideAngles[pickK]);
    }

    // live-2d1a 결함 2: the distance a walk really covers along a free run of the walk map (the step's look-ahead stops it short)
    public static float Walkable(float freeRun, CommitProfile P) => Math.Max(0f, freeRun - P.WalkLookMargin);

    // design 4.3: one side passes — its free run, no hit, and not 'short of me' with a hit if that stop does not happen
    public static bool SideOk(float run, in ChargePrediction pr, CommitProfile P) => run >= P.SideFreeNeed && !pr.hitsMe && (!pr.shortOfMe || pr.elseTHit < 0f);

    // 달아남 중 맞음 고침 (2026-11-20, live-2d1a-6 rest1 #7 — pick=+90 pred=miss2.1, hit at passGap 0.39): the side walk goes on
    // for the whole run. Shut on the way (design 4.3-4) the side is picked again from there — from a spot off its line the other
    // side points back across the line, its prediction looks at a 1.5-tile step only while the walk goes on to the run's end: the
    // body is carried back into the run. While RUNNING AWAY (DodgeOnly) a shut walk stands there to the run's end when its line
    // is far enough now (검수 6 중-1: the line gap, not the distance walked — the charge does not steer, so a body standing
    // StandGapNeed off its line stays out of it; nearer, the side is picked again, never back across the line unless forced).
    // StandGapNeed = HitReach + LineNear (1.05 + 0.6 = 1.65): the width within which a charge not aimed at me is already dodged
    // (lineOnMe) — a stand never rests where the body would start a dodge from. The duel (Fight / Rest) is not changed.
    public static float StandGapNeed(CommitProfile P) => P.HitReach + P.LineNear;
    public static bool SideStands(CommitMode mode, bool shut, float lineGap, CommitProfile P) => mode == CommitMode.DodgeOnly && shut && lineGap >= StandGapNeed(P);
    // the side of its line my body is on (+1 left of its way, -1 right, 0 on it within 0.1): the pick again keeps to it
    public static int LineSide(ChargeView v, V2 me) { if (v == null || v.dir.Len < 0.5f) return 0; float c = V2.Cross(v.dir, me - v.pos); return c > 0.1f ? 1 : c < -0.1f ? -1 : 0; }
    // 검수 6 중-1 (b): the walk along the side, measured along it (a turned walk is not counted as the side's)
    public static float SideWalked(V2 me, CommitBodyMemory m) => V2.Dot(me - m.SideFrom, m.SideDir);

    // design 4.2 / 4.8: the side room of a spot — at a right angle to the line from the enemy to it, the longer free run (at most need + 0.5)
    // review-2d1a-3 확인 3: the same walkable distance as the side pick (free run − WalkLookMargin) — a spot found "open" is one
    // the side pick can step from
    public static float Room(CombatGround g, V2 spot, V2 foe, CommitProfile P)
    {
        V2 l = (spot - foe).Norm; if (l.Len < 0.5f) l = new V2(1f, 0f);
        V2 a = l.Left, b = a * -1f;
        float max = P.RoomNeed + 0.5f + P.WalkLookMargin;
        return Walkable(Math.Max(Run(g, spot, a, max), Run(g, spot, b, max)), P);
    }

    static readonly int[] Dx = { 1, -1, 0, 0, 1, 1, -1, -1 }, Dy = { 0, 0, 1, -1, 1, -1, 1, -1 };

    // 옮김 결함 고침 (2026-11-20, live-2d1a-4 narrow — the search began 0.2~0.8 tiles from it in a 1-tile corridor and could not
    // leave its own cell): a step that goes AWAY from it — the step's way has a positive part along the line from it to the cell
    // stepped from (dot > 0). Then the straight walk between the two cell centres is never nearer to it than where it starts
    // (no step toward it, and none past it to its other side: passing it puts the nearest point inside the step, dot ≤ 0), and
    // the distance grows with every such step.
    // review-2d1a-4 중-1 (HEAD (b)): the FIRST step is judged from where my body is, not my cell's centre — the body walks
    // straight from there to the first cell (FollowPath). A body on the far side of it from the room (narrow3: the body 0.19
    // past it along the corridor) gets no way past it: the search is made again / no place / the flight, as before. The later
    // steps run between cell centres, as the path does.
    public static bool AwayStep(V2 from, V2 to, V2 foe) => V2.Dot(to - from, from - foe) > 1e-4f;
    // the step from `from` (my body at the start, else a cell centre) to `to` may be walked: out of its SearchPathFoeMin, or away from it
    public static bool StepClear(V2 from, V2 to, V2 foe, bool first, CommitProfile P)
        => !((to - foe).Len <= P.SearchPathFoeMin || first && (from - foe).Len <= P.SearchPathFoeMin) || AwayStep(from, to, foe);

    // review-2d1a-4 중-2: its charge gap is closing — the gap is Vulnerable / Recover, and Ready while more than RetryEndCooldown
    // of its cooldown is known to be left; anything else (a short or unknown cooldown, no view, another phase) closes it
    public static bool GapClosing(ChargeView v, CommitProfile P)
        => !(v != null && (v.phase == ChargePhase.Vulnerable || v.phase == ChargePhase.Recover || v.phase == ChargePhase.Ready && v.cooldownLeft > P.RetryEndCooldown));

    // 옮김 결함 고침: a search that found nothing only because of the cells beside it — some were left out, and the same search
    // with them walkable (besideOk) finds a spot. Then it is made again in its charge gap; else (a long corridor with no room:
    // the trap) no place at once, as before
    public static bool ShutByIt(in CommitSpot spot, in CommitBodyIn i, CommitProfile P)
        => !spot.Found && spot.ZoneCut > 0 && FindOpen(i.Ground, i.Me, i.Foe, P, P.SearchSteps, true).Found;

    // design 4.8 [HEAD] (제안 7): the nearest open spot by walk-map steps — breadth-first over open cells (8 ways; a diagonal
    // needs both cells beside it open), at most maxSteps; the cells walked stay more than SearchPathFoeMin from it, except a
    // step away from it (AwayStep — 옮김 결함 고침 2026-11-20: from a start beside it the way out leads away, never toward it
    // or past it; the first step from my body — review-2d1a-4 중-1). A spot: at least SearchFoeMin from it, more than SearchMinMove from me, side room (Room) over RoomNeed.
    // Of the nearest step count, the largest room. No walk map: none. ZoneCut: the open cells left out for being beside it.
    // besideOk: those cells walkable too (only ShutByIt asks it: is it the cells beside it that shut the way?).
    public static CommitSpot FindOpen(CombatGround g, V2 me, V2 foe, CommitProfile P, int maxSteps, bool besideOk = false)
    {
        var r = new CommitSpot();
        if (g == null || !g.Built) return r;
        int sx = CombatGround.TileOf(me.x), sy = CombatGround.TileOf(me.y);
        var step = new Dictionary<(int, int), int>(); var from = new Dictionary<(int, int), (int, int)>();
        var q = new Queue<(int x, int y)>();
        step[(sx, sy)] = 0; q.Enqueue((sx, sy));
        int foundSteps = int.MaxValue; (int x, int y) bestCell = (0, 0); float bestRoom = -1f, bestFoe = 0f;
        HashSet<(int, int)> cut = null;
        while (q.Count > 0)
        {
            var c = q.Dequeue(); int s = step[c];
            if (s > foundSteps) break;
            if (s > 0)
            {
                var p = new V2(c.x, c.y);
                float fd = (p - foe).Len;
                if (fd >= P.SearchFoeMin && (p - me).Len > P.SearchMinMove)
                {
                    float room = Room(g, p, foe, P);
                    if (room > P.RoomNeed + 1e-4f && (s < foundSteps || room > bestRoom + 1e-4f)) { foundSteps = s; bestCell = c; bestRoom = room; bestFoe = fd; }
                }
            }
            if (s >= maxSteps) continue;
            for (int k = 0; k < 8; k++)
            {
                int nx = c.x + Dx[k], ny = c.y + Dy[k];
                if (step.ContainsKey((nx, ny)) || !g.IsOpen(nx, ny)) continue;
                if (k >= 4 && !(g.IsOpen(c.x + Dx[k], c.y) && g.IsOpen(c.x, c.y + Dy[k]))) continue;
                if (!besideOk && !StepClear(s == 0 ? me : new V2(c.x, c.y), new V2(nx, ny), foe, s == 0, P)) { (cut ??= new HashSet<(int, int)>()).Add((nx, ny)); continue; }
                step[(nx, ny)] = s + 1; from[(nx, ny)] = c; q.Enqueue((nx, ny));
            }
        }
        if (cut != null) foreach (var k in cut) if (!step.ContainsKey(k)) r.ZoneCut++;   // reached another way: not cut
        if (foundSteps == int.MaxValue) return r;
        var path = new List<(int x, int y)>();
        for (var c = bestCell; c != (sx, sy); c = from[c]) path.Add(c);
        path.Reverse();
        r.Found = true; r.X = bestCell.x; r.Y = bestCell.y; r.Steps = foundSteps; r.Room = bestRoom; r.FoeDist = bestFoe; r.Path = path;
        return r;
    }

    // straight away from it; the dodge's turns when the walk map says the way is shut (AICombatBody.PickDodge)
    static void Away(in CommitBodyIn i, V2 away, float need, ref CommitBodyOut o)
    {
        AICombatBody.PickDodge(i.Ground, i.Me.x, i.Me.y, away.x, away.y, need, out float dx, out float dy, out _);
        o.MoveX = dx; o.MoveY = dy;
    }

    // walk along a path of cells: the next cell's centre (passed when within 0.35)
    static bool FollowPath(V2 me, List<(int x, int y)> path, ref int idx, out V2 dir)
    {
        dir = new V2(0f, 0f);
        if (path == null) return false;
        while (idx < path.Count && (new V2(path[idx].x, path[idx].y) - me).Len <= 0.35f && idx < path.Count - 1) idx++;
        if (idx >= path.Count) return false;
        V2 to = new V2(path[idx].x, path[idx].y) - me;
        if (to.Len < 1e-3f) return false;
        dir = to.Norm;
        return true;
    }

    static void Set(CommitBodyMemory m, CommitBodyState s, float now) { if (m.State != s) { m.State = s; m.Since = now; } }

    public static bool Window(in CommitBodyIn i, CommitProfile P = null)
    {
        if (i.View == null) return false;
        if (P == null || P.NeedsCapOff) return i.CapOff && i.View.phase == ChargePhase.Vulnerable && i.View.vulnLeft > 0f;
        var ph = i.View.phase;
        return ph == ChargePhase.Vulnerable || ph == ChargePhase.Recover || ph == ChargePhase.Ready;
    }
    // Returns whether a charging foe has already passed behind me beyond hit reach plus clearance.
    public static bool ChargePassed(ChargeView v, V2 me, CommitProfile P)
    {
        if (v == null || v.phase != ChargePhase.Charging || v.dir.Len < 0.5f) return false;
        float clear = (P != null && P.HitReach > 0.1f ? P.HitReach : AIChargeMath.HitReach) + 0.5f;
        V2 d = me - v.pos;
        return V2.Dot(d, v.dir) < -clear && d.Len > clear;
    }
    // design 4.2: the window can be reached — dist / Walk + one swing + a pad ≤ what is left of it
    public static bool Reach(float dist, float vulnLeft, CommitProfile P) => dist / P.Walk + P.CloseSwing + P.ClosePad <= vulnLeft;

    public static CommitBodyOut Step(in CommitBodyIn i, CommitBodyMemory m, CommitProfile P)
    {
        var o = new CommitBodyOut { DodgeKind = "", GoPick = "", GoPred = "", RelWhy = "", PunishEndBy = "" };
        if (!i.HasTarget) { Set(m, CommitBodyState.Idle, i.Now); o.State = m.State; return o; }
        V2 rel = i.Foe - i.Me; float d = rel.Len;
        V2 toFoe = d > 1e-5f ? rel * (1f / d) : new V2(1f, 0f), away = toFoe * -1f;
        o.FaceX = toFoe.x; o.FaceY = toFoe.y;
        var v = i.View;
        var ph = v != null ? v.phase : ChargePhase.Other;
        bool aimMe = v != null && v.aimAtMe;

        // ---- one charge's end (the line): it was tracked (aimed at me, or its line passed me) and has left its run
        bool running = ph == ChargePhase.Anticipation || ph == ChargePhase.Charging;
        if (m.TrackN >= 0)
        {
            bool same = i.ChargeN == m.TrackN;
            // live-2d1a 결함 1: the end is marked FIRST — the hit lands on the very frame the run turns Vulnerable (it was missed: 3 of 22)
            if (m.TrackEndAt < 0f && (!same || !running))
            {
                m.TrackEndAt = i.Now; m.TrackConnected = same && ph == ChargePhase.Vulnerable; m.TrackStopAt = v != null ? v.pos : i.Foe;
                m.TrackGap = v != null ? AIChargeMath.LineGap(v, i.Me, out _) : -1f;
            }
            if (i.HurtNow && (same && running || m.TrackEndAt >= 0f && i.Now - m.TrackEndAt <= P.EndHitSeconds)) m.TrackHurt = true;
            if (m.TrackEndAt >= 0f && i.Now - m.TrackEndAt >= P.EndHitSeconds)
            {
                o.ChargeEnd = true; o.EndN = m.TrackN; o.EndHit = m.TrackHurt; o.EndConnected = m.TrackConnected; o.EndPassGap = m.TrackGap; o.EndRepicks = m.SideN == m.TrackN ? m.SideRepicks : 0;
                o.EndStopAt = m.TrackStopAt; o.EndRun = (m.TrackStopAt - m.TrackFrom).Len; o.EndStopDist = (m.TrackStopAt - i.Me).Len;
                m.ChargeEnds++; if (m.TrackHurt) m.ChargeHits++;
                m.TrackN = -1; m.TrackHurt = false; m.TrackEndAt = -1f;
            }
        }
        bool lineOnMe = false;
        if (v != null && ph == ChargePhase.Charging && !aimMe) { float gap = AIChargeMath.LineGap(v, i.Me, out bool ahead); lineOnMe = ahead && gap < P.HitReach + P.LineNear; }
        if (running && (aimMe || lineOnMe) && m.TrackN != i.ChargeN && m.TrackN < 0) { m.TrackN = i.ChargeN; m.TrackHurt = i.HurtNow; m.TrackFrom = v.pos; m.TrackEndAt = -1f; }

        // 옮김 결함 고침 (2026-11-20): the charge gap of a search made again is over — its next charge began (the charge number
        // moves on at its anticipation) and no open spot was found all through the gap: no place now (one line for all the tries)
        // (running away — DodgeOnly — another leave has the fight: the search made again is dropped)
        // (사-1: said once — the retry line has its end line)
        if (m.Retrying && i.Mode == CommitMode.DodgeOnly) { m.Retrying = false; o.RetryDropped = true; o.RelWhy = $"달아남으로 버림(다시 찾기 {m.RetryTries}번 {i.Now - m.RetryFrom:F1}초)"; }
        // review-2d1a-4 중-2: the gap is normally closed before this (GapClosing, in the cooldown); this is the fallback when
        // the cooldown was not seen (its anticipation came first)
        if (m.Retrying && i.ChargeN != m.RetryN) { m.Retrying = false; o.NoPlace = true; o.RelWhy = RetryNone(m, i.Now, P, "다음 돌진 시작"); }

        // Dodge phase: track charge number together with foe id so switching chargers never reuses another foe's side or back-off state.
        bool sameSide = m.SideN == i.ChargeN && !(i.FoeId >= 0 && m.SideFoe >= 0 && m.SideFoe != i.FoeId);
        bool sameBack = m.BackN == i.ChargeN && !(i.FoeId >= 0 && m.BackFoe >= 0 && m.BackFoe != i.FoeId);
        if (ph == ChargePhase.Charging && (aimMe || lineOnMe || sameSide) && !ChargePassed(v, i.Me, P))
        {
            bool repick = !sameSide;
            bool fleeing = i.Mode == CommitMode.DodgeOnly;
            if (m.SideStand && (!fleeing || i.FoeId != m.SideFoe)) m.SideStand = false;
            bool shut = !repick && !m.SideStand && i.Ground != null && i.Ground.Built && !i.Ground.StepOk(i.Me.x, i.Me.y, m.SideDir.x, m.SideDir.y, 0.7f, out _, out _, out _);
            float lineGap = shut && v != null ? AIChargeMath.LineGap(v, i.Me, out _) : 0f;
            if (SideStands(i.Mode, shut, lineGap, P))
            {
                m.SideStand = true; shut = false;
                o.SideStandStart = true; o.StandWalked = SideWalked(i.Me, m); o.StandGap = lineGap;
            }
            if (shut) repick = true;
            if (repick)
            {
                bool first = !sameSide;
                float walked = first ? 0f : SideWalked(i.Me, m);
                int keep = !first && fleeing ? LineSide(v, i.Me) : 0;
                m.SideDir = PickSide(v, i.Me, i.Ground, P, out string pick, out float free, out string pred, out bool forced, keep);
                m.SideFrom = i.Me; m.SideStand = false;
                if (first)
                {
                    m.SideN = i.ChargeN; m.SideForced = forced; m.Gos++; m.SideRepicks = 0; m.SidePick = "|" + pick + "|"; m.SideFoe = i.FoeId;
                    if (forced) { m.Forced++; m.ForcedTotal++; }
                    o.ChargeGo = true; o.GoDist = d; o.GoFree = free; o.GoPick = pick; o.GoPred = pred; o.GoForced = forced;
                }
                else
                {
                    m.SideRepicks++;
                    if (!m.SidePick.Contains("|" + pick + "|")) { o.SideRepick = true; o.RepickPick = pick; o.RepickPred = pred; o.RepickForced = forced; o.RepickWalked = walked; o.RepickGap = v != null ? AIChargeMath.LineGap(v, i.Me, out _) : -1f; m.SidePick += pick + "|"; }
                }
            }
            Set(m, CommitBodyState.Side, i.Now);
            if (m.SideStand) { o.MoveX = 0f; o.MoveY = 0f; } else { o.MoveX = m.SideDir.x; o.MoveY = m.SideDir.y; }
            o.Dodge = true; o.DodgeKind = "side";
            o.State = m.State; EndWindow(m, ref o, "charge");
            return o;
        }
        if (ph == ChargePhase.Anticipation && aimMe)
        {
            if (d < P.SafeStart || sameBack)
            {
                m.BackN = i.ChargeN; m.BackFoe = i.FoeId;
                Set(m, CommitBodyState.Back, i.Now);
                Away(i, away, Math.Max(1f, P.SafeStart + 0.5f - d), ref o);
                o.Dodge = true; o.DodgeKind = "back";
                o.State = m.State; EndWindow(m, ref o, "charge");
                return o;
            }
            if (i.Mode != CommitMode.DodgeOnly) { Set(m, CommitBodyState.Hold, i.Now); o.State = m.State; EndWindow(m, ref o, "charge"); return o; }
        }
        if (i.Mode == CommitMode.DodgeOnly) { o.State = CommitBodyState.Idle; return o; }

        // ---- 제안 7: the place cannot be dodged in — to an open spot (no punish on the way)
        if (ph != ChargePhase.Charging && !m.Relocating && !m.Retrying && m.Forced >= P.ForcedLimit)
        {
            m.Forced = 0;
            var spot = m.Relocations < P.MaxRelocations ? FindOpen(i.Ground, i.Me, i.Foe, P, P.SearchSteps) : new CommitSpot();
            if (spot.Found) { StartRelocate(m, spot, i.Now, i.Me); m.Relocations++; o.RelocateStart = true; Spot(ref o, spot, "forced " + P.ForcedLimit); }
            else if (m.Relocations < P.MaxRelocations && !o.NoPlace && !GapClosing(v, P) && ShutByIt(spot, i, P))
            {
                // 옮김 결함 고침 (2026-11-20): the cells beside it shut the way (it stands where its charge stopped, by me) — not
                // no place yet: searched again while its charge gap lasts (it backs off, I back off to keep away)
                m.Retrying = true; m.RetryN = i.ChargeN; m.RetryTries = 0; m.RetryCut = spot.ZoneCut; m.RetryFrom = i.Now; m.RetryAt = i.Now;
                o.RelocateRetry = true; o.RelWhy = $"걷는 칸 지도 {P.SearchSteps}걸음 안에 열린 자리 없음(야수 {P.SearchPathFoeMin:F1}칸 안 칸 {spot.ZoneCut}개 뺌)";
            }
            else { o.NoPlace = true; o.RelWhy = m.Relocations >= P.MaxRelocations ? $"옮김 {P.MaxRelocations}번 뒤 또 피할 수 없는 자리" : $"걷는 칸 지도 {P.SearchSteps}걸음 안에 열린 자리 없음"; }
        }
        else if (ph != ChargePhase.Charging && m.Retrying && !m.Relocating && (GapClosing(v, P) || i.Now - m.RetryAt >= P.RetrySeconds - 1e-4f))
        {
            // review-2d1a-4 중-2: the gap closes RetryEndCooldown before its next charge may start — one last search there, then
            // no place in the gap (the flight starts while it is in its cooldown, not on its anticipation)
            bool closing = GapClosing(v, P);
            m.RetryAt = i.Now; m.RetryTries++;
            var spot = FindOpen(i.Ground, i.Me, i.Foe, P, P.SearchSteps);
            if (spot.Found)
            {
                m.Retrying = false; StartRelocate(m, spot, i.Now, i.Me); m.Relocations++; o.RelocateStart = true;
                Spot(ref o, spot, $"forced {P.ForcedLimit} · 다시 찾기 {m.RetryTries}번째({i.Now - m.RetryFrom:F1}초 뒤)");
            }
            else if (closing || m.RetryTries >= P.RetryMax)
            {
                m.Retrying = false; o.NoPlace = true;
                o.RelWhy = RetryNone(m, i.Now, P, closing ? (v == null || v.phase != ChargePhase.Ready ? "돌진 단계 모름" : v.cooldownLeft < 0f ? "쿨다운 모름" : $"쿨다운 {v.cooldownLeft:F2}초 남음") : $"{P.RetryMax}번 다 함");
            }
        }
        float swingReach = i.SwingReachOverride > 0f ? i.SwingReachOverride : P.SwingReach;
        // review-2d1a A1 (사용자 결정 2026-11-19): a window that opens while relocating is struck as any window (the Close reckoning,
        // no 3-tile cap of the rest); the relocation waits (its clock too) and goes on when the window is over
        bool relocWindow = m.Relocating && (P.NeedsCapOff ? Window(i, P) : (ph == ChargePhase.Vulnerable && v != null && v.vulnLeft > 0f))
            && (i.SafeRetreat ? (d <= swingReach && AICombatBody.MeleeLineClear(i.Ground, i.Me.x, i.Me.y, i.Foe.x, i.Foe.y)) : (m.State == CommitBodyState.Close || m.State == CommitBodyState.Punish || Reach(d, v.vulnLeft, P)));
        if (relocWindow) { if (m.RelPausedAt < 0f) m.RelPausedAt = i.Now; }
        else if (ph != ChargePhase.Charging && m.Relocating && m.RelPausedAt >= 0f)
        {
            // the window is over: the relocation goes on from here — its clock moved on by the pause, the way found again from where the strike left me
            m.RelAt += i.Now - m.RelPausedAt; m.RelPausedAt = -1f; m.RelMoveAt = i.Now; m.RelMoveFrom = i.Me;
            var again = FindOpen(i.Ground, i.Me, i.Foe, P, P.SearchSteps);
            // re-review 좋음: the search after the window is said (a line), and a failed one does not walk the old path from a new place
            if (again.Found) { m.RelX = again.X; m.RelY = again.Y; m.RelPath = again.Path; m.RelIdx = 0; o.RelocateAgain = true; Spot(ref o, again, "window"); }
            else { m.Relocating = false; m.Forced = 0; o.NoPlace = true; o.RelWhy = "창 뒤 다시 찾은 열린 자리 없음"; }
        }
        if (ph != ChargePhase.Charging && m.Relocating && !relocWindow)
        {
            var to = new V2(m.RelX, m.RelY);
            if ((to - i.Me).Len <= P.ArriveTiles) { m.Relocating = false; m.Forced = 0; o.RelocateArrived = true; o.RelX = m.RelX; o.RelY = m.RelY; o.RelRoom = Room(i.Ground, i.Me, i.Foe, P); }
            else
            {
                bool stuck = false;
                if (m.RelMoveAt < 0f) { m.RelMoveAt = i.Now; m.RelMoveFrom = i.Me; }
                else if (i.Now - m.RelMoveAt >= P.StuckSeconds) { stuck = (i.Me - m.RelMoveFrom).Len < P.StuckTiles; m.RelMoveAt = i.Now; m.RelMoveFrom = i.Me; }
                bool timeUp = i.Now - m.RelAt >= P.RelocateSeconds;
                bool shut = m.RelPath != null && m.RelIdx < m.RelPath.Count && i.Ground != null && i.Ground.Built && !i.Ground.IsOpen(m.RelPath[m.RelIdx].x, m.RelPath[m.RelIdx].y);
                if (stuck || timeUp || shut)
                {
                    var spot = FindOpen(i.Ground, i.Me, i.Foe, P, P.SearchSteps);
                    if (spot.Found) { StartRelocate(m, spot, i.Now, i.Me); o.RelocateAgain = true; Spot(ref o, spot, stuck ? "stuck" : timeUp ? $"{P.RelocateSeconds:F0}s" : "shut"); }
                    else { m.Relocating = false; m.Forced = 0; o.NoPlace = true; o.RelWhy = "옮기다 막혔고 다시 찾은 열린 자리 없음"; }
                }
                if (m.Relocating && FollowPath(i.Me, m.RelPath, ref m.RelIdx, out V2 dir))
                {
                    Set(m, CommitBodyState.Relocate, i.Now);
                    o.MoveX = dir.x; o.MoveY = dir.y; o.State = m.State; EndWindow(m, ref o, "relocate");
                    return o;
                }
                if (m.Relocating) { m.Relocating = false; m.Forced = 0; o.RelocateArrived = true; o.RelX = m.RelX; o.RelY = m.RelY; o.RelRoom = Room(i.Ground, i.Me, i.Foe, P); }
            }
        }
        if (o.NoPlace) { Set(m, CommitBodyState.Keep, i.Now); o.State = m.State; return o; }

        // ---- the window (제안 3: strike only in it; 제안 6: in the rest only within RestCloseMax)
        if (Window(i, P))
        {
            bool inReach = d <= swingReach && AICombatBody.MeleeLineClear(i.Ground, i.Me.x, i.Me.y, i.Foe.x, i.Foe.y);
            if (i.SafeRetreat)
            {
                bool timeOk = !P.NeedsCapOff || v.vulnLeft >= P.SwingMinLeft;
                if (inReach && timeOk)
                {
                    if (!m.InWindow) { m.InWindow = true; m.ArriveVuln = -1f; m.StartDist = d; m.WindowOnRelocate = m.Relocating; }
                    if (m.ArriveVuln < 0f) m.ArriveVuln = P.NeedsCapOff ? v.vulnLeft : (ph == ChargePhase.Vulnerable ? v.vulnLeft : ph == ChargePhase.Recover ? v.recoverLeft : v.cooldownLeft);
                    Set(m, CommitBodyState.Punish, i.Now);
                    o.Primary = i.HandReady;
                    o.State = m.State; return o;
                }
                EndWindow(m, ref o, inReach ? "time" : "walk");
            }
            else if (P.NeedsCapOff)
            {
                bool going = m.State == CommitBodyState.Close || m.State == CommitBodyState.Punish;
                bool start = Reach(d, v.vulnLeft, P) && (i.Mode != CommitMode.Rest || d <= P.RestCloseMax || m.Relocating);   // review A1: no rest cap while relocating
                if (going || start)
                {
                    if (!m.InWindow) { m.InWindow = true; m.ArriveVuln = -1f; m.StartDist = d; m.WindowOnRelocate = m.Relocating; }   // review 꼭-2: where the walk to it started
                    if (inReach && v.vulnLeft >= P.SwingMinLeft)
                    {
                        if (m.ArriveVuln < 0f) m.ArriveVuln = v.vulnLeft;
                        Set(m, CommitBodyState.Punish, i.Now);
                        o.Primary = i.HandReady;
                        if (d > swingReach - P.ApproachInside) { o.MoveX = toFoe.x; o.MoveY = toFoe.y; }
                        o.State = m.State; return o;
                    }
                    if (!inReach && Reach(d, v.vulnLeft, P))
                    {
                        Set(m, CommitBodyState.Close, i.Now);
                        o.MoveX = toFoe.x; o.MoveY = toFoe.y; o.State = m.State; return o;
                    }
                    EndWindow(m, ref o, inReach ? "time" : "walk");
                }
            }
            else
            {
                bool canClose = i.Mode != CommitMode.Rest || d <= P.RestCloseMax || m.Relocating;
                if (canClose)
                {
                    if (!m.InWindow) { m.InWindow = true; m.ArriveVuln = -1f; m.StartDist = d; m.WindowOnRelocate = m.Relocating; }
                    if (inReach)
                    {
                        if (m.ArriveVuln < 0f) m.ArriveVuln = ph == ChargePhase.Vulnerable ? v.vulnLeft : ph == ChargePhase.Recover ? v.recoverLeft : v.cooldownLeft;
                        Set(m, CommitBodyState.Punish, i.Now);
                        o.Primary = i.HandReady;
                        if (d > swingReach - P.ApproachInside) { o.MoveX = toFoe.x; o.MoveY = toFoe.y; }
                        o.State = m.State; return o;
                    }
                    Set(m, CommitBodyState.Close, i.Now);
                    o.MoveX = toFoe.x; o.MoveY = toFoe.y; o.State = m.State; return o;
                }
                EndWindow(m, ref o, "walk");
            }
        }
        else EndWindow(m, ref o, running ? "charge" : "cap");

        // ---- out of the window: Leave (just after it) / Keep / Recover
        bool after = m.State == CommitBodyState.Punish || m.State == CommitBodyState.Close || m.State == CommitBodyState.Leave;
        if (d < P.KeepMin)
        {
            Set(m, after ? CommitBodyState.Leave : ph == ChargePhase.Recover ? CommitBodyState.Recover : CommitBodyState.Keep, i.Now);
            Away(i, away, P.KeepMin - d + 0.3f, ref o);
            m.Seeking = false;
        }
        else if (d > P.KeepMax && !i.SafeRetreat)
        {
            Set(m, ph == ChargePhase.Recover ? CommitBodyState.Recover : CommitBodyState.Keep, i.Now);
            o.MoveX = toFoe.x; o.MoveY = toFoe.y; m.Seeking = false;
        }
        else
        {
            Set(m, ph == ChargePhase.Recover ? CommitBodyState.Recover : CommitBodyState.Keep, i.Now);
            // design 4.2 지킴: my spot has no side room — an open spot near (KeepSeekSteps), else hold the distance only
            if (!m.Seeking && i.Now - m.SeekAt >= P.KeepSeekSeconds && i.Ground != null && i.Ground.Built && Room(i.Ground, i.Me, i.Foe, P) <= P.RoomNeed + 1e-4f)
            {
                m.SeekAt = i.Now;
                var s = FindOpen(i.Ground, i.Me, i.Foe, P, P.KeepSeekSteps);
                if (s.Found) { m.Seeking = true; m.SeekX = s.X; m.SeekY = s.Y; m.SeekPath = s.Path; m.SeekIdx = 0; }
            }
            if (m.Seeking)
            {
                if ((new V2(m.SeekX, m.SeekY) - i.Me).Len <= P.ArriveTiles || !FollowPath(i.Me, m.SeekPath, ref m.SeekIdx, out V2 sd)) m.Seeking = false;
                else { o.MoveX = sd.x; o.MoveY = sd.y; }
            }
        }
        o.State = m.State;
        return o;
    }

    static void StartRelocate(CommitBodyMemory m, CommitSpot s, float now, V2 me)
    {
        m.Relocating = true; m.RelX = s.X; m.RelY = s.Y; m.RelPath = s.Path; m.RelIdx = 0; m.RelAt = now; m.RelMoveAt = now; m.RelMoveFrom = me; m.Seeking = false;
    }
    // 옮김 결함 고침: the one 'none' of a search made again through the charge gap — the first search's words first (the scenes
    // and the tally read them), then the tries
    static string RetryNone(CommitBodyMemory m, float now, CommitProfile P, string end)
        => $"걷는 칸 지도 {P.SearchSteps}걸음 안에 열린 자리 없음(야수 {P.SearchPathFoeMin:F1}칸 안 칸 {m.RetryCut}개 뺌; 돌진 사이 다시 찾기 {m.RetryTries}번 {now - m.RetryFrom:F1}초, 끝: {end})";
    static void Spot(ref CommitBodyOut o, CommitSpot s, string why) { o.RelX = s.X; o.RelY = s.Y; o.RelSteps = s.Steps; o.RelRoom = s.Room; o.RelWhy = why; }

    // the window's stretch is over: one punish line
    static void EndWindow(CommitBodyMemory m, ref CommitBodyOut o, string by)
    {
        if (!m.InWindow) return;
        m.InWindow = false; o.PunishEnd = true; o.PunishEndBy = by;
    }

    // design 4.6 / 제안 14 (정함): a capped charging kind's swing is counted at its window value — my hits on it count into the
    // fight's seen mean only while its cap is off (a capped swing deals 1)
    public static bool CountsSeen(bool commitKind, bool capOff) => !commitKind || capOff;

    // review-2d1a HEAD C1: the charge body's kind's hit on me — the game facts' charge damage, else the measured stage-0 value
    // (AIChargeMath.Damage 58); the reckoning (AICombatFacts.Taken) puts it through my armour as a melee hit's data value
    public static int ChargeDataDamage(int? recordDamage) => recordDamage.HasValue && recordDamage.Value > 0 ? recordDamage.Value : (int)AIChargeMath.Damage;

    // review-2d1a 좋음-1: the running-away body's "its attack is on" — a melee wind-up / hit to come, or (2d-1a) the charge dodge
    // running: the dodge's end (the off-way check, a new navigator) waits for it
    public static bool FleeAttackOn(int foePhase, bool hitPending, bool chargeDodging) => foePhase > 0 || hitPending || chargeDodging;
    // 달아남 중 맞음 고침: the running-away body's side dodge that gives no move is the stand (SideStands) — the flight neither walks
    // nor ends the dodge meanwhile (before, a zero side move never came: the walk went on to the run's end)
    public static bool FleeSideStand(string chargeDodge, bool dodgeMoving) => chargeDodge == "side" && !dodgeMoving;

    // live-2d1a-2 결함 B: the watch's HIT — one frame's health drop of a charge's size (the brute takes ≥ 25 through iron armour;
    // hunger takes 1~2 a tick)
    public const int ChargeHitMin = 5;
    public static bool WatchHit(int frameDrop) => frameDrop >= ChargeHitMin;

    // live-2d1a-2 결함 C: the brute died on the frame its charge hit me (or the fight ended before the end line) — the tracked charge
    // ends here with what was seen (the hit of this frame too)
    public static bool FlushEnd(CommitBodyMemory m, bool hurtNow, out CommitBodyOut o)
    {
        o = new CommitBodyOut { DodgeKind = "", GoPick = "", GoPred = "", RelWhy = "", PunishEndBy = "" };
        if (m.TrackN < 0) return false;
        if (hurtNow) m.TrackHurt = true;
        o.ChargeEnd = true; o.EndN = m.TrackN; o.EndHit = m.TrackHurt; o.EndConnected = m.TrackConnected; o.EndPassGap = m.TrackGap; o.EndStopAt = m.TrackStopAt; o.EndRepicks = m.SideN == m.TrackN ? m.SideRepicks : 0;
        m.ChargeEnds++; if (m.TrackHurt) m.ChargeHits++;
        m.TrackN = -1; m.TrackHurt = false; m.TrackEndAt = -1f;
        return true;
    }

    // live-2d1a-2 결함 A (판단): a fight closed and taken again against the same brute soon after is the same place's fight — the
    // forced count (and the relocations) go on (the 2 forced of 제안 7 are about the place, not the fight number)
    public static bool CarriesOver(int lastFoe, float lastAt, int foe, float now, CommitProfile P) => lastFoe >= 0 && lastFoe == foe && now - lastAt <= P.KeepHoldSeconds;

    // live-2d1a 결함 3: between its charges the brute drops its target (the game's "not noticed" while Ready) — the held fight
    // against the charge body's kind is kept while it is alive within lightTiles and targeted / hit me within KeepHoldSeconds
    // review-2d1a-3 확인 2 (HEAD): not while the watch reads its target as another player (the host, a mate) — the script takes only
    // an enemy after me; the fight then goes as before
    public static bool KeepsHeld(bool held, bool commitKind, float dist, float lightTiles, float sinceAggro, bool targetsOther, CommitProfile P)
        => held && commitKind && !targetsOther && dist <= lightTiles && sinceAggro <= P.KeepHoldSeconds;

    // Keeps a held charger engaged up to maxPursuitTiles during charge, recovery, vulnerable window, or active post-charge cooldown.
    public static bool KeepsHeldPursuit(bool held, bool commitKind, float dist, float maxPursuitTiles, float sinceAggro, ChargeView v, CommitProfile P)
    {
        if (!held || !commitKind || v == null || v.targetsOther || P == null) return false;
        if (dist > maxPursuitTiles || sinceAggro > P.KeepHoldSeconds) return false;
        if (v.phase == ChargePhase.Charging || v.phase == ChargePhase.Recover || v.phase == ChargePhase.Vulnerable) return true;
        return v.phase == ChargePhase.Ready && v.cooldownLeft > 0f && v.cooldownLeft <= P.CooldownAfter;
    }

    // live-2d1a 결함 4: the charges after the take — a charge already under way when it is taken (its anticipation is the take's
    // event) is one of them
    public static int Charges0(int chargeN, ChargePhase phase) => phase == ChargePhase.Anticipation || phase == ChargePhase.Charging ? Math.Max(0, chargeN - 1) : chargeN;
}
