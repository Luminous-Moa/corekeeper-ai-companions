// AISmelt.Read — server slot reader and base direct-read bridge for ProcessResources stations.
using System;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AISmelt
{
    internal static SmeltView ReadView(World server, Entity e, ObjectID id, int2 tile, long now, out bool readOk)
    {
        readOk = false;
        long wall = NowMs;
        string key = KeyOf(id, tile);
        var v = new SmeltView { Key = key, Station = id.ToString(), SeenUnix = now, Visible = true, SeenMs = Math.Abs(wall / 1000 - now) <= 1 ? wall : now * 1000 };
        if (server == null || !server.IsCreated || e == Entity.Null || id == ObjectID.None || string.IsNullOrEmpty(key)) return v;
        var em = server.EntityManager;
        if (!em.Exists(e) || !em.HasComponent<CraftingCD>(e) || !em.HasBuffer<ContainedObjectsBuffer>(e)) return v;
        var cd = em.GetComponentData<CraftingCD>(e);
        if (cd.craftingType != CraftingType.ProcessResources) return v;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        if (buf.Length > 0 && buf[0].objectID != ObjectID.None && buf[0].amount > 0)
        {
            v.InputItem = buf[0].objectID.ToString();
            v.InputN = buf[0].amount;
        }
        int outIdx = cd.outputSlotIndex;
        bool validOut = buf.Length > 0 && outIdx > 0 && outIdx < buf.Length;
        if (validOut && buf[outIdx].objectID != ObjectID.None && buf[outIdx].amount > 0)
        {
            v.OutputItem = buf[outIdx].objectID.ToString();
            v.OutputN = buf[outIdx].amount;
        }
        if (em.HasBuffer<CraftingTimerSlotBuffer>(e))
        {
            var tb = em.GetBuffer<CraftingTimerSlotBuffer>(e, true);
            for (int i = 0; i < tb.Length; i++) if (tb[i].timeLeftToCraft > 0f) { v.TimerLeft = tb[i].timeLeftToCraft; break; }
        }
        if (validOut && v.TimerLeft > 0f && v.InputN <= 0)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < buf.Length; i++) sb.Append(i == 0 ? "" : ", ").Append(i).Append(':').Append(buf[i].objectID).Append('x').Append(buf[i].amount);
            LogOnce($"read {v.Key}: the timer runs but slot 0 is empty (output slot {outIdx}); slots [{sb}]");
        }
        readOk = validOut;
        return v;
    }

    internal static bool TryReadSlots(World server, Entity e, ObjectID id, int2 tile, long now, out SmeltView v)
    {
        v = ReadView(server, e, id, tile, now, out bool ok);
        if (!ok) { v = null; return false; }
        return true;
    }

    // Builds a report-only BoardStation snapshot from a valid server slot read without mutating personal visibility or watch state.
    internal static BoardStation BuildBaseReportState(World server, ObjectID id, int2 tile, SmeltView v, long stateMs)
    {
        if (v == null || string.IsNullOrEmpty(v.Key) || stateMs <= 0) return null;
        var r = InputRecipe(server, id, v);
        int coming = r != null && v.InputItem == r.Input ? AISmeltRules.Pending(v.InputN, r.PerOutput) : 0;
        string comingItem = coming > 0 && r != null ? (r.Output ?? "") : "";
        string blockedWhy = AISmeltRules.OutputBlockedWhy(v, r) ?? "";
        bool blocked = !string.IsNullOrEmpty(blockedWhy);
        bool timerHidden = !blocked && r != null && v.TimerLeft < 0f && v.InputItem == r.Input && coming > 0;
        float left = r != null && coming > 0 && !blocked && !timerHidden ? AISmeltRules.Remaining(v, r) : -1f;
        return new BoardStation
        {
            Key = v.Key,
            Kind = id.ToString(),
            X = tile.x,
            Y = tile.y,
            Process = true,
            Pot = false,
            StateKnown = true,
            StateMs = stateMs,
            InputItem = v.InputN > 0 ? (v.InputItem ?? "") : "",
            InputN = Math.Max(0, v.InputN),
            OutputItem = v.OutputN > 0 ? (v.OutputItem ?? "") : "",
            OutputN = Math.Max(0, v.OutputN),
            ComingItem = comingItem,
            Coming = coming,
            Left = left,
            Stalled = false,
            Blocked = blocked,
            BlockedWhy = blockedWhy,
            TimerHidden = timerHidden,
            Visible = false,
        };
    }

    // Reads a loaded base process furnace for ReadDue without touching personal S.seen, S.watch, or ShareBoard.Stations.
    internal static bool TryReadBaseReportState(World server, Entity e, ObjectID id, int2 tile, long nowMs, out BoardStation state)
    {
        state = null;
        long nowUnix = nowMs > 0 ? nowMs / 1000L : Now;
        if (!TryReadSlots(server, e, id, tile, nowUnix, out var v)) return false;
        long stateMs = nowMs > 0 ? nowMs : (v.SeenMs > 0 ? v.SeenMs : nowUnix * 1000L);
        state = BuildBaseReportState(server, id, tile, v, stateMs);
        return state != null;
    }

    private static BoardStation RecordBaseDirectRead(World server, ObjectID id, int2 tile, SmeltView v, long now)
    {
        if (v == null || string.IsNullOrEmpty(v.Key)) return null;
        long stateMs = v.SeenMs > 0 ? v.SeenMs : now * 1000L;
        var state = BuildBaseReportState(server, id, tile, v, stateMs);
        if (state != null) AIShare.RecordBaseStationReportState(state);
        return state;
    }

    private static SmeltView ViewFromBaseState(BoardStation s, long now)
    {
        long ms = s.StateMs > 0 ? s.StateMs : now * 1000L;
        return new SmeltView
        {
            Key = s.Key,
            Station = s.Kind ?? "",
            SeenUnix = ms / 1000L,
            SeenMs = ms,
            Visible = true,
            InputItem = s.InputN > 0 ? (s.InputItem ?? "") : "",
            InputN = Math.Max(0, s.InputN),
            OutputItem = s.OutputN > 0 ? (s.OutputItem ?? "") : "",
            OutputN = Math.Max(0, s.OutputN),
            TimerLeft = s.TimerHidden ? -1f : (s.Left > 0f ? s.Left : 0f),
        };
    }

    private static Seen ReadSeenInView(World server, Entity e, ObjectID id, int2 tile, float dist, long now, bool record, bool reuseBaseFresh)
    {
        string key = KeyOf(id, tile);
        if (reuseBaseFresh && !string.IsNullOrEmpty(key)
            && AIShare.TryGetBaseStationReportState(key, out var freshBase, out bool isFresh)
            && isFresh && freshBase != null)
        {
            return new Seen { entity = e, id = id, tile = tile, dist = dist, view = ViewFromBaseState(freshBase, now), readOk = true, baseState = freshBase };
        }
        var view = ReadView(server, e, id, tile, now, out bool readOk);
        BoardStation bs = null;
        if (record && readOk)
        {
            S.seen[view.Key] = view;
            AISmeltRules.Watch(WatchOf(view.Key), view, now);
            bs = RecordBaseDirectRead(server, id, tile, view, now);
        }
        return new Seen { entity = e, id = id, tile = tile, dist = dist, view = view, readOk = readOk, baseState = bs };
    }

    // Read-only transit peek for report share evaluation without mutating S.grace baselines or hold timers.
    internal static int PeekTransitForReport(string stationKey, string output, int pending, int outN, long nowMs)
    {
        if (string.IsNullOrEmpty(stationKey) || string.IsNullOrEmpty(output)) return 0;
        string gk = GraceKey(stationKey, output);
        if (!S.grace.TryGetValue(gk, out var gr) || gr == null) return 0;
        var g = AIGoals.Goal;
        int got = g != null && g.kind == GoalKind.Smelt && g.mode == "take" && S.progressKey == GoalKey(g) ? S.received : 0;
        return gr.PeekTransit(gk, pending, outN, got, nowMs);
    }

    // Read-only backed-left calculation for report share evaluation when SmeltOrderOn is off.
    internal static (bool mine, int left, int outNow) PutBackedOffForReport(string stationKey, string output, int outN, int pending, int inProc, bool planTakes)
    {
        if (!planTakes || string.IsNullOrEmpty(stationKey) || string.IsNullOrEmpty(output)) return (false, 0, 0);
        var l = LoadAt(stationKey);
        if (l == null || l.Output != output) return (false, 0, 0);
        int left = AIShareClaims.BackedLeft(l.Expected, l.Taken, outN, pending + Math.Max(0, inProc), planTakes: true);
        return (true, left, Math.Max(0, outN));
    }
}
