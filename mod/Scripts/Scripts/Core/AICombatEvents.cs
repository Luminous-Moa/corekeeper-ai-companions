// AICombatEvents — 전투 스크립트 2a-2: the combat script's two events (design 5.3, agreed with the move / explore conversation).
// Unity-free (core-tests CSE). The shapes below are the design's, field for field; the move / explore, gather and craft
// scripts each register their own handler (the combat script never calls their functions):
//
//     AICombatEvents.Taken    += t => { /* t.Member: the state to note; do NOT start a skill here */ };
//     AICombatEvents.Released += r => { /* ignore one whose Member had no Taken */ };
//
//   Taken     the script took the member's body for a fight (the takeover — not a restart of its skill)
//   Released  the fight the script held is over for it, ONCE per Taken, whatever the end: all killed, escaped (ran away),
//             dropped (let go to the decision model: a rule, the safety valve, the host's stop, the restart limit, an error,
//             the switch), down, the combat mode ended. Never at the hook's own restart or after an outside stop it restarts.
//   At, X, Y  the last frame the script held the fight and where the character stood then — the value the gather script's
//             FightAt / FightX / FightY held last (design 9.6-8). Moved: tiles from where it was taken. Fled: it ran away
//             in this fight. FlightX / FlightY / FlightKind: where its last flight started and why (health, a boss, else).
//             Deferred / HasDeferred: only with the move side's Heading (not in this tree yet: never sent).
// A handler runs inside the combat skill's end handling or the brain hook: it only notes state. An exception in a handler
// is swallowed (the others still run); the caller logs one line.
using System;
using System.Collections.Generic;

public enum CombatReleaseWhy { AllKilled, Escaped, Dropped, Down, ModeEnded, Deferred }   // 모두 처치·이탈·내려놓음·쓰러짐·모드 끝·미룸
public enum CombatFleeCause { None, Health, EarlyHealth, Boss, Other, Unwinnable, Down, RespawnEvacuate }   // 도망 까닭: 없음·체력·초반체력·보스·그 밖·감당 못 할 강적·쓰러짐·부활대피
public struct CombatTaken    { public string Member; public float At; public string CutKey; public float X, Y; }
public struct CombatReleased { public string Member; public float At; public CombatReleaseWhy Why;
                               public float X, Y;            // 끝난 자리
                               public float Moved;           // 넘겨받은 자리에서 옮겨 간 거리(칸)
                               public bool Fled;             // 벗어나며 옮겼는지
                               public float FlightX, FlightY; public CombatFleeCause FlightKind; public string FlightFoe;   // 마지막 도망을 시작한 자리·까닭·적 이름(Fled일 때)
                               public bool HasDeferred; public int DeferX, DeferY; }   // 까닭이 미룸: 미룬 목적지(가던 중간 지점) 또는 막힌 칸

public static class AICombatEvents
{
    public static event Action<CombatTaken> Taken;
    public static event Action<CombatReleased> Released;

    // Every handler is called; the ones that threw are named in `errors` ("" none). Returns how many threw.
    public static int RaiseTaken(in CombatTaken t, out string errors) => Raise(Taken, t, out errors);
    public static int RaiseReleased(in CombatReleased r, out string errors) => Raise(Released, r, out errors);

    static int Raise<T>(Action<T> ev, T arg, out string errors)
    {
        errors = "";
        if (ev == null) return 0;
        int bad = 0; var l = new List<string>();
        foreach (var d in ev.GetInvocationList())
        {
            try { ((Action<T>)d)(arg); }
            catch (Exception e) { bad++; if (l.Count < 4) l.Add((d.Method?.DeclaringType?.Name ?? "?") + "." + (d.Method?.Name ?? "?") + ": " + e.GetType().Name + " " + e.Message); }
        }
        errors = string.Join(" | ", l);
        return bad;
    }

    // TEST ONLY (core-tests): drop every handler
    public static void ClearForTests() { Taken = null; Released = null; }
}

