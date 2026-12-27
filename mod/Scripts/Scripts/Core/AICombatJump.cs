// AICombatJump — 전투 전종 P2 (2026-11-22): the jump body (전투 전종 설계 개정 2, 3.3 J; design-2d.md 5.2; review-1 I5 · I6 · I7,
// review-2 R2-I5). Unity-free (core-tests CJT). A pure step, as the charge body (Core/AICombatCommit.cs): the skill reads the
// jumper (S/AIJumpRead.cs), the walk map with its slow cells and my slow conditions, and walks what this says.
//
//   Strike    more than StopBeforeAir (0.45 s) before the air can start (not attacking, or landed: the wind-up 0.55 s is still
//             ahead): close in to swing reach and swing (the strike gate open). The landing's pause (internalState 3, 0.5 s) and
//             the cooldown after it are struck at once: the jump hits only in the air (JumpAttackStateSystem.cs:208-276)
//   Stop      the wind-up has StopBeforeAir or less left: no new swing; the side to dodge to is picked
//   Dodge     the first frame the air is seen: away from the landing's centre (the target's place when the air started) along the
//             picked side until ClearTiles (2.0) + pad from it — measured: 1.91 not hit, 0.92 hit; side steps 8/8
//   KeepAway  (3.3 J, R2-I5) my walk cannot make the dodge (Reach(walk) < 2.1: a slow condition / a slow cell): the strike gate
//             shuts and the body keeps KeepOut (range + 2.0 + 0.3) from the jumper before a wind-up starts; closes in again when
//             the walk is back
//   Relocate  standing on a slow cell outside the air: walk to the nearest cell off the slow floor (no new wind-up waited for there)
// A dodge candidate (3.3 J, 3.8): the two sides (at a right angle to jumper → me), the back diagonals, straight back — walked on the
// walk map in 0.25-tile steps within the air time (Air − StartDelay) at my walk (× SlowCellMult on a slow cell); one that ends on
// a slow cell or does not reach ClearTiles + ClearPad is left out; none → the farthest one (forced: the round line counts it).
// DodgeOnly (the flight: 3.3 J '무기에 따라'): only the dodge — the flight walks otherwise.
using System;

public enum CombatJumpPhase { Ready, Windup, Air, Landed }
public enum CombatJumpState { Idle, Approach, Strike, Stop, Dodge, KeepAway, Relocate, Hold }

public struct CombatJumpIn
{
    public float Now;
    public V2 Me, Foe; public bool HasTarget;
    public CombatJumpPhase Phase; public float WindupLeft;   // the wind-up's rest (< 0: not read — the whole tell is assumed)
    public bool HasLand; public V2 Land;                     // the landing's centre (the target's place when the air started)
    public float Walk;                                       // my walk now (tiles/s): 5.7 × my slow conditions' multiplier (the cell's is applied here)
    public CombatGround Ground;                              // the walk map with its slow cells (null: no map — every way open, no slow cell)
    public bool HandReady; public float SwingLeft;
    public bool NoStrike;                                    // the hold (the health flight's rest, no melee weapon)
    public bool DodgeOnly;                                   // the flight asks only for the dodge
    public bool AllowSoftTrade;                              // one-shot relaxation of slow-floor pre-retreat for eligible JumpKind fights
    public bool SafeRetreat;                                 // low-hit cannot-flee defensive mode: keep away unless Landed && inReach
    public float SwingReachOverride;                         // > 0 overrides J.SwingReach for this frame
}

public struct CombatJumpOut
{
    public CombatJumpState State;
    public float MoveX, MoveY, FaceX, FaceY;
    public bool Primary, GateOpen, Dodging;
    public bool AirStart;                // this frame is the first of an air (the dodge starts)
    public bool Landed;                  // this frame the landing was seen (the round counts it; the line says the centre distance)
    public float LandDist;               // … my distance from the landing's centre then
    public bool Forced; public string Pick;   // the dodge's candidate (forced: none reached the clear distance)
    public float WalkHere;               // my walk with the cell under me
    public bool CanClear;                // Reach(WalkHere) ≥ 2.1
    public bool DryBlocked;              // standing on dry ground, forward path enters slow floor and no dry flank exists
}

