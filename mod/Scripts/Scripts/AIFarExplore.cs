// AIFarExplore — the far exploration on the game side: with nothing new near, this member walks over the ground it remembers to a far edge of
// its seen map. The rules are Core/AIFarExplore.cs (FarExploreRules · FarExploreLook · FarExploreBook) and the move rules' (MoveRunFacts.Far);
// this holds the member's one state: the search, its result, the destination picked and the one held, the question on its way.
//   the move rules want one (Decided) → Advance: search (the path worker's background lane: HasWork · Work) → the zones given up in turn → ask
//   the bridge for the direction (POST /v1/explore-dir, polled in HasWork every frame) or not → pick → the next build's row "farwalk" (AddRow)
//   → checked again right before it starts (Stale) → TunnelSkill.FarWalk tells Started and its end (WalkEnded)
// The danger zones of the search and of the walk are the same (Zones): the avoided places, the spots fled from, the downs of the last day outside
// the main base, the spots that blocked a far walk. Nothing here is saved.
// Lines: FAR-SEARCH, FAR-ASK, FAR-PICK, FAR-REPICK, FAR-WALK, FAR-BLOCK, FAR-HOLD, FAR-ANGLE.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Networking;

internal static class AIFarExplore
{
    private const int StepUnits = 64;
    private const float WantSeconds = 2.5f;      // a want of the move rules counts this long (they look several times a second while they stand for it)
    private const float ToldSeconds = 1f, ZoneLookSeconds = 0.5f, DeepLookSeconds = 0.25f, NoGoalSeconds = 3f;

    internal sealed class FarDest
    {
        public int X, Y, Steps, Dir, Angle, Level, GoalRev = -1, Seen;
        public string By = "", Off = "";
        public int? GoalAngle; public bool Stay, Widened, WarpInFlight, ReplanAfterWarp;
        public List<bool> Modes;
        public List<int2> Route; public FarZone[] Zones; public FarFan Fan;
        public IReadOnlyList<(int x, int y)> Exits;
        public string Key => MoveRunState.FarKeyHead + X + "," + Y;
    }

    internal sealed class State
    {
        public World Server; public Entity Player;
        public readonly FarExploreBook Book = new FarExploreBook();
        public FarExploreLook Look; public FarResult Next; public float LookAt; public int LookFrames; public double LookMs, LookMaxMs, LookOverMs;
        public FarResult Result; public FarFound Found;
        public FarEnd?[] Dirs; public long DirsUnix; public (int x, int y) DirsFrom;   // every end the last finished search reached, those left out for a while too, kept for the reports
        public FarDest Choice, Hold, Parked; public int ParkedSeen;                    // picked and not left for · held · let go for a near exit
        public IReadOnlyList<(int x, int y)> Exits;
        public bool Counting; public float CountUntil; public double OreMs;
        public UnityWebRequest Req;
        public float WantAt = -99f, ErrorAt = -99f, ExploreAt = -99f, ZonesAt, DeepAt; public bool Due;
        public int Downs = -1;
        public FarFacts Told; public float ToldAt;                                     // the side value for the reports, made ahead of them
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.FarExplore);
    private static readonly AIHomeMap.BlockPool _pool = new AIHomeMap.BlockPool();
    private static readonly Func<int, int, bool> _seen = (x, y) => AITravel.MapState(new int2(x, y)) != AITravel.MapUnknown;
    private static readonly Func<int, int, int> _cost = (x, y) => AIHomeCost.Map(new int2(x, y));
    private static readonly Func<int, int, bool> _door = (x, y) => AIEdge.PassDoorTile(new int2(x, y));
    private static readonly Func<int, int, string> _ore = (x, y) => AIMemory.OreAt(new int2(x, y), out var o) ? o.ore.ToString() : null;

    private static string Who => "@" + (AIAgent.Cur.Id ?? "");
    private static void Log(string line) => AIPlayerSpikeMod.Log(line);
    private static long Unix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static (bool main, int x, int y) Base() { var m = AIBase.WorldBase(); return m.set ? (true, m.x, m.y) : (false, 0, 0); }
    private static (int x, int y) BaseTile() { var b = Base(); return (b.x, b.y); }
    private static int2 Me(World server, Entity player) => AIBoat.StandTile(server, player);
    private static bool Here(State s) => s.Server != null && s.Server.IsCreated && s.Player != Entity.Null && s.Server.EntityManager.Exists(s.Player);
    // a walked tile beside an unseen one, as the map is now
    private static bool IsEnd(int x, int y)
        => (AITravel.KnownWalkable(new int2(x, y)) || AITravel.KnownWater(new int2(x, y))) && (!_seen(x + 1, y) || !_seen(x - 1, y) || !_seen(x, y + 1) || !_seen(x, y - 1));
    private static bool Exploring => AIGoals.Goal.IsReal && AIGoals.Goal.kind == GoalKind.Explore;
    private static int? GoalAngle => Exploring ? FarExploreRules.GoalAngle(AIGoals.Goal.where) : null;
    private static TunnelSkill Walk => AIBody.Current is TunnelSkill t && t.IsFarWalk && t.Status == SkillStatus.Running ? t : null;
    // the held destination's walk goes on and the deep thought set another direction: it is asked once more on the way
    private static bool AsksOnTheWay(State s) => s.Book.NextWhy == FarWhy.Deep && s.Hold != null && s.Choice == null && !GoalAngle.HasValue && Walk?.Key == s.Hold.Key;

    // ---- the join's end
    internal static void Reset()
    {
        var s = S;
        DropAsk(s, "reset");
        s.Look?.Release(); s.Result?.Look.Release();
        AIAgent.Cur.Slots[AISlot.FarExplore] = null;
    }

