// AIBaseWidenSteps — 기지 넓히기 1차 X3 (plan-6 3.1 · 3.3 · 3.4 · 3.12 · 4.2 X3): the game side of a widen job after its dig. The rules are
// Core's (AIBaseWiden: SealTiles · SealKind · JudgeDoors · SealFailed · NextStep · Pick); this reads the live tiles and acts.
//   Cell / Live     a tile as the seal reads it now: the live area code (AIBaseAreaRead.LiveCode), a door or an object on it (one query:
//                   a door 'D'; an object 'O' — the core / a scene object fixed, a thing someone can make a person's, else natural), tilled
//                   ground, items on it
//   Count           SealTiles on the base now (S4 inside ∪ every dug tile), once a second a job (its R and what is left kept for the
//                   placing hook and KeepFor)
//   Look            each look of a job after its dig: the seal's start judges the doors once (doors_judged) and says it; NextStep (a step
//                   this build has not: the next one or done — 4.2 하4); seal: the count, a tile left open told once, done → SealNote, the
//                   end said, the next step (X3: door · edge · store not built → done, the door spots told as still open)
//   StartStep       the worker's skill for the step (seal: BaseSealSkill)
//   BaseSealSkill   one turn (two batches, 14 tiles) of the seal: the nearest gap first; a tile with a natural object broken first (Q5);
//                   the items on the tile picked first (X0-4ⓕ: a wall over an item buries it — the pickup failing counts as a failure);
//                   a block from the bag, else picked up beside the dug tiles, else taken from a base chest, else short (P4); the wall
//                   placed from an inside stand only (PlaceSkill standOnly). A failure (the mod refused, no stand, the game did not take it
//                   in 4 presses or 40 s, the pickup failed) counts (Core SealFailed) and the tile is left out 3 min; a person standing on
//                   it, blocks short, danger do not count
using System;
using System.Collections.Generic;
using System.Linq;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIBaseWidenSteps
{
    static void Log(string s) => AIPlayerSpikeMod.Log("BASEWIDEN " + s);
    static string Me => AIAgent.Cur?.Name ?? "";
    static readonly HashSet<string> _said = new HashSet<string>(StringComparer.Ordinal);
    internal static bool SayOnce(string key) { if (_said.Count > 512) _said.Clear(); return _said.Add(key); }
    static string T((int x, int y) t) => $"({t.x},{t.y})";

    // ------------------------------------------------------------------ the live reads

    /// <summary>The objects, doors and items round the base, read once a frame (one query each).</summary>
    internal sealed class LiveObjs
    {
        public readonly Dictionary<(int x, int y), (string kind, Entity e)> Objs = new Dictionary<(int x, int y), (string kind, Entity e)>();
        public readonly HashSet<(int x, int y)> WalkBlockedObjs = new HashSet<(int x, int y)>();
        public readonly HashSet<(int x, int y)> Doors = new HashSet<(int x, int y)>(), Items = new HashSet<(int x, int y)>();
    }
    static int _objsFrame = -1; static LiveObjs _objs;
    internal static LiveObjs Objs(World server, Entity player)
    {
        if (_objsFrame == Time.frameCount && _objs != null) return _objs;
        var o = new LiveObjs();
        var em = server.EntityManager;
        HashSet<ObjectID> craftable = null;
        try { craftable = AIObjects.Craftable(server, player); } catch { }
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                var p = em.GetComponentData<LocalTransform>(e).Position; var t = AIBody.TileOf(p); var k = (t.x, t.y);
                if (em.HasComponent<PickUpItemCD>(e)) { o.Items.Add(k); continue; }
                if (em.HasComponent<EnemyCD>(e) || em.HasComponent<PlayerGhost>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<CritterCD>(e) || !em.HasComponent<HealthCD>(e)) continue;
                if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) continue;
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                if (em.HasComponent<DoorCD>(e) || em.HasComponent<GateCD>(e)) { o.Doors.Add(k); continue; }
                var id = em.GetComponentData<ObjectDataCD>(e).objectID;
                // X7 (review 하10, Q5 = grass · mushrooms · flowers only): natural only for a wild plant by name, never when the catalogue is a part only
                string kind = id == ObjectID.TheCore || em.HasComponent<CustomSceneObjectCD>(e) ? "fixed" : craftable != null && craftable.Contains(id) ? "person" : AIObjects.CraftableComplete && WildPlant(id) ? "natural" : "person";
                if (!o.Objs.ContainsKey(k) || kind != "natural") o.Objs[k] = (kind, e);
                bool walkablePseudo = em.HasComponent<PseudoTileCD>(e) && em.GetComponentData<PseudoTileCD>(e).tileType.IsWalkableTile();
                if (!AIPlaceGrid.PassOccupiedSkipsEntity(walkablePseudo, em.HasComponent<PlantCD>(e) || em.HasComponent<GrowingCD>(e), em.HasComponent<RootCD>(e)))
                    o.WalkBlockedObjs.Add(k);
            }
        _objs = o; _objsFrame = Time.frameCount;
        return o;
    }

    static readonly string[] WildWords = { "Mushroom", "Plant", "Flower", "Grass", "Tulip", "Bush", "Fern", "Weed", "Reed", "Moss", "Vine", "Coral", "Kelp", "Cactus", "Sapling", "Shroom", "Lily" };
    /// <summary>X7 (review 하10): a wild plant by its name (the Q5 kinds: grass, mushrooms, flowers) — anything else nobody can make stays a pull.</summary>
    internal static bool WildPlant(ObjectID id) { string n = id.ToString(); foreach (var w in WildWords) if (n.Contains(w)) return true; return false; }

    internal static SealCell Cell(AITileReader tr, LiveObjs o, int x, int y)
    {
        char c = AIBaseWidenRun.Live(tr, x, y);
        tr.Read(new int2(x, y), out var cell);
        string obj = "";
        if (c != '?' && c != '\0')
        {
            if (o.Doors.Contains((x, y))) c = 'D';
            else if (o.Objs.TryGetValue((x, y), out var v) && c != '#' && c != 'B' && c != 'S' && c != 'f') { obj = v.kind; c = 'O'; }
        }
        return new SealCell { Code = c, Obj = obj, Tilled = cell.HasDug, Items = o.Items.Contains((x, y)) };
    }
    internal static Func<int, int, SealCell> Live(World server, Entity player)
    {
        var tr = new AITileReader(server); var o = Objs(server, player);
        var access = AIBasePlan.WallAccess(server, player, tr);
        return (x, y) =>
        {
            var c = Cell(tr, o, x, y);
            c.KeepOpen = access.Blocks(x, y);
            return c;
        };
    }

    // the seal count of a job, once a second (raw: R0 for the doors' judgement, never kept)
    static readonly Dictionary<string, (BasePlanDig job, float at, SealPlan p)> _count = new Dictionary<string, (BasePlanDig job, float at, SealPlan p)>(StringComparer.Ordinal);
    internal static SealPlan Count(World server, Entity player, BasePlanRecord rec, BasePlanDig d, float now, bool raw = false)
    {
        if (!raw && _count.TryGetValue(d.Id, out var c) && c.job == d && now - c.at < 1f) return c.p;
        var waits = new List<(int x, int y)>(); foreach (var w in rec.DoorWait) waits.Add((w.X, w.Y));
        var p = AIBaseWiden.SealTiles(d, AIBasePlan.WidenBaseNow(), waits, Live(server, player), raw);
        if (raw) return p;
        _count[d.Id] = (d, now, p);
        AIBaseWiden.SealCounted(AIBasePlan.Widen, d, p);
        return p;
    }
    internal static void Forget(string id) => _count.Remove(id ?? "");
    internal static SealPlan LastSeal(BasePlanDig d) => _count.TryGetValue(d.Id, out var read) && read.job == d ? read.p : null;

    // ------------------------------------------------------------------ each look of a job after its dig

    /// <summary>
    /// Owns' look of a job after its dig (once a second a job): the seal's start (doors judged once, said), NextStep, the seal's count and its
    /// end. Returns the step a worker carries out now ("" none: waiting, ended — the job closed then and its end told).
    /// </summary>
    internal static string Look(World server, Entity player, BasePlanRecord rec, BasePlanDig d, float now, long unix)
    {
        var ws = AIBasePlan.Widen;
        bool computed = rec != null && new AITileReader(server).Ok;
        if (computed && d.Phase == AIBaseWiden.PhSeal && !d.DoorsJudged && !d.Broken)
        {
            var r0 = Count(server, player, rec, d, now, raw: true);
            AIBaseWiden.JudgeDoors(d, r0, AIBasePlan.WidenBaseNow(), Live(server, player), AIBaseWiden.WaitTiles(rec));   // review-impl2 하A: no made wall on a door_wait spot or its a · o
            var p0 = AIBaseWiden.Progress(d);
            var seal = Count(server, player, rec, d, now);
            AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} seal starts: R0 {r0.R.Count}, lost doors {d.LostDoors.Count} ({string.Join("; ", d.LostDoors.ConvertAll(e => $"{e.Kind} e({e.EX},{e.EY}){(e.HasSpot ? $" spot({e.SX},{e.SY})" : "")}{(e.HasKeep ? $" keep({e.KX},{e.KY})" : "")} {e.State}"))}), partition doors {d.PartDoors.Count}");
            AIBaseTidyRun.Tell($"[기지 설계] 넓히기 캐기 끝({p0.dug}칸). 넓힌 곳 둘레에서 막을 칸 {seal.Need}칸을 확인했어.");
            foreach (var o in AIBaseWiden.JudgedOpen(d))   // X7 (review 꼭2): an exit with no door spot anywhere — left open, told
                AIBaseTidyRun.Tell($"[기지 설계] ({o.x},{o.y}) 쪽 출구는 문을 달 자리가 없어서 열어 뒀어 — 직접 막아 줘.");
            foreach (var e in d.LostDoors) if (e.Make.Count > 0)   // X14 (HEAD 2026-11-19): a spot made one door wide
                AIBaseTidyRun.Tell($"[기지 설계] ({e.SX},{e.SY}) 쪽 출구는 문 달 자리가 없어서 양옆 {string.Join(" ", e.Make.ConvertAll(T))}에 벽을 세워 문 자리를 만든 뒤 문을 달게.");
        }
        string st = AIBaseWiden.NextStep(d, ws, computed, unix);
        if (!d.Open) { Ended(d, st); return ""; }
        if (st == "") return "";
        if (d.Phase == AIBaseWiden.PhSeal) return SealLook(server, player, rec, d, now, unix) ? (d.Open ? d.Phase : "") : "";
        if (d.Phase == AIBaseWiden.PhDoor) return DoorLook(server, player, rec, d, now, unix) ? d.Phase : "";
        if (d.Phase == AIBaseWiden.PhEdge) return EdgeLook(server, player, rec, d, now, unix) ? d.Phase : "";
        if (d.Phase == AIBaseWiden.PhStore) return StoreLook(rec, d, unix) ? d.Phase : "";
        return d.Phase;
    }

    // 1차 X4 (plan-6 3.5 'door 단계 끝 조건'): every exit and partition door ended → the end said, the next step (edge: its table of members
    // with an edge plan); false: nothing to do now
    static bool DoorLook(World server, Entity player, BasePlanRecord rec, BasePlanDig d, float now, long unix)
    {
        if (!AIBaseWiden.DoorsDone(d)) return true;
        var ws = AIBasePlan.Widen;
        string to = AIBaseWiden.After(d, AIBaseWiden.PhDoor, ws.EdgePlans);
        if (to == AIBaseWiden.PhEdge) AIBaseWiden.EdgeStart(ws, d, AIBaseWidenRun.MembersNow(now).FindAll(m => m.EdgePlan).ConvertAll(m => m.Name));
        AIBaseWiden.StepEnd(d, ws, unix);   // 고침4 (⑨′ 12-4): its worker the worker before (② next step, no 2 min wait)
        AIBaseWiden.Advance(d, to, unix);
        var hung = d.LostDoors.FindAll(e => e.State == WidenLostDoor.Hung); var kept = d.LostDoors.FindAll(e => e.State == WidenLostDoor.Kept);
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} doors done: hung {hung.Count}, kept {kept.Count}, open {d.LostDoors.FindAll(e => e.State == WidenLostDoor.Open).Count} → {to}");
        if (hung.Count + kept.Count > 0)
            AIBaseTidyRun.Tell($"[기지 설계] 넓힌 곳 문 정리 끝{(hung.Count > 0 ? $": 문 {string.Join(" ", hung.ConvertAll(e => T((e.SX, e.SY))))} 달았어" : "")}{(kept.Count > 0 ? $"{(hung.Count > 0 ? "," : ":")} 문 {string.Join(" ", kept.ConvertAll(e => T((e.EX, e.EY))))}은 그대로 두고 옆을 막았어" : "")}.");
        string st = AIBaseWiden.NextStep(d, ws, true, unix);
        if (!d.Open) Ended(d, st);
        return false;
    }

    // 1차 X4 (plan-6 3.8): the edge step waits for its table (each member repicks in its own look — EdgeTurn); empty → reseal once or store.
    // A restart lost the table (memory): it is made again from the members with an edge plan now
    static bool EdgeLook(World server, Entity player, BasePlanRecord rec, BasePlanDig d, float now, long unix)
    {
        var ws = AIBasePlan.Widen;
        if (!ws.EdgeTable.ContainsKey(d.Id) && !AIBaseWiden.EdgeTableDue(ws, d, unix)) return false;   // X13 (review-impl1 하12): after a restart every member's own look first
        if (!ws.EdgeTable.ContainsKey(d.Id)) AIBaseWiden.EdgeStart(ws, d, AIBaseWidenRun.MembersNow(now).FindAll(m => m.EdgePlan).ConvertAll(m => m.Name));
        if (ws.EdgeTable[d.Id].Count > 0) return true;
        string to = AIBaseWiden.After(d, AIBaseWiden.PhEdge, ws.EdgePlans);
        AIBaseWiden.StepEnd(d, ws, unix);   // 고침4
        AIBaseWiden.Advance(d, to, unix);
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} edge plans picked again → {to}{(to == AIBaseWiden.PhSeal ? $" (reseal {AIBaseWiden.Tiles(d.Reseal).Count()} tile(s), once)" : "")}");
        string st = AIBaseWiden.NextStep(d, ws, true, unix);
        if (!d.Open) Ended(d, st);
        return false;
    }

    // 1차 X5 (plan-6 3.9 하1 · 결정 21): the store step — at its start the leftover doors go to door_store (each holder puts its own in and
    // says so); once the worker's one turn ran (StoreRan) the job is done. false: nothing to do now
    static bool StoreLook(BasePlanRecord rec, BasePlanDig d, long unix)
    {
        var ws = AIBasePlan.Widen;
        int moved = AIBaseWiden.StoreBegin(d, rec, unix);
        if (moved > 0) AIBasePlan.WidenChanged($"BASEWIDEN store {d.Id}: {moved} leftover door(s) to door_store (their holders put them in)");
        if (!ws.StoreRan.Contains(d.Id)) return true;
        ws.StoreRan.Remove(d.Id);
        AIBaseWiden.Release(d, ws);
        AIBaseWiden.Advance(d, AIBaseWiden.Done, unix);
        Ended(d, "done");
        return false;
    }

    /// <summary>
    /// 1차 X4 (plan-6 3.8): this member picks its edge again for the job when it is in the table — the dug tiles held, the widen's doors kept
    /// (hung · shared spots, kept exits); a window not read (far): stays; the new gaps once for a reseal. Never a skill (false).
    /// </summary>
    internal static bool EdgeTurn(World server, Entity player, BasePlanDig d)
    {
        var ws = AIBasePlan.Widen;
        if (!AIBaseWiden.EdgeWants(ws, d, Me)) return false;
        long unix = AIBasePlan.Unix;
        if (!AIBaseWiden.EdgeDue(ws, d, Me, unix)) return false;   // X13 (review-impl1 하3): a far member tries again every 30 s
        var wr = AIBasePlan.WidenRecord();
        var keep = AIBaseWiden.EdgeKeeps(d, wr?.DoorWait.ConvertAll(w => (w.X, w.Y)));   // X7 (review 하9): an open spot too; X8 (review-impl1 꼭1): held as widen places, never the AI's edge doors
        keep.UnionWith(AIBaseWiden.WidenPlaces(wr));   // review-impl2 꼭1′: the jobs before this one keep their door places too
        var dug = new HashSet<(int x, int y)>(AIBaseWiden.Tiles(d.Dug));
        string r = AIEdge.WidenRepick(server, player, dug, keep, out var oldGaps, out var newGaps);
        bool stays = r == "far";
        AIBaseWiden.EdgeDone(ws, d, Me, stays);
        if (stays) { if (AIBaseWiden.EdgeFar(ws, d, Me, unix)) Log($"edge {d.Id} {Me}: far — stays in the table, tried again every {AIBaseWiden.EdgeFarSeconds} s"); return false; }   // X13 (review-impl1 하3): no log nor save each second
        if (r == "repicked") { var live = Live(server, player); AIBaseWiden.Reseal(d, oldGaps, newGaps, t => { var c = live(t.x, t.y); return c.Code != 'D' && AIBaseWiden.SealOpen(c); }); }
        AIBasePlan.WidenChanged($"BASEWIDEN edge {d.Id} {Me}: {r}{(r == "repicked" ? $" (new gap tiles {newGaps.Count}, reseal {AIBaseWiden.Tiles(d.Reseal).Count()})" : "")}");
        return false;
    }

    /// <summary>1차 X4 (plan-6 3.5 '맡는 멤버'): the member that must carry the next exit's door — ① its fallen door's holder ② a picked partition
    /// door's holder ③ the nearest member with a door in its bag; "" anyone (the pickups, ④ ⑤ ⑥).</summary>
    internal static string DoorWant(BasePlanDig d, IList<WidenMember> members)
    {
        if (AIBaseWiden.PicksLeft(d)) return "";
        var e = d.LostDoors.Find(x => !x.Ended && x.Kind != WidenLostDoor.Side && x.HasSpot);
        if (e == null) return "";
        if (e.Src == AIBaseWiden.SrcFellPick && e.Holder != "") return e.Holder;
        var p = d.PartDoors.Find(x => x.State == WidenPartDoor.Picked && x.Holder != "");
        if (p != null) return p.Holder;
        WidenMember best = null; float bd = float.MaxValue;
        var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        foreach (var m in members) if (m.Doors > 0 && AIBaseWiden.FreeNow(m, ws, unix)) {   // X7 (review 하8): a member that can take it now (X13: Core FreeNow, the same as ③'s bags)
            float dd = (m.X - e.SX) * (m.X - e.SX) + (m.Y - e.SY) * (m.Y - e.SY); if (dd < bd) { bd = dd; best = m; } }
        return best?.Name ?? "";
    }

    static void Ended(BasePlanDig d, string why)
    {
        Forget(d.Id);
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} after its dig: {why} ({d.State} {d.StopWhy})");
        if (d.StopWhy == AIBaseWiden.SealFail && SayOnce("sealfail|" + d.Id))
        {
            var left = AIBaseWiden.OpenLeft(d, AIBasePlan.Widen, AIBasePlan.WidenRecord());   // X11 (review-impl1 꼭4): the door spots still open too
            AIBaseTidyRun.Tell($"[기지 설계] 넓힌 곳 막기를 계산하지 못해서 멈췄어. 열린 곳 {left.Count}칸 {string.Join(" ", left.GetRange(0, Math.Min(4, left.Count)).ConvertAll(T))} … 직접 막아 줘.");
        }
        if (d.State == BasePlanDig.Done && SayOnce("opendoors|" + d.Id))
        {
            // 4.2 하4 (X3 build: no door step yet): the door spots stay open — told by tile
            var spots = d.LostDoors.FindAll(e => e.HasSpot && e.State != WidenLostDoor.Hung && e.State != WidenLostDoor.Kept);
            if (spots.Count > 0 && !AIBaseWiden.Built.Contains(AIBaseWiden.PhDoor))
                AIBaseTidyRun.Tell($"[기지 설계] 문 자리 {string.Join(" ", spots.ConvertAll(e => T((e.SX, e.SY))))}은(는) 아직 열려 있어(이 빌드는 문 달기가 없음) — 직접 막거나 문을 달아 줘.");
        }
        AIBasePlan.WidenEnded(d);
    }

    // the seal's count each look: a tile left open told once, blocks short eased, done → the next step; false: nothing to do now
    static bool SealLook(World server, Entity player, BasePlanRecord rec, BasePlanDig d, float now, long unix)
    {
        var p = Count(server, player, rec, d, now);
        int previouslyOpen = d.LeftOpen.Count;
        foreach (var l in AIBaseWiden.SealNote(d, p))
        {
            AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} ({l.n.x},{l.n.y}) left open: {l.why}");
            if (l.why == AIBaseWiden.KeepOpenWhy) AIBaseTidyRun.Tell($"[기지 설계] ({l.n.x},{l.n.y})는 {l.why}라 열어 뒀어.");
            else AIBaseTidyRun.Tell($"[기지 설계] ({l.n.x},{l.n.y})는 {l.why} 막지 못해 열어 뒀어 — 직접 막아 줘.");
        }
        if (previouslyOpen > d.LeftOpen.Count) AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id}: access changed, left open {d.LeftOpen.Count}");
        if (d.SealShort > 0 && p.Need < d.SealShort) d.SealShort = p.Need;
        // X7 (review 하7): every tile left is out for 3 min or not read — nobody is picked now (no failed start counted)
        if (!p.Done) return p.Targets().Exists(t => !AIBasePlan.Widen.TileOut(d.Id, t, unix));
        string to = AIBaseWiden.After(d, AIBaseWiden.PhSeal, AIBasePlan.Widen.EdgePlans);
        int lastWalls = AIBaseWiden.SealDoneWalls(AIBasePlan.Widen, d, Live(server, player));   // 고침4 검수 중2: a wall placed while another look moved the seal on — recorded too
        if (lastWalls > 0) Log($"seal {d.Id}: {lastWalls} wall(s) recorded at the seal's end (placed but not told before it moved on)");
        var walls = AIBasePlan.Widen.SealWallTiles(d.Id);
        if (walls.Count > 0) AIBasePlan.WidenReedge(d, walls);
        AIBaseWiden.StepEnd(d, AIBasePlan.Widen, unix);   // 고침4 (⑨′ d5): the seal's worker the worker before — the door / store step takes it up by ②
        AIBaseWiden.Advance(d, to, unix);
        d.SealShort = 0;
        AIBasePlan.WidenChanged($"BASEWIDEN dig {d.Id} sealed (pulls {d.Pulls.Count}, left open {d.LeftOpen.Count}) → {to}");
        int keptOpen = d.LeftOpen.FindAll(x => x.Why == AIBaseWiden.KeepOpenWhy).Count;
        if (keptOpen > 0) AIBaseTidyRun.Tell($"[기지 설계] 둘레 {AIBasePlan.Widen.SealWallCount(d.Id)}칸을 막고, 통로·밭·시설 조작 자리 {keptOpen}칸을 열어 뒀어.");
        else AIBaseTidyRun.Tell(AIBaseWiden.SealDoneText(AIBasePlan.Widen.SealWallCount(d.Id), d.Pulls.Count));
        string st = AIBaseWiden.NextStep(d, AIBasePlan.Widen, true, unix);
        if (!d.Open) { Ended(d, st); return false; }
        return false;
    }

    /// <summary>The worker's skill for the step now (seal: BaseSealSkill). true: started.</summary>
    internal static bool StartStep(World server, Entity player, BasePlanDig d, string step, float now)
    {
        var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        AISkill s = step == AIBaseWiden.PhSeal ? new BaseSealSkill(d.Id) : step == AIBaseWiden.PhDoor ? new BaseDoorSkill(d.Id) : step == AIBaseWiden.PhStore ? new BaseStoreSkill(d.Id) : (AISkill)null;
        if (s == null) return false;
        AIBaseWiden.Claim(d, ws, Me, unix);
        AIBody.StartSkill(server, player, s, now);
        if (AIBody.Current == s && s.Status == SkillStatus.Running) { AIBasePlan.WidenChanged($"BASEWIDEN {step} {d.Id} {Me} claims"); return true; }
        AIBaseWiden.Release(d, ws);
        var o = AIBaseWiden.WorkerFailed(ws, Me, s.Reason, unix);
        Log($"{step} {d.Id} {Me} could not start: {s.Reason} → {(o == AIBaseWiden.WorkerOut.Rest ? "rests 30 min" : "tried again later")}");
        return false;
    }

    /// <summary>3.2-4 / P4: the natural wall blocks a member has now (its bag and the base chests it knows) — Pick's seal_short test.</summary>
    /// X10 (review-impl1 꼭3): the chests counted as the seal takes from them (BlocksTakeable — standing now, not the host's open one, the share's part)
    internal static int BlocksOf(World server, Entity player)
    {
        int n = 0;
        foreach (var b in AIEdge.WallBlocks(server, player)) n += b.n;
        foreach (var r in BlockRows(server, player)) n += r.may;
        return n;
    }
    // X10 (review-impl1 꼭3 · 하2): the base chests' wall blocks this member may take now — one filter for BlocksOf and BlockChest
    static List<(int x, int y, string item, int may)> BlockRows(World server, Entity player)
    {
        var mem = new List<(int x, int y, string item, int n)>();
        foreach (var c in AIBase.KnownChests())   // the chests the member plans with (a base chest: the table's); one found with no way lately is left out
        {
            if (!AIBasePlanPlace.InMain(c.tile) || AIChestWay.Of(c.tile).NoWay) continue;
            foreach (var kv in c.items) if (kv.Value > 0 && IsWallItem(kv.Key)) mem.Add((c.tile.x, c.tile.y, kv.Key.ToString(), kv.Value));
        }
        if (mem.Count == 0) return new List<(int x, int y, string item, int may)>();
        var there = new HashSet<(int x, int y)>();
        foreach (var c in AIBase.ChestsWhere(server, player, t => AIBasePlanPlace.InMain(t))) { var t = AIBody.TileOf(c.pos); there.Add((t.x, t.y)); }
        var use = AIBaseTidyRun.HostUse();
        return AIBaseWiden.BlocksTakeable(mem, t => there.Contains(t), t => AIHostUse.Using(use, t.x, t.y, 1, 1), (item, x, y, n) => AIShare.ChestTakeAllowed(item, x, y, n, n, out _));
    }
    internal static bool IsWallItem(ObjectID id) { var info = PugDatabase.GetObjectInfo(id, 0); return info != null && info.tileType == PugTilemap.TileType.wall; }

    /// <summary>A base chest this member knows that holds wall blocks it may take (3.4 block sources: a base chest last). null: none.</summary>
    internal static (Entity chest, ObjectID item, int n)? BlockChest(World server, Entity player, int want)
    {
        foreach (var r in BlockRows(server, player))
        {
            if (!Enum.TryParse(r.item, out ObjectID id)) continue;
            var ch = AIBase.ChestsWhere(server, player, t => t.x == r.x && t.y == r.y);
            if (ch.Count == 0) continue;
            return (ch[0].entity, id, Math.Min(want, r.may));
        }
        return null;
    }
}

