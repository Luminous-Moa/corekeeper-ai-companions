// AICombatMeasure — 전투 스크립트 1a: what the game is measured for before the 1b body states are written (design 8.2
// "1단계 측정 항목", review 2 2.1-2 / 2.1-11; the procedure is measure-1a.md beside the design). Unity-free (core-tests CSM).
//
// It is fed the per-frame reads (AICombatSense) and makes the COMBAT-MEASURE lines:
//   tell       an enemy's wind-up first seen: the predicted end, made in THAT frame (prediction = the game timer's rest then)
//   tellend    the wind-up → attack transition: the actual time against that prediction
//   hit        my health dropped: how long after the wind-up's end (seconds and server ticks), at what distance
//   hitrec     the game's own damage record names this enemy (PlayerRecentAttackersBuffer): its tick against the
//              wind-up's end tick — a hit is seen here also when my health did not drop (a test's no-death, a refill)
//   attackend  the attack is over: hits taken in it, how far the enemy lunged, when I had left its zone
//   summary    counts and percentiles of the above
// and, apart: the walk while swinging (CombatWalkRatio) and the per-frame cost (CombatCost).
// Times are the server world's seconds (the clock the game's attack timers run on).
using System;
using System.Collections.Generic;
using System.Globalization;

public struct CombatFoeSample
{
    public int Id; public string Name;
    public int Phase;                 // 0 none, 1 wind-up, 2 attacking
    public float PhaseLeft;           // seconds left of the phase (-1 unknown)
    public float Anticipation;        // the wind-up's length (-1 unknown)
    public float AttackLen;           // the attack phase's length (-1 unknown)
    public bool HitDone;
    public bool State0;               // wind-up: the game's inner state is still 0 — its timer has not started, PhaseLeft is the whole wind-up
    public float X, Y;
    public float Zone;                // the circle around it this attack is taken to reach (AICombatScript.ZoneRadius)
    public string ZoneOf;             // what the zone is made of (hit centre + radius + lunge(source) + my radius(source) + pad) — given only on the frame a wind-up starts (the tell line prints it)
    public long RecTick;              // the tick of the game's latest damage record on me by this enemy (-1 none)
}

public struct CombatMeSample
{
    public double T;                  // seconds of the clock the game's attack timers run on (CombatClock)
    public long Tick; public float TickRate;   // server tick and ticks per second (0 unknown)
    public int Hp;
    public bool EnvironmentalDrop;
    public bool HpIsHit;              // the drop of this frame is a hit (not a lower max health)
    public float X, Y;
    public int DotTick;               // largest active DoT condition value on this hurt frame (0 none)
}

