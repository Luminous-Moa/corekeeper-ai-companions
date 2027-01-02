// AIReportWorld.Facts — front-end gather helpers (station keys, food sources, places) and read-only ReportWorldFacts assembler.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

internal static class AIReportWorldGather
{
    private static readonly IReadOnlyList<SmeltAlertEvent> EmptySmeltAlerts = Array.AsReadOnly(new SmeltAlertEvent[0]);
    private static readonly IReadOnlyList<OverlapAlertEvent> EmptyOverlapAlerts = Array.AsReadOnly(new OverlapAlertEvent[0]);
    private static readonly IReadOnlyList<SmeltDeferredRowFact> EmptySmeltDeferred = Array.AsReadOnly(new SmeltDeferredRowFact[0]);

    internal static List<string> CaptureNearStationKeys(List<AICraft.Station> near)
    {
        var res = new List<string>();
        if (near == null) return res;
        foreach (var s in near)
        {
            var t = AIBody.TileOf(s.pos);
            res.Add(AIPlaces.ObjectId("station", s.id.ToString(), t.x, t.y));
        }
        return res;
    }

    internal static void CaptureFoodSources(
        World server, Entity player, AIObservation o, List<string> gather,
        out List<VisibleFoodSourceFact> visible,
        out List<DroppedFoodFact> dropped,
        out List<LearnedFoodFact> learned,
        out bool visibleFailed,
        out bool learnedFailed)
    {
        visible = new List<VisibleFoodSourceFact>();
        dropped = new List<DroppedFoodFact>();
        learned = new List<LearnedFoodFact>();
        visibleFailed = false;
        learnedFailed = false;
        var gatherIds = new List<ObjectID>();
        try
        {
            var seenVisible = AIFoodSource.Visible(server, player, o.pos, int.MaxValue);
            var visOut = new List<VisibleFoodSourceFact>(seenVisible.Count);
            var dropOut = new List<DroppedFoodFact>();
            foreach (var s in seenVisible)
            {
                if (!gatherIds.Contains(s.info.food)) gatherIds.Add(s.info.food);
                visOut.Add(new VisibleFoodSourceFact { Source = s.info.look?.Copy(), X = s.pos.x, Z = s.pos.z, Dist = s.dist });
            }
            foreach (var it in o.items)
            {
                int hh = AIFood.HungerAdd(server, it.id, 0);
                if (hh <= 0) continue;
                if (!gatherIds.Contains(it.id)) gatherIds.Add(it.id);
                dropOut.Add(new DroppedFoodFact { Id = it.id.ToString(), Amount = it.amount, Dist = it.dist, Hunger = hh });
            }
            visible = visOut;
            dropped = dropOut;
        }
        catch (Exception e)
        {
            visibleFailed = true;
            AIPlayerSpikeMod.LogError("planner: visible food sources failed", e);
        }
        try
        {
            AIMemory.Load();
            var seenDrops = AIDrops.Seen();
            var learnOut = new List<LearnedFoodFact>();
            foreach (var s in seenDrops)
            {
                if (AIFood.HungerAdd(server, s.item, 0) <= 0) continue;
                if (!gatherIds.Contains(s.item)) gatherIds.Add(s.item);
                string src = s.source == AIDrops.RootSource ? "bigRoot" : ((ObjectID)s.source).ToString();
                learnOut.Add(new LearnedFoodFact { Source = src, Item = s.item.ToString() });
            }
            learned = learnOut;
        }
        catch (Exception e)
        {
            learnedFailed = true;
            AIPlayerSpikeMod.LogError("planner: learned food sources failed", e);
        }
        foreach (var id in gatherIds) gather.Add(id.ToString());
    }

