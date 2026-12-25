// AIBaseWidenDoorRun — 기지 넓히기 1차 X4 (plan-6 3.5 · 3.6 · 3.7 · 3.8; 4.2 X4): the game side of the door step, door_wait / door_store and
// the edge step. The rules are Core's (AIBaseWiden: DoorSource · DoorLookNext · CraftNeed · Hung · Open · DoorWaitOk · DoorWaitNext · EdgeStart);
// this reads the members, chests, stations and acts.
//   Facts          what the members have of doors now (DoorFacts): each member's bag (its own look of the last 3 s), the base chests the
//                  members' memory or the share board says hold one (the share filter: ChestTakeAllowed), every base chest (ChestsWhere),
//                  whether a base station makes a door with what the bag and the chests beside it hold (X0-9: the bench chests used as they
//                  stand; one holding the host's share → all into the bag first, 하3)
//   BaseDoorSkill  one exit (or the pickups) a turn: the fallen doors and partition doors picked (X0-8①: standing beside picks them up; a full
//                  bag leaves them — X0-8②), then the door got by Core's order (① ~ ⑥) and hung on the spot from the inside (PlaceSkill
//                  standOnly); ⑦ none → open + door_wait + told; three failures at the spot → open (told)
//   WaitLook       door_wait (Owns, before its 'no open job' line; not while an open job takes this member; with dig.off too): a spot no
//                  longer one door's place dropped (the holder's door to door_store, widened told), a full look when due (③ ~ ⑥, ⑤ by
//                  its tried), a cheap check each minute (③ ④ ⑥ not in skip) — a turn that hung nothing puts its source in skip / steps
//                  the look; door_store: this member puts its leftover doors in a base chest and says so
//   Repick         the edge step: each member with an edge plan picks its edge again round the dug tiles (AIEdge.WidenRepick), the new gaps
//                  written once for a reseal
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIBaseWidenDoorRun
{
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEWIDEN " + s);
    static string Me => AIAgent.Cur?.Name ?? "";
    static string T(int x, int y) => $"({x},{y})";

    // ------------------------------------------------------------------ the facts

    /// <summary>The base chests (any member's memory, the share board) known to hold a door this member may take now, nearest first.</summary>
    internal static List<(int x, int y, int n, ObjectID item)> KnownDoorChests(World server, Entity player) => KnownChestsWith(server, player, id => AIEdge.IsDoorItem(server, id));

    /// <summary>The same for any item want says (가방 남김 기본값 후속 2026-11-24: the widen store's stored chest item too).</summary>
    internal static List<(int x, int y, int n, ObjectID item)> KnownChestsWith(World server, Entity player, Func<ObjectID, bool> want)
        => KnownStoredRows(server, player, want).ConvertAll(r => (r.X, r.Y, r.N, (ObjectID)Enum.Parse(typeof(ObjectID), r.Item)));

    /// <summary>The rows behind KnownChestsWith: each chest's first item want takes that AIChestSort.StoredOk passes (AIBase.StoredRow: the main base,
    /// the share filter ChestTakeAllowed, not the host's open one — X13 review-impl1 하2, 3.10), nearest first.</summary>
    internal static List<StoredChestRow> KnownStoredRows(World server, Entity player, Func<ObjectID, bool> want)
    {
        var seen = new Dictionary<(int x, int y), StoredChestRow>();
        void Add(int x, int y, ObjectID id, int n)
        {
            if (n <= 0 || !AIBasePlanPlace.InMain(new int2(x, y)) || !want(id)) return;
            var r = AIBase.StoredRow(id, x, y, n, false);
            if (!AIChestSort.StoredOk(r)) return;
            if (!seen.ContainsKey((x, y))) seen[(x, y)] = r;
        }
        foreach (var c in AIBase.KnownChests()) foreach (var kv in c.items) Add(c.tile.x, c.tile.y, kv.Key, kv.Value);   // a base chest: the table's (it wins over the board's row below)
        foreach (var c in AIShare.Board.Chests.Values) { if (!c.Opened) continue; foreach (var kv in c.Items) if (Enum.TryParse(kv.Key, out ObjectID id)) Add(c.X, c.Y, id, kv.Value); }
        var me = AIBody.Pos(server, player);
        var l = new List<StoredChestRow>(seen.Values);
        l.Sort((a, b) => math.distancesq(me.xz, new float2(a.X, a.Y)).CompareTo(math.distancesq(me.xz, new float2(b.X, b.Y))));
        return l;
    }

    /// <summary>The first door item in this member's bag (None: none) and how many.</summary>
    internal static ObjectID BagDoor(World server, Entity player, out int n)
    {
        n = 0;
        foreach (var kv in AIBody.InventoryCounts(server, player)) if (kv.Value > 0 && AIEdge.IsDoorItem(server, kv.Key)) { n = kv.Value; return kv.Key; }
        return ObjectID.None;
    }

    /// <summary>The crafting stations in the main base (no sight test), with what they make.</summary>
    internal static List<AICraft.Station> BaseStations(World server, Entity player)
    {
        var res = new List<AICraft.Station>();
        var em = server.EntityManager; var me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CanCraftObjectsBuffer>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.HasComponent<PlayerGhost>(e)) continue;
                if (!AICraft.IsBossStatueActivated(server, e)) continue;
                var p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIBasePlanPlace.InMain(AIBody.TileOf(p))) continue;
                var s = new AICraft.Station { entity = e, id = em.GetComponentData<ObjectDataCD>(e).objectID, pos = p, dist = math.distance(me.xz, p.xz) };
                var b = em.GetBuffer<CanCraftObjectsBuffer>(e, true);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) s.recipes.Add(b[i].objectID);
                res.Add(s);
            }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    /// <summary>3.5 ⑥: the door a base station makes (the lost one's item when one does, else the fewest materials: Core DoorItem) and that station. false: no station makes a door.</summary>
    internal static bool DoorRecipe(World server, Entity player, string want, out ObjectID item, out AICraft.Station station)
    {
        item = ObjectID.None; station = null;
        var cands = new List<(string item, int mats)>(); var at = new Dictionary<string, AICraft.Station>(StringComparer.Ordinal);
        foreach (var s in BaseStations(server, player))
            foreach (var r in s.recipes)
            {
                if (!AIEdge.IsDoorItem(server, r)) continue;
                string k = r.ToString();
                if (at.ContainsKey(k)) continue;
                at[k] = s; cands.Add((k, MatsOf(server, r)));
            }
        string pick = AIBaseWiden.DoorItem(want, cands);
        if (pick == "" || !Enum.TryParse(pick, out item)) return false;
        station = at[pick];
        return true;
    }
    static int MatsOf(World server, ObjectID id)
    {
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                ref var costs = ref PugDatabase.GetRequiredObjectsToCraft(id, bank);
                int n = 0; for (int i = 0; i < costs.Length; i++) n += costs[i].amount;
                return n;
            }
        }
        catch { return int.MaxValue / 2; }
    }

    /// <summary>
    /// 3.5 ⑥ (X0-9, 하3): whether a door can be made now with what the bag, the chests within 10 of the station (as the game takes them) and the
    /// other base chests (what may be taken) hold — read from the recipe's costs (AICraft.ReadRecipe gives them even when short). plan: the takes
    /// into the bag first. why: what is short / no station.
    /// </summary>
    internal static bool CraftCheck(World server, Entity player, string want, out ObjectID item, out AICraft.Station station, out CraftPlan plan, out string why)
    {
        plan = null; why = "";
        if (!DoorRecipe(server, player, want, out item, out station)) { why = "작업대가 없어"; return false; }
        var per = new Dictionary<string, int>(StringComparer.Ordinal);
        var em = server.EntityManager;
        try
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                ref var costs = ref PugDatabase.GetRequiredObjectsToCraft(item, bank);
                for (int i = 0; i < costs.Length; i++) per[costs[i].objectID.ToString()] = costs[i].amount;
            }
        }
        catch (Exception e) { why = "레시피를 읽지 못함"; AIPlayerSpikeMod.LogError("basewiden: door recipe failed", e); return false; }
        var bag = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in AIBody.InventoryCounts(server, player)) if (per.ContainsKey(kv.Key.ToString())) bag[kv.Key.ToString()] = kv.Value;
        var st = AIBody.TileOf(station.pos);
        var bench = new List<(int x, int y, Dictionary<string, int> items)>(); var others = new List<(int x, int y, Dictionary<string, int> items)>();
        bool held = false;
        foreach (var c in AIBase.ChestsWhere(server, player, t => AIBasePlanPlace.InMain(t)))
        {
            var ct = AIBody.TileOf(c.pos);
            bool near = math.distance(c.pos.xz, station.pos.xz) <= 10f;
            var all = new Dictionary<string, int>(StringComparer.Ordinal); var may = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var kv in c.items)
            {
                string k = kv.Key.ToString(); if (!per.ContainsKey(k)) continue;
                all[k] = kv.Value;
                int m = AIShare.ChestTakeAllowed(k, ct.x, ct.y, kv.Value, kv.Value, out _);
                may[k] = Math.Max(0, m);
                if (near && m < kv.Value) held = true;
            }
            if (near) bench.Add((ct.x, ct.y, all));
            others.Add((ct.x, ct.y, may));
        }
        if (!held) others.RemoveAll(o => bench.Exists(b => b.x == o.x && b.y == o.y));
        plan = AIBaseWiden.CraftNeed(per, 1, bag, held ? null : bench, others, held);
        if (!plan.Ok) why = "재료(" + plan.ShortText() + ")";
        return plan.Ok;
    }

    // ------------------------------------------------------------------ door_wait and door_store (3.7 · 3.9 하1)

    static readonly Dictionary<string, float> _waitAt = new Dictionary<string, float>(StringComparer.Ordinal);
    static readonly Dictionary<string, long> _cheapAt = new Dictionary<string, long>(StringComparer.Ordinal);
    // X7 (review 꼭4 · 하6): one member a door_wait spot at a time (the one that began, 2 min held while its skill runs); a door_store that failed waits 3 min
    static readonly Dictionary<string, (string member, float until)> _spotOwner = new Dictionary<string, (string member, float until)>(StringComparer.Ordinal);
    static readonly Dictionary<string, long> _storeNext = new Dictionary<string, long>(StringComparer.Ordinal);
    internal static void StoreFailed(string member, string item) => _storeNext[member + "|" + item] = AIBasePlan.Unix + 180;
    static bool Mine(string key, float now)
    {
        if (_spotOwner.TryGetValue(key, out var o) && o.member != Me && now < o.until) return false;
        _spotOwner[key] = (Me, now + 120f);
        return true;
    }

    /// <summary>
    /// plan-6 3.7 · 3.9 하1 (Owns, before its 'no open job' line; a member no open job takes now; dig.off too): this member's door_store first,
    /// then each door_wait spot — no longer one door's place: dropped (widened: told; the holder's door to door_store); a full look due or
    /// running: a full turn; else the cheap check once a minute (the sources not in skip that this member can act on: its own bag, a chest, a
    /// craft). true: a skill started (the brain waits).
    /// </summary>
    internal static bool WaitLook(World server, Entity player, BasePlanRecord rec, float now)
    {
        if (rec == null || rec.DoorWait.Count == 0 && !rec.DoorStore.Exists(x => x.Member == Me && x.N > 0)) return false;
        if (_waitAt.TryGetValue(Me, out float at) && now < at) return false;
        _waitAt[Me] = now + 1f;
        long unix = AIBasePlan.Unix;
        var mine = rec.DoorStore.Find(x => x.Member == Me && x.N > 0);
        if (mine != null && StoreLeft(server, player, rec, mine, now)) return true;
        if (rec.DoorWait.Count == 0) return false;
        var tr = new AITileReader(server); var objs = AIBaseWidenSteps.Objs(server, player);
        var inBase = AIBasePlan.WidenBaseNow();
        foreach (var w in new List<WidenDoorWait>(rec.DoorWait))
        {
            var ok = AIBaseWiden.DoorWaitOk(w, (x, y) => AIBaseWidenSteps.Cell(tr, objs, x, y).Code, t => inBase.Contains(t));
            if (ok == AIBaseWiden.WaitSpot.Unknown) continue;
            if (ok != AIBaseWiden.WaitSpot.Ok)
            {
                AIBaseWiden.WaitDrop(rec, w, unix);
                AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) dropped: {ok}{(w.Holder != "" ? $" — {w.Holder}'s door to door_store" : "")}");
                if (ok == AIBaseWiden.WaitSpot.Widened) AIBaseTidyRun.Tell($"[기지 설계] ({w.X},{w.Y}) 둘레가 더 열려서 문 하나로는 못 막아 — 직접 막아 줘.");
                continue;
            }
            if (AIBaseWiden.DoorWaitLookOver(w, unix)) { AIBaseWiden.DoorWaitAfterLook(w, unix); AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) full look over 30 min — no more full looks (X15), the craft judged"); continue; }
            if (w.Craft != "" && w.Craft != AIBaseWiden.CraftGaveUp) { if (CraftTurn(server, player, rec, w, now)) return true; }   // X15 (HEAD 2026-11-19): a craft goal instead of hourly looks; review-impl2 꼭C: watched (given again, never judged again) until given up
            if (AIBaseWiden.DoorWaitDue(w, unix) && w.LookStart == 0) { AIBaseWiden.DoorWaitLook(w, unix); AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) full look {w.Step + 1} begins"); }
            string key = w.X + "," + w.Y;
            if (_spotOwner.TryGetValue(key, out var ow) && ow.member != Me && now < ow.until) continue;   // another member works this spot now
            if (w.LookStart != 0) { if (Mine(key, now) && Start(server, player, new BaseDoorSkill(w, true, ""), now)) return true; continue; }
            string cheap = key + "|" + Me;   // review-impl3 꼭E: each member's own minute — another member ticking first never hides this member's bag door
            if (_cheapAt.TryGetValue(cheap, out long c) && unix < c) continue;
            _cheapAt[cheap] = unix + 60;
            var f = Facts(server, player, null, AIBaseWidenRun.MembersNow(now), (w.X, w.Y), w.Item, true);
            string src = AIBaseWiden.DoorWaitSources(w, f).Find(x => x == AIBaseWiden.SourceBag(Me) || x.StartsWith("chest:", StringComparison.Ordinal) || x == AIBaseWiden.SourceCraft);
            if (src == null) continue;   // another member's bag: that member's own look takes it
            if (Mine(key, now) && Start(server, player, new BaseDoorSkill(w, false, src), now)) return true;
        }
        return false;
    }

    /// <summary>
    /// X15 (HEAD 2026-11-19 사용자 결정) · review-impl2 꼭C (사용자 답 2026-11-19): after the one full look — judged whether a door can be made at all (a base
    /// station; a smelt-only material with a furnace any member knows — 하C): never → told once, judged again every 5 min (a bench or a furnace built
    /// later: made again, the goals counted from 0); can → the nearest free member with no goal and no plan running (never cut) takes a craft goal of
    /// the door (the existing preparation path gathers / smelts what is short), its own cheap check hangs it once it is in the bag. The goal gone (changed,
    /// failed, ended with no door hung, its member left): given again 30 min later, 3 goals at most, then left open and told once — the cheap check goes on.
    /// true: a goal set now.
    /// </summary>
    static bool CraftTurn(World server, Entity player, BasePlanRecord rec, WidenDoorWait w, float now)
    {
        long unix = AIBasePlan.Unix;
        var members = AIBaseWidenRun.MembersNow(now);
        // 꼭C: the goal's holder looks at its own goal (another member only when the holder left the world)
        string what = AIBaseWiden.CraftWatch(w, unix, m => m == Me ? AIBrain.Goal != null && AIBrain.Goal.IsReal && AIBaseWiden.IsCraftSource(AIBrain.Goal.source) : Array.Exists(AIAgent.All, a => a.Name == m && AIPlayerSpikeMod.IsJoined(a)));
        if (what != "" && what != "rejudge") AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) craft {what} → {w.Craft} (goals given {w.CraftN} of {AIBaseWiden.CraftTries})");
        if (what == "gaveup") AIBaseTidyRun.Tell(AIBaseWiden.CraftText("gaveup", w.X, w.Y, "", Me, w.Item, Ko));
        if (w.Craft == "judge" || what == "rejudge")
        {
            bool station = DoorRecipe(server, player, w.Item, out _, out _);
            var shorts = new List<(string item, bool smeltOnly, bool smelter)>();
            if (station && !CraftCheck(server, player, w.Item, out _, out _, out var plan, out _) && plan != null)
            {
                var known = AISmelt.KnownStations(server, player);
                foreach (var s in plan.Short)
                {
                    if (!Enum.TryParse(s.item, out ObjectID id)) continue;
                    bool smelt = AISmelt.IsSmeltOnly(server, player, id);
                    var kinds = smelt ? AISmelt.StationKindsFor(server, id) : new List<ObjectID>();
                    shorts.Add((s.item, smelt, known.Exists(k => kinds.Contains(k.id)) || AIBaseWiden.StationKnown(kinds.ConvertAll(k => k.ToString()), members)));   // 하C: any member's memory
                }
            }
            var j = AIBaseWiden.DoorCraftJudge(station, shorts);
            string tell = AIBaseWiden.CraftJudged(w, j.craft, unix);
            if (what != "rejudge" || tell != "") AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) craft judged{(what == "rejudge" ? " again" : "")}: {j.craft}{(j.why != "" ? " — no " + j.why : "")}");
            if (tell != "") AIBaseTidyRun.Tell(AIBaseWiden.CraftText(tell, w.X, w.Y, j.why, Me, w.Item, Ko));
        }
        if (w.Craft != "want") return false;
        string who = AIBaseWiden.CraftMember(members, AIBasePlan.Widen, unix, w.X, w.Y);
        if (who != Me) return false;
        if (AIBrain.Goal != null && AIBrain.Goal.IsReal || AIPlanner.PlanKeeps) return false;   // review-impl2 하E: the goal now, not the look's (never over a goal set since)
        // review-impl2 꼭B: a door in a bag (this member's or a free one's) or a known chest first — the cheap check hangs it, no goal (no second door)
        string held = AIBaseWiden.CraftHeld(w, Facts(server, player, null, members, (w.X, w.Y), w.Item, false));
        if (held == AIBaseWiden.HeldRefused)   // review-impl3 꼭E: only bag doors the cheap check failed on — one of the 3 (their refusal cleared in 30 min), never for ever
        {
            AIBaseWiden.CraftRefused(w, unix);
            AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) craft held by a refused bag door → {w.Craft} ({w.CraftN} of {AIBaseWiden.CraftTries}; the bag tried again in 30 min)");
            return false;
        }
        if (held != "") return false;
        if (!DoorRecipe(server, player, w.Item, out ObjectID item, out _) || item == ObjectID.None) item = ObjectID.WoodDoor;
        // review-impl2 꼭B: counted as more (one door made from now) — a total of one would end at once on a door already in the bag (one for another exit)
        AIGoals.SetGoal(server, player, GoalKind.Craft, item, item.ToString(), 1, AIBaseWiden.CraftSourceOf(w.X, w.Y), null, -1, -1, countIs: AIBaseWiden.CraftCountIs);
        if (AIBrain.Goal != null && AIBaseWiden.IsCraftSource(AIBrain.Goal.source)) AIBrain.Goal.note = AIBaseWiden.CraftNote(w.X, w.Y);   // 꼭C 답3: the upper LLM sees what it is for in words (goal_now.by is the source itself, goal_now.note)
        AIBaseWiden.CraftGiven(w, Me, unix);
        AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({w.X},{w.Y}) {Me} takes a craft goal of {item} ({w.CraftN} of {AIBaseWiden.CraftTries}; the preparation path gathers what is short)");
        if (w.CraftN == 1) AIBaseTidyRun.Tell(AIBaseWiden.CraftText("give", w.X, w.Y, "", Me, item.ToString(), Ko));   // 꼭C: told the first time only (again: the log)
        return true;
    }
    // 하D: an item's Korean name (the game's localization), the ObjectID name when there is none
    static string Ko(string item)
    {
        try { string t = I2.Loc.LocalizationManager.GetTranslation("Items/" + item, overrideLanguage: "Korean"); if (!string.IsNullOrEmpty(t)) return t; } catch { }
        string n = AIBasePlanAsk.NameOf(item);
        return string.IsNullOrEmpty(n) ? item : n;
    }

    static bool Start(World server, Entity player, AISkill s, float now)
    {
        AIBody.StartSkill(server, player, s, now);
        if (AIBody.Current == s && s.Status == SkillStatus.Running) return true;
        Log($"{s.Name} {Me} could not start: {s.Reason}");
        return false;
    }

    // 3.9 하1: this member's leftover doors into a base chest (the deposit chest of that item), said; gone from the bag: off the list
    static bool StoreLeft(World server, Entity player, BasePlanRecord rec, WidenDoorStore s, float now)
    {
        if (s == null || s.N <= 0) { if (s != null) rec.DoorStore.Remove(s); return false; }
        if (!Enum.TryParse(s.Item, out ObjectID id)) { AIBaseWiden.StoreDone(rec, s, s.N); return false; }
        if (_storeNext.TryGetValue(Me + "|" + s.Item, out long nx) && AIBasePlan.Unix < nx) return false;   // X7 (review 하6): failed lately
        AIBody.InventoryCounts(server, player).TryGetValue(id, out int have);
        if (have <= 0) { AIBaseWiden.StoreDone(rec, s, s.N); AIBasePlan.WidenChanged($"BASEWIDEN door_store {Me} {s.Item}: none in the bag any more — off the list"); return false; }
        var me = AIBody.Pos(server, player);
        var spot = AIShare.DepositChestFor(server, player, id, me.x, me.z);
        if (spot == null) return false;
        var ent = AIBase.ChestsWhere(server, player, t => t.x == spot.X && t.y == spot.Y);
        if (ent.Count == 0) return false;
        if (AIHostUse.Using(AIBaseTidyRun.HostUse(), spot.X, spot.Y, 1, 1)) return false;   // 3.10: the chest the host has open — that chest only, wait
        return Start(server, player, new BaseDoorStoreSkill(rec, s, ent[0].entity, id, Math.Min(have, s.N)), now);
    }

    /// <summary>The facts of the door sources for exit e now (this member is the worker; the others' bags from their own looks).</summary>
    internal static DoorFacts Facts(World server, Entity player, BasePlanDig d, IList<WidenMember> members, (int x, int y) from, string want, bool craft)
    {
        var f = new DoorFacts { Worker = Me, FromX = from.x, FromY = from.y };
        var me = AIBody.Pos(server, player);
        f.Bags.AddRange(AIBaseWiden.DoorBags(members, Me, AIBasePlan.Widen, AIBasePlan.Unix, me.x, me.z));   // X13 (review-impl1 하1): ③ only a member that can take it now
        foreach (var c in KnownDoorChests(server, player)) f.KnownChests.Add((c.x, c.y, c.n));
        foreach (var c in AIBase.ChestsWhere(server, player, t => AIBasePlanPlace.InMain(t)))
        {
            var ct = AIBody.TileOf(c.pos);
            if (AIHostUse.Using(AIBaseTidyRun.HostUse(), ct.x, ct.y, 1, 1)) continue;   // 3.10: a chest the host has open — another first
            f.BaseChests.Add((ct.x, ct.y));
        }
        string why = "";
        f.CanCraft = craft && CraftCheck(server, player, want, out _, out _, out _, out why); f.CraftWhy = craft ? why : "이번 문 단계에 한 번 만들어 봄";
        return f;
    }
}