public sealed class CombatMeasure
{
    sealed class Track
    {
        public string Name = ""; public int Phase; public int N;
        public bool Open;                                   // an attack is being followed
        public double TellSeenAt = double.NaN, PredEnd = double.NaN, StrikeStart = double.NaN, EndedAt = double.NaN;
        public float MeX, MeY, DistAtTell, DistAtEnd = -1f, FoeEndX, FoeEndY, Lunge, Zone;
        public double MoveAt = double.NaN, ExitAt = double.NaN, FirstHitAt = double.NaN;
        public int Hits, RecHits; public float X, Y; public bool HitDone, State0; public int LastFrame;
        public long StrikeTick = -1, RecTick = -1; public bool RecInit; public float DistAtHit = -1f; public int RecFrame = -1; public int Counted;
    }
    readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();
    readonly List<int> _gone = new List<int>();
    public readonly List<string> Lines = new List<string>();
    public readonly List<(int foeId, long tick)> FrameRecHits = new List<(int, long)>();
    int _hp = -1, _frame;
    public float HitDelay = 0.2f;     // CombatScriptParams.VictimHitDelay: distAtHit is my distance this long after the wind-up's end
    public float MinHitDrop = 5f;     // CombatScriptParams.MinHitDrop: a smaller health drop is this enemy's hit only with a damage record of it (1b-2)
    public int HitsCounted, SmallDrops;   // hits by that rule since ResetSamples (a health drop and the record of the same hit are one); small drops left out
    public readonly List<float> RecTicks = new List<float>();
    // the summary's samples
    public readonly List<float> PredErr = new List<float>(), HitAfter = new List<float>(), HitTicks = new List<float>(), Lunges = new List<float>(), Exits = new List<float>(), MoveDelays = new List<float>();
    public int Tells, Attacks, AttacksHit0, AttacksHit1, AttacksHit2, HitsUnplaced, ExitsMissed, State0Tells;
    // 2a-1 (design 2.3, 9.3-5): per enemy kind since the game started — NOT cleared by ResetSamples: the kind's lunge and the
    // hit's delay after the wind-up's end, so that fights against other melee kinds (the user's own play, combatwatch.on)
    // give their numbers through the same lines. One "kind-tally" line per kind whose count moved (KindLines).
    public sealed class KindTally { public int Attacks, HitAttacks, Said; public readonly List<float> Lunges = new List<float>(), HitTicks = new List<float>(), RecTicks = new List<float>(), HitDistAtTellEnd = new List<float>(); }
    public readonly Dictionary<string, KindTally> Kinds = new Dictionary<string, KindTally>(StringComparer.Ordinal);
    const int KindKeep = 512;
    KindTally Kind(string name) { name = string.IsNullOrEmpty(name) ? "?" : name; if (!Kinds.TryGetValue(name, out var k)) Kinds[name] = k = new KindTally(); return k; }
    static void Keep(List<float> l, float v) { if (l.Count < KindKeep) l.Add(v); }

    // A new combat mode (or a new measure line): the summary is of that stretch only. The attacks being followed stay.
    public void ResetSamples()
    {
        PredErr.Clear(); HitAfter.Clear(); HitTicks.Clear(); Lunges.Clear(); Exits.Clear(); MoveDelays.Clear(); RecTicks.Clear();
        Tells = 0; Attacks = 0; AttacksHit0 = 0; AttacksHit1 = 0; AttacksHit2 = 0; HitsUnplaced = 0; ExitsMissed = 0; State0Tells = 0; HitsCounted = 0; SmallDrops = 0;
    }
    // the number (n=) of this enemy's attack being followed or last followed; 0 before its first
    public int AttackNo(int foeId) => _tracks.TryGetValue(foeId, out var t) ? t.N : 0;
    // the last hit placed on an enemy (the caller keeps "it hit me s seconds ago")
    public int LastHitFoe = -1; public double LastHitAt = double.NaN;