    // Collects active boss markers and remembered bosses once and merges them into report boss places.
    internal static List<PlaceBossFact> CaptureBossPlaces(World server)
    {
        var active = new List<BossMemRecord>();
        if (server != null && server.IsCreated)
        {
            try
            {
                var activeMarkers = new List<AICombatBossRead.ActiveBossMarker>();
                AICombatBossRead.CollectActiveBossMarkers(server, activeMarkers);
                for (int i = 0; i < activeMarkers.Count; i++)
                {
                    var m = activeMarkers[i];
                    if (m.BossId == ObjectID.None) continue;
                    int2 mt = AIBody.TileOf(m.Pos);
                    active.Add(new BossMemRecord { Id = (int)m.BossId, X = mt.x, Y = mt.y, SeenUnix = 0 });
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("place: active boss markers failed", e); }
        }
        var remembered = new List<BossMemRecord>();
        foreach (var b in AIMemory.GetRememberedBosses())
        {
            if (b.id == ObjectID.None) continue;
            remembered.Add(new BossMemRecord { Id = (int)b.id, X = b.tile.x, Y = b.tile.y, SeenUnix = b.seenUnix });
        }
        var merged = AIBossMemRules.MergeActiveAndRemembered(active, remembered);
        var res = new List<PlaceBossFact>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            var b = merged[i];
            res.Add(new PlaceBossFact
            {
                Id = ((ObjectID)b.Id).ToString(),
                X = b.X,
                Y = b.Y,
                SeenUnix = b.SeenUnix,
            });
        }
        return res;
    }

    // Derives supported can_do.hunt target keys from pre-merged boss places.
    internal static List<string> HuntTargetsFromBossPlaces(IList<PlaceBossFact> bosses)
    {
        var res = new List<string>();
        if (bosses == null) return res;
        for (int i = 0; i < bosses.Count; i++)
        {
            var b = bosses[i];
            if (b == null || string.IsNullOrEmpty(b.Id) || !AICombatBoss.IsSupportedName(b.Id)) continue;
            string key = AIPlaces.ObjectId("boss", b.Id, b.X, b.Y);
            if (!res.Contains(key)) res.Add(key);
        }
        return res;
    }

    // Captures place facts once during Gather, reusing F.KnownPots / F.MemoryStations / F.WorldBases / F.StandingBase / F.BossPlaces.
    internal static PlacesFacts CapturePlaces(World server, ReportFacts f)
    {
        var pos = f.O.pos;
        float D(int2 t) => math.distance(pos.xz, (float2)t);
        bool AtBase(int2 t) => AIBasePlanPlace.InMain(t);

        var snap = new PlacesFacts
        {
            MeX = pos.x,
            MeZ = pos.z,
            BaseText = f.BaseText ?? "",
            BaseX = f.BaseTile.x,
            BaseY = f.BaseTile.y,
            EdgePlanActive = AIEdge.PlanActive,
            StandMain = f.StandingBase.main,
            StandX = f.StandingBase.x,
            StandY = f.StandingBase.y,
        };
        if (f.WorldBases != null)
        {
            foreach (var ob in f.WorldBases)
                if (!ob.main) snap.Outposts.Add(new PlaceOutpostFact { Id = ob.id, By = ob.by ?? "", X = ob.x, Y = ob.y });
        }
        var plots = AIFarm.FieldTiles(pos);
        if (plots.Count > 0)
        {
            float m = float.MaxValue;
            foreach (var p in plots) m = math.min(m, D(p));
            snap.FarmCount = plots.Count;
            snap.FarmMinDist = m;
        }
        try
        {
            var potTiles = new HashSet<int2>();
            if (f.KnownPots != null)
            {
                foreach (var p in f.KnownPots)
                {
                    potTiles.Add(p.tile);
                    snap.Pots.Add(new PlacePotFact
                    {
                        Id = p.id.ToString(),
                        X = p.tile.x,
                        Y = p.tile.y,
                        InMain = AtBase(p.tile),
                        Avoid = PotUse.AvoidCopy(p.avoidUse),
                        SeenUnix = p.seenUnix,
                    });
                }
            }
            if (f.SharedStations != null)
            {
                foreach (var st in f.SharedStations)
                {
                    if (potTiles.Contains(st.tile)) continue;
                    snap.Stations.Add(new PlaceStationFact
                    {
                        Id = st.id.ToString(),
                        X = st.tile.x,
                        Y = st.tile.y,
                        InMain = AtBase(st.tile),
                        SeenUnix = st.seenUnix,
                    });
                }
            }
            foreach (var (p, ore) in AIMemory.AllOres())
                snap.Ores.Add(new PlaceOreFact { Ore = ore.ore.ToString(), X = p.x, Y = p.y, SeenUnix = ore.seenUnix });
            foreach (var w in AIFarm.KnownWaterTiles)
                snap.Waters.Add(new PlaceWaterFact { X = w.x, Y = w.y });
            AIMemory.PruneActivatedWarps(server);
            foreach (var w in AIWarpWorld.Snapshot(server))
            {
                long seen = AIMemory.WarpSeen(w.Key, w.Tile);
                if (w.Point.State != WarpStateKind.Active && seen == 0) continue;
                snap.Warps.Add(new PlaceWarpFact
                {
                    Id = w.Id.ToString(), X = w.Tile.x, Y = w.Tile.y, Amount = w.Amount,
                    State = w.Point.State, SeenUnix = seen, Location = w.Location(server)
                });
            }
            var bosses = f.BossPlaces ?? CaptureBossPlaces(server);
            for (int i = 0; i < bosses.Count; i++)
                snap.Bosses.Add(bosses[i]);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("place: places report failed", e); }
        return snap;
    }

