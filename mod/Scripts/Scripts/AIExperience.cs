// AIExperience — the game side of the upper LLM's experience memory (AIExpCore.cs has the files and the report part).
// Session 코어키퍼-AI-캐릭터, branch LLM-기억: work/2026-11/2026-11-04-LLM-기억/1-구현.md.
//
// Hooks: AIBrain.SetGoal -> GoalStarting, AIBrain.ClearGoal -> GoalEnding (one line each in AIDecisions.cs), and from
// AIPlanner: Tick (every frame, also while the upper LLM is off), Reset, ReportPart (the report's "experience"),
// PlanResult (what happened to each upper-LLM answer). Everything else is observed here: downs (AIVitals.Downs went
// up), back up, fights (who was on screen), bosses (BossCD) seen and killed, entering an area (biome), the first time an
// item is in the inventory. Per character and world, like memory.json. Nothing here changes what the AI does.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AIExperience
{
    private sealed class State
    {
        public ExpRecorder rec;
        public string world;
        public World server;
        public Entity player;
        public float lastTick = -1f, nextScan, nextExpTick, nextSlow, nextSave;
        public int lastDowns = -1;
        public bool hpKnown, wasDown;
        public bool firstItemScan;
        public string lastEndedKey = "";
        // the fight as the planner's calls (OnFightEnded) and the kill check take it: enemies within 7 tiles on screen, or a boss
        // read within 60 s, until none for 5 s
        public bool inFight;
        public float fightStart, fightLast;
        public int fightDowns0;
        public string fightBoss = "";
        public int fightHpPrev = -1, fightDamage;
        public readonly Dictionary<Entity, string> fightSeen = new Dictionary<Entity, string>();
        // the fight as it is recorded and reported (AIFightSpan; null: not engaged), and the fight log the upper LLM's report
        // reads (recent fights, tally per enemy kind)
        public AIFightSpan fightSpan;
        public AIFightLog Fights = new AIFightLog();
        public string fightsWorld;
        // the pairs of an item and its source already written as item_from in that world (AIItemSource.Key), kept as the tally is
        public readonly HashSet<string> itemsFrom = new HashSet<string>(StringComparer.Ordinal);
        public struct SeenBoss
        {
            public ObjectID Oid;
            public string Id;
            public int Hp;
            public int Max;
            public float SeenAt;
            public float Dist;
            public float3 Pos;
            public bool NoLoot;
            public bool InCombat;
            public int DownsAtSeen;
            // the encounter's record: the entity's mark, its boss_seen event (0: not on screen yet), the moment of the last scan
            // that read it alive, and the moment, place and health of the last one it was on screen in
            public string Foe;
            public long SeenEv;
            public ExpMoment Read, View;
            public float3 ViewPos;
            public int ViewHp;
        }
        // observed bosses: health, last seen time, distance, combat state, and non-loot despawn flag
        public readonly Dictionary<Entity, SeenBoss> bosses = new Dictionary<Entity, SeenBoss>();
        public readonly Dictionary<Entity, float> bossKillRecorded = new Dictionary<Entity, float>();
        // the places a boss was looked for and not there (boss_absent written), until that boss is seen again
        public readonly List<(string boss, int2 tile)> bossAbsent = new List<(string, int2)>();
        // area (biome) with an 8 s settle time
        public string area = "", areaCand = "";
        public float areaCandSince;
        public ExpMoment areaCandAt;   // the moment it was entered
        public readonly Dictionary<string, string> biomeCache = new Dictionary<string, string>();
        // biome samples while a goal runs (its work area), and a world whose memory failed to load this join
        public readonly Dictionary<string, int> runAreas = new Dictionary<string, int>();
        public string runOf = "";
        public string useRunId = "";
        public int useRunBase;
        public bool useRunFresh;
        public string failedWorld;
        public bool eatErrLogged;   // 먹은음식-기억 (검수 1 F5): a failed eat write is logged once per character
        public bool blockedErrLogged, avoidErrLogged, chatExtraErrLogged;   // 기록 쪽 엮기 M2: the same, for its records
        public bool actErrLogged;   // the interaction record: a failed act write logged once
        public bool bossErrLogged, fightErrLogged, lossErrLogged, itemErrLogged;   // the same for the boss, the fight, the down-loss and the item-source records
        public readonly FacilityNoPathBook facilityNoPaths = new FacilityNoPathBook();
        public readonly FailRefBatchBook failRefs = new FailRefBatchBook();
        public string trackWorld = "";
    }
    private static readonly Dictionary<AIAgent, State> _st = new Dictionary<AIAgent, State>();
    private static State S { get { var a = AIAgent.Cur; if (!_st.TryGetValue(a, out var s)) _st[a] = s = new State(); return s; } }

    public static string KeyOf(AIGoal g)
    {
        if (g == null) return "";
        return AIGoalKinds.ExperienceKey(g.kind, g.item.ToString(), g.item != ObjectID.None, g.mode);
    }

    private static bool Alive(World server, Entity player) => server != null && server.IsCreated && server.EntityManager.Exists(player);

    // The recorder's files and the fight tally's (FightsOf), read on a pool thread from the join on (AIPlayerSpikeMod.Step1); the member
    // acts only when both are settled (ReadAheadSettled), and the first Rec / FightsOf takes them. By member id; main thread only.
    private static readonly Dictionary<string, AIReadAhead<ExpLoadRead>> _recAhead = new Dictionary<string, AIReadAhead<ExpLoadRead>>(StringComparer.Ordinal);
    private static readonly Dictionary<string, AIReadAhead<FightTallyRead>> _fightsAhead = new Dictionary<string, AIReadAhead<FightTallyRead>>(StringComparer.Ordinal);
    internal static void ReadAhead()
    {
        string id = AIAgent.Cur.Id; DropReadAhead();
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return;
        var s = S;
        try
        {
            var files = new ExpRecorder(AIMemory.CharDir(w), w, id);   // only its folder is used
            if (s.fightsWorld != w || !s.Fights.TallyLoaded) _fightsAhead[id] = AIReadAhead<FightTallyRead>.StartWork(AIRecords.Writer, w, files.EventsPath, () => AIFightTally.ReadOff(files.Dir));
            if (s.rec != null && s.world == w) return;   // held: Rec reads nothing
            _recAhead[id] = AIReadAhead<ExpLoadRead>.StartWork(AIRecords.Writer, w, files.EventsPath, files.ReadFiles, more: files.ReadPaths);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: the read ahead could not be started (the first use reads the files)", e); }
    }
    internal static void DropReadAhead() { _recAhead.Remove(AIAgent.Cur.Id); _fightsAhead.Remove(AIAgent.Cur.Id); }
    internal static bool ReadAheadSettled(out string why)
    {
        string id = AIAgent.Cur.Id; bool ok = true; why = null;
        if (_recAhead.TryGetValue(id, out var rec)) { ok = AIReadAhead<ExpLoadRead>.Settle(ref rec, AIRecords.Writer, out why); _recAhead[id] = rec; }
        if (_fightsAhead.TryGetValue(id, out var fights)) { ok &= AIReadAhead<FightTallyRead>.Settle(ref fights, AIRecords.Writer, out string why2); _fightsAhead[id] = fights; why = why ?? why2; }
        return ok;
    }

    private static ExpRecorder Rec(World server, Entity player)
    {
        var s = S;
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) return null;
        if (s.rec != null && s.world == w) return s.rec;
        if (s.failedWorld == w || !AIPlayerSpikeMod.IsJoined(AIAgent.Cur)) return null;   // off until the next join (OnReset); a member not in the world has no session of its own
        if (s.rec != null) { try { s.rec.SaveState(); } catch { } }
        s.rec = null;
        // 기록쓰기분리 (2026-11-13): the files go through the shared writer thread; the main thread's part is timed
        var r = new ExpRecorder(AIMemory.CharDir(w), w, AIAgent.Cur.Id) { Log = m => AIPlayerSpikeMod.Log(m), Writer = AIRecords.Writer, Prof = AIRecords.Prof };
        var sw = Stopwatch.StartNew();
        string how;
        try
        {
            var stale = Alive(server, player) ? Cond(server, player) : null;
            _recAhead.TryGetValue(AIAgent.Cur.Id, out var ahead); _recAhead.Remove(AIAgent.Cur.Id);
            double waited = 0; string why = ahead == null ? "no read ahead" : ahead.Key != w || !string.Equals(ahead.Path, r.EventsPath, StringComparison.Ordinal) ? "the read ahead was of another world" : null;
            bool took = why == null && ahead.TryTake(AIRecords.Writer, -1, out waited, out why);
            if (waited > 0) AIFrameProf.Add("rec.wait", waited);
            if (took)
            {
                r.Load(ahead.Value, stale);
                how = $"files read ahead in {ahead.ReadMs:F0} ms, waited {waited:F1} ms";
            }
            else if (ahead != null && ahead.GaveUp) throw new System.IO.IOException(why, ahead.Error);
            else { r.Load(stale); how = $"files read on the main thread ({why}, waited {waited:F1} ms)"; }
            how += $", loaded after {sw.Elapsed.TotalMilliseconds:F1} ms";
        }
        catch (Exception e)
        {
            // nothing half-read is written on top of the files: the memory stays off for this join
            AIPlayerSpikeMod.LogError($"exp: load failed for world {w} ({AIAgent.Cur.Id}); experience memory off until the next join", e);
            s.failedWorld = w;
            return null;
        }
        s.rec = r; s.world = w;
        s.facilityNoPaths.CopyFrom(r.RestoredFacilityNoPaths);
        s.failRefs.Clear();
        s.trackWorld = w;
        r.MemSink = AIMemSql.Attach(w, AIAgent.Cur.Id, r.Sess, r.Play);   // 기억 통합 SQLite (on by default): null with AIPlayers/memsql.off — after Load, so its repairs of the old files stay out
        if (r.MemSink is AIMemFeed feed) { string me = AIAgent.Cur.Id; feed.NearbyNow = () => NearbyNow(me); }   // 기억 SQLite B3 W2: the people near at a run's end (nothing with memsql.off: no feed)
        r.ReplayLoadClose();   // …except the unknown end Load gave a run the database has open (nothing without a sink)
        r.ReplayLoadStart();   // 기억 SQLite B1: …and Load's session_start, d {"play"} only, after that end as in the file (nothing without a sink)
        if (AIMemSql.On) { if (r.MemSink != null) AIMemSql.AttachSnapshot(); }   // 기억 SQLite B6 W12: what the game holds of this member now (nothing with memsql.off: no writer)
        s.firstItemScan = r.Items.Count == 0;
        s.lastDowns = -1; s.hpKnown = false; s.inFight = false; s.fightSpan = null; s.bosses.Clear(); s.bossKillRecorded.Clear(); s.bossAbsent.Clear(); s.area = ""; s.areaCand = ""; s.biomeCache.Clear(); s.lastTick = -1f;
        AIPlayerSpikeMod.Log($"EXP: loaded for world {w} ({AIAgent.Cur.Id}): goal runs {r.Book.Rows.Count}, next event id {r.NextId}, play {r.Play / 3600:F1}h, session {r.Sess}, {sw.ElapsedMilliseconds} ms ({r.Dir}); {how}");
        return r;
    }

    // 기억 SQLite B3 W2 (design-v3 2.1 W2): AIMemFeed.NearbyNow of a member's feed — the people within 10 tiles, alive, as
    // the fight's with is counted (AITeammates.NearbyNames: the same sight, nothing of AITeammates' state written). Null
    // (not recorded) unless that member is the one acting now and its body is there.
    private static IList<string> NearbyNow(string member)
    {
        var a = AIAgent.InScope;
        if (a == null || a.Id != member) return null;
        var s = S;
        return Alive(s.server, s.player) ? AITeammates.NearbyNames(s.server, s.player, 10f) : null;
    }

    // 기억 SQLite B3 W7·W8: the open goal run of the acting member's record (null: none, or no record held)
    internal static string OpenRunId() { try { return S.rec?.Open?.run; } catch { return null; } }

    // ------------------------------------------------------------------ conditions

    // The item level the game shows (CharacterStatsWindow.GetTotalItemLevel): variation if set, else the prefab LevelCD.
    public static int ItemLevel(ObjectDataCD od)
    {
        try
        {
            if (od.variation > 0) return od.variation;
            if (PugDatabase.HasComponent<LevelCD>(od)) return PugDatabase.GetComponent<LevelCD>(od).level;
        }
        catch { }
        return 0;
    }

    // The max health the game uses (HealthCD.GetMaxHealthWithConditions): base max plus the condition effects.
    public static int MaxHp(EntityManager em, Entity player, HealthCD h)
        => em.HasBuffer<SummarizedConditionEffectsBuffer>(player) ? h.GetMaxHealthWithConditions(em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true)) : h.maxHealth;   // 검수 작은 것 5: read-only (called by the frequent observation)

    // 0 = non-combat item, 1 = weapon, 2 = armor.
    private static readonly Dictionary<(ObjectID, int), byte> _combatEquipKind = new Dictionary<(ObjectID, int), byte>();

    private static byte CombatEquipKindOf(ObjectID id, int variation)
    {
        var key = (id, variation);
        if (_combatEquipKind.TryGetValue(key, out byte kind)) return kind;
        ObjectInfo info = PugDatabase.GetObjectInfo(id, variation);
        if (info == null) return 0;
        var ty = info.objectType;
        if (ty == ObjectType.MeleeWeapon || ty == ObjectType.RangeWeapon) kind = 1;
        else if (ty == ObjectType.Helm || ty == ObjectType.BreastArmor || ty == ObjectType.PantsArmor) kind = 2;
        else kind = 0;
        if (_combatEquipKind.Count > 512) _combatEquipKind.Clear();
        _combatEquipKind[key] = kind;
        return kind;
    }

    // Returns the open run's merged pre-down combat condition, or null if none is recorded.
    public static ExpCond PeekOpenDownCond()
    {
        try { return RecHeld()?.Open?.cDown; }
        catch { return null; }
    }

    // Lightweight combat-stat snapshot (weaponLv, armorLv, hpMax) matching CondImpl for boss retry checks.
    public static ExpCond CurrentCombatCondForBoss(World server, Entity player, ExpCond reuse = null)
    {
        if (!Alive(server, player)) return null;
        var c = reuse ?? new ExpCond();
        c.weaponLv = 0; c.armorLv = 0; c.hpMax = 0;
        var em = server.EntityManager;
        try
        {
            if (em.HasComponent<HealthCD>(player)) c.hpMax = MaxHp(em, player, em.GetComponentData<HealthCD>(player));
            if (em.HasBuffer<ContainedObjectsBuffer>(player))
            {
                var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                for (int i = 0; i < buf.Length; i++)
                {
                    var item = buf[i];
                    if (item.objectID == ObjectID.None) continue;
                    byte kind = CombatEquipKindOf(item.objectID, item.variation);
                    if (kind == 0) continue;
                    if (kind == 1 && PlayerController.ItemIsBroken(item.objectData)) continue;
                    int lv = ItemLevel(item.objectData);
                    if (kind == 1) { if (lv > c.weaponLv) c.weaponLv = lv; }
                    else if (lv > c.armorLv) c.armorLv = lv;
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: combat cond failed", e); return null; }
        return c;
    }

    // answer-stall.md 7: timed (exp.cond), it runs inside every goal start / end
    public static ExpCond Cond(World server, Entity player) { using (AIFrameProf.S("exp.cond")) return CondImpl(server, player); }
    private static ExpCond CondImpl(World server, Entity player)
    {
        var c = new ExpCond();
        if (!Alive(server, player)) return c;
        var em = server.EntityManager;
        try
        {
            if (em.HasComponent<HealthCD>(player)) c.hpMax = MaxHp(em, player, em.GetComponentData<HealthCD>(player));
            if (em.HasComponent<HungerCD>(player)) c.hunger = em.GetComponentData<HungerCD>(player).hunger;
            if (em.HasComponent<EquippedObjectCD>(player)) c.hand = em.GetComponentData<EquippedObjectCD>(player).containedObject.objectID.ToString();
            float3 pos = em.GetComponentData<LocalTransform>(player).Position;
            int2 t = AIBody.TileOf(pos);
            c.cell = $"{(int)math.floor(t.x / 16f)},{(int)math.floor(t.y / 16f)}";
            c.coreDist = (int)math.round(math.length(pos.xz));
            c.area = BiomeAt(server, t);
            c.mates = AITeammates.Last.Count;
            AIMemory.Load();
            c.seen = AITravel.ObservedCount;
            c.seenUnit = 1;
            var far = new float3(1e7f, 0f, 1e7f);   // RememberedStations leaves out the ones in view: from far away it is all of them
            c.stations = AIMemory.RememberedStations(far).Select(x => x.id).Distinct().Count();
            if (em.HasBuffer<ContainedObjectsBuffer>(player))
            {
                c.toolLv = 0; c.weaponLv = 0; c.armorLv = 0;
                var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
                for (int i = 0; i < buf.Length; i++)
                {
                    if (buf[i].objectID == ObjectID.None) continue;
                    ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
                    if (info == null) continue;
                    var ty = info.objectType;
                    bool mining = AIHandCapabilities.Mines(ty.ToString(), buf[i].objectID.ToString());   // pick, sledge, drill, mining beam
                    bool broken = (mining || ty == ObjectType.MeleeWeapon || ty == ObjectType.RangeWeapon) && PlayerController.ItemIsBroken(buf[i].objectData);
                    if (broken) continue;
                    int lv = ItemLevel(buf[i].objectData);   // ObjectInfo.level is 0 for items: the game keeps it in LevelCD / variation
                    if (mining && (lv > c.toolLv || c.tool == "")) { c.toolLv = math.max(c.toolLv, lv); if (lv >= c.toolLv) c.tool = buf[i].objectID.ToString(); }
                    else if ((ty == ObjectType.MeleeWeapon || ty == ObjectType.RangeWeapon) && (lv > c.weaponLv || c.weapon == "")) { c.weaponLv = math.max(c.weaponLv, lv); if (lv >= c.weaponLv) c.weapon = buf[i].objectID.ToString(); }
                    else if ((ty == ObjectType.Helm || ty == ObjectType.BreastArmor || ty == ObjectType.PantsArmor) && lv > c.armorLv) c.armorLv = lv;
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: conditions failed", e); }
        return c;
    }

    // The biome at a tile (the game's BiomeSamplesCD, else BiomeRangesCD), cached per 16-tile cell; "" if unknown.
    internal static string BiomeAt(World server, int2 t)
    {
        var s = S;
        string key = $"{(int)math.floor(t.x / 16f)},{(int)math.floor(t.y / 16f)}";
        if (s.biomeCache.TryGetValue(key, out var hit)) return hit;
        string b = "";
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<BiomeSamplesCD>()))
                if (q.CalculateEntityCount() == 1) { try { b = new BiomeLookup(q.GetSingleton<BiomeSamplesCD>()).GetBiome(t).ToString(); } catch { b = ""; } }
            if (b == "")
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<BiomeRangesCD>()))
                    if (q.CalculateEntityCount() == 1)
                        using (var bl = new BiomeLookup(q.GetSingleton<BiomeRangesCD>().Value, Allocator.Temp)) b = bl.GetBiome(t).ToString();
        }
        catch { b = ""; }
        if (b == "None") b = "";
        if (s.biomeCache.Count > 4000) s.biomeCache.Clear();
        s.biomeCache[key] = b;
        return b;
    }

    // ------------------------------------------------------------------ goal runs (AIDecisions hooks)

    // AIBrain.SetGoal, before the new goal replaces the old one.
    public static void GoalStarting(World server, Entity player, AIGoal prev, AIGoal g, long endSeq = 0, long timelineSeq = 0)
    {
        try
        {
            var s = S; s.server = server; s.player = player;
            AIActLog.FlushRunning(server, player);   // the running skill's failures go to the run open when they happened, before it ends
            var r = Rec(server, player);
            if (r == null || g == null) return;
            // whom the goal is with: a give's recipient or a follow's target (host or teammate)
            string to = g.kind == GoalKind.Give ? AIInventory.RecipientName(server, player, g.where)
                : g.kind == GoalKind.Follow ? AITeammates.FollowTargetName(server, player, g.where, AIBody.HostName()) : null;
            var p = prev != null && prev.kind != GoalKind.None ? prev : null;
            bool acts = AITestSwitches.ActLog && g.kind == GoalKind.Farm;   // the interaction record: a farm goal's mode and where on its goal lines
            // look / sort_chest / follow: the where is part of the run identity, so another where starts a new run
            bool chestPoint = AIChestPointRules.IsVerb(g.kind);
            bool splitWhere = chestPoint || g.kind == GoalKind.Follow;
            bool otherRun = p != null && (KeyOf(p) != KeyOf(g) || splitWhere && (p.where ?? "") != (g.where ?? ""));
            string prevRunId = r.Open?.run ?? "";
            var run = r.GoalStart(g, p, KeyOf(g), g.kind.ToString().ToLowerInvariant(),
                g.item == ObjectID.None ? "" : g.item.ToString(), g.count, g.source, Cond(server, player), g.startCount, to,
                p != null && r.Open != null && otherRun ? EndExtra(s, r, p, recordOrders: true) : null,
                acts ? g.mode ?? "" : null, acts || splitWhere ? g.where ?? "" : null, whereSplits: splitWhere,
                prevEndSeq: endSeq, prevTimelineSeq: timelineSeq, spot: Here());
            if (s.runOf != run.run) { s.runOf = run.run; s.runAreas.Clear(); }
            if (run.run != prevRunId)
            {
                s.useRunId = run.run;
                s.useRunBase = g.kind == GoalKind.Use ? Math.Max(0, AIInventory.MovedForGoal(g)) : 0;
                s.useRunFresh = g.kind == GoalKind.Use;
            }
            else s.useRunFresh = false;
            s.failRefs.StartRun(run.run);
            AIPlayerSpikeMod.Log($"EXP: goal run {run.run} {(run.resets > 0 ? "goes on (same goal set again)" : "started")}: {run.key} x{run.count} ({g.source})");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: goal start failed", e); }
    }

    // Records the end of a goal run with its explicit outcome, class, and reason.
    public static void GoalEnding(AIGoal g, GoalEnd end, bool started = true)
    {
        string why = end.Why;
        try
        {
            var s = S;
            AIActLog.FlushRunning(s.server, s.player);   // the running skill's failures go to the run before its goal_end
            var r = Rec(s.server, s.player);
            if (r == null || r.Open == null || g == null) return;
            var c = Cond(s.server, s.player);
            var x = started ? EndExtra(s, r, g, recordOrders: true, stopOrders: end.Orders) : new ExpEndExtra();
            x.by = end.By;
            x.endSeq = end.Result != null && end.Result.EndSeq > 0 ? end.Result.EndSeq : end.EndSeq;
            x.timelineSeq = end.Result != null && end.Result.TimelineSeq > 0 ? end.Result.TimelineSeq : (end.TimelineSeq > 0 ? end.TimelineSeq : x.endSeq);
            if (end.Result != null && end.Result.DoneM >= 0) { x.doneN = end.Result.DoneN; x.doneM = end.Result.DoneM; }   // a range farm step's n/m
            int got = x.got;
            if ((g.kind == GoalKind.Gather || g.kind == GoalKind.Craft) && Alive(s.server, s.player) && g.item.ToString().EndsWith("Ore"))
                c.ore = AIMemory.CountOres(g.item);   // ores are measured directly (remembered ore tiles); other items are not
            if (g.kind == GoalKind.Craft && Alive(s.server, s.player)) { var cs = CraftState(s.server, s.player, g.item); r.Open.craftMissing = cs.miss; r.Open.craftStation = cs.st; }
            if (g.kind == GoalKind.Place && Alive(s.server, s.player)) r.Open.placeSlot = AIBasePlanPlace.GoalMainPlanSlotState(s.server, s.player, g.item, g.where);
            string run = r.Open.run;
            if (r.GoalEnd(g, why, end.Outcome, end.Cls, got, c, WorkArea(s), x, keepCauseOnComplete: end.KeepCauseOnComplete))
            {
                s.failRefs.EndRun(run);
                s.lastEndedKey = KeyOf(g);
                var row = r.Book.Rows[r.Book.Rows.Count - 1];
                AIPlayerSpikeMod.Log($"EXP: goal run {run} ended: {row.key} -> {row.outcome}{(row.cls != "" ? "/" + row.cls : "")} got {row.got}/{row.count}, {row.secs:F0}s, downs {row.downs}");
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: goal end failed", e); }
    }

    // A plan step that could not start (AIPlanner.StepCannotStart): a goal run of 0 s that ends with its result at once, so the experience
    // shows the blocked step. Not while another goal run is open (the step was never this character's goal then).
    public static void StepNotStarted(World server, Entity player, PlanStep st, StepResult result)
    {
        try
        {
            var r = Rec(server, player);
            if (r == null || r.Open != null || st == null || result == null || !AIGoalKinds.TryWire(st.Do, out GoalKind kind)) return;
            AIBrain.TryItemPublic(st.Item ?? "", out ObjectID id, out string nm);
            var g = new AIGoal { kind = kind, item = id, itemName = nm ?? "", count = Math.Max(0, st.Count), source = result.Source, where = st.Where ?? "", mode = st.Mode ?? "", second = st.Second ?? "", startCount = -1 };
            GoalStarting(server, player, null, g);
            GoalEnding(g, result.ToGoalEnd(), started: false);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: step not started failed", e); }
    }

    // 기억 정비 R2·R4 (2026-11-12): what a run's end can read now, for its own end and for an end by another goal or a reset.
    // got: gather / craft, 목표 수 규칙 (goalcount-fix 2) — the same bag as the step's completion and its start count
    // (AIGoalCount.Have.Bag: no broken things, no worn gear, not the cursor). took: smelt outputs taken (AISmelt). moved:
    // give / take / drop (AIInventory). tile: where it stands. Each part -1 / null when it cannot be read. Never throws.
    private static ExpEndExtra EndExtra(State s, ExpRecorder r, AIGoal g, bool recordOrders = false, int[] stopOrders = null)
    {
        var x = new ExpEndExtra();
        if (g == null) return x;
        try
        {
            if (recordOrders)
            {
                bool sameRun = g.IsReal && ReferenceEquals(g, AIGoals.Goal) && ReferenceEquals(g, r.OpenToken) && r.Open?.key == KeyOf(g);
                var carried = sameRun && stopOrders == null && g.ordersBeforeTransfer == null ? AIPlanner.CarriedIds(g.source) : null;
                x.SelectOrders(sameRun, g.hostOrders, stopOrders, g.ordersBeforeTransfer, carried);
            }
            if (!Alive(s.server, s.player)) return x;
            if (g.kind == GoalKind.Gather || g.kind == GoalKind.Craft)
            {
                var have = AIGoalCountSources.Have(s.server, s.player, g.item, default, false);
                int start = ExpRun.RunStart(r.Open != null ? r.Open.start : -1, g.startCount);   // the run's start (the goal may have been set again)
                x.got = AIGoalCount.RunGot(have, start);
            }
            if (g.kind == GoalKind.Smelt) x.took = AISmelt.TookFor(g);
            if ((g.kind == GoalKind.Give || g.kind == GoalKind.Take || g.kind == GoalKind.Drop) && ReferenceEquals(g, AIGoals.Goal)) x.moved = AIInventory.MovedForGoal(g);
            if (g.kind == GoalKind.Use && ReferenceEquals(g, AIGoals.Goal))
            {
                int total = Math.Max(0, AIInventory.MovedForGoal(g));
                if (AIBody.Current is InventorySkill inv && inv.DirectUseMatchesGoal(g))
                    total += inv.UncommittedUseWork;
                int baseUse = r.Open != null && r.Open.run == s.useRunId ? s.useRunBase : 0;
                x.got = Math.Max(0, total - baseUse);
            }
            var em = s.server.EntityManager;
            if (em.HasComponent<LocalTransform>(s.player)) { int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(s.player).Position); x.tile = new[] { t.x, t.y }; }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: end values failed", e); }
        return x;
    }

    // Records prior use progress carried into a newly started run so EndExtra counts only this run's consumption.
    public static void NoteUseCarried(AIGoal g, int carried)
    {
        if (g == null || g.kind != GoalKind.Use || carried <= 0) return;
        try
        {
            var s = S;
            if (!s.useRunFresh || !ReferenceEquals(g, AIGoals.Goal)) return;
            var r = Rec(s.server, s.player);
            if (r?.Open != null && r.Open.run == s.useRunId)
            {
                s.useRunBase = Math.Max(s.useRunBase, carried);
                s.useRunFresh = false;
            }
        }
        catch { }
    }

    // For a craft goal: material units still missing for one (AICraft.Materials), and a station that makes it: 2 at hand
    // (hand recipe or in view), 1 remembered, 0 none known. (-1, -1) if it cannot be read.
    private static (int miss, int st) CraftState(World server, Entity player, ObjectID item)
    {
        try
        {
            int miss = 0;
            foreach (var m in AICraft.Materials(server, player, item, 1)) miss += Math.Max(0, m.need - m.have);
            int st = AICraft.HandRecipes(server, player).Contains(item) || AICraft.StationsInView(server, player).Exists(x => x.recipes.Contains(item)) ? 2
                : AICraft.RememberedStationFor(server, player, item, recordWhy: false).HasValue ? 1 : 0;
            return (miss, st);
        }
        catch { return (-1, -1); }
    }

    // ------------------------------------------------------------------ AIPlanner hooks

    // A base set (AIBase /ai base): a "함께 한 일" material event. Never throws. 제작쪽 실기결함 2: which — main (the world's
    // main base moved) · main_core (back to the core) · outpost (an outpost added) · outpost_removed; memgraph words it.
    public static void BaseSet(World server, Entity player, int2 tile, string by, string which = "main")
    {
        try
        {
            var r = Rec(server, player);
            if (r == null || !Alive(server, player)) return;
            var c = Cond(server, player);
            string host = by == "호스트" ? AIBody.HostName() : "";
            var ents = new List<string> { $"cell:{(int)math.floor(tile.x / 16f)},{(int)math.floor(tile.y / 16f)}", "area:" + c.area };
            ents.AddRange(HostEnts(host));
            r.Event("base_set", r.Open?.run, ents, by == "호스트" ? "host" : "game",
                $"{{\"tile\":[{tile.x},{tile.y}],\"which\":{ExpJson.S(which)},\"by\":{ExpJson.S(by)},\"host\":{ExpJson.S(host)}{ExpMoment.WithJson(PeopleOnScreen(server, player))},\"c\":{c.ToJson()}}}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("EXP: base_set failed", e); }
    }

    // 접속 끝 지시 처리 (2026-11-15, Core/AIJoinEnd): joined (this join reached Walking, AIPlanner.MarkJoined) — after the open
    // run's end and before the state is saved, one session_end event (why, the last report built, the instructions the
    // planner just closed as 접속끝). Written into s.rec of this world only (never a Rec() load here, design 권고 2).
    public static void OnReset(string why = null, int lastReport = 0, IList<int> closedIds = null, bool joined = false)
    {
        try
        {
            var s = S;
            if (s.rec != null)
            {
                foreach (var b in s.bosses.Values) BossLeft(s, s.rec, b, "leave");
                if (s.rec.Open != null) s.rec.End("unknown", "", "접속 끊김·초기화로 목표의 끝을 보지 못함", -1, Cond(s.server, s.player), WorkArea(s),
                    EndExtra(s, s.rec, AIGoals.Goal != null && AIGoals.Goal.IsReal ? AIGoals.Goal : null));   // 기억 정비 R2·R4 (검수 1-2): in the reset order (AIBrain.Reset clears the goal first, AIPlayerSpikeMod.ResetState) the goal is already gone, so nothing is read: the run ends got -1 as before
                if (joined && AIJoinEnd.ShouldRecord())   // 검수 M1: the one switch of the join-end records (now always on)
                {
                    var held = RecHeld();
                    int n = closedIds?.Count ?? 0;
                    if (held != null) { held.Event("session_end", null, null, "game", AIJoinEnd.SessionEndD(why ?? "reset", lastReport, closedIds)); AIPlayerSpikeMod.Log(AIJoinEnd.LogLine(why ?? "reset", n)); }
                    else AIPlayerSpikeMod.Log($"EXP: session end ({why ?? "reset"}) not written: no record of world {AIPlayerSpikeMod.WorldId} held (closed {n})");
                }
                s.rec.SaveState();
            }
            else if (joined && AIJoinEnd.ShouldRecord()) AIPlayerSpikeMod.Log($"EXP: session end ({why ?? "reset"}) not written: no record held (closed {closedIds?.Count ?? 0})");
            s.failedWorld = null;   // the next join tries to load again
            s.failRefs.Clear();
            s.inFight = false; s.fightSpan = null; s.bosses.Clear(); s.lastDowns = -1; s.hpKnown = false; s.lastTick = -1f;
            s.server = null; s.player = Entity.Null;
            AICombatExperience.ResetCurrent();
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: reset failed", e); }
    }

    // What happened to an upper-LLM answer: accepted (applied), dropped (the mod's checks), failed (bridge/CLI error).
    // The answer's why/say are the LLM's words (src llm); they are not observations.
    public static void PlanResult(string result, int report, string trigger, string decision, string goal, string why, string say, string reason, float secs, string recall = null, IList<string> about = null)
    {
        // 공용 용광로 순서 4-7 (중4): an answer taken takes my deferred hold off when it is keep / hold / set (AIPlanner.SmeltHoldAfterAnswer)
        if (result == "accepted") { try { AIPlanner.SmeltHoldAfterAnswer(decision); } catch (Exception e) { AIPlayerSpikeMod.LogError("experience: smelt hold after answer failed", e); } }
        PlanResultRecord(result, report, trigger, decision, goal, why, say, reason, secs, recall, about);
    }
    private static void PlanResultRecord(string result, int report, string trigger, string decision, string goal, string why, string say, string reason, float secs, string recall, IList<string> about)
    {
        try
        {
            var r = Rec(S.server, S.player);
            if (r == null) return;
            var ents = new List<string>();
            string place = Place(ents);
            string d = $"{{\"result\":{ExpJson.S(result)},\"report\":{report},\"trigger\":{ExpJson.S(trigger)},\"decision\":{ExpJson.S(decision)},\"goal\":{ExpJson.S(goal)},\"why\":{ExpJson.S(ExpRun.Cap(why))},\"say\":{ExpJson.S(ExpRun.Cap(say))},\"reason\":{ExpJson.S(ExpRun.Cap(reason))},\"secs\":{ExpJson.N(Math.Round(secs, 1))}{(string.IsNullOrEmpty(recall) || recall == "null" ? "" : $",\"recall\":{ExpJson.S(ExpRun.Trim(recall, 200))}")}{place}{AboutJson(about)}}}";
            r.Event("plan_result", result == "accepted" ? r.Open?.run : null, ents, result == "accepted" ? "llm" : "game", d);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: plan result failed", e); }
    }

    // The fight log of this character in this world (AIFightLog); the per-kind tally is read once from the saved fight
    // events (events*.jsonl), then kept up to date by each new fight. The same read gives the pairs of the saved item_from events.
    // The read is started at the join (ReadAhead) on a pool thread and settled before the member acts; the first fight end or report
    // takes it. Posts to events.jsonl since then do not send it back: a fight or an item_from line is written only after this first
    // read (RecordFight, ItemFrom: FightsOf before r.Event), and the other events and a rotation change none of them.
    // No read ahead of this world: read here.
    private static AIFightLog FightsOf(ExpRecorder r, State s)
    {
        if (s.fightsWorld != r.World) { s.Fights = new AIFightLog(); s.itemsFrom.Clear(); s.fightsWorld = r.World; }
        if (s.Fights.TallyLoaded) return s.Fights;
        s.Fights.TallyLoaded = true;
        int n = 0;
        _fightsAhead.TryGetValue(AIAgent.Cur.Id, out var ahead); _fightsAhead.Remove(AIAgent.Cur.Id);
        string why = ahead == null || ahead.Key != r.World || !string.Equals(ahead.Path, r.EventsPath, StringComparison.Ordinal) ? "no read ahead of this world" : null;
        double waited = 0;
        if (why == null && ahead.TryTake(null, -1, out waited, out why))
        {
            foreach (var f in ahead.Value.Fights) { s.Fights.Count(f.kinds, f.down); n++; }
            s.itemsFrom.UnionWith(ahead.Value.Items);
            if (ahead.Value.Error != null) AIPlayerSpikeMod.LogError("exp: fight tally read failed", ahead.Value.Error);
        }
        else if (ahead != null && ahead.GaveUp) AIPlayerSpikeMod.LogError("exp: fight tally read failed", ahead.Error);
        else
        {
            AIRecords.WaitUnder(r.Dir, "fight tally");   // 기록쓰기분리 condition 3: the fights written this session are on disk before the first read
            n = AIFightTally.Read(r.Dir, (kinds, down) => s.Fights.Count(kinds, down), out Exception err, item => s.itemsFrom.Add(item));
            if (err != null) AIPlayerSpikeMod.LogError("exp: fight tally read failed", err);
        }
        if (waited > 0) AIFrameProf.Add("rec.wait", waited);   // the main thread's wait for the read ahead (as the old WaitUnder's)
        AIPlayerSpikeMod.Log($"EXP: fight tally read from {n} saved fights, {s.itemsFrom.Count} item sources");
        return s.Fights;
    }

    // Snapshot of the character's recent fights and world tally for report building; returns empty lists on failure.
    public static void RecentFightsSnapshot(out List<FightRecord> records, out Dictionary<string, (int fights, int downs)> tally, out float clockNow)
    {
        records = new List<FightRecord>();
        tally = new Dictionary<string, (int fights, int downs)>(StringComparer.Ordinal);
        clockNow = Time.realtimeSinceStartup;
        try
        {
            var r = Rec(S.server, S.player);
            if (r == null) return;
            var log = FightsOf(r, S);
            clockNow = Time.realtimeSinceStartup;
            if (log != null)
            {
                records = new List<FightRecord>(log.Recent);
                tally = log.TallySnapshot();
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: recent fights failed", e); records = new List<FightRecord>(); tally = new Dictionary<string, (int, int)>(StringComparer.Ordinal); }
    }

    // The upper LLM's problem report (answer field "problem", 자연어 명령 decision 6): one event, the only path.
    public static void Problem(string text, string say, int report, string trigger)
    {
        try
        {
            var r = Rec(S.server, S.player);
            if (r == null) return;
            var ents = new List<string>();
            string place = Place(ents);
            r.Event("problem", r.Open?.run, ents, "llm", $"{{\"text\":{ExpJson.S(ExpRun.Trim(text, 200))},\"say\":{ExpJson.S(ExpRun.Trim(say, 100))},\"report\":{report},\"trigger\":{ExpJson.S(trigger)}{place}}}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: problem report failed", e); }
    }

    // The upper LLM changed what happens to the host's instruction (따름 / 미룸 / 포기 / 끝남): an "order" event (합의 2
    // "바꾼 사건은 기록", 검수 작은 지적 4).
    // about: the answer's "about" keys when the answer itself changed the instruction (AIPlanner); null for a change the
    // game made (/ai stop, a goal's end).
    // extra adds the instruction id and, on join end, the close details. noLoad uses only this world's held recorder.
    public static void Order(string instruction, string was, string now, string why, int report, string trigger, IList<string> about = null,
        string src = "llm", string extra = null, bool noLoad = false)
    {
        try
        {
            var r = noLoad ? RecHeld() : Rec(S.server, S.player);
            if (r == null) return;
            string host = AIBody.HostName();
            var ents = HostEnts(host);
            string place = Place(ents);
            r.Event("order", r.Open?.run, ents, src, AIJoinEnd.OrderD(instruction, was, now, why, report, trigger, host, place, extra ?? "", AboutJson(about)));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: order event failed", e); }
    }

    // the recorder of this world this join already holds, or null (never loads one)
    private static ExpRecorder RecHeld()
    {
        var s = S;
        string w = AIPlayerSpikeMod.WorldId;
        return s.rec != null && !string.IsNullOrEmpty(w) && s.world == w ? s.rec : null;
    }

    // ------------------------------------------------------------------ the interaction record (AIActLog)

    private static ExpRecorder FacilityRecorder(AIGoal goal)
    {
        var r = RecHeld();
        return goal != null && goal.IsReal && ReferenceEquals(goal, AIGoals.Goal)
            && ReferenceEquals(goal, r?.OpenToken) && r.Open?.key == KeyOf(goal) ? r : null;
    }

    internal static ExpRun FacilityRun(AIGoal goal) => FacilityRecorder(goal)?.Open;

    internal static string CurrentOpenRunId() => RecHeld()?.Open?.run ?? "";

    internal static void ChestOk(string postedRun, string mode, string item, int2 tile)
    {
        try
        {
            if (mode == "store" || mode == "take")
            {
                var s = S;
                EnsureTrackWorld(s);
                s.facilityNoPaths.ClearWhere($"chest:{tile.x},{tile.y}");
            }
            if (!AIActLog.On || string.IsNullOrEmpty(postedRun)) return;
            if (mode != "store" && mode != "take") return;
            var r = RecHeld();
            if (r?.Open == null || r.Open.run != postedRun) return;
            r.ActOk(mode, item ?? "", $"chest:{tile.x},{tile.y}", tile.x, tile.y, "");
        }
        catch (Exception e) { ActFailed(S, e); }
    }

    private static void EnsureTrackWorld(State s)
    {
        string w = AIPlayerSpikeMod.WorldId ?? "";
        if (w == "") return;
        if (s.trackWorld != w)
        {
            s.facilityNoPaths.Clear();
            s.failRefs.Clear();
            s.trackWorld = w;
        }
    }

    private static string FacilityWorkKeyOf(AIGoal goal)
    {
        if (goal == null || goal.byCode || !goal.whereExplicit) return "";
        if (!AIFacilityAct.ValidWhere(goal.kind, goal.mode, goal.where, out string normWhere, out _, out _, out _, out _)) return "";
        string item = goal.item == ObjectID.None ? "" : goal.item.ToString();
        string second = goal.kind == GoalKind.Cook && goal.mode == "put" && !string.IsNullOrEmpty(goal.second)
            && AIBrain.TryItemPublic(AIActFact.ItemName(goal.second), out var id, out _) && id != ObjectID.None ? id.ToString() : "";
        return AIFacilityAct.WorkKey(goal.kind, goal.mode, item, second, normWhere);
    }

    internal static void NoteFacilityNoPath(AIGoal goal, (int id, int x, int y) way, long actId)
    {
        if (way.id <= 0 || goal == null || goal.byCode || !goal.whereExplicit || string.IsNullOrEmpty(AIPlayerSpikeMod.WorldId)) return;
        if (!AIFacilityAct.ValidWhere(goal.kind, goal.mode, goal.where, out string normWhere, out _, out _, out int tx, out int ty)) return;
        if (tx != way.x || ty != way.y) return;
        string workKey = FacilityWorkKeyOf(goal);
        if (workKey == "") return;
        var s = S;
        EnsureTrackWorld(s);
        s.facilityNoPaths.Note(workKey, normWhere, way, actId);
    }

    internal static bool TryFindLiveFacilityNoPath(AIGoal goal, World server, Entity player, float now, out FacilityNoPathRef entry)
    {
        entry = default;
        if (goal == null || goal.byCode || !goal.whereExplicit || string.IsNullOrEmpty(AIPlayerSpikeMod.WorldId)) return false;
        string workKey = FacilityWorkKeyOf(goal);
        if (workKey == "") return false;
        var s = S;
        EnsureTrackWorld(s);
        if (!s.facilityNoPaths.TryGet(workKey, out _)) return false;
        var live = AIReportGather.CaptureNoPathsNow(server, player, now);
        return s.facilityNoPaths.TryGetLive(workKey, live, out entry);
    }

    internal static long CurrentFailToken()
    {
        if (string.IsNullOrEmpty(AIPlayerSpikeMod.WorldId)) return 0;
        var s = S;
        EnsureTrackWorld(s);
        string run = s.rec?.Open?.run;
        return string.IsNullOrEmpty(run) ? 0 : s.failRefs.CurrentToken(run);
    }

    internal static ReportFailRefSnapshot SnapshotFailRefs(IReadOnlyList<(int id, int x, int y)> liveNoPaths, HashSet<long> keepTokens = null)
    {
        if (string.IsNullOrEmpty(AIPlayerSpikeMod.WorldId)) return new ReportFailRefSnapshot(null, null, liveNoPaths);
        var s = S;
        EnsureTrackWorld(s);
        if (keepTokens != null) s.failRefs.Prune(keepTokens);
        return new ReportFailRefSnapshot(s.failRefs.SnapshotBatches(), s.facilityNoPaths.SnapshotEntries(), liveNoPaths);
    }

    internal static void FacilityOk(AIGoal goal, string mode, string item, string where)
    {
        try
        {
            if (goal != null && goal.IsReal && ReferenceEquals(goal, AIGoals.Goal) && !string.IsNullOrEmpty(where))
            {
                var s = S;
                EnsureTrackWorld(s);
                string clearWhere = AIFacilityAct.ValidWhere(goal.kind, mode, where, out string nw, out _, out _, out _, out _) ? nw : where;
                s.facilityNoPaths.ClearWhere(clearWhere);
            }
            if (!AIActLog.On || goal == null) return;
            if (goal.kind != GoalKind.Maintenance && string.IsNullOrEmpty(item)) return;
            var r = FacilityRecorder(goal);
            if (r == null) return;
            string act = AIFacilityAct.Act(goal.kind, mode);
            if (act == "" || !AIFacilityAct.ValidWhere(goal.kind, mode, where, out string normWhere, out _, out _, out int x, out int y)) return;
            r.ActOk(act, item ?? "", normWhere, x, y, "");
        }
        catch (Exception e) { ActFailed(S, e); }
    }

    // the goal run open now (null: none, or no memory this join)
    internal static ExpRun OpenRun(World server, Entity player)
    {
        try { var r = Rec(server, player); return r?.Open; }
        catch { return null; }
    }

    // Where the character stands and who is near, on a failure seen now (what the skill read itself is kept).
    internal static void ActAround(World server, Entity player, AIActFact f)
    {
        try
        {
            if (!f.HasMe && Alive(server, player) && server.EntityManager.HasComponent<LocalTransform>(player))
            {
                int2 t = AIBody.TileOf(server.EntityManager.GetComponentData<LocalTransform>(player).Position);
                f.HasMe = true; f.MeX = t.x; f.MeY = t.y;
            }
            if (f.With == null && Alive(server, player)) f.With = PeopleNear(server, player);
        }
        catch (Exception e) { ActFailed(S, e); }
    }

    // an act event on run (the run open when it happened; null none): ents item, and the 16-tile cell and biome of its tile (of the
    // character's own when the act has none). Never throws (a failure logged once per character).
    internal static long Act(World server, Entity player, string run, AIActFact f)
    {
        var s = S;
        try
        {
            var r = Rec(server, player);
            if (r == null || f == null) return -1;
            var ents = new List<string>();
            if (!string.IsNullOrEmpty(f.Item)) ents.Add("item:" + f.Item);
            if (!string.IsNullOrEmpty(f.Second) && f.Second != f.Item) ents.Add("item:" + f.Second);
            ActAround(server, player, f);
            if (f.HasTile || f.HasMe) PlaceAt(server, ents, f.HasTile ? new[] { f.X, f.Y } : new[] { f.MeX, f.MeY });
            long id = r.Act(run, ents, f);
            if (FailRefEntry.IsSafeId(id) && f.Res == "fail" && !string.IsNullOrEmpty(run)
                && !(AIFacilityNoPath.IsFacilityAct(f.Act) && f.WhyCode != "approach_no_path"))
            {
                EnsureTrackWorld(s);
                s.failRefs.Record(run, id, f.TargetType == "tile", f.X, f.Y, f.Why, f.HasTile);
            }
            return id;
        }
        catch (Exception e) { ActFailed(s, e); return -1; }
    }

    // an ok tile of the open run (summed, written with its goal_end). Never throws.
    internal static void ActOk(World server, Entity player, string act, string item, string where, int x, int y, string tileset, string ground = null)
    {
        var s = S;
        try { Rec(server, player)?.ActOk(act, item, where, x, y, tileset, ground); }
        catch (Exception e) { ActFailed(s, e); }
    }
    private static void ActFailed(State s, Exception e)
    {
        if (s.actErrLogged) return;
        s.actErrLogged = true;
        AIPlayerSpikeMod.LogError("exp: act record failed (logged once; that act is not recorded)", e);
    }

    // ------------------------------------------------------------------ talk (호스트-기억)

    // the say names the host: the name not inside a longer Latin word or number (review S5: "Lu" in "Lucky" is not it)
    private static bool Names(string text, string name) =>
        !string.IsNullOrEmpty(name) && System.Text.RegularExpressions.Regex.IsMatch(text ?? "", "(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(name) + "(?![A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static List<string> HostEnts(string host) => string.IsNullOrEmpty(host) ? new List<string>() : new List<string> { "player:" + host };

    // The d parts of where this character stands and who is near (Place) with no key added to the event's ents.
    private static string Here() => Place(new List<string>());

    // Where this character stands now and who is near: adds "cell:x,y" (the 16-tile cell) and "area:<biome>" (when the biome is
    // known) to ents and gives the d parts ,"tile":[x,y],"with":[…]. Only the positions and the cached biome are read (not Cond:
    // that walks the bag and the memory). "" and nothing added when the character is not in the world.
    private static string Place(List<string> ents)
    {
        try
        {
            var s = S;
            if (!Alive(s.server, s.player)) return "";
            var em = s.server.EntityManager;
            if (!em.HasComponent<LocalTransform>(s.player)) return "";
            int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(s.player).Position);
            return PlaceAt(s.server, ents, new[] { t.x, t.y }) + ExpMoment.WithJson(PeopleNear(s.server, s.player));
        }
        catch { return ""; }
    }

    // A tile's keys (its 16-tile cell and its biome, when known) added to ents, and its d part ,"tile":[x,y]; "" for no tile.
    private static string PlaceAt(World server, List<string> ents, int[] tile)
    {
        if (tile == null) return "";
        ents.Add($"cell:{(int)math.floor(tile[0] / 16f)},{(int)math.floor(tile[1] / 16f)}");
        string area = server != null && server.IsCreated ? BiomeAt(server, new int2(tile[0], tile[1])) : "";
        if (area != "") ents.Add("area:" + area);
        return ExpMoment.TileJson("tile", tile);
    }

    // The people within 10 tiles, alive (AITeammates.NearbyNames); null when they could not be looked at.
    private static List<string> PeopleNear(World server, Entity player)
    {
        try { return AITeammates.NearbyNames(server, player, 10f); }
        catch { return null; }
    }

    // This character's moment now, the people near and on screen as they are now.
    private static ExpMoment MomentNow(World server, Entity player, ExpRecorder r)
    {
        var m = new ExpMoment { T = r.Clock(), Play = r.Play, Tile = TileNow(), Run = r.Open?.run };
        try { m.With = AITeammates.NearbyNames(server, player, 10f, out var all); m.OnScreen = all; }
        catch { m.With = m.OnScreen = null; }
        return m;
    }

    // The acting character's moment now for a record written later (AIDeathWatch: a boss died); null: it holds no record of this world.
    internal static ExpMoment MomentHeld(World server, Entity player)
    {
        try { var r = RecHeld(); return r == null || !Alive(server, player) ? null : MomentNow(server, player, r); }
        catch { return null; }
    }

    // Everyone on screen now; null when they could not be looked at.
    private static List<string> PeopleOnScreen(World server, Entity player)
    {
        try { AITeammates.NearbyNames(server, player, 0f, out var all); return all; }
        catch { return null; }
    }

    // The d part ,"about":[...] of the answer's "about" keys (AIPlanProtocol.AboutKeys); "" when there are none.
    private static string AboutJson(IList<string> about) => about == null || about.Count == 0 ? "" : $",\"about\":{ExpJson.Arr(about)}";

    // The host spoke to this character (@its name or @모두, AIPlayerSpikeMod.TryHandleMention): a "chat" event with the
    // host's words as said and their character name, so the memory graph can tell what was said with the host.
    // Never throws.
    public static void ChatHeard(string host, string text, IList<string> to, bool all)
    {
        try
        {
            var r = Rec(S.server, S.player);
            if (r == null) return;
            var ents = HostEnts(host);
            string place = Place(ents);
            r.Event("chat", r.Open?.run, ents, "host",
                $"{{\"from\":{ExpJson.S(string.IsNullOrEmpty(host) ? "호스트" : host)},\"role\":\"host\",\"to\":{ExpJson.Arr(to)},\"all\":{(all ? "true" : "false")},\"text\":{ExpJson.S(ExpRun.Trim(text, 300))}{place}}}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: chat event failed", e); }
    }

    // This character's say (AIPlanner.Say): a "chat" event of its own words. Said while answering the host (host_said /
    // host_goal) or naming the host, it is linked to the host. about: the "about" keys of the answer that said it. Never throws.
    // 기억 정비 R5 (2026-11-12): text is the whole say (the chat window had 80 + "…" then, and the end of a long answer —
    // its conclusion — was lost: e:273 the cause it gave after a recall). Not cut here (ExpRun.Trim keeps all).
    public static void ChatSaid(string text, string trigger, IList<string> about = null)
    {
        try
        {
            var r = Rec(S.server, S.player);
            if (r == null) return;
            string host = AIBody.HostName();
            if (!(AIPlanRules.IsHostTrigger(trigger) || Names(text, host))) host = "";
            var ents = HostEnts(host);
            string place = Place(ents);
            r.Event("chat", r.Open?.run, ents, "llm",
                $"{{\"from\":{ExpJson.S(AIAgent.Cur.Name)},\"role\":\"me\",\"host\":{ExpJson.S(host)},\"text\":{ExpJson.S(ExpRun.Cap(text))},\"trigger\":{ExpJson.S(trigger)}{place}{AboutJson(about)}}}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: chat event failed", e); }
    }

    // Captures the report's structured experience snapshot using the report's shared unix clock.
    public static ExpReportFacts CaptureReport(World server, Entity player, IList<string> candidates, long unixNow, ExpSlim slim = null)
    {
        try
        {
            var r = Rec(server, player);
            if (r == null) return null;
            var sw = Stopwatch.StartNew();
            string lastKey = AIBrain.Goal.IsReal ? KeyOf(AIBrain.Goal) : S.lastEndedKey;
            var craftMemo = new Dictionary<string, (int, int)>();
            var placeSlotMemo = new Dictionary<string, int>(StringComparer.Ordinal);
            var facts = r.CaptureReport(Cond(server, player), lastKey, candidates,
                name => Enum.TryParse(name, out ObjectID id) && id != ObjectID.None ? AIMemory.CountOres(id) : 0,
                name =>
                {
                    if (craftMemo.TryGetValue(name, out var v)) return v;
                    v = Enum.TryParse(name, out ObjectID id) && id != ObjectID.None ? CraftState(server, player, id) : (-1, -1);
                    craftMemo[name] = v; return v;
                }, slim, unixNow,
                name =>
                {
                    if (placeSlotMemo.TryGetValue(name, out int st)) return st;
                    st = Enum.TryParse(name, out ObjectID id) && id != ObjectID.None ? AIBasePlanPlace.PlaceSlotState(server, id) : -1;
                    placeSlotMemo[name] = st; return st;
                });
            AIPlayerSpikeMod.Log($"EXP: report facts captured in {sw.Elapsed.TotalMilliseconds:F1} ms (goal runs {r.Book.Rows.Count})");
            return facts;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: report capture failed", e); return null; }
    }

    // Returns item names whose latest unresolved place:<item> block is a main-base base_plan no_spot.
    internal static List<string> UnresolvedPlaceNoSpotItems()
    {
        var list = new List<string>();
        try
        {
            var r = RecHeld();
            if (r == null) return list;
            foreach (var kv in r.Book.ByKey)
            {
                if (!kv.Key.StartsWith("place:", StringComparison.Ordinal)) continue;
                var bl = ExpReport.BlocksSinceDone(kv.Value);
                if (bl.Count == 0) continue;
                var last = bl[bl.Count - 1];
                if (ExpResolve.Cls(last) != "no_spot" || last.placeSlot != 0) continue;
                string item = kv.Key.Substring("place:".Length);
                if (!string.IsNullOrEmpty(item)) list.Add(item);
            }
        }
        catch { }
        return list;
    }

    // ------------------------------------------------------------------ eating (먹은음식-기억, 2026-11-12)

    // Food was eaten: its count went down by n (EatSkill: 1; the inventory "use" of an eatable: what it used). Written at
    // once as one "eat" event (HEAD decision after review 1: a meal written when it closed was missing from recall for
    // 30 s–2 min, was lost on a hard quit and stood out of order); the memory graph shows eats within 30 s as one meal.
    // Never throws; a failed write is logged once per character (review 1 F5).
    public static void Ate(World server, Entity player, ObjectID id, int variation, int n = 1)
    {
        var s = S;
        try
        {
            var r = Rec(server, player);
            if (r == null || id == ObjectID.None || n <= 0) return;
            int[] tile = null;
            int hunger = -1;
            List<string> with = null;
            if (Alive(server, player))
            {
                with = PeopleNear(server, player);
                var em = server.EntityManager;
                if (em.HasComponent<LocalTransform>(player)) { int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(player).Position); tile = new[] { t.x, t.y }; }
                if (em.HasComponent<HungerCD>(player)) hunger = em.GetComponentData<HungerCD>(player).hunger;
            }
            string d = AIMealLog.Json(id.ToString(), variation, n, AIFood.HungerAdd(server, id, variation), hunger, tile, with);
            r.Event("eat", r.Open?.run, AIMealLog.Ents(id.ToString()), "game", d);
            AIPlayerSpikeMod.Log($"EXP: eat event: {d}");
        }
        catch (Exception e)
        {
            if (s.eatErrLogged) return;
            s.eatErrLogged = true;
            AIPlayerSpikeMod.LogError("exp: eat event failed (logged once; this eat is not recorded)", e);
        }
    }

    // ------------------------------------------------------------------ 기록 쪽 엮기 M2 (2026-11-15)
    // Design work/2026-11/2026-11-15-기억앞단-전호출 5-1 L7·L8·L9. Each hook has its own try and never throws: a failure is
    // logged once per character (as Ate, 검수 1 F5) and never stops what the caller does nor any other record.

    // L7: the travel skill closed an exit it took (AITravel.NoteExitResult). A blocked one goes onto the open goal run
    // (ExpRecorder.NoteBlocked) and is written with its goal_end. In memory only until then: no file write here.
    public static void ExitResult(int x, int y, int dir, string outcome, ExitOutcome kind, int steps, bool aborted)
    {
        if (aborted || !ExitOutcomes.Blocked(kind)) return;
        var s = S;
        try
        {
            var r = Rec(s.server, s.player);
            if (r != null && r.NoteBlocked(x, y, dir, outcome, ExitOutcomes.Blocked(kind), steps)) AIPlayerSpikeMod.Log($"EXP: blocked exit kept for the goal end: {ExpBlocked.Key(x, y, ExpBlocked.Dir(dir))} '{outcome}' ({steps} tiles)");
        }
        catch (Exception e)
        {
            if (s.blockedErrLogged) return;
            s.blockedErrLogged = true;
            AIPlayerSpikeMod.LogError("exp: blocked exit not kept (logged once; this exit is not recorded)", e);
        }
    }

    // L8: the upper LLM's answer changed this character's avoid list (AIPlanner.ApplyAvoid): one avoid_set / avoid_clear
    // event per zone (AvoidChange). Each event in its own try: one that fails does not keep the others out.
    public static void AvoidChanged(List<AvoidChange> changes, int zonesAfter, int report, long nowUnix)
    {
        if (changes == null || changes.Count == 0) return;
        var s = S;
        ExpRecorder r;
        try { r = Rec(s.server, s.player); }
        catch (Exception e) { AvoidFailed(s, e); return; }
        if (r == null) return;
        string spot = Alive(s.server, s.player) ? ExpMoment.TileJson("me", TileNow()) + ExpMoment.WithJson(PeopleNear(s.server, s.player)) : "";
        foreach (var c in changes)
        {
            try
            {
                var ents = new List<string>();
                if (c.Zone != null && AIPlaces.Parse(c.Zone.At ?? "", out var pr, out _) && pr.HasTile) ents.Add($"cell:{(int)Math.Floor(c.Zone.X / 16.0)},{(int)Math.Floor(c.Zone.Y / 16.0)}");   // the cell key every event uses (ExpCond.cell)
                r.Event(c.Kind, r.Open?.run, ents, "llm", AvoidChange.Json(c, zonesAfter, report, nowUnix, r.ClockText(), spot));
            }
            catch (Exception e) { AvoidFailed(s, e); }
        }
    }
    private static void AvoidFailed(State s, Exception e)
    {
        if (s.avoidErrLogged) return;
        s.avoidErrLogged = true;
        AIPlayerSpikeMod.LogError("exp: avoid event failed (logged once; that change is not recorded)", e);
    }

    // L9: what the world chat file keeps of a line besides the line itself (AIChatFile): the whole text, the speaker's
    // tile and every loaded member's play seconds now. Never throws (a failure: the line is written with what is known).
    internal static ChatFileExtra ChatExtra(string full, int[] tile)
    {
        var x = new ChatFileExtra { Full = full, Tile = tile };
        string w = AIPlayerSpikeMod.WorldId;
        if (AIMemSql.WorldOn) x.Live = new List<string>();   // 기억 SQLite B5 W9 (N1): who of them runs now — only for the memory database
        foreach (var a in AIAgent.All)
        {
            try
            {
                using (AIAgent.Enter(a))
                {
                    var s = S;
                    if (s.rec != null && s.rec.Loaded && s.world == w)
                    {
                        x.Plays.Add(new KeyValuePair<string, double>(a.Id, s.rec.Play));
                        // running: its Tick holds the world (AIExperience.Tick sets server each frame; OnReset — /ai off, a leave —
                        // clears it, and the play clock stops with it) and runs — B13 fix: /ai hold keeps the world but the held frame
                        // skips the planner, so the play clock stops too (AIChatReplay.ClockRuns: the file's time line calls it away)
                        if (x.Live != null && AIChatReplay.ClockRuns(s.server != null, AITestControl.HoldsBody)) x.Live.Add(a.Id);
                    }
                }
            }
            catch (Exception e)
            {
                var s = S;
                if (!s.chatExtraErrLogged) { s.chatExtraErrLogged = true; AIPlayerSpikeMod.LogError($"exp: play seconds of {a.Id} for the chat file not read (logged once)", e); }
            }
        }
        return x;
    }

    // The tile the human host stands on (null: not known).
    internal static int[] HostTile(World server)
    {
        try
        {
            if (server == null || !server.IsCreated) return null;
            var e = AIBody.HostEntity(server);
            if (e == Entity.Null) return null;
            int2 t = AIBody.TileOf(server.EntityManager.GetComponentData<LocalTransform>(e).Position);
            return new[] { t.x, t.y };
        }
        catch { return null; }
    }

    // The tile this character stands on (null: not known).
    internal static int[] TileNow()
    {
        try
        {
            var s = S;
            if (!Alive(s.server, s.player)) return null;
            var em = s.server.EntityManager;
            if (!em.HasComponent<LocalTransform>(s.player)) return null;
            int2 t = AIBody.TileOf(em.GetComponentData<LocalTransform>(s.player).Position);
            return new[] { t.x, t.y };
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ per frame

    public static void Tick(World server, Entity player, float now)
    {
        var s = S; s.server = server; s.player = player;
        var r = Rec(server, player);
        if (r == null) return;
        if (s.lastTick >= 0f) r.Play += math.clamp(now - s.lastTick, 0f, 1f);
        s.lastTick = now;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<HealthCD>(player)) return;
        int hp = em.GetComponentData<HealthCD>(player).health;
        if (s.fightHpPrev >= 0 && hp < s.fightHpPrev)
        {
            if (s.inFight) s.fightDamage += s.fightHpPrev - hp;
            s.fightSpan?.Hurt(s.fightHpPrev - hp);
        }
        s.fightHpPrev = hp;
        // downs: AIVitals.Tick (earlier in the same frame) counts them and writes deaths.log
        int downs = AIVitals.Downs;
        if (s.lastDowns < 0 || downs < s.lastDowns) s.lastDowns = downs;
        else if (downs > s.lastDowns) { s.lastDowns = downs; OnDown(server, player, s, r); }
        if (s.hpKnown && s.wasDown && hp > 0) r.Event("back_up", r.Open?.run, null, "game", $"{{\"hp\":{hp}{Here()}}}");   // where it stood up
        s.hpKnown = true; s.wasDown = hp <= 0;
        if (now >= s.nextExpTick) { s.nextExpTick = now + AICombatExperience.TickEvery; AICombatExperience.Tick(server, player, now); }
        if (now >= s.nextScan) { s.nextScan = now + 1f; ScanFight(server, player, now, s, r); }
        if (now >= s.nextSlow) { s.nextSlow = now + 2f; ScanArea(server, player, now, s, r); ScanItems(server, player, s, r); }
        if (now >= s.nextSave) { s.nextSave = now + 30f; r.SaveState(); }
        else if (r.StateFailed && s.nextSave - now > 5f) s.nextSave = now + 5f;   // 기록쓰기분리 구현 2: a state write that failed for good is tried again in 5 s
    }

    private static void OnDown(World server, Entity player, State s, ExpRecorder r)
    {
        // 쓰러진 원인 (2026-11-11): the down's values straight from AIVitals (the sentence was read back out of deaths.log
        // through a pattern that cut it at the first ';' and at 90 characters). enemies stays "the enemies seen at the
        // down" (none in view now: those of the last sample); what did it is `by`.
        // 기억 정비 R3 (2026-11-12): the enemies in view and the conditions are the down's own (AIVitals read them at the
        // down); read here only when AIVitals could not.
        var info = AIVitals.LastDown;
        List<string> enemies;
        if (info?.SeenNow != null) enemies = new List<string>(info.SeenNow);
        else { var o = AIObservation.Take(server, player, false); enemies = o.enemies.OrderBy(e => e.dist).Select(e => e.id.ToString()).Distinct().ToList(); }
        string cause = info != null ? info.Cause : "";
        if (info == null) { var last = AIVitals.RecentDowns(1); if (last.Count > 0) cause = last[0]; }
        if (enemies.Count == 0 && info != null) enemies.AddRange(info.Seen);
        long id = r.Down(enemies, cause, info?.Cond ?? Cond(server, player), info?.By, info != null ? new[] { info.TileX, info.TileZ } : TileNow(), info?.Near ?? "",
            info?.Goal, info != null ? AIDownCause.DoingAtDown(info.Skill, info.Last) : null, info?.Last, PeopleNear(server, player));   // 기억 정비 R1
        AIVitals.NameDown(r.KeyOf(id));
        r.MergeOpenDownCond(AICombatBossRead.PeekRecentBossAliveCond(Time.realtimeSinceStartup));
        AIPlayerSpikeMod.Log($"EXP: down recorded (run {r.Open?.run ?? "none"}, by [{(info != null ? string.Join(",", info.By.ConvertAll(b => $"{b.Kind}:{b.Name}")) : "")}]{(!string.IsNullOrEmpty(info?.Near) ? $", near {info.Near}" : "")}, enemies seen [{string.Join(",", enemies)}])");
    }

    // ------------------------------------------------------------------ what a down took and what came back

    // At the stand-up: what this down's grave holds (read from the grave itself; no grave found: not known, no "lost"). An empty grave
    // says so with an empty "lost". Never throws.
    internal static void DownLost(World server, Entity player, DownLoss l, Entity grave)
    {
        try
        {
            var r = Rec(server, player);
            if (r == null) return;
            var lost = l.GraveFound && server.EntityManager.Exists(grave) && server.EntityManager.HasBuffer<ContainedObjectsBuffer>(grave)
                ? AIBody.InventoryCounts(server, grave).ToDictionary(kv => kv.Key.ToString(), kv => kv.Value) : null;
            var ents = LossEnts(l.Key, lost);
            string place = PlaceAt(server, ents, l.GraveFound ? new[] { l.GraveX, l.GraveZ } : new[] { l.X, l.Z });
            long id = r.Event("down_loss", r.Open?.run, ents, "game",
                $"{{{KeyJson("down", l.Key)}\"grave\":{(l.GraveFound ? "true" : "false")}{place}{ExpMoment.TileJson("me", TileNow())}{CountsJson("lost", lost)}{ExpMoment.WithJson(PeopleNear(server, player))}}}");
            AIPlayerSpikeMod.Log($"EXP: down_loss e:{id} of down {l.Key ?? "?"}: {(lost == null ? "what the grave holds is not known" : CountsJson("lost", lost).Substring(1))}");
        }
        catch (Exception e) { LossFailed(e); }
    }

    // Things of an own grave came into the bag (AIBagLedger). how: "open" (the grave was opened: had what it held, back what came, fell
    // what stayed in it) · "pickup" (from the ground). down: the down's key; open: the opening's; null: not known. Returns this
    // event's key, null when not written. Never throws.
    internal static string DownBack(World server, Entity player, string down, string open, int[] tile, string how, Dictionary<string, int> had, Dictionary<string, int> back, Dictionary<string, int> fell)
    {
        try
        {
            var r = Rec(server, player);
            if (r == null) return null;
            var ents = LossEnts(down, had ?? back);
            string place = PlaceAt(server, ents, tile);
            long id = r.Event("down_back", r.Open?.run, ents, "game",
                $"{{{KeyJson("down", down)}{KeyJson("open", open)}\"how\":{ExpJson.S(how)}{place}{ExpMoment.TileJson("me", TileNow())}{CountsJson("had", had)}{CountsJson("back", back)}{CountsJson("fell", fell)}{ExpMoment.WithJson(PeopleNear(server, player))}}}");
            AIPlayerSpikeMod.Log($"EXP: down_back e:{id} {how} of down {down ?? "?"}: {CountsJson("back", back).Substring(1)}{CountsJson("fell", fell)}");
            return r.KeyOf(id);
        }
        catch (Exception e) { LossFailed(e); return null; }
    }

    private static void LossFailed(Exception e)
    {
        var s = S;
        if (s.lossErrLogged) return;
        s.lossErrLogged = true;
        AIPlayerSpikeMod.LogError("exp: down loss record failed (logged once; that record is missing)", e);
    }

    private static List<string> LossEnts(string down, Dictionary<string, int> items)
    {
        var ents = new List<string>();
        if (down != null) ents.Add("down:" + down);
        if (items != null) ents.AddRange(items.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => "item:" + k));
        return ents;
    }
    private static string KeyJson(string key, string value) => value == null ? "" : $"\"{key}\":{ExpJson.S(value)},";
    // the d part of counted items, by name; "" when not known
    private static string CountsJson(string key, Dictionary<string, int> counts) => counts == null ? ""
        : $",\"{key}\":{{{string.Join(",", counts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{ExpJson.S(kv.Key)}:{kv.Value}"))}}}";

    // ------------------------------------------------------------------ where an item came from

    // An item came into the bag from a confirmed source (AIBagLedger): one item_from the first time for this item and source, and once a kill
    // for a boss's (AIItemSource.Key); from someone else's grave one each time. Returns the event's id; 0: written before; -1: not written.
    // Never throws.
    internal static long ItemFrom(World server, Entity player, string item, int count, AIItemSource from)
    {
        var s = S;
        string key = from.Key(item);
        bool added = false;
        try
        {
            var r = Rec(server, player);
            if (r == null) return -1;
            FightsOf(r, s);   // the pairs of the saved events first
            if (!from.EachTime && !(added = s.itemsFrom.Add(key))) return 0;
            var ents = from.Ents(item);
            var me = TileNow();
            string place = PlaceAt(server, ents, from.Tile);
            if (from.Tile == null) PlaceAt(server, ents, me);   // its keys are of where the character stands
            return r.Event("item_from", r.Open?.run, ents, "game",
                $"{{\"item\":{ExpJson.S(item)},\"count\":{count},\"src\":{from.Json()}{place}{ExpMoment.TileJson("me", me)}{(from.Foe != "" ? $",\"foe\":{ExpJson.S(from.Foe)}" : "")}{ExpMoment.WithJson(PeopleNear(server, player))}}}");
        }
        catch (Exception e)
        {
            if (added) s.itemsFrom.Remove(key);
            if (!s.itemErrLogged) { s.itemErrLogged = true; AIPlayerSpikeMod.LogError("exp: item source record failed (logged once; that record is missing)", e); }
            return -1;
        }
    }

    // Records a confirmed boss kill from the combat body so fast kills before the next 1s ScanFight are not missed.
    public static void RecordConfirmedBossKill(World server, Entity player, ObjectID bossId, Entity bossEntity, float3 bossPos, int lastHp, int maxHp, float now)
    {
        try
        {
            if (server == null || !server.IsCreated || player == Entity.Null || bossId == ObjectID.None) return;
            var s = S;
            var r = Rec(server, player);
            if (r == null) return;
            if (bossEntity != Entity.Null && s.bossKillRecorded.TryGetValue(bossEntity, out float prevAt) && now - prevAt < 30f)
                return;
            string id = bossId.ToString();
            s.bosses.TryGetValue(bossEntity, out var seen);
            RecordBossKillEvent(server, player, s, r, bossEntity, id, seen, lastHp, maxHp, now);
            if (s.inFight)
            {
                s.fightBoss = id;
                s.fightSeen.Remove(bossEntity);
            }
            s.fightSpan?.Fall(bossEntity.Index, bossEntity.Version);
            if (bossEntity != Entity.Null) s.bosses.Remove(bossEntity);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("exp: confirmed boss kill record failed", e); }
    }

    // The kill's place and time are the dead entity's own (AIDeathWatch), and where this character stood, its run and who was on screen are
    // of that same moment. Not read: no tile, only where it was last on screen; the character's part is then of the last look that saw the
    // boss alive (seen: what s.bosses holds of it), "me_at" says when, and the run only when it is still the one open.
    private static void RecordBossKillEvent(World server, Entity player, State s, ExpRecorder r, Entity bossEntity, string bossName, State.SeenBoss seen, int lastHp, int maxHp, float now)
    {
        if (bossEntity != Entity.Null)
        {
            if (s.bossKillRecorded.Count > 64) s.bossKillRecorded.Clear();
            s.bossKillRecorded[bossEntity] = now;
        }
        try
        {
            bool read = AIDeathWatch.TryBoss(server, bossEntity, out var death);
            var then = read ? death.Moments[AIAgent.Cur.Index] : null;
            var at = then ?? seen.Read ?? MomentNow(server, player, r);
            IList<string> people = at.OnScreen ?? new string[0];
            string foe = seen.Foe ?? (bossEntity != Entity.Null ? FoeMark(server, bossEntity) : "");
            var ents = new List<string> { "enemy:" + bossName };
            if (foe != "") ents.Add("boss:" + foe);
            ents.AddRange(people.Select(p => "player:" + AIMemRules.NearbyName(p)));
            string died = !read ? "" : (then != null ? then.AtJson() : ExpMoment.AtJson(death.Unix, Math.Max(0, r.Play - (now - death.At)))) + PlaceAt(server, ents, TileOf(death.Pos));
            string meAt = then != null ? "" : ExpMoment.TimeJson("me_at", at.T, at.Play);
            string last = seen.View != null ? ExpMoment.TileJson("last_tile", TileOf(seen.ViewPos)) : "";
            r.Event("boss_kill", then != null || at.Run == r.Open?.run ? at.Run : null, ents, "game",
                $"{{\"boss\":{ExpJson.S(bossName)}{died}{last}{ExpMoment.TileJson("me", at.Tile)}{meAt}{ExpMoment.WithJson(at.OnScreen)},\"last_hp\":{lastHp},\"max\":{maxHp}{(seen.SeenEv > 0 ? $",\"seen\":{seen.SeenEv}" : "")},\"foe\":{ExpJson.S(foe)},\"note\":\"화면에서 쓰러짐을 봄. 누가 몇 번 쳤는지는 모름\",\"c\":{Cond(server, player).ToJson()}}}");
            AIPlayerSpikeMod.Log($"EXP: boss kill {bossName} {foe} seen (with {string.Join(",", people)}; place {(read ? "read" : "not read")}, own moment {(then != null ? "of the death" : "of the last look at it")})");
        }
        catch (Exception e) { BossFailed(s, e); }
    }

    // ------------------------------------------------------------------ boss encounters

    private static readonly string _foeRun = Guid.NewGuid().ToString().Substring(0, 8);
    private static World _foeWorld;
    private static int _foeWorldNo;
    // A server entity's mark, the same for every character of this process: "<this run>.<server world's number>:<Index>:<Version>".
    internal static string FoeMark(World server, Entity e)
    {
        if (!ReferenceEquals(server, _foeWorld)) { _foeWorld = server; _foeWorldNo++; }
        return $"{_foeRun}.{_foeWorldNo}:{e.Index}:{e.Version}";
    }

    private static int[] TileOf(float3 pos) { int2 t = AIBody.TileOf(pos); return new[] { t.x, t.y }; }

    private static void BossFailed(State s, Exception e)
    {
        if (s.bossErrLogged) return;
        s.bossErrLogged = true;
        AIPlayerSpikeMod.LogError("exp: boss record failed (logged once; that record is missing)", e);
    }

    // An encounter begins: a living boss came on screen. Returns the event's id (0: not written).
    private static long BossSeen(World server, Entity player, State s, ExpRecorder r, State.SeenBoss b)
    {
        try
        {
            s.bossAbsent.RemoveAll(x => x.boss == b.Id || x.boss == "" && math.distance((float2)x.tile, b.ViewPos.xz) <= AIBossMemRules.SameRadius);
            bool first = r.Bosses.Add(b.Id);
            var ents = new List<string> { "enemy:" + b.Id, "boss:" + b.Foe };
            string place = PlaceAt(server, ents, TileOf(b.ViewPos));
            return r.Event("boss_seen", b.View.Run, ents, "game",
                $"{{\"boss\":{ExpJson.S(b.Id)},\"first\":{(first ? "true" : "false")},\"hp\":{b.ViewHp},\"max\":{b.Max}{place}{ExpMoment.TileJson("me", b.View.Tile)},\"foe\":{ExpJson.S(b.Foe)}{ExpMoment.WithJson(b.View.With)},\"c\":{Cond(server, player).ToJson()}}}");
        }
        catch (Exception e) { BossFailed(s, e); return 0; }
    }

    // An encounter ends without a kill. why: unseen (not read for 60 s) · gone (the entity is no longer there, no kill confirmed) ·
    // leave (the join ended). Everything in it is of the last moment the boss was on screen.
    private static void BossLeft(State s, ExpRecorder r, State.SeenBoss b, string why)
    {
        if (b.SeenEv <= 0) return;
        try
        {
            var ents = new List<string> { "enemy:" + b.Id, "boss:" + b.Foe };
            string place = PlaceAt(s.server, ents, TileOf(b.ViewPos));
            r.Event("boss_left", b.View.Run, ents, "game",
                $"{{\"boss\":{ExpJson.S(b.Id)},\"seen\":{b.SeenEv}{b.View.AtJson()}{place}{ExpMoment.TileJson("me", b.View.Tile)},\"hp\":{b.ViewHp},\"max\":{b.Max},\"foe\":{ExpJson.S(b.Foe)},\"why\":{ExpJson.S(why)}{ExpMoment.WithJson(b.View.With)}}}");
        }
        catch (Exception e) { BossFailed(s, e); }
    }

    // A place where a boss should be (a hunt's target, a remembered place) was looked at and it is not there: written once per boss and
    // place while the tile is on screen, again only after that boss was seen. boss None: which one is not known.
    internal static void BossAbsent(ObjectID boss, int2 tile)
    {
        var s = S;
        try
        {
            var r = Alive(s.server, s.player) ? Rec(s.server, s.player) : null;
            if (r == null) return;
            float3 pos = s.server.EntityManager.GetComponentData<LocalTransform>(s.player).Position;
            if (!AIVision.CanSee(pos, (float2)tile)) return;
            string id = boss == ObjectID.None ? "" : boss.ToString();
            if (s.bossAbsent.Exists(x => (x.boss == id || id == "") && math.distance((float2)x.tile, (float2)tile) <= AIBossMemRules.SameRadius)) return;
            s.bossAbsent.Add((id, tile));
            var ents = new List<string>();
            if (id != "") ents.Add("enemy:" + id);
            string place = PlaceAt(s.server, ents, new[] { tile.x, tile.y });
            r.Event("boss_absent", r.Open?.run, ents, "game",
                $"{{\"boss\":{ExpJson.S(id)}{place}{ExpMoment.TileJson("me", TileOf(pos))}{ExpMoment.WithJson(PeopleNear(s.server, s.player))}}}");
        }
        catch (Exception e) { BossFailed(s, e); }
    }

    // A fight span that closed: its event, the tally and the recent fights. "c" is read now, when it closes (the bag is not walked at every
    // look of a fight): "c_at" says so.
    private static void RecordFight(World server, Entity player, State s, ExpRecorder r, AIFightSpan f, float now)
    {
        if (!AIFightLog.ShouldRecord(f.Secs, f.Downs, f.Boss, f.EndHp, f.MaxHp)) return;
        try
        {
            var ents = f.Enemies.Keys.Select(k => "enemy:" + k).ToList();
            ents.AddRange(f.With.Select(p => "player:" + AIMemRules.NearbyName(p)));
            if (f.Boss != "") ents.Add("boss:" + f.BossMark);
            string place = PlaceAt(server, ents, f.At.Tile);
            string boss = f.Boss != "" ? $"{ExpMoment.TileJson("boss_tile", f.BossTile)},\"foe\":{ExpJson.S(f.BossMark)}" : "";
            string en = string.Join(",", f.Enemies.Select(kv => $"{ExpJson.S(kv.Key)}:{kv.Value}"));
            string fell = string.Join(",", f.Fell.Select(kv => $"{ExpJson.S(kv.Key)}:{kv.Value}"));
            var log = FightsOf(r, s);   // read the saved tally before this fight is written, so it is not counted twice
            r.Event("fight", f.At.Run, ents, "game",
                $"{{\"secs\":{ExpJson.N(Math.Round(f.Secs, 1))},\"enemies\":{{{en}}},\"with\":{ExpJson.Arr(f.With)},\"together\":{(f.With.Count > 0 ? "true" : "false")},\"downs\":{f.Downs},\"boss\":{ExpJson.S(f.Boss)},\"end_hp\":{f.EndHp},\"max_hp\":{f.MaxHp},\"damage\":{f.Damage},\"fell\":{{{fell}}}{f.At.AtJson()}{place}{ExpMoment.TileJson("start", f.First.Tile)}{boss}{ExpMoment.TimeJson("c_at", r.Clock(), r.Play)},\"c\":{Cond(server, player).ToJson()}}}");
            var rec = new FightRecord { Unix = f.At.T, TimelineSeq = AITimelineSeq.Next(), At = f.Last, Secs = f.Secs, Downs = f.Downs, Damage = f.Damage, EndHp = f.EndHp, MaxHp = f.MaxHp,
                Enemies = new Dictionary<string, int>(f.Enemies), Fell = new Dictionary<string, int>(f.Fell) };
            log.Add(rec);
            AIPlayerSpikeMod.Log($"EXP: fight ended: {log.Line(rec, now)}");
        }
        catch (Exception e)
        {
            if (s.fightErrLogged) return;
            s.fightErrLogged = true;
            AIPlayerSpikeMod.LogError("exp: fight record failed (logged once; that fight is not recorded)", e);
        }
    }

    private static void ScanFight(World server, Entity player, float now, State s, ExpRecorder r)
    {
        var em = server.EntityManager;
        var o = AIObservation.Take(server, player, false);
        bool bossFightActive = AIBrain.CombatScriptBossAllowed;
        Entity heldBoss = bossFightActive ? AIBrain.CombatScriptHeld : Entity.Null;
        ExpMoment moment = null;   // this scan's, made when a boss is read or an enemy is engaged

        // bosses on screen or within active boss fight range (22 tiles, even outside vision rectangle)
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<BossCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                float dist = math.distance(o.pos.xz, p.xz);
                bool inView = AIVision.CanSee(o.pos, p.xz);
                bool bossInCombatCd = em.HasComponent<IsInCombatCD>(e) && em.GetComponentData<IsInCombatCD>(e).isInCombat;
                bool inBossRange = dist <= AICombatBoss.BossSenseRange && (bossFightActive || s.inFight || bossInCombatCd);
                if (!inView && !inBossRange) continue;

                var h = em.GetComponentData<HealthCD>(e);
                ObjectID oid = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                string id = oid != ObjectID.None ? oid.ToString() : "Boss";
                if (h.health > 0)
                {
                    if (oid != ObjectID.None) { try { AIBossHunt.NoteBossSeenAlive(oid, p); } catch { } }
                    bool noLoot = AICombatBossRead.IsDespawnNoLoot(em, e);
                    bool inCombat = bossInCombatCd || (bossFightActive && e == heldBoss);
                    s.bosses.TryGetValue(e, out var before);
                    moment = moment ?? MomentNow(server, player, r);
                    var seen = new State.SeenBoss
                    {
                        Oid = oid,
                        Id = id,
                        Hp = h.health,
                        Max = h.maxHealth,
                        SeenAt = now,
                        Dist = dist,
                        Pos = p,
                        NoLoot = noLoot,
                        InCombat = inCombat,
                        DownsAtSeen = AIVitals.Downs,
                        Foe = before.Foe ?? FoeMark(server, e),
                        SeenEv = before.SeenEv,
                        Read = moment,
                        View = inView ? moment : before.View,
                        ViewPos = inView ? p : before.ViewPos,
                        ViewHp = inView ? h.health : before.ViewHp,
                    };
                    if (inView && seen.SeenEv == 0) seen.SeenEv = BossSeen(server, player, s, r, seen);
                    s.bosses[e] = seen;
                    if (s.inFight || bossFightActive) s.fightBoss = id;
                }
                else if (s.wasDown && dist <= AICombatBoss.BossSenseRange && oid != ObjectID.None && !AICombatBossRead.IsDespawnNoLoot(em, e))
                {
                    try { AIBossHunt.CheckKillDuringDown(oid, p); } catch { }
                }
            }
        }

        // a boss observed in combat or damaged that is now gone or at 0 health (excluding despawns, unloads, respawns, and unrelated bosses)
        var skipFell = new HashSet<Entity>();
        bool huntActive = false;
        try { huntActive = AIBossHunt.IsHuntActive(); } catch { }
        foreach (var kv in s.bosses.ToList())
        {
            var b = kv.Value;
            bool exists = em.Exists(kv.Key);
            bool despawnNoLoot = b.NoLoot || (exists && AICombatBossRead.IsDespawnNoLoot(em, kv.Key));
            bool gone = !exists || !em.HasComponent<HealthCD>(kv.Key) || em.GetComponentData<HealthCD>(kv.Key).health <= 0;
            if (gone)
            {
                bool alreadyRecorded = s.bossKillRecorded.TryGetValue(kv.Key, out float recAt) && now - recAt < 30f;
                bool seenInCombatOrDamaged = s.inFight || b.InCombat || (b.Max > 0 && b.Hp < b.Max);
                bool downedSinceSeen = AIVitals.Downs > b.DownsAtSeen;
                bool sameTarget = true;
                if (huntActive && b.Oid != ObjectID.None)
                {
                    bool isHuntTgt = false;
                    try { isHuntTgt = AIBossHunt.IsHuntTarget(b.Oid, b.Pos); } catch { }
                    if (!isHuntTgt && !s.fightSeen.ContainsKey(kv.Key) && kv.Key != heldBoss)
                        sameTarget = false;
                }
                float elapsed = now - b.SeenAt;
                bool wasLowOrRecentCombat = (b.Max > 0 && b.Hp <= Math.Max(1, b.Max / 4)) || (b.InCombat && elapsed <= 2.5f);
                bool confirmed = AICombatBoss.IsConfirmedBossKill(
                    sawAlive: true,
                    entityDeadOrGone: true,
                    despawnNoLoot: despawnNoLoot,
                    seenInCombatOrDamaged: seenInCombatOrDamaged,
                    distAtLastSeen: b.Dist,
                    elapsedSinceSeen: elapsed,
                    downedSinceSeen: downedSinceSeen,
                    sameTarget: sameTarget,
                    entityDestroyed: !exists,
                    wasLowHpOrRecentCombat: wasLowOrRecentCombat);

                if (confirmed)
                {
                    if (!alreadyRecorded) RecordBossKillEvent(server, player, s, r, kv.Key, b.Id, b, b.Hp, b.Max, now);
                    if (b.Oid != ObjectID.None)
                    {
                        try { AIBossHunt.NotifyBossKilled(b.Oid, b.Pos); } catch { }
                    }
                }
                else
                {
                    skipFell.Add(kv.Key);
                    BossLeft(s, r, b, "gone");
                    if (exists && !despawnNoLoot && downedSinceSeen && s.wasDown && b.Dist <= AICombatBoss.BossSenseRange && b.Oid != ObjectID.None)
                    {
                        try { AIBossHunt.CheckKillDuringDown(b.Oid, b.Pos); } catch { }
                    }
                }
                s.bosses.Remove(kv.Key);
            }
            else if (now - b.SeenAt > 60f) { BossLeft(s, r, b, "unseen"); s.bosses.Remove(kv.Key); }
        }

        // an enemy of the fight that is gone or at 0 health fell (excluding non-loot despawns / unconfirmed boss exits)
        bool Dead(Entity e) => !em.Exists(e) || em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0;
        if (s.inFight) foreach (var e in s.fightSeen.Keys.ToList()) if (Dead(e)) s.fightSeen.Remove(e);
        if (s.fightSpan != null)
            foreach (var (index, version) in s.fightSpan.Standing())
            {
                var e = new Entity { Index = index, Version = version };
                if (!Dead(e)) continue;
                if (skipFell.Contains(e) || em.Exists(e) && AICombatBossRead.IsDespawnNoLoot(em, e)) s.fightSpan.Leave(index, version);
                else s.fightSpan.Fall(index, version);
            }

        // Keep normal enemies at <= 7 tiles while allowing active boss-fight bosses up to 22 tiles even outside the vision box.
        var near = new List<(Entity entity, string id, bool isBoss)>();
        var nearSeen = new HashSet<Entity>();
        foreach (var e in o.enemies)
        {
            if (!AIApproachRules.ExcludeFromFight(e.entity))
            {
                bool isBoss = s.bosses.ContainsKey(e.entity) || (em.Exists(e.entity) && em.HasComponent<BossCD>(e.entity));
                if (!isBoss && e.dist <= 7f && nearSeen.Add(e.entity))
                    near.Add((e.entity, e.id.ToString(), false));
            }
        }
        foreach (var kv in s.bosses)
        {
            var b = kv.Value;
            if (b.Dist <= AICombatBoss.BossSenseRange && (bossFightActive || b.InCombat || s.inFight))
            {
                if (!AIApproachRules.ExcludeFromFight(kv.Key) && nearSeen.Add(kv.Key))
                    near.Add((kv.Key, b.Id, true));
            }
        }

        // the enemies engaged now, for the record: the normal ones above, and a boss read in this scan while it is in combat
        var engaged = new List<AIFightSpan.Foe>();
        foreach (var e in near)
        {
            var foe = new AIFightSpan.Foe { Index = e.entity.Index, Version = e.entity.Version, Id = e.id, IsBoss = e.isBoss };
            if (e.isBoss)
            {
                var b = s.bosses[e.entity];
                if (b.SeenAt != now || !b.InCombat) continue;
                foe.Mark = b.Foe;
                if (ReferenceEquals(b.View, b.Read)) foe.Tile = TileOf(b.ViewPos);
            }
            engaged.Add(foe);
        }
        if (engaged.Count > 0) moment = moment ?? MomentNow(server, player, r);
        var health = em.GetComponentData<HealthCD>(player);
        int healthMax = MaxHp(em, player, health);   // with the conditions (armour, food): 156/100 otherwise
        var closed = AIFightSpan.Look(ref s.fightSpan, now, engaged, moment, health.health, healthMax, AIVitals.Downs);
        if (closed != null) RecordFight(server, player, s, r, closed, now);

        if (near.Count > 0)
        {
            if (!s.inFight)
            {
                s.inFight = true; s.fightStart = now; s.fightDowns0 = AIVitals.Downs; s.fightBoss = "";
                s.fightDamage = 0; s.fightSeen.Clear();
            }
            s.fightLast = now;
            foreach (var e in near)
            {
                if (e.entity != Entity.Null) s.fightSeen[e.entity] = e.id;
                if (e.isBoss) s.fightBoss = e.id;
            }
        }
        else if (s.inFight && now - s.fightLast >= 5f)
        {
            s.inFight = false;
            float secs = s.fightLast - s.fightStart;
            int downs = Math.Max(0, AIVitals.Downs - s.fightDowns0);
            if (AIFightLog.ShouldRecord(secs, downs, s.fightBoss, health.health, healthMax))
            {
                var ended = new FightRecord { At = now, Secs = secs, Downs = downs, Damage = s.fightDamage, EndHp = health.health, MaxHp = healthMax };
                try { AIPlanner.OnFightEnded(server, player, ended); } catch (Exception e) { AIPlayerSpikeMod.LogError("planner: fight end failed", e); }
            }
        }
    }

    // The biome this character is in: read every 2 s, another one after 8 s in it ("" not known yet).
    internal static string AreaNow => S.area ?? "";
    private static void ScanArea(World server, Entity player, float now, State s, ExpRecorder r)
    {
        var em = server.EntityManager;
        string a = BiomeAt(server, AIBody.TileOf(em.GetComponentData<LocalTransform>(player).Position));
        if (r.Open != null && a != "") { s.runAreas.TryGetValue(a, out int n); s.runAreas[a] = n + 1; }   // the goal's work area
        if (a == "" || a == s.area) { s.areaCand = ""; return; }
        if (s.area == "" && r.Areas.Contains(a)) { s.area = a; return; }   // just joined in a known area
        if (a != s.areaCand) { s.areaCand = a; s.areaCandSince = now; s.areaCandAt = MomentNow(server, player, r); return; }
        if (now - s.areaCandSince < 8f) return;
        string from = s.area;
        s.area = a; s.areaCand = "";
        bool first = r.Areas.Add(a);
        var at = s.areaCandAt;
        var ents = new List<string>();
        string place = PlaceAt(server, ents, at.Tile);
        if (!ents.Contains("area:" + a)) ents.Add("area:" + a);
        r.Event("area_enter", at.Run, ents, "game",
            $"{{\"area\":{ExpJson.S(a)},\"from\":{ExpJson.S(from)},\"first\":{(first ? "true" : "false")}{at.AtJson()}{place}{ExpMoment.WithJson(at.OnScreen)},\"c\":{Cond(server, player).ToJson()}}}");
        if (first) { r.SaveState(); AIPlayerSpikeMod.Log($"EXP: first time in area {a}"); }
    }

    // The biome seen most while the open run went on ("" if none).
    private static string WorkArea(State s)
    {
        if (s.rec?.Open == null || s.runOf != s.rec.Open.run || s.runAreas.Count == 0) return "";
        return s.runAreas.OrderByDescending(kv => kv.Value).First().Key;
    }

    private static void ScanItems(World server, Entity player, State s, ExpRecorder r)
    {
        bool added = false;
        foreach (var kv in AIBody.InventoryCounts(server, player))
        {
            string id = kv.Key.ToString();
            if (!r.Items.Add(id)) continue;
            added = true;
            if (!s.firstItemScan) r.Event("item_first", r.Open?.run, new List<string> { "item:" + id }, "game", $"{{\"item\":{ExpJson.S(id)},\"count\":{kv.Value}{Here()}}}");   // where it was first had
        }
        s.firstItemScan = false;
        if (added) r.SaveState();
    }
}