    static string F(double v, string f = "0.000") => double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture);
    static string Sg(double v) => double.IsNaN(v) ? "-" : (v >= 0 ? "+" : "") + v.ToString("0.000", CultureInfo.InvariantCulture);
    static float D(float ax, float ay, float bx, float by) => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    // One frame: me and every enemy read this frame (an enemy missing from `foes` is gone).
    public void Frame(in CombatMeSample me, IReadOnlyList<CombatFoeSample> foes)
    {
        LastHitFoe = -1; FrameRecHits.Clear(); _frame++;
        int n = foes == null ? 0 : foes.Count;
        for (int k = 0; k < n; k++)
        {
            var f = foes[k];
            if (!_tracks.TryGetValue(f.Id, out var t)) _tracks[f.Id] = t = new Track();
            t.Name = f.Name ?? ""; t.LastFrame = _frame; t.X = f.X; t.Y = f.Y; t.HitDone = f.HitDone;
            float d = D(me.X, me.Y, f.X, f.Y);
            if (f.Phase == 1 && t.Phase != 1)
            {
                if (t.Open) Close(t, f.Id, me, "다음 전조가 시작됨");
                t.Open = true; t.N++; Tells++;
                t.TellSeenAt = me.T; t.PredEnd = f.PhaseLeft >= 0f ? me.T + f.PhaseLeft : double.NaN;
                t.StrikeStart = double.NaN; t.EndedAt = double.NaN; t.Hits = 0; t.RecHits = 0; t.Counted = 0; t.StrikeTick = -1; t.DistAtHit = -1f; t.FirstHitAt = double.NaN; t.MoveAt = double.NaN; t.ExitAt = double.NaN;
                t.MeX = me.X; t.MeY = me.Y; t.DistAtTell = d; t.DistAtEnd = -1f; t.Lunge = 0f; t.Zone = f.Zone;
                // inner state 0: the timer starts on a later tick, so this prediction can be a tick early — said on the lines and
                // kept out of the summary's prediction error
                t.State0 = f.State0; if (f.State0) State0Tells++;
                // how late the wind-up was first seen: its length minus the rest of its timer
                double late = f.PhaseLeft >= 0f && f.Anticipation >= 0f ? f.Anticipation - f.PhaseLeft : double.NaN;
                Lines.Add($"tell e={f.Id} id={t.Name} n={t.N} at=@{F(me.T)} seenLate={Sg(late)}s left={F(f.PhaseLeft)} predEnd=@{F(t.PredEnd)} dist={F(d, "0.00")} zone={F(f.Zone, "0.00")}{(string.IsNullOrEmpty(f.ZoneOf) ? "" : " zoneOf=" + f.ZoneOf)} state0={(f.State0 ? 1 : 0)}");
            }
            if (f.Phase == 2 && t.Phase != 2)
            {
                if (!t.Open || t.Phase != 1)
                {
                    // the wind-up was never seen (first read in the attack): an attack without a prediction
                    if (t.Open) Close(t, f.Id, me, "전조 없이 다음 공격");
                    t.Open = true; t.N++; t.TellSeenAt = double.NaN; t.PredEnd = double.NaN; t.Hits = 0; t.RecHits = 0; t.Counted = 0; t.DistAtHit = -1f; t.FirstHitAt = double.NaN; t.MoveAt = double.NaN; t.ExitAt = double.NaN;
                    t.MeX = me.X; t.MeY = me.Y; t.DistAtTell = d; t.Lunge = 0f; t.Zone = f.Zone; t.EndedAt = double.NaN; t.State0 = false;
                }
                // the transition's own time from the attack timer (its rest now minus its length); the frame's time when the length is unknown
                bool byTimer = f.AttackLen > 0f && f.PhaseLeft >= 0f;
                t.StrikeStart = byTimer ? me.T + f.PhaseLeft - f.AttackLen : me.T;
                t.DistAtEnd = d; t.FoeEndX = f.X; t.FoeEndY = f.Y;
                t.StrikeTick = me.TickRate > 0f && me.Tick > 0 ? me.Tick - (long)Math.Round((me.T - t.StrikeStart) * me.TickRate) : -1;
                double err = t.StrikeStart - t.PredEnd;
                if (!double.IsNaN(err) && !t.State0) PredErr.Add((float)Math.Abs(err));
                Lines.Add($"tellend e={f.Id} id={t.Name} n={t.N} pred=@{F(t.PredEnd)} actual=@{F(t.StrikeStart)} err={Sg(err)}s by={(byTimer ? "timer" : "frame")} seen=@{F(me.T)} dist={F(d, "0.00")} attackLen={F(f.AttackLen)} state0={(t.State0 ? 1 : 0)}");
            }
            if (t.Open && f.Phase > 0)
            {
                if (double.IsNaN(t.MoveAt) && D(me.X, me.Y, t.MeX, t.MeY) > 0.05f) t.MoveAt = me.T;
                if (double.IsNaN(t.ExitAt) && t.Zone > 0f && d > t.Zone) t.ExitAt = me.T;
                if (f.Phase == 2) { float l = D(f.X, f.Y, t.FoeEndX, t.FoeEndY); if (l > t.Lunge) t.Lunge = l; }
            }
            if (t.Open && t.DistAtHit < 0f && !double.IsNaN(t.StrikeStart) && me.T >= t.StrikeStart + HitDelay - 1e-6) t.DistAtHit = d;
            // the game's own damage record of this enemy on me moved on: a hit, whatever my health shows
            if (!t.RecInit) { t.RecInit = true; t.RecTick = f.RecTick; }
            else if (me.EnvironmentalDrop) t.RecTick = Math.Max(t.RecTick, f.RecTick);
            else if (f.RecTick > t.RecTick)
            {
                t.RecTick = f.RecTick; t.RecFrame = _frame;
                FrameRecHits.Add((f.Id, f.RecTick));
                bool placed = t.Open && t.StrikeTick >= 0;
                long after = placed ? f.RecTick - t.StrikeTick : 0;
                if (t.Open) { t.RecHits++; if (t.RecHits > t.Counted) { t.Counted = t.RecHits; HitsCounted++; } }
                else HitsCounted++;
                if (placed) { RecTicks.Add(after); Keep(Kind(t.Name).RecTicks, after); }
                LastHitFoe = f.Id; LastHitAt = me.T;
                Lines.Add($"hitrec e={f.Id} id={t.Name} n={t.N} recTick={f.RecTick} tellEndTick={(t.StrikeTick >= 0 ? t.StrikeTick.ToString() : "-")} afterTellEnd_ticks={(placed ? after.ToString() : "-")} seenAtTick={me.Tick} hp={me.Hp} phase={f.Phase} dist={F(d, "0.00")}");
            }
            if (f.Phase == 0 && t.Phase != 0 && t.Open) { t.EndedAt = me.T; }
            t.Phase = f.Phase;
        }
        // my health dropped: on which attack (the one whose wind-up ended most recently, at most 1.5 s ago)
        if (_hp > 0 && me.Hp < _hp && me.HpIsHit && !me.EnvironmentalDrop)
        {
            int best = -1; double bestAge = double.MaxValue;
            foreach (var kv in _tracks)
            {
                var t = kv.Value;
                if (!t.Open || double.IsNaN(t.StrikeStart)) continue;
                double age = me.T - t.StrikeStart;
                if (age < -0.051 || age > 1.5) continue;
                if (age < bestAge) { bestAge = age; best = kv.Key; }
            }
            // the game's damage record named another enemy in this frame: the drop is that record's hit (counted there), not this attack's
            int recNow = -1;
            foreach (var kv in _tracks) if (kv.Value.RecFrame == _frame) { recNow = kv.Key; break; }
            if (recNow >= 0 && best != recNow)
            {
                Lines.Add($"hit hp={_hp}->{me.Hp} e={recNow} id={_tracks[recNow].Name} src=rec at=@{F(me.T)} tick={me.Tick} (the damage record of this frame names it: counted by the record)");
                best = -2;
            }
            if (recNow < 0 && me.DotTick > 0 && AIDownCause.MatchesDotTick(_hp - me.Hp, me.DotTick))
            {
                Lines.Add($"hit hp={_hp}->{me.Hp} src=dot dotTick={me.DotTick} at=@{F(me.T)} tick={me.Tick} (matches active DoT tick with no damage record: not counted as an enemy hit)");
                best = -2;
            }
            // 1b-2: a small drop (the stray -1 ~ -2 the measure saw: 4 of them were put on the attack before) is this enemy's hit
            // only when the game's damage record names it in this frame
            if (best >= 0 && _hp - me.Hp < MinHitDrop && _tracks[best].RecFrame != _frame)
            {
                SmallDrops++;
                Lines.Add($"hit hp={_hp}->{me.Hp} src=small at=@{F(me.T)} tick={me.Tick} (under {MinHitDrop.ToString("0", CultureInfo.InvariantCulture)} and no damage record of e={best}: not counted as its hit)");
                best = -2;
            }
            if (best >= 0)
            {
                var t = _tracks[best];
                t.Hits++; if (t.Hits > t.Counted) { t.Counted = t.Hits; HitsCounted++; }
                if (t.Hits == 1) t.FirstHitAt = me.T;
                float ticks = me.TickRate > 0f ? (float)(bestAge * me.TickRate) : float.NaN;
                HitAfter.Add((float)bestAge); if (!float.IsNaN(ticks)) { HitTicks.Add(ticks); Keep(Kind(t.Name).HitTicks, ticks); }
                if (t.DistAtEnd >= 0f) Keep(Kind(t.Name).HitDistAtTellEnd, t.DistAtEnd);
                LastHitFoe = best; LastHitAt = me.T;
                Lines.Add($"hit hp={_hp}->{me.Hp} e={best} id={t.Name} n={t.N} after={Sg(bestAge)}s ticks={(float.IsNaN(ticks) ? "-" : ticks.ToString("0.0", CultureInfo.InvariantCulture))} hitNo={t.Hits} phase={t.Phase} hitDone={(t.HitDone ? 1 : 0)} dist={F(D(me.X, me.Y, t.X, t.Y), "0.00")} distAtTellEnd={F(t.DistAtEnd, "0.00")} tick={me.Tick} tellEndTick={(t.StrikeTick >= 0 ? t.StrikeTick.ToString() : "-")}");
            }
            else if (best == -1)
            {
                HitsUnplaced++;
                Lines.Add($"hit hp={_hp}->{me.Hp} src=none at=@{F(me.T)} tick={me.Tick} (no enemy attack's wind-up ended within the last 1.5 s)");
            }
        }
        _hp = me.Hp;
        // attacks that ended this frame, enemies that are gone
        _gone.Clear();
        foreach (var kv in _tracks)
        {
            var t = kv.Value;
            if (t.LastFrame != _frame) { if (t.Open) Close(t, kv.Key, me, "적이 사라짐"); _gone.Add(kv.Key); continue; }
            // a hit can come a tick or two after the state left the attack (the interpolation delay): the line waits 0.3 s
            if (t.Open && t.Phase == 0 && !double.IsNaN(t.EndedAt) && me.T - t.EndedAt >= 0.3) Close(t, kv.Key, me, "");
        }
        foreach (int id in _gone) _tracks.Remove(id);
    }

    void Close(Track t, int id, in CombatMeSample me, string note)
    {
        t.Open = false; Attacks++;
        int hits = Math.Max(t.Hits, t.RecHits);   // a hit is my health dropping or the game's damage record naming this enemy
        if (hits == 0) AttacksHit0++; else if (hits == 1) AttacksHit1++; else AttacksHit2++;
        double from = t.TellSeenAt;
        double exit = double.IsNaN(from) ? double.NaN : t.ExitAt - from, move = double.IsNaN(from) ? double.NaN : t.MoveAt - from;
        if (!double.IsNaN(exit)) Exits.Add((float)exit); else if (!double.IsNaN(move)) ExitsMissed++;
        if (!double.IsNaN(move)) MoveDelays.Add((float)move);
        if (!double.IsNaN(t.StrikeStart)) Lunges.Add(t.Lunge);
        var kt = Kind(t.Name); kt.Attacks++; if (hits > 0) kt.HitAttacks++; if (!double.IsNaN(t.StrikeStart)) Keep(kt.Lunges, t.Lunge);
        double len = double.IsNaN(t.StrikeStart) || double.IsNaN(t.EndedAt) ? double.NaN : t.EndedAt - t.StrikeStart;
        Lines.Add($"attackend e={id} id={t.Name} n={t.N} len={F(len)} hits={hits} hpHits={t.Hits} recHits={t.RecHits} firstHit={Sg(double.IsNaN(t.FirstHitAt) || double.IsNaN(t.StrikeStart) ? double.NaN : t.FirstHitAt - t.StrikeStart)}s lunge={F(t.Lunge, "0.00")} distAtTell={F(t.DistAtTell, "0.00")} distAtTellEnd={F(t.DistAtEnd, "0.00")} distAtHit={F(t.DistAtHit, "0.00")} zone={F(t.Zone, "0.00")} move={Sg(move)}s exit={Sg(exit)}s{(note != "" ? " note=" + note.Replace(' ', '_') : "")}");
    }

    public static float Pct(List<float> l, float q)
    {
        if (l == null || l.Count == 0) return float.NaN;
        var c = new List<float>(l); c.Sort((a, b) => a.CompareTo(b));
        int i = (int)Math.Ceiling(q * c.Count) - 1;
        return c[Math.Max(0, Math.Min(c.Count - 1, i))];
    }
    static string P3(List<float> l, string f = "0.000") => l.Count == 0 ? "-" : $"{F(Pct(l, 0.5f), f)}/{F(Pct(l, 0.9f), f)}/{F(Pct(l, 1f), f)}";

    // 2a-1: one line per kind whose attacks moved since its last line (p50/p90/max; n = samples)
    public List<string> KindLines()
    {
        var l = new List<string>();
        foreach (var kv in Kinds)
        {
            var k = kv.Value;
            if (k.Attacks == k.Said) continue;
            k.Said = k.Attacks;
            l.Add($"kind-tally id={kv.Key} attacks={k.Attacks} hitAttacks={k.HitAttacks} lunge_tiles={P3(k.Lunges, "0.00")} n={k.Lunges.Count} hitAfterTellEnd_ticks={P3(k.HitTicks, "0.0")} n={k.HitTicks.Count} hitRecAfterTellEnd_ticks={P3(k.RecTicks, "0.0")} n={k.RecTicks.Count} hitDistAtTellEnd_tiles={P3(k.HitDistAtTellEnd, "0.00")} (since the game started: the kind's lunge for its zone, the hit's delay after the wind-up's end)");
        }
        return l;
    }

    // p50/p90/max of each; "-" with no sample. The samples are those since the last ResetSamples (one combat mode).
    public string Summary()
        => $"summary tells={Tells} attacks={Attacks} (hit0={AttacksHit0} hit1={AttacksHit1} hit2+={AttacksHit2}) predErr_s={P3(PredErr)} n={PredErr.Count} state0Tells={State0Tells} hitAfterTellEnd_s={P3(HitAfter)} hitAfterTellEnd_ticks={P3(HitTicks, "0.0")} n={HitAfter.Count} hitRecAfterTellEnd_ticks={P3(RecTicks, "0.0")} n={RecTicks.Count} unplacedHits={HitsUnplaced} hitsCounted={HitsCounted} smallDropsLeftOut={SmallDrops} lunge_tiles={P3(Lunges, "0.00")} moveDelay_s={P3(MoveDelays)} exit_s={P3(Exits)} n={Exits.Count} movedButNotOut={ExitsMissed}";
}

