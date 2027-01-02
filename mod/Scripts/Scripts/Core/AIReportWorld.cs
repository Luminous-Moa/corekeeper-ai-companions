// AIReportWorld — pure DTOs, world/places/experience/memory/avoid/host/visible_players report renderers and body.world_facts serializer.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class SmeltAlertEvent
{
    public long Id;
    public long Unix;
    public long AlertedAtUnix;
    public long TimelineSeq;
    public int GoalRev;
    public string StationKey = "";
    public string Output = "";
    public int Expected;
    public long PutUnix;
    public bool BackKnown;
    public float BackWaitSec;
    public int OrderLeft;
    public int OrderMoved;

    public string DedupKey => AIReportWorld.FormatSmeltAlertEvent(this);
    public SmeltAlertEvent Clone() => (SmeltAlertEvent)MemberwiseClone();
}

public sealed class SmeltDeferredRowFact
{
    public string StationKey = "";
    public string Output = "";
    public int MineCount;
    public bool WaitKnown;
    public float WaitSec = -1f;
    public string WaitModel = "";
    public long SeenUnixMs;
    public long NowUnixMs;
    public bool IsOrderHold;
    public int OrderLeft;
    public int OrderMoved;
    public int OrderReserved;

    public SmeltDeferredRowFact Clone() => (SmeltDeferredRowFact)MemberwiseClone();
}

public enum FindAlertKind
{
    Seen = 1,
    Got = 2,
}

public sealed class FindGainFact
{
    public string ItemId { get; }
    public int Count { get; }
    public string NameKo { get; }

    public FindGainFact(string itemId, int count, string nameKo)
    {
        ItemId = itemId ?? "";
        Count = count;
        NameKo = nameKo ?? "";
    }
}

public sealed class FindAlertEvent
{
    private static readonly IReadOnlyList<FindGainFact> EmptyGains = Array.AsReadOnly(new FindGainFact[0]);

    public long Id { get; }
    public long Unix { get; }
    public long TimelineSeq { get; }
    public int GoalRev { get; }
    public FindAlertKind Kind { get; }
    public int ObjectId { get; }
    public string ObjectKey { get; }
    public int X { get; }
    public int Y { get; }
    public int W { get; }
    public int H { get; }
    public bool BaseSet { get; }
    public int BaseX { get; }
    public int BaseY { get; }
    public IReadOnlyList<FindGainFact> Gains { get; }
    public bool DroppedNear { get; }
    public bool HasToldKey { get; }
    public int ToldId { get; }
    public int ToldX { get; }
    public int ToldY { get; }

    private FindAlertEvent(
        long id,
        long unix,
        long timelineSeq,
        int goalRev,
        FindAlertKind kind,
        int objectId,
        string objectKey,
        int x,
        int y,
        int w,
        int h,
        bool baseSet,
        int baseX,
        int baseY,
        IReadOnlyList<FindGainFact> gains,
        bool droppedNear,
        bool hasToldKey,
        int toldId,
        int toldX,
        int toldY)
    {
        if (string.IsNullOrEmpty(objectKey)) throw new ArgumentException("objectKey is required", nameof(objectKey));
        Id = id;
        Unix = unix;
        TimelineSeq = timelineSeq;
        GoalRev = goalRev;
        Kind = kind;
        ObjectId = objectId;
        ObjectKey = objectKey;
        X = x;
        Y = y;
        W = Math.Max(1, w);
        H = Math.Max(1, h);
        BaseSet = baseSet;
        BaseX = baseX;
        BaseY = baseY;
        if (gains == null || gains.Count == 0)
        {
            Gains = EmptyGains;
        }
        else
        {
            var copy = new FindGainFact[gains.Count];
            for (int i = 0; i < gains.Count; i++)
                copy[i] = gains[i] ?? new FindGainFact("", 0, "");
            Gains = Array.AsReadOnly(copy);
        }
        DroppedNear = droppedNear;
        HasToldKey = hasToldKey;
        ToldId = toldId;
        ToldX = toldX;
        ToldY = toldY;
    }

    public static FindAlertEvent CreateSeen(
        int objectId,
        string objectKey,
        int x,
        int y,
        int w,
        int h,
        bool baseSet,
        int baseX,
        int baseY,
        bool hasToldKey = true,
        long id = 0,
        long unix = 0,
        int goalRev = 0,
        long timelineSeq = 0)
        => new FindAlertEvent(
            id, unix, timelineSeq, goalRev, FindAlertKind.Seen, objectId, objectKey, x, y, w, h,
            baseSet, baseX, baseY, EmptyGains, false,
            hasToldKey, hasToldKey ? objectId : 0, hasToldKey ? x : 0, hasToldKey ? y : 0);

    public static FindAlertEvent CreateGot(
        int objectId,
        string objectKey,
        int x,
        int y,
        IReadOnlyList<FindGainFact> gains,
        bool droppedNear,
        long id = 0,
        long unix = 0,
        int goalRev = 0,
        long timelineSeq = 0)
        => new FindAlertEvent(
            id, unix, timelineSeq, goalRev, FindAlertKind.Got, objectId, objectKey, x, y, 1, 1,
            false, 0, 0, gains, droppedNear,
            false, 0, 0, 0);

    public FindAlertEvent Clone() => this;
}

public sealed class FindAlertBundle
{
    private static readonly IReadOnlyList<FindAlertEvent> EmptyItems = Array.AsReadOnly(new FindAlertEvent[0]);
    private static readonly IReadOnlyList<FindAlertBundle> EmptyParts = Array.AsReadOnly(new FindAlertBundle[0]);

    public IReadOnlyList<FindAlertEvent> Items { get; }
    public IReadOnlyList<FindAlertBundle> Parts { get; }
    public bool IsGroup => Parts.Count > 0;

    public FindAlertBundle(IReadOnlyList<FindAlertEvent> items)
    {
        Parts = EmptyParts;
        if (items == null || items.Count == 0)
        {
            Items = EmptyItems;
        }
        else
        {
            var copy = new List<FindAlertEvent>(items.Count);
            for (int i = 0; i < items.Count; i++)
                if (items[i] != null) copy.Add(items[i].Clone());
            Items = Array.AsReadOnly(copy.ToArray());
        }
    }

    private FindAlertBundle(IReadOnlyList<FindAlertBundle> parts, bool _)
    {
        Items = EmptyItems;
        Parts = parts;
    }

    public static FindAlertBundle Combine(IReadOnlyList<FindAlertBundle> parts)
    {
        if (parts == null || parts.Count == 0) return new FindAlertBundle(EmptyItems);
        var copy = new List<FindAlertBundle>(parts.Count);
        for (int i = 0; i < parts.Count; i++)
            if (parts[i] != null) copy.Add(parts[i].Clone());
        if (copy.Count == 0) return new FindAlertBundle(EmptyItems);
        if (copy.Count == 1) return copy[0];
        return new FindAlertBundle(Array.AsReadOnly(copy.ToArray()), true);
    }

    public FindAlertBundle Clone() => this;
}

public sealed class FindEventFacts
{
    private static readonly IReadOnlyList<FindAlertBundle> EmptyBundles = Array.AsReadOnly(new FindAlertBundle[0]);

    public IReadOnlyList<FindAlertBundle> Bundles { get; }
    public bool HasAlerts => Bundles != null && Bundles.Count > 0;

    public FindEventFacts(IReadOnlyList<FindAlertBundle> bundles = null)
    {
        if (bundles == null || bundles.Count == 0)
        {
            Bundles = EmptyBundles;
        }
        else
        {
            var copy = new List<FindAlertBundle>(bundles.Count);
            for (int i = 0; i < bundles.Count; i++)
                if (bundles[i] != null) copy.Add(bundles[i].Clone());
            Bundles = Array.AsReadOnly(copy.ToArray());
        }
    }
}

public sealed class BaseBoundaryFacts
{
    private static readonly IReadOnlyList<(int X, int Y)> EmptyTiles = Array.AsReadOnly(new (int, int)[0]);
    private static readonly IReadOnlyList<(int X, int Y, string Why)> EmptyOpen = Array.AsReadOnly(new (int, int, string)[0]);

    public IReadOnlyList<(int X, int Y)> Targets { get; }
    public IReadOnlyList<(int X, int Y)> SealTargets { get; }
    public IReadOnlyList<(int X, int Y, string Why)> LeftOpen { get; }
    public bool HasPlan { get; }
    public bool Widening { get; }
    public int Unseen { get; }
    public int UncountedSeals { get; }
    public int LastSealWalls { get; }
    public string LastSealId { get; }

    public BaseBoundaryFacts(
        IReadOnlyList<(int X, int Y)> targets = null,
        IReadOnlyList<(int X, int Y)> sealTargets = null,
        IReadOnlyList<(int X, int Y, string Why)> leftOpen = null,
        bool hasPlan = false,
        bool widening = false,
        int unseen = 0,
        int uncountedSeals = 0,
        int lastSealWalls = 0,
        string lastSealId = null)
    {
        Targets = CopyTiles(targets);
        SealTargets = CopyTiles(sealTargets);
        LeftOpen = CopyOpen(leftOpen);
        HasPlan = hasPlan;
        Widening = widening;
        Unseen = unseen;
        UncountedSeals = uncountedSeals;
        LastSealWalls = lastSealWalls;
        LastSealId = lastSealId;
    }

    private static IReadOnlyList<(int X, int Y)> CopyTiles(IReadOnlyList<(int X, int Y)> src)
    {
        if (src == null || src.Count == 0) return EmptyTiles;
        var copy = new (int, int)[src.Count];
        for (int i = 0; i < src.Count; i++) copy[i] = src[i];
        return Array.AsReadOnly(copy);
    }

    private static IReadOnlyList<(int X, int Y, string Why)> CopyOpen(IReadOnlyList<(int X, int Y, string Why)> src)
    {
        if (src == null || src.Count == 0) return EmptyOpen;
        var copy = new (int, int, string)[src.Count];
        for (int i = 0; i < src.Count; i++) copy[i] = (src[i].X, src[i].Y, src[i].Why ?? "");
        return Array.AsReadOnly(copy);
    }
}

public sealed class HostFacts
{
    public bool InWorld = true;
    public int Distance;
    public string Name = "";
    public int StillSeconds;
}

public sealed class SmeltEventFacts
{
    private static readonly IReadOnlyList<SmeltAlertEvent> EmptyAlerts = Array.AsReadOnly(new SmeltAlertEvent[0]);
    private static readonly IReadOnlyList<OverlapAlertEvent> EmptyOverlaps = Array.AsReadOnly(new OverlapAlertEvent[0]);

    public IReadOnlyList<SmeltAlertEvent> Alerts = EmptyAlerts;
    public IReadOnlyList<OverlapAlertEvent> Overlaps = EmptyOverlaps;
    public bool HasAlert => Alerts != null && Alerts.Count > 0;
    public bool HasOverlap => Overlaps != null && Overlaps.Count > 0;
}

public sealed class SmeltCanDoRowFact
{
    public string Output = "";
    public SmeltUnsupported Unsupported;    // null: smelted here
    public SmeltRecipe Recipe;
    public int Bag, Chests, InputRoom;
    public AIStockScope.NearKind ChestScope = AIStockScope.NearKind.Smelt;   // the chests Chests counts
    public List<StockChest> Unseen = new List<StockChest>();               // of those, the ones no one read inside
    public float LeftNow = -1f;
}

public sealed class SmeltCanDoStationFact
{
    public string Key = "";
    public List<SmeltCanDoRowFact> Rows = new List<SmeltCanDoRowFact>();
}

public sealed class SmeltStationFact
{
    public string Key = "";
    public int X, Y;
    public bool InTop6, HasView, FromLoadOnly, InBase, Unknown, FreshRead;
    public SmeltView View;
    public BoardStation BaseState;
    public SmeltRecipe Recipe;
    public SmeltLoad Load;
    public long NowUnix;
    public string PendingItem = "";
    public int Pending;
    public string OutItem = "";
    public int OutNow;
    public int LeftSeconds = -1;
    public bool DoneEst;
    public bool Stalled;
}

public readonly struct SmeltUsablePair
{
    public int Out { get; }
    public int Pending { get; }

    public SmeltUsablePair(int outN, int pending)
    {
        Out = outN;
        Pending = pending;
    }
}

