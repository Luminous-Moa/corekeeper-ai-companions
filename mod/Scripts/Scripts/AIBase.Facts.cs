// AIBase.Facts — read-only report snapshot builder for chest, base, station, inventory and seed facts (Core/AIReportStock).
// Reads only from the pre-captured ReportFacts.StockSnap and world/memory state; never calls AIChestStock or AIChestWay.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIBase
{
    internal static ReportStockFacts StockFactsGather(World server, Entity player, ReportFacts f)
    {
        float3 pos = f.O.pos;
        var snap = f.StockSnap;
        var stockChests = snap?.Chests ?? new List<StockChest>();
        var stockMems = snap?.Mems ?? new List<ChestMem>();
        var stockParts = snap?.Parts ?? new List<StockPart>();

        var stock = new ReportStockFacts
        {
            AsOfUnix = f.Unix,
            Scopes = new List<StockPart>(stockParts),
            Team = f.Team,
            StandingBaseId = f.StandingBaseId ?? "",
            BaseBounds = f.BaseBounds != null ? new List<StockBaseBound>(f.BaseBounds) : new List<StockBaseBound>(),
            Targeted = f.TargetedChestTiles != null ? new List<(int x, int y)>(f.TargetedChestTiles) : new List<(int, int)>(),
            TargetedTakes = f.TargetedTakes != null ? new List<(string item, int x, int y)>(f.TargetedTakes) : new List<(string, int, int)>(),
        };

        // base + outposts + area part (from pre-captured ReportFacts values)
        var sb0 = f.StandingBase;
        var worldBases = f.WorldBases ?? new List<(string id, bool main, int x, int y, long unix, string by)>();
        stock.Base = new StockBaseFacts
        {
            HasWhere = true,
            MainSet = f.BaseMainSet,
            MainX = f.BaseTile.x,
            MainY = f.BaseTile.y,
            MainBy = f.BaseMainBy ?? "",
            Distance = (int)math.round(math.distance(pos.xz, (float2)f.BaseTile)),
            Area = f.BaseArea,
            PlanPrefs = f.BasePlanPrefs,
        };
        foreach (var ob in worldBases)
        {
            if (ob.main) continue;
            stock.Base.Outposts.Add(new StockOutpostFact
            {
                Id = ob.id,
                By = ob.by,
                X = ob.x,
                Y = ob.y,
                Dist = math.distance(pos.xz, new float2(ob.x, ob.y)),
                Standing = !sb0.main && sb0.x == ob.x && sb0.y == ob.y,
            });
        }

        // chests (sorted nearest first, matching report.chests order) + outside_lines
        var paired = new List<(StockChest sc, ChestMem mem, float dist)>(stockChests.Count);
        for (int i = 0; i < stockChests.Count && i < stockMems.Count; i++)
        {
            var sc = stockChests[i];
            var mem = stockMems[i];
            paired.Add((sc, mem, math.distance(pos.xz, (float2)mem.tile)));
        }
        paired.Sort((a, b) => a.dist.CompareTo(b.dist));

        var shown = f.TeamShown;
        foreach (var p in paired)
        {
            var sc = p.sc;
            var mem = p.mem;
            bool inBase = !string.IsNullOrEmpty(sc.BaseId);
            var peerSeal = !inBase ? AIReportStock.FindPeerSeal(f.ChestPeerSeals, sc.X, sc.Y) : null;
            var way = AIReportStock.MergeChestWay(sc.Way, peerSeal, f.MyPlannedDamage, inBase);
            var row = new StockChestRow
            {
                Key = sc.Key,
                Id = mem.id.ToString(),
                X = sc.X,
                Y = sc.Y,
                BaseId = sc.BaseId ?? "",
                Opened = sc.Opened,
                FromTable = sc.FromTable,
                TableLive = mem.tableLive,
                TableStale = mem.tableStale,
                Reread = mem.reread,
                Free = sc.Free,
                Slots = sc.Slots,
                OpenedUnix = mem.openedUnix,
                SeenUnix = mem.seenUnix,
                Dist = p.dist,
                RoleTag = sc.Tag ?? "",
                Role = sc.Role ?? ChestRoleFact.None,
                ShownInTeam = shown != null && shown.Count > 0 && shown.Contains(sc.Key),
                InView = sc.InView,
                JustLooked = sc.JustLooked,
                GoalTargeted = sc.GoalTargeted,
                BossReward = sc.BossReward,
                Way = way,
            };
            foreach (var kv in mem.items)
                if (kv.Value > 0) row.Items[kv.Key.ToString()] = kv.Value;
            stock.Chests.Add(row);
        }

        List<StockChestAreaLine> BuildAreaLines(List<StockChestRow> rows)
        {
            var areas = AIChestAreas.Split(rows, c => new int2(c.X, c.Y), null);
            if (areas == null) return null;
            var areaLines = new List<StockChestAreaLine>(areas.Count);
            foreach (var a in areas)
            {
                int opened = 0;
                int foodChests = 0;
                int sealedCount = 0;
                var foods = new SortedSet<string>(StringComparer.Ordinal);
                var sealedCoords = new List<string>(3);
                foreach (var c in a.items)
                {
                    if (c.Opened && c.OpenedUnix != 0) opened++;
                    if (c.Way.ToolSeal && c.Way.NeedDamage > 0)
                    {
                        sealedCount++;
                        if (sealedCoords.Count < 3) sealedCoords.Add($"({c.X},{c.Y})");
                    }
                    bool any = false;
                    foreach (var kv in c.Items)
                    {
                        if (kv.Value > 0 && f.ChestFoodItems != null && f.ChestFoodItems.Contains(kv.Key))
                        {
                            foods.Add(kv.Key);
                            any = true;
                        }
                    }
                    if (any) foodChests++;
                }
                areaLines.Add(new StockChestAreaLine
                {
                    Area = AIChestAreas.Fact(a, c => new int2(c.X, c.Y), pos.xz),
                    OpenedCount = opened,
                    FoodChests = foodChests,
                    Foods = new List<string>(foods),
                    SealedCount = sealedCount,
                    SealedCoords = sealedCoords,
                });
            }
            return areaLines;
        }

        var visibleChests = stock.Chests.FindAll(c => AIReportStock.ShouldIncludeChestLine(c, false));
        var visibleChestsAll = stock.Chests.FindAll(c => AIReportStock.ShouldIncludeChestLine(c, true));
        if (visibleChests.Count > AIChestAreas.SplitAbove)
            stock.ChestAreaLines = BuildAreaLines(visibleChests);
        if (visibleChestsAll.Count > AIChestAreas.SplitAbove)
            stock.ChestAreaLinesAll = visibleChestsAll.Count == visibleChests.Count && stock.ChestAreaLines != null
                ? stock.ChestAreaLines
                : BuildAreaLines(visibleChestsAll);

        // stations: 4-source union (f.Stations, AICook.KnownPots, the remembered and base board craft/facility stations, f.Near)
        var stationByKey = new Dictionary<string, StockStationRow>(StringComparer.Ordinal);
        void AddStation(string key, string kind, string id, int x, int y, bool inView)
        {
            if (stationByKey.TryGetValue(key, out var existing))
            {
                if (inView) existing.InView = true;
                return;
            }
            var row = new StockStationRow { Key = key, Kind = kind, Id = id, X = x, Y = y, InView = inView };
            stationByKey[key] = row;
            stock.Stations.Add(row);
        }
        if (f.Stations != null)
        {
            foreach (var k in f.Stations)
                AddStation(k.key, "station", k.id.ToString(), k.tile.x, k.tile.y, k.live != null);
        }
        var potTiles = new HashSet<int2>();
        if (f.KnownPots != null)
        {
            foreach (var p in f.KnownPots)
            {
                potTiles.Add(p.tile);
                AddStation(AIPlaces.ObjectId("pot", p.id.ToString(), p.tile.x, p.tile.y), "pot", p.id.ToString(), p.tile.x, p.tile.y, false);
            }
        }
        if (f.SharedStations != null)
        {
            foreach (var st in f.SharedStations)
            {
                if (potTiles.Contains(st.tile)) continue;
                AddStation(AIPlaces.ObjectId("station", st.id.ToString(), st.tile.x, st.tile.y), "station", st.id.ToString(), st.tile.x, st.tile.y, false);
            }
        }
        if (f.Near != null)
        {
            var viewOnlyIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ns in f.Near)
            {
                var nt = AIBody.TileOf(ns.pos);
                string nid = ns.id.ToString();
                string sKey = AIPlaces.ObjectId("station", nid, nt.x, nt.y);
                string pKey = AIPlaces.ObjectId("pot", nid, nt.x, nt.y);
                if (stationByKey.TryGetValue(sKey, out var es)) es.InView = true;
                else if (stationByKey.TryGetValue(pKey, out var ep)) ep.InView = true;
                else if (viewOnlyIds.Add(nid))
                    stock.Stations.Add(new StockStationRow { Key = "", Kind = "station", Id = nid, X = 0, Y = 0, InView = true });
            }
        }

        // bag_storable
        var storable = StorableKinds(server, player);
        storable.RemoveAll(x => !AIGraveRules.ReportListed(x.id.ToString()));
        var bagCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var bagOrder = new List<string>();
        foreach (var x in storable)
        {
            string name = x.id.ToString();
            if (!bagCounts.ContainsKey(name)) bagOrder.Add(name);
            bagCounts[name] = (bagCounts.TryGetValue(name, out int cur) ? cur : 0) + x.amount;
        }
        foreach (var name in bagOrder)
            stock.BagStorable.Add(new StockBagStorable { Item = name, Count = bagCounts[name] });

        // inventory_actions (single source chest_ids from f.StockSnap.Chests + WorldBases)
        AIInventory.GearSlotFacts(server, player, out var worn, out var emptyGear);
        var inv = new StockInventoryFacts { Worn = worn, EmptyGearSlots = emptyGear, EquipmentTail = AIInventory.EquipmentTail(server, player) };
        int mainStart = AIInventory.MainStart(server, player), mainEnd = AIInventory.MainEnd(server, player);
        for (int i = mainStart; i < mainEnd; i++)
        {
            if (AIInventory.Read(server, player, i, out var a) && a.objectID != ObjectID.None)
            {
                inv.BagSlots.Add(AIGearState.BagSlot(i, a, AIInventory.Quantity(a), usable: AIInventory.UseKind(AIInventory.Info(a))));
            }
        }
        var chestIdCandidates = AIReportStock.FilterChestIdCandidates(stock.Chests, stockParts);
        var idAreas = chestIdCandidates.Count > AIChestAreas.SplitAbove ? AIChestAreas.Split(chestIdCandidates, c => new int2(c.X, c.Y), null) : null;
        if (idAreas == null)
        {
            foreach (var c in chestIdCandidates)
                stock.ChestIds.Add(new StockChestIdRow { Id = $"chest:{c.X},{c.Y}", Kind = StockChestIdKind.Chest, ObjectId = c.Id, Opened = c.Opened, BossReward = c.BossReward, SealTag = AIReportStock.SealTagOf(c.Way) });
        }
        else
        {
            foreach (var a in idAreas)
                stock.ChestIds.Add(new StockChestIdRow { Id = a.id, Kind = StockChestIdKind.Area, AreaCount = a.items.Count });
        }
        foreach (var b in worldBases)
        {
            stock.ChestIds.Add(new StockChestIdRow
            {
                Id = AIBasePick.Of(b.id, b.x, b.y),
                Kind = StockChestIdKind.Base,
                Main = b.main,
                X = b.x,
                Y = b.y,
                Dist = (int)math.round(math.distance(pos.xz, new float2(b.x, b.y))),
            });
        }
        inv.ChestIds = stock.ChestIds;
        stock.Inventory = inv;

        // farm.seeds_in_chests (know scope seed total, int)
        StockPart knowPart = null;
        foreach (var p in stockParts) if (p.Scope == AIStockScope.KnowKey) { knowPart = p; break; }
        int seedsInChests = 0;
        if (knowPart != null)
        {
            foreach (var kv in knowPart.Items)
                if (kv.Value > 0 && IdOf(kv.Key, out var oid) && AIFarm.IsSeed(server, oid)) seedsInChests += kv.Value;
        }
        stock.FarmSeedsInChests = seedsInChests;

        // places chest lines (filtered before area splitting to prevent base chest area leakage)
        string mainBaseId = "base";
        if (f.SharedBases != null) foreach (var b in f.SharedBases) if (b.Main) { mainBaseId = b.Id; break; }
        var placeEligible = stock.Chests.FindAll(AIReportStock.ShouldIncludePlaceChest);
        var placeAreas = placeEligible.Count > AIChestAreas.SplitAbove ? AIChestAreas.Split(placeEligible, c => new int2(c.X, c.Y), null) : null;
        if (placeAreas != null)
        {
            foreach (var a in placeAreas)
            {
                var best = a.items[0];
                foreach (var x in a.items) if (x.Dist < best.Dist) best = x;
                bool inMain = !string.IsNullOrEmpty(best.BaseId) && best.BaseId == mainBaseId;
                stock.PlaceChests.Add(new StockPlaceChestRow
                {
                    Key = best.Key,
                    IsChestArea = true,
                    Dist = best.Dist,
                    AreaId = a.id,
                    AreaCount = a.items.Count,
                    InMain = inMain,
                });
            }
        }
        else
        {
            foreach (var c in placeEligible)
            {
                bool inMain = !string.IsNullOrEmpty(c.BaseId) && c.BaseId == mainBaseId;
                stock.PlaceChests.Add(new StockPlaceChestRow
                {
                    Key = c.Key,
                    IsChestArea = false,
                    Dist = c.Dist,
                    InMain = inMain,
                    SeenUnix = c.SeenUnix,
                    BossReward = c.BossReward,
                    Opened = c.Opened,
                    SealTag = AIReportStock.SealTagOf(c.Way),
                });
            }
        }

        return stock;
    }
}