// The walk while swinging (design 2.3's k): segments walked with and without the primary held, compared by speed.
// Not counted: a segment in which I was hit (a push), one whose walk was blocked or turned aside, a swing segment with no
// swing, one under 0.5 s. Holding the primary is not swinging all the time: the seconds a swing was running inside the
// measured window are kept too (duty), and kDuty = (1 - ratio) / duty is the loss while a swing runs — design 2.3's k
// ("the share of a swing's remaining time lost for walking"). k = 1 - ratio is the loss averaged over the held primary.
public sealed class CombatWalkRatio
{
    public float WalkDist, WalkTime, SwingDist, SwingTime, SwingActive; public int WalkSegs, SwingSegs, Dropped;
    public float WalkSpeed => WalkTime > 0f ? WalkDist / WalkTime : float.NaN;
    public float SwingSpeed => SwingTime > 0f ? SwingDist / SwingTime : float.NaN;
    public float Ratio => WalkTime > 0f && SwingTime > 0f && WalkSpeed > 0f ? SwingSpeed / WalkSpeed : float.NaN;
    public float K => float.IsNaN(Ratio) ? float.NaN : 1f - Ratio;
    public float Duty => SwingTime > 0f ? Math.Min(1f, SwingActive / SwingTime) : float.NaN;
    public float KDuty => float.IsNaN(K) || float.IsNaN(Duty) || Duty <= 0.05f ? float.NaN : K / Duty;