/// <summary>
/// 기지 넓히기 1차 X4 (plan-6 3.5 · 3.6 · 3.7): one door turn — for a job's door step (the pickups first, then one exit) or for one door_wait spot
/// (full: ③ ~ ⑥ with ⑤ by its tried; short: the one source the cheap check found). The door is got by Core's order and hung from the inside.
/// </summary>
public class BaseDoorSkill : BaseStepSkill
{
    enum Ph { Next, Pick, Settle, Take, Look, Mats, ToBench, Craft, Place }
    const float PlaceSeconds = 40f, SettleSeconds = 1.5f, TouchEvery = 1f, PickNear = 3f;
    const int PressesMax = 4;
    readonly WidenDoorWait _wait;        // door_wait mode (null: the job's door step)
    readonly bool _full; readonly string _source;
    Ph _ph = Ph.Next; AISkill _sub; float _subAt, _touchAt;
    WidenLostDoor _e; int _part = -1; string _src = ""; ObjectID _door = ObjectID.None;
    // the pickup in hand
    WidenLostDoor _pickExit; WidenPartDoor _pickPart; ObjectID _pickItem; int _pickBefore;
    // the craft in hand
    readonly Queue<(int x, int y, string item, int n)> _takes = new Queue<(int x, int y, string item, int n)>();
    AICraft.Station _bench; ObjectID _craftItem; Dictionary<ObjectID, int> _matsBefore;
    string _said = "";

