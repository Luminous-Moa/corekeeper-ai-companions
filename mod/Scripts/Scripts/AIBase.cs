// AIBase — the AI's base and chests: where home is, which chests are there and what is in them, storing the bag into a
// chest, taking crafting materials out of one. Report: work/2026-11/2026-11-04-생활-기지/1-기지-상자.md (session
// 코어키퍼-AI-캐릭터).
//
// How the game moves items between a player and a chest (decompiled game code):
// - A chest is an entity with an inventory (InventoryBuffer + ContainedObjectsBuffer) and InventoryAutoTransferEnabledCD
//   (the marker the game's "nearby chests" search looks for: InventoryUtility.GetNearbyChestsEntityWithDistanceSorted).
// - With a chest open, a client's shift-click is InventoryHandler.MoveAllToOrDrop (InventoryHandler.cs:330-339):
//   UIInputAction.InventoryChange with Create.MoveOrDropItem(from, slot, to, hint -1, to.start + to.size, pos). The server
//   (TriggerUIActionsSystem -> InventoryChangeBuffer -> InventoryUpdateSystem.ProcessInventoryChange :796-880) checks only
//   that both sides are live inventories, then InventoryUtility.MoveOrDrop: moves, or drops at pos when it cannot.
//   Distance is not checked by the server; the client can only do it while the chest UI is open (next to the chest).
// - The mod queues the same UIActionBuffer entry for the AI (AICraft.QueueInventoryChange), after walking next to the
//   chest, one slot per ~0.1 s like clicks, and only into a chest that has room (no drops).
// - Crafting already takes materials from chests within 10 tiles of the station (InventoryUpdateSystem :425-431,
//   InventoryUtility.GetNearbyChestsForCraftingByDistance -> 10 f / 20 chests, :3796-3799; the client UI counts the same
//   chests, CraftingHandler.GetNearbyChests :453-478). Since 2026-11-08 the mod counts the same chests (AICraft.CraftChests /
//   MaterialCount, any owner), so a material in a chest near the station is crafted from directly; "take" stays a choice.
//
// Base: a tile the host sets (/ai base 여기 = the host's tile), else the core (0,0), where every player respawns. "At
// base" = within BaseRadius (the game's own nearby-chest radius). 제작쪽 실기결함 2 (사용자 결정 2026-11-13): one main base
// per world plus outposts, shared by every member (AIWorldBaseSet, AIPlayers/<world>/bases.json); the member's own record
// in memory.json stays as it was (BaseFact) and only seeds the world's main base the first time.
// What is inside a chest is known only from when this character last had it open (store / take), like a person.
// 기지 자원 동기화 전제 0 · 기지 자원 원칙 (2026-11-14/15): with AIPlayers/basestock.on a chest inside a base is the base stock table's
// (KnownChests: seen or not, its contents as last read from the server) on every path — plans, the ① rules, the bag menu and lists; the
// memory (and the rule above) is for the chests outside the bases.
// All chests are public (user decision 2026-11-08, replacing the 2026-11-04 own-chests-only rule): a character remembers
// and uses every chest it has seen, including the host's and other AI characters' (AIBase.Usable). BaseChests() are the
// remembered chests inside one of the world's bases (main or outpost, within StandRadius; 합본 실기 결함 5 2026-11-13 — who
// placed it does not matter — 'inside' is the shared base judgement: the LLM-judged base area when there is one, else the radius), for the
// "build a chest at base" judgement and the base words (a base-words store: the main base's of them, AIInventory.BaseWhereChest). A chest is shared whoever
// placed it (placed is kept in the memory only). A chest that is gone from its tile (broken, picked up) is forgotten.
using System;
using System.Collections.Generic;
using System.Text;
using Inventory;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIBase
{
    public const float BaseRadius = 0f; // legacy field; no permission/range filter uses this value    // the game's nearby-chest radius (crafting, quick stack)
    public const float HomeArrive = AIPlaces.StandArrive;     // "back at base" for the home goal
    public const float ChestReach = 2.0f;   // stand this close to use a chest (as AICraft.StationRange)

    // ---- per-character state (multi-AI): AIAgent.Cur's Slots[12]
    public sealed class ChestMem
    {
        public ObjectID id; public int2 tile; public long seenUnix; public bool placed; public int goneSeen;
        public long openedUnix;   // 0 = never opened: contents unknown (also set when a recipe button use read it again)
        public bool reread;       // 검수 작은 것 10: the contents were last read after a recipe button use, not by opening (not saved)
        // Table copy fields (never saved): live server read, stale base flag, and latest-read freshness.
        public bool fromTable, tableLive, tableStale, tableFresh;
        public int slots, free;
        public Dictionary<ObjectID, int> items = new Dictionary<ObjectID, int>();
        public IReadOnlyDictionary<StackKey, int> stacks;   // what its stacks still take (null: not known; never saved)
        public IReadOnlyList<(string Item, int Variation, int State)> odd;   // a table copy's BoardChest.Odd (never saved)
    }
    private sealed class State
    {
        public bool baseSet; public int2 baseTile; public string baseBy = ""; public long baseUnix;
        public readonly Dictionary<int2, ChestMem> chests = new Dictionary<int2, ChestMem>();
        public readonly List<(ObjectID id, int n)> missing = new List<(ObjectID, int)>();
        public readonly Dictionary<ObjectID, string> missingFor = new Dictionary<ObjectID, string>();   // 권장 문구 1: "WoodMiningPick 만들 재료"
        public ObjectID chestItem = ObjectID.None; public bool chestItemLooked;
        public readonly List<Need> needs = new List<Need>();   // 상자 트리 (2026-11-10): what this build's features want from chests
        public List<Need> shownNeeds = new List<Need>();       // the needs sealed for the bag tree of this build
        public string homeBlocked = "";                         // 선택지 사실 결함 ⑦: why this build offers no walk home ("" = offered / not asked)
        public int chestVer = AIStamp.Next();                   // 기지 자원 동기화 (review-indep 2, G-6a-1): a new stamp at every change of this member's chest memory and for every new state (KnownChests' cache key; never reused)
        // the last chest errand that did not end done: its chest, its words, the goal it started under, whether it ended failed (not only cut)
        public bool errandFailHas, errandFailed, errandFailUnseen; public int2 errandFailTile; public string errandFailWhy = "", errandFailKey = "", errandFailMode = ""; public ObjectID errandFailItem = ObjectID.None; public AIGoal errandFailGoal; public ErrandFailKind errandFailKind;
        public int2 lookedTile; public long lookedUnix;   // the chest this member's last look goal opened and when (0: none)
    }
    // Records the last failed or interrupted chest errand bound to the goal, chest tile, errand key, mode, item, and structured unseen-terrain flag.
    internal static void ErrandEnded(int2 tile, string why, AIGoal startedUnder, bool failed, ErrandFailKind kind = ErrandFailKind.Other, string errandKey = "", bool unseen = false, string errandMode = "", ObjectID errandItem = ObjectID.None)
    {
        S.errandFailHas = true;
        S.errandFailTile = tile;
        S.errandFailWhy = why ?? "";
        S.errandFailGoal = startedUnder;
        S.errandFailed = failed;
        S.errandFailKind = failed ? kind : ErrandFailKind.None;
        S.errandFailKey = failed ? (errandKey ?? "") : "";
        S.errandFailMode = failed ? (errandMode ?? "") : "";
        S.errandFailItem = failed ? errandItem : ObjectID.None;
        S.errandFailUnseen = failed && kind == ErrandFailKind.WalkBlocked && unseen;
    }
    internal static bool ErrandFailedFor(AIGoal g) => S.errandFailHas && S.errandFailed && g != null && ReferenceEquals(S.errandFailGoal, g);
    internal static int2 ErrandFailTile => S.errandFailTile;
    internal static string ErrandFailWords => S.errandFailWhy;
    internal static ErrandFailKind ErrandFailKind => S.errandFailKind;
    internal static string ErrandFailKey => S.errandFailKey;
    internal static string ErrandFailMode => S.errandFailMode;
    internal static ObjectID ErrandFailItem => S.errandFailItem;
    internal static bool ErrandFailUnseen => S.errandFailUnseen;
    internal static bool TryMatchErrandUnseenFail(AIGoal g, int2 tile, out string failKey)
    {
        if (ErrandFailedFor(g) && S.errandFailKind == ErrandFailKind.WalkBlocked && S.errandFailUnseen && math.all(S.errandFailTile == tile))
        {
            failKey = S.errandFailKey ?? "";
            return true;
        }
        failKey = "";
        return false;
    }
    internal static bool ClearErrandFailFor(AIGoal g, int2 tile)
    {
        if (!ErrandFailedFor(g) || !math.all(S.errandFailTile == tile)) return false;
        S.errandFailHas = false;
        S.errandFailed = false;
        S.errandFailUnseen = false;
        S.errandFailWhy = "";
        S.errandFailKey = "";
        S.errandFailMode = "";
        S.errandFailItem = ObjectID.None;
        S.errandFailGoal = null;
        S.errandFailKind = ErrandFailKind.None;
        return true;
    }
    // The chest this member's look goal just opened: the report says its line even when the chest list is area lines or the team
    // table shows the chest (AIReportStock.ChestLines). One at a time: the next look's chest replaces it.
    static AIBase()
    {
        AIInventory.JustLookedAt = (unix, t) => JustLooked(unix, out int2 lt) && math.all(lt == t);
    }
    internal static void NoteLooked(int2 tile, long unix) { S.lookedTile = tile; S.lookedUnix = unix; }
    internal static bool JustLooked(long nowUnix, out int2 tile)
    {
        tile = S.lookedTile;
        return AIChestPointRules.JustLookedLive(S.lookedUnix, nowUnix);
    }
    // the words for a store naming that very chest (review-bu02fix 사소 4: matched by the chest's tile, not the where's spelling)
    internal static string ErrandFailWhy(string where)
    {
        bool named = AIChestAreas.GoalChest(where, out int2 wt);
        return AIChestSort.NamedFailFor(S.errandFailHas, S.errandFailTile.x, S.errandFailTile.y, S.errandFailGoal != null && ReferenceEquals(S.errandFailGoal, AIGoals.Goal), named, wt.x, wt.y) ? S.errandFailWhy : "";
    }
    // 상자 트리 재설계 (사용자 결정 2026-11-10, 가방상자-결함수정): the flat take/store choices stay off the choice surface; what
    // they were made for (a craft material short, food while hungry, seeds for the field) is said on the bag tree's steps
    // instead. A feature notes its need while it builds its (hidden) choices; the choice surface seals them per build.
    // 검수 1 F5 (2026-11-10): a need is keyed by what it is for (kind and items, no numbers); the latest of a key wins, and
    // each build starts empty (BeginNeeds) so a trimmed or life-list build never piles old ones up for the next seal
    public sealed class Need { public readonly List<ObjectID> ids = new List<ObjectID>(); public int count; public string why = "", key = ""; }
    public static void BeginNeeds() => S.needs.Clear();
    public static void NoteNeed(IEnumerable<ObjectID> ids, int count, string why, string key)
    {
        var need = new Need { count = count, why = why ?? "", key = key ?? "" };
        foreach (var id in ids) if (id != ObjectID.None && !need.ids.Contains(id)) need.ids.Add(id);
        if (need.ids.Count == 0) return;
        S.needs.RemoveAll(x => x.key == need.key);
        S.needs.Add(need);
    }
    public static void SealNeeds() { S.shownNeeds = new List<Need>(S.needs); }
    public static List<Need> ShownNeeds => S.shownNeeds;
    public static Need NeedFor(ObjectID id) => S.shownNeeds.Find(x => x.ids.Contains(id));
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Base);
    private static State S => StateOf(AIAgent.Cur);

    // 제작쪽 실기결함 2 (사용자 결정 2026-11-13, "기지는 무조건 공용이어야 해" · "기지를 여러개 설정할 수 있어야 해"): the base is
    // the world's main base (AIWorldBaseSet, one set per world in AIPlayers/<world>/bases.json), not this member's own.
    // BaseTile · BaseText · BaseDist · AtBase · ArrivedAtBase · BaseStand: the main base (going home, the idle work, a take's base chests in
    // reach at the core). A store's base chests are the main base's range, no arrival (AIInventory.BaseWhereChest · AtBaseFor, 보관base-통합).
    public static int2 BaseTile { get { var m = WorldBase(); return new int2(m.x, m.y); } }
    // 공용생활 (design.md 2-3, I11): this member's base as remembered (set, who set it, tile, when) — the raw per-member value
    // as before (it only seeds the world's main base the first time; 공용 다기지 2026-11-13: AIShare reads the world's bases, not this)
    internal static (bool set, string by, int x, int y, long unix) BaseFact() { var s = S; return (s.baseSet, s.baseBy ?? "", s.baseTile.x, s.baseTile.y, s.baseUnix); }
    internal static (bool set, int x, int y, string by) MainBaseFacts() { var b = Bases(); return b.MainSet ? (true, b.Main.X, b.Main.Y, b.Main.By ?? "") : (false, 0, 0, ""); }
    public static string BaseText => Bases().MainText();

    // ---- the world's bases (AIWorldBaseSet): the main base (the host's, else the core) and the outposts
    public const float StandRadius = AIShareRules.BaseChestRadius;   // a member within this of a base stands in it (a place without where)
    // mainfile (2026-11-16, 주스레드-파일작업 sweep.md A5; hitchport 2026-11-23: on the official AIWorldBaseCache): the world's
    // bases are read off the main thread and saved on the record writer thread. The read (bases.json, else its .tmp, else the
    // first fill from every member folder's memory.json — AIWorldBaseLoad.Load with System.IO as before) runs on a pool thread
    // (AIReadAhead.StartWork, after the writer's posts of bases.json), started at the join (ReadAhead, AIPlayerSpikeMod.Step1)
    // or else at the cache's load. The cache's load takes it once it ended (Pending meanwhile); its lines are logged then, in their order, and a save it made (a first fill, a
    // lost file's core) is posted to the writer. A read that failed (Load null, or the read ahead's own reason) is the core
    // meanwhile (the cache's failure count and RetrySeconds) — never waited for, no file touched on the main thread while the bases are not read. The cache's saves are
    // posts (always "saved" for the cache); a post that fails comes back to BasesNotSaved → WorldBaseCache.SaveFailed.
    private static readonly AIWorldBaseCache WorldBaseCache = new AIWorldBaseCache(
        TakeBasesRead,
        (world, set) => { _basesLastPost = SaveBases(world, set); return true; }, () => Time.realtimeSinceStartup, AIPlayerSpikeMod.Log,
        world => { _basesRetrySeq = _basesLastPost; _basesRetryWorld = world; });
    // id, main, tile, when, by: the main base first (exactly one; the core by "" when the host set none), then the outposts
    public static List<(string id, bool main, int x, int y, long unix, string by)> WorldBases() => Bases().List();
    // the main base (set false: the core (0,0))
    public static (bool set, int x, int y, long unix) WorldBase() => Bases().MainBase();
    public static string WorldBasesText => Bases().Text();
    public static int OutpostCount => Bases().Outposts.Count;
    // the base a member at pos stands in (main or outpost, within StandRadius), else the main base
    public static (string id, bool main, int x, int y) StandingBase(float3 pos) => Bases().StandingBase(pos.x, pos.z, StandRadius);
    private static AIWorldBaseSet Bases()
    {
        string w = AIPlayerSpikeMod.WorldId;
        var set = WorldBaseCache.Ensure(w);
        // mainfile A5: a retried save is on disk — its line (a failure of it comes back to BasesNotSaved instead)
        if (_basesRetrySeq > 0 && AIRecords.Writer.IsDone(_basesRetrySeq))
        {
            if (_basesRetryWorld == w && WorldBaseCache.IsLoaded(w) && AIRecords.Writer.FailedBetween(_basesRetrySeq - 1, _basesRetrySeq) == null) AIPlayerSpikeMod.Log($"BASE: world bases saved on a retry: {set.Text()}");
            _basesRetrySeq = 0;
        }
        return set;
    }
    // the world's bases are read (not the stand-in of a failed read): only then may they change and be saved
    // the join: read, or found unreadable for now (the core stands in and the cache reads again later)
    internal static bool BasesSettled(string w) => string.IsNullOrEmpty(w) || BasesLoaded(w) || WorldBaseCache.ReadFailures(w) > 0;
    internal static bool BasesLoaded(string w) { Bases(); return WorldBaseCache.IsLoaded(w); }   // S4 C5 검수 낮음 1: AIBaseArea waits for it (T1)
    private static int _mainMoveVersion;
    internal static int MainMoveVersion => _mainMoveVersion;
    public static string BasesPath(string worldId) => System.IO.Path.Combine(Application.persistentDataPath, "AIPlayers", worldId, AIWorldBaseSet.FileName);
    private static long _basesLastPost, _basesRetrySeq;   // mainfile A5: the writer's number of the last post / of a retried save (its "saved on a retry" line once it is on disk)
    private static string _basesRetryWorld;

    // mainfile A5: what the read on the pool thread gives the main thread — the set (null: not read), the lines Load said
    // (logged at the take, in order) and the set Load saved (posted to the writer at the take)
    private sealed class BasesRead { public AIWorldBaseSet Set, Save; public readonly List<string> Lines = new List<string>(); }
    private static AIReadAhead<BasesRead> _basesAhead;
    // the join (AIPlayerSpikeMod.Step1_CreateThinWorld): the world's bases read from here unless they are held or being read
    internal static void ReadAhead()
    {
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w) || WorldBaseCache.IsLoaded(w) || (_basesAhead != null && _basesAhead.Key == w)) return;
        if (WorldBaseCache.ReadWaiting(w)) return;   // a failed read: its retry starts its own
        try { _basesAhead = StartBasesRead(w, WorldBaseCache.ReadFailures(w) < AIWorldBaseCache.StrictTries); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("BASE: the read ahead of the world's bases could not be started (the first use starts it)", e); }
    }
    // the cache's load (AIWorldBaseCache.Ensure, on the main thread): the read ahead of the world taken once it
    // ended (Pending meanwhile: the core, no failure counted)
    private static AIWorldBaseSet TakeBasesRead(string w, bool strict)
    {
        if (_basesAhead == null || _basesAhead.Key != w) _basesAhead = StartBasesRead(w, strict);
        if (!AIReadAhead<BasesRead>.Settle(ref _basesAhead, AIRecords.Writer, out _)) return AIWorldBaseCache.Pending;   // still read, or read again
        var ra = _basesAhead; _basesAhead = null;
        bool taken = ra.TryTake(AIRecords.Writer, 0, out _, out string why);
        var got = taken ? ra.Value : null;
        if (got != null) foreach (var line in got.Lines) AIPlayerSpikeMod.Log(line);
        else AIPlayerSpikeMod.Log($"BASE: world bases of {BasesPath(w)} not read ({why}); the core for now, nothing kept or saved, read again later");
        if (got?.Set != null && got.Save != null) _basesLastPost = SaveBases(w, got.Save);   // the load's own save (a first fill, a lost file's core): to the writer
        return got?.Set;
    }
    private static AIReadAhead<BasesRead> StartBasesRead(string w, bool strict)
    {
        string path = BasesPath(w), root = System.IO.Path.Combine(Application.persistentDataPath, "AIPlayers", w);   // Unity's path here, on the main thread
        return AIReadAhead<BasesRead>.StartWork(AIRecords.Writer, w, path, () =>
        {
            var r = new BasesRead();
            r.Set = AIWorldBaseLoad.Load(path, BaseFiles(root, strict, r));
            return r;
        });
    }
    // bases.json, or (first read of this world) the main base the host set as the members' memory.json files say — every
    // member folder of the world, on or not — saved at once, so a later member file or /ai off changes nothing (AIWorldBaseLoad).
    // mainfile A5: on the pool thread; the lines and the save are kept for the main thread (r)
    private static AIWorldBaseFiles BaseFiles(string root, bool strict, BasesRead r) => new AIWorldBaseFiles
    {
        Exists = System.IO.File.Exists,
        Read = f => System.IO.File.ReadAllText(f, Encoding.UTF8),
        Move = (from, to) => { if (System.IO.File.Exists(to)) System.IO.File.Delete(to); System.IO.File.Move(from, to); },
        Members = () =>
        {
            var l = new List<(string name, string text)>();
            if (System.IO.Directory.Exists(root))
                foreach (var dir in System.IO.Directory.GetDirectories(root))
                {
                    // 기준판 합본 확인 B1: memory.json, else its whole .tmp / .old; a file there but unreadable waits (strict)
                    // until the cache exhausts its strict read attempts
                    string text = AIWorldBaseLoad.MemberMemory(dir, System.IO.File.Exists, f => System.IO.File.ReadAllText(f, Encoding.UTF8),
                        strict, r.Lines.Add);
                    if (text != null) l.Add((System.IO.Path.GetFileName(dir), text));
                }
            return l;
        },
        Save = set => r.Save = set,
        Log = r.Lines.Add,
    };
    // mainfile A5: bases.json on the record writer thread — the new text to path.tmp, then File.Replace onto bases.json (one
    // step; a cut leaves the old file or a whole tmp the next read takes), moved in when there is no bases.json yet (the
    // same steps as before, 제작쪽 검수 1 S4). Gives the writer's number of the post; a write that fails after its retries is
    // the writer's RECWRITE line and comes back to BasesNotSaved (at Pump).
    private static long SaveBases(string w, AIWorldBaseSet s) => AIRecords.Writer.Replace(BasesPath(w), s.Write(), AIRecordWriter.Utf8, null, BasesNotSaved);
    // 기준판 합본 확인 B2: a change kept in memory but not saved is saved again from Bases() RetrySeconds later (the cache)
    private static void BasesNotSaved(string path)
    {
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w) || !WorldBaseCache.IsLoaded(w) || !string.Equals(path, BasesPath(w), StringComparison.OrdinalIgnoreCase)) return;   // another world's by now
        bool retry = _basesRetrySeq > 0 && _basesRetryWorld == w;   // hitchport 검수 L4: another world's retry still in flight does not quiet this world's first failure
        _basesRetrySeq = 0;
        WorldBaseCache.SaveFailed(w, retry);   // dirty again, saved again in 5 s; the "changed in memory but not saved" line unless a retry failed
    }

    // The host's change of the world's bases (/ai base … or the upper LLM's base action of a host instruction): act one of
    // AIWorldBaseRules.Actions at the tile `at` (core: move_main back to the core). Recorded by "호스트". Returns what came of it
    // (changed, or why not; the bases before and after). The member's own record (BaseFact) is left as it was; the base_set event
    // goes to this member's experience.
    internal static BaseChange ChangeWorldBase(World server, Entity player, string act, int2 at, bool core, float removeR, string how)
    {
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return BaseChange.Kept(act, BaseKeepKind.NoWorld, at.x, at.y, null);
        if (!BasesLoaded(w)) return BaseChange.Kept(act, BaseKeepKind.NotLoaded, at.x, at.y, null);
        var set = Bases();
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var c = AIWorldBaseRules.Apply(set, act, at.x, at.y, core, unix, "호스트", removeR);
        if (!c.Changed) { AIPlayerSpikeMod.Log($"BASE: world bases unchanged ({how}, {act} at ({at.x},{at.y})): {AIWorldBaseRules.KeepText(c)}"); return c; }
        string done = AIWorldBaseRules.DoneText(c);
        AIShare.BasesChanged();   // 공용 다기지 검수 L4: AIShare's per-frame copy of the list is read again
        AIBaseStockReader.BasesChanged();
        WorldBaseCache.SaveChange(w, set); _basesRetrySeq = 0;   // mainfile A5: posted to the record writer (the cache: not dirty); a write that fails comes back to BasesNotSaved (the "changed in memory but not saved — saved again in 5 s" line, a retry from Bases())
        // 제작쪽 BaseFact 정리 (2026-11-13): the member's own record (BaseFact) is no longer written — the shared side reads
        // the world's bases only, and memory.json seeds them only the very first time (AIWorldBaseLoad)
        if (act == AIWorldBaseRules.MoveMain && !core) AIPlayerSpikeMod.Log($"BASE: set by the host to ({at.x},{at.y}) ({how}) — the world's main base");
        else if (act == AIWorldBaseRules.MoveMain) AIPlayerSpikeMod.Log($"BASE: reset to the core (0,0) ({how}) — the world's main base");
        // 기지범위LLM S4 C5 (T2): the main base moved — the base area judged anew (generation up, its questions closed); nothing with the switch off (basearea.off)
        if (act == AIWorldBaseRules.MoveMain) { try { AIBaseArea.BaseMoved(core ? 0 : at.x, core ? 0 : at.y); } catch (Exception e) { AIPlayerSpikeMod.LogError("basearea: base moved failed", e); } }
        // 기지 설계 B8a (P2, plan-b8 2장 (나)): after S4's T2 — base_plan · farm_plan bumped, open dig jobs stopped; nothing with baseplan.off
        if (act == AIWorldBaseRules.MoveMain) { try { AIBasePlan.BaseMoved(core ? 0 : at.x, core ? 0 : at.y); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: base moved failed", e); } }
        if (AIWorldBaseRules.EffectiveMainMoved(c)) _mainMoveVersion++;
        AIPlayerSpikeMod.Log($"BASE: world bases — {done} ({how}, by {AIAgent.Cur.Name}); now {set.Text()}");
        int2 tile = act == AIWorldBaseRules.RemoveOutpost ? new int2(c.X, c.Y) : at;
        string which = act == AIWorldBaseRules.MoveMain ? (core ? "main_core" : "main") : act == AIWorldBaseRules.AddOutpost ? "outpost" : "outpost_removed";
        AIExperience.BaseSet(server, player, core ? int2.zero : tile, "호스트", which);   // experience memory: base_set event
        return c;
    }
    public static float BaseDist(float3 pos) => math.distance(pos.xz, (float2)BaseTile);
    public static bool AtBase(float3 pos) => BaseDist(pos) <= HomeArrive;
    // Shared named-base arrival: the walkable stand chosen around an occupied anchor is arrival too.
    public static bool ArrivedAtBase(World server, Entity player) => ArrivedAtBase(server, player, out _);
    public static bool ArrivedAtBase(World server, Entity player, out float dist)
    {
        float3 me = AIBody.Pos(server, player);
        dist = BaseDist(me);
        float standDist = dist > HomeArrive && BaseStand(server, player, out int2 stand) ? math.distance(me.xz, (float2)stand) : float.MaxValue;
        return AIPlaces.ArrivedAt(dist, HomeArrive, standDist);
    }

    // ------------------------------------------------------------------ memory (memory.json via AIMemory)

    public static void ClearMemory() { var s = S; s.baseSet = false; s.baseTile = int2.zero; s.baseBy = ""; s.chests.Clear(); s.chestVer = AIStamp.Next(); _known.Forget(AIAgent.Cur?.Name); }
    internal static List<ChestMem> MemoryChests() => new List<ChestMem>(S.chests.Values);   // 기억 SQLite B6 W12: this member's own chest memory (memory.json's, never the base stock table), a copy for the attach snapshot

    public static void Import(AIMemory.Data d)
    {
        var s = S;
        if (d.baseXY != null && d.baseXY.Length == 2 && d.baseSet != 0) { s.baseSet = true; s.baseTile = new int2(d.baseXY[0], d.baseXY[1]); s.baseBy = d.baseBy ?? ""; s.baseUnix = d.baseSeen; }
        int n = d.chestId == null ? 0 : d.chestId.Length;
        var list = new List<ChestMem>();   // file order = the index used by chestItems
        for (int i = 0; i < n; i++)
        {
            if (d.chestXY == null || 2 * i + 1 >= d.chestXY.Length) break;
            var c = new ChestMem { id = (ObjectID)d.chestId[i], tile = new int2(d.chestXY[2 * i], d.chestXY[2 * i + 1]) };
            if (d.chestSeen != null && i < d.chestSeen.Length) c.seenUnix = d.chestSeen[i];
            if (d.chestPlaced != null && i < d.chestPlaced.Length) c.placed = d.chestPlaced[i] != 0;
            if (d.chestOpened != null && i < d.chestOpened.Length) c.openedUnix = d.chestOpened[i];
            if (d.chestSlots != null && 2 * i + 1 < d.chestSlots.Length) { c.slots = d.chestSlots[2 * i]; c.free = d.chestSlots[2 * i + 1]; }
            list.Add(c);   // keeps the file index for chestItems
            s.chests[c.tile] = c;   // 2026-11-08 사용자 결정: 모든 상자는 공용 — 놓은 상자와 본 상자를 모두 기억(placed는 기록으로만 남고 고르기·판단 입력엔 쓰지 않음)
        }
        s.chestVer = AIStamp.Next();
        // contents: flat [chest index, item, amount]
        for (int i = 0; d.chestItems != null && i + 2 < d.chestItems.Length; i += 3)
        {
            int ci = d.chestItems[i];
            if (ci < 0 || ci >= list.Count) continue;
            list[ci].items[(ObjectID)d.chestItems[i + 1]] = d.chestItems[i + 2];
        }
    }

    public static void Export(AIMemory.Data d)
    {
        var s = S;
        d.baseSet = s.baseSet ? 1 : 0; d.baseXY = new[] { s.baseTile.x, s.baseTile.y }; d.baseBy = s.baseBy; d.baseSeen = s.baseUnix;
        var id = new List<int>(); var xy = new List<int>(); var sn = new List<long>(); var pl = new List<int>(); var op = new List<long>(); var sl = new List<int>(); var it = new List<int>();
        int k = 0;
        foreach (var c in s.chests.Values)
        {
            id.Add((int)c.id); xy.Add(c.tile.x); xy.Add(c.tile.y); sn.Add(c.seenUnix); pl.Add(c.placed ? 1 : 0); op.Add(c.openedUnix); sl.Add(c.slots); sl.Add(c.free);
            foreach (var kv in c.items) { it.Add(k); it.Add((int)kv.Key); it.Add(kv.Value); }
            k++;
        }
        d.chestId = id.ToArray(); d.chestXY = xy.ToArray(); d.chestSeen = sn.ToArray(); d.chestPlaced = pl.ToArray(); d.chestOpened = op.ToArray(); d.chestSlots = sl.ToArray(); d.chestItems = it.ToArray();
    }

    // Called from AIMemory.Observe (about once per second): an own chest whose tile is in view is "seen" while the same
    // kind of chest stands there; when its tile is in view without it (or with another kind) on two observations in a
    // row it is forgotten (as stations). 2026-11-08 사용자 결정 "상자는 모두 공용으로 쓰게 해. 호스트 상자도
    // 마찬가지고.": every chest in view (host's, other AIs', world chests) is remembered as a usable chest, not only the
    // ones this character placed. `placed` is kept in the memory only (saved, the memory DB); no choice or LLM text reads it.
    public static void Observe(World server, Entity player, float3 pos, long unix)
    {
        var s = S;
        var inView = new Dictionary<int2, ChestView>();
        foreach (var c in ChestsInView(server, player))
        {
            var tile = AIBody.TileOf(c.pos); inView[tile] = c;
            if (AIMemSql.On) AIMemSql.ChestSeen(server, c, unix);   // 기억 통합 SQLite (on unless memsql.off): its place and existence, not its contents
            if (!s.chests.TryGetValue(tile, out var known) || known.id != c.id)
            {
                s.chests[tile] = new ChestMem { id = c.id, tile = tile, seenUnix = unix }; s.chestVer = AIStamp.Next();
                AIMemory.MarkDirty();
            }
        }
        if (s.chests.Count == 0) return;
        foreach (var t in new List<int2>(s.chests.Keys))
        {
            var m = s.chests[t];
            if (inView.TryGetValue(t, out var v) && v.id == m.id)
            {
                if (unix - m.seenUnix >= 30) AIMemory.MarkDirty();
                m.seenUnix = unix; m.goneSeen = 0;
                continue;
            }
            if (!AIVision.CanSee(pos, t)) continue;
            if (++m.goneSeen >= 2) { if (AIMemSql.On) AIMemSql.ChestGone(m.id, t, unix); Forget(t, "seen gone from its tile (broken or picked up)"); }
        }
    }

    public static void Forget(int2 t, string why)
    {
        if (!S.chests.TryGetValue(t, out var m)) return;
        S.chests.Remove(t); S.chestVer = AIStamp.Next();
        AIMemory.MarkDirty();
        AIPlayerSpikeMod.Log($"BASE: own chest {m.id} at ({t.x},{t.y}) {why}; forgotten");
        AIShare.NoteGone(AIPlaces.ObjectId("chest", m.id.ToString(), t.x, t.y));   // 공용생활 (design.md 4-1): the board drops it too
    }

    // The remembered usable chest at this chest's tile, of the same kind; null when it is not (yet) remembered.
    // 2026-11-08: all chests are public, so this no longer means "placed by this character" (name kept for callers).
    public static ChestMem Own(ChestView v) => v != null && S.chests.TryGetValue(AIBody.TileOf(v.pos), out var m) && m.id == v.id ? m : null;
    // Shared public-chest rule (2026-11-08 사용자 결정): any chest-type entity — the host's, other AIs', world chests — is
    // remembered by Observe/NoteOpened without an owner check and used through Own/OwnChests for store / take / quick
    // stack; crafting materials follow the game's own nearby-chest rule (AICraft.CraftChests). (Review L12: the former
    // AIBase.Usable predicate had no caller and was removed.)

    public static float BaseDistTile(int2 t) => math.distance((float2)t, (float2)BaseTile);

    // The AI had the chest open (standing next to it in StoreSkill / TakeSkill), or just placed it (placed = true, the
    // only way a chest becomes this character's): what is inside now. Null for a chest that is not its own.
    public static ChestMem NoteOpened(World server, Entity chest, bool placed = false)
    {
        var em = server.EntityManager;
        if (!em.Exists(chest)) return null;
        var v = View(server, chest, float3.zero);
        if (v == null) return null;
        AIBaseStockReader.ReadView(v, server, placed ? "placed" : "opened");
        var t = AIBody.TileOf(v.pos);
        AIChestWay.Found(t);   // opened: the chest was reached
        AIWayLayer.Memory.ReleaseChestToolSealAll(t);
        if (!S.chests.TryGetValue(t, out var m) || m.id != v.id)
        {
            m = new ChestMem { id = v.id, tile = t };
            S.chests[t] = m;
            AIPlayerSpikeMod.Log(placed ? $"BASE: own chest {v.id} placed at ({t.x},{t.y}), {BaseDistTile(t):F0} tiles from base; remembered as {AIAgent.Cur.Name}'s"
                : $"BASE: public chest {v.id} at ({t.x},{t.y}) opened; remembered as usable (all chests are public)");
        }
        if (placed) m.placed = true;   // Only this path confirms a placement (v.id, t, chest).
        m.openedUnix = m.seenUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); m.reread = false;
        m.slots = v.slots; m.free = v.free; m.items = v.items; m.stacks = v.stacks; S.chestVer = AIStamp.Next();
        AIMemory.MarkDirty();
        if (AIMemSql.On) AIMemSql.ChestRead(server, v, placed ? "placed" : "opened");   // 기억 통합 SQLite (on unless memsql.off): the contents as read now
        return m;
    }

    // 사실 수정 2026-11-09 (재실기 #347~#456): a recipe button (smelt put, a craft at a station) takes materials from the
    // chests within 10 tiles of the station without opening them, so the chest memory kept saying "열었을 때 CopperOre 7"
    // after the button had emptied it — the take candidate and the out-of-view material count used the stale 7. After a
    // confirmed button use, every remembered chest the button could use is read again (what is inside now). A chest not
    // remembered yet stays unremembered (only opening or placing adds one).
    public static void NoteButtonChests(World server, Entity player, Entity station)
    {
        var near = AICraft.CraftChests(server, player, station);
        AIBaseStockReader.ReadChests(server, near, "button");
        foreach (var e in near)
        {
            var v = View(server, e, float3.zero);
            if (v == null) continue;
            var t = AIBody.TileOf(v.pos);
            if (!S.chests.TryGetValue(t, out var m) || m.id != v.id || m.openedUnix <= 0) continue;
            if (SameItems(m.items, v.items) && m.free == v.free) continue;
            AIPlayerSpikeMod.Log($"BASE: chest {v.id} ({t.x},{t.y}) read again after a recipe button used nearby chests: {ItemsText(m.items)} -> {ItemsText(v.items)}");
            m.openedUnix = m.seenUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); m.reread = true;
            m.slots = v.slots; m.free = v.free; m.items = v.items; m.stacks = v.stacks; S.chestVer = AIStamp.Next();
            AIMemory.MarkDirty();
            if (AIMemSql.On) AIMemSql.ChestRead(server, v, "reread");   // 기억 통합 SQLite (on unless memsql.off)
        }
    }
    // 검수 작은 것 10: when the remembered contents were read, said as it happened
    internal static string ContentsWhen(ChestMem c) => c.fromTable ? AIBaseStock.ContentsWords(AIMemory.Ago(c.openedUnix), c.tableLive, c.tableStale)   // 기지 자원 동기화 K3: a table row (only with basestock.on)
        : $"{AIMemory.Ago(c.openedUnix)}에 {(c.reread ? "열지 않고 다시 읽었을 때(근처 레시피 버튼 사용 뒤)" : "열었을 때")}";
    internal static string ContentsWhenShape(ChestMem c) => c.fromTable ? AIBaseStock.ContentsWords(AIMemory.AgoShape(c.openedUnix), c.tableLive, c.tableStale)
        : $"{AIMemory.AgoShape(c.openedUnix)}에 {(c.reread ? "열지 않고 다시 읽었을 때(근처 레시피 버튼 사용 뒤)" : "열었을 때")}";
    private static bool SameItems(Dictionary<ObjectID, int> a, Dictionary<ObjectID, int> b)
    {
        if (a == null || b == null) return a == b;
        if (a.Count != b.Count) return false;
        foreach (var kv in a) if (!b.TryGetValue(kv.Key, out int n) || n != kv.Value) return false;
        return true;
    }

    // ------------------------------------------------------------------ chests in view

    public class ChestView { public Entity entity; public ObjectID id; public float3 pos; public float dist; public int start, slots, free; public Dictionary<ObjectID, int> items = new Dictionary<ObjectID, int>(); public Dictionary<StackKey, int> stacks = new Dictionary<StackKey, int>(); }

    internal static ChestView View(World server, Entity e, float3 me)   // 기지 자원 동기화 K2b: AIBaseStockReader reads chests with it too
    {
        var em = server.EntityManager;
        if (!em.HasComponent<InventoryAutoTransferEnabledCD>(e) || !em.HasBuffer<ContainedObjectsBuffer>(e) || !em.HasBuffer<InventoryBuffer>(e) || !em.HasComponent<LocalTransform>(e)) return null;
        if (em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e)) return null;
        if (em.HasBuffer<CanCraftObjectsBuffer>(e)) return null;   // a crafting station with an inventory (e.g. a cooking pot, AICook) is not a chest
        if (em.HasComponent<EntityDestroyedCD>(e) && em.IsComponentEnabled<EntityDestroyedCD>(e)) return null;
        var v = new ChestView { entity = e, id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None };
        v.pos = em.GetComponentData<LocalTransform>(e).Position;
        v.dist = math.distance(me.xz, v.pos.xz);
        var inv = em.GetBuffer<InventoryBuffer>(e, true);
        var buf = em.GetBuffer<ContainedObjectsBuffer>(e, true);
        if (inv.Length == 0) return null;
        v.start = inv[0].startIndex; v.slots = inv[0].size;
        if (inv[0].cantAddObjectsToInventory) return null;
        for (int i = v.start; i < v.start + v.slots && i < buf.Length; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) { v.free++; continue; }
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            int n = info != null && !info.isStackable ? 1 : buf[i].amount;
            v.items.TryGetValue(id, out int c); v.items[id] = c + n;
            int on = info != null && info.isStackable ? AIInventory.MaxStackAmount - buf[i].amount : 0;
            if (on > 0) { var key = AIInventory.KeyOf(buf[i]); v.stacks.TryGetValue(key, out int was); v.stacks[key] = was + on; }
        }
        return v;
    }

    /// <summary>기지 넓히기 1차 (plan-6 2.8 · 3.5 ⑤): the chests whose tile where says — the same query and View as ChestsInView, with no sight test
    /// (a base chest out of sight, remembered or not; the contents read but not remembered: only opening remembers them). Nearest first.</summary>
    public static List<ChestView> ChestsWhere(World server, Entity player, Func<int2, bool> where)
    {
        var res = new List<ChestView>();
        if (where == null) return res;
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player) continue;
                if (!where(AIBody.TileOf(em.GetComponentData<LocalTransform>(e).Position))) continue;
                var v = View(server, e, me);
                if (v != null) res.Add(v);
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    // the chests this member sees, nearest first; inside a pick (AIChestPair.Pick) of this world and member, a copy of the pick's one list
    public static List<ChestView> ChestsInView(World server, Entity player)
    {
        var picked = AIChestPair.PickList(server, player);
        if (picked != null) return new List<ChestView>(picked);
        return ScanChestsInView(server, player);
    }
    static int _inViewId = -1;
    internal static List<ChestView> ScanChestsInView(World server, Entity player)
    {
        if (_inViewId < 0) _inViewId = AIFrameProf.Id("chest.inview");
        using (new AIFrameProf.Scope(_inViewId)) return ScanChestsInViewNow(server, player);
    }
    private static List<ChestView> ScanChestsInViewNow(World server, Entity player)
    {
        var res = new List<ChestView>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                var v = View(server, e, me);
                if (v != null) res.Add(v);
            }
        }
        res.Sort((a, b) => a.dist.CompareTo(b.dist));
        return res;
    }

    // ------------------------------------------------------------------ items

    // Whether the item's prefab has a component or buffer type (game data, not a hard-coded ID list).
    private static bool PrefabHas(World server, ObjectID id, ComponentType t)
    {
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                if (prefab == Entity.Null) return false;
                return em.HasComponent(prefab, t);
            }
        }
        catch { return false; }
    }

    public static bool IsChestItem(World server, ObjectID id) => id != ObjectID.None && PrefabHas(server, id, ComponentType.ReadOnly<InventoryAutoTransferEnabledCD>()) && !IsStationItem(server, id);
    internal static bool IsStationItem(World server, ObjectID id) => PrefabHas(server, id, ComponentType.ReadOnly<CanCraftObjectsBuffer>());
    // bombs (SmallBomb, Bomb, ...) are placed to explode: kept in the bag like weapons (2026-11-04 실기: SmallBomb was stored)
    internal static bool IsExplosiveItem(World server, ObjectID id) => PrefabHas(server, id, ComponentType.ReadOnly<IsExplosiveCD>());

    // The chest the AI can make: a hand recipe or a basic-workbench recipe whose prefab is a chest (fewest materials).
    // Found from game data at run time (not a hard-coded ID).
    public static ObjectID ChestItem(World server, Entity player)
    {
        var s = S;
        if (s.chestItemLooked) return s.chestItem;
        s.chestItemLooked = true;
        var cands = new List<ObjectID>(AICraft.HandRecipes(server, player));
        foreach (var r in AICraft.PrefabRecipes(server, ObjectID.WoodenWorkBench)) if (!cands.Contains(r)) cands.Add(r);
        int best = int.MaxValue;
        foreach (var id in cands)
        {
            if (!IsChestItem(server, id)) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id);
            int cost = 0; if (info?.requiredObjectsToCraft != null) foreach (var r in info.requiredObjectsToCraft) cost += r.amount;
            if (cost < best) { best = cost; s.chestItem = id; }
        }
        AIPlayerSpikeMod.Log($"BASE: chest the AI can make = {s.chestItem} (materials {(s.chestItem == ObjectID.None ? "-" : AICraft.MaterialsText(AICraft.Materials(server, player, s.chestItem, 1)))}), from {cands.Count} hand/workbench recipes");
        return s.chestItem;
    }

    // Kinds that go into a chest: materials (ores, bars, wood, parts, valuables) and placeable blocks; not tools, weapons,
    // armour, food or healing items, crafting stations, chests, torches or bombs (what the AI uses while out).
    // PlayerGrave (묘비석) is the decoration a player gets back from a grave: an ordinary placeable, stored.
    public static bool StorableKind(World server, ObjectID id, int variation)
    {
        ObjectInfo info = PugDatabase.GetObjectInfo(id, variation);
        if (info == null) return false;
        switch (info.objectType)
        {
            case ObjectType.NonUsable: case ObjectType.Valuable: case ObjectType.UniqueCraftingComponent: break;
            case ObjectType.PlaceablePrefab:
                if (id.ToString().Contains("Torch") || IsStationItem(server, id) || IsChestItem(server, id) || IsExplosiveItem(server, id)) return false;
                if (AIFarm.IsSeed(server, id)) return false;   // seeds stay in the bag for the AI's own field (먹거리 자급 2)
                break;
            default: return false;
        }
        return string.IsNullOrEmpty(AIItems.HealInfo(server, id, variation));
    }

    // What a store that names neither an item nor a slot takes: a storable kind that is not locked.
    public static bool BareStoreTakes(World server, ObjectID id, int variation)
        => StorableKind(server, id, variation) && !AIPlanner.HasStoreProtection(id.ToString());

    // Bag slots (hotbar included, the cursor slot not) a store puts in: those of filter, None = what BareStoreTakes says.
    public static List<(int slot, ObjectID id, int amount)> Storable(World server, Entity player, ObjectID filter)
        => SlotsOf(server, player, (id, variation) => filter != ObjectID.None ? id == filter : BareStoreTakes(server, id, variation));
    // The same slots of every storable kind, locked or not.
    public static List<(int slot, ObjectID id, int amount)> StorableKinds(World server, Entity player)
        => SlotsOf(server, player, (id, variation) => StorableKind(server, id, variation));
    private static List<(int slot, ObjectID id, int amount)> SlotsOf(World server, Entity player, System.Func<ObjectID, int, bool> takes)
    {
        var res = new List<(int, ObjectID, int)>();
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        foreach (int i in AIHotbarPin.StoreSlotOrder(end, AIHotbarPinGame.ProtectedMask(server, player, buf)))
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None || !takes(id, buf[i].variation)) continue;
            var info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            if (info == null) continue;
            res.Add((i, id, info.isStackable ? buf[i].amount : 1));
        }
        return res;
    }

    public static string StorableText(List<(int slot, ObjectID id, int amount)> l)
    {
        var d = new Dictionary<ObjectID, int>();
        foreach (var x in l) { d.TryGetValue(x.id, out int c); d[x.id] = c + x.amount; }
        var parts = new List<string>(); foreach (var kv in d) parts.Add($"{kv.Key} {kv.Value}");
        return parts.Count == 0 ? "없음" : string.Join(", ", parts);
    }

    public static string StorableShape(List<(int slot, ObjectID id, int amount)> l)
    {
        var d = new Dictionary<ObjectID, int>();
        foreach (var x in l) { d.TryGetValue(x.id, out int c); d[x.id] = c + x.amount; }
        var parts = new List<string>(); foreach (var kv in d) parts.Add($"{kv.Key} #");
        return parts.Count == 0 ? "없음" : string.Join(", ", parts);
    }

    private static bool MayStackStored(World server, Entity player, ChestMem memory, (int slot, ObjectID id, int amount) item)
    {
        if (!memory.items.ContainsKey(item.id)) return false;
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var bag = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        return item.slot >= 0 && item.slot < bag.Length && PugDatabase.GetObjectInfo(item.id, bag[item.slot].variation)?.isStackable == true;
    }

    // In-view, previously opened chests use the same actual slot limits as the selected movement. Historical,
    // off-screen contents remain a reason to go and check, not a claim that the current chest has room.
    private static bool MayStoreKnownChest(World server, Entity player, ChestMem memory,
        List<(int slot, ObjectID id, int amount)> bag, List<ChestView> inView)
    {
        var visible = inView.Find(c => c.id == memory.id && math.all(AIBody.TileOf(c.pos) == memory.tile));
        if (visible == null || memory.openedUnix == 0)
            return memory.openedUnix == 0 || memory.free > 0 || bag.Exists(x => MayStackStored(server, player, memory, x));
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var actual = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        return bag.Exists(x => x.slot >= 0 && x.slot < actual.Length && actual[x.slot].objectID == x.id &&
            AIInventory.HasStoreRoom(server, visible.entity, actual[x.slot]));
    }

    internal static string ItemsText(Dictionary<ObjectID, int> d, int max = 8)
    {
        var parts = new List<string>(); foreach (var kv in d) parts.Add($"{kv.Key} {kv.Value}");
        return parts.Count == 0 ? "비어 있음" : string.Join(", ", parts) + (d.Count > max ? " 외" : "");
    }

    private static string ItemsShape(Dictionary<ObjectID, int> d, int max = 6)
    {
        var parts = new List<string>();
        foreach (var kv in d) { if (parts.Count >= max) break; parts.Add($"{kv.Key} #"); }
        return parts.Count == 0 ? "비어 있음" : string.Join(", ", parts) + (d.Count > max ? " 외" : "");
    }

    // 상자분류정리 K6 (재검수 C'6): a role chest of the main base has its role word ahead ("[광물] ") — only while chestsort is active ("" off)
    public static string ChestText(ChestMem c, float3 pos) =>
        $"{AIShare.ChestRoleWord(c.id, c.tile.x, c.tile.y)}{c.id} ({c.tile.x},{c.tile.y}) {math.distance(pos.xz, (float2)c.tile):F0}칸: " +
        (c.openedUnix == 0 ? "안을 아직 못 봄" : $"{ContentsWhen(c)} 빈 칸 {c.free}/{c.slots}, 든 것 {ItemsText(c.items)}");

    public static string ChestShape(ChestMem c) =>
        $"{AIShare.ChestRoleWord(c.id, c.tile.x, c.tile.y)}{c.id} (#,#) #칸: " +
        (c.openedUnix == 0 ? "안을 아직 못 봄" : $"{ContentsWhenShape(c)} 빈 칸 #/#, 든 것 {ItemsShape(c.items)}");

    public static List<ChestMem> OwnChests() => new List<ChestMem>(S.chests.Values);
    // Monotonic stamp incremented on each change to this member's chest memory.
    internal static int ChestVer => S.chestVer;
    // 기지 자원 동기화 K3 (design.md 개정 1 4-1 '표', 4-2 '새로 만들 것'): the chests this member plans and acts with. Without
    // AIPlayers/basestock.on: OwnChests() itself (the same list). With it: the remembered chests outside every base as they are (the same
    // objects), then one copy per base chest of the base stock table (AIShare.BaseChestRows, any member's or nobody's): its contents,
    // free slots and read time from the table, placed / seen time from my memory of that chest (same tile and kind); a base chest my
    // memory has and the table has not is left out (the table says no chest there). Copies: a change to one reaches neither the
    // memory nor the board (every caller only reads, K3 check). Order: the table by key first (so members choosing the first chest
    // that holds an item — the P1 take, AIPlanMaterials — choose the same base chest), then the chests outside in memory order.
    public static List<ChestMem> KnownChests()
    {
        try
        {
            // share-review-k2 G-K3-1 · review-indep 2 · 7: one merge per member while neither the table (State.Ver: every read, any base)
            // nor this member's chest memory (chestVer) changed — frames do not matter; each call gets its own list (the copies inside are
            // shared: every caller only reads them)
            string who = AIAgent.Cur?.Name ?? ""; int ver = S.chestVer, tver = AIBaseStockReader.State.Ver;
            var share = AIBaseArea.ShareNow; if (!ReferenceEquals(share, _knownShare)) { _knownShare = share; _known.Clear(); }   // C8 + basestock (12장 알릴 것 5): another range → BaseOf answers anew
            if (_known.TryGet(who, ver, tver, out var hit)) return new List<ChestMem>(hit);
            using (AIFrameProf.S("basestock.known"))
            {
                var views = AIShare.BaseChestRows();
                var byRow = new Dictionary<BoardChest, BaseStockRowView>();
                foreach (var v in views) byRow[v.Row] = v;
                var merged = AIBaseStock.Known(S.chests.Values, c => c.tile.x, c => c.tile.y, c => AIPlaces.ObjectId("chest", c.id.ToString(), c.tile.x, c.tile.y),
                    views.ConvertAll(v => v.Row), (x, y) => AIBaseStockReader.BaseOf(x, y) != null);
                var l = new List<ChestMem>(merged.Count); var outside = new List<ChestMem>();
                foreach (var e in merged)
                {
                    if (!e.FromTable) { outside.Add(e.Mem); continue; }
                    var c = FromTable(byRow[e.Row], e.HasMem ? e.Mem : null);
                    if (c != null) l.Add(c);
                }
                l.AddRange(outside);
                _known.Put(who, ver, tver, l);
                return new List<ChestMem>(l);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("basestock: known chests failed (my memory alone)", e); return OwnChests(); }
    }
    // the memory has this chest (same tile and kind) — a table copy of a chest I remember
    public static bool Remembers(ChestMem c) => c != null && S.chests.TryGetValue(c.tile, out var m) && m.id == c.id;
    private static readonly StampCache<List<ChestMem>> _known = new StampCache<List<ChestMem>>();
    private static object _knownShare;             // the AIBaseArea.ShareNow the entries of _known were made under
    // G-6a-1: a member leaving the world (AIShare.Withdraw) takes its cache entry with it
    public static void ForgetKnown(string member) => _known.Forget(member);
    // review-indep 2: an ObjectID name parsed once (the table's kinds and items are a few names said again and again)
    private static readonly Dictionary<string, ObjectID> _idOf = new Dictionary<string, ObjectID>(StringComparer.Ordinal);
    private static bool IdOf(string name, out ObjectID id)
    {
        if (name == null) { id = ObjectID.None; return false; }
        if (!_idOf.TryGetValue(name, out id)) { if (!Enum.TryParse(name, out id)) id = ObjectID.None; if (_idOf.Count < 4096) _idOf[name] = id; }
        return id != ObjectID.None;
    }
    private static ChestMem FromTable(BaseStockRowView v, ChestMem mem)
    {
        var r = v.Row;
        if (!AIBaseStock.KindOf(r.Key, out string kind) || !IdOf(kind, out ObjectID id)) return null;
        var c = new ChestMem { id = id, tile = new int2(r.X, r.Y), placed = mem != null && mem.placed, seenUnix = mem != null ? mem.seenUnix : r.SeenMs / 1000,
            openedUnix = r.Opened ? Math.Max(1L, r.OpenedMs / 1000) : 0, slots = r.Slots, free = r.Free, fromTable = true, tableLive = v.Live, tableStale = v.Stale, tableFresh = v.Fresh, stacks = r.Stacks, odd = r.Odd };
        foreach (var kv in r.Items) if (kv.Value > 0 && IdOf(kv.Key, out ObjectID iid)) c.items[iid] = kv.Value;
        return c;
    }

    // 합본 실기 결함 5: the base chests are the remembered chests inside any of the world's bases (AIWorldBaseSet.InAnyBase, the shared
    // side's rule), not every chest this member placed wherever (a chest 37 tiles off was listed as a base chest with no outpost left)
    // 기지 자원 원칙 1-2 (2026-11-15, live-k5/principle-gap.md): with basestock.on they are the known chests inside a base — the base stock
    // table's, seen or not (the store's chest preparation path: ChestTarget, placing a chest; the stall words, /ai base). Off: the memory.
    public static List<ChestMem> BaseChests() => Bases().InBases(KnownChests(), c => ((float)c.tile.x, (float)c.tile.y), StandRadius);

    // ------------------------------------------------------------------ crafting materials (from AIBrain.WantedItems)

    public static void ResetMissing() { S.missing.Clear(); S.missingFor.Clear(); }
    public static void NoteMissing(ObjectID id, int n, string forWhat = null)
    {
        if (n <= 0) return;
        var m = S.missing;
        int i = m.FindIndex(x => x.id == id);
        // 가방상자 검수 2 s1: the purpose goes with the count the need says (the largest wins both), so "WoodTable 만들 재료 6개
        // 모자람" is never WoodSword's 6 (before: the first purpose, the largest count)
        if (!string.IsNullOrEmpty(forWhat) && (i < 0 || n > m[i].n || n == m[i].n && !S.missingFor.ContainsKey(id))) S.missingFor[id] = forWhat;
        if (i < 0) m.Add((id, n)); else m[i] = (id, math.max(m[i].n, n));
    }
    public static bool HasMissing(ObjectID id)
    {
        if (id == ObjectID.None) return false;
        var m = S.missing;
        for (int i = 0; i < m.Count; i++)
        {
            if (m[i].id == id && m[i].n > 0) return true;
        }
        return false;
    }

    // For the preparation path: the chest to make when the store goal has nowhere to put things (no base chest that
    // may have room, none in the bag). None otherwise.
    public static ObjectID ChestTarget(World server, Entity player)
    {
        if (AIBrain.Goal.kind != GoalKind.Store) return ObjectID.None;
        var storable = Storable(server, player, AIBrain.Goal.item);
        if (storable.Count == 0) return ObjectID.None;
        // 상자-후보-기지밖 (E): sorting on and the roles deciding — room is a role chest that takes a storable item (else the old count)
        if (BaseRoomForStore(server, player, storable, AIBrain.Goal.where, () => StoreRoomChests(AIBrain.Goal.where).Exists(c => !AIChestWay.Of(c.tile).NoWay && (c.openedUnix == 0 || c.free > 0)))) return ObjectID.None;   // a chest found with no way lately does not count as room
        ObjectID ci = ChestItem(server, player);
        if (ci == ObjectID.None) return ObjectID.None;
        AIBody.InventoryCounts(server, player).TryGetValue(ci, out int have);
        if (have > 0) return ObjectID.None;
        // 가방 남김 기본값 후속 (2026-11-24, 위험 2): sorting on puts chests away — one a main-base chest holds is taken out (Candidates' take line), not made
        if (AITestSwitches.ChestSortActive && AIChestSort.ChestFrom(have, true, StoredChestKnown(ci)) == AIChestSort.FromChest) return ObjectID.None;
        if (AITestSwitches.ChestSortActive && !AIShare.ChestPrepCraftOk(server, player, ci, AIBrain.Goal.where)) return ObjectID.None;   // 상자분류정리 K3 3-7 3 (보관base-통합 A11: the base words → the main base, AIShare.StoreBase)
        return ci;
    }

    // 상자-후보-기지밖 (2026-11-25, 기지밖상자-정체.md E, 사용자 결정): 'a base chest has room' for the store goal's take / place lines and
    // ChestTarget. Sorting on and the roles deciding (AIShare.StoreRoledChests true: the sorted base, its table Live, roles made): a role
    // chest with a known way takes one of the bag's storable items — the chest items left out (they are placed, not put), so a [장비·설치물]
    // chest with free slots is no room for materials. Else (off, not decided by the roles): old() — the count as before
    // F1 검수 중요 1: a store naming a chest or an area (where chest:x,y · area:…) is the old count too — its place is the one asked, not the
    // roles' chests (a chest placed or made at base for it would be outside that place: no progress)
    static bool BaseRoomForStore(World server, Entity player, List<(int slot, ObjectID id, int amount)> bag, string where, Func<bool> old)
    {
        // 기지 선택 (사용자 결정: 고른 기지에 자리 없으면 넘기지 않고 알리고 끝냄): a store picking a base (AIBasePick) never takes, places or
        // makes a chest for it — counted as room, so the take / place / make lines stay off and the step ends blocked with the reason
        if (AIBasePick.Is(where)) return true;
        if (!AITestSwitches.ChestSortActive || AIChestSort.StoreNamesPlace(where, AIInventory.IsBaseWhere(where))) return old();
        var items = new List<ObjectID>();
        foreach (var x in bag) if (!items.Contains(x.id) && !IsChestItem(server, x.id)) items.Add(x.id);
        if (items.Count == 0) return old();   // only chest items to put: nothing asks for room (the old count, as before)
        // 기지 선택 base 통일 (사용자 결정 "기지라고만 하면 코어쪽 우선"): the base words (base · base:area:…) — the main base's roles, not the
        // base I stand in; roles not deciding: the old count over the main base's chests only (재검수 중요 B: old() is given StoreRoomChests,
        // the main base's range for the base words — no outpost chest counted as the main base's room), no ⑥ step (it is the main base)
        bool baseWord = AIInventory.IsBaseWhere(where);
        bool decides = baseWord ? AIShare.StoreRoledChestsMain(server, player, items, out var picks) : AIShare.StoreRoledChests(server, player, items, out picks);
        if (decides) return AIChestSort.BaseRoomForStore(true, true, picks.Count, false);
        if (baseWord) return old();
        // 상자-후보-기지밖 ⑥: the base I stand in not deciding (an unsorted outpost) — a main-base role chest that takes a storable item is room
        // too (the chest errand goes there next, AIInventoryMenu.ScriptChestErrand): no chest placed / made while the main base can take it
        // 검수 중요 1: the old count first — the main base's pick (long ways) only when the bases here have no room (the same answer)
        if (old()) return true;
        return AIShare.StoreRoledChestsMain(server, player, items, out var mainPicks) && mainPicks.Count > 0;
    }
    // 상자-후보-기지밖 (A): the tile is in one of the world's bases (the main base or an outpost, StandRadius — BaseChests' rule)
    internal static bool InWorldBase(int2 tile) => Bases().InAnyBase(tile.x, tile.y, StandRadius);
    // a chest the store goal's chest path (AIBase.Candidates: a store in view, a walk to a remembered chest) may offer —
    // 기지 선택 검수 중요 1 (2026-11-26): a store picking a base (AIBasePick) only that base's chests (its chests full or no way: no walk to
    // another base or outside — the step ends blocked, '다른 기지로 넘기지 않음'; with sorting on base:main reads as a named place, so the
    // rule below alone would offer every chest); 상자-후보-기지밖 A: sorting on — no chest outside every world base unless the where names
    // a place; 상자분류정리 K5 3-7 1 · 4: no 'any chest' store / walk into the sorted base (off: always true)
    // 기지 선택 base 범위 (재검수 중요 B): a store whose where is the base words (base · base:area:…) — the main base's chests only (the goal
    // counts only those, AIInventory.ChestWhere's store rule): no walk to an outpost chest or a chest outside, sorting on or off
    internal static bool StoreChestFor(World server, AIGoal g, ChestMem m, bool sortOn, bool namedWhere)
    {
        bool named = AIChestAreas.GoalChest(g.where, out int2 nt);
        if (!AIChestSort.NamedChestOnly(named, nt.x, nt.y, m.tile.x, m.tile.y)) return false;   // bu02 결함 1a: a store naming a chest — that chest only
        if (AIBasePick.Is(g.where) && !InPickedBase(g.where, m.tile)) return false;
        if (AIInventory.IsBaseWhere(g.where) && !AIInventory.BaseWhereChest(server, Entity.Null, true, g.where, m.tile)) return false;   // 보관base-통합: the one chest rule (검수 사소 3: with a base area's area)
        if (sortOn && !AIChestSort.StoreChestOffered(true, namedWhere, InWorldBase(m.tile))) return false;
        return AIShare.PrepStoreOk(server, m.tile.x, m.tile.y);
    }
    // 기지 선택 (AIBasePick): the tile is in the base where picks (false: no pick, or a pick of an outpost that is not one now)
    internal static bool InPickedBase(string where, int2 tile) => AIBasePick.Parse(where, out bool main, out int x, out int y) && Bases().InPickedBase(main, x, y, tile.x, tile.y, StandRadius, out _);
    // 기지 선택 base 범위: the tile is in the main base (its range, StandRadius — BaseChests' rule)
    internal static bool InMainBase(int2 tile) => InPickedBase(AIBasePick.Main, tile);
    // 재검수 중요 B: the chests the old 'a base chest has room' count looks at for a store whose where is w — the base words (base ·
    // base:area:…): the main base's chests only (the goal counts only those); else every base's chests as before (BaseChests)
    internal static List<ChestMem> StoreRoomChests(string w) { var all = BaseChests(); return AIInventory.IsBaseWhere(w) ? all.FindAll(c => AIInventory.BaseWhereChest(null, Entity.Null, true, w, c.tile)) : all; }   // 보관base-통합: the one chest rule (검수 사소 3: with a base area's area)
    // 보관base-통합 (A7 · A10): a store whose where is the base words and the member at pos is outside the main base's range (the same
    // shared base judgement as its chests) — then the walk home is offered and no chest is placed here; inside it, neither
    internal static bool StoreAwayFromBase(AIGoal g, float3 pos) => g != null && g.kind == GoalKind.Store && AIInventory.IsBaseWhere(g.where) && !InMainBase(AIBody.TileOf(pos));
    // 보관base-통합 검수 사소 1: the tiles round c (within r, a square) the range rule takes — the 'place a chest' line's boundary for a
    // base-words store (inBase: InMainBase, the shared base judgement), so the spot is inside the main base's range, not only the member
    internal static HashSet<int2> StoreSpotTiles(int2 c, int r, Func<int2, bool> inBase)
    {
        var set = new HashSet<int2>();
        for (int x = c.x - r; x <= c.x + r; x++)
            for (int y = c.y - r; y <= c.y + r; y++) { var t = new int2(x, y); if (inBase(t)) set.Add(t); }
        return set;
    }
    // 기지 선택: where picks a base that is one of the world's bases now
    internal static bool PickedBaseKnown(string where) { if (!AIBasePick.Parse(where, out bool main, out int x, out int y)) return false; Bases().InPickedBase(main, x, y, 0, 0, 0, out bool known); return known; }

    // The take line's chests for a stored chest item (StoredChestOk) and ChestTarget's 'one is stored' (StoredChestKnown) read the same rows
    // by AIChestSort.ChestSource's order: a main-base chest seen holding it (the share's and the host's open chest left out, as the widen
    // store), a chest found with no way lately only when no other passes, never one tried (StoredTried). Every chest tried or none:
    // ChestTarget makes one.
    static bool StoredChestOk(ChestMem c, ObjectID ci)
    {
        if (!c.items.TryGetValue(ci, out int k)) return false;
        var r = StoredRow(ci, c.tile.x, c.tile.y, k, true);
        var rows = StoredRows(ci, out var tried);
        if (StoredTried(r)) tried.Add((r.X, r.Y));
        return AIChestSort.SourceTakes(r, rows, tried);
    }
    static List<StoredChestRow> StoredRows(ObjectID ci, out HashSet<(int x, int y)> tried)
    {
        var rows = new List<StoredChestRow>(); tried = new HashSet<(int x, int y)>();
        foreach (var c in KnownChests())
            if (c.openedUnix != 0 && c.items.TryGetValue(ci, out int k) && k > 0)
            {
                var r = StoredRow(ci, c.tile.x, c.tile.y, k, true);
                rows.Add(r); if (StoredTried(r)) tried.Add((r.X, r.Y));
            }
        return rows;
    }
    // a chest with no way that was tried: its way not found (the failure memory's PlanNone — a plan that did not stand), or its walk failure
    // failed again while it held (Count 2: the record that made it 'no way' was one failure). The record let go: as before
    static bool StoredTried(StoredChestRow r)
    {
        if (!r.NoRoute) return false;
        if (AIWayLayer.Memory.ChestRank(new int2(r.X, r.Y)) == 2) return true;
        foreach (var f in AIWayLayer.Memory.FactsFor(WayPlace.Tile(r.X, r.Y))) if (f.Live && f.Reason == WayReason.Failed && f.Count >= 2) return true;
        return false;
    }
    static bool StoredChestKnown(ObjectID ci) => ci != ObjectID.None && AIChestSort.ChestSource(0, true, StoredRows(ci, out var tried), tried, out _) == AIChestSort.FromChest;
    /// <summary>One chest holding n of a chest item (or any item), read for AIChestSort.StoredOk / StoredLater: the main base, a missing route
    /// lately (routeCheck), what the share lets this member take (ChestTakeAllowed), the host's open chest. Read lazily: the share and the host's
    /// chest only inside the main base — whatever the way (a chest found with no way lately is taken from after the others).</summary>
    internal static StoredChestRow StoredRow(ObjectID id, int x, int y, int n, bool routeCheck)
    {
        var r = new StoredChestRow { Item = id.ToString(), X = x, Y = y, N = n };
        if (n <= 0) return r;
        r.InMain = AIBasePlanPlace.InMain(new int2(x, y));
        if (!r.InMain) return r;
        r.NoRoute = routeCheck && AIChestWay.Of(new int2(x, y)).NoWay;
        r.MayTake = AIShare.ChestTakeAllowed(r.Item, x, y, n, 1, out _);
        if (r.MayTake > 0) r.HostUsing = AIHostUse.Using(AIBaseTidyRun.HostUse(), x, y, 1, 1);
        return r;
    }
    // A take of a stored chest item that could not walk to the chest: a walk failure at the chest's cell in the member's failure memory
    // (StoredRow's NoRoute reads it: the take line and ChestTarget take from that chest after the others for a while; a take inside another
    // run too). Sorting on only (off: as before)
    internal static int StoredTakeNoRoute(World server, ObjectID item, int2 tile, WalkFailWords walk = null, SkillEnd end = SkillEnd.None, string logKey = null)
    {
        if (!AITestSwitches.ChestSortActive || !IsChestItem(server, item)) return -1;
        int id = AIWayLayer.Memory.NoteTakeWalk(tile, walk != null ? walk.Reason : "상자로 가지 못함", walk, end, logKey);
        AIPlayerSpikeMod.Log($"BASE: stored {item} at chest ({tile.x},{tile.y}): no way there — left out for a while");
        return id;
    }

    // ------------------------------------------------------------------ goals

    // Store: done when the bag has nothing (of the goal's kind) left to store. Home: done within HomeArrive of base.
    public static bool GoalDone(World server, Entity player, out string text)
    {
        text = "";
        var g = AIBrain.Goal;
        if (g.kind == GoalKind.Store)
        {
            if (Storable(server, player, g.item).Count > 0) return false;
            if (AIBody.Current is StoreSkill && AIBody.Current.Status == SkillStatus.Running) return false;   // let it note what the chest holds now
            text = "가방의 넣을 것을 모두 넣음";
            return true;
        }
        if (g.kind == GoalKind.Home)
        {
            if (!ArrivedAtBase(server, player, out float d)) return false;
            text = $"기지 {BaseText} 도착({d:F1}칸)";
            return true;
        }
        return false;
    }

    public static string StallNote(World server, Entity player)
    {
        var pos = AIBody.Pos(server, player);
        var bc = BaseChests();
        return $"기지 {BaseText} {BaseDist(pos):F0}칸, 기지 상자 {bc.Count}개{(bc.Count > 0 ? $"({string.Join("; ", bc.ConvertAll(c => ChestText(c, pos)))})" : "")}, 만들 수 있는 상자 {ChestItem(server, player)}, 준비: {AIBrain.PrepNote}";
    }

    // Nearest walkable tile the AI knows (seen now or before) within 3 tiles of the base tile (the core itself blocks
    // its tiles).
    // 제작대-놓기 §2.2 (실게임3 원인 B, "no known walkable tile within 3 of base" 96~98칸 밖): up to 6 tiles, then a walkable
    // tile within 3 the AI has not seen (the walk plan then says what it does not know: "본 적 없는 칸" etc.).
    internal static bool BaseStand(World server, Entity player, out int2 stand) => StandNear(server, player, BaseTile, out stand);

    internal static bool StandNear(World server, Entity player, int2 centre, out int2 stand)
    {
        if (StandNear(server, player, centre, 6, true, out stand)) return true;
        if (StandNear(server, player, centre, 3, false, out stand)) { AIPlaceGoal.LogChanged("basestand", $"BASE: no known walkable tile within 6 of ({centre.x},{centre.y}); a walkable tile not seen yet ({stand.x},{stand.y}) is the stand"); return true; }   // 검수 S5: once per change
        return false;
    }

    private static bool StandNear(World server, Entity player, int2 centre, int maxR, bool knownOnly, out int2 stand)
    {
        stand = centre;
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        // 반복오류 C: a tile an object stands on (the tile map says walkable) is no stand — the walk could never end on it
        HashSet<int2> objects; try { objects = AIObjects.BlockedInView(server, player, out _); } catch { objects = new HashSet<int2>(); }
        float best = float.MaxValue; bool found = false;
        for (int r = 0; r <= maxR && !found; r++)
            for (int x = -r; x <= r; x++)
                for (int y = -r; y <= r; y++)
                {
                    if (math.max(math.abs(x), math.abs(y)) != r) continue;
                    var t = centre + new int2(x, y);
                    if (knownOnly && !(AIVision.CanSee(me, t) || AITravel.Known(t)) || !tr.Walkable(t) || objects.Contains(t) && !AIEdge.IsWalkDoorTile(t)) continue;
                    float d = math.distance(me.xz, (float2)t);
                    if (d < best) { best = d; stand = t; found = true; }
                }
        return found;
    }

    // ------------------------------------------------------------------ candidates (added to the craft list in BuildCandidates)


    private const int RouteTriesPerDecision = 8;   // route searches spent per decision on the off-screen chest walk
    private static bool InViewChest(List<ChestView> inView, ChestMem c) => inView.Exists(x => math.all(AIBody.TileOf(x.pos) == c.tile) && x.id == c.id);
    // Every known chest is shared: nearest first, whoever placed it.
    private static List<ChestMem> NearestFirst(List<ChestMem> chests, float3 pos)
    {
        var l = new List<ChestMem>(chests);
        l.Sort((a, b) => math.distance(pos.xz, (float2)a.tile).CompareTo(math.distance(pos.xz, (float2)b.tile)));
        return l;
    }
    // Read-only check for whether a non-named store goal has a chest-prep or base-plan alternative ready without mutating state.
    internal static bool HasStorePrepAlternative(World server, Entity player, AIObservation o, AIGoal g)
    {
        if (g == null || !g.IsReal || g.kind != GoalKind.Store || AIChestAreas.GoalChest(g.where, out _)) return false;
        try
        {
            var bag = Storable(server, player, g.item);
            if (bag.Count == 0) return false;
            float3 pos = o != null ? o.pos : AIBody.Pos(server, player);
            bool baseWords = AIInventory.IsBaseWhere(g.where);
            if (StoreAwayFromBase(g, pos))
            {
                if (BaseStand(server, player, out int2 stand) && AIBrain.CanUseApproachPlan(AIBrain.PlanC(server, player, stand, out _)))
                    return true;
                return false;
            }
            ObjectID ci = ChestItem(server, player);
            if (ci == ObjectID.None) return false;
            AIBody.InventoryCounts(server, player).TryGetValue(ci, out int haveChest);
            var inView = ChestsInView(server, player);
            bool baseRoom = BaseRoomForStore(server, player, bag, g.where, () => StoreRoomChests(g.where).Exists(m2 => !AIChestWay.Of(m2.tile).NoWay && MayStoreKnownChest(server, player, m2, bag, inView)));
            if (baseRoom) return false;
            if (!AIShare.ChestPrepPlaceOk(server, player, ci)) return false;
            if (haveChest > 0)
            {
                var pp = AIBasePlanPlace.ProbePlanSlot(server, player, ci);
                if (pp.Handled) return pp.CanActNow || pp.RouteSteps >= 0 || pp.Waiting;
                var boundary = baseWords ? StoreSpotTiles(AIBody.TileOf(pos), AIPlaceSpot.SearchR + 3, InMainBase) : null;
                var opts = AIPlaceSpot.Candidates(server, player, ci, "상자 놓기", "", true, out _, out _, false, null, false, null, false, boundary, baseWords ? "본 기지 범위" : null);
                if (opts.Count > 0) return true;
            }
            if (AITestSwitches.ChestSortActive && AIChestSort.ChestFrom(haveChest, true, StoredChestKnown(ci)) == AIChestSort.FromChest)
            {
                foreach (var c in KnownChests())
                {
                    if (!StoredChestOk(c, ci)) continue;
                    if (InViewChest(inView, c)) return true;
                    var stands = AIInventory.ChestStands(server, player, c, out _);
                    if (AIBrain.CanUseApproachPlan(AIApproach.FirstCached(server, player, stands, out _, out _))) return true;
                }
            }
            return false;
        }
        catch { return false; }
    }

    public static List<AICandidate> Candidates(World server, Entity player, AIObservation o, string curKey, AIGoal asGoal = null)
    {
        var res = new List<AICandidate>();
        var g = asGoal ?? AIBrain.Goal;
        float3 pos = o.pos;
        float bd = BaseDist(pos);
        var inView = ChestsInView(server, player);

        // go home (home goal; store goal while away from base)
        // D6 (2026-11-10 가방상자-결함수정): c3a02efd removed the base-radius range and with it the store goal's walk home; a
        // store goal that names the base (where "base" / "base:<area>") offers the walk again while away from the base
        // 보관base-통합 (A7): a base-words store walks home only while outside the main base's range (StoreAwayFromBase) — inside it the
        // store's chests are right here (BaseWhereChest), no walk to the core point
        if (asGoal == null) S.homeBlocked = "";
        if ((g.kind == GoalKind.Home && bd > HomeArrive) || (g.kind == GoalKind.Store && StoreAwayFromBase(g, pos) && bd > HomeArrive))
        {
            if (BaseStand(server, player, out int2 st))
            {
                string k = $"dig:{st.x},{st.y}";
                if (k != curKey)
                {
                    var plan = AIBrain.PlanC(server, player, st, out string why);
                    if (plan != null)
                    {
                        var edgeH = AIPlaceGoal.DigEdge(plan);
                        var homeEdgeOk = edgeH.ConvertAll(q => new int2(q.t.x, q.t.y));
                        var homeWalk = AIApproach.WalkCandidate(st, "기지", true);
                        homeWalk.digEdgeOk = homeEdgeOk;
                        res.Add(homeWalk);
                    }
                    else
                    {
                        AIPlaceGoal.LogChanged("baseroute", $"BASE: no route to base stand ({st.x},{st.y}): {why}");
                        if (asGoal == null) S.homeBlocked = $"기지 옆 설 칸 ({st.x},{st.y})까지 아는 길 없음: {why}";   // ⑦ mate #470: said only in the log
                    }
                }
            }
            else
            {
                AIPlaceGoal.LogChanged("basestand", $"BASE: no walkable tile within 6 (known) or 3 (any) of base {BaseText}");
                if (asGoal == null) S.homeBlocked = $"기지 {BaseText} 둘레 6칸 안에 설 수 있는 칸을 모름";
            }
        }

        // store into a base chest in view (that may have room)
        if (g.kind == GoalKind.Store)
        {
            var bag = Storable(server, player, g.item);
            if (bag.Count > 0)
            {
                int n = 0;
                // Every remembered chest is shared (2026-11-08). Any seen chest is offered with its real owner and place (review-2 N1);
                // a base-words store keeps to the main base's range (StoreChestFor → AIInventory.BaseWhereChest, 보관base-통합 A8: no stand
                // at the core first — AIInventory.AtBaseFor, the one gate, is open for a store)
                bool baseWords = AIInventory.IsBaseWhere(g.where);
                // 상자-후보-기지밖 (2026-11-25, 사용자 결정): sorting on — a store naming no chest or area offers no chest outside every world
                // base (main base, outposts: AIChestSort.StoreChestOffered), in view or remembered. Off: nothing read here (as before)
                bool sortOn = AITestSwitches.ChestSortActive;
                bool namedWhere = sortOn && AIChestSort.StoreNamesPlace(g.where, AIInventory.IsBaseWhere(g.where));
                var eligible = new List<(ChestView c, ChestMem m)>();
                foreach (var c in inView)
                {
                    var m = Own(c);
                    if (m == null) continue;   // not remembered yet (Observe remembers every seen chest)
                    if (!StoreChestFor(server, g, m, sortOn, namedWhere)) continue;   // 기지 선택 검수 중요 1 · 상자-후보-기지밖 A · K5 3-7 1
                    if (!AIInventory.AtBaseFor(server, player, g.where, true)) continue;   // 보관base-통합 A8: the one gate (open for a store)
                    if (!MayStoreKnownChest(server, player, m, bag, inView)) continue;
                    if ("store:" + c.entity.Index == curKey) continue;
                    eligible.Add((c, m));
                }
                // Many chests in view (a warehouse): one choice per area, its nearest chest, never a cut list; every chest
                // stays choosable through the life tree's storage branch (area → chest).
                // Review-3 R3: the areas are the life tree's own first-step areas (all remembered chests), so the area id
                // and count named here are the ones the tree shows.
                var offered = new List<((ChestView c, ChestMem m) x, AIChestAreas.Area<ChestMem> area)>();
                var treeAreas = eligible.Count > AIChestAreas.SplitAbove ? AIChestAreas.Split(KnownChests(), c => c.tile, null) : null;   // 기지 자원 원칙 1c: the life tree's own chests (#12)
                if (treeAreas == null) foreach (var x in eligible) offered.Add((x, null));
                else foreach (var a in treeAreas)
                {
                    var inA = eligible.FindAll(x => AIChestAreas.Within(new List<ChestMem> { x.m }, c => c.tile, a.id).Count == 1);
                    if (inA.Count == 0) continue;
                    var best = inA[0]; foreach (var x in inA) if (x.c.dist < best.c.dist) best = x;
                    offered.Add((best, a));
                }
                foreach (var (x, _) in offered)
                {
                    var c = x.c;
                    n++;
                    res.Add(new AICandidate { kind = "store", key = "store:" + c.entity.Index, entity = c.entity, tile = AIBody.TileOf(c.pos), itemId = g.item, progress = true });
                }
                // a base chest the AI remembers (that may have room) but cannot see from here: walk next to it
                int routeTries = 0;
                if (n == 0)
                {
                    bool designated = AIChestSort.StoreNamesPlace(g.where, baseWords);
                    foreach (var m in NearestFirst(KnownChests(), pos))   // every known (shared) chest, nearest first; 기지 자원 원칙 검수 review-fix 중-2: with basestock.on a base chest is the table's (BaseChests' set)
                    {
                        if (!StoreChestFor(server, g, m, sortOn, namedWhere)) continue;   // 기지 선택 검수 중요 1 · 상자-후보-기지밖 A · K5 3-7 4 (재검수 새4): no walk to another base / outside / the sorted base
                        if (!MayStoreKnownChest(server, player, m, bag, inView)) continue;
                        if (inView.Exists(x => math.all(AIBody.TileOf(x.pos) == m.tile))) continue;
                        var stands = AICraft.StandTilesFor(server, player, new AIMemory.Station { id = m.id, tile = m.tile });
                        var plan = AIApproach.FirstCached(server, player, stands, out int2 st, out string why);
                        if (AIWayLayer.Memory.PlanResult(m.tile, plan, $"chest:{m.tile.x},{m.tile.y}", ref why) == WayPlanSays.None) plan = null;   // a pocket's first leg is no way to the chest
                        if (plan == null) { AIChestWay.NotFound(m.tile, AIBody.TileOf(pos), why); AIPlayerSpikeMod.Log($"BASE: remembered chest ({m.tile.x},{m.tile.y}): no route ({why})"); if (++routeTries >= RouteTriesPerDecision) break; continue; }   // a per-decision route budget, not a choice cap
                        if (!designated && AIWayLayer.Memory.SkipPartialPlanNone(m.tile, plan)) continue;
                        if (AIChestWay.Reaches(plan)) AIChestWay.PlanFound(m.tile);   // route planning clears PlanNone only while preserving walk-failure records
                        string k = $"dig:{st.x},{st.y}";
                        if (k == curKey) { n++; break; }
                        if (designated) AIWayLayer.Memory.InRangePlanNone(m.tile);   // the read of the way memory (it lets a checked record go)
                        res.Add(AIApproach.WalkCandidate(st, $"기억한 상자 {m.id}", true, WalkTargetKind.Chest));
                        n++;
                        break;
                    }
                }
                // no chest with room at base: place one from the bag (making one is the preparation path's step)
                ObjectID ci = ChestItem(server, player);
                AIBody.InventoryCounts(server, player).TryGetValue(ci, out int haveChest);
                // 상자-후보-기지밖 (E): 'a base chest with room' — sorting on and the roles deciding: a role chest takes a storable item
                // (BaseRoomForStore); else the count as before. Read once, only when a line below asks (off: the same one read as before)
                bool? baseRoom = null;
                bool BaseRoom() => baseRoom ??= BaseRoomForStore(server, player, bag, g.where, () => StoreRoomChests(g.where).Exists(m2 => !AIChestWay.Of(m2.tile).NoWay && MayStoreKnownChest(server, player, m2, bag, inView)));
                // 보관base-통합 (A10): the chest is placed round where I stand (AIPlaceSpot) — a base-words store places it only inside the main
                // base's range (outside it the home walk above comes first): a chest placed elsewhere would be no chest of its goal (no progress)
                bool placeHere = !StoreAwayFromBase(g, pos);
                if (AIChestAreas.GoalChest(g.where, out _)) placeHere = false;
                if (n == 0 && ci != ObjectID.None && haveChest > 0 && placeHere && !BaseRoom())   // 검수 review-3 H3
                    if (AIShare.ChestPrepPlaceOk(server, player, ci))   // 상자분류정리 K3 3-7 2: not while another member is placing a chest at this base (always true off; the line above as it was)
                    // 보관base-통합 검수 사소 1: a base-words store — the spot itself inside the main base's range too (not only where I
                    // stand): a chest placed past the range edge would be no chest of its goal and another would be placed (StoreSpotTiles)
                    AIPlaceSpot.AddUnique(res, AIPlaceSpot.Candidates(server, player, ci, "상자 놓기",
                        baseWords ? $"까닭: 지금 보이는 상자 중 넣을 수 있는 것이 없고, 본 기지 범위 안에 자리 있는 기억한 상자도 없음. 지금 본 기지 범위 안(기지 기준점에서 {bd:F0}칸). 놓인 상자가 보이는지로 확인."
                                  : $"까닭: 지금 보이는 상자 중 넣을 수 있는 것이 없고, 월드 기지(본 기지·전초기지) 안에 자리 있는 기억한 상자도 없음. 기지에서 {bd:F0}칸. 놓인 상자가 보이는지로 확인.", true, out _, out _, true, null, false, null, true,
                        baseWords ? StoreSpotTiles(AIBody.TileOf(pos), AIPlaceSpot.SearchR + 3, InMainBase) : null, baseWords ? "본 기지 범위" : null));   // no spot: the reason goes to the blocked targets (AIPlaceSpot.TakeNoSpot)
                // 가방 남김 기본값 후속 (2026-11-24, 위험 2): sorting on and no chest in the bag — one a main-base chest holds is taken out first (the
                // line above places it next); none stored or reachable: ChestTarget makes one as before. Off: nothing here (the old table keeps chests)
                if (AITestSwitches.ChestSortActive && n == 0 && ci != ObjectID.None && AIChestSort.ChestFrom(haveChest, true, StoredChestKnown(ci)) == AIChestSort.FromChest
                    && placeHere && !BaseRoom()   // 보관base-통합 A10: taken out to be placed here — not outside the main base's range for a base-words store
                    && AIShare.ChestPrepPlaceOk(server, player, ci))
                    foreach (var t in ItemTakeCandidates(server, player, o, curKey, id => id == ci, 1, $"넣을 자리 있는 상자가 없어 상자에 넣어 둔 {ci}를 꺼내 놓음(새로 만들지 않음)", true, c => StoredChestOk(c, ci)))
                    {
                        if (t.kind == "take") t.targetLabel = AIChestSort.StoredChestTakeLabel;   // kept by the bag surface: the ① rules' chest preparation
                        res.Add(t);
                    }
            }
        }

        // take crafting materials the preparation path is missing out of an own chest the AI knows holds them
        // a query for another goal (AIInventory's explicit-base walk asks with a Home goal) adds no material takes (merge review L-5: live)
        foreach (var miss in asGoal != null ? new List<(ObjectID id, int n)>() : S.missing)
        {
            NoteNeed(new[] { miss.id }, miss.n, $"{(S.missingFor.TryGetValue(miss.id, out string forWhat) ? forWhat : "만들 것의")} 재료 {miss.n}개 모자람", "material:" + miss.id);   // 권장 문구 1   // 상자 트리: said on the tree
            int materialFails = 0;
            foreach (var c in NearestFirst(KnownChests(), pos))   // 기지 자원 원칙 1c: with basestock.on a base chest is the table's
            {
                if (c.openedUnix == 0 || !c.items.TryGetValue(miss.id, out int has) || has <= 0) continue;
                if (materialFails >= RouteTriesPerDecision && !InViewChest(inView, c)) continue;
                if (TakeOrGo(server, player, c, miss.id, math.min(has, miss.n), has, inView, pos, curKey, $"만들 것의 재료가 {miss.n}개 모자람", true, res, out bool noRouteM)) break;
                if (noRouteM) materialFails++;   // review-4/5: only a missing route spends the budget
            }
        }
        if (res.Count > 0) AIPlayerSpikeMod.Log($"BASE: candidates {res.Count}: {string.Join(" | ", res.ConvertAll(c => c.key))}");
        return res;
    }

    // One option for getting `take` of `id` out of own chest c: "take" when it is in view, else "go to the remembered
    // chest". False when neither could be offered; noRoute says whether that was a missing route (the only failure the
    // per-decision route budget counts, review-5 G2). A second food of a chest already offered as a walk joins that walk's text.
    private static bool TakeOrGo(World server, Entity player, ChestMem c, ObjectID id, int take, int has, List<ChestView> inView, float3 pos, string curKey, string why, bool progress, List<AICandidate> res, out bool noRoute, Action<bool, string> note = null)
    {
        noRoute = false;
        var v = inView.Find(x => math.all(AIBody.TileOf(x.pos) == c.tile) && x.id == c.id);
        if (v != null)
        {
            string k = $"take:{v.entity.Index}:{id}";
            if (k == curKey) { note?.Invoke(true, ""); return false; }
            res.Add(new AICandidate { kind = "take", key = k, entity = v.entity, tile = c.tile, itemId = id, itemCount = take, progress = progress });
            return true;
        }
        var stands = AICraft.StandTilesFor(server, player, new AIMemory.Station { id = c.id, tile = c.tile });
        var plan = AIApproach.FirstCached(server, player, stands, out int2 st, out string w);
        if (AIWayLayer.Memory.PlanResult(c.tile, plan, $"chest:{c.tile.x},{c.tile.y}", ref w) == WayPlanSays.None) plan = null;   // a pocket's first leg is no way to the chest
        if (plan == null) { AIChestWay.NotFound(c.tile, AIBody.TileOf(pos), w); AIPlayerSpikeMod.Log($"BASE: remembered chest ({c.tile.x},{c.tile.y}) with {id}: no route ({w})"); noRoute = true; note?.Invoke(false, w ?? ""); return false; }
        if (AIWayLayer.Memory.SkipPartialPlanNone(c.tile, plan)) { noRoute = false; note?.Invoke(false, AIChestWay.Of(c.tile).Why ?? ""); return false; }
        string kd = $"dig:{st.x},{st.y}";
        if (kd == curKey) { note?.Invoke(true, ""); return false; }
        var same = res.Find(x => x.key == kd);
        if (same != null) return true;
        res.Add(AIApproach.WalkCandidate(st, $"기억한 상자 {c.id}", progress, WalkTargetKind.Chest));
        return true;
    }

    // Items of a kind (`want`) out of an own chest seen holding them (먹거리 자급 2: seeds for the field): the kind with
    // the most in one chest, up to `max`; one option ("take" in view, else "go to the remembered chest").
    // chestOk (가방 남김 기본값 후속, 2026-11-24): only these chests (null: every known chest, as before)
    public static List<AICandidate> ItemTakeCandidates(World server, Entity player, AIObservation o, string curKey, Predicate<ObjectID> want, int max, string why, bool progress, Func<ChestMem, bool> chestOk = null)
        => ItemTakeCandidates(server, player, o, curKey, want, max, why, progress, chestOk, out _, out _, out _);

    internal static List<AICandidate> ItemTakeCandidates(World server, Entity player, AIObservation o, string curKey, Predicate<ObjectID> want, int max, string why, bool progress, Func<ChestMem, bool> chestOk, out bool anyRunning, out bool budgetExhausted, out string noRouteWhy)
    {
        anyRunning = false; budgetExhausted = false; noRouteWhy = "";
        var res = new List<AICandidate>();
        var best = new List<(ChestMem c, ObjectID id, int has)>();
        foreach (var c in KnownChests())   // 기지 자원 원칙 1-2: with basestock.on a base chest is the table's; off: the memory
        {
            if (c.openedUnix == 0) continue;
            if (chestOk != null && !chestOk(c)) continue;
            foreach (var kv in c.items) if (kv.Value > 0 && want(kv.Key)) best.Add((c, kv.Key, kv.Value));
        }
        if (best.Count == 0) return res;
        NoteNeed(best.ConvertAll(b => b.id), max, (why ?? "").TrimEnd('.'), "item:" + string.Join(",", best.ConvertAll(b => b.id.ToString())));   // 상자 트리: said on the tree
        best.Sort((a, b) =>
        {
            bool na = AIChestWay.Of(a.c.tile).NoWay, nb = AIChestWay.Of(b.c.tile).NoWay;
            if (na != nb) return na ? 1 : -1;
            return b.has != a.has ? b.has.CompareTo(a.has) : math.distance(o.pos.xz, (float2)a.c.tile).CompareTo(math.distance(o.pos.xz, (float2)b.c.tile));
        });
        var inView = ChestsInView(server, player);
        int itemFails = 0;
        foreach (var b in best)
        {
            if (!InViewChest(inView, b.c))
            {
                var cw = AIChestWay.Of(b.c.tile);
                if (cw.NoWay)
                {
                    if (noRouteWhy == "" && !string.IsNullOrEmpty(cw.Why)) noRouteWhy = cw.Why;
                    continue;
                }
                if (itemFails >= RouteTriesPerDecision) { budgetExhausted = true; continue; }
            }
            bool runningI = false; string routeWhyI = "";
            if (TakeOrGo(server, player, b.c, b.id, math.min(max, b.has), b.has, inView, o.pos, curKey, why, progress, res, out bool noRouteI, (r, rw) => { runningI = r; routeWhyI = rw; })) break;
            if (runningI) anyRunning = true;
            if (noRouteI) { itemFails++; if (noRouteWhy == "" && !string.IsNullOrEmpty(routeWhyI)) noRouteWhy = routeWhyI; }   // review-4/5: only a missing route spends the budget
            else if (!runningI && noRouteWhy == "" && !string.IsNullOrEmpty(routeWhyI)) noRouteWhy = routeWhyI;
        }
        return res;
    }

    private const int PromptChestsMax = 8;   // chests detailed on the action-selection line (as ItemsText's items)
    // One line for the action-selection input (only when base or chests matter for this decision).
    public static string PromptLine(World server, Entity player, AIObservation o)
    {
        var g = AIBrain.Goal;
        if (g.kind != GoalKind.Store && g.kind != GoalKind.Home && S.missing.Count == 0) return "";
        // the known chests (shared, whoever placed them), nearest first; the line does not call them base chests — one may lie far
        // outside the base, each says its own distance from here
        var bc = NearestFirst(KnownChests(), o.pos);
        var sb = new StringBuilder();
        sb.Append($"기지: {BaseText}, 여기서 {BaseDist(o.pos):F0}칸(기지 좌표는 귀환 기준점). 아는 상자 {bc.Count}개(모두 공용, 기지 밖 것 포함, 각 상자의 거리는 여기서)");
        if (bc.Count > 0) sb.Append($"({string.Join("; ", bc.GetRange(0, math.min(bc.Count, PromptChestsMax)).ConvertAll(c => ChestText(c, o.pos)))}{(bc.Count > PromptChestsMax ? $"; 가까운 {PromptChestsMax}개만 적음" : "")})");
        if (g.kind == GoalKind.Store) sb.Append($". 가방에서 넣을 것: {StorableText(Storable(server, player, g.item))}");
        if (S.homeBlocked != "") sb.Append($". 기지로 가기 선택지 없음 — {S.homeBlocked}");   // 선택지 사실 결함 ⑦
        sb.Append('.');
        return sb.ToString();
    }

    // ------------------------------------------------------------------ /ai base

    // 제작쪽 실기결함 2: the world's bases, whichever member the command names (one set per world):
    //   /ai base 여기 (the main base to the host's tile) · /ai base 해제|코어 (the main base back to the core)
    //   /ai base 전초기지 여기 (an outpost at the host's tile) · /ai base 전초기지 해제 (the outpost nearest the host goes)
    //   /ai base [목록] (the list, this member's distance and base chests)
    public const string CommandHelp = "/ai base 여기|해제 · /ai base 전초기지 여기|해제 · /ai base 목록";
    public static void Command(World server, Entity player, string[] parts)
    {
        string a = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        string b = parts.Length >= 4 ? parts[3].ToLowerInvariant() : "";
        // 기지범위LLM S4 C7 (설계 11.3): '/ai base 범위 …' with the switch on (off — basearea.off: the list below, as before)
        if (a == "범위" && AIBaseArea.On) { AIBaseArea.HostCommand(server, player, parts); return; }
        // 기지 설계 B8a: '/ai base 설계 [다시]' with the switch on (off — baseplan.off: the list below, as before)
        if (a == "설계" && AIBasePlan.On) { AIBasePlan.HostCommand(server, player, parts); return; }
        if (a == "옮기기" && AIBasePlan.On) { AIBasePlan.MoveHostCommand(server, player, parts); return; }   // 기지 설계 ②단계 N7: '/ai base 옮기기 다시'
        if (a == "캐기" && AIBasePlan.On) { AIBasePlan.DigHostCommand(server, player, parts); return; }   // 기지 넓히기 W2 (2.8): '/ai base 캐기 [멈춤]'
        // 기지 설계 B10 (4.2 F5): '/ai base 밭 [다시]' with the switch on (off: the list below, as before)
        if (a == "밭" && AIBasePlan.On) { AIBasePlan.FarmHostCommand(server, player, parts); return; }
        float3 me = AIBody.Pos(server, player);
        bool outpost = a == "전초기지" || a == "전초" || a == "outpost";
        bool here = (outpost ? b : a) == "여기" || (outpost ? b : a) == "here";
        bool off = (outpost ? b : a) == "해제" || (outpost ? b : a) == "빼기" || (outpost ? b : a) == "remove" || !outpost && (a == "코어" || a == "core");
        if (here || off)
        {
            string act = outpost ? (here ? AIWorldBaseRules.AddOutpost : AIWorldBaseRules.RemoveOutpost) : AIWorldBaseRules.MoveMain;
            int2 h = AIBody.TileOf(AIBody.HostPosition(server, player));
            var c = ChangeWorldBase(server, player, act, h, !outpost && off, float.MaxValue, $"/ai base by the host at ({h.x},{h.y})");
            AIPlayerSpikeMod.Reply(c.Changed ? $"월드 기지: {AIWorldBaseRules.DoneText(c)} — {WorldBasesText}" : $"월드 기지 그대로({AIWorldBaseRules.KeepText(c)}) — {WorldBasesText}");
            return;
        }
        var bc = BaseChests();
        var sb = StandingBase(me);
        string txt = $"월드 기지: {WorldBasesText} · {AIAgent.Cur.Name}: 본 기지에서 {BaseDist(me):F0}칸{(sb.main ? "" : $", 지금 전초기지 ({sb.x},{sb.y}) 안")} · 기지 상자 {bc.Count}개{(bc.Count > 0 ? ": " + string.Join(" / ", bc.ConvertAll(c => ChestText(c, me))) : "")} · 가방에서 넣을 것 {StorableText(Storable(server, player, ObjectID.None))}";
        AIPlayerSpikeMod.Log("BASE: " + txt);
        AIPlayerSpikeMod.Reply(txt + " · 바꾸기: " + CommandHelp);
    }

    // Evaluates whether an edible item's consumed conditions are free of negative debuffs and HP harm.
    internal static bool IsSafeEdibleConditions(World server, ObjectID id, int variation, ConditionsTable condTable, out bool heals)
        => CheckEdibleEffects(server, id, variation, condTable, false, out heals, out _, out _, out _);

    // Evaluates an uncooked edible item once for both safety and timed buff potion effect text.
    internal static (bool safe, string buffEffect) EvalUncookedEdible(World server, ObjectID id, int variation, ConditionsTable condTable)
    {
        if (server == null || condTable == null) return (false, "");
        if (!CheckEdibleEffects(server, id, variation, condTable, false, out bool heals, out _, out int hunger, out var buffConds, collectBuffs: true))
            return (false, "");
        AIReportVitals.TryFormatBuffPotionSpec(true, false, hunger, heals, false, buffConds, out string effectText);
        return (true, effectText ?? "");
    }

    private static bool CheckEdibleEffects(World server, ObjectID id, int variation, ConditionsTable condTable,
        bool cooked, out bool heals, out bool known, out int hunger, out List<BuffCondInput> buffConds, bool collectBuffs = false)
    {
        heals = false;
        known = false;
        hunger = 0;
        buffConds = null;
        if (server == null || condTable == null) return false;
        var raw = cooked
            ? new List<(ConditionID id, int value, float duration)>()
            : AIItems.ConsumedConditions(server, id, variation);
        if (cooked)
            foreach (var effect in AICook.Effects(server, id, variation, true))
                raw.Add((effect.Key, effect.Value, 0f));
        if (raw == null || raw.Count == 0) return true;
        known = true;
        var conds = new List<(string id, int value, float duration)>(raw.Count);
        List<BuffCondInput> collected = collectBuffs && !cooked ? new List<BuffCondInput>(raw.Count) : null;
        for (int ci = 0; ci < raw.Count; ci++)
        {
            var (condition, value, duration) = raw[ci];
            var cinfo = condTable.GetConditionInfo(condition);
            if (cinfo.isNegative) return false;
            if (condition == ConditionID.HungerAddition) hunger += value;
            string cname = condition.ToString();
            conds.Add((cname, value, duration));
            if (collected != null)
                collected.Add(new BuffCondInput((int)condition, cname, value, duration, cinfo.isNegative, cinfo.isPermanent));
        }
        StepFeedRule.Effects(conds, out _, out _, out heals, out bool hurts);
        if (!hurts && collected != null) buffConds = collected;
        return !hurts;
    }

    internal static (bool known, bool safeHeal, bool food) InspectBagSupply(World server, ConditionsTable table,
        string item, int variation, bool healCandidate)
    {
        if (!IdOf(item, out var id)) return default;
        var info = PugDatabase.GetObjectInfo(id, variation);
        bool cooked = (info == null || info.objectType == ObjectType.Eatable) && AICook.IsCookedFood(server, id, variation);
        if (info == null && cooked) info = PugDatabase.GetObjectInfo(id);
        if (info == null) return default;
        if (info.objectType != ObjectType.Eatable) return (true, false, false);
        if (cooked)
        {
            var primary = CookedFoodCD.GetPrimaryIngredientFromVariation(variation);
            var secondary = CookedFoodCD.GetSecondaryIngredientFromVariation(variation);
            if (!AICook.IsIngredient(server, primary, out var dish) || !AICook.MatchesDishVariant(server, dish, id)
                || !AICook.IsIngredient(server, secondary)) return default;
        }
        if (!CheckEdibleEffects(server, id, variation, table, cooked, out bool heals, out bool known, out int hunger, out _) || !heals)
            return (known, false, false);
        if (!cooked && !healCandidate) return default;
        return (true, true, hunger > 0);
    }

    // Counts carried edible items that are safe to eat (excludes harmful or negative-condition foods).
    internal static int CountSafeBagEdible(World server, IList<(ObjectID id, int variation, int count, int hunger, string heal)> bagFood,
        Dictionary<(ObjectID, int), (bool safe, string buffEffect)> edibleCache = null)
    {
        if (bagFood == null || bagFood.Count == 0) return 0;
        var condTable = ConditionsTable.GetTable();
        if (condTable == null)
        {
            int rawTotal = 0;
            for (int i = 0; i < bagFood.Count; i++) rawTotal += Math.Max(0, bagFood[i].count);
            return rawTotal;
        }
        int safeTotal = 0;
        for (int i = 0; i < bagFood.Count; i++)
        {
            var f = bagFood[i];
            if (f.count <= 0) continue;
            bool safe;
            if (edibleCache != null && edibleCache.TryGetValue((f.id, f.variation), out var cached))
            {
                safe = cached.safe;
            }
            else
            {
                safe = IsSafeEdibleConditions(server, f.id, f.variation, condTable, out _);
                if (edibleCache != null) edibleCache[(f.id, f.variation)] = (safe, "");
            }
            if (safe) safeTotal += f.count;
        }
        return safeTotal;
    }

    // Single read-only scan over confirmed base chests for healing foods, safe raw edible foods, and timed buff potions.
    internal static void CaptureConfirmedBaseChestFoods(
        World server,
        IList<ChestMem> mems,
        IList<StockChest> stockChests,
        IList<ShareBase> bases,
        Func<ShareBase, float, float, bool?> baseAreaHook,
        bool wantHeal,
        bool wantEdible,
        bool wantBuff,
        RecoverySupplyFact supply,
        out List<BaseChestHealFood> healFoods,
        out List<BaseChestHealFood> edibleFoods,
        out List<BuffPotionFact> buffPotions,
        out bool baseChestEdibleChecked)
    {
        healFoods = null;
        edibleFoods = null;
        buffPotions = null;
        baseChestEdibleChecked = false;
        if (server == null || (!wantHeal && !wantEdible && !wantBuff && supply == null)) return;
        if (mems == null || mems.Count == 0 || bases == null || bases.Count == 0) return;

        var condTable = ConditionsTable.GetTable();
        var itemCache = new Dictionary<ObjectID, (bool safeHeal, bool safeEdible, bool isCooked, string buffEffect)>();
        var healEntries = wantHeal ? new List<BaseChestHealInput>() : null;
        var edibleEntries = wantEdible ? new List<BaseChestHealInput>() : null;
        var supplyEntries = supply != null ? new List<BaseChestHealInput>() : null;
        var buffEntries = wantBuff ? new List<BaseChestHealInput>() : null;
        var buffEffects = wantBuff ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
        bool anyConfirmedChest = false;
        bool hasUncheckedEdible = condTable == null;

        for (int i = 0; i < mems.Count; i++)
        {
            var m = mems[i];
            if (m == null) continue;
            var chest = stockChests != null && i < stockChests.Count ? stockChests[i] : null;
            if (chest != null && chest.Way.NoWay) continue;
            if (!AIBaseStockTake.ConfirmedTable(m.fromTable, m.tableFresh, m.openedUnix)) continue;
            int baseIndex = AIShareBases.IndexAt(bases, m.tile.x, m.tile.y, AIShareBases.R, baseAreaHook);
            if (baseIndex < 0) continue;
            bool supplyHere = supply != null && chest != null && chest.BaseId == supply.BaseId
                && bases[baseIndex].Id == supply.BaseId && chest.X == m.tile.x && chest.Y == m.tile.y;
            if (!wantHeal && !wantEdible && !supplyHere) continue;
            anyConfirmedChest = true;
            if (condTable == null || m.items == null || m.items.Count == 0) continue;

            foreach (var kv in m.items)
            {
                if (kv.Value <= 0) continue;
                var id = kv.Key;
                if (!itemCache.TryGetValue(id, out var eval))
                {
                    bool safeHeal = false, safeEdible = false, isCooked = false;
                    string buffEffect = "";
                    var info = PugDatabase.GetObjectInfo(id, 0);
                    if (info != null && info.objectType == ObjectType.Eatable)
                    {
                        isCooked = AICook.IsCookedFood(server, id, 0);
                        if (!isCooked && CheckEdibleEffects(server, id, 0, condTable, false, out bool heals, out _, out int hunger, out var buffConds, collectBuffs: wantBuff))
                        {
                            safeHeal = heals;
                            safeEdible = hunger > 0;
                            if (wantBuff)
                                AIReportVitals.TryFormatBuffPotionSpec(true, false, hunger, heals, false, buffConds, out buffEffect);
                        }
                    }
                    eval = (safeHeal, safeEdible, isCooked, buffEffect);
                    itemCache[id] = eval;
                }
                if (eval.isCooked) { hasUncheckedEdible = true; continue; }
                bool addHeal = wantHeal && eval.safeHeal;
                bool addEdible = wantEdible && eval.safeEdible;
                bool addSupply = supplyHere && eval.safeHeal;
                bool addBuff = wantBuff && supplyHere && !string.IsNullOrEmpty(eval.buffEffect);
                if (!addHeal && !addEdible && !addSupply && !addBuff) continue;
                string itemName = id.ToString();
                var input = new BaseChestHealInput { ItemId = itemName, InChest = kv.Value, OpenedUnix = m.openedUnix, Food = eval.safeEdible };
                try
                {
                    AIShare.ChestShareInfoReadOnly(itemName, m.tile.x, m.tile.y, out input.Shared, out input.BoardN, out input.MineUnseen, out input.SharedBudget);
                }
                catch (Exception e) when (!addHeal && !addEdible)
                {
                    AIPlayerSpikeMod.LogError("report: chest recovery share unavailable", e);
                    continue;
                }
                if (addHeal) healEntries.Add(input);
                if (addEdible) edibleEntries.Add(input);
                if (addSupply) supplyEntries.Add(input);
                if (addBuff)
                {
                    buffEntries.Add(input);
                    if (!buffEffects.ContainsKey(itemName)) buffEffects[itemName] = eval.buffEffect;
                }
            }
        }
        if (supply != null) supply.Chests = AIReportVitals.ChestSupply(supplyEntries);
        if (wantHeal) healFoods = AIReportVitals.SumBaseChestHealingFoods(healEntries, maxItems: 6);
        if (wantEdible) edibleFoods = AIReportVitals.SumBaseChestHealingFoods(edibleEntries, maxItems: 6);
        if (wantBuff && buffEntries.Count > 0)
        {
            var totals = AIReportVitals.SumConfirmedBaseChestItems(buffEntries);
            if (totals.Count > 0)
            {
                buffPotions = new List<BuffPotionFact>(totals.Count);
                foreach (var kv in totals)
                    buffPotions.Add(new BuffPotionFact
                    {
                        ItemId = kv.Key,
                        Count = kv.Value,
                        EffectText = buffEffects.TryGetValue(kv.Key, out var ef) ? ef : "",
                    });
                buffPotions.Sort((a, b) =>
                {
                    int d = b.Count.CompareTo(a.Count);
                    return d != 0 ? d : string.CompareOrdinal(a.ItemId, b.ItemId);
                });
            }
        }
        baseChestEdibleChecked = wantEdible && anyConfirmedChest && !hasUncheckedEdible;
    }
}

