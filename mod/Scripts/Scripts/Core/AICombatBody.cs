// AICombatBody — 전투 스크립트 1b-2: the fighting body's state machine (design 2.3; numbers from measure-1b1-result.md).
// Unity-free: a pure step (inputs of one frame + the state → the input to give), so core-tests plug this same function
// into the duel model (CSB).
//
// One melee enemy (the Caveling's measured numbers are the defaults' source):
//   approach  walk to swing reach while a swing may be started
//   strike    face it and hold the primary — only while a NEW swing could still be followed by getting out: the strike gate
//             looks at the moment the next swing would start (the running swing's rest), not at this frame (review 3 F2)
//   bait      the gate is shut (its cooldown is nearly over or it is ready): let go and stand at its start range so that it
//             begins its wind-up — never step back from a ready enemy (it walks 5, I walk 5.7: it would never reach me)
//   dodge     its wind-up is SEEN: that frame, let go and walk straight away, until the hit's time is over (the wind-up's
//             end + VictimHitDelay + one tick). Straight back was never hit in the measure (19/19); when the walk map says
//             the way back is shut, the freest of the diagonals, then of the sides, is taken — at the same frame.
//             Outside its zone + DodgeReachPad while its attack is on: stand (never toward it); a dodge under way walks on
//             to DodgeEdgeHold beyond that edge.
//   idle      no target
// 2c-p (design-2c.md 8.3): NoStrike = the hold body (after a health flight from this enemy, my health not risen): the gate
// stays shut, so it only baits and dodges.
// Not here (later stages): running away, eating, several enemies, the side dodge as a choice.
using System;

public enum CombatBodyState { Idle, Approach, Strike, Bait, Dodge }

public struct CombatBodyIn
{
    public float Now;                 // seconds (any clock that runs with the reads)
    public float MeX, MeY;
    public bool HasTarget; public float FoeX, FoeY;
    public CombatFoeRead Foe;         // the target's attack as read this frame
    public float Zone;                // the circle around it its hit can reach (AICombatScript.ZoneRadius)
    public bool TargetsMe;            // it targets me now (the sense's value)
    public float SwingLeft, SwingLen; // my swing: seconds left of the running one (0 none), a swing's length
    public bool HandReady;            // the melee weapon is in the hand
    public bool NoStrike;             // hold the place without striking (cannot-flee without weapon, retry, or pending flight)
    public CombatGround Ground;       // the walk map (null: everything is open)
    // 원거리 R1 (전투 전종 설계 4절, design-2c 5.2 · 5.4): the ranged form — the danger block (the dodge back) is the same; the strike is a
    // shot from where I stand (no approach: the Caveling walks 0.82 × my walk, it is not outrun), only with the line open, within
    // ShootMax, the recoil clear and the shot gate open (Core/AICombatFire.ShotGate / NextThreat); shut: stand (a step back under
    // BaitMinTiles). ShotLeft: the weapon's own cooldown rest (a held primary starts the next shot then).
    public bool Ranged, LineOpen, RecoilBlocked;
    public bool NoApproach;           // 검수 r1-1 S6: the ranged hold (the health flight's rest) — it shoots where it stands, no approach (ApproachFar off)
    public bool ApproachFar;
    // 원거리 R2: MinShotTiles — no new shot nearer (the first mode: FirstShotMin; the change to melee is the skill's); KeepMin > 0 — the
    // band of a slow enemy (design-2c 5.3): inside it walk away (no shot while walking: KBow not > 0.5), cornered when no way runs CornerRun
    public float MinShotTiles, KeepMin;          // a kind that keeps its own range (a straight shooter, ⑦r): beyond ShootMax walk in to it (the skill turns it oblique)
    public float ShootMax, ShotLeft, FoeReach, FoeChase;
    public bool BlindGuess;           // guessed melee target with no readable attack component (melee=0): open strike gate when next < 0
    public bool SafeRetreat;          // low-hit cannot-flee defensive mode: suppress approach/bait-in when open retreat exists
    public float SwingReachOverride;  // > 0 overrides P.SwingReach for this frame (e.g. bare-hand hitbox reach)
    public float StrikeMinOverride;   // > 0 overrides P.StrikeMinTiles for this frame
}