/// <summary>The skills a widen job runs after its dig (one job each): Owns lets them run as BaseDigSkill.</summary>
public abstract class BaseStepSkill : AISkill
{
    protected readonly string _id;
    protected BaseStepSkill(string jobId, string step, string name) { _id = jobId; Name = name; string rawKey = "basedig:" + jobId + ":" + step; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "basedig:d#:" + step)); }
    protected BasePlanDig D => AIBasePlan.WidenRecord()?.Dig(_id);
    protected static string Me => AIAgent.Cur?.Name ?? "";
    protected static void Log(string s) => AIPlayerSpikeMod.Log("BASEWIDEN " + s);
    protected bool Fail(string why, string shape = null) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed(why, shape ?? why)); return false; }
}

/// <summary>
/// 기지 넓히기 1차 X3 (plan-6 3.4): one turn of the seal — up to 14 tiles (two batches), the nearest gap first: a natural object broken (Q5), the
/// items on the tile picked (X0-4ⓕ), a block got (bag → beside the dug tiles → a base chest → short: P4), the wall placed from an inside stand.
/// </summary>
public class BaseSealSkill : BaseStepSkill
{
    enum Ph { Next, Break, Pick, Settle, Take, GetDrop, Place }
    const float PlaceSeconds = 40f, SettleSeconds = 1.5f, TouchEvery = 1f;
    const int PressesMax = 4;
    Ph _ph = Ph.Next;
    readonly Queue<(int x, int y)> _todo = new Queue<(int x, int y)>();
    HashSet<(int x, int y)> _pull = new HashSet<(int x, int y)>(), _breaks = new HashSet<(int x, int y)>(), _inside = new HashSet<(int x, int y)>();
    Dictionary<(int x, int y), (int nx, int ny)> _pullFor = new Dictionary<(int x, int y), (int nx, int ny)>();
    (int x, int y) _t; AISkill _sub; float _subAt, _touchAt; int _done, _tries;
    readonly List<(int x, int y)> _walled = new List<(int x, int y)>();

