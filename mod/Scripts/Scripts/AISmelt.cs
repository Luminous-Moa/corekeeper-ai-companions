// AISmelt — auto processing (smelting) at ProcessResources stations (Furnace, SmelterKiln, GlassSmelter...): the game
// reads, the field model's options, the skill and the reports. The rules (goal form, the recipe button, time, completion,
// the keep-or-store words) are in Core/AISmeltRules.cs; the reasons are in its header and in
// work/2026-11/2026-11-08-목표계층-선택지정리/smelting.md (session 코어키퍼-AI-캐릭터; '공용 자원 반영' 2026-11-09). The
// cooking pot (Cooking) stays AICook.
//
// Moves:
//  - put: the game's recipe button, CraftAction.ActivateRecipeSlot (Create.ActivateRecipeSlot(station, player, 1, mod1,
//    recipe index)), queued as the UI action a client sends (AICraft.QueueCraftAction, as AIMaintenance's requests). The
//    server takes the material from the AI's inventory first, then from the chests within 10 tiles of the station. Never
//    pressed while the input holds another material or the output another result (the button would drop them).
//  - take / clear: the same normal client inventory move as AICook (실기 통과 2026-11-04): station slot -> bag.
// Queue acceptance is not a result: a put is confirmed by the input's increase (or output growth), a take by the bag's.
using System;
using System.Collections.Generic;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

public static partial class AISmelt
{
    public sealed class Selection
    {
        public Entity Station; public string Key = "", Mode = "";   // put / take / clear
        public SmeltRecipe Recipe; public string Output = "";       // put: the recipe; take / clear: the item moved out
        public int RecipeIndex = -1; public int[] Presses = new int[0];   // put: the button (index in the station's CanCraftObjectsBuffer), x10 / x1 presses
        public int Slot = -1, Amount;                                // take / clear: the station slot and how many; put: material units in all
        public ContainedObjectsBuffer BeforeInput, BeforeOutput; public int OutputSlot;
        public int GoalRevision; public string GoalKey = "";        // the step chosen for (GoalKey: mode|item|where, 검수 작은 것 1)
        // 공용생활 2-2 (커밋 6): a take split — Mine to the bag (this step and my later draws), the rest of Amount deposited (owed,
        // to DepChest); -1 = no split (as before: all of it is the step's). A clear: Mine = my own backed share of what it moves.
        public int Mine = -1, OthersBacked; public string DepChest = "";
        public bool HereToo;   // 공용 용광로 순서 5-1: a clear after its 30 s wait for the owner beside — the Here share is moved too
        public List<SmeltOrderPlanned> Plan;   // 고침 1 (중1): the deposit part per line as split when sent (written by it at the confirm)
    }
    // A press / move sent and not yet seen (검수 작은 것 2): kept by the character, not the skill, so a skill cut before
    // its check (a fight, a new choice) or a check that missed keeps further presses / moves at that station off until
    // the observation shows it or SentWindow passes.
    internal sealed class Sent
    {
        public string Key = "", Mode = "", GoalKey = "", Output = ""; public SmeltRecipe Recipe;
        public int Want, InBefore, OutBefore, SourceBefore, BagBefore; public long Unix;
        public int Mine = -1; public string DepChest = "";   // 공용생활 2-2: the split it was sent with
        public bool HereToo;   // 공용 용광로 순서 5-1
        public List<SmeltOrderPlanned> Plan;   // 고침 1 (중1)
    }

    // ---- per-character state (multi-AI): AIAgent.Cur's slot Smelt
    private sealed class State
    {
        public readonly Dictionary<string, SmeltLoad> loads = new Dictionary<string, SmeltLoad>(StringComparer.Ordinal);
        public readonly Dictionary<string, SmeltView> seen = new Dictionary<string, SmeltView>(StringComparer.Ordinal);
        public readonly Dictionary<string, int> goneSeen = new Dictionary<string, int>(StringComparer.Ordinal);
        public int goalRevision = -1, putUnits, received;
        public string progressKey = ""; public bool completed;      // 검수 작은 것 1: the step the progress belongs to; it was done
        public string activeStationKey = "";
        public readonly Dictionary<string, int> putByStation = new Dictionary<string, int>(StringComparer.Ordinal);
        public readonly List<(string item, int n)> cleared = new List<(string, int)>();   // 검수 작은 것 4: taken out first in this step
        public string why = "";
        public bool whyEmpty;   // smelttake (2026-11-16): why is the share note of a take with nothing here for me — an empty take (R5 says it), not the ① block words
        public bool whyNoWay;
        public string whyStationId = "";
        public readonly HashSet<string> logged = new HashSet<string>(StringComparer.Ordinal);
        public readonly Dictionary<string, SmeltWatch> watch = new Dictionary<string, SmeltWatch>(StringComparer.Ordinal);   // 검수 고칠 것 2
        public readonly HashSet<string> stallSaid = new HashSet<string>(StringComparer.Ordinal);
        public SmeltStallFact stallReport;   // the next planner tick sends it (AIPlanner.TickSmelt)
        public string unused, unusedSource, unusedText;   // 재실기 N7: what the finished step took that no later step uses, and that step
        public string empty;   // 공용생활 (design.md 2-5): the running take step ended empty-handed (share.empty on): the words, else null
        public Sent sent;
        // 공용생활 커밋 6: what this step moved out beyond my share (owed, the words) and the finished step it belongs to (OwedAfterStep,
        // read once); the running take's facts for me (TakeFactsForMe, R6) and the step they belong to
        public readonly List<OwedBatchSnap> owedBatches = new List<OwedBatchSnap>(); public List<OwedBatchSnap> owedRead; public string owedSource, owedText;
        public readonly List<(string item, int n)> owedItems = new List<(string, int)>();   // K2: what this step made owed (MarkStepOwed when it ends well)
        public readonly K1TakeCarry k1Held = new K1TakeCarry();   // 제작 Celeris K1 검수 B1: the take's progress while a later step is done first
        public int factTake = -1, factCome = -1; public string factKey = "";
        public readonly Dictionary<string, SmeltComingGrace> grace = new Dictionary<string, SmeltComingGrace>(StringComparer.Ordinal);   // 실기 1판 D6: the piece between the input and the output, per station and result
        public string noChestSaid = "";
        public string putDoneSource, putDoneText, putDoneStation, putDoneOutput; public int putDoneResults;   // 제련 겹침 G2: the put step that ended done (read once)
        public readonly List<(string station, int results)> putDoneByStation = new List<(string, int)>();
        public string depSig = "", depChest; public long depAt; public int depRoom;   // the deposit chest of the last split (asked again after DepositChestAsk seconds)
        public string hereKey; public long hereSince;   // 공용 용광로 순서 5-1: the herewait under way (station|result|step) and since when (ms)
        public string pickKey; public long pickSince;   // 6-2 pickupwait: the same for my moved share still in another's bag
        public readonly SmeltOrderLogGate orderLog = new SmeltOrderLogGate();   // 고침 1 (하8) · 고침 2 (review-impl-2 하-1)
        public readonly SmeltZeroWatch zero = new SmeltZeroWatch();   // 고침 1 (꼭1): "nothing of my moved share anywhere" held LostHoldMs before 행방 모름
        public PickPending pickPending;   // 6-2 Done(옮겨짐): the pickup steps ShareAfterDone puts in at once (read once, by source and text)
    }
    private static State S => AIAgent.Cur.Get<State>(AISlot.Smelt);
    // smelttake (base14g 실기 결함 3 A · B): why the last build made no take / wait row (the bag's room, no way to the station …) for the
    // ① take's blocked words (CraftFacts.SmeltWhy); "" for an empty take's share note (its own words follow, R5)
    internal static string ScriptWhy => S.whyEmpty ? "" : S.why ?? "";
    internal static string ScriptWalkStation => S.activeStationKey;
    internal static bool ScriptNoWay => !S.whyEmpty && S.whyNoWay;
    internal static string ScriptStationId => S.whyStationId ?? "";
    // 기억 정비 R2 (2026-11-12): the outputs taken out for this goal so far (the experience record's took); -1 when g is
    // not the current smelt goal. 검수 1-1: a smelt goal replaced by another smelt goal — SetGoal calls OnGoalSet(new) first,
    // so the progress is already the new goal's; Progress() would zero it: -1 (not known, not written), never a wrong 0.
    internal static int TookFor(AIGoal g)
    {
        if (g == null || g.kind != GoalKind.Smelt || !ReferenceEquals(g, AIGoals.Goal)) return -1;
        if (S.progressKey != GoalKey(g)) return -1;
        Progress(out _, out int received);
        return received;
    }
    internal static Func<long> Clock = () => DateTimeOffset.UtcNow.ToUnixTimeSeconds();   // tests move it
    private static long Now => Clock();
    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();   // 실기 1판 D6
    private static string GraceKey(string station, string output) => (station ?? "") + "|" + (output ?? "");
    private static SmeltComingGrace GraceOf(string key) { var s = S; if (!s.grace.TryGetValue(key, out var g)) { if (s.grace.Count > 16) s.grace.Clear(); s.grace[key] = g = new SmeltComingGrace(); } return g; }
    private static SmeltWatch WatchOf(string key) { var s = S; if (!s.watch.TryGetValue(key, out var w)) s.watch[key] = w = new SmeltWatch(); return w; }
    // mode|item|where of a smelt step (where resolved): the same step set again carries its progress (검수 작은 것 1)
    private static string GoalKey(AIGoal g) => g == null || g.kind != GoalKind.Smelt ? "" : $"{g.mode}|{g.item}|{g.where}";
    private static void LogOnce(string text) { var s = S; if (s.logged.Add(text)) { if (s.logged.Count > 256) s.logged.Clear(); AIPlayerSpikeMod.Log("SMELT: " + text); } }

    // ------------------------------------------------------------------ memory (memory.json via AIMemory)
    public static void ClearMemory() { S.loads.Clear(); S.seen.Clear(); S.goneSeen.Clear(); }
    public static void Import(AIMemory.Data d)
    {
        foreach (var l in AISmeltRules.FromSaved(d.smeltText, d.smeltNum)) S.loads[l.Key] = l;
        // 공용 용광로 순서 8장: my lines of the order book — the book's Gone lines of mine win (newer); an old save: made again from the put records
        try
        {
            List<SmeltOrderEntry> lines; List<SmeltHold> holds;
            if (d.smeltOrderSaved != 0) SmeltOrderBook.FromSaved(d.smeltOrderText, d.smeltOrderNum, out lines, out holds);
            else { lines = SmeltOrderBook.FromLoads(S.loads.Values); holds = new List<SmeltHold>(); }
            string me = AIAgent.Cur.Name, how = AIShare.Order.Rejoin(me, lines, holds);
            if (how != "none") AIPlayerSpikeMod.Log($"SMELT-ORDER {me}: lines {(how == "book" ? "kept from the book (left and came in again)" : $"{lines.Count} from {(d.smeltOrderSaved != 0 ? "memory.json" : "the put records (an old save)")}")}, holds {holds.Count}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: order book import failed (no lines of mine)", e); }
    }
    public static void Export(AIMemory.Data d)
    {
        var t = new List<string>(); var n = new List<long>();
        foreach (var l in S.loads.Values) { t.AddRange(AISmeltRules.Strings(l)); n.AddRange(AISmeltRules.Numbers(l)); }
        d.smeltText = t.ToArray(); d.smeltNum = n.ToArray();
        try { AIShare.Order.Export(AIAgent.Cur.Name, out var ot, out var on); d.smeltOrderText = ot; d.smeltOrderNum = on; d.smeltOrderSaved = 1; }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: order book export failed", e); }
    }

