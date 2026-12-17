// 상자분류정리 K3 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 2-4 · 3-1 ~ 3-7 · 7-2 K3): the game side of 'one more chest or
// not' — the facts of a place / craft of a chest inside a base (the base stock table's rows through AIChestSortBase, what it would be
// for, another member's placing) put to Core AIChestSort.PlaceAllowed. Everything returns 'as before' (an unchecked Allow, the count as
// asked) unless AITestSwitches.ChestSortActive (default on unless chestsort.off exists): off, no fact is read, nothing is logged.
//
// The API (3-4 · 3-5; 기지 설계 확장 B9 calls it in this order — its spot (AIPlaces.Target) → ChestPlaceCheck → AIShareBoard.PlaceCheck →
// the place skill; a skip wins over a free spot B9 kept):
//   SortScope(x, y)                                   → None (off / outside every base) · Full (the main base) · CapOnly (an outpost)
//   ChestPlaceCheck(server, player, goal, x, y)       → a place goal of a chest at tile (x, y) (AIPlaces.ShareSkip; B9's spot)
//   ChestCraftCheck(server, player, craft, laterPlaces[, laterSteps]) → a plan's craft step of a chest (the base of its first later place)
//   ChestPlaceCheckAt(server, player, x, y, craft[, item, count, source]) → a place / craft with no goal (B9's own path, the store goal's
//                                                       chest path 3-7, the host's /ai goal, the test commands)
//   ChestPlacingBegin(d) / ChestPlaced(x, y)          → 2-3 '놓는 중 1개' (Core ChestPlacingBoard): begun when allowed, ended when placed
// The decision: Allow / Count (0 or 1 when Checked) / Group (the new chest's role; -1 in K3) / Why (the event words) / Log / BaseId.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

public static partial class AIShare
{
    // 2-4: the one place the scope is decided (사용자 답 N6 기다림: an outpost → CapOnly; change that branch for 'outposts sorted too')
    // 검수 review-k34 B2: every scope question (Judge: checked or not, RolesFor · RolesCommand: roles or not) comes here — the base's scope is
    // ScopeOfBase, the one line to change for N6
    public static ChestSortScope SortScope(float x, float y)
    {
        if (!AITestSwitches.ChestSortActive || !AIChestSortBase.BaseAt(x, y, out var b)) return ChestSortScope.None;
        return ScopeOfBase(b);
    }
    public static ChestSortScope ScopeOfBase(ShareBase b) => !AITestSwitches.ChestSortActive ? ChestSortScope.None : AIChestSort.ScopeOf(true, b.Main, !b.Main);

    // a chest item (InventoryAutoTransferEnabledCD, not a station: AIBase.IsChestItem)
    public static bool IsChestItem(World server, ObjectID id) { try { return AIBase.IsChestItem(server, id); } catch { return false; } }
    // a plan step that crafts / places a chest (a code step is none: the caller leaves code steps out)
    public static ChestStepKind ChestStepOf(World server, PlanStep st)
    {
        if (st == null || server == null) return ChestStepKind.None;
        bool craft = st.Do == AIGoalKinds.Of(GoalKind.Craft).WireName, place = st.Do == AIGoalKinds.Of(GoalKind.Place).WireName;
        if (!craft && !place) return ChestStepKind.None;
        if (!AIBrain.TryItemPublic(st.Item ?? "", out ObjectID id, out _) || !IsChestItem(server, id)) return ChestStepKind.None;
        return craft ? ChestStepKind.Craft : ChestStepKind.Place;
    }

    // 3-2: a place goal of a chest whose spot is (x, y) — the goal's source says host or not; its later store steps (the plan it is a
    // step of) say what it would be for
    public static ChestPlaceDecision ChestPlaceCheck(World server, Entity player, AIGoal g, int x, int y, bool readOnly = false)
    {
        if (g == null) return new ChestPlaceDecision();
        if (!AITestSwitches.ChestSortActive) return new ChestPlaceDecision { Count = g.count };
        bool host = !(g.source ?? "").StartsWith("llm:", StringComparison.Ordinal);
        List<PlanStep> later = null;
        try { var pl = AIPlanner.Cur.Plan; if (pl.Owns(g.source)) later = pl.Rest(); } catch { }
        return Judge(server, player, g.item, g.count, x, y, false, host ? "host" : null, later, countRepeat: !readOnly, ofPlan: true, readOnly: readOnly);
    }

