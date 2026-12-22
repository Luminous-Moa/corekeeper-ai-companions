// AITrip (Core) — 모드성능 S5 (설계 2026-11-23 5-2, 사용자 결정 Q2): a walk to a target outside the decision window goes leg by leg
// (AIWindowLeg: each plan's first leg to a gate on the window's edge). This is the walk's trip state and its rules, Unity-free:
//   - a leg is counted by the way the body made (검수 3 M1): a plan adopted once the body walked LegTiles (a window radius less the
//     prefetch: about a leg walked to its gate) since the leg before began is a new leg; any other plan on the way — a replan after
//     each wall dug, a cut walk, a gate that moved as the window recentred — keeps the same leg (its gate replaced). The next leg is
//     measured PrefetchTiles before the leg's end (TunnelSkill), from its end
//   - the direction is kept (AILegHint.LastDir: the gate side of the leg's start) unless another gate is more than 20% better
//     (AIWindowLeg.Pick); a gate left for one off that direction (more than 8 tiles away) goes on the taboo list, and every gate
//     reached too (h + 64 within 8 tiles: AILegHint.Taboo) — so it does not go back to where it backed out of
//   - the stop rule (사용자 결정, the values as decided): the member drifts more than DriftTiles past the closest it has been to the
//     target (검수 3 M1: the straight-line distance, as the move rules' drift cap AIMoveRun DriftTiles — a side step on an exact leg
//     round water is no drift), or NoGainLegs legs in a row bring it no more than NoGainTiles closer — the walk stops and says the
//     facts (pol.facts-over-rules): how many legs, the closest, the last gate / where it stood
// One trip per walk; the walk feeds it the body's tile and each leg it adopts.
using System;
using System.Collections.Generic;

public sealed class AITrip
{
    public const int PrefetchTiles = 6, DriftTiles = 16, NoGainLegs = 4, NoGainTiles = 16;
    public const int LegTiles = AIWindowLeg.Radius - PrefetchTiles;   // 검수 3 M1: the way walked (tiles) that makes the next plan a new leg
    public const double ConfirmedDetourMargin = 4.0;
    public readonly AILegHint Hint = new AILegHint();
    public (int x, int y) Target;
    public int Legs, Turns, LegsNoGain;
    // straight-line distances to the target (검수 3 M1): at the start, the closest so far (and where), the closest when the no-gain
    // count last began, the largest drift; the way walked (the sum of the body's tile steps)
    public double Straight = -1, Best = double.MaxValue, Mark = double.MaxValue, MaxDrift, Walked;
    public double ApprovedDrift = DriftTiles;   // drift bound active during an approved confirmed detour (max of DriftTiles and planDrift + margin)
    public (int x, int y) BestAt, At;
    public bool HasGate; public (int x, int y) Gate;
    public string Stop;   // the stop's facts; null while it goes on
    public string StopShape;   // normalized shape of Stop without re-parsing
    public string NextWordsShape;   // optional normalized shape for the next NoCloser call
    public enum StopKind { None, Drift, NoGain, NoCloser }
    public StopKind StopWhy;   // which stop rule made Stop
    private bool _hasLast; private (int x, int y) _last;
    private double _legWalked;   // Walked when this leg began

    public AITrip((int x, int y) target) { Target = target; }
    public bool Active => Legs > 0;
    public static double Dist((int x, int y) a, (int x, int y) b) { double dx = (double)a.x - b.x, dy = (double)a.y - b.y; return Math.Sqrt(dx * dx + dy * dy); }
    static long Up(double v) => (long)Math.Ceiling(v - 1e-9);

    // Keeps drift monitoring active while a trip is running, including in-window full routes and approved confirmed detours.
    public static bool ShouldWatchDrift(bool hasPlan, bool partial, bool tripActive, bool confirmedDetour)
        => hasPlan && (partial || tripActive);

    public void ApproveDetour(double planDrift)
        => ApprovedDrift = Math.Max(DriftTiles, planDrift + ConfirmedDetourMargin);

    public void ClearApprovedDetour()
        => ApprovedDrift = DriftTiles;

    public static bool IsTripStopReason(string reason)
        => !string.IsNullOrEmpty(reason) && reason.StartsWith("먼 목표 (", StringComparison.Ordinal) && reason.Contains("멈춤");

