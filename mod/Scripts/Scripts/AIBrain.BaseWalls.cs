// AIBrain — Base-wall counts, dig-fill debt rows, and trapped-walk state.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIBrain
{
    internal static List<(int x, int y)> BaseWallBases()
    {
        var l = new List<(int x, int y)>();
        foreach (var b in AIBase.WorldBases()) l.Add((b.x, b.y));
        return l;
    }

    internal static BaseWallCount BaseWallsOf(World server, Entity player, TunnelPlan plan, List<(int x, int y)> bases)
    {
        if (plan == null || plan.walls.Count == 0) return default;
        try
        {
            var classify = AIWayLayer.ClassifyWall(server, player);
            int any = 0, planN = 0, made = 0, mine = 0;
            foreach (var w in AIBaseWalls.WallsToBreak(plan.walls, x => plan.breaks.ContainsKey(x.p)))
            {
                var info = classify(w.p, w.obj);
                if (!info.InScope) continue;
                any++;
                switch (info.Source)
                {
                    case PlacedWallSource.WidenSeal: planN++; break;
                    case PlacedWallSource.Remembered: mine++; break;
                    case PlacedWallSource.Ledger:
                    case PlacedWallSource.Craftable: made++; break;
                }
            }
            return new BaseWallCount(planN + made + mine, any, planN, made, mine);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("base walls: count failed (0 given)", e); return default; }
    }

    internal static bool StandReachableIn(HashSet<int2> reach, int2 w)
        => reach.Contains(w + new int2(1, 0)) || reach.Contains(w + new int2(-1, 0)) || reach.Contains(w + new int2(0, 1)) || reach.Contains(w + new int2(0, -1));

    private static string MbWho => AIAgent.Cur?.Id ?? "";
    private static readonly Dictionary<string, int2> _judgeViewAt = new Dictionary<string, int2>(StringComparer.Ordinal);
    internal static bool JudgeViewMoved(int2 me)
    {
        string who = MbWho; bool moved = !_judgeViewAt.TryGetValue(who, out var last) || math.cmax(math.abs(last - me)) > 2;
        _judgeViewAt[who] = me;
        return moved;
    }

    // Opens the shared base perimeter when a dig was offered while trapped.
    internal static bool MoveTrappedEdge(World server, Entity player, TunnelSkill sk)
        => sk != null && !sk.UserCommand && AIEdge.AnyPlanActive && _mcTrapped.Open(MbWho, sk.Key, UnityEngine.Time.realtimeSinceStartup);

    // True when a walk matches a trapped-dig key recorded during exploration verdict.
    internal static bool MoveTrappedOpen(TunnelSkill sk)
        => sk != null && !sk.UserCommand && _mcTrapped.Open(MbWho, sk.Key, UnityEngine.Time.realtimeSinceStartup);

    // Opens the shared base perimeter for a candidate key offered while trapped (matches WalkPolicy.OpenOwnEdge).
    internal static bool MoveTrappedEdgeKey(string key)
        => !string.IsNullOrEmpty(key) && AIEdge.AnyPlanActive && _mcTrapped.Open(MbWho, key, UnityEngine.Time.realtimeSinceStartup);

    // True when a candidate key was offered during a trapped exploration verdict (matches WalkPolicy.StartTrapped).
    internal static bool MoveTrappedOpenKey(string key)
        => !string.IsNullOrEmpty(key) && _mcTrapped.Open(MbWho, key, UnityEngine.Time.realtimeSinceStartup);

    internal static bool IsDebtCandidate(AICandidate c) => c != null && c.kind == "place" && c.placeDebtFill;

    internal static List<AICandidate> DigFillRows(World server, Entity player, List<string> blocks)
    {
        var res = new List<AICandidate>();
        if (string.IsNullOrEmpty(AIPlayerSpikeMod.WorldIdNow)) return res;
        if (PendingBaseWallBook.Count > 0) PendingBaseWallBook.Drain(server, UnityEngine.Time.realtimeSinceStartup);
        if (!AIDigFillDebtBook.EnsureWorld(AIPlayerSpikeMod.WorldIdNow, UnityEngine.Time.realtimeSinceStartup)) return res;
        var d = DigFillDebt.Of(MbWho);
        if (d.Count == 0) return res;
        int gone = d.Settle(c => AIWallData.TryReadLoadedWall(server, new int2(c.x, c.y), out bool loaded, out bool hasWall, out _) && loaded && hasWall);
        if (gone > 0) { InvalidateDebtReady(); AIPlayerSpikeMod.Log($"SKILL 파들어가기: base wall debt — {gone} cell(s) a wall again, dropped; {d.Count} owed"); }
        if (d.Count == 0) return res;
        var classify = AIWayLayer.ClassifyWall(server, player);
        int outScope = d.Settle(c => !classify(new int2(c.x, c.y), ObjectID.None).InScope && !AIEdge.IsProtectedWall(new int2(c.x, c.y)));
        if (outScope > 0) { InvalidateDebtReady(); AIPlayerSpikeMod.Log($"SKILL 파들어가기: base wall debt — {outScope} cell(s) outside base scope, dropped; {d.Count} owed"); }
        if (d.Count == 0) return res;
        var bag = AIShare.AvailWallBag(server, player);
        float3 me = AIWallData.BodyPos(server, player);
        var rows = d.Rows(bag, UnityEngine.Time.realtimeSinceStartup, me.x, me.z, DigFillRules.StandOffTiles, DigFillDebt.DebtMaxDist, out var noBlock, out var expired);
        foreach (var it in expired) DigFillDrop(it.X, it.Y, it.Obj, DigFillDropKind.Expired, seconds: (int)DigFillRules.DebtSeconds, remove: true);
        foreach (var r in rows)
        {
            var id = (ObjectID)r.block; var t = new int2(r.it.X, r.it.Y);
            res.Add(new AICandidate
            {
                kind = "place", key = $"place:{id}@{t.x},{t.y}", itemId = id, tile = t, placeAt = true, placeDebtFill = true, progress = false, targetLabel = DigFillDebt.RowTag,
            });
        }
        bool toldAny = false;
        foreach (var it in noBlock)
        {
            if (!it.Told) { d.MarkTold(it); AIPlanner.AddEventRecord(EventRecord.BaseWorldDigFillNoBlock(it.X, it.Y, it.WhyKind, it.WhyDetail), force: true); toldAny = true; AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("left-open", it.X, it.Y, ((ObjectID)it.Obj).ToString(), "debt: no wall block in the bag — told upward")}"); }
            blocks?.Add($"{DigFillRules.WallWord()} ({it.X},{it.Y}) 메우기: 메울 벽 블록이 없음");
        }
        if (expired.Count > 0 || toldAny) InvalidateDebtReady();
        return res;
    }

    internal static void DigFillDebtAlreadyWalled(int2 tile)
    {
        AIDigFillDebtBook.EnsureWorld(AIPlayerSpikeMod.WorldIdNow, UnityEngine.Time.realtimeSinceStartup);
        var d = DigFillDebt.Of(MbWho);
        if (!d.Remove(tile.x, tile.y)) return;
        AIEdge.NoteSharedEscape(tile, MbWho, refilled: true, detail: "debt-already-wall");
        InvalidateDebtReady();
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: base wall debt ({tile.x},{tile.y}) already walled — {d.Count} owed");
    }

    internal static void DigFillDebtStale(int2 tile, string why)
    {
        if (DigFillRules.IsOverlapStale(why)) return;
        AIDigFillDebtBook.EnsureWorld(AIPlayerSpikeMod.WorldIdNow, UnityEngine.Time.realtimeSinceStartup);
        var d = DigFillDebt.Of(MbWho);
        if (!d.Has(tile.x, tile.y)) return;
        int obj = 0;
        foreach (var it in d.Items) if (it.X == tile.x && it.Y == tile.y) obj = it.Obj;
        if (d.Failed(tile.x, tile.y, false)) DigFillDrop(tile.x, tile.y, obj, DigFillDropKind.StaleTries, tries: DigFillRules.DebtTries, detail: why, remove: false);
    }

    internal static void DigFillDebtEnded(AISkill s)
    {
        if (!(s is PlaceSkill ps) || string.IsNullOrEmpty(s.Key) || !s.Key.StartsWith("place:", StringComparison.Ordinal)) return;
        if (!ps.DebtFill) return;
        if (s.Status != SkillStatus.Done && s.Status != SkillStatus.Failed) return;
        int at = s.Key.LastIndexOf('@'); if (at < 0) return;
        var xy = s.Key.Substring(at + 1).Replace(":out", "").Split(',');
        if (xy.Length != 2 || !int.TryParse(xy[0], out int x) || !int.TryParse(xy[1], out int y)) return;
        AIDigFillDebtBook.EnsureWorld(AIPlayerSpikeMod.WorldIdNow, UnityEngine.Time.realtimeSinceStartup);
        var d = DigFillDebt.Of(MbWho);
        if (!d.Has(x, y)) return;
        if (s.Status == SkillStatus.Done)
        {
            d.Remove(x, y);
            AIEdge.NoteSharedEscape(new int2(x, y), MbWho, refilled: true, detail: "debt-filled");
            InvalidateDebtReady();
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: base wall debt ({x},{y}) filled — {d.Count} owed");
            return;
        }
        if (d.ResolveIfTargetGone(x, y, s.End))
        {
            AIEdge.NoteSharedEscape(new int2(x, y), MbWho, refilled: true, detail: "debt-already-wall");
            InvalidateDebtReady();
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: base wall debt ({x},{y}) already walled — {d.Count} owed");
            return;
        }
        int obj = 0; foreach (var it in d.Items) if (it.X == x && it.Y == y) obj = it.Obj;
        bool tileFault = ps.TileFault && !DigFillRules.IsOverlapStale(s.Reason);
        if (d.Failed(x, y, tileFault))
        {
            if (tileFault) DigFillDrop(x, y, obj, DigFillDropKind.PlaceFailed, detail: s.Reason, remove: false);
            else DigFillDrop(x, y, obj, DigFillDropKind.TriesFailed, tries: DigFillRules.DebtTries, detail: s.Reason, remove: false);
        }
    }

    private static void DigFillDrop(int x, int y, int obj, DigFillDropKind kind, int seconds = 0, int tries = 0, string detail = "", bool remove = true)
    {
        if (remove) DigFillDebt.Of(MbWho).Remove(x, y);
        AIPlanner.AddEventRecord(EventRecord.BaseWorldDigFillDropped(x, y, kind, seconds, tries, detail), force: true);
        AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("left-open", x, y, ((ObjectID)obj).ToString(), $"debt dropped: {DigFillDebt.FormatDropWhy(kind, seconds, tries, detail)} — told upward")}");
    }

    // Routes a disk-load expired debt drop event into its owning member's event queue (not the current member's).
    internal static void ReportExpiredDebt(string who, DigFillDebt.Item it)
    {
        if (it == null) return;
        AIAgent owner = null;
        foreach (var a in AIAgent.All)
            if (a != null && string.Equals(a.Id, who, StringComparison.Ordinal)) { owner = a; break; }
        if (owner != null)
        {
            using (AIAgent.Enter(owner))
                DigFillDrop(it.X, it.Y, it.Obj, DigFillDropKind.Expired, seconds: (int)DigFillRules.DebtSeconds, remove: false);
        }
        else
        {
            AIPlayerSpikeMod.Log($"SKILL 파들어가기: {DigFillRules.Line("left-open", it.X, it.Y, ((ObjectID)it.Obj).ToString(), $"debt dropped (owner '{who}' offline): {DigFillDebt.FormatDropWhy(DigFillDropKind.Expired, (int)DigFillRules.DebtSeconds, 0, "")}")}");
        }
    }
}

