// AICombatRange — 전투 전종 R 몸 앞당김 (2026-11-23; 전투 전종 설계 개정 2, 3.3 'R 곧은 탄', 3.4 '원거리', 6.3 'dodge kind='). Unity-free
// (core-tests CRT). A pure step, as the jump body (Core/AICombatJump.cs) and the charge side step (Core/AICombatCommit.cs PickSide): the
// skill reads the shooter (S/AIRangeRead.cs through the sense) and the walk map, and walks what this says.
//
//   the line   a straight single shot flies from where it was spawned (the shooter + its spawn offset) along the shot's direction at
//              Speed (the record's projectile speed × the attack's multiplier); it hits within its Radius (the record's hit sphere)
//   the dodge  at the shot (the game's Shooting state, the direction read then) — or, when the flight to me is shorter than the walk out
//              (Close), from EarlyStart (0.1 s) before the wind-up's end — walk at a right angle to the line until my centre is more
//              than Radius + ClearPad (0.6) from it; then stand there until the shot has passed me. Candidates (PickSide, as the charge
//              side step's): the side I already am on, its diagonal away from the shooter, the other side, its diagonal — each walked on
//              the walk map (FreeRun) for the length it needs; one that has it and gets there before the shot (StartDelay + need / walk)
//              is taken, none → the one that gets farthest from the line (forced)
//   locked     a kind whose aim does not follow during the wind-up (RangeAttackStateCD.dontAllowReAimingDuringAntipation) has its line
//              known at the wind-up's start: the dodge starts then (설계와 다른 작은 판단: the design starts at the shot)
//   oblique    while no shot is on: the walk toward the shooter is turned 30~45° (ObliqueDeg 35) off the line, on the side of the last
//              dodge — the next shot then finds me already walking across it; within ObliqueMinTiles the walk is straight (inside its
//              min range 2 it does not shoot)
//   the kinds  (검수 8 I2, HEAD 결정 '곧은 단발 탄') melee + one range attack, its shot a projectile not homing at a fixed speed, and the entity's
//              state one shot an attack (no spread, timeBetweenShots 0 or ≥ attackDuration, no re-aim while shooting). By the extraction's
//              values: CavelingShaman 3051, CavelingHunter 3053, CavelingScholar 3056, GhostScholar 3401, VoidCavelingShaman 3551. Not CavelingAssassin 3059 (a random 20° spread every 0.35 s for 1 s, re-aiming: ⑦c).
//   the tick   (검수 8 B1) the wind-up's end tick is Shooting with shotsDone 0, the shot leaves on the next: read as the wind-up's end with
//              its line final (Final); a walk started early goes on through it
//   arbitration (검수 8 I3) only a line passing within Need + ReactPad is reacted to; a far shot starts the walk only when needed
//              (LateMargin); Arbitrate puts the body's own melee dodge first and lets the body walk / swing on while it keeps me clear
// Not here (설계 3.3 R의 나머지, P4): three-way shots, fans, the lead aim; mortars (O), explosions (X).
using System;
using System.Collections.Generic;

public enum RangePhase { Ready, Windup, Shot, After }

public struct LiveProjectile
{
    public long Id;         // the projectile itself (index and version; 0 not given)
    public int OwnerId;
    public float X, Y;
    public float DirX, DirY;
    public float Speed;
    public bool SpeedRead;  // Speed is the projectile's own (else a stand-in for the dodge)
    public float Radius;
    public bool IsGhost;
    public float TailLeft;
}

public sealed class ProjectileLagTail
{
    public const int MaxTracked = 32;

    struct Entry
    {
        public LiveProjectile Proj;
        public float LastSeenAt;
        public float GoneAt;
        public bool AliveNow;
    }

    private readonly List<Entry> _entries = new List<Entry>(16);
    private float _lastNow = -999f;

    public void Clear()
    {
        _entries.Clear();
        _lastNow = -999f;
    }

    // Tracks live projectiles inside the threat window and keeps vanished near/passed shots as static ghosts for hitLagSec.
    public void Merge(float now, float hitLagSec, V2 me, float body, List<LiveProjectile> live)
    {
        if (live == null) return;
        if (now < _lastNow - 1f || now - _lastNow > 2f) _entries.Clear();
        _lastNow = now;
        float lag = Math.Max(0f, hitLagSec);

        for (int k = 0; k < _entries.Count; k++)
        {
            var e = _entries[k];
            e.AliveNow = false;
            _entries[k] = e;
        }

        for (int i = 0; i < live.Count; i++)
        {
            var p = live[i];
            if (p.Id == 0 || p.IsGhost) continue;
            int foundIdx = -1;
            for (int k = 0; k < _entries.Count; k++)
            {
                if (_entries[k].Proj.Id == p.Id) { foundIdx = k; break; }
            }
            var dir = AICombatRange.Norm(new V2(p.DirX, p.DirY), new V2(0f, 0f));
            float rad = p.Radius > 0.05f ? p.Radius : 0.5f;
            float spd = AICombatRange.LiveSpeed(in p);
            float absGap = Math.Abs(AICombatRange.LineGap(new V2(p.X, p.Y), dir, me, out float along));
            float physPass = -(body + rad + AICombatRange.LivePassPad);
            float aPass = physPass - lag * spd;
            bool inWindow = !(dir.x == 0f && dir.y == 0f)
                && along >= aPass && along <= AICombatRange.LiveMaxAhead(body, rad, spd, isGhost: false)
                && absGap <= rad + AICombatRange.LiveClearPad + AICombatRange.LiveReactPad;
            if (inWindow)
            {
                var ne = new Entry { Proj = p, LastSeenAt = now, GoneAt = -1f, AliveNow = true };
                if (foundIdx >= 0) _entries[foundIdx] = ne;
                else if (_entries.Count < MaxTracked) _entries.Add(ne);
                else
                {
                    int oldest = 0;
                    float oldestAt = _entries[0].LastSeenAt;
                    for (int k = 1; k < _entries.Count; k++)
                        if (_entries[k].LastSeenAt < oldestAt) { oldestAt = _entries[k].LastSeenAt; oldest = k; }
                    _entries[oldest] = ne;
                }
            }
            else if (foundIdx >= 0)
            {
                _entries.RemoveAt(foundIdx);
            }
        }

        for (int k = _entries.Count - 1; k >= 0; k--)
        {
            var e = _entries[k];
            if (e.AliveNow) continue;
            bool wasGhost = e.GoneAt >= 0f;
            if (!wasGhost) e.GoneAt = now;
            float tailLeft = lag - (now - e.GoneAt);
            if (lag <= 0f || tailLeft <= 0f)
            {
                _entries.RemoveAt(k);
                continue;
            }
            if (!wasGhost)
            {
                var dir = AICombatRange.Norm(new V2(e.Proj.DirX, e.Proj.DirY), new V2(0f, 0f));
                float rad = e.Proj.Radius > 0.05f ? e.Proj.Radius : 0.5f;
                float spd = AICombatRange.LiveSpeed(in e.Proj);
                float absGap = Math.Abs(AICombatRange.LineGap(new V2(e.Proj.X, e.Proj.Y), dir, me, out float along));
                float physMax = AICombatRange.LiveMaxAhead(body, rad, spd, isGhost: true);
                float aPass = -physMax - lag * spd;
                if ((dir.x == 0f && dir.y == 0f) || along > physMax || along < aPass
                    || absGap > rad + AICombatRange.LiveClearPad + AICombatRange.LiveReactPad)
                {
                    _entries.RemoveAt(k);
                    continue;
                }
            }
            e.Proj.IsGhost = true;
            e.Proj.TailLeft = tailLeft;
            _entries[k] = e;
            live.Add(e.Proj);
        }
    }
}

// Where the enemies' projectiles in view were seen flying, and the shot that hit me as it was then — for the log only. The samples are of
// the frames before the hit: the game puts a shot that hit at the place of the hit, and such a shot is no longer collected.
public sealed class ShotTrail
{
    public const float ForgetSeconds = 1f;
    sealed class Shot
    {
        public int Owner, Moves;
        public float FromX, FromY, FromDirX, FromDirY;   // where it was first seen and the way it flew then
        public float StartX, StartY; public long StartTick, MovedTick;   // its first and its last move seen, at the server's ticks: the server moves it, not the frame
        public float X, Y, DirX, DirY, Speed, SeenAt, TickRate; public bool SpeedRead;
    }
    readonly Dictionary<long, Shot> _shots = new Dictionary<long, Shot>();
    readonly List<long> _gone = new List<long>();
    readonly Dictionary<(int foe, long tick), string> _hits = new Dictionary<(int, long), string>();
    public int Count => _shots.Count;

