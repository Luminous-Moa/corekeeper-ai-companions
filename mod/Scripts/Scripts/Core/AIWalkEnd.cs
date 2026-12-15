// AIWalkEnd — how a walk stopped or ended, as one value (WalkEnd). A TravelSkill halt (it stands without ending) and every
// skill end are made into one by AIWayLayer (the game side) and handed on from there: a halt to the move rules, an end on the
// skill (AISkill.EndValue) for those who read skill ends. The value holds who walked which run, what kind of stop it was (the
// halt, the skill's end, the navigator's failure, the walk's own stop), where (a halt: the exit's mouth and a dead end's
// corridor), the words made for it and the facts beside them, and the failure memory's record the entrance noted for it.
// Kind is read from those fields only. Nothing here is saved. Unity-free (core-tests WE).
using System;

public enum WalkEndStatus { Done, Failed, Cancelled, Halted }

// how the walk driver failed (AIWalkStep sets it with its FailReason)
public enum NavFail { None, SearchNone /* the first path search found none */, DoorStep /* a door step failed */, NoWay /* searched again: no way */ }

// a walk's own stop
public enum WalkStop { None, TripDrift, TripNoGain, TripNoCloser }

public enum WalkPlaceKind { None, Exit, Tile }
// Exit: the gate cell and its outward direction (Dir -1: not known); Tile: the walk's target tile
public struct WalkPlace { public WalkPlaceKind Kind; public int X, Y, Dir; }

// the facts of a far walk's stop (AITrip): its kind, the closest straight line to the target and where, where the body stood, legs
public sealed class WalkStopFacts { public WalkStop Kind; public double Best; public (int x, int y) BestAt, At; public int Legs; }

public enum WalkEndKind
{
    None, Done, Cancelled, FailedOther, Down,
    NoPath, Stuck, Timeout,
    HaltGone, HaltNavFail, HaltRelost, HaltDarkEdge, HaltSideNone, HaltSideMany, HaltArrivedNothing,
    HaltLost, HaltDarkWay, HaltFork, HaltLoop, HaltDeadEnd,
    TripDrift, TripNoGain, TripNoCloser,
}

public sealed class WalkEnd
{
    // who walked which run
    public string Member = "", RunKey = "", Skill = "", Tag = ""; public int Run; public GoalKind Goal;
    public string ChoiceKey = "";  // the leave-out key of the choice that started this walk (MoveRunState.ExKeyOf's form: "exit:x,y" for an exit)
    // what kind of stop
    public WalkEndStatus Status;
    public MoveHalt Halt;          // Halted only
    public SkillEnd End;           // the skill's own end value, copied
    public NavFail NavFail;        // the navigator's failure (carried by WalkFailWords)
    public WalkStop Stop; public WalkStopFacts StopFacts;
    public string HaltId = "";     // one per halt: Run + ":" + the halt's observation key
    // where
    public WalkPlace Place;
    public (int x, int y) At;      // the tile the body stood on (AtKnown: read — a skill end out of view of the body: not)
    public bool AtKnown;
    public int Room;               // the space the halted run was walking in (TravelSkill.VisitArea); 0 for an end (not known)
    public (int x, int y, int dir)[] Mouth;   // a halt: the mouth cells of the exit the run went out by and the way out at each (null: not known)
    public (int x, int y)[] Corridor;         // a dead end or loop halt: the corridor's cells (null otherwise)
    public (int x, int y)? SideEnd;          // a SideNone / DarkEdge halt: the last cell of the chosen unseen side walked to (null: none)
    public int WayId = -1;                    // the failure memory's record the entrance noted for it (-1 none)
    // the words made for it
    public string Reason = "", FailKey = "", FailHead = "";
    // facts
    public NoWayFacts NoWay;
    public bool InFight;
    public float Time;             // realtimeSinceStartup
    public WalkEndKind Kind => WalkEnds.KindOf(this);
}