    // ---- the danger zones
    private static List<FarZone> AllZones(World server, Entity player)
    {
        var l = new List<FarZone>(); float now = Time.realtimeSinceStartup;
        foreach (var z in AIPlanner.AvoidZonesNow()) l.Add(new FarZone(z.X, z.Y, z.R + AIAvoidRules.GeneralMarginTiles, FarZoneKind.Avoid));
        float3 pos = AIBody.Pos(server, player);
        var fled = AIWayLayer.Memory.ActiveFledZones(now, pos.x, pos.z, false);
        if (fled != null) foreach (var z in fled) l.Add(new FarZone((int)Math.Round(z.x), (int)Math.Round(z.y), (int)Math.Ceiling(z.r), FarZoneKind.Fled));
        foreach (var d in DownSpots()) l.Add(new FarZone(d.x, d.y, FarExploreRules.DownTiles, FarZoneKind.Down));
        foreach (var b in Blocks(S, now)) if (now < b.Until) l.Add(new FarZone(b.X, b.Y, FarExploreRules.BlockTiles, FarZoneKind.Block));
        return l;
    }
    private static List<(int x, int y, long unix, string by)> DownSpots()
        => FarExploreRules.Downs(AIVitals.RecentDownEntries(FarExploreRules.DownEntries), Unix, (x, y) => AIWayLayer.Memory.InBase(x, y));
    // the blocked spots of the far walks and the places pushed back from (the member's danger memory)
    private static List<FarBlock> Blocks(State s, float now)
    {
        var l = new List<FarBlock>(s.Book.Blocks); var way = AIWayLayer.Memory.Of();
        if (way != null) l.AddRange(way.Pushed(now));
        return l;
    }
    /// <summary>The zones the far walk keeps out of: those of the level its destination was found at.</summary>
    internal static (int x, int y, int r)[] Zones(World server, Entity player) => FarExploreRules.ZonesAt(AllZones(server, player), S.Hold?.Level ?? 0);

    // ---- the mates in the world: where each heads now (not those walked with), and this member's place among them
    private static List<(string id, int x, int y)> MateDests()
    {
        var me = AIAgent.Cur; var l = new List<(string id, int x, int y)>();
        foreach (var a in AIAgent.All)
        {
            if (ReferenceEquals(a, me) || !AIPlayerSpikeMod.IsJoined(a) || AIPlanner.SharesActiveEscortWith(me.Id, a.Id)) continue;
            var h = HoldOf(a);
            if (h != null) l.Add((a.Id, h.X, h.Y));
        }
        return l;
    }
    // the destination a member is held to; null: none, or its goal is another one now
    private static FarDest HoldOf(AIAgent a)
    {
        var h = a.Peek<State>(AISlot.FarExplore)?.Hold;
        if (h == null) return null;
        using (AIAgent.Enter(a)) return Exploring && AIGoals.GoalRevision == h.GoalRev ? h : null;
    }
    private static int Spread()
    {
        var me = AIAgent.Cur; int n = 0, at = 0;
        foreach (var a in AIAgent.All)
        {
            if (!ReferenceEquals(a, me) && !AIPlayerSpikeMod.IsJoined(a)) continue;
            if (ReferenceEquals(a, me)) at = n; else if (AIPlanner.SharesActiveEscortWith(me.Id, a.Id)) return 0;
            n++;
        }
        return FarExploreRules.SpreadOf(at, n);
    }
    private static List<(int x, int y)> Tiles(List<(string id, int x, int y)> mates) => mates.ConvertAll(m => (m.x, m.y));

    // ---- one look of the move rules
    /// <summary>What the move rules read of the far exploration (null: this is no exploration step).</summary>
    internal static FarMoveFacts MoveFacts(World server, Entity player, float now)
    {
        if (!Exploring || AIBrain.DestApproachOn) return null;
        var s = S; s.Server = server; s.Player = player; s.ExploreAt = now;
        GoalLook(s);
        int? angle = s.Book.LegAngle;
        s.Found = Phase(s, server, player, now);
        var walk = Walk; var h = s.Hold; string off = "";
        if (h != null)
        {
            h.GoalRev = AIGoals.GoalRevision;
            if (h.Off != "") off = h.Off;
            else if (angle.HasValue && angle != h.GoalAngle) off = "angle";
            else if (!IsEnd(h.X, h.Y)) off = StepsLeft(s, h) <= FarExploreRules.ArriveSteps ? "arrived" : "known";
        }
        else if (walk != null) off = "gone";   // a far walk whose destination is held no more
        return new FarMoveFacts
        {
            Found = s.Found, GoalAngle = angle.HasValue, GoalArrived = s.Book.LegArrived, Held = h != null, Stay = h != null && h.Stay, Off = off,
            WalkLeft = walk != null ? walk.FarLeft : -1, Exits = h?.Exits,
        };
    }
    // the goal's own direction changed: what was picked and not left for, and what was asked, go (the held destination: MoveFacts' off)
    private static void GoalLook(State s)
    {
        int asked = s.Book.Question?.Id ?? 0;
        if (!s.Book.TakeGoal(GoalAngle)) return;
        if (asked > 0) Log($"FAR-ASK none {Who} id={asked} by=dropped");
        DropAsk(s, "dropped"); DropChoice(s);
    }
    // the destination picked goes; the held one whose place it was to take is kept. again: the new direction is picked by once more
    private static void DropChoice(State s, bool again = false)
    {
        s.Choice = null;
        if (s.Hold == null || s.Hold.Off != "angle") return;
        s.Hold.Off = "";
        if (again) s.Book.Ask(FarWhy.Deep);
    }
    private static int StepsLeft(State s, FarDest h)
    {
        var walk = Walk;
        if (walk != null && walk.Key == h.Key) return walk.FarLeft;
        int near = MoveRunState.NearestRouteIndex(h.Route, Me(s.Server, s.Player), out _);
        return h.Route.Count - 1 - Math.Max(0, near);
    }
    private static FarFound Phase(State s, World server, Entity player, float now)
    {
        if (now - s.ErrorAt < FarExploreRules.SearchErrorSeconds) return FarFound.Error;
        var me = Me(server, player); var zones = AllZones(server, player);
        if (s.Choice != null && (!IsEnd(s.Choice.X, s.Choice.Y) || !Good(s, me, zones, false) || Released(s, zones))) DropChoice(s, again: true);
        if (s.Choice != null) return FarFound.Ready;
        if (s.Look != null) return s.Next.Quiet ? s.Found : FarFound.Searching;
        if (s.Counting || s.Book.Question != null) return FarFound.Asking;
        if (s.Hold != null) return Walk?.Key == s.Hold.Key || Rejoin(s.Hold, me, zones) != null ? FarFound.Ready : FarFound.None;
        if (!Good(s, me, zones, false)) return FarFound.None;
        var left = Left(s, zones, now); bool nothing = s.Found == FarFound.Zero || s.Found == FarFound.ZoneShut;
        if (left.Kind == FarSettleKind.SearchAgain && s.Result.Quiet && nothing) { Begin(s, me, left.Level, zones, "changed", kept: left.Kept, quiet: true); return s.Found; }
        var found = left.Kind == FarSettleKind.Zero ? FarFound.Zero : left.Kind == FarSettleKind.ZoneShut ? FarFound.ZoneShut : left.Kind == FarSettleKind.Resting ? FarFound.Resting : FarFound.None;
        if (found != FarFound.None && !Good(s, me, zones, true)) return FarFound.None;
        if ((found == FarFound.Zero || found == FarFound.ZoneShut) && FarExploreRules.Reopened(s.Result, AITravel.MapRev, now)) Begin(s, me, 0, zones, "changed", quiet: true);
        return found;
    }
    // the last result can still be picked from (nothing: it had no end left)
    private static bool Good(State s, int2 me, List<FarZone> zones, bool nothing)
    {
        var r = s.Result;
        AITravel.CaptureSeenMark(out int gen, out _);
        if (r == null || !r.Look.HasMap || r.ForHold && s.Hold == null && r.Level > 0 || FarExploreRules.Stale(r, (me.x, me.y), AITravel.ObservedCount, gen, zones, nothing)) return false;
        if (Here(s) && (r.Look.HasBoat != AIBoat.HasBagBoat(s.Server, s.Player)
            || r.Look.RidingBoat != AIBoat.IsRiding(s.Server, s.Player))) return false;
        if (r.Look.Ends.Count == 0) return true;
        foreach (var e in r.Look.Ends) if (IsEnd(e.X, e.Y)) return true;
        return false;
    }
    private static FarSettled Settle(State s, List<FarZone> zones, float now)
    {
        return FarExploreRules.Settle(EndsNow(s), s.Result.Level, s.Result.Look.ZoneShut, zones, AIWayLayer.Memory.TileFails(), Blocks(s, now), now);
    }
    private static List<FarEnd> EndsNow(State s) => s.Result.Look.Ends.FindAll(e => IsEnd(e.X, e.Y));
    // what a new destination may be picked from
    private static FarSettled Left(State s, List<FarZone> zones, float now)
        => Released(s, zones) ? new FarSettled { Kind = FarSettleKind.SearchAgain } : FarExploreRules.Freed(s.Result, Settle(s, zones, now), zones);
    private static bool Released(State s, List<FarZone> zones) => FarExploreRules.Released(s.Result, zones, AIWayLayer.Memory.TileFails());
    // the held route from where the body stands, near it and with no new danger zone; null: it has to be searched again
    private static List<int2> Rejoin(FarDest h, int2 me, List<FarZone> zones)
        => h.ReplanAfterWarp || FarExploreRules.More(h.Zones, zones) ? null : FarExploreRules.RouteFrom(h.Route, me, FarExploreRules.RejoinTiles);

