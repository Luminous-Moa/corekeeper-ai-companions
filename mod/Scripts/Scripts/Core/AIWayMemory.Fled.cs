// AIWayMemory.Fled — the places a member ran away from in a fight, as Fled records of its failure memory (ground, Tiles), fed by
// the combat script's Released (AIWayLayer.Memory.NoteFled). Unity-free (core-tests WM-F). Not saved: lost with the game.
//
//   spot     where a flight started (CombatReleased.FlightX / FlightY). A later flight within Tiles of it is the same spot again.
//            first flight (health or other): a way the code chose that crosses it is left out until the gate opens.
//            first flight from a boss or unwinnable foe, or the second at the spot (any reason): left out DeferSeconds, then the gate.
//            third and later: left out until the spot is forgotten (LifeSeconds after its last flight). Second and later are said upward.
//            forgotten: LifeSeconds after its last flight, a fight there ended 'all killed', the main base grew over it, the world changed.
//   base     (Core/AIWayMemory.Danger.cs) a flight or a down inside the main base makes no spot, and a spot outside holds no way to a place inside it;
//            an exit (a walk that goes on from the place) is held as outside.
//   gate     open at GateHp of actual HP when no HoT is active and recovery wait is clear (or no healing food exists), or GateHpLow when no food fits R3.
// AskFled is the one judgement of a way: a named walk (who Named) is never held; a destination step's way only while a deferral runs.
using System;
using System.Collections.Generic;
using Unity.Mathematics;

public sealed class FightSpotParams
{
    public float Tiles = 8f;            // the same spot, and how near a row's way may pass (MoveRunParams.DangerTiles)
    public float LifeSeconds = 600f;    // a spot and a remembered foe live this long after their last event
    public float DeferSeconds = 120f;   // the second flight (and a boss's or unwinnable foe's first) leaves the spot out this long before the gate
    public float EarlyDeferSeconds = 60f;   // first flight after early (<10s) one-hit flee or full-HP <=2-hit foe
    public float GateHp = 0.8f;         // the gate's top
    public float GateFullHp = 0.95f;    // full-recovery bypass: opens the gate even while HoT or recovery wait remains
    public float GateHpLow = 0.5f;      // the gate with no food the no-waste rule eats — the Careful end (StepScriptParams.FleeHpEnd)
    public int MaxSpots = 8;
    public static readonly FightSpotParams Default = new FightSpotParams();
}

public sealed partial class AIWayMemory
{
    string _say = ""; WayFail _saySpot;
    public bool LastGate;               // the gate's last judged value (a partial build keeps it)
    public IReadOnlyList<WayFail> FledSpots => _fled;

    public void ExpireFled(float now, FightSpotParams F, long unix = 0)
    {
        if (_fled.Count == 0) return;
        foreach (var s in _fled.ToArray())
            if (now - s.Ev.Fled.LastAt > F.LifeSeconds) Let(s, "time", now, unix);
            else if (InBase(s.Ev.Fled.X, s.Ev.Fled.Y)) Let(s, "base", now, unix);   // the base grew over it
    }

    // one Released of the combat script (any goal: a flight while gathering counts when the walk comes back to exploring)
    public void NoteFled(in CombatReleased r, FightSpotParams F, long unix = 0)
    {
        ExpireFled(r.At, F, unix);
        if (r.FlightKind == CombatFleeCause.RespawnEvacuate) return;
        if (r.Why == CombatReleaseWhy.Down) NoteDown(r.X, r.Y, r.At, F, unix);
        else if (r.Why == CombatReleaseWhy.AllKilled)
        {
            foreach (var s in _fled.ToArray())
                if (Dist(s.Ev.Fled.X, s.Ev.Fled.Y, r.X, r.Y) <= F.Tiles) Let(s, "clear", r.At, unix);
        }
        else if (r.Fled) NoteFlight(r.FlightX, r.FlightY, r.FlightKind, r.At, F, unix);
    }