public struct CombatBodyOut
{
    public CombatBodyState State;
    public float MoveX, MoveY, FaceX, FaceY;
    public bool Primary;
    public float Gate, NextTell, Lead; public string NextSrc; public bool GateOpen;   // the strike gate of this frame (for the swing's line)
    public int DodgeAlt;              // dodge: which of AICombatScript.AltTurnsDeg the direction is (0 = straight back)
    public bool Cornered;             // 원거리 R2: the band's walk away has no way of CornerRun (design-2c 5.3: melee if any)
    public string ShotWhy;            // 원거리 R1: "" a shot may go; else why not — gate | line | far | recoil | hand | hold
}

public sealed class CombatBodyMemory
{
    public CombatBodyState State = CombatBodyState.Idle; public float Since;
    public float DodgeX, DodgeY; public int DodgeAlt; public bool Dodging;
    public float NotTargetSince = -1f;
    public bool Approaching;
    public void Reset() { State = CombatBodyState.Idle; Since = 0f; Dodging = false; NotTargetSince = -1f; Approaching = false; }
}

public static class AICombatBody
{
    // The strike gate (design 2.3): a swing may start when the enemy's next wind-up cannot start sooner than this many
    // seconds (L) from the swing's start. The body leaves when it SEES the wind-up, L into the swing, so what is left of
    // the swing then is swingLen - L and the way out takes StartDelay + (zone - dist) / Walk + K × (swingLen - L). That
    // must fit into wind-up + VictimHitDelay with Margin + GatePad to spare:
    //   L ≥ swingLen - (wind-up + VictimHitDelay - StartDelay - (zone - dist) / Walk - Margin - GatePad) / K
    // (구현 검수 1b-2 B3: the first form of this sum counted the whole swing from its start and left 0.086 s, not the 0.15 s
    // it said.) Nearer to the enemy the way out is longer, so the gate is higher; with K near 0 a swing costs nothing.
    // The Caveling at swing reach (1.3): 0.4 - (0.55 - 0.05 - 1.58 / 5.7 - 0.15) / 0.6 = 0.28 s.
    public static float StrikeGate(float dist, float zone, float swingLen, float anticipation, CombatScriptParams P)
    {
        float spare = Math.Max(0f, anticipation) + P.VictimHitDelay - P.StartDelay - Math.Max(0f, zone - dist) / P.Walk - P.Margin - P.GatePad;
        if (P.K < 0.05f) return spare >= 0f ? -1f : swingLen;
        return swingLen - spare / P.K;
    }

    // The dodge's direction: straight away when the walk map has `need` tiles of free run there; else the diagonal with the
    // longer free run when it has `need`, else the side with the longer run when it has; else whichever of the five runs
    // farthest. alt = the index in AICombatScript.AltTurnsDeg.
    public static void PickDodge(CombatGround g, float x, float y, float awayX, float awayY, float need, out float dx, out float dy, out int alt)
    {
        float l = (float)Math.Sqrt(awayX * awayX + awayY * awayY);
        if (l < 1e-6f) { awayX = 1f; awayY = 0f; l = 1f; }
        awayX /= l; awayY /= l;
        dx = awayX; dy = awayY; alt = 0;
        if (g == null || !g.Built) return;
        float max = Math.Max(need, 1f) + 0.5f;
        var run = new float[5];
        for (int k = 0; k < 5; k++) { AICombatScript.Turn(awayX, awayY, k, out float tx, out float ty); run[k] = g.FreeRun(x, y, tx, ty, max); }
        if (run[0] >= need) return;
        int diag = run[1] >= run[2] ? 1 : 2, side = run[3] >= run[4] ? 3 : 4;
        int pick = run[diag] >= need ? diag : run[side] >= need ? side : -1;
        if (pick < 0) { pick = 0; for (int k = 1; k < 5; k++) if (run[k] > run[pick] + 1e-4f) pick = k; }
        alt = pick;
        AICombatScript.Turn(awayX, awayY, pick, out dx, out dy);
    }