    // One finished segment (dist, seconds, swings and swingSeconds are all of the same measured window); returns its line.
    public string Segment(bool swinging, float dist, float seconds, bool hurt, bool blocked, int swings, float swingSeconds, float swingLen)
    {
        string f(float x) => float.IsNaN(x) ? "-" : x.ToString("0.00", CultureInfo.InvariantCulture);
        string v = seconds > 0f ? f(dist / seconds) : "-";
        bool counted = !hurt && !blocked && seconds >= 0.5f && (!swinging || swings > 0 || swingSeconds > 0f);
        if (!counted) Dropped++;
        else if (swinging) { SwingDist += dist; SwingTime += seconds; SwingActive += Math.Min(seconds, Math.Max(0f, swingSeconds)); SwingSegs++; }
        else { WalkDist += dist; WalkTime += seconds; WalkSegs++; }
        return $"walk seg={(swinging ? "swing" : "walk")} v={v} tiles/s over {f(seconds)}s swings={swings} swingSeconds={f(swingSeconds)} swingLen={swingLen.ToString("0.000", CultureInfo.InvariantCulture)} hurt={(hurt ? 1 : 0)} blocked={(blocked ? 1 : 0)} counted={(counted ? 1 : 0)} | walkOnly={f(WalkSpeed)} (n {WalkSegs}) swinging={f(SwingSpeed)} (n {SwingSegs}) ratio={f(Ratio)} k={f(K)} duty={f(Duty)} kDuty={f(KDuty)} dropped={Dropped}";
    }
}

