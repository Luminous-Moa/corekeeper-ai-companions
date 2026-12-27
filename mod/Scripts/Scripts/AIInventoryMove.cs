using Unity.Entities;
using Unity.Mathematics;

public sealed class AIInventoryMove
{
    public string mode, key, normalizedKey, label;
    public Entity fromEntity, toEntity;
    public int from = -1, to = -1, count = 1;
    public ContainedObjectsBuffer beforeFrom, beforeTo;
    public AIGoal goal;
    public string destination = "";
    public Entity chest, recipient;
    public string recipientName = "";
    public MaintenanceRequest maintenance; // exact normal forge transfer; never a chest permission override
    public bool swap;        // 2026-11-08: the whole slot is exchanged with Create.Swap (also across player/chest)
    internal const string Store = "store", Take = "take", Move = "move", ForgePut = "maintenance_put", ForgeTake = "maintenance_take";
    internal bool IsForgeTransfer => mode == ForgePut || mode == ForgeTake;
    internal bool IsChestTransfer => mode == Store || mode == Take;
    internal bool IsBagAmountMove => !swap && (IsChestTransfer || mode == Move);
    internal bool IsAmountMove => IsForgeTransfer || IsBagAmountMove;
    internal bool ReceivesInBag => mode == Take || mode == ForgeTake;
    internal bool IsFloorMove => mode == "drop" || mode == "give";
    internal bool UsesSingleSlotQuantity => swap || mode == "equip" || mode == "unequip" || mode == "hold" || mode == "use";
    public int preset = -1;  // equip: the equipment preset it goes into; -1: the worn gear
    // 상자 트리 재설계 (2026-11-10): a chest errand (mode errand_take / errand_store / errand_look / errand_sort /
    // errand_stack) names the remembered chest; the AI walks there, opens it, compares the memory, does the work, closes it
    public int2 errandTile;
    public ObjectID errandChest = ObjectID.None, errandItem = ObjectID.None;
    public int errandVariation = -1, errandRemembered = -1;
    public bool errandExactSlot;
    public int errandSlot = -1, errandDur = -1;   // 안 쓰는 물건 정리 X7b (design 5-2): a take of one marked chest slot (relative to the chest's start) and its durability (-1: by name, as before)
    public bool unconfirmedNamed;                 // true when a direct-named take opened an unconfirmed chest and may clamp down to available count
    public bool silentFailure;                    // background base-plan chest take: failures never overwrite active goal errands or upper recent_failures
    public bool salvageTake;                      // batch salvage from:"unused": exact-slot recheck, its gear record stays 안씀, non-hotbar dest, record receipt
    public int salvageGoalRev;
    public InventoryStamp salvageStamp;

    // Builds the Unity-free classification input from this confirmed inventory move.
    internal InventoryMoveSlotInfo ToSlotInfo(Entity player, bool beforeFromHasDurability, bool beforeToHasDurability)
        => new InventoryMoveSlotInfo
        {
            IsFloorMove = IsFloorMove,
            IsBagAmountMove = IsBagAmountMove,
            UsesSingleSlotQuantity = UsesSingleSlotQuantity,
            FromIsPlayer = fromEntity == player,
            ToIsPlayer = toEntity == player,
            SameEntity = fromEntity == toEntity,
            FromSlot = from,
            ToSlot = to,
            BeforeFromId = beforeFrom.objectID == ObjectID.None ? "" : beforeFrom.objectID.ToString(),
            BeforeFromVariation = beforeFrom.variation,
            BeforeFromAmount = beforeFrom.amount,
            BeforeFromHasDurability = beforeFrom.objectID != ObjectID.None && beforeFromHasDurability,
            BeforeToId = beforeTo.objectID == ObjectID.None ? "" : beforeTo.objectID.ToString(),
            BeforeToVariation = beforeTo.variation,
            BeforeToAmount = beforeTo.amount,
            BeforeToHasDurability = beforeTo.objectID != ObjectID.None && beforeToHasDurability,
        };

    // InventoryUtility.TryMove keeps the destination's variationUpdateCount, copying ID/variation/aux and adding
    // the complete non-stackable object's amount. This is the normal game transition, not source struct copying.
    internal bool MatchesEquipmentReceipt(ContainedObjectsBuffer observed)
    {
        if (beforeTo.objectID != ObjectID.None || AIInventory.Info(beforeFrom)?.isStackable != false) return false;
        var expected = beforeTo; var data = expected.objectData;
        data.objectID = beforeFrom.objectID; data.variation = beforeFrom.variation; data.amount += beforeFrom.amount;
        expected.objectData = data; expected.auxDataIndex = beforeFrom.auxDataIndex;
        return observed.EqualsExact(expected);
    }

    // The running skill checks the destination's durability too. A maintenance observer
    // first counts one matching identity, then applies its own exact receipt/upgrade checks.
    internal int ObservedAmount(World world, bool pendingMaintenance = false, bool settled = false, bool sharedSource = false, bool sharedDestination = false)
    {
        if (!AIInventory.Read(world, fromEntity, from, out var source) || !AIInventory.Read(world, toEntity, to, out var destination)) return 0;
        int Units(ContainedObjectsBuffer slot)
        {
            if (!AIInventory.Identity(slot, beforeFrom)) return 0;
            if (!pendingMaintenance && AIInventory.Info(beforeFrom)?.isStackable != true && slot.amount != beforeFrom.amount) return 0;
            return AIInventory.Quantity(slot);
        }
        int requested = pendingMaintenance ? 1 : count;
        return settled
            ? AIInventoryRules.ObservedTransferSettled(AIInventory.Stamp(beforeFrom), AIInventory.Stamp(source), Units(beforeTo), Units(destination), requested, sharedSource, sharedDestination)
            : AIInventoryRules.ObservedTransfer(AIInventory.Stamp(beforeFrom), AIInventory.Stamp(source), Units(beforeTo), Units(destination), requested);
    }
}