    // Evaluates whether a foe's melee attack is active (wind-up or post-wind-up hit-pending window) and can land.
    public static bool MeleeAttackDanger(in CombatFoeRead r, CombatScriptParams P, out bool tell, out bool pending, out float hitIn, out float immuneLeft)
    {
        float window = P.VictimHitDelay + P.HitWindowPad;
        tell = r.Phase == 1;
        pending = r.Phase != 1 && r.SinceTellEnd >= 0f && r.SinceTellEnd < window;
        hitIn = tell
            ? Math.Max(0f, r.PhaseLeft) + P.VictimHitDelay
            : pending ? Math.Max(0f, P.VictimHitDelay - r.SinceTellEnd) : float.PositiveInfinity;
        immuneLeft = r.HitMeAgo >= 0f && r.HitMeAgo < P.HitAgainSeconds ? P.HitAgainSeconds - r.HitMeAgo : 0f;
        bool cannotLand = immuneLeft > 0f && hitIn <= immuneLeft;
        return (tell || pending) && !cannotLand;
    }

    public static CombatBodyOut Step(in CombatBodyIn i, CombatBodyMemory m, CombatScriptParams P)
    {
        var o = new CombatBodyOut { NextSrc = "", NextTell = -1f };
        if (!i.HasTarget)
        {
            m.Dodging = false; m.Approaching = false; Set(m, CombatBodyState.Idle, i.Now); o.State = m.State;
            return o;
        }
        float tx = i.FoeX - i.MeX, ty = i.FoeY - i.MeY;
        float d = (float)Math.Sqrt(tx * tx + ty * ty);
        float ux = d > 1e-5f ? tx / d : 1f, uy = d > 1e-5f ? ty / d : 0f;   // toward the enemy
        o.FaceX = ux; o.FaceY = uy;
        var r = i.Foe;

        if (MeleeAttackDanger(r, P, out bool tell, out _, out _, out float immuneLeft))
        {
            // Its attack is on. Inside its zone + pad: the frame the wind-up is seen, let go and walk away (no waiting for a danger
            // test to turn true — review 3). Outside that: STAND there until the hit's time is over — never walk toward an enemy
            // whose attack is on (구현 검수 1b-2 B1: the body flipped between dodge and approach every frame at the zone's edge).
            // A dodge that is under way walks on to DodgeEdgeHold beyond that edge (the inner and the outer threshold differ, so
            // an enemy that follows during its wind-up does not make the walk start and stop every frame).
            m.Approaching = false; o.Primary = false;
            o.NextTell = tell ? 0f : -1f; o.NextSrc = tell ? "windup" : "hitPending";
            if (d <= i.Zone + P.DodgeReachPad + (m.Dodging ? P.DodgeEdgeHold : 0f))
            {
                float need = Math.Min(P.DodgeMaxTiles, Math.Max(1f, i.Zone - d + 0.3f));
                bool repick = !m.Dodging;
                if (m.Dodging && i.Ground != null && i.Ground.Built && !i.Ground.StepOk(i.MeX, i.MeY, m.DodgeX, m.DodgeY, P.StepLook, out _, out _, out _)) repick = true;
                if (repick) { PickDodge(i.Ground, i.MeX, i.MeY, -ux, -uy, need, out m.DodgeX, out m.DodgeY, out m.DodgeAlt); m.Dodging = true; }
                Set(m, CombatBodyState.Dodge, i.Now);
                o.MoveX = m.DodgeX; o.MoveY = m.DodgeY; o.DodgeAlt = m.DodgeAlt;
            }
            else Set(m, m.Dodging ? CombatBodyState.Dodge : CombatBodyState.Bait, i.Now);   // out of it: wait (a dodge stays a dodge, standing)
            o.State = m.State;
            return o;
        }
        m.Dodging = false;
        if (i.Ranged) return RangedStep(i, m, P, o, d, ux, uy, r, immuneLeft);

        // ---- the strike gate, looked at for the moment the NEXT swing would start
        if (i.TargetsMe) m.NotTargetSince = -1f; else if (m.NotTargetSince < 0f) m.NotTargetSince = i.Now;
        bool foeNotOnMe = m.NotTargetSince >= 0f && i.Now - m.NotTargetSince >= P.NotTargetingOpenSeconds;   // it does not wind up at one it does not target
        float next = AICombatScript.NextTellIn(r, out string src);
        if (next >= 0f && immuneLeft > 0f) next = Math.Max(next, immuneLeft - (Math.Max(0f, r.Anticipation) + P.VictimHitDelay));
        float gate = StrikeGate(d, i.Zone, i.SwingLen, r.Anticipation, P);
        float lead = next < 0f ? -1f : next - Math.Max(0f, i.SwingLeft);
        bool blindOpen = i.BlindGuess && next < 0f;
        bool open = !i.NoStrike && (foeNotOnMe || blindOpen || (next >= 0f && lead >= gate));
        o.Gate = gate; o.NextTell = next; o.Lead = lead; o.NextSrc = foeNotOnMe ? "notTargetingMe" : blindOpen ? "blindGuess" : src; o.GateOpen = open;

        float swingReach = i.SwingReachOverride > 0f ? i.SwingReachOverride : P.SwingReach;
        float strikeMin = i.StrikeMinOverride > 0f ? i.StrikeMinOverride : P.StrikeMinTiles;

        if (i.SafeRetreat)
        {
            PickDodge(i.Ground, i.MeX, i.MeY, -ux, -uy, P.CornerRun, out float rx, out float ry, out int ralt);
            bool hasRoom = i.Ground == null || !i.Ground.Built || i.Ground.FreeRun(i.MeX, i.MeY, rx, ry, P.CornerRun + 0.25f) >= P.CornerRun - 1e-3f;
            if (hasRoom)
            {
                m.Approaching = false;
                bool lineClear = MeleeLineClear(i.Ground, i.MeX, i.MeY, i.FoeX, i.FoeY);
                bool inReach = d <= swingReach && lineClear;
                if (open && inReach)
                {
                    Set(m, CombatBodyState.Strike, i.Now);
                    o.Primary = i.HandReady;
                    if (d < strikeMin) { o.MoveX = rx; o.MoveY = ry; o.DodgeAlt = ralt; }
                }
                else
                {
                    Set(m, CombatBodyState.Bait, i.Now);
                    o.Primary = false;
                    if (d < i.Zone + P.RetryKeepPad) { o.MoveX = rx; o.MoveY = ry; o.DodgeAlt = ralt; }
                }
                o.State = m.State;
                return o;
            }
        }

        if (open)
        {
            // approach to a little inside swing reach, then strike; require unobstructed melee line (blocks diagonal wall-corner whiffs)
            bool lineClear = MeleeLineClear(i.Ground, i.MeX, i.MeY, i.FoeX, i.FoeY);
            bool inReach = d <= swingReach && lineClear;
            if (!inReach) m.Approaching = true; else if (d <= swingReach - P.ApproachInside) m.Approaching = false;
            if (!inReach)
            {
                Set(m, CombatBodyState.Approach, i.Now);
                o.MoveX = ux; o.MoveY = uy; o.Primary = false;
            }
            else
            {
                Set(m, CombatBodyState.Strike, i.Now);
                o.Primary = i.HandReady;
                if (m.Approaching) { o.MoveX = ux; o.MoveY = uy; }
                else if (d < strikeMin) { o.MoveX = -ux; o.MoveY = -uy; }   // it crowds me: give ground while striking (too near there is no way out in time)
            }
        }
        else
        {
            // bait: let go; stand inside its start range so it begins its wind-up — step in when it is outside, step back only
            // when it is so near that the way out would be too long
            m.Approaching = false;
            Set(m, CombatBodyState.Bait, i.Now);
            o.Primary = false;
            if (d > P.BaitMaxTiles) { o.MoveX = ux; o.MoveY = uy; }
            else if (d < P.BaitMinTiles) { o.MoveX = -ux; o.MoveY = -uy; }
        }
        o.State = m.State;
        return o;
    }