    // ------------------------------------------------------------------ game data
    private static bool Bank(World server, out BlobAssetReference<PugDatabase.PugDatabaseBank> bank)
    {
        bank = default;
        using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
            return true;
        }
    }
    private static Entity Prefab(World server, ObjectID id) => id != ObjectID.None && Bank(server, out var bank) ? PugDatabase.GetPrimaryPrefabEntity(id, bank, 0) : Entity.Null;
    public static bool IsProcess(World server, Entity e)
    {
        var em = server.EntityManager;
        return e != Entity.Null && em.Exists(e) && em.HasComponent<CraftingCD>(e) && em.GetComponentData<CraftingCD>(e).craftingType == CraftingType.ProcessResources;
    }

    // Every ProcessResources station prefab and its recipes, and every result a manual (button) station or nothing
    // else makes; built once from the game database (all ObjectIDs).
    private static Dictionary<ObjectID, List<ObjectID>> _processRecipes;   // station -> results
    private static HashSet<ObjectID> _manualMade;                          // results some craft-button station makes
    private static void Catalog(World server)
    {
        if (_processRecipes != null) return;
        var pr = new Dictionary<ObjectID, List<ObjectID>>(); var manual = new HashSet<ObjectID>();
        try
        {
            var em = server.EntityManager;
            if (!Bank(server, out var bank)) return;
            foreach (ObjectID id in Enum.GetValues(typeof(ObjectID)))
            {
                if (id == ObjectID.None) continue;
                Entity p = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                if (p == Entity.Null || !em.HasComponent<CraftingCD>(p) || !em.HasBuffer<CanCraftObjectsBuffer>(p)) continue;
                var type = em.GetComponentData<CraftingCD>(p).craftingType;
                var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
                var list = new List<ObjectID>();
                for (int i = 0; i < b.Length; i++) if (b[i].objectID != ObjectID.None) list.Add(b[i].objectID);
                if (type == CraftingType.ProcessResources) pr[id] = list;
                else if (!CraftingCD.IsProcessAutoCrafter(type) && type != CraftingType.Cattle) foreach (var r in list) manual.Add(r);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: catalog failed (kept what was read; not retried)", e); }
        _processRecipes = pr; _manualMade = manual;
        AIPlayerSpikeMod.Log($"SMELT: catalog — {pr.Count} ProcessResources station(s): {string.Join("; ", new List<ObjectID>(pr.Keys).ConvertAll(k => $"{k} [{string.Join(",", pr[k])}]"))}");
    }
    public static bool IsProcessStation(World server, ObjectID station) { Catalog(server); return _processRecipes != null && _processRecipes.ContainsKey(station); }
    public static List<ObjectID> StationRecipes(World server, ObjectID station) { Catalog(server); return _processRecipes != null && _processRecipes.TryGetValue(station, out var l) ? l : new List<ObjectID>(); }
    // A result only an auto process station makes (no craft button station, not by hand): craft does not make it.
    public static bool IsSmeltOnly(World server, Entity player, ObjectID item)
    {
        Catalog(server);
        if (_processRecipes == null || item == ObjectID.None || _manualMade.Contains(item) || AICraft.HandRecipes(server, player).Contains(item)) return false;
        foreach (var l in _processRecipes.Values) if (l.Contains(item)) return true;
        return false;
    }
    // The station kinds that make it (prefab ids), for the craft answer when none is known yet.
    public static List<ObjectID> StationKindsFor(World server, ObjectID item)
    {
        Catalog(server); var res = new List<ObjectID>();
        if (_processRecipes != null) foreach (var kv in _processRecipes) if (kv.Value.Contains(item)) res.Add(kv.Key);
        return res;
    }

    // One recipe (one material only, as the game's own recipe button), null when it is not one or not supported.
    // Not supported (2026-11-09, behaviour-graph review furnace/recovery/3905-chain.md; decompile InventoryUtility):
    //  - a tag recipe (ObjectInfo.craftingSettings.canOnlyUseAnyMaterialsWithTag set): the button and its UI use
    //    requiredObjectsToCraft (e.g. coal), but the automation's CanCraft (:1653) and Craft (:1772-1807) look for and
    //    consume one item with the tag x the recipe amount instead (ConsumeObjectWithTag), so the material, the amount and
    //    whether the button's material even fits the input slot are not what requiredObjectsToCraft says (3905: coal into
    //    a food-tag slot fails);
    //  - a yield other than one result per piece (CanCraftObjectsBuffer.amount or ObjectInfo.initialAmount not 1): Craft
    //    consumes material x amount and outputs initialAmount x amount, which the time / count model here does not read.
    // The reason is kept (Unsupported) and logged once.
    private static readonly Dictionary<(ObjectID, ObjectID), SmeltUnsupported> _unsupported = new Dictionary<(ObjectID, ObjectID), SmeltUnsupported>();
    public static SmeltUnsupported Unsupported(World server, ObjectID station, ObjectID output) { Recipe(server, station, output); return _unsupported.TryGetValue((station, output), out var w) ? w.Copy() : null; }
    public static string UnsupportedWhy(World server, ObjectID station, ObjectID output) => Unsupported(server, station, output)?.Text;
    public static SmeltRecipe Recipe(World server, ObjectID station, ObjectID output)
    {
        if (!StationRecipes(server, station).Contains(output)) return null;
        if (_unsupported.ContainsKey((station, output))) return null;
        ObjectInfo info = PugDatabase.GetObjectInfo(output);
        if (info == null || info.requiredObjectsToCraft == null || info.requiredObjectsToCraft.Count != 1) return null;
        float seconds = info.craftingTime;
        int amount = 1;
        try
        {
            var em = server.EntityManager; Entity p = Prefab(server, station);
            if (p != Entity.Null && em.HasBuffer<CanCraftObjectsBuffer>(p))
            {
                var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID == output) { amount = b[i].amount; if (b[i].craftingTimeOverride > 0f) seconds = b[i].craftingTimeOverride; }
            }
        }
        catch { }
        var why = info.craftingSettings.canOnlyUseAnyMaterialsWithTag != ObjectCategoryTag.None
            ? new SmeltUnsupported { Kind = SmeltUnsupportedKind.Tag, Tag = info.craftingSettings.canOnlyUseAnyMaterialsWithTag.ToString(), Material = info.requiredObjectsToCraft[0].objectID.ToString() }
            : amount != 1 || info.initialAmount != 1 ? new SmeltUnsupported { Kind = SmeltUnsupportedKind.Yield, Amount = amount, InitialAmount = info.initialAmount }
            : null;
        if (why != null)
        {
            _unsupported[(station, output)] = why;
            AIPlayerSpikeMod.Log($"SMELT: {station} {output} not supported — {why.Text}");
            return null;
        }
        var m = info.requiredObjectsToCraft[0];
        return new SmeltRecipe(output.ToString(), m.objectID.ToString(), m.amount, seconds);
    }
    // This station's smelt recipe for the material now in its input, null when none takes it.
    private static SmeltRecipe InputRecipe(World server, ObjectID station, SmeltView v)
    {
        if (v == null || v.InputN <= 0) return null;
        foreach (var item in StationRecipes(server, station)) { var r = Recipe(server, station, item); if (r != null && r.Input == v.InputItem) return r; }
        return null;
    }
    // What the material now in the input makes at this station, by the game's CanCraft (InventoryUtility.cs:1640-1700) over
    // every recipe of the station, those smelt does not handle too (검수 고칠 것 1): a tag recipe processes any item with its
    // tag (one is enough, :1653-1670); another one-material recipe needs its material x the recipe amount
    // (CanCraftObjectsBuffer.amount, :1672-1700). A smelt recipe is looked at first. Null when no recipe takes it.
    internal static SmeltInputUse InputUse(World server, ObjectID station, SmeltView v)
    {
        if (v == null || v.InputN <= 0) return null;
        var own = InputRecipe(server, station, v);
        if (own != null) return AISmeltRules.InputUse(v, own);
        var inId = Id(v.InputItem);
        SmeltInputUse found = null;
        foreach (var item in StationRecipes(server, station))
        {
            if (Recipe(server, station, item) != null) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(item);
            if (info == null) continue;
            var tag = info.craftingSettings.canOnlyUseAnyMaterialsWithTag;
            bool takes, enough;
            if (tag != ObjectCategoryTag.None) { takes = enough = HasTag(server, inId, tag); }
            else if (info.requiredObjectsToCraft != null && info.requiredObjectsToCraft.Count == 1 && info.requiredObjectsToCraft[0].objectID == inId)
            { takes = true; enough = (long)v.InputN >= (long)Math.Max(1, info.requiredObjectsToCraft[0].amount) * Math.Max(1, RecipeAmount(server, station, item)); }
            else continue;
            if (!takes || found != null && (found.Enough || !enough)) continue;
            found = new SmeltInputUse { Output = item.ToString(), Enough = enough, Unsupported = UnsupportedWhy(server, station, item) ?? "재료 하나 레시피가 아님" };
        }
        return found;
    }
    private static int RecipeAmount(World server, ObjectID station, ObjectID output)
    {
        try
        {
            var em = server.EntityManager; Entity p = Prefab(server, station);
            if (p != Entity.Null && em.HasBuffer<CanCraftObjectsBuffer>(p))
            {
                var b = em.GetBuffer<CanCraftObjectsBuffer>(p, true);
                for (int i = 0; i < b.Length; i++) if (b[i].objectID == output) return b[i].amount;
            }
        }
        catch { }
        return 1;
    }
    private static bool HasTag(World server, ObjectID id, ObjectCategoryTag tag)
    {
        var em = server.EntityManager; Entity p = Prefab(server, id);
        return p != Entity.Null && em.HasComponent<ObjectCategoryTagsCD>(p) && ObjectCategoryTagsCD.HasTag(em.GetComponentData<ObjectCategoryTagsCD>(p).tagsBitMask, tag);
    }
    // The button's recipe index: the server reads the live station's CanCraftObjectsBuffer at that index (GetRecipeInfo).
    private static int RecipeIndex(World server, Entity station, ObjectID output)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<CanCraftObjectsBuffer>(station)) return -1;
        var b = em.GetBuffer<CanCraftObjectsBuffer>(station, true);
        for (int i = 0; i < b.Length; i++) if (b[i].objectID == output) return i;
        return -1;
    }
    private static ObjectID Id(string s) => Enum.TryParse(s ?? "", out ObjectID id) ? id : ObjectID.None;
    private static IList<string> CraftMaterials(string item)
    {
        var id = Id(item); if (id == ObjectID.None) return null;
        var info = PugDatabase.GetObjectInfo(id);
        if (info?.requiredObjectsToCraft == null) return null;
        var res = new List<string>();
        foreach (var m in info.requiredObjectsToCraft) res.Add(m.objectID.ToString());
        return res;
    }

    // ------------------------------------------------------------------ stations in view / known
    public sealed class Seen { public Entity entity; public ObjectID id; public int2 tile; public float dist; public SmeltView view; public bool readOk = true; public BoardStation baseState; }
    public static string KeyOf(ObjectID id, int2 t) => AIPlaces.ObjectId("station", id.ToString(), t.x, t.y);

    public static List<Seen> InView(World server, Entity player, bool record = true, bool reuseBaseFresh = false)
    {
        var res = new List<Seen>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        long now = Now;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<CraftingCD>(), ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (em.HasComponent<PlayerGhost>(e) || em.GetComponentData<CraftingCD>(e).craftingType != CraftingType.ProcessResources) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var id = em.GetComponentData<ObjectDataCD>(e).objectID; var t = AIBody.TileOf(p);
                res.Add(ReadSeenInView(server, e, id, t, math.distance(me.xz, p.xz), now, record, reuseBaseFresh));
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }
    // Known stations (in view, remembered by AIMemory, or synced on the base board): key, kind, tile, view, and shared base report state.
    public sealed class Known { public string key; public ObjectID id; public int2 tile; public Seen live; public SmeltView view; public long seenUnix; public bool inBase; public BoardStation baseState; public bool freshRead; }
    public static List<Known> KnownStations(World server, Entity player, bool record = true, bool reuseBaseFresh = false)
    {
        var res = new List<Known>(); var keys = new HashSet<string>(StringComparer.Ordinal);
        var inView = InView(server, player, record, reuseBaseFresh);
        var baseBoard = AIShare.BaseBoardStations(s => s.Process);
        var baseKeys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < baseBoard.Count; i++) if (baseBoard[i] != null && !string.IsNullOrEmpty(baseBoard[i].Key)) baseKeys.Add(baseBoard[i].Key);

        foreach (var s in inView)
        {
            keys.Add(s.view.Key);
            bool inBase = baseKeys.Contains(s.view.Key);
            BoardStation baseState = s.baseState; bool freshRead = false;
            if (inBase)
            {
                if (s.readOk) { if (baseState == null) baseState = BuildBaseReportState(server, s.id, s.tile, s.view, s.view.SeenMs > 0 ? s.view.SeenMs : s.view.SeenUnix * 1000L); freshRead = baseState != null; }
                else AIShare.TryGetBaseStationReportState(s.view.Key, out baseState, out freshRead);
            }
            SmeltView view; long seenUnix;
            if (s.readOk) { view = s.view; seenUnix = baseState != null ? baseState.StateMs / 1000L : s.view.SeenUnix; }
            else
            {
                S.seen.TryGetValue(s.view.Key, out var last);
                if (last != null) { last = last.Copy(); last.Visible = false; }
                view = inBase ? null : last;
                seenUnix = baseState != null ? baseState.StateMs / 1000L : (last?.SeenUnix ?? s.view.SeenUnix);
            }
            res.Add(new Known { key = s.view.Key, id = s.id, tile = s.tile, live = s, view = view, seenUnix = seenUnix, inBase = inBase, baseState = baseState, freshRead = freshRead });
        }
        float3 pos = AIBody.Pos(server, player);
        foreach (var m in AIMemory.RememberedStations(pos))
        {
            if (!IsProcessStation(server, m.id)) continue;
            string k = KeyOf(m.id, m.tile);
            if (AIShare.IsBaseGone(k, m.seenUnix) || !keys.Add(k)) continue;
            bool inBase = baseKeys.Contains(k);
            BoardStation baseState = null; bool freshRead = false;
            if (inBase) AIShare.TryGetBaseStationReportState(k, out baseState, out freshRead);
            S.seen.TryGetValue(k, out var last);
            if (last != null) { last = last.Copy(); last.Visible = false; }
            res.Add(new Known { key = k, id = m.id, tile = m.tile, view = last, seenUnix = baseState != null ? baseState.StateMs / 1000L : (last?.SeenUnix ?? m.seenUnix), inBase = inBase, baseState = baseState, freshRead = freshRead });
        }
        var board = new List<Known>();
        foreach (var b in baseBoard)
        {
            if (b == null || !keys.Add(b.Key) || !Enum.TryParse(b.Kind, out ObjectID bid) || !IsProcessStation(server, bid)) continue;
            AIShare.TryGetBaseStationReportState(b.Key, out var baseState, out bool freshRead);
            S.seen.TryGetValue(b.Key, out var last);
            if (last != null) { last = last.Copy(); last.Visible = false; }
            board.Add(new Known { key = b.Key, id = bid, tile = new int2(b.X, b.Y), view = last, seenUnix = baseState != null ? baseState.StateMs / 1000L : (last?.SeenUnix ?? b.SeenMs / 1000), inBase = true, baseState = baseState, freshRead = freshRead });
        }
        board.Sort((a, b) => math.distancesq(pos.xz, (float2)a.tile).CompareTo(math.distancesq(pos.xz, (float2)b.tile)));
        res.AddRange(board);
        return res;
    }
    private static Known Find(World server, Entity player, string key) => KnownStations(server, player).Find(k => k.key == key);
    // 공용생활 (design.md 4-1, I4): the last observation of every station this character saw — copies, no new look (the
    // stall watch is not touched) — with the result its input makes, that result out now and still to come (out of view
    // by the last observation: out = last + pieces since, coming = ceil(left / seconds), so the two never overlap), the
    // seconds until all is out and whether the watch saw it stop.
    // 검수 impl-1 A2: also why the output stops the input (null: it does not) and whether the timer was not seen, as StateText says them.
    // onlyKey (공용 게시 틈): that station only.
    internal static List<(SmeltView view, string output, int outNow, int coming, float left, bool stalled, string blocked, bool timerHidden)> SeenFacts(World server, string onlyKey = null)
    {
        var res = new List<(SmeltView, string, int, int, float, bool, string, bool)>(); long now = Now;
        foreach (var kv in S.seen)
        {
            if (onlyKey != null && kv.Key != onlyKey) continue;
            var v = kv.Value.Copy(); v.Visible = now - v.SeenUnix <= 2;
            SmeltRecipe r = null;
            if (Enum.TryParse(v.Station, out ObjectID sid)) { r = InputRecipe(server, sid, v); if (r == null) { var l = LoadAt(v.Key); if (l != null) r = new SmeltRecipe(l.Output, l.Input, l.PerOutput, l.Seconds); } }
            float left = r == null ? -1f : AISmeltRules.RemainingNow(v, r, now);
            int coming = r == null ? 0 : v.Visible || r.Seconds <= 0f ? AISmeltRules.Coming(v, r) : (int)Math.Ceiling(left / r.Seconds);
            int outNow = r != null && (v.OutputItem == r.Output || v.OutputN == 0) ? AISmeltRules.OutputNow(v, r, now) : v.OutputN;
            bool stalled = r != null && v.Visible && S.watch.TryGetValue(v.Key, out var w) && AISmeltRules.Stalled(w, v, r, now);
            string blocked = AISmeltRules.OutputBlockedWhy(v, r);
            bool timerHidden = blocked == null && r != null && v.Visible && v.TimerLeft < 0f && v.InputItem == r.Input && AISmeltRules.Pending(v.InputN, r.PerOutput) > 0;
            res.Add((v, r?.Output ?? "", outNow, coming, left, stalled, blocked, timerHidden));
        }
        return res;
    }
    public static SmeltLoad LoadAt(string key) => key != null && S.loads.TryGetValue(key, out var l) ? l : null;
    // 공용 게시 틈 (fix.md 제안 1): what this character sees of its own stations as one number — each put record's put / taken and the last
    // look's input and output (no timer) of its station, and the running take's station (SharePublishGate.LookPart / LoadPart, summed:
    // order-free). AIShare.Tick publishes again at the next tick when it changes; no game read here (the looks are the ones InView /
    // Observe last made). 검수 1 G1: not every station seen — an onlooker beside a base of furnaces published at every piece of each;
    // the others' stations are theirs to publish (and the take re-splits by the look, SmeltTakeFresh).
    internal static long ShareLookSig()
    {
        using var prof = AIFrameProf.D("share", "look");
        var s = S; long h = 0;
        var g = AIGoals.Goal;
        string takeKey = g != null && g.kind == GoalKind.Smelt && g.mode == "take" ? ActiveStationKeyOrGoal(g) : "";
        string take = !string.IsNullOrEmpty(takeKey) ? takeKey : null;
        unchecked
        {
            foreach (var l in s.loads.Values)
            {
                if (l == null) continue;
                h += SharePublishGate.LoadPart(l.Key, l.Expected, l.Taken);
                if (l.Key != take && s.seen.TryGetValue(l.Key, out var v) && v != null) h += SharePublishGate.LookPart(l.Key, v.InputItem, v.InputN, v.OutputItem, v.OutputN);
            }
            if (take != null && s.seen.TryGetValue(take, out var tv) && tv != null) h += SharePublishGate.LookPart(take, tv.InputItem, tv.InputN, tv.OutputItem, tv.OutputN);
            // 공용 용광로 순서 #18: on only — my lines' left and moved share (off: not in the number, so the publish times stay as before)
            if (AIShare.SmeltOrderOn) foreach (var e in AIShare.Order.LinesOf(AIAgent.Cur.Name)) h += SharePublishGate.LoadPart("order:" + e.Key, e.Left, e.MovedOpen);
        }
        return h;
    }

    // What the recipe button can use for a material at this station: the bag, and the chests it draws from — within 10 tiles of the
    // station, the 20 nearest, of the report's chest stock (AIChestStock.Near: the table's base chests, the memory outside; a chest with
    // no way counts, the button does not walk). word: the scope's name; unseen: the chests of it no one read inside ("": none).
    internal static void Materials(World w, Entity p, Known k, ObjectID id, out int bag, out int chests, out string word) => Materials(w, p, k, id, out bag, out chests, out word, out _);
    internal static void Materials(World w, Entity p, Known k, ObjectID id, out int bag, out int chests, out string word, out string unseen)
    {
        MaterialsSeen(w, p, k, id, out bag, out chests, out var unseenChests);
        word = AIStockScope.NearSmeltLabel; unseen = AIStockScope.UnseenWords(unseenChests);
    }
    // the same count with the chests no one read inside kept as places (empty: none)
    internal static void MaterialsSeen(World w, Entity p, Known k, ObjectID id, out int bag, out int chests, out List<StockChest> unseen)
    {
        bag = BagCount(w, p, id); chests = 0; unseen = new List<StockChest>();
        if (k == null) return;
        var part = AIChestStock.Near(k.tile, k.key, AIStockScope.NearKind.Smelt);
        if (k.live != null) part = AIChestStock.NearNow(w, p, k.live.entity, part);   // in view: a chest no one read inside is read from the server now
        var c = AIStockScope.Count(part, id.ToString());
        chests = c.N; unseen = AIStockScope.PlacesOf(c.Unseen);
    }

    // Called from AIMemory.Observe (about once a second): the last view of stations in view; this character's records get
    // their expected end from what is seen, and end when the station holds none of it any more; a station seen gone from
    // its tile twice drops its record (logged).
    public static void Observe(World server, Entity player, float3 pos, long unix)
    {
        var s = S;
        var live = new Dictionary<string, Seen>(StringComparer.Ordinal);
        var readable = new Dictionary<string, Seen>(StringComparer.Ordinal);
        foreach (var x in InView(server, player)) { live[x.view.Key] = x; if (x.readOk) { readable[x.view.Key] = x; s.seen[x.view.Key] = x.view; } }
        OrderObserve(readable);
        OrderLogFlush();   // 고침 2: a held order log line said once the pace allows
        foreach (var l in new List<SmeltLoad>(s.loads.Values))
        {
            if (live.TryGetValue(l.Key, out var x))
            {
                s.goneSeen.Remove(l.Key);
                if (!x.readOk) continue;
                if (AISmeltRules.LoadOver(x.view, l))
                {
                    // 검수 R2: said (it was silent) — a record ended before its expected end shows a look that missed the material
                    // base14b 결함 2: only while some of it should still come out (a normal end or an old record is silent again)
                    if (AISmeltRules.EndedEarly(l, unix))
                        AIPlayerSpikeMod.Log($"SMELT: the record of {l.Output} {l.Expected} put at {l.Key} ended — seen with none of it (input {x.view.InputItem} {x.view.InputN}, output {x.view.OutputItem} {x.view.OutputN}, timer {x.view.TimerLeft:F1}s; taken {l.Taken}; expected out in {l.ReadyUnix - unix}s)");
                    s.loads.Remove(l.Key); AIMemory.MarkDirty(); continue;
                }
                var r = new SmeltRecipe(l.Output, l.Input, l.PerOutput, l.Seconds);
                int coming = AISmeltRules.Coming(x.view, r);
                long ready = coming > 0 ? unix + (long)Math.Ceiling(AISmeltRules.Remaining(x.view, r)) : unix;
                if (ready != l.ReadyUnix && (coming > 0 || l.ReadyUnix > unix)) { l.ReadyUnix = ready; AIMemory.MarkDirty(); }
                continue;
            }
            if (!AISmeltRules.TryStationTile(l.Key, out int tx, out int ty) || !AIVision.CanSee(pos, new int2(tx, ty))) continue;
            s.goneSeen[l.Key] = s.goneSeen.TryGetValue(l.Key, out int n) ? n + 1 : 1;
            if (s.goneSeen[l.Key] >= 2) { s.loads.Remove(l.Key); s.goneSeen.Remove(l.Key); AIMemory.MarkDirty(); AIPlayerSpikeMod.Log($"SMELT: {l.Key} seen gone from its tile; the record of {l.Output} {l.Expected} put forgotten"); }
        }
    }

    // ------------------------------------------------------------------ 공용 용광로 순서 (2026-11-19 design.md v5): the order book's writes
    private static string OrderMe => AIAgent.Cur.Name;
    // Captures this member's remaining and moved-open order-book shares for smelt_ready.
    internal static void OrderReadyCounts(string station, string output, out int left, out int moved)
    {
        if (!AIShare.SmeltOrderOn) { left = 0; moved = 0; return; }
        left = AIShare.Order.LeftOf(OrderMe, station, output);
        moved = AIShare.Order.MovedOpenOf(OrderMe, station, output);
    }
    // 고침 1 (review-impl 하8) · 고침 2 (review-impl-2 하-1): its own gate (not LogOnce's set) — per head no oftener than every 10 s, a text marked said
    // only when said, a text held back said once the pace allows (OrderLogFlush from Observe, about once a second)
    private static void OrderLogOnce(string text) { foreach (var t in S.orderLog.Offer(text, NowMs)) AIPlayerSpikeMod.Log($"SMELT-ORDER {OrderMe}: {t}"); }
    private static void OrderLogFlush() { foreach (var t in S.orderLog.Flush(NowMs)) AIPlayerSpikeMod.Log($"SMELT-ORDER {OrderMe}: {t}"); }
    // the input pieces of a look for the result of a station's lines (their material, per result); 0 when the input holds another
    internal static int OrderPieces(string station, string output, SmeltView v)
    {
        if (v == null || v.InputN <= 0) return 0;
        foreach (var e in AIShare.Order.Lines(station, output)) if (e.Input == v.InputItem) return AISmeltRules.Pending(v.InputN, e.Per);
        return 0;
    }
    // 4-5: what my look says of one station and result for the book's read — out (out of view: the last look's estimate), the input's
    // pieces of it and my piece in process (D6); false when I never saw that station
    internal static bool OrderLook(World server, string station, string output, out int outN, out int pieces, out int inProcess)
    {
        outN = pieces = inProcess = 0;
        var facts = SeenFacts(server, station);
        if (facts.Count == 0) return false;
        var f = facts[0];
        if (f.view.OutputItem == output || f.output == output) outN = f.view.OutputItem == output || f.view.OutputN == 0 ? f.outNow : 0;
        pieces = f.output == output ? f.coming : OrderPieces(station, output, f.view);
        string gk = GraceKey(station, output);
        if (S.grace.TryGetValue(gk, out var gr)) inProcess = gr.InProcess(gk, NowMs);
        return true;
    }
    // 4-4 HereAt: I take beside that station now — seen within 2 s and I stand within the take's reach (the skill's AIBase.ChestReach and a
    // margin); walking there is not Here
    internal static bool HereAt(World server, Entity player, string station)
    {
        if (string.IsNullOrEmpty(station) || !S.seen.TryGetValue(station, out var v) || v == null || Now - v.SeenUnix > 2) return false;
        if (!AISmeltRules.TryStationTile(station, out int x, out int y)) return false;
        float3 p = AIBody.Pos(server, player);
        return math.distance(p.xz, new float2(x, y)) <= AIBase.ChestReach + 0.5f;
    }
    // ---- 6 (commit 4; 고침 1): back at my take with my share moved out of the station
    internal sealed class PickPending { public string Source, Text, Station, Output, BagChest; public int Bag; public List<(string chest, int n)> Chests = new List<(string, int)>(); }
    private sealed class BackFacts { public SmeltBackFacts F; public string BagChest; public SmeltBackEnd End => F.End; }
    // 6-2 (고침 1, review-impl 꼭1 · 하4): what the game reads for the end — my moved share of this station still open, my order deposits from
    // this station (cut and whole) and what others carry for me from it — judged in Core (SmeltOrderBackJudge.Judge)
    private static BackFacts Back(Known k, string output, TakeShare ts, AIGoal g)
    {
        if (!AIShare.SmeltOrderOn || k == null || string.IsNullOrEmpty(output)) return null;
        var s = S; string me = OrderMe;
        int moved = AIShare.Order.MovedOpenOf(me, k.key, output);
        if (moved <= 0) { s.pickKey = null; s.zero.Forget(BackKey(k.key, output, g)); return null; }
        AIShare.OrderReserved(output, k.key, out var chests, out int bag, out string bagChest);
        bool visible = k.view != null && k.view.Visible;
        bool over = PickWaitOver(k.key, output, g, Math.Min(bag, Math.Max(0, moved - AIShare.Whole(chests))));
        var f = SmeltOrderBackJudge.Judge(moved, chests, bag, AIShare.Order.LeftOf(me, k.key, output), visible, ts != null ? ts.Takeable + ts.ComingMine : -1, over, s.zero, BackKey(k.key, output, g), NowMs);
        return new BackFacts { F = f, BagChest = bagChest };
    }
    private static string BackKey(string station, string output, AIGoal g) => $"{station}|{output}|{GoalKey(g)}";
    // 6-2: the end of my take when my share there was moved (on only): the three branches of GoalDone take it first
    private static SmeltBackEnd OrderBack(Known k, string output, TakeShare ts, int got, AIGoal g, out string text)
    {
        text = null; var s = S; string me = OrderMe;
        if (g != null && g.count > 0 && got >= g.count) return SmeltBackEnd.AsBefore;
        var b = Back(k, output, ts, g);
        if (b == null) return SmeltBackEnd.AsBefore;
        if (b.End == SmeltBackEnd.Moved)
        {
            text = SmeltOrderBack.MovedText(k.key, output, b.F.Moved, b.F.InChest, b.F.Bag, got, g.count);
            s.pickPending = new PickPending { Source = g.source, Text = g.Text, Station = k.key, Output = output, Bag = b.F.Bag, BagChest = b.BagChest, Chests = new List<(string, int)>(b.F.Steps) };   // each chest's whole deposit (the board may lag), no more than moved
            AIPlayerSpikeMod.Log($"SMELT-ORDER {me}: take {output} at {k.key} done (moved): mine moved {b.F.Moved} — in chests [{string.Join(", ", b.F.Steps.ConvertAll(c => $"{c.chest} {c.n}"))}], in another's bag {b.F.Bag}; pickup steps follow");
        }
        else if (b.End == SmeltBackEnd.LostShort)
        {
            int n = AIShare.Order.CloseMovedAt(me, k.key, output);
            text = SmeltOrderBack.LostText(k.key, output, b.F.Moved, got);
            AIPlayerSpikeMod.Log($"SMELT-ORDER {me}: take {output} at {k.key} done-short: mine moved {b.F.Moved} found nowhere for {SmeltOrderBack.LostHoldMs / 1000.0:0.#} s (closed {n})");
        }
        return b.End;
    }
    // 6-2 pickupwait: 30 s from the first look that found my moved share still in another's bag (this station, result and step)
    private static bool PickWaitOver(string station, string output, AIGoal g, int bag)
    {
        var s = S;
        if (bag <= 0) { s.pickKey = null; return true; }
        string key = BackKey(station, output, g);
        if (s.pickKey != key) { s.pickKey = key; s.pickSince = NowMs; }
        return SmeltOrderWait.Seconds(s.pickSince, NowMs) <= 0;
    }
    // the pickupwait choice of the take's build (the rule C2-맡기기기다림) while GoalDone waits — for another's deposit (30 s), or (Unsure)
    // until "nothing of it" has stood LostHoldMs
    private static bool PickWaitFor(Known k, Selection x, string output, TakeShare ts, AIGoal g, out AICandidate cand)
    {
        cand = null;
        if (!AIShare.SmeltOrderOn || ts == null || ts.Takeable + ts.ComingMine > 0) return false;
        var b = Back(k, output, ts, g);
        if (b == null || b.End != SmeltBackEnd.PickupWait && b.End != SmeltBackEnd.Unsure) return false;
        int sec = b.End == SmeltBackEnd.PickupWait ? SmeltOrderWait.Seconds(S.pickSince, NowMs) : (int)Math.Max(1, (b.F.ZeroLeftMs + 999) / 1000);
        S.why = b.End == SmeltBackEnd.PickupWait ? $"{k.key}의 내 {output} 몫 {b.F.Moved}개 중 {b.F.Bag}개는 남이 꺼내 가방에 들고 있음 — 공용 상자에 맡기기를 기다림"
            : $"{k.key}의 내 {output} 몫 {b.F.Moved}개가 옮겨졌는데 상자·가방에서 아직 보이지 않음 — 게시판이 늦을 수 있어 잠깐 더 봄";
        cand = new AICandidate { kind = "smeltwait", key = $"smeltwait:pickupwait:{x.Station.Index}:{x.Station.Version}", entity = x.Station, tile = k.tile, waitSeconds = sec, progress = true,
            smelt = new Selection { Station = x.Station, Key = k.key, Mode = SmeltOrderWait.Pickup, Output = output, OutputSlot = x.OutputSlot, GoalRevision = x.GoalRevision, GoalKey = x.GoalKey } };
        return true;
    }
    private static string PickWaitStale(SmeltView v, Selection x)
    {
        if (!AIShare.SmeltOrderOn) return "smeltorder.off";   // 고침 1 (review-impl 5절): turned off meanwhile
        var g = AIGoals.Goal; var k = g == null ? null : new Known { key = x.Key, view = v };
        var b = Back(k, x.Output, null, g);
        return b != null && (b.End == SmeltBackEnd.PickupWait || b.End == SmeltBackEnd.Unsure) ? null : "옮긴 멤버가 맡김, 기다림이 끝남, 또는 내 몫이 공용이 됨";
    }
    // 6-2 · 6-3: the pickup steps of the take (source, text) that just ended Done(옮겨짐) — read once (AIPlanner.ShareAfterDone)
    internal static PickPending PickupAfterStep(string source, string goalText)
    {
        var s = S; var p = s.pickPending; s.pickPending = null;
        return p != null && p.Source == source && p.Text == goalText ? p : null;
    }
    // 5-1 herewait (on only): the output of station k holds another member's share while it takes beside the station (Here) — a wait choice
    // (min(10 s, what is left of 30 s)) instead of the clear; 30 s over (or no Here share): false, hereToo true when the clear may move the Here
    // share. The 30 s count from the first wait of that station, result and step; another output or step starts them again.
    private static bool HereWaitFor(World w, Entity p, Known k, Selection x, SmeltView v, int outIdx, out AICandidate cand, out bool hereToo)
    {
        cand = null; hereToo = false;
        if (!AIShare.SmeltOrderOn || v == null || v.OutputN <= 0 || string.IsNullOrEmpty(v.OutputItem)) return false;
        var s = S;
        try
        {
            var a = AIShare.OrderAlloc(k.key, v.OutputItem, v.OutputN, OrderPieces(k.key, v.OutputItem, v), 0);
            if (a.HereNow <= 0) { s.hereKey = null; return false; }
            string key = $"{k.key}|{v.OutputItem}|{x.GoalKey}";
            long ms = NowMs;
            if (s.hereKey != key) { s.hereKey = key; s.hereSince = ms; }
            int sec = SmeltOrderWait.Seconds(s.hereSince, ms);
            if (sec <= 0) { hereToo = true; OrderLogOnce($"herewait over at {k.key} ({v.OutputItem} {a.HereNow} of a member beside): cleared into a chest for it"); return false; }
            var who = new List<string>(); foreach (var r in a.Rows) if (r.State == SmeltLineState.Here && !r.Mine && r.Now > 0 && !who.Contains(r.E.Member)) who.Add(r.E.Member);
            s.why = $"{k.key} 출력의 {v.OutputItem} {a.HereNow}개는 곁에서 꺼내는 {string.Join("·", who)}의 먼저 넣은 몫 — 비우기 전에 기다림";
            cand = new AICandidate { kind = "smeltwait", key = $"smeltwait:herewait:{x.Station.Index}:{x.Station.Version}", entity = x.Station, tile = k.tile, waitSeconds = sec, progress = true,
                smelt = new Selection { Station = x.Station, Key = k.key, Mode = SmeltOrderWait.Here, Output = v.OutputItem, OutputSlot = outIdx, GoalRevision = x.GoalRevision, GoalKey = x.GoalKey } };
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: herewait failed (cleared as before)", e); return false; }
    }
    // the herewait stands while the output still holds that result with a Here share and the 30 s are not over
    private static string HereWaitStale(SmeltView v, Selection x)
    {
        var s = S;
        if (!AIShare.SmeltOrderOn) return "smeltorder.off";   // 고침 1 (review-impl 5절): turned off meanwhile
        if (v == null || v.OutputItem != x.Output || v.OutputN <= 0) return "출력의 그 결과물이 없어짐";
        if (s.hereKey == null || SmeltOrderWait.Seconds(s.hereSince, NowMs) <= 0) return "곁의 주인을 기다린 30초가 지남";
        var a = AIShare.OrderAlloc(x.Key, x.Output, v.OutputN, OrderPieces(x.Key, x.Output, v), 0);
        return a.HereNow > 0 ? null : "곁에서 꺼내던 주인이 떠났거나 다 꺼냄";
    }
    // 4-2: every station in view — an excess of the lines over it (Trimmed, strict terms) and the lines of a result it holds none of
    private static void OrderObserve(Dictionary<string, Seen> live)
    {
        try
        {
            long ms = NowMs;
            foreach (var key in new List<string>(AIShare.Order.Keys))
            {
                int bar = key.LastIndexOf('|'); if (bar <= 0) continue;
                string st = key.Substring(0, bar), output = key.Substring(bar + 1);
                if (!live.TryGetValue(st, out var x)) continue;
                var v = x.view; int outN = v.OutputItem == output ? v.OutputN : 0, pieces = OrderPieces(st, output, v);
                bool flying = AIShare.Registry.InFlightAt(output, st, ms).Count > 0;
                int cut = AIShare.Order.ObserveExcess(st, output, outN, pieces, true, flying, ms);
                if (cut > 0) AIPlayerSpikeMod.Log($"SMELT-ORDER {OrderMe}: {st} {output} trim confirmed {cut} (visible, no in-flight, {SmeltOrderBook.TrimHoldMs / 1000} s; out {outN}, in {pieces}) {AIShare.Order.Line(st, output, AIShare.OrderStateOf)}");
                int gone = AIShare.Order.ObserveEmpty(st, output, true, outN == 0 && pieces == 0 && !(v.TimerLeft > 0f), ms);
                if (gone > 0) AIPlayerSpikeMod.Log($"SMELT-ORDER {OrderMe}: {st} {output} seen with none of it twice — {gone} line(s) trimmed {AIShare.Order.Line(st, output, AIShare.OrderStateOf)}");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: order book observe failed", e); }
    }
    // 4-3: a confirmed put / take / clear into the book (with smeltorder.off too: the shadow); the take's split by the book (deposit part
    // per owner and public), null for a put
    private static SmeltOrderTook OrderConfirmed(Selection x, int units, int received, int mine, SmeltView after, bool hereToo)
    {
        try
        {
            if (x.Mode == "put")
            {
                int results = units / Math.Max(1, x.Recipe.PerOutput);
                AIShare.Order.NotePut(OrderMe, x.Key, x.Recipe.Output, x.Recipe.Input, results, NowMs, x.Recipe.PerOutput);
                AIPlayerSpikeMod.Log($"SMELT-ORDER {OrderMe}: put {x.Recipe.Output} {results} at {x.Key} {AIShare.Order.Line(x.Key, x.Recipe.Output, AIShare.OrderStateOf)}");
                return null;
            }
            if (received <= 0 || string.IsNullOrEmpty(x.Output)) return null;
            int outAfter = after != null && after.OutputItem == x.Output ? after.OutputN : 0;
            var took = AIShare.Order.NoteTake(OrderMe, x.Key, x.Output, received, mine, outAfter + received, OrderPieces(x.Key, x.Output, after), AIShare.OrderStateOf, hereToo, x.Plan);
            AIPlayerSpikeMod.Log($"SMELT-ORDER {OrderMe}: {x.Mode} {x.Output} {received} at {x.Key} — mine {took.Mine}{(took.MineFreed > 0 ? $" (+{took.MineFreed} public)" : "")}{(took.Moved.Count > 0 ? $", moved {string.Join(", ", took.Moved.ConvertAll(m => $"{m.Member} {m.N}"))} → owed" : "")}{(took.Freed > 0 ? $", public {took.Freed}" : "")}{(took.Unknown > 0 ? $", beyond the lines {took.Unknown}" : "")} {AIShare.Order.Line(x.Key, x.Output, AIShare.OrderStateOf)}");
            return took;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: order book note failed", e); return null; }
    }

    // ------------------------------------------------------------------ goal (do=smelt)
    // The result a take at this station is about: the item asked for; without one, what lies in the output, else what the
    // input's material makes, else what this character put there last. Null when nothing.
    private static string TakeOutput(World w, Known k, ObjectID item, out SmeltRecipe r)
    {
        r = null; var v = k.view; string output = null;
        if (item != ObjectID.None) output = item.ToString();
        else if (v != null && v.OutputN > 0) output = v.OutputItem;
        else if (v != null && v.InputN > 0) output = InputRecipe(w, k.id, v)?.Output;
        if (output == null) output = LoadAt(k.key)?.Output;
        if (output != null) r = Recipe(w, k.id, Id(output));
        return output;
    }
    // Something of it to take now or to come (out of view: the last observation's estimate, or this character's record).
    private static bool TakeFits(World w, Known k, ObjectID item)
    {
        string output = TakeOutput(w, k, item, out var r);
        if (output == null) return false;
        var v = k.view;
        if (v == null) return LoadAt(k.key)?.Output == output;
        int outN = v.OutputItem == output ? AISmeltRules.OutputNow(v, r, Now) : (v.OutputN == 0 && r != null ? AISmeltRules.OutputNow(v, r, Now) : 0);
        return outN > 0 || AISmeltRules.Coming(v, r) > 0;
    }

    // Where a smelt step runs when the upper LLM left it out: put — the nearest known station with that recipe; take — the
    // station this character put that result into, else the nearest with it out or coming. Null and why when there is none.
    public static string Resolve(World server, Entity player, string mode, ObjectID item, string where, out string key)
    {
        key = AILifeGoalForm.Text(where);
        var known = KnownStations(server, player);
        if (key != null)
        {
            string k = key;
            var at = known.Find(x => x.key == k);
            if (at == null) return $"{key}: 아는(보이거나 기억한) 자동 가공 시설이 아님{(known.Count == 0 ? " — 아는 시설 없음" : $" — 아는 시설: {string.Join(", ", known.ConvertAll(x => x.key))}")}";
            if (mode == "put" && Recipe(server, at.id, item) == null) return UnsupportedWhy(server, at.id, item) is string un ? $"{key}: {at.id}의 {item}: {un}" : $"{key}: {at.id}에서 {item}을(를) 재료 하나로 가공하는 레시피가 없음(가공 품목: {string.Join(", ", StationRecipes(server, at.id))})";
            if (mode == "take" && item != ObjectID.None && Recipe(server, at.id, item) == null && at.view?.OutputItem != item.ToString()) return $"{key}: {at.id}에서 {item}이(가) 나오지 않음(가공 품목: {string.Join(", ", StationRecipes(server, at.id))})";
            return null;
        }
        Known best = null;
        if (mode == "put")
        {
            // KnownStations: in view nearest first, then remembered nearest first; 검수 작은 것 7: one the button can be
            // pressed at (or cleared first) before a nearer one held by another material, else the nearest with the recipe
            var fits = known.FindAll(x => Recipe(server, x.id, item) != null);
            best = fits.Find(x => PutOpen(server, x, item)) ?? (fits.Count > 0 ? fits[0] : null);
        }
        else
        {
            best = known.Find(x => { var l = LoadAt(x.key); return l != null && (item == ObjectID.None || l.Output == item.ToString()) && TakeFits(server, x, item); })
                ?? known.Find(x => TakeFits(server, x, item));
        }
        if (best == null)
        {
            var kinds = StationKindsFor(server, item);
            AIStepRefusal.AddItems(kinds.ConvertAll(x => x.ToString()));
            string unsup = kinds.Count > 0 ? UnsupportedWhy(server, kinds[0], item) : null;
            if (mode == "put" && unsup != null) return $"{item}: {unsup}";
            return mode == "put" ? $"{item}을(를) 가공하는 아는 시설이 없음{(kinds.Count > 0 ? $" — {string.Join("/", kinds)}을(를) 놓거나 찾아야 함" : "")}"
                : $"꺼낼 {(item == ObjectID.None ? "결과물" : item.ToString())}이(가) 출력에 있거나 가공 중인 아는 시설이 없음(마지막 관측 기준)";
        }
        key = best.key; return null;
    }

    // The button can be pressed for item at this station (or after taking something out first), as last seen; a station
    // never looked into counts as open (go and look).
    private static bool PutOpen(World w, Known k, ObjectID item)
    {
        var v = k.view; var r = Recipe(w, k.id, item);
        if (v == null || r == null) return r != null;
        var use = InputUse(w, k.id, v);
        return AISmeltRules.PutBlock(v, r, use) == null || AISmeltRules.ClearFirst(v, r, use) != null;
    }

    // The planner's check of a smelt step now.
    public static string CheckGoal(World server, Entity player, string mode, ObjectID item, int count, string where)
    {
        if (mode == "put" && !IsSmeltOnly(server, player, item) && StationKindsFor(server, item).Count == 0) return $"{item}은(는) 자동 가공 시설에서 나오는 품목이 아님(craft 또는 gather로)";
        string bad = Resolve(server, player, mode, item, where, out string key);
        if (bad != null) return bad;
        var k = Find(server, player, key);
        if (mode == "put")
        {
            var r = Recipe(server, k.id, item);
            Materials(server, player, k, Id(r.Input), out int bag, out int chests, out string word, out string unseen);
            string shortWhy = AIStockJudge.Short(r.PerOutput, bag, chests) ? $"재료 {r.Input} 부족 — 1개분 {r.PerOutput}개 필요, 가방 {bag}개·{word} {chests}개{(unseen != "" ? $"({unseen})" : "")}({item} {count}개에 {(long)count * r.PerOutput}개 필요) — 먼저 gather하거나 먼 상자에서 take" : null;
            if (k.view != null && k.view.Visible)
            {
                var use = InputUse(server, k.id, k.view);
                string block = AISmeltRules.PutBlock(k.view, r, use);
                if (block != null && AISmeltRules.ClearFirst(k.view, r, use) == null)
                    return AIStepRefusal.ItemWords($"{key}: {block}{(AILifeGoalForm.Text(where) == null ? " (그 레시피가 있는 다른 아는 시설도 지금 넣을 수 없음)" : "")}", k.id.ToString());
            }
            if (shortWhy != null) { AIStepShort.Mark(); return AIStepRefusal.ItemWords(shortWhy, r.Input, k.id.ToString()); }
        }
        else if (k.view != null && k.view.Visible && !TakeFits(server, k, item))
            return AIStepRefusal.ItemWords($"{key}: 출력에 꺼낼 {(item == ObjectID.None ? "결과물" : item.ToString())}이(가) 없고 가공 중인 재료도 없음", k.id.ToString());
        return null;
    }

    // 검수 작은 것 1: the same smelt step (mode, item, resolved where) set again while it was running and not done keeps
    // what it put / took (the answer of a periodic call or smelt_ready may give it again as set, not keep); put and take
    // count in memory, not by the bag, so a fresh count would put the same material again.
    public static void OnGoalSet(World server, Entity player, AIGoal g)
    {
        var s = S; s.why = ""; s.whyNoWay = false; s.whyStationId = "";
        if (Resolve(server, player, g.mode, g.item, g.where, out string key) == null) g.where = key;
        var old = AIGoals.Goal; string k = GoalKey(g);
        bool carry = old != null && old.kind == GoalKind.Smelt && GoalKey(old) == k && s.progressKey == k && !s.completed && (s.putUnits > 0 || s.received > 0);
        var held = s.k1Held.Take(k, g.source);   // 검수 N1: only the same plan's take (a new plan after a stop starts from 0)   // 제작 Celeris K1 검수 B1: the take set again after a step done first
        if (carry) AIPlayerSpikeMod.Log($"SMELT: the same step set again ({k}); its progress is kept: put {s.putUnits}, took {s.received}");
        else if (held != null) { held.CopyTo(ref s.putUnits, ref s.received, s.cleared, s.owedBatches, s.owedItems, ref s.activeStationKey); s.putByStation.Clear(); s.noChestSaid = ""; AIPlayerSpikeMod.Log($"SMELT: the take set again after a step done first ({k}); its progress is kept: put {s.putUnits}, took {s.received}, owed '{AISmeltRules.FormatOwedBatches(s.owedBatches)}'"); }
        else { s.putUnits = s.received = 0; s.activeStationKey = ""; s.putByStation.Clear(); s.cleared.Clear(); s.owedBatches.Clear(); s.owedItems.Clear(); s.noChestSaid = ""; }
        s.unused = null;
        s.progressKey = k; s.completed = false; s.goalRevision = -2;   // -2: the next goal revision takes this progress as it is
        s.empty = null;
    }
    // 제작 Celeris K1 검수 B1: the running smelt goal's progress held before the planner puts it down for a step done first (K1Apply);
    // given back by OnGoalSet when the same GoalKey is set again. false: nothing to hold.
    internal static bool HoldForK1()
    {
        var g = AIGoals.Goal; var s = S;
        if (g == null || g.kind != GoalKind.Smelt) return false;
        Progress(out _, out _);
        string k = GoalKey(g);
        if (s.progressKey != k || s.completed) { s.k1Held.Drop(); return false; }
        var h = new K1TakeHeld { Key = k, Source = g.source ?? "", ActiveStationKey = s.activeStationKey ?? "", PutUnits = s.putUnits, Received = s.received };
        h.OwedBatches.AddRange(s.owedBatches); h.Cleared.AddRange(s.cleared); h.OwedItems.AddRange(s.owedItems);
        bool ok = s.k1Held.Hold(h);
        if (ok) AIPlayerSpikeMod.Log($"SMELT: the take's progress held while a later step is done first ({k}): put {s.putUnits}, took {s.received}");
        return ok;
    }
    internal static void DropK1Held() => S.k1Held.Drop();
    // 제련 겹침 K-1 (design 4-4): the material units the OTHER members put into this station for this result in the last windowSec
    // seconds, from their own put records (SmeltLoad; another member's slot is read on the one main thread, as AIPlanner.StateOf). A
    // record keeps the results put since it began and the last put's time: Expected × PerOutput while its last put is that recent.
    public const long OthersPutWindowSec = 300;
    internal static int OthersPutRecent(string station, string output, long windowSec)
    {
        if (string.IsNullOrEmpty(station) || string.IsNullOrEmpty(output)) return 0;
        long now = Now; int units = 0; var me = AIAgent.Cur;
        foreach (var a in AIAgent.All)
        {
            if (a == null || ReferenceEquals(a, me)) continue;
            if (a.Get<State>(AISlot.Smelt).loads.TryGetValue(station, out var l) && l != null && l.Output == output && l.Expected > 0 && now - l.PutUnix <= windowSec)
                units += l.Expected * Math.Max(1, l.PerOutput);
        }
        return units;
    }
    // 제련 겹침 (design 2-1 (나), 4-3): every member's put record at this station (mine too) — who, result, results put, taken, the
    // last put, material per result, seconds per result — read on the one main thread as OthersPutRecent
    internal static List<(string who, string output, int expected, int taken, long putUnix, int per, float sec)> LoadsAt(string station)
    {
        var res = new List<(string, string, int, int, long, int, float)>();
        if (string.IsNullOrEmpty(station)) return res;
        foreach (var a in AIAgent.All)
            if (a != null && a.Get<State>(AISlot.Smelt).loads.TryGetValue(station, out var l) && l != null)
                res.Add((a.Name, l.Output, l.Expected, l.Taken, l.PutUnix, l.PerOutput, l.Seconds));
        return res;
    }
    // 제련 겹침 안전망 A: an item's craft materials (AISmeltRules.UsedBy's materials, as AfterTake uses them)
    internal static IList<string> CraftMaterialsOf(string item) => CraftMaterials(item);
    // 실행층 정비 ① 커밋 8 (5-7 2): a known station's facts for a received plan's wait — seconds per result, what its input holds
    // now (seconds left, results coming; out of view by its last observation) and its output of that result now
    internal static bool WaitFacts(World server, Entity player, string stationKey, string output, out float perSec, out float left, out int coming, out int outNow)
    {
        perSec = 0f; left = 0f; coming = 0; outNow = 0;
        var k = Find(server, player, stationKey); if (k == null || !Enum.TryParse(output ?? "", out ObjectID id)) return false;
        var r = Recipe(server, k.id, id); if (r == null) return false;
        perSec = r.Seconds;
        if (k.view == null) return true;
        long now = Now;
        left = AISmeltRules.RemainingNow(k.view, r, now);
        coming = k.view.Visible || r.Seconds <= 0f ? AISmeltRules.Coming(k.view, r) : (int)Math.Ceiling(left / r.Seconds);
        outNow = k.view.OutputItem == r.Output || k.view.OutputN == 0 ? AISmeltRules.OutputNow(k.view, r, now) : 0;
        return true;
    }
    // the running smelt take step: the seconds its station still processes and the key of that put batch (station + result + put)
    internal static bool TakeWaitNow(World server, Entity player, out string key, out float left, out string output, out string station, string fallbackScope = null)
    {
        key = null; left = 0f; output = ""; station = null;
        var g = AIGoals.Goal; if (g.kind != GoalKind.Smelt || g.mode != "take") return false;
        var k = Find(server, player, ActiveStationKeyOrGoal(g)); if (k == null || k.view == null) return false;
        var r = Recipe(server, k.id, g.item); if (r == null) return false;
        left = AISmeltRules.RemainingNow(k.view, r, Now); output = r.Output; station = k.key;   // 검수 B2: the station found, also when the step names none
        if (left <= 0f) return false;
        key = AIPlanSmeltWait.TakeKey(k.key, r.Output, LoadAt(k.key)?.PutUnix ?? 0, fallbackScope);
        return true;
    }
    // 실행층 정비 ① 커밋 5 (5-1 · 5-2): a smelt recipe for the plan walk — at the step's station, or (where null) the nearest known
    // station that makes it — with the material in the chests beside that station (in view: the button's; out of view: the
    // remembered opened ones) and what the station holds of it (out + still to come, seconds until all out). null: not smeltable
    internal static PlanSmeltCost PlanSmelt(World server, Entity player, ObjectID output, string where, out int nearChests, out int share, out float left)
    {
        nearChests = 0; share = 0; left = 0f;
        if (output == ObjectID.None || !IsSmeltOnly(server, player, output) && StationKindsFor(server, output).Count == 0) return null;
        string key = AILifeGoalForm.Text(where);
        if (key == null && Resolve(server, player, "put", output, null, out string resolved) == null) key = resolved;
        if (key == null) return null;
        var k = Find(server, player, key); if (k == null) return null;
        var r = Recipe(server, k.id, output); if (r == null) return null;
        Materials(server, player, k, Id(r.Input), out _, out nearChests, out _);
        if (k.view != null) { long now = Now; left = AISmeltRules.RemainingNow(k.view, r, now); share = (k.view.OutputItem == r.Output ? AISmeltRules.OutputNow(k.view, r, now) : 0) + (k.view.Visible || r.Seconds <= 0f ? AISmeltRules.Coming(k.view, r) : (int)Math.Ceiling(left / r.Seconds)); }
        return new PlanSmeltCost { Station = k.key, Input = r.Input, Per = r.PerOutput, Seconds = r.Seconds };
    }
    // 실행층 정비 ① 커밋 7 (5-6): the running smelt step's progress for a dropped step's phrase ("15개분 넣음")
    internal static void StepProgress(out int putUnits, out int received) => Progress(out putUnits, out received);
    private static void Progress(out int putUnits, out int received)
    {
        var s = S;
        if (s.goalRevision != AIGoals.GoalRevision)
        {
            string k = GoalKey(AIGoals.Goal);
            if (s.goalRevision != -2 || s.progressKey != k) { s.putUnits = s.received = 0; s.cleared.Clear(); s.completed = false; s.progressKey = k; s.activeStationKey = ""; s.putByStation.Clear(); s.empty = null; s.owedBatches.Clear(); s.owedItems.Clear(); s.noChestSaid = ""; }
            s.goalRevision = AIGoals.GoalRevision;
        }
        putUnits = s.putUnits; received = s.received;
    }
    // A confirmed put / take / clear of the skill: the record, and the step's progress when the step is still the one
    // chosen for.
    internal static void Confirmed(Selection x, int units, int received, SmeltView after)
    {
        var s = S; long now = Now;
        if (x.Mode == "put")
        {
            if (!s.loads.TryGetValue(x.Key, out var l) || l.Input != x.Recipe.Input || l.Output != x.Recipe.Output)
                s.loads[x.Key] = l = new SmeltLoad { Key = x.Key, Output = x.Recipe.Output, Input = x.Recipe.Input, PerOutput = x.Recipe.PerOutput, Seconds = x.Recipe.Seconds };
            AISmeltRules.NotePut(l, units, now, AISmeltRules.Remaining(after, x.Recipe));
            AIPlayerSpikeMod.Log($"SMELT: put {x.Recipe.Input} {units} into {x.Key} with the recipe button; this character's record {l.Output} {l.Expected}, expected out in {l.ReadyUnix - now}s");
        }
        var took = OrderConfirmed(x, units, received, x.Mine >= 0 ? Math.Min(received, x.Mine) : received, after, x.HereToo);   // 공용 용광로 순서 4-3 (the book: always)
        int mineGot = received, owed = 0; OwedBatchSnap owedBatch = null;
        if (x.Mode != "put")
        {
            AIPlayerSpikeMod.Log($"SMELT: {(x.Mode == "clear" ? "cleared" : "took")} {x.Output} {received} from {x.Key} slot {x.Slot}{(x.Mine >= 0 ? $" (mine {Math.Min(received, x.Mine)}{(x.Mode == "take" ? $", to deposit {Math.Max(0, received - x.Mine)}" : "")})" : "")}");
            // 공용생활 1-3-3 ①: what I took out of a station my put backs counts against that put (Taken, not saved: the record is
            // bounded by what the station still holds, BackedLeft)
            if (s.loads.TryGetValue(x.Key, out var l))
            {
                if (l.Output == x.Output) l.Taken += Math.Max(0, received);
                if (AISmeltRules.LoadOver(after, l)) s.loads.Remove(x.Key);
            }
            // 공용생활 2-2 · I7 (craftscript on): a take beyond my share, and all a clear moved but my own backed share, is owed at once
            if (received > 0 && x.Mine >= 0)
            {
                mineGot = Math.Min(received, x.Mine); owed = received - mineGot;
                // 공용 용광로 순서 #6 (4-3): on — the owners by the book (Away → its reservation, public → the claims); off — DepositOwners as before
                try { if (x.Mode == "take") AIShare.TakeSeen(x.Key); if (owed > 0) owedBatch = AIShare.SmeltOrderOn && took != null ? AIShare.NoteOwedOrder(x.Output, took, x.Key, x.DepChest) : AIShare.NoteOwed(x.Output, owed, x.Key, x.DepChest, x.Mode == "clear"); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: owed note failed", e); }
            }
        }
        AIMemory.MarkDirty();
        if (s.sent != null && s.sent.Key == x.Key) s.sent = null;
        if (AIGoals.Goal.kind == GoalKind.Smelt && (x.GoalRevision == AIGoals.GoalRevision || x.GoalKey != "" && x.GoalKey == GoalKey(AIGoals.Goal)))
        {
            Progress(out _, out _);
            if (!string.IsNullOrEmpty(x.Key)) s.activeStationKey = x.Key;
            if (x.GoalRevision >= 0 && x.GoalRevision == AIGoals.GoalRevision
                && (x.Mode == "put" && units > 0 || x.Mode == "take" && mineGot > 0))
                AIExperience.FacilityOk(AIGoals.Goal, x.Mode, x.Output, x.Key);
            if (x.Mode == "put")
            {
                s.putUnits += units;
                if (!string.IsNullOrEmpty(x.Key) && units > 0)
                    s.putByStation[x.Key] = (s.putByStation.TryGetValue(x.Key, out int prevU) ? prevU : 0) + units;
            }
            else if (x.Mode == "take") s.received += mineGot;
            else if (x.Mode == "clear" && mineGot > 0) s.cleared.Add((x.Output, mineGot));
            // 검수 impl-2 B-6: a clear at a station outside the shared base marks no step owed (no deposit step right after; the
            // ledger keeps it for the base: Set's front, T2, the idle work)
            if (owedBatch != null) { s.owedBatches.Add(owedBatch); if (StepOwedAfter(x)) s.owedItems.Add((x.Output, owed)); }
        }
    }

    // ------------------------------------------------------------------ 공용생활 커밋 6: the take split (design.md 2-2, §11 N-1 · N-5)
    // One take at station k of output: what is mine (this step's need — its count left, or the walk's take of it (B9) — and my
    // later draws in the claim scope), what I may take now / will be able to take here (others' backed shares and earlier
    // claims left out; alone, or nothing of it held by another: the whole output and what is coming, as before) and the split
    // (SplitTake: when mine finishes the step the rest no one backs here goes to a base chest, owed). Only with craftscript on.
    private sealed class TakeShare
    {
        public bool On; public int OutN, Coming, Takeable, ComingMine, NeedLeft = -1, MyNow, MyComing, OthersNow, OthersComing;
        public bool Order; public int HereNow, HereComing, AwayNow, AwayComing;   // 공용 용광로 순서 on: the others' share split by Here / Away
        // 공용 용광로 순서 4-5 (commit 3): what the deposit never reaches — on: only the share of a member taking beside (an Away share may be
        // moved into a chest for it); off: every other's backed share there now, as before
        public int KeepOut => Order ? Math.Min(OthersNow, HereNow) : OthersNow;
        public SmeltAlloc Alloc;   // 고침 1 (중1): the book's read this split used (on only)
        public ShareSplit Split; public string DepChest = "", Note = "";
    }
    private const int DepositRoomAny = 9999, DepositChestAsk = 5;
    // 검수 impl-2 B-6: whether what this take / clear made owed is a finished step's owed (MarkStepOwed → the deposit right after):
    // a take always; a clear only at a station inside the shared base
    private static bool StepOwedAfter(Selection x)
    {
        if (x == null || x.Mode != "clear") return true;
        try { return AISmeltRules.TryStationTile(x.Key, out int sx, out int sy) && AIShare.InSharedBase(sx, sy); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: clear base check failed (no step owed)", e); return false; }
    }
    private static TakeShare TakeShareOf(World w, Entity p, Known k, SmeltView v, SmeltRecipe tr, string output, AIGoal g, int got, int bagRoom, bool split, bool readOnly = false)
    {
        var t = new TakeShare();
        t.OutN = v != null && v.OutputItem == output ? v.OutputN : 0;
        t.Coming = AISmeltRules.Coming(v, tr);
        t.Takeable = t.OutN; t.ComingMine = t.Coming;
        bool counted = g.count > 0;
        int stepLeft = counted ? Math.Max(0, g.count - got) : t.OutN, later = 0;
        bool inPlan = false;
        string gk = GraceKey(k.key, output);
        SmeltComingGrace gr = readOnly ? (S.grace.TryGetValue(gk, out var existingGr) ? existingGr : null) : GraceOf(gk);
        int transit = readOnly ? (gr != null ? gr.PeekTransit(gk, t.Coming, t.OutN, got, NowMs) : 0) : gr.Transit(gk, t.Coming, t.OutN, got, NowMs);
        try
        {
            // 공용 용광로 순서 #4 (4-5): on — the book read now by this look (mine, the others' Here and Away); off — the shares as published (the
            // book's read only logged once per state: '장부라면')
            int othersPub = -1;
            if (AIShare.SmeltOrderOn)
            {
                var oa = AIShare.OrderAlloc(k.key, output, t.OutN, t.Coming, transit);
                t.Order = true; t.MyNow = oa.MineNow; t.MyComing = oa.MineComing; t.OthersNow = oa.OthersNow; t.OthersComing = oa.OthersComing;
                t.HereNow = oa.HereNow; t.HereComing = oa.HereComing; t.AwayNow = oa.AwayNow; t.AwayComing = oa.AwayComing; t.Alloc = oa;
                othersPub = AIShare.OthersPublishedNow(output, k.key);
                if (!readOnly && oa.Any) OrderLogOnce($"take {output} at {k.key}: {oa.Text(OrderMe)}");
            }
            else
            {
                AIShare.BackedAt(output, k.key, out t.MyNow, out t.MyComing, out t.OthersNow, out t.OthersComing);
                if (!readOnly && AIShare.Order.Lines(k.key, output).Count > 0) OrderLogOnce($"take {output} at {k.key}: 장부라면 {AIShare.OrderAlloc(k.key, output, t.OutN, t.Coming, transit).Text(OrderMe)} (smeltorder.off: not used)");
            }
            // impl-5-share-review S1 · K7: a station outside the shared base is no shared place — the others' claims do not limit a
            // take there (only a backed share there still holds) and nothing is deposited from it
            bool inBase = AIShare.InSharedBase(k.tile.x, k.tile.y);
            t.On = t.MyNow + t.MyComing + t.OthersNow + t.OthersComing > 0 || inBase && AIShare.HeldByOthers(output);
            if (t.On)
            {
                var c = inBase ? AIShare.Usable(output) : new ShareCount { UsableNow = t.OutN, UsableWithComing = t.OutN + t.Coming, StockNow = t.OutN };
                // 꺼내기 이른 끝 (fix.md): the backed shares and the board's output here are the last publish's (up to RepublishSeconds old);
                // the station is read now — brought to the look now (SmeltTakeFresh) so a piece that just came out is neither lost nor counted twice
                int outBoard = inBase && AIShare.StockOf(output).StationOut.TryGetValue(k.key, out int ob) ? ob : -1;
                var fm = SmeltTakeFresh.Of(t.OutN, t.Coming, transit, t.MyNow, t.MyComing, t.OthersNow, t.OthersComing, c.UsableNow, c.UsableWithComing, outBoard, AIShare.MyPublishedNow(output, k.key), othersPub);   // 검수 1 G2: the pool left out my published Now (순서 on: the others' published too)
                // 검수 R4: said only when it changes what this take may do (takeable / coming for me against the published numbers), once per state
                int oldTake = AIShareClaims.TakeableMine(t.OutN, t.OthersNow, c.UsableNow, t.MyNow), oldCome = AIShareClaims.ComingMine(t.Coming, c.UsableNow, c.UsableWithComing, t.MyComing, t.OthersComing);
                if (!readOnly && fm.Moved && (oldTake != fm.Takeable || oldCome != fm.ComingMine))
                    LogOnce($"take {output} at {k.key}: shares brought to the look now (output {t.OutN}, input {t.Coming}, in process {transit}; board output {(outBoard < 0 ? "-" : outBoard.ToString())}) — mine now {t.MyNow}→{fm.MyNow} coming {t.MyComing}→{fm.MyComing}, others now {t.OthersNow}→{fm.OthersNow} coming {t.OthersComing}→{fm.OthersComing}, pool now {c.UsableNow}→{fm.UsableNow}; takeable {oldTake}→{fm.Takeable}, coming for me {oldCome}→{fm.ComingMine}");
                t.MyNow = fm.MyNow; t.MyComing = fm.MyComing; t.OthersNow = fm.OthersNow; t.OthersComing = fm.OthersComing;
                t.Takeable = fm.Takeable; t.ComingMine = fm.ComingMine;
                if (t.Takeable < t.OutN || t.ComingMine < t.Coming) t.Note = TakeNote(t, c, output);
            }
            var plan = AIPlanner.Cur.Plan;
            inPlan = plan.Active && plan.Owns(g.source);
            if (!inBase) t.DepChest = null;   // read below: no deposit from a station outside the base
            // §11 N-1 (B9): no count — the walk's take of this step (what is left of it); 검수 impl-2 B-4: only a walk that took it at this
            // very station (k.key) says this step's need; K3 실기 결함 3: a walk that counted nothing here never ends a take with no count,
            // also after something was received (AISmeltRules.WalkTakeNeed: then all I may take, as before)
            if (inPlan && AIShare.WalkNeed(output, k.key, out int walkTake, out later, out bool walkHere))
                t.NeedLeft = AISmeltRules.WalkTakeNeed(counted, true, walkHere, walkTake, later, ref stepLeft);
            else { later = 0; t.NeedLeft = AISmeltRules.WalkTakeNeed(counted, false, false, 0, 0, ref stepLeft); }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: take share failed (as before: the whole output)", e); t.On = false; t.Takeable = t.OutN; t.ComingMine = t.Coming; inPlan = false; later = 0; }
        if (!readOnly) gr.NoteMine(t.ComingMine, transit);
        if (transit > 0) { t.Coming += transit; t.ComingMine += t.On && gr != null ? gr.MineInTransit(transit) : transit; }
        if (!split) return t;
        bool depOk = !readOnly && t.DepChest != null; t.DepChest = "";
        t.Split = AIShareClaims.SplitTake(t.OutN, bagRoom, stepLeft, later, counted, t.Takeable, t.ComingMine, inPlan, depOk ? DepositRoomAny : 0, t.KeepOut);
        if (!readOnly && t.Split.Deposit > 0)
        {
            // the chest (a way to it asked) is kept a few seconds for the same station and result: candidates are built often
            var sc = S; string sig = $"{k.key}|{output}"; long now = Now;
            string chest = sc.depSig == sig && now - sc.depAt <= DepositChestAsk ? sc.depChest : null;
            int depRoom = sc.depRoom;
            if (sc.depSig != sig || now - sc.depAt > DepositChestAsk)
            {
                ShareChestSpot spot = null; depRoom = 0;
                // §11 여러 기지: a chest of the base this station is in (an outpost furnace's: that outpost's chests)
                try { float3 pos = AIBody.Pos(w, p); spot = AIShare.DepositChestForStation(w, p, Id(output), pos.x, pos.z, k.tile.x, k.tile.y); if (spot != null) depRoom = AIShare.DepositRoom(spot, Id(output)); } catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: deposit chest failed", e); spot = null; }
                chest = spot?.Key; sc.depSig = sig; sc.depChest = chest; sc.depAt = now; sc.depRoom = depRoom;
            }
            // 검수 impl-2 L12: the deposit no more than the chest takes as last seen (DepositChestFor never picks one seen with no room)
            if (chest != null && depRoom < t.Split.Deposit) t.Split = AIShareClaims.SplitTake(t.OutN, bagRoom, stepLeft, later, counted, t.Takeable, t.ComingMine, inPlan, depRoom, t.KeepOut);
            if (chest != null) t.DepChest = chest;
            else
            {
                // 2-3: no chest to deposit into — only mine is taken; the rest stays (said once per step)
                var s = S; string said = $"{k.key}|{output}";
                if (s.noChestSaid != said) { s.noChestSaid = said; AIPlanner.AddEventRecord(EventRecord.CraftSmeltShareDepositLeft(k.key, output, t.Split.Deposit, t.Split.Mine, g.source), force: false); }
                t.Split = AIShareClaims.SplitTake(t.OutN, bagRoom, stepLeft, later, counted, t.Takeable, t.ComingMine, inPlan, 0, t.KeepOut);
            }
        }
        return t;
    }
    // the empty / short words of what here is not mine (2-5 emptyNote)
    private static string TakeNote(TakeShare t, ShareCount c, string output)
    {
        var parts = new List<string>();
        if (t.Order)
        {
            // 공용 용광로 순서 #15 (4-5): the members taking beside and those away (theirs to move into a chest only)
            if (t.HereNow + t.HereComing > 0) parts.Add($"곁에서 꺼내는 멤버의 먼저 넣은 몫 {t.HereNow}{(t.HereComing > 0 ? $"(나올 것 {t.HereComing} 더)" : "")}");
            if (t.AwayNow + t.AwayComing > 0) parts.Add($"자리 비운 멤버의 먼저 넣은 몫 {t.AwayNow}{(t.AwayComing > 0 ? $"(나올 것 {t.AwayComing} 더)" : "")} — 공용 상자로 옮기기만 할 수 있음");
        }
        else if (t.OthersNow + t.OthersComing > 0) parts.Add($"남이 넣은 것의 결과 {t.OthersNow}{(t.OthersComing > 0 ? $"(나올 것 {t.OthersComing} 더)" : "")}");
        if (c.OthersClaim > 0) parts.Add($"남의 앞선 계획 몫 {c.OthersClaim}");
        if (c.InFlightOthers > 0) parts.Add($"남이 꺼내는 중 {c.InFlightOthers}");
        return $"이 시설의 {output}은(는) {(parts.Count > 0 ? string.Join(", ", parts) : "남의 몫")} — 내가 꺼낼 수 있는 수 지금 {t.Takeable}·나올 것 {t.ComingMine}" + (c.StockNow > t.OutN ? $"(공용 상자 등 다른 곳 {c.StockNow - t.OutN}개, 내가 쓸 수 있는 수 {c.MineChestNow})" : "");
    }
    // the words of the deposit part of a take candidate
    private static string SplitText(ShareSplit sp, string dep) => sp.Deposit > 0 ? $" 내 몫 {sp.Mine}개는 가방, 나머지 {sp.Deposit}개(남의 계획 몫·남는 것)는 꺼내서 공용 상자 {dep}에 맡김." : "";
    // I2: right before sending — the split again with the slot's real count and the usable count now (the deposit shrinks first);
    // the take's amount set to it. 0: nothing of mine any more (refused).
    // 고침 1 (중1): a clear's deposit part per line as it is sent (on only) — mine (my own share there now) first, the rest by the output's order
    internal static void PlanClear(Selection x, Seen live)
    {
        x.Plan = null;
        if (!AIShare.SmeltOrderOn || x == null || live?.view == null || string.IsNullOrEmpty(x.Output) || live.view.OutputItem != x.Output) return;
        var v = live.view; string gk = GraceKey(x.Key, x.Output);
        int inProc = S.grace.TryGetValue(gk, out var gr) ? gr.InProcess(gk, NowMs) : 0;
        var a = AIShare.OrderAlloc(x.Key, x.Output, v.OutputN, OrderPieces(x.Key, x.Output, v), inProc);
        int mine = Math.Max(0, x.Mine);
        x.Plan = SmeltOrderPlan.Deposit(a, OrderMe, mine, Math.Max(0, x.Amount - mine), x.HereToo);
    }
    internal static int SplitBeforeSend(World w, Entity p, Selection x, Seen live)
    {
        if (x == null || x.Mode != "take" || x.Mine < 0 || live == null) return x?.Amount ?? 0;
        var g = AIGoals.Goal; var k = Find(w, p, x.Key);
        if (k == null) return x.Amount;
        Progress(out _, out int got);   // 꺼내기 이른 끝: the step's real received — a 0 here moved the in-process baseline (SmeltComingGrace) back and forth
        var t = TakeShareOf(w, p, k, live.view, x.Recipe, x.Output, g ?? new AIGoal(), got, 0, false);
        int room = BagRoom(w, p, Unit(Id(x.Output)));
        var again = AIShareClaims.SplitAgain(new ShareSplit { Mine = x.Mine, Deposit = Math.Max(0, x.Amount - x.Mine), Total = x.Amount }, t.OutN, t.Takeable, room, t.KeepOut);
        if (again.Total != x.Amount) AIPlayerSpikeMod.Log($"SMELT: take {x.Output} at {x.Key} split again before sending: {x.Mine}+{x.Amount - x.Mine} → {again.Mine}+{again.Deposit} (output {t.OutN}, mine now {t.Takeable})");
        x.Mine = again.Mine; x.Amount = again.Total;
        x.Plan = AIShare.SmeltOrderOn && t.Alloc != null ? SmeltOrderPlan.Deposit(t.Alloc, OrderMe, again.Mine, again.Deposit, false) : null;   // 고침 1 (중1)
        if (again.Deposit <= 0) x.DepChest = x.DepChest ?? "";
        return again.Total;
    }
    // 공용생활 1-3-3 ①: this character's put records with what is left of them at each station — min(Expected − Taken, out + still
    // to come), from its last observation of the station (SeenFacts); the caller keeps those its plan still takes
    internal static List<(string key, string output, string input, int left, int outNow)> PutBackedNow(World server)
    {
        var res = new List<(string, string, string, int, int)>();
        var s = S; if (s.loads.Count == 0) return res;
        var facts = SeenFacts(server);
        foreach (var l in s.loads.Values) { int left = PutLeft(l, facts, out int outNow); res.Add((l.Key, l.Output, l.Input, left, outNow)); }
        return res;
    }
    private static int PutLeft(SmeltLoad l, List<(SmeltView view, string output, int outNow, int coming, float left, bool stalled, string blocked, bool timerHidden)> facts, out int outNow)
    {
        int coming = 0; outNow = 0;
        foreach (var f in facts) if (f.view.Key == l.Key) { if (f.view.OutputItem == l.Output || f.output == l.Output) outNow = f.view.OutputItem == l.Output || f.view.OutputN == 0 ? f.outNow : 0; if (f.output == l.Output) coming = f.coming; break; }
        // 공용 게시 틈 검수 1 R1: with the piece in process (the D6 gap: the last ore gone, the bar not shown yet) — a publish in the gap
        // keeps my share, and the others' pool does not go empty for those 0.6 s
        string gk = GraceKey(l.Key, l.Output);
        if (S.grace.TryGetValue(gk, out var gr)) coming += gr.InProcess(gk, NowMs);
        return AIShareClaims.BackedLeft(l.Expected, l.Taken, outNow, coming, true);
    }
    // 공용 게시 틈: the same for one station and result (AIShare.BackedAt: my own share there read now, not from my last publish). false
    // when I have no put record of that result there.
    internal static bool PutBackedAt(World server, string key, string output, out int left, out int outNow)
    {
        left = outNow = 0;
        var l = LoadAt(key); if (l == null || l.Output != output) return false;
        left = PutLeft(l, SeenFacts(server, key), out outNow);
        return true;
    }
    // 검수 작은 것 4: the keep-or-store words of what was taken out first in this step (another result in the output, an
    // input leftover), for the step's completion and stall words.
    private static string ClearedNote()
    {
        var s = S; if (s.cleared.Count == 0) return "";
        var sum = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in s.cleared) sum[c.item] = (sum.TryGetValue(c.item, out int n) ? n : 0) + c.n;
        var parts = new List<string>();
        foreach (var kv in sum) parts.Add($"먼저 꺼낸 {kv.Key} {kv.Value}개(가방): {AfterTake(kv.Key, kv.Value)}");
        return "; " + string.Join("; ", parts);
    }

    // The words after a take: kept in the bag for the later plan step that uses it, or (재실기 N7, S6) the facts only — the
    // item and count taken are in the bag and no later step uses them; whether to store it is the upper LLM's.
    public static string AfterTake(string output, int count = 0)
    {
        var rest = AIPlanner.PlanRest().ConvertAll(x => (x.Do, x.Item, x.Mode, x.Text, x.Slot));
        string used = AISmeltRules.UsedBy(output, rest, CraftMaterials);
        bool store = used != null && rest.Exists(x => x.Do == "store" && x.Text == used);
        return AISmeltRules.AfterTakeNote(output, used, store, count);
    }

    // Returns the active execution station key when valid for the current non-named smelt goal, otherwise the goal's resolved station key.
    internal static string ActiveStationKeyOrGoal(AIGoal g)
    {
        if (g == null || g.kind != GoalKind.Smelt) return g?.where ?? "";
        var s = S;
        bool activeMatches = !string.IsNullOrEmpty(s.activeStationKey)
            && (s.goalRevision == AIGoals.GoalRevision || s.goalRevision == -2)
            && s.progressKey == GoalKey(g);
        return !g.whereExplicit && !g.byCode && activeMatches ? s.activeStationKey : (g.where ?? "");
    }

    public static bool GoalDone(World server, Entity player, out string text)
    {
        text = "";
        var g = AIGoals.Goal;
        S.unused = null;
        if (AIBody.Current is SmeltSkill && AIBody.Current.Status == SkillStatus.Running) return false;
        Progress(out int put, out int got);
        string stKey = ActiveStationKeyOrGoal(g);
        // goals.check 대기 5.2 (2026-11-15, K5 t=3097.5: 722.8 ms in this check of a take, no named part): its parts are timed —
        // smelt.view (the known stations and the one in view: EntityQuery, GetComponentData, GetBuffer), smelt.output (the
        // output and its recipe), smelt.share (TakeShareOf), smelt.after (AfterTake, the owed mark, RecordUnused); measuring only
        var viewProf = AIFrameProf.S("smelt.view");
        var k = Find(server, player, stKey);
        viewProf.Dispose();
        if (g.mode == "put")
        {
            var r = k == null ? null : Recipe(server, k.id, g.item);
            if (r == null || !AISmeltRules.PutDone(put, g.count, r.PerOutput)) return false;
            string doneWhere = k.key;
            text = $"넣기 확인 {r.Input} {put}개 = {r.Output} {put / r.PerOutput}개분(목표 {g.count}개분), {doneWhere}; 결과물은 아직 가방에 없음(나중에 smelt take){ClearedNote()}";
            var sp = S; sp.putDoneSource = g.source; sp.putDoneText = g.Text; sp.putDoneStation = doneWhere; sp.putDoneOutput = r.Output; sp.putDoneResults = put / Math.Max(1, r.PerOutput);   // 제련 겹침 G2 (N1: the step's sum, units ÷ PerOutput)
            sp.putDoneByStation.Clear();
            int per = Math.Max(1, r.PerOutput);
            foreach (var kv in sp.putByStation)
                if (kv.Value >= per) sp.putDoneByStation.Add((kv.Key, kv.Value / per));
            var putAfterProf = AIFrameProf.S("smelt.after");
            // 공용 용광로 순서 #8 (꼭2): on — what this put step cleared beyond my share goes to a chest right after it (off: at the next new plan as before)
            if (AIShare.SmeltOrderOn && sp.owedItems.Count > 0)
            {
                try { AIShare.MarkStepOwed(sp.owedItems, k?.key); } catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: put step owed mark failed", e); }
                if (sp.owedBatches.Count > 0) { text += $"; 비운 것 중 내 몫 밖 {AISmeltRules.FormatOwedBatches(sp.owedBatches)}는 공용 상자에 맡김(맡기기 단계 이어서)"; sp.owedRead = new List<OwedBatchSnap>(sp.owedBatches); sp.owedSource = g.source; sp.owedText = g.Text; }
            }
            RecordUnused(g, null, 0);
            putAfterProf.Dispose();
            S.completed = true;
            return true;
        }
        var outputProf = AIFrameProf.S("smelt.output");
        string output = k == null ? (g.item == ObjectID.None ? null : g.item.ToString()) : TakeOutput(server, k, g.item, out _);
        SmeltRecipe tr = null;
        if (k != null && output != null) tr = Recipe(server, k.id, Id(output));
        outputProf.Dispose();
        // 공용생활 (design.md 2-5, §11 N-1 · N-5; 커밋 6): what I may take / will be able to take here (others' shares left out) and
        // the walk's need left (B9) decide the step: Done, NotYet or Empty (nothing here for me, nothing received)
        var shareProf = AIFrameProf.S("smelt.share");
        TakeShare ts = k?.view != null && output != null ? TakeShareOf(server, player, k, k.view, tr, output, g, got, 0, false) : null;
        shareProf.Dispose();
        if (ts != null) { var sf = S; sf.factTake = ts.Takeable; sf.factCome = ts.ComingMine; sf.factKey = GoalKey(g); }
        // 공용 용광로 순서 #9 (6-2): my share was moved out of the station — Done(옮겨짐) with the pickup steps, pickupwait or done-short (행방 모름),
        // before all three branches below (share.empty on / off, TakeDone: ts may be off when the station is empty); off / nothing moved: as before
        var back = OrderBack(k, output, ts, got, g, out string backText);
        if (back == SmeltBackEnd.PickupWait || back == SmeltBackEnd.Unsure) return false;   // 고침 1: not found yet for LostHoldMs is not 행방 모름
        if (back != SmeltBackEnd.AsBefore) text = backText;
        else if (AITestSwitches.ShareEmpty)
        {
            // share.empty on — a take with nothing here for me and nothing received is not done (Empty: dev-3a's R5 decides again, TakeEmptyNow)
            int inOut = k?.view != null && output != null && k.view.OutputItem == output ? k.view.OutputN : 0;
            var end = AISmeltRules.TakeOutcome(got, g.count, ts?.NeedLeft ?? -1, k?.view != null && k.view.Visible, ts?.Takeable ?? inOut, ts?.ComingMine ?? AISmeltRules.Coming(k?.view, tr), ts?.Note ?? "", out text, k?.key ?? stKey, output);
            if (end == TakeEnd.NotYet) return false;
            if (end == TakeEnd.Empty)
            {
                var s = S;
                if (s.empty != text) { s.empty = text; AIPlayerSpikeMod.Log($"SMELT-TAKE-EMPTY {AIAgent.Cur.Name}: {AISmeltRules.TakeEmptyHead} {text}"); }
                text = "";
                return false;
            }
        }
        else if (ts != null && (ts.On || ts.NeedLeft >= 0))
        {
            // share.empty off: the old meaning (nothing for me here and nothing received ends the step too), with what is mine
            var end = AISmeltRules.TakeOutcome(got, g.count, ts.NeedLeft, k.view.Visible, ts.Takeable, ts.ComingMine, ts.Note, out text, k.key, output);
            if (end == TakeEnd.NotYet) return false;
            if (end == TakeEnd.Empty) text = $"{k.key} 출력에 내가 꺼낼 {output}이(가) 없고 더 나올 것도 없음(누가 먼저 꺼냈거나 남의 몫); 이번 단계 가방 확보 0개{(ts.Note == "" ? "" : " — " + ts.Note)}";
        }
        else if (!AISmeltRules.TakeDone(got, g.count, k?.view, output, tr, out text)) return false;
        var afterProf = AIFrameProf.S("smelt.after");
        if (got > 0 && output != null) text += "; " + AfterTake(output, got);
        text += ClearedNote();
        var so = S;
        if (so.owedBatches.Count > 0) text += $"; 꺼낸 것 중 내 몫 밖 {AISmeltRules.FormatOwedBatches(so.owedBatches)}는 공용 상자에 맡김(맡기기 단계 이어서)";
        so.owedRead = so.owedBatches.Count > 0 ? new List<OwedBatchSnap>(so.owedBatches) : null; so.owedSource = g.source; so.owedText = g.Text;
        if (so.owedItems.Count > 0) { try { AIShare.MarkStepOwed(so.owedItems, k?.key); } catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: step owed mark failed", e); } }
        RecordUnused(g, output, got);
        afterProf.Dispose();
        S.completed = true;
        return true;
    }

    // 재실기 N7 (user decision 가): what this finished step took into the bag (its result, what it took out first) that no
    // later plan step uses, kept for the planner: the plan waits for the upper LLM's answer instead of going on by itself.
    private static void RecordUnused(AIGoal g, string output, int got)
    {
        var s = S;
        var taken = new List<(string, int)>();
        if (output != null && got > 0) taken.Add((output, got));
        taken.AddRange(s.cleared);
        var rest = AIPlanner.PlanRestWithEarly().ConvertAll(x => (x.Do, x.Item, x.Mode, x.Text, x.Slot));   // 제작 Celeris K1 (3-7): a result a step done first used is not 'unused'
        s.unused = rest.Count == 0 ? null : AISmeltRules.UnusedTaken(taken, rest, CraftMaterials);
        s.unusedSource = g.source; s.unusedText = g.Text;
    }

    // The planner, when a step ended well (AIPlanner.OnGoalEnded): "CopperBar 16개" when that step (source and text) took
    // results no later step uses, else null. Read once.
    public static string UnusedAfterStep(string source, string goalText)
    {
        var s = S; string u = s.unused;
        s.unused = null;
        return u != null && s.unusedSource == source && s.unusedText == goalText ? u : null;
    }

    // 제련 겹침 G2 (design 4-1, N1): the put step (source and text) that just ended done — its station, result and results' worth put
    // (the step's sum: what its goal confirmed, units ÷ PerOutput). Read once (the planner's OnGoalEnded); false: not that step.
    internal static bool PutDoneAfterStep(string source, string goalText, out string station, out string output, out int results)
    {
        var s = S; station = s.putDoneStation; output = s.putDoneOutput; results = s.putDoneResults;
        bool ok = s.putDoneSource != null && s.putDoneSource == source && s.putDoneText == goalText && results > 0;
        s.putDoneSource = null;
        return ok;
    }

    // 공용생활 (design.md 1-7, 2-2, R6; dev-3a 알림 5): the running smelt take's facts for me — what I may take there now and what
    // will come out there for me (others' shares left out) — as its last check counted them (CraftFacts.SmeltOutput =
    // takeableMine > 0, SmeltBusy = comingMine > 0). false when the running goal is not a smelt take or it was not counted yet.
    public static bool TakeFactsForMe(out int takeableMine, out int comingMine)
    {
        takeableMine = comingMine = 0;
        var g = AIGoals.Goal; var s = S;
        if (g == null || g.kind != GoalKind.Smelt || g.mode != "take" || s.factTake < 0 || s.factKey != GoalKey(g)) return false;
        takeableMine = s.factTake; comingMine = Math.Max(0, s.factCome);
        return true;
    }
    // 공용생활 (design.md 2-2, G1): what the finished step (source and text) moved out beyond my share, owed to a base chest
    // ("CopperBar 4(Claude 3·남는 것 1)"), else null. Read once (the deposit steps themselves are AIShare.DepositSteps).
    public static IReadOnlyList<OwedBatchSnap> OwedAfterStep(string source, string goalText)
    {
        var s = S; var o = s.owedRead;
        s.owedRead = null;
        return o != null && o.Count > 0 && s.owedSource == source && s.owedText == goalText ? o : null;
    }

    // 공용생활 (design.md 1-7, 2-5): the running smelt take ended empty-handed (only with share.empty on): true and its words
    // (dev-3a R5 decides again from here). Not read once: true while the step stays empty.
    public static bool TakeEmptyNow(out string text)
    {
        text = null;
        var g = AIGoals.Goal;
        if (g == null || g.kind != GoalKind.Smelt || g.mode != "take" || !AITestSwitches.ShareEmpty) return false;
        var s = S;
        if (s.empty == null || s.progressKey != GoalKey(g)) return false;
        text = s.empty;
        return true;
    }

    public static string StallNote(World server, Entity player)
    {
        var g = AIGoals.Goal; Progress(out int put, out int got);
        string stKey = ActiveStationKeyOrGoal(g);
        var k = Find(server, player, stKey);
        string state = k?.view == null ? $"{stKey} 상태 모름" : AISmeltRules.StateText(k.view, StateRecipe(server, k, g), LoadAt(k.key), Now);
        return $"자동 가공 {g.mode}: {(string.IsNullOrEmpty(S.why) ? "실행할 선택지 없음" : S.why)}; {state}; 이번 단계 넣음 {put}·꺼냄 {got}{ClearedNote()}";
    }
    // Returns a pending stalled-station fact once for AIPlanner.TickSmelt to emit as an action_replan event.
    public static SmeltStallFact TakeStallReport() { var s = S; var t = s.stallReport; s.stallReport = null; return t; }
    private static SmeltRecipe StateRecipe(World w, Known k, AIGoal g)
    {
        if (k == null) return null;
        if (g != null && g.mode == "put") return Recipe(w, k.id, g.item);
        var inR = InputRecipe(w, k.id, k.view);
        if (inR != null) return inR;
        TakeOutput(w, k, g?.item ?? ObjectID.None, out var r);
        return r;
    }

    // Preparation (AIBrain.WantedItems): the material a put step still lacks in the bag and the chests near the station
    // (gathered, or taken from a farther chest).
    public static bool PutShortage(World server, Entity player, out ObjectID material, out int missing)
    {
        material = ObjectID.None; missing = 0;
        var g = AIGoals.Goal;
        if (g.kind != GoalKind.Smelt || g.mode != "put") return false;
        var k = Find(server, player, ActiveStationKeyOrGoal(g)); var r = k == null ? null : Recipe(server, k.id, g.item);
        if (r == null) return false;
        Progress(out int put, out _);
        material = Id(r.Input);
        Materials(server, player, k, material, out int bag, out int chests, out _);
        missing = (int)Math.Max(0L, (long)g.count * r.PerOutput - put - bag - chests);
        return missing > 0;
    }

    // 검수 작은 것 10: the material of a furnace-only result for a craft's preparation, counted as the put step counts it
    // (the bag and the chests within 10 tiles of the station the note names: in view the button's chests, out of view the
    // remembered ones; no known station: the bag only).
    public static bool PrepMaterial(World server, Entity player, ObjectID item, out ObjectID material, out int per, out int have)
    {
        material = ObjectID.None; per = 1; have = 0;
        var known = KnownStations(server, player).FindAll(x => Recipe(server, x.id, item) != null);
        var kinds = StationKindsFor(server, item);
        var r = known.Count > 0 ? Recipe(server, known[0].id, item) : kinds.Count > 0 ? Recipe(server, kinds[0], item) : null;
        if (r == null) return false;
        material = Id(r.Input); per = r.PerOutput;
        Materials(server, player, known.Count > 0 ? known[0] : null, material, out int bag, out int chests, out _);
        have = (int)Math.Min(int.MaxValue, (long)bag + chests);
        return material != ObjectID.None;
    }

    // Structured preparation entry for a smelt-only material (rendered by AIReportObs.RenderCraftPrepEntry).
    public static CraftPrepEntry PrepEntry(World server, Entity player, ObjectID item, int n, string forWhat)
    {
        var known = KnownStations(server, player).FindAll(x => Recipe(server, x.id, item) != null);
        var kinds = StationKindsFor(server, item);
        var r = known.Count > 0 ? Recipe(server, known[0].id, item) : kinds.Count > 0 ? Recipe(server, kinds[0], item) : null;
        int bag = 0, chests = 0;
        string word = "";
        if (r != null)
            Materials(server, player, known.Count > 0 ? known[0] : null, Id(r.Input), out bag, out chests, out word);
        var kindNames = new List<string>(kinds.Count);
        for (int i = 0; i < kinds.Count; i++) kindNames.Add(kinds[i].ToString());
        var ready = new List<CraftPrepSmeltReadyItem>();
        long now = Now;
        foreach (var k in known)
        {
            if (k.view == null) continue;
            int outN = k.view.OutputItem == item.ToString() || k.view.OutputN == 0 ? AISmeltRules.OutputNow(k.view, Recipe(server, k.id, item), now) : 0;
            if (outN > 0) ready.Add(new CraftPrepSmeltReadyItem(k.key, outN, k.live == null));
        }
        var smeltFact = new CraftPrepSmeltFact(
            hasStation: known.Count > 0,
            stationKey: known.Count > 0 ? known[0].key : "",
            stationInView: known.Count > 0 && known[0].live != null,
            stationKinds: kindNames,
            hasRecipe: r != null,
            inputItem: r != null ? r.Input : "",
            perOutput: r != null ? r.PerOutput : 0,
            seconds: r != null ? r.Seconds : 0f,
            bagCount: bag,
            chestCount: chests,
            chestWord: word,
            readyOutputs: ready);
        return CraftPrepEntry.SmeltOnly(item.ToString(), n, forWhat, smeltFact);
    }

    public static string PrepNote(World server, Entity player, ObjectID item, int n, string forWhat)
        => AIReportObs.RenderCraftPrepEntry(PrepEntry(server, player, item, n, forWhat));

    // ------------------------------------------------------------------ bag helpers
    internal static int BagCount(World w, Entity p, ObjectID id)
    {
        int n = 0;
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++)
            if (AIInventory.Read(w, p, i, out var x) && x.objectID == id && x.variation == 0) n += AIInventory.Quantity(x);
        return n;
    }
    // How many of incoming one slot of e can still take (stack 9999 unless the slot holds one per slot).
    internal static int SlotRoom(World w, Entity e, int slot, ContainedObjectsBuffer incoming)
    {
        var em = w.EntityManager;
        if (!AIInventory.Read(w, e, slot, out var existing) || AIInventory.SlotAllows(w, e, slot, incoming) != null || !em.HasBuffer<InventoryBuffer>(e)) return 0;
        foreach (var inv in em.GetBuffer<InventoryBuffer>(e, true))
        {
            if (slot < inv.startIndex || slot >= inv.startIndex + inv.size || inv.objectsGetLockedInPlace) continue;
            int cap = AIInventory.Info(incoming)?.isStackable == true && !inv.canOnlyContainOneItemPerSlot ? AISmeltRules.OutputCap : 1;
            if (existing.objectID == ObjectID.None) return cap;
            return AIInventory.Identity(existing, incoming) ? math.max(0, cap - AIInventory.Quantity(existing)) : 0;
        }
        return 0;
    }
    internal static int BagRoom(World w, Entity p, ContainedObjectsBuffer x)
    {
        int room = 0;
        for (int i = AIInventory.MainStart(w, p); i < AIInventory.MainEnd(w, p); i++) room += SlotRoom(w, p, i, x);
        return room;
    }
    private static ContainedObjectsBuffer Unit(ObjectID id) => new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = id, amount = 1 } };

    // ------------------------------------------------------------------ the field model's options (AIGoalFeatures)
    public static List<AICandidate> Candidates(World w, Entity p, AIObservation o)
    {
        var res = new List<AICandidate>();
        var g = AIGoals.Goal; var s = S;
        s.why = ""; s.whyEmpty = false; s.whyNoWay = false; s.whyStationId = "";
        Progress(out int put, out int got);
        var known = KnownStations(w, p);
        string startKey = ActiveStationKeyOrGoal(g);
        var triedKeys = new HashSet<string>(StringComparer.Ordinal);
        var k = known.Find(x => x.key == startKey) ?? (!g.whereExplicit && !g.byCode ? FindReachableAlternative(w, p, g, known, put, got, triedKeys) : null);
        if (k == null) { s.why = $"{startKey}: 아는 자동 가공 시설이 아님"; return res; }
        string firstWhy = ""; bool firstWhyEmpty = false, firstWhyNoWay = false; string firstStationId = "";
        while (k != null)
        {
            s.whyStationId = k.id.ToString();
            if (k.live == null)
            {
                var plan = ResolveOffscreenStation(w, p, g, known, put, got, ref k, out int2 st, out string why, out string shortWhy, out bool confirmedShort, triedKeys);
                s.whyStationId = k.id.ToString();
                if (k.live == null)
                {
                    if (confirmedShort) { s.why = shortWhy; return res; }
                    if (plan == null) { s.why = $"{k.key}로 갈 길 없음({why})"; s.whyNoWay = true; return res; }
                    s.activeStationKey = k.key;
                    res.Add(AIApproach.WalkCandidate(st, "자동 가공 시설", true));
                    return res;
                }
            }
            var vis = BuildVisibleCandidates(w, p, g, s, k, ref put, ref got);
            if (vis.Count > 0)
            {
                s.activeStationKey = k.key;
                return vis;
            }
            if (g.whereExplicit || g.byCode) return res;
            if (triedKeys.Count == 0) { firstWhy = s.why; firstWhyEmpty = s.whyEmpty; firstWhyNoWay = s.whyNoWay; firstStationId = s.whyStationId; }
            triedKeys.Add(k.key);
            var alt = FindReachableAlternative(w, p, g, known, put, got, triedKeys);
            if (alt == null)
            {
                s.why = firstWhy; s.whyEmpty = firstWhyEmpty; s.whyNoWay = firstWhyNoWay; s.whyStationId = firstStationId;
                return res;
            }
            s.why = ""; s.whyEmpty = false; s.whyNoWay = false;
            k = alt;
        }
        return res;
    }

    private static List<AICandidate> BuildVisibleCandidates(World w, Entity p, AIGoal g, State s, Known k, ref int put, ref int got)
    {
        var res = new List<AICandidate>();
        var v = k.live.view;
        var em = w.EntityManager;
        int outIdx = em.GetComponentData<CraftingCD>(k.live.entity).outputSlotIndex;
        var x = new Selection { Station = k.live.entity, Key = k.key, Mode = g.mode, OutputSlot = outIdx, GoalRevision = AIGoals.GoalRevision, GoalKey = GoalKey(g) };
        if (!AIInventory.Read(w, x.Station, 0, out x.BeforeInput) || !AIInventory.Read(w, x.Station, outIdx, out x.BeforeOutput)) { s.why = "시설 칸을 읽지 못함"; return res; }
        // 검수 작은 것 2: a press / move sent here and not yet seen (its skill was cut, or its check missed): the observation
        // decides it now; until it shows or SentWindow passes nothing more is pressed or moved
        if (TryReadSentConfirm(w, p, k, out var sent, out int seen, out long ago))
        {
            if (seen > 0)
            {
                AIPlayerSpikeMod.Log($"SMELT: the {sent.Mode} sent {ago}s ago at {k.key} is seen now: {seen}/{sent.Want}");
                Confirmed(new Selection { Station = x.Station, Key = k.key, Mode = sent.Mode, Recipe = sent.Recipe, Output = sent.Output, GoalRevision = -1, GoalKey = sent.GoalKey, Mine = sent.Mine, DepChest = sent.DepChest, HereToo = sent.HereToo, Plan = sent.Plan }, sent.Mode == "put" ? seen : 0, sent.Mode == "put" ? 0 : seen, v);
                Progress(out put, out got);
            }
            else if (ago > AISmeltRules.SentWindow) { s.sent = null; AIPlayerSpikeMod.Log($"SMELT: the {sent.Mode} sent {ago}s ago at {k.key} was never seen; given up (not counted)"); }
            if (s.sent != null)
            {
                s.why = $"{k.key}에 보낸 {(sent.Mode == "put" ? "레시피 버튼" : "꺼내기")} 요청이 아직 확인되지 않음";
                res.Add(new AICandidate { kind = "smeltwait", key = $"smeltwait:confirm:{x.Station.Index}:{x.Station.Version}", entity = x.Station, tile = k.tile, waitSeconds = 2, progress = true,
                    smelt = new Selection { Station = x.Station, Key = k.key, Mode = "confirm", OutputSlot = outIdx, GoalRevision = x.GoalRevision, GoalKey = x.GoalKey } });
                return res;
            }
        }
        if (g.mode == "put")
        {
            var r = Recipe(w, k.id, g.item);
            if (r == null) { s.why = $"{k.id}에 {g.item} 한 재료 레시피 없음"; return res; }
            var use = InputUse(w, k.id, v);
            string block = AISmeltRules.PutBlock(v, r, use);
            if (block != null)
            {
                s.why = block; LogOnce($"put {g.item} at {k.key}: no press — {block}");
                string clear = AISmeltRules.ClearFirst(v, r, use);
                // 공용 용광로 순서 #7 (5-1): the output is another member's share while it takes beside the station — wait (30 s at most), then clear
                bool hereToo = false;
                if (clear == "output" && HereWaitFor(w, p, k, x, v, outIdx, out var hw, out hereToo)) { res.Add(hw); return res; }
                var c = clear == "input" ? ClearCandidate(w, p, k, x, 0, "입력 칸", "가공되지 않는 나머지라 버튼을 누르기 전에 빼 둠")
                    : clear == "output" ? ClearCandidate(w, p, k, x, outIdx, "출력 칸", "다른 결과물이 가공을 막고, 버튼을 누르면 바닥에 떨어짐", hereToo)
                    : null;
                if (c != null) res.Add(c);
                return res;
            }
            int idx = RecipeIndex(w, x.Station, g.item);
            if (idx < 0) { s.why = $"{k.key}의 레시피 목록에서 {g.item}을(를) 찾지 못함(버튼 번호 없음)"; return res; }
            var mat = Id(r.Input);
            Materials(w, p, k, mat, out int bag, out int chests, out _);
            long left = (long)g.count * r.PerOutput - put;
            int room = SlotRoom(w, x.Station, 0, Unit(mat));
            // 공용생활 M4 (1-8, 커밋 7): the button draws no more than I may use — the bag less what is owed to others, the near chests
            // outside the shares, what I may use of the shared ones
            long avail = PutAvailable(k, r.Input, bag, chests, (int)Math.Min(int.MaxValue, Math.Max(r.PerOutput, Math.Min(left, (long)AISmeltRules.PressResultsMax * r.PerOutput))), out string shareShort);
            int n = AISmeltRules.PutResults(left, avail, room, AISmeltRules.OutputRoom(v, r), r.PerOutput);
            if (n <= 0 && shareShort != null && avail < r.PerOutput) { s.why = shareShort; return res; }
            if (n <= 0)
            {
                s.why = AIStockJudge.Short(r.PerOutput, bag, chests)
                    ? $"재료 {r.Input} 부족 — 1개분 {r.PerOutput}개 필요, 가방 {bag}개·{AIStockScope.NearSmeltLabel} {chests}개(넣음 {put}/{(long)g.count * r.PerOutput}개)"
                    : $"넣을 수 있는 양 0(입력 칸 자리 {room}, 출력 자리 {AISmeltRules.OutputRoom(v, r)}개분)";
                return res;
            }
            // 검수 impl-2 B-2: the button draws the bag first — with another's share in my bag, press only what the bag's free part
            // makes; none: deposit first (the mark AIShare.DepositFirstWanted)
            n = DepositFirstCap(r, bag, n, out string depFirst);
            if (n <= 0) { s.why = depFirst; return res; }
            x.Recipe = r; x.Output = r.Output; x.RecipeIndex = idx; x.Presses = AISmeltRules.Presses(n); x.Amount = n * r.PerOutput;
            var after = v.Copy(); after.InputItem = r.Input; after.InputN += x.Amount;
            res.Add(new AICandidate { kind = "smelt", actionMode = "put", key = $"smelt:put:{x.Station.Index}:{x.Station.Version}:{idx}:{n}", entity = x.Station, tile = k.tile, itemId = mat, itemCount = x.Amount, progress = true, smelt = x });
            return res;
        }
        // take (shared: whoever put the material)
        string output = TakeOutput(w, k, g.item, out var tr);
        if (output == null) { s.why = "출력에 꺼낼 결과물이 없고 가공 중인 재료도 없음"; return res; }
        x.Recipe = tr; x.Output = output; x.Slot = outIdx;
        // 검수 작은 것 2: a take with a count never takes more than the count (the step is done; GoalDone ends it)
        if (g.count > 0 && got >= g.count) { s.why = $"꺼내기 {got}/{g.count}개 확보 — 더 꺼내지 않음"; return res; }
        int bagRoom = BagRoom(w, p, Unit(Id(output)));
        // 공용생활 2-2 (커밋 6): my share to the bag, the rest no one backs here to a base chest when that finishes the step
        var ts = TakeShareOf(w, p, k, v, tr, output, g, got, bagRoom, true);
        if (ts != null) { s.factTake = ts.Takeable; s.factCome = ts.ComingMine; s.factKey = GoalKey(g); }
        // 공용 용광로 순서 6-2: my share moved out and still in another's bag — wait for its deposit (30 s at most; on only)
        if (PickWaitFor(k, x, output, ts, g, out var pkw)) { res.Add(pkw); return res; }
        int amount = ts != null ? ts.Split.Total : AISmeltRules.TakeAmount(v, output, g.count > 0 ? g.count - got : 0, bagRoom);
        if (amount > 0)
        {
            x.Amount = amount;
            if (ts != null) { x.Mine = ts.Split.Mine; x.DepChest = ts.DepChest; x.OthersBacked = ts.OthersNow; }
            res.Add(new AICandidate { kind = "smelt", actionMode = "take", key = $"smelt:take:{x.Station.Index}:{x.Station.Version}:{amount}", entity = x.Station, tile = k.tile, itemId = Id(output), itemCount = amount, progress = true, smelt = x });
        }
        else
        {
            // 검수 중-1: the bag's words only when something here is mine; nothing mine → the empty take's share note (AISmeltRules.TakeNoRowWhy)
            string noRow = AISmeltRules.TakeNoRowWhy(output, v.OutputItem == output && v.OutputN > 0, bagRoom, ts != null && ts.On, ts?.OutN ?? 0, ts?.Takeable ?? 0, ts?.Note ?? "", out bool emptyWhy);
            if (noRow != null) { s.why = noRow; s.whyEmpty = emptyWhy; }
        }
        int coming = ts != null ? Math.Max(AISmeltRules.Coming(v, tr), ts.Coming) : AISmeltRules.Coming(v, tr);   // 실기 1판 D6: with the piece in process
        int outHere = v.OutputItem == output ? v.OutputN : 0;
        // R6: a wait only for what will come out for me (others' backed coming is not mine to wait for)
        int comingForMe = ts != null ? ts.ComingMine : coming, outForMe = ts != null ? ts.Takeable : outHere;
        if (coming > 0 && v.OutputN > 0 && v.OutputItem != output)
        {
            // another result in the output blocks what is coming: take it out first (shared)
            var cx = new Selection { Station = x.Station, Key = x.Key, OutputSlot = outIdx, GoalRevision = x.GoalRevision, GoalKey = x.GoalKey, BeforeInput = x.BeforeInput, BeforeOutput = x.BeforeOutput };
            // 공용 용광로 순서 #7b (5-1, 중1): that result is another member's share while it takes beside — wait (30 s at most), then clear
            if (HereWaitFor(w, p, k, cx, v, outIdx, out var hw, out bool hereToo)) res.Add(hw);
            else { var c = ClearCandidate(w, p, k, cx, outIdx, "출력 칸", $"다른 결과물이 {output} 가공을 막음", hereToo); if (c != null) res.Add(c); }
        }
        else if (comingForMe > 0 && (g.count <= 0 || got + outForMe < g.count))
        {
            float left = AISmeltRules.Remaining(v, tr);
            int sec = AISmeltRules.WaitSeconds(left, tr.Seconds);
            // 검수 고칠 것 2: material in the input and nothing moving for one piece's time and a margin: the wait stays
            // offered but is not the step's progress (so the step stalls with the reason), and the upper LLM is told once
            long now = Now, still = AISmeltRules.StillFor(WatchOf(k.key), v, tr, now);
            if (AISmeltRules.Stalled(WatchOf(k.key), v, tr, now))
            {
                var stallFact = SmeltStallFact.From(v, tr, still);
                string stall = AISmeltRules.StallText(stallFact);
                s.why = s.why == "" ? stall : s.why + "; " + stall;
                if (s.stallSaid.Add(k.key)) { s.stallReport = stallFact; AIPlayerSpikeMod.Log($"SMELT: take {output} at {k.key}: no progress for {still}s — {stall}"); }
                res.Add(new AICandidate { kind = "smeltwait", key = $"smeltwait:{x.Station.Index}:{x.Station.Version}", entity = x.Station, tile = k.tile, waitSeconds = sec, progress = false, smelt = x });
            }
            else
            {
                if (s.stallSaid.Remove(k.key)) { s.stallReport = null; AIPlayerSpikeMod.Log($"SMELT: {k.key} is getting on again"); }
                res.Add(new AICandidate { kind = "smeltwait", key = $"smeltwait:{x.Station.Index}:{x.Station.Version}", entity = x.Station, tile = k.tile, waitSeconds = sec, progress = true, smelt = x });
            }
        }
        if (res.Count == 0 && s.why == "") s.why = $"출력에 {output} 없음";
        return res;
    }
    // A sent press / move as observed now (검수 작은 것 2): put — the material moved in (input, output growth, or the bag
    // and nearby chests' decrease), take — the bag's increase; at most what was sent.
    private static int SentSeen(World w, Entity p, Known k, Sent x)
    {
        var v = k.live?.view; if (v == null) return 0;
        if (x.Mode == "put")
        {
            if (x.Recipe == null) return 0;
            Materials(w, p, k, Id(x.Recipe.Input), out int bag, out int chests, out _);
            return AISmeltRules.PutObserved(x.Want, x.Recipe.PerOutput, x.InBefore, x.OutBefore, x.SourceBefore,
                v.InputItem == x.Recipe.Input ? v.InputN : 0, v.OutputItem == x.Recipe.Output ? v.OutputN : 0, bag + chests);
        }
        return Math.Max(0, Math.Min(x.Want, BagCount(w, p, Id(x.Output)) - x.BagBefore));
    }
    internal static void NoteSent(Sent x) { x.Unix = Now; S.sent = x; }
    internal static void ClearSent(string key) { var s = S; if (s.sent != null && s.sent.Key == key) s.sent = null; }
    // 공용생활 M4 (1-8, 커밋 7): the units of a press's material I may use at station k (AIShare.PressAvailable; craftscript on)
    private static long PutAvailable(Known k, string input, int bag, int chests, int needUnits, out string why)
    {
        why = null;
        if (k == null) return (long)bag + chests;
        try { return AIShare.PressAvailable(input, k.tile.x, k.tile.y, bag, chests, needUnits, out why); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: share press check failed (pressed as before)", e); return (long)bag + chests; }
    }
    // 검수 impl-2 B-2: of n results to press, what the bag's free part makes when another's share I carry would be reached (the
    // button draws the bag first); 0 with why: deposit first. craftscript off or any error: n.
    private static int DepositFirstCap(SmeltRecipe r, int bag, int n, out string why)
    {
        why = null;
        int m = DepositFirstCapReadOnly(r, bag, n);
        if (m >= n) return n;
        try
        {
            int owed = AIShare.OwedCount(r.Input);
            if (m > 0) { LogOnce($"put {r.Input}: {m} of {n} pressed — the bag's free part only ({bag} less {owed} owed to others; the button draws the bag first)"); return m; }
            why = $"공용: 가방의 {r.Input} {bag}개 중 {owed}개는 남의 몫(맡길 것) — 레시피 버튼이 가방부터 써서 남의 몫을 쓰게 되니 공용 상자에 먼저 맡긴 뒤 넣음";
            AIShare.DepositFirst(r.Input, why);
            return 0;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: deposit-first check failed (pressed as before)", e); return n; }
    }
    // the same before each press (SmeltSkill): null when want units may be pressed, else why not
    internal static string StationKeyShape(string key) { int at = (key ?? "").IndexOf('@'); return at > 0 ? key.Substring(0, at) + "@#,#" : (key ?? ""); }
    [ThreadStatic] internal static string LastFailShape;
    internal static string PressShareShort(World w, Entity p, Selection x, int want)
    {
        LastFailShape = null;
        if (x?.Recipe == null) return null;
        var k = Find(w, p, x.Key); if (k == null) return null;
        Materials(w, p, k, Id(x.Recipe.Input), out int bag, out int chests, out _);
        try { if (AIShare.MustDepositBeforeUse(x.Recipe.Input, want, bag)) return SetFailShape($"공용: 가방의 {x.Recipe.Input} {bag}개 중 남의 몫 {AIShare.OwedCount(x.Recipe.Input)}개 — 이번 누름 {want}개가 그것을 쓰게 되니 맡긴 뒤 넣음", $"공용: 가방의 {x.Recipe.Input} #개 중 남의 몫 #개 — 이번 누름 #개가 그것을 쓰게 되니 맡긴 뒤 넣음"); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: deposit-first press check failed (pressed as before)", e); }
        long avail = PutAvailable(k, x.Recipe.Input, bag, chests, want, out string why);
        return avail >= want ? null : why ?? SetFailShape($"재료 {x.Recipe.Input}이(가) 내가 쓸 수 있는 수로 {want}개보다 적음", $"재료 {x.Recipe.Input}이(가) 내가 쓸 수 있는 수로 #개보다 적음");
    }
    private static string SetFailShape(string text, string shape) { LastFailShape = shape; return text; }
    // the material the recipe button can take for this station now: the bag and the chests within 10 tiles of it
    internal static int SourceCount(World w, Entity p, Seen live, ObjectID id)
    {
        Materials(w, p, live == null ? null : new Known { key = live.view.Key, id = live.id, tile = live.tile, live = live, view = live.view }, id, out int bag, out int chests, out _);
        return bag + chests;
    }
    // Take a station slot's whole stack (or what the bag takes) into the bag: another result in the output, an input
    // leftover that makes nothing. Null (with why) when the bag has no room.
    private static AICandidate ClearCandidate(World w, Entity p, Known k, Selection x, int slot, string slotWord, string why, bool hereToo = false)
    {
        if (!AIInventory.Read(w, x.Station, slot, out var it) || it.objectID == ObjectID.None) return null;
        int room = BagRoom(w, p, it);
        if (room <= 0) { S.why += $"; 가방에 {it.objectID}을(를) 받을 자리 없음 — 버튼은 누르지 않음(누르면 바닥에 떨어짐)"; return null; }
        x.Mode = "clear"; x.Slot = slot; x.Output = it.objectID.ToString(); x.Amount = Math.Min(AIInventory.Quantity(it), room); x.Recipe = null; x.HereToo = hereToo;
        // 공용생활 I7 (커밋 6): what a clear moves out is owed (others' backed share there first), but my own backed share of it is mine
        x.Mine = -1;
        try { AIShare.BackedAt(x.Output, k.key, out int myNow, out _, out _, out _); x.Mine = Math.Max(0, myNow); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: clear share read failed (nothing owed)", e); x.Mine = -1; }
        return new AICandidate { kind = "smelt", actionMode = "clear", key = $"smelt:clear:{x.Station.Index}:{x.Station.Version}:{slot}:{x.Amount}", entity = x.Station, tile = k.tile, itemId = it.objectID, itemCount = x.Amount, progress = true, smelt = x };
    }

    public static string Stale(World w, Entity p, AICandidate c)
    {
        LastFailShape = null;
        var x = c.smelt; if (x == null) return "자동 가공 선택 payload 없음";
        string gate = AIInventory.Gate(w, p); if (gate != null) return gate;
        var live = InView(w, p).Find(v => v.entity == x.Station);
        if (live == null) return "선택한 시설이 현재 관측 밖이거나 사라짐";
        if (live.view.Key != x.Key) return "선택한 시설의 종류/위치가 바뀜";
        if (c.kind == "smeltwait" && x.Mode == SmeltOrderWait.Here) return HereWaitStale(live.view, x);
        if (c.kind == "smeltwait" && x.Mode == SmeltOrderWait.Pickup) return PickWaitStale(live.view, x);
        if (c.kind == "smeltwait") return x.Mode == "confirm" ? null : AISmeltRules.Coming(live.view, x.Recipe) > 0 || GraceOf(GraceKey(x.Key, x.Output)).Holding(GraceKey(x.Key, x.Output), NowMs) ? null : "더 나올 결과물이 없음";
        var sentNow = S.sent;
        if (sentNow != null && sentNow.Key == x.Key && Now - sentNow.Unix <= AISmeltRules.SentWindow)
            return SetFailShape($"{x.Key}에 보낸 {sentNow.Mode} 요청이 아직 확인되지 않음(다시 보내지 않음)", $"{StationKeyShape(x.Key)}에 보낸 {sentNow.Mode} 요청이 아직 확인되지 않음(다시 보내지 않음)");
        if (!AIInventory.Read(w, x.Station, 0, out var a) || !AIInventory.Read(w, x.Station, x.OutputSlot, out var b)) return "시설 칸을 읽지 못함";
        if (x.Mode == "put")
        {
            if (a.objectID != ObjectID.None && a.objectID.ToString() != x.Recipe.Input) return "선택 뒤 시설 입력 칸에 다른 재료가 들어옴(버튼을 누르면 바닥에 떨어짐)";
            if (b.objectID != ObjectID.None && b.objectID.ToString() != x.Recipe.Output) return "선택 뒤 시설 출력 칸에 다른 결과물이 들어옴(버튼을 누르면 바닥에 떨어짐)";
            var k = Find(w, p, x.Key);
            Materials(w, p, k, Id(x.Recipe.Input), out int bag, out int chests, out _);
            if ((long)bag + chests < x.Recipe.PerOutput) return SetFailShape($"재료 {x.Recipe.Input}이(가) 1개분({x.Recipe.PerOutput}개)보다 적어짐", $"재료 {x.Recipe.Input}이(가) #개분(#개)보다 적어짐");
            return null;
        }
        var s = x.Slot == 0 ? a : b;
        bool resplit = x.Mode == "take" && x.Mine >= 0;
        if (s.objectID.ToString() != x.Output || s.amount <= 0 || !resplit && s.amount < x.Amount) return "선택 뒤 시설 칸의 물건이 줄거나 바뀜";
        if (resplit) return BagRoom(w, p, s) <= 0 ? "가방에 받을 자리가 없음" : null;
        return BagRoom(w, p, s) < x.Amount ? "가방에 받을 자리가 줄어듦" : null;
    }
    public static AISkill Make(AICandidate c)
        => c.kind == "smeltwait" ? (AISkill)new WaitSkill(c.waitSeconds) { Key = c.key, WorkKey = FailureWorkKeyFact.Named(c.key, c.smelt?.Mode == SmeltOrderWait.Pickup ? "smeltwait:pickupwait:#:#" : c.smelt?.Mode == SmeltOrderWait.Here ? "smeltwait:herewait:#:#" : c.smelt?.Mode == "confirm" ? "smeltwait:confirm:#:#" : "smeltwait:#:#") }
        : new SmeltSkill(c.smelt, c.key);

    // ------------------------------------------------------------------ reports
    // Returns structured smelt_ready events for loads whose expected end has passed, marking each completed batch alerted once.
    public static List<SmeltAlertEvent> TakeReadyEvents() => TakeReadyEvents(null, null, null, null);
    internal static List<SmeltAlertEvent> TakeReadyEvents(Func<SmeltLoad, long> readyAt, Func<SmeltLoad, (bool known, float waitSec)> backWait, Func<SmeltLoad, bool> isOwned, Func<SmeltLoad, bool> skip)
    {
        var g = AIGoals.Goal; long now = Now;
        string busy = g.kind == GoalKind.Smelt ? ActiveStationKeyOrGoal(g) : AIPlanner.FirstTakeStation();
        List<SmeltLoad> ready, markAlerted;
        if (isOwned != null)
        {
            ready = AISmeltRules.ReadyNowOwned(S.loads.Values, now, busy, readyAt, isOwned, skip, out markAlerted);
        }
        else
        {
            ready = readyAt == null && skip == null ? AISmeltRules.ReadyNow(S.loads.Values, now, busy) : AISmeltRules.ReadyNow(S.loads.Values, now, busy, readyAt, skip);
            markAlerted = ready;
        }
        if (ready.Count == 0) return new List<SmeltAlertEvent>();
        foreach (var l in markAlerted) l.Alerted = true;
        AIMemory.MarkDirty();
        var events = new List<SmeltAlertEvent>(ready.Count);
        foreach (var l in ready)
        {
            (bool known, float waitSec) bw = backWait != null ? backWait(l) : (false, 0f);
            OrderReadyCounts(l.Key, l.Output, out int left, out int moved);
            events.Add(new SmeltAlertEvent { Unix = now, AlertedAtUnix = now, StationKey = l.Key ?? "", Output = l.Output ?? "", Expected = l.Expected, PutUnix = l.PutUnix, BackKnown = bw.known, BackWaitSec = bw.waitSec, OrderLeft = left, OrderMoved = moved });
        }
        return events;
    }

    // ------------------------------------------------------------------ /ai smelt (test)
    public static void Command(World server, Entity player, string[] parts)
    {
        var known = KnownStations(server, player);
        var stations = CaptureStations(server, known, Now);
        var canDo = CaptureCanDo(server, player, known);
        var world = new ReportWorldFacts
        {
            Smelt = new SmeltStateFacts
            {
                CanDo = canDo,
                Stations = stations,
            },
        };
        string txt = $"{AIAgent.Cur.Name} 자동 가공 · 시설 {AIReportWorld.SmeltStationsJson(world, null, t => t)} · 레시피 {AIReportWorld.SmeltCanDoJson(world, t => t)}";
        AIPlayerSpikeMod.Log("SMELT: " + txt);
        AIPlayerSpikeMod.Reply(txt.Length > 900 ? txt.Substring(0, 900) + "…" : txt);
    }
}

// Put: the game's recipe button, one press after another (x10 first, then x1), each confirmed by the input's increase
// before the next; take / clear: one normal UI move station slot -> bag, confirmed by the bag. Never re-sent.
public class SmeltSkill : AISkill
{
    private readonly AISmelt.Selection _x;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private bool _sent;
    private int _press, _putTotal;
    private int _beforeBag, _beforeIn, _beforeOut, _beforeSource;
    private float _sentAt;
    public const float ConfirmWait = 6f;
    public SmeltSkill(AISmelt.Selection x, string key = null)
    {
        _x = x; Name = x?.Mode == "take" ? "가공 결과 꺼내기" : x?.Mode == "clear" ? "시설 칸 비우기" : "가공 재료 넣기(레시피 버튼)";
        string raw = string.IsNullOrEmpty(key) ? "smelt:" + x?.Mode : key;
        SetWorkKey(raw, FailureWorkKeyFact.Named(raw, string.IsNullOrEmpty(key) ? raw : x?.Mode == "take" ? "smelt:take:#:#:#" : x?.Mode == "put" || x?.Mode == "clear" ? $"smelt:{x.Mode}:#:#:#:#" : "smelt:" + x?.Mode));
    }
    public override bool Start(World server, Entity player, float now)
    {
        if (_x == null) { Status = SkillStatus.Failed; Reason = "자동 가공 선택 payload 없음"; return false; }
        float3 pos = server.EntityManager.GetComponentData<LocalTransform>(_x.Station).Position;
        if (math.distance(AIBody.Pos(server, player).xz, pos.xz) > AIBase.ChestReach) _walk.Start(server, player, AIBody.TileOf(pos), AIBase.ChestReach - 0.4f, now);
        Facts.Add(_x.Mode == "put"
            ? $"{_x.Key} put {_x.Recipe.Input} {_x.Amount}: 레시피 버튼 {_x.Presses.Length}번(x10 {Array.FindAll(_x.Presses, n => n == AISmeltRules.Mod1).Length}·x1 {Array.FindAll(_x.Presses, n => n == 1).Length}); 결과는 입력 칸 관측으로 확인"
            : $"{_x.Key} {_x.Mode} {_x.Output} {_x.Amount}; 결과는 가방 관측으로 확인");
        return true;
    }
    private BodyInput Done(World w, Entity p, int units, int received, AISmelt.Seen live, string note)
    {
        AISmelt.Confirmed(_x, units, received, live.view);
        if (_x.Mode == "put" && units > 0) AIBase.NoteButtonChests(w, p, _x.Station);   // 사실 수정: the button may have used nearby chests
        Facts.Add(note);
        return Finish(SkillStatus.Done, note);
    }
    // 검수 작은 것 2: the expected amount of this press against what is observed (AISmeltRules.PutObserved): the input's
    // increase, or the material gone from the bag and the nearby chests when someone emptied the output meanwhile
    private int Added(World w, Entity p, AISmelt.Seen live, int want)
        => AISmeltRules.PutObserved(want, _x.Recipe.PerOutput, _beforeIn, _beforeOut, _beforeSource,
            live.view.InputItem == _x.Recipe.Input ? live.view.InputN : 0, live.view.OutputItem == _x.Recipe.Output ? live.view.OutputN : 0,
            AISmelt.SourceCount(w, p, live, Enum.TryParse(_x.Recipe.Input, out ObjectID mid) ? mid : ObjectID.None));
    public override BodyInput Tick(World w, Entity p, float now)
    {
        var em = w.EntityManager;
        if (!em.Exists(_x.Station)) return Finish(SkillStatus.Failed, "선택한 시설이 사라짐");
        float3 cp = em.GetComponentData<LocalTransform>(_x.Station).Position;
        if (_walk.Active)
        {
            var status = _walk.Step(w, p, now, out var walkIn, arriveNow: math.distance(AIBody.Pos(w, p).xz, cp.xz) <= AIBase.ChestReach, holdSlot: -1);
            if (status == WalkStatus.Failed) return FinishWalkFail(_walk, "선택한 시설로 가지 못함: ");
            if (status == WalkStatus.Arrived) _walk.Stop();
            else return walkIn;
        }
        var live = AISmelt.InView(w, p).Find(v => v.entity == _x.Station);
        if (live == null) return Finish(SkillStatus.Failed, "선택한 시설이 보이지 않음");
        var face = AIBody.DirTo(AIBody.Pos(w, p), cp.xz);
        var v0 = live.view;
        if (_x.Mode == "put") return TickPut(w, p, now, live, v0, face);
        if (!_sent)
        {
            string stale = AISmelt.Stale(w, p, new AICandidate { kind = "smelt", smelt = _x });
            if (stale != null) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed(stale, AISmelt.LastFailShape ?? stale));
            // 공용생활 2-2 (I2): the split again with the slot now and the usable count now; 0 only when nothing of mine is left
            if (_x.Mode == "take" && _x.Mine >= 0)
            {
                int total;
                try { total = AISmelt.SplitBeforeSend(w, p, _x, live); } catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: split before sending failed (sent as chosen)", e); total = _x.Amount; }
                if (total <= 0) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"보내기 직전 다시 나누니 {_x.Key}에서 꺼낼 내 몫이 없음(남의 몫이 됨) — 보내지 않음", $"보내기 직전 다시 나누니 {AISmelt.StationKeyShape(_x.Key)}에서 꺼낼 내 몫이 없음(남의 몫이 됨) — 보내지 않음"));
                try { AIShare.TakeSent(_x.Output, _x.Key, total); } catch { }
            }
            if (_x.Mode == "clear") { try { AISmelt.PlanClear(_x, live); } catch (Exception e) { AIPlayerSpikeMod.LogError("smelt: clear plan failed (written by the read at the confirm)", e); _x.Plan = null; } }   // 고침 1 (중1)
            _beforeBag = AISmelt.BagCount(w, p, Enum.TryParse(_x.Output, out ObjectID oid) ? oid : ObjectID.None);
            var req = Create.MoveOrDropAmount(_x.Station, _x.Slot, p, -1, AIInventory.MainEnd(w, p), _x.Amount, AIBody.Pos(w, p));   // S2 (2026-11-10): the open main size, not the cursor index
            if (!AICraft.QueueInventoryChange(w, p, req)) return Finish(SkillStatus.Failed, "UI 이동 요청을 넣지 못함");
            _sent = true; _sentAt = now;
            AISmelt.NoteSent(new AISmelt.Sent { Key = _x.Key, Mode = _x.Mode, GoalKey = _x.GoalKey, Output = _x.Output, Want = _x.Amount, BagBefore = _beforeBag, Mine = _x.Mine, DepChest = _x.DepChest, HereToo = _x.HereToo, Plan = _x.Plan });   // 검수 작은 것 2
            return new BodyInput { face = face, slot = -1 };
        }
        int bag = AISmelt.BagCount(w, p, Enum.TryParse(_x.Output, out ObjectID bid) ? bid : ObjectID.None);
        int received = math.min(bag - _beforeBag, _x.Amount);
        if (received > 0)
            return Done(w, p, 0, received, live, _x.Mode == "clear"
                ? $"비우기 확인: {_x.Output} {received}개를 {_x.Key} 칸 {_x.Slot}에서 가방으로 꺼냄(기지 공용 자원); {AISmelt.AfterTake(_x.Output, received)}"   // 검수 작은 것 4
                : $"꺼내기 확인: {_x.Output} {received}개 가방 증가(요청 {_x.Amount}, 출력 남음 {v0.OutputN})");
        if (now - _sentAt > ConfirmWait) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"{_x.Mode} 이동이 {ConfirmWait:F0}초 안에 확인되지 않음(가방 {_beforeBag}→{bag}, 입력 {v0.InputItem} {v0.InputN}, 출력 {v0.OutputItem} {v0.OutputN}); 다시 보내지 않음", $"{_x.Mode} 이동이 #초 안에 확인되지 않음(가방 #→#, 입력 {v0.InputItem} #, 출력 {v0.OutputItem} #); 다시 보내지 않음"));
        return new BodyInput { face = face, slot = -1 };
    }
    private BodyInput TickPut(World w, Entity p, float now, AISmelt.Seen live, SmeltView v0, float2 face)
    {
        if (!_sent)
        {
            // before each press: the input / output must not hold another thing (the button would drop it) and one
            // result's worth must be there (the server's own check)
            string stale = AISmelt.Stale(w, p, new AICandidate { kind = "smelt", smelt = _x });
            // 공용생활 M4 (1-8, 커밋 7): each press draws no more than I may use (others' shares in the chests beside the station)
            if (stale == null) stale = AISmelt.PressShareShort(w, p, _x, _x.Presses[_press] * _x.Recipe.PerOutput);
            if (stale != null) return _putTotal > 0 ? Done(w, p, _putTotal, 0, live, $"넣기 확인: {_x.Recipe.Input} {_putTotal}/{_x.Amount}개; 남은 누름은 하지 않음 — {stale}") : Finish(SkillStatus.Failed, FailureReasonFact.Fixed(stale, AISmelt.LastFailShape ?? stale));
            _beforeIn = v0.InputItem == _x.Recipe.Input ? v0.InputN : 0;
            _beforeOut = v0.OutputItem == _x.Recipe.Output ? v0.OutputN : 0;
            _beforeSource = AISmelt.SourceCount(w, p, live, Enum.TryParse(_x.Recipe.Input, out ObjectID mid) ? mid : ObjectID.None);
            bool mod1 = _x.Presses[_press] == AISmeltRules.Mod1;
            var data = Create.ActivateRecipeSlot(_x.Station, p, 1, mod1, _x.RecipeIndex);
            if (!AICraft.QueueCraftAction(w, p, data, out _, out string why))
                return _putTotal > 0 ? Done(w, p, _putTotal, 0, live, $"넣기 확인: {_x.Recipe.Input} {_putTotal}/{_x.Amount}개; 다음 버튼 요청을 넣지 못함({why})") : Finish(SkillStatus.Failed, "레시피 버튼 요청을 넣지 못함: " + why);
            _sent = true; _sentAt = now;
            AISmelt.NoteSent(new AISmelt.Sent { Key = _x.Key, Mode = "put", GoalKey = _x.GoalKey, Recipe = _x.Recipe, Output = _x.Recipe.Output, Want = _x.Presses[_press] * _x.Recipe.PerOutput, InBefore = _beforeIn, OutBefore = _beforeOut, SourceBefore = _beforeSource });   // 검수 작은 것 2
            return new BodyInput { face = face, slot = -1 };
        }
        int want = _x.Presses[_press] * _x.Recipe.PerOutput;
        int added = Added(w, p, live, want);
        if (added >= want)
        {
            _putTotal += added; _press++; _sent = false; AISmelt.ClearSent(_x.Key);
            if (_press >= _x.Presses.Length)
                return Done(w, p, _putTotal, 0, live, $"넣기 확인: 레시피 버튼 {_x.Presses.Length}번으로 {_x.Recipe.Input} {_putTotal}/{_x.Amount}개가 {_x.Key} 입력 칸에 들어감(입력 {v0.InputN}개, 출력 {v0.OutputN}개; 가방 먼저, 모자라면 근처 상자에서); 결과물 확보 아님");
            return new BodyInput { face = face, slot = -1 };
        }
        if (now - _sentAt > ConfirmWait)
        {
            _putTotal += added;
            if (added > 0) AISmelt.ClearSent(_x.Key);   // partly seen: counted now; nothing seen: kept so a late arrival is still counted, and no press follows within the window
            if (_putTotal > 0) return Done(w, p, _putTotal, 0, live, $"넣기 확인: {_x.Recipe.Input} {_putTotal}/{_x.Amount}개(버튼 {_press + 1}번째가 {want}개 중 {added}개만 확인됨; 남은 누름은 하지 않음)");
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"레시피 버튼이 {ConfirmWait:F0}초 안에 확인되지 않음(입력 {v0.InputItem} {v0.InputN}, 출력 {v0.OutputItem} {v0.OutputN}); 다시 보내지 않음", $"레시피 버튼이 #초 안에 확인되지 않음(입력 {v0.InputItem} #, 출력 {v0.OutputItem} #); 다시 보내지 않음"));
        }
        return new BodyInput { face = face, slot = -1 };
    }
    public override string Progress(World server, Entity player) => _walk.Active ? "선택한 시설로 이동" : _x?.Mode == "put" ? $"레시피 버튼 {_press}/{_x.Presses.Length}번 {(_sent ? "확인 중" : "누르기 전")}" : $"자동 가공 {_x?.Mode} {_x?.Amount}개 {(_sent ? "확인 중" : "보내기 전")}";
    public override void Cleanup(World server) { _walk.Stop(); }
}
