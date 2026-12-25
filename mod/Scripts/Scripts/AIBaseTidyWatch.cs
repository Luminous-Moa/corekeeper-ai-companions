// AIBaseTidyWatch — the game side of a base design move whose object leaves its tile before it is struck (the rules are Core's:
// AIBasePlanMoveWatch, AIBasePlanMove.Gone · HandOver · ChestWait · MemberWait). One state a world, read on the server.
//   Watch(server, rec)     AIBasePlan.Frame's look once a second (this base point, baseplan-move on; before the members' ticks): each
//                          watched move's tile looked at (a sure load: the immediate circle and the enable circle held 3 s, AIBaseStockReader; the
//                          placed objects in one query); gone → the counts then; an ok move gone → a member that picked it up near gets it
//                          (carry, a line), a main base chest that gained it → a 30 min wait (a line), the host → lost (a line); a chest wait
//                          → the member in the base that took it out gets it; a member wait → that member gets it once in; a carrier down
//                          → grave. Nothing to watch: no query
//   Settle(…)              AIBaseTidyRun / BaseMoveSkill when a move's object is not on its tile (before the claim, at the check, after the
//                          walk, at a seek's start): the counts, the bags, a drop round the tile read now, AIBasePlanMove.Gone, then done
//                          as it says
//   CarrierDown(member, t) the member went down: each move it carries → grave at t (a line); AICombat.Down, BaseMoveSkill.Cleanup, Watch
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIBaseTidyWatch
{
    static readonly Dictionary<string, MoveWatch> _watch = new Dictionary<string, MoveWatch>(StringComparer.Ordinal);   // record and move (Key) → its watch
    static readonly Dictionary<string, GoneCount> _wait = new Dictionary<string, GoneCount>(StringComparer.Ordinal);    // a chest wait (Key) → the members' counts when it began
    static string _world;
    static readonly HashSet<string> _handed = new HashSet<string>(StringComparer.Ordinal);   // members handed a move since their last save
    static (string key, int frame) _settled;                                                    // the move judged a seek this frame (its skill starts the walk)
    static long NowMs => (long)(Time.realtimeSinceStartup * 1000.0);

    public enum Settled { Done, Seek, NotNow }

    // ------------------------------------------------------------------ what one look reads

    sealed class Body { public string Name = ""; public float3 Pos; public bool InBase; public Dictionary<ObjectID, int> Bag; }
    sealed class Chest { public string Key = ""; public int2 Tile; public Dictionary<ObjectID, int> Items; }
    sealed class Seen
    {
        public readonly List<Body> Members = new List<Body>();
        public Body Host;
        List<Chest> _chests;
        public Body Member(string name) => Members.Find(b => b.Name == name);
        public List<Chest> Chests(World server) => _chests ?? (_chests = MainChests(server));
    }

    static Seen Read(World server)
    {
        var s = new Seen();
        var em = server.EntityManager;
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            var p = AIPlayerSpikeMod.ServerPlayerOf(a);
            if (p == Entity.Null || !em.Exists(p) || !em.HasComponent<LocalTransform>(p)) continue;
            s.Members.Add(BodyOf(server, p, a.Name));
        }
        try { var h = AIBody.HostEntity(server); if (h != Entity.Null) s.Host = BodyOf(server, h, ""); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move watch host read failed (not read)", e); }
        return s;
    }
    static Body BodyOf(World server, Entity p, string name)
    {
        var pos = server.EntityManager.GetComponentData<LocalTransform>(p).Position;
        return new Body { Name = name, Pos = pos, InBase = AIBasePlanPlace.InMain(AIBody.TileOf(pos)), Bag = AIBody.InventoryCounts(server, p) };
    }
    static List<Chest> MainChests(World server)
    {
        var l = new List<Chest>();
        var em = server.EntityManager;
        foreach (var e in AIBaseStockReader.ChestEntities(server))
        {
            var t = AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position);
            if (!AIBasePlanPlace.InMain(t)) continue;
            var v = AIBase.View(server, e, float3.zero);
            if (v == null) continue;
            l.Add(new Chest { Key = $"{t.x},{t.y}", Tile = t, Items = v.items });
        }
        return l;
    }

    static int CountOf(Dictionary<ObjectID, int> bag, string item) => bag != null && Enum.TryParse(item, out ObjectID id) && bag.TryGetValue(id, out int n) ? n : 0;
    static bool Near(BasePlanMove m, Body b) => b != null && (b.InBase || AIBasePlanMove.NearTile(m, b.Pos.x, b.Pos.z));

    // the counts of m's item now: each member's own (less the other moves' share), each main base chest, the host
    static GoneCount Count(World server, BasePlanRecord rec, BasePlanMove m, Seen s, bool chests)
    {
        var g = new GoneCount();
        foreach (var b in s.Members) g.Bags[b.Name] = AIBasePlanMove.Own(rec, m, b.Name, CountOf(b.Bag, m.Item));
        if (chests) foreach (var c in s.Chests(server)) g.Chests[c.Key] = CountOf(c.Items, m.Item);
        g.Host = s.Host != null ? CountOf(s.Host.Bag, m.Item) : -1;
        return g;
    }
    static List<MoveHolder> Holders(BasePlanMove m, Seen s, bool inBaseOnly)
    {
        var l = new List<MoveHolder>();
        foreach (var b in s.Members) l.Add(new MoveHolder { Member = b.Name, N = CountOf(b.Bag, m.Item), Near = inBaseOnly ? b.InBase : Near(m, b) });
        return l;
    }
    // the speaker of a line about m nobody's own: the member in the main base nearest its tile, else any member in the world
    static string Speaker(BasePlanMove m, Seen s)
    {
        Body best = null; float bd = float.MaxValue;
        foreach (var b in s.Members)
        {
            if (!b.InBase) continue;
            float d = math.distance(b.Pos.xz, new float2(m.EntX, m.EntY));
            if (d < bd) { bd = d; best = b; }
        }
        return best?.Name ?? (s.Members.Count > 0 ? s.Members[0].Name : null);
    }

    static void Say(string member, string line)
    {
        try
        {
            AIAgent who = null;
            foreach (var a in AIAgent.All) if (a.Name == member) { who = a; break; }
            AIPlanner.SayFor(who ?? AIAgent.Cur, line);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: move notice failed", e); }
    }

    // ------------------------------------------------------------------ the look once a second

    public static void Watch(World server, BasePlanRecord rec)
    {
        using (AIFrameProf.S("baseplan.movewatch")) Look(server, rec);
    }

    // a move's state here is keyed by its record and id (another record may number its moves from m1 again)
    static string Key(BasePlanRecord rec, BasePlanMove m) => (rec?.BaseId ?? "") + "|" + (m?.Id ?? "");
    const long CountEveryMs = 2000;   // the counts of a gone move nobody took and of the waits are read again no sooner than this
    static long _countAt;

    static void Look(World server, BasePlanRecord rec)
    {
        if (server == null || rec == null || !AIBasePlan.MoveOn) return;
        string world = AIPlayerSpikeMod.WorldId;
        if (world != _world) { _world = world; _watch.Clear(); _wait.Clear(); _handed.Clear(); AIBaseStockReader.MoveHoldClear(); }
        Forget(rec);
        var look = new List<BasePlanMove>(); bool gone = false, wait = false, carry = false;
        foreach (var m in rec.Moves)
        {
            if (AIBasePlanMove.Watched(m))
            {
                if (!_watch.TryGetValue(Key(rec, m), out var w) || !w.Gone && !w.Missed) look.Add(m);
                else if (w.Gone && (m.State == BasePlanMove.Ok || m.State == BasePlanMove.OkKept)) gone = true;
            }
            else if (AIBasePlanMove.Waiting(m)) wait = true;
            else if (m.State == BasePlanMove.Carry) carry = true;
        }
        if (look.Count == 0 && !gone && !wait && !carry) return;
        long unix = AIBasePlan.Unix, now = NowMs;
        if (carry) Downs(server, rec);
        var fresh = new List<BasePlanMove>(); var first = new List<BasePlanMove>();
        if (look.Count > 0)
        {
            var sure = AIBaseStockReader.SureTiles(server);
            var loaded = new Dictionary<BasePlanMove, bool>();
            var tiles = new HashSet<int2>();
            foreach (var m in look)
            {
                bool l = AIBaseStockReader.MoveHeld("move:" + Key(rec, m), sure(m.EntX, m.EntY), now);
                loaded[m] = l;
                if (l) tiles.Add(new int2(m.EntX, m.EntY));
            }
            var placed = tiles.Count > 0 ? AIEdge.PlacedOn(server, tiles) : null;
            foreach (var m in look)
            {
                string k = Key(rec, m);
                if (!_watch.TryGetValue(k, out var w)) _watch[k] = w = new MoveWatch();
                string there = placed != null && placed.TryGetValue(new int2(m.EntX, m.EntY), out var pe) ? pe.id.ToString() : "";
                if (AIBasePlanMove.WatchLook(w, m.Item, loaded[m], there, now)) fresh.Add(m);
                else if (AIBasePlanMove.FirstEmpty(w)) first.Add(m);
                else if (w.Missed) AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} watch: empty at ({m.EntX},{m.EntY}) after a look not sure — not seen go (the bags decide at the claim)");
            }
        }
        bool due = now - _countAt >= CountEveryMs || now < _countAt;
        if (fresh.Count == 0 && first.Count == 0 && !(due && (gone || wait))) return;
        _countAt = now;
        var s = Read(server);
        foreach (var m in first) _watch[Key(rec, m)].Early = Count(server, rec, m, s, true);
        foreach (var m in fresh)
        {
            var w = _watch[Key(rec, m)];
            var nowC = Count(server, rec, m, s, true);
            AIBasePlanMove.Confirm(rec, m, w, nowC, Holders(m, s, false), n => Near(m, s.Member(n)), Near(m, s.Host));
            var b = w.Base;
            AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} watch: gone from ({m.EntX},{m.EntY}) — bags {{{Words(b.Bags)}}} chests {{{Words(b.Chests)}}} host {b.Host}{(w.Holder != "" ? " holder " + w.Holder : "")}");
        }
        foreach (var m in new List<BasePlanMove>(rec.Moves))
        {
            if ((m.State == BasePlanMove.Ok || m.State == BasePlanMove.OkKept) && _watch.TryGetValue(Key(rec, m), out var w) && w.Gone && w.Base != null)
            {
                var (act, who) = AIBasePlanMove.SeenGain(rec, m, w, Count(server, rec, m, s, true), Holders(m, s, false), n => Near(m, s.Member(n)), Near(m, s.Host));
                if (act == GainAct.None) continue;
                var gact = act == GainAct.Member ? AIBasePlanMove.GoneAct.Hand : act == GainAct.Chest ? AIBasePlanMove.GoneAct.ChestWait : AIBasePlanMove.GoneAct.Host;
                Apply(server, rec, m, gact, who, Speaker(m, s), "", unix, s);
            }
            else if (AIBasePlanMove.ChestOf(m, out int cx, out int cy)) ChestLook(rec, m, cx, cy, s, unix);
            else if (AIBasePlanMove.WaitMember(m) != "") MemberLook(rec, m, s, unix);
        }
    }

    static string Words(Dictionary<string, int> d)
    {
        var l = new List<string>();
        foreach (var kv in d) l.Add(kv.Key + ":" + kv.Value);
        return string.Join(" ", l);
    }

    // a watch kept while its move may still use it (open, doing, paused); a chest wait's counts while it waits; another record's dropped
    static void Forget(BasePlanRecord rec)
    {
        var drop = new List<string>();
        foreach (var k in _watch.Keys) { var m = rec.Moves.Find(x => Key(rec, x) == k); if (m == null || m.Ended || m.State == BasePlanMove.Carry || m.State == BasePlanMove.Grave) drop.Add(k); }
        foreach (var k in drop) { _watch.Remove(k); AIBaseStockReader.MoveHeld("move:" + k, false, 0); }
        drop.Clear();
        foreach (var k in _wait.Keys) { var m = rec.Moves.Find(x => Key(rec, x) == k); if (!AIBasePlanMove.ChestOf(m, out _, out _)) drop.Add(k); }
        foreach (var k in drop) _wait.Remove(k);
    }

    /// <summary>The move's object stands on its tile again at its check: its watch starts over.</summary>
    internal static void StandsAgain(BasePlanRecord rec, BasePlanMove m)
    {
        string k = Key(rec, m);
        if (_watch.TryGetValue(k, out var w) && (w.Gone || w.Missed)) _watch.Remove(k);
    }

    static void ChestLook(BasePlanRecord rec, BasePlanMove m, int x, int y, Seen s, long unix)
    {
        _wait.TryGetValue(Key(rec, m), out var b);
        var now = new GoneCount();
        foreach (var mb in s.Members) now.Bags[mb.Name] = AIBasePlanMove.Own(rec, m, mb.Name, CountOf(mb.Bag, m.Item));
        string who = AIBasePlanMove.ChestTaken(rec, m, b, now, n => s.Member(n)?.InBase == true, Holders(m, s, true));
        if (who == "") return;
        int bag = CountOf(s.Member(who)?.Bag, m.Item);
        AIBasePlanMove.HandOver(m, who, AIBasePlanMove.HandBag0(bag, AIBasePlanMove.Reserved(rec, m.Item, who, m)), unix);
        _wait.Remove(Key(rec, m));
        AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} taken out of the chest ({x},{y}) by {who} → carry (bag0 {m.Bag0})");
        Say(who, AIBasePlanAsk.TakenText(m.Item)); _handed.Add(who);
    }

    static void MemberLook(BasePlanRecord rec, BasePlanMove m, Seen s, long unix)
    {
        string x = AIBasePlanMove.WaitMember(m);
        var b = s.Member(x);
        var h = b == null ? null : new MoveHolder { Member = x, N = CountOf(b.Bag, m.Item), Near = Near(m, b) };
        switch (AIBasePlanMove.MemberWaitNow(rec, m, h))
        {
            case AIBasePlanMove.MemberWaitAct.Hand:
                AIBaseTidyRun.Off(m);
                AIBasePlanMove.HandOver(m, x, AIBasePlanMove.HandBag0(h.N, AIBasePlanMove.Reserved(rec, m.Item, x, m)), unix);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} {x} came in with it → carry (bag0 {m.Bag0})");
                Say(x, AIBasePlanAsk.HandText(m.Item, m.Phase == "restore")); _handed.Add(x);
                break;
            case AIBasePlanMove.MemberWaitAct.Back:
                AIBasePlanMove.WaitBack(m, unix);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} {x} {(b == null ? "is not in the world" : "holds it no more")} → ok");
                break;
        }
    }

    // a carrier down while the move skill did not run (a fight, another skill): its moves to the grave
    static void Downs(World server, BasePlanRecord rec)
    {
        var em = server.EntityManager;
        var down = new List<(string member, int2 tile)>();
        foreach (var m in rec.Moves)
        {
            if (m.State != BasePlanMove.Carry || m.Carrier == "" || down.Exists(d => d.member == m.Carrier)) continue;
            foreach (var a in AIAgent.All)
            {
                if (a.Name != m.Carrier || !AIPlayerSpikeMod.IsJoined(a)) continue;
                var p = AIPlayerSpikeMod.ServerPlayerOf(a);
                if (p == Entity.Null || !em.Exists(p) || !em.HasComponent<HealthCD>(p) || em.GetComponentData<HealthCD>(p).health > 0) break;
                down.Add((a.Name, AIBody.TileOf(em.GetComponentData<LocalTransform>(p).Position)));
                break;
            }
        }
        foreach (var d in down) CarrierDown(d.member, d.tile);
    }

    // ------------------------------------------------------------------ not on its tile: judged and done

    /// <summary>The move's object is not on its tile (s: the tile read now). me: the member asking (it says the lines nobody else owns).
    /// Seek: the move is doing / seek for me — the caller walks.</summary>
    internal static Settled Settle(World server, BasePlanRecord rec, BasePlanMove m, MoveSight s, string me, long unix)
    {
        if (s != null && s.EntSeen && s.ItemThere != m.Item) return Apply(server, rec, m, AIBasePlanMove.GoneAct.Other, s.ItemThere, me, s.ItemThere, unix, null);
        var seen = Read(server);
        _watch.TryGetValue(Key(rec, m), out var w);
        bool watched = w != null && w.Gone && w.Base != null;
        var now = watched ? Count(server, rec, m, seen, true) : null;
        bool ground = GroundAt(server, m, out _);
        var (act, who) = AIBasePlanMove.Gone(rec, m, s, w, now, Holders(m, seen, false), ground, me, n => Near(m, seen.Member(n)), Near(m, seen.Host));
        AIPlayerSpikeMod.Log($"BASEPLAN move {m.Id} not on its tile ({(watched ? "seen go" : w != null && w.Missed ? "missed" : "not seen go")}{(ground ? ", a drop round it" : "")}) → {act}{(who != "" ? " " + who : "")}");
        return Apply(server, rec, m, act, who, me, "", unix, seen);
    }

    /// <summary>A search's finding done as the watch does it: Hand (who picked it up) or ChestWait (who: the chest "x,y").</summary>
    internal static Settled Apply(World server, BasePlanRecord rec, BasePlanMove m, AIBasePlanMove.GoneAct act, string who, string speaker, long unix)
        => Apply(server, rec, m, act, who, speaker, "", unix, null);

    /// <summary>What Gone (or the watch's Gain, or a search) said, done: an ok move claimed first (by its new carrier, else the speaker).</summary>
    static Settled Apply(World server, BasePlanRecord rec, BasePlanMove m, AIBasePlanMove.GoneAct act, string who, string speaker, string other, long unix, Seen s)
    {
        if (act == AIBasePlanMove.GoneAct.Other)
        {
            AIBasePlanMove.Failed(rec, m, $"object changed: id {m.Item}≠{other}", unix);
            AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} another object ({other}) on its tile → failed");
            Say(speaker, AIBasePlanAsk.OtherText(m.Item, m.EntX, m.EntY, other));
            return Settled.Done;
        }
        bool byWho = act == AIBasePlanMove.GoneAct.Hand || act == AIBasePlanMove.GoneAct.Away;
        if (!byWho && string.IsNullOrEmpty(speaker)) return Settled.NotNow;
        if (m.State == BasePlanMove.Ok || m.State == BasePlanMove.OkKept)
        {
            string why = AIBasePlanMove.Claim(m, byWho ? who : speaker, unix);
            if (why != "") { AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} not claimed: {why}"); return Settled.NotNow; }
        }
        switch (act)
        {
            case AIBasePlanMove.GoneAct.Hand:
            {
                s = s ?? Read(server);
                int bag = CountOf(s.Member(who)?.Bag, m.Item);
                AIBaseTidyRun.Off(m);
                AIBasePlanMove.HandOver(m, who, AIBasePlanMove.HandBag0(bag, AIBasePlanMove.Reserved(rec, m.Item, who, m)), unix);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} picked up by {who} → carry (bag0 {m.Bag0})");
                Say(who, AIBasePlanAsk.HandText(m.Item, m.Phase == "restore")); _handed.Add(who);
                return Settled.Done;
            }
            case AIBasePlanMove.GoneAct.Away:
                AIBasePlanMove.MemberWait(m, who, unix);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} {who} holds it outside the base → waits for {who} to come in");
                return Settled.Done;
            case AIBasePlanMove.GoneAct.ChestWait:
            {
                var p = (who ?? "").Split(',');
                if (p.Length != 2 || !int.TryParse(p[0], out int x) || !int.TryParse(p[1], out int y)) return Settled.NotNow;
                s = s ?? Read(server);
                AIBaseTidyRun.Off(m);
                AIBasePlanMove.ChestWait(m, x, y, unix);
                var b = new GoneCount();
                foreach (var mb in s.Members) b.Bags[mb.Name] = AIBasePlanMove.Own(rec, m, mb.Name, CountOf(mb.Bag, m.Item));
                _wait[Key(rec, m)] = b;
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} in the main base chest ({x},{y}) → paused 30 min for a take (bags {{{Words(b.Bags)}}})");
                Say(speaker, AIBasePlanAsk.ChestWaitText(m.Item, x, y));
                return Settled.Done;
            }
            case AIBasePlanMove.GoneAct.Host:
                AIBasePlanMove.Lost(rec, m, unix);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} picked up by the host → lost");
                Say(speaker, AIBasePlanAsk.HostText(m.Item));
                return Settled.Done;
            default:
                m.Phase = "seek"; _settled = (Key(rec, m), Time.frameCount);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} seek {speaker}{(act == AIBasePlanMove.GoneAct.Ground ? " (a drop round its tile)" : "")}");
                return Settled.Seek;
        }
    }

    /// <summary>The move was judged a seek this very frame (before its skill started): the skill walks without judging again.</summary>
    internal static bool JustSettled(BasePlanRecord rec, BasePlanMove m)
    {
        bool now = _settled.key == Key(rec, m) && _settled.frame == Time.frameCount;
        if (now) _settled = (null, -1);
        return now;
    }

    /// <summary>The member's own tick (AIBaseTidyRun.Owns): a move handed to it since its last save — the character saved now (as after a
    /// pick-up), once.</summary>
    internal static void SaveHanded(World server, Entity player, string me)
    {
        if (string.IsNullOrEmpty(me) || !_handed.Remove(me)) return;
        try { AICharacterStore.SaveFromServer(server, player, "basemove handed"); AIPlayerSpikeMod.Log($"BASEPLAN move handed to {me}: carry save ok"); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: character save failed", e); }
    }

    /// <summary>The nearest dropped item of the move's item within GroundTiles of its tile, read on the server (any member's view).</summary>
    internal static bool GroundAt(World server, BasePlanMove m, out float3 at)
    {
        at = default;
        if (!Enum.TryParse(m.Item, out ObjectID id)) return false;
        var em = server.EntityManager; float best = float.MaxValue; bool found = false;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PickUpItemCD>(), ComponentType.ReadOnly<ContainedObjectsBuffer>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIBasePlanMove.InGroundTiles(m, p.x, p.z)) continue;
                var b = em.GetBuffer<ContainedObjectsBuffer>(e, true);
                if (b.Length == 0 || b[0].objectID != id) continue;
                if (em.GetComponentData<PickUpItemCD>(e).state == PickUpItemState.HasBeenPickedUp) continue;
                float d = math.distance(p.xz, new float2(m.EntX, m.EntY));
                if (d < best) { best = d; at = p; found = true; }
            }
        return found;
    }

    /// <summary>Each member's own count of the move's item now (the search's 'before').</summary>
    internal static Dictionary<string, int> MemberCounts(World server, BasePlanRecord rec, BasePlanMove m)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var b in Read(server).Members) d[b.Name] = AIBasePlanMove.Own(rec, m, b.Name, CountOf(b.Bag, m.Item));
        return d;
    }
    /// <summary>One member's bag count of item.</summary>
    internal static int BagOf(World server, string member, string item) => CountOf(Read(server).Member(member)?.Bag, item);
    /// <summary>A chest key "x,y" as a tile ((0,0) when it is not one).</summary>
    internal static int2 KeyTile(string key)
    {
        var p = (key ?? "").Split(',');
        return p.Length == 2 && int.TryParse(p[0], out int x) && int.TryParse(p[1], out int y) ? new int2(x, y) : default;
    }
    /// <summary>Each main base chest's count of item ("x,y" → count), read on the server.</summary>
    internal static Dictionary<string, int> ChestCounts(World server, string item)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in MainChests(server)) d[c.Key] = CountOf(c.Items, item);
        return d;
    }
    /// <summary>A seek's chest counts to compare with: the watch saw it go — its counts then (a chest seen later: its first count);
    /// not seen — none, each chest's 'before' is fallback (SeekChestsBefore).</summary>
    internal static Dictionary<string, int> SeekChests(BasePlanRecord rec, BasePlanMove m, out int fallback)
    {
        if (_watch.TryGetValue(Key(rec, m), out var w) && w.Gone && w.Base != null) { fallback = -1; return new Dictionary<string, int>(w.Base.Chests, StringComparer.Ordinal); }
        fallback = AIBasePlanMove.SeekChestsBefore(m.Item);
        return new Dictionary<string, int>(StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------ down with it

    /// <summary>member went down at tile: each move it carries → grave there (its phase kept: back in the bag it goes on), one line. A move
    /// in a grave already is left (the same down told once).</summary>
    public static void CarrierDown(string member, int2 tile)
    {
        if (string.IsNullOrEmpty(member)) return;
        try
        {
            var rec = AIBasePlan.MoveRecordAny(); if (rec == null) return;
            long unix = AIBasePlan.Unix;
            foreach (var m in rec.Moves.FindAll(x => x.State == BasePlanMove.Carry && x.Carrier == member))
            {
                AIBasePlanMove.Graved(m, tile.x, tile.y, unix);
                AIBasePlan.MoveChanged($"BASEPLAN move {m.Id} carrier {member} down → grave ({tile.x},{tile.y}) {m.Phase}");
                Say(member, AIBasePlanAsk.GraveText(m.Item, tile.x, tile.y, m.Phase == "restore"));
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: grave note failed", e); }
    }
}
