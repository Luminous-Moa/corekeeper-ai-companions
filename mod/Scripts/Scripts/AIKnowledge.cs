// AIKnowledge — game knowledge for the AI characters: (1) a dump of the game's object database for the
// knowledge graph (Tools/knowledge/build.mjs), (2) per character, what it has seen or held, so the graph can show each
// character only what is open to it. Design: work/2026-11/2026-11-04-게임-지식그래프/2-설계.md (session 코어키퍼-AI-캐릭터).
//
// - Dump: "/ai kgdump". Walks DatabaseBankCD.objectInfos and each primary prefab's
//   components, writes <persistentDataPath>/AIPlayers/knowledge-dump.json (hand-written JSON; JsonUtility drops nested
//   classes in mod-compiled code). Read-only on the game. Equipment (2026-11-09 장비지식-보강): equip conditions per
//   level, bag/pouch slots, pet type, the condition table with its tooltip texts, set bonuses, item descriptions.
// - Known: <persistentDataPath>/AIPlayers/<world>/<member>/known.json, next to memory.json but a separate file.
//   seen = objects, enemies, dropped items and stations in view; held = in the bag or in hand; tiles = wall and ore
//   tiles in view as "tileset:tileType" (resolved to objects by the graph); drops = what breaking a source gave
//   (AIDrops). The first time, it is filled from memory.json (ores, stations, tools, combat numbers, drops) so a
//   character that played before does not start empty. Recipes of seen stations and their materials are opened by
//   the graph side (as on the game's crafting screen), not here.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Pug.Properties;
using PugTilemap;
using Unity.Entities;
using UnityEngine;

public static class AIKnowledge
{
    // ------------------------------------------------------------------ known (per character)

    [Serializable]
    public class KnownData
    {
        public int version = 1;
        public int[] seenId = new int[0];
        public long[] seenAt = new long[0];
        public int[] heldId = new int[0];
        public long[] heldAt = new long[0];
        public string[] tiles = new string[0];   // "tileset:tileType"
        public long[] tilesAt = new long[0];
        public int[] dropSrc = new int[0];       // AIDrops source (ObjectID, or -1 = big root)
        public int[] dropItem = new int[0];
        public int[] foughtId = new int[0];
        public long[] foughtAt = new long[0];
        public string[] patterns = new string[0];
        public long[] patternsAt = new long[0];
        public string[] variants = new string[0];
        public long[] variantsAt = new long[0];
        public string prefilled = "";            // "memory.json" when the first fill came from it
        public long updated;
    }

    private sealed class State
    {
        public string world, path;
        public readonly Dictionary<int, long> seen = new Dictionary<int, long>();
        public readonly Dictionary<int, long> held = new Dictionary<int, long>();
        public readonly Dictionary<string, long> tiles = new Dictionary<string, long>();
        public readonly HashSet<(int src, int item)> drops = new HashSet<(int, int)>();
        public readonly Dictionary<int, long> fought = new Dictionary<int, long>();
        public readonly Dictionary<string, long> patterns = new Dictionary<string, long>(StringComparer.Ordinal);
        public readonly Dictionary<string, long> variants = new Dictionary<string, long>(StringComparer.Ordinal);
        public readonly HashSet<(int oid, int kind, int arg1, int arg2)> patternFast = new HashSet<(int, int, int, int)>();
        public readonly HashSet<(int oid, int variation, int melee)> variantFast = new HashSet<(int, int, int)>();
        public string prefilled = "";
        public bool dirty;
        public float lastNote = -999f, lastSave;
        public int notes;
        // B13 다섯 번째 실기: the kinds / tiles this play's notes added (never the loaded or prefilled ones) — the memory database's
        // attach comes after the first observation tick (AIExperience.Rec after AIMemory.Observe), so its hooks missed that tick;
        // AIMemSql.AttachSnapshot posts these (AIMemFeed.KnownBefore). Kept in memory only, never written
        public readonly List<(int id, bool held, long t)> playKinds = new List<(int, bool, long)>();
        public readonly List<(string tile, long t)> playTiles = new List<(string, long)>();
    }
    // keyed by member id, so no slot in AIAgent is needed
    private static readonly Dictionary<string, State> _states = new Dictionary<string, State>();
    private static State S
    {
        get
        {
            string id = AIAgent.Cur.Id;
            if (!_states.TryGetValue(id, out var s)) _states[id] = s = new State();
            return s;
        }
    }

    public const float NoteEvery = 2f;   // seconds
    public const int TilesEvery = 3;     // every 3rd note also reads the wall tiles in view

    // The same disclosure boundary as kg.openView: seen/held objects, observed ore tiles,
    // hand recipes and the recipes/materials of stations this character has actually seen.
    // Being known does not assert that a source exists or that the current tool can harvest it.
    public static List<ObjectID> KnownItems(World world, Entity player) => KnownItems(world, player, null, null);
    // 모드성능2 R1 T1 (design-2.md 3-③): withTiles — an observation with the tiles this frame (the report's own, AIPlanReport), inv — the
    // bag counts read once; null reads them here, as before
    public static List<ObjectID> KnownItems(World world, Entity player, AIObservation withTiles, Dictionary<ObjectID, int> inv)
    {
        if (inv == null) inv = AIBody.InventoryCounts(world, player);
        var known = OpenStationKinds(world, player, withTiles, inv);
        var recipes = new HashSet<ObjectID>(AICraft.HandRecipes(world, player));
        foreach (var station in new List<ObjectID>(known))
        {
            if (!AICraft.IsBossStatueRecipesOpen(world, station)) continue;
            foreach (var item in AICraft.PrefabRecipes(world, station)) recipes.Add(item);
        }
        foreach (var item in recipes)
        {
            known.Add(item);
            AICraft.AddMaterialIds(item, known);
        }
        known.Remove(ObjectID.None);
        var result = new List<ObjectID>(known);
        result.Sort((a, b) => ((int)a).CompareTo((int)b));
        return result;
    }

