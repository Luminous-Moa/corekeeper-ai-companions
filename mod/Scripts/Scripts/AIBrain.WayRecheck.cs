// AIBrain — the recheck of the ways not found (Core/AIWayMemory.Targets.cs RecheckRound / RecheckPick / RecheckMark / RecheckResult): a
// step of the choice build (CandBuild.WayRecheckSteps, at the end of PreparePublishedRoutes — every build but one the fight trimmed) that
// plans again the member's live ways not found whose map or best tool moved on since, at most RecheckSearches searches a round and a
// round every RecheckSeconds. A chest is planned to its stand cells (AIInventory.ChestStands, as Check and the errand walk), one search
// each until one reaches it; any other target to its cell. A plan that reaches the target lets the record go (by=recheck) and the plan cache outside the build
// forgets the cells planned (a read outside the build — the craft side's — does not note the old no-way again). The choosing is the
// Core's; here the plans are made and the searches counted. An error drops the round (one log line); a build changed under it is
// thrown on (PreparationChanged). Line: WAY-RECHECK <member> n= found= ms= (a round that planned).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Mathematics;

public static partial class AIBrain
{
    private sealed partial class CandBuild
    {
        public IEnumerable<int> WayRecheckSteps()
        {
            var counts = new int[2];   // the searches made, the records let go
            var it = WayRecheckRound(counts).GetEnumerator(); var sw = new Stopwatch();
            while (true)
            {
                bool more;
                sw.Start();
                try { using (AIFrameProf.S("way.recheck")) more = it.MoveNext(); }
                catch (PreparationChanged) { throw; }
                catch (Exception e) { AIPlayerSpikeMod.LogError("way recheck: the round dropped", e); yield break; }
                finally { sw.Stop(); }
                if (!more) break;
                yield return it.Current;
            }
            if (counts[0] > 0) AIPlayerSpikeMod.Log($"WAY-RECHECK {AIAgent.Cur.Id} n={counts[0]} found={counts[1]} ms={sw.Elapsed.TotalMilliseconds:F1}");
        }
        // one round: the plan steps; counts — the searches made, the records let go
        IEnumerable<int> WayRecheckRound(int[] counts)
        {
            var mem = AIWayLayer.Memory.Of(); if (mem == null) yield break;
            var me = AIWayLayer.Memory.NowHere(); float now = me.Now;
            if (!mem.RecheckRound(now)) yield break;
            int rev = AITravel.MapRev, max = mem.P.RecheckSearches, searches = 0;
            foreach (var r in mem.RecheckPick(me, rev, max))
            {
                if (searches >= max) break;
                var t = new int2(r.Place.X, r.Place.Y);
                var chest = (r.Place.Key ?? "").StartsWith("chest:", StringComparison.Ordinal) ? AIBase.KnownChests().Find(c => math.all(c.tile == t)) : null;
                var cells = chest != null ? AIInventory.ChestStands(server, player, chest, out _) : new List<int2> { t };
                bool reached = false, allChecked = true; var planned = new List<int2>();
                foreach (var cell in cells)
                {
                    if (mem.RecheckCellDone(r, me, rev, cell.x, cell.y)) continue;
                    if (searches >= max) { allChecked = false; break; }
                    searches++; counts[0] = searches; planned.Add(cell);
                    foreach (var step in PreparePlan(server, player, cell)) yield return step;
                    var plan = PlanC(server, player, cell, out _);
                    mem.RecheckCellNote(r, me, rev, cell.x, cell.y);
                    if (AIChestWay.Reaches(plan)) { reached = true; break; }
                }
                if (reached || allChecked) mem.RecheckMark(r, me, rev, now);
                if (mem.RecheckResult(r, reached, me)) { counts[1]++; foreach (var cell in planned) ForgetPlan(cell); ForgetPlan(t); }
            }
        }
    }
}