public sealed class SmeltStateFacts
{
    private static readonly IReadOnlyList<SmeltDeferredRowFact> EmptyDeferred = Array.AsReadOnly(new SmeltDeferredRowFact[0]);

    public List<SmeltCanDoStationFact> CanDo = new List<SmeltCanDoStationFact>();
    public List<SmeltStationFact> Stations = new List<SmeltStationFact>();
    public IReadOnlyList<SmeltDeferredRowFact> Deferred = EmptyDeferred;
    public Dictionary<string, SmeltUsablePair> Usable;
}

public sealed class BagFoodFact
{
    public string Id = "";
    public int Count;
    public int Hunger;
}

public enum FoodSourceKind { None, Unripe, RipeNoFood, RipeFood, Ground }

// What a food source on screen is: a wild plant not grown yet, grown with no food to drop, grown with its fruit showing, or a
// food growing in the ground that drops itself; Id the source, Harvest what breaking a plant drops, N how many, Hunger each one's
// hunger. Text is how it is told (null for a thing that is no food source).
public sealed class FoodSourceLook
{
    public FoodSourceKind Kind;
    public string Id = "", Harvest = "";
    public int N, Hunger;

    public string Text
    {
        get
        {
            switch (Kind)
            {
                case FoodSourceKind.Unripe: return $"덜 자란 {Id}(아직 열매 없음)";
                case FoodSourceKind.RipeNoFood: return $"다 자란 {Id}(부수면 {Harvest})";
                case FoodSourceKind.RipeFood: return $"다 자란 {Id}(열매가 보임) — 부수면 {Harvest} {N}개(하나에 배고픔 +{Hunger})";
                case FoodSourceKind.Ground: return $"땅에 난 {Id} — 부수면 {Id}가 떨어짐(배고픔 +{Hunger})";
                default: return null;
            }
        }
    }

    public FoodSourceLook Copy() => new FoodSourceLook { Kind = Kind, Id = Id, Harvest = Harvest, N = N, Hunger = Hunger };
}

public sealed class VisibleFoodSourceFact
{
    public FoodSourceLook Source;
    public float X, Z, Dist;
}

public sealed class DroppedFoodFact
{
    public string Id = "";
    public int Amount;
    public float Dist;
    public int Hunger;
}

public sealed class LearnedFoodFact
{
    public string Source = "";
    public string Item = "";
}

public sealed class FoodFacts
{
    public int Hunger = -1;
    public List<BagFoodFact> Bag = new List<BagFoodFact>();
    public bool? HasSafeBagEdible;
    public List<BaseChestHealFood> BaseChestEdibleFoods;
    public bool BaseChestEdibleChecked;
    public List<VisibleFoodSourceFact> Visible = new List<VisibleFoodSourceFact>();
    public List<DroppedFoodFact> Dropped = new List<DroppedFoodFact>();
    public List<LearnedFoodFact> Learned = new List<LearnedFoodFact>();
    public bool VisibleFailed, LearnedFailed;
}

public sealed class CookInViewPotFact
{
    public int X, Y;
    public int OutN;
    public bool Empty;
    public PotUseKind UseKind;
    public bool OutputMine;
    public PotLook Look;       // the pot as seen now
    public PotUse Avoid;       // why it is avoided (null when it may be used)
}

public sealed class CookMemPotFact
{
    public int X, Y;
    public long SeenUnix;
    public PotLook Last;       // the last look (null not looked at yet)
    public PotUse Avoid;       // why the last look avoided it (null usable)
    public int OutN;
    public bool Busy;
}

public sealed class CookFacts
{
    public List<(string Id, int Count)> Ingredients = new List<(string, int)>();
    public List<(string Id, int Count)> BaseChestIngredients = new List<(string, int)>();
    public string BaseChestScope = "";
    public List<CookInViewPotFact> InViewPots = new List<CookInViewPotFact>();
    public List<CookMemPotFact> MemPots = new List<CookMemPotFact>();
    public bool CanCook;
    public bool HasOutput;
}

// One craftable item and its recipe's materials in recipe order: each material, what one needs and what the bag has.
public sealed class CraftRecipeLine
{
    public string Item = "";
    public List<(string Id, int Need, int Have)> Mats = new List<(string, int, int)>();

    public static string MatsText(IReadOnlyList<(string Id, int Need, int Have)> mats)
    {
        if (mats == null || mats.Count == 0) return "재료 정보 없음";
        var sb = new StringBuilder(mats.Count * 20);
        for (int i = 0; i < mats.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var x = mats[i];
            sb.Append(x.Id).Append(' ').Append(x.Have).Append('/').Append(x.Need);
        }
        return sb.ToString();
    }

    public string Text => $"{Item}: {MatsText(Mats)}";
}

public struct GatherFilterFacts
{
    public int ObjectType;
    public string ObjectTypeName;
    public int TileType;
    public bool IsStackable;
    public bool IsSeed;
    public bool IsCookedFood;
    public bool IsSmeltOnly;
    public bool HasCraftRecipe;
    public bool IsPetEgg;
}

public sealed class CanDoCraftGroupFact
{
    public string Where = "";
    public List<CraftRecipeLine> Items = new List<CraftRecipeLine>();
    public List<string> ShortItems = new List<string>();
}

public sealed class CanDoPlaceFact
{
    public string Item = "";
    public int Count;
}

public sealed class CanDoCoreFacts
{
    public List<string> Gather = new List<string>();
    public List<CanDoCraftGroupFact> CraftGroups = new List<CanDoCraftGroupFact>();
    public int CraftMore;
    public string CraftScope = "";
    public List<CanDoPlaceFact> Place = new List<CanDoPlaceFact>();
    public int PlaceMore;
    public List<string> StationsInView = new List<string>();
    public bool CanStore;
    public bool CanHome;
    public bool CanCook;
    public List<string> Hunt = new List<string>();
    public List<string> Tactic;
    public bool CanSleep;   // a visible bed that is mine or free
    public bool CanExplore = true;
    public string ExploreNote = "";
}

public sealed class PlaceOutpostFact
{
    public string Id = "";
    public string By = "";
    public int X, Y;
}

public sealed class PlacePotFact
{
    public string Id = "";
    public int X, Y;
    public bool InMain;
    public PotUse Avoid;       // why the last look avoided it (null usable)
    public long SeenUnix;
}

public sealed class PlaceStationFact
{
    public string Id = "";
    public int X, Y;
    public bool InMain;
    public long SeenUnix;
}

public sealed class PlaceOreFact
{
    public string Ore = "";
    public int X, Y;
    public long SeenUnix;
}

public sealed class PlaceWaterFact
{
    public int X, Y;
}

public sealed class PlaceBossFact
{
    public string Id = "";
    public int X, Y;
    public long SeenUnix;
}

public sealed class PlaceWarpFact
{
    public string Id, Location;
    public int X, Y, Amount;
    public long SeenUnix;
    public WarpStateKind State;
}

public sealed class PlacesFacts
{
    public float MeX, MeZ;
    public string BaseText = "";
    public int BaseX, BaseY;
    public bool EdgePlanActive;
    public bool StandMain = true;
    public int StandX, StandY;
    public List<PlaceOutpostFact> Outposts = new List<PlaceOutpostFact>();
    public int FarmCount;
    public float FarmMinDist;
    public List<PlacePotFact> Pots = new List<PlacePotFact>();
    public List<PlaceLine> ChestLines = new List<PlaceLine>();
    public List<PlaceStationFact> Stations = new List<PlaceStationFact>();
    public List<PlaceOreFact> Ores = new List<PlaceOreFact>();
    public List<PlaceWaterFact> Waters = new List<PlaceWaterFact>();
    public List<PlaceWarpFact> Warps = new List<PlaceWarpFact>();
    public List<PlaceBossFact> Bosses = new List<PlaceBossFact>();

    public static PlacesFacts WithChestLines(PlacesFacts src, List<PlaceLine> chestLines)
    {
        var s = src ?? new PlacesFacts();
        return new PlacesFacts
        {
            MeX = s.MeX,
            MeZ = s.MeZ,
            BaseText = s.BaseText,
            BaseX = s.BaseX,
            BaseY = s.BaseY,
            EdgePlanActive = s.EdgePlanActive,
            StandMain = s.StandMain,
            StandX = s.StandX,
            StandY = s.StandY,
            Outposts = s.Outposts,
            FarmCount = s.FarmCount,
            FarmMinDist = s.FarmMinDist,
            Pots = s.Pots,
            ChestLines = chestLines ?? new List<PlaceLine>(),
            Stations = s.Stations,
            Ores = s.Ores,
            Waters = s.Waters,
            Bosses = s.Bosses,
            Warps = s.Warps,
        };
    }
}

public sealed class MemoryFacts
{
    public int Seen, Ores, Stations;
    public List<(string Id, int Count)> OreCounts = new List<(string Id, int Count)>();
}

public enum Compass { East, West, North, South }

public static class CompassWords
{
    // the side the larger of the two offsets points to (ties: east-west)
    public static Compass Of(float dx, float dy) => Math.Abs(dx) >= Math.Abs(dy) ? (dx > 0 ? Compass.East : Compass.West) : (dy > 0 ? Compass.North : Compass.South);
    public static string Word(Compass c) => c == Compass.East ? "동" : c == Compass.West ? "서" : c == Compass.North ? "북" : "남";
}

// What another player is seen doing: down, swinging, walking (and to which side), and the nearest enemy within 3 tiles of it
// (Enemy "" none). Text is the words the report and the follow candidate use.
public sealed class MateDoing
{
    public bool Down, Swing, Walking;
    public Compass WalkTo;
    public string Enemy = "";
    public float EnemyDist;

    public string Text
    {
        get
        {
            string walk = Walking ? $"{CompassWords.Word(WalkTo)}쪽으로 걷는 중" : "";
            string doing = Down ? "쓰러져 있음"
                : Swing ? (walk == "" ? "무기·도구를 휘두르는 중" : walk + ", 휘두르는 중") : walk == "" ? "서 있음" : walk;
            if (Enemy != "") doing += $", 적 {Enemy}이(가) {EnemyDist:F1}칸 옆에 있음";
            return doing;
        }
    }

    public static MateDoing CopyOf(MateDoing d) => d == null ? null
        : new MateDoing { Down = d.Down, Swing = d.Swing, Walking = d.Walking, WalkTo = d.WalkTo, Enemy = d.Enemy, EnemyDist = d.EnemyDist };
}

public sealed class VisiblePlayerFact
{
    public string Name = "";
    public bool IsAi;
    public int Distance;
    public Compass Direction;
    public int Health, MaxHealth;
    public MateDoing Doing;    // null: not read
}

public sealed class FarmTileFailFact
{
    public int X, Y;
    public WayReason Reason;
    public string Act = "";
    public string SeedId = "";
    public string GroundName = "";
    public int Count;
    public long LastUnix;
    public bool InCurrentWhere;
}

public sealed class WorldFarmDeepFacts
{
    public long Applied;
    public int CooldownLeftS;
    public string ExpandStatus = "none";
    public string ExpandWhy = "";
    public string PlanWhy = "";
    public long PlanAt;
}

public sealed class FarmFacts
{
    private static readonly IReadOnlyList<string> EmptyFixNotes = Array.AsReadOnly(new string[0]);

    public int Plots;
    public int InView;
    public int Empty;
    public int EmptyAll = -1;
    public int Growing;
    public int Dry;
    public int Ripe;
    public int NextRipeSeconds = -1;
    public FarmLastSeen LastSeen;   // the field's plots out of view as last seen by any member; null: none
    public List<(string Id, int Count)> Seeds = new List<(string, int)>();
    public int SeedsInChests;
    public string Hoe = "None";
    public string WaterCanName = "None";
    public int Water;
    public int WaterMax;
    public int WaterKnown;
    public bool CanFarm;
    public string PlanText = "";
    public IReadOnlyList<string> FixNotes = EmptyFixNotes;
    public List<FarmTileFailFact> TileFails = new List<FarmTileFailFact>();
    public WorldFarmDeepFacts Deep;

