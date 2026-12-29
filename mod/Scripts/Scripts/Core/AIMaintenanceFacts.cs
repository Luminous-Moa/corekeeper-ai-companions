// Structured maintenance item, lost/gone, result, and goal-completion facts plus upper-report Retain duplicate suppression.
using System;
using System.Collections.Generic;

public enum MaintenanceResultKind
{
    None = 0,
    Outcome = 1,
    Retain = 2,
    Shortage = 3,
    CheckFail = 4,
}

public enum MaintenanceSlotKind
{
    None = 0,
    Pending = 1,
    Repair = 2,
    Salvage = 3,
}

public enum MaintenanceResultDetailKind
{
    Text = 0,
    PendingLost = 1,
    SalvageStationGone = 2,
    RepairOutcome = 3,
    UpgradeOutcome = 4,
    UpgradeOwnTakeOutcome = 5,
    SalvageOutcome = 6,
}

public sealed class MaintenanceItemFact
{
    public static readonly MaintenanceItemFact Empty = new MaintenanceItemFact("", 0, 0, 0, 0, GearRole.None, 0, 0);

    public string ItemId { get; }
    public int Variation { get; }
    public int Amount { get; }
    public int Max { get; }
    public int Quantity { get; }
    public GearRole Role { get; }
    public int FillAmount { get; }
    public int FillMax { get; }

    public bool IsEmpty => string.IsNullOrEmpty(ItemId);

    public MaintenanceItemFact(string itemId, int variation, int amount, int max, int quantity, GearRole role, int fillAmount, int fillMax)
    {
        ItemId = itemId ?? "";
        Variation = variation;
        Amount = amount;
        Max = max;
        Quantity = quantity;
        Role = role;
        FillAmount = fillAmount;
        FillMax = fillMax;
    }

    public static string RenderText(MaintenanceItemFact item)
    {
        if (item == null || string.IsNullOrEmpty(item.ItemId)) return "빈칸";
        string st = item.Max > 0 ? AIGearWear.StateText(item.Amount, item.Max, item.Role)
            : item.FillMax > 0 ? $"채움 {item.FillAmount}/{item.FillMax}" : null;
        return $"{item.ItemId}(변형 {item.Variation}, {(st == null ? "" : st + ", ")}개수 {item.Quantity})";
    }
}

public sealed class MaintenanceMaterialDelta
{
    public string ItemId { get; }
    public int Before { get; }
    public int After { get; }
    public int Needed { get; }
    // What the chests the station draws from held of the item: NearBefore -1 when the bag alone paid, NearAfter -1 when they could not be read again.
    public int NearBefore { get; }
    public int NearAfter { get; }

    public MaintenanceMaterialDelta(string itemId, int before, int after, int needed, int nearBefore = -1, int nearAfter = -1)
    {
        ItemId = itemId ?? "";
        Before = before;
        After = after;
        Needed = needed;
        NearBefore = nearBefore;
        NearAfter = nearAfter;
    }
}

public sealed class MaintenanceSalvagePartDelta
{
    public string ItemId { get; }
    public int Before { get; }
    public int After { get; }
    public int MinExpected { get; }
    public int MaxExpected { get; }

    public MaintenanceSalvagePartDelta(string itemId, int before, int after, int minExpected, int maxExpected)
    {
        ItemId = itemId ?? "";
        Before = before;
        After = after;
        MinExpected = minExpected;
        MaxExpected = maxExpected;
    }
}

public sealed class MaintenanceLostFact
{
    public bool Auto { get; }
    public string Mode { get; }
    public int SourceSlot { get; }
    public MaintenanceItemFact Item { get; }
    public string Where { get; }
    public string LostReason { get; }
    public long PendingRun { get; }
    public bool PutConfirmed { get; }
    public bool Upgraded { get; }

