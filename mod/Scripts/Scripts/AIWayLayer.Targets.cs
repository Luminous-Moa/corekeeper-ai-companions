// AIWayLayer.Targets — the game side of the failure memory's targets (Core/AIWayMemory.Targets.cs): each call hands the member's
// memory (Of) and what it knows at the body now (NowHere) to the Core; nothing is judged here.
using Unity.Mathematics;
using UnityEngine;

internal static partial class AIWayLayer
{
    internal static partial class Memory
    {
        // what the member in scope knows at the body now: made once a frame per member (its memory's holder keeps it)
        internal static IWayNow NowHere()
        {
            var h = HeldOf(AIAgent.InScope?.Id);
            if (h != null && h.HereFrame == Time.frameCount && h.Here != null) return h.Here;
            var b = BodyCell(); var me = NowFor(b.cell, 0, Time.realtimeSinceStartup, b.known);
            if (h != null) { h.Here = me; h.HereFrame = Time.frameCount; }
            return me;
        }
        // a remembered ore the code plans a way to: left out while a way not found from about here (or a far walk's stop) lives
        internal static bool PlanNoneOut(int2 t, bool alsoTrip) { var m = Of(); return m != null && m.PlanNoneOut(NowHere(), t.x, t.y, alsoTrip, out _); }
        // what a plan to the cell says of its way (AIWayMemory.PlanSays); a pocket's first leg is no way and why becomes its words. The
        // WAY-PLAN line when a key's answer changes
        internal static WayPlanSays PlanResult(int2 t, TunnelPlan p, string key, ref string why)
        {
            var says = AIWayMemory.PlanSays(p != null, p != null && p.partial, p != null && p.ShutLeg, p?.edgeLeg != null);
            bool enclosed = says == WayPlanSays.None && p != null;
            if (enclosed) why = AIWayMemory.EnclosedWords(p.frontWords);
            string who = AIAgent.InScope?.Id ?? "", said = says == WayPlanSays.Found ? "found" : says == WayPlanSays.Leg ? "leg" : "none";
            AIPlaceGoal.LogChangedBy($"way-plan:{who}:{key}", said + (enclosed ? "1" : ""),
                $"WAY-PLAN {who} key={key} at=({t.x},{t.y}) says={said}{(says == WayPlanSays.None ? $" enclosed={(enclosed ? 1 : 0)}" : "")}");
            return says;
        }
        // what a plan's answer notes in the member's memory (a way not found from the body, a whole way found, a first leg nothing)
        internal static void Planned(int2 t, WayPlanSays says, string why, string key) => Of()?.Planned(NowHere(), t.x, t.y, says, why, key, AITravel.MapRev);
        // the record that leaves a remembered ore out of a read (a way not found from about here, a far walk's stop; null none)
        internal static WayFail PlanNoneRec(int2 t) { var m = Of(); return m != null && m.PlanNoneOut(NowHere(), t.x, t.y, true, out var r) ? r : null; }
        // the order of a chest among those a store / take asked for may try (WayChestOrder: no record, a walk failed, a way not found)
        internal static int ChestRank(int2 t) { var m = Of(); return m == null ? 0 : WayChestOrder.Rank(m.ChestRec(NowHere(), t.x, t.y)); }
        // the seconds until a record lets go by its time (+∞: by its evidence only)
        internal static float ReleaseIn(WayFail r) { var m = Of(); return m == null || r == null ? float.PositiveInfinity : m.ReleaseIn(r, Time.realtimeSinceStartup); }
        // a chest reached or a way to it found: its way not found and the walk failure at its cell let go
        internal static void ChestFound(int2 t) => Of()?.ChestFound(NowHere(), t.x, t.y);
        // the expedition list: the cells left out now, a cell's record wherever the body stands, a better tool than its plan's
        internal static System.Collections.Generic.HashSet<(int x, int y)> PlanNoneTiles(bool alsoTrip) => Of()?.PlanNoneTiles(NowHere(), alsoTrip) ?? new System.Collections.Generic.HashSet<(int x, int y)>();
        internal static WayFail PlanNoneFact(int2 t, bool alsoTrip) => Of()?.PlanNoneFact(NowHere(), t.x, t.y, alsoTrip);
        internal static bool PlanNoneToolRecheck(int2 t) { var m = Of(); return m != null && m.PlanNoneToolRecheck(NowHere(), t.x, t.y); }
        // a far walk stopped on its way to the target (TunnelSkill); its fact on the target's option; the target reached
        internal static void NoteTripStop(int2 target, (int x, int y) stopAt, (int x, int y) closest, double best, string why, string runKey)
        {
            if (runKey != null && (runKey.StartsWith("warp_src:", System.StringComparison.Ordinal)
                || runKey.StartsWith("warp_unlock:", System.StringComparison.Ordinal))) return;
            try
            {
                var m = Of(); if (m == null) { AIPlayerSpikeMod.Log($"TUNNEL-TRIP-MEMO trip={runKey} not noted (no member memory in scope)"); return; }
                m.NoteTripStop(NowHere(), (target.x, target.y), stopAt, closest, best, why, runKey);
                AIPlayerSpikeMod.Log($"TUNNEL-TRIP-MEMO trip={runKey} at=({stopAt.x},{stopAt.y}) closest=({closest.x},{closest.y}) best={best:F0} live={m.Live.Count}");
            }
            catch (System.Exception e) { AIPlayerSpikeMod.LogError("way memory: trip stop not noted", e); }
        }
        internal static string TripNote(int2 t) => Of()?.TripNote(NowHere(), t.x, t.y) ?? "";
        internal static void Arrived(int2 t) => Of()?.Arrived(NowHere(), t.x, t.y);
        // a fill failed for the cell's own fault (TunnelSkill, the walk's member): noted only in that member's scope
        internal static void NoteFill(string who, int2 at, FillKind k, string why, bool kindOff)
        {
            if (AIAgent.InScope?.Id != who) { AIPlaceGoal.LogChangedBy($"fill-outside:{who}", $"{at.x},{at.y}", $"way memory: the fill failure of {who} at ({at.x},{at.y}) outside its scope — not noted"); return; }
            Of()?.NoteFill(NowHere(), at.x, at.y, k, why, kindOff);
        }
        // the cells and kinds the member's plans do not fill now (none outside a member's scope: said once a place)
        internal static (System.Collections.Generic.HashSet<(int x, int y)> Cells, System.Collections.Generic.HashSet<FillKind> Kinds) FillBans()
        {
            var m = Of(); if (m != null) return m.FillBans(NowHere());
            AIPlaceGoal.LogChangedBy("fillbans-outside", AIAgent.Cur?.Id ?? "", $"way memory: the fill bans read outside a member's scope ({AIAgent.Cur?.Id}) — none");
            return (new System.Collections.Generic.HashSet<(int x, int y)>(), new System.Collections.Generic.HashSet<FillKind>());
        }
        // a chest's way (AIChestWay): read wherever the body stands (outside a member's scope: none, said once a calling place); a
        // plan found no way to it (from: where the member stood, when known); the stamp and the first end by time of such records
        internal static ChestWay ChestWayAt(int2 t, string file, int line)
        {
            var m = Of(); if (m != null) return m.ChestWayAt(NowHere(), t.x, t.y);
            AIPlaceGoal.LogChangedBy($"chestway-outside:{System.IO.Path.GetFileName(file)}:{line}", "1", $"way memory: a chest's way read outside a member's scope ({System.IO.Path.GetFileName(file)}:{line}) — none");
            return default(ChestWay);
        }
        internal static void NoteChestNoWay(int2 t, int2? from, string why) => Of()?.NotePlanNone(NowHere(), t.x, t.y, why, $"chest:{t.x},{t.y}", from.HasValue ? (from.Value.x, from.Value.y) : ((int x, int y)?)null, false, AITravel.MapRev);
        internal static void NoteChestToolSeal(int2 t, int needDamage, int testedDamage, (int x, int y)[] blockTiles, string why)
        {
            var m = Of(); if (m == null || needDamage <= 0) return;
            var r = m.NoteChestToolSeal(NowHere(), t.x, t.y, needDamage, testedDamage, blockTiles, why);
            if (r != null) AIPlayerSpikeMod.Log($"WAY-CHEST-SEAL {AIAgent.InScope?.Id} tile=({t.x},{t.y}) need>{needDamage} tested={testedDamage} id={r.Id}");
        }
        internal static void ReleaseChestToolSealAll(int2 t, string by = "opened")
        {
            string world = AIPlayerSpikeMod.WorldId ?? "";
            float now = Time.realtimeSinceStartup;
            long unix = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var h in _held.Values)
            {
                if (h == null || h.World != world || h.Mem == null) continue;
                h.Mem.ReleaseChestToolSeal(t.x, t.y, by, now, unix);
            }
        }
        internal static int ChestVer => Of()?.ChestVer ?? 0;
        internal static float ChestExpiry() => Of()?.ChestExpiry(Time.realtimeSinceStartup) ?? float.PositiveInfinity;
        // a take's walk to a chest failed (AIBase.StoredTakeNoRoute — also a take inside another run, whose end does not reach the
        // entrance): a walk failure at the chest's cell; the entrance's end of the same take this frame is that record
        internal static int NoteTakeWalk(int2 chest, string why, WalkFailWords walk = null, SkillEnd end = SkillEnd.None, string logKey = null)
        {
            var h = HeldOf(AIAgent.InScope?.Id); if (h == null) { AIPlayerSpikeMod.Log($"way memory: a take's walk failure at chest ({chest.x},{chest.y}) outside a member's scope — not noted"); return -1; }
            bool noWayEnd = AIOutcomes.NoPath(end) || (walk != null && walk.NavFail != NavFail.None);
            string key = walk != null ? walk.KeyFor(walk.Reason) : "";
            string blk = walk != null ? walk.HeadFor(walk.Reason) : why;
            var r = h.Mem.NoteTakeWalk(NowHere(), chest.x, chest.y, why, ActOf(AIGoals.Goal.kind), noWayEnd, key, blk);
            int id = r?.Id ?? -1;
            h.TakeAt = (chest.x, chest.y); h.TakeId = id; h.TakeFrame = Time.frameCount;
            if (r != null) AIPlayerSpikeMod.Log($"WAY-END-MEM id={r.Id} key={(string.IsNullOrEmpty(logKey) ? $"take:{chest.x},{chest.y}" : logKey)} place={r.Place.Text} why={r.Reason} noWayEnd={(r.Ev.NoWayEnd ? 1 : 0)} blocks={r.Ev.Blocks}");
            return id;
        }
        // the facts of a place (live records and tombstones, the latest first)
        internal static System.Collections.Generic.List<WayFact> FactsFor(in WayPlace at) => Of()?.FactsFor(at, NowHere()) ?? new System.Collections.Generic.List<WayFact>();
        // an in-range PlanNone record consulted from outside the decision window
        internal static WayFail InRangePlanNone(int2 t) { var m = Of(); var me = NowHere(); return m != null && !me.InRange(t.x, t.y) && m.PlanNoneOut(me, t.x, t.y, false, out var r) && r != null && r.Ev.InRange ? r : null; }
        internal static bool SkipPartialPlanNone(int2 t, TunnelPlan p) => p != null && p.partial && InRangePlanNone(t) != null;
        internal static string InRangePlanNoneNote(int2 t) { var r = InRangePlanNone(t); return r == null ? "" : WayWords.InRangePlanNoneLine(r.Ev.Blocks); }
    }
}