    // 3-6: a craft step of a chest — asked at the base of the first later place (its where's tile, else the base I stand in), else the
    // craft's own where (station:…@x,y; a station outside every base: not asked), else the main base (재검수 B'9)
    public static ChestPlaceDecision ChestCraftCheck(World server, Entity player, PlanStep craft, IList<PlanStep> laterPlaces, IList<PlanStep> laterSteps = null, bool received = false)
    {
        if (craft == null) return new ChestPlaceDecision();
        if (!AITestSwitches.ChestSortActive) return new ChestPlaceDecision { Count = craft.Count };
        if (!AIBrain.TryItemPublic(craft.Item ?? "", out ObjectID id, out _)) return new ChestPlaceDecision { Count = craft.Count };
        float x, y;
        var first = laterPlaces != null && laterPlaces.Count > 0 ? laterPlaces[0] : null;
        if (first != null) PlaceTile(server, player, first.Where, out x, out y);
        else if (AIPlanCode.TileOf(craft.Where, out int cx, out int cy)) { x = cx; y = cy; }
        else { var mb = AIShareBases.Main(SharedBases()); x = mb.X; y = mb.Y; }
        return Judge(server, player, id, Math.Max(1, craft.Count), x, y, true, null, laterSteps, true, !received);
    }
    // 3-6 1: a received plan whose first chest step is a place (검수 B2's #120 form) — at its where's base
    public static ChestPlaceDecision ChestPlaceStepCheck(World server, Entity player, PlanStep place, IList<PlanStep> laterSteps = null, bool received = false)
    {
        if (place == null) return new ChestPlaceDecision();
        if (!AITestSwitches.ChestSortActive || !AIBrain.TryItemPublic(place.Item ?? "", out ObjectID id, out _)) return new ChestPlaceDecision { Count = place.Count };
        PlaceTile(server, player, place.Where, out float x, out float y);
        return Judge(server, player, id, Math.Max(1, place.Count), x, y, false, null, laterSteps, true, !received);
    }

    // 3-5 · 3-7 · 3-2 · 3-6: a place (craft: false) or craft of a chest with no goal at tile (x, y). source: "host" (/ai goal), "test" (the
    // test commands), null (code: the store goal's chest path — no repeat count). item None: the wooden chest
    public static ChestPlaceDecision ChestPlaceCheckAt(World server, Entity player, int x, int y, bool craft, ObjectID item = ObjectID.None, int count = 1, string source = null)
    {
        if (!AITestSwitches.ChestSortActive) return new ChestPlaceDecision { Count = count };
        if (item == ObjectID.None) item = ObjectID.InventoryChest;
        return Judge(server, player, item, Math.Max(1, count), x, y, craft, source, null, source != null);
    }

