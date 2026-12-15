// AIFarmApproach — when a farm skill walks to its tile and when it holds the aim again before pressing. Unity-free
// (Unity.Mathematics only), checked offline (Tools/core-tests FarmApproachTests, FarmFixTests).
// farmrange 6 (2026-11-14, work/2026-11/2026-11-14-밭일구기멈춤/farmrange-impl-3.md; base-20261114e live run,
// evidence-live14e/seg-k-fw1.log): standing 1.2-1.5 tiles from the tile (the stand tile reached within the walk's 0.45
// tolerance), every tick walked again (off > Reach) and arrived at once (within Reach + 0.3); farmrange 5's "aim again on
// arrival" reset the 0.25 s aim clock on each of those arrivals, so a fill ran 320 s without a press (and the walk's
// LEAK-CHECK line was written every frame). Here:
// - after an arrival on this tile the walk threshold is the arrival's (Reach + Slack): no walk again from where it
//   arrived;
// - the aim is held again only after a walk that moved (the navigator said Moving at least once), once per arrival.
// farmfix A (2026-11-14, base-20261114e2 live run fha, evidence-live14e2/seg-k-fha.log t=1520-1550; farmrange-review-3
// P1·P2): a hit harvest stood at (-80.00,32.41) for the crop (-79,31) — cmax 1.41, inside the tool's arrival 1.5, but
// 1.0 to the side — and swung 26 times without a hit (28 s until NOPROGRESS and the upper changed the goal):
// - P2, a hit (Attacking) only: the swing's box lies along the facing (EquipmentSlot.GetSizeOfHitCollider /
//   GetCenterOfHitCollider: base size 1 wide, base + extra reach long, from the body), so the crop must be ahead —
//   HitSide 0.5 to the side (half the base width) — and within HitAlong 1.3 along (the mod's swing distance,
//   HitOnceSkill.Reach / AICombatScript.SwingReach; the live run hit (-80,31) 1.41 straight ahead with a WoodSword).
//   The walk goes to a side neighbour (StandOffsets), within HitTolerance, so an arrival is inside both.
// - P1, every act: NoChangeCap presses in a row that changed nothing (no target done, nothing in the press's area or
//   the hit crop's health) give the tile up (the skill goes on to the next tile; before, it pressed every 0.7 s until
//   something else stopped it).
// The game hits the ONE object of the swing box nearest the swing's point (PlayerController.CalculateTargetHitPosition
// 5667-5688, FigureOutWhichObjectToDamage 5865); the mod aims (wasAiming, aimDirection = the unit direction to the tile),
// so the point is 0.95 from the body toward the tile. A body on the target tile or within 0.5 of it would hit the crop
// ahead of it instead (an unripe one is destroyed): a hit needs the crop at least HitMin ahead. A hit may stand on a
// tile with a crop (crop tiles are walkable): within InHit the target is nearer the point than the crop under the body
// (at least about 0.1 nearer, along <= HitAlong, side <= HitSide + HitSlack); so the slack after an arrival is not given to
// the far bound (at along 1.4, side 0.5 the crop under the body is the nearer one).
using Unity.Mathematics;

public sealed class AIFarmApproach
{
    public const float Reach = 1.2f, Slack = 0.3f;
    public const float HitAlong = 1.3f, HitSide = 0.5f, HitSlack = 0.1f, HitTolerance = 0.25f, HitMin = 0.7f;
    public const int NoChangeCap = 6;
    public bool Reached { get; private set; }
    public bool Walked { get; private set; }
    public int NoChange { get; private set; }

    public void NewTile() { Reached = false; Walked = false; NoChange = 0; }
    // the tile is out of reach: walk (before an arrival Reach, after it Reach + Slack)
    public bool NeedWalk(float off) => off > (Reached ? Reach + Slack : Reach);
    // off = |tile - body| per axis; a hit (attack) needs the crop ahead (InHit), a tool the cmax rule above
    public bool NeedWalk(float2 off, bool hit) => hit ? !InHit(off, Reached) : NeedWalk(math.cmax(math.abs(off)));
    public void Moving() { Walked = true; }
    // the walk ended (or the body came within reach while walking): close enough? reAim = it moved on the way
    public bool Arrive(float off, out bool reAim)
    {
        reAim = Walked; Walked = false;
        if (off > Reach + Slack) return false;
        Reached = true;
        return true;
    }
    public bool Arrive(float2 off, bool hit, out bool reAim)
    {
        if (!hit) return Arrive(math.cmax(math.abs(off)), out reAim);
        reAim = Walked; Walked = false;
        if (!InHit(off, false)) return false;
        Reached = true;
        return true;
    }
    // a swing from this offset reaches the crop: ahead (side <= HitSide), near (along <= HitAlong) and not too near
    // (along >= HitMin); after an arrival HitSlack more to the side and nearer, so a body that settled a little does not
    // walk again — not farther (past HitAlong the crop under the body can be the nearer one, see the head)
    public static bool InHit(float2 off, bool reached)
    {
        var a = math.abs(off); float s = reached ? HitSlack : 0f;
        return math.cmax(a) <= HitAlong && math.cmax(a) >= HitMin - s && math.cmin(a) <= HitSide + s;
    }
    // the neighbours of the tile a walk may stand on: all 8 for a tool, the 4 side ones for a hit (a diagonal one has the
    // crop 1.0 to the side of the swing)
    public static bool StandOk(int dx, int dy, bool hit) => (dx != 0 || dy != 0) && math.abs(dx) <= 1 && math.abs(dy) <= 1 && (!hit || dx == 0 || dy == 0);
    // a press's wait ended without the target done: changed = the press's area or the hit crop changed. True = give the
    // tile up (NoChangeCap presses in a row changed nothing).
    public bool GiveUp(bool changed)
    {
        NoChange = changed ? 0 : NoChange + 1;
        return NoChange >= NoChangeCap;
    }
}