    // Tracks body tile steps, closest distance, drift bound (DriftTiles or ApprovedDrift on a confirmed detour),
    // and leg-based no-gain stops during full-route/confirmed-detour travel where Leg() is not invoked.
    public string Moved((int x, int y) at, bool onLeg, bool onConfirmedDetour = false, bool trackNoGain = false)
    {
        double d = Dist(at, Target);
        if (Straight < 0) Straight = d;
        if (_hasLast) Walked += Dist(at, _last);
        _last = at; _hasLast = true; At = at;
        if (d < Best) { Best = d; BestAt = at; }
        Hint.Best = Best;   // farleg: the front gate's bound (AIWindowLeg.FrontJob; the old Pick does not read it)
        double drift = d - Best;
        if (drift > MaxDrift) MaxDrift = drift;
        if (Stop == null && onLeg && Active)
        {
            double cap = onConfirmedDetour ? Math.Max(DriftTiles, ApprovedDrift) : DriftTiles;
            if (drift > cap)
            {
                StopWhy = StopKind.Drift;
                Stop = $"먼 목표 ({Target.x},{Target.y})까지 구간 {Legs}개를 갔으나 가장 가까웠던 직선 거리 {Best:F0}칸보다 {Up(drift)}칸 멀어져 멈춤(헤맴 상한 +{Up(cap)}칸){GateWords()}";
                StopShape = $"먼 목표 (#,#)까지 구간 #개를 갔으나 가장 가까웠던 직선 거리 #칸보다 #칸 멀어져 멈춤(헤맴 상한 +#칸){GateShape()}";
                return Stop;
            }
            if (onConfirmedDetour || trackNoGain)
            {
                while (Stop == null && Walked - _legWalked >= LegTiles)
                {
                    Legs++;
                    _legWalked += LegTiles;
                    if (Best < Mark - NoGainTiles) { Mark = Best; LegsNoGain = 0; }
                    else LegsNoGain++;
                    if (LegsNoGain >= NoGainLegs)
                    {
                        StopWhy = StopKind.NoGain;
                        Stop = $"먼 목표 ({Target.x},{Target.y})까지 구간 {Legs - 1}개를 갔으나 {NoGainLegs}구간 동안 {NoGainTiles}칸 넘게 가까워지지 않아 멈춤(가장 가까웠던 직선 거리 {Best:F0}칸){GateWords()}";
                        StopShape = $"먼 목표 (#,#)까지 구간 #개를 갔으나 #구간 동안 #칸 넘게 가까워지지 않아 멈춤(가장 가까웠던 직선 거리 #칸){GateShape()}";
                    }
                }
            }
        }
        return Stop;
    }

    // a first leg adopted at tile at, its gate and whether it turned off the last direction; true when it is a new leg (the first, or
    // the body walked LegTiles since the leg before began) — else the same leg, its gate replaced
    public bool Leg((int x, int y) at, (int x, int y) gate, bool turned)
    {
        Moved(at, false);
        if (HasGate && turned && AIWindowLeg.Chebyshev(gate, Gate) > AIWindowLeg.TabooTiles) { Hint.Taboo.Add(Gate); Turns++; }
        if (HasGate && Walked - _legWalked < LegTiles) { Gate = gate; return false; }
        Legs++; _legWalked = Walked;
        if (Legs == 1) Mark = Best;
        else if (Best < Mark - NoGainTiles) { Mark = Best; LegsNoGain = 0; }
        else LegsNoGain++;
        Gate = gate; HasGate = true;
        Hint.LastDir = ((int)Math.Max(-4096, Math.Min(4096, (long)gate.x - at.x)), (int)Math.Max(-4096, Math.Min(4096, (long)gate.y - at.y)));
        if (Stop == null && LegsNoGain >= NoGainLegs)
        {
            StopWhy = StopKind.NoGain;
            Stop = $"먼 목표 ({Target.x},{Target.y})까지 구간 {Legs - 1}개를 갔으나 {NoGainLegs}구간 동안 {NoGainTiles}칸 넘게 가까워지지 않아 멈춤(가장 가까웠던 직선 거리 {Best:F0}칸){GateWords()}";
            StopShape = $"먼 목표 (#,#)까지 구간 #개를 갔으나 #구간 동안 #칸 넘게 가까워지지 않아 멈춤(가장 가까웠던 직선 거리 #칸){GateShape()}";
        }
        return true;
    }
    // 검수 H1: "no closer tile" from a plan measured ahead (MaybeAhead: at the gate, before the body saw past it) is planned again where
    // the body stands; only a plan made there stops the walk
    public static bool NoCloserReplan(bool noCloser, bool measuredAhead) => noCloser && measuredAhead;
    // farleg (design-3-farleg 5-3, 사용자 결정 D2): no known tile brings the walk closer (AIWindowLeg front gate none) — it stops where
    // it stands, before walking, and says what is on the target's side (words: AIWindowLeg.BlockWords). A trip not begun yet too
    // (Legs 0: the first plan of the walk)
    public string NoCloser((int x, int y) at, string words, string wordsShape = null)
    {
        string shape = wordsShape ?? NextWordsShape ?? words;
        NextWordsShape = null;
        Moved(at, false);
        if (Stop == null)
        {
            StopWhy = StopKind.NoCloser;
            Stop = $"먼 목표 ({Target.x},{Target.y}) 쪽으로 아는 땅에서 더 가까워질 길이 없어 멈춤(지금 직선 {Dist(at, Target):F0}칸·가장 가까웠던 {Best:F0}칸{(Legs > 0 ? $"·구간 {Legs}개 감" : "")}; {words}){GateWords()}";
            StopShape = $"먼 목표 (#,#) 쪽으로 아는 땅에서 더 가까워질 길이 없어 멈춤(지금 직선 #칸·가장 가까웠던 #칸{(Legs > 0 ? "·구간 #개 감" : "")}; {shape}){GateShape()}";
        }
        return Stop;
    }
    // the leg's end reached (the next leg starts there): its gate on the taboo list (설계 5-2 4 "다녀온 관문 칸 둘레"; once — L6)
    public void Reached() { if (HasGate && !Hint.Taboo.Contains(Gate)) Hint.Taboo.Add(Gate); }
    private string GateWords() => HasGate ? $"; 마지막 관문 ({Gate.x},{Gate.y})" : "";
    private string GateShape() => HasGate ? "; 마지막 관문 (#,#)" : "";

