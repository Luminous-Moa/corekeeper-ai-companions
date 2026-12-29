// Immutable report observation DTOs and pure JSON field renderers for upper-LLM reports.
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Mathematics;

public sealed class ExpeditionNearEntry
{
    public readonly string Item;
    public readonly string SourceKind;
    public readonly int X;
    public readonly int Y;
    public readonly double Dist;
    public readonly bool IsPriority;
    public readonly bool IsTerrainWall;

    public ExpeditionNearEntry(string item, string sourceKind, int x, int y, double dist, bool isPriority, bool isTerrainWall)
    {
        Item = item ?? "";
        SourceKind = sourceKind ?? "";
        X = x;
        Y = y;
        Dist = dist;
        IsPriority = isPriority;
        IsTerrainWall = isTerrainWall;
    }
}

public sealed class ExpeditionLimitFact
{
    public readonly int OrderId;
    public readonly string Item;
    public readonly long Acquired;
    public readonly int Max;

    public ExpeditionLimitFact(int orderId, string item, long acquired, int max)
    {
        OrderId = orderId;
        Item = item ?? "";
        Acquired = acquired;
        Max = max;
    }
}

public sealed class ExpeditionObsFact
{
    public static readonly ExpeditionObsFact Empty = new ExpeditionObsFact("", 0, Array.Empty<ExpeditionNearEntry>(), Array.Empty<ExpeditionLimitFact>(), LimitOwnerErrorKind.None, 0);

    public readonly string At;
    public readonly long ObservedUnix;
    public readonly IReadOnlyList<ExpeditionNearEntry> Near;
    public readonly IReadOnlyList<ExpeditionLimitFact> Limits;
    public readonly LimitOwnerErrorKind LimitOwnerError;
    public readonly int LimitOwnerOrderId;

    public ExpeditionObsFact(
        string at,
        long observedUnix,
        IReadOnlyList<ExpeditionNearEntry> near,
        IReadOnlyList<ExpeditionLimitFact> limits,
        LimitOwnerErrorKind limitOwnerError = LimitOwnerErrorKind.None,
        int limitOwnerOrderId = 0)
    {
        At = at ?? "";
        ObservedUnix = observedUnix;
        Near = CopyNear(near);
        Limits = CopyLimits(limits);
        LimitOwnerError = limitOwnerError;
        LimitOwnerOrderId = limitOwnerOrderId;
    }

    private static ExpeditionNearEntry[] CopyNear(IReadOnlyList<ExpeditionNearEntry> src)
    {
        if (src == null || src.Count == 0) return Array.Empty<ExpeditionNearEntry>();
        var copy = new ExpeditionNearEntry[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var e = src[i];
            if (e != null) copy[i] = new ExpeditionNearEntry(e.Item, e.SourceKind, e.X, e.Y, e.Dist, e.IsPriority, e.IsTerrainWall);
        }
        return copy;
    }

    private static ExpeditionLimitFact[] CopyLimits(IReadOnlyList<ExpeditionLimitFact> src)
    {
        if (src == null || src.Count == 0) return Array.Empty<ExpeditionLimitFact>();
        var copy = new ExpeditionLimitFact[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var lim = src[i];
            if (lim != null) copy[i] = new ExpeditionLimitFact(lim.OrderId, lim.Item, lim.Acquired, lim.Max);
        }
        return copy;
    }
}

public enum LifeResultOutcome
{
    Success = 0,
    AllFailed = 1,
    PartialFailed = 2
}

public sealed class LifeResultFact
{
    public readonly string Branch;
    public readonly string Mode;
    public readonly bool MatchesGoal;
    public readonly int GoalCount;
    public readonly int Tried;
    public readonly int Work;
    public readonly int Received;
    public readonly int Left;
    public readonly string ResultStage;
    public readonly LifeResultOutcome Outcome;
    public readonly string FailReason;

    public LifeResultFact(
        string branch,
        string mode,
        bool matchesGoal,
        int goalCount,
        int tried,
        int work,
        int received,
        int left,
        string resultStage,
        LifeResultOutcome outcome,
        string failReason = "")
    {
        Branch = branch ?? "";
        Mode = mode ?? "";
        MatchesGoal = matchesGoal;
        GoalCount = goalCount;
        Tried = tried;
        Work = work;
        Received = received;
        Left = left;
        ResultStage = resultStage ?? "";
        Outcome = outcome;
        FailReason = failReason ?? "";
    }
}

public sealed class LifeObsFact
{
    public static readonly LifeObsFact Empty = new LifeObsFact(null, 0, 0, -1);

    public readonly LifeResultFact Result;
    public readonly int ResultRun;
    public readonly long ResultUnix;
    public readonly int ResultGoalRev;
    public readonly long TimelineSeq;
    public bool HasResult => Result != null;

    public LifeObsFact(LifeResultFact result, int resultRun, long resultUnix, int resultGoalRev, long timelineSeq = 0)
    {
        Result = result;
        ResultRun = resultRun;
        ResultUnix = resultUnix;
        ResultGoalRev = resultGoalRev;
        TimelineSeq = timelineSeq;
    }
}

public enum FarmDoneKind
{
    NotDone = 0,
    ExplicitCount = 1,
    AreaDone = 2,
    AreaDoneHeld = 3,
    PlanEnded = 4,
    GeneralEnded = 5,
}

public enum FarmNotDoneReason
{
    None = 0,
    ExplicitNotMet = 1,
    Running = 2,
    AreaUnseen = 3,
    AreaEmpty = 4,
    AreaWorkLeft = 5,
    PlanKeeps = 6,
    FieldUnseen = 7,
    RootsToCut = 8,
    WorkLeft = 9,
    NothingGrownOrHarvested = 10,
}

public sealed class FarmGoalDoneFact
{
    private static readonly int2[] EmptyTiles = new int2[0];
    private static readonly (int2 Tile, string Why)[] EmptyRoots = new (int2, string)[0];
    private static readonly (string Mode, string Detail)[] EmptyHeldModes = new (string, string)[0];
    public static readonly FarmGoalDoneFact Empty = new FarmGoalDoneFact(FarmDoneKind.NotDone, FarmNotDoneReason.None);

    public FarmDoneKind Kind { get; }
    public FarmNotDoneReason NotDoneReason { get; }
    public string Mode { get; }
    public int RequestedCount { get; }
    public string Where { get; }
    public bool Hoe { get; }
    public int AreaCount { get; }
    public int GrowingCount { get; }
    public float NextRipe { get; }
    public int OutsideCount { get; }
    public int2[] HeldTiles { get; }
    public string HeldDetail { get; }
    public (int2 Tile, string Why)[] RootLeft { get; }
    public int2[] RootCrops { get; }
    public string SeedGroundNote { get; }
    public int PlanTotal { get; }
    public int PlanTilled { get; }
    public int HarvestedCount { get; }
    public string NoSeedFact { get; }
    public string PlanWaitNote { get; }
    public int EmptyCount { get; }
    public int HeldTotal { get; }
    public int HoeHeldCount { get; }
    public (string Mode, string Detail)[] HeldByMode { get; }

    public bool IsDone => Kind != FarmDoneKind.NotDone;

    public FarmGoalDoneFact(
        FarmDoneKind kind,
        FarmNotDoneReason notDoneReason = FarmNotDoneReason.None,
        string mode = "",
        int requestedCount = 0,
        string where = "",
        bool hoe = false,
        int areaCount = 0,
        int growingCount = 0,
        float nextRipe = -1f,
        int outsideCount = 0,
        IReadOnlyList<int2> heldTiles = null,
        string heldDetail = "",
        IReadOnlyList<(int2 t, string why)> rootLeft = null,
        IReadOnlyList<int2> rootCrops = null,
        string seedGroundNote = "",
        int planTotal = 0,
        int planTilled = 0,
        int harvestedCount = 0,
        string noSeedFact = "",
        string planWaitNote = "",
        int emptyCount = 0,
        int heldTotal = 0,
        int hoeHeldCount = 0,
        IReadOnlyList<(string Mode, string Detail)> heldByMode = null)
    {
        Kind = kind;
        NotDoneReason = notDoneReason;
        Mode = mode ?? "";
        RequestedCount = requestedCount;
        Where = where ?? "";
        Hoe = hoe;
        AreaCount = areaCount;
        GrowingCount = growingCount;
        NextRipe = nextRipe;
        OutsideCount = outsideCount;
        HeldTiles = CopyTiles(heldTiles);
        HeldDetail = heldDetail ?? "";
        RootLeft = CopyRoots(rootLeft);
        RootCrops = CopyTiles(rootCrops);
        SeedGroundNote = seedGroundNote ?? "";
        PlanTotal = planTotal;
        PlanTilled = planTilled;
        HarvestedCount = harvestedCount;
        NoSeedFact = noSeedFact ?? "";
        PlanWaitNote = planWaitNote ?? "";
        EmptyCount = emptyCount;
        HeldTotal = heldTotal;
        HoeHeldCount = hoeHeldCount;
        HeldByMode = CopyHeldModes(heldByMode);
    }

    public static FarmGoalDoneFact NotDone(FarmNotDoneReason reason)
        => new FarmGoalDoneFact(FarmDoneKind.NotDone, reason);

    public static FarmGoalDoneFact ExplicitCount(string mode, int requestedCount)
        => new FarmGoalDoneFact(FarmDoneKind.ExplicitCount, mode: mode, requestedCount: requestedCount);