    private static bool CanRejoinAfterWarp(World server, Entity player, FarDest h, int2 me, List<FarZone> zones)
    {
        var route = Rejoin(h, me, zones);
        if (route == null) return false;
        if (h.Modes == null) return true;
        if (h.Modes.Count != h.Route.Count) return false;
        bool onWater = h.Modes[h.Route.Count - route.Count];
        if (onWater == AIBoat.IsRiding(server, player)) return true;
        if (!onWater) return false;

        var tile = route[0];
        if (Math.Abs(tile.x - me.x) + Math.Abs(tile.y - me.y) != 1 || !AIBoat.WaterAt(server, player, tile)) return false;
        if (AIBoat.TryGetOwnAliveBoatAt(server, tile, out _)) return true;
        var item = AIBoat.Choose(server, player);
        if (item == ObjectID.None || AIFillCrossGame.BaseTest()(tile.x, tile.y)) return false;
        return AIPlaceSpot.ForTile(server, player, item, tile, false, null, me, out _, out _, standOnly: true);
    }

    /// <summary>What the move rules decided: a destination let go, one wanted, or the near ground taken instead.</summary>
    internal static void Decided(MoveRunPick d, World server, Entity player, float now)
    {
        var s = S;
        if (d.FarOff != "") LetGo(s, d.FarOff, now);
        if (d.FarShut) DropChoice(s, again: true);
        if (d.FarWanted)
        {
            s.WantAt = now;
            Advance(s, now);
        }
        else if (d.Tier == "walk-new" || d.Tier == "dig-new" || d.Tier == "dig-out") { DropChoice(s); if (!AsksOnTheWay(s)) DropAsk(s, "dropped"); }
    }

    // ---- toward a destination: the next thing it still needs
    private static void Advance(State s, float now)
    {
        if (!Here(s) || !Exploring || s.Look != null || s.Counting || s.Book.Question != null || s.Choice != null || now - s.ErrorAt < FarExploreRules.SearchErrorSeconds) return;
        var me = Me(s.Server, s.Player); var zones = AllZones(s.Server, s.Player);
        bool onTheWay = AsksOnTheWay(s); var h = s.Hold;
        if (h?.WarpInFlight == true) return;
        if (h != null && !onTheWay)
        {
            if (Rejoin(h, me, zones) != null) return;
            var good = Good(s, me, zones, false) ? s.Result : null;
            var way = good != null && good.ForHold ? good.Look.Route(h.X, h.Y) : null;
            var back = FarExploreRules.Back(good, h.Level, way, me);
            if (back == FarBack.Search) Begin(s, me, h.Level, zones, "back", forHold: true);
            else if (back == FarBack.Take) { h.Route = way; h.Modes = good.Look.RouteOnBoat; h.Zones = good.Zones; h.ReplanAfterWarp = false; }
            else LetGo(s, "failed", now, null, unreached: true);
            return;
        }
        if (!Good(s, me, zones, false)) { Begin(s, me, 0, zones, FarExploreJson.WhyWord(s.Book.NextWhy)); return; }
        var left = Left(s, zones, now);
        if (left.Kind == FarSettleKind.SearchAgain) { Begin(s, me, left.Level, zones, FarExploreJson.WhyWord(s.Book.NextWhy), kept: left.Kept); return; }
        if (left.Kind != FarSettleKind.Ends)
        {
            if (onTheWay) s.Book.NotAsked();
            else if (!Good(s, me, zones, true)) Begin(s, me, 0, zones, "freed");
            return;
        }
        s.Dirs = FarExploreRules.Nearest(EndsNow(s), BaseTile());
        int ways = Ways(FarExploreRules.Nearest(left.Left, BaseTile()));
        // let go for a near exit that brought nothing new: the same destination, kept this time until it is reached
        bool again = false;
        if (s.Parked != null)
        {
            if (AITravel.ObservedCount != s.ParkedSeen) s.Parked = null;
            else again = left.Left.Exists(e => e.X == s.Parked.X && e.Y == s.Parked.Y);
        }
        string no = again ? "" : s.Book.WhyNot(now, GoalAngle.HasValue, ways, AIPlanner.UpperUsable());
        if (no == null)
        {
            s.Counting = true; s.Result.Look.CountOres(AIMemory.OreTiles());
            s.CountUntil = now + FarExploreRules.OreSeconds;
            return;
        }
        if (no != "") Log($"FAR-ASK none {Who} id=- by={no}");
        Pick(s, left.Left, again, onTheWay, now);
    }