    public BaseDoorSkill(string jobId) : base(jobId, "door", "넓힌 곳 문 달기") { }
    public BaseDoorSkill(WidenDoorWait w, bool full, string source) : base(w.Dig, "doorwait", "열어 둔 출구 문 달기")
    {
        _wait = w; _full = full; _source = source ?? "";
        SetWorkKey($"basedig:{w.Dig}:doorwait:{w.X},{w.Y}", FailureWorkKeyFact.AtTile("basedig:d#:doorwait:#,#", w.X, w.Y));
    }

    int SX => _wait != null ? _wait.X : _e?.SX ?? 0;
    int SY => _wait != null ? _wait.Y : _e?.SY ?? 0;
    int AX => _wait != null ? _wait.AX : _e?.AX ?? 0;
    int AY => _wait != null ? _wait.AY : _e?.AY ?? 0;
    string Want => _wait != null ? _wait.Item : _e != null ? AIBaseWiden.ExitItem(D, _e.EX, _e.EY) : "";
    List<(int x, int y)> Tried => _wait != null ? _wait.Tried : D?.DoorTried;

    public override bool Start(World server, Entity player, float now)
    {
        _touchAt = now;
        if (_wait == null)
        {
            var d = D;
            if (d == null || !d.Open || d.Phase != AIBaseWiden.PhDoor) return Fail("문 단계의 일감이 아님");
        }
        else if (!AIBasePlan.WidenRecord()?.DoorWait.Contains(_wait) ?? true) return Fail("열어 둔 문 자리가 없어짐");
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var d = D; var rec = AIBasePlan.WidenRecord();
        if (_wait == null && (d == null || !d.Open || d.Phase != AIBaseWiden.PhDoor)) { Subs(server); return Finish(SkillStatus.Cancelled, "문 단계가 끝남"); }
        if (_wait != null && (rec == null || !rec.DoorWait.Contains(_wait))) { Subs(server); return Finish(SkillStatus.Cancelled, "열어 둔 문 자리가 없어짐"); }
        if (_wait == null && now >= _touchAt) { _touchAt = now + TouchEvery; AIBaseWiden.Touch(d, AIBasePlan.Widen, AIBasePlan.Unix); }
        if (_sub != null)
        {
            var bi = _sub.Tick(server, player, now);
            if (_sub.Status == SkillStatus.Running)
            {
                if (_ph == Ph.Place && _sub is PlaceSkill ps && (ps.Presses >= PressesMax || now - _subAt > PlaceSeconds))
                {
                    Subs(server);
                    return PlaceFailed(server, player, rec, $"{ps.Presses}번 눌러도 놓이지 않음");
                }
                return bi;
            }
            var s = _sub; _sub = null; s.Cleanup(server);
            return Ended(server, player, rec, s, s.Status == SkillStatus.Done, now);
        }
        if (_ph == Ph.Settle)
        {
            if (now - _subAt < SettleSeconds) return BodyInput.Idle;
            return Picked(server, player, now);
        }
        return _wait == null ? NextJob(server, player, d, rec, now) : NextWait(server, player, rec, now);
    }