// AIFood — eating for hunger outside combat (생활-기지 piece 2 A; report: work/2026-11/2026-11-04-생활-기지/
// 2-먹고살기-조사.md, 3-먹기-합치기.md). Game rules (decompile): hunger 0-100 drops only with distance moved, 1 per 20
// tiles (HungerAndRunningSystem.cs:158-170); below 25 max health and attack drop (about -25% at 0, :178-205); 75+ gives
// "well fed" (+health / +attack, :206-237); respawn sets 70 (PlayerController.cs:6996). Eating adds the item's
// HungerAddition from GivesConditionsWhenConsumedBuffer (EatableSlotConsumeResultEvaluationSystem.cs:319).
// The combat eat option (AIBrain, healing items while health is not full) is unchanged; this adds "eat for hunger"
// options while no enemy is within combat range, and fetching food from an own chest when the bag has none. The model
// chooses (Decisions); EatSkill is the same skill the combat option uses.
public static class AIFood
{
    public const int EatBelow = 75;    // offer eating for hunger below this (75+ is already "well fed")
    public const int TakeBelow = 50;   // fetch food from an own chest below this when the bag has no hunger food
    public const string Rule = "배고픔은 0~100이고 움직일 때만 줄어듦(약 20칸에 1). 25 미만이면 최대 체력·공격력이 줄고(0이면 약 25% 감소), 75 이상이면 배부름(체력·공격력 조금 늘어남). 쓰러졌다 일어나면 70";