    // tick, tickRate: the server's when the projectiles were read (0: not read — no speed as flown)
    public void Frame(float now, long tick, float tickRate, IReadOnlyList<LiveProjectile> live)
    {
        for (int i = 0; i < live.Count; i++)
        {
            var p = live[i];
            if (p.Id == 0) continue;
            if (!_shots.TryGetValue(p.Id, out var s))
                _shots[p.Id] = s = new Shot { FromX = p.X, FromY = p.Y, FromDirX = p.DirX, FromDirY = p.DirY, X = p.X, Y = p.Y };
            float dx = p.X - s.X, dy = p.Y - s.Y;
            if (dx * dx + dy * dy > 1e-6f)
            {
                s.X = p.X; s.Y = p.Y; s.MovedTick = tick;
                if (s.Moves++ == 0) { s.StartX = p.X; s.StartY = p.Y; s.StartTick = tick; }
            }
            s.Owner = p.OwnerId; s.DirX = p.DirX; s.DirY = p.DirY; s.Speed = p.Speed; s.SpeedRead = p.SpeedRead; s.SeenAt = now; s.TickRate = tickRate;
        }
        _gone.Clear();
        foreach (var kv in _shots) if (now - kv.Value.SeenAt > ForgetSeconds) _gone.Add(kv.Key);
        foreach (long id in _gone) _shots.Remove(id);
    }

    // The fields of a hit at (meX, meY) by `shot` (the damage record's projectile; 0 not known), else by the nearest one of the same owner.
    // projSpeed: as read / as flown; lineDev: how far off the line of its first sight it is; gapNow: my distance to its line; projAge: how
    // long before now it was last seen flying. '-': not read.
    public string At(float now, float meX, float meY, int owner, long shot)
    {
        Shot s = null; string by = "rec";
        if (shot == 0 || !_shots.TryGetValue(shot, out s))
        {
            by = "near"; float best = float.MaxValue;
            foreach (var c in _shots.Values)
            {
                float d = (c.X - meX) * (c.X - meX) + (c.Y - meY) * (c.Y - meY);
                if (c.Owner == owner && now - c.SeenAt <= ForgetSeconds && d < best) { best = d; s = c; }
            }
        }
        string me = "me=" + P2(meX, meY);
        if (s == null) return me + NoShot;
        float flown = s.StartTick > 0 && s.MovedTick > s.StartTick && s.TickRate > 0f ? Len(s.X - s.StartX, s.Y - s.StartY) * s.TickRate / (s.MovedTick - s.StartTick) : -1f;
        float dev = Math.Abs((s.X - s.FromX) * s.FromDirY - (s.Y - s.FromY) * s.FromDirX);
        float gap = Math.Abs((meX - s.X) * s.DirY - (meY - s.Y) * s.DirX);
        return $"{me} proj={P2(s.X, s.Y)} projBy={by} projDir={P2(s.DirX, s.DirY)} projSpeed={(s.SpeedRead ? AIFmt.F(s.Speed, 1) : "-")}/{(flown >= 0f ? AIFmt.F(flown, 1) : "-")} lineDev={AIFmt.F(dev, 2)} gapNow={AIFmt.F(gap, 2)} projAge={AIFmt.F(now - s.SeenAt, 2)}";
    }
    const string NoShot = " proj=- projBy=- projDir=- projSpeed=-/- lineDev=- gapNow=- projAge=-";
    public const string None = "me=-" + NoShot;
    static string P2(float x, float y) => "(" + AIFmt.F(x, 2) + "," + AIFmt.F(y, 2) + ")";
    static float Len(float x, float y) => (float)Math.Sqrt(x * x + y * y);

    // the fields of a recorded hit are kept from the frame it was seen; the line that tells it comes later
    public void Keep(int foe, long tick, string text)
    {
        if (_hits.Count >= 64) _hits.Clear();
        if (!_hits.ContainsKey((foe, tick))) _hits[(foe, tick)] = text;
    }
    public string Kept(int foe, long tick) => _hits.TryGetValue((foe, tick), out string t) ? t : None;
}

public struct RangeLiveOut
{
    public bool Active;
    public bool Dodging;
    public bool Hold;
    public bool InTail;
    public float MoveX, MoveY;
    public float Need;
    public float Gap;
    public float ImpactIn;
    public int Count;
    public bool Forced;
    public string Pick;
    public V2 From, Dir;   // the line of the most urgent of them
    public int At;         // and its place in the list
}

public sealed class RangeProfile
{
    public float Tell = 0.6f;              // the wind-up [자료: CavelingShaman 3051 range tell 0.6]
    public float Speed = 13f;              // the shot's tiles/s [자료: projectile 9201 13 (× the attack's speedMultiplier)]
    public float Radius = 0.5f;            // the shot's hit sphere [자료: 9201 0.5]
    public float Lifetime = 10f;           // [자료: 9201 10 s]
    public float RangeMin = 2f, RangeMax = 15f;   // [자료: 3051]
    public float CooldownMin = 2f, CooldownMax = 3f;   // [자료: 3051]
    public bool Straight = true;           // the record: a projectile, not homing, its speed fixed
    public float ClearPad = 0.6f;          // 3.3 R: clear of the line by Radius + this (my body 0.3 + 0.3 spare)
    public float SpawnAhead = 0.5f;        // 검수 11 S35: the shot is spawned this far in front of the shooter [원시 값 spawnAtDistanceInfront: 3051·3053·3056·3401·3551 모두 0.5]
    public float EarlyStart = 0.1f;        // 3.3 R: close → the walk starts this long before the wind-up's end
    public float StartDelay = 0.05f;       // move input → first move [측정 1b-1]
    public float HoldPad = 0.15f;          // a dodge walks on to need + this (the step's own wobble), then stands
    public float PassPad = 0.3f;           // the shot has passed me when its front is this far beyond my body
    public float ObliqueDeg = 35f;         // 3.3 R: the approach 30~45° off the line
    public float ObliqueMinTiles = 3.0f;   // nearer: straight at it (its min range 2 + my radius: no shot there)
    public float ReactPad = 1.0f;          // 검수 8 I3: a shot whose line passes farther than Need + this from me is not reacted to at all
    public float LateMargin = 0.2f;        // 검수 8 I3: a shot far off starts the walk only when its time to me is the walk out + this (not at once)
    public string Source = "default";
    public static readonly RangeProfile Shaman = new RangeProfile { Source = "data:3051" };

    public float Need => Radius + ClearPad;
    // the record's first range attack (normal difficulty) over the defaults; null record / no range attack → null
    public static RangeProfile FromFacts(GameFactsMonster gm)
    {
        if (gm == null) return null;
        foreach (var a in gm.attacks)
        {
            if (a.kind != "range" || a.disabled == true) continue;
            var r = new RangeProfile { Source = "facts:" + gm.objectId };
            if (a.tell.HasValue && a.tell.Value > 0f) r.Tell = a.tell.Value;
            if (a.rangeMin.HasValue) r.RangeMin = a.rangeMin.Value;
            if (a.rangeMax.HasValue && a.rangeMax.Value > 0f) r.RangeMax = a.rangeMax.Value; else if (a.rangeUnlimited == true) r.RangeMax = 30f;
            if (a.cooldownMin.HasValue) r.CooldownMin = a.cooldownMin.Value;
            if (a.cooldownMax.HasValue) r.CooldownMax = a.cooldownMax.Value;
            r.Straight = a.hasProjectile && a.projectileHoming != true && !a.projectileSpeedVaries && a.projectileTilesPerSec.HasValue && a.projectileTilesPerSec.Value > 0f;
            if (a.projectileTilesPerSec.HasValue && a.projectileTilesPerSec.Value > 0f) r.Speed = a.projectileTilesPerSec.Value;
            if (a.projectileHitRadius.HasValue && a.projectileHitRadius.Value > 0f) r.Radius = a.projectileHitRadius.Value;
            if (a.projectileLifetimeSec.HasValue && a.projectileLifetimeSec.Value > 0f) r.Lifetime = a.projectileLifetimeSec.Value;
            return r;
        }
        return null;
    }
    public string Text() => $"tell={Tell:0.00} speed={Speed:0.#} radius={Radius:0.00} need={Need:0.00} range={RangeMin:0.#}~{RangeMax:0.#} cd={CooldownMin:0.#}~{CooldownMax:0.#} straight={(Straight ? 1 : 0)} src={Source}";
}