// One held stretch of a fight, from the Taken to its one Released (design 9.6-7: every end goes through one place that
// sends at most once). It lives beside the fight's state, not in it: a new fight number (CombatScriptState.BeginFight)
// must not wipe an episode whose Released is still owed.
public sealed class CombatEpisode
{
    public bool Open;                 // a Taken was sent and its Released not yet
    public int FightN = -1, FoeId = -1;
    public float TakenAt = -1f, TakeX, TakeY;
    public float LastAt = -1f, LastX, LastY;   // the last frame the script held it (Released's At / X / Y)
    public bool Fleeing;              // the body is running away now
    public bool Fled;                 // it ran away in this episode
    public bool Escaped;              // the flight ended by itself (arrived / clear): the end is Escaped
    public bool KeptFled, KeptEscaped;
    public bool FightFled, FightEscaped;
    public int FightFlights;
    public int Sent;                  // Released events sent for this object (tests)
    // 실기 뒤 고침 D: the flight of this stretch and its ONE end (AICombatFlee.FlightEndLine — every end writes one `flee end`
    // line: escaped, a drop, fought on, down, the mode's end). Escaped above is set from that same end, so the round line's
    // escaped= and the event's Why come from one value.
    public bool FlightOn; public float FlightAt = -1f, FlightX, FlightY; public int FlightPlans, Flights; public string FlightTo = "", FlightEnd = "";
    public CombatFleeCause FlightKind; public string FlightFoe = "";   // the flight's reason and worst foe name, read when it starts
    // 재확인 G1 (2a 실기 2): the flight's retreat point and whether it was reached — the last leg's rule outlives a restarted skill
    public bool RetreatDone, HasRetreat; public (int x, int y) RetreatTile;
    public CombatFleeAnchorKind RetreatAnchorKind;
    public bool RetreatAnchorIsBase, BossEntryReached, LlmGoalReached, OppositeDetourReported;
    public bool BeginFlight(float now, float x, float y, CombatFleeCause kind = CombatFleeCause.Other, string foeName = "")
    {
        if (!Open || FlightOn) return false;   // a restarted skill goes on with the same flight
        FlightOn = true; Fleeing = true; FlightAt = now; FlightX = x; FlightY = y; FlightKind = kind; FlightFoe = foeName ?? ""; FlightPlans = 0; FlightTo = ""; FlightEnd = ""; Flights++; RetreatDone = false; HasRetreat = false; RetreatTile = default;
        RetreatAnchorKind = CombatFleeAnchorKind.None; RetreatAnchorIsBase = false; BossEntryReached = false; LlmGoalReached = false; OppositeDetourReported = false;
        return true;
    }
    public bool EndFlight(CombatFlightEnd end)
    {
        if (!FlightOn) return false;
        FlightOn = false; Fleeing = false; Escaped = end == CombatFlightEnd.Escaped; FlightEnd = end.ToString();
        return true;
    }

    // Opens an episode (returns true to send Taken); accumulates fight-wide escape totals across same-fight stretches
    // while keeping stretch-scoped KeptFled/KeptEscaped only when keepPriorEscape is set (noThreatHurt follow-ups).
    public bool Take(int fightN, int foeId, float now, float x, float y, bool keepPriorEscape = false)
    {
        if (Open)
        {
            if (!keepPriorEscape)
            {
                KeptFled = false; KeptEscaped = false;
                if (foeId >= 0) FoeId = foeId;
            }
            Note(now, x, y);
            return false;
        }
        if (FightN == fightN)
        {
            FightFled = Fled || FightFled;
            FightEscaped = Escaped || FightEscaped;
            FightFlights += Flights;
            if (keepPriorEscape)
            {
                KeptFled = Fled || KeptFled;
                KeptEscaped = Escaped || KeptEscaped;
            }
            else
            {
                KeptFled = false;
                KeptEscaped = false;
            }
        }
        else
        {
            FightFled = false;
            FightEscaped = false;
            FightFlights = 0;
            KeptFled = false;
            KeptEscaped = false;
        }
        Open = true; FightN = fightN; FoeId = foeId; TakenAt = now; TakeX = x; TakeY = y; Fleeing = false; Fled = false; Escaped = false;
        FlightOn = false; FlightAt = -1f; FlightKind = CombatFleeCause.None; FlightFoe = ""; FlightPlans = 0; Flights = 0; FlightTo = ""; FlightEnd = ""; RetreatDone = false; HasRetreat = false; RetreatTile = default;
        RetreatAnchorKind = CombatFleeAnchorKind.None; RetreatAnchorIsBase = false; BossEntryReached = false; LlmGoalReached = false; OppositeDetourReported = false;
        Note(now, x, y);
        return true;
    }
    // 검수 S1: still open for another fight (the old combat skill was still running at the new fight's takeover — its end
    // was the hook's own restart): the old stretch must be released before the new one is taken
    public bool StaleFor(int fightN) => Open && FightN != fightN;
    public void Note(float now, float x, float y) { if (!Open) return; LastAt = now; LastX = x; LastY = y; }
    public float Moved => Open || TakenAt >= 0f ? (float)Math.Sqrt((LastX - TakeX) * (LastX - TakeX) + (LastY - TakeY) * (LastY - TakeY)) : 0f;

    // the one release: true (and the event to send) when the episode was open; it is closed then
    public bool Release(string member, CombatReleaseWhy why, out CombatReleased ev)
    {
        ev = default;
        if (!Open) return false;
        Open = false; Fleeing = false; Sent++;
        ev = new CombatReleased { Member = member ?? "", At = LastAt, Why = why, X = LastX, Y = LastY, Moved = Moved, Fled = Fled, HasDeferred = false,
            FlightX = Fled ? FlightX : LastX, FlightY = Fled ? FlightY : LastY, FlightKind = Fled ? FlightKind : CombatFleeCause.None, FlightFoe = Fled ? (FlightFoe ?? "") : "" };
        return true;
    }
}