    private static readonly Dictionary<long, int> _hunger = new Dictionary<long, int>();

    // HungerAddition of eating one (0 = not an eatable that fills hunger). Uncooked value (cooked dishes use
    // conditionDataWhenCooked; not handled yet).
    public static int HungerAdd(World server, ObjectID id, int variation)
    {
        if (id == ObjectID.None) return 0;
        long key = ((long)id << 32) | (uint)variation;   // a cooked dish's variation is 32 bits (its two ingredients)
        if (_hunger.TryGetValue(key, out int c)) return c;
        int res = 0;
        try
        {
            // cooked food: what eating gives comes from the ingredients' "when cooked" values (AICook.Effects)
            if (AICook.TryCookedHunger(server, id, variation, out int cooked))
            {
                _hunger[key] = cooked;
                if (cooked > 0) AIPlayerSpikeMod.Log($"FOOD: cooked {id} (variation {variation}: {CookedFoodCD.GetPrimaryIngredientFromVariation(variation)}+{CookedFoodCD.GetSecondaryIngredientFromVariation(variation)}) fills hunger +{cooked}");
                return cooked;
            }
            ObjectInfo info = PugDatabase.GetObjectInfo(id, variation);
            if (info != null && info.objectType == ObjectType.Eatable)
            {
                var em = server.EntityManager;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
                {
                    if (q.CalculateEntityCount() == 1)
                    {
                        var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                        Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
                        if (prefab != Entity.Null && em.HasBuffer<GivesConditionsWhenConsumedBuffer>(prefab))
                        {
                            var b = em.GetBuffer<GivesConditionsWhenConsumedBuffer>(prefab, true);
                            for (int i = 0; i < b.Length; i++)
                            {
                                var cd = b[i].conditionDataContainer.conditionData;
                                if (cd.conditionID == ConditionID.HungerAddition) res += cd.value;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"hunger value for {id} failed", e); }
        _hunger[key] = res;
        if (res > 0) AIPlayerSpikeMod.Log($"FOOD: {id} (variation {variation}) fills hunger +{res}{(string.IsNullOrEmpty(AIItems.HealInfo(server, id, variation)) ? "" : ", " + AIItems.HealInfo(server, id, variation))}");
        return res;
    }

    // Reads hunger restoration and whether consuming this item gives instant HP or instant mana recovery.
    public static void ConsumeRestoreFlags(World server, ObjectID id, int variation, out int hungerAdd, out bool instantHp, out bool instantMana)
    {
        hungerAdd = HungerAdd(server, id, variation);
        instantHp = false;
        instantMana = false;
        if (hungerAdd <= 0 || server == null || !server.IsCreated || id == ObjectID.None) return;
        try
        {
            if (AICook.IsCookedFood(server, id, variation))
            {
                foreach (var kv in AICook.Effects(server, id, variation, true))
                {
                    if (kv.Value <= 0) continue;
                    if (kv.Key == ConditionID.HealthAddition || kv.Key == ConditionID.HealthAdditionPercentage) instantHp = true;
                    else if (kv.Key == ConditionID.ManaAdditionPercentage) instantMana = true;
                }
            }
            else
            {
                var conds = AIItems.ConsumedConditions(server, id, variation);
                if (conds == null) return;
                for (int i = 0; i < conds.Count; i++)
                {
                    var c = conds[i];
                    if (c.value <= 0) continue;
                    if (c.id == ConditionID.HealthAddition || c.id == ConditionID.HealthAdditionPercentage) instantHp = true;
                    else if (c.id == ConditionID.ManaAdditionPercentage) instantMana = true;
                }
            }
        }
        catch { }
    }

    // Returns true when multi-count use of a hunger food should complete early at full hunger with no remaining instant HP/mana benefit.
    public static bool ShouldStopUseOnFullHunger(World server, Entity player, ObjectID id, int variation, int consumedSoFar, int goalCount)
    {
        if (goalCount <= 1 || consumedSoFar < 1 || server == null || !server.IsCreated) return false;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<HungerCD>(player)) return false;
        int hunger = em.GetComponentData<HungerCD>(player).hunger;
        if (hunger < DirectStepRules.MaxHunger) return false;
        ConsumeRestoreFlags(server, id, variation, out int hungerAdd, out bool instantHp, out bool instantMana);
        if (hungerAdd <= 0) return false;
        int hp = 0, maxHp = 0;
        if (em.HasComponent<HealthCD>(player))
        {
            var h = em.GetComponentData<HealthCD>(player);
            hp = h.health;
            maxHp = AIExperience.MaxHp(em, player, h);
        }
        int mana = 0, maxMana = 0;
        if (em.HasComponent<ManaCD>(player))
        {
            var m = em.GetComponentData<ManaCD>(player);
            mana = m.mana;
            maxMana = m.maxMana;
        }
        return DirectStepRules.ShouldStopUseOnFullHunger(goalCount, consumedSoFar, hungerAdd, hunger, instantHp, hp, maxHp, instantMana, mana, maxMana);
    }

    // Hunger food in the bag (hotbar included, cursor slot not): one entry per kind, most hunger per item first.
    public static List<(ObjectID id, int variation, int count, int hunger, string heal)> InBag(World server, Entity player)
    {
        var res = new List<(ObjectID, int, int, int, string)>();
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = em.HasComponent<CraftingCD>(player) ? math.min(buf.Length, em.GetComponentData<CraftingCD>(player).outputSlotIndex) : buf.Length;
        if (end <= 0) end = buf.Length;
        var seen = new Dictionary<long, int>();
        for (int i = 0; i < end; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) continue;
            int h = HungerAdd(server, id, buf[i].variation);
            if (h <= 0) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            int n = info != null && !info.isStackable ? 1 : buf[i].amount;
            long key = ((long)id << 16) | (uint)buf[i].variation;
            if (seen.TryGetValue(key, out int idx)) { var e = res[idx]; res[idx] = (e.Item1, e.Item2, e.Item3 + n, e.Item4, e.Item5); }
            else { seen[key] = res.Count; res.Add((id, buf[i].variation, n, h, AIItems.HealInfo(server, id, buf[i].variation))); }
        }
        res.Sort((a, b) => b.Item4.CompareTo(a.Item4));
        return res;
    }

    public static int CountInBag(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = em.HasComponent<CraftingCD>(player) ? math.min(buf.Length, em.GetComponentData<CraftingCD>(player).outputSlotIndex) : buf.Length;
        if (end <= 0) end = buf.Length;
        int total = 0;
        for (int i = 0; i < end; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) continue;
            if (HungerAdd(server, id, buf[i].variation) <= 0) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            total += info != null && !info.isStackable ? 1 : buf[i].amount;
        }
        return total;
    }

    public static string Meaning(int h) => AIReportWorld.HungerMeaning(h);

    // Options while no enemy is within combat range and hunger is below EatBelow (called from AIBrain.BuildCandidates;
    // `combat` = the combat list, whose healing "eat" option for the same item gets the hunger facts instead of a copy).
    public static List<AICandidate> Candidates(World server, Entity player, AIObservation o, string curKey, List<AICandidate> combat)
    {
        var res = new List<AICandidate>();
        int h = o.hunger;
        if (h < 0) return res;
        var food = InBag(server, player);
        foreach (var f in food)
        {
            string k = $"eat:{f.id}";
            if (k == curKey) continue;
            // The healing "eat" option of the combat list for the same item stands for this one (no copy).
            var dup = combat.Find(c => c.key == k);
            if (dup != null) { dup.healOverTime = AIItems.HealOverTime(server, f.id, f.variation); continue; }
            res.Add(new AICandidate { kind = "eat", key = k, itemId = f.id, itemVariation = f.variation, healOverTime = AIItems.HealOverTime(server, f.id, f.variation) });
        }
        if (res.Count > 0) AIPlayerSpikeMod.Log($"FOOD: hunger {h}: options {string.Join(" | ", res.ConvertAll(c => c.key))}");
        return res;
    }

    // Hungry with nothing to eat in the bag (먹거리 자급 1): visible food sources (ripe plants, food growing on the ground,
    // food lying on the ground) are offered by AIBrain.BuildCandidates next to the own-chest options above.
    public static bool NeedsFood(World server, Entity player, int hunger) =>
        hunger >= 0 && hunger < TakeBelow && InBag(server, player).Count == 0;

    public static bool NeedsFood(World server, Entity player, AIObservation o) =>
        NeedsFood(server, player, o.hunger);
}

// What food a visible object gives when broken, as a player sees it (먹거리 자급 1, 2026-11-04). Game code
// (decompiled game code): a plant (PlantCD) that has finished growing (HasFinishedGrowingCD, added by
// PlantsGrowingSystem.OnHasFinishedGrowing) drops PlantCD.objectToDropWhenHarvested x numberOfPlantsToDrop when it is
// destroyed (DropLootSystem.DropHarvestedPlantsLootJob); an unripe one gives no harvest (and takes limited damage per hit,
// DamageReductionCD.maxDamagePerHit until ripe). Food growing on the ground (e.g. a wild Mushroom object, spawned in the
// Slime and Larva biomes) is the food item itself and drops itself unless DontDropSelfCD is on (game rule; checked in
// play, test plan E2). Wild ripe plants seen on screen are what a player sees (fruit on the bush).
public static class AIFoodSource
{
    public struct Info { public bool plant, ripe; public ObjectID harvest, food; public int n, hunger; public FoodSourceLook look; public string how => look?.Text; }