public struct RangeShotIn
{
    public float Now;
    public V2 Me, Shooter;
    public RangePhase Phase; public float WindupLeft;   // the wind-up's rest (< 0 not read: the whole tell)
    public bool AimMe;                                  // its aim is this character
    public bool Locked;                                 // its aim does not follow during the wind-up (the line below is final from the start)
    public bool Final;                                  // 검수 8 B1: the tick between the wind-up's end and the shot (Shooting, shotsDone 0): the line below is the shot's
    public V2 LineFrom, LineDir;                        // the line: the spawn point and the direction (the shot's; in the wind-up the aim's)
    public bool HasLine;
    public int ShotN; public float ShotAge;             // the shot's number (one more per shot) and how long ago it left
    public float Walk;                                  // my walk now
    public float SwingLeft;                             // 검수 9 S29: my swing's rest (its walk is 40 %: the walk out starts later by 0.6 × this)
    public float Body;                                  // my combat radius
    public CombatGround Ground;                         // null: every way open
    public float HitLagSec;
}

public struct RangeDodgeOut
{
    public bool Dodging;                 // the body is the dodge's this frame (moving, or standing clear until the shot passes)
    public float MoveX, MoveY;
    public bool Go;                      // a dodge started this frame (the line: dodge kind=range go)
    public bool Back; public float BackDist;   // 실기 8e42de5a 결함 1: a wind-up aimed at me while I am nearer than BackDist (where the walk out still fits the
                                         // flight): back off (the move) / keep at least BackDist (no move: the body may walk while it keeps it)
    public bool Waits => Hold || Back && MoveX * MoveX + MoveY * MoveY < 1e-8f;   // the body may go on while Arbitrate's check passes
    public bool Hold;                    // 검수 8 I3: clear of the line, the shot not passed yet — the body may go on unless its walk goes back into the line (Arbitrate)
    public bool Early, Forced; public string Pick;
    public float Gap, Need, ImpactIn;    // my distance from the line now, the distance to be clear, seconds until the shot reaches me (< 0 none)
    public bool Passed;                  // the shot passed me this frame (the line: dodge kind=range end)
    public float PassGap;                // … my distance from its line then
}

public sealed class RangeDodgeMemory
{
    public int ShotN = -1; public bool Active, HasLine, Passed, Early, Backing; public float ShotAt = -99f; public V2 ShooterAt; public int BackN;
    public V2 From, Dir, Move; public int Side;          // Side: +1 left of the line, -1 right (0 none yet)
    public string Pick = ""; public bool Forced; public float Gap0;
    public int ObliqueSide = 1;
    public int Shots, Dodges, ForcedN, EarlyN;
    public void Reset() { ShotN = -1; Active = false; HasLine = false; Passed = false; Early = false; Backing = false; ShotAt = -99f; Side = 0; Pick = ""; Forced = false; }
}

public static class AICombatRange
{
    public const int ProjectileLagExtraTicks = 4;

    public static float ProjectileHitLagSeconds(bool hasDelay, byte interpDelay, float tickRate, float fallbackVictimHitDelay)
    {
        if (hasDelay && tickRate > 0f) return (interpDelay + ProjectileLagExtraTicks) / tickRate;
        float rate = tickRate > 0f ? tickRate : 60f;
        return Math.Max(0f, fallbackVictimHitDelay) + ProjectileLagExtraTicks / rate;
    }

    static float Len(V2 v) => (float)Math.Sqrt(v.x * v.x + v.y * v.y);
    internal static V2 Norm(V2 v, V2 fb) { float l = Len(v); return l > 1e-5f ? new V2(v.x / l, v.y / l) : fb; }
    static V2 Rot(V2 v, float deg) { double r = deg * Math.PI / 180.0; float c = (float)Math.Cos(r), s = (float)Math.Sin(r); return new V2(v.x * c - v.y * s, v.x * s + v.y * c); }

    // the R body takes a kind: the record (Found) says its attacks are melee and one range (OtherAttacks "range"), the range shot is
    // straight (RangeKnown: the record's projectile and the entity's own range state — one shot, no spread, not following), its melee
    // on, no jump / charge / touch, no boss
    public static bool Ok(in CombatThreatInfo t)
        => t.RangeKnown && t.Facts == GameFactsHit.Found && (t.OtherAttacks ?? "") == "range" && t.Range && t.Melee && !t.MeleeDisabled && !t.Jump && !t.Charge && !t.Touch && !t.Boss;

    // the entity's range state: one projectile a shot, no spread, not following its target, no speed by distance, no fixed turret aim;
    // 검수 8 I2 (HEAD 결정 '곧은 단발 탄'): one shot an attack (timeBetweenShots 0, or not shorter than attackDuration — the game shoots
    // every timeBetweenShots while the attack lasts) and no re-aim while shooting (allowReAimingWhileShooting)
    public static bool StraightState(int projectilesPerShot, float spreadAngle, bool spreadNone, bool follows, bool speedByDistance, float aimDegreesMax, bool targetsSelf, bool newTargets, float timeBetweenShots = 0f, float attackDuration = 0f, bool reAimWhileShooting = false)
        => projectilesPerShot <= 1 && (spreadAngle <= 0f || spreadNone) && !follows && !speedByDistance && aimDegreesMax == 0f && !targetsSelf && !newTargets
           && SingleShot(timeBetweenShots, attackDuration) && !reAimWhileShooting;
    public static bool SingleShot(float timeBetweenShots, float attackDuration) => timeBetweenShots <= 0f || timeBetweenShots >= attackDuration;

    // Checks whether walking along move for seconds stays clear of the line (or moves outward if already inside).
    public static bool KeepsClear(V2 me, V2 move, float walk, V2 from, V2 dir, float need, float seconds)
    {
        if (Len(move) < 1e-4f) return true;
        V2 u = Norm(move, move);
        float s0 = LineGap(from, dir, me, out _);
        float sMid = LineGap(from, dir, me + u * (walk * seconds * 0.5f), out _);
        float sEnd = LineGap(from, dir, me + u * (walk * seconds), out _);
        if (Math.Abs(s0) >= need)
            return s0 * sEnd >= 0f && Math.Abs(sMid) >= need && Math.Abs(sEnd) >= need;
        bool crosses = Math.Abs(s0) > 0.05f && s0 * sEnd < -1e-4f;
        return !crosses && Math.Abs(sEnd) > Math.Abs(s0) + 1e-4f;
    }