    private static int Ways(FarEnd?[] dirs) { int n = 0; foreach (var d in dirs) if (d.HasValue) n++; return n; }

    // kept: the failures that left the ends out at the last result's level, when this one gives zones up for it
    private static void Begin(State s, int2 me, int level, List<FarZone> zones, string why, bool forHold = false, List<FarFail> kept = null, bool quiet = false)
    {
        var all = new List<FarFail>();
        if (level > 0 && kept != null) { if (s.Result != null) all.AddRange(s.Result.Kept); all.AddRange(kept); }
        s.Result?.Look.Release();
        AITravel.CaptureSeenMark(out int gen, out _);
        s.Next = new FarResult { Start = (me.x, me.y), At = Time.realtimeSinceStartup, Unix = Unix, Seen = AITravel.ObservedCount, Gen = gen, Rev = AITravel.MapRev, Level = level, Zones = zones.ToArray(), Kept = all, ForHold = forHold, Quiet = quiet };
        s.Look = s.Next.Look = new FarExploreLook((me.x, me.y), _seen, _cost, _door, FarExploreRules.ZonesAt(zones, level), _pool, AIBoat.GlobalOptions(s.Server, s.Player));
        s.LookAt = s.Next.At; s.LookFrames = 0; s.LookMs = s.LookMaxMs = s.LookOverMs = s.OreMs = 0;
        Log($"FAR-SEARCH start {Who} at=({me.x},{me.y}) why={why} level={level} zones={zones.Count} downs={zones.FindAll(z => z.Kind == FarZoneKind.Down).Count} blocks={zones.FindAll(z => z.Kind == FarZoneKind.Block).Count}");
    }
    private static void LookSpent(State s, double ms, double allowMs)
    {
        s.LookFrames++; s.LookMs += ms; s.LookMaxMs = Math.Max(s.LookMaxMs, ms); s.LookOverMs = Math.Max(s.LookOverMs, ms - allowMs);
    }
    // (the frame's time counts what is done here too)
    private static void LookDone(State s, float now, Stopwatch frame, double allowMs)
    {
        var l = s.Look; s.Look = null; s.Result = s.Next; s.Next = null; s.Due = true;
        var zones = AllZones(s.Server, s.Player); var left = Settle(s, zones, now);
        if (left.Kind == FarSettleKind.Ends) AIBrain.ClearExploreNoTarget();
        s.DirsUnix = s.Result.Unix; s.DirsFrom = s.Result.Start; s.Dirs = FarExploreRules.Nearest(EndsNow(s), BaseTile());
        var dirs = new StringBuilder(); var to = FarExploreRules.Nearest(left.Left, BaseTile());
        for (int i = 0; i < 8; i++) if (to[i].HasValue) dirs.Append(' ').Append(FarExploreRules.DirMarks[i]).Append(to[i].Value.Steps);
        LookSpent(s, frame.Elapsed.TotalMilliseconds, allowMs);
        Log($"FAR-SEARCH done {Who} cells={l.Tiles} ends={l.Ends.Count} frames={s.LookFrames} ms={s.LookMs:F1} maxFrameMs={s.LookMaxMs:F2} overMs={s.LookOverMs:F2} kb={l.Bytes >> 10} level={s.Result.Level} left={left.Left.Count} zoneShut={(l.ZoneShut ? 1 : 0)} after={now - s.LookAt:F2}s dirs={dirs.ToString().Trim()}");
    }

    private static void Pick(State s, List<FarEnd> ends, bool again, bool onTheWay, float now)
    {
        var sw = Stopwatch.StartNew();
        var basePoint = BaseTile(); var mates = MateDests(); int? goal = GoalAngle;
        int waiting = s.Book.Waiting(now); bool model = s.Book.Last != null && s.Book.Last.Model;
        var p = FarExploreRules.Pick(new FarPickAsk
        {
            Ends = ends, Base = basePoint, Mates = Tiles(mates), Resume = again ? (s.Parked.X, s.Parked.Y) : ((int x, int y)?)null, GoalAngle = goal, DeepAngle = s.Book.DeepAngle, Spread = Spread(),
            ModelDir = model ? waiting : -1, LastDir = waiting >= 0 ? waiting : s.Book.Recent(now),
        });
        if (p == null) return;
        int dir = FarExploreRules.Dir(basePoint, p.End.X, p.End.Y); bool same = onTheWay && dir == s.Hold.Dir;
        var route = same ? null : s.Result.Look.Route(p.End.X, p.End.Y);
        if (!same && route == null) { s.Result.Look.Release(); return; }   // (the next look searches again)
        if (p.By == "goal" || p.By == "resume") s.Book.NotAsked(); else s.Book.Picked(dir, p.By == "deep" || p.By == "none", now, Unix);
        if (same) { s.Book.LeftFor(); Log($"FAR-PICK {Who} same way as ({s.Hold.X},{s.Hold.Y}) heading={dir * 45} by={p.By}: the walk goes on"); return; }
        s.Choice = new FarDest
        {
            X = p.End.X, Y = p.End.Y, Steps = p.End.Steps, Dir = dir, Angle = (int)Math.Round(FarExploreRules.Angle(basePoint, p.End.X, p.End.Y)) % 360, Level = s.Result.Level, By = p.By, GoalAngle = goal,
            Stay = p.By == "resume", Widened = p.Widened, Route = route, Modes = s.Result.Look.RouteOnBoat, Zones = s.Result.Zones, Fan = p.Fan,
        };
        if (onTheWay) s.Hold.Off = "angle";
        Log($"FAR-PICK {Who} to=({p.End.X},{p.End.Y}) steps={p.End.Steps} heading={s.Choice.Angle} angle={(p.Angle >= 0 ? p.Angle.ToString() : "-")} by={p.By} spread={p.Spread} tier={(p.Tier >= 360 ? "all" : p.Tier.ToString())} far40={(p.Apart ? 1 : 0)} peers={(mates.Count == 0 ? "-" : string.Join(";", mates.ConvertAll(m => $"{m.id}({m.x},{m.y})")))} ms={sw.Elapsed.TotalMilliseconds:F2}");
        AIBrain.MoveScriptWake("먼 목적지를 고름");
    }

