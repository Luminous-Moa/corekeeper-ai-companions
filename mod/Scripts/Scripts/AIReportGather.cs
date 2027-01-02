// AIReportGather — captures report-time side effects and read-only snapshots once per report in field order
// for AIPlanReport.Render. Run is the only place a report mutates state; Render reads only the gathered ReportFacts
// snapshots and writes nothing. Clocks are read once here (NowT, Unix, Now).
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

// One report's gathered values: a local of one AIPlanReport.BuildReport call, never kept.
internal sealed class ReportFacts
{
    public int OwnedMiningToolLevel;
    public World Server; public Entity Player; public string Trigger;
    public int ReportId;
    public float NowT; public long Unix; public DateTime Now; public DateTimeOffset NowUtc;
    public long TimelineSeqAtGather;
    public long LastAnsweredTimelineSeq;
    public bool Slim;
    // the view, the bag and the host as the report starts
    public AIObservation OTiles, O;
    public Dictionary<ObjectID, int> InvAll;
    public bool HostInWorld = true;
    public float3 Host;
    public string HostName = "";
    public int HostStillSeconds;
    public List<string> Gather;
    public List<string> KnownGather;
    public HashSet<string> PinnedCanDo;
    public List<GearAlertEvent> GearAlertEvents;
    public List<SmeltAlertEvent> SmeltAlertEvents;
    public FindEventFacts FindAlertFacts;
    public List<OverlapAlertEvent> OverlapAlertEvents;
    public IReadOnlyList<CoopAlertEvent> CoopAlertEvents;
    public CoopNoticeBatch CoopNotices;
    public List<SmeltDeferredRowFact> SmeltDeferredRows;
    public bool StepOk; public AIGoalCount.HaveResult StepHave; public long StepGot; public int StepBag; public string GatherMoreWord;
    public BaseBoundaryFacts BoundaryFacts;
    public List<string> BaseGone;   // state.world.base_gone (null: none)
    public int MaintUse; public bool MaintChanged; public string MaintOptSigNext; public int[] MaintRepairSlots;
    public List<FightRecord> FightRecords;
    public Dictionary<string, (int fights, int downs)> FightTally;
    public float FightsNowT;
    public IReadOnlyList<EventRecord> TakenEvents;
    public ReportEventsFacts EventsFacts;
    public ReportChatFacts ChatFacts;
    public int SentChestHostGen;
    public int DownGoalGenSnapshot;
    public bool BuiltHeld;
    public string BuiltHeldSource;
    public float BuiltHeldAt;
    public bool BuiltPaused;
    public string BuiltPauseSource;
    public int BuiltPauseIndex;
    public float BuiltPausedAt;
    public ReportFailuresFacts TakenFailures;
    public MeBodyFacts Me;
    public List<DownEntry> DownEntries;
    public bool CanRecoverGrave;
    public List<PlaceBossFact> BossPlaces;
    public List<string> HuntTargets;
    public List<string> TacticCodes;
    public bool CanSleep;   // can_do.sleep: a visible bed that is mine or free (AIBed.SleepBed)
    public bool CanExplore = true;
    public string ExploreNote = "";
    public BagTidyDraft BagTidyDraft;
    public IReadOnlyList<AvoidZone> AvoidZones;
    public string BagLockText;
    public string HotbarPinText;
    public List<string> GearSets;   // a line per gear set (null: none)
    public MemoryFacts MemoryCounts;
    public List<AICraft.Station> Near;
    public List<CanDoCraftGroupFact> CraftGroups;
    public string CraftScope = "";
    public List<(ObjectID id, int count)> PlaceEntries;
    public List<string> NearStationKeys;
    public int CraftMore, PlaceMore;
    public List<ObjectID> CraftIds;
    public AIFarm.Snap Farm; public FarmLastSeen FarmLastSeen; public string CanFarmWhy; public CookFacts CookSnap;
    public List<AISmelt.Known> Stations; public List<SmeltCanDoStationFact> SmeltCanDoFacts; public List<SmeltStationFact> SmeltStationFacts;
    public Dictionary<string, BaseFurnaceReportState> BaseFurnaces;
    public Dictionary<string, SmeltUsablePair> SmeltUsable;
    public Dictionary<string, ReportItemShare> ReportShareEvals;
    public TeamFacts Team; public HashSet<string> TeamShown, TeamNames;
    public AIChestStock.ReportSnap StockSnap;
    public List<AICook.PotMem> KnownPots;
    public List<AIMemory.Station> MemoryStations;
    public List<AIMemory.Station> PlanStations;
    public List<AIMemory.Station> SharedStations;
    public List<(string id, bool main, int x, int y, long unix, string by)> WorldBases;
    public List<ShareBase> SharedBases;
    public string BaseText;
    public BaseAreaFact BaseArea;
    public bool BaseBasesLoaded;
    public int BaseMainMoveVer;
    public List<BasePlanPrefView> BasePlanPrefs;
    public bool BaseMainSet; public string BaseMainBy;
    public int2 BaseTile;
    public (string id, bool main, int x, int y) StandingBase;
    public string StandingBaseId = "";
    public List<StockBaseBound> BaseBounds;
    public List<(int x, int y)> TargetedChestTiles;
    public List<(string item, int x, int y)> TargetedTakes;
    public Func<ShareBase, float, float, bool?> BaseAreaHook;
    public HashSet<string> ChestFoodItems;
    public RepairStationSnapshot RepairStation;
    public MaintainOptionsSnapshot MaintainOptions;
    public List<ReinforcePieceFact> ReinforceOptions;
    public FirstRepairSnapshot FirstRepair;
    public List<(ObjectID id, int variation, int count, int hunger, string heal)> BagFood;
    public int BagSafeEdibleCount;
    public List<BaseChestHealFood> BaseChestEdibleFoods;
    public bool BaseChestEdibleChecked;
    public List<VisibleFoodSourceFact> VisibleFoodSources;
    public List<DroppedFoodFact> DroppedFoods;
    public List<LearnedFoodFact> LearnedFoods;
    public bool VisibleFoodFailed, LearnedFoodFailed;
    public List<string> FarmFixNotes;
    public bool FarmFixNotesTaken;
    public string FarmPlanText;
    public WorldFarmDeepFacts FarmDeep;
    public WorldHubFacts HubPolicy;
    public int FarmWaterKnown;
    public List<(int id, int x, int y)> NoPathLive;
    public PeerBaseLivePayload PeerBaseLive;
    public int MyPlannedDamage = -1;
    public List<ChestPeerSealFact> ChestPeerSeals;
    public List<BaseChestHealFood> BaseChestHealingFoods;
    public List<BuffPotionFact> BagBuffPotions;
    public List<BuffPotionFact> BaseChestBuffPotions;
    public RecoverySupplyFact Supply;
    public ReportFailRefSnapshot FailRefs;
    public List<FarmTileFailFact> FarmTileFails;
    public PlacesFacts PlacesSnap;
    public ExpReportFacts ExperienceSnap;
    public List<SeenPlayer> Mates;
    public AIReportGoalGroundGather.Prepared GroundInput;
    public GoalFacts Goal;
    public List<GearItem> GearItems;
    public GearSlotHistorySnapshot GearSlotHistory;
    public Entity LiveRepairStation = Entity.Null;
    public int2 LiveRepairTile;
    public ReportGearFacts Gear;
    public DeepGearFacts DeepGear;
    public GearCalcFacts GearCalc;
    public ReportStockFacts Stock;
    public string BoatLine;
    public bool HasBossCombat;
    public BossCombatStatus BossCombat;
    public float BossCombatResetRadius;
    public bool HasCombatFlee;
    public CombatFleeStatus CombatFlee;
    public ReportVitalsFacts Vitals;
    public ReportWorldFacts World;
    public List<ExpeditionLimitFact> PreparedExpeditionLimits;
    public bool PlanShortActiveOwnsGoal;
    public Dictionary<string, int> PlanShortCurrentMissing;
    public ReportObsFacts Obs;
}

internal static class AIReportGather
{
    private static AIPlanner.State S => AIPlanner.Cur;
    private static AIBuildLap Lap => AIPlanReport.Lap;