    // The kinds this character knows of whose recipes are open to it: seen, held, in the bag, in view, the walls and ores seen, and
    // the stations remembered or on the base board (the same set the report's me.bag and places carry to the bridge's open view).
    public static HashSet<ObjectID> OpenStationKinds(World world, Entity player, AIObservation withTiles = null, Dictionary<ObjectID, int> inv = null)
    {
        Ensure();
        var known = new HashSet<ObjectID>();
        foreach (var id in S.seen.Keys) known.Add((ObjectID)id);
        foreach (var id in S.held.Keys) known.Add((ObjectID)id);
        if (inv == null) inv = AIBody.InventoryCounts(world, player);
        foreach (var kv in inv) known.Add(kv.Key);
        var observation = withTiles ?? AIObservation.Take(world, player, true);
        foreach (var o in observation.objects) known.Add(o.id);
        foreach (var o in observation.items) known.Add(o.id);
        foreach (var wall in observation.wallTiles)
        {
            if (AIWallData.TryGet(world, wall.tileset, out _, out _, out ObjectID block)) known.Add(block);
            if (wall.ore && AIBrain.TryOreObject(world, wall.oreTileset, out ObjectID ore)) known.Add(ore);
        }
        var nfMap = AIHoeFloor.ReadTileMap(world);
        foreach (var nf in observation.naturalFloorTiles)
            if (AIHoeFloor.TryNaturalFloorObject(world, nf.type, nf.tileset, out ObjectID nfId, nfMap)) known.Add(nfId);
        foreach (var tile in S.tiles.Keys)
        {
            var fields = tile.Split(':');
            if (fields.Length == 2 && int.TryParse(fields[0], out int tileset) && int.TryParse(fields[1], out int type))
            {
                if (type == (int)TileType.ore && AIBrain.TryOreObject(world, tileset, out ObjectID ore)) known.Add(ore);
                else if (type == (int)TileType.wall && AIWallData.TryGet(world, tileset, out _, out _, out ObjectID block)) known.Add(block);
                else if ((type == (int)TileType.groundSlime || type == (int)TileType.chrysalis) && AIHoeFloor.TryNaturalFloorObject(world, (TileType)type, tileset, out ObjectID nfObj, nfMap)) known.Add(nfObj);
            }
        }
        foreach (var s in AICraft.KnownMemoryAndBaseStations(observation.pos)) known.Add(s.id);
        return known;
    }