    public enum OverPick { Body, Range, MeleeFirst, BodyClear, StandClear, Slide, WaitShot }
    // 검수 8 I3: the fighting body's output and the shot's dodge of one frame into one input.
    //   - no dodge: the body
    //   - clear of the line (Hold): the body goes on (its walk and its swing) while its walk keeps me clear for HoldLook s; else stand —
    //     the swing kept (a standing swing walks nowhere)
    //   - the melee body's own dodge (a wind-up seen) comes first; the shot's step is taken instead only when it does not walk toward
    //     that melee enemy (it then gets away from both; 작은 판단)
    //   - else the shot's step, the swing let go (a swing walks at 40 %)
    // 검수 9 I4: holding clear while the melee body dodges a wind-up (meleeIn: seconds to its hit, < 0 unknown; meleeZone: its reach):
    //   a. the dodge walk does not reach the line before the shot is there (ImpactIn) → the melee dodge (MeleeFirst)
    //   b. the melee hit comes late enough to wait for the shot and still walk out (meleeIn − ImpactIn − PassWait ≥ MeleeOutSeconds) → stand
    //      for the shot, then the melee dodge (WaitShot)
    //   c. the dodge's share along the line (the gap kept) gets me out of the melee reach within meleeIn → that walk (Slide)
    //   d. else the melee dodge: staying in the zone the melee hit is certain, the shot hits only if it is at the line when I cross it
    //      (both ~80~100 a hit for the Caveling / the Shaman — the damage does not tell them apart; 작은 판단)
    public const float HoldLook = 0.3f, PassWait = 0.15f, MeleeOutSeconds = 0.35f, MeleeInDefault = 0.5f;
    public static OverPick Arbitrate(in RangeDodgeOut r, RangeDodgeMemory m, V2 me, float walk, bool bodyDodging, V2 bodyMove, bool bodyPrimary, bool hasMeleeFoe, V2 meleeFoe, out V2 move, out bool primary, float meleeIn = -1f, float meleeZone = 0f, CombatGround g = null)
    {
        move = bodyMove; primary = bodyPrimary;
        if (!r.Dodging) return OverPick.Body;
        var rm = new V2(r.MoveX, r.MoveY);
        if (r.Back)
        {
            // 실기 8e42de5a 결함 1: a wind-up aimed at me — the melee dodge first; else back off / the body only while it keeps BackDist
            if (bodyDodging && Len(bodyMove) > 1e-4f) { primary = false; return OverPick.MeleeFirst; }
            if (Len(rm) > 1e-4f) { move = rm; primary = false; return OverPick.Range; }
            if (Len(bodyMove) < 1e-4f || Len(me + Norm(bodyMove, bodyMove) * (walk * HoldLook) - m.ShooterAt) >= r.BackDist) return OverPick.BodyClear;
            move = new V2(0f, 0f); return OverPick.StandClear;
        }
        if (r.Hold || Len(rm) < 1e-4f)
        {
            if (KeepsClear(me, bodyMove, walk, m.From, m.Dir, r.Need, HoldLook)) return OverPick.BodyClear;
            if (bodyDodging && Len(bodyMove) > 1e-4f)
            {
                primary = false;
                V2 bm = Norm(bodyMove, bodyMove);
                float gap = Math.Abs(LineGap(m.From, m.Dir, me, out _));
                float toward = -V2.Dot(bm, m.Dir.Left) * Math.Sign(LineGap(m.From, m.Dir, me, out _));   // the share of the walk toward the line
                float tEnter = toward > 1e-3f ? (gap - r.Need) / (walk * toward) : float.MaxValue;
                if (tEnter > r.ImpactIn + PassWait) return OverPick.MeleeFirst;   // 검수 10 S34: a negative ImpactIn (the shot passing me now) counts as it is
                float mi = meleeIn >= 0f ? meleeIn : MeleeInDefault;
                // 검수 10 S33: what the melee dodge needs after the wait, as the melee body reckons it (start + the way out of its zone + margin)
                float meleeOut = meleeZone > 0f ? 0.05f + Math.Max(0f, meleeZone - Len(me - meleeFoe)) / Math.Max(0.1f, walk) + 0.1f : MeleeOutSeconds;
                if (meleeIn >= 0f && meleeIn - Math.Max(0f, r.ImpactIn) - PassWait >= Math.Max(MeleeOutSeconds, meleeOut)) { move = new V2(0f, 0f); return OverPick.WaitShot; }
                V2 d = Norm(m.Dir, new V2(1f, 0f)); float along = V2.Dot(bm, d);
                if (hasMeleeFoe && meleeZone > 0f && Math.Abs(along) > 0.2f)
                {
                    V2 slide = d * Math.Sign(along);
                    V2 at = me + slide * (walk * Math.Max(0f, mi - 0.05f));
                    bool open = g == null || !g.Built || g.FreeRun(me.x, me.y, slide.x, slide.y, walk * Math.Max(0f, mi - 0.05f)) + 1e-4f >= walk * Math.Max(0f, mi - 0.05f) - 0.25f;   // 검수 10 S32: its way on the walk map
                    if (open && Len(at - meleeFoe) > meleeZone) { move = slide; return OverPick.Slide; }
                }
                return OverPick.MeleeFirst;
            }
            move = new V2(0f, 0f); return OverPick.StandClear;
        }
        if (bodyDodging && Len(bodyMove) > 1e-4f)
        {
            if (hasMeleeFoe && V2.Dot(rm, me - meleeFoe) >= 0f) { move = rm; primary = false; return OverPick.Range; }
            return OverPick.MeleeFirst;
        }
        move = rm; primary = false; return OverPick.Range;
    }

    // my signed distance from the line (+ left of its direction) and how far along it I am from its start
    public static float LineGap(V2 from, V2 dir, V2 p, out float along)
    {
        V2 d = Norm(dir, new V2(1f, 0f)); V2 rel = p - from;
        along = V2.Dot(rel, d);
        return V2.Cross(d, rel);
    }

    // seconds the walk out of the line takes from standing: the start delay + what is left to clear / walk
    public static float OutSeconds(float gapAbs, float need, float walk, float startDelay)
        => startDelay + Math.Max(0f, need - gapAbs) / Math.Max(0.1f, walk);
    // 실기 8e42de5a 결함 1: the distance from which the walk out (from the line's middle, standing) still fits the flight — nearer than it at
    // the shot the shot cannot be stepped out of (CavelingShaman: 0.8 + 13 × (0.05 + 1.25 / 5.7) ≈ 4.3 tiles)
    // 재실기 결함 2 · 검수 11 S38: a drop of my health in a tracked shot's watch is the shot's only when it is large (≥ hitDrop), a real hurt
    // (the sense's hurt — not the test tool's health set), not before the shot could have reached me (sinceShot ≥ its flight), no other
    // enemy's melee hit is due then, and it is not a burn's tick or two (a multiple of dotTick while burning). why: the first that failed.
    public static bool ShotHit(int drop, bool realHurt, float sinceShot, float earliest, bool otherMelee, bool burning, int dotTick, int hitDrop, out string why, bool confirmedShooter = false, bool otherAttacker = false)
    {
        if (confirmedShooter) { why = ""; return true; }
        why = drop < hitDrop ? "small" : !realHurt ? "nothurt" : sinceShot < earliest - 0.02f ? "early" : otherAttacker ? "other" : otherMelee ? "melee" : burning && AIDownCause.MatchesDotTick(drop, dotTick) ? "burn" : "";
        return why == "";
    }
    public static bool IsRangedRecHit(bool isShooter, bool recIsShot, float dist, float zone, int meleePhase)
        => isShooter && (recIsShot || (meleePhase == 0 && dist > zone + 0.5f));
    // 재실기 결함 2: the earliest the shot can reach me after it left (its flight from the spawn point to my body)
    public static float EarliestHit(float dist, RangeProfile R, float body) => Math.Max(0f, dist - body - R.Radius - R.SpawnAhead) / Math.Max(0.1f, R.Speed);
    public static float SafeDist(RangeProfile R, float walk, float body)
        => body + R.Radius + R.SpawnAhead + R.Speed * (OutSeconds(0f, R.Need + R.HoldPad, walk, R.StartDelay) + 0.02f);
    // … the way back from the shooter: straight away, else ±30°, ±60° — the first with BackRun of free run on the walk map (the freest otherwise)
    public const float BackRun = 1.0f;
    public static V2 BackDir(V2 me, V2 shooter, CombatGround g, out string pick, out bool forced)
    {
        V2 away = Norm(me - shooter, new V2(1f, 0f));
        float[] turns = { 0f, 30f, -30f, 60f, -60f };
        string[] names = { "back", "back+30", "back-30", "back+60", "back-60" };
        int best = 0; float bestRun = -1f;
        for (int k = 0; k < turns.Length; k++)
        {
            V2 d = Rot(away, turns[k]);
            float run = g != null && g.Built ? g.FreeRun(me.x, me.y, d.x, d.y, BackRun) : BackRun;
            if (run >= BackRun - 1e-4f) { pick = names[k]; forced = false; return d; }
            if (run > bestRun + 1e-4f) { bestRun = run; best = k; }
        }
        pick = names[best]; forced = true; return Rot(away, turns[best]);
    }
    // 3.3 R '가까우면': the flight from its spawn to my body is shorter than the walk out from the line's middle
    public static bool Close(float dist, RangeProfile R, float walk, float body)
        => Math.Max(0f, dist - body - R.Radius - R.SpawnAhead) / Math.Max(0.1f, R.Speed) < OutSeconds(0f, R.Need, walk, R.StartDelay);

