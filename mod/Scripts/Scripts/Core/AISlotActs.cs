// AISlotActs — the kinds of a player's slots, and which kinds each act takes. No game API: AIInventory.Slots.cs reads the slots.
public enum SlotKind
{
    Hotbar,
    Bag,         // the main bag past the hotbar
    Pouch,       // inside a worn pouch
    Worn,        // the active preset's head, chest, legs, necklace, rings and offhand
    SetSlot,     // the same parts of a preset that is not worn
    Pack,        // the worn bag and lantern, shared by every preset
    PouchGear,   // the slots the pouches are worn in
    Pet,
    Vanity,
    Upgrade,     // the forge UI's one slot
    Other,       // the cursor, a slot not opened
}

public enum SlotAct
{
    FromBag,      // taking a thing out of the bag: store, give, drop, move, use, hold, wear, salvage
    Wear,         // putting on and taking off; the worn list of a report
    WearSet,      // putting a thing into a named preset
    Own,          // repair, reinforce, the upgrade's put; following a piece whose slot changed
    OnBody,       // what is on the body and not in the bag: goal counts, slot names, damage
    ArmorAlert,   // the wear alert of armor
    Ledger,       // the gear ledger
    Single,       // a slot that is its own range, with one kind of item and no lock
    Whole,        // a loop over the whole slot buffer
}

public static class AISlotActs
{
    private const int Carried = 1 << (int)SlotKind.Hotbar | 1 << (int)SlotKind.Bag | 1 << (int)SlotKind.Pouch;
    private const int Extra = 1 << (int)SlotKind.Pack | 1 << (int)SlotKind.PouchGear | 1 << (int)SlotKind.Pet | 1 << (int)SlotKind.Vanity;
    private const int Worn = 1 << (int)SlotKind.Worn, SetSlot = 1 << (int)SlotKind.SetSlot, Upgrade = 1 << (int)SlotKind.Upgrade;

    // part: the gear slot's name ("head", "ring1", …); only ArmorAlert asks for it
    public static bool Takes(SlotAct act, SlotKind kind, string part = "")
        => (KindsOf(act) & 1 << (int)kind) != 0 && (act != SlotAct.ArmorAlert || part == "head" || part == "chest" || part == "legs");

    private static int KindsOf(SlotAct act)
    {
        switch (act)
        {
            case SlotAct.FromBag: return Carried;
            case SlotAct.Wear: return Worn | Extra;
            case SlotAct.WearSet: return Worn | SetSlot;
            case SlotAct.Own: return Carried | Worn | SetSlot | Extra;
            case SlotAct.OnBody: return Worn | SetSlot | Extra;
            case SlotAct.ArmorAlert: return Worn | SetSlot;
            case SlotAct.Ledger: return 1 << (int)SlotKind.Hotbar | 1 << (int)SlotKind.Bag | Worn | SetSlot | 1 << (int)SlotKind.Pack;
            case SlotAct.Single: return Worn | SetSlot | Extra | Upgrade;
            case SlotAct.Whole: return ~SetSlot;
            default: return 0;
        }
    }
}
