// AIReportEvents.World — immutable BaseWorld, Combat, and ShareClaim event payloads, factories, and pure renderers.
// Unity-free (LangVersion 8.0).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;

public enum BaseWorldEventKind
{
    FarmAskDone = 1,
    DigFillNoBlock = 2,
    DigFillDropped = 3,
    HostDoorLeftOpen = 4,
    BasePlanSlotOpen = 5,
    OtherGravePicked = 6,
    ItemReceived = 7,
    WarpUnlocked = 8
}

public enum HostDoorOpenWhyKind
{
    ReplacedOwn = 1,
    ReplacedHost = 2,
    Down = 3,
    TooFar = 4
}

public enum CombatEventKind
{
    BossFled = 1,
    SelfDefence = 2,
    PlayerDown = 3,
    UnwinnableFled = 4,
    BossCrisis = 5
}

public enum ShareClaimEventKind
{
    ClaimsReleased = 1
}

public sealed class DigFillNoBlockPayload : IEventPayload
{
    public int X { get; }
    public int Y { get; }
    public DigFillWhyKind WhyKind { get; }
    public string Detail { get; }

    public DigFillNoBlockPayload(int x, int y, DigFillWhyKind whyKind, string detail = "")
    {
        X = x;
        Y = y;
        WhyKind = whyKind;
        Detail = detail ?? "";
    }
}

public sealed class DigFillDroppedPayload : IEventPayload
{
    public int X { get; }
    public int Y { get; }
    public DigFillDropKind Kind { get; }
    public int Seconds { get; }
    public int Tries { get; }
    public string Detail { get; }

    public DigFillDroppedPayload(int x, int y, DigFillDropKind kind, int seconds = 0, int tries = 0, string detail = "")
    {
        X = x;
        Y = y;
        Kind = kind;
        Seconds = seconds;
        Tries = tries;
        Detail = detail ?? "";
    }
}

public sealed class HostDoorLeftOpenPayload : IEventPayload
{
    public int X { get; }
    public int Y { get; }
    public HostDoorOpenWhyKind WhyKind { get; }
    public int OtherX { get; }
    public int OtherY { get; }
    public float Dist { get; }

    public HostDoorLeftOpenPayload(
        int x,
        int y,
        HostDoorOpenWhyKind whyKind,
        int otherX = 0,
        int otherY = 0,
        float dist = 0f)
    {
        X = x;
        Y = y;
        WhyKind = whyKind;
        OtherX = otherX;
        OtherY = otherY;
        Dist = dist;
    }
}

public sealed class BasePlanSlotOpenPayload : IEventPayload
{
    public string Item { get; }
    public bool Redesigned { get; }

    public BasePlanSlotOpenPayload(string item, bool redesigned)
    {
        Item = item ?? "";
        Redesigned = redesigned;
    }
}

public sealed class OtherGravePickedPayload : IEventPayload
{
    public string OwnerName { get; }
    public int GraveX { get; }
    public int GraveY { get; }
    public IReadOnlyDictionary<string, int> Items { get; }

    public OtherGravePickedPayload(string ownerName, int graveX, int graveY, IDictionary<string, int> items)
    {
        OwnerName = ownerName ?? "";
        GraveX = graveX;
        GraveY = graveY;
        var copy = new Dictionary<string, int>(StringComparer.Ordinal);
        if (items != null)
        {
            foreach (var kv in items)
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0) copy[kv.Key] = kv.Value;
        }
        Items = new ReadOnlyDictionary<string, int>(copy);
    }
}

public sealed class WarpUnlockedPayload : IEventPayload
{
    public readonly string WarpId, Location;
    public readonly int X, Y;
    public WarpUnlockedPayload(string warpId, int x, int y, string locTag)
    { WarpId = warpId; X = x; Y = y; Location = locTag; }
}

public sealed class ItemReceivedPayload : IEventPayload
{
    public string SenderName { get; }
    public bool Intercepted { get; }
    public string IntendedName { get; }
    public IReadOnlyDictionary<string, int> Items { get; }