    void Sub(World server, Entity player, AISkill s, Ph ph, float now)
    {
        s.StartTime = now; s.StartPos = AIBody.Pos(server, player);
        _sub = s; _ph = ph; _subAt = now;
        if (!s.Start(server, player, now)) { _sub = null; _pendingEnd = (s, now); }
    }
    (AISkill s, float at)? _pendingEnd;

    // ---- the job's door step

    BodyInput NextJob(World server, Entity player, BasePlanDig d, BasePlanRecord rec, float now)
    {
        if (_pendingEnd.HasValue) { var pe = _pendingEnd.Value; _pendingEnd = null; return Ended(server, player, rec, pe.s, false, pe.at); }
        long unix = AIBasePlan.Unix;
        // 1 the pickups (3.5 ① · 3.6): each fallen exit door and partition door once
        if (_e == null && AIBaseWiden.PicksLeft(d)) return NextPick(server, player, d, now);
        if (_e == null)
        {
            _e = AIBaseWiden.NextDoor(d, rec, unix);
            if (_e == null) return Finish(SkillStatus.Done, "문 단계: 남은 출구 없음");
        }
        if (_door != ObjectID.None) return Place(server, player, now);
        var members = AIBaseWidenRun.MembersNow(now);
        var f = AIBaseWidenDoorRun.Facts(server, player, d, members, (SX, SY), Want, !AIBasePlan.Widen.CraftTried.Contains(d.Id));
        var src = AIBaseWiden.DoorSource(d, _e, f);
        _src = src.src;
        string who = AIBaseWiden.DoorMember(src.src, src.member);
        if (who != "" && who != Me) { AIBaseWiden.Release(d, AIBasePlan.Widen); return Finish(SkillStatus.Done, $"문은 {who}이(가) 가지고 있음 — 그 멤버가 닮"); }
        return Source(server, player, rec, src.src, src.chest, src.part, f, now);
    }