    public BaseSealSkill(string jobId) : base(jobId, "seal", "넓힌 곳 막기") { }

    public override bool Start(World server, Entity player, float now)
    {
        var d = D; var rec = AIBasePlan.WidenRecord();
        if (d == null || !d.Open || d.Phase != AIBaseWiden.PhSeal) return Fail("막기 단계의 일감이 아님");
        var p = AIBaseWidenSteps.Count(server, player, rec, d, now);
        if (p.Done) return Fail("지금 막을 칸 없음");
        var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        foreach (var u in p.U) _inside.Add(u);
        foreach (var e in d.LostDoors) if (e.Make.Count > 0 && e.HasSpot && !e.Ended) _inside.Add((e.SX, e.SY));   // X14: a made spot's side walls placed from the spot
        foreach (var t in AIBasePlan.WidenBaseNow()) _inside.Add(t);
        foreach (var b in p.Breaks) _breaks.Add(b);
        foreach (var x in p.Pulls) { _pull.Add((x.ux, x.uy)); _pullFor[(x.ux, x.uy)] = (x.nx, x.ny); }
        var targets = p.Targets().FindAll(t => !ws.TileOut(d.Id, t, unix));
        if (targets.Count == 0) return Fail("막을 칸이 모두 잠시 빠짐(3분)", "막을 칸이 모두 잠시 빠짐(#분)");
        var me = AIBody.Pos(server, player);
        int n = 0;
        foreach (var batch in AIBaseWiden.SealOrder(targets, me.x, me.z)) { foreach (var t in batch) if (n < AIBaseWiden.SealTurnTiles) { _todo.Enqueue(t); n++; } }
        if (AIBaseWidenSteps.BlocksOf(server, player) <= 0 && AIBaseWidenSteps.BlockChest(server, player, 1) == null && DropNear(server, player, d) == null)
        {
            Short(d, p.Need);
            return Fail($"막을 블록이 없음({p.Need}개 모자람)", "막을 블록이 없음(#개 모자람)");
        }
        d.SealShort = 0;
        _touchAt = now;
        Facts.Add($"seal {d.Id}: {p.Need} tile(s) left, this turn {_todo.Count}: {string.Join(" ", new List<(int x, int y)>(_todo).ConvertAll(t => $"({t.x},{t.y})"))}");
        return true;
    }