    private static BaseBoundaryFacts CaptureBaseBoundary(AIBasePlan.BoundaryStatus b)
    {
        if (b == null) return null;
        var targets = new List<(int, int)>(b.Targets.Count);
        foreach (var t in b.Targets) targets.Add((t.x, t.y));
        var seals = new List<(int, int)>(b.SealTargets.Count);
        foreach (var t in b.SealTargets) seals.Add((t.x, t.y));
        var open = new List<(int, int, string)>(b.LeftOpen.Count);
        foreach (var kv in b.LeftOpen) open.Add((kv.Key.x, kv.Key.y, kv.Value));
        return new BaseBoundaryFacts(targets, seals, open, b.HasPlan, b.Widening, b.Unseen, b.UncountedSeals, b.LastSealWalls, b.LastSealId);
    }

    private static MeBodyFacts CaptureMeBody(
        AIObservation o,
        List<(string Item, int Count)> bagItems,
        string bagOutside,
        List<(string item, int n, string where)> storedSpecial,
        int bagFree,
        int bagTotal)
    {
        List<StoredSpecialEntry> stored = null;
        if (storedSpecial != null && storedSpecial.Count > 0)
        {
            stored = new List<StoredSpecialEntry>(storedSpecial.Count);
            for (int i = 0; i < storedSpecial.Count; i++)
                stored.Add(new StoredSpecialEntry(storedSpecial[i].item, storedSpecial[i].n, storedSpecial[i].where));
        }
        return new MeBodyFacts(
            o.hunger,
            (int)math.round(math.distance(o.pos.xz, float2.zero)),
            o.enemies.Count,
            bagItems,
            bagOutside,
            AIShare.CaptureDeferCarry(),
            stored,
            bagFree,
            bagTotal);
    }

