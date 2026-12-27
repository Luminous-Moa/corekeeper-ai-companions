// Predict how a planned dodge intersects a charge and encode the result for the combat log.
// Measured values (stage 0, 49 charges, 2-측정.md): anticipation 0.50 s, the aim follows the target until 0.45 s, charge
// 6.0 tiles/s reached in ~0.3 s, at most 3 s, no steering; hit radius 0.75 (+ ~0.3 body) around the brute; after it hits
// anything it is vulnerable 3.6 s; the next anticipation ~1.05 s after the charge state ends; walls around the hit break.
// (If Scripts/Core is ever flattened, this file becomes Scripts/AICoreChargeMath.cs: a rename only.)
using System;

public struct V2
{
    public float x, y;
    public V2(float x, float y) { this.x = x; this.y = y; }
    public static V2 operator +(V2 a, V2 b) => new V2(a.x + b.x, a.y + b.y);
    public static V2 operator -(V2 a, V2 b) => new V2(a.x - b.x, a.y - b.y);
    public static V2 operator *(V2 a, float k) => new V2(a.x * k, a.y * k);
    public float Len => (float)Math.Sqrt(x * x + y * y);
    public V2 Norm { get { float l = Len; return l < 1e-6f ? new V2(0f, 0f) : new V2(x / l, y / l); } }
    public static float Dot(V2 a, V2 b) => a.x * b.x + a.y * b.y;
    public static float Cross(V2 a, V2 b) => a.x * b.y - a.y * b.x;
    public V2 Left => new V2(-y, x);   // 90° counter-clockwise (x east, y north)
}

// What the enemy's charge looks like now (from the game's ChargeAttackStateCD, read by AIChargeWatch).
public enum ChargePhase { Ready, Anticipation, Charging, Vulnerable, Recover, Other }

public sealed class ChargeView
{
    public ChargePhase phase = ChargePhase.Other;
    public float phaseElapsed;      // seconds in this phase (server ticks)
    public float vulnLeft;          // Vulnerable: seconds left of the 3.6 s window
    public float recoverLeft;       // Recover (charged into nothing): seconds left
    public float cooldownLeft = -1; // Ready: seconds until a charge may start (-1 unknown, 0 = may start any time)
    public V2 pos;                  // enemy position
    public V2 dir;                  // its aim / charge direction (unit; zero if unknown)
    public bool aimAtMe;            // its charge target is this character
    public bool targetKnown;        // it has a charge target at all
    // 2d-1a (design-2d.md 4.1, H3): its DamageReductionCD.maxDamagePerHit is 0 — the game counts my swings in full (the window)
    public bool capOff;
    public bool capKnown;           // that value was read (-1 not)
    public bool targetsOther;       // review-2d1a-3 확인 2: its charge target now is another player (the host, a mate)
}

public struct ChargePrediction
{
    public bool valid;              // a charge is under way (anticipation or charging) and was simulated
    public bool hitsMe;             // the charge reaches my body (within HitReach) on its way
    public float tHit;              // seconds from now when it reaches me (hitsMe)
    public float passGap;           // not hit: my distance from the charge line when it passes (or stops) beside me
    public bool stops;              // the charge runs into something (a wall, an object, me) within its 3 s
    public bool stopsAtMe;          // what it runs into is me
    public float runTiles;          // tiles it runs before stopping (or the full run)
    public float tStop;             // seconds from now when it stops (collision -> vulnerable from then)
    public V2 stopAt;               // stops, not at me: the blocked point it ran into (the caller says what is there)
    // Review F2 (4-독립검수.md): I am within the hit width of its line but the run is predicted to stop (or end) before it
    // reaches me ("short of me"); elseTHit: when it would reach me if that stop does not happen (-1: it would not anyway).
    public bool shortOfMe;
    public bool meAhead;            // where the run ended I am still ahead of it along its line
    public float elseTHit;
}

public static class AIChargeMath
{
    public const float Anticipation = 0.50f, LockAt = 0.45f, Speed = 6.0f, Accel = 0.3f, MaxRun = 3.0f;
    public const float HitReach = 1.05f;      // hit radius 0.75 + my body ~0.3
    public const float Vulnerable = 3.6f, CooldownAfter = 1.05f, Damage = 58f;
    public const float Walk = 5.7f, StartDelay = 0.13f;   // my walk speed; apply -> first move p50 (measured)
    public const float BruteBody = 0.6f;     // how far in front of its centre the brute touches a wall (assumed)