    // ---- 원거리 R1: the ranged form after the danger block. The next wind-up is the later of its cooldown and its walk to its start
    // range; while it walks in, the way out is reckoned from that start range (where its wind-up would start), not from here.
    static CombatBodyOut RangedStep(in CombatBodyIn i, CombatBodyMemory m, CombatScriptParams P, CombatBodyOut o, float d, float ux, float uy, in CombatFoeRead r, float immuneLeft)
    {
        if (i.TargetsMe) m.NotTargetSince = -1f; else if (m.NotTargetSince < 0f) m.NotTargetSince = i.Now;
        bool foeNotOnMe = m.NotTargetSince >= 0f && i.Now - m.NotTargetSince >= P.NotTargetingOpenSeconds;
        float reach = i.FoeReach > 0f ? i.FoeReach : r.Range > 0f ? r.Range : P.FoeReachFallback;
        float chase = i.FoeChase > 0f ? i.FoeChase : P.FoeChaseFallback;
        float next = AICombatFire.NextThreat(r, d, reach, chase, out string src, out bool walking);
        if (next >= 0f && immuneLeft > 0f) next = Math.Max(next, immuneLeft - (Math.Max(0f, r.Anticipation) + P.VictimHitDelay));
        float gate = AICombatFire.ShotGate(walking ? Math.Min(d, reach) : d, i.Zone, r.Anticipation, P);
        float lead = next < 0f ? -1f : next - Math.Max(0f, i.ShotLeft);
        bool open = !i.NoStrike && (foeNotOnMe || (next >= 0f && lead >= gate));
        float max = i.ShootMax > 0f ? i.ShootMax : P.ShootMaxTiles;
        bool keepOff = i.KeepMin > 0f && d < i.KeepMin;
        float kx = 0f, ky = 0f; int kalt = 0;
        if (keepOff)
        {
            PickDodge(i.Ground, i.MeX, i.MeY, -ux, -uy, P.CornerRun, out kx, out ky, out kalt);
            // R2 검수 S3: cornered — no way runs CornerRun: no walk away, the shot from where it stands (the skill takes the sword if any)
            if (i.Ground != null && i.Ground.Built && i.Ground.FreeRun(i.MeX, i.MeY, kx, ky, P.CornerRun + 0.25f) < P.CornerRun - 1e-3f) { o.Cornered = true; keepOff = false; }
        }
        string why = i.NoStrike ? "hold" : keepOff ? "keep" : !open ? "gate" : !i.LineOpen ? "line" : d > max ? "far" : d < P.MinShootTiles ? "near" : i.MinShotTiles > 0f && d < i.MinShotTiles ? "switch" : i.RecoilBlocked ? "recoil" : !i.HandReady ? "hand" : "";
        o.Gate = gate; o.NextTell = next; o.Lead = lead; o.NextSrc = foeNotOnMe ? "notTargetingMe" : src; o.GateOpen = open; o.ShotWhy = why;
        m.Approaching = false;
        if (why == "") { Set(m, CombatBodyState.Strike, i.Now); o.Primary = true; }
        else if ((why == "far" || (why == "line" && d > max)) && i.ApproachFar && !i.NoStrike && !i.NoApproach) { Set(m, CombatBodyState.Approach, i.Now); o.MoveX = ux; o.MoveY = uy; }
        else if (why == "keep")
        {
            // design-2c 5.3: inside KeepMin of a slow enemy — walk away (the dodge's choice of way); none runs CornerRun → cornered
            Set(m, CombatBodyState.Bait, i.Now); o.Primary = false;
            o.MoveX = kx; o.MoveY = ky; o.DodgeAlt = kalt;
        }
        else
        {
            Set(m, CombatBodyState.Bait, i.Now); o.Primary = false;
            if (d < P.BaitMinTiles) { o.MoveX = -ux; o.MoveY = -uy; }   // so near that the way out would be too long — one step back
        }
        o.State = m.State;
        return o;
    }