    internal static ReportFacts Run(World server, Entity player, string trigger, out int reportId)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        var F = new ReportFacts { Server = server, Player = player, Trigger = trigger, NowT = Time.realtimeSinceStartup, Unix = nowUtc.ToUnixTimeSeconds(), NowUtc = nowUtc, Now = nowUtc.ToLocalTime().DateTime, Slim = AITestSwitches.ReportSlim };
        F.ReportId = ++S._reportId;
        reportId = F.ReportId;
        AIExpedition.Sent(F.ReportId);
        // the view read once with its tiles (KnownItems reads it again with them); O is that read without them
        F.OTiles = AIObservation.Take(server, player, true);
        F.O = F.OTiles.WithoutTiles();
        F.InvAll = AIBody.InventoryCounts(server, player);
        F.BoatLine = AIBoat.BodyBoatLine(server, player);
        var bagItems = new List<(string Item, int Count)>();
        foreach (var kv in AIBody.MainCounts(server, player)) bagItems.Add((kv.Key.ToString(), kv.Value));
        var (bagFree, bagTotal) = AIBody.MainBagSlots(server, player);
        string bagOutside = AIBagText.OutsideLine(AIBody.OutsideMain(server, player), AIInventory.MainStart(server, player), AIInventory.MainEnd(server, player));
        Lap.Mark("rg.obs");
        var knownItems = AIKnowledge.KnownItems(server, player, F.OTiles, F.InvAll);
        F.KnownGather = knownItems.ConvertAll(id => id.ToString());
        F.PinnedCanDo = PinnedCanDoItems();
        F.Gather = FilterGatherItems(server, player, knownItems, F.PinnedCanDo);
        AIReportWorldGather.CaptureFoodSources(server, player, F.O, F.KnownGather, out F.VisibleFoodSources, out F.DroppedFoods, out F.LearnedFoods, out F.VisibleFoodFailed, out F.LearnedFoodFailed);
        F.HostInWorld = AIBody.TryHostPosition(server, out F.Host);
        F.HostName = AIBody.HostName();
        if (F.HostInWorld)
        {
            var hostEnt = AIBody.HostEntity(server);
            if (hostEnt != Entity.Null) AITeammates.SampleHostStill(server, hostEnt, F.Host, F.NowT);
            F.HostStillSeconds = AITeammates.HostStillReportSeconds(F.NowT);
        }
        Lap.Mark("rg.gather");
        F.GearAlertEvents = AIPlanner.TakeGearAlertEvents();
        F.SmeltAlertEvents = AIPlanner.TakeSmeltAlertEvents();
        F.FindAlertFacts = AIPlanner.TakeFindAlertEvents();
        F.OverlapAlertEvents = AIPlanner.TakeOverlapAlertEvents();
        F.CoopAlertEvents = AIPlanner.TakeCoopAlerts(server, AIAgent.Cur?.Id, F.NowT, out var coop, out F.CoopNotices);
        F.SmeltDeferredRows = AIPlanner.CaptureSmeltDeferred(server, player);
        F.StepOk = AIGoals.StepProgress(server, player, out F.StepHave, out F.StepGot, out F.StepBag, out _);
        if (F.StepOk) F.GatherMoreWord = AIBrain.GatherMoreWord(server, player);
        AIPlanner.ExtraFill(server, player);
        Lap.Mark("rg.goal");
        try
        {
            var boundary = AIBasePlan.WallBoundary(server, player);
            F.BoundaryFacts = CaptureBaseBoundary(boundary);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: base boundary could not be read", e); }
        AILife.OnGoalChanged();
        AIExpedition.PrepareReport();
        AIMiningData.EnsureOreToolTierCatalog(server);
        F.OwnedMiningToolLevel = AIMiningData.BestOwnedMiningToolLevel(server, player);
        F.PreparedExpeditionLimits = AIExpedition.CopyActiveLimits();
        try { F.GearItems = AIGearState.TryRead(server, player, out var gearItems) ? gearItems : null; }
        catch (Exception e) { F.GearItems = null; AIPlayerSpikeMod.LogError("planner: gear state read failed", e); }
        F.MaintUse = AIMaintenance.ReportGather(server, player);
        F.MaintRepairSlots = AIMaintenance.RemainingRepairSlots();
        F.GearSlotHistory = AIPlanner.SnapshotGearSlotHistory();
        if (F.GearItems != null)
            try { F.MaintChanged = AIMaintenance.PeekOptionsSigChanged(server, player, F.GearItems, out F.MaintOptSigNext); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("planner: maintenance options sig failed", e); }
        Lap.Mark("rg.text");
        AIPlanner.DroppedMark(F.ReportId);
        Lap.Mark("rg.plan");
        AIExperience.RecentFightsSnapshot(out F.FightRecords, out F.FightTally, out F.FightsNowT);
        AIKnowledge.Save(false);
        Lap.Mark("rg.fights");
        F.TakenEvents = AIPlanner.TakeEventsForReport();   // take the current batch before gathering new events
        F.TakenFailures = AIPlanner.TakeRecentFailuresFacts(F.Unix, F.NowT);
        var storedSpecial = AIShare.StoredSpecialGather();
        F.Me = CaptureMeBody(F.O, bagItems, bagOutside, storedSpecial, bagFree, bagTotal);
        F.DownEntries = AIVitals.RecentDownEntries(int.MaxValue);
        AIVitals.PruneLosses(F.NowT);
        F.BagTidyDraft = AIPlanner.BagTidyGather(server, player, trigger, F.ReportId);
        F.DeepGear = AIPlanner.DeepGearGather(server, player);
        AIVitals.SettleAsks(F.Unix);
        F.AvoidZones = AIPlanner.AvoidZonesNow();
        F.BagLockText = AIPlanner.BagLockText();
        F.HotbarPinText = AIPlanner.HotbarPinText();
        F.GearSets = AIGearSets.ReportLines(server, player);
        F.MemoryCounts = AIMemory.CaptureReportCounts();
        Lap.Mark("rg.me");
        CaptureNearStations(F);
        F.NearStationKeys = AIReportWorldGather.CaptureNearStationKeys(F.Near);
        Lap.Mark("rg.craft");
        F.PlaceEntries = AIPlaces.CapChars(AIPlaceGoal.BagPlaceableEntries(server, player), e => $"{e.id}:{e.count}", AIPlanReport.PlaceChars, out F.PlaceMore);
        AIBaseStockReader.ReadDue(server, "report");   // the base chests read before can_do and team.base (2 s)
        F.BaseGone = AIFacilityBook.ReportLines(server);
        F.Farm = AIFarm.Take(server, player, AIBody.Pos(server, player));
        F.FarmLastSeen = AIFarmPlotBook.LastSeen(F.Farm, F.NowT);
        F.CanFarmWhy = AIFarm.CanFarm(F.Farm, toolFacts: false);   // can_do uses only nullness; still note a worker waiting for widening
        F.BagFood = AIFood.InBag(server, player);
        F.CookSnap = AICook.CaptureReport(server, player, F.InvAll, F.BagFood.Count, F.O.hunger, F.Unix);
        try { F.Stations = AISmelt.KnownStations(server, player, record: true, reuseBaseFresh: true); }   // can_do.smelt and smelt_stations read it
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt can_do failed", e); }
        if (F.Stations != null)
        {
            try { F.SmeltCanDoFacts = AISmelt.CaptureCanDo(server, player, F.Stations); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt can_do failed", e); }
            try { F.SmeltStationFacts = AISmelt.CaptureStations(server, F.Stations, F.Unix); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt stations failed", e); }
            F.BaseFurnaces = AISmelt.CaptureBaseFurnaceStates(F.Stations);
        }
        else
        {
            F.BaseFurnaces = AIShare.SnapshotBaseFurnaceReportStates();
        }
        long reportNowMs = F.NowUtc.ToUnixTimeMilliseconds();
        try { F.SmeltUsable = AIShare.CaptureSmeltUsable(F.SmeltStationFacts, reportNowMs, out F.ReportShareEvals, F.BaseFurnaces); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: smelt usable failed", e); F.SmeltUsable = new Dictionary<string, SmeltUsablePair>(StringComparer.Ordinal); F.ReportShareEvals = null; }
        F.CanRecoverGrave = AIGrave.CanDo(server);
        F.BossPlaces = AIReportWorldGather.CaptureBossPlaces(server);
        F.HuntTargets = AIReportWorldGather.HuntTargetsFromBossPlaces(F.BossPlaces);
        try { F.CanSleep = AIBed.SleepBed(server, player, out _) != null; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: sleep can_do failed", e); }
        try
        {
            int2 meTile = AIBody.TileOf(F.O.pos);
            AITravel.PeekWalkOpen(meTile, out bool walkOpen);
            AIBrain.ReadExploreDigCapability(server, player, out bool canDig, out int mineDmg);
            bool noTarget = AIBrain.IsRecentExploreNoTargetStillValid(meTile, AITravel.MapRev, AIEdge.PlanMutationVer, mineDmg);
            F.CanExplore = ExploreCanDoRules.Evaluate(walkOpen, canDig, noTarget, out F.ExploreNote);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("planner: explore can_do failed", e);
            F.CanExplore = true;
            F.ExploreNote = "";
        }
        F.TacticCodes = AIBrain.GatherCanDoTacticCodes(server, player, F.NowT);
        Lap.Mark("rg.cando");
        F.SentChestHostGen = S._chestHostGen;
        AIShare.ChestSortTeamPrep(server, S.ChestHostEvent);
        try { F.Team = AIShare.TeamGather(F.ReportId, out F.TeamShown, out F.TeamNames, F.BaseFurnaces, reportNowMs, F.ReportShareEvals, coop); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("planner: team failed", e); F.Team = null; F.TeamShown = null; F.TeamNames = null; }
        Lap.Mark("rg.team");
        var visibleChestTiles = AIChestStock.VisibleChestTiles(server, player);
        var targetedTiles = CollectTargetedChestTiles(out var targetedTakes);
        bool hasLooked = AIBase.JustLooked(F.Unix, out int2 lookedTile);
        F.StockSnap = AIChestStock.SnapForReport(server, visibleChestTiles, targetedTiles, hasLooked, lookedTile);
        var targetedList = new List<(int x, int y)>(targetedTiles.Count);
        foreach (var t in targetedTiles) targetedList.Add((t.x, t.y));
        targetedList.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
        F.TargetedChestTiles = targetedList;
        F.TargetedTakes = targetedTakes;
        F.KnownPots = AICook.KnownPots();
        var memStations = new List<AIMemory.Station>();
        var planStations = new List<AIMemory.Station>();
        var planSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in AIMemory.AllStations())
        {
            string key = AIPlaces.ObjectId("station", m.id.ToString(), m.tile.x, m.tile.y);
            if (AIShare.IsBaseGone(key, m.seenUnix)) continue;
            memStations.Add(m);
            if (planSeen.Add(key)) planStations.Add(m);
        }
        foreach (var b in AIShare.BaseBoardStations(s => !s.Pot))
        {
            if (!planSeen.Add(b.Key)) continue;
            if (!AIBrain.TryItemPublic(b.Kind, out ObjectID bid, out _) || bid == ObjectID.None) continue;
            planStations.Add(new AIMemory.Station { id = bid, tile = new int2(b.X, b.Y), seenUnix = b.SeenMs / 1000 });
        }
        float2 stationRefPos = F.O.pos.xz;
        planStations.Sort((a, b) =>
        {
            int dc = math.distancesq(stationRefPos, (float2)a.tile).CompareTo(math.distancesq(stationRefPos, (float2)b.tile));
            if (dc != 0) return dc;
            int xc = a.tile.x.CompareTo(b.tile.x);
            return xc != 0 ? xc : a.tile.y.CompareTo(b.tile.y);
        });
        F.MemoryStations = memStations;
        F.PlanStations = planStations;
        var sharedStations = new List<AIMemory.Station>();
        foreach (var st in planStations)
        {
            if (AIPlaceGoal.IsSharedBaseFacility(server, st.id) || AICraft.IsActiveBossStatueAt(server, st.id, st.tile))
                sharedStations.Add(st);
        }
        F.SharedStations = sharedStations;
        F.WorldBases = AIBase.WorldBases();
        F.SharedBases = AIShare.SharedBases();
        F.BaseBasesLoaded = AIBase.BasesLoaded(AIPlayerSpikeMod.WorldId);
        F.BaseMainMoveVer = AIBase.MainMoveVersion;
        var baseMain = AIBase.MainBaseFacts();
        F.BaseMainSet = baseMain.set;
        F.BaseMainBy = baseMain.by;
        F.BaseText = AIWorldBaseSet.MainText(baseMain.set, baseMain.x, baseMain.y, baseMain.by);
        F.BaseTile = new int2(baseMain.x, baseMain.y);
        F.StandingBase = AIBase.StandingBase(F.O.pos);
        var playerTile = AIBody.TileOf(F.O.pos);
        int standingIdx = AIShareBases.IndexAt(F.SharedBases, playerTile.x, playerTile.y);
        F.StandingBaseId = standingIdx >= 0 ? (F.SharedBases[standingIdx].Id ?? "") : "";
        F.BaseBounds = new List<StockBaseBound>(F.SharedBases != null ? F.SharedBases.Count : 0);
        if (F.SharedBases != null)
        {
            int baseR = (int)Math.Round(AIShareBases.R);
            foreach (var b in F.SharedBases)
            {
                var bound = new StockBaseBound { Id = b.Id ?? "", X = b.X, Y = b.Y, R = baseR };
                var box = AIBaseArea.ShareBox(b);
                if (box.HasValue) bound.Boxes.Add((box.Value.x0, box.Value.y0, box.Value.x1, box.Value.y1));
                F.BaseBounds.Add(bound);
            }
        }
        F.BaseArea = AIBaseArea.ReportFact();
        bool showPlanPrefs = AIPlanRules.IsHostTrigger(trigger) || S.Orders.OpenAll().Count > 0;
        F.BasePlanPrefs = showPlanPrefs ? AIBasePlan.ReportPrefs(F.BaseBasesLoaded, F.BaseTile.x, F.BaseTile.y) : null;
        F.BaseAreaHook = AIShareBases.Area;
        if (F.StockSnap != null && F.StockSnap.Mems.Count > AIChestAreas.SplitAbove)
        {
            F.ChestFoodItems = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in F.StockSnap.Mems)
                foreach (var kv in m.items)
                    if (kv.Value > 0 && AIFood.HungerAdd(server, kv.Key, 0) > 0) F.ChestFoodItems.Add(kv.Key.ToString());
        }
        F.RepairStation = AIMaintenance.GatherRepairStation(server, player, F.InvAll, out F.LiveRepairStation, out F.LiveRepairTile);
        F.MaintainOptions = AIMaintenance.GatherMaintainOptionsData(server, player, F);
        F.ReinforceOptions = AIMaintenance.GatherReinforceOptions(server, player, F);
        F.FirstRepair = AIFirstRepair.ReportGather(server, player, trigger, F.ReportId, AIBrain.Goal.IsReal, S.Plan.Active, S.Orders, F.RepairStation);
        Lap.Mark("rg.base");
        string meId = AIAgent.Cur?.Id ?? "";
        F.FarmFixNotes = AIBasePlan.FarmFixNotesTake(meId);
        F.FarmFixNotesTaken = F.FarmFixNotes != null && F.FarmFixNotes.Count > 0;
        F.FarmPlanText = AIBasePlan.FarmReportText(server, player);
        F.FarmDeep = AIBasePlan.On ? AIBasePlan.FarmDeepStatus() : null;
        F.HubPolicy = AIHubPolicyGame.CaptureWorldFacts(server);
        F.FarmWaterKnown = AIFarm.KnownWaterCount;
        F.FarmTileFails = CaptureFarmTileFails(F);
        Lap.Mark("rg.food");
        F.NoPathLive = CaptureNoPaths(F);
        F.PeerBaseLive = CapturePeerBaseLive(F);
        try { F.MyPlannedDamage = AITunnel.PlannedDamage(server, player, out _, out _); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("report: planned mining damage unavailable", e); F.MyPlannedDamage = -1; }
        F.ChestPeerSeals = CaptureChestPeerSeals(F, F.MyPlannedDamage);
        CaptureBaseChestFoods(server, player, F);
        CaptureBaseChestCookIngredients(server, F);
        F.FailRefs = CaptureFailRefs(F);
        Lap.Mark("rg.nopath");
        Craft(F);
        F.PlacesSnap = AIReportWorldGather.CapturePlaces(server, F);
        F.ExperienceSnap = Experience(F);
        Lap.Mark("rg.exp");
        F.Mates = AITeammates.Visible(server, player, F.O.enemies);
        Lap.Mark("rg.mates");
        F.DownGoalGenSnapshot = S.DownGoalGen;
        F.LastAnsweredTimelineSeq = S.LastAnsweredTimelineSeq;
        F.BuiltHeld = S.Plan.IsHeld;
        F.BuiltHeldSource = S.Plan.IsHeld ? S.Plan.Held.Source : null;
        F.BuiltHeldAt = S.Plan.IsHeld ? S.Plan.Held.At : 0f;
        F.BuiltPaused = S.Plan.Paused != null;
        F.BuiltPauseSource = S.Plan.Paused != null ? S.Plan.Source : null;
        F.BuiltPauseIndex = S.Plan.Paused != null ? S.Plan.Index : -1;
        F.BuiltPausedAt = S.Plan.Paused != null ? S._pausedAt : 0f;
        F.GroundInput = AIReportGoalGroundGather.Prepare(server, player, F);
        F.Goal = AIPlanner.GoalFactsGather(server, player, F);   // reads only: the goal, the last result, the plan and the orders as Render draws them (Core/AIReportGoal)
        F.GearCalc = AIPlanner.GearCalcGather(server, player, F);   // reads only: after the chest snapshot and the fight records it reads
        F.Gear = AIMaintenance.GearFactsGather(server, player, F);   // reads only: gear, repair station and maintenance snapshots for Render (Core/AIReportGear)
        F.Stock = AIBase.StockFactsGather(server, player, F);   // reads only: chest, base, station, inventory and seed facts for Render and body.stock v2 (Core/AIReportStock)
        AIPlanner.PlanShortGather(server, player, F);   // reads only: current material shortage for report.plan.short while active or held
        F.HasBossCombat = AICombatBossRead.TryGetActiveBossRetreatContext(server, out F.BossCombat, out _, out F.BossCombatResetRadius);
        if (F.HasBossCombat && string.IsNullOrEmpty(F.BossCombat.BossName))
            F.BossCombat.BossName = F.BossCombat.BossId.ToString();
        F.HasCombatFlee = AIBrain.TryGetActiveFleeStatus(out F.CombatFlee);
        F.Vitals = AIVitals.VitalsFactsGather(server, player, F);   // reads only: HP, fights, downs, losses and grave ask facts for Render and body.vitals_facts v1 (Core/AIReportVitals)
        F.World = AIReportWorldGather.WorldFactsGather(F);
        (F.EventsFacts, F.ChatFacts) = AIPlanner.EventsFactsGather(F);   // reads only: taken events and chat snapshot for Render (Core/AIReportEvents)
        F.Obs = AIReportObsGather.ObsFactsGather(server, player, F);
        // Gather tail above is read-only; capture the post-gather sequence ceiling last.
        F.TimelineSeqAtGather = AITimelineSeq.Current();
        Lap.Mark("rg.facts");
        return F;
    }

    private static bool TryParseTargetedChestTile(string where, out int2 tile)
    {
        tile = default;
        if (string.IsNullOrEmpty(where) || !where.StartsWith("chest:", StringComparison.Ordinal)) return false;
        string norm = AIInventoryRules.ChestWhere(where);
        return AIChestAreas.GoalChest(norm, out tile);
    }

    private static void AddTargetedChestTile(HashSet<int2> tiles, HashSet<(string item, int x, int y)> takes, string where, bool isTake, string itemName)
    {
        if (!TryParseTargetedChestTile(where, out int2 t)) return;
        tiles.Add(t);
        if (isTake && !string.IsNullOrEmpty(itemName) && itemName != "null")
            takes.Add((itemName, t.x, t.y));
    }

    private static HashSet<int2> CollectTargetedChestTiles(out List<(string item, int x, int y)> targetedTakes)
    {
        var tiles = new HashSet<int2>();
        var takeSet = new HashSet<(string item, int x, int y)>();
        var g = AIBrain.Goal;
        if (g != null && g.IsReal)
            AddTargetedChestTile(tiles, takeSet, g.where, g.kind == GoalKind.Take && g.item != ObjectID.None, g.item != ObjectID.None ? g.item.ToString() : "");
        if (S.Plan != null)
        {
            if (S.Plan.Active)
            {
                var steps = S.Plan.Steps();
                for (int i = Math.Max(0, S.Plan.Index); i < steps.Count; i++)
                {
                    var st = steps[i];
                    if (st != null) AddTargetedChestTile(tiles, takeSet, st.Where, st.Do == "take", st.Item);
                }
            }
            if (S.Plan.IsHeld)
            {
                var heldSteps = AIReportGoal.HeldStepsOf(S.Plan);
                for (int i = Math.Max(0, S.Plan.Held.Index); i < heldSteps.Count; i++)
                {
                    var st = heldSteps[i];
                    if (st != null) AddTargetedChestTile(tiles, takeSet, st.Where, st.Do == "take", st.Item);
                }
            }
        }
        if (AIBrain.TryDirectChestPinTile(out int2 pinTile)) tiles.Add(pinTile);
        targetedTakes = new List<(string item, int x, int y)>(takeSet);
        targetedTakes.Sort((a, b) =>
        {
            int c = string.CompareOrdinal(a.item, b.item);
            if (c != 0) return c;
            return a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y);
        });
        return tiles;
    }

    private static HashSet<string> PinnedCanDoItems()
    {
        var pinned = new HashSet<string>(StringComparer.Ordinal);
        void Add(string s) { if (!string.IsNullOrEmpty(s) && s != "null") pinned.Add(s); }
        var g = AIBrain.Goal;
        if (g != null && g.IsReal && g.item != ObjectID.None) Add(g.item.ToString());
        if (S.Plan != null)
        {
            foreach (var st in S.Plan.KeepsSteps())
            {
                if (st == null) continue;
                Add(st.Item);
                Add(st.Second);
            }
        }
        if (S.Extra != null && S.Extra.Items != null)
        {
            foreach (var x in S.Extra.Items)
                if (x != null) Add(x.Item);
        }
        if (S.Orders != null)
        {
            foreach (var o in S.Orders.OpenAll())
                if (o?.Goal != null) Add(o.Goal.Item);
        }
        return pinned;
    }

    private static List<string> FilterGatherItems(World server, Entity player, List<ObjectID> known, HashSet<string> pinned)
    {
        var result = new List<string>(known.Count);
        for (int i = 0; i < known.Count; i++)
        {
            ObjectID id = known[i];
            string name = id.ToString();
            if (pinned != null && pinned.Contains(name)) { result.Add(name); continue; }
            ObjectInfo info = PugDatabase.GetObjectInfo(id, 0);
            if (info == null) continue;
            int objType = (int)info.objectType;
            bool isPetEgg = false;
            if (objType == AIChestSort.TypeNonUsable && !info.isStackable)
            {
                Entity prefab = AIInventory.Prefab(server, new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, amount = 1 } });
                if (prefab != Entity.Null && server.EntityManager.HasComponent<ObjectCategoryTagsCD>(prefab))
                    isPetEgg = ChestTags.Has(server.EntityManager.GetComponentData<ObjectCategoryTagsCD>(prefab).tagsBitMask, ChestTags.PetEgg);
            }
            var gf = new GatherFilterFacts
            {
                ObjectType = objType,
                ObjectTypeName = info.objectType.ToString(),
                TileType = (int)info.tileType,
                IsStackable = info.isStackable,
                IsSeed = objType == AIChestSort.TypePlaceable && AIFarm.IsSeed(server, id),
                IsCookedFood = objType == AIChestSort.TypeEatable && AICook.IsCookedFood(server, id, 0),
                IsSmeltOnly = objType == AIChestSort.TypeNonUsable && AISmelt.IsSmeltOnly(server, player, id),
                HasCraftRecipe = objType == AIChestSort.TypePlaceable && info.requiredObjectsToCraft != null && info.requiredObjectsToCraft.Count > 0,
                IsPetEgg = isPetEgg,
            };
            if (AIReportWorld.IsGatherCandidate(gf)) result.Add(name);
        }
        return result;
    }

    private static void CaptureNearStations(ReportFacts F)
    {
        World server = F.Server; Entity player = F.Player;
        F.Near = AICraft.StationsInView(server, player);
        var powerNear = AIPlaceGoal.PowerFacilitiesInView(server, player);
        if (powerNear.Count > 0)
        {
            var nearTiles = new HashSet<int2>();
            for (int i = 0; i < F.Near.Count; i++) nearTiles.Add(AIBody.TileOf(F.Near[i].pos));
            for (int i = 0; i < powerNear.Count; i++)
                if (nearTiles.Add(AIBody.TileOf(powerNear[i].pos))) F.Near.Add(powerNear[i]);
            F.Near.Sort((a, b) => a.dist.CompareTo(b.dist));
        }
    }

    // can_do.craft: computes real one-call button costs and available stock (bag + 10-tile button chests + same-base reachable shared chests)
    private static void Craft(ReportFacts F)
    {
        World server = F.Server; Entity player = F.Player;
        var rows = new List<(string where, string item, int have)>();
        var lines = new Dictionary<(string where, string item), CraftRecipeLine>();
        var fullMap = new Dictionary<(string where, string item), bool>();
        var bestHave = new Dictionary<(string where, string item), (int have, long availSum)>();
        var scopeBaseByKey = new Dictionary<(string where, string item), string>();
        var idByName = new Dictionary<string, ObjectID>(StringComparer.Ordinal);
        var pinned = F.PinnedCanDo;

        int2 playerTile = AIBody.TileOf(F.O.pos);
        string me = AIAgent.Cur?.Name ?? "";
        long reportNowMs = F.NowUtc.ToUnixTimeMilliseconds();
        var basePartsById = new Dictionary<string, StockPart>(StringComparer.Ordinal);
        if (F.StockSnap?.Parts != null)
        {
            for (int i = 0; i < F.StockSnap.Parts.Count; i++)
            {
                var p = F.StockSnap.Parts[i];
                if (p != null && p.Scope.StartsWith("base:", StringComparison.Ordinal))
                    basePartsById[p.Scope.Substring(5)] = p;
            }
        }
        var nearCache = new Dictionary<(int x, int y, bool isHand), StockPart>();
        var baseIdCache = new Dictionary<(int x, int y), string>();
        var farBaseCache = new Dictionary<(int x, int y, string baseId), Dictionary<string, int>>();
        var owedCache = new Dictionary<string, int>(StringComparer.Ordinal);
        var heldCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        var nearShareCache = new Dictionary<string, ShareCount>(StringComparer.Ordinal);
        var craftShareEvals = new Dictionary<string, ReportItemShare>(StringComparer.Ordinal);
        List<ReportSmeltStation> reportStations = null;
        var costCtx = AICraft.CaptureButtonCostContext(server, player);

        StockPart GetNear(int2 tile, string whereKey, bool isHand)
        {
            var nk = (tile.x, tile.y, isHand);
            if (nearCache.TryGetValue(nk, out var p)) return p;
            return nearCache[nk] = AIChestStock.Near(tile, whereKey, isHand ? AIStockScope.NearKind.Hand : AIStockScope.NearKind.Craft);
        }
        string GetBaseId(int2 tile)
        {
            var bk = (tile.x, tile.y);
            if (baseIdCache.TryGetValue(bk, out string id)) return id;
            return baseIdCache[bk] = AIChestStock.BaseIdAt(tile.x, tile.y) ?? "";
        }
        Dictionary<string, int> GetFarBaseCounts(int2 tile, string bid, StockPart bp)
        {
            if (bp == null || string.IsNullOrEmpty(bid)) return null;
            var fk = (tile.x, tile.y, bid);
            if (farBaseCache.TryGetValue(fk, out var counts)) return counts;
            counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int ci = 0; ci < bp.In.Count; ci++)
            {
                var c = bp.In[ci];
                if (c == null || c.Way.NoWay) continue;
                double dx = c.X - tile.x, dy = c.Y - tile.y;
                if (Math.Sqrt(dx * dx + dy * dy) <= AICraft.CraftChestRange) continue;
                foreach (var kv in c.Items)
                    if (kv.Value > 0) counts[kv.Key] = (counts.TryGetValue(kv.Key, out int cur) ? cur : 0) + kv.Value;
            }
            return farBaseCache[fk] = counts;
        }
        int GetOwed(string mat)
        {
            if (owedCache.TryGetValue(mat, out int n)) return n;
            try { n = AIShare.OwedCount(mat); } catch { n = 0; }
            return owedCache[mat] = n;
        }
        bool IsHeld(string mat)
        {
            if (heldCache.TryGetValue(mat, out bool h)) return h;
            try { h = AIShare.HeldByOthers(mat); } catch { h = false; }
            return heldCache[mat] = h;
        }
        ShareCount GetUsableNear(string mat)
        {
            if (nearShareCache.TryGetValue(mat, out var sc)) return sc;
            try { sc = AIShare.UsableNear(mat); } catch { sc = default; }
            return nearShareCache[mat] = sc;
        }
        ReportItemShare GetReportEval(string mat)
        {
            if (F.ReportShareEvals != null && F.ReportShareEvals.TryGetValue(mat, out var cached) && cached != null) return cached;
            if (craftShareEvals.TryGetValue(mat, out var local)) return local;
            if (reportStations == null) reportStations = AIShareClaims.StationsFromFacts(F.SmeltStationFacts);
            try { local = AIShare.EvaluateReportItemForReport(me, mat, reportStations, reportNowMs, includeOutsideBase: false); }
            catch { local = null; }
            return craftShareEvals[mat] = local;
        }

        void Row(string where, Entity stationEntity, int2 anchorTile, bool isHand, ObjectID cid)
        {
            string name = cid.ToString();
            if (!AICraft.TryUnitButtonCosts(server, player, stationEntity, cid, in costCtx, out _, out var unitCosts)
                || unitCosts == null || unitCosts.Count == 0)
                return;
            var nearPart = GetNear(anchorTile, isHand ? CraftStepRecipe.Hand : where, isHand);
            string baseId = GetBaseId(anchorTile);
            basePartsById.TryGetValue(baseId, out StockPart basePart);
            var farCounts = GetFarBaseCounts(anchorTile, baseId, basePart);

            var mats = new List<(string Id, int Need, int Have)>(unitCosts.Count);
            bool allMet = true;
            bool anyHave = false;
            long availSum = 0;
            for (int i = 0; i < unitCosts.Count; i++)
            {
                ObjectID matId = unitCosts[i].id;
                int need = unitCosts[i].need;
                string mat = matId.ToString();
                F.InvAll.TryGetValue(matId, out int bagRaw);
                int bagMine = Math.Max(0, bagRaw - GetOwed(mat));
                int nearRaw = nearPart != null ? nearPart.Count(mat) : 0;
                int farRaw = farCounts != null && farCounts.TryGetValue(mat, out int fr) ? fr : 0;
                int nearAvail, farAvail;
                if (!IsHeld(mat))
                {
                    nearAvail = nearRaw;
                    farAvail = farRaw;
                }
                else
                {
                    int nearShared = 0;
                    if (nearRaw > 0) { try { nearShared = AIShare.NearShared(mat, anchorTile.x, anchorTile.y, nearRaw); } catch { nearShared = nearRaw; } }
                    int nearOutside = Math.Max(0, nearRaw - nearShared);
                    var nearShare = GetUsableNear(mat);
                    var dn = new DrawNeed { Item = mat, Need = need, Bag = 0, NearChests = nearRaw, NearOutside = nearOutside };
                    nearAvail = (int)Math.Min(int.MaxValue, AIShareRules.DrawAvailable(dn, nearShare));
                    int nearSharedUsed = Math.Max(0, nearAvail - nearOutside);
                    if (basePart != null && farRaw > 0)
                    {
                        var eval = GetReportEval(mat);
                        int walkMine = eval != null && eval.Valid ? eval.Count.MineChestNow : farRaw;
                        int farCap = AIRepairFacts.FarShare(walkMine, nearShare.MineChestNow, nearSharedUsed, out _);
                        farAvail = Math.Min(farRaw, farCap);
                    }
                    else
                    {
                        farAvail = 0;
                    }
                }
                int avail = (int)Math.Min(int.MaxValue, (long)bagMine + nearAvail + farAvail);
                if (avail < need) allMet = false;
                if (avail > 0) anyHave = true;
                availSum += avail;
                mats.Add((mat, need, avail));
            }
            int have = allMet ? 2 : anyHave ? 1 : 0;
            bool isFull = have == 2 || (pinned != null && pinned.Contains(name));
            rows.Add((where, name, have));
            idByName[name] = cid;
            var key = (where, name);
            if (!bestHave.TryGetValue(key, out var prev) || have > prev.have || (have == prev.have && availSum > prev.availSum))
            {
                bestHave[key] = (have, availSum);
                lines[key] = new CraftRecipeLine { Item = name, Mats = mats };
                fullMap[key] = isFull;
                scopeBaseByKey[key] = baseId;
            }
        }

        foreach (var cid in AICraft.HandRecipes(server, player)) Row("손", Entity.Null, playerTile, true, cid);
        if (F.Near != null)
        {
            foreach (var st in F.Near)
            {
                if (AICook.IsPotItem(server, st.id) || !AICraft.PrefabManual(server, st.id)) continue;
                int2 stTile = AIBody.TileOf(st.pos);
                foreach (var r in st.recipes) Row(st.id.ToString(), st.entity, stTile, false, r);
            }
        }
        var groups = AIPlaces.CraftGroups(rows, AIPlanReport.CraftMax, out int craftMore);
        groups = AIPlaces.CapGroups(groups, (w, x) => fullMap[(w, x)] ? lines[(w, x)].Text : x, AIPlanReport.CraftChars, ref craftMore);
        F.CraftMore = craftMore;
        F.CraftIds = new List<ObjectID>();
        F.CraftGroups = new List<CanDoCraftGroupFact>();
        var usedBaseIds = new HashSet<string>(StringComparer.Ordinal);
        bool usedOutside = false;
        foreach (var gr in groups)
        {
            var group = new CanDoCraftGroupFact { Where = gr.where };
            foreach (var x in gr.items)
            {
                var key = (gr.where, x);
                if (fullMap[key]) group.Items.Add(lines[key]);
                else group.ShortItems.Add(x);
                if (idByName.TryGetValue(x, out ObjectID cid)) F.CraftIds.Add(cid);
                if (scopeBaseByKey.TryGetValue(key, out string bid) && !string.IsNullOrEmpty(bid)) usedBaseIds.Add(bid);
                else usedOutside = true;
            }
            F.CraftGroups.Add(group);
        }
        F.CraftScope = FormatCraftScope(F.SharedBases, usedBaseIds, usedOutside, F.CraftGroups.Count > 0);
    }

    private static string FormatCraftScope(IList<ShareBase> bases, HashSet<string> usedBaseIds, bool usedOutside, bool hasAny)
    {
        if (!hasAny) return "";
        if (usedBaseIds.Count == 0) return "기지 밖: 가방·주변 10칸 상자";
        if (!usedOutside && usedBaseIds.Count == 1)
        {
            string bid = "";
            foreach (var id in usedBaseIds) { bid = id; break; }
            bool isMain = false;
            if (bases != null)
            {
                for (int i = 0; i < bases.Count; i++)
                    if (bases[i].Id == bid) { isMain = bases[i].Main; break; }
            }
            return isMain
                ? "기지 안(본 기지): 가방·본 기지 공용 상자 가용 몫"
                : $"기지 안(전초기지 {bid}): 가방·해당 기지 공용 상자 가용 몫";
        }
        return usedOutside
            ? "기지 안 제작대는 해당 기지 공용 상자 가용 몫, 기지 밖은 가방·주변 10칸 상자"
            : "기지 안: 가방·각 제작대 소속 기지 공용 상자 가용 몫";
    }

    // experience memory (AIExperience / AIExpCore): recent goal runs and the goals that can be chosen now, keyed by what can_do offers
    private static ExpReportFacts Experience(ReportFacts F)
    {
        World server = F.Server; Entity player = F.Player;
        var expKeys = new List<string>();
        foreach (var x in F.KnownGather) expKeys.Add(AIGoalKinds.Of(GoalKind.Gather).WireName + ":" + x);
        foreach (var cid in F.CraftIds) expKeys.Add(AIGoalKinds.Of(GoalKind.Craft).WireName + ":" + cid);
        expKeys.Add(AIGoalKinds.Of(GoalKind.Explore).WireName); expKeys.Add(AIGoalKinds.ExperienceKey(GoalKind.Explore, "", false, "dig")); expKeys.Add(AIGoalKinds.Of(GoalKind.Follow).WireName); expKeys.Add(AIGoalKinds.Of(GoalKind.Farm).WireName); expKeys.Add(AIGoalKinds.Of(GoalKind.Cook).WireName); expKeys.Add(AIGoalKinds.Of(GoalKind.Goto).WireName);
        foreach (var e in F.PlaceEntries) expKeys.Add(AIGoalKinds.Of(GoalKind.Place).WireName + ":" + e.id);
        if (F.CanRecoverGrave) expKeys.Add(AIGoalKinds.Of(GoalKind.Grave).WireName);
        if (F.HuntTargets != null)
        {
            var seenBoss = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in F.HuntTargets)
            {
                if (AIPlaces.Parse(h, out var hr, out _) && hr.Kind == "boss" && !string.IsNullOrEmpty(hr.Item) && seenBoss.Add(hr.Item))
                    expKeys.Add(AIGoalKinds.ExperienceKey(GoalKind.Hunt, hr.Item, true));
            }
        }
        if (F.CanSleep) expKeys.Add(AIGoalKinds.Of(GoalKind.Sleep).WireName);
        if (AIFacilityBook.HasOpenSpill()) expKeys.Add(AIGoalKinds.Of(GoalKind.Pickup).WireName);
        return F.Slim ? AIExperience.CaptureReport(server, player, expKeys, F.Unix, new ExpSlim { PinKeys = AIPlanReport.SlimPinKeys() }) : AIExperience.CaptureReport(server, player, expKeys, F.Unix);
    }

    private static ReportFailRefSnapshot CaptureFailRefs(ReportFacts f)
    {
        var keep = new HashSet<long>();
        if (S.LastEnd != null && S.LastEnd.FailToken > 0) keep.Add(S.LastEnd.FailToken);
        if (S.EndedInInterval != null)
            for (int i = 0; i < S.EndedInInterval.Count; i++)
            {
                long t = S.EndedInInterval[i]?.FailToken ?? 0;
                if (t > 0) keep.Add(t);
            }
        if (S.Plan != null && S.Plan.IsHeld && S.Plan.Held?.Result != null && S.Plan.Held.Result.FailToken > 0) keep.Add(S.Plan.Held.Result.FailToken);
        S.Events.CollectFailTokens(keep);
        if (f?.TakenEvents != null)
            for (int i = 0; i < f.TakenEvents.Count; i++)
            {
                long t = f.TakenEvents[i]?.StepResult?.FailToken ?? 0;
                if (t > 0) keep.Add(t);
            }
        return AIExperience.SnapshotFailRefs(f?.NoPathLive, keep);
    }

    internal static List<(int id, int x, int y)> CaptureNoPathsNow(World server, Entity player, float nowT)
    {
        if (server == null || !server.IsCreated || !server.EntityManager.Exists(player)) return null;
        return CaptureNoPathsAt(AIBody.Pos(server, player), nowT);
    }

    private static List<(int id, int x, int y)> CaptureNoPaths(ReportFacts f)
        => f?.O == null ? null : CaptureNoPathsAt(f.O.pos, f.NowT);

    private static List<(int id, int x, int y)> CaptureNoPathsAt(float3 pos, float nowT)
    {
        try
        {
            string world = AIPlayerSpikeMod.WorldId;
            var mem = AIWayLayer.Memory.LoadedMem(AIAgent.Cur?.Id);
            if (mem == null || string.IsNullOrEmpty(world) || !AITravel.LoadedFor(world) || !math.all(math.isfinite(pos.xz))) return null;
            var tile = AIBody.TileOf(pos);
            var now = AIWayLayer.Memory.NowFor((tile.x, tile.y), AITravel.LoadedRoom(tile), nowT);
            var (live, errors) = AIWayMemory.CaptureNoPaths(mem, now);
            if (errors != null)
                foreach (var e in errors) AIPlayerSpikeMod.LogError("report: unreadable NoPath record", e);
            return live;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("report: NoPath memory unavailable", e); return null; }
    }

    private static List<FarmTileFailFact> CaptureFarmTileFails(ReportFacts F)
    {
        var mem = AIWayLayer.Memory.LoadedMem(AIAgent.Cur?.Id);
        if (mem == null) return new List<FarmTileFailFact>();
        var planSteps = new List<(GoalKind kind, string where)>();
        if (S.Plan != null && S.Plan.Active)
        {
            var steps = S.Plan.Steps();
            for (int i = Math.Max(0, S.Plan.Index); i < steps.Count; i++)
            {
                var st = steps[i];
                if (st != null && st.Do == "farm") planSteps.Add((GoalKind.Farm, st.Where ?? ""));
            }
        }
        var pick = AIFarmPlotBook.Pick(AIBody.TileOf(F.O.pos), out var baseAt);
        bool InBase(int x, int y) => baseAt(new int2(x, y)) == pick.Index;
        string GroundName(int gid) => gid >= 0 && Enum.IsDefined(typeof(PugTilemap.Tileset), (PugTilemap.Tileset)gid) ? ((PugTilemap.Tileset)gid).ToString() : "";
        var g = AIBrain.Goal;
        return mem.CollectFarmTileFails(
            F.NowT,
            InBase,
            g != null && g.IsReal ? g.kind : GoalKind.None,
            g != null && g.IsReal ? (g.where ?? "") : "",
            planSteps,
            GroundName);
    }

    private static PeerBaseLivePayload CapturePeerBaseLive(ReportFacts f)
    {
        try
        {
            string world = AIPlayerSpikeMod.WorldId;
            if (f == null || f.O == null || f.SharedBases == null || f.SharedBases.Count == 0
                || string.IsNullOrEmpty(world) || !math.all(math.isfinite(f.O.pos.xz)))
                return null;
            var reporter = AIAgent.InScope;
            if (reporter == null) return null;
            int BaseIdx(int x, int y) => AIShareBases.IndexAt(f.SharedBases, x, y, AIShareBases.R, f.BaseAreaHook);
            var meTile = AIBody.TileOf(f.O.pos);
            var basePoints = new List<int2>(f.SharedBases.Count);
            for (int i = 0; i < f.SharedBases.Count; i++)
                basePoints.Add(new int2(f.SharedBases[i].X, f.SharedBases[i].Y));
            int activeBase = AIFarmScope.Choose(meTile, basePoints, t => BaseIdx(t.x, t.y)).Index;
            var peekHalf = AIVision.PeekHalfExtents();
            PeerBaseLivePayload payload = null;
            foreach (var agent in AIAgent.All)
            {
                if (agent == null || agent == reporter || !AIPlayerSpikeMod.IsJoined(agent)) continue;
                var mem = AIWayLayer.Memory.LoadedMem(agent.Id);
                if (mem == null || mem.Live.Count == 0) continue;
                PeerBaseLive live = null;
                List<Exception> errors = null;
                Exception caught = null;
                using (AIAgent.Enter(agent))
                {
                    try
                    {
                        if (AITravel.LoadedFor(world))
                        {
                            var peerNow = AIWayLayer.Memory.NowFor((0, 0), 0, f.NowT, bodyKnown: false);
                            (live, errors) = AIWayMemory.CaptureBaseLive(mem, peerNow, BaseIdx, AIActFact.ItemName);
                        }
                    }
                    catch (Exception e) { caught = e; }
                }
                if (caught != null) AIPlayerSpikeMod.LogError($"report: peer base live memory unavailable ({agent.Id})", caught);
                if (errors != null)
                    foreach (var e in errors) AIPlayerSpikeMod.LogError($"report: unreadable peer base live record ({agent.Id})", e);
                if (live != null && live.FarmGm.Count > 0)
                {
                    for (int i = live.FarmGm.Count - 1; i >= 0; i--)
                    {
                        var gm = live.FarmGm[i];
                        if (gm.groundId < 0) continue;
                        int curG = AIFarm.GroundAtNow((meTile.x, meTile.y), true, gm.x, gm.y, peekHalf);
                        if (curG >= 0 && curG != gm.groundId) live.FarmGm.RemoveAt(i);
                    }
                }
                if (live != null && !live.Empty)
                {
                    if (payload == null) payload = new PeerBaseLivePayload { ActiveBase = activeBase };
                    payload.Peers[agent.Id] = live;
                }
            }
            return payload;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("report: peer base live memory unavailable", e); return null; }
    }

    private static List<ChestPeerSealFact> CaptureChestPeerSeals(ReportFacts f, int myPlannedDamage)
    {
        try
        {
            string world = AIPlayerSpikeMod.WorldId;
            if (f == null || f.O == null || f.StockSnap == null || f.StockSnap.Mems == null || f.StockSnap.Mems.Count == 0
                || string.IsNullOrEmpty(world) || !math.all(math.isfinite(f.O.pos.xz)))
                return null;
            var reporter = AIAgent.InScope;
            if (reporter == null) return null;
            bool IsInBase(int x, int y) => f.SharedBases != null && f.SharedBases.Count > 0
                && AIShareBases.IndexAt(f.SharedBases, x, y, AIShareBases.R, f.BaseAreaHook) >= 0;
            var outsideTiles = new HashSet<(int x, int y)>();
            for (int i = 0; i < f.StockSnap.Mems.Count; i++)
            {
                var t = f.StockSnap.Mems[i].tile;
                if (!IsInBase(t.x, t.y)) outsideTiles.Add((t.x, t.y));
            }
            if (outsideTiles.Count == 0) return null;
            var byTile = new Dictionary<(int x, int y), ChestPeerSealFact>();
            foreach (var agent in AIAgent.All)
            {
                if (agent == null || agent == reporter || !AIPlayerSpikeMod.IsJoined(agent)) continue;
                var mem = AIWayLayer.Memory.LoadedMem(agent.Id);
                if (mem == null || mem.Live.Count == 0) continue;
                List<(int x, int y, long unix, int needDamage, int testedDamage)> seals = null;
                List<Exception> errors = null;
                Exception caught = null;
                using (AIAgent.Enter(agent))
                {
                    try
                    {
                        if (AITravel.LoadedFor(world))
                        {
                            var peerNow = AIWayLayer.Memory.NowFor((0, 0), 0, f.NowT, bodyKnown: false);
                            (seals, errors) = AIWayMemory.CaptureChestToolSeals(mem, peerNow, myPlannedDamage, IsInBase);
                        }
                    }
                    catch (Exception e) { caught = e; }
                }
                if (caught != null) AIPlayerSpikeMod.LogError($"report: peer chest seal memory unavailable ({agent.Id})", caught);
                if (errors != null)
                    foreach (var e in errors) AIPlayerSpikeMod.LogError($"report: unreadable peer chest seal record ({agent.Id})", e);
                if (seals == null || seals.Count == 0) continue;
                string by = !string.IsNullOrEmpty(agent.Name) ? agent.Name : (agent.Id ?? "");
                for (int i = 0; i < seals.Count; i++)
                {
                    var s = seals[i];
                    var key = (s.x, s.y);
                    if (!outsideTiles.Contains(key)) continue;
                    if (!byTile.TryGetValue(key, out var cur) || s.unix > cur.Unix || (s.unix == cur.Unix && s.needDamage > cur.NeedDamage))
                    {
                        byTile[key] = new ChestPeerSealFact
                        {
                            X = s.x,
                            Y = s.y,
                            By = by,
                            Unix = s.unix,
                            NeedDamage = s.needDamage,
                            TestedDamage = s.testedDamage,
                        };
                    }
                }
            }
            return byTile.Count > 0 ? new List<ChestPeerSealFact>(byTile.Values) : null;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("report: peer chest seal memory unavailable", e); return null; }
    }

    // Scans carried usable inventory slots (hotbar, unlocked bag, active pouches) for timed positive buff potions,
    // caching per-(ObjectID, variation) consumption evaluation to avoid repeated ECS reads in the same tick.
    private static List<BuffPotionFact> CaptureBagBuffPotions(World server, Entity player,
        Dictionary<(ObjectID, int), (bool safe, string buffEffect)> edibleCache)
    {
        var res = new List<BuffPotionFact>();
        if (server == null) return res;
        var condTable = ConditionsTable.GetTable();
        if (condTable == null) return res;
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            var carried = AIInventory.CarriedSlots(server, player);
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int ci = 0; ci < carried.Count; ci++)
            {
                int slot = carried[ci];
                if (slot < 0 || slot >= buf.Length) continue;
                var id = buf[slot].objectID;
                if (id == ObjectID.None) continue;
                int variation = buf[slot].variation;
                ObjectInfo info = PugDatabase.GetObjectInfo(id, variation);
                if (info == null || info.objectType != ObjectType.Eatable) continue;
                if (AICook.IsCookedFood(server, id, variation)) continue;
                var cacheKey = (id, variation);
                if (!edibleCache.TryGetValue(cacheKey, out var eval))
                {
                    eval = AIBase.EvalUncookedEdible(server, id, variation, condTable);
                    edibleCache[cacheKey] = eval;
                }
                if (string.IsNullOrEmpty(eval.buffEffect)) continue;
                string itemName = id.ToString();
                string key = itemName + "\n" + eval.buffEffect;
                int n = info.isStackable ? buf[slot].amount : 1;
                if (n <= 0) continue;
                if (seen.TryGetValue(key, out int idx)) res[idx].Count += n;
                else
                {
                    seen[key] = res.Count;
                    res.Add(new BuffPotionFact { ItemId = itemName, Count = n, EffectText = eval.buffEffect });
                }
            }
            res.Sort((a, b) =>
            {
                int d = b.Count.CompareTo(a.Count);
                return d != 0 ? d : string.CompareOrdinal(a.ItemId, b.ItemId);
            });
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("buff potions in inventory failed", e);
            res.Clear();
        }
        return res;
    }

    private static void CaptureBaseChestFoods(World server, Entity player, ReportFacts f)
    {
        if (f == null) return;
        f.BagSafeEdibleCount = 0;
        f.BaseChestHealingFoods = null;
        f.BaseChestEdibleFoods = null;
        f.BagBuffPotions = null;
        f.BaseChestBuffPotions = null;
        f.BaseChestEdibleChecked = false;
        try
        {
            if (server == null || f.O == null) return;
            if (!string.IsNullOrEmpty(f.StandingBaseId))
                f.Supply = new RecoverySupplyFact { BaseId = f.StandingBaseId };
            var edibleCache = new Dictionary<(ObjectID, int), (bool safe, string buffEffect)>();
            f.BagBuffPotions = CaptureBagBuffPotions(server, player, edibleCache);
            f.BagSafeEdibleCount = AIBase.CountSafeBagEdible(server, f.BagFood, edibleCache);
            bool wantHeal = f.O.health < f.O.maxHealth && AIItems.HealingInInventory(server, player).Count == 0;
            bool wantEdible = f.O.hunger >= 0 && f.O.hunger < AIFood.EatBelow && f.BagSafeEdibleCount == 0;
            bool wantBuff = f.StandingBase.main && f.StandingBaseId == "base";
            AIBase.CaptureConfirmedBaseChestFoods(
                server,
                f.StockSnap?.Mems,
                f.StockSnap?.Chests,
                f.SharedBases,
                f.BaseAreaHook,
                wantHeal,
                wantEdible,
                wantBuff,
                f.Supply,
                out f.BaseChestHealingFoods,
                out f.BaseChestEdibleFoods,
                out f.BaseChestBuffPotions,
                out f.BaseChestEdibleChecked);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("report: base chest foods capture failed", e);
            f.BaseChestHealingFoods = null;
            f.BaseChestEdibleFoods = null;
            f.BagBuffPotions = null;
            f.BaseChestBuffPotions = null;
            f.BaseChestEdibleChecked = false;
        }
    }

    // Captures available cooking ingredients from confirmed base chests (standing base first, then main base fallback).
    private static void CaptureBaseChestCookIngredients(World server, ReportFacts f)
    {
        if (f?.CookSnap == null) return;
        f.CookSnap.BaseChestIngredients = new List<(string Id, int Count)>();
        f.CookSnap.BaseChestScope = "";
        try
        {
            var mems = f.StockSnap?.Mems;
            var stockChests = f.StockSnap?.Chests;
            var bases = f.SharedBases;
            if (server == null || mems == null || mems.Count == 0 || bases == null || bases.Count == 0) return;

            var ingCache = new Dictionary<ObjectID, bool>();
            var entriesByBase = new Dictionary<string, List<BaseChestHealInput>>(StringComparer.Ordinal);
            for (int i = 0; i < mems.Count; i++)
            {
                var m = mems[i];
                if (m == null) continue;
                var chest = stockChests != null && i < stockChests.Count ? stockChests[i] : null;
                if (chest != null && chest.Way.NoWay) continue;
                if (!AIBaseStockTake.ConfirmedTable(m.fromTable, m.tableFresh, m.openedUnix)) continue;
                int baseIndex = AIShareBases.IndexAt(bases, m.tile.x, m.tile.y, AIShareBases.R, f.BaseAreaHook);
                if (baseIndex < 0) continue;
                if (m.items == null || m.items.Count == 0) continue;

                string baseId = bases[baseIndex].Id ?? "";
                if (string.IsNullOrEmpty(baseId)) continue;

                foreach (var kv in m.items)
                {
                    if (kv.Value <= 0) continue;
                    var id = kv.Key;
                    if (!ingCache.TryGetValue(id, out bool isIng))
                    {
                        isIng = AICook.IsIngredient(server, id);
                        ingCache[id] = isIng;
                    }
                    if (!isIng) continue;

                    string itemName = id.ToString();
                    var input = new BaseChestHealInput { ItemId = itemName, InChest = kv.Value, OpenedUnix = m.openedUnix };
                    try
                    {
                        AIShare.ChestShareInfoReadOnly(itemName, m.tile.x, m.tile.y, out input.Shared, out input.BoardN, out input.MineUnseen, out input.SharedBudget);
                    }
                    catch (Exception e)
                    {
                        AIPlayerSpikeMod.LogError("report: chest cook share unavailable", e);
                        continue;
                    }
                    if (!entriesByBase.TryGetValue(baseId, out var list))
                        entriesByBase[baseId] = list = new List<BaseChestHealInput>();
                    list.Add(input);
                }
            }

            if (entriesByBase.Count == 0) return;

            Dictionary<string, int> picked = null;
            string pickedScope = "";
            if (!string.IsNullOrEmpty(f.StandingBaseId) && entriesByBase.TryGetValue(f.StandingBaseId, out var standingEntries))
            {
                var summed = AIReportVitals.SumConfirmedBaseChestItems(standingEntries);
                if (summed.Count > 0)
                {
                    picked = summed;
                    pickedScope = f.StandingBaseId;
                }
            }

            if (picked == null)
            {
                string mainId = entriesByBase.ContainsKey(AIWorldBaseSet.MainId)
                    ? AIWorldBaseSet.MainId
                    : AIShareBases.Main(bases).Id;
                if (!string.IsNullOrEmpty(mainId) && mainId != f.StandingBaseId && entriesByBase.TryGetValue(mainId, out var mainEntries))
                {
                    var summed = AIReportVitals.SumConfirmedBaseChestItems(mainEntries);
                    if (summed.Count > 0)
                    {
                        picked = summed;
                        pickedScope = mainId;
                    }
                }
            }

            if (picked == null || picked.Count == 0) return;

            var items = new List<(string Id, int Count)>(picked.Count);
            foreach (var kv in picked)
                if (kv.Value > 0) items.Add((kv.Key, kv.Value));
            if (items.Count > 0)
            {
                items.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                f.CookSnap.BaseChestIngredients = items;
                f.CookSnap.BaseChestScope = pickedScope;
            }
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("report: base chest cook ingredients capture failed", e);
            f.CookSnap.BaseChestIngredients = new List<(string Id, int Count)>();
            f.CookSnap.BaseChestScope = "";
        }
    }
}
