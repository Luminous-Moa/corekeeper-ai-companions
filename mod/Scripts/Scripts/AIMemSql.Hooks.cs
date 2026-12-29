using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIMemSql
{
    // ------------------------------------------------------------------ observation tick (AIMemory.Observe)

    public static void BeginObserve()
    {
        var m = Cur; if (m == null) return;
        if (m.snapMemory || m.snapAvoid || m.snapTravel) TrySnapshot(m);   // B6 W12: a part of the attach snapshot waiting for its state, before this tick's batch
        if (m.observing) m.feed.End();   // a tick cut by an exception: what it had is posted, the next starts clean
        m.feed.Begin("observe");
        m.observing = true;
    }

    public static void EndObserve(long unix)
    {
        var m = Cur; if (m == null || !m.observing) return;
        try { FlushCells(m, unix); }
        finally { m.newSeen.Clear(); m.observing = false; m.feed.End(); }
    }

    // a tile new to this member's travel map (the tiles the map held at the attach are the snapshot's cells sync)
    public static void Cell(int cx, int cy)
    {
        var m = Cur; if (m == null) return;
        m.newSeen.Add(cx); m.newSeen.Add(cy);
    }

    private static void FlushCells(Member m, long unix)
    {
        if (m == null || m.newSeen.Count == 0) return;
        if (ReferenceEquals(m, Cur) && (m.snapMemory || m.snapAvoid || m.snapTravel)) TrySnapshot(m);
        bool own = !m.observing;
        if (own) m.feed.Begin("cells");
        try { m.feed.Cells("seen", m.newSeen, unix, 1); }
        finally { m.newSeen.Clear(); if (own) m.feed.End(); }
    }

    public static void FlushCells(long unix) => FlushCells(Cur, unix);

    private static readonly Func<int, string> KindName = id => ((ObjectID)id).ToString();

    // kinds in view (seen) and in the bag / hand (held and seen), first time in this play for the database
    public static void Known(AIObservation o, Dictionary<ObjectID, int> bag, long unix)
    {
        var m = Cur; if (m == null || o == null) return;
        // B13 live G2: a kind in the hand / bag is held AND seen, as AIKnowledge.Note's Held(id) calls Seen(id) for known.json
        // (Core AIMemFeed.KnownTick keeps that rule, core-tests MDB-K2)
        var vi = new List<int>(); var hi = new List<int>();
        foreach (var x in o.objects) vi.Add((int)x.id);
        foreach (var x in o.enemies) vi.Add((int)x.id);
        foreach (var x in o.items) vi.Add((int)x.id);
        hi.Add((int)o.equipped);
        if (bag != null) foreach (var kv in bag) hi.Add((int)kv.Key);
        m.feed.KnownTick(vi, hi, KindName, m.kindsSeen, m.kindsHeld, unix);
        if (m.newTiles.Count > 0) { m.feed.Known("tile", m.newTiles, null, unix, "tile_kind"); m.newTiles.Clear(); }
        if (m.newDrops.Count > 0) { m.feed.Known("drop", m.newDrops, null, unix, "drop_pair"); m.newDrops.Clear(); }
    }

    // a wall / ore tile kind in view ("tileset:tileType", AIKnowledge's key: the graph's t: node), first time in this play
    public static void Tile(string key)
    {
        var m = Cur; if (m == null || string.IsNullOrEmpty(key)) return;
        if (m.tilesKnown.Add(key)) m.newTiles.Add(key);
    }

    // what breaking a source gave (AIDrops: source ObjectID or -1 = a big root, the item), first time in this play
    public static void Drop(int src, int item)
    {
        var m = Cur; if (m == null || item <= 0) return;
        string key = src.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + item.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (m.dropsKnown.Add(key)) m.newDrops.Add(key);
    }

    public static void Seen(ObjectID id, long unix)
    {
        var m = Cur; if (m == null || id == ObjectID.None) return;
        if (m.kindsSeen.Add((int)id)) m.feed.SeenOne(KindName((int)id), (int)id, unix);
    }

    public static void Fought(ObjectID id, long unix)
    {
        var m = Cur; if (m == null || id == ObjectID.None) return;
        if (m.kindsSeen.Add((int)id)) m.feed.SeenOne(KindName((int)id), (int)id, unix);
        if (m.kindsFought.Add((int)id)) m.feed.Fought(KindName((int)id), (int)id, unix);
    }

    public static void Pattern(string key, long unix)
    {
        var m = Cur; if (m == null || string.IsNullOrEmpty(key)) return;
        if (m.patternsKnown.Add(key)) m.feed.Pattern(key, unix);
    }

    public static void Variant(string key, long unix)
    {
        var m = Cur; if (m == null || string.IsNullOrEmpty(key)) return;
        if (m.variantsKnown.Add(key)) m.feed.Variant(key, unix);
    }

    // ------------------------------------------------------------------ chests (AIBase)

    private static string Key(World server, Entity e)
    {
        if (!ReferenceEquals(server, _server)) { _server = server; _serverGen++; }
        return $"{_writer.Epoch.Substring(0, 8)}.{_serverGen}:{e.Index}:{e.Version}";
    }

    // in view: its place and existence (not its contents); once per instance, again every PresenceEverySecs
    public static void ChestSeen(World server, AIBase.ChestView v, long unix)
    {
        var m = Cur; if (m == null || v == null) return;
        string key = Key(server, v.entity);
        if (m.chestPresence.TryGetValue(key, out long last) && unix - last < PresenceEverySecs) return;
        m.chestPresence[key] = unix;
        var t = AIBody.TileOf(v.pos);
        m.feed.Chest(key, v.id.ToString(), (int)v.id, t.x, t.y, "presence", "in_view", true, unix);
    }

    // its tile seen without it (twice, AIBase.Observe's rule): an absence of the instance this member saw there
    public static void ChestGone(ObjectID id, int2 t, long unix)
    {
        var m = Cur; if (m == null) return;
        m.chestReadGuard.ClearTile(t.x, t.y);
        m.feed.Chest(null, id.ToString(), (int)id, t.x, t.y, "absence", "in_view", true, unix, run: AIExperience.OpenRunId());
    }

    // the whole inventory as read now (opened / placed / reread after a recipe button)
    public static void ChestRead(World server, AIBase.ChestView v, string via)
    {
        var m = Cur; if (m == null || v == null) return;
        var t = AIBody.TileOf(v.pos);
        var ids = new List<int>(v.items.Keys.Count); foreach (var k in v.items.Keys) ids.Add((int)k);
        ids.Sort();
        var items = new List<KeyValuePair<string, int>>(ids.Count);
        foreach (int k in ids) items.Add(new KeyValuePair<string, int>(((ObjectID)k).ToString(), v.items[(ObjectID)k]));
        string key = Key(server, v.entity);
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        m.chestPresence[key] = unix;
        if (!m.chestReadGuard.ShouldRecord(key, via, unix, t.x, t.y, v.slots, v.free, ids, items)) return;
        m.feed.Chest(key, v.id.ToString(), (int)v.id, t.x, t.y, "contents", via, true, unix, v.slots, v.free, items, ids, AIExperience.OpenRunId());
    }

    // ------------------------------------------------------------------ exits and placings (기억 SQLite B3)

    // W8 (design-v3 2.1 W8): AITravel.NoteExitResult, every result of an exit the travel skill took (after its key, before
    // its early returns) — the class from the outcome's kind (AIMemRules.ExitClass), the open goal run's id
    public static void ExitResult(int x, int y, int dir, string key, string outcome, ExitOutcome kind, int steps, bool aborted)
    {
        var m = Cur; if (m == null) return;
        try { m.feed.Exit(key, x, y, ExpBlocked.Dir(dir), outcome, AIMemRules.ExitClass(kind), steps, aborted, AIExperience.OpenRunId(), DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: exit result not recorded", ex); }   // never stops the travel skill
    }

    // B11 (HEAD: H2 / H3 / H4 removed): AITravel.NoteExitTaken, every exit the travel skill takes outward (where travel-memory
    // counts Visits) — the reader counts the visits and orders the exits by these and the results
    public static void ExitTaken(int x, int y, int dir, string key)
    {
        var m = Cur; if (m == null) return;
        try { m.feed.ExitTaken(key, x, y, ExpBlocked.Dir(dir), AIExperience.OpenRunId(), DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: exit taken not recorded", ex); }   // never stops the travel skill
    }

    // B11 (design 2.2-b): AIMemory.NoteNoDamage — an object hit without damage (no caller in the game today: memory.json's
    // noDmg* come from older plays; the attach snapshot carries those)
    public static void NoDamage(ObjectID id, int2 t, long unix)
    {
        var m = Cur; if (m == null) return;
        try { m.feed.NoDamage(id.ToString(), (int)id, t.x, t.y, unix); }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: no-damage record not recorded", ex); }
    }

    // B11 R5 (HEAD 2026-11-24): AIPlanner.ApplyAvoid, after its avoid_set / avoid_clear experience events — a zone set at a named
    // place (no tile in its at: the exp event's d has none, and events.jsonl stays as it is) goes to the database with its tile
    // as a live avoid part (AIMemFeed.AvoidLive, in the same batch order after the exp event): AIMemApply.SnapZone writes a mem
    // avoid_set with xy over the exp one, so the reader has the zone the file has before the next attach
    public static void AvoidChanged(List<AvoidChange> changes)
    {
        var m = Cur; if (m == null || changes == null) return;
        try
        {
            var s = new AIMemSnapshot { Part = "avoid", Live = true, Utc = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            foreach (var c in changes)
            {
                var z = c.Zone;
                if (c.Kind != AvoidChange.SetKind || z == null || (AIPlaces.Parse(z.At ?? "", out var pr, out _) && pr.HasTile)) continue;
                s.Zones.Add(new AIMemSnapshot.Zone { At = z.At, X = z.X, Y = z.Y, HasTile = false, R = z.R, Why = z.Why ?? "", Set = z.SetUnix });
            }
            if (s.Zones.Count > 0) m.feed.AvoidLive(s);
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: avoid zone place not recorded", ex); }
    }

    // W7 (design-v3 2.1 W7, D6): PlaceSkill's confirm of a chest / a pot / a station it just placed (a line of its own beside
    // each of its three branches). moved: the MovedOrigin the branch reads (id is the branch's _item: each finds that kind) —
    // an object moved here, written as nothing. Read here so AIPlace keeps its three MovedOrigin calls (BASEPLANGAME off)
    public static void Placed(World server, Entity e, ObjectID id, float3 pos, bool station)
    {
        var m = Cur; if (m == null) return;
        try
        {
            var t = AIBody.TileOf(pos);
            bool moved = AIBasePlan.MovedOrigin(t, id);
            if (station && !moved) m.stationPresence.Saw(Key(server, e), t.x, t.y, DateTimeOffset.UtcNow.ToUnixTimeSeconds());   // its presence via placed is this look
            m.feed.Placed(station ? "station" : "chest", Key(server, e), id.ToString(), (int)id, t.x, t.y, moved, AIExperience.OpenRunId(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: placing not recorded", ex); }   // never stops the place skill
    }

    // ------------------------------------------------------------------ tiles and stations (기억 SQLite B4)

    // W4 W5 W6 (design-v3 2.1 W4-W6, memory-cook.md 'B4'): what the tick changed (AIMemory.Observe, in its batch) or a plot
    // just dug (AIFarm.NotePlot, a batch of its own; server null). Ores: a change (new, kind changed, gone) at once, a tile
    // seen again unchanged every OreSeenEverySecs, and apart from them the ones in walls that cannot be damaged and the ones a teammate saw go; water the same every WaterSeenEverySecs; plots dug / forgotten. Stations
    // and known pots: each instance in view every PresenceEverySecs on each tile it is seen on (AIMemPresence, per instance and tile:
    // a walking station's new tile at once, B13 R2; one look per instance and tick: the pot both memories report once), a
    // forgotten one (two looks without it) as the absence of that kind at the tile.
    internal static void Changes(World server, AIMemoryChanges ch, long unix)
    {
        var m = Cur; if (m == null || ch == null) return;
        var oreKind = new Dictionary<int2, (ObjectID ore, int ts)>();
        foreach (var (t, ore, ts) in ch.OresSeen) oreKind[t] = (ore, ts);
        var ores = new List<AIMemMarks.Item>(); var changed = new HashSet<int2>();
        foreach (var (t, before, after) in ch.Ores)
        {
            changed.Add(t);
            if (after.HasValue)
            {
                int ts = oreKind.TryGetValue(t, out var k) ? k.ts : -1;
                ores.Add(Mark(t, "present", after.Value, ts));
                m.markSeen[(0, t.x, t.y)] = unix;
                m.immuneOresCleared.Remove((t.x, t.y));
            }
            else
            {
                ores.Add(Mark(t, "gone", before ?? ObjectID.None, -1));
                m.markSeen.Remove((0, t.x, t.y));
                m.immuneOresCleared.Add((t.x, t.y));
            }
        }
        foreach (var (t, ore, ts) in ch.OresSeen)
        {
            m.immuneOresCleared.Remove((t.x, t.y));
            if (!changed.Contains(t) && Due(m, (0, t.x, t.y), unix, OreSeenEverySecs)) ores.Add(Mark(t, "seen", ore, ts));
        }
        var immune = new List<AIMemMarks.Item>();
        foreach (var (t, ore, known) in ch.ImmuneOres)
        {
            if (!m.immuneOresCleared.Add((t.x, t.y)) && !known) continue;
            immune.Add(Mark(t, "gone", ore, -1));
            m.markSeen.Remove((0, t.x, t.y));
        }
        var shared = new List<AIMemMarks.Item>();
        foreach (var (t, ore) in ch.SharedGoneOres)
        {
            m.immuneOresCleared.Add((t.x, t.y));
            shared.Add(Mark(t, "gone", ore, -1));
            m.markSeen.Remove((0, t.x, t.y));
        }
        m.feed.Marks("ore", ores, unix, AIExperience.OpenRunId());
        m.feed.Marks("ore", immune, unix, why: "immune");   // no longer an ore to gather; the ore did not go and no goal did it
        m.feed.Marks("ore", shared, unix, why: "shared");   // a teammate saw it go, not this member
        var water = new List<AIMemMarks.Item>(); changed.Clear();
        foreach (var (t, present) in ch.Water)
        {
            changed.Add(t);
            water.Add(Mark(t, present ? "present" : "gone", ObjectID.None, -1));
            if (present) m.markSeen[(1, t.x, t.y)] = unix; else m.markSeen.Remove((1, t.x, t.y));
        }
        foreach (var t in ch.WaterSeen)
            if (!changed.Contains(t) && Due(m, (1, t.x, t.y), unix, WaterSeenEverySecs)) water.Add(Mark(t, "seen", ObjectID.None, -1));
        m.feed.Marks("water", water, unix);
        foreach (var (t, kind) in ch.StationsPurged) m.feed.Station(null, kind.ToString(), (int)kind, t.x, t.y, "absence", "purge", unix);
        foreach (var (t, kind) in ch.StationsGone) m.feed.Station(null, kind.ToString(), (int)kind, t.x, t.y, "absence", "in_view", unix);
        foreach (var (t, kind, e) in ch.StationsSeen)
        {
            if (server == null) break;
            string key = Key(server, e);
            if (!m.stationPresence.Due(key, t.x, t.y, unix, PresenceEverySecs)) continue;   // B13 R2: a station that walked to a new tile at once
            m.feed.Station(key, kind.ToString(), (int)kind, t.x, t.y, "presence", "in_view", unix);
        }
        // 희귀 자연 채집물 (Core/AIRareFinds.cs): a find in view every PresenceEverySecs (its key is the kind and the base tile:
        // the same thing in every play), a forgotten one (two scans without it) as its absence
        foreach (var (t, kind, size) in ch.FindsSeen)
        {
            string key = AIMemFeed.FindKey((int)kind, t.x, t.y);
            if (m.findPresence.TryGetValue(key, out long last) && unix - last < PresenceEverySecs) continue;
            m.findPresence[key] = unix;
            m.feed.Find(kind.ToString(), (int)kind, t.x, t.y, size.x, size.y, "presence", unix);
        }
        foreach (var (t, kind) in ch.FindsGone)
        {
            m.findPresence.Remove(AIMemFeed.FindKey((int)kind, t.x, t.y));
            m.feed.Find(kind.ToString(), (int)kind, t.x, t.y, 0, 0, "absence", unix);
        }
    }

    // a tile mark item; an ore's kind (ObjectID.None: the wall's ore object was not read — no kind)
    private static AIMemMarks.Item Mark(int2 t, string state, ObjectID what, int tileset)
        => new AIMemMarks.Item { X = t.x, Y = t.y, State = state, What = what == ObjectID.None ? null : what.ToString(), WhatId = (int)what, Tileset = tileset };

    private static bool Due(Member m, (int mark, int x, int y) key, long unix, long every)
    {
        if (m.markSeen.TryGetValue(key, out long last) && unix - last < every) return false;
        m.markSeen[key] = unix;
        return true;
    }

    // ------------------------------------------------------------------ the attach snapshot (기억 SQLite B6)

    // W12 (design v2 3.2 W12, 8 Q1; design-v3 2.1 W12, 7 U3): AIExperience.Rec, right after the attach — what the game holds of
    // this member now, in two parts: memory (memory.json's ores, water, plots, stations, known pots, chests and their last
    // contents: AIMemory with AIBase / AIFarm / AICook, loaded together by AIMemory.Ensure) and avoid (the planner's list).
    // A part whose state is not loaded yet for this world is taken at the member's next observation tick (BeginObserve)
    // once it is — never loaded here (the game's own load order stays as it is with memsql on). The writer thread puts in
    // what the database lacks (AIMemApply.Snapshot). One line says what was loaded at the attach (U3).
    // 묶음④ review 사소-3: never throws (Rec's own setup after it goes on whatever happens here)
    public static void AttachSnapshot()
    {
        try
        {
            var m = Cur; if (m == null) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string dir = _world != null ? AIMemory.CharDir(_world) : null;
            if (!string.IsNullOrEmpty(dir)) m.feed.ExpBackfill(dir, now);
            m.snapMemory = true; m.snapAvoid = true; m.snapTravel = true;
            bool mem = MemoryLoaded(), avoid = AvoidLoaded(), travel = TravelLoaded();
            AIPlayerSpikeMod.Log($"MEMSQL: attach snapshot of {AIAgent.Cur.Id}: at the attach memory.json {(mem ? "loaded" : "NOT loaded (taken at its first observation tick)")}, avoid zones {(avoid ? "loaded" : "not read by the planner yet (taken from avoid-zones.json now)")}, travel memory {(travel ? "loaded" : "not read yet (taken once the travel memory is read)")}");
            TrySnapshot(m);
            // B13 세 번째 실기 (HEAD 2026-11-25): the planner has not read the avoid list yet (it reads it at its first use — a member
            // held the whole play never does): the avoid part from avoid-zones.json itself, read only, so the database has the
            // file's zones as the files do (the planner's load is left as it is)
            if (m.snapAvoid && !AvoidLoaded()) AvoidFromFile(m);
            // B13 다섯 번째 실기: what AIKnowledge noted in this play before this attach (its first observation tick came first)
            KnownBeforeAttach(m);
            // B11 review 중요-1 (HEAD 2026-11-24): the talk part — the chat file's lines said before the database took the world's
            // talk, read on the writer thread (this member's audience by its time line). Paths only here: no file read on the main thread.
            if (!string.IsNullOrEmpty(dir))
            {
                string chat = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dir) ?? "", AIChatFile.FileName);
                // B11 재검수 (review-2 사소-3): read up to the file's size now; what is appended after the attach is W9's (a stat, no read)
                long size = 0; try { var fi = new System.IO.FileInfo(chat); if (fi.Exists) size = fi.Length; } catch { }
                m.feed.TalkSnapshot(chat, dir, now, size);
            }
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: attach snapshot not taken", ex); }
    }

    // fix3-review 사소-2: never throws — a failed read (a sharing violation …) leaves snapAvoid set (the part then waits for the
    // planner's read, as before) and the rest of the attach (the talk part) goes on
    private static void AvoidFromFile(Member m)
    {
        try
        {
            string path = AIPlanner.AvoidPath();
            if (string.IsNullOrEmpty(path)) return;
            AIRecords.Writer.WaitPath(path, 5000);   // a save of this file still queued is on disk first (as AIPlanner.AvoidSync)
            string text = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
            var s = AvoidStore.Snapshot(text, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            m.snapAvoid = false;
            m.feed.Snapshot(s);
            AIPlayerSpikeMod.Log($"MEMSQL: attach snapshot (avoid) posted from {AvoidStore.FileName} (the planner has not read it yet): zones {s.Zones.Count}");
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: attach snapshot (avoid) not read from the file; it waits for the planner's read", ex); }
    }

    private static void KnownBeforeAttach(Member m)
    {
        try
        {
            if (_world == null) return;
            if (AIKnowledge.PlayKnown(_world, out var kinds, out var tiles) && kinds.Count + tiles.Count > 0)
            {
                m.feed.KnownBefore(kinds, tiles, KindName, m.kindsSeen, m.kindsHeld, m.tilesKnown);
                AIPlayerSpikeMod.Log($"MEMSQL: attach: kinds / tiles noted before the attach in this play posted: kinds {kinds.Count}, tiles {tiles.Count}");
            }
            if (AIKnowledge.AllExperience(_world, out var seenExp, out var fought, out var patterns, out var variants)
                && fought.Count + patterns.Count + variants.Count > 0)
            {
                m.feed.ExperienceSync(seenExp, fought, patterns, variants, KindName, m.kindsSeen, m.kindsFought, m.patternsKnown, m.variantsKnown);
                AIPlayerSpikeMod.Log($"MEMSQL: attach: creature experience synced: seen {seenExp.Count}, fought {fought.Count}, patterns {patterns.Count}, variants {variants.Count}");
            }
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: kinds noted before the attach not posted", ex); }
    }

    private static bool MemoryLoaded() => _world != null && AIMemory.WorldOfPeek(AIAgent.Cur) == _world;
    private static bool AvoidLoaded() => AIPlanner.AvoidLoadedFor(_world);
    private static bool TravelLoaded() => _world != null && AITravel.LoadedFor(_world);   // B11: never loaded here (the game's own Ensure reads it)

    private static void TrySnapshot(Member m)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (m.snapMemory && MemoryLoaded())
            {
                m.snapMemory = false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var s = MemorySnapshot(now);
                double ms = sw.Elapsed.TotalMilliseconds;
                m.feed.Snapshot(s);
                AIPlayerSpikeMod.Log($"MEMSQL: attach snapshot (memory) posted: tiles {s.Tiles.Count}, stations / chests {s.Things.Count} ({ms:F2} ms on the main thread)");
            }
            if (m.snapAvoid && AvoidLoaded())
            {
                m.snapAvoid = false;
                var s = new AIMemSnapshot { Part = "avoid", Utc = now };
                foreach (var z in AIPlanner.AvoidZonesNow())
                {
                    bool tile = AIPlaces.Parse(z.At ?? "", out var pr, out _) && pr.HasTile;
                    s.Zones.Add(new AIMemSnapshot.Zone { At = z.At, X = z.X, Y = z.Y, HasTile = tile, R = z.R, Why = z.Why ?? "", Set = z.SetUnix });
                }
                m.feed.Snapshot(s);
            }
            if (m.snapTravel && TravelLoaded())
            {
                m.snapTravel = false;
                var s = new AIMemSnapshot { Part = "travel", Utc = now, CellSize = 1 };
                var exitsNow = AITravel.ExitsNow(out int seq);
                foreach (var x in exitsNow) s.Exits.Add(new AIMemSnapshot.ExitSnap { Key = x.key, Outcome = x.outcome, Steps = x.steps, Visits = x.visits, Seq = x.seq });
                s.ExitSeq = seq;
                foreach (var ip in AITravel.ImmuneWallTiles()) { s.ImmuneOresGone.Add(ip.x); s.ImmuneOresGone.Add(ip.y); }
                var seenList = AITravel.SeenCellsNow();
                s.HeldSeenCells = seenList.Count;
                m.feed.Snapshot(s);
                if (seenList.Count > 0)
                {
                    var seenArr = new int[seenList.Count * 2];
                    for (int i = 0; i < seenList.Count; i++) { seenArr[i * 2] = seenList[i].x; seenArr[i * 2 + 1] = seenList[i].y; }
                    m.feed.CellsSnapshot(seenArr, now, 1);
                }
                AIPlayerSpikeMod.Log($"MEMSQL: attach snapshot (travel) posted: exits {s.Exits.Count}, seen {seenList.Count} (chunked cells sync)");
            }
        }
        catch (Exception ex) { m.snapMemory = false; m.snapAvoid = false; m.snapTravel = false; AIPlayerSpikeMod.LogError("MEMSQL: attach snapshot not taken", ex); }
    }

    // the memory part: copies of what the memories hold (reads only; AIMemory is loaded for this world — MemoryLoaded)
    private static AIMemSnapshot MemorySnapshot(long now)
    {
        var s = new AIMemSnapshot { Part = "memory", Utc = now };
        foreach (var (p, o) in AIMemory.AllOres())
            s.Tiles.Add(new AIMemSnapshot.Tile { Mark = "ore", X = p.x, Y = p.y, What = o.ore == ObjectID.None ? null : o.ore.ToString(), WhatId = (int)o.ore, Tileset = o.tileset, Seen = o.seenUnix });
        if (TravelLoaded()) foreach (var ip in AITravel.ImmuneWallTiles()) { s.ImmuneOresGone.Add(ip.x); s.ImmuneOresGone.Add(ip.y); }
        foreach (var (t, seen) in AIFarm.WaterNow()) s.Tiles.Add(new AIMemSnapshot.Tile { Mark = "water", X = t.x, Y = t.y, Seen = seen });
        var stations = new HashSet<(int, int, int)>();
        foreach (var st in AIMemory.AllStations())
            if (stations.Add((st.tile.x, st.tile.y, (int)st.id)))
                s.Things.Add(new AIMemSnapshot.Thing { Object = "station", KindName = st.id.ToString(), KindId = (int)st.id, X = st.tile.x, Y = st.tile.y, Seen = st.seenUnix, Placed = st.placed });
        foreach (var pot in AICook.PotsNow())   // known pots (AICook's memory): the same kind on the same tile once
            if (stations.Add((pot.tile.x, pot.tile.y, (int)pot.id)))
                s.Things.Add(new AIMemSnapshot.Thing { Object = "station", KindName = pot.id.ToString(), KindId = (int)pot.id, X = pot.tile.x, Y = pot.tile.y, Seen = pot.seenUnix });
            else   // B11: seen at the later of the two (the bridge's one thing per id and tile, memstore.mjs memSpatial)
                foreach (var t in s.Things) if (t.Object == "station" && t.X == pot.tile.x && t.Y == pot.tile.y && t.KindId == (int)pot.id && pot.seenUnix > t.Seen) t.Seen = pot.seenUnix;
        foreach (var c in AIBase.MemoryChests())
        {
            var th = new AIMemSnapshot.Thing { Object = "chest", KindName = c.id.ToString(), KindId = (int)c.id, X = c.tile.x, Y = c.tile.y, Seen = c.seenUnix, Placed = c.placed, Opened = c.openedUnix };
            th.Slots = c.slots; th.Free = c.free;   // B11: as memory.json keeps them (chestSlots), read or not
            if (c.openedUnix > 0)
            {
                var ids = new List<int>(c.items.Count); foreach (var k in c.items.Keys) ids.Add((int)k);
                ids.Sort();
                foreach (int k in ids) { th.Items.Add(new KeyValuePair<string, int>(((ObjectID)k).ToString(), c.items[(ObjectID)k])); th.ItemIds.Add(k); }
            }
            s.Things.Add(th);
        }
        // B11 (design 2.2, 3.2; HEAD decision 2): the rare finds, whether memory.json keeps their arrays, the no-damage records, the cells
        foreach (var f in AIMemory.FindsNow())
            s.Finds.Add(new AIMemSnapshot.FindSnap { KindName = ((ObjectID)f.Id).ToString(), KindId = f.Id, X = f.Tile.x, Y = f.Tile.y, W = Math.Max(1, f.Size.x), H = Math.Max(1, f.Size.y), First = f.First, Seen = f.Seen });
        s.FindsKept = AIMemory.FindsKept;
        foreach (var (id, t, seen) in AIMemory.NoDamageNow()) s.NoDamage.Add(new AIMemSnapshot.NoDamageSnap { KindName = ((ObjectID)id).ToString(), KindId = id, X = t.x, Y = t.y, Seen = seen });
        foreach (var kindName in CattleStationKinds(AIMemory.TryServerWorld())) s.PurgedStationKinds.Add(kindName);
        return s;
    }

    private static List<string> _cattleStationKinds;

    // Scans the prefab database once to collect all cattle ObjectID names so attach snapshots can clear legacy cattle station rows.
    private static IReadOnlyList<string> CattleStationKinds(World server)
    {
        if (_cattleStationKinds != null) return _cattleStationKinds;
        if (server == null || !server.IsCreated) return Array.Empty<string>();
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return Array.Empty<string>();
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                ref var infos = ref bank.Value.objectInfos;
                var seen = new HashSet<ObjectID>();
                var names = new List<string>();
                for (int i = 0; i < infos.Length; i++)
                {
                    ObjectID id = infos[i].objectID;
                    if (id == ObjectID.None || !seen.Add(id)) continue;
                    Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                    if (prefab == Entity.Null || !em.Exists(prefab)) continue;
                    if (AICraft.IsCattleEntity(em, prefab)) names.Add(id.ToString());
                }
                _cattleStationKinds = names;
                return _cattleStationKinds;
            }
        }
        catch { return Array.Empty<string>(); }
    }

    // ------------------------------------------------------------------ the world's talk (기억 SQLite B5)

    // the members left out of a line's audience because they are not attached to this writer: said once per member (design v2
    // 3.1a-2: counted, never written)
    private static readonly HashSet<string> _leftOutSaid = new HashSet<string>();
    public static int TalkLines { get; private set; }
    public static int TalkNotAttached { get; private set; }
    public static int TalkNotRunning { get; private set; }

    // W9 (design-v3 2.1 W9, D2, N1): AIChatFile.Wrote — every line the world chat file writes (host only, as the file), on the
    // world feed: the utterance and who of the attached, running members heard it (AIChatFile.ToUtterance). Nothing unless the
    // database takes this world's talk (WorldOn: false whenever the switch is off). Never throws into the chat file.
    // B11 (schema 5): json, the file's line as written, goes in with it (utterances.line_json).
    public static void Utter(string id, string role, string noticeKind, ChatLine l, ChatFileExtra x, long unix, string json)
    {
        if (!WorldOn) return;
        try
        {
            var left = new List<string>();
            var u = AIChatFile.ToUtterance(id, role, noticeKind, l, x, unix, i => AIAgent.ById(i)?.Name ?? i, i => _members.ContainsKey(i), out int notAttached, out int notRunning, left, json);
            if (u == null) return;
            _worldFeed.Utter(u);
            TalkLines++; TalkNotAttached += notAttached; TalkNotRunning += notRunning;
            foreach (var i in left)
                if (_leftOutSaid.Add(i)) AIPlayerSpikeMod.Log($"MEMSQL: the world talk's audience leaves out {i} (its record is loaded but not attached to the memory database; counted, not written; said once)");
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("MEMSQL: a chat line not recorded", ex); }
    }
}