public sealed class CombatJumpMemory
{
    public CombatJumpState State = CombatJumpState.Idle;
    public CombatJumpPhase LastPhase = CombatJumpPhase.Ready;
    public V2 DodgeDir; public bool DodgeSet; public V2 Land; public bool LandSet;
    public float AirAt = -99f;
    public float SlowSince = -1f, OffSlowAt = -99f;   // TPC 실기 결함 3: on a slow cell since (-1 not); when the last Relocate ended
    public int Jumps, Dodges, Forced, Relocations, KeepAways; public bool InKeepAway;
    public void Reset() { State = CombatJumpState.Idle; LastPhase = CombatJumpPhase.Ready; DodgeSet = false; LandSet = false; AirAt = -99f; InKeepAway = false; SlowSince = -1f; OffSlowAt = -99f; }
    public void ResetCounts() { Jumps = 0; Dodges = 0; Forced = 0; Relocations = 0; KeepAways = 0; }
}

public static class AICombatJump
{
    static float Len(V2 v) => (float)Math.Sqrt(v.x * v.x + v.y * v.y);
    static V2 Norm(V2 v, V2 fallback) { float l = Len(v); return l > 1e-5f ? new V2(v.x / l, v.y / l) : fallback; }
    static V2 Rot(V2 v, float deg) { double r = deg * Math.PI / 180.0; float c = (float)Math.Cos(r), s = (float)Math.Sin(r); return new V2(v.x * c - v.y * s, v.x * s + v.y * c); }

    // my walk on the cell under (x, y): the slow floor's multiplier on a slow cell
    public static float WalkAt(CombatGround g, float x, float y, float walk, JumpProfile J) => g != null && g.IsSlowAt(x, y) ? walk * J.SlowCellMult : walk;

    // one candidate walked within `seconds`: where it ends, whether it ends on a slow cell, how many of its steps were slow
    public static V2 WalkOut(CombatGround g, V2 from, V2 dir, float walk, float seconds, JumpProfile J, out bool endSlow, out int slowSteps)
    {
        endSlow = false; slowSteps = 0;
        V2 p = from; float t = 0f;
        for (int k = 0; k < 64 && t < seconds; k++)
        {
            var n = new V2(p.x + dir.x * 0.25f, p.y + dir.y * 0.25f);
            if (g != null && g.Built)
            {
                int tx = CombatGround.TileOf(n.x), ty = CombatGround.TileOf(n.y);
                bool same = tx == CombatGround.TileOf(p.x) && ty == CombatGround.TileOf(p.y);
                if (!same && !g.IsOpen(tx, ty)) break;
            }
            float w = WalkAt(g, p.x, p.y, walk, J);
            if (w <= 1e-3f) break;
            float dt = 0.25f / w;
            if (t + dt > seconds) { float part = (seconds - t) * w; p = new V2(p.x + dir.x * part, p.y + dir.y * part); t = seconds; break; }
            t += dt; p = n;
            if (g != null && g.IsSlowAt(p.x, p.y)) slowSteps++;
        }
        endSlow = g != null && g.IsSlowAt(p.x, p.y);
        return p;
    }