    // A swing that started with the gate shut by MORE than the gate's own tick of spare (GatePad): between holding the primary
    // and the swing's start (up to a tick) the cooldown can pass the gate, and the frame before the swing is seen then reads
    // "shut" — that case is what GatePad is for and is not counted here (구현 검수 1b-2 A2-5).
    public static bool UnderGateOverTick(in CombatBodyOut o, CombatScriptParams P)
        => !o.GateOpen && (o.NextTell < 0f || o.Gate - o.Lead > P.GatePad + 1e-4f);

    static void Set(CombatBodyMemory m, CombatBodyState s, float now) { if (m.State != s) { m.State = s; m.Since = now; } }

    // ---- the weapon (1b-2): the fighting body uses a melee weapon of the hotbar — never the weapon the decision model chose
    // for itself (the measure run held a ranged tome that way). The unbroken melee weapon with the highest damage; -1: none
    // (the fight is then not taken). 2b: no longer called — the body's weapon is AICombatDecide.PickWeapon (the shortest
    // expected time to kill, weapons and damaging tools of the hotbar and the bag); kept for the 1b-2 check (CSB).
    public struct HotbarItem { public bool Melee, Broken; public int Damage; }
    public static int PickMelee(System.Collections.Generic.IReadOnlyList<HotbarItem> hotbar)
    {
        int best = -1;
        if (hotbar == null) return -1;
        for (int k = 0; k < hotbar.Count && k < 10; k++)
        {
            if (!hotbar[k].Melee || hotbar[k].Broken) continue;
            if (best < 0 || hotbar[k].Damage > hotbar[best].Damage) best = k;
        }
        return best;
    }