    // Checks whether any remaining tile on a walked leg no longer matches its planned state (open, wall, or break obstacle).
    public enum RestTile { Open, Wall, Break }
    public static int RestChanged(int n, Func<int, RestTile> planned, Func<int, bool> walkable, Func<int, bool> wallThere)
        => RestChanged(n, planned, walkable, wallThere, null);

    public static int RestChanged(int n, Func<int, RestTile> planned, Func<int, bool> walkable, Func<int, bool> wallThere, Func<int, bool> breakThere)
    {
        for (int i = 0; i < n; i++)
        {
            var k = planned(i);
            if (k == RestTile.Open) { if (!walkable(i)) return i; }
            else if (k == RestTile.Wall) { if (!wallThere(i)) return i; }
            else if (k == RestTile.Break) { if (breakThere != null && !breakThere(i)) return i; }
        }
        return -1;
    }

    // walkfix A1 (조사 investigate-mismatch.md A1, 2026-11-25): where the rest of a leg walked on begins — the index of the route tile the walk
    // child was sent to (walkEnd: a segment's end, the tile before the first wall or fill tile, a cut walk's last observed tile) when the body
    // stands within a tile of it; -1 otherwise (the walk plans again). The rest is the tiles after it, so the wall / fill tile / unseen tile that
    // stopped the walk stays the rest's first tile (a wall: mined next; a fill tile: planned again; an unseen tile: RestChanged plans again).
    // Before: the last route tile within a tile of the body — past a walk to the tile before a wall that is the wall itself or the tile round
    // its corner, so the rest left the wall out and said open where the walk cannot go (live-3 t 1680 path 18 → rest 13; B′ t 454.8 26 → 22)
    public static int RestStart(int n, Func<int, (int x, int y)> tile, (int x, int y) walkEnd, (int x, int y) me)
    {
        for (int i = 0; i < n; i++)
        {
            var t = tile(i);
            if (t.x != walkEnd.x || t.y != walkEnd.y) continue;
            return Math.Max(Math.Abs((long)t.x - me.x), Math.Abs((long)t.y - me.y)) <= 1 ? i : -1;
        }
        return -1;
    }

    // TUNNEL-TRIP: segs= walked= walked/straight= best= backtracked= drift= result= (distances in whole tiles)
    public string Line(string key, string result) =>
        $"TUNNEL-TRIP trip={key} target=({Target.x},{Target.y}) segs={Legs} walked={Walked:F0} straight={(Straight < 0 ? -1 : (long)Math.Round(Straight))} walked/straight={(Straight > 0 ? (Walked / Straight).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "-")} best={(Best == double.MaxValue ? -1 : (long)Math.Round(Best))} backtracked={Turns} drift={Up(MaxDrift)} taboo={Hint.Taboo.Count} result={result}";
}
