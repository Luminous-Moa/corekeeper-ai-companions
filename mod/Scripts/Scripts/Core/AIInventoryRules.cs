// Inventory observations as values. The adapter reads the game; these rules never create inventory state.
using System;
using System.Collections.Generic;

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

// One member's bag at the last two looks, one entry per slot, and where the pieces that changed slots between them went.
public sealed class SlotLook
{
    public int Turn;   // up by one at each look that saw a change
    public InventoryStamp[] Was, Now;
    public readonly Dictionary<int, int> To = new Dictionary<int, int>();   // old slot -> new slot, this turn only
    public SlotPin Returned; public int ReturnedTo;   // AIInventory.PinReturned, while it runs: the pin of a piece taken back into the bag, and its slot
    // A piece moved when its slot changed and exactly it stands in another slot that changed (the nearest one). mine: the slots a piece may move to
    public void FindMoves(Func<int, bool> mine)
    {
        for (int i = 0; i < Was.Length; i++)
        {
            if (Was[i].Id == 0 || Was[i].Exact(Now[i])) continue;
            int best = -1;
            for (int j = 0; j < Now.Length; j++)
                if (j != i && Now[j].Id != 0 && Now[j].Exact(Was[i]) && !Now[j].Exact(Was[j]) && !To.ContainsValue(j)
                    && (best < 0 || Math.Abs(j - i) < Math.Abs(best - i)) && mine(j)) best = j;
            if (best >= 0) To[i] = best;
        }
    }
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

public sealed class InventoryDropProgress
{
    public const float DropConfirmTimeoutSeconds = 6f;
    private readonly object _step;
    private readonly int _requested;
    private int _pending, _before, _floor, _unbound;
    private float _sentAt;
    private string _unknown;
    private readonly Dictionary<string, int> _pickups = new Dictionary<string, int>();
    public int Confirmed { get; private set; }
    public bool Pending => _pending > 0;
    public bool Unconfirmed => _unknown != null;
    public bool Complete => Confirmed == _requested;
    public InventoryDropProgress(object step, int requested) { _step = step; _requested = requested; }
    public bool Owns(object step) => ReferenceEquals(_step, step);
    public bool CanSend(int amount) => !Pending && !Unconfirmed && amount > 0 && amount <= _requested - Confirmed;
    public void Sent(int amount, int before, float now)
    {
        _pending = amount;
        _before = before;
        _sentAt = now;
    }
    public void Observe(int current, float now, bool floor, string target, bool pickupRequested)
    {
        if (!Pending) return;
        if (current >= 0 && _before - current == _pending)
        {
            Confirmed += _pending;
            Record(floor, target, pickupRequested);
        }
        else if (now - _sentAt >= DropConfirmTimeoutSeconds) Interrupt(floor, target, pickupRequested, $"{(int)DropConfirmTimeoutSeconds}초 내 감소 미확인");
    }
    public void Interrupt(bool floor, string target, bool pickupRequested, string why = "확인 전 중단")
    {
        if (!Pending) return;
        _unknown = why;
        Record(floor, target, pickupRequested);
    }
    private void Record(bool floor, string target, bool pickupRequested)
    {
        if (!floor) _unbound += _pending;
        else
        {
            _floor += _pending;
            if (!string.IsNullOrEmpty(target))
            {
                string key = target + (pickupRequested ? " 습득 요청 관측" : " 습득 시도 관측");
                _pickups.TryGetValue(key, out int n);
                _pickups[key] = n + _pending;
            }
        }
        _pending = 0;
    }
    public string Summary()
    {
        string text = $"내려놓기 관측 · 요청 {_requested}개, 인벤토리 감소 확인 {Confirmed}개";
        if (Unconfirmed) text += $" ({_unknown}, 재전송 없음)";
        if (_floor > 0) text += $", 바닥 생성 관측 {_floor}개";
        if (_unbound > 0) text += $", 바닥 귀속 미확인 {_unbound}개";
        foreach (var pair in _pickups) text += $", {pair.Key} {pair.Value}개";
        return text;
    }
}

public enum RecallPhase { Casting, Entered, Waiting, Arrived, Cancelled, Incomplete }

public static class AIInventoryRules
{
    public static int UseAttempts(bool singleAttempt, int remaining, int quantity)
        => singleAttempt ? 1 : Math.Min(remaining, Math.Max(1, quantity));