    // Records a combat down spot with a 120s deferral without incrementing Flights or raising repeat-flight speech. null: in the main base.
    public WayFail NoteDown(float x, float y, float now, FightSpotParams F, long unix = 0)
    {
        ExpireFled(now, F, unix);
        if (InBase(x, y)) return null;
        WayFail s = null;
        foreach (var o in _fled) if (Dist(o.Ev.Fled.X, o.Ev.Fled.Y, x, y) <= F.Tiles && (s == null || Dist(o.Ev.Fled.X, o.Ev.Fled.Y, x, y) < Dist(s.Ev.Fled.X, s.Ev.Fled.Y, x, y))) s = o;
        bool fresh = s == null;
        if (fresh)
        {
            if (_fled.Count >= F.MaxSpots) { WayFail old = null; foreach (var o in _fled) if (old == null || o.Ev.Fled.LastAt < old.Ev.Fled.LastAt) old = o; Let(old, "over", now, unix); }
            s = Insert(WayPlace.Ground((int)Math.Round(x), (int)Math.Round(y), F.Tiles), WayReason.Fled, new WayEvidence { Fled = new FledFacts { X = x, Y = y, FirstAt = now } }, now, unix);
        }
        var fl = s.Ev.Fled;
        fl.LastAt = now;
        if (fl.Kind != CombatFleeCause.Boss) fl.Kind = CombatFleeCause.Down;
        fl.DeferUntil = Math.Max(fl.DeferUntil, now + F.DeferSeconds);
        fl.AteOnReturn = false; fl.GateWasOpen = false; fl.CommitCut = false;
        s.At = now; s.LastUnix = unix;
        if (fresh) s.Words = "싸움 중 쓰러진 자리";
        Ver++;
        Noted?.Invoke(s, fresh);
        return s;
    }

    // Releases boss-caused fled spots within radius while keeping normal-mob and distant boss spots intact.
    public int ClearBossFledNear(float x, float y, float radius, float now, long unix = 0)
    {
        if (_fled.Count == 0 || radius <= 0f) return 0;
        int cleared = 0;
        foreach (var s in _fled.ToArray())
        {
            var fl = s.Ev.Fled;
            if (fl.Kind != CombatFleeCause.Boss) continue;
            if (Dist(fl.X, fl.Y, x, y) <= radius)
            {
                Let(s, "boss-killed", now, unix);
                cleared++;
            }
        }
        return cleared;
    }

    public WayFail NoteFlight(float x, float y, CombatFleeCause kind, float now, FightSpotParams F, long unix = 0)
    {
        ExpireFled(now, F, unix);
        if (InBase(x, y)) return null;
        WayFail s = null;
        foreach (var o in _fled) if (Dist(o.Ev.Fled.X, o.Ev.Fled.Y, x, y) <= F.Tiles && (s == null || Dist(o.Ev.Fled.X, o.Ev.Fled.Y, x, y) < Dist(s.Ev.Fled.X, s.Ev.Fled.Y, x, y))) s = o;
        bool fresh = s == null;
        if (fresh)
        {
            if (_fled.Count >= F.MaxSpots) { WayFail old = null; foreach (var o in _fled) if (old == null || o.Ev.Fled.LastAt < old.Ev.Fled.LastAt) old = o; Let(old, "over", now, unix); }
            s = Insert(WayPlace.Ground((int)Math.Round(x), (int)Math.Round(y), F.Tiles), WayReason.Fled, new WayEvidence { Fled = new FledFacts { X = x, Y = y, FirstAt = now } }, now, unix);
        }
        var fl = s.Ev.Fled;
        fl.Flights++; fl.LastAt = now;
        if (fl.Kind != CombatFleeCause.Boss || kind == CombatFleeCause.Boss) fl.Kind = kind;
        fl.AteOnReturn = false; fl.GateWasOpen = false; fl.CommitCut = false;
        s.At = now; s.Count = fl.Flights; s.LastUnix = unix;
        if (fl.Flights >= 3) fl.DeferUntil = Math.Max(fl.DeferUntil, now + F.LifeSeconds);
        else if (fl.Flights == 2 || kind == CombatFleeCause.Boss || kind == CombatFleeCause.Unwinnable) fl.DeferUntil = Math.Max(fl.DeferUntil, now + F.DeferSeconds);
        else if (kind == CombatFleeCause.EarlyHealth) fl.DeferUntil = Math.Max(fl.DeferUntil, now + F.EarlyDeferSeconds);
        else if (fl.DeferUntil < now) fl.DeferUntil = -1f;
        s.Words = fl.Flights >= 2 ? $"싸움에서 {fl.Flights}번째 물러남" : "싸움에서 물러남";
        if (fl.Flights >= 2)
        {
            _say = fl.Flights >= 3
                ? $"({fl.X:F0},{fl.Y:F0}) 근처에서 적에게 밀려 {fl.Flights}번째 물러남 — {F.LifeSeconds / 60f:F0}분 동안 그쪽으로 안 감"
                : $"({fl.X:F0},{fl.Y:F0}) 근처에서 적에게 밀려 두 번째 물러남 — 그쪽 길 {F.DeferSeconds:F0}초 뺌";
            _saySpot = s;
        }
        Ver++;
        Noted?.Invoke(s, fresh);
        return s;
    }
    // the words to say upward for the last second-or-later flight, once ("" none); dropped when that spot is gone
    // (expired, cleared by a kill, pushed out) so they are never said for a spot that no longer holds
    bool SayHolds => _say != "" && _saySpot != null && _saySpot.Live;
    public string TakeSay(out int spotId) { spotId = SayHolds ? _saySpot.Id : -1; string s = SayHolds ? _say : ""; _say = ""; _saySpot = null; return s; }
    public string TakeSay() => TakeSay(out _);
    public bool HasSay => SayHolds;