    // Read-only assembly from pre-captured ReportFacts values (no World/Entity access).
    internal static ReportWorldFacts WorldFactsGather(ReportFacts f)
    {
        var bagFoods = new List<BagFoodFact>();
        if (f.BagFood != null)
        {
            foreach (var x in f.BagFood)
                bagFoods.Add(new BagFoodFact { Id = x.id.ToString(), Count = x.count, Hunger = x.hunger });
        }

        var placeList = new List<CanDoPlaceFact>();
        if (f.PlaceEntries != null)
        {
            foreach (var e in f.PlaceEntries)
                placeList.Add(new CanDoPlaceFact { Item = e.id.ToString(), Count = e.count });
        }

        var places = PlacesFacts.WithChestLines(
            f.PlacesSnap,
            f.Stock != null ? AIReportStock.PlacesChestLines(f.Stock) : new List<PlaceLine>());

        var visiblePlayers = new List<VisiblePlayerFact>();
        if (f.Mates != null)
        {
            foreach (var p in f.Mates)
            {
                visiblePlayers.Add(new VisiblePlayerFact
                {
                    Name = p.name ?? "",
                    IsAi = p.isAi,
                    Distance = (int)math.round(p.dist),
                    Direction = p.heading,
                    Health = p.health,
                    MaxHealth = p.maxHealth,
                    Doing = MateDoing.CopyOf(p.seenDoing),
                });
            }
        }

        float dx = f.O.pos.x - f.BaseTile.x, dz = f.O.pos.z - f.BaseTile.y;
        bool canHome = (float)Math.Sqrt(dx * dx + dz * dz) > AIPlaces.StandArrive;
        bool canStore = f.Stock != null && f.Stock.BagStorable != null && f.Stock.BagStorable.Count > 0;
        int hostDist = f.HostInWorld ? (int)math.round(math.distance(f.O.pos.xz, f.Host.xz)) : 0;

        FarmFacts farm;
        if (f.Farm != null)
        {
            var s = f.Farm;
            var seeds = new List<(string Id, int Count)>();
            if (s.seeds != null)
            {
                foreach (var x in s.seeds)
                    seeds.Add((x.id.ToString(), x.count));
            }
            farm = new FarmFacts
            {
                Plots = s.plots,
                InView = s.inView,
                Empty = s.empty.Count,
                EmptyAll = s.plan != null && s.emptyAll != null ? s.emptyAll.Count : -1,
                Growing = s.growing.Count,
                Dry = s.dry.Count,
                Ripe = s.ripe.Count,
                NextRipeSeconds = s.nextRipe < 0f ? -1 : (int)math.round(s.nextRipe),
                LastSeen = f.FarmLastSeen,
                Seeds = seeds,
                SeedsInChests = AIReportStock.FarmSeedsCount(f.Stock),
                Hoe = s.hoe.ToString(),
                WaterCanName = s.can.ToString(),
                Water = s.water,
                WaterMax = s.waterMax,
                WaterKnown = f.FarmWaterKnown,
                CanFarm = f.CanFarmWhy == null,
                PlanText = f.FarmPlanText ?? "",
                FixNotes = FarmFacts.CopyFixNotes(f.FarmFixNotes),
                TileFails = f.FarmTileFails ?? new List<FarmTileFailFact>(),
                Deep = f.FarmDeep,
            };
        }
        else
        {
            farm = FarmFacts.FromNullScan(
                AIReportStock.FarmSeedsCount(f.Stock),
                f.FarmWaterKnown,
                f.CanFarmWhy == null,
                f.FarmPlanText,
                f.FarmFixNotes,
                f.FarmTileFails,
                f.FarmDeep);
        }

        return new ReportWorldFacts
        {
            Unix = f.Unix,
            NoPathLive = f.NoPathLive,
            PeerBaseLive = f.PeerBaseLive,
            Hub = f.HubPolicy,
            Finds = f.FindAlertFacts ?? new FindEventFacts(),
            BaseBoundary = f.BoundaryFacts,
            BaseGone = f.BaseGone,
            Host = new HostFacts { InWorld = f.HostInWorld, Distance = hostDist, Name = f.HostName ?? "", StillSeconds = f.HostStillSeconds },
            AvoidZones = f.AvoidZones ?? new List<AvoidZone>(),
            Places = places,
            Memory = f.MemoryCounts ?? new MemoryFacts(),
            Experience = f.ExperienceSnap,
            VisiblePlayers = visiblePlayers,
            SmeltEvents = new SmeltEventFacts
            {
                Alerts = f.SmeltAlertEvents ?? EmptySmeltAlerts,
                Overlaps = f.OverlapAlertEvents ?? EmptyOverlapAlerts,
            },
            Smelt = new SmeltStateFacts
            {
                CanDo = f.SmeltCanDoFacts ?? new List<SmeltCanDoStationFact>(),
                Stations = f.SmeltStationFacts ?? new List<SmeltStationFact>(),
                Deferred = f.SmeltDeferredRows ?? EmptySmeltDeferred,
                Usable = f.SmeltUsable,
            },
            Food = new FoodFacts
            {
                Hunger = f.O.hunger,
                Bag = bagFoods,
                HasSafeBagEdible = f.BagSafeEdibleCount > 0,
                BaseChestEdibleFoods = f.BaseChestEdibleFoods,
                BaseChestEdibleChecked = f.BaseChestEdibleChecked,
                Visible = f.VisibleFoodSources ?? new List<VisibleFoodSourceFact>(),
                Dropped = f.DroppedFoods ?? new List<DroppedFoodFact>(),
                Learned = f.LearnedFoods ?? new List<LearnedFoodFact>(),
                VisibleFailed = f.VisibleFoodFailed,
                LearnedFailed = f.LearnedFoodFailed,
            },
            Cook = f.CookSnap ?? new CookFacts(),
            Farm = farm,
            CanDo = new CanDoCoreFacts
            {
                Gather = f.Gather ?? new List<string>(),
                CraftGroups = f.CraftGroups ?? new List<CanDoCraftGroupFact>(),
                CraftMore = f.CraftMore,
                CraftScope = f.CraftScope ?? "",
                Place = placeList,
                PlaceMore = f.PlaceMore,
                StationsInView = f.NearStationKeys ?? new List<string>(),
                CanStore = canStore,
                CanHome = canHome,
                CanCook = f.CookSnap != null && f.CookSnap.CanCook,
                Hunt = f.HuntTargets ?? new List<string>(),
                CanSleep = f.CanSleep,
                Tactic = f.TacticCodes,
                CanExplore = f.CanExplore,
                ExploreNote = f.ExploreNote ?? "",
            },
        };
    }
}
