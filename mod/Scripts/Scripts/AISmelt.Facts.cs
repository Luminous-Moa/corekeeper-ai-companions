// AISmelt.Facts — front-end gather capture for can_do.smelt and smelt_stations (Core/AIReportWorld).
using System;
using System.Collections.Generic;
using Unity.Entities;

public static partial class AISmelt
{
    internal static List<SmeltCanDoStationFact> CaptureCanDo(World server, Entity player, List<Known> known)
    {
        var res = new List<SmeltCanDoStationFact>();
        if (known == null) return res;
        int limit = Math.Min(6, known.Count);
        for (int i = 0; i < limit; i++)
        {
            var k = known[i];
            try
            {
                var rows = new List<SmeltCanDoRowFact>();
                foreach (var item in StationRecipes(server, k.id))
                {
                    var r = Recipe(server, k.id, item);
                    if (r == null)
                    {
                        var un = Unsupported(server, k.id, item);
                        if (un != null) rows.Add(new SmeltCanDoRowFact { Output = item.ToString(), Unsupported = un });
                        continue;
                    }
                    var mat = Id(r.Input);
                    bool liveRead = k.live != null && k.live.readOk && k.view != null;
                    bool baseRead = k.inBase && k.baseState != null && k.baseState.StateKnown && k.baseState.StateMs > 0;
                    bool stateUnknown = k.inBase ? (!liveRead && !baseRead) : (!liveRead && k.view == null);
                    int room;
                    float leftNow;
                    if (stateUnknown)
                    {
                        room = -1;
                        leftNow = -1f;
                    }
                    else if (baseRead)
                    {
                        room = AISmeltRules.BoardInputRoom(k.baseState, r);
                        if (k.baseState.InputItem == r.Input && k.baseState.Coming > 0)
                            leftNow = (k.baseState.Blocked || k.baseState.TimerHidden || k.baseState.Stalled || k.baseState.Left < 0f) ? -1f : Math.Max(0f, k.baseState.Left);
                        else
                            leftNow = 0f;
                    }
                    else
                    {
                        room = AISmeltRules.RememberedInputRoom(k.view, r);
                        leftNow = AISmeltRules.RemainingNow(k.view, r, Now);
                    }
                    MaterialsSeen(server, player, k, mat, out int bag, out int chests, out var unseen);
                    rows.Add(new SmeltCanDoRowFact
                    {
                        Output = r.Output,
                        Recipe = r,
                        Bag = bag,
                        Chests = chests,
                        ChestScope = AIStockScope.NearKind.Smelt,
                        InputRoom = room,
                        LeftNow = leftNow,
                        Unseen = unseen ?? new List<StockChest>(),
                    });
                }
                if (rows.Count > 0) res.Add(new SmeltCanDoStationFact { Key = k.key, Rows = rows });
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError($"planner: smelt station {k?.key} failed", e); }
        }
        return res;
    }

    // Freezes per-key base furnace report states for TeamGather (team.base and team.shared).
    internal static Dictionary<string, BaseFurnaceReportState> CaptureBaseFurnaceStates(List<Known> known)
    {
        var map = new Dictionary<string, BaseFurnaceReportState>(StringComparer.Ordinal);
        if (known == null) return map;
        for (int i = 0; i < known.Count; i++)
        {
            var k = known[i];
            if (k == null || !k.inBase || string.IsNullOrEmpty(k.key)) continue;
            bool hasState = k.baseState != null && k.baseState.StateKnown && k.baseState.StateMs > 0;
            map[k.key] = new BaseFurnaceReportState(hasState ? k.baseState : null, hasState && (k.freshRead || (k.live != null && k.live.readOk)));
        }
        return map;
    }

    internal static List<SmeltStationFact> CaptureStations(World server, List<Known> known, long nowUnix)
    {
        var res = new List<SmeltStationFact>();
        if (known == null) return res;
        for (int i = 0; i < known.Count; i++)
        {
            var k = known[i];
            try
            {
                var load = LoadAt(k.key);
                if (k.inBase)
                {
                    if (k.baseState != null && k.baseState.StateKnown && k.baseState.StateMs > 0)
                    {
                        var probeView = k.live != null && k.live.readOk && k.view != null
                            ? k.view
                            : new SmeltView { Key = k.key, Station = k.id.ToString(), InputItem = k.baseState.InputItem, InputN = k.baseState.InputN, OutputItem = k.baseState.OutputItem, OutputN = k.baseState.OutputN };
                        var r = InputRecipe(server, k.id, probeView) ?? (load != null ? new SmeltRecipe(load.Output, load.Input, load.PerOutput, load.Seconds) : null);
                        res.Add(AIReportWorld.MakeBaseStationFact(k.key, k.tile.x, k.tile.y, k.baseState, r, load, nowUnix, i < 6, freshRead: k.freshRead || (k.live != null && k.live.readOk)));
                    }
                    else if (k.live != null && k.live.readOk && k.view != null)
                    {
                        var r = InputRecipe(server, k.id, k.view) ?? (load != null ? new SmeltRecipe(load.Output, load.Input, load.PerOutput, load.Seconds) : null);
                        var f = AIReportWorld.MakeStationFact(k.key, k.tile.x, k.tile.y, k.view, r, load, nowUnix, i < 6, inBase: true);
                        f.FreshRead = true;
                        res.Add(f);
                    }
                    else
                    {
                        res.Add(AIReportWorld.MakeBaseStationFact(k.key, k.tile.x, k.tile.y, null, null, load, nowUnix, i < 6, freshRead: false));
                    }
                }
                else
                {
                    var r = k.view == null
                        ? null
                        : (InputRecipe(server, k.id, k.view) ?? (load != null ? new SmeltRecipe(load.Output, load.Input, load.PerOutput, load.Seconds) : null));
                    res.Add(AIReportWorld.MakeStationFact(k.key, k.tile.x, k.tile.y, k.view, r, load, nowUnix, i < 6, inBase: false));
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError($"planner: smelt station {k?.key} failed", e); }
        }
        foreach (var l in S.loads.Values)
        {
            if (!known.Exists(k => k.key == l.Key))
                res.Add(new SmeltStationFact { Key = l.Key, FromLoadOnly = true, Load = l, NowUnix = nowUnix });
        }
        return res;
    }
}