    // ---- the question
    private static void Send(State s, float now)
    {
        s.Counting = false;
        var sw = Stopwatch.StartNew();
        // since the count began the upper model may have been turned off, the goal, the zones or the ends changed: then the next look decides without it
        var dirs = Here(s) && Exploring ? AskDirs(s, now) : null;
        if (dirs == null) { s.Due = true; return; }
        var last = s.Book.Last; var q = s.Book.Send(now, dirs);
        var needs = AIPlanner.ExploreNeeds(s.Server, s.Player, out string why);
        var em = s.Server.EntityManager; var me = Me(s.Server, s.Player);
        int hp = 0, maxHp = 0, hunger = 0;
        if (em.HasComponent<HealthCD>(s.Player)) { var hc = em.GetComponentData<HealthCD>(s.Player); hp = hc.health; maxHp = AIExperience.MaxHp(em, s.Player, hc); }
        if (em.HasComponent<HungerCD>(s.Player)) hunger = em.GetComponentData<HungerCD>(s.Player).hunger;
        var far = Facts(); far.Dirs = dirs;
        string body = FarExploreJson.Ask(new FarAskBody
        {
            Member = AIAgent.Cur.Id, World = AIPlayerSpikeMod.WorldId ?? "", Id = q.Id, LimitMs = (int)(FarExploreRules.AskLimitSeconds * 1000), Why = q.Why, Me = (me.x, me.y), Hp = hp, MaxHp = maxHp, Hunger = hunger,
            Reason = why.Length <= FarExploreRules.ReasonChars ? why : why.Substring(0, FarExploreRules.ReasonChars), Needs = needs, Last = last, Far = far, Ores = FarExploreRules.TopOres(s.Result.Look.Ores, needs),
        });
        s.Req = new UnityWebRequest(AIPlanner.BridgeUrl + "/v1/explore-dir", "POST");
        s.Req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
        s.Req.downloadHandler = new DownloadHandlerBuffer();
        s.Req.SetRequestHeader("Content-Type", "application/json");
        s.Req.timeout = (int)FarExploreRules.AskLimitSeconds + 2;
        s.Req.SendWebRequest();
        Log($"FAR-ASK send {Who} id={q.Id} why={FarExploreJson.WhyWord(q.Why)} opts={Ways(dirs)} chars={body.Length} oreCells={s.Result.Look.OreCells} oreMs={s.OreMs:F1} ms={sw.Elapsed.TotalMilliseconds:F2}");
    }
    // the nearest end of each direction to ask of; null: there is nothing to ask now
    private static FarEnd?[] AskDirs(State s, float now)
    {
        var zones = AllZones(s.Server, s.Player);
        if (!Good(s, Me(s.Server, s.Player), zones, false)) return null;
        var dirs = FarExploreRules.Nearest(Left(s, zones, now).Left, BaseTile());
        return s.Book.WhyNot(now, GoalAngle.HasValue, Ways(dirs), AIPlanner.UpperUsable()) == null ? dirs : null;
    }
    private static void Poll(State s, float now)
    {
        var q = s.Book.Question;
        if (q == null) { Abort(s); return; }
        if (s.Req != null && s.Req.isDone)
        {
            var req = s.Req; s.Req = null;
            string text = req.downloadHandler != null ? req.downloadHandler.text : ""; var result = req.result; long code = req.responseCode;
            req.Dispose();
            var a = result == UnityWebRequest.Result.Success ? FarExploreJson.Read(text) : new FarAnswer { Error = code > 0 ? "http" + code : "server" };
            string bad = s.Book.Answered(a, now, Unix);
            if (bad == "") Log($"FAR-ASK done {Who} id={q.Id} dir={FarExploreRules.DirMarks[a.Dir]} ms={(now - q.At) * 1000f:F0} way={a.Way} model={a.Model} why=\"{a.Why}\"");
            else Log($"FAR-ASK none {Who} id={q.Id} by=error:{bad}");
            s.Due = true;
        }
        else if (s.Book.TimedOut(now))
        {
            Abort(s); s.Book.Unanswered(now); s.Due = true;
            Log($"FAR-ASK none {Who} id={q.Id} by=timeout");
        }
    }
    private static void Abort(State s)
    {
        if (s.Req == null) return;
        try { s.Req.Abort(); s.Req.Dispose(); } catch { }
        s.Req = null;
    }
    // the question (or the count before it) goes: what it was about changed
    private static void DropAsk(State s, string by)
    {
        s.Counting = false;
        if (s.Book.Question != null) Log($"FAR-ASK none {Who} id={s.Book.Question.Id} by={by}");
        s.Book.DropQuestion();
        Abort(s);
    }