// Single-owner game adapter for swung base walls whose chunk unloaded or swing observation lagged before confirmation.
internal static class PendingBaseWallBook
{
    private static readonly PendingBaseWallQueue _queue = new PendingBaseWallQueue();

    internal static int Count => _queue.Count;

    internal static bool Enqueue(
        string worldId, string who, int fightN, int x, int y, int wallObjId, float now,
        bool requireSwingConfirmation = false, int swingSeqBefore = 0, float claimWindowUntil = 0f)
    {
        if (!_queue.Enqueue(worldId, who, fightN, x, y, wallObjId, now, out var evicted, requireSwingConfirmation, swingSeqBefore, claimWindowUntil)) return false;
        if (evicted != null)
        {
            AIBrain.CombatScriptAdjustGuardBaseWallCounts(evicted.Who, evicted.FightN, reservedDelta: -1, dugDelta: 0);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach pending evicted (cap {PendingBaseWallQueue.MaxPerMember}) who={evicted.Who} fight=#{evicted.FightN} tile=({evicted.X},{evicted.Y}) world={evicted.WorldId}");
        }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach pending enqueued who={who} fight=#{fightN} tile=({x},{y}) wall={(ObjectID)wallObjId} world={worldId}");
        return true;
    }

    internal static void Drain(World server, float now)
    {
        if (_queue.Count == 0) return;
        string worldNow = AIPlayerSpikeMod.WorldIdNow;
        AITileReader tr = null;
        if (!string.IsNullOrEmpty(worldNow) && server != null && server.IsCreated)
        {
            try { tr = new AITileReader(server); } catch { tr = null; }
        }
        _queue.Drain(
            worldNow,
            now,
            tr != null && tr.Ok
                ? (Func<int, int, (bool ok, bool loaded, bool hasWall)>)((x, y) =>
                {
                    bool ok = AIWallData.TryReadLoadedWall(tr, server, new int2(x, y), out bool loaded, out bool hasWall, out _);
                    return (ok, loaded, hasWall);
                })
                : null,
            onDropped: (it, why) =>
            {
                AIBrain.CombatScriptAdjustGuardBaseWallCounts(it.Who, it.FightN, reservedDelta: -1, dugDelta: 0);
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach pending dropped ({why}) who={it.Who} fight=#{it.FightN} tile=({it.X},{it.Y}) world={it.WorldId}");
            },
            onResolved: (it, hasWall) =>
            {
                AIBrain.CombatScriptAdjustGuardBaseWallCounts(it.Who, it.FightN, reservedDelta: -1, dugDelta: hasWall ? 0 : 1);
                if (!hasWall)
                {
                    AIDigFillDebtBook.EnsureWorld(it.WorldId, now);
                    DigFillDebt.Of(it.Who).Add(it.X, it.Y, it.WallObjId, 0, "guard-breach", DigFillWhyKind.Other, "동료 돕기 기지 벽 돌파", placed: true);
                    AIEdge.NoteSharedEscape(new int2(it.X, it.Y), it.Who, refilled: false, detail: "guard-breach");
                    AIBrain.InvalidateDebtReady();
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach pending settled missing-wall -> debt recorded who={it.Who} fight=#{it.FightN} tile=({it.X},{it.Y}) wall={(ObjectID)it.WallObjId}");
                }
                else
                {
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach pending settled wall-intact who={it.Who} fight=#{it.FightN} tile=({it.X},{it.Y})");
                }
            },
            readSwingSeq: who =>
            {
                foreach (var a in AIAgent.All)
                    if (a != null && string.Equals(a.Id, who, StringComparison.Ordinal))
                        using (AIAgent.Enter(a)) return AIMotion.SwingSeq;
                return 0;
            });
    }

    internal static void ClearAll(string reason)
    {
        var dropped = _queue.ClearAll();
        for (int i = 0; i < dropped.Count; i++)
        {
            var it = dropped[i];
            AIBrain.CombatScriptAdjustGuardBaseWallCounts(it.Who, it.FightN, reservedDelta: -1, dugDelta: 0);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard-breach pending cleared ({reason}) who={it.Who} fight=#{it.FightN} tile=({it.X},{it.Y}) world={it.WorldId}");
        }
    }
}
