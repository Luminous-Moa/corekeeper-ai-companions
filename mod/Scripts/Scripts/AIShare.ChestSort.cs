// 상자분류정리 K3 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 2-4 · 3-1 ~ 3-7 · 7-2 K3): the game side of a chest placed / crafted
// inside a base — how many chests to add is the LLM's (or the host's) choice; the check only passes a place / craft over while another
// member is placing a chest at that base (Core AIChestSort.PlaceAllowed). Everything returns 'as before' (an unchecked Allow) unless
// AITestSwitches.ChestSortActive (default on unless chestsort.off exists): off, no fact is read, nothing is logged.
//
// The API (3-4 · 3-5; 기지 설계 확장 B9 calls it in this order — its spot (AIPlaces.Target) → ChestPlaceCheck → AIShareBoard.PlaceCheck →
// the place skill; a skip wins over a free spot B9 kept):
//   SortScope(x, y)                                   → None (off / outside every base) · Full (the main base) · CapOnly (an outpost)
//   ChestPlaceCheck(server, goal, x, y)               → a place goal of a chest at tile (x, y) (AIPlaces.ShareSkip; B9's spot)
//   ChestCraftCheck(server, player, craft, place)     → a plan's craft step of a chest at its start (the base of the place it leads to)
//   ChestPlaceCheckAt(server, x, y, craft[, item, source]) → a place / craft with no goal (B9's own path, the store goal's
//                                                       chest path 3-7, the host's /ai goal, the test commands)
//   ChestTaken(d) / ChestPlaced(x, y, more)           → 2-3 '놓는 중' (Core ChestPlacingBoard): begun when a go is taken, ended when the goal's last
//                                                       chest is placed; ChestPlacingBase() / ChestPlacingEnd(member): AIPlanner.TickChestPlacing
//                                                       ends it when nothing of the member leads to a chest there any more, Withdraw when it leaves
//   WidenChests(…) / WidenMakePicked(…) / WidenStoring(…) → the base chests as the widen store orders them, its new chest's '놓는 중', its blocks on the way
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
    // a plan step that crafts / places a chest
    public static ChestStepKind ChestStepOf(World server, PlanStep st)
    {
        if (st == null || server == null) return ChestStepKind.None;
        bool craft = st.Do == AIGoalKinds.Of(GoalKind.Craft).WireName, place = st.Do == AIGoalKinds.Of(GoalKind.Place).WireName;
        if (!craft && !place) return ChestStepKind.None;
        if (!AIBrain.TryItemPublic(st.Item ?? "", out ObjectID id, out _) || !IsChestItem(server, id)) return ChestStepKind.None;
        return craft ? ChestStepKind.Craft : ChestStepKind.Place;
    }

    // 3-2: a place goal of a chest whose spot is (x, y) — the goal's source says host or not
    public static ChestPlaceDecision ChestPlaceCheck(World server, AIGoal g, int x, int y, bool readOnly = false)
    {
        if (g == null || !AITestSwitches.ChestSortActive) return new ChestPlaceDecision();
        bool host = !(g.source ?? "").StartsWith("llm:", StringComparison.Ordinal);
        return Judge(server, g.item, x, y, ChestStepKind.Place, host ? "host" : null, countRepeat: !readOnly);
    }

    // 3-6: a craft step of a chest about to start — asked at the base of the place it leads to (its where's tile, else the base I stand in)
    public static ChestPlaceDecision ChestCraftCheck(World server, Entity player, PlanStep craft, PlanStep place)
    {
        if (!AITestSwitches.ChestSortActive || !AIBrain.TryItemPublic(craft.Item ?? "", out ObjectID id, out _)) return new ChestPlaceDecision();
        PlaceTile(server, player, place.Where, out float x, out float y);
        return Judge(server, id, x, y, ChestStepKind.Craft, null, true);
    }
    // the base a plan's chest place step places in ("" outside every base)
    public static string ChestPlaceBase(World server, Entity player, PlanStep place)
    {
        PlaceTile(server, player, place.Where, out float x, out float y);
        return AIChestSortBase.BaseAt(x, y, out var b) ? b.Id : "";
    }

    // 3-5 · 3-7 · 3-2 · 3-6: a place (craft: false) or craft of a chest with no goal at tile (x, y). source: "host" (/ai goal), "test" (the
    // test commands), null (code: the store goal's chest path — no repeat count). item None: the wooden chest
    public static ChestPlaceDecision ChestPlaceCheckAt(World server, int x, int y, bool craft, ObjectID item = ObjectID.None, string source = null)
    {
        if (!AITestSwitches.ChestSortActive) return new ChestPlaceDecision();
        return Judge(server, item == ObjectID.None ? ObjectID.InventoryChest : item, x, y, craft ? ChestStepKind.Craft : ChestStepKind.Place, source, source != null);
    }

    // 2-3 · 검수 B8: a decision that was taken — a place goal's check, a craft step judged at its start, the
    // host's / a test command, the chest path's line taken; never a line offered nor an answer dropped. A go holds the base's '놓는 중' for 60 s
    // (another member's chest place / craft there is passed over meanwhile)
    public static void ChestTaken(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked || !d.Allow) return;
        PlacingBegin(d.BaseId, -1);
    }
    // g: the role the placed chest gets (-1: as the roles give a new chest)
    private static bool PlacingBegin(string baseId, int g)
    {
        if (string.IsNullOrEmpty(baseId)) return true;
        try
        {
            if (!ChestPlacingBoard.Shared.Begin(baseId, AIAgent.Cur.Name, g, NowMs)) return false;
            LogChest("placing", $"CHEST-PLACING {AIAgent.Cur.Name}: {baseId} — a chest on its way (60 s)");
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: placing mark failed", e); return true; }
    }
    // 검수 review-k34 A2: a held Allow renews its mark (every 2 s while the goal has chests to place); false: another member holds the base's
    // mark now — the caller turns the decision into a skip (true when not active / nothing to renew)
    public static bool ChestPlacingRenew(ChestPlaceDecision d) =>
        !AITestSwitches.ChestSortActive || d == null || !d.Checked || !d.Allow || PlacingBegin(d.BaseId, -1);
    // Non-mutating check of whether another member currently holds this base's placing mark.
    public static bool CanRenewChestPlacingReadOnly(ChestPlaceDecision d)
    {
        if (!AITestSwitches.ChestSortActive || d == null || !d.Checked || !d.Allow || string.IsNullOrEmpty(d.BaseId)) return true;
        try { return ChestPlacingBoard.Shared.Others(d.BaseId, AIAgent.Cur.Name, NowMs) == 0; }
        catch { return true; }
    }
    // the chest this member just placed (AIPlace's new-chest branch; K4 gives the new chest the g). more: its goal has chests left to place —
    // the base's '놓는 중' goes on; else it ends
    public static void ChestPlaced(int x, int y, bool more)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            if (!AIChestSortBase.BaseAt(x, y, out var b)) return;
            string me = AIAgent.Cur.Name;
            if (ChestPlacingBoard.Shared.Others(b.Id, me, NowMs) > 0) return;   // another member's mark: not mine to end
            int g = ChestPlacingBoard.Shared.Placed(b.Id, me, NowMs, more);
            // K4 2-3 (검수 B8): the g the check gave goes with the placed tile; the row's first sync makes it g's next chest (OnAdded)
            if (g >= 1) { if (_placedG.Count > 32) _placedG.Clear(); _placedG[PlacedKey(b.Id, x, y)] = (g, NowMs); }
            AIPlayerSpikeMod.Log($"CHEST-PLACED {me}: chest at ({x},{y}) in {b.Id} — the placing mark {(more ? "goes on" : "ends")}{(g >= 1 ? $"; its role {ChestGroup.Name(g)}" : "")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: placed note failed", e); }
    }
    // the base this member's '놓는 중' holds now (null: none)
    internal static string ChestPlacingBase() => ChestPlacingBoard.Shared.BaseOf(AIAgent.Cur.Name, NowMs);
    // a member's '놓는 중' ended with no chest placed (AIPlanner.TickChestPlacing, Withdraw)
    internal static void ChestPlacingEnd(string member)
    {
        if (ChestPlacingBoard.Shared.End(member)) AIPlayerSpikeMod.Log($"CHEST-PLACING {member}: no chest on its way any more, the placing mark ends");
    }

    // 3-7 2: the store goal's 'place a chest from the bag' line (offered when no base chest has room) — while no other member is placing one
    // here. Offering only checks: the line is built at every decision and the model may not take it, so no '놓는 중' mark here (HEAD 지시
    // 2026-11-15) — that begins when the line is taken (ChestPrepPlaceTaken, the place skill's start)
    public static bool ChestPrepPlaceOk(World server, Entity player, ObjectID chest)
    {
        if (!AITestSwitches.ChestSortActive) return true;
        try
        {
            float3 p = AIBody.Pos(server, player);
            var d = Judge(server, chest, p.x, p.z, ChestStepKind.Place, null, false);
            if (d.Checked) LogChest("prep-place", $"BASE {AIAgent.Cur.Name}: chest path place line {(d.Allow ? "offered" : "not offered")} — {d.Log}");
            return d.Allow;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: chest path place check failed (as before)", e); return true; }
    }
    // 3-7 2: that line was taken (PlaceSkill.Start under a store goal): asked again now — allowed: the base's '놓는 중' begins; another member
    // began one meanwhile: false with the words, the skill fails and nothing is placed (true: as before)
    public static bool ChestPrepPlaceTaken(World server, Entity player, ObjectID chest, out string why)
    {
        why = "";
        if (!AITestSwitches.ChestSortActive) return true;
        try
        {
            float3 p = AIBody.Pos(server, player);
            var d = Judge(server, chest, p.x, p.z, ChestStepKind.Place, null, false);
            if (!d.Checked) return true;
            AIPlayerSpikeMod.Log($"BASE {AIAgent.Cur.Name}: chest path place taken — {(d.Allow ? "placing" : "not placed")}: {d.Log}");
            ChestTaken(d);
            why = d.Why;
            return d.Allow;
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
            var d = Judge(server, chest, b.X, b.Y, ChestStepKind.Craft, null, false);
            if (!d.Checked) return true;
            LogChest("prep-craft", $"BASE {AIAgent.Cur.Name}: chest path craft target {(d.Allow ? "kept" : "dropped")} — {d.Log}");
            return d.Allow;   // checks only, as the place line: the chest made is placed through that line (ChestPrepPlaceTaken marks it)
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: chest path craft check failed (as before)", e); return true; }
    }

    /// <summary>기지 넓히기 1차 X5: the main base's chests as the widen store puts the dug blocks into them (Core AIBaseWiden.BlockOrder / StorePick).
    /// Judged false (off, no table read, no base): no order is known and no new chest is made.</summary>
    internal sealed class WidenChestFacts
    {
        public bool Judged, Placing, Roled;
        public string BaseId = "";
        public readonly HashSet<(int x, int y)> BlockTiles = new HashSet<(int x, int y)>();   // the chests of the role [블록]
        public readonly Dictionary<(int x, int y), string> Keys = new Dictionary<(int x, int y), string>();   // the table's row keys
        public Dictionary<(int x, int y), int> Order = new Dictionary<(int x, int y), int>();
    }
    internal static WidenChestFacts WidenChests(World server, Entity player, ObjectID block)
    {
        var w = new WidenChestFacts();
        if (!AITestSwitches.ChestSortActive || server == null) return w;
        try
        {
            var mb = AIBase.WorldBase();
            if (!mb.set || !AIChestSortBase.BaseAt(mb.x, mb.y, out var b) || ScopeOfBase(b) == ChestSortScope.None) return w;
            var rows = AIChestSortBase.Rows(b.Id, out bool live);
            var roles = RolesFor(server, b, rows, live);
            if (ScopeOfBase(b) == ChestSortScope.Full && roles == null && _roles == null && NowMs < _rolesRetryMs) return w;
            if (roles != null) foreach (var r in rows) if (roles.Rank(r.Key, ChestGroup.Block) > 0) w.BlockTiles.Add((r.X, r.Y));
            if (!live || rows.Exists(r => !r.Live)) return w;
            float3 p = AIBody.Pos(server, player);
            foreach (var r in rows) w.Keys[(r.X, r.Y)] = r.Key;
            w.Order = AIBaseWiden.BlockOrder(rows, roles, block.ToString(), p.x, p.z, (cx, cy) => AIWayLayer.Memory.ChestRank(new int2(cx, cy)));
            w.Placing = ChestPlacingBoard.Shared.Others(b.Id, AIAgent.Cur.Name, NowMs) > 0;
            w.Roled = roles != null && roles.Roled; w.BaseId = b.Id; w.Judged = true;
            return w;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: widen chests failed (as not read)", e); return new WidenChestFacts(); }
    }
    /// <summary>The widen store makes a new chest: the base's '놓는 중' (the chest becomes [블록] in a base with roles).</summary>
    internal static void WidenMakePicked(WidenChestFacts w)
    {
        if (!AITestSwitches.ChestSortActive || w == null || !w.Judged) return;
        PlacingBegin(w.BaseId, w.Roled ? ChestGroup.Block : -1);
    }
    /// <summary>The widen store walks to the chest at (x, y) with its blocks: a spare becomes [블록], so no other member takes it for another use.</summary>
    internal static void WidenStoring(WidenChestFacts w, int x, int y)
    {
        if (!AITestSwitches.ChestSortActive || w == null || !w.Judged || !w.Roled) return;
        try
        {
            var t = _roles?.Get(w.BaseId);
            if (t == null || !w.Keys.TryGetValue((x, y), out string key) || !t.Seen.Contains(key) || !AIChestSort.TakeSpare(t, key, ChestGroup.Block, Unix)) return;   // Seen: a chest the ledger has not taken in gets no role yet
            AIPlayerSpikeMod.Log($"CHEST-ROLES {w.BaseId}: {key} → {t.Label(key)} (a spare the dug blocks go into)");
            _rolesDirty = true; SaveRoles();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: widen spare role failed", e); }
    }

    // AIShare.Tick's line: SORT-AUDIT of the main base every 5 minutes
    private static long _chestAuditMs;
    public const long ChestAuditMs = 300_000;
    private static void ChestAuditTick(World server)
    {
        using var prof = AIFrameProf.D("share", "audit");
        long ms = NowMs;
        if (!AITestSwitches.ChestSortActive || server == null || ms - _chestAuditMs < ChestAuditMs) return;
        _chestAuditMs = ms;
        try
        {
            if (!MainRoledRows(server, out string mainId, out var rows, out var roles)) return;
            AIPlayerSpikeMod.Log(AIChestSort.AuditLine(mainId, AIChestSort.Audit(rows, roles, it => GroupOfName(server, it), it => StackOfName(server, it))));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: sort audit failed", e); }
    }

    // the world was left (AIPlayerSpikeMod's DisposeAll, beside AIShare.Clear): the static tables go — empty and unread while off, so no
    // log and nothing else changes then
    public static void ChestSortClear()
    {
        ChestPlacingBoard.Shared.Clear(); ChestSkipRepeat.Shared.Clear(); _chestSaid.Clear();
        // K4: the world's roles (a change not saved yet is tried once more first), the placed g's
        if (_rolesDirty && _roles != null && _rolesWorld != null) SaveRoles();
        _roles = null; _rolesWorld = null; _rolesDirty = false; _rolesMemoryOnly = false; _rolesRetryMs = 0; _placedG.Clear();
        StoreRouteClear();   // K5: the frame cache, the said overflows, the host stores
        _chestAuditMs = 0; AIPlanner.UnusedTripClear();
        DeferClear();        // D-S1: the carried list in memory (its file stays)
        _unusedRoomSaid.Clear();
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
            var t = st.Get(b.Id); var was = t?.UnusedKeys();
            AIFacilityBook.ChestRules(server, out var stands, out var kept);   // the facility ledger: which chests stand, which are its own though gone
            var r = AIChestRoles.Sync(t, rows, live, (x, y) => TakePlacedG(b.Id, x, y), it => GroupOfName(server, it), it => StackOfName(server, it), Unix, stands, kept);
            if (r.Table != null && !ReferenceEquals(r.Table, t)) st.Bases[b.Id] = r.Table;   // review-k12 C9: Assign / OnAdded may give a new table
            if (r.Changed) { foreach (var l in r.Log) AIPlayerSpikeMod.Log($"CHEST-ROLES {b.Id}: {l}"); _rolesDirty = true; SaveRoles(); AIPlanner.UnusedLifted(was, r.Table); }
            return r.Table;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: roles failed (no roles)", e); return null; }
    }
    // a base chest moved to another tile (AIFacilityBook): its roles go with it (keys: the board's chest keys)
    internal static void ChestMoved(string baseId, string from, string to)
    {
        if (!AITestSwitches.ChestSortActive) return;
        try
        {
            var t = Roles()?.Get(baseId);
            if (!AIChestRoles.Rename(t, from, to)) return;
            AIPlayerSpikeMod.Log($"CHEST-ROLES {baseId}: moved {from} → {to} {t.Label(to)}");
            _rolesDirty = true; SaveRoles();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: moved chest's roles failed", e); }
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
        if (ScopeOfBase(b) != ChestSortScope.Full) { AIPlayerSpikeMod.Reply($"상자 용도: {b.Label}은(는) 용도 정리를 하지 않음(본 기지만)"); return; }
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
        var st = _roles; long unix = Unix; string done; var was = t.UnusedKeys();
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
                done = back ? $"{c.X},{c.Y} [안 씀] 풂(여분) — 든 물건은 그대로 둠" : $"{c.X},{c.Y}을(를) [안 씀] 상자로 정함 — 이미 든 물건은 그대로 둠";
                st.Bases[b.Id] = t;
            }
            else { AIPlayerSpikeMod.Reply("사용법: /ai 상자 용도 [뺌 x,y [풀기] | 정함 x,y 광물|블록|재료|음식|장비|설치물 | 다시]"); return; }
        }
        _rolesDirty = true; SaveRoles();
        AIPlanner.UnusedLifted(was, t);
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

    private static ChestPlaceDecision Judge(World server, ObjectID item, float x, float y, ChestStepKind step, string source, bool countRepeat)
    {
        var none = new ChestPlaceDecision();
        if (!AITestSwitches.ChestSortActive || server == null) return none;
        using var prof = AIFrameProf.S("chestsort.place");   // K7 (5-6): the place check's cost in the frame table (PERF), as basestock.*
        try
        {
            if (!IsChestItem(server, item)) return none;                    // 3-1: not a chest — as before
            if (!AIChestSortBase.BaseAt(x, y, out var b) || ScopeOfBase(b) == ChestSortScope.None) return none;   // SortScope None: outside every base — as before (review-k34 B2)
            long now = NowMs;
            var d = AIChestSort.PlaceAllowed(new ChestPlaceFacts
            {
                IsChest = true, InBase = true, Host = source == "host", Test = source == "test", Step = step, Item = item.ToString(),
                BaseId = b.Id, Placing = ChestPlacingBoard.Shared.Others(b.Id, AIAgent.Cur.Name, now),
            });
            if (!d.Allow && countRepeat) { d.Fact = d.Fact.WithRepeat(ChestSkipRepeat.Shared.Note(b.Id, now)); d.Why = AIChestSort.FormatPlace(d.Fact); }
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
            var d = Judge(server, ObjectID.InventoryChest, b.X, b.Y, ChestStepKind.Place, "host", false);
            // 실기 live-result C2: the counts leave the keep chests out; their number said apart
            var roles = live ? RolesFor(server, b, rows, live) : null;
            bool Kept(SortChest c) => roles != null && roles.Keep(c.Key);
            int empty = rows.FindAll(c => c.Empty && !Kept(c)).Count, unknown = rows.FindAll(c => !c.Opened && !Kept(c)).Count, kept = rows.FindAll(Kept).Count;
            string head = $"상자 놓기 검사 {b.Label}: 표 {(live ? "읽음" : "아직 못 읽음")}, 상자 {rows.Count}개(빈 {empty}·못 본 {unknown}{(kept > 0 ? $"·뺌 {kept}" : "")})";
            string says = !d.Checked ? "검사 안 함" : d.Allow ? "놓아도 됨" : d.Why;
            AIPlayerSpikeMod.Log($"CHEST-CHECK {AIAgent.Cur.Name}: {head} — {d.Log}");
            AIPlayerSpikeMod.Reply($"{head} — {says}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("chestsort: /ai 상자 놓기 failed", e); }
    }
}
