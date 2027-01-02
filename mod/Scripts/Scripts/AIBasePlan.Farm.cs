using System;
using System.Collections.Generic;
using Pug.Properties;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

public static partial class AIBasePlan
{
    // ------------------------------------------------------------------ B10 the farm plan (4.2 · 5.2 · 5.4 사실 1′ · 4)

    const int FarmZoneMax = 4096, RegionPad = 12, RegionMax = 128;   // the zone tiles read at most; the region around the zones (3.2's widen band +12)
    const int PropAllow = -789473209, PropRefuse = 1757427560;      // 5.4 사실 1′: '이 위에 놓을 수 있음' / the refuse list
    static FarmGroundTable _groundTable;                              // the game's ground tables (read once, kept when known)
    // review-b10-fix 좋음 2: a read that failed (a list unreadable, a throw) is kept and read again 1 · 5 · 15 min later — not every
    // 10 s look with an error line each time
    static FarmGroundTable _groundFailed; static long _groundRetryAt; static int _groundFails;
    static readonly Dictionary<ObjectID, List<string>> _seedGround = new Dictionary<ObjectID, List<string>>();   // seed → the tilesets it grows on
    static readonly Dictionary<ObjectID, bool> _isSeed = new Dictionary<ObjectID, bool>();

    /// <summary>
    /// The farm_plan's read (JudgeAct.Read, the game thread, one frame): the facts (5.2: every seed kind in the host's and the joined
    /// members' bags, in base chests or planted in the farm, its crop, growing time, raw effects, its grounds and the zone's
    /// tiles of them, the tiles planted) and the ground fit (AIFarmPlanFacts) — handed to the runner as the map. No member needs to be
    /// in the world (AIBaseArea.ReadPlayer). No design of the base point now: not judged.
    /// </summary>
    static void FarmRead(World server, JudgeFlow flow, JudgeJob job, long now)
    {
        var rec = _set?.Find(job.BaseId);
        if (!AIHubPolicyGame.HubOn && _brain != null)
        {
            bool cleared = _brain.ClearPendingHubFarmRequests(rec);
            bool brainCh = _brain.TakeChanged();
            if (cleared || brainCh) Save(null);
            bool stillQueued = false;
            var jobs = flow.Jobs;
            for (int i = 0; i < jobs.Count; i++)
                if (ReferenceEquals(jobs[i], job)) { stillQueued = true; break; }
            if (!stillQueued) return;
        }
        var player = AIBaseArea.ReadPlayer(server, out string reader);
        if (player == Entity.Null) { flow.Unread(job, now, AIBaseArea.NoReader, JudgeFlow.UnreadMs); return; }
        if (rec == null || !rec.AtPoint(job.X, job.Y)) { flow.MapRead(job, new JudgeMap { CanJudge = false, Why = "이 기지 지점의 설계 없음" }, now); return; }
        if (!AIBasePlanFlow.HasFarmZone(rec)) { flow.MapRead(job, new JudgeMap { CanJudge = false, Why = "밭 구역 없음" }, now); return; }
        if (AIBasePlanFlow.FirstFarmReady(rec, () => FirstFarmSoil(server, player, rec)) != true)
        { flow.MapRead(job, new JudgeMap { CanJudge = false, Why = "첫 밭에서 일굴 수 있는 흙을 아직 확인하지 못함" }, now); return; }
        _readBy = reader;
        FarmPlanInput facts; FarmFit fit;
        using (AIFrameProf.S("baseplan.farm")) facts = FarmFacts(server, player, rec, out fit);
        bool basesLoaded = AIBase.BasesLoaded(_world);
        var mb = basesLoaded ? AIBase.WorldBase() : default;
        int mainX = mb.set ? mb.x : 0, mainY = mb.set ? mb.y : 0;
        if (_set != null && basesLoaded && mainX == job.X && mainY == job.Y) facts.HostNotes.AddRange(_set.PrefTextsFor(job.X, job.Y));
        var jm = AIBasePlanFlow.MapOf(facts, fit);
        if (jm.CanJudge && jm.Payload is FarmPlanJudgeMap fm)
        {
            string triggerWhy = _brain != null ? _brain.FarmTriggerOf(job.BaseId) : "";
            if (string.IsNullOrEmpty(triggerWhy)) triggerWhy = job.Why.ToString();
            var snap = FarmSnapshotBuild(server, player, rec, facts, fit, triggerWhy, out var deepConsumed);
            fm.SnapshotJson = snap.ToJson();
            fm.DeepConsumed = deepConsumed;
        }
        if (jm.Payload != null && !string.IsNullOrEmpty(jm.Text)) { if (_text.Count > 8) _text.Clear(); _text[jm.Payload] = jm.Text; _lastText = jm.Text; }
        Log($"farm facts {job.BaseId}: seeds {facts.Seeds.Count} kind(s), farm room {facts.FarmRoom}, grounds {(fit.Known ? "known" : "not known")}, zone {fit.Zone.Count} tile(s), region [{string.Join(",", fit.Region)}]{(jm.CanJudge ? "" : " — not judged: " + jm.Why)}");
        flow.MapRead(job, jm, now);
    }

    static FarmPlanInput FarmFacts(World server, Entity player, BasePlanRecord rec, out FarmFit fit)
    {
        var input = new FarmPlanInput();
        foreach (var m in AIAgent.All) if (AIPlayerSpikeMod.IsJoined(m)) input.Members++;
        var table = GroundTable(server, player);
        fit = new FarmFit { Known = table.Known, GroundOn = GroundOn, DigOn = DigOn };
        var seeds = SeedsNow(server, table, out var blockItems);
        foreach (var ts in table.Hoeable) fit.BlockParts.AddRange(BlockPartsOf(table, ts, blockItems));
        AIFarmPlanFacts.SumBlocks(fit);
        var candidates = ReadFarmSeeds(server, player, rec, fit, seeds, input);
        foreach (var s in candidates.Keys)
        {
            var g = SeedGround(s, table);
            fit.SeedGrounds[s.ToString()] = g;
            fit.SeedItems[s.ToString()] = AIFarmPlanFacts.ItemsOf(g, table);
            if (_seedUnread.Contains(s)) fit.SeedUnknown.Add(s.ToString());
        }
        if (AIFarmPlanFacts.Settle(fit)) Log("farm facts: every seed's ground came back empty — the lists taken as not read (the crops as answered)");
        foreach (var candidate in candidates)
        {
            var s = candidate.Key;
            var f = candidate.Value;
            if (!input.CanPlan(f)) continue;
            AIFarm.IsSeed(server, s, out ObjectID harvest);
            f.Crop = harvest == ObjectID.None ? "" : harvest.ToString();
            f.GrowSec = AIFarm.GrowSeconds(server, s);
            f.Raw = RawText(server, harvest);
            f.RootSpreads = AIFarm.IsRootPlantSeed(server, s);
            AIFarmPlanFacts.Fill(f, fit);
            input.Seeds.Add(f);
        }
        input.Seeds.Sort((a, b) => a.Count != b.Count ? b.Count.CompareTo(a.Count) : string.CompareOrdinal(a.Seed, b.Seed));
        input.ExpandBlocked = rec?.FarmExpandBlock?.Blocked == true || rec?.Signal(SignalNow.FarmKey)?.Stuck == true;
        if (rec.Farm != null && rec.Farm.PromptRev >= AIFarmPlanRules.BedsCoordsRev)   // beds judged on the map with its x range only
            foreach (var b in rec.Farm.Beds)
            {
                int done = 0;
                foreach (var x in rec.Farm.Fixes) if (x.Seed == b.Seed && rec.Grounds.Exists(g => g.X == x.X && g.Y == x.Y && (g.To == "" || g.To == x.To) && g.State == BasePlanGround.Done)) done++;
                input.PreviousBeds.Add((b, done));
            }
        return input;
    }

    static Dictionary<ObjectID, FarmSeedFact> ReadFarmSeeds(World server, Entity player, BasePlanRecord rec, FarmFit fit,
        Dictionary<ObjectID, (int bag, int chest)> seeds, FarmPlanInput input)
    {
        var crops = FarmZoneRead(server, player, rec, fit);
        input.FarmRoom = AIFarmPlanFacts.Room(fit, AIBasePlanFlow.HasFarmZone(rec));
        var fitSeeds = new HashSet<ObjectID>(seeds.Keys);
        if (rec?.Farm != null)
            foreach (var pc in rec.Farm.Crops)
            {
                input.Previous.Add((pc.Seed, pc.Tiles));
                if (Enum.TryParse(pc.Seed, out ObjectID sid) && sid != ObjectID.None) fitSeeds.Add(sid);
            }
        var planted = PlantedSeeds(server, rec?.Farm, seeds.Keys, crops, fit);
        fitSeeds.UnionWith(planted.Keys);
        var candidates = new Dictionary<ObjectID, FarmSeedFact>();
        foreach (var s in fitSeeds)
        {
            seeds.TryGetValue(s, out var stock);
            planted.TryGetValue(s, out int count);
            candidates[s] = new FarmSeedFact { Seed = s.ToString(), Bag = stock.bag, Chest = stock.chest, Planted = count };
        }
        return candidates;
    }