    public static Info Of(World server, Entity e, ObjectID id)
    {
        var em = server.EntityManager;
        var r = new Info();
        if (em.HasComponent<PlantCD>(e))
        {
            r.plant = true;
            var pc = em.GetComponentData<PlantCD>(e);
            r.harvest = pc.objectToDropWhenHarvested;
            r.ripe = em.HasComponent<HasFinishedGrowingCD>(e);
            int h = r.harvest == ObjectID.None ? 0 : AIFood.HungerAdd(server, r.harvest, 0);
            if (r.ripe && h > 0)
            {
                r.food = r.harvest; r.n = math.max(1, pc.numberOfPlantsToDrop); r.hunger = h;
                r.look = new FoodSourceLook { Kind = FoodSourceKind.RipeFood, Id = id.ToString(), Harvest = r.harvest.ToString(), N = r.n, Hunger = h };
            }
            else r.look = new FoodSourceLook { Kind = r.ripe ? FoodSourceKind.RipeNoFood : FoodSourceKind.Unripe, Id = id.ToString(), Harvest = r.harvest.ToString() };
            return r;
        }
        int hs = AIFood.HungerAdd(server, id, 0);
        if (hs > 0 && !(em.HasComponent<DontDropSelfCD>(e) && em.IsComponentEnabled<DontDropSelfCD>(e)))
        {
            r.food = id; r.n = 1; r.hunger = hs;
            r.look = new FoodSourceLook { Kind = FoodSourceKind.Ground, Id = id.ToString(), Harvest = id.ToString(), N = 1, Hunger = hs };
        }
        return r;
    }