    private static bool Ensure()
    {
        var s = S;
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return false;
        if (w == s.world) return true;
        if (s.world != null) Save(true);
        s.world = w;
        s.seen.Clear(); s.held.Clear(); s.tiles.Clear(); s.drops.Clear(); s.fought.Clear(); s.patterns.Clear(); s.variants.Clear(); s.patternFast.Clear(); s.variantFast.Clear(); s.prefilled = ""; s.dirty = false; s.playKinds.Clear(); s.playTiles.Clear();
        s.path = Path.Combine(AIMemory.CharDir(w), "known.json");
        try
        {
            // 기록쓰기분리 condition 3: saves of this world still queued are on disk first (Prefill reads memory.json)
            AIRecords.WaitPath(s.path, "known.json load");
            AIRecords.WaitPath(Path.Combine(AIMemory.CharDir(w), "memory.json"), "known.json prefill");
            if (File.Exists(s.path))
            {
                var d = JsonUtility.FromJson<KnownData>(File.ReadAllText(s.path, Encoding.UTF8));
                if (d != null)
                {
                    for (int i = 0; d.seenId != null && i < d.seenId.Length; i++) s.seen[d.seenId[i]] = d.seenAt != null && i < d.seenAt.Length ? d.seenAt[i] : 0;
                    for (int i = 0; d.heldId != null && i < d.heldId.Length; i++) s.held[d.heldId[i]] = d.heldAt != null && i < d.heldAt.Length ? d.heldAt[i] : 0;
                    for (int i = 0; d.tiles != null && i < d.tiles.Length; i++) s.tiles[d.tiles[i]] = d.tilesAt != null && i < d.tilesAt.Length ? d.tilesAt[i] : 0;
                    for (int i = 0; d.dropSrc != null && d.dropItem != null && i < d.dropSrc.Length && i < d.dropItem.Length; i++) s.drops.Add((d.dropSrc[i], d.dropItem[i]));
                    for (int i = 0; d.foughtId != null && i < d.foughtId.Length; i++) s.fought[d.foughtId[i]] = d.foughtAt != null && i < d.foughtAt.Length ? d.foughtAt[i] : 0;
                    for (int i = 0; d.patterns != null && i < d.patterns.Length; i++)
                    {
                        string pk = d.patterns[i];
                        if (string.IsNullOrEmpty(pk)) continue;
                        s.patterns[pk] = d.patternsAt != null && i < d.patternsAt.Length ? d.patternsAt[i] : 0;
                        if (AICreaturePatternKey.TryParseKeyFast(pk, out int oid, out CreaturePatternKind kind, out int a1, out int a2))
                            s.patternFast.Add((oid, (int)kind, a1, a2));
                    }
                    for (int i = 0; d.variants != null && i < d.variants.Length; i++)
                    {
                        string vk = d.variants[i];
                        if (string.IsNullOrEmpty(vk)) continue;
                        s.variants[vk] = d.variantsAt != null && i < d.variantsAt.Length ? d.variantsAt[i] : 0;
                        if (AICreaturePatternKey.TryParseVariant(vk, out int oid, out int vr, out int ml))
                            s.variantFast.Add((oid, vr, ml));
                    }
                    s.prefilled = d.prefilled ?? "";
                }
            }
            else
            {
                Prefill(s, Path.Combine(AIMemory.CharDir(w), "memory.json"));
            }
            AIPlayerSpikeMod.Log($"KNOWN loaded for {AIAgent.Cur.Id} in world {w}: seen {s.seen.Count}, held {s.held.Count}, tiles {s.tiles.Count}, drops {s.drops.Count}, fought {s.fought.Count}, patterns {s.patterns.Count}, variants {s.variants.Count}{(s.prefilled != "" ? ", first filled from " + s.prefilled : "")} ({s.path})");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"KNOWN: reading {s.path} failed; starting empty", e); }
        return true;
    }

    // First fill from this character's memory.json (same rule as Tools/knowledge/kg.mjs prefill).
    private static void Prefill(State s, string memPath)
    {
        if (!File.Exists(memPath)) return;
        var d = JsonUtility.FromJson<AIMemory.Data>(File.ReadAllText(memPath, Encoding.UTF8));
        if (d == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        void Seen(int id, long t) { if (id > 0 && !s.seen.ContainsKey(id)) s.seen[id] = t; }
        void Held(int id, long t) { if (id > 0 && !s.held.ContainsKey(id)) s.held[id] = t; }
        for (int i = 0; d.oreId != null && i < d.oreId.Length; i++) Seen(d.oreId[i], d.oreSeen != null && i < d.oreSeen.Length ? d.oreSeen[i] : now);
        for (int i = 0; d.stationId != null && i < d.stationId.Length; i++) Seen(d.stationId[i], d.stationSeen != null && i < d.stationSeen.Length ? d.stationSeen[i] : now);
        for (int i = 0; d.toolId != null && i < d.toolId.Length; i++) Held(d.toolId[i], now);
        for (int i = 0; d.noDmgId != null && i < d.noDmgId.Length; i++) Seen(d.noDmgId[i], now);
        for (int i = 0; d.combatLearned != null && i + 4 < d.combatLearned.Length; i += 5)
        {
            int kind = d.combatLearned[i], id = d.combatLearned[i + 1];
            if (kind == 1) Held(id >= AIVitals.BrokenKeyOffset ? id - AIVitals.BrokenKeyOffset : id, now);   // weapon used
            else Seen(id, now);                                                                                // enemy met
        }
        for (int i = 0; d.drops != null && i + 4 < d.drops.Length; i += 5)
        {
            int src = d.drops[i], item = d.drops[i + 1];
            Seen(src, now);
            if (item > 0) { Held(item, now); s.drops.Add((src, item)); }
        }
        s.prefilled = "memory.json";
        s.dirty = true;
    }

    // Called from AIMemory.Observe (about once a second); does work every NoteEvery seconds.
    public static void Note(World server, Entity player, float now)
    {
        var s = S;
        if (now - s.lastNote < NoteEvery) return;
        s.lastNote = now;
        if (!Ensure()) return;
        try
        {
            long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool withTiles = (s.notes++ % TilesEvery) == 0;
            var o = AIObservation.Take(server, player, withTiles);
            void Seen(ObjectID id) { if (id != ObjectID.None && !s.seen.ContainsKey((int)id)) { s.seen[(int)id] = unix; s.dirty = true; s.playKinds.Add(((int)id, false, unix)); } }
            void Held(ObjectID id) { if (id != ObjectID.None && !s.held.ContainsKey((int)id)) { s.held[(int)id] = unix; s.dirty = true; s.playKinds.Add(((int)id, true, unix)); } Seen(id); }
            foreach (var x in o.objects) Seen(x.id);
            foreach (var x in o.enemies) Seen(x.id);
            foreach (var x in o.items) Seen(x.id);
            Held(o.equipped);
            var bag = AIBody.InventoryCounts(server, player);
            foreach (var kv in bag) Held(kv.Key);
            bool memSql = AIMemSql.On;   // 기억 통합 SQLite (on unless AIPlayers/memsql.off): kinds in view / held, tiles, drops — first time for the database in this play
            if (withTiles)
            {
                foreach (var t in o.wallTiles)
                {
                    string wk = $"{t.tileset}:{(int)TileType.wall}";
                    if (!s.tiles.ContainsKey(wk)) { s.tiles[wk] = unix; s.dirty = true; s.playTiles.Add((wk, unix)); if (AISceneLog.On) AIWState.Note("AIKnowledge.State.tiles", wk, unix); }   // S0w: the memory journal (hook)
                    if (memSql) AIMemSql.Tile(wk);
                    if (t.ore)
                    {
                        string ok = $"{t.oreTileset}:{(int)TileType.ore}";
                        if (!s.tiles.ContainsKey(ok)) { s.tiles[ok] = unix; s.dirty = true; s.playTiles.Add((ok, unix)); if (AISceneLog.On) AIWState.Note("AIKnowledge.State.tiles", ok, unix); }
                        if (memSql) AIMemSql.Tile(ok);
                    }
                }
                foreach (var nf in o.naturalFloorTiles)
                {
                    string nk = $"{nf.tileset}:{(int)nf.type}";
                    if (!s.tiles.ContainsKey(nk)) { s.tiles[nk] = unix; s.dirty = true; s.playTiles.Add((nk, unix)); if (AISceneLog.On) AIWState.Note("AIKnowledge.State.tiles", nk, unix); }
                    if (memSql) AIMemSql.Tile(nk);
                }
            }
            foreach (var (src, item) in DropPairs()) { if (s.drops.Add((src, item))) s.dirty = true; if (memSql) AIMemSql.Drop(src, item); }
            if (memSql) AIMemSql.Known(o, bag, unix);   // seen / held, and the tiles / drops above, in this tick's batch
            if (s.dirty && now - s.lastSave > 30f) Save(false);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("KNOWN: note failed", e); }
    }

    private static List<(int, int)> DropPairs()
    {
        var res = new List<(int, int)>();
        int[] a = AIDrops.Export();
        for (int i = 0; a != null && i + 4 < a.Length; i += 5) if (a[i + 1] > 0) res.Add((a[i], a[i + 1]));
        return res;
    }

    // B13 다섯 번째 실기 (AIMemSql.AttachSnapshot, reads only): this member's kinds / tiles noted new in this play, if its knowledge is
    // loaded for that world
    internal static bool PlayKnown(string world, out List<(int id, bool held, long t)> kinds, out List<(string tile, long t)> tiles)
    {
        var s = S; kinds = null; tiles = null;
        if (world == null || s.world != world) return false;
        kinds = new List<(int, bool, long)>(s.playKinds); tiles = new List<(string, long)>(s.playTiles);
        return true;
    }

    internal static bool AllExperience(
        string world,
        out List<(int id, long t)> seen,
        out List<(int id, long t)> fought,
        out List<(string key, long t)> patterns,
        out List<(string key, long t)> variants)
    {
        var s = S; seen = null; fought = null; patterns = null; variants = null;
        if (world == null || s.world != world) return false;
        var seenIds = new HashSet<int>();
        var seenList = new List<(int, long)>();
        void AddSeen(int cid, long fallbackT)
        {
            if (cid <= 0 || !seenIds.Add(cid)) return;
            long st = s.seen.TryGetValue(cid, out long orig) ? orig : fallbackT;
            seenList.Add((cid, st));
        }
        fought = new List<(int, long)>(s.fought.Count);
        foreach (var kv in s.fought) { fought.Add((kv.Key, kv.Value)); AddSeen(kv.Key, kv.Value); }
        patterns = new List<(string, long)>(s.patterns.Count);
        foreach (var kv in s.patterns)
        {
            patterns.Add((kv.Key, kv.Value));
            if (AICreaturePatternKey.TryParsePattern(kv.Key, out int cid, out _)) AddSeen(cid, kv.Value);
        }
        variants = new List<(string, long)>(s.variants.Count);
        foreach (var kv in s.variants)
        {
            variants.Add((kv.Key, kv.Value));
            if (AICreaturePatternKey.TryParseVariant(kv.Key, out int cid, out _, out _)) AddSeen(cid, kv.Value);
        }
        seen = seenList;
        return true;
    }

    public static bool HasFought(ObjectID id)
    {
        if (id == ObjectID.None || !Ensure()) return false;
        return S.fought.ContainsKey((int)id);
    }

    public static bool HasPatternFast(ObjectID id, CreaturePatternKind kind, int arg1 = 0, int arg2 = 0)
    {
        if (id == ObjectID.None || !Ensure()) return false;
        return S.patternFast.Contains(((int)id, (int)kind, arg1, arg2));
    }

    public static bool HasPattern(ObjectID id, string pattern)
    {
        if (id == ObjectID.None || string.IsNullOrEmpty(pattern) || !Ensure()) return false;
        var s = S;
        if (s.patterns.Count == 0) return false;
        string key = AICreaturePatternKey.PatternKeyOf((int)id, pattern);
        return key.Length > 0 && s.patterns.ContainsKey(key);
    }

    public static bool HasVariant(ObjectID id, int variation, int melee)
    {
        if (id == ObjectID.None || !Ensure()) return false;
        int v = variation < 0 ? 0 : variation;
        int m = melee < 0 ? 0 : melee;
        return S.variantFast.Contains(((int)id, v, m));
    }

    private static void EnsureSeen(State s, ObjectID id, long unix)
    {
        if (id == ObjectID.None) return;
        int iid = (int)id;
        if (!s.seen.TryGetValue(iid, out long seenAt))
        {
            seenAt = unix;
            s.seen[iid] = seenAt;
            s.dirty = true;
            s.playKinds.Add((iid, false, seenAt));
        }
        if (AIMemSql.On) AIMemSql.Seen(id, seenAt);
    }

    public static bool NoteFought(ObjectID id, long unix = 0)
    {
        if (id == ObjectID.None || !Ensure()) return false;
        var s = S;
        int iid = (int)id;
        if (s.fought.ContainsKey(iid)) return false;
        if (unix <= 0) unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        EnsureSeen(s, id, unix);
        s.fought[iid] = unix;
        s.dirty = true;
        if (AIMemSql.On) AIMemSql.Fought(id, unix);
        return true;
    }

    // Zero-allocation fast path: checks value-type dedup cache before formatting any pattern string.
    public static bool NotePatternFast(ObjectID id, CreaturePatternKind kind, int arg1 = 0, int arg2 = 0, long unix = 0)
    {
        if (id == ObjectID.None || !Ensure()) return false;
        var s = S;
        var fast = ((int)id, (int)kind, arg1, arg2);
        if (s.patternFast.Contains(fast)) return false;
        string pat = AICreaturePatternKey.Format(kind, arg1, arg2);
        if (string.IsNullOrEmpty(pat)) return false;
        return NotePattern(id, pat, unix);
    }

    // Records an observed creature pattern without promoting the creature to fought.
    public static bool NotePattern(ObjectID id, string pattern, long unix = 0)
    {
        if (id == ObjectID.None || string.IsNullOrEmpty(pattern) || !Ensure()) return false;
        string key = AICreaturePatternKey.PatternKeyOf((int)id, pattern);
        if (string.IsNullOrEmpty(key)) return false;
        var s = S;
        if (s.patterns.ContainsKey(key)) return false;
        if (unix <= 0) unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        EnsureSeen(s, id, unix);
        s.patterns[key] = unix;
        if (AICreaturePatternKey.TryParsePatternFast(pattern, out CreaturePatternKind kind, out int a1, out int a2))
            s.patternFast.Add(((int)id, (int)kind, a1, a2));
        s.dirty = true;
        if (AIMemSql.On) AIMemSql.Pattern(key, unix);
        return true;
    }

    public static bool NoteVariant(ObjectID id, int variation, int melee, long unix = 0)
    {
        if (id == ObjectID.None || !Ensure()) return false;
        int v = variation < 0 ? 0 : variation;
        int m = melee < 0 ? 0 : melee;
        var s = S;
        var fast = ((int)id, v, m);
        if (s.variantFast.Contains(fast)) return false;
        string key = AICreaturePatternKey.VariantKeyOf((int)id, v, m);
        if (string.IsNullOrEmpty(key)) return false;
        if (s.variants.ContainsKey(key)) { s.variantFast.Add(fast); return false; }
        if (unix <= 0) unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        EnsureSeen(s, id, unix);
        s.variants[key] = unix;
        s.variantFast.Add(fast);
        s.dirty = true;
        if (AIMemSql.On) AIMemSql.Variant(key, unix);
        return true;
    }

    // Called from AIMemory.Save (force on leave / world change) and from Note every 30 s while something is new.
    public static void Save(bool force)
    {
        var s = S;
        if (s.world == null || s.path == null || (!s.dirty && !force)) return;
        // 기록쓰기분리 (2026-11-13): snapshot and JSON here, the file by the record writer (tmp -> File.Replace); timed as known.save
        using (AIFrameProf.S("known.save"))
        try
        {
            var d = new KnownData();
            var si = new List<int>(); var st = new List<long>();
            foreach (var kv in s.seen) { si.Add(kv.Key); st.Add(kv.Value); }
            var hi = new List<int>(); var ht = new List<long>();
            foreach (var kv in s.held) { hi.Add(kv.Key); ht.Add(kv.Value); }
            var ti = new List<string>(); var tt = new List<long>();
            foreach (var kv in s.tiles) { ti.Add(kv.Key); tt.Add(kv.Value); }
            var ds = new List<int>(); var dit = new List<int>();
            foreach (var p in s.drops) { ds.Add(p.src); dit.Add(p.item); }
            var fi = new List<int>(s.fought.Count); var ft = new List<long>(s.fought.Count);
            foreach (var kv in s.fought) { fi.Add(kv.Key); ft.Add(kv.Value); }
            var pk = new List<string>(s.patterns.Count); var pt = new List<long>(s.patterns.Count);
            foreach (var kv in s.patterns) { pk.Add(kv.Key); pt.Add(kv.Value); }
            var vk = new List<string>(s.variants.Count); var vt = new List<long>(s.variants.Count);
            foreach (var kv in s.variants) { vk.Add(kv.Key); vt.Add(kv.Value); }
            d.seenId = si.ToArray(); d.seenAt = st.ToArray(); d.heldId = hi.ToArray(); d.heldAt = ht.ToArray();
            d.tiles = ti.ToArray(); d.tilesAt = tt.ToArray(); d.dropSrc = ds.ToArray(); d.dropItem = dit.ToArray();
            d.foughtId = fi.ToArray(); d.foughtAt = ft.ToArray();
            d.patterns = pk.ToArray(); d.patternsAt = pt.ToArray();
            d.variants = vk.ToArray(); d.variantsAt = vt.ToArray();
            d.prefilled = s.prefilled; d.updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string json = JsonUtility.ToJson(d);
            s.dirty = false;
            s.lastSave = Time.realtimeSinceStartup;
            AIRecords.Writer.Replace(s.path, json, AIRecordWriter.Utf8, null, p => { if (s.path == p) s.dirty = true; });   // failed for good: dirty again
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"KNOWN: saving {s.path} failed", e); }
    }

    // ------------------------------------------------------------------ dump

    public static string DumpPath => Path.Combine(Application.persistentDataPath, "AIPlayers", "knowledge-dump.json");

    public static void Dump(World server)
    {
        var em = server.EntityManager;
        var errors = new List<string>();
        int n = 0;
        try
        {
            BlobAssetReference<PugDatabase.PugDatabaseBank> bank;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) { AIPlayerSpikeMod.Reply("kgdump: 게임 데이터베이스를 찾지 못함"); return; }
                bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            }
            var sb = new StringBuilder(1 << 20);
            sb.Append("{\"dump\":1,\"appVersion\":\"").Append(Esc(Application.version)).Append("\",\"time\":").Append(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            sb.Append(",\"objects\":[");
            ref var infos = ref bank.Value.objectInfos;
            bool first = true;
            for (int i = 0; i < infos.Length; i++)
            {
                ref var info = ref infos[i];
                try
                {
                    var o = new StringBuilder(256);
                    o.Append("{\"id\":").Append((int)info.objectID).Append(",\"var\":").Append(info.variation)
                     .Append(",\"type\":\"").Append(info.objectType).Append("\",\"rarity\":").Append((int)info.rarity)
                     .Append(",\"sell\":").Append(info.sellValue).Append(",\"loot\":").Append((int)info.lootTableID)
                     .Append(",\"craftTime\":").Append(F(info.craftingTime)).Append(",\"stack\":").Append(info.isStackable ? "true" : "false")
                     .Append(",\"ts\":").Append(info.tileset).Append(",\"tt\":").Append((int)info.tileType);
                    o.Append(",\"req\":[");
                    for (int r = 0; r < info.requiredObjectsToCraft.Length; r++)
                    {
                        if (r > 0) o.Append(',');
                        o.Append('[').Append((int)info.requiredObjectsToCraft[r].objectID).Append(',').Append(info.requiredObjectsToCraft[r].amount).Append(']');
                    }
                    o.Append(']');
                    Entity prefab = Entity.Null;
                    try { prefab = PugDatabase.GetPrimaryPrefabEntity(info.objectID, bank, info.variation); } catch (Exception e) { errors.Add($"{(int)info.objectID}/{info.variation}: prefab {e.GetType().Name}"); }
                    if (prefab != Entity.Null && em.Exists(prefab))
                    {
                        AppendPrefab(em, prefab, o); AppendCombat(em, prefab, info.variation, o);
                        // written into its own builder and added only when complete: a failure leaves no half-written JSON
                        if (info.variation == 0) { var gear = new StringBuilder(); try { AppendGear(em, prefab, gear); o.Append(gear); } catch (Exception e) { errors.Add($"{(int)info.objectID}: gear {e.GetType().Name} {e.Message}"); } }
                    }
                    else o.Append(",\"noPrefab\":true");
                    if (info.variation == 0)
                    {
                        o.Append(",\"ko\":\"").Append(Esc(Name(info.objectID, "Korean"))).Append('"');
                        o.Append(",\"en\":\"").Append(Esc(Name(info.objectID, "English"))).Append('"');
                        string desc = Text("Items/" + info.objectID + "Desc", "Korean");
                        if (desc.Length > 0) o.Append(",\"descKo\":\"").Append(Esc(desc)).Append('"');
                    }
                    o.Append('}');
                    if (!first) sb.Append(',');
                    sb.Append(o);
                    first = false;
                    n++;
                }
                catch (Exception e) { errors.Add($"{(int)info.objectID}/{info.variation}: {e.GetType().Name} {e.Message}"); }
            }
            sb.Append(']');
            try { sb.Append(",\"levelMax\":").Append(LevelScaling.GetMaxLevel()); } catch (Exception e) { errors.Add($"levelMax: {e.GetType().Name} {e.Message}"); }
            // each table into its own builder, added only when complete (a failure leaves no half-written JSON)
            try { var part = new StringBuilder(); AppendConditionsTable(part); sb.Append(part); } catch (Exception e) { errors.Add($"conds: {e.GetType().Name} {e.Message}"); }
            try { var part = new StringBuilder(); AppendSetBonuses(part); sb.Append(part); } catch (Exception e) { errors.Add($"sets: {e.GetType().Name} {e.Message}"); }
            sb.Append(",\"errors\":[");
            for (int i = 0; i < errors.Count && i < 200; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(Esc(errors[i])).Append('"'); }
            sb.Append("]}");
            Directory.CreateDirectory(Path.GetDirectoryName(DumpPath));
            File.WriteAllText(DumpPath, sb.ToString(), new UTF8Encoding(false));
            AIPlayerSpikeMod.Log($"KGDUMP: {n} entries, {errors.Count} errors -> {DumpPath}");
            AIPlayerSpikeMod.Reply($"kgdump 완료: 항목 {n}, 오류 {errors.Count} ({DumpPath})");
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("KGDUMP failed", e);
            AIPlayerSpikeMod.Reply($"kgdump 실패: {e.GetType().Name} {e.Message}");
        }
    }

    private static void AppendPrefab(EntityManager em, Entity p, StringBuilder o)
    {
        if (em.HasBuffer<CanCraftObjectsBuffer>(p))
        {
            var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
            o.Append(",\"canCraft\":[");
            int k = 0;
            for (int i = 0; i < b.Length; i++)
            {
                if (b[i].objectID == ObjectID.None) continue;
                if (k++ > 0) o.Append(',');
                o.Append('[').Append((int)b[i].objectID).Append(',').Append(b[i].amount).Append(',').Append(F(b[i].craftingTimeOverride)).Append(']');
            }
            o.Append(']');
        }
        // 상자분류정리 K2 (2026-11-15, design.md 1-2): the prefab's ObjectCategoryTagsCD as the tag numbers (bit 1 << tag), for the six chest groups
        if (em.HasComponent<ObjectCategoryTagsCD>(p))
        {
            ulong mask = em.GetComponentData<ObjectCategoryTagsCD>(p).tagsBitMask;
            if (mask != 0)
            {
                o.Append(",\"tags\":[");
                int k = 0;
                for (int t = 0; t < 64; t++) if ((mask & (1UL << t)) != 0) { if (k++ > 0) o.Append(','); o.Append(t); }
                o.Append(']');
            }
        }
        if (em.HasComponent<HealthCD>(p)) o.Append(",\"hp\":").Append(em.GetComponentData<HealthCD>(p).maxHealth);
        // farmrange 1 (2026-11-14, farmrange-design.md 7절 (나)): what decides a hoe press over an unripe plant
        // (PlacementHandlerDigging.cs 149-158, 182): [Diggable, DestructibleObject, SurfacePriority (-1 none), RootPlant]
        if (em.HasComponent<PlantCD>(p) || em.HasComponent<GrowingCD>(p))
            o.Append(",\"cropDig\":[").Append(em.HasComponent<DiggableCD>(p) ? 1 : 0).Append(',').Append(em.HasComponent<DestructibleObjectCD>(p) ? 1 : 0).Append(',')
             .Append(em.HasComponent<SurfacePriorityCD>(p) ? em.GetComponentData<SurfacePriorityCD>(p).Value : -1).Append(',').Append(em.HasComponent<RootPlantCD>(p) ? 1 : 0).Append(']');
        // farmflow C4 (farmrange-design-34.md N12): a diggable object that is no tile and no plant — the hoe takes it as its
        // tile's target and breaks it (DIG_UP) when [DestructibleObject 0, SurfacePriority (-1 none) >= ground's, RootPlant 0]
        // (PlacementHandlerDigging 149-158); [DestructibleObject, SurfacePriority, RootPlant, GroundDecoration]
        if (em.HasComponent<DiggableCD>(p) && !em.HasComponent<TileCD>(p) && !em.HasComponent<PlantCD>(p) && !em.HasComponent<GrowingCD>(p))
            o.Append(",\"hoeDig\":[").Append(em.HasComponent<DestructibleObjectCD>(p) ? 1 : 0).Append(',')
             .Append(em.HasComponent<SurfacePriorityCD>(p) ? em.GetComponentData<SurfacePriorityCD>(p).Value : -1).Append(',')
             .Append(em.HasComponent<RootPlantCD>(p) ? 1 : 0).Append(',').Append(em.HasComponent<GroundDecorationCD>(p) ? 1 : 0).Append(']');
        if (em.HasComponent<DamageReductionCD>(p)) o.Append(",\"red\":").Append(em.GetComponentData<DamageReductionCD>(p).reduction);
        if (em.HasComponent<DurabilityCD>(p)) o.Append(",\"dur\":").Append(em.GetComponentData<DurabilityCD>(p).maxDurability);
        if (em.HasComponent<DropsLootFromLootTableCD>(p)) o.Append(",\"dropLoot\":").Append((int)em.GetComponentData<DropsLootFromLootTableCD>(p).lootTableID);
        if (em.HasBuffer<GivesConditionsWhenConsumedBuffer>(p))
        {
            var b = em.GetBuffer<GivesConditionsWhenConsumedBuffer>(p, true);
            o.Append(",\"eat\":[");
            for (int i = 0; i < b.Length; i++)
            {
                var c = b[i].conditionDataContainer.conditionData;
                if (i > 0) o.Append(',');
                o.Append('[').Append((int)c.conditionID).Append(',').Append(c.value).Append(',').Append(F(c.duration)).Append(']');
            }
            o.Append(']');
        }
        if (em.HasBuffer<GivesConditionsWhenEquippedBuffer>(p))
        {
            var b = em.GetBuffer<GivesConditionsWhenEquippedBuffer>(p, true);
            o.Append(",\"equip\":[");
            for (int i = 0; i < b.Length; i++)
            {
                var c = b[i].equipmentCondition;
                if (i > 0) o.Append(',');
                o.Append('[').Append((int)c.id).Append(',').Append(c.value).Append(']');
            }
            o.Append(']');
        }
    }

    // Weapon damage and creature attacks. The base prefab has no WeaponDamageCD: like the item tooltip
    // (SlotUIBase), the damage is on the level entity (AIGameData.LevelEntity). Written: wdmg (default level), lv,
    // wdmgLv (damage per level index), wRange/wMagic (HasWeaponDamageCD), rangeWeapon (RangeWeaponCD), cd (CooldownCD;
    // missing = the tooltip's default 0.6 s ranged / 0.4 s otherwise, left to the graph). Creatures: atk {melee, touch,
    // touchCd, jump, range, rangeProj, rangeCdMin, rangeCdMax, charge} and speed, from the prefab or else its level entity.
    private static void AppendCombat(EntityManager em, Entity p, int variation, StringBuilder o)
    {
        bool weapon = em.HasComponent<HasWeaponDamageCD>(p);
        if (weapon)
        {
            var h = em.GetComponentData<HasWeaponDamageCD>(p);
            o.Append(",\"wRange\":").Append(h.isRange ? "true" : "false").Append(",\"wMagic\":").Append(h.isMagic ? "true" : "false");
        }
        if (em.HasComponent<RangeWeaponCD>(p)) o.Append(",\"rangeWeapon\":true");
        if (em.HasComponent<CooldownCD>(p)) o.Append(",\"cd\":").Append(F(em.GetComponentData<CooldownCD>(p).cooldown));
        Entity lv = AIGameData.LevelEntity(em, p, variation, out int level);
        if (em.HasComponent<WeaponDamageCD>(p)) o.Append(",\"wdmg\":").Append(em.GetComponentData<WeaponDamageCD>(p).damage);
        else if (lv != Entity.Null && em.HasComponent<WeaponDamageCD>(lv)) o.Append(",\"wdmg\":").Append(em.GetComponentData<WeaponDamageCD>(lv).damage);
        if (level >= 0) o.Append(",\"lv\":").Append(level);
        if (weapon && em.HasBuffer<LevelEntitiesBuffer>(p))
        {
            var b = em.GetBuffer<LevelEntitiesBuffer>(p, true);
            var dm = new StringBuilder();
            bool any = false;
            for (int i = 0; i < b.Length; i++)
            {
                var e = b[i].entity;
                int d = e != Entity.Null && em.Exists(e) && em.HasComponent<WeaponDamageCD>(e) ? em.GetComponentData<WeaponDamageCD>(e).damage : 0;
                if (d > 0) any = true;
                if (i > 0) dm.Append(',');
                dm.Append(d);
            }
            if (any) o.Append(",\"wdmgLv\":[").Append(dm).Append(']');
        }
        var a = new StringBuilder();
        AppendAttack(em, p, a);
        if (a.Length == 0 && lv != Entity.Null) AppendAttack(em, lv, a);
        if (a.Length > 0) o.Append(",\"atk\":{").Append(a.ToString(1, a.Length - 1)).Append('}');
        if (em.HasComponent<MovementSpeedCD>(p)) o.Append(",\"speed\":").Append(F(em.GetComponentData<MovementSpeedCD>(p).speed));
        else if (lv != Entity.Null && em.HasComponent<MovementSpeedCD>(lv)) o.Append(",\"speed\":").Append(F(em.GetComponentData<MovementSpeedCD>(lv).speed));
    }

    // Equipment data the item tooltip shows beyond the prefab (SlotUIBase / ConditionUIExtensions.GetConditionsOnEquip):
    //   eqLv   equip conditions per level index (the level entities' GivesConditionsWhenEquippedBuffer; upgrading raises
    //          the level, the tooltip previews the next one), only when some level entity has them
    //   inv    ExtraInventoryCD of the default level entity [size, nextLevelSize, isPouch 0/1, "categoryTagsMask"];
    //          invLv the size per level index (bag and pouch slots, "+N inventory slots")
    //   pet    PetCD.petType name (Melee/Range/Buff), petTal the talent pool (PetTalent names; text PetTalents/<name>)
    //   cast   CastItemCD.useType; for an OpenCrackedEgg item also comps: its component type names (to find which
    //          component names the pet it hatches into)
    private static void AppendGear(EntityManager em, Entity p, StringBuilder o)
    {
        if (em.HasBuffer<LevelEntitiesBuffer>(p))
        {
            var b = em.GetBuffer<LevelEntitiesBuffer>(p, true);
            var lv = new StringBuilder();
            bool any = false;
            var sizes = new StringBuilder();
            bool anySize = false;
            for (int i = 0; i < b.Length; i++)
            {
                var e = b[i].entity;
                bool ok = e != Entity.Null && em.Exists(e);
                if (i > 0) { lv.Append(','); sizes.Append(','); }
                lv.Append('[');
                if (ok && em.HasBuffer<GivesConditionsWhenEquippedBuffer>(e))
                {
                    var c = em.GetBuffer<GivesConditionsWhenEquippedBuffer>(e, true);
                    for (int k = 0; k < c.Length; k++)
                    {
                        if (k > 0) lv.Append(',');
                        lv.Append('[').Append((int)c[k].equipmentCondition.id).Append(',').Append(c[k].equipmentCondition.value).Append(']');
                        any = true;
                    }
                }
                lv.Append(']');
                if (ok && em.HasComponent<ExtraInventoryCD>(e)) { sizes.Append(em.GetComponentData<ExtraInventoryCD>(e).size); anySize = true; }
                else sizes.Append(0);
            }
            if (any) o.Append(",\"eqLv\":[").Append(lv).Append(']');
            if (anySize) o.Append(",\"invLv\":[").Append(sizes).Append(']');
        }
        Entity le = AIGameData.LevelEntity(em, p, 0, out int _);
        Entity src = le != Entity.Null && em.HasComponent<ExtraInventoryCD>(le) ? le : em.HasComponent<ExtraInventoryCD>(p) ? p : Entity.Null;
        if (src != Entity.Null)
        {
            var x = em.GetComponentData<ExtraInventoryCD>(src);
            o.Append(",\"inv\":[").Append(x.size).Append(',').Append(x.nextLevelSize).Append(',').Append(x.isPouch ? 1 : 0).Append(",\"").Append(x.categoryTagsMask).Append("\"]");   // mask as a string: JSON numbers lose 64-bit precision
            if (x.categoryTagsMask != 0)
            {
                o.Append(",\"invTags\":[");   // ObjectCategoryTagsCD.HasTag: bit (1 << tag)
                bool f = true;
                for (int bit = 0; bit < 64; bit++)
                {
                    if ((x.categoryTagsMask & (1UL << bit)) == 0) continue;
                    if (!f) o.Append(',');
                    f = false;
                    o.Append('"').Append(Esc(((ObjectCategoryTag)bit).ToString())).Append('"');
                }
                o.Append(']');
            }
        }
        if (em.HasComponent<PetCD>(p))
        {
            o.Append(",\"pet\":\"").Append(Esc(em.GetComponentData<PetCD>(p).petType.ToString())).Append('"');
            if (em.HasBuffer<PetTalentPoolBuffer>(p))
            {
                var t = em.GetBuffer<PetTalentPoolBuffer>(p, true);
                o.Append(",\"petTal\":[");
                for (int i = 0; i < t.Length; i++) { if (i > 0) o.Append(','); o.Append('"').Append(Esc(t[i].petTalentID.ToString())).Append('"'); }
                o.Append(']');
            }
        }
        if (em.HasComponent<CastItemCD>(p))
        {
            var use = em.GetComponentData<CastItemCD>(p).useType;
            o.Append(",\"cast\":").Append((int)use);
            if (use == CastItemUseType.OpenCrackedEgg)
            {
                using (var types = em.GetComponentTypes(p, Unity.Collections.Allocator.Temp))
                {
                    o.Append(",\"comps\":[");
                    for (int i = 0; i < types.Length; i++) { if (i > 0) o.Append(','); o.Append('"').Append(Esc(TypeName(types[i]))).Append('"'); }
                    o.Append(']');
                }
            }
        }
    }

    // ComponentType.ToString() is "null" in the game build (kgdump 2026-11-10): the managed type name, else the index
    private static string TypeName(ComponentType t)
    {
        try { var m = t.GetManagedType(); if (m != null) return m.Name; } catch { }
        return "#" + t.TypeIndex.Index;
    }

    // The tooltip's condition table (ConditionsTable, the same asset UIMouse/SlotUIBase read) and texts:
    // "conds":[[id, effect, isNegative, showDecimal, skipSign, skipStatText, useSameDescAsId, isUnique, showAsDamageDeviation, ko, en(, koOwn)], ...];
    // the text is "Conditions/<description id>" with {0} for the value, as ConditionUI formats it; koOwn (only when
    // the description is shared) is the condition's own text, which the set bonus lines use.
    private static void AppendConditionsTable(StringBuilder sb)
    {
        var table = ConditionsTable.GetTable();
        if (table == null) return;
        sb.Append(",\"conds\":[");
        bool first = true;
        for (int i = 1; i < (int)ConditionID.MAX_VALUES; i++)
        {
            var c = table.GetConditionInfo((ConditionID)i);
            if ((int)c.Id != i) continue;
            ConditionID desc = c.useSameDescAsId != ConditionID.None ? c.useSameDescAsId : c.Id;
            if (!first) sb.Append(',');
            first = false;
            sb.Append('[').Append(i).Append(',').Append((int)c.effect).Append(',').Append(c.isNegative ? 1 : 0).Append(',').Append(c.showDecimal ? 1 : 0)
              .Append(',').Append(c.skipShowingSignInfrontOfValue ? 1 : 0).Append(',').Append(c.skipShowingStatText ? 1 : 0).Append(',').Append((int)c.useSameDescAsId)
              .Append(',').Append(c.isUnique ? 1 : 0).Append(',').Append(c.showAsDamageDeviation ? 1 : 0)
              .Append(",\"").Append(Esc(Text("Conditions/" + desc, "Korean"))).Append("\",\"").Append(Esc(Text("Conditions/" + desc, "English"))).Append('"');
            // a set bonus shows its own id's text (UIMouse), not the shared description
            if (desc != c.Id) sb.Append(",\"").Append(Esc(Text("Conditions/" + c.Id, "Korean"))).Append('"');
            sb.Append(']');
        }
        sb.Append(']');
    }

    // Set bonuses as the tooltip shows them (UIMouse: Resources.Load<SetBonusesTable>, values set by
    // UpdateSetBonusDatas when SummarizeConditionsSystem starts): "sets":[[id, name, areaLevel, rarity, [pieces],
    // [[requiredPieces, conditionID, value, duration], ...]], ...]. Read only.
    private static void AppendSetBonuses(StringBuilder sb)
    {
        var t = Resources.Load<SetBonusesTable>("SetBonusesTable");
        if (t == null || t.setBonuses == null) return;
        sb.Append(",\"sets\":[");
        for (int i = 0; i < t.setBonuses.Count; i++)
        {
            var s = t.setBonuses[i];
            if (i > 0) sb.Append(',');
            sb.Append('[').Append((int)s.setBonusID).Append(",\"").Append(Esc(s.setBonusID.ToString())).Append("\",").Append((int)s.areaLevel).Append(',').Append((int)s.rarity).Append(",[");
            for (int k = 0; s.availablePieces != null && k < s.availablePieces.Count; k++) { if (k > 0) sb.Append(','); sb.Append((int)s.availablePieces[k]); }
            sb.Append("],[");
            for (int k = 0; s.setBonusDatas != null && k < s.setBonusDatas.Count; k++)
            {
                var d = s.setBonusDatas[k];
                if (k > 0) sb.Append(',');
                sb.Append('[').Append(d.requiredPieces).Append(',').Append((int)d.conditionData.conditionID).Append(',').Append(d.conditionData.value).Append(',').Append(F(d.conditionData.duration)).Append(']');
            }
            sb.Append("]]");
        }
        sb.Append(']');
    }

    // ",key:value" pairs (leading comma) for the attacks an entity has; nothing when it has none.
    private static void AppendAttack(EntityManager em, Entity e, StringBuilder a)
    {
        if (e == Entity.Null || !em.Exists(e)) return;
        if (em.HasComponent<MeleeAttackStateCD>(e)) a.Append(",\"melee\":").Append(em.GetComponentData<MeleeAttackStateCD>(e).meleeDamage);
        if (em.HasComponent<TouchAttackCD>(e)) { var t = em.GetComponentData<TouchAttackCD>(e); a.Append(",\"touch\":").Append(t.damage).Append(",\"touchCd\":").Append(F(t.cooldown)); }
        if (em.HasComponent<JumpAttackStateCD>(e)) a.Append(",\"jump\":").Append(em.GetComponentData<JumpAttackStateCD>(e).jumpDamage);
        if (em.HasComponent<RangeAttackStateCD>(e))
        {
            var r = em.GetComponentData<RangeAttackStateCD>(e);
            // range: the shot's damage. The projectile has none of its own: the shooter's rangeDamage is put on it when it
            // is spawned (RangeAttackStateSystem → EntityUtility.SpawnProjectile → ProjectileSetupCD.damage).
            a.Append(",\"range\":").Append(r.rangeDamage);
            a.Append(",\"rangeProj\":").Append((int)r.projectileID).Append(",\"rangeCdMin\":").Append(F(r.minCooldown)).Append(",\"rangeCdMax\":").Append(F(r.maxCooldown));
        }
        // charge: ChargeAttackStateCD holds no damage; the converter writes it as the object property "ChargeAttack/damage"
        // (ChargeAttackStateConverter: SetProperty), read by ChargeAttackStateSystem.GetAttackParams as damage/playerDamage.
        // Property ids are Animator.StringToHash (CRC32) of the name: "ChargeAttack/damage" = -15637100.
        if (em.HasComponent<ChargeAttackStateCD>(e) && em.HasComponent<ObjectPropertiesCD>(e))
        {
            try { if (em.GetComponentData<ObjectPropertiesCD>(e).TryGet<int>(ChargeDamageProperty, out int charge)) a.Append(",\"charge\":").Append(charge); }
            catch { }
        }
    }
    private const int ChargeDamageProperty = -15637100;   // Animator.StringToHash("ChargeAttack/damage")

    // Display name in a given language through the game's localization ("Items/<ObjectID>"); "" when missing.
    private static string Name(ObjectID id, string language) => Text("Items/" + id, language);

    // Any localization term in a given language; "" when missing.
    private static string Text(string term, string language)
    {
        try
        {
            string t = I2.Loc.LocalizationManager.GetTranslation(term, overrideLanguage: language);
            return string.IsNullOrEmpty(t) ? "" : t;
        }
        catch { return ""; }
    }

    private static string F(float f) => float.IsNaN(f) || float.IsInfinity(f) ? "null" : f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);   // JSON has no Infinity (e.g. a condition with no time limit)
    private static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", " ");
}