    // Resolve each occupied tile once for both the seed counts and the bed map.
    static Dictionary<ObjectID, int> PlantedSeeds(World server, BasePlanFarm farm, IEnumerable<ObjectID> stock,
        Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)> crops, FarmFit fit)
    {
        var counts = new Dictionary<ObjectID, int>();
        if (crops.Count == 0) return counts;
        var known = new HashSet<ObjectID>();
        var byHarvest = new Dictionary<ObjectID, ObjectID>();
        void Register(ObjectID seed)
        {
            if (seed == ObjectID.None || known.Contains(seed) || !AIFarm.IsSeed(server, seed, out var harvest)) return;
            known.Add(seed);
            if (harvest != ObjectID.None && !byHarvest.ContainsKey(harvest)) byHarvest[harvest] = seed;
        }
        if (farm != null)
            foreach (var pc in farm.Crops)
                if (Enum.TryParse(pc.Seed, out ObjectID seed)) Register(seed);
        foreach (var id in stock) Register(id);
        if (farm != null)
            foreach (var name in farm.Seen)
                if (Enum.TryParse(name, out ObjectID seen)) Register(seen);

        bool searched = false;
        for (int i = 0; i < fit.Zone.Count; i++)
        {
            var z = fit.Zone[i];
            if (!crops.TryGetValue((z.X, z.Y), out var c)) continue;
            if (!known.Contains(c.id) && (c.harvest == ObjectID.None || c.id.ToString().EndsWith("Seed", StringComparison.Ordinal)))
                Register(c.id);
            ObjectID seed = c.id;
            if (!known.Contains(seed))
            {
                if (c.harvest == ObjectID.None) continue;
                if (!searched && !byHarvest.ContainsKey(c.harvest))
                {
                    searched = true;
                    foreach (var name in Enum.GetNames(typeof(ObjectID)))
                        if (name.EndsWith("Seed", StringComparison.Ordinal) && Enum.TryParse(name, out ObjectID id)) Register(id);
                }
                if (!byHarvest.TryGetValue(c.harvest, out seed)) continue;
            }
            counts[seed] = (counts.TryGetValue(seed, out int n) ? n : 0) + 1;
            z.CropSeed = seed.ToString();
            fit.Zone[i] = z;
        }
        return counts;
    }

    // a tileset's ground block and wall block with their counts (the chests, the members' bags, the host's bag) — the ones the game lets on
    // a pit and that make ground there only, as the fill (AIFarmGroundFixRun.BlocksOf) takes them
    static List<FarmBlockPart> BlockPartsOf(FarmGroundTable table, string ts, Dictionary<string, (int chest, int bag, int host)> found)
    {
        var l = new List<FarmBlockPart>();
        foreach (var (map, ground) in new[] { (table.Blocks, true), (table.WallBlocks, false) })
        {
            if (!map.TryGetValue(ts, out var item) || string.IsNullOrEmpty(item) || !PitBlock(item)) continue;   // a block the game lets on a pit only (the fill takes no other)
            found.TryGetValue(item, out var n);
            l.Add(new FarmBlockPart { Tileset = ts, Item = item, Ground = ground, Chest = n.chest, Bag = n.bag, Host = n.host });
        }
        return l;
    }

    // a block the ground fix can fill a pit with: it makes ground (AIFillCrossGame.GroundFillOf) and the game lets it on a pit (CanGoOnPit)
    static bool PitBlock(string item) => Enum.TryParse(item ?? "", out ObjectID id) && id != ObjectID.None && AIFillCrossGame.GroundFillOf(id, out _) && AIFillCrossGame.CanGoOnPit(id);

    /// <summary>The fix tiles of the farm plan not closed yet (no done or water row of the grounds record on the tile).</summary>
    internal static List<FarmBedFix> FixesLeft(BasePlanRecord rec)
    {
        var l = new List<FarmBedFix>();
        if (rec?.Farm == null) return l;
        foreach (var x in rec.Farm.Fixes)
            if (!rec.Grounds.Exists(g => g.X == x.X && g.Y == x.Y && (g.To == "" || g.To == x.To) && (g.State == BasePlanGround.Done || g.State == BasePlanGround.Water))) l.Add(x);   // a row of that fix (its target; a row with none: any)
        return l;
    }

    // the farm zones' tiles (5.4 사실 4: '.' hoeable ground, ',' not, 'd' tilled, 'p' a crop; next to water) and the region's ground
    // tilesets (the zones' box + RegionPad); the crops on the zone tiles back (tile → its object and harvest)
    static Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)> FarmZoneRead(World server, Entity player, BasePlanRecord rec, FarmFit fit)
    {
        var crops = new Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)>();
        var tr = new AITileReader(server);
        if (!tr.Ok) { fit.Known = false; fit.ZoneKnown = false; return crops; }   // no tile read: the fit is not known (nothing cut, the room '모름': review-b10 좋음 9)
        var zone = new HashSet<(int x, int y)>();
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var r in FarmRects(rec))
        {
            for (int y = r.y1; y <= r.y2 && zone.Count < FarmZoneMax; y++)
                for (int x = r.x1; x <= r.x2 && zone.Count < FarmZoneMax; x++)
                    if (zone.Add((x, y))) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        }
        if (zone.Count == 0) return crops;
        var all = AllCrops(server);
        var noDig = NoDigTilesets(server, player);
        // 3판 4.1 C4b: the rail and laid floor round the zone (2 tiles) — a zone tile near one is not tilled by the script (no room)
        var hard = new HashSet<(int x, int y)>();
        for (int y = y0 - AIBasePlanRules.FarmClear; y <= y1 + AIBasePlanRules.FarmClear; y++)
            for (int x = x0 - AIBasePlanRules.FarmClear; x <= x1 + AIBasePlanRules.FarmClear; x++)
            {
                var tt = tr.Top(new Unity.Mathematics.int2(x, y)).tileType;
                if (tt == TileType.rail || tt == TileType.floor || tt == TileType.rug || tt == TileType.litFloor) hard.Add((x, y));
            }
        bool NearHard((int x, int y) q)
        {
            for (int dx = -AIBasePlanRules.FarmClear; dx <= AIBasePlanRules.FarmClear; dx++)
                for (int dy = -AIBasePlanRules.FarmClear; dy <= AIBasePlanRules.FarmClear; dy++) if (hard.Contains((q.x + dx, q.y + dy))) return true;
            return false;
        }
        foreach (var p in zone)
        {
            var c = CellOf(server, player, tr, p.x, p.y);   // the overlay's one cell read (loaded, top ground / tilled, its tileset, hoeable)
            if (!c.Loaded) { fit.Known = false; fit.ZoneKnown = false; continue; }   // review-b10 확인 3: a zone tile not read is not 'no tile' — the fit not known
            char code;
            if (c.TopDug) { if (all.TryGetValue(p, out var crop)) { code = 'p'; crops[p] = crop; } else code = 'd'; }
            else if (c.TopGround) code = c.Hoeable == false ? ',' : '.';
            else continue;   // a wall, a floor, water …: no farm tile
            bool water = false;
            foreach (var d in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) }) if (tr.Top(new Unity.Mathematics.int2(p.x + d.Item1, p.y + d.Item2)).tileType == TileType.water) { water = true; break; }
            fit.Zone.Add(new FarmZoneTile { X = p.x, Y = p.y, Code = code, Ground = c.TopTileset ?? "", CropSeed = "", NearWater = water, NoDig = noDig.Contains(c.TopTileset ?? ""), NearRail = hard.Count > 0 && NearHard(p) });
        }
        fit.Zone.Sort((a, b) => a.Y != b.Y ? b.Y.CompareTo(a.Y) : a.X.CompareTo(b.X));   // the same order every read (the fit takes tiles in it)
        int rx0 = x0 - RegionPad, ry0 = y0 - RegionPad, rx1 = Math.Min(x1 + RegionPad, rx0 + RegionMax - 1), ry1 = Math.Min(y1 + RegionPad, ry0 + RegionMax - 1);
        for (int y = ry0; y <= ry1; y++)
            for (int x = rx0; x <= rx1; x++)
            {
                var c = CellOf(server, player, tr, x, y);
                if (c.Loaded && (c.TopGround || c.TopDug) && !string.IsNullOrEmpty(c.TopTileset)) fit.Region.Add(c.TopTileset);
            }
        return crops;
    }

    // every crop entity (GrowingCD or PlantCD) by tile: its object and harvest
    internal static Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)> AllCrops(World server)
    {
        var res = new Dictionary<(int x, int y), (ObjectID id, ObjectID harvest)>();
        var em = server.EntityManager;
        foreach (var ct in new[] { ComponentType.ReadOnly<GrowingCD>(), ComponentType.ReadOnly<PlantCD>() })
            using (var q = em.CreateEntityQuery(ct, ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(), ComponentType.ReadOnly<ObjectDataCD>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
                foreach (var e in ents)
                {
                    if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                    var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
                    if (res.ContainsKey((t.x, t.y))) continue;
                    var c = AIFarm.Read(server, e);
                    res[(t.x, t.y)] = (c.id, c.harvest);
                }
        return res;
    }

    // the game's ground tables (5.4 사실 1′ · 4): the hoeable tilesets, each one's tilled ground items and their own lists, its ground
    // block and its wall block (both make that ground on a pit or water) — kept once known (the hoeable list comes from a member's EquipmentSlotConstantCD)
    static FarmGroundTable GroundTable(World server, Entity player)
    {
        if (_groundTable != null && _groundTable.Known) return _groundTable;
        long tick = NowMs;
        if (_groundFailed != null && tick < _groundRetryAt) return _groundFailed;
        var t = new FarmGroundTable();
        bool threw = false;
        try
        {
            var hoe = AIFarm.HoeableTilesets(server, player);
            var lq = AIReadQuery<TileWithTilesetToObjectDataMapCD>.Of(server);
            if (hoe.Count > 0 && lq.CalculateEntityCount() == 1)
            {
                var lookup = lq.GetSingleton<TileWithTilesetToObjectDataMapCD>().lookup;
                foreach (int ts in hoe)
                {
                    string name = ((Tileset)ts).ToString();
                    t.Hoeable.Add(name);
                    var items = new List<string>();
                    foreach (var tt in new[] { TileType.dugUpGround, TileType.wateredGround })
                    {
                        if (!lookup.TryGetValue((tt, (Tileset)ts), out ObjectDataCD od) || od.objectID == ObjectID.None) continue;
                        string item = od.objectID.ToString();
                        if (!items.Contains(item)) items.Add(item);
                        if (!t.ItemAllows.ContainsKey(item)) { t.ItemAllows[item] = PropList(od.objectID, PropAllow, out bool bad); if (bad) t.Failed = true; }   // review-b10 확인 3: a list not read → the table not known
                    }
                    if (items.Count > 0) t.Items[name] = items;
                    if (lookup.TryGetValue((TileType.ground, (Tileset)ts), out ObjectDataCD gd) && gd.objectID != ObjectID.None) t.Blocks[name] = gd.objectID.ToString();
                    if (lookup.TryGetValue((TileType.wall, (Tileset)ts), out ObjectDataCD wd) && wd.objectID != ObjectID.None) t.WallBlocks[name] = wd.objectID.ToString();
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: ground tables read failed (grounds not known)", e); t = new FarmGroundTable(); threw = true; }
        if (t.Failed || threw)
        {
            _groundFails++;
            long wait = _groundFails == 1 ? 60_000L : _groundFails == 2 ? 5 * 60_000L : 15 * 60_000L;
            _groundFailed = t; _groundRetryAt = tick + wait;
            Log($"ground tables not known (read failed {_groundFails} time(s)) — read again in {wait / 60_000} min");
        }
        else if (!t.Known) { _groundFailed = t; _groundRetryAt = tick + 60_000L; }   // nothing read yet (no hoeable tileset, no tile map): read again in a minute, not on every plant step's look
        if (t.Known)
        {
            _groundFailed = null; _groundFails = 0;
            _groundTable = t; _seedGround.Clear();
            Log($"ground tables: hoeable [{string.Join(", ", t.Hoeable)}], tilled items {t.Items.Count}, blocks [{string.Join(", ", t.Blocks.Values)}], wall blocks [{string.Join(", ", t.WallBlocks.Values)}]");
        }
        return t;
    }

    // an item's ObjectID list of a property (5.4 사실 1′: -789473209 '이 위에 놓을 수 있음', 1757427560 the refuse list); none: empty.
    // review-b10 확인 3: failed — the list could not be read (an exception), which is not 'no list'
    static List<string> PropList(ObjectID id, int prop, out bool failed)
    {
        var l = new List<string>();
        failed = false;
        try
        {
            var pr = PugDatabase.GetComponent<ObjectPropertiesCD>(id, 0);
            if (pr.IsValid && pr.TryGetList(prop, out NativeArray<ObjectID> arr, (AllocatorManager.AllocatorHandle)Allocator.Temp))
            {
                try { foreach (var o in arr) l.Add(o.ToString()); }
                finally { arr.Dispose(); }
            }
        }
        catch (Exception e) { failed = true; AIPlayerSpikeMod.LogError($"baseplan: {id} property list {prop} unreadable (not known)", e); }
        return l;
    }

    static readonly HashSet<ObjectID> _seedUnread = new HashSet<ObjectID>();   // review-b10 확인 3: seeds whose lists were not read (not known)

    /// <summary>The ground tilesets a seed grows on (its tilled ground's lists, as the plan reads them); null when not known (the ground
    /// tables or its lists not read, or no list says so).</summary>
    public static List<string> SeedGrounds(World server, Entity player, ObjectID seed)
    {
        if (seed == ObjectID.None) return null;
        var table = GroundTable(server, player);
        if (!table.Known) return null;
        var g = SeedGround(seed, table);
        return _seedUnread.Contains(seed) || g == null || g.Count == 0 ? null : g;
    }

    static List<string> SeedGround(ObjectID seed, FarmGroundTable table)
    {
        if (!table.Known) return new List<string>();
        if (_seedGround.TryGetValue(seed, out var g)) return g;
        var refuse = PropList(seed, PropRefuse, out bool bad1); var allow = PropList(seed, PropAllow, out bool bad2);
        g = AIFarmPlanFacts.Grows(seed.ToString(), refuse, allow, table);
        if (bad1 || bad2) { _seedUnread.Add(seed); Log($"ground of {seed}: its lists not read — not known"); return g; }   // not kept: read again next time
        _seedUnread.Remove(seed);
        _seedGround[seed] = g;
        Log($"ground of {seed}: [{string.Join(", ", g)}]");
        return g;
    }

    // review-b10 좋음 5 (5.4 사실 7): the ground tilesets the shovel cannot dig — Obsidian (2) and ExcavationBorder (72) the shovel itself
    // refuses (ShovelSlot), and the game's nonDiggableGroundTilesets (a member's EquipmentSlotConstantCD); kept once read
    static HashSet<string> _noDigSets;
    internal static HashSet<string> NoDigTilesets(World server, Entity player)
    {
        if (_noDigSets != null) return _noDigSets;
        var s = new HashSet<string>(StringComparer.Ordinal) { ((Tileset)2).ToString(), ((Tileset)72).ToString() };
        try
        {
            var em = server.EntityManager;
            if (player != Entity.Null && em.HasComponent<PlayerEquipment.EquipmentSlotConstantCD>(player))
            {
                var c = em.GetComponentData<PlayerEquipment.EquipmentSlotConstantCD>(player);
                if (c.nonDiggableGroundTilesets.IsCreated)
                {
                    ref var arr = ref c.nonDiggableGroundTilesets.Value;
                    for (int i = 0; i < arr.Length; i++) s.Add(arr[i].ToString());
                    _noDigSets = s;
                    Log($"ground the shovel cannot dig: [{string.Join(", ", s)}]");
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: nonDiggableGroundTilesets read failed (Obsidian · ExcavationBorder only)", e); }
        return s;
    }

    static bool IsSeedKind(World server, ObjectID id)
    {
        if (id == ObjectID.None) return false;
        if (!_isSeed.TryGetValue(id, out bool v)) _isSeed[id] = v = AIFarm.IsSeed(server, id);
        return v;
    }

    // every seed kind there is now (bags: the host's and the joined members', AIFarm.SeedsInBag; the main base's chests — the shared
    // base stock table, read first so it is filled before any member joins; with basestock off, the chests each joined member opened,
    // each chest once — the latest opening) and the ground blocks (the table's ground and wall block items) by item: the chests, the
    // members' bags and the host's bag apart (the host's bag is never taken from: words only). Bags and the
    // main base's chests only — a chest seen in a dungeon or an outpost is not fetched from, so it does not count
    static Dictionary<ObjectID, (int bag, int chest)> SeedsNow(World server, FarmGroundTable table, out Dictionary<string, (int chest, int bag, int host)> blocks)
    {
        var seeds = new Dictionary<ObjectID, (int bag, int chest)>();
        var found = new Dictionary<string, (int chest, int bag, int host)>(StringComparer.Ordinal);
        blocks = found;
        var blockSet = new HashSet<string>(table.Blocks.Values, StringComparer.Ordinal);
        foreach (var w in table.WallBlocks.Values) blockSet.Add(w);
        var chests = new Dictionary<(int x, int y, ObjectID id), AIBase.ChestMem>();
        void Chests()
        {
            foreach (var c in AIBase.BaseChests())
            {
                if (c.openedUnix == 0 || !AIBasePlanPlace.InMain(new Unity.Mathematics.int2(c.tile.x, c.tile.y))) continue;
                var key = (c.tile.x, c.tile.y, c.id);
                if (!chests.TryGetValue(key, out var had) || had.openedUnix < c.openedUnix) chests[key] = c;
            }
        }
        try { AIBaseStockReader.ReadDue(server, "farm"); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: base stock read failed", e); }
        using (AIAgent.Enter(AIAgent.All[0])) Chests();
        var bags = new List<(Entity e, bool host)>();
        var host = AIBody.HostEntity(server);
        if (host != Entity.Null && server.EntityManager.Exists(host)) bags.Add((host, true));
        foreach (var m in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(m)) continue;
            var mp = AIPlayerSpikeMod.ServerPlayerOf(m);
            if (mp != Entity.Null) bags.Add((mp, false));
        }
        void Add(string n, int chest, int bag, int hostN) { found.TryGetValue(n, out var b); found[n] = (b.chest + chest, b.bag + bag, b.host + hostN); }
        foreach (var (p, isHost) in bags)
        {
            foreach (var s in AIFarm.SeedsInBag(server, p)) { seeds.TryGetValue(s.id, out var c); seeds[s.id] = (c.bag + s.count, c.chest); }
            if (blockSet.Count > 0)
            {
                var em = server.EntityManager;
                if (em.HasBuffer<ContainedObjectsBuffer>(p))
                {
                    var buf = em.GetBuffer<ContainedObjectsBuffer>(p, true);
                    for (int i = 0; i < buf.Length; i++)
                    {
                        string n = buf[i].objectID.ToString();
                        if (buf[i].objectID == ObjectID.None || !blockSet.Contains(n)) continue;
                        int a = Math.Max(1, buf[i].amount);
                        if (isHost) Add(n, 0, 0, a); else Add(n, 0, a, 0);
                    }
                }
            }
        }
        foreach (var c in chests.Values)
            foreach (var kv in c.items)
            {
                if (kv.Value <= 0) continue;
                if (IsSeedKind(server, kv.Key)) { seeds.TryGetValue(kv.Key, out var s); seeds[kv.Key] = (s.bag, s.chest + kv.Value); }
                else { string n = kv.Key.ToString(); if (blockSet.Contains(n)) Add(n, kv.Value, 0, 0); }
            }
        return seeds;
    }

    // 5.2 '날로: 배고픔 +8, 체력 +20' — the harvest eaten raw (hunger and the raw conditions, English condition names); "" not known
    static string RawText(World server, ObjectID harvest)
    {
        if (harvest == ObjectID.None) return "";
        var parts = new List<string>();
        try
        {
            int hunger = AIFood.HungerAdd(server, harvest, 0);
            if (hunger > 0) parts.Add($"배고픔 +{hunger}");
            var eff = AICook.Effects(server, harvest, 0, false);
            var keys = new List<ConditionID>(eff.Keys);
            keys.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
            foreach (var k in keys)
            {
                string n = k.ToString();
                if (n.IndexOf("Hunger", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                parts.Add($"{n} {(eff[k] >= 0 ? "+" : "")}{eff[k]}");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"baseplan: raw effects of {harvest} unreadable", e); }
        return string.Join(", ", parts);
    }

    // B10 (4.2): what the farm triggers read every 10 s — the seed kinds now, and a seed's ground blocks (null while the grounds are not known)
    static FarmSeen FarmSeenNow(World server, BasePlanRecord request = null)
    {
        var seen = new FarmSeen { GroundOn = GroundOn };   // review-b10 꼭 1: F6 only with the ground fix on
        if (server == null || !server.IsCreated) return seen;
        foreach (var a in AIAgent.All)
        {
            if (!AIPlayerSpikeMod.IsJoined(a)) continue;
            using (AIAgent.Enter(a))
            {
                var goal = AIGoals.Goal;
                if (goal?.kind == GoalKind.Farm && (string.IsNullOrEmpty(goal.mode) || goal.mode == "hoe" || goal.mode == "plant")
                    && (string.IsNullOrEmpty(goal.where) || goal.where == "farm" || goal.where == "base")) seen.WantsField = true;
            }
        }
        var player = AIBaseArea.ReadPlayer(server, out _);   // the host's entity: no member needed (seeds in the host's bag and the base chests count)
        if (player == Entity.Null) return seen;
        var table = GroundTable(server, player);
        var seeds = SeedsNow(server, table, out var blocks);
        foreach (var s in seeds.Keys) seen.Seeds.Add(s.ToString());
        // Manual requests include the field even when other seeds are in stock.
        if (request != null && AIBasePlanFlow.HasFarmZone(request))
        {
            var input = new FarmPlanInput();
            var candidates = ReadFarmSeeds(server, player, request, new FarmFit(), seeds, input);
            seen.AddPlanSeeds(input, candidates.Values);
        }
        seen.Seeds.Sort(StringComparer.Ordinal);
        if (table.Known)
        {
            var usable = new Dictionary<string, int>(StringComparer.Ordinal);   // tileset → the chests' and members' bags' blocks (the host's bag left out)
            foreach (var ts in table.Hoeable)
                foreach (var map in new[] { table.Blocks, table.WallBlocks })
                    if (map.TryGetValue(ts, out var item) && PitBlock(item) && blocks.TryGetValue(item, out var n)) usable[ts] = (usable.TryGetValue(ts, out int u) ? u : 0) + n.chest + n.bag;
            BasePlanRecord rec = null;
            if (_set != null) { var l = LookNow(); rec = _set.Find(l.BaseId); if (rec != null && !rec.AtPoint(l.X, l.Y)) rec = null; }
            var spare = AIFarmBeds.Spare(FixesLeft(rec), usable);   // less what the fix tiles still to do take
            seen.BlocksFor = seed =>
            {
                if (!Enum.TryParse(seed ?? "", out ObjectID id) || id == ObjectID.None) return 0;
                int n = 0;
                foreach (var ts in SeedGround(id, table)) n += spare.TryGetValue(ts, out int c) ? c : 0;
                return n;
            };
        }
        return seen;
    }

    // Only a field being established needs this check. A canceled dig can leave a field rectangle over solid wall.
    static bool? FirstFarmSoil(World server, Entity player, BasePlanRecord rec)
    {
        var tr = new AITileReader(server);
        if (!tr.Ok || player == Entity.Null) return null;
        bool unread = false;
        foreach (var r in FarmRects(rec))
            for (int y = r.y1; y <= r.y2; y++)
                for (int x = r.x1; x <= r.x2; x++)
                {
                    var c = CellOf(server, player, tr, x, y);
                    if (!c.Loaded) unread = true;
                    else if (c.TopDug || c.TopGround && c.Hoeable != false) return true;
                }
        return unread ? (bool?)null : false;
    }

    // the host's entity (AIBaseArea.ReadPlayer: else a joined member's) reads the hoe table — no member needed
    static bool? FirstFarmSoil(World server, BasePlanRecord rec)
    {
        var player = AIBaseArea.ReadPlayer(server, out _);
        return player != Entity.Null ? FirstFarmSoil(server, player, rec) : null;
    }

    /// <summary>The farm plan and ground-fix text for the report's farm.plan field without one-shot fix notes; null with baseplan.off or no farm plan at the base point.</summary>
    public static string FarmReportText(World server, Entity player)
    {
        var rec = FarmRecordNow();
        if (rec == null) return null;
        return AIFarmPlanFacts.Report(rec.Farm, RootSpreadPredicate(server)) + AIFarmGroundFixRun.ReportPart(rec, null, server, player);
    }

    /// <summary>The current main base's farm plan record (null when off, unloaded, or absent).</summary>
    internal static BasePlanFarm MainFarmPlan() => FarmRecordNow()?.Farm;

    static Func<string, bool> RootSpreadPredicate(World server)
    {
        if (server == null) return null;
        return seed => AIBrain.TryItemPublic(seed ?? "", out ObjectID sid, out _) && sid != ObjectID.None
            && AIFarm.IsSeed(server, sid) && AIFarm.IsRootPlantSeed(server, sid);
    }

    /// <summary>The farm plan record of the base point the farm report part says (null: none, baseplan.off).</summary>
    static BasePlanRecord FarmRecordNow()
    {
        if (!On || _world == null || !CurrentWorldLoaded) return null;
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        return rec?.Farm == null || !rec.AtPoint(l.X, l.Y) ? null : rec;
    }

    /// <summary>The ground fix notes the farm report part says once (taken: said once), when there is that part; null none.</summary>
    public static List<string> FarmFixNotesTake(string meId)
    {
        return FarmRecordNow() == null ? null : AIFarmGroundFixRun.TakeNotes(meId);
    }

    public static void FarmFixNotesSettled(string meId, bool taken)
    {
        AIFarmGroundFixRun.NotesSettled(meId, taken);
    }

    // ------------------------------------------------------------------ B11 the farm plan for the farm goal (6.2 PlanView)

    /// <summary>B11: what AIFarm.Take lays over its snapshot — the plan, its tiles in the farm zones and each plan seed's ground tilesets
    /// (null: not known, the tile fits). review-b11 확인 6: the seeds a member would fetch are counted by AIFarm (its own chests).</summary>
    public sealed class FarmPlanNow
    {
        public string BaseId = "";
        public long RecUnix;
        public BasePlanFarm Farm;
        public readonly List<(int x, int y, string seed)> Tiles = new List<(int x, int y, string seed)>();
        public readonly Dictionary<string, List<string>> Grounds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        public readonly List<(int x1, int y1, int x2, int y2)> Zones = new List<(int x1, int y1, int x2, int y2)>();
        public readonly List<string> NoPatch = new List<string>();   // 좋음 9: the plan crops with no patch (their tiles: seed "?")
        public bool InZone(int x, int y) { foreach (var r in Zones) if (x >= r.x1 && x <= r.x2 && y >= r.y1 && y <= r.y2) return true; return false; }
        public bool Fits(string seed, string tileset)
        {
            if (string.IsNullOrEmpty(seed) || seed == FarmPlanView.NoPatch)
            {
                foreach (var c in Farm.Crops) if (c.Tiles > 0 && (seed != FarmPlanView.NoPatch || NoPatch.Contains(c.Seed)) && Fits(c.Seed, tileset)) return true;
                return false;
            }
            return !Grounds.TryGetValue(seed, out var g) || g == null || g.Contains(tileset ?? "");
        }
    }
    const int PlanTileMax = 1024;          // the plan tiles read for a farm goal at most (no patch: the zone tiles)
    static FarmPlanNow _planNow; static string _planNowKey = ""; static float _planNowAt;

    // Active main-base design record for the current world and base origin; null when off, world not loaded, or origin mismatch.
    internal static BasePlanRecord ActiveMainRecord(out BasePlanLook l)
    {
        l = default;
        if (!On || _world == null || !CurrentWorldLoaded) return null;
        l = LookNow(); var rec = _set.Find(l.BaseId);
        return rec == null || !rec.AtPoint(l.X, l.Y) ? null : rec;
    }

    internal static bool IsFarmZone(BasePlanZone z) => z != null && z.Kind == "farm";

    // Single usable-farm-zone predicate over a zone list (used for single-tile checks and captured lists in Adopt).
    internal static bool InUsableFarmZone(IList<BasePlanZone> zones, Unity.Mathematics.int2 t)
    {
        if (zones == null) return false;
        for (int i = 0; i < zones.Count; i++)
            if (IsFarmZone(zones[i]) && zones[i].ContainsUsable(t.x, t.y)) return true;
        return false;
    }

    // Active design of the base point for a member in the main base or standing in a usable farm zone (which may extend past InMain) — null otherwise.
    static BasePlanRecord FarmRecAt(Unity.Mathematics.int2 meTile, out BasePlanLook l)
    {
        var rec = ActiveMainRecord(out l);
        return rec != null && InBaseOrFarm(rec, meTile) ? rec : null;
    }

    /// <summary>A tile of the base for the ground fix's walk: in the main base, or in a usable farm zone of this record (the farm zones may reach
    /// past the main base's range, as FarmRecAt takes them).</summary>
    internal static bool InBaseOrFarm(BasePlanRecord rec, Unity.Mathematics.int2 t)
        => AIBasePlanPlace.InMain(t) || (rec != null && InUsableFarmZone(rec.Zones, t));

    /// <summary>Predicate for tiles inside any usable farm zone of the main base's active design (null when baseplan is off, the world is
    /// not loaded yet, or the base point has no active design). Captures the farm-zone list once outside loop callers such as Adopt.</summary>
    public static Func<Unity.Mathematics.int2, bool> MainFarmZonePred()
    {
        var rec = ActiveMainRecord(out _);
        if (rec == null) return null;
        var farmZones = new List<BasePlanZone>();
        for (int i = 0; i < rec.Zones.Count; i++)
            if (IsFarmZone(rec.Zones[i])) farmZones.Add(rec.Zones[i]);
        if (farmZones.Count == 0) return null;
        return t => InUsableFarmZone(farmZones, t);
    }

    static IEnumerable<(int x1, int y1, int x2, int y2)> FarmRects(BasePlanRecord rec)
    {
        foreach (var z in rec.Zones)
        {
            if (z.Kind != "farm") continue;
            if (z.Inside == null) { foreach (var r in z.Rects) yield return r; }
            else { foreach (var r in z.Inside) yield return (r.x0, r.y, r.x1, r.y); }
        }
    }

    /// <summary>
    /// review-b11 확인 4 · 좋음 10 (6.2 조건 '설계 있음'): a design of the base point with a farm zone and no farm plan to go by (none yet,
    /// its judgement on its way or resting, every crop cut) — the hoe stays inside the farm zones (the tile → whether it may be tilled).
    /// An empty set holds off hoeing at a designed base until it has a field. Null keeps the usual hoeing outside the designed base.
    /// </summary>
    public static Func<int, int, bool> FarmZoneOnly(Unity.Mathematics.int2 meTile)
    {
        var rects = FarmZoneRects(meTile);
        if (rects == null) return null;
        return (x, y) => { foreach (var r in rects) if (x >= r.x1 && x <= r.x2 && y >= r.y1 && y <= r.y2) return true; return false; };
    }

    /// <summary>The main base's farm room for new plots by its design: the farm plan's tiles when there is a plan, else the farm zones'
    /// tiles (none while the first field is not ready: the design is asked for it). Null with baseplan.off or no design of the base point
    /// now (the base's own tiles then).</summary>
    public static Func<int, int, bool> FarmRoomOfMain(World server, Entity player)
    {
        var rects = ZonesOfMain(out var l);
        if (rects == null) return null;
        if (rects.Count == 0) return (x, y) => false;
        var now = FarmPlanAt(server, player, new Unity.Mathematics.int2(l.X, l.Y));   // read at the base point: inside the main base
        if (now != null)
        {
            var tiles = new HashSet<(int x, int y)>();
            foreach (var t in now.Tiles) tiles.Add((t.x, t.y));
            return (x, y) => tiles.Contains((x, y));
        }
        return (x, y) => AIFarmScope.InRects(rects, new Unity.Mathematics.int2(x, y));
    }

    /// <summary>The main base's farm zones by its design now, for a farm answer's where (AIFarmPlotBook.OutsideFarmRoom): the zones' rects
    /// (the plan's tiles lie in them), none while the first field is not decided; null with baseplan.off or no design of the base point now
    /// (the base's own tiles then).</summary>
    public static List<(int x1, int y1, int x2, int y2)> FarmZonesOfMain() => ZonesOfMain(out _);
    // the main base's farm room by its design, the one rule FarmRoomOfMain (the hoe) and FarmZonesOfMain (an answer's where) read: null with
    // baseplan.off or no design of the base point now, none while the first field is not ready, else the farm zones' rects (l: the base point)
    static List<(int x1, int y1, int x2, int y2)> ZonesOfMain(out BasePlanLook l)
    {
        l = default;
        if (!On || _world == null || !CurrentWorldLoaded) return null;
        l = LookNow(); var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return null;
        if (AIBasePlanFlow.FirstFarmReady(rec, null) != true) return new List<(int x1, int y1, int x2, int y2)>();
        return new List<(int x1, int y1, int x2, int y2)>(FarmRects(rec));
    }

    /// <summary>The main base's farm room as its design has it now, for the farm step with nothing to till (no farm plan read): the first
    /// field being asked for, or the farm zones (with the farm plan being judged). Null with baseplan.off or no design of the base point.</summary>
    public static string FarmRoomLine()
    {
        if (!On || _world == null || !CurrentWorldLoaded) return null;
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return null;
        if (AIBasePlanFlow.FirstFarmReady(rec, null) != true) return "기다림: 기지 설계가 첫 밭 자리를 정하는 중(첫 밭) — 그동안 다른 일";
        return _brain != null && _brain.Pending(AIBasePlanFlow.FarmPlan, l.BaseId) ? "밭 구역 칸에서 일굼, 기지 설계가 밭 계획을 정하는 중" : "밭 구역 칸에서 일굼";
    }

    /// <summary>True when the current base design already has a farm plan (even if Total is 0 after refit) or is still preparing/judging one (distinct from snap.plan == null).</summary>
    internal static bool FarmPlanExistsOrPending()
    {
        if (!On || _world == null || !CurrentWorldLoaded) return false;
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return false;
        return AIBasePlanFlow.HasFarmPlanOrPending(rec, _brain != null && _brain.Pending(AIBasePlanFlow.FarmPlan, l.BaseId));
    }

    /// <summary>The farm zones' rects FarmZoneOnly goes by (a design, no farm plan to go by) — null otherwise. HEAD 추가 고침: the walk to
    /// the zone when no tile to till is in view (the farm script's ZoneOnlyWalk).</summary>
    public static List<(int x1, int y1, int x2, int y2)> FarmZoneRects(Unity.Mathematics.int2 meTile)
    {
        var rec = FarmRecAt(meTile, out _);
        if (rec == null) return null;
        if (AIBasePlanFlow.FirstFarmReady(rec, null) != true) return new List<(int x1, int y1, int x2, int y2)>();
        if (rec.Farm != null && rec.Farm.Total > 0) return null;
        return new List<(int x1, int y1, int x2, int y2)>(FarmRects(rec));
    }

    /// <summary>
    /// B11 (6.2 조건: 스위치 켬, 설계 있음, InMainBase M7): the farm plan of the main base for a member at meTile — null with
    /// baseplan.off, no design or farm plan of the base point now, or the member outside the main base and its farm zones (AIFarm as
    /// before). Kept 2 s. review-b11 확인 5: a plan whose zones moved gets its ground fit made again here (one read).
    /// </summary>
    public static FarmPlanNow FarmPlanAt(World server, Entity player, Unity.Mathematics.int2 meTile)
    {
        var rec = FarmRecAt(meTile, out var l);
        if (rec?.Farm == null || rec.Farm.Total <= 0 || AIBasePlanFlow.FirstFarmReady(rec, null) != true) return null;
        if (rec.Farm.Refit)
        {
            FarmFit fit;
            using (AIFrameProf.S("baseplan.farm")) FarmFacts(server, player, rec, out fit);
            var warn = AIBasePlanFlow.RefitFarm(rec.Farm, fit);
            Log($"farm plan {l.BaseId}: the zones moved — the ground fit made again{(fit.Known && fit.ZoneKnown ? "" : " (not known: the zone for every crop)")}: {AIFarmPlanFacts.Report(rec.Farm)}{(warn.Count > 0 ? " — " + string.Join(" | ", warn) : "")}");
            Save(null);
            if (rec.Farm.Total <= 0) return null;
        }
        var zones = new List<(int x1, int y1, int x2, int y2)>(FarmRects(rec));
        string key = FarmPlanView.StructuralKey(rec.Farm, zones, l.BaseId, rec.Unix);
        float t = Time.realtimeSinceStartup;
        if (_planNow != null && _planNowKey == key && t - _planNowAt < 2f) return _planNow;
        var n = new FarmPlanNow { BaseId = l.BaseId ?? "", RecUnix = rec.Unix, Farm = rec.Farm };
        n.Zones.AddRange(zones);
        n.NoPatch.AddRange(FarmPlanView.NoPatchCrops(rec.Farm));
        var zoneTiles = new List<(int x, int y)>();
        if (rec.Farm.Patches.Count == 0 || n.NoPatch.Count > 0)
            foreach (var r in n.Zones)
                for (int y = r.y2; y >= r.y1 && zoneTiles.Count < PlanTileMax; y--)
                    for (int x = r.x1; x <= r.x2 && zoneTiles.Count < PlanTileMax; x++) zoneTiles.Add((x, y));
        n.Tiles.AddRange(FarmPlanView.PlanTiles(rec.Farm, n.InZone, zoneTiles, PlanTileMax));
        var table = GroundTable(server, player);
        foreach (var c in rec.Farm.Crops)
        {
            if (string.IsNullOrEmpty(c.Seed) || n.Grounds.ContainsKey(c.Seed)) continue;
            List<string> g = null;
            if (table.Known && Enum.TryParse(c.Seed, out ObjectID id) && id != ObjectID.None)
            {
                g = SeedGround(id, table);
                if (_seedUnread.Contains(id)) g = null;   // its lists not read: not known (review-b10 확인 3)
            }
            n.Grounds[c.Seed] = g;
        }
        bool settled = FarmPlanView.SettleGrounds(n.Grounds);   // review-b11 꼭 3: every list read empty — not known, as B10's Settle
        bool sameKey = _planNowKey == key && _planNow != null;
        if (!sameKey) Log($"farm plan for the farm goal {l.BaseId}: {n.Tiles.Count} plan tile(s){(rec.Farm.Patches.Count == 0 ? " (no patch: the zone)" : $" in {rec.Farm.Patches.Count} patch(es)")}{(n.NoPatch.Count > 0 ? $", the zone's other tiles for {string.Join(", ", n.NoPatch)} (no patch)" : "")}, grounds {(!table.Known ? "not known" : settled ? "not known (every list read empty)" : "known")}");
        _planNow = n; _planNowKey = key; _planNowAt = t;
        return n;
    }

    /// <summary>B11 (6.2 넓히기 줄 G9 · N3): the farm goal's line when the zones have no tile left to till and the plan wants more — the
    /// open dig jobs (planned · doing · paused), else the widen judgement on its way; "" with neither.</summary>
    public static string FarmWidenLine(Unity.Mathematics.int2 me)
    {
        if (!On || !CurrentWorldLoaded) return "";
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return "";
        if (AIAgent.Cur != null) _farmWaiter[AIAgent.Cur.Name] = Time.realtimeSinceStartup;   // 기지 넓히기 W2 (H1): a farm worker waiting on the widening (the farm key's waiting member)
        int n = 0; (int x, int y) near = default; float best = float.MaxValue;
        foreach (var d in rec.Digs)
        {
            if (d.State != BasePlanDig.Planned && d.State != BasePlanDig.Doing && d.State != BasePlanDig.Paused) continue;
            foreach (var r in d.Todo)
                for (int x = r.x0; x <= r.x1; x++)
                {
                    n++;
                    float dist = Unity.Mathematics.math.distance(new Unity.Mathematics.float2(x, r.y), (Unity.Mathematics.float2)me);
                    if (dist < best) { best = dist; near = (x, r.y); }
                }
        }
        // review-b11 좋음 11 · 기지 넓히기 W4: the words as they are — the job is dug now (its progress n/m); with baseplan-dig.off it waits, open
        if (n > 0) { var wj = AIBaseWiden.Job(rec); return $"{(wj != null ? AIBaseWiden.Line(wj) : "기지 넓히기 캐는 중")}, 가까운 칸 ({near.x},{near.y}) — 밭 구역에 더 일굴 칸이 없음{(DigOn ? "" : "(캐기 꺼짐 — 일감은 열어 둠)")}"; }
        if (_brain.Pending(AIBasePlanFlow.BasePlan, l.BaseId)) return "기다림: 기지 넓히기 판단 기다림 — 밭 구역에 더 일굴 칸이 없음";
        return "";
    }

    public const string FarmHelp = "/ai base 밭 · /ai base 밭 다시";

    /// <summary>B10 F5 (4.2): '/ai base 밭 [다시]' (AIBase.Command, only with the switch on — off: the list, as before).</summary>
    public static void FarmHostCommand(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 4 ? parts[3].ToLowerInvariant() : "";
        if (!CurrentWorldLoaded) { AIPlayerSpikeMod.Reply("밭 계획: 아직 읽지 못함(조금 뒤 다시)"); return; }
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        bool here = rec != null && rec.AtPoint(l.X, l.Y);
        if (sub == "" || sub == "보기") { AIPlayerSpikeMod.Reply((here && rec.Farm != null ? AIFarmPlanFacts.Report(rec.Farm) : "밭 계획 없음") + " · " + FarmHelp); return; }
        if (sub != "다시") { AIPlayerSpikeMod.Reply("밭 계획: " + FarmHelp); return; }
        if (!here) { AIPlayerSpikeMod.Reply("밭 계획: 기지 설계가 먼저 있어야 함 — /ai base 설계"); return; }
        var ready = AIBasePlanFlow.FirstFarmReady(rec, () => FirstFarmSoil(server, rec));
        if (ready == null) { AIPlayerSpikeMod.Reply("밭 계획: 첫 밭이 준비되면 씨앗을 확인해 정할게"); return; }
        long now = NowMs;
        if (ready == false)
        {
            var first = _brain.FirstFarmHost(rec, l, now, UnixSec);
            Log($"F5 first farm: {first}");
            AIPlayerSpikeMod.Reply(first == JudgeTrig.Limited ? $"밭 계획: 이번 한 시간 기지 설계 판단 {AIBasePlanFlow.HourJudges}번을 다 써서 지금은 못 함"
                : first == JudgeTrig.Refused || first == null ? "밭 계획: 첫 밭 자리 판단을 시작하지 못함"
                : first == JudgeTrig.Merged ? "밭 계획: 진행 중인 기지 설계를 마치고 첫 밭을 확인할게"
                : "밭 계획: 먼저 기지에 첫 밭 자리를 정할게");
            return;
        }
        if (FarmSeenNow(server, rec).Seeds.Count == 0) { AIPlayerSpikeMod.Reply("밭 계획: " + BasePlanFarmWords.NoSeeds); return; }
        var tr = _brain.Farm(l, JudgeWhy.HostAgain, now, "F5 host", host: true);
        Log($"F5 host again: {tr}");
        long left = Math.Max(1, (_brain.Flow.NextAllowed(AIBasePlanFlow.FarmPlan, l.BaseId, JudgeWhy.HostAgain, now) - now + 999) / 1000);
        AIPlayerSpikeMod.Reply(tr == JudgeTrig.Later ? $"밭 계획: 방금 판단했음 — {left}초 뒤 다시 정할게" : tr == JudgeTrig.Merged ? "밭 계획: 이미 정하는 중"
            : tr == JudgeTrig.Limited ? $"밭 계획: 이번 한 시간 판단 {AIBasePlanFlow.HourJudges}번을 다 써서 지금은 못 함" : tr == JudgeTrig.Refused || tr == null ? "밭 계획: 판단을 받지 못함" : "밭 계획: 다시 정할게");
    }

    internal static string RequestMemberFarmRedesign(World server, BasePlanLook l, long now, bool reread, bool alsoBase, out bool tried, out bool deferredToBase)
    {
        tried = false;
        deferredToBase = false;
        var rec = _set?.Find(l.BaseId);
        bool here = rec != null && rec.AtPoint(l.X, l.Y);
        if (!here)
        {
            if (alsoBase)
            {
                deferredToBase = true;
                return "본 기지 설계가 없어 기지 설계부터 시작함(밭 계획은 첫 밭과 씨앗이 준비되면 자동 판단)";
            }
            return "밭 계획: 기지 설계가 먼저 있어야 함";
        }
        var ready = AIBasePlanFlow.FirstFarmReady(rec, () => FirstFarmSoil(server, rec));
        if (ready != true)
            return "밭 계획: 첫 밭 자리가 아직 준비되지 않아 다시 정하지 못함";
        if (FarmSeenNow(server, rec).Seeds.Count == 0)
            return "밭 계획: " + BasePlanFarmWords.NoSeeds;
        var tr = _brain.PlanPrefFarm(l, now, reread: reread);
        Log($"plan_pref farm redesign: {tr}");
        tried = tr == JudgeTrig.Queued || tr == JudgeTrig.Later || tr == JudgeTrig.Restarted || tr == JudgeTrig.Merged;
        long left = Math.Max(1, (_brain.Flow.NextAllowed(AIBasePlanFlow.FarmPlan, l.BaseId, JudgeWhy.HostAgain, now) - now + 999) / 1000);
        switch (tr)
        {
            case JudgeTrig.Later: return $"밭 계획: 방금 판단했음({left}초 뒤 다시 정함)";
            case JudgeTrig.Merged: return "밭 계획: 진행 중인 판단에 합쳐 다시 정함";
            case JudgeTrig.Limited: return $"밭 계획: 이번 한 시간 판단 {AIBasePlanFlow.HourJudges}번을 다 써서 지금은 못 함";
            case JudgeTrig.Refused: case null: return "밭 계획: 판단을 받지 못함";
            default: return "밭 계획 다시 정함";
        }
    }

    /// <summary>F8: a member's answer "farm_plan": "again" (AIPlanner.ApplyFarmPlanAsk) — the main base's farm plan judged again for the
    /// seeds now (BasePlanBrain.FarmMemberAsk: the host gap, the 4 an hour; the same seeds on the plan already judged for them start
    /// nothing: the words name the asking member's own seeds — mine — and what that plan made of them). The words go to the member's next
    /// report; the judgement's end goes to it later (TellFarmAskDone).</summary>
    public static FarmAskReply FarmMemberAsk(World server, AIAgent member, IReadOnlyList<string> mine)
    {
        if (!On || _world == null || !CurrentWorldLoaded) return new FarmAskReply(FarmAskReplyKind.Off);
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return new FarmAskReply(FarmAskReplyKind.NoDesign);
        var seen = FarmSeenNow(server, rec);
        if (seen.Seeds.Count == 0) return new FarmAskReply(FarmAskReplyKind.NoSeeds);
        var kinds = new List<string>();
        foreach (var s in seen.Seeds) if (rec.Farm == null || !rec.Farm.KeepSeeds.Contains(s)) kinds.Add(s);
        long now = NowMs;
        var tr = _brain.FarmMemberAsk(rec, l, now, UnixSec, member?.Id, kinds, out var end, () => FirstFarmSoil(server, rec));
        Log($"F8 member {member?.Name} asks the farm plan again: {(tr?.ToString() ?? end.ToString())}");
        if (end == FarmAskEnd.Same)
            return new FarmAskReply(FarmAskReplyKind.Same, _brain.MemberAskedAgo(l.BaseId, rec.Farm?.Unix ?? -1, kinds, UnixSec), BasePlanFarmWords.SeedPlaces(rec.Farm, mine != null && mine.Count > 0 ? mine : kinds));
        if (end == FarmAskEnd.NoField) return new FarmAskReply(FarmAskReplyKind.NoField);
        if (end == FarmAskEnd.FieldWait) return new FarmAskReply(FarmAskReplyKind.FieldWait);
        if (tr == null) return new FarmAskReply(FarmAskReplyKind.NoDesign);
        long left = Math.Max(1, (_brain.Flow.NextAllowed(AIBasePlanFlow.FarmPlan, l.BaseId, JudgeWhy.HostAgain, now) - now + 999) / 1000);
        return new FarmAskReply(FarmAskReplyKind.Asked, trig: tr.Value, leftSec: left);
    }

    /// <summary>Minutes since a member-asked farm judgement of the main base ended on its plan now with every one of these seed kinds
    /// in that ask; -1 when not so (AIFarmPlotBook.SeedsUnfit: then the fact says so and leaves out how to ask).</summary>
    public static long FarmMemberAskedAgo(IEnumerable<string> seeds)
    {
        if (!On || _brain == null || _set == null || !CurrentWorldLoaded) return -1;
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y)) return -1;
        return _brain.MemberAskedAgo(l.BaseId, rec.Farm?.Unix ?? -1, seeds, UnixSec);
    }

    // the ends of member-asked farm judgements: each to the member who asked, in its next report (one not in the world: logged)
    static void TellFarmAskDone()
    {
        if (_brain == null || _brain.MemberAskDone.Count == 0) return;
        foreach (var (id, done) in _brain.MemberAskDone)
        {
            var a = AIAgent.ById(id);
            Log($"F8 judgement end for {(a?.Name ?? id)}: {AIBasePlanFlow.FormatFarmAskDone(done)}");
            if (a == null) continue;
            using (AIAgent.Enter(a)) AIPlanner.AddEventRecord(EventRecord.BaseWorldFarmAskDone(done), force: true);
        }
        _brain.MemberAskDone.Clear();
    }

    // ------------------------------------------------------------------ deep farm_plan integration (F9 · F10 · snapshot · status)

    // Disk-confirmed F9 watermarks per (baseId, member): seeded on load and advanced only when AIBasePlanWrites confirms a save.
    static readonly Dictionary<(string baseId, string member), long> _farmDeepSavedApplied = new Dictionary<(string baseId, string member), long>();

    static void ResetFarmDeepSavedApplied() => _farmDeepSavedApplied.Clear();

    static void SeedFarmDeepSavedApplied(AIBasePlanSet set)
    {
        _farmDeepSavedApplied.Clear();
        if (set == null) return;
        foreach (var b in set.Bases)
        {
            if (b?.FarmDeep == null) continue;
            string bid = b.BaseId ?? Main;
            foreach (var kv in b.FarmDeep.Applied)
                _farmDeepSavedApplied[(bid, kv.Key)] = kv.Value;
        }
    }

    static bool HasUnsavedFarmDeepApplied()
    {
        if (_set == null) return false;
        foreach (var b in _set.Bases)
        {
            if (b?.FarmDeep == null) continue;
            string bid = b.BaseId ?? Main;
            foreach (var kv in b.FarmDeep.Applied)
                if (!_farmDeepSavedApplied.TryGetValue((bid, kv.Key), out long saved) || kv.Value > saved)
                    return true;
        }
        return false;
    }

    static void OnPlanSaved(string setPath, string setText)
    {
        if (_world == null || _set == null || string.IsNullOrEmpty(setText)) return;
        if (!string.Equals(setPath, System.IO.Path.Combine(Dir(_world), AIBasePlanSet.FileName), StringComparison.Ordinal)) return;
        if (!HasUnsavedFarmDeepApplied()) return;
        if (AIBasePlanSet.TryRead(setText, out var savedSet) != AIBasePlanSet.ReadResult.Ok || savedSet == null) return;
        foreach (var b in savedSet.Bases)
        {
            if (b?.FarmDeep == null) continue;
            string bid = b.BaseId ?? Main;
            foreach (var kv in b.FarmDeep.Applied)
                if (!_farmDeepSavedApplied.TryGetValue((bid, kv.Key), out long prev) || kv.Value > prev)
                    _farmDeepSavedApplied[(bid, kv.Key)] = kv.Value;
        }
    }

    /// <summary>Accepts a base-hub farm_request envelope under AIBasePlan.On and AIHubPolicyGame.HubOn.</summary>
    public static void TakeHubFarmRequest(World server, HubReply hub)
    {
        if (!On || !AIHubPolicyGame.HubOn)
        {
            if (!AIHubPolicyGame.HubOn) ClearPendingHubFarmRequests();
            return;
        }
        if (hub == null || hub.FarmReqAt <= 0 || string.IsNullOrWhiteSpace(hub.FarmReqWhy)) return;
        if (!CurrentWorldLoaded || !AIBase.BasesLoaded(_world)) return;
        var l = LookNow();
        var rec = _set.Find(l.BaseId);
        var tr = _brain.FarmDeepAccept(rec, l, AIBasePlanFlow.HubFarmMember, hub.FarmReqAt, hub.FarmReqWhy, NowMs, UnixSec, out bool changed, () => FirstFarmSoil(server, rec));
        bool brainChanged = _brain.TakeChanged();
        if (changed || brainChanged)
        {
            Log($"F9 hub farm_request accepted at={hub.FarmReqAt} why='{hub.FarmReqWhy}' trig={(tr.HasValue ? tr.Value.ToString() : "queued_only")}");
            Save(null);
        }
    }

    /// <summary>Clears any queued hub farm_request entries when the base hub is disabled.</summary>
    public static void ClearPendingHubFarmRequests()
    {
        if (_set == null || _brain == null || !CurrentWorldLoaded) return;
        bool any = false;
        foreach (var b in _set.Bases)
        {
            if (_brain.ClearPendingHubFarmRequests(b))
                any = true;
        }
        bool brainChanged = _brain.TakeChanged();
        if (any || brainChanged)
            Save(null);
    }

    /// <summary>Returns the world_facts.farm.deep summary for the shared hub watermark (null when baseplan is off or not loaded).</summary>
    public static WorldFarmDeepFacts FarmDeepStatus()
    {
        if (!On || !CurrentWorldLoaded || !AIBase.BasesLoaded(_world)) return null;
        var l = LookNow();
        var rec = _set.Find(l.BaseId);
        if (rec == null || !rec.AtPoint(l.X, l.Y))
            return new WorldFarmDeepFacts { Applied = 0, CooldownLeftS = 0, ExpandStatus = "none", ExpandWhy = "", PlanWhy = "", PlanAt = 0 };
        long applied = 0;
        if (rec.FarmDeep != null
            && rec.FarmDeep.Applied.TryGetValue(AIBasePlanFlow.HubFarmMember, out long memApplied)
            && _farmDeepSavedApplied.TryGetValue((rec.BaseId ?? Main, AIBasePlanFlow.HubFarmMember), out long savedApplied))
            applied = Math.Min(memApplied, savedApplied);
        int cooldownLeftS = 0;
        if (rec.FarmDeep != null && rec.FarmDeep.LastRunUnix > 0)
        {
            long elapsed = UnixSec - rec.FarmDeep.LastRunUnix;
            if (elapsed < AIBasePlanFlow.FarmDeepCooldownSec)
                cooldownLeftS = (int)Math.Max(0, AIBasePlanFlow.FarmDeepCooldownSec - elapsed);
        }
        AIBasePlanFlow.ExpandStatusOf(rec, _brain, l.BaseId, out string expandStatus, out string expandWhy);
        return new WorldFarmDeepFacts
        {
            Applied = applied,
            CooldownLeftS = cooldownLeftS,
            ExpandStatus = expandStatus,
            ExpandWhy = expandWhy,
            PlanWhy = rec.Farm?.Why ?? "",
            PlanAt = rec.Farm?.Unix ?? 0,
        };
    }

    static FarmSnapshotData FarmSnapshotBuild(World server, Entity player, BasePlanRecord rec, FarmPlanInput facts, FarmFit fit, string triggerWhy, out List<(string Member, long At)> deepConsumed)
    {
        deepConsumed = new List<(string Member, long At)>();
        var snap = new FarmSnapshotData
        {
            V = 1,
            Trigger = triggerWhy ?? "",
            MemberCount = facts != null ? facts.Members : 0,
            FarmRoom = facts != null ? facts.FarmRoom : -1,
            DigOn = fit != null ? fit.DigOn : DigOn,
            GroundOn = fit != null ? fit.GroundOn : GroundOn,
            MaxFixes = AIFarmBeds.MaxFixes,
            PrevPlan = rec?.Farm,
        };
        foreach (var m in AIAgent.All)
            if (AIPlayerSpikeMod.IsJoined(m) && !string.IsNullOrEmpty(m.Id) && !snap.Members.Contains(m.Id))
                snap.Members.Add(m.Id);
        if (snap.Members.Count == 0)
            foreach (var m in AIAgent.All)
            {
                var st = AIPlayerSpikeMod.StateOf(m)._stage;
                if (st != AIPlayerSpikeMod.Stage.Disabled && st != AIPlayerSpikeMod.Stage.Stopped && !string.IsNullOrEmpty(m.Id) && !snap.Members.Contains(m.Id))
                    snap.Members.Add(m.Id);
            }
        if (facts != null) snap.Prefs.AddRange(facts.HostNotes);
        if (rec?.FarmDeep != null)
        {
            foreach (var p in rec.FarmDeep.Pending)
            {
                if (p == null || string.IsNullOrEmpty(p.Member) || p.At <= 0) continue;
                snap.DeepRequests.Add(new BasePlanFarmDeepReq { Member = p.Member, At = p.At, Why = p.Why });
                deepConsumed.Add((p.Member, p.At));
            }
        }
        AIBasePlanFlow.ExpandStatusOf(rec, _brain, rec?.BaseId ?? Main, out snap.ExpandStatus, out snap.ExpandWhy);
        try
        {
            var stSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var st in AIShare.BaseBoardStations(s => s != null && AIBaseStockReader.BaseOf(s.X, s.Y) == Main))
                if (!string.IsNullOrEmpty(st.Kind) && stSeen.Add(st.Kind)) snap.Stations.Add(st.Kind);
            snap.Stations.Sort(StringComparer.Ordinal);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm snapshot stations read failed", e); }

        if (facts != null)
        {
            foreach (var s in facts.Seeds)
            {
                var ss = new FarmSnapshotSeed
                {
                    Seed = s.Seed, Crop = s.Crop, Bag = s.Bag, Chest = s.Chest, Planted = s.Planted,
                };
                if (fit != null) ss.Grounds.AddRange(fit.Grounds(s.Seed));
                snap.Seeds.Add(ss);
            }
        }

        try
        {
            var memChests = new Dictionary<(int x, int y, ObjectID id), AIBase.ChestMem>();
            using (AIAgent.Enter(AIAgent.All[0]))
            {
                foreach (var c in AIBase.BaseChests())
                {
                    if (!AIBasePlanPlace.InMain(new Unity.Mathematics.int2(c.tile.x, c.tile.y))) continue;
                    var key = (c.tile.x, c.tile.y, c.id);
                    if (!memChests.TryGetValue(key, out var had) || had.openedUnix < c.openedUnix) memChests[key] = c;
                }
            }
            var em = server.EntityManager;
            var loadedKeys = new HashSet<(int x, int y, ObjectID id)>();
            var cookedMap = new Dictionary<(string food, string primary, string secondary, int rarity, bool goldenPair), int>();
            foreach (var e in AIBaseStockReader.ChestEntities(server))
            {
                var t = AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position);
                if (!AIBasePlanPlace.InMain(t)) continue;
                var v = AIBase.View(server, e, Unity.Mathematics.float3.zero);
                if (v == null) continue;
                loadedKeys.Add((t.x, t.y, v.id));
                var buf = em.GetBuffer<ContainedObjectsBuffer>(v.entity, true);
                for (int i = v.start; i < v.start + v.slots && i < buf.Length; i++)
                {
                    var x = buf[i];
                    if (x.objectID == ObjectID.None) continue;
                    ObjectInfo info = PugDatabase.GetObjectInfo(x.objectID, x.variation) ?? PugDatabase.GetObjectInfo(x.objectID);
                    int n = info != null && !info.isStackable ? 1 : Math.Max(1, x.amount);
                    if (AICook.IsCookedFood(server, x.objectID, x.variation))
                    {
                        ObjectID prim = CookedFoodCD.GetPrimaryIngredientFromVariation(x.variation);
                        ObjectID sec = CookedFoodCD.GetSecondaryIngredientFromVariation(x.variation);
                        int rarity = info != null ? (int)info.rarity : 0;
                        bool goldenPair = CookedFoodCD.IngredientShouldBePrimary(prim) && CookedFoodCD.IngredientShouldBePrimary(sec);
                        var ck = (x.objectID.ToString(), prim == ObjectID.None ? "" : prim.ToString(), sec == ObjectID.None ? "" : sec.ToString(), rarity, goldenPair);
                        cookedMap[ck] = (cookedMap.TryGetValue(ck, out int prev) ? prev : 0) + n;
                    }
                    else
                    {
                        string name = x.objectID.ToString();
                        snap.ChestItems[name] = (snap.ChestItems.TryGetValue(name, out int prev) ? prev : 0) + n;
                    }
                }
            }
            foreach (var kv in memChests)
            {
                if (loadedKeys.Contains(kv.Key)) continue;
                snap.UnloadedChests++;
                if (kv.Value.openedUnix == 0) continue;
                foreach (var it in kv.Value.items)
                {
                    if (it.Value <= 0 || AICook.IsCookedFood(server, it.Key, 0)) continue;
                    string name = it.Key.ToString();
                    snap.ChestItems[name] = (snap.ChestItems.TryGetValue(name, out int prev) ? prev : 0) + it.Value;
                }
            }
            var cookedList = new List<FarmSnapshotCooked>(cookedMap.Count);
            foreach (var kv in cookedMap)
                cookedList.Add(new FarmSnapshotCooked { Food = kv.Key.food, Primary = kv.Key.primary, Secondary = kv.Key.secondary, Rarity = kv.Key.rarity, GoldenPair = kv.Key.goldenPair, Count = kv.Value });
            cookedList.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.Food, b.Food); if (c != 0) return c;
                c = string.CompareOrdinal(a.Primary, b.Primary); if (c != 0) return c;
                c = string.CompareOrdinal(a.Secondary, b.Secondary); if (c != 0) return c;
                c = a.Rarity.CompareTo(b.Rarity); if (c != 0) return c;
                return a.GoldenPair.CompareTo(b.GoldenPair);
            });
            snap.Cooked.AddRange(cookedList);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: farm snapshot chests read failed", e); }

        if (fit != null)
        {
            foreach (var bp in fit.BlockParts)
            {
                if (string.IsNullOrEmpty(bp.Tileset)) continue;
                snap.Blocks.TryGetValue(bp.Tileset, out var cur);
                snap.Blocks[bp.Tileset] = (cur.chest + Math.Max(0, bp.Chest), cur.bag + Math.Max(0, bp.Bag), cur.host + Math.Max(0, bp.Host));
            }
            foreach (var rg in fit.Region) if (!string.IsNullOrEmpty(rg)) snap.RegionGrounds.Add(rg);
            snap.RegionGrounds.Sort(StringComparer.Ordinal);
        }

        var prevBeds = new List<FarmBed>();
        snap.HasPrevBeds = true;
        if (facts != null)
            foreach (var pb in facts.PreviousBeds)
                if (pb.bed != null && AIFarmBeds.InZone(fit, pb.bed))
                {
                    prevBeds.Add(pb.bed);
                    snap.PrevBeds.Add((pb.bed, pb.done));
                }
        snap.BedMapText = AIFarmBeds.MapText(fit, prevBeds);
        if (rec?.Farm?.LastWarnings != null) snap.PrevWarnings.AddRange(rec.Farm.LastWarnings);
        return snap;
    }

    static FarmFit FarmZoneLandFit(World server, Entity player, BasePlanRecord rec)
    {
        var fit = new FarmFit { Known = true, GroundOn = GroundOn, DigOn = DigOn };
        var tr = new AITileReader(server);
        if (!tr.Ok) { fit.Known = false; fit.ZoneKnown = false; return fit; }
        var zone = new HashSet<(int x, int y)>();
        foreach (var r in FarmRects(rec))
            for (int y = r.y1; y <= r.y2 && zone.Count < FarmZoneMax; y++)
                for (int x = r.x1; x <= r.x2 && zone.Count < FarmZoneMax; x++)
                    zone.Add((x, y));
        foreach (var p in zone)
        {
            var c = CellOf(server, player, tr, p.x, p.y);
            if (!c.Loaded) { fit.Known = false; fit.ZoneKnown = false; return fit; }
            if (c.TopDug || c.TopGround)
                fit.Zone.Add(new FarmZoneTile { X = p.x, Y = p.y, Code = c.TopDug ? 'd' : '.', Ground = c.TopTileset ?? "" });
        }
        return fit;
    }

    /// <summary>F10: checks whether farm excavation expanded the zone's land-coordinate hash and triggers a single farm_plan recomputation.</summary>
    static void FarmExpandDoneLook(World server, BasePlanRecord rec, BasePlanLook l)
    {
        if (server == null || !server.IsCreated || rec == null || l == null || _brain == null) return;
        if (!rec.AtPoint(l.X, l.Y) || rec.Farm == null || !AIBasePlanFlow.HasFarmZone(rec)) return;
        if (_brain.IsPartial(l.BaseId) || _brain.Pending(AIBasePlanFlow.BasePlan, l.BaseId) || _brain.Pending(AIBasePlanFlow.FarmPlan, l.BaseId)) return;
        bool hasOpenFarmDig = AIBasePlanFlow.HasOpenFarmDig(rec);
        if (hasOpenFarmDig) return;
        var player = AIBaseArea.ReadPlayer(server, out _);
        if (player == Entity.Null) return;
        FarmFit fit;
        using (AIFrameProf.S("baseplan.farm")) fit = FarmZoneLandFit(server, player, rec);
        if (!fit.ZoneKnown || fit.Zone.Count == 0) return;
        string hash = AIFarmBeds.ComputeZoneCoordHash(fit, out int tileCount);
        _brain.FarmExpandDone(rec, l, hash, tileCount, hasOpenFarmDig, NowMs);
    }
}
