// AIPlanner — 안 쓰는 물건 정리 X7a (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 5-1 · 3-3; 묶음 ③): the marked bag gear moved, slot by slot —
// the moves of this member's 안씀 / 나눔 marks (Core AIUnusedMove.BagMoves after GearJudged.Look's H4 rule), put in as the tidy's store steps
// (T1 · T2 — AIShare.TidySteps —, ① · ② — AIShare.NamedTidySteps: "store <item> 1 chest:x,y slot=<n>", kind tidy) and as the idle tidy's
// rows (T3 · ⑥ — AIShare.TidyIdleRows: the store errand of that very slot, AIInventoryMenu.IdleStoreRow's slot). 안씀 → the nearest [안 씀]
// with room, else an empty spare made [안 씀] (3-3, one per base at a time), else waiting (Q5 (a): the place check may allow one chest);
// 나눔 → the gear chest DepositChestIn picks (K5's roles; none: it stays, never [안 씀]). A move done: 안씀 — the mark ends; 나눔 — the
// chest's piece is 씀(나눔) (SharedInto). Everything returns 'as before' (nothing) unless AITestSwitches.ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIPlanner
{
    // per member: the plan steps and idle rows of gear moves, the one picked for the idle errand, the events said once. Not a W state (a
    // static readonly table, as AIShare's Mine)
    private sealed class UnusedMoveRun
    {
        public readonly Dictionary<PlanStep, GearMove> Steps = new Dictionary<PlanStep, GearMove>();
        public List<GearMove> Rows = new List<GearMove>();
        public GearMove Picked, Doing;
        public readonly HashSet<string> Said = new HashSet<string>(StringComparer.Ordinal);
        public float RowsAt = -1e9f; public string RowsFor = "", RowsPlanSig = "";
    }
    private static readonly Dictionary<string, UnusedMoveRun> _unusedMoveRuns = new Dictionary<string, UnusedMoveRun>(StringComparer.Ordinal);
    private static UnusedMoveRun UMove { get { string n = AIAgent.Cur?.Name ?? ""; if (!_unusedMoveRuns.TryGetValue(n, out var r)) _unusedMoveRuns[n] = r = new UnusedMoveRun(); return r; } }
    private const float UnusedRowsSeconds = 2f;   // the idle look asks every few frames: the moves are read again at most every 2 s (a row's slot is checked again when picked)

    // this member has a 안씀 / 나눔 mark of its own bag (cheap: no read)
    private static bool UnusedHasMarks(GearJudged j, string me)
    {
        if (j == null) return false;
        foreach (var kv in j.All) if (GearJudged.IsBagOf(kv.Key, me) && (kv.Value.Value == Judge.Unused || kv.Value.Value == Judge.Share)) return true;
        return false;
    }

    // the moves now (label: T1 · T2 · ① · ② · T3 · ⑥ for the log). In the main base only; failed: the items this plan / wait could not store
    internal static List<GearMove> UnusedBagMoves(World server, Entity player, string label, ICollection<string> failed)
    {
        var none = new List<GearMove>();
        if (!AITestSwitches.ChestSortActive || server == null) return none;
        try
        {
            var j = UnusedJudged(); string me = AIAgent.Cur.Name ?? ""; long ms = UnusedNowMs;
            if (!UnusedHasMarks(j, me)) { if (j != null) UnusedWaitBoard.Shared.Set(AIShareBases.Main(AIShare.SharedBases()).Id, me, 0, ms); return none; }   // 고침 2 (code-review-3 하-2): no mark left → nothing of mine waits
            float3 at = AIBody.Pos(server, player);
            if (!AIShare.InMainBase(at.x, at.z)) return none;   // outside the main base the marks wait (5-1)
            var roles = AIShare.UnusedMainRoles(server, out string mainId);
            List<SortChest> rows = null; bool live = false;
            if (mainId != null) rows = AIChestSortBase.Rows(mainId, out live);
            bool unusedOk = roles != null && live && rows != null;
            var f = AIUnusedGearFacts.Read(server, player, false, out _);
            long unix = UnusedUnix;
            var ev = j.LookNotes(f.Pieces, f.Me, false, null, unix, f.NotRead);
            UnusedRoom unusedRoom = null;
            Func<SortChest> unusedTo = null;
            if (unusedOk)
            {
                unusedRoom = new UnusedRoom(rows, roles, at.x, at.z, (cx, cy) => AIWayLayer.Memory.ChestRank(new int2(cx, cy)));
                unusedTo = AIUnusedMove.UnusedTo(unusedRoom, () => AIShare.UnusedTakeSpare(mainId, rows, roles));
            }
            var main = AIShareBases.Main(AIShare.SharedBases());
            bool lastShareRankSkipped = false;
            Func<GearPiece, string> shareTo = p =>
            {
                lastShareRankSkipped = false;
                if (!Enum.TryParse(p.Item, out ObjectID id)) return null;
                var spot = AIShare.DepositChestIn(server, player, id, at.x, at.z, main, maxRank: 0, onRankSkipped: v => lastShareRankSkipped = v);
                return spot?.Key;
            };
            var deferred = new List<GearMoveDeferredNote>();
            var moves = AIUnusedMove.BagMovesStructured(j, f.Pieces, f.Me, unusedTo, shareTo, failed, ev, out int waiting, deferred,
                unusedRankSkipped: () => unusedRoom != null && unusedRoom.HasRankSkipped,
                shareRankSkipped: () => lastShareRankSkipped);
            if (!unusedOk) waiting = 0;   // the roles not read: no [안 씀] judged — nothing waits for a chest
            if (ev.Count > 0) { foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true); _unusedWorld.Dirty = true; UnusedSave(); }
            var run = UMove;
            foreach (var d in deferred) if (run.Said.Add(AIUnusedMove.FormatDeferred(d))) AddEventRecord(EventRecord.StorageGearMoveDeferred(d), force: true);
            if (mainId != null) UnusedWaitBoard.Shared.Set(mainId, me, waiting, ms);
            if (waiting > 0) { if (run.Said.Add("wait:" + waiting)) { AddEventRecord(EventRecord.StorageUnusedNoRoom(waiting), force: true); AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: {waiting} 안씀 piece(s) wait — no [안 씀] room, no empty spare (Q5 (a): one chest may be placed)"); } }
            else run.Said.RemoveWhere(s => s.StartsWith("wait:", StringComparison.Ordinal));
            if (moves.Count > 0) AIPlayerSpikeMod.Log($"UNUSED-MOVE {me} {label}: {string.Join(" · ", moves.ConvertAll(m => m.Text))}");
            return moves;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the gear moves failed (none now)", e); return none; }
    }

    // T1 · T2 · ① · ②: the moves as the tidy's store steps (kind tidy, put in by the caller): "store <item> 1 chest:x,y slot=<n>"
    internal static List<PlanStep> UnusedSteps(World server, Entity player, string label, ICollection<string> failed)
    {
        var res = new List<PlanStep>();
        if (!AITestSwitches.ChestSortActive) return res;
        var run = UMove;
        if (run.Steps.Count > 64) run.Steps.Clear();
        foreach (var mv in UnusedBagMoves(server, player, label, failed))
        {
            var st = new PlanStep("store", mv.Item, 1, mv.To, slot: mv.Slot);
            run.Steps[st] = mv; res.Add(st);
        }
        return res;
    }
    // a tidy step with a slot done (ShareAfterDone): the move it was
    internal static void UnusedStepDone(World server, Entity player, PlanStep st)
    {
        if (!AITestSwitches.ChestSortActive || st == null) return;
        var run = UMove;
        if (!run.Steps.TryGetValue(st, out var mv)) return;
        run.Steps.Remove(st);
        if (mv.Value == Judge.Share && !string.IsNullOrEmpty(st.Where)) mv.To = st.Where;   // 고침 2 (code-review-3 중-2): a 나눔 step re-picked to another gear chest — said and looked for where it went
        UnusedMoved(server, player, mv, true, true);
    }

    // 고침 2 (code-review-3 중-1 · 중-2, HEAD 결정): the start gate of a gear move's tidy step (StoreRouteGate, before CodeStoreRecheck) — the four
    // and the guards again (Core AIUnusedMove.StepCheck); not the same → not put, the mark settled by the H4 rule (GearJudged.Look: followed /
    // taken back / gone), a guarded piece's mark goes (as BagMoves), a plan's piece waits; an 안씀 step whose [안 씀] is full now → not put, the
    // mark stays, never re-picked (keepWhere: CodeStoreRecheck is not asked for an 안씀 step). true: the step passed over (the caller returns)
    internal static bool UnusedStepGate(World server, Entity player, PlanStep st, out bool keepWhere)
    {
        keepWhere = false;
        if (!AITestSwitches.ChestSortActive || st == null) return false;
        var run = UMove;
        if (!run.Steps.TryGetValue(st, out var mv)) return false;
        keepWhere = !AIUnusedMove.Repick(mv);
        try
        {
            var f = AIUnusedGearFacts.Read(server, player, false, out _);
            bool read = !f.Unread.Contains(f.Me);
            var now = read ? f.Pieces.Find(p => p.At == GearAt.Bag && p.Owner == f.Me && p.Slot == mv.Slot) : null;
            bool room = true;
            if (mv.Value == Judge.Unused) { AIShare.UnusedMainRoles(server, out string mainId); room = mainId != null && AIUnusedMove.RoomAt(AIChestSortBase.Rows(mainId, out _), mv.ToKey); }
            var why = read ? AIUnusedMove.StepCheck(mv, now, room) : AIUnusedMove.StepWhy.Gone;
            if (why == AIUnusedMove.StepWhy.Go)
            {
                if (mv.Value == Judge.Unused && AIPlanCode.TileOf(st.Where, out int ux, out int uy) && AIWayLayer.Memory.ChestRank(new int2(ux, uy)) > 0)
                {
                    run.Steps.Remove(st);
                    AIPlayerSpikeMod.Log($"UNUSED-MOVE {f.Me}: step '{st.Text}' skipped at start — [안 씀] chest {st.Where} has failed way rank");
                    S._shareWalkDirty = true;
                    if (AIPlanShare.AfterSoft(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { S._planNext = true; return true; }
                    OnGoalEnded(server, player, "goal_done", st.Text + AIPlanShare.ReportMark(AIPlanShare.Tidy), $"장비 옮기기 보류 — [안 씀] 상자 {st.Where} 접근 실패 기록", S.Plan.Source);
                    return true;
                }
                return false;
            }
            run.Steps.Remove(st);
            var j = UnusedJudged();
            if (j != null && read)
            {
                var ev = j.LookNotes(f.Pieces, f.Me, false, null, UnusedUnix, f.NotRead);
                if (why == AIUnusedMove.StepWhy.Guarded && j.Get(mv.Key)?.Value == mv.Value) { j.Forget(mv.Key); ev.Add(new GearMarkClearedNote(GearClearReason.Guarded, mv.Item, true, mv.Slot)); }
                foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true);
                if (ev.Count > 0) { _unusedWorld.Dirty = true; UnusedSave(); }
            }
            AddEventRecord(EventRecord.StorageGearStepSkipped(mv.Item, mv.Slot, why, read), force: true);
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {f.Me}: step '{st.Text}' passed over at its start — {why}{(read ? "" : " (my bag not read)")}");
            S._shareWalkDirty = true;
            if (AIPlanShare.AfterSoft(S.Plan.HasNext) == AIPlanShare.SoftNext.NextStep) { S._planNext = true; return true; }
            OnGoalEnded(server, player, "goal_done", st.Text + AIPlanShare.ReportMark(AIPlanShare.Tidy), $"장비 옮기기 넣지 않음 — {AIUnusedMove.StepWord(why)}", S.Plan.Source);
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("unused: the gear step's start check failed (the step as planned, its chest kept)", e); keepWhere = true; return false; }
    }

    // T3 · ⑥: the moves as idle tidy rows (item, 1, chest) — kept to find the slot when one is picked (2 s)
    internal static List<(string item, int count, string where)> UnusedRows(World server, Entity player, bool wait, ICollection<string> failed, float now)
    {
        var res = new List<(string item, int count, string where)>();
        if (!AITestSwitches.ChestSortActive) return res;
        var run = UMove; string label = wait ? "⑥" : "T3";
        string planSig = AIUnusedGear.PlanUseSig(S.Plan);
        if (run.RowsFor != label || run.RowsPlanSig != planSig || now - run.RowsAt >= UnusedRowsSeconds) { run.Rows = UnusedBagMoves(server, player, label, failed); run.RowsAt = now; run.RowsFor = label; run.RowsPlanSig = planSig; }
        foreach (var mv in run.Rows) if (failed == null || !failed.Contains(mv.Item)) res.Add((mv.Item, 1, mv.To));
        return res;
    }
    // Returns the verified slot for a picked idle gear row (-1 non-gear, -2 ineligible/stale so never another piece of that name).
    internal static int UnusedRowSlot(World server, Entity player, string item, string where)
    {
        if (!AITestSwitches.ChestSortActive) return -1;
        var run = UMove; run.Picked = null; bool any = false;
        GearFacts facts = null; bool read = false;
        foreach (var mv in run.Rows)
        {
            if (mv.Item != item || mv.To != where) continue;
            any = true;
            if (facts == null) { facts = AIUnusedGearFacts.Read(server, player, false, out _); read = !facts.Unread.Contains(facts.Me); }
            if (!read) continue;
            var now = facts.Pieces.Find(p => p.At == GearAt.Bag && p.Owner == facts.Me && p.Slot == mv.Slot);
            if (AIUnusedMove.StepCheck(mv, now, true) == AIUnusedMove.StepWhy.Go) { run.Picked = mv; return mv.Slot; }
        }
        if (any) run.RowsAt = -1e9f;   // read the moves again at the next look
        return any ? -2 : -1;
    }
    // the idle tidy errand (T3 · ⑥) was applied / ended (AIShare.TidyErrandApplied / Ended): the move it carries, then its end
    internal static void UnusedRowApplied(string item, string where)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var run = UMove; run.Doing = run.Picked != null && run.Picked.Item == item && run.Picked.To == where ? run.Picked : null;
    }
    internal static void UnusedRowEnded(bool ok)
    {
        if (!AITestSwitches.ChestSortActive) return;
        var run = UMove; var mv = run.Doing; run.Doing = null; run.RowsAt = -1e9f;
        if (mv == null || !AIGoalCountSources.Current(out var server, out var player)) return;
        UnusedMoved(server, player, mv, ok, false);   // the tidy event said where it went
    }
    internal static void UnusedRowYield()
    {
        if (!AITestSwitches.ChestSortActive) return;
        UMove.Doing = null;
    }

    // a move ended: done → 안씀 the mark ends (4-4: a [안 씀] chest's pieces have no record); 나눔 the chest's piece (the same item, variation,
    // durability, no record of its own first) is 씀(나눔), the bag record goes (2-7). Not done: the mark stays (the next tidy tries again)
    private static void UnusedMoved(World server, Entity player, GearMove mv, bool ok, bool say)
    {
        string me = AIAgent.Cur?.Name ?? "";
        if (!ok) { AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: {mv.Text} not done — the mark stays"); return; }
        try
        {
            var j = UnusedJudged(); if (j == null) return;
            var e = j.Get(mv.Key);
            if (e == null || e.Value != mv.Value) { AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: {mv.Text} done — its record changed meanwhile, left"); return; }
            long unix = UnusedUnix; string tile = AIPlanCode.TileOf(mv.To, out int x, out int y) ? $"{x},{y}" : mv.To;
            if (mv.Value == Judge.Unused)
            {
                j.Forget(mv.Key);
                if (say) AddEventRecord(EventRecord.StorageGearMoved(mv.Item, mv.Slot, tile, false), force: true);
            }
            else
            {
                var f = AIUnusedGearFacts.Read(server, player, true, out _);
                var cp = AIUnusedMove.SharedPiece(f.Pieces, x, y, mv.Item, mv.Variation, mv.Dur, j);
                if (cp != null) j.SharedInto(mv.Key, cp, AIUnusedGear.KindBest(f.Pieces, cp.Kind), unix); else j.Forget(mv.Key);
                if (say) AddEventRecord(EventRecord.StorageGearMoved(mv.Item, mv.Slot, tile, true), force: true);
                if (cp == null) AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: {mv.Item} shared into {tile} but no piece of it found there — the bag record goes (no 씀(나눔))");
            }
            _unusedWorld.Dirty = true; UnusedSave();
            AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: {mv.Text} done");
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("unused: the move's ledger failed", ex); }
    }
}