// Game data shared by the knowledge dump and combat (AIVitals.WeaponData): an item's level entity, which holds the
// stats that change with the item level (weapon damage). Same rule as the game's EntityUtility.GetLevelEntity /
// the item tooltip (SlotUIBase): level = variation when > 0 (capped at the max level), else the prefab's LevelCD.level;
// entity = the prefab's LevelEntitiesBuffer[level]. Works on any world's EntityManager (the AI runs on the server).
public static class AIGameData
{
    public static Entity PrimaryPrefab(EntityManager em, ObjectID id, int variation)
    {
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
        {
            if (q.CalculateEntityCount() != 1) return Entity.Null;
            var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            return PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
        }
    }

    public static Entity LevelEntity(EntityManager em, Entity prefab, int variation, out int level)
    {
        level = -1;
        if (prefab == Entity.Null || !em.Exists(prefab) || !em.HasBuffer<LevelEntitiesBuffer>(prefab) || !em.HasComponent<LevelCD>(prefab)) return Entity.Null;
        var b = em.GetBuffer<LevelEntitiesBuffer>(prefab, true);
        int max = b.Length - 1;
        try { max = Math.Min(max, LevelScaling.GetMaxLevel()); } catch { }
        int idx = variation > 0 ? Math.Min(max, variation) : em.GetComponentData<LevelCD>(prefab).level;
        if (idx < 0 || idx >= b.Length) return Entity.Null;
        var e = b[idx].entity;
        if (e == Entity.Null || !em.Exists(e)) return Entity.Null;
        level = idx;
        return e;
    }

    // Weapon damage as the tooltip shows it (before the ±10% range): the prefab's WeaponDamageCD if it has one,
    // otherwise the level entity's. level = the level index used (-1 when no level entity).
    public static bool WeaponDamage(EntityManager em, Entity prefab, int variation, out int damage, out int level)
    {
        damage = 0; level = -1;
        if (prefab == Entity.Null || !em.Exists(prefab)) return false;
        if (em.HasComponent<WeaponDamageCD>(prefab)) damage = em.GetComponentData<WeaponDamageCD>(prefab).damage;
        var lv = LevelEntity(em, prefab, variation, out level);
        if (damage <= 0 && lv != Entity.Null && em.HasComponent<WeaponDamageCD>(lv)) damage = em.GetComponentData<WeaponDamageCD>(lv).damage;
        return damage > 0;
    }
}
