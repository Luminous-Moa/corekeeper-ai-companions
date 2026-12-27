// Inventory plan shape only. World checks, concrete slots and actual transfer results belong to AIInventory.
public static class AIInventoryGoalForm
{
    public static bool NoItem(string item) => string.IsNullOrEmpty(item) || item == "null" || item == "none";

    public static bool IsTidy(PlanStep step)
        => step != null && step.Do == "store" && NoItem(step.Item)
            && step.Count == -1 && step.Keep == -1 && step.Slot == -1
            && (string.IsNullOrEmpty(step.Where) || step.Where == AIBasePick.Main || step.Where == AIWorldBaseSet.MainId);

    public static int CountFor(GoalKind kind, int count) => count < 0 && AIGoalKinds.IsInventory(kind) ? 1 : count < 0 && kind == GoalKind.Store ? 0 : count;

    public static string Check(PlanStep s)
    {
        if (!AIGoalKinds.TryWire(s.Do, out var kind) || (!AIGoalKinds.IsInventory(kind) && kind != GoalKind.Store)) return "가방·장비 목표가 아님";
        if (kind == GoalKind.Use) return UseForm(s);
        bool hasItem = !NoItem(s.Item);
        if (kind != GoalKind.Unequip && kind != GoalKind.Store && !hasItem && s.GearSet == null) return "품목을 지정해야 함";
        if (kind == GoalKind.Unequip && !hasItem && string.IsNullOrEmpty(s.Where) && s.Slot < 0) return "벗을 품목이나 착용 슬롯을 지정해야 함";
        if (s.Keep < -1 || s.Keep > int.MaxValue || s.Slot < -1 || s.Slot > int.MaxValue) return "keep/slot 범위 밖";
        if (s.Keep >= 0 && kind != GoalKind.Store) return "keep은 보관 목표에서만 사용";
        if (s.Count < -1 || s.Count > int.MaxValue) return "개수 범위 밖";
        if ((kind == GoalKind.Take || kind == GoalKind.Drop || kind == GoalKind.Give) && s.Count == 0) return "옮길 개수는 1 이상";
        if ((kind == GoalKind.Equip || kind == GoalKind.Unequip || kind == GoalKind.Hold) && s.Count != -1 && s.Count != 1) return "장비 선택은 한 번에 한 개";
        if (kind == GoalKind.Give && string.IsNullOrEmpty(s.Where)) return "수령자를 where에 지정해야 함";
        return null;
    }

    // the gear set a step of any kind names: an equip with an item puts it into that set, with none it wears the set
    public static string GearSetForm(PlanStep s)
    {
        if (s.GearSet == null && !s.GearSetInvalid) return null;
        if (s.Do != AIGoalKinds.Of(GoalKind.Equip).WireName) return "set은 equip에서만 사용";
        if (s.GearSetInvalid) return "set은 세팅 이름이어야 함";
        return NoItem(s.Item) && (!string.IsNullOrEmpty(s.Where) || s.Slot >= 0) ? "세팅으로 갈아입기는 set만 받음" : null;
    }

    public static string EquipTypeMismatch(string item)
        => $"'{item}'은(는) 착용 장비 칸에 장착할 수 없음 — 도구·무기는 equip이 아니라 hold(손에 들기)를 써야 함";

    public const string UseFormError = "사용은 품목과 선택 슬롯·양의 정수 개수만";
    public const string UseCountError = "use count는 생략하거나 1 이상의 정수여야 함";
    // use: an item (a name; InvalidSelector is a non-string), an optional slot of 0 or more, a count left out or >= 1; nothing else
    private static string UseForm(PlanStep s)
    {
        string item = AILifeGoalForm.Text(s.Item);
        if (item == null || item == AILifeGoalForm.InvalidSelector) return UseFormError;
        if (s.Count != -1 && s.Count < 1) return UseCountError;
        if (s.Slot < -1) return UseFormError;
        if (s.Keep != -1 || AILifeGoalForm.Text(s.Where) != null) return UseFormError;
        if (s.Slots != null || s.AllGiven || s.SlotsInvalid || s.AllInvalid) return UseFormError;
        return null;
    }
}