    // My position t seconds from now when I wait `delay` s and then walk straight from p0 to p1 at Walk.
    public static V2 MoveAt(V2 p0, V2 p1, float delay, float t)
    {
        if (t <= delay) return p0;
        V2 d = p1 - p0; float len = d.Len;
        if (len < 1e-4f) return p0;
        float s = Math.Min(len, (t - delay) * Walk);
        return p0 + d * (s / len);
    }

    // Seconds the move takes to its end (delay + walk).
    public static float MoveSeconds(V2 p0, V2 p1, float delay) => delay + (p1 - p0).Len / Walk;

    // Distance a charge has run `t` seconds after it started (linear acceleration to speed over Accel seconds).
    public static float Run(float t, float speed = Speed)
    {
        if (t <= 0f) return 0f;
        float sp = speed > 0f ? speed : Speed;
        if (t < Accel) return 0.5f * (sp / Accel) * t * t;
        return 0.5f * sp * Accel + sp * (t - Accel);
    }

    // The tiles a charge still runs of its maxRun seconds: all of them before it starts, less what it has run once it charges.
    public static float RunLeft(ChargePhase phase, float phaseElapsed, float speed, float maxRun)
        => Run(maxRun, speed) - (phase == ChargePhase.Charging ? Run(Math.Min(phaseElapsed, maxRun), speed) : 0f);

    public static float RunLeft(ChargeView v, float speed, float maxRun)
        => RunLeft(v.phase, v.phaseElapsed, speed, maxRun);

    // Seconds from now until the charge starts moving (anticipation left), 0 when it already runs.
    public static float GoIn(ChargeView v, float anticipation = Anticipation) => v.phase == ChargePhase.Anticipation ? Math.Max(0f, anticipation - v.phaseElapsed) : 0f;
    // Seconds from now until the aim locks (0 when locked or running).
    public static float LockIn(ChargeView v, float lockAt = LockAt) => v.phase == ChargePhase.Anticipation ? Math.Max(0f, lockAt - v.phaseElapsed) : 0f;

    // The charge under way (anticipation or charging) against my planned move p0 -> p1 starting after `delay`.
    // blocked(point) marks a wall or object. When aimed at me the charge follows my position until lockAt,
    // otherwise it keeps its current direction.
    // It runs straight at speed and stops at the first wall, object or collision with me.
    public static ChargePrediction Predict(ChargeView v, V2 p0, V2 p1, float delay, Func<V2, bool> blocked)
        => PredictWith(v, p0, p1, delay, blocked, Anticipation, LockAt, Speed, MaxRun, HitReach);

    // Predicts a charge using per-kind kinematics; maxRun >= 0 preserves an explicit 0-second run while negative falls back to MaxRun.
    public static ChargePrediction PredictWith(ChargeView v, V2 p0, V2 p1, float delay, Func<V2, bool> blocked, float anticipation, float lockAt, float speed, float maxRun, float hitReach)
    {
        float ant = anticipation > 0f ? anticipation : Anticipation;
        float lk = lockAt >= 0f ? lockAt : LockAt;
        float sp = speed > 0f ? speed : Speed;
        float mr = maxRun >= 0f ? maxRun : MaxRun;
        float hr = hitReach > 0f ? hitReach : HitReach;
        return ShortOfMe(Sim(v, p0, p1, delay, blocked, ant, lk, sp, mr, hr), () => Sim(v, p0, p1, delay, null, ant, lk, sp, mr, hr), hr);
    }

    // F2: within the width but not reached means the run stopped (or ended) before me. Mark it, and say when it would reach
    // me if that stop does not happen: the stop point may be wrong (S2 ② R2 #1: predicted to stop after 0.0-0.1 tiles, it
    // ran 4.7 tiles and hit).
    private static ChargePrediction ShortOfMe(ChargePrediction r, Func<ChargePrediction> unblocked, float hitReach)
    {
        r.elseTHit = -1f;
        if (r.valid && !r.hitsMe && r.passGap < hitReach && r.meAhead)
        {
            r.shortOfMe = true;
            var e = unblocked();
            if (e.hitsMe) r.elseTHit = e.tHit;
        }
        return r;
    }