    // 2-3 · 검수 B8: an allowed place / craft holds the base's one '놓는 중' for 60 s (another member's check counts it as an empty chest)
    public static void ChestPlacingBegin(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked || !d.Allow || string.IsNullOrEmpty(d.BaseId)) return;
        try { if (ChestPlacingBoard.Shared.Begin(d.BaseId, AIAgent.Cur.Name, d.Group, NowMs)) LogChest("placing", $"CHEST-PLACING {AIAgent.Cur.Name}: {d.BaseId} — one chest on its way (60 s)"); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: placing mark failed", e); }
    }
    // a decision that was taken — a place goal's check, a plan that was set (its marks), a craft step judged at its start, the host's / a test
    // command, the chest path's line taken; never a line offered nor an answer dropped. Allowed → the base's '놓는 중 1개'. Skipped with an
    // empty spare to give (3-1 1; review-k34 B1: PlaceAllowed gives one only while no chest of the group has room) → it becomes g's next chest
    public static void ChestTaken(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked) return;
        if (d.Allow) { ChestPlacingBegin(d); return; }
        if (d.Assign == null || d.AssignGroup < 1) return;
        try
        {
            var t = _roles?.Get(d.BaseId);
            if (t != null && AIChestSort.TakeSpare(t, d.Assign, d.AssignGroup, Unix))
            { AIPlayerSpikeMod.Log($"CHEST-ROLES {d.BaseId}: {d.Assign} → {t.Label(d.Assign)} (an empty spare given what the skipped chest was for)"); _rolesDirty = true; SaveRoles(); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: spare role failed", e); }
    }
    // 검수 review-k34 A2: a held Allow renews its mark (every 2 s while the goal places nothing yet); false: another member holds the base's
    // mark now — the caller turns the decision into a skip (true when not active / nothing to renew)
    public static bool ChestPlacingRenew(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked || !d.Allow || string.IsNullOrEmpty(d.BaseId)) return true;
        try { return ChestPlacingBoard.Shared.Begin(d.BaseId, AIAgent.Cur.Name, d.Group, NowMs); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: placing renew failed (kept)", e); return true; }
    }
    // Non-mutating check of whether another member currently holds this base's placing mark.
    public static bool CanRenewChestPlacingReadOnly(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked || !d.Allow || string.IsNullOrEmpty(d.BaseId)) return true;
        try { return ChestPlacingBoard.Shared.Others(d.BaseId, AIAgent.Cur.Name, NowMs) == 0; }
        catch { return true; }
    }
    // the chest this member just placed (AIPlace's new-chest branch): its base's '놓는 중' ends (K4 gives the new chest the g)
    public static void ChestPlaced(int x, int y)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            AIBase.PrepChestPlaced();   // the chest a store goal's preparation took out, if it was that one, is placed
            if (!AIChestSortBase.BaseAt(x, y, out var b)) return;
            string me = AIAgent.Cur.Name;
            if (ChestPlacingBoard.Shared.Others(b.Id, me, NowMs) > 0) return;   // another member's mark: not mine to end
            int g = ChestPlacingBoard.Shared.Placed(b.Id, me, NowMs);
            // K4 2-3 (검수 B8): the g the check gave goes with the placed tile; the row's first sync makes it g's next chest (OnAdded)
            if (g >= 1) { if (_placedG.Count > 32) _placedG.Clear(); _placedG[PlacedKey(b.Id, x, y)] = (g, NowMs); }
            AIPlayerSpikeMod.Log($"CHEST-PLACED {me}: chest at ({x},{y}) in {b.Id} — the placing mark ends{(g >= 1 ? $"; its role {(g == AIUnusedMove.PlacedMark ? "[안 씀]" : ChestGroup.Name(g))}" : "")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: placed note failed", e); }
    }

    // 3-7 2: the store goal's 'place a chest from the bag' line — offered only when a chest may be placed here, or the bag's chest is the one
    // a store goal's chest preparation took out (still in the bag) and the base has no empty chest (AIChestSort.PrepPlaceGo; true: as before). Offering
    // only checks: the line is built at every decision and the model may not take it, so no '놓는 중' mark here (HEAD 지시 2026-11-15) —
    // that begins when the line is taken (ChestPrepPlaceTaken, the place skill's start)
    public static bool ChestPrepPlaceOk(World server, Entity player, ObjectID chest)
    {
        if (!AITestSwitches.ChestSortActive) return true;
        try
        {
            float3 p = AIBody.Pos(server, player);
            var d = Judge(server, player, chest, 1, p.x, p.z, false, null, null, false);
            if (!d.Checked) return true;
            bool go = AIChestSort.PrepPlaceGo(d, AIBase.PrepChestOut(server, player, chest));   // the chest the preparation took out: placed though skipped
            LogChest("prep-place", $"BASE {AIAgent.Cur.Name}: chest path place line {(go ? "offered" : "not offered")}{(go && !d.Allow ? " (the chest the preparation took out)" : "")} — {d.Log}");
            return go;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: chest path place check failed (as before)", e); return true; }
    }
    // 3-7 2: that line was taken (PlaceSkill.Start under a store goal): asked again now — allowed: the base's '놓는 중 1개' begins; skipped
    // meanwhile (another member began one, a chest emptied): false with the words, the skill fails and nothing is placed — but the chest the
    // preparation took out is placed while PrepPlaceGo holds (no mark begins: the check skipped) (true: as before)
    public static bool ChestPrepPlaceTaken(World server, Entity player, ObjectID chest, out string why)
    {
        why = "";
        if (!AITestSwitches.ChestSortActive) return true;
        try
        {
            float3 p = AIBody.Pos(server, player);
            var d = Judge(server, player, chest, 1, p.x, p.z, false, null, null, false);
            if (!d.Checked) return true;
            bool prepOut = !d.Allow && AIChestSort.PrepPlaceGo(d, AIBase.PrepChestOut(server, player, chest));   // the chest the preparation took out: placed though skipped
            AIPlayerSpikeMod.Log($"BASE {AIAgent.Cur.Name}: chest path place taken — {(d.Allow ? "placing" : prepOut ? "placing the chest the preparation took out" : "not placed")}: {d.Log}");
            ChestTaken(d);   // the line was taken: allowed → the mark; skipped → a spare may take the group (review-k34 B1)
            if (d.Allow) return true;
            if (prepOut) return true;
            why = d.Why;
            return false;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: chest path place taken check failed (as before)", e); return true; }
    }
    // 3-7 3: the store goal's 'make a chest' target (AIBase.ChestTarget) — at the base I stand in, else the main base (true: as before)
    // 보관base-통합 (A11): a store whose where is the base words is the main base's wherever I stand — the base from the one 'store where →
    // base' rule (StoreBase); any other where as before (the base I stand in)
    public static bool ChestPrepCraftOk(World server, Entity player, ObjectID chest, string where = null)
    {
        if (!AITestSwitches.ChestSortActive) return true;
        try
        {
            float3 p = AIBody.Pos(server, player);
            ShareBase b;
            if (!(AIInventory.IsBaseWhere(where) && StoreBase(server, player, where, out b))) b = StandingBase(p.x, p.z);
            var d = Judge(server, player, chest, 1, b.X, b.Y, true, null, null, false);
            if (!d.Checked) return true;
            LogChest("prep-craft", $"BASE {AIAgent.Cur.Name}: chest path craft target {(d.Allow ? "kept" : "dropped")} — {d.Log}");
            return d.Allow;   // checks only, as the place line: the chest made is placed through that line (ChestPrepPlaceTaken marks it)
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: chest path craft check failed (as before)", e); return true; }
    }

    /// <summary>
    /// 기지 넓히기 1차 X5 (plan-6 HEAD 덧붙임 ②·③): the widen store's chest check — PlaceAllowed on the main base's table with want = the dug
    /// blocks to put in (Core WidenPlaceFacts; not T1's want, which KeepFor would take them out of); the decision taken (ChestTaken: allowed →
    /// the base's '놓는 중', a spare given [블록]). blockTiles: the chests of the role [블록]. Not judged (off, no table, outside a base): not Checked.
    /// </summary>
    public static ChestPlaceDecision WidenChestCheck(World server, Entity player, ObjectID chest, ObjectID block, int want, out HashSet<(int x, int y)> blockTiles)
    {
        blockTiles = new HashSet<(int x, int y)>();
        var none = new ChestPlaceDecision { Count = 1 };
        if (!AITestSwitches.ChestSortActive || server == null) return none;
        try
        {
            var mb = AIBase.WorldBase();
            if (!mb.set || !AIChestSortBase.BaseAt(mb.x, mb.y, out var b) || ScopeOfBase(b) == ChestSortScope.None) return none;
            var rows = AIChestSortBase.Rows(b.Id, out bool live);
            var roles = RolesFor(server, b, rows, live);
            if (ScopeOfBase(b) == ChestSortScope.Full && roles == null && _roles == null && NowMs < _rolesRetryMs) return none;
            if (roles != null) foreach (var r in rows) if (roles.Rank(r.Key, ChestGroup.Block) > 0) blockTiles.Add((r.X, r.Y));
            var f = AIBaseWiden.WidenPlaceFacts(rows, roles, live, b.Id, block.ToString(), want, StackOfName(server, block.ToString()), ChestPlacingBoard.Shared.Others(b.Id, AIAgent.Cur.Name, NowMs));
            return AIChestSort.PlaceAllowed(f);   // 기지 넓히기 1차 X13 (review-impl1 하7): ChestTaken by the store's pick only when it uses the decision
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: widen chest check failed (as off)", e); return none; }
    }

    // the world was left (AIPlayerSpikeMod's DisposeAll, beside AIShare.Clear): the static tables go — empty and unread while off, so no
    // log and nothing else changes then
    public static void ChestSortClear()
    {
        ChestPlacingBoard.Shared.Clear(); ChestSkipRepeat.Shared.Clear(); ChestPassLog.Shared.Clear(); _chestSaid.Clear();
        // K4: the world's roles (a change not saved yet is tried once more first), the placed g's, the rows' change marks
        if (_rolesDirty && _roles != null && _rolesWorld != null) SaveRoles();
        _roles = null; _rolesWorld = null; _rolesDirty = false; _rolesMemoryOnly = false; _rolesRetryMs = 0; _placedG.Clear(); AIChestSortBase.Clear();
        StoreRouteClear();   // K5: the frame cache, the said overflows, the host stores
        SortClear();         // K7: the members' sort runs, the lease, the memos, the chests' touches
        DeferClear();        // D-S1: the carried list in memory (its file stays)
    }

    // ---------------------------------------------------------------- K4 the roles (2-1 ~ 2-4)
    // one store per world, AIPlayers/<world>/chest-roles.json; read once, saved at every change (to .tmp, then Replace — as bases.json).
    // A file of another form: left unread and never saved over, the roles kept in memory only (review-k34 B4); an IO failure: roles none,
    // read again in 5 s.
    private static ChestRoleStore _roles; private static string _rolesWorld; private static bool _rolesDirty, _rolesMemoryOnly; private static long _rolesRetryMs;
    private static readonly Dictionary<string, (int g, long ms)> _placedG = new Dictionary<string, (int g, long ms)>(StringComparer.Ordinal);
    private static string PlacedKey(string baseId, int x, int y) => baseId + "|" + x + "," + y;
    private static long Unix => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static string RolesPath(string worldId) => System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "AIPlayers", worldId, ChestRoleStore.FileName);
    private static ChestRoleStore Roles(bool readOnly = false)
    {
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return null;
        if (_rolesWorld == w)
        {
            if (_roles != null) { if (!readOnly && _rolesDirty && NowMs >= _rolesRetryMs) SaveRoles(); return _roles; }
            if (NowMs < _rolesRetryMs) return null;   // the last read failed: roles none until it is read again
        }
        if (readOnly) return null;
        _rolesWorld = w; _rolesDirty = false; _roles = null; _rolesMemoryOnly = false;
        string path = RolesPath(w);
        try
        {
            bool waited = AIRecords.WaitPath(path, "chest-roles.json load");
            if (!waited)
            {
                _rolesRetryMs = NowMs + 5000;
                AIPlayerSpikeMod.Log($"CHEST-ROLES: {path} writer busy (roles none, read again in 5 s)");
                return null;
            }
            string text = "";
            if (System.IO.File.Exists(path)) text = System.IO.File.ReadAllText(path, System.Text.Encoding.UTF8);
            else if (System.IO.File.Exists(path + ".tmp"))
            {
                string tmpText = System.IO.File.ReadAllText(path + ".tmp", System.Text.Encoding.UTF8);
                if (AICharLoad.LooksWhole(tmpText)) text = tmpText;
            }
            var s = ChestRoleStore.Parse(text);
            if (s == null) { _roles = new ChestRoleStore(); _rolesMemoryOnly = true; AIPlayerSpikeMod.Log($"CHEST-ROLES: {path} is not a roles file of this form — left as it is (never saved over); the roles are kept in memory only"); return _roles; }
            _roles = s;
            AIPlayerSpikeMod.Log($"CHEST-ROLES: read {path} ({s.Bases.Count} bases)");
            return _roles;
        }
        catch (Exception e) { _rolesRetryMs = NowMs + 5000; AIPlayerSpikeMod.LogError($"CHEST-ROLES: {path} not read (roles none, read again in 5 s)", e); return null; }
    }
    private static void SaveRoles()
    {
        if (_roles == null || string.IsNullOrEmpty(_rolesWorld)) return;
        RoledDrop();
        if (_rolesMemoryOnly) { _rolesDirty = false; return; }
        string world = _rolesWorld;
        string path = RolesPath(world);
        var target = _roles;
        try
        {
            string text = target.Write();
            _rolesDirty = false;
            AIRecords.Writer.Replace(path, text, AIRecordWriter.Utf8, null, failedPath =>
            {
                if (ReferenceEquals(_roles, target) && _rolesWorld == world && string.Equals(path, failedPath, StringComparison.Ordinal))
                {
                    _rolesDirty = true;
                    _rolesRetryMs = NowMs + 5000;
                }
            });
        }
        catch (Exception e) { _rolesDirty = true; _rolesRetryMs = NowMs + 5000; AIPlayerSpikeMod.LogError($"CHEST-ROLES: {path} not saved (kept in memory, tried again)", e); }
    }
    // 2-4: only the main base has roles (SortScope Full); an outpost none (CapOnly). The roles follow the table's rows here (Sync)
    private static ChestRoleTable RolesFor(World server, ShareBase b, List<SortChest> rows, bool live)
    {
        if (ScopeOfBase(b) != ChestSortScope.Full) return null;   // review-k34 B2: the scope decides (now: the main base only)
        try
        {
            var st = Roles(); if (st == null) return null;
            MarkNear(rows);
            var t = st.Get(b.Id);
            var r = AIChestRoles.Sync(t, rows, live, (x, y) => TakePlacedG(b.Id, x, y), it => GroupOfName(server, it), it => StackOfName(server, it), Unix);
            if (r.Table != null && !ReferenceEquals(r.Table, t)) st.Bases[b.Id] = r.Table;   // review-k12 C9: Assign / OnAdded may give a new table
            if (r.Changed) { foreach (var l in r.Log) AIPlayerSpikeMod.Log($"CHEST-ROLES {b.Id}: {l}"); _rolesDirty = true; SaveRoles(); }
            return r.Table;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: roles failed (no roles)", e); return null; }
    }
    private static int TakePlacedG(string baseId, int x, int y)
    {
        string k = PlacedKey(baseId, x, y);
        if (!_placedG.TryGetValue(k, out var e)) return -1;
        _placedG.Remove(k);
        return NowMs - e.ms <= AIChestRoles.PendingMs ? e.g : -1;
    }
    private static int GroupOfName(World server, string item) => Enum.TryParse(item, out ObjectID id) ? AIChestSortFacts.Group(server, id) : 0;
    private static int StackOfName(World server, string item) => Enum.TryParse(item, out ObjectID id) ? AIChestSortFacts.Read(server, id).Stack : 1;
    // 2-2's ties: a chest within the craft button's 10 tiles of a station (광물·재료·블록), beside a cooking pot (음식) — the shared board's stations
    private static void MarkNear(List<SortChest> rows)
    {
        foreach (var c in rows)
        {
            c.NearStation = c.NearPot = false;
            foreach (var s in Board.Stations.Values)
            {
                float dx = s.X - c.X, dy = s.Y - c.Y; if (dx * dx + dy * dy > 100f) continue;
                if (s.Pot) c.NearPot = true; else c.NearStation = true;
            }
        }
    }

    // U2 · 7-2 K4: /ai 상자 용도 [뺌 x,y [풀기] | 정함 x,y <용도> | 다시] — the main base's roles: shown, a chest left out / back, a role set
    // by the host, the first roles again from the contents now
    private static void RolesCommand(World server, Entity player, string[] parts)
    {
        float3 p = AIBody.Pos(server, player);
        var b = StandingBase(p.x, p.z);
        if (ScopeOfBase(b) != ChestSortScope.Full) { AIPlayerSpikeMod.Reply($"상자 용도: {b.Label}은(는) 용도 정리를 하지 않음(본 기지만; 상자 늘리기 막기는 함)"); return; }
        var rows = AIChestSortBase.Rows(b.Id, out bool live);
        var t = RolesFor(server, b, rows, live);
        string op = parts.Length > 3 ? parts[3] : "", at = parts.Length > 4 ? parts[4] : "";
        string head = $"상자 용도 {b.Label}";
        if (op == "")
        {
            string text = t == null || !t.Assigned ? (live ? "아직 정하지 않음" : "상자 표를 아직 못 읽어 정하지 않음") : AIChestRoles.Text(t, rows);
            AIPlayerSpikeMod.Log($"CHEST-ROLES {b.Id}: shown — {text}");
            AIPlayerSpikeMod.Reply($"{head}: {text}");
            return;
        }
        if (t == null || !t.Assigned) { AIPlayerSpikeMod.Reply($"{head}: 상자 표를 아직 못 읽어 용도를 바꾸지 않음 — 조금 뒤 다시"); return; }
        var st = _roles; long unix = Unix; string done;
        if (op == "다시" || op == "again")
        {
            var a = AIChestRoles.Again(t, rows, live, it => GroupOfName(server, it), it => StackOfName(server, it), unix);
            if (a == null) { AIPlayerSpikeMod.Reply($"{head}: 상자 표가 지금 오래됐거나 기억 값이라 다시 정하지 않음 — 조금 뒤 다시"); return; }
            st.Bases[b.Id] = a; t = a; done = "지금 내용으로 다시 정함";
        }
        else
        {
            SortChest c = null;
            if (AIPlanCode.TileOf(at, out int x, out int y)) c = rows.Find(r => r.X == x && r.Y == y);
            if (c == null) { AIPlayerSpikeMod.Reply($"사용법: /ai 상자 용도 [뺌 x,y [풀기] | 정함 x,y 광물|블록|재료|음식|장비|설치물 | 다시] — '{at}'에 기지 상자가 없음"); return; }
            if (op == "뺌" || op == "keep")
            {
                bool back = parts.Length > 5 && (parts[5] == "풀기" || parts[5] == "off");
                t = AIChestRoles.SetKeep(t, rows, c.Key, !back, unix);
                done = back ? $"{c.X},{c.Y} 정리에 다시 넣음(여분)" : $"{c.X},{c.Y} 정리에서 뺌";
                if (back) { var rv = AIChestRoles.Revive(t, rows, live, it => GroupOfName(server, it), it => StackOfName(server, it), unix); if (!ReferenceEquals(rv, t)) { t = rv; done += " · 남은 용도가 없어 지금 내용으로 다시 정함"; } }   // 실기 live-result C3
                st.Bases[b.Id] = t;
            }
            else if (op == "정함" || op == "set")
            {
                int g = AIChestRoles.GroupOfWord(parts.Length > 5 ? parts[5] : "");
                if (g == 0) { AIPlayerSpikeMod.Reply("사용법: /ai 상자 용도 정함 x,y 광물|블록|재료|음식|장비|설치물"); return; }
                t = AIChestRoles.HostSet(t, c.Key, g, unix); st.Bases[b.Id] = t;
                done = $"{c.X},{c.Y}을(를) [{ChestGroup.Name(g)}] 첫 상자로 정함";
            }
            else if (op == "안씀" || op == "unused")   // 안 쓰는 물건 정리 X3 (design 3-2 · 3-3): [안 씀] set / lifted (off: the usage, as before)
            {
                bool back = parts.Length > 5 && (parts[5] == "풀기" || parts[5] == "off");
                t = AIChestRoles.SetUnused(t, rows, c.Key, !back, unix);
                done = back ? $"{c.X},{c.Y} [안 씀] 풂(여분) — 그 안 장비는 정리가 장비 상자로" : $"{c.X},{c.Y}을(를) [안 씀] 상자로 정함 — 장비 아닌 물건은 정리가 용도 상자로";
                st.Bases[b.Id] = t;
            }
            else { AIPlayerSpikeMod.Reply("사용법: /ai 상자 용도 [뺌 x,y [풀기] | 정함 x,y 광물|블록|재료|음식|장비|설치물 | 다시]"); return; }
        }
        _rolesDirty = true; SaveRoles();
        string now = AIChestRoles.Text(t, rows);
        AIPlayerSpikeMod.Log($"CHEST-ROLES {b.Id}: host {op} {at} — {done}; {now}");
        AIPlayerSpikeMod.Reply($"{head}: {done} — {now}");
    }

    // ---------------------------------------------------------------- inside
    // Resolves a chest place where to target coordinates matching AIPlaceGoal.Resolve(..., place: true) without mixing main base and outposts.
    private static void PlaceTile(World server, Entity player, string where, out float x, out float y)
    {
        string w = (where ?? "").Trim();
        if (AIBasePick.Parse(w, out bool pickMain, out int px, out int py))
        {
            if (pickMain) { var mb = AIShareBases.Main(SharedBases()); x = mb.X; y = mb.Y; return; }
            x = px; y = py; return;
        }
        if (string.Equals(w, "core", StringComparison.OrdinalIgnoreCase)
            || string.Equals(w, "farm", StringComparison.OrdinalIgnoreCase)
            || w.StartsWith("plan:", StringComparison.OrdinalIgnoreCase)
            || w.StartsWith("base:", StringComparison.OrdinalIgnoreCase))
        {
            var mb = AIShareBases.Main(SharedBases());
            x = mb.X; y = mb.Y; return;
        }
        if (string.Equals(w, "here", StringComparison.OrdinalIgnoreCase))
        {
            float3 hp = AIBody.Pos(server, player);
            x = hp.x; y = hp.z; return;
        }
        if (AIChestAreas.IsArea(w) && AIChestAreas.Parse(w, out int2 min, out int size)) { x = min.x + size / 2f; y = min.y + size / 2f; return; }
        if (AIPlanCode.TileOf(w, out int tx, out int ty)) { x = tx; y = ty; return; }
        if (TryFirstPair(w, "rect:", out int rx, out int ry) || TryFirstPair(w, "line:", out rx, out ry)) { x = rx; y = ry; return; }
        float3 p = AIBody.Pos(server, player);
        var b = StandingBase(p.x, p.z); x = b.X; y = b.Y;
    }

    private static bool TryFirstPair(string w, string prefix, out int x, out int y)
    {
        x = y = 0;
        if (!w.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = w.Substring(prefix.Length).Split(',');
        return parts.Length >= 2 && int.TryParse(parts[0].Trim(), out x) && int.TryParse(parts[1].Trim(), out y);
    }

    // ofPlan: the steps judged belong to the plan running now (its ended takes stay in the bag, D-K5b); false: a plan just received (not set)
    private static ChestPlaceDecision Judge(World server, Entity player, ObjectID item, int count, float x, float y, bool craft, string source, IList<PlanStep> laterSteps, bool countRepeat, bool ofPlan = true, bool readOnly = false)
    {
        var none = new ChestPlaceDecision { Count = count };
        if (!AITestSwitches.ChestSortActive || server == null) return none;
        using var prof = AIFrameProf.S("chestsort.place");   // K7 (5-6): the place check's cost in the frame table (PERF), as basestock.*
        try
        {
            if (!IsChestItem(server, item)) return none;                    // 3-1: not a chest — as before
            if (!AIChestSortBase.BaseAt(x, y, out var b) || ScopeOfBase(b) == ChestSortScope.None) return none;   // SortScope None: outside every base — as before (review-k34 B2)
            var rows = AIChestSortBase.Rows(b.Id, out bool live);
            string me = AIAgent.Cur.Name; long now = NowMs;
            // Read-only reads the current cached role table without syncing/saving (unsynced rows lag until a mutating check runs).
            var roles = readOnly
                ? (ScopeOfBase(b) == ChestSortScope.Full ? Roles(readOnly: true)?.Get(b.Id) : null)
                : RolesFor(server, b, rows, live);   // K4: the main base's roles (an outpost: none — 3-1's no-roles rule)
            if (ScopeOfBase(b) == ChestSortScope.Full && roles == null && _roles == null && NowMs < _rolesRetryMs) return none;
            var f = new ChestPlaceFacts
            {
                IsChest = true, InBase = true, Host = source == "host", Test = source == "test", Craft = craft, Count = count, Item = item.ToString(),
                Chests = rows, Roles = roles, TableLive = live, BaseId = b.Id, Placing = ChestPlacingBoard.Shared.Others(b.Id, me, now),
            };
            f.UnusedWaiting = UnusedWaitBoard.Shared.Waiting(b.Id, now);   // 안 쓰는 물건 정리 X7a (결정 Q5 (a)): 안씀 pieces waiting for room
            var d = AIChestSort.PlaceAllowed(f);
            if (!readOnly)
            {
                if (d.Pass) { if (ChestPassLog.Shared.Pass(b.Id)) AIPlayerSpikeMod.Log(d.Log); }   // 17a: once per base until its table is Live
                else ChestPassLog.Shared.Live(b.Id);
            }
            if (!readOnly && d.Checked && !d.Allow && countRepeat && d.Fact != null) { d.Fact = d.Fact.WithRepeat(ChestSkipRepeat.Shared.Note(b.Id, now)); d.Why = AIChestSort.FormatPlace(d.Fact); }
            return d;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: chest check failed (as before)", e); return none; }
    }

    // D-K5b (live-k5/cause.md 3-4 (나)): what this plan's take steps took out — the steps done and the one running — stays in the bag, as
    // TidySteps' T1 keeps it: the same steps (Done + Current) through the same rule (AIShareRules.PlanTaken). null: no plan
    private static Dictionary<string, int> PlanTakenNow()
    {
        var st = AIPlanner.Cur.Plan;
        if (!st.Active) return null;
        return TidyBagNeeds.Taken(st, includeCurrent: true);
    }

    // a line logged when it differs from this member's last one of that key (the store goal's lines are built every decision)
    private static readonly Dictionary<string, string> _chestSaid = new Dictionary<string, string>(StringComparer.Ordinal);
    private static void LogChest(string key, string line)
    {
        string k = (AIAgent.Cur?.Name ?? "") + "|" + key;
        if (_chestSaid.TryGetValue(k, out var was) && was == line) return;
        if (_chestSaid.Count > 64) _chestSaid.Clear();
        _chestSaid[k] = line; AIPlayerSpikeMod.Log(line);
    }

    // 3-2 · 12장: /ai 상자 놓기 — what a chest place at the base I stand in would get now (no goal, no event, nothing held)
    public static void ChestCommand(World server, Entity player, string[] parts)
    {
        string sub = parts.Length > 2 ? parts[2] : "";
        if (sub == "용도" || sub == "roles") { try { RolesCommand(server, player, parts); } catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: /ai 상자 용도 failed", e); } return; }   // K4
        if (sub != "놓기" && sub != "place") { AIPlayerSpikeMod.Reply("사용법: /ai 상자 놓기 [검사] — 지금 이 기지에 상자를 더 놓을 수 있는지 · /ai 상자 용도 [뺌 x,y [풀기] | 정함 x,y <용도> | 다시] — 본 기지 상자 용도(상자 분류 정리)"); return; }
        try
        {
            float3 p = AIBody.Pos(server, player);
            if (!AIChestSortBase.BaseAt(p.x, p.z, out var b)) { var sb = StandingBase(p.x, p.z); b = sb; }
            var rows = AIChestSortBase.Rows(b.Id, out bool live);
            var d = Judge(server, player, ObjectID.InventoryChest, 1, b.X, b.Y, false, "host", null, false);
            // 실기 live-result C2: the counts leave the keep chests out, as the judgement does (PlaceAllowed); their number said apart
            var roles = live ? RolesFor(server, b, rows, live) : null;
            bool Kept(SortChest c) => roles != null && roles.Keep(c.Key);
            int empty = rows.FindAll(c => c.Empty && !Kept(c)).Count, unknown = rows.FindAll(c => !c.Opened && !Kept(c)).Count, kept = rows.FindAll(Kept).Count;
            string head = $"상자 놓기 검사 {b.Label}: 표 {(live ? "읽음" : "아직 못 읽음")}, 상자 {rows.Count}개(빈 {empty}·못 본 {unknown}{(kept > 0 ? $"·뺌 {kept}" : "")})";
            string says = d.Pass ? "표를 아직 못 읽어 검사 없이 지나감" : !d.Checked ? "검사 안 함" : d.Allow ? "놓아도 됨 — " + d.Why : d.Why;
            AIPlayerSpikeMod.Log($"CHEST-CHECK {AIAgent.Cur.Name}: {head} — {d.Log}");
            AIPlayerSpikeMod.Reply($"{head} — {says}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: /ai 상자 놓기 failed", e); }
    }
}