    public static IReadOnlyList<string> CopyFixNotes(IList<string> src)
    {
        if (src == null || src.Count == 0) return EmptyFixNotes;
        var copy = new List<string>(src.Count);
        for (int i = 0; i < src.Count; i++)
            if (!string.IsNullOrEmpty(src[i])) copy.Add(src[i]);
        return copy.Count == 0 ? EmptyFixNotes : Array.AsReadOnly(copy.ToArray());
    }

    public static FarmFacts FromNullScan(
        int seedsInChests,
        int waterKnown,
        bool canFarm,
        string planText,
        IList<string> fixNotes,
        List<FarmTileFailFact> tileFails,
        WorldFarmDeepFacts deep = null)
    {
        return new FarmFacts
        {
            SeedsInChests = seedsInChests,
            WaterKnown = waterKnown,
            CanFarm = canFarm,
            PlanText = planText ?? "",
            FixNotes = CopyFixNotes(fixNotes),
            TileFails = tileFails ?? new List<FarmTileFailFact>(),
            Deep = deep,
        };
    }
}

public sealed class ReportWorldFacts
{
    public List<(int id, int x, int y)> NoPathLive;
    public PeerBaseLivePayload PeerBaseLive;
    public WorldHubFacts Hub;
    public long Unix;
    public FindEventFacts Finds = new FindEventFacts();
    public BaseBoundaryFacts BaseBoundary;
    public IReadOnlyList<string> BaseGone;   // the base facilities gone from their tile (AIFacilityLines.Lines; null: none)
    public HostFacts Host = new HostFacts();
    public IReadOnlyList<AvoidZone> AvoidZones = new List<AvoidZone>();
    public PlacesFacts Places = new PlacesFacts();
    public MemoryFacts Memory = new MemoryFacts();
    public ExpReportFacts Experience;
    public List<VisiblePlayerFact> VisiblePlayers = new List<VisiblePlayerFact>();
    public SmeltEventFacts SmeltEvents = new SmeltEventFacts();
    public SmeltStateFacts Smelt = new SmeltStateFacts();
    public FoodFacts Food = new FoodFacts();
    public CookFacts Cook = new CookFacts();
    public FarmFacts Farm = new FarmFacts();
    public CanDoCoreFacts CanDo = new CanDoCoreFacts();
}

public static class AIReportWorld
{
    private static string TacticField(CanDoCoreFacts c)
        => c.Tactic != null && c.Tactic.Count > 0 ? "\"tactic\":" + PrecisionTacticJson.CodeArray(c.Tactic) + "," : "";

    public const int SideV = 5;

    public static bool FarmHasWork(FarmFacts f) => f != null && f.CanFarm;

    public static string HungerMeaning(int h) =>
        h < 0 ? "알 수 없음" : h < 25 ? "불이익 구간(최대 체력·공격력 감소 중)" : h >= 75 ? "배부름" : "보통(효과 없음)";

    // Builds one station's structured smelting state matching AISmeltRules.StateText branches.
    public static SmeltStationFact MakeStationFact(string key, int x, int y, SmeltView v, SmeltRecipe r, SmeltLoad load, long nowUnix, bool inTop6, bool inBase = false)
    {
        var f = new SmeltStationFact
        {
            Key = key ?? "",
            X = x,
            Y = y,
            InTop6 = inTop6,
            HasView = v != null,
            InBase = inBase,
            Unknown = inBase && v == null,
            View = v,
            Recipe = r,
            Load = load,
            NowUnix = nowUnix,
        };
        if (v == null) return f;

        int pendingObs = r != null && v.InputItem == r.Input ? AISmeltRules.Pending(v.InputN, r.PerOutput) : 0;
        int outN = AISmeltRules.OutputNow(v, r, nowUnix);
        int finishedSince = Math.Max(0, outN - v.OutputN);
        int pending = Math.Max(0, pendingObs - finishedSince);
        f.OutNow = outN;
        f.OutItem = outN > 0 ? (v.OutputN > 0 ? (v.OutputItem ?? "") : (r?.Output ?? "")) : "";

        if (r == null || v.InputItem != r.Input || pendingObs == 0)
        {
            f.Pending = 0;
            f.PendingItem = "";
            f.OutNow = v.OutputN;
            f.OutItem = v.OutputN > 0 ? (v.OutputItem ?? "") : "";
            f.DoneEst = false;
            f.Stalled = false;
            f.LeftSeconds = -1;
            return f;
        }

        if (AISmeltRules.OutputBlockedWhy(v, r) != null || (!v.Visible && outN >= AISmeltRules.OutputCap && pending > 0))
        {
            f.Pending = pending;
            f.PendingItem = r.Output ?? "";
            f.DoneEst = false;
            f.Stalled = true;
            f.LeftSeconds = -1;
            return f;
        }

        if (v.Visible && v.TimerLeft < 0f)
        {
            f.Pending = pendingObs;
            f.PendingItem = r.Output ?? "";
            f.OutNow = v.OutputN;
            f.OutItem = v.OutputN > 0 ? (v.OutputItem ?? "") : "";
            f.DoneEst = false;
            f.Stalled = true;
            f.LeftSeconds = -1;
            return f;
        }

        float left = AISmeltRules.RemainingNow(v, r, nowUnix);
        f.Pending = pending;
        f.PendingItem = pending > 0 ? (r.Output ?? "") : "";
        if (left <= 0f)
        {
            f.DoneEst = true;
            f.Stalled = false;
            f.LeftSeconds = 0;
        }
        else
        {
            f.DoneEst = false;
            f.Stalled = false;
            f.LeftSeconds = (int)Math.Round(left, MidpointRounding.AwayFromZero);
        }
        return f;
    }

    // Builds a base station's structured smelting state from the shared read-time BoardStation copy without elapsed-time estimation.
    public static SmeltStationFact MakeBaseStationFact(string key, int x, int y, BoardStation bs, SmeltRecipe r, SmeltLoad load, long nowUnix, bool inTop6, bool freshRead = false)
    {
        bool known = bs != null && bs.StateKnown && bs.StateMs > 0;
        var f = new SmeltStationFact
        {
            Key = key ?? "",
            X = x,
            Y = y,
            InTop6 = inTop6,
            HasView = known,
            InBase = true,
            Unknown = !known,
            FreshRead = known && freshRead,
            BaseState = known ? bs : null,
            Recipe = r,
            Load = load,
            NowUnix = nowUnix,
        };
        if (!known) return f;

        int outN = Math.Max(0, bs.OutputN);
        string outItem = outN > 0 ? (bs.OutputItem ?? "") : "";
        int pending = r != null && bs.InputItem == r.Input ? AISmeltRules.Pending(bs.InputN, r.PerOutput) : Math.Max(0, bs.Coming);
        string pendingItem = pending > 0 ? (r != null && bs.InputItem == r.Input ? (r.Output ?? "") : (bs.ComingItem ?? "")) : "";
        f.OutNow = outN;
        f.OutItem = outItem;
        f.Pending = pending;
        f.PendingItem = pendingItem;

        if (pending == 0)
        {
            f.DoneEst = false;
            f.Stalled = false;
            f.LeftSeconds = -1;
            return f;
        }
        if (bs.Blocked || AISmeltRules.OutputBlockedWhy(bs, r) != null || bs.TimerHidden || bs.Stalled || bs.Left < 0f)
        {
            f.DoneEst = false;
            f.Stalled = true;
            f.LeftSeconds = -1;
            return f;
        }
        f.DoneEst = false;
        f.Stalled = false;
        f.LeftSeconds = (int)Math.Round(bs.Left, MidpointRounding.AwayFromZero);
        return f;
    }

    // Evaluates whether the main bag slots contain at least one valid cooking ingredient pair.
    public static void SelectCookPairs(
        IList<(string id, int count)> mainSlots,
        Func<string, string, bool> isValidPair,
        out bool hasValidMainPair)
    {
        hasValidMainPair = false;
        if (mainSlots == null || isValidPair == null) return;

        for (int i = 0; i < mainSlots.Count; i++)
        {
            if (mainSlots[i].count <= 0) continue;
            for (int j = i; j < mainSlots.Count; j++)
            {
                if (mainSlots[j].count <= 0) continue;
                if ((i != j || mainSlots[i].count >= 2) && isValidPair(mainSlots[i].id, mainSlots[j].id))
                {
                    hasValidMainPair = true;
                    return;
                }
            }
        }
    }

    // Strict weak ordering for auto-selecting a cooking ingredient pair when ingredients are unspecified.
    public static bool CookPairBefore(
        bool aBetter, int aGain, int aBuffs, bool aDistinct, int aHunger, int aCount,
        bool bBetter, int bGain, int bBuffs, bool bDistinct, int bHunger, int bCount)
    {
        if (aBetter != bBetter) return aBetter;
        bool aNonNeg = aGain >= 0, bNonNeg = bGain >= 0;
        if (aNonNeg != bNonNeg) return aNonNeg;
        int aBucket = aNonNeg ? aGain / 5 : aGain;
        int bBucket = bNonNeg ? bGain / 5 : bGain;
        if (aBucket != bBucket) return aBucket > bBucket;
        if (aBuffs != bBuffs) return aBuffs > bBuffs;
        if (aDistinct != bDistinct) return aDistinct;
        if (aGain != bGain) return aGain > bGain;
        if (aHunger != bHunger) return aHunger > bHunger;
        return aCount > bCount;
    }

    // Returns true when cooking may draw from another player's pot output (hungry below eatBelow or no bag food).
    public static bool IsHungryForCook(int cookHunger, int eatBelow, int bagFoodCount) =>
        (cookHunger >= 0 && cookHunger < eatBelow) || bagFoodCount == 0;

    // Evaluates CanCook and HasOutput from in-view pots, remembered pots, hunger status, and main-slot pair presence.
    public static void EvaluateCookPots(
        IList<CookInViewPotFact> inView,
        IList<CookMemPotFact> memPots,
        bool hungry,
        bool hasValidMainPair,
        out bool canCook,
        out bool hasOutput)
    {
        canCook = hasValidMainPair;
        hasOutput = false;
        var inViewTiles = new HashSet<(int, int)>();

        if (inView != null)
        {
            foreach (var pot in inView)
            {
                if (pot == null) continue;
                inViewTiles.Add((pot.X, pot.Y));
                if (pot.OutN > 0) hasOutput = true;
                if (!canCook && (pot.UseKind == PotUseKind.Mine && (pot.OutN > 0 || !pot.Empty)
                    || pot.UseKind == PotUseKind.Use && pot.OutN > 0 && (pot.OutputMine || hungry)))
                {
                    canCook = true;
                }
            }
        }

        if (memPots != null)
        {
            foreach (var m in memPots)
            {
                if (m == null) continue;
                if (!canCook && m.Avoid == null && (m.OutN > 0 || m.Busy)) canCook = true;
                if (!hasOutput && !inViewTiles.Contains((m.X, m.Y)) && m.OutN > 0) hasOutput = true;
            }
        }
    }

    private static string JoinAlertSegments(string acc, string seg)
    {
        if (string.IsNullOrEmpty(seg)) return acc;
        if (string.IsNullOrEmpty(acc)) return seg;
        if (acc.IndexOf(seg, StringComparison.Ordinal) >= 0) return acc;
        if (seg.IndexOf(acc, StringComparison.Ordinal) >= 0) return seg;
        return acc + " / " + seg;
    }

    public static string FormatSmeltAlertEvent(SmeltAlertEvent ev)
    {
        if (ev == null) return "";
        string tail = ev.BackKnown ? $" — 지금 돌아가면 약 {SmeltOverlap.Sec(ev.BackWaitSec)}초 더 섬" : "";
        return AISmeltRules.ReadyText(ev.StationKey, ev.Output, ev.Expected, ev.PutUnix, ev.AlertedAtUnix)
            + tail
            + AISmeltRules.OrderReadyText(ev.OrderLeft, ev.OrderMoved);
    }

    public static string RenderSmeltAlert(IReadOnlyList<SmeltAlertEvent> events)
    {
        if (events == null || events.Count == 0) return "";
        string acc = null;
        for (int i = 0; i < events.Count; i++)
            acc = JoinAlertSegments(acc, FormatSmeltAlertEvent(events[i]));
        return acc ?? "";
    }