    private static ChargePrediction Sim(ChargeView v, V2 p0, V2 p1, float delay, Func<V2, bool> blocked, float anticipation, float lockAt, float speed, float maxRun, float hitReach)
    {
        var r = new ChargePrediction();
        if (v.phase != ChargePhase.Anticipation && v.phase != ChargePhase.Charging) return r;
        r.valid = true;
        float go = GoIn(v, anticipation);
        V2 dir = v.dir;
        V2 start = v.pos;
        if (v.phase == ChargePhase.Anticipation && v.aimAtMe)
        {
            V2 atLock = MoveAt(p0, p1, delay, LockIn(v, lockAt));
            V2 d = atLock - v.pos;
            if (d.Len > 1e-3f) dir = d.Norm;
        }
        if (dir.Len < 0.5f) { V2 d = p0 - v.pos; dir = d.Len > 1e-3f ? d.Norm : new V2(1f, 0f); }
        // when already charging, the run so far is unknown here: the position now is the start of the rest
        float ranBefore = v.phase == ChargePhase.Charging ? Run(v.phaseElapsed, speed) : 0f;
        float maxT = go + maxRun - (v.phase == ChargePhase.Charging ? v.phaseElapsed : 0f);
        float minGap = float.MaxValue;
        const float dt = 0.02f;
        for (float t = 0f; t <= maxT + 1e-4f; t += dt)
        {
            float run = t <= go ? 0f : Run(t - go + (v.phase == ChargePhase.Charging ? v.phaseElapsed : 0f), speed) - ranBefore;
            V2 b = start + dir * run;
            V2 me = MoveAt(p0, p1, delay, t);
            float dme = (me - b).Len;
            if (t > go - 1e-4f && dme <= hitReach)
            {
                r.hitsMe = true; r.tHit = t; r.stops = true; r.stopsAtMe = true; r.runTiles = run; r.tStop = t;
                return r;
            }
            // beside me: the gap to the line at my position along it
            V2 rel = me - start; float along = V2.Dot(rel, dir);
            if (along >= run - 0.5f && along <= run + 0.5f) minGap = Math.Min(minGap, Math.Abs(V2.Cross(dir, rel)));
            if (t > go && blocked != null && blocked(b + dir * BruteBody))
            {
                r.stops = true; r.runTiles = run; r.tStop = t; r.stopAt = b + dir * BruteBody;
                break;
            }
            r.runTiles = run; r.tStop = t;
        }
        if (minGap == float.MaxValue)
        {
            V2 me = MoveAt(p0, p1, delay, r.tStop); V2 rel = me - start;
            minGap = Math.Abs(V2.Cross(dir, rel));
        }
        r.passGap = minGap;
        r.meAhead = V2.Dot(MoveAt(p0, p1, delay, r.tStop) - start, dir) > r.runTiles;
        return r;
    }

    // Review F1: the charge state is read only for chargers near a character whose AI is on (none: nothing is read).
    // 24 tiles: three times the close-fight range (8), more than a 3 s charge covers past it (18), so a charger that comes
    // into the close fight has been watched since before its anticipation.
    public const float WatchTiles = 24f;
    public static bool Watched(V2 charger, System.Collections.Generic.IList<V2> aiPlayers)
    {
        if (aiPlayers == null) return false;
        foreach (var p in aiPlayers) if ((p - charger).Len <= WatchTiles) return true;
        return false;
    }

    // My distance from the charge line now (perpendicular), and whether I am in front of it within reach.
    public static float LineGap(ChargeView v, V2 me, out bool ahead)
    {
        V2 dir = v.dir.Len > 0.5f ? v.dir : (me - v.pos).Norm;
        V2 rel = me - v.pos;
        ahead = V2.Dot(rel, dir) > -0.3f;
        return Math.Abs(V2.Cross(dir, rel));
    }

    public static string F1(float f) => f.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
    public static string F2(float f) => f.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

    // Stop categories encoded in the prediction log.
    public enum StopKind { Unknown, Wall, Tile, Object, Stuck }
    public struct StopWhat
    {
        public StopKind kind; public string name;
        public StopWhat(StopKind k, string n = null) { kind = k; name = n; }
    }

    public static string StopCode(StopWhat w) => w.kind == StopKind.Tile ? "tile" : w.kind == StopKind.Object ? "obj" : w.kind == StopKind.Stuck ? "stuck" : "wall";

    // Short code for the logs and the prediction-vs-result table: hit@<t> / miss<gap>/<wall|tile|obj|stuck><run> /
    // miss<gap>/none / short<gap>/<stop><run>[>hit@<t if it does not stop>] / short<gap>/none.
    public static string Code(ChargePrediction r, StopWhat what = default)
    {
        if (!r.valid) return "-";
        if (r.hitsMe) return $"hit@{F2(r.tHit)}";
        string stop = r.stops ? StopCode(what) + F1(r.runTiles) : "none";
        if (r.shortOfMe) return $"short{F1(r.passGap)}/{stop}{(r.stops && r.elseTHit >= 0f ? $">hit@{F2(r.elseTHit)}" : "")}";
        return $"miss{F1(r.passGap)}/{stop}";
    }
}