    // P4: blocks short — the job waits for a member with enough (Pick), told once
    void Short(BasePlanDig d, int need)
    {
        if (!AIBaseWiden.SealShortSet(d, need)) return;   // X10 (review-impl1 꼭3): the same shortage again — no log, no save, no line
        var left = AIBasePlan.Widen.LastR.TryGetValue(d.Id, out var r) ? r : new List<(int x, int y)>();
        AIBasePlan.WidenChanged($"BASEWIDEN seal {d.Id}: blocks short {need} — waits (P4)");
        if (AIBaseWidenSteps.SayOnce("short|" + d.Id))
            AIBaseTidyRun.Tell($"[기지 설계] 막을 블록이 {need}개 모자라. 흙·돌 블록이 생기면 마저 막을게(열린 곳 {left.Count}칸 {string.Join(" ", left.GetRange(0, Math.Min(4, left.Count)).ConvertAll(t => $"({t.x},{t.y})"))} …).");
    }

    // 3.4 블록 출처 ③: a wall block on the ground within 8 of the job's dug tiles (seen now)
    static int2? DropNear(World server, Entity player, BasePlanDig d)
    {
        var dug = new HashSet<(int x, int y)>(AIBaseWiden.Tiles(d.Dug));
        foreach (var i in AIObservation.Take(server, player, false).items)
        {
            if (!AIBaseWidenSteps.IsWallItem(i.id)) continue;
            var t = AIBody.TileOf(i.pos);
            foreach (var g in dug) if (math.abs(g.x - t.x) <= 8 && math.abs(g.y - t.y) <= 8) return t;
        }
        return null;
    }