public static class WalkEnds
{
    // a halt first, then (failed) the walk's own stop, the skill's end (down first), the navigator's failure, anything else
    public static WalkEndKind KindOf(WalkEnd e)
    {
        if (e == null) return WalkEndKind.None;
        switch (e.Status)
        {
            case WalkEndStatus.Done: return WalkEndKind.Done;
            case WalkEndStatus.Cancelled: return WalkEndKind.Cancelled;
            case WalkEndStatus.Halted: return HaltKind(e.Halt);
        }
        switch (e.Stop)
        {
            case WalkStop.TripDrift: return WalkEndKind.TripDrift;
            case WalkStop.TripNoGain: return WalkEndKind.TripNoGain;
            case WalkStop.TripNoCloser: return WalkEndKind.TripNoCloser;
        }
        switch (e.End)
        {
            case SkillEnd.Down: return WalkEndKind.Down;
            case SkillEnd.NoPath: return WalkEndKind.NoPath;
            case SkillEnd.Stuck: return WalkEndKind.Stuck;
            case SkillEnd.Timeout: return WalkEndKind.Timeout;
        }
        return e.NavFail != NavFail.None ? WalkEndKind.NoPath : WalkEndKind.FailedOther;
    }
    public static WalkEndKind HaltKind(MoveHalt h)
    {
        switch (h)
        {
            case MoveHalt.Gone: return WalkEndKind.HaltGone;
            case MoveHalt.NavFail: return WalkEndKind.HaltNavFail;
            case MoveHalt.Relost: return WalkEndKind.HaltRelost;
            case MoveHalt.DarkEdge: return WalkEndKind.HaltDarkEdge;
            case MoveHalt.SideNone: return WalkEndKind.HaltSideNone;
            case MoveHalt.SideMany: return WalkEndKind.HaltSideMany;
            case MoveHalt.ArrivedNothing: return WalkEndKind.HaltArrivedNothing;
            case MoveHalt.Lost: return WalkEndKind.HaltLost;
            case MoveHalt.DarkWay: return WalkEndKind.HaltDarkWay;
            case MoveHalt.Fork: return WalkEndKind.HaltFork;
            case MoveHalt.Loop: return WalkEndKind.HaltLoop;
            case MoveHalt.DeadEnd: return WalkEndKind.HaltDeadEnd;
        }
        return WalkEndKind.None;
    }
    public static string PlaceText(WalkPlace p) => p.Kind == WalkPlaceKind.None ? "-" : $"{(p.Kind == WalkPlaceKind.Exit ? "exit" : "tile")}({p.X},{p.Y}{(p.Kind == WalkPlaceKind.Exit ? "," + p.Dir : "")})";
    // the one log line of a stop or an end (AIWayLayer)
    public static string Line(WalkEnd e)
        => $"WALK-END {e.Member} run={e.Run} key={e.RunKey} choice={(e.ChoiceKey == "" ? "-" : e.ChoiceKey)} status={e.Status} kind={e.Kind} halt={e.Halt} end={e.End} nav={e.NavFail} stop={e.Stop}"
           + $" at=({e.At.x},{e.At.y}) place={PlaceText(e.Place)} room={e.Room} fight={(e.InFight ? 1 : 0)} id={(e.HaltId == "" ? "-" : e.HaltId)}";
}

// a far walk's stop (AITrip) as the walk's end value carries it (null while the trip goes on). Kept beside the value, so AITrip
// alone compiles where only the planner's files are (Tools/merge-search-tests)
public static class AITripStops
{
    public static WalkStopFacts StopFacts(this AITrip t)
        => t == null || t.Stop == null ? null : new WalkStopFacts
        {
            Kind = t.StopWhy == AITrip.StopKind.Drift ? WalkStop.TripDrift : t.StopWhy == AITrip.StopKind.NoGain ? WalkStop.TripNoGain : t.StopWhy == AITrip.StopKind.NoCloser ? WalkStop.TripNoCloser : WalkStop.None,
            Best = t.Best, BestAt = t.BestAt, At = t.At, Legs = t.Legs,
        };
}

