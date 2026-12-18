// Inventory observations as values. The adapter reads the game; these rules never create inventory state.
using System;

public readonly struct InventoryStamp
{
    public readonly int Id, Variation, Aux, State, Version;
    public readonly bool Stackable;
    public InventoryStamp(int id, int variation, int aux, int state, int version, bool stackable)
    { Id = id; Variation = variation; Aux = aux; State = state; Version = version; Stackable = stackable; }
    public int Count => Id == 0 ? 0 : Stackable ? Math.Max(0, State) : 1;
    public bool SameObject(InventoryStamp other) => Id == other.Id && Variation == other.Variation && Aux == other.Aux;
    public bool Exact(InventoryStamp other) => SameObject(other) && State == other.State && Version == other.Version;
}

public sealed class InventorySwapProgress
{
    public readonly InventoryStamp BeforeFrom, BeforeTo;
    public bool Requested { get; private set; }
    public bool Observed { get; private set; }
    public InventorySwapProgress(InventoryStamp from, InventoryStamp to) { BeforeFrom = from; BeforeTo = to; }
    public bool MayRequest(InventoryStamp currentFrom, InventoryStamp currentTo) => !Requested && currentFrom.Exact(BeforeFrom) && currentTo.Exact(BeforeTo);
    public void RequestedOnce() { Requested = true; }
    public bool Observe(InventoryStamp from, InventoryStamp to)
    {
        Observed = Requested && from.Exact(BeforeTo) && to.Exact(BeforeFrom);
        return Observed;
    }
}

public static class AIInventoryRules
{
    // requestedRemaining <= 0 means all available beyond reserve. A stack is a single chosen body operation.
    // 가방상자 실기3 결함 5 (S8c 8b, 2026-11-11): the upper LLM's places name a chest "chest:<ID>@x,y" (brief.md places), the
    // chest ids of the bag report "chest:x,y"; a store / take where is kept in the one form "chest:x,y" (the tile is the chest's
    // identity in the chest memory). Anything else is returned unchanged.
    public static string ChestWhere(string where)
    {
        if (where == null || !where.StartsWith("chest:", StringComparison.Ordinal)) return where;
        int at = where.IndexOf('@');
        string coords = at >= 0 ? where.Substring(at + 1) : where.Substring(6);
        var p = coords.Split(',');
        return p.Length == 2 && int.TryParse(p[0], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int x)
            && int.TryParse(p[1], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int y) ? $"chest:{x},{y}" : where;
    }
    public static int MoveCount(int available, int sourceCount, int requestedRemaining, int keep)
    {
        int movable = Math.Max(0, available - Math.Max(0, keep));
        if (requestedRemaining > 0) movable = Math.Min(movable, requestedRemaining);
        return Math.Min(Math.Max(0, sourceCount), movable);
    }

    // A processed MoveAmount is not a receipt. Both actual sides must agree on the same positive amount.
    public static int ObservedTransfer(InventoryStamp beforeSource, InventoryStamp afterSource, int beforeDestinationCount, int afterDestinationCount, int requested)
    {
        if (requested <= 0 || beforeSource.Id == 0) return 0;
        int remaining = afterSource.Id == 0 ? 0 : beforeSource.SameObject(afterSource) ? afterSource.Count : -1;
        if (remaining < 0) return 0;
        if (!beforeSource.Stackable && afterSource.Id != 0) return 0;
        int removed = beforeSource.Count - remaining;
        int added = afterDestinationCount - beforeDestinationCount;
        return removed > 0 && removed <= requested && removed == added ? removed : 0;
    }

    // HasBeenPickedUp means the move was queued, not consumed. The bound floor's actual decrease must agree with
    // the receiver's actual gain; disappearance/overflow cannot promote an unrelated or differently-sized gain.
    public static int ObservedDelivery(int sourceRemoved, int requested, bool uniqueFloorBound, bool pickupRequestedForRecipient, int floorRemoved, int receiverGain)
    {
        if (requested <= 0 || sourceRemoved != requested || !uniqueFloorBound || !pickupRequestedForRecipient || floorRemoved <= 0 || floorRemoved > requested || receiverGain != floorRemoved) return 0;
        return receiverGain;
    }

    // Allows opening a chest on an errand only when within reach and no dug placed-wall fill is pending.
    public static bool ErrandOpenNow(float dist, float reach, bool fillPending) => !fillPending && dist <= reach;

    public const string InvalidUseCorePhrase = "이 모드의 use로 먹거나 사용할 수 없음";

    public static bool IsInvalidUseDetail(string detail)
        => !string.IsNullOrEmpty(detail) && detail.Contains(InvalidUseCorePhrase);

    // Maps non-usable game object types to plain Korean labels, reusing AIHandCapabilities for gear and tools/weapons.
    public static string NonUsableKindLabel(string objectTypeName, string itemName = "")
    {
        if (AIHandCapabilities.IsGearKind(objectTypeName)) return "착용 장비(equip 대상)";
        if (AIHandCapabilities.Holdable(objectTypeName, itemName ?? "")) return "도구·무기(손에 드는 hold 대상)";
        switch (objectTypeName)
        {
            case "NonUsable": return "일반 재료·교환품";
            case "Valuable": return "가치품(판매·수집용)";
            case "PlaceablePrefab": return "바닥·공간에 놓는 물건(place 대상)";
            case "UniqueCraftingComponent": return "제작 재료";
            default: return "비사용 품목";
        }
    }

    // Explains why an item cannot be used via this mod's use action or automatic eating, without duplicating food lists.
    public static string InvalidUseReason(string itemName, string objectTypeName)
    {
        string name = string.IsNullOrEmpty(itemName) ? "해당 품목" : itemName;
        string kind = NonUsableKindLabel(objectTypeName, name);
        string head = $"{name}: {kind}이라 {InvalidUseCorePhrase}(직접 use뿐 아니라 일반 행동 중 자동 식사로도 먹지 않음).";
        bool foodHint = !AIHandCapabilities.IsGearKind(objectTypeName)
            && !AIHandCapabilities.Holdable(objectTypeName, name)
            && objectTypeName != "PlaceablePrefab";
        return foodHint ? head + " 실제 먹을 수 있는 음식은 배고픔 안내에서 확인." : head;
    }

    public static string TakeForInvalidUseReason(string itemName, string invalidUseWhy)
        => $"뒤의 use {itemName} 단계를 실행할 수 없어 꺼내지 않고 막힘 — {invalidUseWhy}";
}