    public ItemReceivedPayload(string senderName, bool intercepted, string intendedName, IDictionary<string, int> items)
    {
        SenderName = senderName ?? "";
        Intercepted = intercepted;
        IntendedName = intendedName ?? "";
        var copy = new Dictionary<string, int>(StringComparer.Ordinal);
        if (items != null)
        {
            foreach (var kv in items)
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0) copy[kv.Key] = kv.Value;
        }
        Items = new ReadOnlyDictionary<string, int>(copy);
    }
}

public sealed class BossFledPayload : IEventPayload
{
    public string BossName { get; }

    public BossFledPayload(string bossName)
    {
        BossName = bossName ?? "";
    }
}

public sealed class BossCrisisPayload : IEventPayload
{
    public string Summary { get; }

    public BossCrisisPayload(string summary)
    {
        Summary = summary ?? "";
    }
}

public sealed class UnwinnableFledPayload : IEventPayload
{
    public string FoeName { get; }
    public int X { get; }
    public int Y { get; }
    public bool InBase { get; }
    public bool NoAvoid { get; }

    public UnwinnableFledPayload(string foeName, int x, int y, bool inBase = false, bool noAvoid = false)
    {
        FoeName = foeName ?? "";
        X = x;
        Y = y;
        InBase = inBase;
        NoAvoid = noAvoid;
    }
}

// Immutable trigger fact for a no-goal self-defence episode.
public sealed class SelfDefenceFact : IEventPayload
{
    public bool IsHurt { get; }
    public int HpChange { get; }
    public string EnemyId { get; }
    public float Dist { get; }

    public SelfDefenceFact(bool isHurt, int hpChange, string enemyId, float dist)
    {
        IsHurt = isHurt;
        HpChange = hpChange;
        EnemyId = enemyId ?? "";
        Dist = dist;
    }
}

public sealed class DownCauseFact
{
    public string PrimaryKind { get; }
    public string PrimaryName { get; }
    public string NearKind { get; }
    public string CauseText { get; }

    public DownCauseFact(string primaryKind, string primaryName, string nearKind, string causeText)
    {
        PrimaryKind = primaryKind ?? "";
        PrimaryName = primaryName ?? "";
        NearKind = nearKind ?? "";
        CauseText = causeText ?? "";
    }
}

public sealed class PlayerDownPayload : IEventPayload
{
    public DownCauseFact Cause { get; }
    public long DownId { get; }
    public string GoalText { get; }

    public PlayerDownPayload(DownCauseFact cause, long downId = 0, string goalText = "")
    {
        Cause = cause ?? new DownCauseFact("", "", "", "");
        DownId = downId;
        GoalText = goalText ?? "";
    }
}

public sealed partial class EventRecord
{
    public static EventRecord WarpUnlocked(string id, int x, int y, string location)
        => new EventRecord(EventKind.BaseWorldEvent, subKind: (int)BaseWorldEventKind.WarpUnlocked,
            payload: new WarpUnlockedPayload(id, x, y, location));

    public static EventRecord BaseWorldFarmAskDone(BasePlanFarmAskDone done, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.FarmAskDone, payload: done ?? new BasePlanFarmAskDone(false, null, null));

    public static EventRecord BaseWorldDigFillNoBlock(int x, int y, DigFillWhyKind whyKind, string detail = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.DigFillNoBlock, payload: new DigFillNoBlockPayload(x, y, whyKind, detail));

    public static EventRecord BaseWorldDigFillDropped(int x, int y, DigFillDropKind kind, int seconds = 0, int tries = 0, string detail = "", long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.DigFillDropped, payload: new DigFillDroppedPayload(x, y, kind, seconds, tries, detail));

    public static EventRecord BaseWorldHostDoorLeftOpen(HostDoorLeftOpenPayload payload, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.HostDoorLeftOpen, payload: payload);

    public static EventRecord BaseWorldPlanSlotOpen(string item, bool redesigned, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.BasePlanSlotOpen, payload: new BasePlanSlotOpenPayload(item, redesigned));