    BodyInput NextPick(World server, Entity player, BasePlanDig d, float now)
    {
        var obs = AIObservation.Take(server, player, false).items;
        _pickExit = d.LostDoors.Find(e => e.Kind == WidenLostDoor.Fell && !e.Ended && e.Src == "");
        _pickPart = _pickExit == null ? d.PartDoors.Find(p => p.State == WidenPartDoor.Pending) : null;
        int2 at = _pickExit != null ? new int2(_pickExit.EX, _pickExit.EY) : new int2(_pickPart.X, _pickPart.Y);
        string item = _pickExit != null ? AIBaseWiden.ExitItem(d, _pickExit.EX, _pickExit.EY) : _pickPart.Item;
        Enum.TryParse(item, out _pickItem);
        int2? found = null;
        foreach (var i in obs) if (i.id == _pickItem && math.distance(i.pos.xz, (float2)at) <= PickNear) { found = AIBody.TileOf(i.pos); break; }
        if (!found.HasValue)
        {
            if (_pickExit != null) { AIBaseWiden.PickedExit(_pickExit, ""); AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} fallen door of ({_pickExit.EX},{_pickExit.EY}) not found — ① empty"); }
            else
            {
                AIBaseWiden.PickedPart(_pickPart, "", true, 0);
                AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} partition door ({_pickPart.X},{_pickPart.Y}) not found — gone");
                AIBaseTidyRun.Tell($"[기지 설계] 방 사이 문 ({_pickPart.X},{_pickPart.Y})이 떨어졌는데 품목을 찾지 못했어.");
            }
            return BodyInput.Idle;
        }
        AIBody.InventoryCounts(server, player).TryGetValue(_pickItem, out _pickBefore);
        Sub(server, player, TunnelSkill.FastWalk(found.Value, "아이템"), Ph.Pick, now);   // X0-8①: walking beside it picks it up
        return BodyInput.Idle;
    }

    BodyInput Picked(World server, Entity player, float now)
    {
        var d = D; _ph = Ph.Next;
        AIBody.InventoryCounts(server, player).TryGetValue(_pickItem, out int after);
        bool got = after > _pickBefore;
        var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        var key = _pickExit != null ? (_pickExit.EX, _pickExit.EY) : (_pickPart.X, _pickPart.Y);
        if (got)
        {
            if (_pickExit != null) AIBaseWiden.PickedExit(_pickExit, Me); else AIBaseWiden.PickedPart(_pickPart, Me, false, 0);
            AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} picked {_pickItem} at ({key.Item1},{key.Item2}) — {Me} holds it");
            return BodyInput.Idle;
        }
        int n = ws.TileFail(d.Id + "|pick", key, unix);
        if (_pickExit != null) { if (n >= AIBaseWiden.PickMax) AIBaseWiden.PickedExit(_pickExit, ""); }
        else if (AIBaseWiden.PickedPart(_pickPart, "", false, n) == WidenPartDoor.Left)
            AIBaseTidyRun.Tell($"[기지 설계] 방 사이 문 ({_pickPart.X},{_pickPart.Y})이 떨어졌는데 가방이 차서 줍지 못했어 — 그 자리에 있어.");
        AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} pickup of {_pickItem} at ({key.Item1},{key.Item2}) failed ({n}/{AIBaseWiden.PickMax}, a full bag?)");
        return Finish(SkillStatus.Done, "줍지 못함(가방이 찼을 수 있음)");
    }

    // ---- the door_wait spot

    BodyInput NextWait(World server, Entity player, BasePlanRecord rec, float now)
    {
        if (_pendingEnd.HasValue) { var pe = _pendingEnd.Value; _pendingEnd = null; return Ended(server, player, rec, pe.s, false, pe.at); }
        if (_door != ObjectID.None) return Place(server, player, now);
        var members = AIBaseWidenRun.MembersNow(now);
        var f = AIBaseWidenDoorRun.Facts(server, player, null, members, (SX, SY), Want, true);
        // short turn: the one source found (③ my bag, ④ a chest, ⑥ a craft); full: ③ ④ ⑤ ⑥ (⑤ by the item's tried)
        if (!_full)
        {
            if (_source == AIBaseWiden.SourceBag(Me)) return Source(server, player, rec, AIBaseWiden.SrcBag, null, -1, f, now);
            if (_source == AIBaseWiden.SourceCraft) return Source(server, player, rec, AIBaseWiden.SrcCraft, null, -1, f, now);
            if (_source.StartsWith("chest:", StringComparison.Ordinal)) { var p = _source.Substring(6).Split(','); return Source(server, player, rec, AIBaseWiden.SrcChest, (int.Parse(p[0]), int.Parse(p[1])), -1, f, now); }
            return NoDoor(rec, "출처가 없어짐");
        }
        var bag = AIBaseWidenDoorRun.BagDoor(server, player, out _);
        if (bag != ObjectID.None) return Source(server, player, rec, AIBaseWiden.SrcBag, null, -1, f, now);
        foreach (var c in f.KnownChests) if (!_wait.Tried.Contains((c.x, c.y))) return Source(server, player, rec, AIBaseWiden.SrcChest, (c.x, c.y), -1, f, now);
        var look = _wait.Tried.Count < AIBaseWiden.DoorLookMax ? AIBaseWiden.DoorLookOrder(f.BaseChests, _wait.Tried, f.FromX, f.FromY, 1) : new List<(int x, int y)>();   // 하4: at most 6 chests a full look
        if (look.Count > 0) return Source(server, player, rec, AIBaseWiden.SrcLook, look[0], -1, f, now);
        if (f.CanCraft) return Source(server, player, rec, AIBaseWiden.SrcCraft, null, -1, f, now);
        return NoDoor(rec, f.CraftWhy);
    }

    // ---- getting the door

    BodyInput Source(World server, Entity player, BasePlanRecord rec, string src, (int x, int y)? chest, int part, DoorFacts f, float now)
    {
        var d = D; _src = src;
        switch (src)
        {
            case AIBaseWiden.SrcFellPick:
                Enum.TryParse(Want, out _door); return Place(server, player, now);
            case AIBaseWiden.SrcPart:
                _part = part; Enum.TryParse(d.PartDoors[part].Item, out _door); return Place(server, player, now);
            case AIBaseWiden.SrcBag:
                _door = AIBaseWidenDoorRun.BagDoor(server, player, out _);
                if (_door == ObjectID.None) return NoDoor(rec, "가방의 문이 없어짐");
                return Place(server, player, now);
            case AIBaseWiden.SrcChest:
            case AIBaseWiden.SrcLook:
            {
                var c = chest.Value; _chest = c;
                if (src == AIBaseWiden.SrcLook || !Tried.Contains(c)) { if (!Tried.Contains(c)) Tried.Add(c); AIBasePlan.WidenChanged($"BASEWIDEN door {_id} {(src == AIBaseWiden.SrcLook ? "opens" : "takes from")} the chest ({c.x},{c.y}) (tried {Tried.Count})"); }
                var ent = AIBase.ChestsWhere(server, player, t => t.x == c.x && t.y == c.y);
                if (ent.Count == 0) return Finish(SkillStatus.Done, $"상자 ({c.x},{c.y})가 없음 — 다음 차례에");
                ObjectID item = ObjectID.None;
                foreach (var kv in ent[0].items) if (kv.Value > 0 && AIEdge.IsDoorItem(server, kv.Key)) { item = kv.Key; break; }   // what the chest holds now (read, not remembered)
                if (item == ObjectID.None && !Enum.TryParse(Want, out item)) item = ObjectID.WoodDoor;
                Sub(server, player, new TakeSkill(ent[0].entity, item, 1), src == AIBaseWiden.SrcLook ? Ph.Look : Ph.Take, now);
                return BodyInput.Idle;
            }
            case AIBaseWiden.SrcCraft:
            {
                if (_wait == null) AIBasePlan.Widen.CraftTried.Add(_id);   // 3.5 ⑥: once in a door step
                if (!AIBaseWidenDoorRun.CraftCheck(server, player, Want, out _craftItem, out _bench, out var plan, out string why)) return NoDoor(rec, why);
                foreach (var t in plan.Takes) _takes.Enqueue(t);
                _matsBefore = AIBody.InventoryCounts(server, player);
                return NextMat(server, player, rec, now);
            }
        }
        return NoDoor(rec, f?.CraftWhy ?? "");
    }
    (int x, int y) _chest;

    BodyInput NextMat(World server, Entity player, BasePlanRecord rec, float now)
    {
        if (_takes.Count > 0)
        {
            var t = _takes.Dequeue();
            var ent = AIBase.ChestsWhere(server, player, p => p.x == t.x && p.y == t.y);
            if (ent.Count == 0 || !Enum.TryParse(t.item, out ObjectID id)) return NoDoor(rec, $"재료 상자 ({t.x},{t.y})를 찾지 못해");
            Sub(server, player, new TakeSkill(ent[0].entity, id, t.n), Ph.Mats, now);
            return BodyInput.Idle;
        }
        var bt = AIBody.TileOf(_bench.pos);
        if (math.distance(AIBody.Pos(server, player).xz, _bench.pos.xz) > AICraft.StationRange)
        {
            var near = StandNear(server, bt);
            if (!near.HasValue) return NoDoor(rec, "작업대 곁에 설 칸이 없어");
            Sub(server, player, TunnelSkill.FastWalk(near.Value, "작업대"), Ph.ToBench, now);
            return BodyInput.Idle;
        }
        if (!AICraft.ReadRecipe(server, player, _bench.entity, _craftItem, 1, out var sel, out string why)) return NoDoor(rec, "만들지 못함: " + why);
        Sub(server, player, new CraftSkill(sel), Ph.Craft, now);
        return BodyInput.Idle;
    }
    static int2? StandNear(World server, int2 t)
    {
        var tr = new AITileReader(server);
        foreach (var dv in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) }) { var n = t + dv; if (tr.Walkable(n)) return n; }
        return null;
    }

    BodyInput Ended(World server, Entity player, BasePlanRecord rec, AISkill s, bool ok, float now)
    {
        var d = D;
        switch (_ph)
        {
            case Ph.Pick: _ph = Ph.Settle; _subAt = now; return BodyInput.Idle;
            case Ph.Take: case Ph.Look:
                if (!ok) { AIBasePlan.WidenChanged($"BASEWIDEN door {_id} chest ({_chest.x},{_chest.y}): {s.Reason} — not picked again this round"); return _wait != null && !_full ? NoDoor(rec, s.Reason) : Finish(SkillStatus.Done, s.Reason); }
                _door = AIBaseWidenDoorRun.BagDoor(server, player, out _);
                if (_door == ObjectID.None) return NoDoor(rec, "꺼낸 문이 가방에 없음");
                SetHolder(Me);
                return Place(server, player, now);
            case Ph.Mats:
                if (!ok) return NoDoor(rec, "재료를 꺼내지 못해: " + s.Reason);
                if (s is TakeSkill mat && mat.Received < mat.Asked) return NoDoor(rec, $"재료를 모자라게 꺼냄: {mat.Received}/{mat.Asked}개");
                return NextMat(server, player, rec, now);
            case Ph.ToBench:
                if (!ok) return NoDoor(rec, "작업대로 가지 못해: " + s.Reason);
                return NextMat(server, player, rec, now);
            case Ph.Craft:
            {
                if (!ok) return NoDoor(rec, "만들지 못함: " + s.Reason);
                _door = _craftItem; SetHolder(Me);
                var after = AIBody.InventoryCounts(server, player);
                _said = $"(만들어 달았어 — {AIBody.InventoryDiff(_matsBefore ?? new Dictionary<ObjectID, int>(), after)})";
                return Place(server, player, now);
            }
            case Ph.Place:
                if (!ok) return PlaceFailed(server, player, rec, s.Reason);
                return Hung(rec);
        }
        _ph = Ph.Next;
        return BodyInput.Idle;
    }

    void SetHolder(string m) { if (_wait != null) _wait.Holder = m; else if (_e != null) { _e.Holder = m; if (_e.Src == "" || _e.Src == AIBaseWiden.SrcFellNone) _e.Src = _src; } }

    // ---- hanging it

    BodyInput Place(World server, Entity player, float now)
    {
        var tr = new AITileReader(server);
        var spot = new int2(SX, SY); var a = new int2(AX, AY);
        int2? stand = tr.Walkable(a) ? a : (int2?)null;
        if (!stand.HasValue) return PlaceFailed(server, player, AIBasePlan.WidenRecord(), "안쪽 설 칸이 걸을 수 없음");
        Sub(server, player, new PlaceSkill(_door, spot, false, stand, true), Ph.Place, now);
        return BodyInput.Idle;
    }

    BodyInput Hung(BasePlanRecord rec)
    {
        var d = D; long unix = AIBasePlan.Unix;
        if (_wait != null)
        {
            AIBaseWiden.WaitHung(rec, _wait);   // review-impl3 꼭D: the exit item left open there becomes hung (the door stays an edge door after a restart)
            AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({_wait.X},{_wait.Y}) hung {_door} ({(_full ? "full look" : "cheap check " + _source)})");
            AIBaseTidyRun.Tell($"[기지 설계] ({_wait.X},{_wait.Y})에 문을 달았어.");
            return Finish(SkillStatus.Done, $"({_wait.X},{_wait.Y})에 문을 닮");
        }
        AIBaseWiden.Hung(d, _e, _part);
        AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} hung {_door} at ({_e.SX},{_e.SY}) for the exit ({_e.EX},{_e.EY}) — {_src} {_said}");
        if (_part >= 0) AIBaseTidyRun.Tell($"[기지 설계] 방 사이 문 ({d.PartDoors[_part].X},{d.PartDoors[_part].Y})이 받침벽을 캐서 떨어져서 출구 ({_e.SX},{_e.SY})에 달았어.");
        else if (_src == AIBaseWiden.SrcCraft) AIBaseTidyRun.Tell($"[기지 설계] 문 ({_e.SX},{_e.SY})은 새로 만들어 달았어{_said}.");
        AIBaseWiden.Release(d, AIBasePlan.Widen);
        return Finish(SkillStatus.Done, $"문 ({_e.SX},{_e.SY}) 닮");
    }

    BodyInput PlaceFailed(World server, Entity player, BasePlanRecord rec, string why)
    {
        var d = D; long unix = AIBasePlan.Unix;
        if (_wait != null)
        {
            _wait.Fails++;
            AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({_wait.X},{_wait.Y}) not hung ({_wait.Fails}/{AIBaseWiden.DoorPlaceMax}): {why}");
            if (_wait.Fails >= AIBaseWiden.DoorPlaceMax)
            {
                AIBaseWiden.WaitDrop(rec, _wait, unix);
                AIBaseTidyRun.Tell($"[기지 설계] ({_wait.X},{_wait.Y})에 문을 세 번 달지 못했어 — 직접 막아 줘.");
            }
            else if (_full) AIBaseWiden.DoorWaitNext(_wait, unix); else AIBaseWiden.DoorWaitSkip(_wait, _source);
            return Finish(SkillStatus.Done, why);
        }
        _e.Fails++;
        AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} ({_e.SX},{_e.SY}) not hung ({_e.Fails}/{AIBaseWiden.DoorPlaceMax}): {why}");
        if (_e.Fails >= AIBaseWiden.DoorPlaceMax)
        {
            AIBaseWiden.Open(d, _e, rec, unix);
            AIBaseTidyRun.Tell($"[기지 설계] ({_e.SX},{_e.SY})에 문을 세 번 달지 못해서 열어 뒀어 — 직접 막아 줘.");
        }
        return Finish(SkillStatus.Done, why);
    }

    // ⑦: no door to hang — the job's exit open + door_wait + told; a door_wait turn: its source skipped (short) / the look stepped (full)
    BodyInput NoDoor(BasePlanRecord rec, string why)
    {
        var d = D; long unix = AIBasePlan.Unix;
        if (_wait != null)
        {
            if (_full) AIBaseWiden.DoorWaitAfterLook(_wait, unix); else AIBaseWiden.DoorWaitSkip(_wait, _source);   // X15: the one full look over — the craft judged next
            AIBasePlan.WidenChanged($"BASEWIDEN door_wait ({_wait.X},{_wait.Y}) {(_full ? "full look ended (no more full looks: the craft judged next)" : "short turn on " + _source + " skipped")}: {why}");
            return Finish(SkillStatus.Done, why);
        }
        AIBaseWiden.Open(d, _e, rec, unix);
        AIBasePlan.WidenChanged($"BASEWIDEN door {d.Id} ({_e.SX},{_e.SY}) left open: {why}");
        AIBaseTidyRun.Tell(AIBaseWiden.NoDoorText(_e.SX, _e.SY, why));   // X13 (review-impl1 하13)
        return Finish(SkillStatus.Done, why);
    }

    void Subs(World server) { if (_sub != null) { _sub.Status = SkillStatus.Cancelled; _sub.Cleanup(server); _sub = null; } }
    public override void Cleanup(World server) { Subs(server); }
    public override string Progress(World server, Entity player) => _wait != null ? $"열어 둔 출구 ({SX},{SY}) 문 달기" : $"넓힌 곳 문 달기 ({SX},{SY})";
}