    // The side to walk to (the charge side step's form): candidates at a right angle to the line — my side first (side: +1 left of the
    // line, -1 right; 0 = whichever I am on), then its diagonal away from the shooter, the other side and its diagonal. Each must have
    // its free run on the walk map for the length it needs; `seconds` (≥ 0) also asks that it gets there before the shot (forced
    // otherwise: the candidate whose clearance after `seconds` is the largest, or the farthest run with no time given).
    public static V2 PickSide(V2 me, V2 from, V2 dir, float need, int side, CombatGround g, float walk, float seconds, float startDelay, out string pick, out bool forced, out int usedSide)
    {
        V2 d = Norm(dir, new V2(1f, 0f));
        float gap = LineGap(from, d, me, out _);
        int s0 = side != 0 ? side : gap >= 0f ? 1 : -1;
        V2 left = d.Left;
        var dirs = new V2[4]; var sides = new int[4]; var names = new string[4];
        float c30 = (float)Math.Cos(Math.PI / 6.0), s30 = 0.5f;
        for (int k = 0; k < 2; k++)
        {
            int s = k == 0 ? s0 : -s0;
            V2 perp = left * s;
            dirs[2 * k] = perp; sides[2 * k] = s; names[2 * k] = s > 0 ? "side+" : "side-";
            dirs[2 * k + 1] = Norm(perp * c30 + d * s30, perp); sides[2 * k + 1] = s; names[2 * k + 1] = s > 0 ? "diag+" : "diag-";
        }
        int best = -1, far = 0; float farGain = float.MinValue;
        for (int k = 0; k < 4; k++)
        {
            float across = V2.Dot(dirs[k], left) * sides[k];                 // the share of a step that goes across the line (1 · 0.87)
            float clearNow = sides[k] * gap;                                  // + : on that side already
            bool clears = Clears(me, dirs[k], Math.Max(0.1f, across), clearNow, need, g, walk, seconds, startDelay, out float run);
            float reachable = Math.Min(run, seconds < 0f ? run : Math.Max(0f, seconds - startDelay) * walk);
            float gain = clearNow + reachable * across;
            if (gain > farGain + 1e-4f) { farGain = gain; far = k; }
            if (best < 0 && clears) best = k;
        }
        forced = best < 0;
        int pickK = forced ? far : best;
        pick = names[pickK]; usedSide = sides[pickK];
        return dirs[pickK];
    }

    // Whether the unit way w gets me `need` clear of a line on the side it goes to: the tiles that takes are open and walked within `seconds`
    // (below 0: any time). across: a step's share across the line, above 0; clearNow: how clear I am on that side; run: the way's free tiles.
    static bool Clears(V2 me, V2 w, float across, float clearNow, float need, CombatGround g, float walk, float seconds, float startDelay, out float run)
    {
        float walkNeed = Math.Max(0f, need - clearNow) / across;
        run = g != null && g.Built ? g.FreeRun(me.x, me.y, w.x, w.y, walkNeed + 0.5f) : walkNeed + 0.5f;
        return run + 1e-4f >= walkNeed && (seconds < 0f || startDelay + walkNeed / Math.Max(0.1f, walk) <= seconds + 1e-4f);
    }

    // Any walk judged as PickSide judges its own: along `move` I am `need` clear of the line before its shot is here. A walk along the line gets
    // no clearer than I am.
    public static bool WalksOut(V2 me, V2 move, V2 from, V2 dir, float need, CombatGround g, float walk, float seconds)
    {
        if (Len(move) < 1e-4f) return false;
        V2 w = Norm(move, move);
        float across = V2.Dot(w, Norm(dir, new V2(1f, 0f)).Left);
        int side = across >= 0f ? 1 : -1;
        float gap = LineGap(from, dir, me, out _);
        return across * side < 1e-3f ? Math.Abs(gap) >= need : Clears(me, w, across * side, side * gap, need, g, walk, seconds, 0f, out _);
    }

    // The approach while no shot is on (3.3 R): toward the shooter, turned ObliqueDeg off the line on `side`; the step blocked → the
    // other side, then straight. Within ObliqueMinTiles: straight.
    public static V2 Oblique(V2 me, V2 shooter, int side, CombatGround g, RangeProfile R, float stepLook, out int usedSide)
    {
        usedSide = side == 0 ? 1 : side;
        V2 to = Norm(shooter - me, new V2(1f, 0f));
        if (Len(shooter - me) <= R.ObliqueMinTiles) return to;
        for (int k = 0; k < 2; k++)
        {
            int s = k == 0 ? usedSide : -usedSide;
            V2 w = Rot(to, -s * R.ObliqueDeg);   // side +1 (left of the line shooter → me) is a turn to the right when facing it
            if (g == null || !g.Built || g.StepOk(me.x, me.y, w.x, w.y, stepLook, out _, out _, out _)) { usedSide = s; return w; }
        }
        return to;
    }

