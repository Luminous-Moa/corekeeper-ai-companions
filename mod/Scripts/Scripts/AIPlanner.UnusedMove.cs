// AIPlanner — 안 쓰는 물건 정리 X7a (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 5-1 · 3-3; 묶음 ③): the marked bag gear moved, slot by slot —
// the moves of this member's 안씀 / 나눔 marks (Core AIUnusedMove.BagMoves after GearJudged.Look), put in as the tidy's store steps
// by AIShare.TidySteps ("store <item> 1 chest:x,y slot=<n>", kind tidy). 안씀 → the nearest [안 씀]
// with room, else an empty spare made [안 씀] (3-3, one per base at a time), else waiting;
// 나눔 → the gear chest DepositChestIn picks (K5's roles; none: it stays, never [안 씀]). The confirmed
// store moves the record into the chest (AIPlanner.UnusedCarry.cs UnusedMovedIn); a step done only says so. Everything returns 'as before' (nothing) unless AITestSwitches.ChestSortActive.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIPlanner
{
    private sealed class UnusedMoveRun
    {
        public readonly Dictionary<PlanStep, GearMove> Steps = new Dictionary<PlanStep, GearMove>();
        public readonly HashSet<string> Said = new HashSet<string>(StringComparer.Ordinal);
    }
    private static readonly Dictionary<string, UnusedMoveRun> _unusedMoveRuns = new Dictionary<string, UnusedMoveRun>(StringComparer.Ordinal);
    private static UnusedMoveRun UMove { get { string n = AIAgent.Cur?.Name ?? ""; if (!_unusedMoveRuns.TryGetValue(n, out var r)) _unusedMoveRuns[n] = r = new UnusedMoveRun(); return r; } }

    // this member has a 안씀 / 나눔 mark of its own bag (cheap: no read)
    private static bool UnusedHasMarks(GearJudged j, string me)
    {
        if (j == null) return false;
        foreach (var kv in j.All) if (GearJudged.IsBagOf(kv.Key, me) && (kv.Value.Value == Judge.Unused || kv.Value.Value == Judge.Share)) return true;
        return false;
    }

    // The marked gear moves in the main base. Failed items of this plan are excluded.
    internal static List<GearMove> UnusedBagMoves(World server, Entity player, string label, ICollection<string> failed, Action<GearPiece, ChestBlock> blocked, AITunnel.MaterialPlans materialPlans, out int unusedWaiting, ChestSlotReserve reserve)
    {
        unusedWaiting = 0;
        var none = new List<GearMove>();
        if (!AITestSwitches.ChestSortActive || server == null) return none;
        try
        {
            var j = UnusedJudged(); string me = AIAgent.Cur.Name ?? "";
            if (!UnusedHasMarks(j, me)) return none;
            float3 at = AIBody.Pos(server, player);
            if (!AIShare.CanTidyAt(at.x, at.z)) return none;   // outside the main base tidy range the marks wait (5-1)
            var roles = AIShare.UnusedMainRoles(server, out string mainId);
            List<SortChest> rows = null; bool live = false;
            if (mainId != null) rows = AIChestSortBase.Rows(mainId, out live);
            bool unusedOk = roles != null && live && rows != null;
            var f = AIUnusedGearFacts.Read(server, player, false, out _);
            if (f.Unread.Contains(f.Me)) blocked?.Invoke(null, ChestBlock.Unknown("정리할 장비 상태를 확인하지 못함"));
            var ev = j.LookNotes(f.LedgerPieces(), f.Me, f.ChestsRead, UnusedUnix, f.Unread);
            UnusedRoom unusedRoom = null;
            Func<SortChest> unusedTo = null;
            if (unusedOk)
            {
                unusedRoom = new UnusedRoom(rows, roles, at.x, at.z, (cx, cy) => AIWayLayer.Memory.ChestRank(new int2(cx, cy)));
                unusedTo = AIUnusedMove.UnusedTo(unusedRoom, () => AIShare.UnusedTakeSpare(mainId, rows, roles, reserve));
            }
            var main = AIShareBases.Main(AIShare.SharedBases());
            bool shareMissReported = false;
            Func<GearPiece, string> shareTo = p =>
            {
                shareMissReported = false;
                if (!Enum.TryParse(p.Item, out ObjectID id))
                {
                    blocked?.Invoke(p, ChestBlock.Unknown("나눔 대상 확인 불가"));
                    shareMissReported = true;
                    return null;
                }
                var misses = blocked == null ? null : new ChestBlocks();
                var spot = AIShare.DepositChestInInternal(server, player, id, at.x, at.z, main, materialPlans: materialPlans, maxRank: 2, onRankSkipped: v => shareMissReported = v, blocks: misses, reserve: reserve, mainOwnedOnly: true);
                if (spot == null && misses != null)
                {
                    blocked(p, misses.Summary(true, "나눔", UnixNow));
                    shareMissReported = true;
                }
                if (spot != null) reserve?.Reserve(spot, 1, AIShare.StackOf(id));
                return spot?.Key;
            };
            var deferred = new List<GearMoveDeferredNote>();
            var moves = AIUnusedMove.BagMovesStructured(j, f.Pieces, f.Me, unusedTo, shareTo, failed, ev, out int waiting, deferred,
                unusedRankSkipped: p =>
                {
                    string unusedTag = ChestRoleFact.UnusedAt(1).Text;
                    blocked?.Invoke(p, unusedRoom != null && unusedRoom.Count > 0
                        ? ChestBlock.FromErrand(ErrandFailKind.ChestFull, $"{unusedTag} 상자에 남은 자리 없음")
                        : ChestBlock.Unknown($"{unusedTag} 장비를 넣을 상자를 확인하지 못함"));
                    return false;
                },
                shareRankSkipped: () => shareMissReported);
            if (!unusedOk) waiting = 0;   // the roles not read: no [안 씀] judged — nothing waits for a chest
            foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true);
            if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
            var run = UMove;
            foreach (var d in deferred) if (run.Said.Add(AIUnusedMove.FormatDeferred(d))) AddEventRecord(EventRecord.StorageGearMoveDeferred(d), force: true);
            if (waiting > 0) unusedWaiting = waiting;
            else run.Said.RemoveWhere(s => s.StartsWith("wait:", StringComparison.Ordinal));
            if (moves.Count > 0) AIPlayerSpikeMod.Log($"UNUSED-MOVE {me} {label}: {string.Join(" · ", moves.ConvertAll(m => m.Text))}");
            return moves;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("unused: the gear moves failed (none now)", e);
            blocked?.Invoke(null, ChestBlock.Unknown("장비 정리 준비 상태를 확인하지 못함"));
            return none;
        }
    }

    internal static List<PlanStep> UnusedSteps(World server, Entity player, string label, ICollection<string> failed, List<ChestBlock> missedBlocks, List<EventRecord> missedEvents, out Action emitWaiting, AITunnel.MaterialPlans materialPlans, ChestSlotReserve reserve)
    {
        emitWaiting = null;
        var res = new List<PlanStep>();
        if (!AITestSwitches.ChestSortActive) return res;
        var run = UMove;
        if (run.Steps.Count > 64) run.Steps.Clear();
        void ReportMiss(GearPiece p, ChestBlock reason)
        {
            if (p != null) reason = reason.WithWords($"{p.Item} 가방 칸 {p.Slot} — {reason.Words}");
            missedEvents.Add(EventRecord.StorageTidyNoChest(p?.Item, p == null ? 0 : 1, null, reason: reason.Words));
            missedBlocks.Add(reason);
        }
        var moves = UnusedBagMoves(server, player, label, failed, ReportMiss, materialPlans, out int waiting, reserve);
        foreach (var mv in moves)
        {
            var st = new PlanStep("store", mv.Item, 1, mv.To, slot: mv.Slot);
            run.Steps[st] = mv; res.Add(st);
        }
        if (waiting > 0)
        {
            bool hasUnusedChest = false;
            try
            {
                var roles = AIShare.UnusedMainRoles(server, out string mainId);
                if (roles != null && mainId != null)
                {
                    var rows = AIChestSortBase.Rows(mainId, out bool live);
                    if (live && rows != null) hasUnusedChest = AIUnusedMove.HasAnyUnusedChest(rows, roles);
                }
            }
            catch { }
            string me = AIAgent.Cur?.Name ?? "";
            emitWaiting = () =>
            {
                if (run.Said.Add("wait:" + waiting + ":" + (hasUnusedChest ? "1" : "0")))
                {
                    AddEventRecord(EventRecord.StorageUnusedNoRoom(waiting, hasUnusedChest: hasUnusedChest, inBag: true), force: true);
                    AIPlayerSpikeMod.Log($"UNUSED-MOVE {me}: {waiting} 안씀 piece(s) wait — no [안 씀] room, no empty spare");
                }
            };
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
        UnusedMoved(mv);
    }

    // 고침 2 (code-review-3 중-1 · 중-2, HEAD 결정): the start gate of a gear move's tidy step (StoreRouteGate, before CodeStoreRecheck) — the four
    // and the guards again (Core AIUnusedMove.StepCheck); not the same → not put, the mark settled by the ledger (GearJudged.Look: followed /
    // taken back / gone), a guarded piece's mark goes (as BagMoves), a plan's piece waits; an 안씀 step whose [안 씀] is full now → not put, the
    // mark stays, never re-picked (keepWhere: CodeStoreRecheck is not asked for an 안씀 step); the piece judged otherwise since the step was made → not put;
    // the chest it goes to became [안 씀] (a 나눔 step) or is it no more (an 안씀 step) → not put, the mark stays.
    // true: the step passed over (the caller returns)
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
            var roles = AIShare.UnusedMainRoles(server, out _, out var rows);
            if (mv.Value == Judge.Unused) room = AIUnusedMove.RoomAt(rows, mv.ToKey);
            var why = read ? AIUnusedMove.StepCheck(mv, now, room) : AIUnusedMove.StepWhy.Gone;
            var j = UnusedJudged();
            if (why == AIUnusedMove.StepWhy.Go && j != null && j.Get(mv.Key)?.Value != mv.Value) why = AIUnusedMove.StepWhy.Decided;
            if (why == AIUnusedMove.StepWhy.Go && roles != null && AIPlanCode.TileOf(st.Where, out int tx, out int ty) && AIStoreRoute.RowAt(rows, tx, ty) is SortChest to
                && roles.IsUnused(to.Key) != (mv.Value == Judge.Unused)) why = AIUnusedMove.StepWhy.RoleChanged;
            if (why == AIUnusedMove.StepWhy.Go) return false;
            run.Steps.Remove(st);
            if (j != null && read)
            {
                var ev = j.LookNotes(f.LedgerPieces(), f.Me, f.ChestsRead, UnusedUnix, f.Unread);
                if (why == AIUnusedMove.StepWhy.Guarded && j.Get(mv.Key)?.Value == mv.Value) { j.Forget(mv.Key); ev.Add(new GearMarkClearedNote(GearClearReason.Guarded, mv.Item, true, mv.Slot)); }
                foreach (var e in ev) AddEventRecord(EventRecord.StorageGearMarkCleared(e), force: true);
                if (j.TakeChanged()) { _unusedWorld.Dirty = true; UnusedSave(); }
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

    // the store was confirmed before this (UnusedMovedIn): the ledger has it. A piece on its way from a chest was said there
    private static void UnusedMoved(GearMove mv)
    {
        if (mv.Moving) return;
        string tile = AIPlanCode.TileOf(mv.To, out int x, out int y) ? $"{x},{y}" : mv.To;
        AddEventRecord(EventRecord.StorageGearMoved(mv.Item, mv.Slot, tile, mv.Value == Judge.Share), force: true);
        AIPlayerSpikeMod.Log($"UNUSED-MOVE {AIAgent.Cur?.Name ?? ""}: {mv.Text} done");
    }
}