    void Sub(World server, Entity player, AISkill s, Ph ph, float now)
    {
        s.StartTime = now; s.StartPos = AIBody.Pos(server, player);
        _sub = s; _ph = ph; _subAt = now;
        if (!s.Start(server, player, now)) { _sub = null; Ended(server, player, s, false, now); }
    }

    // textKey: text as the failure keys read it (a step's walk facts as their stable key, AISkill.FailKey); null: text itself
    void Miss(BasePlanDig d, (int x, int y) t, SealMiss why, string text, float now, string textShape = null)
    {
        if (why == SealMiss.AccessChanged)
        {
            AIBaseWidenSteps.Forget(d.Id);
            _ph = Ph.Next;
            return;
        }
        AIPlanner.RecordFailure(Name, "baseseal:#,#", $"(#,#) {textShape ?? text}", $"({t.x},{t.y}) {text}", new[] { $"({t.x},{t.y})" }, AIBrain.Goal.IsReal ? AIBrain.Goal.Text : "", now);
        var ws = AIBasePlan.Widen; long unix = AIBasePlan.Unix;
        int n = AIBaseWiden.SealFailed(d, t, why);
        ws.TileFail(d.Id, t, unix + AIBaseWiden.TileOutSeconds);
        AIBasePlan.WidenChanged($"BASEWIDEN seal {d.Id} ({t.x},{t.y}) {why}: {text}{(n > 0 ? $" — fail {n}/{AIBaseWiden.SealFailMax}" : " (not counted)")}, left out 3 min");
        _ph = Ph.Next;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var d = D; var ws = AIBasePlan.Widen;
        if (d == null || !d.Open || d.Phase != AIBaseWiden.PhSeal) { Subs(server); return Finish(SkillStatus.Cancelled, "막기 일감이 끝났거나 단계가 바뀜"); }
        if (now >= _touchAt) { _touchAt = now + TouchEvery; AIBaseWiden.Touch(d, ws, AIBasePlan.Unix); }
        if (_sub != null)
        {
            var bi = _sub.Tick(server, player, now);
            if (_sub.Status == SkillStatus.Running)
            {
                if (_ph == Ph.Place && _sub is PlaceSkill ps && (ps.Presses >= PressesMax && !bi.secondary || now - _subAt > PlaceSeconds))
                {
                    Subs(server);
                    Miss(d, _t, SealMiss.GameRefused, ps.Presses >= PressesMax ? $"{ps.Presses}번 눌러도 놓이지 않음(게임 거절)" : $"{PlaceSeconds:0}초 안에 놓지 못함", now, ps.Presses >= PressesMax ? "#번 눌러도 놓이지 않음(게임 거절)" : "#초 안에 놓지 못함");
                    return BodyInput.Idle;
                }
                return bi;
            }
            var s = _sub; _sub = null; s.Cleanup(server);
            Ended(server, player, s, s.Status == SkillStatus.Done, now);
            return BodyInput.Idle;
        }
        if (_ph == Ph.Settle)
        {
            if (now - _subAt < SettleSeconds) return BodyInput.Idle;
            var o = AIBaseWidenSteps.Objs(server, player);
            if (_broke) { _broke = false; return PickOrPlace(server, player, d, now); }
            if (o.Items.Contains(_t)) { Miss(d, _t, SealMiss.PickFailed, "품목을 줍지 못함(가방이 찼을 수 있음) — 벽을 놓으면 묻힘", now); return BodyInput.Idle; }
            return Place(server, player, d, now);
        }
        return Next(server, player, d, now);
    }