    // Food sources on this character's screen, nearest first (not creatures, players, tiles or dropped items).
    public static List<(Entity e, ObjectID id, float3 pos, float dist, Info info, string how)> Visible(World server, Entity player, float3 me, int max)
    {
        var res = new List<(Entity, ObjectID, float3, float, Info, string)>();
        var em = server.EntityManager;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ObjectDataCD>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<HealthCD>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (e == player || em.HasComponent<PlayerGhost>(e) || em.HasComponent<EnemyCD>(e) || em.HasComponent<TileCD>(e) || em.HasComponent<PickUpItemCD>(e)) continue;
                // 모드성능2 R1 P2: the view first (the tests are reads joined by "and": the same sources, without the food facts and
                // their strings of every object in the world)
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (!AIVision.CanSee(me, p.xz)) continue;
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                var id = em.GetComponentData<ObjectDataCD>(e).objectID;
                var info = Of(server, e, id);
                if (info.food == ObjectID.None) continue;
                res.Add((e, id, p, math.distance(me.xz, p.xz), info, info.how));
            }
        }
        res.Sort((a, b) => a.Item4.CompareTo(b.Item4));

        return res;
    }
}

// Walks next to a chest, "opens" it (reads what is inside, as a player sees the chest UI) and moves storable bag slots
// into it one request at a time (Create.MoveAmount into the slot AIInventory.Destination gives, no more than it takes): the
// next is chosen once the server has processed the one before. Nothing is dropped. Done when every storable slot was moved
// (or the chest is full after at least one); judged by the bag change.
public class StoreSkill : AISkill
{
    private readonly Entity _chest;
    private readonly ObjectID _filter;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private bool _opened;
    private float _doneSendingAt = -1f;
    private int _sent, _sentSlot = -1;   // _sent: the requests that moved something (the one not looked at yet too); _sentSlot: its bag slot (-1: none)
    private ContainedObjectsBuffer _sentItem;
    private Unity.NetCode.NetworkTick _sentTick;
    private readonly HashSet<int> _stuck = new HashSet<int>();   // slots a processed request took nothing from
    private string _stopWhy = "", _stopWhyShape = "";
    private Dictionary<ObjectID, int> _before;
    private int2 _tile;
    public StoreSkill(Entity chest, ObjectID filter) { Name = "상자에 넣기"; _chest = chest; _filter = filter; string rawKey = "store:" + chest.Index; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, "store:#")); }

    public override bool Start(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!em.Exists(_chest) || !em.HasBuffer<ContainedObjectsBuffer>(_chest)) { Status = SkillStatus.Failed; Reason = "상자가 없음"; return false; }
        if (AIBase.Storable(server, player, _filter).Count == 0) { Status = SkillStatus.Failed; Reason = "가방에 넣을 것이 없음"; return false; }
        _before = AIBody.InventoryCounts(server, player);
        float3 cp = em.GetComponentData<LocalTransform>(_chest).Position;
        _tile = AIBody.TileOf(cp);
        Facts.Add($"chest at ({cp.x:F1},{cp.z:F1}); storable {AIBase.StorableText(AIBase.Storable(server, player, _filter))}");
        if (math.distance(AIBody.Pos(server, player).xz, cp.xz) > AIBase.ChestReach)
            _walk.Start(server, player, AIBody.TileOf(cp), AIBase.ChestReach - 0.4f, now);
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!em.Exists(_chest) || !em.HasBuffer<ContainedObjectsBuffer>(_chest)) { AIBase.Forget(_tile, "gone while storing"); return Finish(_sent > 0 ? SkillStatus.Done : SkillStatus.Failed, SummaryFact(server, player, "상자가 사라짐", "상자가 사라짐")); }
        float3 cp = em.GetComponentData<LocalTransform>(_chest).Position;
        if (_walk.Active)
        {
            var st = _walk.Step(server, player, now, out var walkIn, arriveNow: math.distance(AIBody.Pos(server, player).xz, cp.xz) <= AIBase.ChestReach, holdSlot: -1);
            if (st == WalkStatus.Failed) return FinishWalkFail(_walk, "상자로 가지 못함: ");
            if (st == WalkStatus.Arrived) _walk.Stop();
            else return walkIn;
        }
        if (!_opened)
        {
            _opened = true;
            var m = AIBase.NoteOpened(server, _chest);
            if (m == null) return Finish(SkillStatus.Failed, "상자로 열어 볼 수 없음");
            AIPlayerSpikeMod.Log($"SKILL 상자에 넣기: opened chest {AIBase.ChestText(m, AIBody.Pos(server, player))}");
        }
        if (_doneSendingAt < 0f)
        {
            if (_sentSlot >= 0)
            {
                if (!AICraft.UIActionSettled(server, player, _sentTick)) return new BodyInput { face = AIBody.DirTo(AIBody.Pos(server, player), cp.xz), slot = -1 };
                if (AIInventory.Read(server, player, _sentSlot, out var left) && AIInventory.Identity(left, _sentItem) && AIInventory.Quantity(left) == AIInventory.Quantity(_sentItem)) { _stuck.Add(_sentSlot); _sent--; }
                _sentSlot = -1;
            }
            var bag = AIBase.Storable(server, player, _filter);
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            int pick = -1, to = -1, n = 0;
            foreach (var x in bag)
            {
                if (_stuck.Contains(x.slot)) continue;
                to = AIInventory.Destination(server, _chest, buf[x.slot], false, out int room);
                if (to >= 0) { pick = x.slot; n = math.min(x.amount, room); break; }
            }
            if (pick < 0)
            {
                string why = _stuck.Count > 0 ? "더 옮겨지지 않음" : "상자에 자리가 없음";
                _stopWhy = bag.Count == 0 ? "넣을 것을 모두 넣음" : $"{why}(남은 것 {AIBase.StorableText(bag)})";
                _stopWhyShape = bag.Count == 0 ? "넣을 것을 모두 넣음" : $"{why}(남은 것 {AIBase.StorableShape(bag)})";
                _doneSendingAt = now;
            }
            else
            {
                var inv = em.GetBuffer<InventoryBuffer>(_chest, true);
                int end = inv[0].startIndex + inv[0].size;
                _sentItem = buf[pick];
                if (!AICraft.QueueInventoryChange(server, player, Create.MoveAmount(player, pick, _chest, to, end, n, false), out _sentTick, out string why))
                    return Finish(SkillStatus.Failed, $"옮기기 요청을 넣지 못함({why})");
                AIPlayerSpikeMod.Log($"SKILL 상자에 넣기: move slot {pick} {_sentItem.objectID} x{n} into the chest slot {to} (MoveAmount)");
                _sent++; _sentSlot = pick;
                if (_sent > 60) ObserveOnce("store-count", "60칸 넘게 옮김. 넣을 것을 다 넣거나 상자에 자리가 없을 때까지 이어 감");
            }
            return new BodyInput { face = AIBody.DirTo(AIBody.Pos(server, player), cp.xz), slot = -1 };
        }
        // the last move takes a tick or two to land
        if (now - _doneSendingAt < 0.5f) return BodyInput.Idle;
        AIBase.NoteOpened(server, _chest);
        if (_sent == 0) return Finish(SkillStatus.Failed, SummaryFact(server, player, _stopWhy, _stopWhyShape));
        return Finish(SkillStatus.Done, Summary(server, player, _stopWhy));
    }

    private string Summary(World server, Entity player, string why) => $"{why} · 가방 {AIBody.InventoryDiff(_before ?? new Dictionary<ObjectID, int>(), AIBody.InventoryCounts(server, player))}";
    private FailureReasonFact SummaryFact(World server, Entity player, string why, string whyShape)
    {
        string text = Summary(server, player, why);
        return new FailureReasonFact(text, string.IsNullOrEmpty(whyShape) ? (why ?? "") : whyShape, text, null, false);
    }

    public override string Progress(World server, Entity player) => _walk.Active ? "상자로 가는 중" : $"{_sent}칸 넣음";
    public override void Cleanup(World server) { _walk.Stop(); }
}