    public static string SmeltAlertField(ReportWorldFacts w, Func<string, string> esc)
    {
        string text = RenderSmeltAlert(w?.SmeltEvents?.Alerts);
        return string.IsNullOrEmpty(text) ? "" : $"\"smelt_alert\":\"{E(esc, text)}\",";
    }

    public static string FormatOverlapAlertEvent(OverlapAlertEvent ev)
    {
        if (ev?.Facts == null) return "";
        return SmeltOverlap.Text(ev.Facts);
    }

    public static string RenderOverlapAlert(IReadOnlyList<OverlapAlertEvent> events)
    {
        if (events == null || events.Count == 0) return "";
        string acc = null;
        for (int i = 0; i < events.Count; i++)
            acc = JoinAlertSegments(acc, FormatOverlapAlertEvent(events[i]));
        return acc ?? "";
    }

    public static string SmeltOverlapField(ReportWorldFacts w, Func<string, string> esc)
    {
        string text = RenderOverlapAlert(w?.SmeltEvents?.Overlaps);
        return string.IsNullOrEmpty(text) ? "" : $"\"smelt_overlap\":\"{E(esc, text)}\",";
    }

    public static string FormatSmeltDeferredRow(SmeltDeferredRowFact row)
    {
        if (row == null) return "";
        var back = new SmeltWaitEst
        {
            W = row.WaitKnown ? row.WaitSec : -1f,
            Model = row.WaitKnown ? (string.IsNullOrEmpty(row.WaitModel) ? SmeltOverlap.QueueEnd : row.WaitModel) : SmeltOverlap.Unknown,
        };
        double seenAgo = -1;
        if (row.SeenUnixMs > 0 && row.NowUnixMs > 0)
        {
            double diff = (row.NowUnixMs - row.SeenUnixMs) / 1000.0;
            if (diff >= 60.0) seenAgo = diff;
        }
        string line = DeferRule.Line(row.StationKey, row.Output, row.MineCount, back, seenAgo);
        if (!row.IsOrderHold) return line;
        int left = row.OrderLeft;
        int moved = row.OrderMoved;
        int there = row.OrderReserved;
        return line
            + $" (넣은 순서 장부: 시설에 {left}개{(moved > 0 ? there > 0 ? $", 남이 상자로 옮겨 둔 {Math.Min(moved, there)}개" : $", 옮겨진 {moved}개는 행방 모름(예약 없음)" : "")}{(left > 0 || there > 0 ? " — smelt take나 그 몫이 든 상자에서 take로 꺼내기로 답하면 그 단계가 끝날 때까지 내 예약, 꺼내지 않기로 하면 공용" : "")})";
    }