    BodyInput Next(World server, Entity player, BasePlanDig d, float now)
    {
        var tr = new AITileReader(server);
        while (_todo.Count > 0)
        {
            if (_done >= AIBaseWiden.SealTurnTiles) break;
            _t = _todo.Dequeue(); _tries = 0;
            var p = new int2(_t.x, _t.y);
            if (tr.HasWall(p, out _, out _, out _)) continue;   // walled meanwhile
            var o = AIBaseWidenSteps.Objs(server, player);
            if (o.Doors.Contains(_t)) continue;
            if (AIBasePlan.WallAccess(server, player, tr).Blocks(p.x, p.y)) { AIBaseWidenSteps.Forget(d.Id); continue; }
            if (_breaks.Contains(_t) && o.Objs.TryGetValue(_t, out var ob) && ob.kind == "natural")
            {
                Sub(server, player, new BreakSkill(ob.e), Ph.Break, now);   // Q5: a natural object broken first, then walled
                return BodyInput.Idle;
            }
            return PickOrPlace(server, player, d, now);
        }
        return Done(d);
    }

    BodyInput PickOrPlace(World server, Entity player, BasePlanDig d, float now)
    {
        var o = AIBaseWidenSteps.Objs(server, player);
        if (o.Items.Contains(_t))
        {
            Sub(server, player, TunnelSkill.FastWalk(new int2(_t.x, _t.y), "아이템"), Ph.Pick, now);   // X0-8①: standing on it picks it up
            return BodyInput.Idle;
        }
        return Place(server, player, d, now);
    }