    public static EventRecord BaseWorldGravePicked(string ownerName, int graveX, int graveY, IDictionary<string, int> items, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.OtherGravePicked, payload: new OtherGravePickedPayload(ownerName, graveX, graveY, items));

    public static EventRecord BaseWorldItemReceived(string senderName, bool intercepted, string intendedName, IDictionary<string, int> items, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.BaseWorldEvent, unix: unix, goalRev: goalRev, subKind: (int)BaseWorldEventKind.ItemReceived, payload: new ItemReceivedPayload(senderName, intercepted, intendedName, items));

    public static EventRecord CombatBossFled(string bossName, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CombatEvent, unix: unix, goalRev: goalRev, subKind: (int)CombatEventKind.BossFled, payload: new BossFledPayload(bossName));

    public static EventRecord CombatBossCrisis(string summary, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CombatEvent, unix: unix, goalRev: goalRev, subKind: (int)CombatEventKind.BossCrisis, payload: new BossCrisisPayload(summary));

    public static EventRecord CombatUnwinnableFled(string foeName, int x, int y, long unix = 0, int goalRev = 0, bool inBase = false, bool noAvoid = false)
        => new EventRecord(EventKind.CombatEvent, unix: unix, goalRev: goalRev, subKind: (int)CombatEventKind.UnwinnableFled, payload: new UnwinnableFledPayload(foeName, x, y, inBase, noAvoid));

    public static EventRecord CombatSelfDefence(SelfDefenceFact fact, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.CombatEvent, unix: unix, goalRev: goalRev, subKind: (int)CombatEventKind.SelfDefence, payload: fact ?? new SelfDefenceFact(false, 0, "", 0f));

    public static EventRecord CombatPlayerDown(DownCauseFact cause, long unix = 0, int goalRev = 0, long downId = 0, long timelineSeq = 0, string goalText = "")
        => new EventRecord(EventKind.CombatEvent, unix: unix, goalRev: goalRev, subKind: (int)CombatEventKind.PlayerDown, payload: new PlayerDownPayload(cause, downId, goalText), timelineSeq: timelineSeq);

    public static EventRecord ShareClaimsReleased(ShareClaimsReleasedNote note, long unix = 0, int goalRev = 0)
        => new EventRecord(EventKind.ShareClaimEvent, unix: unix, goalRev: goalRev, causeId: note?.Source ?? "", subKind: (int)ShareClaimEventKind.ClaimsReleased, payload: note ?? new ShareClaimsReleasedNote("", "", 0, null));
}

public static partial class AIReportEvents
{
    public static string FormatHostDoorWhy(HostDoorLeftOpenPayload p)
    {
        if (p == null) return "";
        switch (p.WhyKind)
        {
            case HostDoorOpenWhyKind.ReplacedOwn:
                return $"자기 문 ({p.OtherX},{p.OtherY})을 지나며 닫기 빚이 바뀜";
            case HostDoorOpenWhyKind.ReplacedHost:
                return $"다른 남의 문 ({p.OtherX},{p.OtherY})을 지나며 닫기 빚이 바뀜";
            case HostDoorOpenWhyKind.Down:
                return "쓰러짐";
            case HostDoorOpenWhyKind.TooFar:
                return $"끊긴 뒤 문에서 {p.Dist.ToString("F1", CultureInfo.InvariantCulture)}칸 떨어짐";
            default:
                return "";
        }
    }

    public static string FormatSelfDefence(SelfDefenceFact f)
    {
        if (f == null) return "";
        return f.IsHurt
            ? $"체력이 줄어듦({f.HpChange.ToString(CultureInfo.InvariantCulture)})"
            : $"적 {f.EnemyId}이(가) {f.Dist.ToString("F1", CultureInfo.InvariantCulture)}칸 안으로 옴";
    }