    // the dodge's side (3.3 J): from me, the landing at `land`, the jumper at `foe`; within the air's time at my walk
    public static V2 PickDodge(V2 me, V2 foe, V2 land, CombatGround g, float walk, JumpProfile J, out bool forced, out string pick, out float reach)
    {
        V2 away = Norm(new V2(me.x - foe.x, me.y - foe.y), new V2(1f, 0f));
        // away: the jumper → me. The sides (± 90°), the back diagonals (± 45°), straight back (0°)
        float[] turns = { 90f, -90f, 45f, -45f, 0f };
        string[] names = { "side+", "side-", "diag+", "diag-", "back" };
        float seconds = Math.Max(0f, J.Air - J.StartDelay);
        float need = J.ClearTiles + J.ClearPad;
        V2 best = new V2(0f, 0f); float bestD = -1f; string bestPick = ""; int bestSlow = int.MaxValue;
        V2 far = new V2(0f, 0f); float farD = -1f; string farPick = "";
        for (int k = 0; k < turns.Length; k++)
        {
            var d = Rot(away, turns[k]);
            var end = WalkOut(g, me, d, walk, seconds, J, out bool endSlow, out int slowSteps);
            float dist = Len(new V2(end.x - land.x, end.y - land.y));
            string name = names[k];
            if (dist > farD) { farD = dist; far = d; farPick = name; }
            if (endSlow || dist < need) continue;
            if (bestD < 0f || slowSteps < bestSlow) { best = d; bestD = dist; bestPick = name; bestSlow = slowSteps; }
        }
        if (bestD >= 0f) { forced = false; pick = bestPick; reach = bestD; return best; }
        forced = true; pick = farPick; reach = farD; return far;
    }

    // the nearest cell off the slow floor (open, not slow) within RelocateTiles; false: none on the map
    public static bool OffSlow(CombatGround g, V2 me, JumpProfile J, out V2 to)
    {
        to = me;
        if (g == null || !g.Built) return false;
        int mx = CombatGround.TileOf(me.x), my = CombatGround.TileOf(me.y), R = (int)Math.Ceiling(J.RelocateTiles);
        float best = float.MaxValue; bool found = false;
        for (int dy = -R; dy <= R; dy++)
            for (int dx = -R; dx <= R; dx++)
            {
                int tx = mx + dx, ty = my + dy;
                if (!g.IsOpen(tx, ty) || g.IsSlow(tx, ty)) continue;
                float d = Len(new V2(tx - me.x, ty - me.y));
                if (d > J.RelocateTiles || d >= best) continue;
                best = d; to = new V2(tx, ty); found = true;
            }
        return found;
    }

    // TPC 실기 결함 3: the slow line is written when my multiplier, the cell's or my slow conditions changed
    public static bool SlowLineDue(float me0, float cell0, string conds0, float me, float cell, string conds)
        => Math.Abs(me - me0) > 0.01f || Math.Abs(cell - cell0) > 0.01f || (conds ?? "") != (conds0 ?? "");

    // TPC 실기 결함 3: the states a slow floor's edge flips between (their lines are held to one a second)
    public static bool EdgeState(CombatJumpState s) => s == CombatJumpState.KeepAway || s == CombatJumpState.Relocate || s == CombatJumpState.Approach;

    // JumpAttackStateCD.internalState while the state is JumpAttack (decompiled JumpAttackStateSystem:183-276): 0 · 1 the wind-up, 2 the air, 3 landed
    public static CombatJumpPhase PhaseOf(bool inJumpState, int internalState)
    {
        if (!inJumpState) return CombatJumpPhase.Ready;
        switch (internalState) { case 0: case 1: return CombatJumpPhase.Windup; case 2: return CombatJumpPhase.Air; default: return CombatJumpPhase.Landed; }
    }

    // R2-I5 (3.8): my walk multiplier from my slow conditions — SlowedBySlime (2), StarvingMovementSpeedDecrease (7), InfectedWithMold (35)
    // (검수 1 S3: not ApplySlowedBySlime 18 — the attacker's): each × (1 − |value| / 1000) (the game's % with one decimal); a value of 0
    // (its unit not known) counts as unknownMult (0.6 [짐작]); at least 0.1, at most 1
    public static float SlowMult(System.Collections.Generic.IEnumerable<(int id, int value)> conds, float unknownMult = 0.6f)
    {
        double m = 1.0;
        if (conds != null)
            foreach (var c in conds)
            {
                if (c.id != 2 && c.id != 7 && c.id != 35) continue;   // 검수 1 S3: not 18 ApplySlowedBySlime (it slows the one its bearer hits)
                m *= c.value == 0 ? unknownMult : Math.Max(0.0, 1.0 - Math.Abs(c.value) / 1000.0);
            }
        return (float)Math.Max(0.1, Math.Min(1.0, m));
    }