/// <summary>3.9 하1: a member puts its leftover doors (door_store) in a base chest — StoreSkill of that item, then the list and the line.</summary>
public class BaseDoorStoreSkill : BaseStepSkill
{
    readonly BasePlanRecord _rec; readonly WidenDoorStore _s; readonly ObjectID _item; readonly int _n; StoreSkill _store; int _before; readonly Entity _chest; TakeSkill _back; int _put;
    public BaseDoorStoreSkill(BasePlanRecord rec, WidenDoorStore s, Entity chest, ObjectID item, int n) : base(s.Dig, "doorstore", "남는 문 넣기")
    { _rec = rec; _s = s; _item = item; _n = n; _chest = chest; _store = new StoreSkill(chest, item); string rawKey = $"basedig:{s.Dig}:doorstore:{item}"; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, $"basedig:d#:doorstore:{item}")); }
    public override bool Start(World server, Entity player, float now)
    {
        AIBody.InventoryCounts(server, player).TryGetValue(_item, out _before);
        _store.StartTime = now; _store.StartPos = AIBody.Pos(server, player);
        if (!_store.Start(server, player, now)) return Fail(Carry(_store, ""));
        return true;
    }
    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (_back != null)   // X13 (review-impl1 하5): the member's own doors (not this job's leftovers) taken back out
        {
            var bb = _back.Tick(server, player, now);
            if (_back.Status == SkillStatus.Running) return bb;
            _back.Cleanup(server);
            if (_back.Received < _back.Asked) Log($"door_store {Me}: own {_item} {_back.Asked - _back.Received}개 not taken back");
            return Said(_put);
        }
        var bi = _store.Tick(server, player, now);
        if (_store.Status == SkillStatus.Running) return bi;
        _store.Cleanup(server);
        AIBody.InventoryCounts(server, player).TryGetValue(_item, out int after);
        int put = Math.Max(0, _before - after);
        if (put <= 0) { AIBaseWidenDoorRun.StoreFailed(Me, _item.ToString()); return Finish(SkillStatus.Failed, Carry(_store, "남는 문을 넣지 못함: ")); }
        _put = Math.Min(put, _n);
        if (put > _n)
        {
            _back = new TakeSkill(_chest, _item, put - _n) { StartTime = now, StartPos = AIBody.Pos(server, player) };
            if (_back.Start(server, player, now)) return BodyInput.Idle;
            _back = null; Log($"door_store {Me}: {put - _n} own {_item} not taken back: could not start");
        }
        return Said(_put);
    }
    BodyInput Said(int put)
    {
        AIBaseWiden.StoreDone(_rec, _s, put);
        AIBasePlan.WidenChanged($"BASEWIDEN door_store {Me} put {put} {_item} in a chest");
        AIBaseTidyRun.Tell($"[기지 설계] 쓰고 남은 문 {put}개를 상자에 넣었어.");
        return Finish(SkillStatus.Done, $"남는 문 {put}개 넣음");
    }
    public override void Cleanup(World server) { _store.Cleanup(server); _back?.Cleanup(server); }
}
