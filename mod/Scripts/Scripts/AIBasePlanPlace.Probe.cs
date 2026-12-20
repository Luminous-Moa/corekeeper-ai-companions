using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIBasePlanPlace
{
    internal struct PlanSlotProbeResult
    {
        public bool Handled;
        public bool WalkBack;
        public bool ConfirmedImpossible;
        public bool Waiting;
        public bool CanActNow;
        public int RouteSteps;
        public bool HasTarget;
        public int X;
        public int Y;
        public string TargetKey;
        public string RouteWhy;
    }

    // Read-only probe of base-design slot placement: evaluates reach, walk-only route, wait, or confirmed impossibility
    // without mutating holds, left-outs, deferrals, or script notes.
    internal static PlanSlotProbeResult ProbePlanSlot(World server, Entity player, ObjectID item, int2? at = null, string onlyId = null, float reachR = 0f, string stickyTargetKey = "")
    {
        var r = new PlanSlotProbeResult { RouteSteps = -1 };
        if (!AIBasePlan.On || !BaseItem(server, item)) return r;
        string member = Me;
        try
        {
            int carried = AIBasePlan.Carried(member, item.ToString());
            if (carried > 0)
            {
                AIBody.InventoryCounts(server, player).TryGetValue(item, out int inBag);
                if (inBag <= carried) { r.Handled = true; r.ConfirmedImpossible = true; return r; }
            }
            else if (AIBasePlan.MovingNow(item.ToString(), member))
            {
                r.Handled = true; r.Waiting = true; return r;
            }
            float3 me = AIBody.Pos(server, player);
            int2 mine = AIBody.TileOf(me);
            long now = NowMs;
            var slots = AIBasePlan.PlanSlots(out bool pending, out _);
            int2 size = AIPlaceSpot.SizeOf(item);
            string heldId = _holds.HeldBy(member, now);
            bool holdsFree = AIBasePlanSlots.HoldsFree(slots, heldId, item.ToString(), size.x, size.y);
            bool memberIn = InMain(mine);
            bool atTarget = at != null && reachR > 0f && math.distance(me.xz, (float2)at.Value) <= reachR;
            var scope = AIBasePlanSlots.Scope(at != null, at != null && InMain(at.Value), memberIn, holdsFree, atTarget, slots != null || pending);
            if (scope == PlanScope.Old) return r;
            if (scope == PlanScope.WalkBack) { r.WalkBack = true; return r; }
            if (scope == PlanScope.Defer) { r.Handled = true; r.ConfirmedImpossible = true; return r; }
            string use = AIBasePlan.PlaceUse(server, player, item);
            if (slots == null)
            {
                r.Handled = true;
                string gk = AIBasePlan.FirstWaitKey();
                long waited = _firstSince.TryGetValue(gk, out long t0) ? now - t0 : 0;
                bool firstOver = waited >= AIBasePlanSlots.FirstWaitMs;
                bool holdStop = AIBasePlan.PlaceStops(AIBasePlanSlots.Key(item.ToString(), size.x, size.y, use), item.ToString(), out _);
                if (pending && !firstOver && !holdStop) r.Waiting = true;
                else r.ConfirmedImpossible = true;
                return r;
            }

            var dig = AIBasePlan.DigTodo();
            IList<BasePlanSlot> probeSlots = slots;
            for (int i = 0; i < slots.Count; i++)
            {
                var s = slots[i];
                if (s != null && s.State == BasePlanSlot.Placed && math.distance(me.xz, new float2(s.X, s.Y)) <= AIPlaceSpot.SearchR && !HasBaseItemAt(server, new int2(s.X, s.Y)))
                {
                    if (ReferenceEquals(probeSlots, slots)) probeSlots = new List<BasePlanSlot>(slots);
                    probeSlots[i] = new BasePlanSlot
                    {
                        Id = s.Id, Zone = s.Zone, Item = s.Item, By = s.By, State = BasePlanSlot.Free,
                        Seen = "", PlacedBy = "", X = s.X, Y = s.Y, W = s.W, H = s.H, Unix = s.Unix,
                        Use = s.Use, Pair = s.Pair, Origin = "", ForMove = s.ForMove, Moved = 0, Extra = s.Extra,
                    };
                }
            }
            var match = AIBasePlanSlots.MatchFor(server, probeSlots, item.ToString(), size.x, size.y, use);
            var ordered = AIBasePlanSlots.Ordered(probeSlots, item.ToString(), size.x, size.y, member, now, _holds, onlyId, use, dig: dig, match: match, near: NearSlotsFor(server, item, probeSlots));
            bool accessBlocked = false;
            int triedCount = 0;
            BasePlanSlot stickyFar = null; string stickyWhy = "";
            BasePlanSlot firstFar = null; string firstWhy = "";

            for (int i = 0; i < ordered.Count; i++)
            {
                if (triedCount >= 4) break;
                var s = ordered[i];
                var anchor = new int2(s.X, s.Y);
                float d = math.distance(me.xz, (float2)anchor);
                string key = $"plan:{s.Id}@{s.X},{s.Y}";
                if (d <= AIPlaceSpot.SearchR + 1f)
                {
                    if (AIPlaceSpot.ForTile(server, player, item, anchor, false, null, null, out _, out string note, out bool noStand))
                    {
                        r.Handled = true; r.CanActNow = true; r.RouteSteps = 0; r.HasTarget = true;
                        r.X = s.X; r.Y = s.Y; r.TargetKey = key;
                        return r;
                    }
                    if (noStand && TryBasePlaceRootCut(server, player, item, anchor, out _, out int nearRootSteps))
                    {
                        r.Handled = true; r.CanActNow = false; r.RouteSteps = Math.Max(1, nearRootSteps); r.HasTarget = true;
                        r.X = s.X; r.Y = s.Y; r.TargetKey = key;
                        return r;
                    }
                    if (noStand && AIBasePlan.DiggingAccess(s)) { accessBlocked = true; continue; }
                    triedCount++;
                    if (!noStand) continue;
                    if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, key, StringComparison.Ordinal)) { stickyFar = s; stickyWhy = note ?? ""; }
                    if (firstFar == null) { firstFar = s; firstWhy = note ?? ""; }
                    continue;
                }
                var stands = AICraft.StandTilesFor(server, player, new AIMemory.Station { id = item, tile = anchor });
                var plan = AIApproachSearch.FirstOfThree<int2, TunnelPlan>(stands, (int2 tile, out string note) => AIBrain.PlanC(server, player, tile, out note, walkOnly: true), out _, out string w, AIBrain.CanUseApproachPlan, AIBrain.ApproachRouteRejectWhy);
                if (AIBrain.CanUseApproachPlan(plan) && plan.walls.Count == 0)
                {
                    r.Handled = true; r.RouteSteps = plan.path.Count; r.HasTarget = true;
                    r.X = s.X; r.Y = s.Y; r.TargetKey = key;
                    return r;
                }
                if (TryBasePlaceRootCut(server, player, item, anchor, out _, out int farRootSteps))
                {
                    r.Handled = true; r.CanActNow = false; r.RouteSteps = Math.Max(1, farRootSteps); r.HasTarget = true;
                    r.X = s.X; r.Y = s.Y; r.TargetKey = key;
                    return r;
                }
                if (AIBasePlan.DiggingAccess(s)) { accessBlocked = true; continue; }
                triedCount++;
                string noWay = plan != null && plan.walls.Count > 0
                    ? $"벽을 부숴야 갈 수 있음({plan.walls.Count}개) — 기지 안은 벽 뚫기 0"
                    : ("갈 길 없음(" + AIBrain.ApproachRouteRejectWhy(plan, w) + ")");
                if (!string.IsNullOrEmpty(stickyTargetKey) && string.Equals(stickyTargetKey, key, StringComparison.Ordinal)) { stickyFar = s; stickyWhy = noWay; }
                if (firstFar == null) { firstFar = s; firstWhy = noWay; }
            }

            var chosen = stickyFar ?? firstFar;
            if (chosen != null)
            {
                r.Handled = true; r.HasTarget = true; r.RouteSteps = -1;
                r.X = chosen.X; r.Y = chosen.Y; r.TargetKey = $"plan:{chosen.Id}@{chosen.X},{chosen.Y}";
                r.RouteWhy = ReferenceEquals(chosen, stickyFar) ? stickyWhy : firstWhy;
                return r;
            }
            if (accessBlocked || (dig != null && AIBasePlanSlots.Ordered(slots, item.ToString(), size.x, size.y, member, now, null, onlyId, use, match: match).Count > 0))
            {
                r.Handled = true; r.Waiting = true; return r;
            }
            r.Handled = true; r.ConfirmedImpossible = true; return r;
        }
        catch { return new PlanSlotProbeResult { RouteSteps = -1 }; }
    }
}