    // ---- the path worker (AIPathWorker): every frame, in the member's scope
    internal static bool HasWork(World server, Entity player, float now)
    {
        var s = S;
        if (player == Entity.Null) return false;
        s.Server = server; s.Player = player;
        if (!Exploring && (AIGoals.Goal.IsReal || now - s.ExploreAt > NoGoalSeconds)) GoalGone(s, now);
        if (s.Downs != AIVitals.Downs)
        {
            bool first = s.Downs < 0; s.Downs = AIVitals.Downs;
            if (!first && s.Downs > 0) PushedOff(s, "down", now);
        }
        if (s.Book.Question != null && AITestControl.UpperOff) DropAsk(s, "upper-off");
        if (s.Req != null || s.Book.Question != null) Poll(s, now);
        if ((s.Book.Question != null || s.Result != null && s.Result.Look.HasMap) && now >= s.ZonesAt && Here(s))
        {
            s.ZonesAt = now + ZoneLookSeconds;
            var zones = AllZones(server, player); var me = Me(server, player);
            if (s.Book.Question != null && FarExploreRules.More(s.Result.Zones, zones)) { DropAsk(s, "dropped"); s.Due = true; }
            if (s.Book.Question == null && !s.Counting && s.Choice == null && !Good(s, me, zones, false)) s.Result.Look.Release();   // its blocks go back; the ends stay for the reports
        }
        if (s.Counting && (now >= s.CountUntil || s.Result.Look.OresDone)) Send(s, now);
        if (s.Dirs != null && now >= s.ToldAt && Here(s)) { s.ToldAt = now + ToldSeconds; s.Told = Facts(); }
        if (s.Due) { s.Due = false; if (now - s.WantAt <= WantSeconds) Advance(s, now); }
        if (now >= s.DeepAt && AsksOnTheWay(s)) { s.DeepAt = now + DeepLookSeconds; Advance(s, now); }
        return s.Look != null || s.Counting;
    }
    /// <summary>This member's slice of the background lane: up to allowMs of the search or of the ores' count; the ms it took.</summary>
    internal static double Work(double allowMs)
    {
        var s = S; float now = Time.realtimeSinceStartup;
        var sw = Stopwatch.StartNew();
        try
        {
            if (s.Look != null)
                using (AIFrameProf.S("far.search"))
                {
                    bool done = false;
                    while (!done && sw.Elapsed.TotalMilliseconds < allowMs) done = s.Look.Step(StepUnits);
                    if (done) LookDone(s, now, sw, allowMs); else LookSpent(s, sw.Elapsed.TotalMilliseconds, allowMs);
                }
            else if (s.Counting)
                using (AIFrameProf.S("far.ores"))
                {
                    var basePoint = BaseTile();
                    while (sw.Elapsed.TotalMilliseconds < allowMs && !s.Result.Look.OreStep(StepUnits, _ore, basePoint)) { }
                    s.OreMs += sw.Elapsed.TotalMilliseconds;
                }
        }
        catch (Exception e)
        {
            s.ErrorAt = now; s.Counting = false;
            s.Look?.Release(); s.Look = null; s.Next = null;
            AIPlayerSpikeMod.LogError($"far exploration: the search failed (paused {FarExploreRules.SearchErrorSeconds:F0} s)", e);
        }
        return sw.Elapsed.TotalMilliseconds;
    }

    // ---- the row, its check right before the start, the walk
    /// <summary>The build's row to the destination picked, else back to the one held.</summary>
    internal static void AddRow(World server, Entity player, List<AICandidate> rows, string runningKey)
    {
        if (!Exploring || !AIBrain.MoveScriptInCharge || AIBrain.DestApproachOn) return;
        var s = S; GoalLook(s);
        var d = s.Choice; var me = Me(server, player); List<int2> route = null;
        if (d != null) route = FarExploreRules.RouteFrom(d.Route, me, int.MaxValue);
        else if (s.Hold != null && s.Hold.Key != runningKey && s.Hold.Off == "" && (!GoalAngle.HasValue || GoalAngle == s.Hold.GoalAngle)) { d = s.Hold; route = Rejoin(d, me, AllZones(server, player)); }
        if (route == null || d.Key == runningKey) return;
        rows.Add(new AICandidate { kind = "farwalk", key = d.Key, tile = new int2(d.X, d.Y), farRoute = route, farRouteOnBoat = AIBoat.RouteModes(d.Modes, route), progress = true, targetLabel = $"먼 새 땅({FarExploreRules.DirWords[d.Dir]})" });
    }
    /// <summary>Whether the row can still be started. A mate that left for the same place meanwhile: another end of the same fan is picked instead.</summary>
    internal static string Stale(World server, Entity player, AICandidate c)
    {
        if (c.farRoute == null || c.farRoute.Count == 0) return "먼 길이 없음";
        var s = S; var d = s.Choice != null && s.Choice.Key == c.key ? s.Choice : null;
        if (d == null && s.Hold?.Key != c.key) return "먼 목적지를 다시 고르는 중";
        if (!AIBoat.KnownEnd(c)) { if (d != null) DropChoice(s, again: true); return "먼 목적지 칸이 지금 걸을 수 없는 곳"; }
        if (d == null || s.Result == null) return null;
        var zones = AllZones(server, player);
        if (Released(s, zones)) { DropChoice(s, again: true); return "잠시 뺐던 곳이 풀려 먼 목적지를 다시 찾음"; }
        if (d.By == "resume") return null;
        var mates = MateDests(); if (mates.Count == 0) return null;
        if (!Good(s, Me(server, player), zones, false)) return null;
        var basePoint = BaseTile();
        var other = FarExploreRules.Other(Settle(s, zones, Time.realtimeSinceStartup).Left, basePoint, d.Fan, new FarEnd(d.X, d.Y, d.Steps), Tiles(mates));
        var route = other.HasValue ? s.Result.Look.Route(other.Value.X, other.Value.Y) : null;
        if (route == null) return null;
        var o = other.Value; string mate = "";
        foreach (var m in mates) if (FarExploreRules.Dist(m.x, m.y, d.X, d.Y) <= FarExploreRules.PeerTiles) { mate = m.id; break; }
        Log($"FAR-REPICK {Who} from=({d.X},{d.Y}) to=({o.X},{o.Y}) mate={mate}");
        d.X = o.X; d.Y = o.Y; d.Steps = o.Steps; d.Route = route; d.Modes = s.Result.Look.RouteOnBoat; d.Dir = FarExploreRules.Dir(basePoint, o.X, o.Y); d.Angle = (int)Math.Round(FarExploreRules.Angle(basePoint, o.X, o.Y)) % 360;
        return "먼저 떠난 동료의 목적지와 겹쳐 같은 쪽의 다른 곳으로 바꿈";
    }
    /// <summary>A far row was picked: the new exits known now (the walk is not let go for them).</summary>
    internal static void Leaving(List<(int x, int y)> exits) { S.Exits = exits; }
    /// <summary>The walk starts (TunnelSkill.Start): the destination picked is held from here; one held before goes on.</summary>
    internal static bool WarpTarget(out int2 tile, out string key)
    {
        var d = S.Choice ?? S.Hold;
        tile = d == null ? default : new int2(d.X, d.Y);
        key = d?.Key;
        return d != null && d.Off == "";
    }