    // One frame of the shooter that is most urgent for me (the caller picks it).
    public static RangeDodgeOut Step(in RangeShotIn i, RangeDodgeMemory m, RangeProfile R)
    {
        var o = new RangeDodgeOut { Need = R.Need, ImpactIn = -1f, Pick = "" };
        float need = R.Need;
        // ---- a new shot: its line is the one to clear (a dodge started in the wind-up keeps its side when it is still the way out)
        bool lineKnown = i.HasLine && (i.Phase == RangePhase.Shot || i.Phase == RangePhase.Windup && (i.Locked || i.Final));
        // 검수 8 B1: a shot is new only with a number seen (> 0) and its line (no '#0' of a Shooting tick before its shot)
        if (i.Phase == RangePhase.Shot && i.ShotN > 0 && i.HasLine && i.ShotN != m.ShotN)
        {
            m.ShotN = i.ShotN; m.ShotAt = i.Now - Math.Max(0f, i.ShotAge); m.Passed = false; m.HasLine = i.HasLine; m.Shots++; m.Backing = false;
            if (i.HasLine) { m.From = i.LineFrom; m.Dir = Norm(i.LineDir, new V2(1f, 0f)); }
            if (!m.Active) { m.Early = false; m.Forced = false; m.Pick = ""; m.Side = 0; }
            m.Gap0 = i.HasLine ? LineGap(m.From, m.Dir, i.Me, out _) : 0f;
        }
        else if (lineKnown && i.Phase == RangePhase.Windup && !m.HasLine)
        {
            // locked aim: the line is final at the wind-up's start (the shot follows it): dodged from now (the shot's time ahead);
            // 검수 8 B1: the tick before the shot likewise (its line is the shot's). 검수 8 I1: every shot's line — the last one's pass is undone
            m.From = i.LineFrom; m.Dir = Norm(i.LineDir, new V2(1f, 0f)); m.HasLine = true; m.Passed = false; m.ShotAt = i.Now + Math.Max(0f, i.WindupLeft); m.Gap0 = LineGap(m.From, m.Dir, i.Me, out _);
        }
        // ---- the wind-up, close: the walk starts EarlyStart before its end on the aim's line (the aim follows me: the side counts, not the line)
        if (i.Phase == RangePhase.Windup && !m.HasLine && i.AimMe && !m.Active)
        {
            float left = i.WindupLeft >= 0f ? i.WindupLeft : R.Tell;
            float dist = Len(i.Shooter - i.Me);
            if (left <= R.EarlyStart + 1e-4f && Close(dist, R, i.Walk, i.Body))
            {
                V2 from = i.Shooter, dir = Norm(i.Me - i.Shooter, new V2(1f, 0f));
                m.Move = PickSide(i.Me, from, dir, need, m.ObliqueSide, i.Ground, i.Walk, -1f, R.StartDelay, out string pick, out bool forced, out int side);
                m.Active = true; m.Early = true; m.Side = side; m.Pick = pick; m.Forced = forced; m.Dodges++; m.EarlyN++; if (forced) m.ForcedN++;
                o.Go = true; o.Early = true; o.Pick = pick; o.Forced = forced;
            }
            else if (!m.Active)   // 검수 11 S36: also through the wind-up's last EarlyStart when not close (no early walk)
            {
                // 실기 8e42de5a 결함 1: the game checks its min range (2 + my radius) only when the wind-up starts; through the wind-up the
                // aim follows me, so a body that walks in is shot from 1.0~1.3 tiles (4 of 7 hit) and no side step fits. While a wind-up
                // aimed at me runs: back off to SafeDist (then the side step at the shot fits), and never walk nearer than it
                float safe = SafeDist(R, i.Walk, i.Body);
                m.ShooterAt = i.Shooter; o.Back = true; o.BackDist = safe; o.Dodging = true;
                if (dist < safe)
                {
                    var b = BackDir(i.Me, i.Shooter, i.Ground, out string pick, out bool forced);
                    o.MoveX = b.x; o.MoveY = b.y;
                    if (!m.Backing) { m.Backing = true; m.BackN++; o.Go = true; o.Pick = pick; o.Forced = forced; }
                }
                return o;
            }
            if (m.Active) { o.Dodging = true; o.MoveX = m.Move.x; o.MoveY = m.Move.y; }
            return o;
        }
        if (!m.HasLine || m.Passed)
        {
            // an early walk whose shot never came (the attack broke off); 검수 8 B1: not on a Shooting tick before its shot is seen
            if (m.Active && i.Phase != RangePhase.Windup && !(i.Phase == RangePhase.Shot && m.Early)) m.Active = false;
            if (m.Active) { o.Dodging = true; o.MoveX = m.Move.x; o.MoveY = m.Move.y; }
            return o;
        }
        // ---- the line is known (a shot in flight, or a locked aim): out of it, then stand until it has passed me
        float gap = LineGap(m.From, m.Dir, i.Me, out float along);
        float flown = Math.Max(0f, (i.Now - m.ShotAt) * R.Speed);
        o.Gap = Math.Abs(gap);
        bool before = i.Now < m.ShotAt;   // a locked aim's shot still to come
        float lag = Math.Max(0f, i.HitLagSec);
        float physPass = along + i.Body + R.Radius + R.PassPad;
        float lagTail = lag * R.Speed;
        if (!before && (along < -0.5f || flown > physPass + lagTail || i.Now - m.ShotAt > R.Lifetime + lag))
        {
            m.Passed = true; m.Active = false; m.HasLine = false;
            o.Passed = true; o.PassGap = Math.Abs(gap);
            return o;
        }
        if (!before && flown > physPass)
        {
            o.ImpactIn = Math.Max(0f, (physPass + lagTail - flown) / Math.Max(0.1f, R.Speed));
            if (Math.Abs(gap) >= need + R.ReactPad && !m.Active) return o;
            if (m.Side == 0) m.Side = gap >= 0f ? 1 : -1;
            o.Dodging = true; o.Hold = true;
            return o;
        }
        float impactIn = (Math.Max(0f, along - i.Body - R.Radius) - flown) / Math.Max(0.1f, R.Speed) + (before ? m.ShotAt - i.Now : 0f);
        o.ImpactIn = impactIn;
        // 검수 8 I3: a line that passes farther than Need + ReactPad is not reacted to (tracked only, for its end line)
        if (Math.Abs(gap) >= need + R.ReactPad && !m.Active) return o;
        if (Math.Abs(gap) >= need + R.HoldPad)
        {
            // clear: hold — the body goes on only while its walk does not go back into the line (toward its shooter is along it): Arbitrate
            if (m.Side == 0) m.Side = gap >= 0f ? 1 : -1;
            o.Dodging = true; o.Hold = true;
            return o;
        }
        // 검수 8 I3: not walking yet and the shot still far (its time to me more than the walk out + LateMargin): not yet
        if (!m.Active && impactIn > OutSeconds(Math.Abs(gap), need + R.HoldPad, i.Walk, R.StartDelay) + 0.6f * Math.Max(0f, i.SwingLeft) + R.LateMargin) return o;   // 검수 9 S29: a swing under way
        // repick: not walking yet, the side behind me now (the aim led me), or the step ahead is shut
        bool repick = !m.Active || m.Side != 0 && Math.Abs(gap) > 0.05f && Math.Sign(gap) != m.Side && !m.Early
                      || i.Ground != null && i.Ground.Built && !i.Ground.StepOk(i.Me.x, i.Me.y, m.Move.x, m.Move.y, 0.7f, out _, out _, out _);
        if (m.Active && m.Early && Math.Abs(gap) > 0.05f && Math.Sign(gap) != m.Side) repick = true;   // the shot's line is not where the wind-up's was
        if (repick)
        {
            bool first = !m.Active;
            int prefer = Math.Abs(gap) > 0.05f ? (gap >= 0f ? 1 : -1) : (m.Side != 0 ? m.Side : m.ObliqueSide);
            m.Move = PickSide(i.Me, m.From, m.Dir, need + R.HoldPad, prefer, i.Ground, i.Walk, Math.Max(0f, impactIn), m.Active ? 0f : R.StartDelay, out string pick, out bool forced, out int side);
            if (first) { m.Dodges++; if (forced) m.ForcedN++; o.Go = true; }
            m.Active = true; m.Side = side; m.Pick = pick; m.Forced = forced; m.ObliqueSide = side;
            o.Pick = pick; o.Forced = forced;
        }
        o.Dodging = true; o.MoveX = m.Move.x; o.MoveY = m.Move.y;
        return o;
    }

    // the shot's phase from RangeAttackStateCD.internalState while the state is RangeAttack (decompiled RangeAttackStateSystem: Anticipating
    // lasts one tick and starts the wind-up timer, PreparingToShoot is the wind-up, Shooting shoots on its first tick, CeasingToShoot the end)
    public static RangePhase PhaseOf(bool inRangeState, int internalState)
    {
        if (!inRangeState) return RangePhase.Ready;
        switch (internalState) { case 0: case 1: return RangePhase.Windup; case 2: return RangePhase.Shot; default: return RangePhase.After; }
    }

    public const float LiveClearPad = 0.6f;
    public const float LiveHoldPad = 0.15f;
    public const float LivePassPad = 0.35f;
    public const float LiveReactPad = 1.0f;
    public const float LiveDefaultSpeed = 10f;
    public const float LiveMaxAheadTiles = 18f;
    public const float LiveAheadHorizonSeconds = 2.0f;
    public const float LiveMaxImpactSeconds = 10f;

    public static float LiveSpeed(in LiveProjectile p)
    {
        float v = p.Speed;
        bool finite = !float.IsNaN(v) && !float.IsInfinity(v);
        if (p.SpeedRead) return finite && v > 0f ? v : 0f;
        return finite && v > 0.05f ? v : LiveDefaultSpeed;
    }

    public static float LiveMaxAhead(float body, float rad, float spd, bool isGhost)
    {
        float physMax = body + rad + LivePassPad;
        return isGhost ? physMax : Math.Min(LiveMaxAheadTiles, physMax + Math.Max(0f, spd) * LiveAheadHorizonSeconds);
    }

    // Returns true if any live projectile owned by ownerId is still approaching or inside its hit-lag tail near me.
    public static bool HasLiveProjectileForOwner(V2 me, float body, IReadOnlyList<LiveProjectile> projs, int ownerId, float hitLagSec = 0f)
    {
        if (projs == null || ownerId < 0) return false;
        float lag = Math.Max(0f, hitLagSec);
        for (int i = 0; i < projs.Count; i++)
        {
            var p = projs[i];
            if (p.OwnerId != ownerId) continue;
            var dir = Norm(new V2(p.DirX, p.DirY), new V2(0f, 0f));
            if (dir.x == 0f && dir.y == 0f) continue;
            float absGap = Math.Abs(LineGap(new V2(p.X, p.Y), dir, me, out float along));
            float rad = p.Radius > 0.05f ? p.Radius : 0.5f;
            float spd = LiveSpeed(in p);
            float aPass = -(body + rad + LivePassPad) - lag * spd;
            float aMax = LiveMaxAhead(body, rad, spd, p.IsGhost);
            if (along >= aPass && along <= aMax && absGap <= rad + LiveClearPad + LiveReactPad)
                return true;
        }
        return false;
    }

    static readonly string[] LivePickNamesPos = { "side+", "diag+", "side-", "diag-" };
    static readonly string[] LivePickNamesNeg = { "side-", "diag-", "side+", "diag+" };
    static readonly int[] LivePickSidesPos = { 1, 1, -1, -1 };
    static readonly int[] LivePickSidesNeg = { -1, -1, 1, 1 };
    static readonly float[] LiveSampleFracs = { 0.35f, 0.70f, 1.0f };