    // Checks whether a melee strike from (meX, meY) to (foeX, foeY) is unobstructed on the local combat grid.
    // Rejects solid walls/objects along the segment (including tile-corner grazing) and diagonal corner pinches.
    public static bool MeleeLineClear(CombatGround g, float meX, float meY, float foeX, float foeY)
    {
        if (g == null || !g.Built) return true;
        int mx = CombatGround.TileOf(meX), my = CombatGround.TileOf(meY);
        int fx = CombatGround.TileOf(foeX), fy = CombatGround.TileOf(foeY);
        if (mx == fx && my == fy) return true;
        if (Math.Abs(fx - mx) == 1 && Math.Abs(fy - my) == 1)
        {
            if (!g.IsOpen(fx, my) && !g.IsOpen(mx, fy)) return false;
        }
        float dx = foeX - meX, dy = foeY - meY;
        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
        if (dist <= 1e-4f) return true;
        int steps = Math.Max(4, (int)Math.Ceiling(dist / 0.125f));
        int prevX = mx, prevY = my;
        for (int s = 1; s < steps; s++)
        {
            float t = s / (float)steps;
            int tx = CombatGround.TileOf(meX + dx * t);
            int ty = CombatGround.TileOf(meY + dy * t);
            if (tx == prevX && ty == prevY) continue;
            if (Math.Abs(tx - prevX) == 1 && Math.Abs(ty - prevY) == 1)
            {
                if (!g.IsOpen(tx, prevY) && !g.IsOpen(prevX, ty)) return false;
            }
            if ((tx != mx || ty != my) && (tx != fx || ty != fy) && !g.IsOpen(tx, ty)) return false;
            prevX = tx; prevY = ty;
        }
        return true;
    }