    internal static void HoldForWarp(string key)
    {
        Started(key);
        if (S.Hold?.Key == key) S.Hold.WarpInFlight = true;
    }

    internal static void EndWarp(string key)
    {
        if (S.Hold?.Key == key) S.Hold.WarpInFlight = false;
    }

    internal static void OnWarpArrived(World server, Entity player, float now)
    {
        var s = S;
        var h = s.Hold;
        if (h == null || !h.WarpInFlight) return;
        h.WarpInFlight = false;
        s.Counting = false;
        s.Result?.Look.Release(); s.Result = null;
        s.Look?.Release(); s.Look = null; s.Next = null;
        var me = Me(server, player);
        var zones = AllZones(server, player);
        if (!CanRejoinAfterWarp(server, player, h, me, zones))
        {
            h.ReplanAfterWarp = true;
            Begin(s, me, h.Level, zones, "back", forHold: true);
        }
    }

    internal static void Started(string key)
    {
        var s = S; var d = s.Choice;
        if (d == null || d.Key != key) return;
        s.Choice = null; s.Hold = d; s.Parked = null;
        d.Exits = s.Exits; d.Seen = AITravel.ObservedCount; d.GoalRev = AIGoals.GoalRevision;
        s.Book.LeftFor();
        if (d.Widened) s.Book.Note("widen", d.X, d.Y, Unix, d.Dir);
        s.Book.Note("pick", d.X, d.Y, Unix, d.Dir);
    }
    /// <summary>A skill ended (AIBrain.MoveScriptEnded): the far walk's end decides what becomes of its destination.</summary>
    internal static void WalkEnded(AISkill skill, float now)
    {
        if (!(skill is TunnelSkill t) || !t.IsFarWalk) return;
        var s = S;
        if (Here(s))
        {
            int downIn = 0, zoneIn = 0; var zones = AllZones(s.Server, s.Player);
            if (s.Hold != null && s.Hold.Level >= 1) zones.RemoveAll(z => z.Kind == FarZoneKind.Block);
            foreach (var w in t.FarWalked)
            {
                bool down = false, zone = false;
                foreach (var z in zones) if (FarExploreRules.Dist(w.x, w.y, z.X, z.Y) <= z.R) { if (z.Kind == FarZoneKind.Down) down = true; else zone = true; }
                if (down) downIn++;
                if (zone) zoneIn++;
            }
            Log($"FAR-WALK end {Who} tiles={t.FarWalked.Count} downIn={downIn} zoneIn={zoneIn} status={t.Status}");
        }
        if (s.Hold == null || s.Hold.Key != t.Key) return;
        if (t.Status == SkillStatus.Done) LetGo(s, "arrived", now);
        else if (t.Status == SkillStatus.Failed && t.End != SkillEnd.Down && !AIDetonateRules.HeldByBlast(1, t.Key, AIDetonate.BlastBlockAt, now)) LetGo(s, "failed", now, t);
    }

