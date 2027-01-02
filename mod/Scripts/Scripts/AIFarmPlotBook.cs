// AIFarmPlotBook — the game side of the world's shared field (Core/AIFarmPlots.cs, AIPlayers/<world>/farm-plots.json).
// Every member tends every plot of the field, whoever dug it. The ledger is read once per world (the tiles noted before it
// could be read are put in), written 5 s later off the game thread (AIBatchWriter) and at once when the world is left
// (AIPlacedWallBook.FlushNow). A broken file is kept as .bad and the ledger starts empty; the members fill it again by what
// they see. New plots come from the farm room of the base tended (the plan's tiles, the farm zone's tiles, the ground inside the
// base); when the room runs short the base design is asked for it.
//   Note / Has / Tiles   plot tiles inside a base: dug by a member (AIFarm.NotePlot), dug-up ground seen in a base (Adopt); a tile
//                        outside every base is not noted; a ledger tile outside every base is kept but is no field (Field takes a base's only)
//   ObserveGone          a plot in view without dug-up ground twice in a row is forgotten
//   ForgetFilled         a plot the ground fix filled (no dug-up ground now) is forgotten at once (GroundFixSkill's done)
//   Pick / Field         the field to tend now (Core AIFarmScope over the world's bases) and its tiles
//   Adopt                the dug-up ground in view inside a base put into the ledger, and the ledger's plots in view looked at
//                        (AIFarmPlots.See) (every 5 s, from AIFarm.Observe)
//   See                  a plot in view as AIFarm.Take read it, noted as its last look
//   LastSeen             the field's plots out of a member's view as any member last saw them (the report's farm.last_seen)
//   Spots / BaseToWalk   where new plots may be dug (the base's farm room); from outside every base, the walk to the base first
//   OutsideFarmRoom      a farm answer whose where tiles lie all outside the bases' farm room (the main base's farm zones with its
//                        design, else the base's own tiles) is not taken
//   PlanWait / SeedsUnfit the widening on its way, else seeds that fit no plan tile (tiles left, the plan all tilled, or tiles left that
//                        no tile can take now): the fact and how a member asks for the plan made again (the answer's "farm_plan")
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static class AIFarmPlotBook
{
    public const float ReadAgainSeconds = 5f;
    public const int SaveDelayMs = 5000;
    static string _world;
    static AIFarmPlots _book = new AIFarmPlots();
    static bool _read, _broken;
    static float _readAt = -999f;
    static readonly Dictionary<string, AIBatchWriter> Writers = new Dictionary<string, AIBatchWriter>(StringComparer.Ordinal);

    public static string PathOf(string world) => System.IO.Path.Combine(Application.persistentDataPath, AIFarmPlots.RelPath(world));

    static AIBatchWriter WriterFor(string path)
    {
        if (!Writers.TryGetValue(path, out var wr))
            Writers[path] = wr = new AIBatchWriter(SaveDelayMs, (p, text) =>
            {
                if (!AIBasePlanStore.SaveText(p, text, AIPlacedWalls.DiskFiles(null))) throw new System.IO.IOException($"{AIFarmPlots.FileName} not saved to {p}");
            });
        return wr;
    }

    static AIFarmPlots Book()
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        if (_world != w && _world != null && Writers.TryGetValue(PathOf(_world), out var left)) left.Flush(e => AIPlayerSpikeMod.LogError("FARMPLOTS: save on leaving the world failed", e));
        if (_world != w) { _world = w; _book = new AIFarmPlots(); _read = false; _broken = false; _readAt = -999f; }
        float now = Time.realtimeSinceStartup;
        if (!_read && w != "" && now - _readAt >= ReadAgainSeconds)
        {
            _readAt = now;
            var load = AIFarmPlots.TryLoad(PathOf(w), AIPlacedWalls.DiskFiles(AIPlayerSpikeMod.Log), out var fromFile);
            if (load == AIBasePlanStore.Load.Read || load == AIBasePlanStore.Load.None || load == AIBasePlanStore.Load.Bad)
            {
                fromFile.Merge(_book);
                _book = fromFile; _read = true; _broken = load == AIBasePlanStore.Load.Bad;
                AIPlayerSpikeMod.Log($"FARMPLOTS: {PathOf(w)} {(load == AIBasePlanStore.Load.Read ? "read" : load == AIBasePlanStore.Load.Bad ? "broken (kept as .bad): the field starts empty and is filled again by what the members see" : "not there yet")} — {_book.Count} plot(s)");
                if (_book.Count > 0) Save();
            }
        }
        return _book;
    }

    static void Save()
    {
        if (!_read || string.IsNullOrEmpty(_world)) return;
        WriterFor(PathOf(_world)).Post(PathOf(_world), _book.Write(), e => AIPlayerSpikeMod.LogError("FARMPLOTS: save failed", e));
    }

    // the world left (AIPlacedWallBook.FlushNow): the waiting 5 s batch written at once; the last looks dropped (crops do not grow
    // while the world is closed, the clock of the looks goes on)
    public static void FlushNow()
    {
        try { if (_world != null && Writers.TryGetValue(PathOf(_world), out var wr)) wr.Flush(e => AIPlayerSpikeMod.LogError("FARMPLOTS: save on leaving the world failed", e)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("FARMPLOTS: flush failed", e); }
        _book.ForgetLooks();
    }

    public static int Count => Book().Count;
    public static bool Has(int2 t) => Book().Has(t);
    public static IEnumerable<int2> Tiles => Book().Tiles;
    public static long SinceOf(int2 t) => Book().SinceOf(t);

    /// <summary>A plot tile noted in the world's field (inside a base only); true when it is new.</summary>
    public static bool Note(int2 t, string why)
    {
        var b = Book();
        if (BaseAt(t) < 0) { AIPlayerSpikeMod.Log($"FARM: plot ({t.x},{t.y}) outside every base not noted (the field is the bases' only; {why})"); return false; }
        if (!b.Note(t, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) return false;
        AIPlayerSpikeMod.Log($"FARM: plot ({t.x},{t.y}) in the field ({why}); field {b.Count} plot(s)");
        Save();
        return true;
    }

    /// <summary>A plot tile in view: dug-up ground keeps it; without it twice in a row it is forgotten (true).</summary>
    public static bool ObserveGone(int2 t, bool dug)
    {
        var b = Book();
        if (!b.ObserveGone(t, dug)) return false;
        AIPlayerSpikeMod.Log($"FARM: plot ({t.x},{t.y}) seen without dug-up ground (flattened or built over); forgotten from the field");
        Save();
        return true;
    }

    /// <summary>A plot tile the ground fix filled (no dug-up ground on it now) forgotten at once, not after ObserveGone's two looks: the
    /// plan view counts an untilled plan tile as the hoe's room only when it is no plot (AIFarmPlotOrder.PlanRoom). True when it was one.</summary>
    public static bool ForgetFilled(int2 t)
    {
        if (!Book().Forget(t)) return false;
        AIPlayerSpikeMod.Log($"FARM: plot ({t.x},{t.y}) filled by the ground fix (no dug-up ground); forgotten from the field");
        Save();
        return true;
    }

    /// <summary>The test command: the whole field forgotten.</summary>
    public static int Clear(string by)
    {
        int n = Book().Clear();
        AIPlayerSpikeMod.Log($"FARM: {n} plot(s) of the field forgotten by {by} (/ai farm forget, test)");
        Save();
        return n;
    }

    // ------------------------------------------------------------------ the field from what a member sees

    static int _hostHoeFrame = -1;
    static string _hostHoeWorld;
    static Unity.NetCode.NetworkTick _hostHoeTick = Unity.NetCode.NetworkTick.Invalid;
    static bool _hostHoeTickInit;
    static float _hostHoeSeenAt = -999f;
    static Entity _cachedHost;
    static World _cachedHostWorld;
    static readonly Dictionary<int2, bool> _prevHoeTileDug = new Dictionary<int2, bool>();
    static string _occErr;

    static void ResetHostHoe(World server, string worldId, Entity host)
    {
        _hostHoeWorld = worldId;
        _cachedHostWorld = server;
        _cachedHost = host;
        _hostHoeTick = Unity.NetCode.NetworkTick.Invalid;
        _hostHoeTickInit = false;
        _hostHoeSeenAt = -999f;
        _prevHoeTileDug.Clear();
    }

    static bool TryReadOccupancy(World server, Entity viewer, out HashSet<int2> blocked, out HashSet<int2> occupied)
    {
        blocked = null; occupied = null;
        if (server == null) return false;
        try
        {
            blocked = AIObjects.BlockedInView(server, viewer, out _);
            occupied = AIObjects.OccupiedInView(server, viewer);
            if (blocked == null || occupied == null) return false;
            _occErr = null;
            return true;
        }
        catch (Exception e)
        {
            string msg = e.GetType().Name + ": " + e.Message;
            if (_occErr != msg)
            {
                _occErr = msg;
                AIPlayerSpikeMod.LogError("FARM: occupancy read failed; deferring plot adoption", e);
            }
            return false;
        }
    }

    static void SnapshotHoeRegion(AITileReader tr, int2 start, int k)
    {
        _prevHoeTileDug.Clear();
        if (!tr.Ok || k <= 1) return;
        for (int dx = -1; dx <= k; dx++)
            for (int dy = -1; dy <= k; dy++)
            {
                var t = new int2(start.x + dx, start.y + dy);
                tr.Read(t, out var cell);
                _prevHoeTileDug[t] = cell.HasDug;
            }
    }

    // Watches the local host player's GhostEffectEventBuffer once per frame for HoeSlot DigGround events and adopts newly hoed base tiles.
    public static void ObserveHostHoe(World server)
    {
        int frame = Time.frameCount;
        if (_hostHoeFrame == frame) return;
        _hostHoeFrame = frame;
        if (server == null || !server.IsCreated) return;
        string w = AIPlayerSpikeMod.WorldId ?? "";
        bool resetNeeded = w != _hostHoeWorld || !ReferenceEquals(_cachedHostWorld, server);
        var em = server.EntityManager;
        Entity host = resetNeeded ? Entity.Null : _cachedHost;
        if (host == Entity.Null || !AIBody.IsHostEntity(server, host))
        {
            host = AIBody.HostEntity(server);
            if (resetNeeded || host != _cachedHost)
                ResetHostHoe(server, w, host);
        }
        if (host == Entity.Null || !em.Exists(host)) return;

        float now = Time.realtimeSinceStartup;
        bool holdingHoe = false;
        bool holdingShovel = false;
        if (em.HasComponent<PlayerEquipment.EquipmentSlotCD>(host))
        {
            var st = em.GetComponentData<PlayerEquipment.EquipmentSlotCD>(host).slotType;
            holdingHoe = st == PlayerEquipment.EquipmentSlotType.HoeSlot;
            holdingShovel = st == PlayerEquipment.EquipmentSlotType.ShovelSlot;
            if (holdingHoe) _hostHoeSeenAt = now;
            else if (holdingShovel) _hostHoeSeenAt = -999f;
        }
        bool recentHoe = holdingHoe || (!holdingShovel && now - _hostHoeSeenAt <= 1f);
        if (!recentHoe) _prevHoeTileDug.Clear();

        AIFarm.ToolRange hoeRange = default;
        bool hasMultiHoe = false;
        if (holdingHoe && em.HasComponent<EquippedObjectCD>(host))
        {
            hoeRange = AIFarm.ReadToolRange(server, host, em.GetComponentData<EquippedObjectCD>(host).containedObject);
            hasMultiHoe = hoeRange.Read && hoeRange.K > 1 && hoeRange.GameStartRead;
        }

        if (!em.HasBuffer<GhostEffectEventBuffer>(host))
        {
            if (hasMultiHoe) SnapshotHoeRegion(new AITileReader(server), hoeRange.GameStart, hoeRange.K);
            return;
        }
        var buf = em.GetBuffer<GhostEffectEventBuffer>(host, true);

        // First observation after world/server/host reset: record baseline tick only, never adopt past buffered events.
        if (!_hostHoeTickInit)
        {
            var initMax = Unity.NetCode.NetworkTick.Invalid;
            for (int i = 0; i < buf.Length; i++)
            {
                var ev = buf[i];
                if (!ev.Tick.IsValid) continue;
                if (!initMax.IsValid || ev.Tick.IsNewerThan(initMax)) initMax = ev.Tick;
            }
            _hostHoeTick = initMax;
            _hostHoeTickInit = true;
            if (hasMultiHoe) SnapshotHoeRegion(new AITileReader(server), hoeRange.GameStart, hoeRange.K);
            return;
        }
        if (buf.Length == 0)
        {
            if (hasMultiHoe) SnapshotHoeRegion(new AITileReader(server), hoeRange.GameStart, hoeRange.K);
            return;
        }

        var maxTick = _hostHoeTick;
        bool hasNewDig = false;
        for (int i = 0; i < buf.Length; i++)
        {
            var ev = buf[i];
            if (!ev.Tick.IsValid) continue;
            if (_hostHoeTick.IsValid && !ev.Tick.IsNewerThan(_hostHoeTick)) continue;
            if (!maxTick.IsValid || ev.Tick.IsNewerThan(maxTick)) maxTick = ev.Tick;
            if (ev.value.effectID == EffectID.DigGround) hasNewDig = true;
        }
        if (!hasNewDig || !recentHoe)
        {
            _hostHoeTick = maxTick;
            if (hasMultiHoe) SnapshotHoeRegion(new AITileReader(server), hoeRange.GameStart, hoeRange.K);
            return;
        }

        var cand = new List<int2>();
        for (int i = 0; i < buf.Length; i++)
        {
            var ev = buf[i];
            if (!ev.Tick.IsValid) continue;
            if (_hostHoeTick.IsValid && !ev.Tick.IsNewerThan(_hostHoeTick)) continue;
            if (ev.value.effectID != EffectID.DigGround) continue;
            var t = AIBody.TileOf(ev.value.position1);
            if (!cand.Contains(t)) cand.Add(t);
        }
        _hostHoeTick = maxTick;

        var tr = new AITileReader(server);
        if (!tr.Ok) return;

        // Multi-tile hoes can overflow GhostEffectEventBuffer (capacity 3); include placement-square tiles that newly transitioned from undug to dug.
        if (hasMultiHoe)
        {
            foreach (var t in AIFarmRange.Tiles(hoeRange.GameStart, hoeRange.K))
                if (!cand.Contains(t) && _prevHoeTileDug.TryGetValue(t, out bool wasDug) && !wasDug)
                    cand.Add(t);
        }
        if (cand.Count == 0)
        {
            if (hasMultiHoe) SnapshotHoeRegion(tr, hoeRange.GameStart, hoeRange.K);
            return;
        }

        if (!TryReadOccupancy(server, host, out var blocked, out var occupied))
        {
            if (hasMultiHoe) SnapshotHoeRegion(tr, hoeRange.GameStart, hoeRange.K);
            return;
        }
        var crops = AIFarm.CropsInView(server, AIBody.Pos(server, host));
        var b = Book();
        var baseAt = MakeBaseAt(BaseList(out _));
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int added = 0;
        for (int i = 0; i < cand.Count; i++)
        {
            var t = cand[i];
            if (b.Has(t)) continue;
            tr.Read(t, out var cell);
            if (!cell.HasDug || cell.Top.tileType == TileType.pit) continue;
            bool inBase = baseAt(t) >= 0;
            bool hasCrop = crops != null && crops.ContainsKey(t);
            bool blockedTile = t.Equals(int2.zero)
                || blocked.Contains(t)
                || (!hasCrop && occupied.Contains(t));
            if (!AIFarmAdoptRule.ShouldAdopt(inBase, blockedTile, inFarmZone: false, hasCrop: hasCrop, isWatered: false, hostHoed: true)) continue;
            if (b.Note(t, unix)) added++;
        }
        if (added > 0)
        {
            AIPlayerSpikeMod.Log($"FARM: {added} host-hoed tile(s) joined the field; field {b.Count} plot(s)");
            Save();
        }
        if (hasMultiHoe) SnapshotHoeRegion(tr, hoeRange.GameStart, hoeRange.K);
    }

    // AIFarm.Observe (every 5 s): adopts dug-up tiles in view that satisfy AIFarmAdoptRule (in base, not blocked by core/object, and in farm zone / has crop / watered),
    // and notes how every plot of the ledger in view looks now.
    public static void Adopt(World server, Entity player, AITileReader tr, float3 pos, AIViewRect view)
    {
        if (!TryReadOccupancy(server, player, out var blocked, out var occupied)) return;
        var b = Book(); int n = 0;
        var baseAt = MakeBaseAt(BaseList(out _), out var inMainFarm);
        var crops = AIFarm.CropsInView(server, pos);
        float now = Time.realtimeSinceStartup;
        for (int x = view.X0; x <= view.X1; x++)
            for (int z = view.Y0; z <= view.Y1; z++)
            {
                var t = new int2(x, z);
                if (!AIVision.CanSee(pos, t) || !AIFarm.IsDug(tr, t)) continue;
                AIFarm.Crop crop = default;
                bool hasCrop = crops != null && crops.TryGetValue(t, out crop);
                bool isWatered = AIFarm.IsWatered(tr, t);
                if (!b.Has(t))
                {
                    bool inBase = baseAt(t) >= 0;
                    bool blockedTile = t.Equals(int2.zero)
                        || blocked.Contains(t)
                        || (!hasCrop && occupied.Contains(t));
                    bool inFarmZone = inMainFarm != null && inMainFarm(t);
                    if (!AIFarmAdoptRule.ShouldAdopt(inBase, blockedTile, inFarmZone, hasCrop, isWatered, hostHoed: false)) continue;
                    if (b.Note(t, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) n++;
                }
                b.See(t, AIFarmRoots.Covered(tr, t, true, hasCrop), hasCrop, crop.ripe, isWatered, AIFarm.SecondsLeft(crop, isWatered), now);
            }
        if (n == 0) return;
        AIPlayerSpikeMod.Log($"FARM: {n} dug-up tile(s) in view inside a base joined the field; field {b.Count} plot(s)");
        Save();
    }

    /// <summary>The last looks at the plots out of the member's view now, of the whole field it tends (Snap.field, as the report's growing, dry and ripe).</summary>
    public static FarmLastSeen LastSeen(AIFarm.Snap s, float now) => Book().LastSeen(s.field, t => AIVision.CanSee(s.me, t), now);

    /// <summary>A plot in view as just read (Core AIFarmPlots.See).</summary>
    public static void See(int2 t, bool covered, bool crop, bool ripe, bool watered, float left, float now) => Book().See(t, covered, crop, ripe, watered, left, now);

    // a crop on dug-up ground (a plant or a growing one, the seed stage included; Core AIFarmCropRule)
    public static bool FieldCrop(World server, Entity e) => CropFacts(server, e, out bool plant, out bool growing, out _, out bool dug) && AIFarmCropRule.FieldCrop(plant, growing, dug);
    // such a crop that has not finished growing: left to grow, whoever planted it
    public static bool FieldUnripe(World server, Entity e) => CropFacts(server, e, out bool plant, out bool growing, out bool finished, out bool dug) && AIFarmCropRule.FieldUnripe(plant, growing, finished, dug);
    static bool CropFacts(World server, Entity e, out bool plant, out bool growing, out bool finished, out bool dug)
    {
        var em = server.EntityManager;
        plant = em.HasComponent<PlantCD>(e); growing = em.HasComponent<GrowingCD>(e); finished = em.HasComponent<HasFinishedGrowingCD>(e); dug = false;
        if (!plant && !growing || !em.HasComponent<Unity.Transforms.LocalTransform>(e)) return false;
        dug = AIFarm.IsDug(new AITileReader(server), AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(e).Position));
        return true;
    }

    // ------------------------------------------------------------------ the field to tend

    static List<ShareBase> BaseList(out List<int2> points)
    {
        var l = new List<ShareBase>(); points = new List<int2>();
        foreach (var b in AIBase.WorldBases()) { l.Add(new ShareBase(b.id, b.main, b.x, b.y)); points.Add(new int2(b.x, b.y)); }
        return l;
    }

    // Single tile-to-base predicate shared across BaseAt, Adopt, Pick, and OutsideFarmRoom so usable farm zones of the main base
    // always belong to the main base (including tiles outside base range or overlapping an outpost).
    private static Func<int2, int> MakeBaseAt(List<ShareBase> bases) => MakeBaseAt(bases, out _);
    private static Func<int2, int> MakeBaseAt(List<ShareBase> bases, out Func<int2, bool> mainFarm)
    {
        int mainIdx = bases.FindIndex(b => b.Main);
        var inMainFarm = mainIdx >= 0 ? AIBasePlan.MainFarmZonePred() : null;
        mainFarm = inMainFarm;
        return t => AIFarmScope.BaseAtWithFarm(
            AIShareBases.IndexAt(bases, t.x, t.y, AIBase.StandRadius),
            mainIdx,
            inMainFarm != null && inMainFarm(t));
    }

    /// <summary>The index of the base a tile is in (the world's base list, main first), -1: in none.</summary>
    public static int BaseAt(int2 t) => MakeBaseAt(BaseList(out _))(t);

    /// <summary>The field to tend for a member at me (Core AIFarmScope.Choose).</summary>
    public static AIFarmScope.Pick Pick(int2 me, out Func<int2, int> baseAt)
    {
        var l = BaseList(out var points);
        baseAt = MakeBaseAt(l);
        return AIFarmScope.Choose(me, points, baseAt);
    }

    /// <summary>The plot tiles of the field to tend for a member at me.</summary>
    public static List<int2> Field(int2 me) => Field(me, out _);
    public static List<int2> Field(int2 me, out AIFarmScope.Pick pick)
    {
        pick = Pick(me, out var baseAt);
        return AIFarmScope.Tiles(pick, baseAt, Book().Tiles);
    }

    /// <summary>A farm answer whose where (rect, tile, region) tiles lie all outside the bases' farm room: not taken — the words why (null:
    /// no such where: none, farm, base, or a tile in the room; Core AIFarmScope.NoneInRoom). The room: inside a base, and for the main base
    /// with a design its farm zones (the plan's tiles lie in them; none while the first field is not decided: AIBasePlan.FarmZonesOfMain);
    /// a base with no design (baseplan.off, an outpost): its own tiles. By the step's mode (Core AIFarmScope.WhereCheckOf): water and harvest
    /// take a plot of the field inside a base too, fill is not checked.</summary>
    public static string OutsideFarmRoom(string where, string mode = null)
    {
        var check = AIFarmScope.WhereCheckOf(mode);
        if (string.IsNullOrEmpty(where) || check == AIFarmScope.WhereCheck.None) return null;
        var tiles = AIFarm.AreaTiles(where);
        if (tiles.Count == 0) return null;
        var bases = BaseList(out _);
        int main = bases.FindIndex(b => b.Main);
        var zones = main >= 0 ? AIBasePlan.FarmZonesOfMain() : null;
        Func<int2, int> baseAt = MakeBaseAt(bases);
        Func<int2, bool> isPlot = check == AIFarmScope.WhereCheck.RoomOrPlot ? (Func<int2, bool>)(t => Book().Has(t)) : null;
        bool refused = AIFarmScope.NoneInRoom(tiles, baseAt, zones != null ? main : -1, t => zones != null && AIFarmScope.InRects(zones, t), isPlot);
        bool inBase = tiles.Exists(t => baseAt(t) >= 0);
        AIPlayerSpikeMod.Log($"FARM: where check {where} mode {(string.IsNullOrEmpty(mode) ? "-" : mode)}: {tiles.Count} tile(s), in a base {tiles.FindAll(t => baseAt(t) >= 0).Count}, main base zones {(zones == null ? "none (no design)" : zones.Count == 0 ? "none yet (first field)" : AIFarmScope.RectsText(zones))}{(isPlot != null ? $", field plots {tiles.FindAll(t => isPlot(t)).Count}" : "")} — {(refused ? "refused" : "taken")}");
        if (!refused) return null;
        string plots = isPlot != null ? "·밭 칸" : "";
        string why = !inBase ? "기지 밖" : zones == null || zones.Count == 0 ? $"밭 계획 자리{plots} 밖(기지 설계가 첫 밭 자리를 정하는 중)" : $"밭 계획 자리(밭 구역 {AIFarmScope.RectsText(zones)}){plots} 밖";
        return $"밭은 기지 안 밭 계획 자리에서만 일굼 — {where}는 {why}이라 밭으로 삼지 않음(where를 비우거나 farm으로 두면 기지 밭에서 일함)";
    }

    /// <summary>The field's spots for a member at me: the farm room of the base picked — for the main base its design's (the plan's
    /// tiles, else the farm zones' tiles: AIBasePlan.FarmRoomOfMain; none from outside it: the walk in), else the base's own tiles.</summary>
    public static Func<int2, bool> Spots(World server, Entity player, int2 me)
    {
        var pick = Pick(me, out var baseAt);
        var l = AIBase.WorldBases();
        bool main = pick.Index >= 0 && pick.Index < l.Count && l[pick.Index].main;
        var room = main ? AIBasePlan.FarmRoomOfMain(server, player) : null;
        if (room != null && baseAt(me) < 0) room = (x, y) => false;   // outside the base: the walk into it first (BaseToWalk), then the plan's path
        return t => room != null ? room(t.x, t.y) : baseAt(t) == pick.Index;
    }

    public const string FarmPlanAskHint = "밭 계획을 이 씨앗에 맞게 다시 정하게 하려면 답에 \"farm_plan\": \"again\"";

    /// <summary>The farm goal with the plan ends (and is refused) when nothing is left for this member on a plan tile and nothing ripe or
    /// dry is in view, once the field is known (FarmPlanView.EndsSeen: plots of the plan's zones out of view keep it open until the field is
    /// seen — every plot in view or checked in this goal step, a plot with no way to it too), inside a wide base range too. The plan is
    /// there only inside the main base (AIBasePlan.FarmPlanAt): outside every base the field's own rule walks to the base first.</summary>
    public static bool PlanEnds(AIFarm.Snap s, bool fieldSeen) => s?.plan != null && s.plan.EndsSeen(s.ripe.Count, s.dry.Count, fieldSeen) && AIFarmRoots.ToCut(s).Count == 0;
    /// <summary>The plan keeps the farm goal whatever the field's own rule says: fix tiles this member can do now (FarmPlanView.GroundTodo,
    /// the same count as PlanEnds' NothingLeft).</summary>
    public static bool PlanKeeps(AIFarm.Snap s) => s?.plan != null && s.plan.GroundKeeps;
    /// <summary>The plan end's facts: the plots a big root covers left out of this step, the empty plan tiles with no seed to have.</summary>
    public static string EndFacts(AIFarm.Snap s) => AIFarmRoots.LeftFact(s) + AIFarmSeedFetch.NoSeedFact(s);
    /// <summary>The member stands outside every base (the shared base judgement).</summary>
    public static bool Away(AIFarm.Snap s) => s != null && BaseAt(AIBody.TileOf(s.me)) < 0;

    /// <summary>What the farm goal with the plan says when nothing is left for this member (CanFarm's refusal, GoalDone's end, the hoe
    /// step's room fact): widening, a blocked ground fix, or seeds that fit no plan tile.</summary>
    public static string PlanWait(AIFarm.Snap s, out List<string> shovelItems, bool toolFacts = true)
    {
        shovelItems = null;
        if (s?.plan == null) return null;
        string widen = s.plan.Room == 0 && s.plan.Left > 0 ? AIBasePlan.FarmWidenLine(AIBody.TileOf(s.me)) : "";
        if (s.plan.GroundFixLeft > 0 && s.plan.GroundTodo == 0 && !string.IsNullOrEmpty(s.plan.GroundFixBlockedWhy))
        {
            string why = s.plan.GroundFixBlockedWhy;
            if (toolFacts && s.plan.GroundFixNoShovel)
            {
                string fact = AIFarmGroundFixRun.ShovelFact(s.server, s.player, true, out shovelItems);
                if (fact != "") why = fact;
            }
            if (widen != "" && !s.plan.GroundFixNoShovel) return widen;
            string blocked = $"바닥 고르기 남은 {s.plan.GroundFixLeft}칸을 지금 할 수 없음({why})";
            return widen == "" ? blocked : blocked + " — " + widen;
        }
        return widen != "" ? widen : SeedsUnfit(s);
    }

    /// <summary>When this member's seeds (keep_seeds left out) fit no plan tile (FarmPlanView.Stuck) — the plan all tilled and planted
    /// with seeds past it, plan tiles left to till and none for these seeds, or plan tiles left that no tile can take now with no widening
    /// on its way — the fact: the plan's tiles and the seeds left, and how the member asks for the plan made again (the answer's
    /// "farm_plan", AIPlanner.ApplyFarmPlanAsk), or, when a member's ask was judged on this plan with these seeds already
    /// (AIBasePlan.FarmMemberAskedAgo), that instead of how to ask. null otherwise (no seed past the plan, something to do, the widening
    /// on its way).</summary>
    public static string SeedsUnfit(AIFarm.Snap s)
    {
        if (s?.plan == null || s.planNow?.Farm == null) return null;
        var stuck = s.plan.Stuck(s.plan.Room == 0 && s.plan.Left > 0 && AIBasePlan.FarmWidenLine(AIBody.TileOf(s.me)) != "");
        if (stuck == FarmStuck.None) return null;
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (s.seeds != null)
            foreach (var x in s.seeds) { string k = x.id.ToString(); if (x.count > 0 && !s.planNow.Farm.KeepSeeds.Contains(k)) kinds[k] = (kinds.TryGetValue(k, out int n) ? n : 0) + x.count; }
        if (kinds.Count == 0) return null;
        var parts = new List<string>();
        foreach (var k in kinds) parts.Add($"{k.Key} {k.Value}");
        string seeds = string.Join(", ", parts);
        string state = stuck == FarmStuck.Tilled ? "밭 계획 칸은 다 일궈 이 씨앗을 심을 칸 없음"
            : stuck == FarmStuck.NoRoom ? $"남은 계획 칸 {s.plan.Left}칸은 지금 일굴 수 있는 칸이 없음(기지 넓히기 일감·판단도 없음)"
            : $"남은 계획 칸 {s.plan.Room}칸에 맞는 씨앗이 없음";
        // the ask first, the seed list last: a long list cut by the report's length keeps how to ask
        return $"{state} — {AskAgain(kinds.Keys)}, 남은 씨앗: {seeds}";
    }

    /// <summary>How a member asks for the plan made again for these seeds (the answer's "farm_plan"), or, when a member's ask was judged on
    /// this plan with these seeds already (AIBasePlan.FarmMemberAskedAgo), that instead.</summary>
    public static string AskAgain(IEnumerable<string> seeds)
    {
        long ago = AIBasePlan.FarmMemberAskedAgo(seeds);
        return ago >= 0 ? $"이 씨앗들을 보고 {ago}분 전 이미 다시 정한 계획임" : FarmPlanAskHint;
    }

    /// <summary>A member outside every base: the point of the base its field is, where the walk goes (the base's farm room — plan tiles,
    /// farm zone, base tiles — is read once inside it) for a farm goal with no where of its own tiles (none, farm, base). False inside a
    /// base.</summary>
    public static bool BaseToWalk(AIFarm.Snap s, out int2 at)
    {
        at = default;
        string gw = AIBrain.Goal?.where;
        if (!(string.IsNullOrEmpty(gw) || gw == "farm" || gw == "base")) return false;
        if (s == null || s.plan != null || s.zoneOnly != null || !Away(s)) return false;   // with the plan: the plan's tile walk
        at = PickPoint(s.pick);
        return true;
    }

    /// <summary>The farm room of the base tended, for a hoe step with nothing to till (", 기지 밭 자리: …"): from outside the base, that
    /// base and the walk there; with the plan, its counts and the widen request waited on, or the seeds that fit no plan tile and how to ask for the plan again; else the
    /// main base's design (the first field asked for, the farm zones) or the base's own ground.</summary>
    public static string RoomFact(AIFarm.Snap s, out List<string> shovelItems)
    {
        shovelItems = null;
        if (s == null) return "";
        var at = PickPoint(s.pick);
        if (s.plan == null && s.zoneOnly == null && BaseAt(AIBody.TileOf(s.me)) < 0)
            return $", 기지 밭 자리: 새 밭 칸은 기지 ({at.x},{at.y})의 밭 자리에서 일굼 — where를 비우거나 farm으로 두면 그 기지로 가서 일굼";
        if (s.plan != null)
        {
            string wait = PlanWait(s, out shovelItems) ?? "";
            return $", 기지 밭 자리: 밭 계획 {s.planNow.Farm.Total}칸 중 일군 칸 {s.plan.Tilled}, 남은 계획 칸 {s.plan.Room}{(wait != "" ? " — " + wait : "")}";
        }
        var l = AIBase.WorldBases();
        string design = s.pick.Index >= 0 && s.pick.Index < l.Count && l[s.pick.Index].main ? AIBasePlan.FarmRoomLine() : null;
        return $", 기지 밭 자리: {design ?? "기지 범위 안 땅 — 화면 안 기지 범위에 일굴 땅 없음"}";
    }

    /// <summary>The base point of the field picked, else me.</summary>
    public static int2 PickPoint(AIFarmScope.Pick p)
    {
        var l = AIBase.WorldBases();
        return p.Index >= 0 && p.Index < l.Count ? new int2(l[p.Index].x, l[p.Index].y) : p.Me;
    }
}