    private static string RenderBaseWorldEvent(EventRecord ev)
    {
        switch ((BaseWorldEventKind)ev.SubKind)
        {
            case BaseWorldEventKind.FarmAskDone:
            {
                var p = ev.Payload as BasePlanFarmAskDone;
                return p == null ? "" : AIBasePlanFlow.FormatFarmAskDone(p);
            }
            case BaseWorldEventKind.DigFillNoBlock:
            {
                var p = ev.Payload as DigFillNoBlockPayload;
                return p == null ? "" : DigFillDebt.NoBlockEvent(p.X, p.Y, p.WhyKind, p.Detail);
            }
            case BaseWorldEventKind.DigFillDropped:
            {
                var p = ev.Payload as DigFillDroppedPayload;
                return p == null ? "" : DigFillDebt.DropEvent(p.X, p.Y, DigFillDebt.FormatDropWhy(p.Kind, p.Seconds, p.Tries, p.Detail));
            }
            case BaseWorldEventKind.HostDoorLeftOpen:
            {
                var p = ev.Payload as HostDoorLeftOpenPayload;
                return p == null ? "" : $"남의 문 ({p.X},{p.Y})를 열어 둔 채 남김({FormatHostDoorWhy(p)})";
            }
            case BaseWorldEventKind.BasePlanSlotOpen:
            {
                var p = ev.Payload as BasePlanSlotOpenPayload;
                if (p == null || string.IsNullOrEmpty(p.Item)) return "";
                return p.Redesigned
                    ? $"기지 재설계로 {p.Item} 놓을 자리가 생김"
                    : $"기지 설계에 {p.Item} 놓을 자리가 비었음";
            }
            case BaseWorldEventKind.OtherGravePicked:
            {
                var p = ev.Payload as OtherGravePickedPayload;
                return p == null || p.Items.Count == 0 ? "" : AIGravePickupNotice.FormatEventText(p.OwnerName, p.GraveX, p.GraveY, p.Items);
            }
            case BaseWorldEventKind.WarpUnlocked:
            {
                var p = (WarpUnlockedPayload)ev.Payload;
                return $"워프 지점 해금: {p.WarpId} ({p.X},{p.Y})" + (string.IsNullOrEmpty(p.Location) ? "" : ", " + p.Location);
            }
            case BaseWorldEventKind.ItemReceived:
            {
                var p = ev.Payload as ItemReceivedPayload;
                return p == null || p.Items.Count == 0 ? "" : AIItemReceivedNotice.FormatEventText(p.SenderName, p.Intercepted, p.IntendedName, p.Items);
            }
            default:
                return "";
        }
    }

    private static string RenderCombatEvent(EventRecord ev)
    {
        switch ((CombatEventKind)ev.SubKind)
        {
            case CombatEventKind.BossFled:
            {
                var p = ev.Payload as BossFledPayload;
                return p == null ? "" : $"보스 {p.BossName}: 맞서지 않고 물러남";
            }
            case CombatEventKind.SelfDefence:
            {
                var p = ev.Payload as SelfDefenceFact;
                return p == null ? "" : $"자기 방어({FormatSelfDefence(p)})";
            }
            case CombatEventKind.PlayerDown:
            {
                var p = ev.Payload as PlayerDownPayload;
                return p == null ? "" : $"쓰러짐({p.Cause.CauseText})";
            }
            case CombatEventKind.UnwinnableFled:
            {
                var p = ev.Payload as UnwinnableFledPayload;
                if (p == null) return "";
                string suffix = (p.InBase || p.NoAvoid) ? "" : $"({FightSpotParams.Default.DeferSeconds:F0}초 회피)";
                return $"({p.X},{p.Y}) 근처에서 감당 못 할 강적{(string.IsNullOrEmpty(p.FoeName) ? "" : $"({p.FoeName})")}을 만나 물러남{suffix}";
            }
            case CombatEventKind.BossCrisis:
            {
                var p = ev.Payload as BossCrisisPayload;
                return p == null ? "" : p.Summary;
            }
            default:
                return "";
        }
    }

    private static string RenderShareClaimEvent(EventRecord ev)
    {
        switch ((ShareClaimEventKind)ev.SubKind)
        {
            case ShareClaimEventKind.ClaimsReleased:
            {
                var p = ev.Payload as ShareClaimsReleasedNote;
                return p == null ? "" : ShareRegistry.FormatClaimsReleased(p);
            }
            default:
                return "";
        }
    }
}