    // Generic JumpKind eligibility for one-shot soft-trade when slow ground blocks or slows approach.
    public static bool CanAllowSoftTrade(
        bool guardOnly, bool alreadyUsedInFight, bool singleThreat, bool hasUncertainDot,
        int myHp, int myMaxHp, int dotNow, int oneHitHigh, int hitsToKillLow,
        int approachSlowFails, CombatScriptParams P, bool immediateOnSlow = false, bool baseFight = false)
    {
        if (baseFight) return true;
        if (guardOnly || alreadyUsedInFight || !singleThreat || hasUncertainDot) return false;
        if (!immediateOnSlow && approachSlowFails < P.JumpSoftTradeFails) return false;
        int effHp = myHp - Math.Max(0, dotNow);
        if (effHp <= 0 || myMaxHp <= 0) return false;
        if (oneHitHigh <= 0 || hitsToKillLow <= 0 || hitsToKillLow > P.JumpSoftTradeMaxHits) return false;
        if (oneHitHigh > effHp * P.JumpSoftTradeMaxHpFrac + 1e-4f) return false;
        if (myHp - oneHitHigh < myMaxHp * P.JumpSoftTradeMinAfterMaxFrac - 1e-4f) return false;
        return true;
    }

    public static CombatJumpOut Step(in CombatJumpIn i, CombatJumpMemory m, JumpProfile J)
    {
        var o = new CombatJumpOut { State = CombatJumpState.Idle, Pick = "" };
        if (!i.HasTarget) { m.Reset(); return o; }
        var toFoe = new V2(i.Foe.x - i.Me.x, i.Foe.y - i.Me.y);
        float dist = Len(toFoe);
        var face = Norm(toFoe, new V2(1f, 0f));
        o.FaceX = face.x; o.FaceY = face.y;
        float walkHere = WalkAt(i.Ground, i.Me.x, i.Me.y, i.Walk, J);
        o.WalkHere = walkHere; o.CanClear = J.CanClear(walkHere);
        bool onSlowNow = i.Ground != null && i.Ground.IsSlowAt(i.Me.x, i.Me.y);
        // TPC 실기 결함 3 (ground: Approach ↔ Relocate every 0.1 s at the slow floor's edge): a hysteresis — the slow cell counts after
        // SlowDebounce on it, and after a Relocate the body does not close in again for RelocateHold (it strikes what is in reach)
        if (onSlowNow) { if (m.SlowSince < 0f) m.SlowSince = i.Now; } else m.SlowSince = -1f;
        bool onSlow = onSlowNow && i.Now - m.SlowSince >= J.SlowDebounce - 1e-4f;
        if (m.State == CombatJumpState.Relocate && !onSlowNow) m.OffSlowAt = i.Now;
        // the phase's edges
        if (i.Phase == CombatJumpPhase.Air && m.LastPhase != CombatJumpPhase.Air)
        {
            o.AirStart = true; m.AirAt = i.Now; m.Jumps++;
            m.Land = i.HasLand ? i.Land : i.Me; m.LandSet = true;
            var d = PickDodge(i.Me, i.Foe, m.Land, i.Ground, i.Walk, J, out bool forced, out string pick, out _);
            m.DodgeDir = d; m.DodgeSet = true; o.Forced = forced; o.Pick = pick; m.Dodges++; if (forced) m.Forced++;
        }
        if (m.LastPhase == CombatJumpPhase.Air && i.Phase != CombatJumpPhase.Air)
        {
            o.Landed = true;
            o.LandDist = m.LandSet ? Len(new V2(i.Me.x - m.Land.x, i.Me.y - m.Land.y)) : -1f;
            m.DodgeSet = false;
        }
        m.LastPhase = i.Phase;

        // ---- the dodge (also for the flight)
        if (i.Phase == CombatJumpPhase.Air && m.DodgeSet)
        {
            float from = Len(new V2(i.Me.x - m.Land.x, i.Me.y - m.Land.y));
            o.State = CombatJumpState.Dodge; o.Dodging = true;
            if (from < J.ClearTiles + J.ClearPad + 0.2f) { o.MoveX = m.DodgeDir.x; o.MoveY = m.DodgeDir.y; }
            m.State = o.State;
            return o;
        }
        if (i.DodgeOnly) { m.State = CombatJumpState.Idle; return o; }

        // ---- the time to the air: the wind-up → its rest; not attacking or landed → the whole wind-up still ahead; the air → 0
        float toAir = i.Phase == CombatJumpPhase.Windup ? (i.WindupLeft >= 0f ? i.WindupLeft : J.Tell) : i.Phase == CombatJumpPhase.Air ? 0f : J.Tell;
        bool canClear = J.CanClear(walkHere);
        if (!canClear) { if (!m.InKeepAway) { m.InKeepAway = true; m.KeepAways++; } } else m.InKeepAway = false;

        // ---- KeepAway (R2-I5): the walk cannot make the dodge — keep out of a wind-up's reach before one starts
        if (!canClear && !i.AllowSoftTrade)
        {
            o.State = CombatJumpState.KeepAway;
            if (onSlow && OffSlow(i.Ground, i.Me, J, out V2 off0) && i.Phase != CombatJumpPhase.Windup) { var w0 = Norm(new V2(off0.x - i.Me.x, off0.y - i.Me.y), face); o.MoveX = w0.x; o.MoveY = w0.y; o.State = CombatJumpState.Relocate; if (m.State != CombatJumpState.Relocate) m.Relocations++; }
            else if (dist < J.KeepOut) { o.MoveX = -face.x; o.MoveY = -face.y; }
            m.State = o.State;
            return o;
        }
        // ---- Relocate (3.3 J): off the slow floor at the pause, never waiting for a new wind-up on it
        if (!i.AllowSoftTrade && onSlow && i.Phase != CombatJumpPhase.Windup && OffSlow(i.Ground, i.Me, J, out V2 off))
        {
            var w = Norm(new V2(off.x - i.Me.x, off.y - i.Me.y), face);
            o.State = CombatJumpState.Relocate; o.MoveX = w.x; o.MoveY = w.y;
            if (m.State != CombatJumpState.Relocate) m.Relocations++;
            m.State = o.State;
            return o;
        }
        // ---- Stop: the air is near — no new swing (the swing under way finishes), stand
        if (i.Phase == CombatJumpPhase.Windup && toAir <= J.StopBeforeAir)
        {
            o.State = CombatJumpState.Stop;
            m.State = o.State;
            return o;
        }
        // ---- 검수 1 S1: the hold (no strike) does not close in — it keeps out of a wind-up's reach (KeepOut) and dodges the air
        if (i.NoStrike)
        {
            o.State = CombatJumpState.Hold;
            if (dist < J.KeepOut) { o.MoveX = -face.x; o.MoveY = -face.y; }
            m.State = o.State;
            return o;
        }
        float swingReach = i.SwingReachOverride > 0f ? i.SwingReachOverride : J.SwingReach;
        if (i.SafeRetreat)
        {
            float needRun = CombatScriptParams.Default.CornerRun;
            AICombatBody.PickDodge(i.Ground, i.Me.x, i.Me.y, -face.x, -face.y, needRun, out float rx, out float ry, out _);
            bool hasRoom = i.Ground == null || !i.Ground.Built || i.Ground.FreeRun(i.Me.x, i.Me.y, rx, ry, needRun + 0.25f) >= needRun - 1e-3f;
            if (hasRoom)
            {
                bool safeInReach = dist <= swingReach && AICombatBody.MeleeLineClear(i.Ground, i.Me.x, i.Me.y, i.Foe.x, i.Foe.y);
                o.GateOpen = toAir > J.StopBeforeAir && !i.NoStrike;
                if (i.Phase == CombatJumpPhase.Landed && safeInReach && o.GateOpen)
                {
                    o.State = CombatJumpState.Strike;
                    o.Primary = i.HandReady;
                }
                else
                {
                    o.State = CombatJumpState.KeepAway;
                    if (dist < J.KeepOut) { o.MoveX = rx; o.MoveY = ry; }
                }
                m.State = o.State;
                return o;
            }
        }
        // ---- Strike / Approach
        bool inReach = dist <= swingReach && AICombatBody.MeleeLineClear(i.Ground, i.Me.x, i.Me.y, i.Foe.x, i.Foe.y);
        o.GateOpen = toAir > J.StopBeforeAir && !i.NoStrike;
        bool holdPlace = i.Now - m.OffSlowAt < J.RelocateHold;   // 결함 3: just off the slow floor — no approach back onto it yet
        // When standing on dry ground and approaching a tough jumper, avoid stepping blindly into slow ground at the edge.
        if (!inReach && !i.AllowSoftTrade && !onSlowNow && i.Ground != null && i.Ground.Built
            && i.Ground.IsSlowAt(i.Me.x + face.x * 0.75f, i.Me.y + face.y * 0.75f))
        {
            if (TryDryFlank(i.Ground, i.Me, i.Foe, face, out V2 flank))
            {
                o.State = CombatJumpState.Approach;
                if (!holdPlace) { o.MoveX = flank.x; o.MoveY = flank.y; }
                m.State = o.State;
                return o;
            }
            // No dry flank around slow ground: hold on the dry edge to bait a jump instead of oscillating on the border.
            o.DryBlocked = true;
            o.State = CombatJumpState.KeepAway;
            if (dist < J.KeepOut * 0.65f && !i.Ground.IsSlowAt(i.Me.x - face.x * 0.6f, i.Me.y - face.y * 0.6f)
                && i.Ground.StepOk(i.Me.x, i.Me.y, -face.x, -face.y, 0.6f, out _, out _, out _))
            {
                o.MoveX = -face.x; o.MoveY = -face.y;
            }
            m.State = o.State;
            return o;
        }
        if (!holdPlace && (!inReach || dist > swingReach - J.ApproachInside && i.SwingLeft <= 0f))
        {
            o.MoveX = face.x; o.MoveY = face.y;
        }
        if (inReach && o.GateOpen && i.HandReady) { o.State = CombatJumpState.Strike; o.Primary = true; }
        else o.State = inReach ? CombatJumpState.Strike : CombatJumpState.Approach;
        m.State = o.State;
        return o;
    }