    public MaintenanceLostFact(
        bool auto,
        string mode,
        int sourceSlot,
        MaintenanceItemFact item,
        string where,
        string lostReason,
        long pendingRun,
        bool putConfirmed,
        bool upgraded)
    {
        Auto = auto;
        Mode = mode ?? "";
        SourceSlot = sourceSlot;
        Item = item ?? MaintenanceItemFact.Empty;
        Where = where ?? "";
        LostReason = lostReason ?? "";
        PendingRun = pendingRun;
        PutConfirmed = putConfirmed;
        Upgraded = upgraded;
    }
}

public sealed class MaintenanceResultFact
{
    public MaintenanceResultKind Kind;
    public MaintenanceResultDetailKind DetailKind;
    public string Text = "";
    public int GoalRev = -1;
    public long Unix;
    public long TimelineSeq;
    public int RunId;
    public MaintenanceSlotKind SlotKind;

    public MaintenanceLostFact Lost;
    public string StationWhere = "";
    public MaintenanceItemFact Item;
    public bool Confirmed;
    public bool LateObserver;
    public bool SlotReadable;
    public MaintenanceItemFact BeforeItem;
    public MaintenanceItemFact AfterItem;
    public MaintenanceMaterialDelta[] Materials;
    public bool RepairBeforeLevel;
    public string StationMissingWhy = "";
    public bool Reinforce;
    public bool Upgraded;
    public int BeforeLevel;
    public int AfterLevel;
    public string OwnTakeDone = "";
    public bool KeepPut;
    public int InputSlot = -1;
    public bool Read;
    public bool Gone;
    public bool Exact;
    public int ScrapBefore;
    public int ScrapAfter;
    public int ExpectedScrap;
    public MaintenanceSalvagePartDelta[] SalvageParts;
    public string NoScrapWhy = "";

    public static MaintenanceResultFact TextOutcome(string text)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.Text,
            Text = text ?? "",
        };

    public static MaintenanceResultFact PendingLost(MaintenanceLostFact lost, int goalRev, long unix, int runId)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.PendingLost,
            GoalRev = goalRev,
            Unix = unix,
            RunId = runId,
            SlotKind = MaintenanceSlotKind.Pending,
            Lost = lost,
        };

    public static MaintenanceResultFact SalvageStationGone(string stationWhere, MaintenanceItemFact item, int goalRev, long unix, int runId)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.SalvageStationGone,
            GoalRev = goalRev,
            Unix = unix,
            RunId = runId,
            SlotKind = MaintenanceSlotKind.Salvage,
            StationWhere = stationWhere ?? "",
            Item = item ?? MaintenanceItemFact.Empty,
        };

    public static MaintenanceResultFact RepairOutcome(
        bool confirmed,
        bool lateObserver,
        bool slotReadable,
        MaintenanceItemFact beforeItem,
        MaintenanceItemFact afterItem,
        MaintenanceMaterialDelta[] materials,
        string stationMissingWhy = "",
        bool reinforce = false)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.RepairOutcome,
            Confirmed = confirmed,
            LateObserver = lateObserver,
            SlotReadable = slotReadable,
            BeforeItem = beforeItem ?? MaintenanceItemFact.Empty,
            AfterItem = afterItem ?? MaintenanceItemFact.Empty,
            Materials = CopyArray(materials),
            StationMissingWhy = stationMissingWhy ?? "",
            Reinforce = reinforce,
        };

    public static MaintenanceResultFact UpgradeOutcome(bool upgraded, MaintenanceMaterialDelta[] materials, bool repairBeforeLevel)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.UpgradeOutcome,
            Upgraded = upgraded,
            Materials = CopyArray(materials),
            RepairBeforeLevel = repairBeforeLevel,
        };

    public static MaintenanceResultFact UpgradeOwnTakeOutcome(string ownTakeDone, bool upgraded, int beforeLevel, int afterLevel)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.UpgradeOwnTakeOutcome,
            OwnTakeDone = ownTakeDone ?? "",
            Upgraded = upgraded,
            BeforeLevel = beforeLevel,
            AfterLevel = afterLevel,
        };

    public static MaintenanceResultFact SalvageOutcome(
        bool confirmed,
        bool keepPut,
        int inputSlot,
        bool read,
        bool gone,
        bool exact,
        MaintenanceItemFact item,
        int scrapBefore,
        int scrapAfter,
        int expectedScrap,
        MaintenanceSalvagePartDelta[] parts,
        string noScrapWhy)
        => new MaintenanceResultFact
        {
            Kind = MaintenanceResultKind.Outcome,
            DetailKind = MaintenanceResultDetailKind.SalvageOutcome,
            Confirmed = confirmed,
            KeepPut = keepPut,
            InputSlot = inputSlot,
            Read = read,
            Gone = gone,
            Exact = exact,
            Item = item ?? MaintenanceItemFact.Empty,
            ScrapBefore = scrapBefore,
            ScrapAfter = scrapAfter,
            ExpectedScrap = expectedScrap,
            SalvageParts = CopyArray(parts),
            NoScrapWhy = noScrapWhy ?? "",
        };

    internal static T[] CopyArray<T>(T[] src)
    {
        if (src == null || src.Length == 0) return Array.Empty<T>();
        var copy = new T[src.Length];
        Array.Copy(src, copy, src.Length);
        return copy;
    }
}