// Walks next to a chest, opens it and takes `amount` of an item into the bag (Create.MoveAmount from the chest slot, the bag slot
// left to the game: a stack of it first, then an empty slot; what does not fit stays in the chest). Ends when the bag got what was sent for, or when the server has processed every
// request: done with the number received, failed when that is 0.
public class TakeSkill : AISkill
{
    private readonly Entity _chest;
    private readonly ObjectID _item;
    private readonly int _amount;
    private readonly AIWalkStep _walk = new AIWalkStep();
    private bool _sent;
    private bool _pendingNoted;
    private float _sentAt;
    private string _postedRun = "";
    private int _expect, _bagBeforeSend, _chestBeforeSend;   // _expect: the number the posted requests move
    private Unity.NetCode.NetworkTick _tick = Unity.NetCode.NetworkTick.Invalid;   // the last posted request
    private Dictionary<ObjectID, int> _invBefore;
    private int2 _tile;
    internal int PreRecordedWayId = -1;
    internal int Asked => _amount;
    internal int Received { get; private set; }
    public TakeSkill(Entity chest, ObjectID item, int amount) { Name = "상자에서 꺼내기"; _chest = chest; _item = item; _amount = math.max(1, amount); string rawKey = $"take:{chest.Index}:{item}"; SetWorkKey(rawKey, FailureWorkKeyFact.Named(rawKey, $"take:#:{item}")); }