// Milliseconds per call of one piece of the script (the sense's read, the skill's Tick, the hook's observation): mean,
// p50, p99, max — of the calls since the last Reset (a combat mode's start).
public sealed class CombatCost
{
    readonly float[] _ring; int _n, _at;
    public long Calls; public double Sum; public float Max;
    public CombatCost(int keep = 4096) { _ring = new float[keep]; }
    public void Reset() { _n = 0; _at = 0; Calls = 0; Sum = 0; Max = 0f; }
    public void Add(double ms)
    {
        float m = (float)ms;
        _ring[_at] = m; _at = (_at + 1) % _ring.Length; if (_n < _ring.Length) _n++;
        Calls++; Sum += ms; if (m > Max) Max = m;
    }
    public float Mean => Calls > 0 ? (float)(Sum / Calls) : 0f;
    public float Pct(float q)
    {
        if (_n == 0) return 0f;
        var c = new float[_n]; Array.Copy(_ring, c, _n); Array.Sort(c);
        int i = (int)Math.Ceiling(q * _n) - 1;
        return c[Math.Max(0, Math.Min(_n - 1, i))];
    }
    public string Text(string name)
        => $"{name}: n={Calls} mean={Mean.ToString("0.000", CultureInfo.InvariantCulture)}ms p50={Pct(0.5f).ToString("0.000", CultureInfo.InvariantCulture)}ms p99={Pct(0.99f).ToString("0.000", CultureInfo.InvariantCulture)}ms max={Max.ToString("0.000", CultureInfo.InvariantCulture)}ms (percentiles over the last {_n})";
}