    // Evaluates the recovery gate for the current build using actual HP, active HoT, recovery-wait state, and R3 healing food fit.
    public bool Gate<TRow>(IList<TRow> rows, Func<TRow, bool> usable, int hp, int maxHp, int hotPending, float hotLeft, StepScriptParams P, bool partial, FightSpotParams F, bool recoveryWait = false, bool? hasHealFood = null) where TRow : StepRow
    {
        bool hotRunning = hotLeft > P.HotWaitSeconds;
        if (partial)
        {
            bool foodAvail = hasHealFood ?? true;
            LastGate = !(hotRunning || (recoveryWait && foodAvail)) && LastGate;
            return LastGate;
        }
        float hpFrac = maxHp > 0 ? hp / (float)maxHp : 1f;
        var foods = StepScriptState.HealFoods(rows, usable);
        int fit = StepHealRule.Pick(foods, hp, maxHp, hpFrac, hotPending, hotLeft, P.EatHpStart, P.EatFitShare, P.HotWaitSeconds, out _, out _);
        bool noFitFood = fit < 0 && !hotRunning;
        bool anyHealFood = foods.Count > 0 || (hasHealFood ?? false);
        LastGate = GateOpen(hpFrac, noFitFood, hotRunning, recoveryWait, anyHealFood, F);
        return LastGate;
    }

    // Evaluates the recovery gate without a row list (for areas without eat rows or automatic base work).
    public static bool EvalGate(int hp, int maxHp, float hotLeft, bool recoveryWait, bool hasHealFood, StepScriptParams P, FightSpotParams F)
    {
        float hpFrac = maxHp > 0 ? hp / (float)maxHp : 1f;
        bool hotRunning = hotLeft > P.HotWaitSeconds;
        bool noFitFood = !hasHealFood && !hotRunning;
        return GateOpen(hpFrac, noFitFood, hotRunning, recoveryWait, hasHealFood, F);
    }