public enum MaintenanceDoneKind
{
    NotDone = 0,
    BatchRepairDone = 1,
    SingleRepairDone = 2,
    RepairAllSkippedFull = 3,
    RepairSkippedChanged = 4,
    ExplicitRequestDone = 5,
    SalvageObservedAfterSkill = 6,
    BatchSalvageDone = 7,
}

public sealed class MaintenanceGoalDoneFact
{
    private static readonly (int Slot, string ItemId)[] EmptySlots = new (int, string)[0];
    private static readonly (int Slot, string ItemId, string Why)[] EmptyNotDone = new (int, string, string)[0];
    public static readonly MaintenanceGoalDoneFact Empty = new MaintenanceGoalDoneFact(MaintenanceDoneKind.NotDone);

    public MaintenanceDoneKind Kind { get; }
    public (int Slot, string ItemId)[] DoneItems { get; }
    public (int Slot, string ItemId)[] SkippedFull { get; }
    public string ReportNote { get; }
    public int ScrapGained { get; }
    public bool Reinforce { get; }   // BatchRepairDone: the pieces were reinforced
    public (int Slot, string ItemId, string Why)[] NotDone { get; }   // the pieces the goal left out
    public int DoneBefore { get; }   // BatchSalvageDone: GoalSalvageState.DoneBefore

    public bool IsDone => Kind == MaintenanceDoneKind.BatchRepairDone
        || Kind == MaintenanceDoneKind.SingleRepairDone
        || Kind == MaintenanceDoneKind.ExplicitRequestDone
        || Kind == MaintenanceDoneKind.SalvageObservedAfterSkill
        || Kind == MaintenanceDoneKind.BatchSalvageDone;

    public MaintenanceGoalDoneFact(
        MaintenanceDoneKind kind,
        IReadOnlyList<(int Slot, string ItemId)> doneItems = null,
        IReadOnlyList<(int Slot, string ItemId)> skippedFull = null,
        string reportNote = "",
        int scrapGained = 0,
        bool reinforce = false,
        (int Slot, string ItemId, string Why)[] notDone = null,
        int doneBefore = 0)
    {
        Kind = kind;
        DoneItems = CopySlotItems(doneItems);
        SkippedFull = CopySlotItems(skippedFull);
        ReportNote = reportNote ?? "";
        ScrapGained = scrapGained;
        Reinforce = reinforce;
        NotDone = notDone ?? EmptyNotDone;
        DoneBefore = doneBefore;
    }