// The clock of the measure and of every timer read (구현 검수 A1). The game's attack timers run on the server world's time
// INSIDE the simulation group, which netcode replaces with NetworkTime.ElapsedNetworkTime (one fixed step per server tick;
// decompiled NetcodeServerRateManager: ElapsedNetworkTime += step; World.PushTime(ElapsedNetworkTime)). The mod's tick runs
// outside that group, where World.Time is the frame clock: it runs ahead by every part of a frame the server dropped (the
// game simulates at most one tick a frame). Reading a timer's rest against the frame clock makes it too short by that
// offset, and a hit's delay too long.
//   net    ElapsedNetworkTime as read this frame (NaN: could not be read)
//   world  the frame clock (World.Time.ElapsedTime outside the group)
//   tick   the server tick, step = seconds per tick: tick × step differs from net by a constant when nothing else moves it
public sealed class CombatClock
{
    public bool Game;                 // T is the game's timer clock; false: the frame clock (biased — said on the cost line)
    public double T;
    public double Offset = double.NaN, OffsetMin = double.NaN, OffsetMax = double.NaN;     // world - net
    public double TickBase = double.NaN, TickDriftMax;                                      // net - tick × step at the first read; the largest later change of it
    public long Reads, Fallbacks;

    public double Pick(double net, double world, long tick, double step)
    {
        Reads++;
        if (double.IsNaN(net) || double.IsInfinity(net)) { Game = false; Fallbacks++; T = world; return T; }
        Game = true; T = net;
        Offset = world - net;
        if (double.IsNaN(OffsetMin) || Offset < OffsetMin) OffsetMin = Offset;
        if (double.IsNaN(OffsetMax) || Offset > OffsetMax) OffsetMax = Offset;
        if (tick > 0 && step > 0)
        {
            double b = net - tick * step;
            if (double.IsNaN(TickBase)) TickBase = b;
            else if (Math.Abs(b - TickBase) > TickDriftMax) TickDriftMax = Math.Abs(b - TickBase);
        }
        return T;
    }
    static string F(double v) => double.IsNaN(v) ? "-" : v.ToString("0.000", CultureInfo.InvariantCulture);
    public string Text()
        => Game ? $"clock=game(ElapsedNetworkTime) clockOffset={F(Offset)}s (frame clock - game clock; min {F(OffsetMin)} max {F(OffsetMax)}) tickClockDrift={F(TickDriftMax)}s (how far ElapsedNetworkTime moved against tick/rate) fallbacks={Fallbacks}/{Reads}"
                : $"clock=FRAME (ElapsedNetworkTime could not be read: timer rests and hit delays are biased by the unknown offset) fallbacks={Fallbacks}/{Reads}";
}

