// AIGrave — opening this member's own grave (실기 D9 (가)(나), 2026-11-09 user decision). (가) the plan step
// {"do":"recover_grave","where":"tile:x,y"}: walk to the grave (the goto walk, digging through), swing at the own grave,
// complete when it is gone and the bag gained. (나) the field choice "내 무덤 열기(잃은 물건: …)" whenever an own grave is in
// view, any goal; it runs the same swing (BreakSkill in grave mode). Rules and texts: Core/AIGraveRules.
//
// Whose grave: the grave's ClaimedByPlayerGuidCD.playerGuid against this member's server player entity's
// PlayerGhost.playerGuid — the value the game compares when a swing hits a grave (EntityMonoBehaviour.IsClaimedByPlayer
// in PlayerController) and the one AIVitals uses to find the grave at the stand-up. For an AI character (thin client)
// that guid is Hash128.Parse(thin world name) (AIPlayerSpikeMod.WorldId notes); that the game claims its grave with it is
// not seen in a live game yet.
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static class AIGrave
{
    private sealed class State
    {
        public bool HasTarget; public int2 Target;        // the step's grave tile
        public Entity Grave = Entity.Null; public bool Found;   // the step's grave once known (tracked since the down or seen)
        public Dictionary<string, int> BagAtStart = new Dictionary<string, int>();
        // 무덤 회수 착각 ② (2026-11-23): the grave skill's opening of the step's grave — the bag right before the hit (the
        // completion's base instead of BagAtStart) and the lost items of its down record (null: no record)
        public Entity OpenedGrave = Entity.Null; public Dictionary<string, int> BagBeforeHit, Lost; public string FullNear;   // FullNear: 가방 꽉 참, the grave tile
        // 검수1 중요1: the pickup wait's state, handed over when the grave went (GraveGone) — a grave skill cut in its wait (a
        // fight, another action) leaves it here and GoalDone runs the same wait (PickupNext; the one sort when not fighting)
        public float GoneAt = -1f, WaitFrom, RiseAt = -1f; public int RecUnits; public bool Tidied, PickupOver; public float3 GravePos;
        public AISkill TidyRun; public string TidyEnd = "";
        public Dictionary<string, int> GroundBag; public float GroundAt = -1f;   // 실기 c972ecc8 결함 1: the bag at the last ground look
        // 여러 번 회수 (A안): the step goes back for a ground-left record's items (its grave gone): the record, the visit's
        // pickup state (GroundWaitSkill), what came this visit and why it ended
        public bool GroundMode, GroundOver; public DownLoss GroundRec; public Dictionary<string, int> GroundStart; public List<DownLoss> GroundPool;
        public Dictionary<string, int> GroundVisit; public string GroundWhy = "";
        public HashSet<DownLoss> CoNoted = new HashSet<DownLoss>();   // 검수4 중요3 (다): co-broken records this opening noted provisionally
        public Dictionary<string, int> FinalRec;   // 검수2 중요A: the settled recovered of the opening (the completion counts this, not the bag now)
        public string LastWhy = "";
        public int OldInView, FarKnown;   // N9: own graves in view of the last build not offered (loss unknown; known beyond MaxChoices)
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.Grave);

    // N9: the decision input's fact line for the own graves in view that are not offered ("" when none)
    public static string OldGravesLine() => AIGraveRules.OldGravesLine(S.OldInView, S.FarKnown);

    // N9: the own graves in view that are a tracked down's grave (this session's lost_on_down, not gone): the grave entity
    // the vitals found for the down, else the own grave in view nearest its tile (within SameGraveTiles) — one each, so
    // old graves lying beside it (downs at the same place) do not pass for it
    private static HashSet<Entity> LostOnDownInView(EntityManager em, List<(DownLoss loss, Entity grave)> tracked, List<Seen> vis)
    {
        var set = new HashSet<Entity>();
        foreach (var t in tracked)
        {
            if (t.loss.Gone) continue;
            if (t.grave != Entity.Null) { if (Alive(em, t.grave)) set.Add(t.grave); continue; }
            var at = new int2(t.loss.GraveX, t.loss.GraveZ); Entity best = Entity.Null; float bd = float.MaxValue;
            foreach (var g in vis) { if (!g.mine || set.Contains(g.e)) continue; float d = math.distance((float2)g.tile, (float2)at); if (d <= AIGraveRules.SameGraveTiles && d < bd) { bd = d; best = g.e; } }
            if (best != Entity.Null) set.Add(best);
        }
        return set;
    }

    internal static List<(Entity e, int2 tile, float dist)> VisibleLostGraves(World server, Entity player, float3 pos)
    {
        var res = new List<(Entity, int2, float)>();
        var tracked = AIVitals.TrackedGraves();
        if (tracked.Count == 0) return res;
        var vis = InView(server, player, pos);
        if (vis.Count == 0) return res;
        var lost = LostOnDownInView(server.EntityManager, tracked, vis);
        foreach (var g in vis)
            if (g.mine && lost.Contains(g.e)) res.Add((g.e, g.tile, g.dist));
        return res;
    }

    public struct Seen { public Entity e; public int2 tile; public float3 pos; public float dist; public bool mine; }

    private static bool MyGuid(EntityManager em, Entity player, out Unity.Entities.Hash128 guid)
    {
        guid = default;
        if (!em.HasComponent<PlayerGhost>(player)) return false;
        guid = em.GetComponentData<PlayerGhost>(player).playerGuid; return true;
    }

    // A grave still there (not opened: PickupGrave sets its health to 0).
    public static bool Alive(EntityManager em, Entity e) => e != Entity.Null && em.Exists(e) && em.HasComponent<PlayerGraveCD>(e)
        && !(em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0)
        && !(em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e));

    internal static bool IsOwnGrave(EntityManager em, Entity player, Entity e)
        => e != Entity.Null && em.Exists(e) && em.HasComponent<PlayerGraveCD>(e)
            && MyGuid(em, player, out var guid)
            && em.HasComponent<ClaimedByPlayerGuidCD>(e)
            && em.GetComponentData<ClaimedByPlayerGuidCD>(e).playerGuid == guid;

    // Graves on this member's screen (own and others'), nearest first.
    public static List<Seen> InView(World server, Entity player, float3 pos)
    {
        var res = new List<Seen>();
        var em = server.EntityManager;
        bool hasGuid = MyGuid(em, player, out var guid);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGraveCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (!Alive(em, e)) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(pos, p.xz)) continue;
                bool mine = hasGuid && em.HasComponent<ClaimedByPlayerGuidCD>(e) && em.GetComponentData<ClaimedByPlayerGuidCD>(e).playerGuid == guid;
                res.Add(new Seen { e = e, tile = AIBody.TileOf(p), pos = p, dist = math.distance(pos.xz, p.xz), mine = mine });
            }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    private static bool Near(int2 a, int2 b) => math.distance((float2)a, (float2)b) <= AIGraveRules.SameGraveTiles;

    private static Dictionary<string, int> Named(Dictionary<ObjectID, int> bag)
    {
        var d = new Dictionary<string, int>();
        if (bag != null) foreach (var kv in bag) d[kv.Key.ToString()] = kv.Value;
        return d;
    }

    // The graves the vitals tracked since downs, as the rule sees them (same order as `tracked`).
    private static List<AIGraveRules.Known> Known(World server, out List<(DownLoss loss, Entity grave)> tracked)
    {
        tracked = AIVitals.TrackedGraves();
        var em = server.EntityManager;
        var k = new List<AIGraveRules.Known>();
        foreach (var t in tracked)
            k.Add(new AIGraveRules.Known { X = t.loss.GraveX, Y = t.loss.GraveZ, At = t.loss.At, Gone = t.loss.Gone || (t.grave != Entity.Null && !Alive(em, t.grave)) });
        return k;
    }

    // The down record of a grave (null: none): the grave entity is matched first; by tile only when the record has no entity,
    // then the nearest record not gone yet. includeGone (무덤 회수 착각, the opening just done): a record the vitals already
    // saw gone still matches by tile.
    internal static DownLoss LostRecord(List<(DownLoss loss, Entity grave)> tracked, Entity grave, int2 tile, bool includeGone)
    {
        foreach (var t in tracked) if (t.grave != Entity.Null && t.grave == grave) return t.loss;
        int best = -1; float bestDist = float.MaxValue;
        for (int i = 0; i < tracked.Count; i++)
        {
            var t = tracked[i];
            if (t.grave != Entity.Null || (t.loss.Gone && !includeGone)) continue;   // a record bound to another grave, or one already opened
            var at = new int2(t.loss.GraveX, t.loss.GraveZ); if (!Near(at, tile)) continue;
            float d = math.distance((float2)at, (float2)tile); if (d < bestDist) { bestDist = d; best = i; }
        }
        return best >= 0 ? tracked[best].loss : null;
    }

    // ------------------------------------------------------------------ 무덤 회수 착각 (2026-11-23 user decision ①②③)

    // The grave skill (BreakSkill in grave mode) at its start: the lost items of that grave's down record (null: none).
    public static Dictionary<string, int> LostOf(Entity grave, float3 gravePos)
    {
        try { var l = LostRecord(AIVitals.TrackedGraves(), grave, AIBody.TileOf(gravePos), false); var items = AIDownLossRules.KnownItems(l); return items == null ? null : new Dictionary<string, int>(items); }
        catch { return null; }
    }

    // The grave skill's recovered / missing (Core/AIGraveRules) between the bag right before the hit and now.
    public static Dictionary<string, int> RecoveredOf(Dictionary<string, int> lost, Dictionary<ObjectID, int> beforeHit, Dictionary<ObjectID, int> now)
        => AIGraveRules.Recovered(lost, Named(beforeHit), Named(now));

    // 가방 꽉 참 (2026-11-23): the bag has room for at least one lost item still missing (an empty slot, or a stack of it:
    // AIBody.BagHasRoomFor, as for items on the ground); true when nothing is missing or a name is not an item id.
    public static bool RoomForMissing(World server, Entity player, Dictionary<string, int> lost, Dictionary<string, int> recovered)
    {
        var miss = AIGraveRules.Missing(lost, recovered);
        if (miss.Count == 0) return true;
        foreach (var k in miss.Keys)
        {
            if (!Enum.TryParse(k, out ObjectID id)) return true;
            if (AIBody.BagHasRoomFor(server, player, id)) return true;
        }
        return false;
    }

    // 검수1 중요1: the grave skill saw the step's grave go — the bag right before the hit and the lost items are the step's
    // completion base from now (not only when the skill ends), and its pickup wait is known here.
    public static void GraveGone(Entity grave, float3 gravePos, Dictionary<string, int> lost, Dictionary<ObjectID, int> beforeHit, float now)
    {
        var s = S;
        if (!s.Found || s.Grave != grave || s.GoneAt >= 0f) return;
        s.OpenedGrave = grave; s.BagBeforeHit = Named(beforeHit); s.Lost = lost; s.GravePos = gravePos;
        s.GoneAt = now; s.WaitFrom = now; s.RiseAt = -1f; s.RecUnits = 0; s.PickupOver = false;
    }

    // 검수1 중요1: the grave skill ended (cut) in its pickup wait — the record takes what came so far; for the step's grave the
    // wait's state goes on in GoalDone (PendingWait).
    public static void SkillCut(World server, Entity player, Entity grave, float3 gravePos, Dictionary<string, int> lost, Dictionary<ObjectID, int> beforeHit,
        float now, bool tidied, float waitFrom, float riseAt, int recUnits, string tidyEnd, bool down = false, Dictionary<ObjectID, int> lastBag = null, bool fullAtCut = false, float goneAt = -1f)
    {
        try
        {
            var s = S;
            bool step = s.Found && s.Grave == grave;
            bool final = AIGraveRules.CutFinal(down, step);   // 검수2 중요A: a down ends the wait with the result so far
            if (step) { GraveGone(grave, gravePos, lost, beforeHit, now); s.Tidied = tidied; s.WaitFrom = waitFrom; s.RiseAt = riseAt; s.RecUnits = recUnits; s.TidyEnd = tidyEnd ?? ""; }
            AIPlayerSpikeMod.Log($"GRAVE: the grave skill was cut in its pickup wait{(down ? " by a down — the result so far is final (the bag after the down is not counted)" : step ? " — the step's end goes on waiting by the same rule" : "")}");
            var bag = down && lastBag != null ? lastBag : AIBody.InventoryCounts(server, player);   // a down: the skill's last look before it
            // 실기 c972ecc8 결함 3: a down while the bag had no room — what did not come lies on the ground, said as for a full bag
            bool fullDown = down && fullAtCut;
            Opened(grave, gravePos, lost, Named(beforeHit), Named(bag), down ? AIGraveRules.DownCutWhy : "기술이 끊김(그때까지)", fullDown, tidyEnd ?? "", final, fullDown ? AIGraveRules.DownFullWhy(tidied) : null, goneAt);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("grave: skill cut note failed", e); }
    }

    // 검수1 중요1: the pickup wait of the step's grave after its skill was cut, by the skill's own rule (PickupNext). True when
    // it is over (the record took the result); false while waiting (note says so). The one sort starts only when not fighting.
    private static bool PendingWait(World server, Entity player, State s, out string note)
    {
        note = AIGraveRules.OpenedStallText(true, "");
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (s.TidyRun != null)
        {
            if (s.TidyRun.Status == SkillStatus.Running && AIBody.Current == s.TidyRun) return false;
            s.TidyEnd = $"{s.TidyRun.Status}: {s.TidyRun.Reason}"; s.TidyRun = null; s.WaitFrom = now; s.RiseAt = -1f;
            AIPlayerSpikeMod.Log($"GRAVE: the step's bag sort for the grave's items ended — {s.TidyEnd}");
        }
        var bag = Named(AIBody.InventoryCounts(server, player));
        var rec = AIGraveRules.Recovered(s.Lost, s.BagBeforeHit, bag);
        int units = AIGraveRules.Units(rec);
        if (s.RiseAt < 0f || units > s.RecUnits) { s.RecUnits = units; s.RiseAt = now; }
        var step = AIGraveRules.PickupNext(s.Lost, rec, RoomForMissing(server, player, s.Lost, rec), s.Tidied, now - s.WaitFrom, now - s.RiseAt, out string why);
        if (step == AIGraveRules.PickupStep.Wait) return false;
        if (step == AIGraveRules.PickupStep.Tidy)
        {
            if (AIBrain.InCombatNow) { note += " (가방에 자리 없음 — 싸움 뒤 가방 정리)"; return false; }
            s.Tidied = true;
            AIPlayerSpikeMod.Log($"GRAVE: the step's grave items missing {AIGraveRules.CountText(AIGraveRules.Missing(s.Lost, rec))} and no room in the bag — one bag sort (the grave skill was cut)");
            var t = new BagTidySkill(AIGoals.GoalRevision); s.TidyRun = t;
            AIBody.StartSkill(server, player, t, now);
            return false;
        }
        SetWorld(server);
        Opened(s.Grave, s.GravePos, s.Lost, s.BagBeforeHit, bag, why, why == AIGraveRules.BagFullWhy, s.TidyEnd, true, null, s.GoneAt);
        return true;
    }

    // The grave skill's end after its pickup wait: the down record takes what came back and what did not (the report's
    // lost_on_down), and for the step's grave the completion counts from the bag right before the hit. full: ended for a
    // full bag after the one sort (the record says it with the grave's tile); tidy: the sort's end ("" none).
    public static bool Opened(Entity grave, float3 gravePos, Dictionary<string, int> lost, Dictionary<ObjectID, int> beforeHit, Dictionary<ObjectID, int> now, string why, bool full = false, string tidy = "", float goneAt = -1f)
        => Opened(grave, gravePos, lost, Named(beforeHit), Named(now), why, full, tidy, true, null, goneAt);
    // final: the wait is over (false: a cut skill's note so far, the step waits on)
    private static bool Opened(Entity grave, float3 gravePos, Dictionary<string, int> lost, Dictionary<string, int> beforeHit, Dictionary<string, int> now, string why, bool full, string tidy, bool final, string fullWhy = null, float goneAt = -1f)
    {
        try
        {
            var rec = AIGraveRules.Recovered(lost, beforeHit, now);
            var miss = AIGraveRules.Missing(lost, rec);
            int2 tile = AIBody.TileOf(gravePos);
            var tracked = AIVitals.TrackedGraves();
            var l = LostRecord(tracked, grave, tile, true);
            // 합본실기 18147729 결함 5: other own graves the same swing broke (records at that place whose grave is gone now, not
            // noted yet, gone within CoBrokenSeconds): the gain is shared out by their lost items (the step's record first)
            var s0 = S;
            if (goneAt < 0f) goneAt = s0.Found && s0.Grave == grave && s0.GoneAt >= 0f ? s0.GoneAt : UnityEngine.Time.realtimeSinceStartup;
            var co = CoBroken(tracked, grave, l, tile, goneAt, s0.Found && s0.Grave == grave ? s0.CoNoted : null);
            List<Dictionary<string, int>> shares = null;
            if (co.Count > 0 && lost != null)
            {
                var losts = new List<IDictionary<string, int>> { lost };
                foreach (var c in co) losts.Add(AIDownLossRules.KnownItems(c));
                shares = AIGraveRules.SplitRecovered(losts, AIGraveRules.Recovered(null, beforeHit, now));
                rec = shares[0]; miss = AIGraveRules.Missing(lost, rec);
            }
            string near = full && miss.Count > 0 ? AIPlaces.TileId(tile.x, tile.y) : null;
            AIDownLossRules.NoteOpened(l, rec, miss, near, fullWhy);
            string groundNear = l != null ? (AIDownLossRules.GroundLeft(l) ? l.MissingFullNear : null) : near;
            for (int i = 0; shares != null && i < co.Count; i++)
            {
                var cl = AIDownLossRules.KnownItems(co[i]);
                if (cl == null) { AIPlayerSpikeMod.Log($"GRAVE: grave of down #{co[i].Down} broken by the same swing — its loss is not known, nothing noted"); continue; }
                var cm = AIGraveRules.Missing(cl, shares[i + 1]);
                // 검수4 중요3 (나): its share that did not come lies on the ground (the bag took the step's first) — ground-left
                AIDownLossRules.NoteOpened(co[i], shares[i + 1], cm, cm.Count > 0 ? AIPlaces.TileId(co[i].GraveX, co[i].GraveZ) : null, AIGroundPool.CoMissingWhy);
                if (s0.Found && s0.Grave == grave) s0.CoNoted.Add(co[i]);
                AIPlayerSpikeMod.Log($"GRAVE: grave of down #{co[i].Down} broken by the same swing — its share: recovered {AIGraveRules.CountText(shares[i + 1])}; missing {AIGraveRules.CountText(cm)}");
            }
            // 검수4 중요2: the gain the opening's own and the co-broken shares left goes to this place's ground-left records (the
            // old ground items picked up with it) — once, when the wait is over
            if (final)
            {
                var left = AIGraveRules.Recovered(null, beforeHit, now);
                void Take(IDictionary<string, int> used) { if (used != null) foreach (var kv in used) if (left.ContainsKey(kv.Key)) left[kv.Key] = Math.Max(0, left[kv.Key] - kv.Value); }
                Take(rec); for (int i = 0; shares != null && i < co.Count; i++) Take(shares[i + 1]);
                var skip = new HashSet<DownLoss>(co); if (l != null) skip.Add(l);
                var losses = new List<DownLoss>(); foreach (var t in tracked) losses.Add(t.loss);
                foreach (var (gl, moved) in AIGroundPool.CreditLeftover(losses, tile.x, tile.y, left, skip))
                    AIPlayerSpikeMod.Log($"GRAVE: the opening at ({tile.x},{tile.y}) also took in what lay on the ground for down #{gl.Down} — {AIGraveRules.CountText(moved)}; missing now {AIGraveRules.CountText(gl.Missing)}");
            }
            var s = S;
            if (s.Found && s.Grave == grave) { s.OpenedGrave = grave; s.BagBeforeHit = beforeHit; s.Lost = lost; s.FullNear = groundNear; if (final) { s.PickupOver = true; s.FinalRec = rec; } }
            AIPlayerSpikeMod.Log($"GRAVE: opened ({tile.x},{tile.y}) — pickup wait {(final ? "over" : "cut")} ({why}); bag sort {(tidy == "" ? "none" : tidy)}{(groundNear != null ? $"; bag full — missing left on the ground near {groundNear}" : "")}; recovered {AIGraveRules.CountText(rec)}; missing {(lost == null ? "모름(쓰러짐 기록 없음)" : AIGraveRules.CountText(miss))}{(l == null ? "; no down record to note it on" : "")}{(s.OpenedGrave == grave ? "; the step's grave" : "")}");
            if (AIAgent.Cur != null) AIPlanner.OnCoopGraveOpened(AIAgent.Cur.Id, tile.x, tile.y, UnityEngine.Time.realtimeSinceStartup, AIDownLossRules.GraveId(grave.Index, grave.Version).ToString(), confirmedOpened: true);
            return groundNear != null;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("grave: opened note failed", e); return false; }
    }

    // 실기 c972ecc8 결함 1 (AIBody.Tick, alive, every 0.25 s): items left on the ground for a full bag picked up again — a gain
    // of a missing item while within GroundPickupTiles of that record's grave tile moves to recovered (AIDownLossRules.
    // GroundPickup); a gain far from it (the same kind gathered elsewhere) is not counted. Nothing done without such a record.
    public const float GroundLookSeconds = 0.25f;
    public static void GroundTick(World server, Entity player, float now)
    {
        var s = S;
        if (s.GroundAt >= 0f && now - s.GroundAt < GroundLookSeconds) return;
        s.GroundAt = now;
        var ground = new List<DownLoss>();
        foreach (var t in AIVitals.TrackedGraves()) if (AIDownLossRules.GroundLeft(t.loss)) ground.Add(t.loss);
        if (ground.Count == 0) { s.GroundBag = null; return; }
        if (AIInventory.HasIncomingGive(player)) return;
        var bag = Named(AIBody.InventoryCounts(server, player));
        var prev = s.GroundBag; s.GroundBag = bag;
        if (prev == null) return;
        // 합본실기 18147729 결함 4: a gain while a grave's opening waits is that grave's (the bag moves on, nothing credited here)
        // 검수4 중요2: held back (the opening's; what it leaves goes to this place's records at the opening's end) only while a
        // grave skill waits or the grave step's handed-over wait runs — not under another goal (a cut wait left behind)
        if (AIGroundPool.CreditHeld(AIBody.Current is BreakSkill bk && bk.Status == SkillStatus.Running && bk.IsGrave, AIGoals.Goal?.kind == GoalKind.Grave, s.GoneAt >= 0f && !s.PickupOver)) return;
        if (AIBody.Current is BreakSkill bk2 && bk2.Status == SkillStatus.Running && bk2.IsPlayerGrave) return;
        var gain = AIGraveRules.Recovered(null, prev, bag);
        if (gain.Count == 0) return;
        float3 mp = AIBody.Pos(server, player); int2 me = AIBody.TileOf(mp);
        foreach (var (l, moved, d) in AIGroundPool.Credit(ground, me.x, me.y, gain, AIGraveRules.GroundPickupTiles))   // 검수4 중요1: nearest first
            AIPlayerSpikeMod.Log($"GRAVE: picked up from the ground near ({l.GraveX},{l.GraveZ}) at {d:F1} tiles — {AIGraveRules.CountText(moved)}; missing now {AIGraveRules.CountText(l.Missing)}{(l.MissingFullNear == null ? " (ground note cleared)" : "")}");
    }

    // Adjusts the ground-pickup baseline for items credited through direct give delivery.
    internal static void NoteExternalBagGain(string itemId, int count)
    {
        var s = S;
        if (s.GroundBag != null && !string.IsNullOrEmpty(itemId) && count > 0)
        {
            s.GroundBag.TryGetValue(itemId, out int prev);
            s.GroundBag[itemId] = prev + count;
        }
    }

    // 검수4 중요3: by AIGroundPool.CoBroken — the time from the step's grave's going (goneAt), not the wait's end
    static List<DownLoss> CoBroken(List<(DownLoss loss, Entity grave)> tracked, Entity grave, DownLoss own, int2 tile, float goneAt, HashSet<DownLoss> noted)
    {
        var res = new List<DownLoss>();
        if (CoAlive == null) return res;   // no world given: none (never an alive grave)
        foreach (var t in tracked)
            if (AIGroundPool.CoBroken(t.loss, own, t.grave != Entity.Null && t.grave != grave, t.grave != Entity.Null && CoAlive(t.grave), tile.x, tile.y, goneAt, noted != null && noted.Contains(t.loss)))
                res.Add(t.loss);
        return res;
    }
    static Func<Entity, bool> CoAlive;   // set by the caller with the server world (Opened has none of its own)
    internal static void SetWorld(World server) { CoAlive = e => Alive(server.EntityManager, e); }

    // The step's completion base: the bag right before the hit when the grave skill opened it, else the step's start; the
    // lost items of its down record.
    private static void Base(State s, out Dictionary<string, int> before, out Dictionary<string, int> lost)
    {
        if (s.OpenedGrave != Entity.Null && s.OpenedGrave == s.Grave) { before = s.BagBeforeHit; lost = s.Lost; return; }
        before = s.BagAtStart;
        DownLoss l = null; try { l = LostRecord(AIVitals.TrackedGraves(), s.Grave, s.Target, true); } catch { }
        lost = AIDownLossRules.KnownItems(l);
    }

    // can_do.recover_grave: a tracked grave of a down still there.
    public static bool CanDo(World server) { try { return AIGraveRules.Pick(Known(server, out _), false, 0, 0) >= 0 || GroundRecordAt(false, 0, 0) != null; } catch { return false; } }

    // 여러 번 회수 (A안): a record whose missing items lie on the ground (GroundLeft) — with a where the nearest within
    // SameGraveTiles of it, without one the latest. null: none.
    static DownLoss GroundRecordAt(bool hasWhere, int x, int z)
    {
        DownLoss best = null; double bd = double.MaxValue;
        foreach (var t in AIVitals.TrackedGraves())
        {
            var l = t.loss;
            if (!AIDownLossRules.GroundLeft(l)) continue;
            if (hasWhere)
            {
                double d = Math.Sqrt((double)(l.GraveX - x) * (l.GraveX - x) + (double)(l.GraveZ - z) * (l.GraveZ - z));
                if (d <= AIGraveRules.SameGraveTiles && d < bd) { bd = d; best = l; }
            }
            else if (best == null || l.At > best.At) best = l;
        }
        return best;
    }

    // ------------------------------------------------------------------ checks (AIPlanner.CheckGoal, /ai goal 무덤)

    // Validates recover_grave target; host command lifts the grave's recovery down count back to 0.
    public static string CheckGoal(World server, Entity player, string where, bool fromHost = false)
    {
        string form = AIGraveRules.WhereForm(where);
        if (form != null) return form;
        var known = Known(server, out _);
        string w = AILifeGoalForm.Text(where);
        if (w == null)
        {
            int li = AIGraveRules.Pick(known, false, 0, 0);
            if (li < 0 && GroundRecordAt(false, 0, 0) != null) return null;   // 여러 번 회수: the latest ground-left items
            if (li < 0) return "열 내 무덤을 모름(lost_on_down에 남아 있는 무덤이 없음) — where에 무덤 칸(tile:x,y)을 준다";
            if (fromHost) LiftHost(known[li].X, known[li].Y);
            return null;
        }
        AIPlaces.Parse(w, out var r, out _);
        if (fromHost) LiftHost(r.X, r.Y);
        if (AIGraveRules.Pick(known, true, r.X, r.Y) >= 0) return null;
        if (GroundRecordAt(true, r.X, r.Y) != null) return null;   // 여러 번 회수 (A안): its grave is gone, its items lie there
        // not a grave tracked since a down: what is on the screen there now (out of view: go and look; the stall note says
        // what was found there)
        float3 pos = AIBody.Pos(server, player);
        var at = new int2(r.X, r.Y);
        int mine = 0, others = 0;
        foreach (var g in InView(server, player, pos)) if (Near(g.tile, at)) { if (g.mine) mine++; else others++; }
        if (mine > 0) return null;
        string fact = AIGraveRules.NotThere(r.X, r.Y, AIVision.CanSee(pos, (float2)at), others, AIGraveRules.GoneAt(known, r.X, r.Y) >= 0);
        return fact == "" ? null : fact;
    }

    private static void LiftHost(int x, int z)
    {
        int n = AIVitals.RecoverLift(x, z);
        if (n > 0) AIPlayerSpikeMod.Log($"GRAVE: the host's 무덤 at ({x},{z}) — recovery downs set back to 0 ({n} record(s))");
    }

    // 무덤 회수 되풀이: a down while this step went to its grave (AIVitals.Down). A host's step counts too (the fact stays),
    // only the refusal and the stop below spare it.
    public static void OnDown(string by)
    {
        if (AIGoals.Goal == null || AIGoals.Goal.kind != GoalKind.Grave) return;
        var s = S;
        if (s == null || !s.HasTarget) return;
        var l = AIVitals.RecoverDown(s.Target.x, s.Target.y, by);
        AIPlayerSpikeMod.Log(l == null ? $"GRAVE: down during recover_grave ({s.Target.x},{s.Target.y}) — no tracked grave there to count it on"
            : $"GRAVE: down during recover_grave ({s.Target.x},{s.Target.y}) — grave ({l.GraveX},{l.GraveZ}) recovery downs {l.RecoverDowns}, place sum {AIVitals.RecoverSum(s.Target.x, s.Target.y)} ({by})");
    }

    // AIGoals.SetGoal: the step's grave (where, or the latest tracked grave still there) and the bag now.
    public static void OnGoalSet(World server, Entity player, AIGoal g)
    {
        var s = new State();
        AIAgent.Cur.Slots[AISlot.Grave] = s;
        try
        {
            var known = Known(server, out var tracked);
            string w = AILifeGoalForm.Text(g.where);
            PlaceRef r = null;
            bool hasWhere = w != null && AIPlaces.Parse(w, out r, out _) && r.HasTile;
            int i = AIGraveRules.Pick(known, hasWhere, hasWhere ? r.X : 0, hasWhere ? r.Y : 0);
            if (i >= 0)
            {
                s.HasTarget = true; s.Target = new int2(known[i].X, known[i].Y);
                if (tracked[i].grave != Entity.Null && Alive(server.EntityManager, tracked[i].grave)) { s.Grave = tracked[i].grave; s.Found = true; }
            }
            else if (GroundRecordAt(hasWhere, hasWhere ? r.X : 0, hasWhere ? r.Y : 0) is DownLoss gl)   // 여러 번 회수 (A안)
            {
                s.HasTarget = true; s.Target = new int2(gl.GraveX, gl.GraveZ); s.GroundMode = true; s.GroundRec = gl; g.groundVisit = true;   // 확인실기: the goal text says the ground visit
                var losses = new List<DownLoss>(); foreach (var t in tracked) losses.Add(t.loss);
                s.GroundPool = AIGroundPool.At(losses, gl.GraveX, gl.GraveZ); if (!s.GroundPool.Contains(gl)) s.GroundPool.Add(gl);   // 검수4 중요1: the place's pool
                s.GroundStart = AIGroundPool.Missing(s.GroundPool);
                if (w == null || hasWhere && (r.X != gl.GraveX || r.Y != gl.GraveZ)) g.where = AIPlaces.TileId(gl.GraveX, gl.GraveZ);
                AIPlayerSpikeMod.Log($"GRAVE: step set — back for the items left on the ground near ({gl.GraveX},{gl.GraveZ}) (down #{gl.Down}, missing {AIGraveRules.CountText(gl.Missing)}; the grave is gone)");
            }
            else if (hasWhere) { s.HasTarget = true; s.Target = new int2(r.X, r.Y); }
            if (s.HasTarget && w == null) g.where = AIPlaces.TileId(s.Target.x, s.Target.y);
            s.BagAtStart = Named(AIBody.InventoryCounts(server, player));
            AIPlayerSpikeMod.Log($"GRAVE: step set — target {(s.HasTarget ? $"({s.Target.x},{s.Target.y})" : "none")}, grave entity {(s.Found ? s.Grave.Index.ToString() : "not known yet")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("grave: goal set failed", e); }
    }

    // ------------------------------------------------------------------ options for the action model

    // Offers reachable own graves in view (any goal); under a recover_grave step, walks to an unseen or unreachable step grave.
    internal static bool IsWaterGrave(World server, Entity player, int2 tile)
        => AIBoat.WaterAt(server, player, tile);

    public static List<AICandidate> Candidates(World server, Entity player, AIObservation o, string curKey, Func<int2, bool> canReach)
    {
        var res = new List<AICandidate>();
        bool step = AIGoals.Goal.kind == GoalKind.Grave;
        var s = S;
        var tracked = AIVitals.TrackedGraves();
        var vis = InView(server, player, o.pos);
        var lostOnDown = LostOnDownInView(server.EntityManager, tracked, vis);
        int offered = 0, old = 0, far = 0;
        bool seenStepGrave = false;
        int2 stepGraveTile = s.Target;
        foreach (var g in vis)   // nearest first
        {
            if (!g.mine) continue;
            bool forStep = step && s.HasTarget && !s.GroundMode && (s.Found ? g.e == s.Grave : Near(g.tile, s.Target));   // 여러 번 회수: a grave near the ground items is not this step's   // ①: the step's own grave entity once found
            if (forStep && !s.Found) { s.Grave = g.e; s.Found = true; AIPlayerSpikeMod.Log($"GRAVE: the step's grave seen at ({g.tile.x},{g.tile.y})"); }
            if (forStep) { seenStepGrave = true; stepGraveTile = g.tile; }
            string k = "grave:" + g.e.Index;
            if (k == curKey) continue;   // opening it now ("continue")
            bool riding = AIBoat.IsRiding(server, player);
            bool close = math.distance(o.pos.xz, (float2)g.tile) <= AIBreakStand.Reach;
            if (riding && !IsWaterGrave(server, player, g.tile)) continue;
            if (!close && !riding && canReach != null && !canReach(g.tile)) continue;
            // N9: only a grave of this session's lost_on_down (the nearest few) or the step's; the old ones are one fact line
            bool known = lostOnDown.Contains(g.e);
            if (!AIGraveRules.Offer(known, forStep, offered)) { if (known) far++; else old++; continue; }
            if (!forStep) offered++;
            res.Add(new AICandidate { kind = "grave", key = k, entity = g.e, tile = g.tile, progress = forStep, targetLabel = "내 무덤" });
        }
        s.OldInView = old; s.FarKnown = far;
        if (!step) return res;
        if (!s.HasTarget) { s.LastWhy = "열 내 무덤을 모름(lost_on_down에 남아 있는 무덤이 없음)"; return res; }
        if (s.GroundMode) { s.LastWhy = GroundPhase(server, player, s, o, curKey, res); return res; }   // 여러 번 회수 (A안)
        if (res.Exists(c => c.progress) || (s.Found && curKey == "grave:" + s.Grave.Index)) { s.LastWhy = ""; return res; }
        var em = server.EntityManager;
        if (s.Found && !Alive(em, s.Grave))
        {
            RefreshFullNear(s);
            Base(s, out var before, out var lost);
            var recNow = s.OpenedGrave == s.Grave && s.PickupOver && s.FinalRec != null ? s.FinalRec : AIGraveRules.Recovered(lost, before, Named(AIBody.InventoryCounts(server, player)));
            s.LastWhy = recNow.Count == 0 ? AIGraveRules.GoneNothingText(s.Target.x, s.Target.y, lost) + AIGraveRules.FullSuffix(s.FullNear) : "";
            return res;
        }
        if (!seenStepGrave)
        {
            bool seen = AIVision.CanSee(o.pos, (float2)s.Target);
            if (seen)
            {
                int others = 0; foreach (var g in vis) if (!g.mine && Near(g.tile, s.Target)) others++;
                var known = Known(server, out _);
                s.LastWhy = AIGraveRules.NotThere(s.Target.x, s.Target.y, true, others, AIGraveRules.GoneAt(known, s.Target.x, s.Target.y) >= 0);
                return res;
            }
        }
        if (IsWaterGrave(server, player, stepGraveTile))
        {
            int2? bestStand = null;
            TunnelPlan bestRoute = null;
            foreach (var d in AIBoat.Dirs)
            {
                var stand = stepGraveTile + d;
                if (AITravel.MapState(stand) == AITravel.MapUnknown) continue;
                var route = AIBrain.PlanC(server, player, stand, out _);
                if (route == null || route.noCloser || route.ShutLeg) continue;
                if (route.partial && (seenStepGrave || !AITravel.KnownWalkable(stand) || !AIBrain.CanUseDirectMovePlan(route))) continue;
                if (bestRoute == null || bestRoute.usesBoat && !route.usesBoat
                    || bestRoute.usesBoat == route.usesBoat && route.EstimatedSeconds < bestRoute.EstimatedSeconds)
                { bestStand = stand; bestRoute = route; }
            }
            if (bestStand.HasValue)
            {
                var stand = bestStand.Value;
                string key = $"dig:{stand.x},{stand.y}";
                if (curKey != key)
                    res.Add(new AICandidate { kind = "dig", key = key, tile = stand, progress = true,
                        digArrive = 0.35f, targetLabel = "물 위 내 무덤 접근" });
                s.LastWhy = "";
                return res;
            }
            bool confirmed = seenStepGrave || AITravel.KnownWater(stepGraveTile)
                && (s.Found || tracked.Exists(t => !t.loss.Gone && t.loss.GraveX == stepGraveTile.x && t.loss.GraveZ == stepGraveTile.y));
            if (confirmed && !AIBoat.HasAnyBoatOption(server, player) && !AIBoat.IsRiding(server, player))
            {
                AIBoat.NoteBlock(stepGraveTile, waterGrave: true);
                s.LastWhy = $"물 위 내 무덤 tile:{stepGraveTile.x},{stepGraveTile.y} 회수에 보트가 없음";
                return res;
            }
        }
        string why = AIPlaceGoal.WalkTo(server, player, curKey, stepGraveTile, $"내 무덤 ({stepGraveTile.x},{stepGraveTile.y})", "무덤을 열려고", res);
        s.LastWhy = why;
        return res;
    }

    // ------------------------------------------------------------------ completion and stall (AIGoalFeatures)

    private static void RefreshFullNear(State s)
    {
        if (string.IsNullOrEmpty(s.FullNear)) return;
        var l = LostRecord(AIVitals.TrackedGraves(), s.Grave, s.Target, true);
        if (l != null && !AIDownLossRules.GroundLeft(l)) s.FullNear = null;
    }

    public static bool GoalDone(World server, Entity player, out string note)
    {
        note = "";
        var s = S;
        if (s.GroundMode)
        {
            if (!s.GroundOver)
            {
                if (AIGroundPool.RemainingOnGround(s.GroundPool).Count == 0)
                {
                    var curMiss = AIGroundPool.Missing(s.GroundPool);
                    var visitNow = GroundVisitDiff(s.GroundStart, curMiss);
                    GroundVisitOver(visitNow, curMiss.Count == 0 ? "잃은 물건이 다 돌아옴" : "바닥에 남은 물건 없음");
                }
                else
                {
                    note = AIBody.Current is GroundWaitSkill ? "바닥에 남은 내 물건 줍기를 기다림" : $"바닥에 남은 내 물건 ({s.Target.x},{s.Target.y})으로 감";
                    return false;
                }
            }
            note = AIGraveRules.GroundDoneText(s.Target.x, s.Target.y, s.GroundVisit, AIGroundPool.Missing(s.GroundPool), s.GroundWhy, AIGroundPool.RemainingOnGround(s.GroundPool));
            return true;
        }
        if (!s.Found) return false;
        bool gone = !Alive(server.EntityManager, s.Grave);
        // ① the grave skill still waits for the grave's items to reach the bag: the end (its report, the next call) waits too
        if (gone && AIBody.Current is BreakSkill b && b.Status == SkillStatus.Running && b.PickupWaitOf(s.Grave)) { note = "무덤이 열림 — 물건이 가방에 들어오기를 기다림"; return false; }
        // 검수1 중요1: the grave skill was cut in its wait — the same wait here (the body is not held: only the end waits)
        if (gone && s.OpenedGrave == s.Grave && s.GoneAt >= 0f && !s.PickupOver && !PendingWait(server, player, s, out note)) return false;
        Base(s, out var before, out var lost);
        // 검수2 중요A: an opening whose wait is over counts its settled result (a down after it, a store, the sort change the bag)
        bool settled = gone && s.OpenedGrave == s.Grave && s.PickupOver && s.FinalRec != null;
        bool done = settled ? AIGraveRules.DoneFrom(lost, s.FinalRec, out note) : AIGraveRules.Done(s.Found, gone, lost, before, Named(AIBody.InventoryCounts(server, player)), out note);
        RefreshFullNear(s);
        string full = s.OpenedGrave == s.Grave ? AIGraveRules.FullSuffix(s.FullNear) : "";
        // 합본실기 18147729 결함 3: the wait is over and nothing came back — the step ends saying so (was left open, '일부')
        if (!done && settled && AIGraveRules.LostKnown(lost)) { done = true; note = AIGraveRules.NoneBackText(lost); }
        if (done) note += full;
        if (!done && gone) note = AIGraveRules.GoneNothingText(s.Target.x, s.Target.y, lost) + full;
        // 이동탐험 커밋 5 (사용자 결정 2026-11-14 바꿈 2): while the move rules run this step, its end waits for one bag sort
        // (false at once when the rules are not in charge of this step)
        if (done && AIBrain.MoveScriptGraveTidyHolds(server, player, out string wait)) { note = wait; return false; }
        return done;
    }

    // 검수1 중요2: once the step's grave was opened the stall says so (with the wait, or the reason and the place), not "열 방법이 없음"
    public static string StallNote(World server, Entity player)
    {
        var s = S;
        if (s.GroundMode) return $"바닥에 남은 내 물건 ({s.Target.x},{s.Target.y})에 갈 방법이 없음 — {(string.IsNullOrEmpty(s.LastWhy) ? "진행할 후보 없음" : s.LastWhy)}";
        if (s.Found && s.OpenedGrave == s.Grave && s.GoneAt >= 0f && !Alive(server.EntityManager, s.Grave)) return AIGraveRules.OpenedStallText(!s.PickupOver, s.LastWhy);
        return $"내 무덤을 열 방법이 없음 — {(string.IsNullOrEmpty(s.LastWhy) ? "진행할 후보 없음" : s.LastWhy)}";
    }

    // AIActions: an answer that chose a grave that was opened meanwhile.
    public static string Stale(World server, Entity player, AICandidate c)
        => c.key != null && c.key.StartsWith(GroundKeyHead, StringComparison.Ordinal) ? (S.GroundMode && !S.GroundOver ? null : "바닥 줍기가 끝남") : Alive(server.EntityManager, c.entity) ? null : "무덤이 이미 없음";

    // ------------------------------------------------------------------ 여러 번 회수 (사용자 결정 2026-11-23 A안)
    public const string GroundKeyHead = "graveground:";
    static string GroundPhase(World server, Entity player, State s, AIObservation o, string curKey, List<AICandidate> res)
    {
        if (s.GroundOver) return "";
        string gk = GroundKeyHead + s.Target.x + "," + s.Target.y;
        if (curKey == gk) return "";
        float d = math.distance(o.pos.xz, (float2)s.Target);
        if (d <= AIGraveRules.GroundArriveTiles + 0.5f)
        {
            res.Add(new AICandidate { kind = "grave", key = gk, tile = s.Target, progress = true, targetLabel = "바닥에 남은 내 물건" });
            return "";
        }
        return AIPlaceGoal.WalkTo(server, player, curKey, s.Target, $"바닥에 남은 내 물건 ({s.Target.x},{s.Target.y})", "바닥에 남은 물건을 주우려고", res);
    }
    internal static DownLoss GroundRecord() => S.GroundRec;
    internal static Dictionary<string, int> GroundPoolMissing() => AIGroundPool.Missing(S.GroundPool);
    internal static Dictionary<string, int> GroundPoolRemaining() => AIGroundPool.RemainingOnGround(S.GroundPool);
    internal static Dictionary<string, int> GroundStartMissing() => S.GroundStart;
    internal static Dictionary<string, int> GroundVisitDiff(IDictionary<string, int> start, IDictionary<string, int> curMissing)
    {
        var visit = new Dictionary<string, int>();
        if (start == null) return visit;
        foreach (var kv in start)
        {
            int left = curMissing != null && curMissing.TryGetValue(kv.Key, out int c) ? c : 0;
            if (kv.Value > left) visit[kv.Key] = kv.Value - left;
        }
        return visit;
    }
    internal static int2 GroundTile() => S.Target;
    internal static void GroundVisitOver(Dictionary<string, int> visit, string why)
    {
        var s = S;
        s.GroundOver = true; s.GroundVisit = visit; s.GroundWhy = why;
        int cleared = AIGroundPool.VisitEmpty(s.GroundPool, AIGraveRules.Units(visit), why == AIGraveRules.GroundFullWhy);
        if (cleared > 0) AIPlayerSpikeMod.Log($"GRAVE: nothing lay near ({s.Target.x},{s.Target.y}) with room in the bag — the ground note of {cleared} record(s) cleared");
        AIPlayerSpikeMod.Log($"GRAVE: back at the ground items near ({s.Target.x},{s.Target.y}) — over ({why}); this visit {AIGraveRules.CountText(visit)}; still on the ground {AIGraveRules.CountText(AIGroundPool.RemainingOnGround(s.GroundPool))} ({s.GroundPool?.Count ?? 0} record(s) at the place)");
        AIGoals.CheckSoon();
    }
}

public sealed class GroundWaitSkill : AISkill
{
    private Dictionary<string, int> _start; private int _units; private float _riseAt = -1f, _from;
    public GroundWaitSkill(string key) { Name = "바닥에 남은 내 물건 줍기"; Key = key; }
    public GroundWaitSkill(string key, int2 tile) { Name = "바닥에 남은 내 물건 줍기"; SetWorkKey(key, FailureWorkKeyFact.AtTile(AIGrave.GroundKeyHead + "#,#", tile.x, tile.y)); }
    public override bool Start(World server, Entity player, float now)
    {
        var st = AIGrave.GroundStartMissing();
        _start = st != null ? new Dictionary<string, int>(st) : new Dictionary<string, int>();
        _from = now;
        Facts.Add($"남은 것: {AIGraveRules.CountText(AIGrave.GroundPoolRemaining())}");
        return true;
    }
    public override BodyInput Tick(World server, Entity player, float now)
    {
        var cur = AIGrave.GroundPoolMissing();
        var rem = AIGrave.GroundPoolRemaining();
        var visit = AIGrave.GroundVisitDiff(_start, cur);
        int units = AIGraveRules.Units(visit);
        if (_riseAt < 0f || units > _units) { _units = units; _riseAt = now; }
        bool room = rem.Count > 0 ? AIGrave.RoomForMissing(server, player, rem, null) : true;
        var step = AIGraveRules.PickupNext(_start, visit, room, true, now - _from, now - _riseAt, out string why);
        if (step == AIGraveRules.PickupStep.Wait && rem.Count == 0)
        {
            step = AIGraveRules.PickupStep.Over;
            why = cur.Count == 0 ? "잃은 물건이 다 돌아옴" : "바닥에 남은 물건 없음";
        }
        if (step != AIGraveRules.PickupStep.Wait)
        {
            if (why == AIGraveRules.BagFullWhy) why = AIGraveRules.GroundFullWhy;
            AIGrave.GroundVisitOver(visit, why);
            return Finish(SkillStatus.Done, AIGraveRules.GroundDoneText(AIGrave.GroundTile().x, AIGrave.GroundTile().y, visit, cur, why, rem));
        }
        float3 me = AIBody.Pos(server, player); var t = AIGrave.GroundTile();
        float2 to = (float2)t - me.xz; float d = math.length(to);
        if (d > AIGraveRules.GroundStandTiles) return new BodyInput { move = to / d };
        return BodyInput.Idle;
    }
    public override void Cleanup(World server)
    {
        // cut (a fight, another action): the step goes on — the visit row is offered again while the wait is not over
    }
}