    BodyInput Place(World server, Entity player, BasePlanDig d, float now)
    {
        var tr = new AITileReader(server);
        var p = new int2(_t.x, _t.y);
        bool water = AIFarm.IsWater(tr, p);
        var block = AIEdge.BlockFor(server, player, water);
        if (block == ObjectID.None)
        {
            if (_tries++ < 2)
            {
                var drop = DropNear(server, player, d);
                if (drop.HasValue) { _todoFront = _t; Sub(server, player, TunnelSkill.FastWalk(drop.Value, "아이템"), Ph.GetDrop, now); return BodyInput.Idle; }
                var ch = AIBaseWidenSteps.BlockChest(server, player, AIBaseWiden.SealTurnTiles);
                if (ch.HasValue) { _todoFront = _t; Sub(server, player, new TakeSkill(ch.Value.chest, ch.Value.item, ch.Value.n), Ph.Take, now); return BodyInput.Idle; }
            }
            var left = AIBasePlan.Widen.SealLeft.TryGetValue(d.Id, out int n) ? n : _todo.Count + 1;
            Short(d, left);
            AIBaseWiden.TurnEnd(d, AIBasePlan.Widen, Me, AIBasePlan.Unix);   // X10 (review-impl1 꼭3): let go — Pick takes only a member with the blocks (no 1 s loop)
            return Finish(_done > 0 ? SkillStatus.Done : SkillStatus.Failed, FailureReasonFact.Fixed($"막을 블록이 없음 — {_done}칸 막음, {left}칸 남음(블록이 생기면 이어 감)", "막을 블록이 없음 — #칸 막음, #칸 남음(블록이 생기면 이어 감)"));
        }
        var stand = InsideStand(tr, p);
        if (!stand.HasValue) { Miss(d, _t, SealMiss.NoStand, "안쪽 설 칸 없음", now); return BodyInput.Idle; }
        Sub(server, player, new PlaceSkill(block, p, false, stand, true), Ph.Place, now);
        return BodyInput.Idle;
    }
    (int x, int y)? _todoFront;
    bool _broke;