    public static bool UseGoalMet(bool recall, int count, int confirmed)
        => confirmed >= (recall ? 1 : Math.Max(1, count));

    public static RecallPhase? RecallCut(bool arrived, bool consumed, bool sent, int before, int current)
    {
        if (arrived) return RecallPhase.Arrived;
        if (consumed) return RecallPhase.Incomplete;
        if (!sent || before < 0 || current < 0) return null;
        return current >= before ? RecallPhase.Cancelled : RecallPhase.Incomplete;
    }

    public static RecallPhase RecallStep(bool entered, bool consumed, bool casting, bool castSeen,
        bool teleporting, bool alive, float elapsed, float coreDistance)
    {
        if (entered)
        {
            if (!alive || elapsed >= 12f) return RecallPhase.Incomplete;
            if (teleporting) return RecallPhase.Waiting;
            return coreDistance <= 6f ? RecallPhase.Arrived : RecallPhase.Incomplete;
        }
        if (consumed && teleporting) return RecallPhase.Entered;
        if (elapsed >= 12f || castSeen && !casting && !teleporting && !consumed)
            return consumed ? RecallPhase.Incomplete : RecallPhase.Cancelled;
        return RecallPhase.Casting;
    }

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

    // Allows settled chest transfers where another member concurrently withdrew from the same source slot or deposited into the same destination slot.
    public static int ObservedTransferSettled(InventoryStamp beforeSource, InventoryStamp afterSource, int beforeDestinationCount, int afterDestinationCount, int requested, bool sharedSource, bool sharedDestination)
    {
        int exact = ObservedTransfer(beforeSource, afterSource, beforeDestinationCount, afterDestinationCount, requested);
        if (exact > 0) return exact;
        if (requested <= 0 || beforeSource.Id == 0) return 0;
        int remaining = afterSource.Id == 0 ? 0 : beforeSource.SameObject(afterSource) ? afterSource.Count : -1;
        if (remaining < 0) return 0;
        if (!beforeSource.Stackable && afterSource.Id != 0) return 0;
        int removed = beforeSource.Count - remaining;
        int added = afterDestinationCount - beforeDestinationCount;
        if (sharedSource && added > 0 && added <= requested && removed >= added) return added;
        if (sharedDestination && removed > 0 && removed <= requested && added >= removed) return removed;
        return 0;
    }

    // A use first tries the source, then empty slots, then unprotected targets.
    public static int UseHotbarRank(bool sameSlot, bool destEmpty, bool destIsGearOrTool, bool destIsHotbarPinned = false)
        => sameSlot ? 0 : destEmpty ? 1 : (destIsHotbarPinned ? 4 : 2) + (destIsGearOrTool ? 1 : 0);

    public const float AutoBagSortNoChangeSettleSeconds = 0.2f;

    // True when a settled auto bag sort produced no slot change for at least the settle window.
    public static bool AutoBagSortSettledNoChange(bool autoBagSort, bool settled, float settleElapsed, bool unchanged)
        => autoBagSort && settled && unchanged && settleElapsed >= AutoBagSortNoChangeSettleSeconds;

    // HasBeenPickedUp means the move was queued, not consumed. The bound floor's actual decrease must agree with
    // the receiver's actual gain; disappearance/overflow cannot promote an unrelated or differently-sized gain.
    public static int ObservedDelivery(int sourceRemoved, int requested, bool uniqueFloorBound, bool pickupRequestedForRecipient, int floorRemoved, int receiverGain)
    {
        if (requested <= 0 || sourceRemoved != requested || !uniqueFloorBound || !pickupRequestedForRecipient || floorRemoved <= 0 || floorRemoved > requested || receiverGain != floorRemoved) return 0;
        return receiverGain;
    }

    // Third-party AI intercept requires queued pickup receipt, actual floor decrease, and positive taker bag gain.
    public static int ObservedOtherIntercept(bool otherPickupReceipt, int floorRemoved, int otherGain, int requested)
    {
        if (requested <= 0 || !otherPickupReceipt || floorRemoved <= 0 || floorRemoved > requested || otherGain <= 0) return 0;
        return Math.Min(floorRemoved, otherGain);
    }

    // Allows opening a chest on an errand only when within reach and no dug placed-wall fill is pending.
    public static bool ErrandOpenNow(float dist, float reach, bool fillPending) => !fillPending && dist <= reach;

    public const string InvalidUseCorePhrase = "이 모드의 use로 먹거나 사용할 수 없음";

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