    private static (int Slot, string ItemId)[] CopySlotItems(IReadOnlyList<(int Slot, string ItemId)> src)
    {
        if (src == null || src.Count == 0) return EmptySlots;
        var arr = new (int, string)[src.Count];
        for (int i = 0; i < src.Count; i++) arr[i] = (src[i].Slot, src[i].ItemId ?? "");
        return arr;
    }

    public static bool ValueEquals(MaintenanceGoalDoneFact a, MaintenanceGoalDoneFact b)
    {
        a = a ?? Empty;
        b = b ?? Empty;
        if (ReferenceEquals(a, b)) return true;
        return a.Kind == b.Kind
            && a.ScrapGained == b.ScrapGained
            && a.DoneBefore == b.DoneBefore
            && string.Equals(a.ReportNote, b.ReportNote, StringComparison.Ordinal)
            && SlotItemsEquals(a.DoneItems, b.DoneItems)
            && SlotItemsEquals(a.SkippedFull, b.SkippedFull)
            && a.Reinforce == b.Reinforce
            && NotDoneEquals(a.NotDone, b.NotDone);
    }

    private static bool NotDoneEquals((int Slot, string ItemId, string Why)[] a, (int Slot, string ItemId, string Why)[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static bool SlotItemsEquals((int Slot, string ItemId)[] a, (int Slot, string ItemId)[] b)
    {
        int ac = a?.Length ?? 0, bc = b?.Length ?? 0;
        if (ac != bc) return false;
        for (int i = 0; i < ac; i++)
            if (a[i].Slot != b[i].Slot || !string.Equals(a[i].ItemId, b[i].ItemId, StringComparison.Ordinal)) return false;
        return true;
    }
}

public static class AIMaintenanceFacts
{
    public static MaintenanceResultFact CopyResult(MaintenanceResultFact r) => r == null ? null : new MaintenanceResultFact
    {
        Kind = r.Kind,
        DetailKind = r.DetailKind,
        Text = r.Text ?? "",
        GoalRev = r.GoalRev,
        Unix = r.Unix,
        TimelineSeq = r.TimelineSeq,
        RunId = r.RunId,
        SlotKind = r.SlotKind,
        Lost = r.Lost,
        StationWhere = r.StationWhere ?? "",
        Item = r.Item,
        Confirmed = r.Confirmed,
        LateObserver = r.LateObserver,
        SlotReadable = r.SlotReadable,
        BeforeItem = r.BeforeItem,
        AfterItem = r.AfterItem,
        Materials = MaintenanceResultFact.CopyArray(r.Materials),
        RepairBeforeLevel = r.RepairBeforeLevel,
        StationMissingWhy = r.StationMissingWhy ?? "",
        Reinforce = r.Reinforce,
        Upgraded = r.Upgraded,
        BeforeLevel = r.BeforeLevel,
        AfterLevel = r.AfterLevel,
        OwnTakeDone = r.OwnTakeDone ?? "",
        KeepPut = r.KeepPut,
        InputSlot = r.InputSlot,
        Read = r.Read,
        Gone = r.Gone,
        Exact = r.Exact,
        ScrapBefore = r.ScrapBefore,
        ScrapAfter = r.ScrapAfter,
        ExpectedScrap = r.ExpectedScrap,
        SalvageParts = MaintenanceResultFact.CopyArray(r.SalvageParts),
        NoScrapWhy = r.NoScrapWhy ?? "",
    };

    public static string RenderLostFact(MaintenanceLostFact lost)
    {
        if (lost == null || string.IsNullOrEmpty(lost.LostReason)) return "";
        string what = $"자기 pending 장비 {MaintenanceItemFact.RenderText(lost.Item)}(원래 슬롯 {lost.SourceSlot}, 투입 {(lost.PutConfirmed ? "확인" : "미확인")}, 레벨 변화 {(lost.Upgraded ? "확인" : "미확인")})를 {lost.Where}에서 돌려받을 수 없음: {lost.LostReason}(직접 보고 확인)";
        return what + ". 자기 업그레이드 칸은 이 캐릭터의 칸이라 다른 플레이어가 꺼낼 수 없음; 어디로 갔는지는 확인 못 함";
    }

    public static string RenderSalvageStationGoneFact(string stationWhere, MaintenanceItemFact item)
        => $"분해대 {stationWhere ?? ""}가 자리에서 사라져 넣어 둔 {MaintenanceItemFact.RenderText(item)}을(를) 확인하지 못해 회수 기록을 마침";

    public static string RenderMaterialChanges(MaintenanceMaterialDelta[] materials, bool repairBeforeLevel = false)
    {
        string core = "";
        if (materials != null && materials.Length > 0)
        {
            var parts = new string[materials.Length];
            for (int i = 0; i < materials.Length; i++) parts[i] = MaterialChange(materials[i]);
            core = string.Join(" / ", parts);
        }
        return repairBeforeLevel ? core + "; 레벨 변화를 보기 전에 일반 수리나 강화를 게시해 그 재료 소비가 위 감소에 섞였을 수 있음" : core;
    }
    private static string MaterialChange(MaintenanceMaterialDelta m)
    {
        int bag = Math.Max(0, m.Before - m.After);
        string head = $"{m.ItemId} 가방·파우치 {m.Before}→{m.After}";
        if (m.NearBefore < 0) return $"{head}, 실제 감소 {bag}, 요청 비용 {m.Needed}";
        head += $"·{AIStockScope.NearSmeltLabel} {m.NearBefore}→";
        return m.NearAfter < 0
            ? $"{head}못 읽음, 실제 감소는 가방 {bag}까지 확인, 요청 비용 {m.Needed}"
            : $"{head}{m.NearAfter}, 실제 감소 {bag + Math.Max(0, m.NearBefore - m.NearAfter)}, 요청 비용 {m.Needed}";
    }

    public static string RenderRepairHead(bool confirmed, bool lateObserver, bool reinforce = false)
        => reinforce ? lateObserver
                ? (confirmed ? "게시한 강화의 실제 내구도 변화 확인" : "게시한 강화 요청 소비 확인; target 변화 미확인")
                : (confirmed ? "실제 내구도 변화 확인; 재료 결과는 별도" : "요청 처리 확인, 강화 상태 변화 미확인")
            : lateObserver
            ? (confirmed ? "게시한 일반 수리의 실제 내구도 변화 확인" : "게시한 일반 수리 요청 소비 확인; target 변화 미확인")
            : (confirmed ? "실제 내구도 변화 확인; 재료 결과는 별도" : "요청 처리 확인, 수리 상태 변화 미확인; 재요청 없음");

    public static string RenderRepairBody(MaintenanceResultFact r)
    {
        if (r == null || !r.SlotReadable) return r?.Reinforce == true ? "강화 대상 슬롯 미관측" : "수리 대상 슬롯 미관측";
        return $"장비 {MaintenanceItemFact.RenderText(r.BeforeItem)}→{MaintenanceItemFact.RenderText(r.AfterItem)}, 내구도 변화 {(r.Confirmed ? "확인" : "미확인")}. {RenderMaterialChanges(r.Materials)}";
    }

    public static string RenderUpgradeHead(bool upgraded)
        => upgraded ? "정확한 레벨 변화와 main 가방 회수1 확인" : "업그레이드 안 된 원본 main 회수1 확인; upgrade 성공 아님";

    // Gear left in the own upgrade slot: its name in the report's words, and the words of its take.
    public static string LeftoverName(string itemId, int level) => level > 0 ? $"{itemId}(레벨 {level})" : itemId;
    public static string LeftoverTaken(string name) => $"네 업그레이드 칸에 남아 있던 {name}을(를) 가방으로 꺼냄 확인";

    public static string RenderSalvageBody(MaintenanceResultFact r)
    {
        if (r == null) return "";
        string state = r.Gone ? "에서 사라짐 확인"
            : r.Exact ? "에 넣은 그대로 있음(분해되지 않음)"
            : r.Read ? "에 같은 물건이 있으나 넣은 때와 상태가 다름(직접 확인)"
            : " 미관측";
        string partsStr = "";
        if (r.SalvageParts != null && r.SalvageParts.Length > 0)
        {
            var parts = new string[r.SalvageParts.Length];
            for (int i = 0; i < r.SalvageParts.Length; i++)
            {
                var p = r.SalvageParts[i];
                string expected = p.MinExpected == p.MaxExpected
                    ? $"{p.MinExpected}"
                    : $"{p.MinExpected}~{p.MaxExpected}";
                parts[i] = $"{p.ItemId} {p.Before}→{p.After}(예상 +{expected})";
            }
            partsStr = "; 재료 " + string.Join(", ", parts);
        }
        string noScrap = string.IsNullOrEmpty(r.NoScrapWhy) ? "" : "; " + r.NoScrapWhy;
        return $"분해 대상 {MaintenanceItemFact.RenderText(r.Item)}: 분해대 칸 {r.InputSlot}{state}; ScrapPart 가방·파우치 {r.ScrapBefore}→{r.ScrapAfter}(예상 +{r.ExpectedScrap}){partsStr}{noScrap}";
    }

    public static string RenderResult(MaintenanceResultFact r)
    {
        if (r == null) return "";
        switch (r.DetailKind)
        {
            case MaintenanceResultDetailKind.PendingLost:
                return (r.Lost != null && r.Lost.Auto ? "회수 불가 자기 pending 자동 포기(장비 미회수): " : "회수 불가 자기 pending 포기(장비 미회수): ")
                    + RenderLostFact(r.Lost);
            case MaintenanceResultDetailKind.SalvageStationGone:
                return RenderSalvageStationGoneFact(r.StationWhere, r.Item);
            case MaintenanceResultDetailKind.RepairOutcome:
            {
                string tail = r.LateObserver && !string.IsNullOrEmpty(r.StationMissingWhy)
                    ? ". 시설 현재 관측: " + r.StationMissingWhy + "; 시설 buffer는 읽지 않음"
                    : "";
                return RenderRepairHead(r.Confirmed, r.LateObserver, r.Reinforce) + ". " + RenderRepairBody(r) + tail;
            }
            case MaintenanceResultDetailKind.UpgradeOutcome:
                return RenderUpgradeHead(r.Upgraded) + ". " + RenderMaterialChanges(r.Materials, r.RepairBeforeLevel);
            case MaintenanceResultDetailKind.UpgradeOwnTakeOutcome:
                return r.OwnTakeDone
                    + (r.Upgraded ? $"; 레벨 {r.BeforeLevel}→{r.AfterLevel} 변화는 대장간에서 확인됨" : "; 업그레이드 레벨 변화는 확인 못 함")
                    + ". 이 정비 기록을 마침(회수 완료로 기록)";
            case MaintenanceResultDetailKind.SalvageOutcome:
            {
                string head = r.Confirmed
                    ? "분해 대상 사라짐과 가방의 폐품 조각 증가 확인. "
                    : r.KeepPut
                        ? $"분해 요청은 처리됐으나 물건이 분해대 칸 {r.InputSlot}에 넣은 그대로 남음(분해되지 않음; 완료로 치지 않고 이 목표를 닫음; 같은 목표로 다시 분해하지 않음). 물건은 분해대 가까이에서 프로그램이 자동으로 가방에 되찾음. "
                        : "분해 요청은 처리됐으나 결과 확인이 완전하지 않음(완료로 치지 않고 이 목표를 닫음; 같은 item·slot으로 이어서 분해하지 않음). ";
                return head + RenderSalvageBody(r);
            }
            default:
                return r.Text ?? "";
        }
    }

    public static string FormatSlotItems((int Slot, string ItemId)[] items)
    {
        if (items == null || items.Length == 0) return "";
        var parts = new string[items.Length];
        for (int i = 0; i < items.Length; i++) parts[i] = $"슬롯 {items[i].Slot} {items[i].ItemId}";
        return string.Join(", ", parts);
    }

    // "못 한 것 2개: 슬롯 6 IronAxe(까닭), …" — "" when there is none
    public static string NotDoneWords((int Slot, string ItemId, string Why)[] items)
    {
        if (items.Length == 0) return "";
        var parts = new string[items.Length];
        for (int i = 0; i < items.Length; i++) parts[i] = $"슬롯 {items[i].Slot} {items[i].ItemId}({items[i].Why})";
        return $"못 한 것 {items.Length}개: {string.Join(", ", parts)}";
    }

    // before: what the same step did before it was started again
    public static string DoneCountWords(int now, int before) => before > 0 ? $"이번에 {now}개(이 단계에서 모두 {before + now}개)" : $"{now}개";

    public static string RenderGoalDone(MaintenanceGoalDoneFact f)
    {
        if (f == null || !f.IsDone) return "";
        string note = f.ReportNote ?? "";
        switch (f.Kind)
        {
            case MaintenanceDoneKind.BatchRepairDone when f.Reinforce:
            {
                string left = NotDoneWords(f.NotDone);
                return $"{f.DoneItems.Length}개 강화 완료({FormatSlotItems(f.DoneItems)})" + (left == "" ? "" : ", " + left) + ". " + note;
            }
            case MaintenanceDoneKind.BatchRepairDone:
            {
                string doneWords = f.DoneItems.Length == 0 ? "" : $"{f.DoneItems.Length}개 수리 완료({FormatSlotItems(f.DoneItems)})";
                string skipWords = f.SkippedFull.Length == 0 ? "" : $"이미 최대 내구도 건너뜀({FormatSlotItems(f.SkippedFull)})";
                string tail = skipWords != "" ? ", " + skipWords : "";
                return doneWords + tail + ". " + note;
            }
            case MaintenanceDoneKind.SingleRepairDone:
            {
                string skipWords = f.SkippedFull.Length == 0 ? "" : $"이미 최대 내구도 건너뜀({FormatSlotItems(f.SkippedFull)})";
                string tail = skipWords != "" ? ", " + skipWords : "";
                return "정확 장비 정비 작업1의 실제 결과 확인" + tail + ". " + note;
            }
            case MaintenanceDoneKind.ExplicitRequestDone:
                return "정확 장비 정비 작업1의 실제 결과 확인. " + note;
            case MaintenanceDoneKind.SalvageObservedAfterSkill:
                return "분해 요청 뒤 실제 결과 확인(스킬이 끝난 뒤 관측). " + note;
            case MaintenanceDoneKind.BatchSalvageDone:
            {
                string doneWords = f.DoneItems.Length == 0 ? "일괄 분해 완료" : $"{DoneCountWords(f.DoneItems.Length, f.DoneBefore)} 일괄 분해 완료({FormatSlotItems(f.DoneItems)}), 폐품 +{f.ScrapGained}";
                return string.IsNullOrEmpty(note) ? doneWords : doneWords + ". " + note;
            }
            default:
                return "";
        }
    }

    // Suppresses the trailing result sentence in the upper report when it repeats the same run's retained slot observation.
    public static bool SuppressRetainDuplicate(MaintenanceStateSnapshot m)
    {
        var r = m?.Result;
        if (r == null || r.Kind != MaintenanceResultKind.Retain || r.RunId <= 0) return false;
        MaintenanceSlotFact slot = null;
        switch (r.SlotKind)
        {
            case MaintenanceSlotKind.Pending: slot = m.Pending; break;
            case MaintenanceSlotKind.Repair: slot = m.Repair; break;
            case MaintenanceSlotKind.Salvage: slot = m.Salvage; break;
            default: return false;
        }
        return slot != null
            && slot.RetainRunId == r.RunId
            && string.Equals(slot.Observation, RenderResult(r), StringComparison.Ordinal);
    }
}