    // an inside stand: a 4-next tile of the base now (U, the base) one can stand on (a walled pull tile is not), not the spawn pad
    int2? InsideStand(AITileReader tr, int2 t)
    {
        foreach (var dv in new[] { new int2(1, 0), new int2(-1, 0), new int2(0, 1), new int2(0, -1) })
        {
            var n = t + dv;
            if (!_inside.Contains((n.x, n.y))) continue;
            if (!tr.Walkable(n) || AIPlaceGrid.SpawnPad(n.x, n.y)) continue;
            return n;
        }
        return null;
    }

    void Ended(World server, Entity player, AISkill s, bool ok, float now)
    {
        var d = D; if (d == null) return;
        switch (_ph)
        {
            case Ph.Break:
                if (!ok && AIBaseWiden.SealAlreadyResolved(s.End, false, isPlace: false)) { _broke = true; _ph = Ph.Settle; _subAt = now; return; }
                if (!ok && !BreakSkill.GoneOther(s)) { Miss(d, _t, SealMiss.ModRefused, "자연 물체를 부수지 못함: " + s.Reason, now, "자연 물체를 부수지 못함: " + s.ResolveFailure().Shape); return; }   // 검수 1 중2 (c) / 하6: an object someone else broke is gone: the seal goes on
                _broke = true; _ph = Ph.Settle; _subAt = now; return;   // X7 (review 하13): its drop comes and the object goes first, then the tile read again
            case Ph.Pick:
                _ph = Ph.Settle; _subAt = now; return;   // the pickup takes a moment; then the tile is looked at again
            case Ph.GetDrop: case Ph.Take:
                if (_todoFront.HasValue) { _t = _todoFront.Value; _todoFront = null; }
                if (!ok) { string op = _ph == Ph.Take ? "take" : "pickup"; string bf = $"({_t.x},{_t.y}) block {op} failed: "; AIPlanner.RecordFailure(Name, "baseseal:#,#", $"(#,#) block {op} failed: " + s.ResolveFailure().Shape, bf + s.Reason, new[] { $"({_t.x},{_t.y})" }, AIBrain.Goal.IsReal ? AIBrain.Goal.Text : "", now); Log($"seal {d.Id}: block {op} failed: {s.Reason}"); }
                Place(server, player, d, now); return;
            case Ph.Place:
                if (!ok)
                {
                    if (AIBaseWiden.SealAlreadyResolved(s.End, new AITileReader(server).HasWall(new int2(_t.x, _t.y), out _, out _, out _), isPlace: true))
                    {
                        AIBaseWidenSteps.Forget(d.Id);
                        _ph = Ph.Next;
                        return;
                    }
                    var ps = s as PlaceSkill;
                    var why = AIBaseWiden.SealMissOf(s.Reason);
                    if (ps != null && ps.BodyBlocked) why = SealMiss.Mob;
                    else if ((ps == null || !ps.TileFault) && why != SealMiss.NoBlocks && why != SealMiss.AccessChanged && why != SealMiss.Mob) why = SealMiss.GameRefused;
                    Miss(d, _t, why, s.Reason, now, s.ResolveFailure().Shape); return;
                }
                _done++; _walled.Add(_t); AIBasePlan.Widen.SealWalled(d.Id, _t);   // 고침4: a dig-fill cell of the walks (TunnelSkill.WidenSealWalls — closed way first, filled once opened), counted for the notice
                if (_pullFor.TryGetValue(_t, out var n) && !d.Pulls.Exists(x => x.UX == _t.x && x.UY == _t.y)) d.Pulls.Add(new WidenPull { UX = _t.x, UY = _t.y, NX = n.nx, NY = n.ny });
                AIBasePlan.WidenChanged($"BASEWIDEN seal {d.Id} ({_t.x},{_t.y}) walled{(_pull.Contains(_t) ? " (one tile in)" : "")} — {_done} this turn");
                AIBaseWidenSteps.Forget(d.Id);
                _ph = Ph.Next; return;
        }
        _ph = Ph.Next;
    }

    BodyInput Done(BasePlanDig d)
    {
        AIBaseWiden.TurnEnd(d, AIBasePlan.Widen, Me, AIBasePlan.Unix);   // 3.2-3: the worker before — taken again after 3 s unless the brain moved on
        if (_walled.Count > 0) AIBasePlan.WidenReedge(d, _walled);
        return Finish(SkillStatus.Done, $"넓힌 곳 막기: {_done}칸 막음");
    }

    void Subs(World server) { if (_sub != null) { _sub.Status = SkillStatus.Cancelled; _sub.Cleanup(server); _sub = null; } }
    public override void Cleanup(World server) { Subs(server); }
    public override string Progress(World server, Entity player) => $"넓힌 곳 막기 {_done}칸, 지금 ({_t.x},{_t.y})";
}
