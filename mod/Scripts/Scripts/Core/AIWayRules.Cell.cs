public static partial class AIWayRules
{
    public const byte MapUnknown = 0;
    public const byte MapWalk = 1;
    public const byte MapBlocked = 2;

    // Cell is known when currently in view or already present in AITravel's observed tile map.
    public static bool IsCellKnown(bool seen, byte mapped)
        => seen || mapped != MapUnknown;

    // Out-of-view walk check from observed map state and door rules (caller already verified IsCellKnown).
    public static bool OutOfViewWalkAllowed(byte mapped, bool passDoor, bool ownDoor)
        => (passDoor && !ownDoor) || mapped == MapWalk;

    // Delegates to AITunnelSearch.DoorTileCost without duplicating door cost rules.
    public static int DoorCost(bool seen, bool blockedNow, bool doorThere)
        => AITunnelSearch.DoorTileCost(seen, blockedNow, doorThere);

    // Walkable surface cost (rails are walkable ground => cost 1; destruction ban is separate).
    public static int WalkSurfaceCost(bool seen, bool passDoor, bool blockedNow, bool doorThere)
        => passDoor ? DoorCost(seen, blockedNow, doorThere) : (blockedNow ? -1 : 1);

    // Delegates to AIPathBreak.ObjectTileCost, TileDamage, and Cost.
    public static int BreakCost(PathBreak kind, bool known, int hp, int red, int span, int damage, int planDamage, int rootDamage, int breakDamage)
    {
        if (kind == PathBreak.Object)
            return AIPathBreak.ObjectTileCost(known, hp, red, breakDamage, span);
        int d = AIPathBreak.TileDamage(kind, damage, planDamage, rootDamage, breakDamage);
        return AIPathBreak.Cost(known, hp, red, d);
    }
}