    // Evaluates the recovery gate using the build's eat rows when present so danger-row marking matches Way.Gate R3 food fit.
    public static bool EvalGate(IEnumerable<StepRow> rows, int hp, int maxHp, int hotPending, float hotLeft, bool recoveryWait, bool hasHealFood, StepScriptParams P, FightSpotParams F)
    {
        if (rows == null) return EvalGate(hp, maxHp, hotLeft, recoveryWait, hasHealFood, P, F);
        List<StepRow> rowList = null;
        bool hasEatRow = false;
        foreach (var r in rows)
        {
            if (r == null) continue;
            if (r.Kind == "eat") hasEatRow = true;
            if (rowList == null) rowList = new List<StepRow>();
            rowList.Add(r);
        }
        if (!hasEatRow || rowList == null) return EvalGate(hp, maxHp, hotLeft, recoveryWait, hasHealFood, P, F);
        float hpFrac = maxHp > 0 ? hp / (float)maxHp : 1f;
        bool hotRunning = hotLeft > P.HotWaitSeconds;
        var foods = StepScriptState.HealFoods(rowList, _ => true);
        int fit = StepHealRule.Pick(foods, hp, maxHp, hpFrac, hotPending, hotLeft, P.EatHpStart, P.EatFitShare, P.HotWaitSeconds, out _, out _);
        bool noFitFood = fit < 0 && !hotRunning;
        bool anyHealFood = foods.Count > 0 || hasHealFood;
        return GateOpen(hpFrac, noFitFood, hotRunning, recoveryWait, anyHealFood, F);
    }

    public static bool GateOpen(float hpFrac, bool noFitFood, bool hotRunning, bool recoveryWait, bool hasHealFood, FightSpotParams P)
    {
        float fullHp = Math.Max(P.GateFullHp, Math.Max(P.GateHp, P.GateHpLow));
        if (hpFrac >= fullHp - 1e-4f) return true;
        if (hotRunning) return false;
        if (recoveryWait && hasHealFood) return false;
        return hpFrac >= P.GateHp - 1e-4f || noFitFood && hpFrac >= P.GateHpLow - 1e-4f;
    }
    public static bool GateOpen(float hpFrac, bool noFitFood, FightSpotParams P) => GateOpen(hpFrac, noFitFood, false, false, false, P);

    // the eat before going back through a spot (M-돌아가기전먹기): of the healing foods (StepScriptState.HealFoods) the one that
    // wastes least (heal − room; equal → the larger heal, then an instant one, then the row order), whatever it wastes; while a
    // heal over time runs (more than hotWait left) none. A food of unknown heal only when no heal is known. -1: none
    public static int EatPick(IList<(int row, int heal, bool hot)> foods, int missing, int pending, float hotLeft, float hotWait)
    {
        if (foods == null || foods.Count == 0 || hotLeft > hotWait) return -1;
        int room = Math.Max(0, missing - Math.Max(0, pending)), best = -1;
        for (int k = 0; k < foods.Count; k++)
        {
            var x = foods[k];
            if (x.heal <= 0) continue;
            if (best < 0) { best = k; continue; }
            var b = foods[best];
            int wx = Math.Max(0, x.heal - room), wb = Math.Max(0, b.heal - room);
            if (wx < wb || wx == wb && (x.heal > b.heal || x.heal == b.heal && !x.hot && b.hot)) best = k;
        }
        if (best < 0) for (int k = 0; k < foods.Count; k++) if (foods[k].heal <= 0) { best = k; break; }
        return best;
    }

