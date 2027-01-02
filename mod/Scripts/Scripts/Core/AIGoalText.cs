// Goal display only; the execution contract lives with each feature. GoalRefFact: the goal's values a display reads, taken at one
// moment (AIGoal.Ref); AIGoalText draws the words from them, so a goal named in an event says what it was then.
public sealed class GoalRefFact
{
    public readonly GoalKind kind;
    public readonly string item;     // the item's id as the goal had it ("None" for no item)
    public readonly bool hasItem;    // false: the goal had no item (ObjectID.None)
    public readonly string itemName;
    public readonly int count, maxCount, maxOrder, keep, slot;
    private readonly int[] _slots;
    public int[] slots => AIMaintenanceScript.CopySlots(_slots);
    public readonly bool all;
    public readonly string where, mode, second, from, gearSet;
    public readonly bool groundVisit;

    public GoalRefFact(GoalKind kind, string item, bool hasItem, string itemName, int count, int maxCount, int maxOrder, int keep, int slot,
        int[] slots, bool all, string where, string mode, string second, bool groundVisit, string from = null, string gearSet = null)
    {
        this.kind = kind; this.item = item ?? ""; this.hasItem = hasItem; this.itemName = itemName ?? "";
        this.count = count; this.maxCount = maxCount; this.maxOrder = maxOrder; this.keep = keep; this.slot = slot;
        _slots = AIMaintenanceScript.CopySlots(slots); this.all = all;
        this.where = where; this.mode = mode; this.second = second; this.groundVisit = groundVisit; this.from = from ?? ""; this.gearSet = gearSet ?? "";
    }
    public string Text => AIGoalText.Format(this);
}

public static class AIGoalText
{
    public static string Format(GoalRefFact g) => BaseFormat(g) + ((g.kind == GoalKind.Farm || g.kind == GoalKind.Cook || g.kind == GoalKind.Craft) ? Selectors(g) : "");
    private static string Selectors(GoalRefFact g) => (string.IsNullOrEmpty(g.mode) ? "" : " · mode=" + g.mode) + ((g.kind == GoalKind.Farm || g.kind == GoalKind.Cook) && g.hasItem ? " · item=" + g.item : "") + (string.IsNullOrEmpty(g.second) ? "" : " · second=" + g.second) + (string.IsNullOrEmpty(g.where) ? "" : " · where=" + g.where) + ((g.kind == GoalKind.Farm || g.kind == GoalKind.Cook) && g.count > 0 ? " · count=" + g.count : "");
    private static string BaseFormat(GoalRefFact g) => g.kind == GoalKind.Smelt ? SmeltText(g) : g.kind == GoalKind.Maintenance ? MaintenanceText(g)
        : g.kind == GoalKind.Sleep ? "침대에서 자기" : g.kind == GoalKind.Use ? $"{g.item} 사용 {System.Math.Max(1, g.count)}회" + (g.slot >= 0 ? $" · 슬롯 {g.slot}" : "")
        : AIChestPointRules.IsVerb(g.kind) ? AIChestPointRules.GoalText(g.kind, g.where)
        : AIGoalKinds.IsInventory(g.kind) ? InventoryText(g) : g.kind == GoalKind.Goto ? $"{g.where}(으)로 가기"
        : g.kind == GoalKind.Grave && g.groundVisit ? $"바닥에 남은 내 물건 줍기{(string.IsNullOrEmpty(g.where) ? "" : $" — {g.where}")}(그 칸에 가서 서서 자동 줍기를 기다림; 다 주웠거나 더 들어오지 않으면 끝 — 남은 것은 lost_on_down의 missing)"   // 확인실기 9377b6a7
        : g.kind == GoalKind.Grave ? $"내 무덤 열기{(string.IsNullOrEmpty(g.where) ? "" : $" — {g.where}")}(가서 휘둘러 맞힘; 잃은 물건이 다 돌아오거나 더 들어오지 않으면 끝 — 못 들어온 것은 lost_on_down의 missing)"   // 실기 D9
        : g.kind == GoalKind.Place ? $"{g.item}을(를) {g.where}에 놓기{(g.count > 1 ? $" {g.count}개" : "")}"
        : g.kind == GoalKind.Pickup ? $"바닥 내용물 줍기({g.where})"
        : g.kind == GoalKind.ClearFloor ? (g.hasItem ? $"바닥 청소({g.itemName}, {g.where})" : $"바닥 청소({g.where})")
        : g.kind == GoalKind.Craft ? $"{g.itemName}({g.item}) {g.count}개 만들기" : g.kind == GoalKind.Gather ? $"{g.itemName}({g.item}) {g.count}개 모으기" + (g.maxCount >= 0 ? $" · 명시 확보 상한 {g.maxCount}개(원부탁#{g.maxOrder})" : "")
        : g.kind == GoalKind.Explore ? (g.mode == "dig" ? "채굴 탐험" : "탐험") + FarExploreRules.GoalNote(g.where) : g.kind == GoalKind.Follow ? (string.IsNullOrEmpty(g.where) ? "호스트 따라가기" : $"{g.where} 따라가기")
        : g.kind == GoalKind.Store ? (!g.hasItem ? "기지 상자에 보관" : $"기지 상자에 {g.item} 보관") + (g.count > 0 ? $" {g.count}개" : "") + (g.keep >= 0 ? $"(가방에 {g.keep}개 남김)" : "") + (string.IsNullOrEmpty(g.where) ? "" : " " + g.where) : g.kind == GoalKind.Home ? "기지로 돌아가기"
        : g.kind == GoalKind.Farm ? "밭 가꾸기(일구기·심기·물 주기·거두기)" : g.kind == GoalKind.Cook ? "요리하기(솥에 재료 넣기·다 된 요리 꺼내기)"
        : g.kind == GoalKind.Hunt ? HuntText(g)
        : "없음";