    public override bool Start(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!em.Exists(_chest) || !em.HasBuffer<ContainedObjectsBuffer>(_chest)) { Status = SkillStatus.Failed; Reason = "상자가 없음"; return false; }
        _invBefore = AIBody.InventoryCounts(server, player);
        _invBefore.TryGetValue(_item, out int before);
        float3 cp = em.GetComponentData<LocalTransform>(_chest).Position;
        _tile = AIBody.TileOf(cp);
        Facts.Add($"take {_item} x{_amount} from chest at ({cp.x:F1},{cp.z:F1}); bag had {before}");
        if (math.distance(AIBody.Pos(server, player).xz, cp.xz) > AIBase.ChestReach)
        {
            ObjectID chestId = em.HasComponent<ObjectDataCD>(_chest) ? em.GetComponentData<ObjectDataCD>(_chest).objectID : ObjectID.None;
            var stands = AICraft.StandTilesFor(server, player, new AIMemory.Station { id = chestId, tile = _tile });
            if (InventorySkill.TryPickFastStand(server, player, stands, cp, out int2 walkStand))
                _walk.Start(server, player, walkStand, InventorySkill.FastChestStandTol, now);
            else
                _walk.Start(server, player, AIBody.TileOf(cp), AIBase.ChestReach - 0.4f, now);
        }
        return true;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        if (!em.Exists(_chest) || !em.HasBuffer<ContainedObjectsBuffer>(_chest)) { AIBase.Forget(_tile, "gone while taking"); return Finish(SkillStatus.Failed, "상자가 사라짐"); }
        float3 cp = em.GetComponentData<LocalTransform>(_chest).Position;
        if (_walk.Active)
        {
            var st = _walk.Step(server, player, now, out var walkIn, arriveNow: math.distance(AIBody.Pos(server, player).xz, cp.xz) <= AIBase.ChestReach, holdSlot: -1);
            if (st == WalkStatus.Failed) { PreRecordedWayId = AIBase.StoredTakeNoRoute(server, _item, _tile, _walk.Words("상자로 가지 못함: "), _walk.FailCode, Key); return FinishWalkFail(_walk, "상자로 가지 못함: "); }
            if (st == WalkStatus.Arrived) _walk.Stop();
            else return walkIn;
        }
        if (!_sent)
        {
            float reachDist = math.distance(AIBody.Pos(server, player).xz, cp.xz);
            if (reachDist > AIBase.ChestReach)
            {
                string reachWhy = $"상자 ({_tile.x},{_tile.y}) 옆까지 걸었지만 손 닿는 거리({AIBase.ChestReach:0.#}칸) 안에 들지 못함(지금 {reachDist:0.0}칸)";
                string reachShape = "상자 (#,#) 옆까지 걸었지만 손 닿는 거리(#칸) 안에 들지 못함(지금 #칸)";
                var wf = WalkFailWords.Of("", reachWhy, null, null, "", NavFail.None, null, "", reachShape);
                PreRecordedWayId = AIBase.StoredTakeNoRoute(server, _item, _tile, wf, SkillEnd.None, Key);
                NoteWalk(wf);
                return Finish(SkillStatus.Failed, wf.Reason, SkillEnd.None);
            }
            var m = AIBase.NoteOpened(server, _chest);
            if (m == null) return Finish(SkillStatus.Failed, "상자로 열어 볼 수 없음");
            m.items.TryGetValue(_item, out int has);
            if (has <= 0) return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"열어 보니 상자에 {_item}이(가) 없음({AIBase.ChestText(m, AIBody.Pos(server, player))})", $"열어 보니 상자에 {_item}이(가) 없음({AIBase.ChestShape(m)})", $"({m.tile.x},{m.tile.y})"));
            int out_ = em.HasComponent<CraftingCD>(player) ? em.GetComponentData<CraftingCD>(player).outputSlotIndex : 50;
            var inv = em.GetBuffer<InventoryBuffer>(_chest, true);
            var buf = em.GetBuffer<ContainedObjectsBuffer>(_chest, true);
            int left = _amount;
            for (int i = inv[0].startIndex; i < inv[0].startIndex + inv[0].size && i < buf.Length && left > 0; i++)
            {
                if (buf[i].objectID != _item) continue;
                ObjectInfo info = PugDatabase.GetObjectInfo(_item, buf[i].variation);
                int n = info != null && !info.isStackable ? 1 : math.min(left, buf[i].amount);
                if (!AICraft.QueueInventoryChange(server, player, Create.MoveAmount(_chest, i, player, -1, out_, n, false), out _tick, out string why))
                    return Finish(SkillStatus.Failed, $"옮기기 요청을 넣지 못함: {why}");
                AIPlayerSpikeMod.Log($"SKILL 상자에서 꺼내기: take {_item} x{n} from chest slot {i} (MoveAmount)");
                left -= n;
            }
            _expect = _amount - left;
            AIBody.InventoryCounts(server, player).TryGetValue(_item, out _bagBeforeSend);
            _chestBeforeSend = has;
            _sent = true; _sentAt = now;
            _postedRun = AIExperience.CurrentOpenRunId();
            return BodyInput.Idle;
        }
        var invNow = AIBody.InventoryCounts(server, player);
        invNow.TryGetValue(_item, out int c);
        int got = c - _bagBeforeSend;
        if (got < _expect && !AICraft.UIActionSettled(server, player, _tick))
        {
            if (now - _sentAt > 2f)
            {
                if (!_pendingNoted) { _pendingNoted = true; AIBase.NoteOpened(server, _chest); }
                ObserveOnce("take-pending", $"상자 이동 요청 결과 확인 중: {_item} {got}/{_expect}개. 중복 요청 없이 계속 관측");
            }
            return BodyInput.Idle;
        }
        var opened = AIBase.NoteOpened(server, _chest);
        int chestLeft = -1;   // -1: not read
        if (opened?.items != null) opened.items.TryGetValue(_item, out chestLeft);
        string leftText = chestLeft < 0 ? "남은 수 미확인" : $"남은 수 {chestLeft}";
        Received = math.max(0, got);
        if (got <= 0)
            return Finish(SkillStatus.Failed, FailureReasonFact.Fixed($"꺼내기 요청은 처리됐지만 받은 {_item} 0개(상자에 {leftText} · 가방 빈 칸 {AIBody.BagEmptySlots(server, player)})",
                $"꺼내기 요청은 처리됐지만 받은 {_item} #개(상자에 {(chestLeft < 0 ? leftText : "남은 수 #")} · 가방 빈 칸 #)"));
        if (chestLeft >= 0 && _chestBeforeSend > chestLeft)
            AIExperience.ChestOk(_postedRun, "take", _item == ObjectID.None ? "" : _item.ToString(), opened.tile);
        string shortText = got < _amount ? $"(요청 {_amount}개, 상자에 {leftText})" : "";
        return Finish(SkillStatus.Done, $"상자에서 {_item} {got}개 꺼냄{shortText} · 가방 {AIBody.InventoryDiff(_invBefore, invNow)}");
    }

    public override string Progress(World server, Entity player) => _walk.Active ? "상자로 가는 중" : "꺼내는 중";
    public override void Cleanup(World server) { _walk.Stop(); }
}