    public static string RenderSmeltDeferred(IReadOnlyList<SmeltDeferredRowFact> rows)
    {
        if (rows == null || rows.Count == 0) return "";
        var parts = new List<string>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            string t = FormatSmeltDeferredRow(rows[i]);
            if (!string.IsNullOrEmpty(t)) parts.Add(t);
        }
        return parts.Count == 0 ? "" : string.Join(" / ", parts);
    }

    public static string SmeltDeferredField(ReportWorldFacts w, Func<string, string> esc)
    {
        string text = RenderSmeltDeferred(w?.Smelt?.Deferred);
        return string.IsNullOrEmpty(text) ? "" : $"\"smelt_deferred\":\"{E(esc, text)}\",";
    }

    public static string RenderFindBundle(FindAlertBundle bundle)
    {
        if (bundle == null) return "";
        if (bundle.IsGroup)
        {
            string acc = null;
            for (int i = 0; i < bundle.Parts.Count; i++)
                acc = JoinAlertSegments(acc, RenderFindBundle(bundle.Parts[i]));
            return acc ?? "";
        }
        if (bundle.Items == null || bundle.Items.Count == 0) return "";
        var parts = new List<string>(bundle.Items.Count);
        for (int i = 0; i < bundle.Items.Count; i++)
        {
            string t = AIRareFinds.FormatEventFact(bundle.Items[i]);
            if (!string.IsNullOrEmpty(t)) parts.Add(t);
        }
        return AIRareFinds.Bundle(parts) ?? "";
    }

    public static string RenderFindAlert(FindEventFacts finds)
    {
        if (finds?.Bundles == null || finds.Bundles.Count == 0) return "";
        string acc = null;
        for (int i = 0; i < finds.Bundles.Count; i++)
            acc = JoinAlertSegments(acc, RenderFindBundle(finds.Bundles[i]));
        return acc ?? "";
    }

    public static string FindAlertField(ReportWorldFacts w, Func<string, string> esc)
    {
        string text = RenderFindAlert(w?.Finds);
        return string.IsNullOrEmpty(text) ? "" : $"\"find_alert\":\"{E(esc, text)}\",";
    }

    internal static List<(int X, int Y)> SampleBoundaryTiles(IReadOnlyList<(int X, int Y)> tiles)
    {
        var ordered = new List<(int X, int Y)>(tiles.Count);
        for (int i = 0; i < tiles.Count; i++) ordered.Add(tiles[i]);
        ordered.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return ordered.Count > 4 ? ordered.GetRange(0, 4) : ordered;
    }

    private static string FormatBoundaryCoords(IReadOnlyList<(int X, int Y)> tiles)
    {
        if (tiles == null || tiles.Count == 0) return "";
        var sample = SampleBoundaryTiles(tiles);
        var parts = new string[sample.Count];
        for (int i = 0; i < sample.Count; i++) parts[i] = $"({sample[i].X},{sample[i].Y})";
        return " (" + string.Join(" ", parts) + (tiles.Count > 4 ? " …)" : ")");
    }

    public static string FormatBaseBoundary(BaseBoundaryFacts b)
    {
        if (b == null) return null;
        int targetCount = b.Targets == null ? 0 : b.Targets.Count;
        string text = b.HasPlan
            ? $"둘레 막을 틈 {targetCount}칸{FormatBoundaryCoords(b.Targets)}, 확인 전 {b.Unseen}칸"
            : "본 기지 둘레 계획 없음";
        if (b.Widening)
        {
            int sealCount = b.SealTargets == null ? 0 : b.SealTargets.Count;
            text += $", 넓히기 봉쇄 대상 {sealCount}칸{FormatBoundaryCoords(b.SealTargets)}"
                + (b.UncountedSeals > 0 ? $"(계산 전 일감 {b.UncountedSeals}개)" : "");
        }
        if (b.LastSealId != null)
            text += $", 최근 넓히기 봉쇄 {b.LastSealId} 완료" + (b.LastSealWalls > 0 ? $"({b.LastSealWalls}칸 막음)" : "");
        if (b.LeftOpen == null || b.LeftOpen.Count == 0) return text;
        var ordered = new List<(int X, int Y, string Why)>(b.LeftOpen.Count);
        for (int i = 0; i < b.LeftOpen.Count; i++) ordered.Add(b.LeftOpen[i]);
        ordered.Sort((a, c) => a.Y != c.Y ? a.Y.CompareTo(c.Y) : a.X.CompareTo(c.X));
        int take = Math.Min(4, ordered.Count);
        var shown = new string[take];
        for (int i = 0; i < take; i++) shown[i] = $"({ordered[i].X},{ordered[i].Y}) {ordered[i].Why}";
        return text + $", 열린 채 둔 곳 {ordered.Count}칸 (" + string.Join(", ", shown) + (ordered.Count > take ? ", …)" : ")");
    }

    public static string BaseBoundaryField(ReportWorldFacts w, Func<string, string> esc)
    {
        string text = FormatBaseBoundary(w?.BaseBoundary);
        return text == null ? "" : $"\"base_boundary\":\"{E(esc, text)}\",";
    }

    // the base facilities gone from their tile and not settled, a row each ("" none: no field)
    public static string BaseGoneField(ReportWorldFacts w, Func<string, string> esc)
    {
        if (w?.BaseGone == null || w.BaseGone.Count == 0) return "";
        var rows = new List<string>(w.BaseGone.Count);
        foreach (var t in w.BaseGone) rows.Add("\"" + E(esc, t) + "\"");
        return "\"base_gone\":[" + string.Join(",", rows) + "],";
    }

    public static string AvoidField(ReportWorldFacts w, Func<string, string> esc)
        => $"\"avoid\":{AIAvoidList.ReportJson(w?.AvoidZones, w?.Unix ?? 0, s => E(esc, s))},";

    // Single source of truth shared between AIMemory.Summary() and the report's memory field.
    public static string MemorySummaryText(int seen, int ores, int stations)
        => $"본 땅 {seen}칸, 기억한 광석 {ores}곳, 기억한 제작대 {stations}곳";

    public static string MemoryText(MemoryFacts m)
    {
        var f = m ?? new MemoryFacts();
        var parts = new List<string>();
        foreach (var x in f.OreCounts)
            if (x.Count > 0) parts.Add($"{(string.IsNullOrEmpty(x.Id) ? "기타" : x.Id)} {x.Count}곳");
        if (parts.Count == 0) return MemorySummaryText(f.Seen, f.Ores, f.Stations);
        return $"본 땅 {f.Seen}칸, 기억한 광석 {f.Ores}곳({string.Join(", ", parts)}), 기억한 제작대 {f.Stations}곳";
    }

    public static string MemoryField(ReportWorldFacts w, Func<string, string> esc)
        => $"\"memory\":\"{E(esc, MemoryText(w?.Memory))}\",";

    public static string HostField(ReportWorldFacts w)
    {
        var h = w?.Host;
        bool inWorld = h == null ? true : h.InWorld;
        int dist = h?.Distance ?? 0;
        return $"\"host\":{{\"in_world\":{(inWorld ? "true" : "false")},\"distance\":{dist}}},";
    }

    public static string HostObject4Zone(ReportWorldFacts w, Func<string, string> esc)
    {
        var h = w?.Host;
        bool inWorld = h == null ? true : h.InWorld;
        var sb = new StringBuilder();
        sb.Append("{\"in_world\":").Append(inWorld ? "true" : "false");
        if (inWorld) sb.Append(",\"distance\":").Append(h?.Distance ?? 0);
        if (!string.IsNullOrEmpty(h?.Name)) sb.Append(",\"name\":\"").Append(E(esc, h.Name)).Append('"');
        if (inWorld && h != null && h.StillSeconds >= (int)HostStillTracker.ReportMinSeconds)
            sb.Append(",\"still_s\":").Append(h.StillSeconds);
        sb.Append('}');
        return sb.ToString();
    }

    // Renders visible_players using Core's TeamRenderResult (failed/absent team restores doing).
    public static string VisiblePlayersField(ReportWorldFacts w, TeamRenderResult team, Func<string, string> esc)
        => VisiblePlayersField(w, team.Succeeded ? team.MemberNames : null, esc);

    // Renders visible_players using the caller's live teamNames set (null when TeamJson failed).
    public static string VisiblePlayersField(ReportWorldFacts w, ICollection<string> teamNames, Func<string, string> esc)
    {
        var mates = w?.VisiblePlayers;
        if (mates == null || mates.Count == 0) return "\"visible_players\":[],";
        var sb = new StringBuilder("\"visible_players\":[");
        for (int i = 0; i < mates.Count; i++)
        {
            var p = mates[i];
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"name\":\"{E(esc, p.Name)}\",\"role\":\"{(p.IsAi ? "ai_teammate" : "host")}\",\"distance\":{p.Distance},\"direction\":\"{CompassWords.Word(p.Direction)}\",\"hp\":\"{p.Health}/{p.MaxHealth}\"");
            if (teamNames == null || !teamNames.Contains(p.Name))
                sb.Append($",\"doing\":\"{E(esc, p.Doing?.Text ?? "")}\"");
            sb.Append('}');
        }
        sb.Append("],");
        return sb.ToString();
    }

    public static string ExperienceField(ReportWorldFacts w)
        => $"\"experience\":{ExpReport.RenderJson(w?.Experience)},";

    // Builds PlaceLine entries from captured raw place facts using the shared report unix clock.
    public static List<PlaceLine> BuildPlaceLines(PlacesFacts p, long nowUnix)
    {
        var lines = new List<PlaceLine>();
        if (p == null) return lines;
        float D(int x, int y)
        {
            float dx = p.MeX - x, dz = p.MeZ - y;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        float baseDist = D(p.BaseX, p.BaseY);
        lines.Add(new PlaceLine
        {
            Group = "fixed",
            Dist = -3,
            Text = $"base 본 기지 {p.BaseText}, {AIFmt.F(baseDist, 0)}칸{(p.EdgePlanActive ? ", 둘레 있음" : "")}{(p.StandMain ? "" : $" — 지금 전초기지 ({p.StandX},{p.StandY}) 안이라 base·where 없는 place는 그 전초기지에 놓음")}",
        });
        if (p.Outposts != null)
        {
            foreach (var ob in p.Outposts)
            {
                if (ob == null) continue;
                float od = D(ob.X, ob.Y);
                lines.Add(new PlaceLine
                {
                    Group = "fixed",
                    Dist = -2.5f + od / 1e6f,
                    Text = $"{ob.Id} 전초기지({(string.IsNullOrEmpty(ob.By) ? "호스트" : ob.By)}가 정함), {AIFmt.F(od, 0)}칸{(!p.StandMain && p.StandX == ob.X && p.StandY == ob.Y ? ", 지금 이 안" : "")}",
                });
            }
        }
        if (p.BaseX != 0 || p.BaseY != 0)
            lines.Add(new PlaceLine { Group = "fixed", Dist = -2, Text = $"core 코어 구역 귀환 지점 (0,0), {AIFmt.F(D(0, 0), 0)}칸" });
        if (p.FarmCount > 0)
            lines.Add(new PlaceLine { Group = "fixed", Dist = -1, Text = $"farm 공용 밭 {p.FarmCount}칸, {AIFmt.F(p.FarmMinDist, 0)}칸" });

        var potTiles = new HashSet<(int, int)>();
        if (p.Pots != null)
        {
            foreach (var pot in p.Pots)
            {
                if (pot == null) continue;
                potTiles.Add((pot.X, pot.Y));
                float d = D(pot.X, pot.Y);
                string pk = AIPlaces.ObjectId("pot", pot.Id, pot.X, pot.Y);
                lines.Add(new PlaceLine
                {
                    Group = "other",
                    Sub = "pot",
                    Key = pk,
                    Dist = d,
                    FormatKind = PlaceLine.FmtPot,
                    FmtInMain = pot.InMain,
                    FmtExtra = pot.Avoid == null ? null : (pot.Avoid.Why ?? ""),
                    FmtSeenUnix = pot.SeenUnix,
                    FmtNowUnix = nowUnix,
                });
            }
        }
        if (p.ChestLines != null && p.ChestLines.Count > 0)
            lines.AddRange(p.ChestLines);
        if (p.Stations != null)
        {
            foreach (var st in p.Stations)
            {
                if (st == null || potTiles.Contains((st.X, st.Y))) continue;
                float d = D(st.X, st.Y);
                string sk = AIPlaces.ObjectId("station", st.Id, st.X, st.Y);
                lines.Add(new PlaceLine
                {
                    Group = "other",
                    Sub = "station",
                    Key = sk,
                    Dist = d,
                    FormatKind = PlaceLine.FmtStation,
                    FmtInMain = st.InMain,
                    FmtSeenUnix = st.SeenUnix,
                    FmtNowUnix = nowUnix,
                });
            }
        }
        foreach (var w in p.Warps)
        {
            string status = w.State == WarpStateKind.Active ? "활성"
                : w.State == WarpStateKind.UnlockReady ? "미해금"
                : w.State == WarpStateKind.CoreLocked ? "미해금, 다른 워프 지점이 활성화되면 열림"
                : $"충전 중 약 {Math.Max(1, AIWarpRules.ChargeFull - w.Amount)}초 남음";
            lines.Add(new PlaceLine
            {
                Group = "other", Sub = "warp", Key = AIPlaces.ObjectId("warp", w.Id, w.X, w.Y),
                Dist = D(w.X, w.Y), FormatKind = PlaceLine.FmtWarp,
                FmtExtra = string.IsNullOrEmpty(w.Location) ? status : status + ", " + w.Location,
                FmtSeenUnix = w.State == WarpStateKind.Active ? 0 : w.SeenUnix, FmtNowUnix = nowUnix
            });
        }
        if (p.Bosses != null)
        {
            foreach (var b in p.Bosses)
            {
                if (b == null) continue;
                float d = D(b.X, b.Y);
                string bk = AIPlaces.ObjectId("boss", b.Id, b.X, b.Y);
                lines.Add(new PlaceLine
                {
                    Group = "other",
                    Sub = "boss",
                    Key = bk,
                    Dist = d,
                    FormatKind = PlaceLine.FmtBoss,
                    FmtSeenUnix = b.SeenUnix,
                    FmtNowUnix = nowUnix,
                });
            }
        }
        if (p.Ores != null)
        {
            foreach (var ore in p.Ores)
            {
                if (ore == null) continue;
                float d = D(ore.X, ore.Y);
                lines.Add(new PlaceLine
                {
                    Group = "ore",
                    Sub = ore.Ore,
                    Dist = d,
                    FormatKind = PlaceLine.FmtOre,
                    FmtX = ore.X,
                    FmtY = ore.Y,
                    FmtSeenUnix = ore.SeenUnix,
                    FmtNowUnix = nowUnix,
                });
            }
        }
        if (p.Waters != null)
        {
            foreach (var wt in p.Waters)
            {
                if (wt == null) continue;
                float d = D(wt.X, wt.Y);
                lines.Add(new PlaceLine
                {
                    Group = "water",
                    Dist = d,
                    FormatKind = PlaceLine.FmtWater,
                    FmtX = wt.X,
                    FmtY = wt.Y,
                });
            }
        }
        return lines;
    }

    // Formats deferred PlaceLine entries on demand when selected by AIPlaces.Pick.
    internal static string FormatPlaceLine(PlaceLine l)
    {
        if (l == null || l.Text != null || l.FormatKind == PlaceLine.FmtText) return l?.Text;
        string ago = l.FmtSeenUnix > 0 ? $", {AIReportStock.Ago(l.FmtSeenUnix, l.FmtNowUnix)}에 봄" : "";
        switch (l.FormatKind)
        {
            case PlaceLine.FmtOre: return $"{AIPlaces.ObjectId("ore", l.Sub, l.FmtX, l.FmtY)} 광석 벽, {AIFmt.F(l.Dist, 0)}칸{ago}";
            case PlaceLine.FmtWater: return $"water:{l.FmtX},{l.FmtY} 아는 물, {AIFmt.F(l.Dist, 0)}칸";
            case PlaceLine.FmtStation: return $"{l.Key} 제작대, {AIFmt.F(l.Dist, 0)}칸{(l.FmtInMain ? ", 기지 안" : "")}{ago}";
            case PlaceLine.FmtPot: return $"{l.Key} 요리 솥, {AIFmt.F(l.Dist, 0)}칸{(l.FmtInMain ? ", 기지 안" : "")}{(l.FmtExtra == null ? "" : ", " + l.FmtExtra)}{ago}";
            case PlaceLine.FmtWarp: return $"{l.Key} 워프({l.FmtExtra}), {AIFmt.F(l.Dist, 0)}칸{ago}";
            case PlaceLine.FmtBoss: return $"{l.Key} 보스, {AIFmt.F(l.Dist, 0)}칸{ago}";
            default: return l.Text;
        }
    }

    // Renders "places":[...],"places_more":{...} using Core's TeamRenderResult (failed/absent team restores outside-team entries).
    public static string PlacesFields(ReportWorldFacts w, TeamRenderResult team, bool slim, Func<string, string> esc, bool omitEmptyMore = false)
        => PlacesFields(w, team.Succeeded ? team.ShownIds : null, slim, esc, omitEmptyMore);

    // Renders "places":[...],"places_more":{...} using the caller's live teamShown set (null when TeamJson failed).
    public static string PlacesFields(ReportWorldFacts w, ICollection<string> teamShown, bool slim, Func<string, string> esc, bool omitEmptyMore = false)
    {
        var lines = BuildPlaceLines(w?.Places, w?.Unix ?? 0);
        if (teamShown != null && teamShown.Count > 0)
            lines.RemoveAll(l => (l.Sub == "station" || l.Sub == "chest" && !l.IsChestArea) && !string.IsNullOrEmpty(l.Key) && teamShown.Contains(l.Key));
        var pick = slim ? AIPlaces.Pick(lines, out var more, slim: true, format: FormatPlaceLine) : AIPlaces.Pick(lines, out more, format: FormatPlaceLine);
        var sb = new StringBuilder();
        sb.Append("\"places\":[");
        for (int i = 0; i < pick.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(E(esc, pick[i])).Append('"'); }
        sb.Append(']');
        if (!omitEmptyMore || more.Count > 0)
        {
            sb.Append(",\"places_more\":{");
            int j = 0;
            foreach (var kv in more) { if (j++ > 0) sb.Append(','); sb.Append($"\"{E(esc, kv.Key)}\":{kv.Value}"); }
            sb.Append('}');
        }
        return sb.ToString();
    }

    public static string SmeltCanDoJson(ReportWorldFacts w, Func<string, string> esc)
    {
        var list = w?.Smelt?.CanDo;
        if (list == null || list.Count == 0) return "{}";
        var parts = new List<string>(list.Count);
        foreach (var st in list)
        {
            if (st == null || st.Rows == null || st.Rows.Count == 0) continue;
            var rows = new List<string>(st.Rows.Count);
            foreach (var r in st.Rows)
            {
                if (r == null) continue;
                string txt = r.Unsupported != null
                    ? $"{r.Output}: smelt 지원 안 함 — {r.Unsupported.Text}"
                    : AISmeltRules.RecipeText(r.Recipe, r.Bag, r.Chests, AIStockScope.NearLabel(r.ChestScope), r.InputRoom, r.LeftNow, AIStockScope.UnseenWords(r.Unseen));
                rows.Add($"\"{E(esc, txt)}\"");
            }
            if (rows.Count > 0) parts.Add($"\"{E(esc, st.Key)}\":[{string.Join(",", rows)}]");
        }
        return "{" + string.Join(",", parts) + "}";
    }

    // Renders smelt_stations using Core's TeamRenderResult (failed/absent team restores full station text).
    public static string SmeltStationsJson(ReportWorldFacts w, TeamRenderResult team, Func<string, string> esc)
        => SmeltStationsJson(w, team.Succeeded ? team.ShownIds : null, esc);

    // Renders smelt_stations using the caller's live teamShown set (null when TeamJson failed).
    public static string SmeltStationsJson(ReportWorldFacts w, ICollection<string> teamShown, Func<string, string> esc)
    {
        var stations = w?.Smelt?.Stations;
        if (stations == null || stations.Count == 0) return "[]";
        var lines = new List<string>();
        foreach (var st in stations)
        {
            if (st == null) continue;
            if (st.FromLoadOnly)
            {
                if (st.Load != null)
                    lines.Add($"\"{E(esc, $"{st.Load.Key}: 내가 넣은 기록 {st.Load.Output} {st.Load.Expected}개분 — 시설 기억이 없음")}\"");
                continue;
            }
            if (!st.InTop6) continue;
            if (teamShown != null && teamShown.Contains(st.Key))
            {
                if (st.Load != null) lines.Add($"\"{E(esc, AIShareBoard.SmeltLoadOnly(st.Key, st.Load.Output, st.Load.Expected))}\"");
                continue;
            }
            string text = !st.HasView
                ? (st.InBase
                    ? $"{st.Key}: 칸 미확인{(st.Load != null ? $", 내가 넣은 기록 {st.Load.Output} {st.Load.Expected}개분" : "")}"
                    : $"{st.Key}: 기억한 시설, 칸 상태는 본 적 없음(가서 확인){(st.Load != null ? $", 내가 넣은 기록 {st.Load.Output} {st.Load.Expected}개분" : "")}")
                : st.BaseState != null
                    ? AISmeltRules.BaseStateText(st.BaseState, st.Recipe, st.Load, st.NowUnix, st.FreshRead)
                    : AISmeltRules.StateText(st.View, st.Recipe, st.Load, st.NowUnix);
            lines.Add($"\"{E(esc, text)}\"");
        }
        return "[" + string.Join(",", lines) + "]";
    }

    public static bool IsGatherCandidate(GatherFilterFacts f)
    {
        if (f.IsCookedFood || f.IsSmeltOnly) return false;
        if (AIChestSort.IsGearType(f.ObjectType)) return false;
        string tn = f.ObjectTypeName ?? "";
        if (tn == "Creature" || tn == "NonObtainable" || tn == "Critter"
            || tn == "TrainingDummy" || tn == "CastingItem") return false;
        if (f.ObjectType == AIChestSort.TypeNonUsable)
            return f.IsStackable || f.IsPetEgg;
        if (f.ObjectType == AIChestSort.TypePlaceable)
        {
            if (f.IsSeed) return true;
            if (f.HasCraftRecipe) return false;
            return f.TileType != 0;
        }
        return true;
    }

    private static readonly Func<string, string> StandardEsc = AIReportStock.Esc;

    public static string CanDoObject4Zone(ReportWorldFacts w, bool canRecoverGrave, Func<string, string> esc)
    {
        var c = w?.CanDo ?? new CanDoCoreFacts();
        bool pieceSafeEsc = esc == null || esc == StandardEsc;
        var sb = new StringBuilder(4096);
        sb.Append('{');
        if (c.Gather != null && c.Gather.Count > 0)
        {
            sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Gather).WireName).Append("\":[");
            for (int i = 0; i < c.Gather.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(E(esc, c.Gather[i])).Append('"');
            }
            sb.Append("],");
        }
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Explore).WireName).Append("\":").Append(c.CanExplore ? "true," : "false,");
        if (!c.CanExplore && !string.IsNullOrEmpty(c.ExploreNote))
            sb.Append("\"explore_note\":\"").Append(E(esc, c.ExploreNote)).Append("\",");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Follow).WireName).Append("\":true,");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Goto).WireName).Append("\":true,");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Craft).WireName).Append("\":{");
        bool hasShortGroups = false;
        if (c.CraftGroups != null)
        {
            bool firstGroup = true;
            for (int gi = 0; gi < c.CraftGroups.Count; gi++)
            {
                var g = c.CraftGroups[gi];
                if (g == null) continue;
                if (g.ShortItems != null && g.ShortItems.Count > 0) hasShortGroups = true;
                if (g.Items == null || g.Items.Count == 0) continue;
                if (!firstGroup) sb.Append(',');
                firstGroup = false;
                sb.Append('"').Append(E(esc, g.Where)).Append("\":[");
                for (int ii = 0; ii < g.Items.Count; ii++)
                {
                    if (ii > 0) sb.Append(',');
                    var line = g.Items[ii];
                    if (pieceSafeEsc)
                    {
                        sb.Append('"');
                        if (line != null)
                        {
                            sb.Append(E(esc, line.Item)).Append(": ");
                            if (line.Mats == null || line.Mats.Count == 0)
                            {
                                sb.Append("재료 정보 없음");
                            }
                            else
                            {
                                for (int mi = 0; mi < line.Mats.Count; mi++)
                                {
                                    if (mi > 0) sb.Append(", ");
                                    var m = line.Mats[mi];
                                    sb.Append(E(esc, m.Id)).Append(' ').Append(m.Have).Append('/').Append(m.Need);
                                }
                            }
                        }
                        sb.Append('"');
                    }
                    else
                    {
                        sb.Append('"').Append(E(esc, line?.Text ?? "")).Append('"');
                    }
                }
                sb.Append(']');
            }
        }
        sb.Append("},");
        if (hasShortGroups)
        {
            sb.Append("\"craft_short\":{");
            bool firstShort = true;
            for (int gi = 0; gi < c.CraftGroups.Count; gi++)
            {
                var g = c.CraftGroups[gi];
                if (g == null || g.ShortItems == null || g.ShortItems.Count == 0) continue;
                if (!firstShort) sb.Append(',');
                firstShort = false;
                sb.Append('"').Append(E(esc, g.Where)).Append("\":[");
                for (int si = 0; si < g.ShortItems.Count; si++)
                {
                    if (si > 0) sb.Append(',');
                    sb.Append('"').Append(E(esc, g.ShortItems[si])).Append('"');
                }
                sb.Append(']');
            }
            sb.Append("},");
        }
        if (!string.IsNullOrEmpty(c.CraftScope))
            sb.Append("\"craft_scope\":\"").Append(E(esc, c.CraftScope)).Append("\",");
        if (c.CraftMore > 0) sb.Append("\"craft_more\":").Append(c.CraftMore).Append(',');
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Place).WireName).Append("\":[");
        if (c.Place != null)
        {
            bool firstPlace = true;
            for (int i = 0; i < c.Place.Count; i++)
            {
                var p = c.Place[i];
                if (p == null) continue;
                if (!firstPlace) sb.Append(',');
                firstPlace = false;
                if (pieceSafeEsc) sb.Append('"').Append(E(esc, p.Item)).Append(':').Append(p.Count).Append('"');
                else sb.Append('"').Append(E(esc, $"{p.Item}:{p.Count}")).Append('"');
            }
        }
        sb.Append("],");
        if (c.PlaceMore > 0) sb.Append("\"place_more\":").Append(c.PlaceMore).Append(',');
        sb.Append("\"stations_in_view\":[");
        if (c.StationsInView != null)
        {
            for (int i = 0; i < c.StationsInView.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(E(esc, c.StationsInView[i])).Append('"');
            }
        }
        sb.Append("],");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Store).WireName).Append("\":").Append(c.CanStore ? "true," : "false,");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Home).WireName).Append("\":").Append(c.CanHome ? "true," : "false,");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Farm).WireName).Append("\":").Append(w?.Farm?.CanFarm == true ? "true," : "false,");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Cook).WireName).Append("\":").Append(c.CanCook ? "true," : "false,");
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Smelt).WireName).Append("\":").Append(SmeltCanDoJson(w, esc)).Append(',');
        if (c.Hunt != null && c.Hunt.Count > 0)
        {
            sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Hunt).WireName).Append("\":[");
            for (int hi = 0; hi < c.Hunt.Count; hi++)
            {
                if (hi > 0) sb.Append(',');
                sb.Append('"').Append(E(esc, c.Hunt[hi])).Append('"');
            }
            sb.Append("],");
        }
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Grave).WireName).Append("\":").Append(canRecoverGrave ? "true," : "false,");
        sb.Append(TacticField(c));
        sb.Append('"').Append(AIGoalKinds.Of(GoalKind.Sleep).WireName).Append("\":").Append(c.CanSleep ? "true}" : "false}");
        return sb.ToString();
    }

    public const int HungerEatBelow = 75;

    public static string HungerNoteText(ReportWorldFacts w)
    {
        var food = w?.Food;
        if (food == null) return "";
        string baseText = $"{HungerMeaning(food.Hunger)}.";
        bool hasSafeBag = food.HasSafeBagEdible ?? (food.Bag != null && food.Bag.Count > 0);
        if (food.Hunger < 0 || food.Hunger >= HungerEatBelow || hasSafeBag) return baseText;
        string bagClause = (food.Bag == null || food.Bag.Count == 0)
            ? " 가방의 먹을 음식: 없음."
            : " 가방의 안전한 먹을 음식: 없음.";
        string chestClause = "";
        if (food.BaseChestEdibleFoods != null && food.BaseChestEdibleFoods.Count > 0)
        {
            var parts = new List<string>(food.BaseChestEdibleFoods.Count);
            for (int i = 0; i < food.BaseChestEdibleFoods.Count; i++)
            {
                var cf = food.BaseChestEdibleFoods[i];
                if (cf != null && cf.Count > 0 && !string.IsNullOrEmpty(cf.ItemId))
                    parts.Add($"{cf.ItemId} {cf.Count}");
            }
            if (parts.Count > 0) chestClause = $" 기지 상자의 먹을 음식: {string.Join(", ", parts)}.";
            else if (food.BaseChestEdibleChecked) chestClause = " 기지 상자의 먹을 음식: 없음.";
        }
        else if (food.BaseChestEdibleChecked)
        {
            chestClause = " 기지 상자의 먹을 음식: 없음.";
        }
        return baseText + bagClause + chestClause;
    }

    public static string FoodBagText(ReportWorldFacts w)
    {
        var bag = w?.Food?.Bag;
        if (bag == null || bag.Count == 0) return "";
        var parts = new List<string>(bag.Count);
        for (int i = 0; i < bag.Count; i++)
        {
            var f = bag[i];
            if (f != null) parts.Add($"{f.Id} {f.Count}(하나에 +{f.Hunger})");
        }
        return parts.Count == 0 ? "" : string.Join(", ", parts);
    }

    public static string FoodSourcesText(ReportWorldFacts w)
    {
        var food = w?.Food;
        if (food == null) return "";
        bool hasVisible = food.Visible != null && food.Visible.Count > 0;
        bool hasDropped = food.Dropped != null && food.Dropped.Count > 0;
        bool hasLearned = food.Learned != null && food.Learned.Count > 0;
        if (!food.VisibleFailed && !food.LearnedFailed && !hasVisible && !hasDropped && !hasLearned) return "";
        string nearTxt;
        if (food.VisibleFailed)
        {
            nearTxt = "읽지 못함";
        }
        else
        {
            if (!hasVisible)
            {
                nearTxt = "화면에 없음";
            }
            else
            {
                var vis = new List<string>(food.Visible.Count);
                for (int i = 0; i < food.Visible.Count; i++)
                {
                    var s = food.Visible[i];
                    if (s != null) vis.Add($"{s.Source?.Text ?? ""} ({AIFmt.F(s.X, 0)},{AIFmt.F(s.Z, 0)}) {AIFmt.F(s.Dist, 0)}칸");
                }
                nearTxt = vis.Count == 0 ? "화면에 없음" : string.Join(", ", vis);
            }
            if (hasDropped)
            {
                for (int i = 0; i < food.Dropped.Count; i++)
                {
                    var it = food.Dropped[i];
                    if (it != null) nearTxt += $", 떨어진 {it.Id} x{it.Amount} {AIFmt.F(it.Dist, 0)}칸(+{it.Hunger})";
                }
            }
        }
        string learned;
        if (food.LearnedFailed)
        {
            learned = "읽지 못함";
        }
        else if (!hasLearned)
        {
            learned = "없음";
        }
        else
        {
            var lr = new List<string>(food.Learned.Count);
            for (int i = 0; i < food.Learned.Count; i++)
            {
                var l = food.Learned[i];
                if (l != null) lr.Add($"{l.Source} → {l.Item}");
            }
            learned = lr.Count == 0 ? "없음" : string.Join(", ", lr);
        }
        return $"지금 화면: {nearTxt}. 부숴 본 것 중 음식이 나온 것: {learned}";
    }

    public static string CanDoField(ReportWorldFacts w, bool canRecoverGrave, Func<string, string> esc)
    {
        var c = w?.CanDo ?? new CanDoCoreFacts();
        var gather = c.Gather ?? new List<string>();
        var craftParts = new List<string>();
        var craftShortParts = new List<string>();
        if (c.CraftGroups != null)
        {
            foreach (var g in c.CraftGroups)
            {
                if (g == null) continue;
                if (g.Items != null && g.Items.Count > 0)
                {
                    var rendered = g.Items.ConvertAll(x => $"\"{E(esc, x?.Text ?? "")}\"");
                    craftParts.Add($"\"{E(esc, g.Where)}\":[{string.Join(",", rendered)}]");
                }
                if (g.ShortItems != null && g.ShortItems.Count > 0)
                {
                    var shortRendered = g.ShortItems.ConvertAll(x => $"\"{E(esc, x)}\"");
                    craftShortParts.Add($"\"{E(esc, g.Where)}\":[{string.Join(",", shortRendered)}]");
                }
            }
        }
        var placeParts = (c.Place ?? new List<CanDoPlaceFact>()).ConvertAll(p => $"\"{E(esc, $"{p.Item}:{p.Count}")}\"");
        var nearParts = (c.StationsInView ?? new List<string>()).ConvertAll(s => $"\"{E(esc, s)}\"");
        var huntParts = new List<string>();
        if (c.Hunt != null)
        {
            for (int hi = 0; hi < c.Hunt.Count; hi++)
                huntParts.Add($"\"{E(esc, c.Hunt[hi])}\"");
        }
        string smeltJson = SmeltCanDoJson(w, esc);

        return $"\"can_do\":{{"
            + $"\"{AIGoalKinds.Of(GoalKind.Gather).WireName}\":[{string.Join(",", gather.ConvertAll(x => $"\"{x}\""))}],"
            + $"\"{AIGoalKinds.Of(GoalKind.Explore).WireName}\":{(c.CanExplore ? "true" : "false")},"
            + (!c.CanExplore && !string.IsNullOrEmpty(c.ExploreNote) ? $"\"explore_note\":\"{E(esc, c.ExploreNote)}\"," : "")
            + $"\"{AIGoalKinds.Of(GoalKind.Follow).WireName}\":true,"
            + $"\"{AIGoalKinds.Of(GoalKind.Goto).WireName}\":true,"
            + $"\"{AIGoalKinds.Of(GoalKind.Craft).WireName}\":{{{string.Join(",", craftParts)}}},"
            + (craftShortParts.Count > 0 ? $"\"craft_short\":{{{string.Join(",", craftShortParts)}}}," : "")
            + (!string.IsNullOrEmpty(c.CraftScope) ? $"\"craft_scope\":\"{E(esc, c.CraftScope)}\"," : "")
            + $"\"craft_more\":{c.CraftMore},"
            + $"\"{AIGoalKinds.Of(GoalKind.Place).WireName}\":[{string.Join(",", placeParts)}],"
            + $"\"place_more\":{c.PlaceMore},"
            + $"\"stations_in_view\":[{string.Join(",", nearParts)}],"
            + $"\"{AIGoalKinds.Of(GoalKind.Store).WireName}\":{(c.CanStore ? "true" : "false")},"
            + $"\"{AIGoalKinds.Of(GoalKind.Home).WireName}\":{(c.CanHome ? "true" : "false")},"
            + $"\"{AIGoalKinds.Of(GoalKind.Farm).WireName}\":{(w?.Farm?.CanFarm == true ? "true" : "false")},"
            + $"\"{AIGoalKinds.Of(GoalKind.Cook).WireName}\":{(c.CanCook ? "true" : "false")},"
            + $"\"{AIGoalKinds.Of(GoalKind.Smelt).WireName}\":{smeltJson},"
            + $"\"{AIGoalKinds.Of(GoalKind.Hunt).WireName}\":[{string.Join(",", huntParts)}],"
            + $"\"{AIGoalKinds.Of(GoalKind.Grave).WireName}\":{(canRecoverGrave ? "true" : "false")},"
            + TacticField(c)
            + $"\"{AIGoalKinds.Of(GoalKind.Sleep).WireName}\":{(c.CanSleep ? "true" : "false")}"
            + "},";
    }

    public static string FoodFields(ReportWorldFacts w, Func<string, string> esc)
    {
        var food = w?.Food ?? new FoodFacts();
        string bag = food.Bag == null || food.Bag.Count == 0
            ? "없음"
            : string.Join(", ", food.Bag.ConvertAll(f => $"{f.Id} {f.Count}(하나에 +{f.Hunger})"));
        string nearTxt;
        if (food.VisibleFailed)
        {
            nearTxt = "읽지 못함";
        }
        else
        {
            nearTxt = food.Visible == null || food.Visible.Count == 0
                ? "화면에 없음"
                : string.Join(", ", food.Visible.ConvertAll(s => $"{s.Source?.Text ?? ""} ({AIFmt.F(s.X, 0)},{AIFmt.F(s.Z, 0)}) {AIFmt.F(s.Dist, 0)}칸"));
            if (food.Dropped != null)
            {
                foreach (var it in food.Dropped)
                    nearTxt += $", 떨어진 {it.Id} x{it.Amount} {AIFmt.F(it.Dist, 0)}칸(+{it.Hunger})";
            }
        }
        string learned = food.LearnedFailed
            ? "읽지 못함"
            : (food.Learned == null || food.Learned.Count == 0
                ? "없음"
                : string.Join(", ", food.Learned.ConvertAll(l => $"{l.Source} → {l.Item}")));
        return $"\"hunger_note\":\"{E(esc, $"{HungerMeaning(food.Hunger)}.")}\","
            + $"\"food\":\"{E(esc, bag)}\","
            + $"\"food_sources\":\"{E(esc, $"지금 화면: {nearTxt}. 부숴 본 것 중 음식이 나온 것: {learned}")}\"";
    }

    public const int MaxFarmTileFailRows = 24;

    public static string FormatFarmTileFail(FarmTileFailFact item, long nowUnix)
    {
        if (item == null) return "";
        var head = new StringBuilder();
        head.Append('(').Append(item.X).Append(',').Append(item.Y).Append(')');
        if (!string.IsNullOrEmpty(item.Act)) head.Append(' ').Append(AILifeWords.Mode("farm", item.Act));
        if (!string.IsNullOrEmpty(item.SeedId)) head.Append(' ').Append(item.SeedId);
        var meta = new List<string>(3);
        if (!string.IsNullOrEmpty(item.GroundName)) meta.Add(item.GroundName + " 땅");
        meta.Add($"{Math.Max(1, item.Count)}회");
        if (item.LastUnix > 0 && nowUnix > 0) meta.Add(AIReportStock.Ago(item.LastUnix, nowUnix));
        return $"{head} — {WayNotes.Say(item.Reason)}({string.Join(", ", meta)})";
    }

    public static string FormatFarmTileFails(IList<FarmTileFailFact> items, long nowUnix)
    {
        if (items == null || items.Count == 0) return "";
        var ordered = new List<FarmTileFailFact>(items.Count);
        foreach (var it in items) if (it != null) ordered.Add(it);
        if (ordered.Count == 0) return "";
        ordered.Sort((a, b) =>
        {
            if (a.InCurrentWhere != b.InCurrentWhere) return a.InCurrentWhere ? -1 : 1;
            if (a.LastUnix != b.LastUnix) return b.LastUnix.CompareTo(a.LastUnix);
            if (a.Y != b.Y) return a.Y.CompareTo(b.Y);
            if (a.X != b.X) return a.X.CompareTo(b.X);
            return a.Reason.CompareTo(b.Reason);
        });
        int shown = Math.Min(ordered.Count, MaxFarmTileFailRows);
        var parts = new List<string>(shown + 1);
        for (int i = 0; i < shown; i++) parts.Add(FormatFarmTileFail(ordered[i], nowUnix));
        if (ordered.Count > shown)
        {
            var rest = new List<(WayReason reason, string act, string seed, string ground, int n)>();
            for (int i = shown; i < ordered.Count; i++)
            {
                var it = ordered[i];
                int idx = rest.FindIndex(g => g.reason == it.Reason && g.act == (it.Act ?? "") && g.seed == (it.SeedId ?? "") && g.ground == (it.GroundName ?? ""));
                if (idx < 0) rest.Add((it.Reason, it.Act ?? "", it.SeedId ?? "", it.GroundName ?? "", 1));
                else { var g = rest[idx]; rest[idx] = (g.reason, g.act, g.seed, g.ground, g.n + 1); }
            }
            var summary = new List<string>(rest.Count);
            foreach (var g in rest)
            {
                var lbl = new StringBuilder();
                if (!string.IsNullOrEmpty(g.act)) lbl.Append(AILifeWords.Mode("farm", g.act)).Append(' ');
                if (!string.IsNullOrEmpty(g.seed)) lbl.Append(g.seed).Append(' ');
                lbl.Append(WayNotes.Say(g.reason));
                if (!string.IsNullOrEmpty(g.ground)) lbl.Append('(').Append(g.ground).Append(" 땅)");
                lbl.Append(' ').Append(g.n).Append('건');
                summary.Add(lbl.ToString());
            }
            parts.Add($"외 {ordered.Count - shown}건({string.Join(", ", summary)})");
        }
        return string.Join("; ", parts);
    }

    public static string FarmField(ReportWorldFacts w, Func<string, string> esc)
    {
        var f = w?.Farm ?? new FarmFacts();
        string emptyAllPart = f.EmptyAll >= 0 ? $",\"empty_all\":{f.EmptyAll}" : "";
        string seeds = f.Seeds == null || f.Seeds.Count == 0
            ? "없음"
            : string.Join(", ", f.Seeds.ConvertAll(x => $"{x.Id} {x.Count}"));
        string hoe = string.IsNullOrEmpty(f.Hoe) ? "None" : f.Hoe;
        string waterCan = string.IsNullOrEmpty(f.WaterCanName) || f.WaterCanName == "None"
            ? "None"
            : $"{f.WaterCanName} {f.Water}/{f.WaterMax}";
        string plan = f.PlanText ?? "";
        if (f.FixNotes != null && f.FixNotes.Count > 0)
        {
            var notes = new List<string>(f.FixNotes.Count);
            for (int i = 0; i < f.FixNotes.Count; i++)
                if (!string.IsNullOrEmpty(f.FixNotes[i])) notes.Add(f.FixNotes[i]);
            if (notes.Count > 0)
            {
                string joinedNotes = string.Join(" · ", notes);
                plan = string.IsNullOrEmpty(plan) ? joinedNotes : plan + " · " + joinedNotes;
            }
        }
        string planPart = string.IsNullOrEmpty(plan) ? "" : $",\"plan\":\"{E(esc, plan)}\"";
        string tileFails = FormatFarmTileFails(f.TileFails, w?.Unix ?? 0);
        string tileFailsPart = string.IsNullOrEmpty(tileFails) ? "" : $",\"tile_fails\":\"{E(esc, tileFails)}\"";
        var l = f.LastSeen;
        string lastSeenPart = l == null ? "" : $",\"last_seen\":{{\"plots\":{l.Plots},\"ago_s\":{l.AgoSeconds},\"empty\":{l.Empty},\"growing\":{l.Growing},\"dry\":{l.Dry},\"ripe\":{l.Ripe},\"due\":{l.Due},\"next_ripe_s\":{l.NextRipeSeconds}}}";
        return $"\"farm\":{{\"plots\":{f.Plots},\"in_view\":{f.InView},\"empty\":{f.Empty}{emptyAllPart},\"growing\":{f.Growing},\"dry\":{f.Dry},\"ripe\":{f.Ripe},\"next_ripe_s\":{f.NextRipeSeconds},"
            + $"\"seeds\":\"{E(esc, seeds)}\",\"seeds_in_chests\":{f.SeedsInChests},\"hoe\":\"{E(esc, hoe)}\",\"water_can\":\"{E(esc, waterCan)}\",\"water_known\":{f.WaterKnown}{planPart}{tileFailsPart}{lastSeenPart}}}";
    }

    // a pot in view: what it holds now, and why it is avoided
    public static string InViewPotText(CookInViewPotFact v) =>
        v == null || v.Look == null ? "" : v.Look.Text + (v.Avoid == null ? "" : " — 피함: " + v.Avoid.Why);

    private static List<(string Id, int Count)> PositiveSortedCookItems(IList<(string Id, int Count)> src)
    {
        var res = new List<(string Id, int Count)>();
        if (src == null || src.Count == 0) return res;
        var merged = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < src.Count; i++)
        {
            var item = src[i];
            if (string.IsNullOrEmpty(item.Id) || item.Count <= 0) continue;
            merged[item.Id] = (merged.TryGetValue(item.Id, out int cur) ? cur : 0) + item.Count;
        }
        foreach (var kv in merged) res.Add((kv.Key, kv.Value));
        res.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return res;
    }

    public static string CookField(ReportWorldFacts w, Func<string, string> esc)
    {
        var cook = w?.Cook ?? new CookFacts();
        string pots;
        if (cook.InViewPots != null && cook.InViewPots.Count > 0)
        {
            pots = string.Join("; ", cook.InViewPots.ConvertAll(InViewPotText));
        }
        else if (cook.MemPots == null || cook.MemPots.Count == 0)
        {
            pots = "없음";
        }
        else
        {
            long nowUnix = w?.Unix ?? 0;
            pots = string.Join("; ", cook.MemPots.ConvertAll(m =>
                $"({m.X},{m.Y}) 화면 밖, {AIReportStock.Ago(m.SeenUnix, nowUnix)}에 봄: {(m.Last == null ? "상태 모름" : m.Last.Text)}{(m.Avoid == null ? "" : " — " + m.Avoid.Why)}"));
        }
        var bagItems = PositiveSortedCookItems(cook.Ingredients);
        var chestItems = PositiveSortedCookItems(cook.BaseChestIngredients);
        bool hasBag = bagItems.Count > 0;
        bool hasChest = chestItems.Count > 0;
        string bagPart = hasBag ? string.Join(", ", bagItems.ConvertAll(x => $"{x.Id} {x.Count}")) : "";
        string chestLabel = string.IsNullOrEmpty(cook.BaseChestScope) || cook.BaseChestScope == "base"
            ? "상자"
            : $"전초기지 {cook.BaseChestScope} 상자";
        string chestPart = hasChest ? string.Join(", ", chestItems.ConvertAll(x => $"{x.Id} {x.Count}")) : "";
        string ingredients = !hasBag && !hasChest
            ? "없음"
            : hasBag && !hasChest
                ? bagPart
                : !hasBag
                    ? $"{chestLabel}: {chestPart}"
                    : $"가방: {bagPart} / {chestLabel}: {chestPart}";
        return $"\"cook\":{{\"pots\":\"{E(esc, pots)}\",\"ingredients\":\"{E(esc, ingredients)}\"}}";
    }

    public static string BridgeJson(ReportWorldFacts w, Func<string, string> esc, IReadOnlyList<ExpRecentFact> filteredExpRecent = null)
    {
        if (w == null) return "{\"v\":0}";
        var recFacts = filteredExpRecent ?? w.Experience?.RecentFacts;
        string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        string L(long n) => n.ToString(CultureInfo.InvariantCulture);
        string B(bool b) => b ? "true" : "false";
        string S(string s) => "\"" + E(esc, s) + "\"";

        var ev = w.SmeltEvents ?? new SmeltEventFacts();
        var sm = w.Smelt ?? new SmeltStateFacts();
        var ck = w.Cook ?? new CookFacts();
        var fd = w.Food ?? new FoodFacts();

        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(N(SideV));
        sb.Append(",\"smelt\":{\"has_alert\":").Append(B(ev.HasAlert))
          .Append(",\"has_overlap\":").Append(B(ev.HasOverlap))
          .Append(",\"has_deferred\":").Append(B(sm.Deferred != null && sm.Deferred.Count > 0))
          .Append(",\"stations\":[");
        bool first = true;
        if (sm.Stations != null)
        {
            var seenStationKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var st in sm.Stations)
            {
                if (st == null || st.FromLoadOnly || string.IsNullOrEmpty(st.Key)) continue;
                if (!st.HasView)
                {
                    if (!st.Unknown && !st.InBase) continue;
                    if (!seenStationKeys.Add(st.Key)) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"key\":").Append(S(st.Key))
                      .Append(",\"unknown\":true}");
                    continue;
                }
                if (!seenStationKeys.Add(st.Key)) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"key\":").Append(S(st.Key))
                  .Append(",\"pending_item\":").Append(S(st.PendingItem))
                  .Append(",\"pending\":").Append(N(st.Pending))
                  .Append(",\"out_item\":").Append(S(st.OutItem))
                  .Append(",\"out_now\":").Append(N(st.OutNow))
                  .Append(",\"left_s\":").Append(N(st.LeftSeconds))
                  .Append(",\"done_est\":").Append(B(st.DoneEst))
                  .Append(",\"stalled\":").Append(B(st.Stalled))
                  .Append('}');
            }
        }
        sb.Append("],\"usable\":{");
        if (sm.Usable != null && sm.Usable.Count > 0)
        {
            var keys = new List<string>(sm.Usable.Keys);
            keys.Sort(StringComparer.Ordinal);
            bool firstUsable = true;
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                if (string.IsNullOrEmpty(key)) continue;
                var pair = sm.Usable[key];
                if (!firstUsable) sb.Append(',');
                firstUsable = false;
                sb.Append(S(key)).Append(':').Append('[').Append(N(pair.Out)).Append(',').Append(N(pair.Pending)).Append(']');
            }
        }
        sb.Append("}}");
        var cookBag = PositiveSortedCookItems(ck.Ingredients);
        var cookChest = PositiveSortedCookItems(ck.BaseChestIngredients);
        string chestBase = cookChest.Count > 0
            ? (string.IsNullOrEmpty(ck.BaseChestScope) ? "base" : ck.BaseChestScope)
            : "";
        sb.Append(",\"cook\":{\"has_output\":").Append(B(ck.HasOutput)).Append(",\"bag\":[");
        for (int i = 0; i < cookBag.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(S(cookBag[i].Id)).Append(',').Append(N(cookBag[i].Count)).Append(']');
        }
        sb.Append("],\"chest\":[");
        for (int i = 0; i < cookChest.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(S(cookChest[i].Id)).Append(',').Append(N(cookChest[i].Count)).Append(']');
        }
        sb.Append("],\"chest_base\":").Append(S(chestBase)).Append('}');
        sb.Append(",\"food\":{\"hunger\":").Append(N(fd.Hunger)).Append('}');
        sb.Append(",\"farm\":{\"has_work\":").Append(B(FarmHasWork(w.Farm)));
        var fdDeep = w.Farm?.Deep;
        if (fdDeep != null)
        {
            sb.Append(",\"deep\":{\"applied\":").Append(L(Math.Max(0L, fdDeep.Applied)))
              .Append(",\"cooldown_left_s\":").Append(N(Math.Max(0, fdDeep.CooldownLeftS)))
              .Append(",\"expand_status\":").Append(S(string.IsNullOrEmpty(fdDeep.ExpandStatus) ? "none" : fdDeep.ExpandStatus))
              .Append(",\"expand_why\":").Append(S(fdDeep.ExpandWhy ?? ""))
              .Append(",\"plan_why\":").Append(S(fdDeep.PlanWhy ?? ""))
              .Append(",\"plan_at\":").Append(L(Math.Max(0L, fdDeep.PlanAt)))
              .Append('}');
        }
        sb.Append('}');
        sb.Append(",\"experience\":{\"recent\":[");
        bool firstRec = true;
        if (recFacts != null)
        {
            foreach (var r in recFacts)
            {
                if (r == null || string.IsNullOrEmpty(r.WireKind) || string.IsNullOrEmpty(r.Item)) continue;
                if (!firstRec) sb.Append(',');
                firstRec = false;
                sb.Append("{\"i\":").Append(N(Math.Max(0, r.Index)))
                  .Append(",\"kind\":").Append(S(r.WireKind))
                  .Append(",\"item\":").Append(S(r.Item))
                  .Append(",\"count\":").Append(N(Math.Max(0, r.Count)))
                  .Append(",\"ago_s\":").Append(N(Math.Max(-1, r.AgoSeconds)))
                  .Append(",\"done\":").Append(B(r.Done))
                  .Append('}');
            }
        }
        sb.Append("]}");
        if (w.NoPathLive != null)
        {
            sb.Append(",\"no_path_live\":[");
            first = true;
            foreach (var path in w.NoPathLive)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('[').Append(N(path.id)).Append(',').Append(N(path.x)).Append(',').Append(N(path.y)).Append(']');
            }
            sb.Append(']');
        }
        if (w.PeerBaseLive != null && w.PeerBaseLive.Peers != null && w.PeerBaseLive.Peers.Count > 0)
        {
            var keys = new List<string>(w.PeerBaseLive.Peers.Count);
            foreach (var kv in w.PeerBaseLive.Peers)
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null && !kv.Value.Empty) keys.Add(kv.Key);
            if (keys.Count > 0)
            {
                keys.Sort(StringComparer.Ordinal);
                sb.Append(",\"peer_base_live\":{\"active_base\":").Append(N(w.PeerBaseLive.ActiveBase)).Append(",\"peers\":{");
                bool firstPeer = true;
                foreach (var k in keys)
                {
                    var p = w.PeerBaseLive.Peers[k];
                    if (!firstPeer) sb.Append(',');
                    firstPeer = false;
                    sb.Append(S(k)).Append(":{");
                    bool firstArr = true;
                    if (p.NoPath != null && p.NoPath.Count > 0)
                    {
                        firstArr = false;
                        sb.Append("\"no_path\":[");
                        for (int i = 0; i < p.NoPath.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            var np = p.NoPath[i];
                            sb.Append('[').Append(N(np.id)).Append(',').Append(N(np.x)).Append(',').Append(N(np.y)).Append(']');
                        }
                        sb.Append(']');
                    }
                    if (p.FarmGm != null && p.FarmGm.Count > 0)
                    {
                        if (!firstArr) sb.Append(',');
                        firstArr = false;
                        sb.Append("\"farm_gm\":[");
                        for (int i = 0; i < p.FarmGm.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            var gm = p.FarmGm[i];
                            sb.Append('[').Append(N(gm.x)).Append(',').Append(N(gm.y)).Append(',').Append(S(gm.seed)).Append(',').Append(N(gm.baseIdx)).Append(']');
                        }
                        sb.Append(']');
                    }
                    if (p.FarmNs != null && p.FarmNs.Count > 0)
                    {
                        if (!firstArr) sb.Append(',');
                        sb.Append("\"farm_ns\":[");
                        for (int i = 0; i < p.FarmNs.Count; i++)
                        {
                            if (i > 0) sb.Append(',');
                            var ns = p.FarmNs[i];
                            sb.Append('[').Append(N(ns.x)).Append(',').Append(N(ns.y)).Append(',').Append(N(ns.baseIdx)).Append(']');
                        }
                        sb.Append(']');
                    }
                    sb.Append('}');
                }
                sb.Append("}}");
            }
        }
        if (w.Hub != null)
        {
            sb.Append(",\"hub\":{\"applied_rev\":").Append(N(Math.Max(0, w.Hub.AppliedRev))).Append(",\"released\":[");
            if (w.Hub.Released != null && w.Hub.Released.Count > 0)
            {
                var rel = new List<string>(w.Hub.Released.Count);
                for (int i = 0; i < w.Hub.Released.Count; i++)
                {
                    string item = w.Hub.Released[i];
                    if (!string.IsNullOrEmpty(item)) rel.Add(item);
                }
                rel.Sort(StringComparer.Ordinal);
                for (int i = 0; i < rel.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(S(rel[i]));
                }
            }
            sb.Append("],\"stock_ready\":").Append(B(w.Hub.StockReady)).Append(",\"shared_stock\":{");
            if (w.Hub.StockReady && w.Hub.SharedStock != null && w.Hub.SharedStock.Count > 0)
            {
                var stockKeys = new List<string>(w.Hub.SharedStock.Count);
                foreach (var kv in w.Hub.SharedStock)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0) stockKeys.Add(kv.Key);
                }
                stockKeys.Sort(StringComparer.Ordinal);
                for (int i = 0; i < stockKeys.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    string key = stockKeys[i];
                    sb.Append(S(key)).Append(':').Append(N(w.Hub.SharedStock[key]));
                }
            }
            sb.Append("},\"gear_needed\":[");
            if (w.Hub.GearNeeded != null && w.Hub.GearNeeded.Count > 0)
            {
                var gear = new List<string>(w.Hub.GearNeeded.Count);
                for (int i = 0; i < w.Hub.GearNeeded.Count; i++)
                {
                    string gItem = w.Hub.GearNeeded[i];
                    if (!string.IsNullOrEmpty(gItem)) gear.Add(gItem);
                }
                gear.Sort(StringComparer.Ordinal);
                for (int i = 0; i < gear.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(S(gear[i]));
                }
            }
            sb.Append("],\"main_stations\":[");
            if (w.Hub.MainStations != null && w.Hub.MainStations.Count > 0)
            {
                var stations = new List<string>(w.Hub.MainStations.Count);
                for (int i = 0; i < w.Hub.MainStations.Count; i++)
                {
                    string stKind = w.Hub.MainStations[i];
                    if (!string.IsNullOrEmpty(stKind)) stations.Add(stKind);
                }
                stations.Sort(StringComparer.Ordinal);
                bool firstStation = true;
                for (int i = 0; i < stations.Count; i++)
                {
                    if (i > 0 && string.Equals(stations[i], stations[i - 1], StringComparison.Ordinal)) continue;
                    if (!firstStation) sb.Append(',');
                    firstStation = false;
                    sb.Append(S(stations[i]));
                }
            }
            sb.Append("]}");
        }
        return sb.Append('}').ToString();
    }

    static string E(Func<string, string> esc, string s) => esc == null ? (s ?? "") : esc(s ?? "");
}