    public static FarmGoalDoneFact Area(
        bool doneHeld,
        string mode,
        string where,
        bool hoe,
        int areaCount,
        int growingCount,
        float nextRipe,
        int outsideCount,
        IReadOnlyList<int2> heldTiles,
        string heldDetail,
        IReadOnlyList<(int2 t, string why)> rootLeft,
        string seedGroundNote)
        => new FarmGoalDoneFact(
            doneHeld ? FarmDoneKind.AreaDoneHeld : FarmDoneKind.AreaDone,
            mode: mode,
            where: where,
            hoe: hoe,
            areaCount: areaCount,
            growingCount: growingCount,
            nextRipe: nextRipe,
            outsideCount: outsideCount,
            heldTiles: heldTiles,
            heldDetail: heldDetail,
            rootLeft: rootLeft,
            seedGroundNote: seedGroundNote);

    public static FarmGoalDoneFact PlanEnded(
        int planTotal,
        int planTilled,
        int growingCount,
        int harvestedCount,
        IReadOnlyList<(int2 t, string why)> rootLeft,
        IReadOnlyList<int2> rootCrops,
        string noSeedFact,
        string planWaitNote)
        => new FarmGoalDoneFact(
            FarmDoneKind.PlanEnded,
            planTotal: planTotal,
            planTilled: planTilled,
            growingCount: growingCount,
            harvestedCount: harvestedCount,
            rootLeft: rootLeft,
            rootCrops: rootCrops,
            noSeedFact: noSeedFact,
            planWaitNote: planWaitNote);

    public static FarmGoalDoneFact GeneralEnded(
        int growingCount,
        float nextRipe,
        int emptyCount,
        int harvestedCount,
        int heldTotal,
        int hoeHeldCount,
        IReadOnlyList<(string Mode, string Detail)> heldByMode,
        IReadOnlyList<(int2 t, string why)> rootLeft,
        IReadOnlyList<int2> rootCrops)
        => new FarmGoalDoneFact(
            FarmDoneKind.GeneralEnded,
            growingCount: growingCount,
            nextRipe: nextRipe,
            emptyCount: emptyCount,
            harvestedCount: harvestedCount,
            heldTotal: heldTotal,
            hoeHeldCount: hoeHeldCount,
            heldByMode: heldByMode,
            rootLeft: rootLeft,
            rootCrops: rootCrops);