    // Finds a dry open flank direction (±45°, ±75°) around a finite slow patch ahead (must stay dry on the flank and forward probe).
    static bool TryDryFlank(CombatGround g, V2 me, V2 foe, V2 face, out V2 dir)
    {
        dir = face;
        float[] turns = { 45f, -45f, 75f, -75f };
        float curDist = Len(new V2(foe.x - me.x, foe.y - me.y));
        float bestScore = float.NegativeInfinity;
        bool found = false;
        for (int k = 0; k < turns.Length; k++)
        {
            var cand = Rot(face, turns[k]);
            if (!g.StepOk(me.x, me.y, cand.x, cand.y, 0.9f, out _, out _, out _)) continue;
            float nx = me.x + cand.x * 0.9f, ny = me.y + cand.y * 0.9f;
            if (g.IsSlowAt(nx, ny)) continue;
            // Reject directions that only slide sideways along an infinite slow wall without opening a dry path forward.
            if (g.IsSlowAt(nx + face.x * 0.75f, ny + face.y * 0.75f)) continue;
            float nDist = Len(new V2(foe.x - nx, foe.y - ny));
            float score = (curDist - nDist) * 4f - Math.Abs(turns[k]) * 0.01f;
            if (score > bestScore)
            {
                bestScore = score;
                dir = cand;
                found = true;
            }
        }
        return found;
    }
}