    // ---- letting the held destination go
    private static void LetGo(State s, string why, float now, TunnelSkill walk = null, bool unreached = false)
    {
        var h = s.Hold; if (h == null) return;
        int left = Here(s) ? walk != null ? walk.FarLeft : StepsLeft(s, h) : -1, seen = AITravel.ObservedCount - h.Seen;
        Log($"FAR-HOLD off {Who} to=({h.X},{h.Y}) why={why} left={left} seen={seen}");
        if (why == "arrived")
        {
            s.Book.Note("arrived", h.X, h.Y, Unix, h.Dir);
            if (h.GoalAngle.HasValue && h.GoalAngle == s.Book.LegAngle) s.Book.LegArrived = true;
            if (IsEnd(h.X, h.Y)) NoteDarkEnd(h, now);
        }
        else if (why == "new-exit") { s.Parked = h; s.ParkedSeen = AITravel.ObservedCount; }
        else if (!unreached && (why == "failed" || why == "stall"))
        {
            (int x, int y)? body = null;
            if (Here(s)) { var me = Me(s.Server, s.Player); body = (me.x, me.y); }
            var way = walk != null ? walk.FarRouteLeft() : body.HasValue ? FarExploreRules.RouteFrom(h.Route, new int2(body.Value.x, body.Value.y), int.MaxValue) : null;
            var at = FarExploreRules.BlockedTile(way, (x, y) => AITravel.KnownWalkable(new int2(x, y)), body, out bool fromRoute);
            if (at.HasValue) { Block(s, at.Value.x, at.Value.y, h.Dir, fromRoute ? "route" : "body", now); s.Book.Note("blocked", at.Value.x, at.Value.y, Unix, h.Dir); }
            s.Book.Spoiled(h.Dir); s.Book.Ask(FarWhy.Blocked);
        }
        s.Hold = null;
    }
    private static void Block(State s, int x, int y, int dir, string from, float now)
        => SayBlock(FarExploreRules.AddBlock(s.Book.Blocks, x, y, dir, false, now, Unix, AIWayLayer.Memory.Of()?.Pushed(now)), x, y, dir, from, now);
    private static void SayBlock(FarBlock b, int x, int y, int dir, string from, float now)
        => Log($"FAR-BLOCK {Who} at=({x},{y}) {(b == null ? "none (in the main base)" : $"x={b.Mult} r={b.R} s={b.Until - now:F0}")} heading={dir * 45} from={from}");
    // walked to and still an end: what is unseen beside it does not come into view from there
    private static void NoteDarkEnd(FarDest h, float now)
    {
        var mem = AIWayLayer.Memory.Of(); if (mem == null) return;
        var me = AIWayLayer.Memory.NowFor((h.X, h.Y), 0, now);
        mem.Note(WayPlace.Tile(h.X, h.Y, 0f, false, h.Key), WayReason.DarkEnd, "", WayRing.Of(me, new[] { (h.X, h.Y) }, mem.P.SideRing, true), WayNotes.ActExplore, "먼 새 땅 끝에 닿았으나 더 보이지 않음", now, me.Unix);
    }
    // run away from a fight, pushed back outside one, or down: held or picked, it goes with the direction chosen for it, and that is asked anew
    // at: where the flight started (null: the last down's place, else the body's); one inside the main base is not kept
    private static void PushedOff(State s, string why, float now, (int x, int y)? at = null)
    {
        var h = s.Hold; bool any = h != null || s.Choice != null || s.Book.Question != null || s.Counting || s.Book.ByProgram || s.Book.Waiting(now) >= 0;
        if (!any) return;
        DropAsk(s, "dropped"); s.Choice = null; s.Book.Undo();
        s.Book.Ask(why == "down" ? FarWhy.Down : FarWhy.Fled);
        if (h == null) return;
        LetGo(s, why, now);
        if (why == "down") { var last = AIVitals.RecentDownEntries(1); if (last.Count > 0 && last[0].HasSpot) at = ((int)Math.Round(last[0].X), (int)Math.Round(last[0].Z)); }
        if (!at.HasValue && Here(s)) { var me = Me(s.Server, s.Player); at = (me.x, me.y); }
        if (at.HasValue && !AIWayLayer.Memory.InBase(at.Value.x, at.Value.y)) s.Book.Note(why, at.Value.x, at.Value.y, Unix, h.Dir);
        s.Book.Spoiled(h.Dir);
    }
    /// <summary>The combat script released the member after a flight.</summary>
    internal static void NoteFled(in CombatReleased r)
    {
        if (!r.Fled || r.Why == CombatReleaseWhy.Down || r.FlightKind == CombatFleeCause.RespawnEvacuate) return;
        var a = AIAgent.ById(r.Member); if (a == null) return;
        using (AIAgent.Enter(a)) PushedOff(S, "fled", Time.realtimeSinceStartup, ((int)Math.Round(r.FlightX), (int)Math.Round(r.FlightY)));
    }
    /// <summary>The move rules' retreat outside a fight starts (AIBrain.Switch): with a destination held, where the body stands is gone round for a while.</summary>
    internal static void NoteRetreat(World server, Entity player, float now)
    {
        var s = S; s.Server = server; s.Player = player;
        int dir = s.Hold?.Dir ?? -1;
        PushedOff(s, "fled", now);
        if (dir < 0) return;
        var me = Me(server, player);
        var way = AIWayLayer.Memory.Of(); if (way == null) return;
        SayBlock(way.NotePushed(me.x, me.y, dir, s.Book.Blocks, now, Unix), me.x, me.y, dir, "r1", now);
    }
    private static void GoalGone(State s, float now)
    {
        if (s.Counting || s.Book.Question != null) DropAsk(s, "dropped");
        s.Book.GoalGone();
        LetGo(s, "goal", now);
        s.Choice = null; s.Parked = null; s.WantAt = -99f;
        // the walk may outlive its destination; asked once: closing a door it passed, it ends by itself, and a detonation is waited for
        if (Walk != null && Here(s) && !AIBody.TailRunning && !AIDetonate.Locked) AIBody.Stop(s.Server, s.Player, now, "탐험이 아닌 목표로 바뀌어 먼 새 땅으로 걷던 것을 멈춤");
    }

    // ---- the deep thought's angle (every reply of the bridge that has a "deep")
    internal static void TakeDeep(DeepReply deep)
    {
        if (deep == null) return;
        var s = S; int? was = s.Book.DeepAngle; int asked = s.Book.Question?.Id ?? 0;
        bool standing = asked > 0 || s.Counting || s.Choice != null;
        if (!s.Book.TakeDeep(deep.Angle)) return;
        Log($"FAR-ANGLE {Who} {(was.HasValue ? was.Value.ToString() : "-")} -> {(deep.Angle.HasValue ? deep.Angle.Value.ToString() : "-")} at={deep.AngleAt}");
        if (GoalAngle.HasValue) return;   // the goal's own direction is before it
        if (asked > 0) Log($"FAR-ASK none {Who} id={asked} by=dropped");
        Abort(s); s.Counting = false; DropChoice(s);
        if (deep.Angle.HasValue && (standing || s.Hold != null)) s.Book.Ask(FarWhy.Deep);
    }

    // ---- what is told
    /// <summary>The move rules have not come to 'nothing left to explore', near or far: it is not told yet.</summary>
    internal static bool Open => Exploring && AIBrain.MoveScriptGoal && !AIBrain.DestApproachOn && !AIBrain.MoveScriptNothing;

    /// <summary>'Nothing' is being looked at again as the map changed.</summary>
    internal static bool Relooking => S.Look != null && S.Next.Quiet;

    internal static FarWalkFact WalkFact()
    {
        var walk = Walk; var h = S.Hold;
        return walk == null || h == null || walk.Key != h.Key ? null : new FarWalkFact(h.X, h.Y, h.Angle, walk.FarLeft);
    }
    /// <summary>The far exploration's side value for the bridge, at most ToldSeconds old; null: it never looked. A report only reads it.</summary>
    internal static FarFacts Told => S.Told;
    private static FarFacts Facts()
    {
        var s = S;
        if (s.Dirs == null) return null;
        var b = Base(); var basePoint = (b.x, b.y);
        float now = Time.realtimeSinceStartup; FarExploreRules.Forget(s.Book.Blocks, now);
        var f = new FarFacts { BaseMain = b.main, Base = basePoint, At = s.DirsUnix, From = s.DirsFrom, Dirs = s.Dirs, Exp = FarExploreRules.Experience(basePoint, DownSpots(), Blocks(s, now)), Events = FarExploreRules.Told(s.Book.Events, (x, y) => AIWayLayer.Memory.InBase(x, y)) };
        foreach (var a in AIAgent.All)
        {
            if (ReferenceEquals(a, AIAgent.Cur) || !AIPlayerSpikeMod.IsJoined(a)) continue;
            var h = HoldOf(a);
            f.Mates.Add(new FarMate { Id = a.Id, Angle = a.Peek<State>(AISlot.FarExplore)?.Book.DeepAngle, To = h != null ? (h.X, h.Y) : ((int x, int y)?)null });
        }
        return f;
    }
}