// The shooter of a damage record on me. The game's record (PlayerRecentAttackersBuffer) names the projectile that hit, and the
// projectile is gone a frame later; its owner is read on the first frame a slot (tick, attacker) is seen and kept while the buffer
// holds that slot. Keys are entities as numbers (index and version); 0 = none.
public sealed class CombatShotOwners
{
    Dictionary<(long tick, long attacker), long> _now = new Dictionary<(long, long), long>(), _next = new Dictionary<(long, long), long>();
    // one frame: every valid slot of the buffer with its owner read now (0: not a projectile, or its owner not readable)
    public void Frame(IReadOnlyList<(long tick, long attacker, long ownerNow)> slots)
    {
        _next.Clear();
        if (slots != null)
            foreach (var s in slots)
            {
                var key = (s.tick, s.attacker);
                if (_next.ContainsKey(key)) continue;
                if (_now.TryGetValue(key, out long kept)) _next[key] = kept;
                else if (s.ownerNow != 0 && s.ownerNow != s.attacker) _next[key] = s.ownerNow;
            }
        var t = _now; _now = _next; _next = t;
    }
    // the owner of the slot's projectile (0 none)
    public long Owner(long tick, long attacker) => _now.TryGetValue((tick, attacker), out long o) ? o : 0;
    // the slot is this enemy's record: it names the enemy, or a shot of it
    public bool Names(long tick, long attacker, long foe) => foe != 0 && (attacker == foe || Owner(tick, attacker) == foe);
    public int Count => _now.Count;
}