    // Checks whether a route polyline (or straight me -> row fallback when route has < 2 points) crosses a fled spot.
    // When blockInsideStay is true, standing inside a spot only allows a route whose endpoint leaves the spot (outside F.Tiles).
    public static bool SpotCrossed(WayFail s, float meX, float meY, float rowX, float rowY, FightSpotParams F, IReadOnlyList<int2> route, bool blockInsideStay = false)
    {
        var fl = s.Ev.Fled;
        float dMe = Dist(meX, meY, fl.X, fl.Y);
        if (route == null || route.Count < 2)
        {
            if (dMe <= F.Tiles) return blockInsideStay ? Dist(rowX, rowY, fl.X, fl.Y) <= F.Tiles : Dist(rowX, rowY, fl.X, fl.Y) <= dMe;
            return SegDist(meX, meY, rowX, rowY, fl.X, fl.Y) <= F.Tiles;
        }
        if (dMe <= F.Tiles)
        {
            var end = route[route.Count - 1];
            if (blockInsideStay)
            {
                if (Dist(end.x, end.y, fl.X, fl.Y) <= F.Tiles) return true;
            }
            else if (Dist(end.x, end.y, fl.X, fl.Y) <= dMe) return true;
            float innerLimit = dMe - 1f;
            if (innerLimit > 0f)
            {
                if (SegDist(meX, meY, route[0].x, route[0].y, fl.X, fl.Y) < innerLimit) return true;
                for (int i = 0; i < route.Count - 1; i++)
                {
                    if (SegDist(route[i].x, route[i].y, route[i + 1].x, route[i + 1].y, fl.X, fl.Y) < innerLimit)
                        return true;
                }
            }
            return false;
        }
        if (SegDist(meX, meY, route[0].x, route[0].y, fl.X, fl.Y) <= F.Tiles) return true;
        for (int i = 0; i < route.Count - 1; i++)
        {
            if (SegDist(route[i].x, route[i].y, route[i + 1].x, route[i + 1].y, fl.X, fl.Y) <= F.Tiles)
                return true;
        }
        return false;
    }

    // Read-only danger-zone check blocking both entry into and staying inside any active fled/down spot.
    // goesOn: the row is an exit, so the walk does not end at it (Home does not free it).
    public bool PeekDanger(float meX, float meY, float rowX, float rowY, bool gateNow, float now, FightSpotParams F, out string why, out WayFail spot, IReadOnlyList<int2> route = null, bool goesOn = false)
    {
        why = ""; spot = null;
        if (_fled.Count == 0 || !goesOn && Home(rowX, rowY)) return false;
        bool blockedDefer = false;
        float blockedLeft = 0f;
        foreach (var s in _fled)
        {
            var fl = s.Ev.Fled;
            if (now - fl.LastAt > F.LifeSeconds) continue;
            if (!SpotCrossed(s, meX, meY, rowX, rowY, F, route, blockInsideStay: true)) continue;
            string w = OutWhy(s, now, gateNow);
            if (w == "") continue;
            bool isDefer = now < fl.DeferUntil;
            float left = isDefer ? fl.DeferUntil - now : float.PositiveInfinity;
            if (spot == null || (isDefer && !blockedDefer) || (isDefer == blockedDefer && isDefer && left > blockedLeft))
            {
                spot = s; why = w; blockedDefer = isDefer; blockedLeft = left;
            }
        }
        return spot != null;
    }

    // Read-only point check: returns true when (x, y) itself sits inside any active fled/down spot and not in the main base.
    public bool HasActiveDangerAt(float x, float y, bool gateNow, float now, FightSpotParams F, out string why, out WayFail spot)
    {
        why = ""; spot = null;
        if (_fled.Count == 0 || Home(x, y)) return false;
        bool blockedDefer = false;
        float blockedLeft = 0f;
        foreach (var s in _fled)
        {
            var fl = s.Ev.Fled;
            if (now - fl.LastAt > F.LifeSeconds) continue;
            if (Dist(x, y, fl.X, fl.Y) > F.Tiles) continue;
            string w = OutWhy(s, now, gateNow);
            if (w == "") continue;
            bool isDefer = now < fl.DeferUntil;
            float left = isDefer ? fl.DeferUntil - now : float.PositiveInfinity;
            if (spot == null || (isDefer && !blockedDefer) || (isDefer == blockedDefer && isDefer && left > blockedLeft))
            {
                spot = s; why = w; blockedDefer = isDefer; blockedLeft = left;
            }
        }
        return spot != null;
    }

    // Returns the first active fled spot crossed by me -> row (or route polyline), or null if none.
    public WayFail CrossedFled(float meX, float meY, float rowX, float rowY, float now, FightSpotParams F, IReadOnlyList<int2> route = null)
    {
        foreach (var s in _fled)
        {
            var fl = s.Ev.Fled;
            if (now - fl.LastAt > F.LifeSeconds) continue;
            if (SpotCrossed(s, meX, meY, rowX, rowY, F, route)) return s;
        }
        return null;
    }

