// AIBrain's preparation path (refactor S6b, moved unchanged from AIBrain.Loop.cs): what a goal needs to gather or
// craft now (WantedItems, the preparation note) and the pick tiers.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Networking;

public static partial class AIBrain
{
    private sealed partial class State
    {
        public string _prepNote = "";
        public int _prepNoteGoalRev = -1;
        public List<CraftPrepEntry> _prepEntries = new List<CraftPrepEntry>();
        public string _prepLogged = "";
        public string _craftExactWhy = "";
        public bool _craftExactNoWay;
        public string _craftBlockedStationNote = "";
        public ObjectID _craftBlockedStationKind = ObjectID.None;
    }

    // ------------------------------------------------------------------ crafting (preparation path, v2 §3)

    private static string _prepNote { get => S._prepNote; set => S._prepNote = value; }
    public static string PrepNote => _prepNote;   // last preparation note (what is needed to craft, for the upper-LLM report)
    private static void CommitPrep(List<CraftPrepEntry> entries)
    {
        var notes = new List<string>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            string rendered = AIReportObs.RenderCraftPrepEntry(entries[i]);
            if (!string.IsNullOrEmpty(rendered)) notes.Add(rendered);
        }
        _prepNote = string.Join(" / ", notes);
        S._prepEntries = entries;
        S._prepNoteGoalRev = AIGoals.GoalRevision;
    }
    private static List<CraftPrepMaterialFact> MaterialFacts(List<(ObjectID id, int need, int have)> list)
    {
        var res = new List<CraftPrepMaterialFact>(list.Count);
        for (int i = 0; i < list.Count; i++) res.Add(new CraftPrepMaterialFact(list[i].id.ToString(), list[i].need, list[i].have));
        return res;
    }
    // known: the items this character knows (AIKnowledge.KnownItems), read once by a caller that asks for many
    private static bool Gatherable(ObjectID id, World world, Entity player, ChainInput chain = null, HashSet<ObjectID> known = null)
        => (known ?? new HashSet<ObjectID>(AIKnowledge.KnownItems(world, player))).Contains(id) && !AICraft.KnownRecipe(world, player, id, out _, input: chain) && !AISmelt.IsSmeltOnly(world, player, id);

    // Items to gather now (the gather goal's item, or the missing gatherable materials of something to craft) and
    // craft candidates that can start now (recipe offered by hand or by a station in view, materials in the bag).
    // What cannot be crafted yet goes to _prepNote ("needs Wood 3 more", "only at a workbench, none in view").
    // 선택지 사실 결함 ⑨ (2026-11-10, melee #242): "필요한 재료: Mushroom, Wood" for a Mushroom goal, the Wood being the pick's
    // material — said apart: the goal item, the preparation materials with what they make, the rest
    internal static string NeedsText(List<ObjectID> wanted)
    {
        var parts = new List<string>();
        foreach (var id in wanted)
            parts.Add(Goal.kind != GoalKind.None && id == Goal.item ? "목표 " + id : S._prepForNow.TryGetValue(id, out ObjectID forWhat) ? $"준비 재료 {id}({forWhat} 제작용)" : id.ToString());
        return string.Join(", ", parts);
    }
    private static List<ObjectID> WantedItems(World server, Entity player, out List<AICandidate> craft)
    {
        craft = new List<AICandidate>();
        var wanted = new List<ObjectID>();
        var entries = new List<CraftPrepEntry>();
        void AddEntry(CraftPrepEntry entry) { if (entry != null) entries.Add(entry); }
        AIBase.ResetMissing();   // missing materials noted below; AIBase offers taking them out of a known chest
        AICraft.TakeFirstWalks.Clear();   // 가방상자 실기2 [5]: the walks this build puts after the take options
        S._prepForNow = new Dictionary<ObjectID, ObjectID>();   // 선택지 사실 결함 ⑨: a material gathered for a preparation craft, and for what
        S._craftExactWhy = "";
        S._craftExactNoWay = false;
        S._craftBlockedStationNote = "";
        S._craftBlockedStationKind = ObjectID.None;
        if (Goal.kind == GoalKind.Gather) wanted.Add(Goal.item);
        var inv = AIBody.InventoryCounts(server, player);
        ChainInput chainIn = null;   // what this build knows how and where to make (AICraftChain), gathered once on first use
        ChainInput Chain() => chainIn ?? (chainIn = AICraft.ChainInputFor(server, player, null, inv));
        HashSet<ObjectID> knownIn = null;   // the known items, read once on first use
        HashSet<ObjectID> Known() => knownIn ?? (knownIn = new HashSet<ObjectID>(AIKnowledge.KnownItems(server, player)));
        var targets = new List<(ObjectID id, int n, string why, bool forGoal)>();
        // 검수 1 F7 (2026-11-10): the craft goal's item and every material made for it form the goal chain; only a target
        // outside it (a chest, a cook tool) is a preparation
        var goalChain = new HashSet<ObjectID>();
        if (Goal.kind == GoalKind.Craft)
        {
            goalChain.Add(Goal.item);
            // 목표 수 규칙: what the step still needs (total: up to the bag total, more: up to the gain since it started)
            AIGoals.StepProgress(server, player, out var gcHave, out long gcGot, out _, out _);
            targets.Add((Goal.item, math.max(1, AIGoalCount.NeedToAdd(Goal.countIs, Goal.count, gcHave?.Total ?? 0, gcGot)), "목표 품목", true));
        }
        // store goal with no base chest that may have room and none in the bag: make one (AIBase)
        ObjectID chestT = AIBase.ChestTarget(server, player);
        if (chestT != ObjectID.None) targets.Add((chestT, 1, "기지에 넣을 자리가 있는 상자가 없음", true));
        // cook goal with a better pair but no pot known in a shared base: make one (AICook, 먹거리 자급 3)
        try { foreach (var ct in AICook.ToolTargets(server, player)) targets.Add((ct.id, 1, ct.why, true)); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: cook pot target failed", e); }
        // 2026-11-08 자동 가공: a smelt put step whose bag and nearby chests (2026-11-09) lack the material — gather it (a known gatherable item) or take
        // it from a known chest (AIBase offers missing materials)
        try
        {
            if (AISmelt.PutShortage(server, player, out ObjectID smeltMat, out int smeltMissing))
            {
                AIBase.NoteMissing(smeltMat, smeltMissing, Goal.item != ObjectID.None ? $"{Goal.item} 제련" : "자동 가공(제련)");   // 가방상자 검수 2 s12: "CopperBar 제련 재료 N개 모자람" (권장 문구 1)
                if (Gatherable(smeltMat, server, player, Chain(), Known()) && !wanted.Contains(smeltMat)) wanted.Add(smeltMat);
                AddEntry(CraftPrepEntry.SmeltPutShortage(smeltMat.ToString(), smeltMissing));
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("brain: smelt shortage failed", e); }
        if (targets.Count == 0) { CommitPrep(entries); return wanted; }

        var stations = AICraft.StationsInView(server, player);
        var hand = AICraft.HandRecipes(server, player);
        for (int ti = 0; ti < targets.Count; ti++)
        {
            var tg = targets[ti];
            // 2026-11-08 자동 가공 (and F4, review-20261108-late): a result only a furnace-like station makes (CopperBar for a
            // copper pick) is never a craft step: the note says smelt put -> other work or wait -> smelt take, with the known
            // station (in view or remembered) or the station kind to make; its material is gathered / taken from a chest
            if (AISmelt.IsSmeltOnly(server, player, tg.id))
            {
                AddEntry(AISmelt.PrepEntry(server, player, tg.id, tg.n, tg.why));
                // 검수 작은 것 10: the ore counted as the put step counts it (AISmelt.PutShortage): the bag and the chests within
                // 10 tiles of the station the note names — the recipe button takes those itself, so they are not "missing"
                if (AISmelt.PrepMaterial(server, player, tg.id, out ObjectID mat, out int perMat, out int haveMat))
                {
                    int needMat = (int)Math.Min(int.MaxValue, (long)tg.n * perMat);
                    if (haveMat < needMat) { AIBase.NoteMissing(mat, needMat - haveMat, $"{tg.id} 제련"); if (Gatherable(mat, server, player, Chain(), Known()) && !wanted.Contains(mat)) wanted.Add(mat); }
                }
                continue;   // logged with the whole note below ("BRAIN: preparation: …")
            }
            string exactWhy = null;
            bool goalHasPinnedWhere = Goal.kind == GoalKind.Craft && !string.IsNullOrEmpty(Goal.where);
            bool currentItem = Goal.kind == GoalKind.Craft && Goal.item == tg.id;
            bool pinnedWhere = currentItem && !string.IsNullOrEmpty(Goal.where);
            Entity at = Entity.Null;
            bool hasWhere = false, whereIsHand = false;
            string whereStationId = "";
            float whereStationPosX = 0f, whereStationPosZ = 0f, whereStationDist = 0f;
            if (pinnedWhere)
            {
                if (Goal.where == "hand") { if (hand.Contains(tg.id)) { hasWhere = true; whereIsHand = true; } }
                else
                {
                    var st = stations.Find(s => AIPlaces.ObjectId("station", s.id.ToString(), AIBody.TileOf(s.pos).x, AIBody.TileOf(s.pos).y) == Goal.where);
                    if (st != null) { at = st.entity; hasWhere = true; whereStationId = st.id.ToString(); whereStationPosX = st.pos.x; whereStationPosZ = st.pos.z; whereStationDist = st.dist; }
                }
            }
            else if (hand.Contains(tg.id)) { hasWhere = true; whereIsHand = true; }
            else
            {
                var st = stations.Find(s => s.recipes.Contains(tg.id));
                if (st != null) { at = st.entity; hasWhere = true; whereStationId = st.id.ToString(); whereStationPosX = st.pos.x; whereStationPosZ = st.pos.z; whereStationDist = st.dist; }
            }
            // Runtime recipe output and costs decide executable requests before legacy preparation estimates.
            int candidatesBefore = craft.Count;
            var selection = currentItem ? AILife.ForGoal(Goal) : new LifeSelection { Branch = "craft", Item = tg.id.ToString(), RequestedCount = 1, GoalRevision = AIGoals.GoalRevision };
            if (pinnedWhere)
            {
                var exact = AICraft.ExactCandidate(server, player, null, "", selection, out S._craftExactNoWay);
                if (exact != null) craft.Add(exact); else exactWhy = AICraft.LastExactWhy;
                S._craftExactWhy = exactWhy ?? "";
            }
            else
            {
                var observation = AIObservation.Take(server, player, false);
                var whereNotes = new List<string>();
                var places = AICraft.ParseItem(selection.Item, out ObjectID placeItem) ? AICraft.CraftPlaces(server, player, observation, placeItem) : new List<(string id, bool usable, string text)>();
                foreach (var place in places)
                {
                    if (!place.usable) { if (!string.IsNullOrEmpty(place.text)) whereNotes.Add(place.text); continue; }
                    var request = selection.Copy(); request.Where = place.id;
                    var exact = AICraft.ExactCandidate(server, player, observation, "", request);
                    if (exact != null && (!goalHasPinnedWhere || exact.kind != "dig") && !craft.Exists(c => c.key == exact.key)) craft.Add(exact);
                    else if (exact == null && !string.IsNullOrEmpty(AICraft.LastExactWhy)) whereNotes.Add($"{place.id}: {AICraft.LastExactWhy}");
                }
                if (whereNotes.Count > 0) exactWhy = string.Join("; ", whereNotes);
                if (currentItem && !string.IsNullOrEmpty(exactWhy)) S._craftExactWhy = exactWhy;
            }
            // 가방상자 실기2 [5] (dev-58 need2): only a real craft option ends this target here. A 'go and check' walk to a
            // remembered station alone kept the shortage from being counted (no NoteMissing: no need on the bag menu, no
            // chest take); it stays a choice, after the take options when a remembered chest holds a missing material.
            bool madeCraft = craft.FindIndex(candidatesBefore, c => c.kind == "craft") >= 0, walked = craft.Count > candidatesBefore && !madeCraft;
            if (madeCraft) continue;
            var m = AICraft.Materials(server, player, tg.id, tg.n);
            bool actualCosts = false;
            var countedNearKind = AIStockScope.NearKind.Hand;
            var nearOf = new Dictionary<ObjectID, int>();   // the near scope's part of each have (real costs)
            if (hasWhere)
            {
                Entity costStation = at;
                bool costStationKnown = true;
                if (currentItem && !string.IsNullOrEmpty(Goal.where))
                {
                    if (Goal.where == "hand") costStation = Entity.Null;
                    else
                    {
                        var selectedStation = stations.Find(st => AIPlaces.ObjectId("station", st.id.ToString(), AIBody.TileOf(st.pos).x, AIBody.TileOf(st.pos).y) == Goal.where);
                        costStationKnown = selectedStation != null;
                        if (costStationKnown) costStation = selectedStation.entity;
                    }
                }
                AICraftSelection recipeInfo = null;
                if (costStationKnown) AICraft.ReadRecipe(server, player, costStation, tg.id, selection.RequestedCount > 0 ? selection.RequestedCount : 1, out recipeInfo, out _);
                if (recipeInfo != null)
                {
                    // bag + the chests the button draws from (the report's chest stock: within 10 tiles of the station, or of me for the hand)
                    var em = server.EntityManager;
                    int2 nearAt = costStation != Entity.Null && em.HasComponent<Unity.Transforms.LocalTransform>(costStation) ? AIBody.TileOf(em.GetComponentData<Unity.Transforms.LocalTransform>(costStation).Position) : AIBody.TileOf(AIBody.Pos(server, player));
                    countedNearKind = costStation != Entity.Null ? AIStockScope.NearKind.Craft : AIStockScope.NearKind.Hand;
                    string nearScopeName = costStation != Entity.Null ? AIReportObs.RenderCraftPrepWhere(whereIsHand, whereStationId, whereStationPosX, whereStationPosZ, whereStationDist) : "hand";
                    var near = AIChestStock.Near(nearAt, nearScopeName, countedNearKind);
                    m = recipeInfo.Costs.ConvertAll(cost => { long bag = 0; foreach (var x in AICraft.PlayerItems(server, player, cost.id)) bag += AIInventory.Quantity(x.item); int n = near.Count(cost.id.ToString()); nearOf[cost.id] = n; return (cost.id, cost.need, (int)Math.Min(int.MaxValue, bag + n)); });
                    actualCosts = true;
                }
            }
            if (!hasWhere && pinnedWhere)
            {
                foreach (var x in m)
                {
                    if (x.have >= x.need) continue;
                    AIBase.NoteMissing(x.id, x.need - x.have, $"{tg.id} 만들");
                    if (Gatherable(x.id, server, player, Chain(), Known())) { if (!wanted.Contains(x.id)) wanted.Add(x.id); if (!goalChain.Contains(tg.id) && !S._prepForNow.ContainsKey(x.id)) S._prepForNow[x.id] = tg.id; }
                    else if (!targets.Exists(t => t.id == x.id) && AICraftChain.HasPlace(Chain(), x.id.ToString()))
                        { targets.Add((x.id, x.need - x.have, $"{tg.id}의 재료", tg.forGoal)); if (goalChain.Contains(tg.id)) goalChain.Add(x.id); }
                }
                AddEntry(CraftPrepEntry.PinnedWhereUnavailable(tg.id.ToString(), tg.why, Goal.where, exactWhy));
                continue;
            }
            if (!hasWhere)
            {
                // a station in the bag that makes it: placed on the base design's slot (AIBasePlanPlace.Options); no design at all — not
                // placed, the step's block says place picks the spot; outside the main base with a design — held until back (the hook's deferral).
                // The place options it returns go to the craft choices.
                List<AICandidate> PlaceBagStation(ObjectID sid, List<CraftPrepMaterialFact> mats)
                {
                    var opts = AIBasePlanPlace.Options(server, player, sid, "놓기", "", tg.forGoal, false, out string none);
                    if (opts == null)
                    {
                        AddEntry(CraftPrepEntry.StationNeedsSpot(tg.id.ToString(), tg.why, sid.ToString()));
                        if (currentItem) { S._craftBlockedStationNote = AIReportObs.RenderStationNeedsSpot(sid.ToString()); S._craftBlockedStationKind = sid; }
                        return new List<AICandidate>();
                    }
                    if (none != null) AddEntry(CraftPrepEntry.StationInBag(tg.id.ToString(), tg.why, sid.ToString(), none, mats));
                    return opts;
                }
                // a station the AI saw or placed before (now out of view) makes it: walk back to it instead of
                // building another one (it is only "known at X, last seen T"; its state now is not known)
                var known = AICraft.RememberedStationFor(server, player, tg.id);
                if (known.HasValue)
                {
                    var ks = known.Value;
                    float kd = math.distance(AIBody.Pos(server, player).xz, (float2)ks.tile);
                    long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var stands = AICraft.StandTilesFor(server, player, ks);
                    var kplan = AIApproach.FirstCached(server, player, stands, out int2 kstand, out string kwhy);
                    bool enough = AICraft.HasMaterials(m);
                    foreach (var x in m)
                    {
                        if (x.have >= x.need) continue;
                        AIBase.NoteMissing(x.id, x.need - x.have, $"{tg.id} 만들");
                        if (Gatherable(x.id, server, player, Chain(), Known())) { if (!wanted.Contains(x.id)) wanted.Add(x.id); if (!goalChain.Contains(tg.id) && !S._prepForNow.ContainsKey(x.id)) S._prepForNow[x.id] = tg.id; }
                        else if (!targets.Exists(t => t.id == x.id) && AICraftChain.HasPlace(Chain(), x.id.ToString()))
                            { targets.Add((x.id, x.need - x.have, $"{tg.id}의 재료", tg.forGoal)); if (goalChain.Contains(tg.id)) goalChain.Add(x.id); }
                    }
                    var matFacts = MaterialFacts(m);
                    if (kplan != null)
                    {
                        if (enough && !walked && !goalHasPinnedWhere)
                        {
                            var walk = AIApproach.WalkCandidate(kstand, $"기억한 제작대 {ks.id}", tg.forGoal, WalkTargetKind.CraftStation);
                            walk.craftWalk = CraftRole.StationWalk;
                            craft.Add(walk);
                        }
                        AddEntry(CraftPrepEntry.RememberedStationWalkable(tg.id.ToString(), tg.why, ks.id.ToString(), ks.tile.x, ks.tile.y, kd, ks.seenUnix, nowUnix, kplan.path.Count, enough, matFacts));
                    }
                    else AddEntry(CraftPrepEntry.RememberedStationNoWay(tg.id.ToString(), tg.why, ks.id.ToString(), ks.tile.x, ks.tile.y, kd, ks.seenUnix, nowUnix, kwhy, matFacts));
                    inv.TryGetValue(ks.id, out int hasKs);
                    if (hasKs > 0 && !goalHasPinnedWhere) AIPlaceSpot.AddUnique(craft, PlaceBagStation(ks.id, matFacts));
                    if (kplan != null || hasKs > 0 || walked) continue;
                }

                // no station in view or remembered makes it: a station in the bag that makes it is placed; none — the chain to a place
                // to make it (no station is made here)
                ObjectID bag = AICraft.BagStationFor(server, player, tg.id, Chain());
                foreach (var x in m)
                {
                    if (x.have >= x.need) continue;
                    AIBase.NoteMissing(x.id, x.need - x.have, $"{tg.id} 만들");
                    if (Gatherable(x.id, server, player, Chain(), Known())) { if (!wanted.Contains(x.id)) wanted.Add(x.id); if (!goalChain.Contains(tg.id) && !S._prepForNow.ContainsKey(x.id)) S._prepForNow[x.id] = tg.id; }
                    else if (!targets.Exists(t => t.id == x.id) && AICraftChain.HasPlace(Chain(), x.id.ToString()))
                        { targets.Add((x.id, x.need - x.have, $"{tg.id}의 재료", tg.forGoal)); if (goalChain.Contains(tg.id)) goalChain.Add(x.id); }
                }
                if (walked) continue;
                var noViewMats = MaterialFacts(m);
                if (bag != ObjectID.None && !goalHasPinnedWhere) AIPlaceSpot.AddUnique(craft, PlaceBagStation(bag, noViewMats));
                else if (bag == ObjectID.None && !known.HasValue) AddEntry(CraftPrepEntry.NoMakePlace(tg.id.ToString(), tg.why, AICraft.ChainFact(server, player, tg.id, Chain())));
                continue;
            }
            var missItems = new List<CraftPrepShortageItem>();
            foreach (var x in m)
            {
                int nearN = nearOf.TryGetValue(x.id, out int nq) ? nq : 0;
                var v = AIStockJudge.Judge(x.need, x.have - nearN, nearN);   // the bag, then the chests the button draws from
                if (v.Kind != AIStockJudge.Kind.Short) continue;
                AIBase.NoteMissing(x.id, v.Lack, $"{tg.id} 만들");
                missItems.Add(new CraftPrepShortageItem(x.id.ToString(), v.Lack));
                if (Gatherable(x.id, server, player, Chain(), Known())) { if (!wanted.Contains(x.id)) wanted.Add(x.id); if (!goalChain.Contains(tg.id) && !S._prepForNow.ContainsKey(x.id)) S._prepForNow[x.id] = tg.id; }
                else if (!targets.Exists(t => t.id == x.id) && AICraftChain.HasPlace(Chain(), x.id.ToString()))
                    { targets.Add((x.id, v.Lack, $"{tg.id}의 재료", tg.forGoal)); if (goalChain.Contains(tg.id)) goalChain.Add(x.id); } // a made material (e.g. CopperBar): its own step
            }
            bool isPlainCurrentShortage = currentItem && actualCosts && missItems.Count > 0 && string.IsNullOrEmpty(exactWhy);
            AddEntry(missItems.Count > 0
                ? CraftPrepEntry.CraftShortage(tg.id.ToString(), tg.why, whereIsHand, whereStationId, whereStationPosX, whereStationPosZ, whereStationDist, actualCosts, countedNearKind, missItems, exactWhy, isPlainCurrentShortage)
                : CraftPrepEntry.CraftExactUnavailable(tg.id.ToString(), tg.why, whereIsHand, whereStationId, whereStationPosX, whereStationPosZ, whereStationDist, exactWhy));
        }
        CommitPrep(entries);
        // 검수 작은 것 2: logged when it changes — the same note (now with its craft reasons) came every build, every ~0.3 s in a fight
        if (!string.IsNullOrEmpty(_prepNote) && _prepNote != S._prepLogged) AIPlayerSpikeMod.Log($"BRAIN: preparation: {_prepNote}");
        S._prepLogged = _prepNote;
        return wanted;
    }

    // 가방상자 실기2 [5]: a 'go and check' walk to a remembered station whose missing material a remembered chest holds comes
    // after the goal's other options (the take / walk-to-chest ones AIGoalFeatures adds); none is removed.
    internal static void WalksAfterTakes(List<AICandidate> list)
    {
        if (AICraft.TakeFirstWalks.Count == 0) return;
        var late = list.FindAll(c => AICraft.TakeFirstWalks.Contains(c.key));
        if (late.Count == 0) return;
        list.RemoveAll(c => AICraft.TakeFirstWalks.Contains(c.key));
        list.AddRange(late);
    }
}