    // Evaluates all live in-flight enemy projectiles together and computes a multi-shot-safe lateral dodge or hold.
    public static bool EvaluateLiveProjectiles(
        V2 me, float body, float walk, float swingLeft, CombatGround g,
        IReadOnlyList<LiveProjectile> projs, ref int lastSide, out RangeLiveOut o,
        V2 committedDir = default, int committedSide = 0, float hitLagSec = 0f, float stepLook = 0.7f)
    {
        o = new RangeLiveOut { ImpactIn = -1f, Pick = "" };
        if (projs == null || projs.Count == 0) return false;

        float lag = Math.Max(0f, hitLagSec);
        int activeCount = 0;
        bool anyNonTail = false;
        int primaryIdx = -1;
        bool primaryNeedsMove = false;
        float primaryUrgency = float.MaxValue;
        float primaryGap = 0f, primaryNeed = 0f, primaryImpact = -1f;
        V2 primaryFrom = default, primaryDir = default;

        // Pass 1: find all approaching/overlapping/lag-tail threats and select the most urgent primary threat.
        for (int i = 0; i < projs.Count; i++)
        {
            var p = projs[i];
            var dir = Norm(new V2(p.DirX, p.DirY), new V2(0f, 0f));
            if (dir.x == 0f && dir.y == 0f) continue;
            float rad = p.Radius > 0.05f ? p.Radius : 0.5f;
            float spd = LiveSpeed(in p);
            float need = rad + LiveClearPad;
            var from = new V2(p.X, p.Y);
            float gap = LineGap(from, dir, me, out float along);
            float physPass = -(body + rad + LivePassPad);
            float aPass = physPass - lag * spd;
            float aMax = LiveMaxAhead(body, rad, spd, p.IsGhost);
            if (along < aPass || along > aMax) continue;
            float absGap = Math.Abs(gap);
            if (absGap > need + LiveReactPad) continue;
            bool inTail = p.IsGhost || along < physPass;
            float impactIn;
            if (p.IsGhost)
                impactIn = p.TailLeft > 0f ? p.TailLeft : lag;
            else if (inTail)
                impactIn = spd > 1e-4f ? Math.Max(0f, (along - aPass) / spd) : 0f;
            else
            {
                float distToHit = Math.Max(0f, along - body - rad);
                impactIn = distToHit <= 0f ? 0f
                    : spd > 1e-4f ? Math.Min(LiveMaxImpactSeconds, distToHit / spd) : LiveMaxImpactSeconds;
                if (impactIn > LiveAheadHorizonSeconds && along > 14f) continue;
            }

            activeCount++;
            if (!inTail) anyNonTail = true;
            bool needsMove = !inTail && absGap < need + LiveHoldPad;
            if (needsMove)
            {
                float outNeed = OutSeconds(absGap, need + LiveHoldPad, walk, 0.05f) + 0.6f * Math.Max(0f, swingLeft) + 0.25f;
                if (impactIn > outNeed && along > 10f) needsMove = false;
            }
            if (needsMove)
            {
                if (!primaryNeedsMove || impactIn < primaryUrgency)
                {
                    primaryNeedsMove = true;
                    primaryUrgency = impactIn;
                    primaryIdx = i;
                    primaryGap = gap;
                    primaryNeed = need;
                    primaryImpact = impactIn;
                    primaryFrom = from;
                    primaryDir = dir;
                }
            }
            else if (!primaryNeedsMove && absGap < need + LiveHoldPad + 0.45f && impactIn < primaryUrgency)
            {
                primaryUrgency = impactIn;
                primaryIdx = i;
                primaryGap = gap;
                primaryNeed = need;
                primaryImpact = impactIn;
                primaryFrom = from;
                primaryDir = dir;
            }
        }

        if (primaryIdx < 0) return false;
        o.Active = true;
        o.Dodging = true;
        o.Count = activeCount;
        o.Need = primaryNeed;
        o.Gap = Math.Abs(primaryGap);
        o.ImpactIn = primaryImpact;
        o.From = primaryFrom;
        o.Dir = primaryDir;
        o.At = primaryIdx;

        if (!primaryNeedsMove)
        {
            o.Hold = true;
            o.InTail = !anyNonTail;
            if (lastSide == 0) lastSide = primaryGap >= 0f ? 1 : -1;
            return true;
        }

        bool hasCommit = committedSide != 0
            && (committedDir.x * committedDir.x + committedDir.y * committedDir.y > 1e-6f)
            && V2.Dot(Norm(committedDir, new V2(0f, 0f)), primaryDir) > 0.5f;
        bool commitApplied = hasCommit && Math.Abs(primaryGap) <= 0.45f;
        int prefer;
        if (commitApplied) prefer = committedSide >= 0 ? 1 : -1;
        else if (Math.Abs(primaryGap) > 0.05f) prefer = primaryGap >= 0f ? 1 : -1;
        else prefer = lastSide != 0 ? lastSide : 1;
        bool stickySide = commitApplied || (lastSide != 0 && prefer == lastSide);
        var perpP = new V2(-primaryDir.y, primaryDir.x);
        var perpM = new V2(primaryDir.y, -primaryDir.x);
        var diagP = Norm(new V2(perpP.x + primaryDir.x * 0.6f, perpP.y + primaryDir.y * 0.6f), perpP);
        var diagM = Norm(new V2(perpM.x + primaryDir.x * 0.6f, perpM.y + primaryDir.y * 0.6f), perpM);
        bool posFirst = prefer >= 0;
        var sides = posFirst ? LivePickSidesPos : LivePickSidesNeg;
        var names = posFirst ? LivePickNamesPos : LivePickNamesNeg;
        float primarySpd = LiveSpeed(projs[primaryIdx]);
        bool canRetreat = primarySpd < Math.Max(0.5f, walk) * 0.5f;
        float primaryAlong = V2.Dot(me - primaryFrom, primaryDir);
        var awayDir = primaryAlong >= 0f ? primaryDir : primaryDir * -1f;

        int bestIdx = -1;
        V2 bestDir = posFirst ? perpP : perpM;
        float bestScore = float.NegativeInfinity;
        bool bestClear = false;

        for (int k = 0; k < (canRetreat ? 5 : 4); k++)
        {
            // Keep a safe lateral dodge when one is available.
            if (k == 4 && bestClear) break;
            V2 d = k == 4 ? awayDir : posFirst
                ? (k == 0 ? perpP : k == 1 ? diagP : k == 2 ? perpM : diagM)
                : (k == 0 ? perpM : k == 1 ? diagM : k == 2 ? perpP : diagP);
            bool clearsAll = LiveWayClears(me, d, body, walk, g, projs, o, out float run, out float minMargin, out bool stepOk, hitLagSec: lag, stepLook: stepLook);
            float keepSideBonus = (stickySide && k < 2 && clearsAll) ? 25f : 0f;
            float score = (clearsAll ? 100f : 0f) + (stepOk ? 40f : 0f) + keepSideBonus + minMargin * 10f + Math.Min(run, 2.5f) - k * 0.2f;
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = k;
                bestDir = d;
                bestClear = clearsAll;
            }
        }