    // Returns active fled circles that the character is currently outside of (preserving escape routes when standing inside a zone).
    public List<(float x, float y, float r)> ActiveFledZones(float now, float meX, float meY, bool destStep, FightSpotParams F)
    {
        var zones = new List<(float x, float y, float r)>();
        if (_fled.Count == 0) return zones;
        foreach (var s in _fled)
        {
            var fl = s.Ev.Fled;
            if (now - fl.LastAt > F.LifeSeconds) continue;
            bool active = destStep ? now < fl.DeferUntil : (now < fl.DeferUntil || !LastGate);
            if (!active) continue;
            if (Dist(meX, meY, fl.X, fl.Y) <= F.Tiles) continue;
            zones.Add((fl.X, fl.Y, F.Tiles));
        }
        return zones;
    }

    // Returns integer avoid circles for every currently active fled spot (matching OutWhy != ""), including spots the character stands inside.
    public (int x, int y, int r)[] ActiveFledAvoidZones(float now, float meX, float meY, bool gateNow, FightSpotParams F)
    {
        if (_fled.Count == 0) return Array.Empty<(int x, int y, int r)>();
        var fp = F ?? FightSpotParams.Default;
        int rad = (int)Math.Ceiling(fp.Tiles) + 1;
        List<(int x, int y, int r)> zones = null;
        for (int i = 0; i < _fled.Count; i++)
        {
            var s = _fled[i];
            var fl = s.Ev.Fled;
            if (now - fl.LastAt > fp.LifeSeconds) continue;
            if (OutWhy(s, now, gateNow) == "") continue;
            if (zones == null) zones = new List<(int x, int y, int r)>(_fled.Count);
            zones.Add(((int)Math.Round(fl.X), (int)Math.Round(fl.Y), rad));
        }
        return zones == null ? Array.Empty<(int x, int y, int r)>() : zones.ToArray();
    }

    // Checks whether target lies inside a live deferred lethal fled zone (Unwinnable or Boss) while this character
    // is outside the base radius, using radius + resumePad hysteresis while already waiting. A target in the main base: never.
    public bool HasLethalFledNear(float targetX, float targetY, float meX, float meY, float now, float radius, float resumePad, bool waiting, out int spotId, out string why)
    {
        spotId = 0;
        why = "";
        if (_fled.Count == 0 || radius <= 0f || Home(targetX, targetY)) return false;
        float checkR = waiting ? radius + Math.Max(0f, resumePad) : radius;
        WayFail best = null;
        float bestLeft = -1f;
        foreach (var s in _fled)
        {
            if (s == null || !s.Live) continue;
            var fl = s.Ev.Fled;
            if (fl == null) continue;
            if (fl.Kind != CombatFleeCause.Unwinnable && fl.Kind != CombatFleeCause.Boss) continue;
            if (now >= fl.DeferUntil) continue;
            if (Dist(targetX, targetY, fl.X, fl.Y) > checkR) continue;
            if (Dist(meX, meY, fl.X, fl.Y) <= radius) continue;
            float left = fl.DeferUntil - now;
            if (best == null || left > bestLeft || (left == bestLeft && s.Id < best.Id))
            {
                best = s;
                bestLeft = left;
            }
        }
        if (best == null) return false;
        var bfl = best.Ev.Fled;
        spotId = best.Id;
        string kindWord = bfl.Kind == CombatFleeCause.Boss ? "보스" : "치명 강적";
        why = $"대상 근처 ({bfl.X:F0},{bfl.Y:F0})에 방금 도망친 {kindWord} 구역(남은 {Math.Max(0f, bestLeft):F0}초)";
        return true;
    }

    public bool HasLethalFledNear(float targetX, float targetY, float meX, float meY, float now, FightSpotParams F, float resumePad, bool waiting, out int spotId, out string why)
        => HasLethalFledNear(targetX, targetY, meX, meY, now, (F ?? FightSpotParams.Default).Tiles, resumePad, waiting, out spotId, out why);