// What a run found after taking an exit, as a value beside the outcome words the exit record keeps (AITravel's ExitRecord): the
// halt it stopped at, the space it went on into (Passed), an exit left for another choice (Aborted), a record taken with no
// result yet (Cut), the old 'blocked' words an old travel memory may hold (OldBlocked), words not known (Unknown)
public enum ExitOutcome { Unknown, Passed, Aborted, Cut, Gone, NavFail, Relost, DarkEdge, SideNone, SideMany, ArrivedNothing, Lost, DarkWay, Fork, Loop, DeadEnd, OldBlocked }

// Classification of how a chest errand ended so callers do not re-parse Korean failure strings.
public enum ErrandFailKind { None, WalkBlocked, ChestFull, MissingItem, Other }

public static class ExitOutcomes
{
    public static ExitOutcome OfHalt(MoveHalt h)
    {
        switch (h)
        {
            case MoveHalt.Gone: return ExitOutcome.Gone; case MoveHalt.NavFail: return ExitOutcome.NavFail; case MoveHalt.Relost: return ExitOutcome.Relost;
            case MoveHalt.DarkEdge: return ExitOutcome.DarkEdge; case MoveHalt.SideNone: return ExitOutcome.SideNone; case MoveHalt.SideMany: return ExitOutcome.SideMany;
            case MoveHalt.ArrivedNothing: return ExitOutcome.ArrivedNothing; case MoveHalt.Lost: return ExitOutcome.Lost; case MoveHalt.DarkWay: return ExitOutcome.DarkWay;
            case MoveHalt.Fork: return ExitOutcome.Fork; case MoveHalt.Loop: return ExitOutcome.Loop; case MoveHalt.DeadEnd: return ExitOutcome.DeadEnd;
        }
        return ExitOutcome.Unknown;
    }
    // Canonical outcome text written into exit records for each travel halt kind.
    public static string OutcomeWord(MoveHalt h) => OutcomeWord(OfHalt(h));
    public static string OutcomeWord(ExitOutcome k)
    {
        switch (k)
        {
            case ExitOutcome.DeadEnd: return WalkHaltWords.DeadEndOutcome;
            case ExitOutcome.Loop: return WalkHaltWords.LoopOutcome;
            case ExitOutcome.Fork: return WalkHaltWords.ForkOutcome;
            case ExitOutcome.SideNone: return WalkHaltWords.SideNoneOutcome;
            case ExitOutcome.SideMany: return WalkHaltWords.SideManyOutcome;
            case ExitOutcome.Gone: return WalkHaltWords.GoneOutcome;
            case ExitOutcome.ArrivedNothing: return WalkHaltWords.GoneOutcome;
            case ExitOutcome.NavFail: return WalkHaltWords.NavFailOutcome;
            case ExitOutcome.Lost: return WalkHaltWords.LostOutcome;
            case ExitOutcome.Relost: return WalkHaltWords.RelostOutcome;
            case ExitOutcome.DarkWay: return WalkHaltWords.DarkOutcome;
            case ExitOutcome.DarkEdge: return WalkHaltWords.DarkOutcome;
            case ExitOutcome.Cut: return CutWords;
        }
        return "";
    }
    // Short halt wording used in move-rule notes and failure records.
    public static string ShortWord(MoveHalt h) => ShortWord(OfHalt(h));
    public static string ShortWord(ExitOutcome k)
    {
        switch (k)
        {
            case ExitOutcome.Gone: return WalkHaltWords.GoneShort;
            case ExitOutcome.NavFail: return WalkHaltWords.NavFailShort;
            case ExitOutcome.Relost: return WalkHaltWords.RelostShort;
            case ExitOutcome.DarkEdge: return WalkHaltWords.DarkEdgeShort;
            case ExitOutcome.SideNone: return WalkHaltWords.SideNoneShort;
            case ExitOutcome.SideMany: return WalkHaltWords.SideManyShort;
            case ExitOutcome.ArrivedNothing: return WalkHaltWords.ArrivedNothingShort;
            case ExitOutcome.Lost: return WalkHaltWords.LostShort;
            case ExitOutcome.DarkWay: return WalkHaltWords.DarkWayShort;
            case ExitOutcome.Fork: return WalkHaltWords.ForkShort;
            case ExitOutcome.Loop: return WalkHaltWords.LoopShort;
            case ExitOutcome.DeadEnd: return WalkHaltWords.DeadEndShort;
        }
        return "";
    }
    // True for halts that can occur standing on the starting cell without moving.
    public static bool StoodHalt(ExitOutcome k)
        => k == ExitOutcome.Fork || k == ExitOutcome.DeadEnd || k == ExitOutcome.Loop || k == ExitOutcome.DarkWay || k == ExitOutcome.DarkEdge || k == ExitOutcome.Lost;
    // the way chosen did not go on (the experience record's blocked exits; a dead end and a loop too)
    public static bool Blocked(ExitOutcome k)
        => k == ExitOutcome.Gone || k == ExitOutcome.ArrivedNothing || k == ExitOutcome.SideNone || k == ExitOutcome.SideMany || k == ExitOutcome.NavFail || k == ExitOutcome.DeadEnd || k == ExitOutcome.Loop;
    public const string CutWords = "결과 확인 전에 기록이 끊김";
    // a saved record without its kind (an older travel memory): its outcome words, word for word. Words said for two kinds give
    // one ("고른 출구가 사라짐": Gone; the dark halt's words: DarkWay); words not known: Unknown
    public static ExitOutcome FromWords(string w)
    {
        if (string.IsNullOrEmpty(w)) return ExitOutcome.Unknown;
        if (w == WalkHaltWords.DeadEndOutcome) return ExitOutcome.DeadEnd;
        if (w == WalkHaltWords.LoopOutcome) return ExitOutcome.Loop;
        if (w == WalkHaltWords.DarkOutcome) return ExitOutcome.DarkWay;
        if (w == WalkHaltWords.LostOutcome) return ExitOutcome.Lost;
        if (w == WalkHaltWords.RelostOutcome) return ExitOutcome.Relost;
        if (w == WalkHaltWords.GoneOutcome) return ExitOutcome.Gone;
        if (w == WalkHaltWords.NavFailOutcome) return ExitOutcome.NavFail;
        if (w == WalkHaltWords.SideNoneOutcome) return ExitOutcome.SideNone;
        if (w == WalkHaltWords.SideManyOutcome) return ExitOutcome.SideMany;
        if (w == WalkHaltWords.ForkOutcome) return ExitOutcome.Fork;
        if (w == CutWords) return ExitOutcome.Cut;
        if (w == "결과 전에 다른 출구를 고름" || w == "결과 전에 다른 행동으로 바꿈") return ExitOutcome.Aborted;
        if (Array.IndexOf(AIMemRules.OldBlocked, w) >= 0) return ExitOutcome.OldBlocked;
        if (w.StartsWith("공간 ", StringComparison.Ordinal) && w.EndsWith("로 이어짐", StringComparison.Ordinal) && int.TryParse(w.Substring(3, w.Length - 3 - 5), out _)) return ExitOutcome.Passed;
        return ExitOutcome.Unknown;
    }
}

// What the scripts read of an exit choice (AITravel.FillExitValues): Visits, ShapeDeadEnd (dead-end corridor from the map shape alone),
// and Unexplored. The exit being walked now says nothing; an exit with its own record reports Visits; without one the map's shape sets
// ShapeDeadEnd (AIAreaRules.AreaExit.DeadEnd). Unexplored: no record, an exit of a space, its shape neither a dead end nor a corridor
// back into the space, not the exit walked now, and its record words not replaced by the map verdict.
public struct ExitValues
{
    public int Visits; public bool Unexplored;
    public bool ShapeDeadEnd;   // the map's shape alone says dead-end corridor (no record of the exit): what the move rules leave out (their record is the failure memory's)
    public static ExitValues Of(bool current, bool hasRecord, ExitOutcome kind, int visits, bool spaceExit, bool mapDeadEnd, bool mapLoop, bool judged)
    {
        if (current) return default;
        if (hasRecord) return new ExitValues { Visits = visits };
        return new ExitValues { ShapeDeadEnd = spaceExit && mapDeadEnd, Unexplored = spaceExit && !mapDeadEnd && !mapLoop && !judged };
    }
}