        if (bestIdx < 0) bestIdx = 0;
        lastSide = bestIdx == 4 ? prefer : sides[bestIdx];
        o.MoveX = bestDir.x;
        o.MoveY = bestDir.y;
        o.Pick = bestIdx == 4 ? "away" : names[bestIdx];
        o.Forced = !bestClear;
        return true;
    }

    // A step must clear the primary shot sideways or beyond its reach, avoid all shots in transit and pass StepOk.
    static bool LiveWayClears(V2 me, V2 d, float body, float walk, CombatGround g, IReadOnlyList<LiveProjectile> projs, in RangeLiveOut o, out float run, out float minMargin, out bool stepOk, List<int> met = null, float hitLagSec = 0f, float stepLook = 0.7f)
    {
        float targetClear = o.Need + LiveHoldPad;
        float stepTime = Math.Max(0.18f, Math.Min(0.45f, o.ImpactIn > 0.05f ? o.ImpactIn : 0.30f));
        float moveEffWalk = Math.Max(0.5f, walk);
        float effLook = Math.Max(0.1f, stepLook);
        bool isStand = d.x == 0f && d.y == 0f;
        float wantDist = Math.Max(targetClear, Math.Min(3.0f, Math.Max(1.0f, moveEffWalk * stepTime)));
        run = isStand ? 0f : (g != null && g.Built) ? g.FreeRun(me.x, me.y, d.x, d.y, wantDist) : wantDist;
        stepOk = !isStand && (g == null || !g.Built || g.StepOk(me.x, me.y, d.x, d.y, effLook, out _, out _, out _));
        float moveDist = Math.Min(run, Math.Max(0.5f, moveEffWalk * Math.Max(0.15f, Math.Min(0.35f, stepTime))));
        float moveDur = moveDist / moveEffWalk;
        var end = new V2(me.x + d.x * moveDist, me.y + d.y * moveDist);

        // Evaluate clearance against ALL active approaching and lag-tail projectiles at both endpoint and intermediate transit samples.
        minMargin = float.MaxValue;
        float primaryEndGap = Math.Abs(LineGap(o.From, o.Dir, end, out float primaryEndAlong));
        bool primaryCleared = primaryEndGap >= targetClear - 0.05f;
        bool clearsAll = true;
        bool primaryAdded = false;
        float lag = Math.Max(0f, hitLagSec);
        for (int j = 0; j < projs.Count; j++)
        {
            var pj = projs[j];
            var dj = Norm(new V2(pj.DirX, pj.DirY), new V2(0f, 0f));
            if (dj.x == 0f && dj.y == 0f) continue;
            float rj = pj.Radius > 0.05f ? pj.Radius : 0.5f;
            float spdj = LiveSpeed(in pj);
            float nj = rj + LiveClearPad;
            var pjFrom = new V2(pj.X, pj.Y);
            if (FliesOff(pjFrom, dj, spdj, me, moveEffWalk, body + rj, lag, pj.IsGhost)) continue;
            bool clears = true;
            float gjEnd = Math.Abs(LineGap(pjFrom, dj, end, out float ajEnd));
            float aPassJ = -(body + rj + LivePassPad) - lag * spdj;
            float aMaxJ = LiveMaxAhead(body, rj, spdj, pj.IsGhost);
            float effSpd = pj.IsGhost ? 0f : spdj;
            if (j == o.At && !primaryCleared)
            {
                ajEnd = primaryEndAlong - effSpd * moveDur;
                if (ajEnd < aPassJ - 0.05f || ajEnd > aMaxJ + 0.05f)
                {
                    primaryCleared = true;
                    float alongMargin = Math.Max(aPassJ - ajEnd, ajEnd - aMaxJ);
                    minMargin = Math.Min(minMargin, alongMargin);
                }
            }
            if (ajEnd >= aPassJ && ajEnd <= aMaxJ)
            {
                float marginEnd = gjEnd - nj;
                if (marginEnd < minMargin) minMargin = marginEnd;
                if (gjEnd < nj) clears = false;
            }
            // Check intermediate transit samples for every approaching projectile (including primary) so stepping across an imminent shot is rejected.
            float gjStartSigned = LineGap(pjFrom, dj, me, out _);
            float gjEndSigned = LineGap(pjFrom, dj, end, out _);
            for (int si = 0; si < LiveSampleFracs.Length; si++)
            {
                float frac = LiveSampleFracs[si];
                float tAt = moveDur * frac;
                var meAt = new V2(me.x + d.x * (moveDist * frac), me.y + d.y * (moveDist * frac));
                var pjAt = new V2(pj.X + dj.x * (effSpd * tAt), pj.Y + dj.y * (effSpd * tAt));
                float dx = meAt.x - pjAt.x, dy = meAt.y - pjAt.y;
                float sep = (float)Math.Sqrt(dx * dx + dy * dy);
                float transitMargin = sep - (body + rj + 0.35f);
                if (transitMargin < minMargin) minMargin = transitMargin;
                if (transitMargin < 0f) clears = false;
            }
            if (gjStartSigned * gjEndSigned < -1e-4f)
            {
                float crossFrac = Math.Abs(gjStartSigned) / (Math.Abs(gjStartSigned) + Math.Abs(gjEndSigned));
                float tCross = moveDur * crossFrac;
                var meCross = new V2(me.x + d.x * (moveDist * crossFrac), me.y + d.y * (moveDist * crossFrac));
                var pjCross = new V2(pj.X + dj.x * (effSpd * tCross), pj.Y + dj.y * (effSpd * tCross));
                float cdx = meCross.x - pjCross.x, cdy = meCross.y - pjCross.y;
                float cSep = (float)Math.Sqrt(cdx * cdx + cdy * cdy);
                float crossMargin = cSep - (body + rj + 0.35f);
                if (crossMargin < minMargin) minMargin = crossMargin;
                if (crossMargin < 0f) clears = false;
            }
            if (clears) continue;
            clearsAll = false;
            if (j == o.At) primaryAdded = true;
            if (met != null) met.Add(pj.OwnerId);
        }
        bool primaryFail = !(primaryCleared && stepOk && run >= effLook);
        if (primaryFail && !primaryAdded && met != null) met.Add(projs[o.At].OwnerId);
        if (minMargin == float.MaxValue) minMargin = primaryEndGap - o.Need;
        return clearsAll && !primaryFail;
    }

    // Any walk (one that cannot be walked: a stand) judged as the live dodge judges its own ways: whether it gets me out of the shots `o`
    // (EvaluateLiveProjectiles) walks out of. met: the owners of those it does not get me out of.
    public static bool LiveWalksOut(V2 me, V2 move, float body, float walk, CombatGround g, IReadOnlyList<LiveProjectile> projs, in RangeLiveOut o, List<int> met = null, float hitLagSec = 0f, float stepLook = 0.7f)
        => LiveWayClears(me, Len(move) >= 1e-4f && walk > 0f ? Norm(move, move) : new V2(0f, 0f), body, walk, g, projs, o, out _, out _, out _, met, hitLagSec, stepLook);

    // a shot that is past me (including its hit-lag tail) and flies faster than I walk: no step of mine meets it again
    static bool FliesOff(V2 from, V2 dir, float speed, V2 me, float walk, float reach, float hitLagSec = 0f, bool isGhost = false)
    {
        if (isGhost) return false;
        LineGap(from, dir, me, out float along);
        return along < -(reach + LivePassPad) - Math.Max(0f, hitLagSec) * speed && speed > walk;
    }

    // Returns false if stepping along move for look seconds would re-enter or cross any approaching or lag-tail live projectile corridor.
    public static bool LiveKeepsClear(V2 me, V2 move, float walk, float body, IReadOnlyList<LiveProjectile> projs, float look = HoldLook, List<int> met = null, float hitLagSec = 0f, float extraClearPad = 0f)
    {
        bool clear = true;
        if (projs == null || projs.Count == 0) return true;
        float ml = Len(move);
        if (ml < 1e-5f) return true;
        float step = Math.Max(0.25f, walk * look);
        var delta = new V2(move.x / ml * step, move.y / ml * step);
        float lag = Math.Max(0f, hitLagSec);
        for (int i = 0; i < projs.Count; i++)
        {
            var p = projs[i];
            var dir = Norm(new V2(p.DirX, p.DirY), new V2(0f, 0f));
            if (dir.x == 0f && dir.y == 0f) continue;
            float rad = p.Radius > 0.05f ? p.Radius : 0.5f;
            float spd = LiveSpeed(in p);
            float need = rad + LiveClearPad + Math.Max(0f, extraClearPad);
            float aPass = -(body + rad + LivePassPad) - lag * spd;
            float aMax = LiveMaxAhead(body, rad, spd, p.IsGhost);
            var from = new V2(p.X, p.Y);
            if (FliesOff(from, dir, spd, me, walk, body + rad, lag, p.IsGhost)) continue;
            float s0 = LineGap(from, dir, me, out float a0);
            bool startedOutside = a0 < aPass || a0 > aMax;
            float da = V2.Dot(delta, dir);
            float ds = V2.Cross(dir, delta);
            // Clip t in [0, 1] to the longitudinal window a(t) in [aPass, aMax].
            float t0 = 0f, t1 = 1f;
            if (Math.Abs(da) < 1e-6f)
            {
                if (startedOutside) continue;
            }
            else if (da > 0f)
            {
                float tMin = (aPass - a0) / da;
                float tMax = (aMax - a0) / da;
                if (tMin > t0) t0 = tMin;
                if (tMax < t1) t1 = tMax;
            }
            else
            {
                float tMin = (aMax - a0) / da;
                float tMax = (aPass - a0) / da;
                if (tMin > t0) t0 = tMin;
                if (tMax < t1) t1 = tMax;
            }
            if (t0 > t1) continue;
            float sStart = s0 + ds * t0, sEnd = s0 + ds * t1;
            bool crosses = sStart * sEnd < 0f && (Math.Abs(sStart) > 0.05f || Math.Abs(sEnd) > 0.05f);
            float gStart = Math.Abs(sStart), gEnd = Math.Abs(sEnd);
            bool enters = startedOutside ? Math.Min(gStart, gEnd) < need : gEnd < need && gEnd <= gStart + 1e-4f;
            if (!crosses && !enters) continue;
            clear = false;
            if (met == null) return false;
            met.Add(p.OwnerId);
        }
        return clear;
    }

    public static string F2(float f) => f.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
}