    // why a crossed spot leaves the way out now ("" it does not: the gate is open and no deferral runs)
    public static string OutWhy(WayFail s, float now, bool gate)
    {
        if (s == null) return "";
        var fl = s.Ev.Fled;
        if (now < fl.DeferUntil) return fl.Flights >= 3 ? $"거듭 {fl.Flights}번째, 기억 끝까지" : $"미룸 {fl.DeferUntil - now:F0}초";
        return gate ? "" : "문 닫힘";
    }
    // The one judgement of a way me → row against all places fled: checks every crossed spot so an open-gate spot cannot hide a deferred one.
    public WayVerdict AskFled(WayChooser who, bool destStep, float meX, float meY, float rowX, float rowY, bool gate, float now, FightSpotParams F, out string why, IReadOnlyList<int2> route = null)
        => AskFledCore(who, destStep, meX, meY, rowX, rowY, gate, now, F, false, out why, route);

    // Read-only fled-spot check matching AskFled without mutating Asks, QuickUse, timing, or GateWasOpen.
    public WayVerdict PeekFled(WayChooser who, bool destStep, float meX, float meY, float rowX, float rowY, bool gate, float now, FightSpotParams F, out string why, IReadOnlyList<int2> route = null)
        => AskFledCore(who, destStep, meX, meY, rowX, rowY, gate, now, F, true, out why, route);

    WayVerdict AskFledCore(WayChooser who, bool destStep, float meX, float meY, float rowX, float rowY, bool gate, float now, FightSpotParams F, bool readOnly, out string why, IReadOnlyList<int2> route)
    {
        long t0 = readOnly ? 0 : Tick0();
        why = "";
        if (who == WayChooser.Named || _fled.Count == 0) { if (!readOnly) { QuickUse++; Took(t0); } return new WayVerdict { Kind = WayVerdictKind.Use }; }
        if (!readOnly) Asks++;
        WayFail blockedSpot = null;
        string blockedWhy = "";
        bool blockedDefer = false;
        float blockedLeft = 0f;
        bool anyCrossed = false;
        foreach (var s in _fled)
        {
            var fl = s.Ev.Fled;
            if (now - fl.LastAt > F.LifeSeconds) continue;
            if (!SpotCrossed(s, meX, meY, rowX, rowY, F, route)) continue;
            if (destStep && now >= fl.DeferUntil) continue;
            anyCrossed = true;
            string w = OutWhy(s, now, gate);
            if (w != "")
            {
                bool isDefer = now < fl.DeferUntil;
                float left = isDefer ? fl.DeferUntil - now : float.PositiveInfinity;
                if (blockedSpot == null || (isDefer && !blockedDefer) || (isDefer == blockedDefer && isDefer && left > blockedLeft))
                {
                    blockedSpot = s;
                    blockedWhy = w;
                    blockedDefer = isDefer;
                    blockedLeft = left;
                }
            }
        }
        if (blockedSpot != null)
        {
            why = blockedWhy;
            if (!readOnly) Took(t0);
            return new WayVerdict { Kind = WayVerdictKind.Skip, Rec = blockedSpot, ReleaseIn = blockedLeft };
        }
        if (anyCrossed && !readOnly)
        {
            foreach (var s in _fled)
            {
                var fl = s.Ev.Fled;
                if (now - fl.LastAt > F.LifeSeconds) continue;
                if (destStep && now >= fl.DeferUntil) continue;
                if (SpotCrossed(s, meX, meY, rowX, rowY, F, route))
                    fl.GateWasOpen = true;
            }
        }
        if (!readOnly) Took(t0);
        return new WayVerdict { Kind = WayVerdictKind.Use };
    }

    public static float Dist(float ax, float ay, float bx, float by) => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    public static float SegDist(float ax, float ay, float bx, float by, float px, float py)
    {
        float dx = bx - ax, dy = by - ay, l = dx * dx + dy * dy;
        float t = l < 1e-6f ? 0f : Math.Max(0f, Math.Min(1f, ((px - ax) * dx + (py - ay) * dy) / l));
        return Dist(ax + t * dx, ay + t * dy, px, py);
    }
}