    private static int2[] CopyTiles(IReadOnlyList<int2> src)
    {
        if (src == null || src.Count == 0) return EmptyTiles;
        var arr = new int2[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = src[i];
        return arr;
    }

    private static (int2 Tile, string Why)[] CopyRoots(IReadOnlyList<(int2 t, string why)> src)
    {
        if (src == null || src.Count == 0) return EmptyRoots;
        var arr = new (int2, string)[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = (src[i].t, src[i].why ?? "");
        return arr;
    }

    private static (string Mode, string Detail)[] CopyHeldModes(IReadOnlyList<(string Mode, string Detail)> src)
    {
        if (src == null || src.Count == 0) return EmptyHeldModes;
        var arr = new (string, string)[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = (src[i].Mode ?? "", src[i].Detail ?? "");
        return arr;
    }

    public static bool ValueEquals(FarmGoalDoneFact a, FarmGoalDoneFact b)
    {
        a = a ?? Empty;
        b = b ?? Empty;
        if (ReferenceEquals(a, b)) return true;
        return a.Kind == b.Kind
            && a.NotDoneReason == b.NotDoneReason
            && string.Equals(a.Mode, b.Mode, StringComparison.Ordinal)
            && a.RequestedCount == b.RequestedCount
            && string.Equals(a.Where, b.Where, StringComparison.Ordinal)
            && a.Hoe == b.Hoe
            && a.AreaCount == b.AreaCount
            && a.GrowingCount == b.GrowingCount
            && a.NextRipe.Equals(b.NextRipe)
            && a.OutsideCount == b.OutsideCount
            && string.Equals(a.HeldDetail, b.HeldDetail, StringComparison.Ordinal)
            && string.Equals(a.SeedGroundNote, b.SeedGroundNote, StringComparison.Ordinal)
            && a.PlanTotal == b.PlanTotal
            && a.PlanTilled == b.PlanTilled
            && a.HarvestedCount == b.HarvestedCount
            && string.Equals(a.NoSeedFact, b.NoSeedFact, StringComparison.Ordinal)
            && string.Equals(a.PlanWaitNote, b.PlanWaitNote, StringComparison.Ordinal)
            && a.EmptyCount == b.EmptyCount
            && a.HeldTotal == b.HeldTotal
            && a.HoeHeldCount == b.HoeHeldCount
            && TilesEquals(a.HeldTiles, b.HeldTiles)
            && RootsEquals(a.RootLeft, b.RootLeft)
            && TilesEquals(a.RootCrops, b.RootCrops)
            && HeldModesEquals(a.HeldByMode, b.HeldByMode);
    }

    private static bool TilesEquals(int2[] a, int2[] b)
    {
        int ac = a?.Length ?? 0, bc = b?.Length ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++) if (a[i].x != b[i].x || a[i].y != b[i].y) return false;
        return true;
    }

    private static bool RootsEquals((int2 Tile, string Why)[] a, (int2 Tile, string Why)[] b)
    {
        int ac = a?.Length ?? 0, bc = b?.Length ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
            if (a[i].Tile.x != b[i].Tile.x || a[i].Tile.y != b[i].Tile.y || !string.Equals(a[i].Why, b[i].Why, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool HeldModesEquals((string Mode, string Detail)[] a, (string Mode, string Detail)[] b)
    {
        int ac = a?.Length ?? 0, bc = b?.Length ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
            if (!string.Equals(a[i].Mode, b[i].Mode, StringComparison.Ordinal) || !string.Equals(a[i].Detail, b[i].Detail, StringComparison.Ordinal))
                return false;
        return true;
    }
}

public enum GoalCompletionKind
{
    None = 0,
    FollowTimeout = 1,
    InventoryCountMet = 2,
    MaxSeconds = 3,
    HandEndWhy = 4,
    DomainDone = 5,
    MaintenanceDone = 6,
    FarmDone = 7
}

public sealed class GoalCompletionFact
{
    public static readonly GoalCompletionFact Empty = new GoalCompletionFact(GoalCompletionKind.None);

    public readonly GoalCompletionKind Kind;
    public readonly string What;
    public readonly long Progress;
    public readonly int GoalCount;
    public readonly int MaxSeconds;
    public readonly string HandEndWhy;
    public readonly string GatherMoreText;
    public readonly string DomainDone;
    public readonly MaintenanceGoalDoneFact MaintenanceDone;
    public readonly FarmGoalDoneFact FarmDone;

    public bool IsEmpty => Kind == GoalCompletionKind.None;

    public GoalCompletionFact(
        GoalCompletionKind kind,
        string what = "",
        long progress = 0,
        int goalCount = 0,
        int maxSeconds = 0,
        string handEndWhy = "",
        string gatherMoreText = "",
        string domainDone = "",
        MaintenanceGoalDoneFact maintenanceDone = null,
        FarmGoalDoneFact farmDone = null)
    {
        Kind = kind;
        What = what ?? "";
        Progress = progress;
        GoalCount = goalCount;
        MaxSeconds = maxSeconds;
        HandEndWhy = handEndWhy ?? "";
        GatherMoreText = gatherMoreText ?? "";
        DomainDone = domainDone ?? "";
        MaintenanceDone = maintenanceDone;
        FarmDone = farmDone;
    }

    public static GoalCompletionFact FollowTimeout()
        => new GoalCompletionFact(GoalCompletionKind.FollowTimeout);

    public static GoalCompletionFact InventoryCountMet(string what, long progress, int goalCount, string gatherMoreText = "")
        => new GoalCompletionFact(GoalCompletionKind.InventoryCountMet, what: what, progress: progress, goalCount: goalCount, gatherMoreText: gatherMoreText);

    public static GoalCompletionFact MaxSecondsReached(int maxSeconds, long progress, int goalCount)
        => new GoalCompletionFact(GoalCompletionKind.MaxSeconds, progress: progress, goalCount: goalCount, maxSeconds: maxSeconds);

    public static GoalCompletionFact HandEnd(string handEndWhy, long progress, int goalCount)
        => new GoalCompletionFact(GoalCompletionKind.HandEndWhy, progress: progress, goalCount: goalCount, handEndWhy: handEndWhy);

    public static GoalCompletionFact Domain(string domainDone)
        => string.IsNullOrEmpty(domainDone) ? Empty : new GoalCompletionFact(GoalCompletionKind.DomainDone, domainDone: domainDone);

    public static GoalCompletionFact Maintenance(MaintenanceGoalDoneFact done)
        => done == null || !done.IsDone ? Empty : new GoalCompletionFact(GoalCompletionKind.MaintenanceDone, maintenanceDone: done);

    public static GoalCompletionFact Farm(FarmGoalDoneFact done)
        => done == null || !done.IsDone ? Empty : new GoalCompletionFact(GoalCompletionKind.FarmDone, farmDone: done);

    public static bool ValueEquals(GoalCompletionFact a, GoalCompletionFact b)
    {
        a = a ?? Empty;
        b = b ?? Empty;
        if (ReferenceEquals(a, b)) return true;
        return a.Kind == b.Kind
            && a.Progress == b.Progress
            && a.GoalCount == b.GoalCount
            && a.MaxSeconds == b.MaxSeconds
            && string.Equals(a.What, b.What, StringComparison.Ordinal)
            && string.Equals(a.HandEndWhy, b.HandEndWhy, StringComparison.Ordinal)
            && string.Equals(a.GatherMoreText, b.GatherMoreText, StringComparison.Ordinal)
            && string.Equals(a.DomainDone, b.DomainDone, StringComparison.Ordinal)
            && MaintenanceGoalDoneFact.ValueEquals(a.MaintenanceDone, b.MaintenanceDone)
            && FarmGoalDoneFact.ValueEquals(a.FarmDone, b.FarmDone);
    }
}

public enum GoalBlockedKind
{
    None = 0,
    FeatureNoWay = 1,
    FeatureStall = 2,
    Inventory = 3,
    Explore = 4
}

public sealed class GoalBlockedFact
{
    private static readonly IReadOnlyList<string> EmptyStrings = Array.AsReadOnly(new string[0]);
    public static readonly GoalBlockedFact Empty = new GoalBlockedFact(GoalBlockedKind.None);

    public readonly GoalBlockedKind Kind;
    public readonly string DomainNote;
    public readonly string GatherFacts;
    public readonly string PrepNote;
    public readonly string ExploreFrontier;
    public readonly IReadOnlyList<string> BlockedTargets;
    public readonly IReadOnlyList<string> SkippedCandidates;

    public bool IsEmpty => Kind == GoalBlockedKind.None;

    public GoalBlockedFact(
        GoalBlockedKind kind,
        string domainNote = "",
        string gatherFacts = "",
        string prepNote = "",
        string exploreFrontier = "",
        IReadOnlyList<string> blockedTargets = null,
        IReadOnlyList<string> skippedCandidates = null)
    {
        Kind = kind;
        DomainNote = domainNote ?? "";
        GatherFacts = gatherFacts ?? "";
        PrepNote = prepNote ?? "";
        ExploreFrontier = exploreFrontier ?? "";
        BlockedTargets = CopyNonEmpty(blockedTargets);
        SkippedCandidates = CopyNonEmpty(skippedCandidates);
    }

    private static IReadOnlyList<string> CopyNonEmpty(IReadOnlyList<string> src)
    {
        if (src == null || src.Count == 0) return EmptyStrings;
        var list = new List<string>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            string t = (src[i] ?? "").Trim();
            if (t.Length > 0) list.Add(t);
        }
        return list.Count == 0 ? EmptyStrings : Array.AsReadOnly(list.ToArray());
    }

    public static bool ValueEquals(GoalBlockedFact a, GoalBlockedFact b)
    {
        a = a ?? Empty;
        b = b ?? Empty;
        if (ReferenceEquals(a, b)) return true;
        return a.Kind == b.Kind
            && string.Equals(a.DomainNote, b.DomainNote, StringComparison.Ordinal)
            && string.Equals(a.GatherFacts, b.GatherFacts, StringComparison.Ordinal)
            && string.Equals(a.PrepNote, b.PrepNote, StringComparison.Ordinal)
            && string.Equals(a.ExploreFrontier, b.ExploreFrontier, StringComparison.Ordinal)
            && ListEquals(a.BlockedTargets, b.BlockedTargets)
            && ListEquals(a.SkippedCandidates, b.SkippedCandidates);
    }

    private static bool ListEquals(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (ReferenceEquals(a, b)) return true;
        int ac = a?.Count ?? 0, bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }
}

public enum PlaceNoChoiceKind
{
    None = 0,
    NoCandidate = 1,
    TargetError = 2,
    AlreadyArrived = 3,
    MissingItem = 4,
    NoSpot = 5,
    NoStand = 6,
    NoRoute = 7,
    TileSkipped = 8,
    Stopped = 9
}

public sealed class PlaceNoChoiceFact
{
    public static readonly PlaceNoChoiceFact Empty = new PlaceNoChoiceFact(false, PlaceNoChoiceKind.None, "");

    public readonly bool IsGoto;
    public readonly PlaceNoChoiceKind Kind;
    public readonly string Detail;

    public bool IsEmpty => Kind == PlaceNoChoiceKind.None && string.IsNullOrEmpty(Detail);

    public PlaceNoChoiceFact(bool isGoto, PlaceNoChoiceKind kind, string detail)
    {
        IsGoto = isGoto;
        Kind = kind;
        Detail = detail ?? "";
    }

    public PlaceNoChoiceFact WithIsGoto(bool isGoto)
        => IsGoto == isGoto ? this : new PlaceNoChoiceFact(isGoto, Kind, Detail);

    public static bool ValueEquals(PlaceNoChoiceFact a, PlaceNoChoiceFact b)
    {
        a = a ?? Empty;
        b = b ?? Empty;
        if (ReferenceEquals(a, b)) return true;
        return a.IsGoto == b.IsGoto
            && a.Kind == b.Kind
            && string.Equals(a.Detail, b.Detail, StringComparison.Ordinal);
    }
}

public sealed class GoalObsFact
{
    public static readonly GoalObsFact Empty = new GoalObsFact(GoalCompletionFact.Empty, GoalBlockedFact.Empty, PlaceNoChoiceFact.Empty);

    public readonly GoalCompletionFact Completion;
    public readonly GoalBlockedFact Blocked;
    public readonly PlaceNoChoiceFact NoChoice;
    public readonly long CompletionTimelineSeq;
    public readonly long BlockedTimelineSeq;
    public readonly long CompletionUnix;
    public readonly long BlockedUnix;
    public readonly int BlockedGoalRev;
    public long TimelineSeq => CompletionTimelineSeq >= BlockedTimelineSeq ? CompletionTimelineSeq : BlockedTimelineSeq;

    public bool HasAny =>
        !Completion.IsEmpty
        || !Blocked.IsEmpty
        || !NoChoice.IsEmpty;

    public GoalObsFact(
        GoalCompletionFact completion,
        GoalBlockedFact blocked,
        PlaceNoChoiceFact noChoice,
        long completionTimelineSeq = 0,
        long blockedTimelineSeq = 0,
        long completionUnix = 0,
        long blockedUnix = 0,
        int blockedGoalRev = 0)
    {
        Completion = completion ?? GoalCompletionFact.Empty;
        Blocked = blocked ?? GoalBlockedFact.Empty;
        NoChoice = noChoice ?? PlaceNoChoiceFact.Empty;
        CompletionTimelineSeq = completionTimelineSeq;
        BlockedTimelineSeq = blockedTimelineSeq;
        CompletionUnix = completionUnix;
        BlockedUnix = blockedUnix;
        BlockedGoalRev = blockedGoalRev;
    }
}

public sealed class ActiveObsEntry
{
    public readonly string Key;
    public readonly string Text;

    public ActiveObsEntry(string key, string text)
    {
        Key = key ?? "";
        Text = text ?? "";
    }
}

// A walk to a far edge of the seen map: where it ends, that place's angle from the base point, the steps left.
public sealed class FarWalkFact
{
    public readonly int X, Y, Angle, Left;
    public FarWalkFact(int x, int y, int angle, int left) { X = x; Y = y; Angle = angle; Left = left; }
}

public sealed class DigExploreFact
{
    public static readonly DigExploreFact Inactive = new DigExploreFact(false, 0, 0);

    public readonly bool Active;
    public readonly int WallsMined;
    public readonly int DistanceFromStart;
    public readonly FarWalkFact FarWalk;   // the far walk that runs (null: none)
    public readonly FarFacts Far;          // what the far exploration knows (null: it never looked)

    public DigExploreFact(bool active, int wallsMined, int distanceFromStart, FarWalkFact farWalk = null, FarFacts far = null)
    {
        Active = active;
        WallsMined = wallsMined;
        DistanceFromStart = distanceFromStart;
        FarWalk = farWalk;
        Far = far;
    }
}

public sealed class ExecutionObsFact
{
    public static readonly ExecutionObsFact Empty = new ExecutionObsFact("", "", "", false, -1, StepRefFact.None, 0, 0, 0, -1, StepRefFact.None, 0, "", Array.Empty<ActiveObsEntry>(), DigExploreFact.Inactive);

    public readonly string Reason;
    public readonly string SkillName;
    public readonly string Key;
    public readonly bool IsLifeResult;
    public readonly int GoalRev;
    public readonly StepRefFact GoalRef;
    private readonly string _rawGoalText;
    public readonly int Run;
    public readonly long Unix;
    public readonly int CurrentGoalRev;
    public readonly int ActiveGoalRev;
    public readonly StepRefFact ActiveGoalRef;
    private readonly string _rawActiveGoalText;
    public readonly int ActiveRun;
    public readonly string ActiveSkillName;
    public readonly IReadOnlyList<ActiveObsEntry> ActiveObservations;
    public readonly DigExploreFact DigExplore;
    public readonly long TimelineSeq;
    public readonly long ObsSeq;

    public string GoalText => GoalRef != null && !GoalRef.IsNone ? GoalRef.Text : _rawGoalText;
    public string ActiveGoalText => ActiveGoalRef != null && !ActiveGoalRef.IsNone ? ActiveGoalRef.Text : _rawActiveGoalText;
    public string DigSummary => AIReportObs.RenderDigExplore(DigExplore);

    public ExecutionObsFact(
        string reason,
        string skillName,
        string key,
        bool isLifeResult,
        int goalRev,
        StepRefFact goalRef,
        int run,
        long unix,
        int currentGoalRev,
        int activeGoalRev,
        StepRefFact activeGoalRef,
        int activeRun,
        string activeSkillName,
        IReadOnlyList<ActiveObsEntry> activeObservations,
        DigExploreFact digExplore = null,
        long timelineSeq = 0,
        long obsSeq = 0)
    {
        Reason = reason ?? "";
        SkillName = skillName ?? "";
        Key = key ?? "";
        IsLifeResult = isLifeResult;
        GoalRev = goalRev;
        GoalRef = goalRef ?? StepRefFact.None;
        _rawGoalText = "";
        Run = run;
        Unix = unix;
        CurrentGoalRev = currentGoalRev;
        ActiveGoalRev = activeGoalRev;
        ActiveGoalRef = activeGoalRef ?? StepRefFact.None;
        _rawActiveGoalText = "";
        ActiveRun = activeRun;
        ActiveSkillName = activeSkillName ?? "";
        ActiveObservations = CopyEntries(activeObservations);
        DigExplore = digExplore ?? DigExploreFact.Inactive;
        TimelineSeq = timelineSeq;
        ObsSeq = obsSeq;
    }

    public ExecutionObsFact(
        string reason,
        string skillName,
        string key,
        bool isLifeResult,
        int goalRev,
        string goalText,
        int run,
        long unix,
        int currentGoalRev,
        int activeGoalRev,
        string activeGoalText,
        int activeRun,
        string activeSkillName,
        IReadOnlyList<ActiveObsEntry> activeObservations,
        DigExploreFact digExplore = null,
        long timelineSeq = 0,
        long obsSeq = 0)
    {
        Reason = reason ?? "";
        SkillName = skillName ?? "";
        Key = key ?? "";
        IsLifeResult = isLifeResult;
        GoalRev = goalRev;
        GoalRef = StepRefFact.None;
        _rawGoalText = goalText ?? "";
        Run = run;
        Unix = unix;
        CurrentGoalRev = currentGoalRev;
        ActiveGoalRev = activeGoalRev;
        ActiveGoalRef = StepRefFact.None;
        _rawActiveGoalText = activeGoalText ?? "";
        ActiveRun = activeRun;
        ActiveSkillName = activeSkillName ?? "";
        ActiveObservations = CopyEntries(activeObservations);
        DigExplore = digExplore ?? DigExploreFact.Inactive;
        TimelineSeq = timelineSeq;
        ObsSeq = obsSeq;
    }

    private static ActiveObsEntry[] CopyEntries(IReadOnlyList<ActiveObsEntry> src)
    {
        if (src == null || src.Count == 0) return Array.Empty<ActiveObsEntry>();
        var list = new List<ActiveObsEntry>(src.Count);
        for (int i = 0; i < src.Count; i++)
        {
            var e = src[i];
            if (e != null) list.Add(new ActiveObsEntry(e.Key, e.Text));
        }
        return list.Count == 0 ? Array.Empty<ActiveObsEntry>() : list.ToArray();
    }
}

public sealed class CraftPrepShortageItem
{
    public readonly string Item;
    public readonly int Lack;

    public CraftPrepShortageItem(string item, int lack)
    {
        Item = item ?? "";
        Lack = lack;
    }
}

public sealed class CraftPrepMaterialFact
{
    public readonly string Item;
    public readonly int Need;
    public readonly int Have;

    public CraftPrepMaterialFact(string item, int need, int have)
    {
        Item = item ?? "";
        Need = need;
        Have = have;
    }
}

public sealed class CraftPrepSmeltReadyItem
{
    public readonly string StationKey;
    public readonly int Count;
    public readonly bool Estimated;

    public CraftPrepSmeltReadyItem(string stationKey, int count, bool estimated)
    {
        StationKey = stationKey ?? "";
        Count = count;
        Estimated = estimated;
    }
}

public sealed class CraftPrepSmeltFact
{
    private static readonly CraftPrepSmeltReadyItem[] EmptyReady = new CraftPrepSmeltReadyItem[0];

    public readonly bool HasStation;
    public readonly string StationKey;
    public readonly bool StationInView;
    public readonly IReadOnlyList<string> StationKinds;
    public readonly bool HasRecipe;
    public readonly string InputItem;
    public readonly int PerOutput;
    public readonly float Seconds;
    public readonly int BagCount;
    public readonly int ChestCount;
    public readonly string ChestWord;
    public readonly IReadOnlyList<CraftPrepSmeltReadyItem> ReadyOutputs;

    public CraftPrepSmeltFact(
        bool hasStation,
        string stationKey,
        bool stationInView,
        IReadOnlyList<string> stationKinds,
        bool hasRecipe,
        string inputItem,
        int perOutput,
        float seconds,
        int bagCount,
        int chestCount,
        string chestWord,
        IReadOnlyList<CraftPrepSmeltReadyItem> readyOutputs)
    {
        HasStation = hasStation;
        StationKey = stationKey ?? "";
        StationInView = stationInView;
        StationKinds = EventLists.Strings(stationKinds);
        HasRecipe = hasRecipe;
        InputItem = inputItem ?? "";
        PerOutput = perOutput;
        Seconds = seconds;
        BagCount = bagCount;
        ChestCount = chestCount;
        ChestWord = chestWord ?? "";
        ReadyOutputs = CopyReady(readyOutputs);
    }

    public static CraftPrepSmeltFact CopyOf(CraftPrepSmeltFact src)
        => src == null ? null : new CraftPrepSmeltFact(
            src.HasStation, src.StationKey, src.StationInView, src.StationKinds,
            src.HasRecipe, src.InputItem, src.PerOutput, src.Seconds,
            src.BagCount, src.ChestCount, src.ChestWord, src.ReadyOutputs);

    private static CraftPrepSmeltReadyItem[] CopyReady(IReadOnlyList<CraftPrepSmeltReadyItem> src)
    {
        if (src == null || src.Count == 0) return EmptyReady;
        var copy = new CraftPrepSmeltReadyItem[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var r = src[i];
            if (r != null) copy[i] = new CraftPrepSmeltReadyItem(r.StationKey, r.Count, r.Estimated);
        }
        return copy;
    }
}

public enum CraftPrepKind
{
    None = 0,
    SmeltPutShortage = 1,
    SmeltOnly = 2,
    PinnedWhereUnavailable = 3,
    RememberedStationWalkable = 4,
    RememberedStationNoWay = 5,
    StationNeedsSpot = 7,
    NoMakePlace = 8,
    StationInBag = 9,
    CraftShortage = 11,
    CraftExactUnavailable = 12
}

public sealed class CraftPrepEntry
{
    private static readonly CraftPrepMaterialFact[] EmptyMaterials = new CraftPrepMaterialFact[0];
    private static readonly CraftPrepShortageItem[] EmptyMissing = new CraftPrepShortageItem[0];

    public readonly CraftPrepKind Kind;
    public readonly string TargetItem;
    public readonly string TargetWhy;
    public readonly int NeedCount;
    public readonly string Where;
    public readonly bool WhereIsHand;
    public readonly string StationId;
    public readonly int StationX;
    public readonly int StationY;
    public readonly float StationPosX;
    public readonly float StationPosZ;
    public readonly float StationDist;
    public readonly long SeenUnix;
    public readonly long AsOfUnix;
    public readonly int PathCount;
    public readonly bool HasMaterials;
    public readonly bool ActualCosts;
    public readonly AIStockScope.NearKind CountedNearKind;
    public readonly string Detail;
    public readonly IReadOnlyList<CraftPrepMaterialFact> Materials;
    public readonly CraftPrepSmeltFact Smelt;
    public readonly bool IsPlainCurrentCraftShortage;
    public readonly IReadOnlyList<CraftPrepShortageItem> Missing;

    public CraftPrepEntry(
        CraftPrepKind kind,
        string targetItem = "",
        string targetWhy = "",
        int needCount = 0,
        string where = "",
        bool whereIsHand = false,
        string stationId = "",
        int stationX = 0,
        int stationY = 0,
        float stationPosX = 0f,
        float stationPosZ = 0f,
        float stationDist = 0f,
        long seenUnix = 0,
        long asOfUnix = 0,
        int pathCount = 0,
        bool hasMaterials = false,
        bool actualCosts = false,
        AIStockScope.NearKind countedNearKind = AIStockScope.NearKind.Hand,
        string detail = "",
        IReadOnlyList<CraftPrepMaterialFact> materials = null,
        CraftPrepSmeltFact smelt = null,
        bool isPlainCurrentCraftShortage = false,
        IReadOnlyList<CraftPrepShortageItem> missing = null)
    {
        Kind = kind;
        TargetItem = targetItem ?? "";
        TargetWhy = targetWhy ?? "";
        NeedCount = needCount;
        Where = where ?? "";
        WhereIsHand = whereIsHand;
        StationId = stationId ?? "";
        StationX = stationX;
        StationY = stationY;
        StationPosX = stationPosX;
        StationPosZ = stationPosZ;
        StationDist = stationDist;
        SeenUnix = seenUnix;
        AsOfUnix = asOfUnix;
        PathCount = pathCount;
        HasMaterials = hasMaterials;
        ActualCosts = actualCosts;
        CountedNearKind = countedNearKind;
        Detail = detail ?? "";
        Materials = CopyMaterials(materials);
        Smelt = CraftPrepSmeltFact.CopyOf(smelt);
        IsPlainCurrentCraftShortage = isPlainCurrentCraftShortage;
        Missing = CopyMissing(missing);
    }

    public static CraftPrepEntry CopyOf(CraftPrepEntry src)
        => src == null ? null : new CraftPrepEntry(
            src.Kind, src.TargetItem, src.TargetWhy, src.NeedCount, src.Where, src.WhereIsHand,
            src.StationId, src.StationX, src.StationY, src.StationPosX, src.StationPosZ, src.StationDist,
            src.SeenUnix, src.AsOfUnix, src.PathCount, src.HasMaterials, src.ActualCosts, src.CountedNearKind,
            src.Detail, src.Materials, src.Smelt, src.IsPlainCurrentCraftShortage, src.Missing);

    public static CraftPrepEntry SmeltPutShortage(string material, int missingCount)
        => new CraftPrepEntry(CraftPrepKind.SmeltPutShortage, targetItem: material, needCount: missingCount);

    public static CraftPrepEntry SmeltOnly(string item, int count, string targetWhy, CraftPrepSmeltFact smelt)
        => new CraftPrepEntry(CraftPrepKind.SmeltOnly, targetItem: item, targetWhy: targetWhy, needCount: count, smelt: smelt);

    public static CraftPrepEntry PinnedWhereUnavailable(string item, string targetWhy, string where, string exactWhy)
        => new CraftPrepEntry(CraftPrepKind.PinnedWhereUnavailable, targetItem: item, targetWhy: targetWhy, where: where, detail: exactWhy);

    public static CraftPrepEntry RememberedStationWalkable(string item, string targetWhy, string stationId, int x, int y, float dist, long seenUnix, long asOfUnix, int pathCount, bool hasMaterials, IReadOnlyList<CraftPrepMaterialFact> materials)
        => new CraftPrepEntry(CraftPrepKind.RememberedStationWalkable, targetItem: item, targetWhy: targetWhy, stationId: stationId, stationX: x, stationY: y, stationDist: dist, seenUnix: seenUnix, asOfUnix: asOfUnix, pathCount: pathCount, hasMaterials: hasMaterials, materials: materials);

    public static CraftPrepEntry RememberedStationNoWay(string item, string targetWhy, string stationId, int x, int y, float dist, long seenUnix, long asOfUnix, string noWayWhy, IReadOnlyList<CraftPrepMaterialFact> materials)
        => new CraftPrepEntry(CraftPrepKind.RememberedStationNoWay, targetItem: item, targetWhy: targetWhy, stationId: stationId, stationX: x, stationY: y, stationDist: dist, seenUnix: seenUnix, asOfUnix: asOfUnix, detail: noWayWhy, materials: materials);

    public static CraftPrepEntry StationNeedsSpot(string item, string targetWhy, string stationId)
        => new CraftPrepEntry(CraftPrepKind.StationNeedsSpot, targetItem: item, targetWhy: targetWhy, stationId: stationId);

    public static CraftPrepEntry NoMakePlace(string item, string targetWhy, string chainWords)
        => new CraftPrepEntry(CraftPrepKind.NoMakePlace, targetItem: item, targetWhy: targetWhy, detail: chainWords);

    public static CraftPrepEntry StationInBag(string item, string targetWhy, string stationId, string placeBlockedWhy, IReadOnlyList<CraftPrepMaterialFact> materials)
        => new CraftPrepEntry(CraftPrepKind.StationInBag, targetItem: item, targetWhy: targetWhy, stationId: stationId, detail: placeBlockedWhy, materials: materials);

    public static CraftPrepEntry CraftShortage(string item, string targetWhy, bool whereIsHand, string stationId, float stationPosX, float stationPosZ, float stationDist, bool actualCosts, AIStockScope.NearKind countedNearKind, IReadOnlyList<CraftPrepShortageItem> missing, string exactWhy = "", bool isPlainCurrentCraftShortage = false)
        => new CraftPrepEntry(CraftPrepKind.CraftShortage, targetItem: item, targetWhy: targetWhy, whereIsHand: whereIsHand, stationId: stationId, stationPosX: stationPosX, stationPosZ: stationPosZ, stationDist: stationDist, actualCosts: actualCosts, countedNearKind: countedNearKind, detail: exactWhy, isPlainCurrentCraftShortage: isPlainCurrentCraftShortage, missing: missing);

    public static CraftPrepEntry CraftExactUnavailable(string item, string targetWhy, bool whereIsHand, string stationId, float stationPosX, float stationPosZ, float stationDist, string exactWhy)
        => new CraftPrepEntry(CraftPrepKind.CraftExactUnavailable, targetItem: item, targetWhy: targetWhy, whereIsHand: whereIsHand, stationId: stationId, stationPosX: stationPosX, stationPosZ: stationPosZ, stationDist: stationDist, detail: exactWhy);

    private static CraftPrepMaterialFact[] CopyMaterials(IReadOnlyList<CraftPrepMaterialFact> src)
    {
        if (src == null || src.Count == 0) return EmptyMaterials;
        var copy = new CraftPrepMaterialFact[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var m = src[i];
            if (m != null) copy[i] = new CraftPrepMaterialFact(m.Item, m.Need, m.Have);
        }
        return copy;
    }

    private static CraftPrepShortageItem[] CopyMissing(IReadOnlyList<CraftPrepShortageItem> src)
    {
        if (src == null || src.Count == 0) return EmptyMissing;
        var copy = new CraftPrepShortageItem[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var m = src[i];
            if (m != null) copy[i] = new CraftPrepShortageItem(m.Item, m.Lack);
        }
        return copy;
    }
}

public sealed class CraftPrepFacts
{
    public static readonly CraftPrepFacts Empty = new CraftPrepFacts(false, -1, 0, Array.Empty<CraftPrepEntry>(), false, null);

    public readonly bool HasRealGoal;
    public readonly int GoalRev;
    public readonly int CurrentGoalRev;
    public readonly IReadOnlyList<CraftPrepEntry> Entries;
    public readonly bool ActivePlanOwnsCurrentGoal;
    public readonly IReadOnlyDictionary<string, int> PlanShortCurrentMissing;

    public CraftPrepFacts(bool hasRealGoal, int goalRev, int currentGoalRev, IReadOnlyList<CraftPrepEntry> entries, bool activePlanOwnsCurrentGoal, IReadOnlyDictionary<string, int> planShortCurrentMissing)
    {
        HasRealGoal = hasRealGoal;
        GoalRev = goalRev;
        CurrentGoalRev = currentGoalRev;
        Entries = CopyEntries(entries);
        ActivePlanOwnsCurrentGoal = activePlanOwnsCurrentGoal;
        PlanShortCurrentMissing = CopyMissingMap(planShortCurrentMissing);
    }

    private static CraftPrepEntry[] CopyEntries(IReadOnlyList<CraftPrepEntry> src)
    {
        if (src == null || src.Count == 0) return Array.Empty<CraftPrepEntry>();
        var copy = new CraftPrepEntry[src.Count];
        for (int i = 0; i < src.Count; i++)
        {
            var e = src[i];
            if (e != null) copy[i] = CraftPrepEntry.CopyOf(e);
        }
        return copy;
    }

    private static Dictionary<string, int> CopyMissingMap(IReadOnlyDictionary<string, int> src)
    {
        if (src == null || src.Count == 0) return null;
        var copy = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in src) copy[kv.Key] = kv.Value;
        return copy;
    }
}

public sealed class ReportObsFacts
{
    public static readonly ReportObsFacts Empty = new ReportObsFacts(ExpeditionObsFact.Empty, LifeObsFact.Empty, GoalObsFact.Empty, ExecutionObsFact.Empty, CraftPrepFacts.Empty);

    public readonly ExpeditionObsFact Expedition;
    public readonly LifeObsFact Life;
    public readonly GoalObsFact Goal;
    public readonly ExecutionObsFact Execution;
    public readonly CraftPrepFacts Prep;

    public ReportObsFacts(ExpeditionObsFact expedition, LifeObsFact life, GoalObsFact goal, ExecutionObsFact execution, CraftPrepFacts prep)
    {
        Expedition = expedition ?? ExpeditionObsFact.Empty;
        Life = life ?? LifeObsFact.Empty;
        Goal = goal ?? GoalObsFact.Empty;
        Execution = execution ?? ExecutionObsFact.Empty;
        Prep = prep ?? CraftPrepFacts.Empty;
    }
}

public static class AIReportObs
{
    public const int NearNormalKindCap = 6;

    private sealed class NearGroup
    {
        public string Label;
        public int Count;
        public double MinDistExact;
        public int NearestX;
        public int NearestY;
        public bool IsPriority;
        public bool IsTerrainWall;
    }

    // Classifies plain terrain wall blocks so they sort after non-wall resources when not prioritized.
    public static bool IsTerrainWallItem(string item, string sourceKind)
        => string.IsNullOrEmpty(sourceKind)
            && !string.IsNullOrEmpty(item)
            && item.StartsWith("Wall", StringComparison.Ordinal)
            && item.EndsWith("Block", StringComparison.Ordinal);

    // Classifies a life skill's outcome from its status, progress counts, and failure facts.
    public static LifeResultOutcome ClassifyLifeOutcome(bool failed, int work, int tried, bool partlyFailed, string reason)
    {
        if (failed) return LifeResultOutcome.AllFailed;
        if (work < tried && (partlyFailed || (reason ?? "").Contains("실패"))) return LifeResultOutcome.PartialFailed;
        return LifeResultOutcome.Success;
    }

    // Renders a structured life execution result with its outcome suffix.
    public static string RenderLifeResult(LifeResultFact r)
    {
        if (r == null) return "";
        string baseResult = AILifeWords.Result(
            r.Branch, r.Mode, r.MatchesGoal, r.GoalCount,
            r.Tried, r.Work, r.Received, r.Left, r.ResultStage);
        if (r.Outcome == LifeResultOutcome.AllFailed)
            return baseResult + " · 실패 이유: " + AIFailureText.CleanReason(r.FailReason);
        if (r.Outcome == LifeResultOutcome.PartialFailed)
            return baseResult + " · 일부 미완료 사유: " + AIFailureText.CleanReason(r.FailReason);
        return baseResult;
    }

    public static string RenderFarmGoalDone(FarmGoalDoneFact f)
    {
        if (f == null || !f.IsDone) return "";
        switch (f.Kind)
        {
            case FarmDoneKind.ExplicitCount:
                return $"명시 요청량의 확인된 농사 작업 충족(mode {f.Mode}, 요청 {f.RequestedCount})";
            case FarmDoneKind.AreaDone:
            case FarmDoneKind.AreaDoneHeld:
            {
                string heldText = "";
                if (f.HeldTiles.Length > 0)
                {
                    var coords = new string[f.HeldTiles.Length];
                    for (int i = 0; i < f.HeldTiles.Length; i++) coords[i] = $"({f.HeldTiles[i].x},{f.HeldTiles[i].y})";
                    heldText = $"최근 실패해 잠시 빼 둔 칸 {f.HeldTiles.Length}칸({string.Join(" ", coords)}; {f.HeldDetail})";
                }
                string text = AIFarmPlotOrder.AreaEndText(f.Mode, f.Where, f.Hoe, f.AreaCount, heldText, f.GrowingCount, f.NextRipe, f.OutsideCount);
                if (f.RootLeft.Length > 0) text += FarmRootWords.RangeBlocked(f.RootLeft);
                if (!string.IsNullOrEmpty(f.SeedGroundNote)) text += f.SeedGroundNote;
                return text;
            }
            case FarmDoneKind.PlanEnded:
            {
                string rootPart = FarmRootWords.Left(f.RootLeft) + FarmRootWords.OnCrop(f.RootCrops);
                return $"밭 일 끝(밭 계획) — 계획 {f.PlanTotal}칸 중 일군 칸 {f.PlanTilled}, 내가 할 칸 없음, 자라는 중 {f.GrowingCount}칸, 이번 접속 거둔 수 {f.HarvestedCount}{rootPart}{f.NoSeedFact}{(string.IsNullOrEmpty(f.PlanWaitNote) ? "" : " — " + f.PlanWaitNote)}";
            }
            case FarmDoneKind.GeneralEnded:
            {
                string heldPart = "";
                if (f.HeldTotal > 0)
                {
                    var parts = new string[f.HeldByMode.Length];
                    for (int i = 0; i < f.HeldByMode.Length; i++)
                        parts[i] = $"{AILifeWords.Mode("farm", f.HeldByMode[i].Mode)}: {f.HeldByMode[i].Detail}";
                    heldPart = $", 최근 실패해 잠시 빼 둔 칸 {f.HeldTotal}칸({(f.HoeHeldCount > 0 ? $"새 밭 후보 {f.HoeHeldCount}칸 모두 포함; " : "")}{string.Join("; ", parts)})";
                }
                string rootPart = FarmRootWords.Left(f.RootLeft) + FarmRootWords.OnCrop(f.RootCrops);
                return $"밭 일 끝 — 자라는 중 {f.GrowingCount}칸{(f.NextRipe >= 0f ? $"(다음 다 자람 약 {f.NextRipe:F0}초 뒤)" : "")}, 빈 칸 {f.EmptyCount}{(f.EmptyCount > 0 ? "(씨앗 없음)" : "")}, 이번 접속 거둔 수 {f.HarvestedCount}{heldPart}{rootPart}";
            }
            default:
                return "";
        }
    }

    // Renders a structured goal completion observation.
    public static string RenderGoalCompletion(GoalCompletionFact c)
    {
        if (c == null || c.Kind == GoalCompletionKind.None) return "";
        switch (c.Kind)
        {
            case GoalCompletionKind.FollowTimeout:
                return "따르기를 3분 이상 이어 감. 계속 따를지는 위쪽 LLM이 정함";
            case GoalCompletionKind.InventoryCountMet:
                if (!string.IsNullOrEmpty(c.GatherMoreText)) return c.GatherMoreText;
                return $"{c.What} ({c.Progress}/{c.GoalCount}). 프로그램이 이 단계를 완료함(싸우는 중이면 싸움이 끝난 뒤 완료하며, 그때까지 더 모을 필요 없음)";
            case GoalCompletionKind.MaxSeconds:
                return AIGatherHand.MaxSecondsText(c.MaxSeconds, c.Progress, c.GoalCount);
            case GoalCompletionKind.HandEndWhy:
                return $"{c.HandEndWhy}(확보 {c.Progress}/{c.GoalCount}, 모자람 {Math.Max(0, c.GoalCount - c.Progress)})";
            case GoalCompletionKind.DomainDone:
                return c.DomainDone;
            case GoalCompletionKind.MaintenanceDone:
                return AIMaintenanceFacts.RenderGoalDone(c.MaintenanceDone);
            case GoalCompletionKind.FarmDone:
                return RenderFarmGoalDone(c.FarmDone);
            default:
                return "";
        }
    }

    // Renders a structured goal blockage observation.
    public static string RenderGoalBlocked(GoalBlockedFact b)
    {
        if (b == null || b.Kind == GoalBlockedKind.None) return "";
        string blocks = b.BlockedTargets.Count == 0 ? "" : string.Join(" / ", b.BlockedTargets);
        string skips = b.SkippedCandidates.Count == 0 ? "" : string.Join("; ", b.SkippedCandidates);
        switch (b.Kind)
        {
            case GoalBlockedKind.FeatureNoWay:
            {
                string head = TrimEndSpaces(b.DomainNote);
                if (head.Length == 0) head = "진행 후보 없음.";
                if (skips.Length == 0 || head.Contains(AIStallText.SkippedLabel)) return head;
                return head + AIStallText.SkippedLabel + skips;
            }
            case GoalBlockedKind.FeatureStall:
            {
                string head = TrimEndSpaces(b.DomainNote);
                if (head.Length == 0)
                    return skips.Length == 0 ? "" : "진행 후보 없음." + AIStallText.SkippedLabel + skips;
                if (skips.Length == 0 || head.Contains(AIStallText.SkippedLabel)) return head;
                return head + AIStallText.SkippedLabel + skips;
            }
            case GoalBlockedKind.Inventory:
            {
                return $"{AIStallText.NoProgressHead} {b.GatherFacts} {b.PrepNote} {blocks}{(skips.Length == 0 ? "" : AIStallText.SkippedLabel + skips)}";
            }
            case GoalBlockedKind.Explore:
            {
                string head = TrimEndSpaces($"새 탐색 후보 없음. {b.ExploreFrontier} {blocks}");
                if (skips.Length == 0 || head.Contains(AIStallText.SkippedLabel)) return head;
                return head + AIStallText.SkippedLabel + skips;
            }
            default:
                return "";
        }
    }

    // Renders a structured place/goto no-choice observation.
    public static string RenderPlaceNoChoice(PlaceNoChoiceFact p)
    {
        if (p == null || p.IsEmpty) return "";
        string detail = string.IsNullOrEmpty(p.Detail) && p.Kind == PlaceNoChoiceKind.NoCandidate
            ? "진행할 후보 없음"
            : p.Detail;
        if (string.IsNullOrEmpty(detail)) return "";
        return (p.IsGoto ? "가기" : "놓기") + " 선택지 지금 없음 — " + detail;
    }

    private static string TrimEndSpaces(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int end = s.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(s[end])) end--;
        if (end < 0) return "";
        return end == s.Length - 1 ? s : s.Substring(0, end + 1);
    }

    // Returns the three goal-observation source slots in canonical order.
    public static string[] GoalSources(GoalObsFact g)
    {
        if (g == null) return Array.Empty<string>();
        return new[]
        {
            RenderGoalCompletion(g.Completion),
            RenderGoalBlocked(g.Blocked),
            RenderPlaceNoChoice(g.NoChoice),
        };
    }

    // Joins four goal-observation slots (three active slots plus trailing empty slot) with " / ".
    public static string JoinGoalSources4(GoalObsFact g)
    {
        if (g == null) return " /  /  / ";
        return string.Join(" / ", new[]
        {
            RenderGoalCompletion(g.Completion),
            RenderGoalBlocked(g.Blocked),
            RenderPlaceNoChoice(g.NoChoice),
            "",
        });
    }

    public static string GoalField(GoalObsFact g, Func<string, string> esc)
    {
        if (g == null) return "";
        var sources = GoalSources(g);
        var parts = new List<string>(3);
        for (int i = 0; i < sources.Length; i++)
        {
            string trimmed = TrimSpaces(sources[i]);
            if (trimmed.Length > 0) parts.Add(trimmed);
        }
        if (parts.Count == 0) return "";
        return $"\"goal_observation\":\"{Escape(esc, string.Join(" / ", parts))}\",";
    }

    public static string LifeField(LifeObsFact l, Func<string, string> esc)
    {
        if (l == null || !l.HasResult) return "";
        string rendered = RenderLifeResult(l.Result);
        if (string.IsNullOrEmpty(rendered)) return "";
        return $"\"life_observation\":\"{Escape(esc, rendered)}\",";
    }

    public static string GoalStatusText(GoalObsFact g)
        => g == null || g.NoChoice == null || g.NoChoice.IsEmpty ? "" : TrimSpaces(RenderPlaceNoChoice(g.NoChoice));

    public static string RenderExpeditionObject(ExpeditionObsFact e, bool slim, Func<string, string> esc, bool omitWhenEmpty = false)
    {
        var obs = e ?? ExpeditionObsFact.Empty;
        var byLabel = new Dictionary<string, NearGroup>(StringComparer.Ordinal);
        var groups = new List<NearGroup>();
        if (obs.Near != null)
        {
            for (int i = 0; i < obs.Near.Count; i++)
            {
                var entry = obs.Near[i];
                if (entry == null || string.IsNullOrEmpty(entry.Item) || string.Equals(entry.Item, "None", StringComparison.Ordinal)) continue;
                string label = NearLabel(entry.Item, entry.SourceKind);
                if (!byLabel.TryGetValue(label, out var g))
                {
                    g = new NearGroup
                    {
                        Label = label,
                        Count = 1,
                        MinDistExact = entry.Dist,
                        NearestX = entry.X,
                        NearestY = entry.Y,
                        IsPriority = entry.IsPriority,
                        IsTerrainWall = entry.IsTerrainWall,
                    };
                    byLabel[label] = g;
                    groups.Add(g);
                }
                else
                {
                    g.Count++;
                    if (entry.IsPriority) g.IsPriority = true;
                    if (!entry.IsTerrainWall) g.IsTerrainWall = false;
                    if (entry.Dist < g.MinDistExact
                        || (entry.Dist == g.MinDistExact && (entry.X < g.NearestX || (entry.X == g.NearestX && entry.Y < g.NearestY))))
                    {
                        g.MinDistExact = entry.Dist;
                        g.NearestX = entry.X;
                        g.NearestY = entry.Y;
                    }
                }
            }
        }
        groups.Sort(CompareNearGroups);

        var nearTexts = new List<string>(groups.Count + 1);
        int normalShown = 0;
        int omitted = 0;
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (slim && !g.IsPriority)
            {
                if (normalShown >= NearNormalKindCap)
                {
                    omitted += g.Count;
                    continue;
                }
                normalShown++;
            }
            int minDistDisplay = (int)Math.Round(g.MinDistExact);
            nearTexts.Add(g.IsPriority
                ? $"{g.Label} {g.Count}곳(최소 {minDistDisplay}칸, 대표 {g.NearestX},{g.NearestY})"
                : $"{g.Label} {g.Count}곳(최소 {minDistDisplay}칸)");
        }
        if (slim && omitted > 0) nearTexts.Add(ExpSlim.More(omitted, "관측 대상"));

        string limitError = AIReportEventsReplan.FormatLimitOwnerError(obs.LimitOwnerError);
        bool hasLimits = obs.Limits != null && obs.Limits.Count > 0;
        if (omitWhenEmpty && string.IsNullOrEmpty(obs.At) && nearTexts.Count == 0 && !hasLimits && string.IsNullOrEmpty(limitError))
            return null;

        var sb = new StringBuilder();
        sb.Append('{');
        if (!string.IsNullOrEmpty(obs.At)) sb.Append($"\"at\":\"{Escape(esc, obs.At)}\",");
        sb.Append("\"near\":[");
        for (int i = 0; i < nearTexts.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(Escape(esc, nearTexts[i])).Append('"');
        }
        sb.Append(']');
        if (hasLimits)
        {
            sb.Append(",\"limits\":[");
            for (int i = 0; i < obs.Limits.Count; i++)
            {
                var lim = obs.Limits[i];
                if (i > 0) sb.Append(',');
                sb.Append($"{{\"order\":{lim.OrderId},\"item\":\"{Escape(esc, lim.Item)}\",\"acquired\":{lim.Acquired},\"max\":{lim.Max}}}");
            }
            sb.Append(']');
        }
        if (!string.IsNullOrEmpty(limitError)) sb.Append($",\"limit_error\":\"{Escape(esc, limitError)}\"");
        sb.Append('}');
        return sb.ToString();
    }

    public static string ExpeditionField(ExpeditionObsFact e, bool slim, Func<string, string> esc)
        => "\"expedition_observation\":" + RenderExpeditionObject(e, slim, esc, omitWhenEmpty: false) + ",";

    public static void SplitExecution(ExecutionObsFact x, LifeObsFact life, out string finishedText, out string activeText)
    {
        bool dupLife = x != null
            && x.IsLifeResult
            && life != null
            && life.HasResult
            && life.ResultRun > 0
            && x.Run == life.ResultRun
            && life.ResultGoalRev == x.GoalRev
            && x.GoalRev == x.CurrentGoalRev;

        var keptActive = new List<string>();
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenBlankTexts = new HashSet<string>(StringComparer.Ordinal);
        if (x != null && x.ActiveObservations != null)
        {
            for (int i = 0; i < x.ActiveObservations.Count; i++)
            {
                var entry = x.ActiveObservations[i];
                if (entry == null || string.IsNullOrEmpty(entry.Text)) continue;
                if (!string.IsNullOrEmpty(entry.Key))
                {
                    if (!activeKeys.Add(entry.Key)) continue;
                }
                else
                {
                    if (!seenBlankTexts.Add(entry.Text)) continue;
                }
                keptActive.Add(entry.Text);
            }
        }

        bool dupActive = x != null
            && x.Run > 0
            && x.Run == x.ActiveRun
            && x.GoalRev == x.ActiveGoalRev
            && string.Equals(x.SkillName, x.ActiveSkillName, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(x.Key)
            && activeKeys.Contains(x.Key);

        finishedText = "";
        if (x != null && !dupLife && !dupActive && !string.IsNullOrEmpty(x.Reason))
        {
            finishedText = x.GoalRev == x.CurrentGoalRev
                ? x.Reason
                : $"앞 목표 '{x.GoalText}' 실행 결과: {x.Reason}";
        }

        string part2 = "";
        if (x != null && keptActive.Count > 0)
        {
            string joined = string.Join(" / ", keptActive);
            part2 = x.ActiveGoalRev == x.CurrentGoalRev
                ? $"실행 중 관측: {joined}"
                : $"앞 목표 '{x.ActiveGoalText}'에서 이어 실행 중: {joined}";
        }

        string digSummary = x != null ? RenderDigExplore(x.DigExplore) : "";
        if (part2.Length == 0) activeText = digSummary;
        else if (string.IsNullOrEmpty(digSummary)) activeText = part2;
        else activeText = part2 + " / " + digSummary;
    }

    public static string ExecutionField(ExecutionObsFact x, LifeObsFact life, Func<string, string> esc)
    {
        SplitExecution(x, life, out string part1, out string part2);
        string text;
        if (part1.Length == 0 && part2.Length == 0) text = "없음";
        else if (part1.Length == 0) text = part2;
        else if (part2.Length == 0) text = part1;
        else text = part1 + " / " + part2;
        return $"\"execution_observation\":\"{Escape(esc, text)}\",";
    }

    public static string RenderDigExplore(DigExploreFact d)
    {
        if (d == null) return "";
        string dug = d.Active ? $"채굴 탐험 누적: 판 벽 {d.WallsMined}개 · 시작점에서 {d.DistanceFromStart}칸" : "";
        var w = d.FarWalk;
        string walk = w == null ? "" : $"먼 새 땅으로 걷는 중: {FarExploreRules.DirWords[FarExploreRules.DirOfAngle(w.Angle)]}({w.Angle}°) 쪽 ({w.X},{w.Y}), 남은 길 약 {w.Left}걸음";
        return dug == "" ? walk : walk == "" ? dug : dug + " / " + walk;
    }

    public static string RenderCraftPrepMaterials(IReadOnlyList<CraftPrepMaterialFact> mats)
    {
        if (mats == null || mats.Count == 0) return "재료 정보 없음";
        var parts = new List<string>(mats.Count);
        for (int i = 0; i < mats.Count; i++)
        {
            var m = mats[i];
            if (m != null) parts.Add($"{m.Item} {m.Have}/{m.Need}");
        }
        return parts.Count == 0 ? "재료 정보 없음" : string.Join(", ", parts);
    }

    public static string RenderStationNeedsSpot(string stationId)
        => $"가방에 {stationId} 있으나 기지 설계가 없어 놓지 않음 — place로 자리를 정해야 함";

    public static string RenderCraftPrepWhere(bool whereIsHand, string stationId, float stationPosX, float stationPosZ, float stationDist)
        => whereIsHand
            ? "손에서(제작대 없이)"
            : $"제작대 {stationId} ({AIFmt.F(stationPosX, 0)},{AIFmt.F(stationPosZ, 0)}) {AIFmt.F(stationDist, 1)}칸";

    public static string RenderCraftPrepEntry(CraftPrepEntry e)
    {
        if (e == null || e.Kind == CraftPrepKind.None) return "";
        switch (e.Kind)
        {
            case CraftPrepKind.SmeltPutShortage:
                return $"자동 가공 넣기: 가방·{AIStockScope.NearSmeltLabel}를 합쳐 {e.TargetItem} {e.NeedCount}개 더 필요(모으거나 먼 상자에서 꺼내 옴; 시설 10칸 안 상자의 것은 레시피 버튼이 바로 씀)";
            case CraftPrepKind.SmeltOnly:
            {
                var sm = e.Smelt;
                string mat = "";
                if (sm != null && sm.HasRecipe)
                    mat = $"재료 {sm.InputItem} {(long)e.NeedCount * sm.PerOutput}개(가방 {sm.BagCount}개{(sm.HasStation ? $"·{sm.ChestWord} {sm.ChestCount}개" : "")}), 1개 약 {AISmeltRules.Sec(sm.Seconds)}초";
                string where = sm != null && sm.HasStation
                    ? $"{sm.StationKey}({(sm.StationInView ? "보임" : "기억, 화면 밖")})"
                    : $"아는 {(sm != null && sm.StationKinds != null && sm.StationKinds.Count > 0 ? string.Join("/", sm.StationKinds) : "")} 없음 — 먼저 만들어 놓음(place)";
                var ready = new StringBuilder();
                if (sm != null && sm.ReadyOutputs != null)
                {
                    for (int i = 0; i < sm.ReadyOutputs.Count; i++)
                    {
                        var r = sm.ReadyOutputs[i];
                        if (r != null && r.Count > 0)
                            ready.Append($"; {r.StationKey} 출력에 {e.TargetItem} {r.Count}개 있음{(r.Estimated ? "(추정)" : "")}(smelt take, 기지 공용)");
                    }
                }
                return $"{e.TargetItem} {e.NeedCount}개 더({e.TargetWhy}): 자동 가공 품목 — craft로 만들지 않음. {where}에 smelt put({e.TargetItem} {e.NeedCount}개분, {mat}) → 다른 일 또는 곁에서 기다림 → smelt take{ready}";
            }
            case CraftPrepKind.PinnedWhereUnavailable:
                return $"{e.TargetItem}({e.TargetWhy}): 지정한 제작대 {e.Where}에서 만들 수 없음 — {(string.IsNullOrEmpty(e.Detail) ? "지정 제작대 미관측 또는 경로 없음" : e.Detail)}";
            case CraftPrepKind.RememberedStationWalkable:
            {
                string kdesc = $"{e.StationId} ({e.StationX},{e.StationY}) {AIFmt.F(e.StationDist, 0)}칸, {AIReportStock.Ago(e.SeenUnix, e.AsOfUnix)}에 봄(지금은 화면 밖이라 지금 상태는 모름)";
                return $"{e.TargetItem}({e.TargetWhy}): {e.StationId}에서 만듦 — 지금 안 보이지만 기억한 {kdesc}, 아는 길 {e.PathCount}칸{(e.HasMaterials ? "" : $"; 재료 먼저({RenderCraftPrepMaterials(e.Materials)})")}";
            }
            case CraftPrepKind.RememberedStationNoWay:
            {
                string kdesc = $"{e.StationId} ({e.StationX},{e.StationY}) {AIFmt.F(e.StationDist, 0)}칸, {AIReportStock.Ago(e.SeenUnix, e.AsOfUnix)}에 봄(지금은 화면 밖이라 지금 상태는 모름)";
                return $"{e.TargetItem}({e.TargetWhy}): {e.StationId}에서 만듦 — 기억한 {kdesc}, 그러나 갈 길 없음({e.Detail}); 재료 {RenderCraftPrepMaterials(e.Materials)}";
            }
            case CraftPrepKind.StationNeedsSpot:
                return $"{e.TargetItem}({e.TargetWhy}): {RenderStationNeedsSpot(e.StationId)}";
            case CraftPrepKind.NoMakePlace:
                return $"{e.TargetItem}({e.TargetWhy}): 만들 곳 없음 — {e.Detail}";
            case CraftPrepKind.StationInBag:
            {
                string body = string.IsNullOrEmpty(e.Detail) ? $"가방에 {e.StationId} 있음, 놓으면 됨" : e.Detail;
                return $"{e.TargetItem}({e.TargetWhy}): {e.StationId}에서 만듦 — {body}(재료 {RenderCraftPrepMaterials(e.Materials)})";
            }
            case CraftPrepKind.CraftShortage:
            {
                string where = RenderCraftPrepWhere(e.WhereIsHand, e.StationId, e.StationPosX, e.StationPosZ, e.StationDist);
                string counted = e.ActualCosts ? "가방·" + AIStockScope.NearLabel(e.CountedNearKind) : "가방";
                var missParts = new List<string>(e.Missing != null ? e.Missing.Count : 0);
                if (e.Missing != null)
                {
                    for (int i = 0; i < e.Missing.Count; i++)
                    {
                        var m = e.Missing[i];
                        if (m != null && !string.IsNullOrEmpty(m.Item)) missParts.Add($"{m.Item} {m.Lack}개 더");
                    }
                }
                string missText = string.Join(", ", missParts);
                return $"{e.TargetItem}({e.TargetWhy}): {where} {(e.ActualCosts ? "실제 레시피 재료" : "준비 추정 재료")} {missText} 필요({counted}){(e.ActualCosts ? "" : "(실제 레시피 비용은 실행 후보에서 다시 확인)")}{(e.ActualCosts || string.IsNullOrEmpty(e.Detail) ? "" : $"; 실제 제작 선택지를 만들지 못한 이유 — {e.Detail}")}";
            }
            case CraftPrepKind.CraftExactUnavailable:
            {
                string where = RenderCraftPrepWhere(e.WhereIsHand, e.StationId, e.StationPosX, e.StationPosZ, e.StationDist);
                return $"{e.TargetItem}({e.TargetWhy}): {where}의 실제 제작 선택지를 만들지 못함 — {(string.IsNullOrEmpty(e.Detail) ? "실제 레시피/비용/출력 공간 조건 미확인 또는 부족" : e.Detail)}; 실행 가능하다고 추측하지 않음";
            }
            default:
                return "";
        }
    }

    public static string CraftNeededText(CraftPrepFacts p)
    {
        if (p == null || !p.HasRealGoal || p.GoalRev != p.CurrentGoalRev || p.Entries == null || p.Entries.Count == 0)
            return "";

        var kept = new List<string>(p.Entries.Count);
        for (int i = 0; i < p.Entries.Count; i++)
        {
            var entry = p.Entries[i];
            if (entry == null) continue;
            string rendered = RenderCraftPrepEntry(entry);
            if (string.IsNullOrEmpty(rendered)) continue;
            if (ShouldSuppressCraftEntry(p, entry, rendered)) continue;
            kept.Add(rendered);
        }
        return kept.Count == 0 ? "" : string.Join(" / ", kept);
    }

    public static string CraftNeededField(CraftPrepFacts p, Func<string, string> esc)
        => $"\"craft_needed\":\"{Escape(esc, CraftNeededText(p))}\",";

    // Returns the distinct item IDs omitted from craft_needed because they match the current step's confirmed plan.short shortages.
    public static IReadOnlyList<string> SuppressedCraftItems(CraftPrepFacts p)
    {
        if (p == null || !p.HasRealGoal || p.GoalRev != p.CurrentGoalRev || p.Entries == null || p.Entries.Count == 0)
            return Array.Empty<string>();

        HashSet<string> seen = null;
        List<string> items = null;
        for (int i = 0; i < p.Entries.Count; i++)
        {
            var entry = p.Entries[i];
            if (!ShouldSuppressCraftEntry(p, entry)) continue;
            for (int j = 0; j < entry.Missing.Count; j++)
            {
                var m = entry.Missing[j];
                if (m == null || string.IsNullOrEmpty(m.Item)) continue;
                if (seen == null) { seen = new HashSet<string>(StringComparer.Ordinal); items = new List<string>(); }
                if (seen.Add(m.Item)) items.Add(m.Item);
            }
        }
        if (items == null || items.Count == 0) return Array.Empty<string>();
        items.Sort(StringComparer.Ordinal);
        return items;
    }

    // Serializes bridge-side observation facts (schema v1; v0 when obs is null) for knowledge opening.
    public static string BridgeJson(ReportObsFacts obs, Func<string, string> esc)
    {
        if (obs == null) return "{\"v\":0,\"suppressed_craft_items\":[]}";
        var items = SuppressedCraftItems(obs.Prep);
        var sb = new StringBuilder("{\"v\":1,\"suppressed_craft_items\":[");
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(Escape(esc, items[i])).Append('"');
        }
        sb.Append(']');
        var far = obs.Execution?.DigExplore?.Far;
        if (far != null) sb.Append(",\"far_explore\":").Append(FarExploreJson.Far(far));
        sb.Append('}');
        return sb.ToString();
    }

    private static bool ShouldSuppressCraftEntry(CraftPrepFacts p, CraftPrepEntry entry, string rendered = null)
        => p != null
            && p.HasRealGoal
            && p.GoalRev == p.CurrentGoalRev
            && entry != null
            && !string.IsNullOrEmpty(rendered ?? RenderCraftPrepEntry(entry))
            && p.ActivePlanOwnsCurrentGoal
            && entry.IsPlainCurrentCraftShortage
            && entry.Missing != null
            && entry.Missing.Count > 0
            && p.PlanShortCurrentMissing != null
            && AllMatched(entry.Missing, p.PlanShortCurrentMissing);

    private static string NearLabel(string item, string sourceKind)
        => string.Equals(sourceKind, "root", StringComparison.Ordinal) && string.Equals(item, "Wood", StringComparison.Ordinal)
            ? "Wood(큰 뿌리)"
            : string.Equals(sourceKind, "pickup", StringComparison.Ordinal)
                ? item + "(바닥)"
                : item;

    private static int CompareNearGroups(NearGroup a, NearGroup b)
    {
        if (a.IsPriority != b.IsPriority) return a.IsPriority ? -1 : 1;
        if (a.IsTerrainWall != b.IsTerrainWall) return a.IsTerrainWall ? 1 : -1;
        if (a.MinDistExact < b.MinDistExact) return -1;
        if (a.MinDistExact > b.MinDistExact) return 1;
        return StringComparer.Ordinal.Compare(a.Label, b.Label);
    }

    private static bool AllMatched(IReadOnlyList<CraftPrepShortageItem> missing, IReadOnlyDictionary<string, int> planShortMissing)
    {
        for (int i = 0; i < missing.Count; i++)
        {
            var m = missing[i];
            if (m == null || string.IsNullOrEmpty(m.Item)) return false;
            bool found = false;
            foreach (var kv in planShortMissing)
            {
                if (string.Equals(kv.Key, m.Item, StringComparison.Ordinal))
                {
                    if (kv.Value != m.Lack) return false;
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return true;
    }

    private static string TrimSpaces(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int start = 0, end = s.Length - 1;
        while (start <= end && char.IsWhiteSpace(s[start])) start++;
        while (end >= start && char.IsWhiteSpace(s[end])) end--;
        if (start > end) return "";
        return start == 0 && end == s.Length - 1 ? s : s.Substring(start, end - start + 1);
    }

    private static string Escape(Func<string, string> esc, string s) => esc != null ? esc(s ?? "") : (s ?? "");
}