    private static string HuntText(GoalRefFact g)
    {
        string who = g.hasItem ? g.item : "보스";
        return string.IsNullOrEmpty(g.where) ? $"보스 사냥 {who}" : $"보스 사냥 {who} ({g.where})";
    }

    private static string MaintenanceText(GoalRefFact g)
    {
        var slots = g.slots;
        string head = slots != null && slots.Length > 0
            ? $"장비 정비 {g.mode} {slots.Length}개 · slots={string.Join(",", slots)}"
            : g.mode == "salvage" && g.from == "unused"
            ? $"장비 정비 {g.mode} 안 씀 장비 {(g.count > 0 ? g.count + "개" : "전부")}"
            : g.mode == "salvage" && slots != null
            ? $"장비 정비 {g.mode} · 가방에 남은 대상 없음"
            : g.all
            ? $"장비 정비 {g.mode} 전체"
            : $"장비 정비 {g.mode} 1회";
        return head + (!g.hasItem ? "" : $" · item={g.item}") + (g.slot < 0 ? "" : $" · slot={g.slot}") + (string.IsNullOrEmpty(g.where) ? "" : $" · where={g.where}");
    }

    // 2026-11-08 자동 가공 (AISmelt)
    private static string SmeltText(GoalRefFact g) => g.mode == "put"
        ? $"자동 가공 넣기 — {g.where}에 {g.item} {g.count}개분 재료 넣기(가공은 시설이 함; 꺼내기는 따로)"
        : $"자동 가공 꺼내기 — {g.where}에서 {(!g.hasItem ? "결과물" : g.item)} {(g.count > 0 ? g.count + "개" : "나온 것과 가공 중인 것 전부")} 꺼내기(기지 공용; 덜 됐으면 곁에서 기다림)";

    private static string InventoryText(GoalRefFact g)
    {
        if (g.gearSet != "" && !g.hasItem) return $"세팅 {g.gearSet}으로 갈아입기";
        string verb = g.kind == GoalKind.Equip ? "착용·교체" /* 가방상자 실기3 결함 8: the bag menu operation words */ : g.kind == GoalKind.Unequip ? "착용 해제" : g.kind == GoalKind.Hold ? "손에 들기"
            : g.kind == GoalKind.Take ? "상자에서 꺼내기" : g.kind == GoalKind.Drop ? "바닥에 내려놓기" : "건네기";
        return verb + (!g.hasItem ? "" : $" {g.item}") + (g.count > 0 ? $" {g.count}개" : "") + (g.gearSet == "" ? "" : " · 세팅 " + g.gearSet)
            + (string.IsNullOrEmpty(g.where) ? "" : " · " + g.where) + (g.slot >= 0 ? $" · 물품 칸 {g.slot}" : "");
    }
}