    public sealed class LocalAttackPathScratch
    {
        internal readonly System.Collections.Generic.Queue<(int x, int y)> Queue = new System.Collections.Generic.Queue<(int x, int y)>(64);
        internal readonly System.Collections.Generic.Dictionary<(int x, int y), (int x, int y)> From = new System.Collections.Generic.Dictionary<(int x, int y), (int x, int y)>(64);
        internal readonly System.Collections.Generic.Dictionary<(int x, int y), int> DistMap = new System.Collections.Generic.Dictionary<(int x, int y), int>(64);
    }

    // Finds a shortest 4-neighbor (cardinal, no diagonal corner cutting) local detour on the 15x15 CombatGround
    // from (meX, meY) to an open attack tile within swingReach of (foeX, foeY) with a clear melee line.
    public static bool FindLocalAttackPath(
        CombatGround g, float meX, float meY, float foeX, float foeY, float swingReach,
        System.Collections.Generic.HashSet<(int x, int y)> excludedFirstSteps,
        System.Collections.Generic.List<(int x, int y)> outPath,
        LocalAttackPathScratch scratch = null,
        bool excludeOriginGoal = false)
    {
        outPath.Clear();
        if (g == null || !g.Built) return false;
        int sx = CombatGround.TileOf(meX), sy = CombatGround.TileOf(meY);
        int fx = CombatGround.TileOf(foeX), fy = CombatGround.TileOf(foeY);
        int maxReachTiles = (int)Math.Ceiling(Math.Max(1f, swingReach)) + 1;
        if (Math.Abs(fx - g.Cx) > g.Half + maxReachTiles || Math.Abs(fy - g.Cy) > g.Half + maxReachTiles)
            return false;

        var sc = scratch ?? new LocalAttackPathScratch();
        var q = sc.Queue; q.Clear();
        var from = sc.From; from.Clear();
        var distMap = sc.DistMap; distMap.Clear();
        q.Enqueue((sx, sy));
        from[(sx, sy)] = (sx, sy);
        distMap[(sx, sy)] = 0;

        int[] dxs = { 1, -1, 0, 0 };
        int[] dys = { 0, 0, 1, -1 };
        (int x, int y) best = default;
        bool found = false;
        int bestSteps = int.MaxValue;
        float bestFoeDist = float.MaxValue;

        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            int steps = distMap[cur];
            if (found && steps > bestSteps) break;
            if (steps > 0 && (!excludeOriginGoal || cur.x != sx || cur.y != sy))
            {
                float ddx = cur.x - foeX, ddy = cur.y - foeY;
                float fd = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                if (fd <= swingReach && MeleeLineClear(g, cur.x, cur.y, foeX, foeY))
                {
                    if (!found || steps < bestSteps || (steps == bestSteps && fd < bestFoeDist))
                    {
                        found = true; best = cur; bestSteps = steps; bestFoeDist = fd;
                    }
                    continue;
                }
            }
            if (steps >= 16) continue;
            for (int k = 0; k < 4; k++)
            {
                int nx = cur.x + dxs[k], ny = cur.y + dys[k];
                if (steps == 0 && excludedFirstSteps != null && excludedFirstSteps.Contains((nx, ny))) continue;
                if (!g.IsOpen(nx, ny)) continue;
                var nk = (nx, ny);
                if (distMap.ContainsKey(nk)) continue;
                distMap[nk] = steps + 1;
                from[nk] = cur;
                q.Enqueue(nk);
            }
        }
        if (!found) return false;
        for (var c = best; c != (sx, sy); c = from[c]) outPath.Add(c);
        outPath.Reverse();
        return outPath.Count > 0;
    }

    // ---- the interim rule (design 3.2) and the rules the code decides first (3.1): Core/AICombatDecide.cs (2a-1: one place
    // each, reckoned with Core/AICombatFacts.cs instead of the 1b stand-in "the largest hit seen, else the damage field").
}
