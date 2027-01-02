// AIWayLayer.Memory — the members' failure memories (Core/AIWayMemory.cs) on the game side: one per member and world, read from
// its way-memory.json beside travel-memory.json (AIPlayers/<world>/<member>/) at its first use — or, with no file yet, seeded (a few
// map analyses a round, the file written once the seed is done)
// from that member's exit records (their dead ends and loops, the corridor found again in its map) — and saved when a
// saved record changed: at most every SaveSeconds at a note or an ask, at a halt, at Reset (AIBrain), on another world.
// What it notes here (the entrance): a dead end or a loop halt of any walk (TravelSkill.Halt → Ended), every failure of a key
// (every skill end → Ended: a walk's at its place, any other act's at the key's Choice place; a key done lets them go), each record
// with the member's map around it (MapCell / MapWhy: AITravel's map and reasons) and the body. The asker's knowledge is NowFor (the member's map, the decision window, the base plans' signature, the dig power the
// plans use, whether the body's cell was read); NowHere is it at the body now, made once a frame per member (AIWayLayer.Targets.cs).
// Lines: WAY-FAIL / WAY-FAIL-REL (each note and let-go), WAY-SEED (the seed), WAY-STATS (every StatsSeconds: records, the asks that
// searched the records, the choice asks answered before any search (quick),
// evidence checks and the asks' time), "way memory: … failed" (an error).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

internal static partial class AIWayLayer
{
    internal static partial class Memory
    {
        public const string FileName = "way-memory.json";
        public const float SaveSeconds = 30f;
        public const int SeedLooks = 8;   // the seed's map analyses a round (one per far gate); the rest the next round, SeedGapSeconds on
        public const float SeedGapSeconds = 1f;
        sealed class Held
        {
            public AIWayMemory Mem; public string Member = "", World = "", Path; public float NextSave, StatsAt; public int Asks0, Quick0, Checks0; public double AskMs0;
            // the seed under way: the exit records not looked at yet (null: none — done, or a file was read), what it put in so far
            public List<(string key, ExitOutcome kind, string words)> SeedLeft; public int SeedN, SeedThing; public float NextSeed;
            // what the member knows at the body now, and the frame it was made in (NowHere)
            public IWayNow Here; public int HereFrame = -1;
            public int FollowHostRev = -1;
            public AIBrain.FollowHostState FollowHost;
            // the take's walk failure noted at a chest this frame (NoteTakeWalk): the cell, the record, the frame
            public (int x, int y) TakeAt; public int TakeId = -1, TakeFrame = -1;
        }
        static readonly Dictionary<string, Held> _held = new Dictionary<string, Held>(StringComparer.Ordinal);
        static readonly StepScriptParams _defaultStepParams = new StepScriptParams();
        static readonly Dictionary<string, bool> _recoveryWait = new Dictionary<string, bool>(StringComparer.Ordinal);
        static readonly Dictionary<string, float> _respawnGraceUntil = new Dictionary<string, float>(StringComparer.Ordinal);

        static Memory() { AITravel.OnImmuneCleared = ReleaseImmuneCleared; }

        internal static void ReleaseImmuneCleared(int2 p)
        {
            var h = HeldOf(AIAgent.InScope?.Id);
            if (h == null) return;
            float now = Time.realtimeSinceStartup;
            long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (h.Mem.ReleaseImmuneCleared(p.x, p.y, now, unix) > 0) Save(h, "immune_cleared");
        }

        internal static void SetRecoveryWait(string member, bool value)
        {
            if (string.IsNullOrEmpty(member)) return;
            _recoveryWait[member] = value;
        }
        internal static void SetRecoveryWait(bool value) => SetRecoveryWait(AIAgent.InScope?.Id, value);
        internal static bool RecoveryWaitOf(string member) => !string.IsNullOrEmpty(member) && _recoveryWait.TryGetValue(member, out bool v) && v;
        internal static bool RecoveryWait => RecoveryWaitOf(AIAgent.InScope?.Id);

        internal static void SetRespawnGraceUntil(string member, float until)
        {
            if (string.IsNullOrEmpty(member)) return;
            _respawnGraceUntil[member] = until;
        }
        internal static void SetRespawnGraceUntil(float until) => SetRespawnGraceUntil(AIAgent.InScope?.Id, until);
        internal static float RespawnGraceUntilOf(string member) => !string.IsNullOrEmpty(member) && _respawnGraceUntil.TryGetValue(member, out float v) ? v : -99f;
        internal static float RespawnGraceUntil => RespawnGraceUntilOf(AIAgent.InScope?.Id);
        internal static bool InRespawnGrace(float now) => now < RespawnGraceUntil;

        internal static void RememberFollowHost(AIBrain.FollowHostState host)
        {
            var held = HeldOf(AIAgent.InScope?.Id);
            if (held == null) return;
            held.FollowHostRev = AIGoals.GoalRevision;
            held.FollowHost = host;
        }

        internal static (bool avoidFled, bool exemptNearDest, bool followCloseIgnore, bool hasAllyPos, float allyX, float allyY)
            ResolveGoalFledPolicy(World server, Entity player, GoalKind step, bool workApproach,
                bool? hasKnownAlly = null, string allyKey = null, float allyX = 0f, float allyY = 0f)
        {
            if (workApproach || step != GoalKind.Follow)
                return (AIWayMemory.AvoidFledForGoal(step, workApproach, false), false, false, false, 0f, 0f);

            bool valid = server != null && server.IsCreated && player != Entity.Null && server.EntityManager.Exists(player)
                && server.EntityManager.HasComponent<Unity.Transforms.LocalTransform>(player);
            var held = HeldOf(AIAgent.InScope?.Id);
            if (valid && !hasKnownAlly.HasValue)
            {
                if (held != null && held.FollowHostRev != AIGoals.GoalRevision)
                    RememberFollowHost(AIBrain.ResolveFollowTarget(server, player, AITeammates.Visible(server, player), AIBrain.Goal.where));
                var host = held?.FollowHost ?? default(AIBrain.FollowHostState);
                hasKnownAlly = host.Known;
                allyKey = host.Key;
                allyX = host.X; allyY = host.Y;
                var em = server.EntityManager;
                if (host.Known && host.Entity != Entity.Null && em.Exists(host.Entity))
                {
                    if (em.HasComponent<HealthCD>(host.Entity) && em.GetComponentData<HealthCD>(host.Entity).health <= 0)
                        hasKnownAlly = false;
                    else if (em.HasComponent<Unity.Transforms.LocalTransform>(host.Entity))
                    {
                        var pos = AIBody.Pos(server, host.Entity);
                        allyX = pos.x; allyY = pos.z;
                    }
                }
            }
            bool known = valid && hasKnownAlly == true;
            var me = known ? AIBody.Pos(server, player) : default;
            bool close = held?.Mem.UpdateFollowCloseIgnore(AIGoals.GoalRevision, allyKey ?? "", known, me.x, me.z, allyX, allyY) == true;
            return (AIWayMemory.AvoidFledForGoal(step, workApproach, close), known && !close, close, known, allyX, allyY);
        }

        internal static bool HasFledSpots
        {
            get
            {
                var mem = Of() ?? Loaded(AIAgent.Cur?.Id)?.Mem;
                return mem != null && mem.FledSpots.Count > 0;
            }
        }

        internal static bool TryActiveDangerSpotForReport(string member, int spotId, float now, int hp, int maxHp, float hotLeft, bool hasHealFood, out float x, out float y, out float deferLeftSeconds)
        {
            x = 0f; y = 0f; deferLeftSeconds = 0f;
            if (spotId < 0) return false;
            var mem = (!string.IsNullOrEmpty(member) ? Loaded(member)?.Mem : null) ?? Of();
            if (mem == null || mem.FledSpots.Count == 0) return false;
            string who = !string.IsNullOrEmpty(member) ? member : AIAgent.Cur?.Id;
            var fp = AIPlanner.FightSpotParamsFor(who);
            var sp = AIPlanner.StepParamsFor(who);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            for (int i = 0; i < mem.FledSpots.Count; i++)
            {
                var s = mem.FledSpots[i];
                if (s == null || !s.Live || s.Id != spotId) continue;
                bool gateNow = AIWayMemory.EvalGate(hp, maxHp, hotLeft, RecoveryWaitOf(member), hasHealFood, sp, fp);
                if (AIWayMemory.OutWhy(s, now, gateNow) == "") return false;
                var fl = s.Ev.Fled;
                x = fl.X; y = fl.Y;
                deferLeftSeconds = now < fl.DeferUntil ? fl.DeferUntil - now : 0f;
                return true;
            }
            return false;
        }

        internal static bool EvalGateFor(IEnumerable<StepRow> rows, StepFacts f)
        {
            if (f == null) return false;
            var fp = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id);
            var sp = AIPlanner.StepParamsFor(AIAgent.Cur?.Id);
            return AIWayMemory.EvalGate(rows, f.Hp, f.MaxHp, f.HotPending, f.HotLeft, f.RecoveryWait, f.HasHealFood, sp, fp);
        }

        internal static (int x, int y, int r)[] ActiveFledAvoidZones(string member, float meX, float meY, bool gateNow, float now,
            bool hasDest = false, float destX = 0f, float destY = 0f, int skipSpotId = -1, bool exemptNearDest = false)
        {
            var mem = (!string.IsNullOrEmpty(member) ? Loaded(member)?.Mem : null) ?? Of();
            if (mem == null || mem.FledSpots.Count == 0) return Array.Empty<(int x, int y, int r)>();
            var fp = AIPlanner.FightSpotParamsFor(!string.IsNullOrEmpty(member) ? member : AIAgent.Cur?.Id);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (mem.FledSpots.Count == 0) return Array.Empty<(int x, int y, int r)>();
            return mem.ActiveFledAvoidZones(now, meX, meY, gateNow, fp, hasDest, destX, destY, skipSpotId, exemptNearDest);
        }

        internal static bool LiveFledGate(World server, Entity player)
        {
            var foods = AIBrain.ReadLiveDangerFoods(server, player, out int hp, out int maxHp, out int pending, out float hotLeft, out _);
            return LiveFledGate(AIAgent.Cur?.Id, hp, maxHp, pending, hotLeft, foods);
        }

        private static bool LiveFledGate(string member, int hp, int maxHp, int pending, float hotLeft, IReadOnlyList<CombatFood> foods)
            => AIWayMemory.EvalLiveGate(foods, hp, maxHp, pending, hotLeft, RecoveryWaitOf(member),
                AIPlanner.StepParamsFor(member), AIPlanner.FightSpotParamsFor(member));

        internal static bool HasActiveDangerForPoint(string member, float meX, float meY, float tx, float ty, float now, int hp, int maxHp, float hotLeft, bool hasHealFood)
        {
            bool gate = AIWayMemory.EvalGate(hp, maxHp, hotLeft, RecoveryWaitOf(member), hasHealFood,
                AIPlanner.StepParamsFor(member), AIPlanner.FightSpotParamsFor(member));
            return HasActiveDangerForRoute(member, meX, meY, tx, ty, now, gate, null, out _);
        }

        internal static bool HasActiveDangerForRoute(string member, float meX, float meY, float tx, float ty, float now, bool gateNow,
            IReadOnlyList<int2> route, out WayFail blockedSpot, bool hasExemptDest = false, float exemptDestX = 0f, float exemptDestY = 0f, bool exemptNearDest = false)
        {
            blockedSpot = null;
            var mem = (!string.IsNullOrEmpty(member) ? Loaded(member)?.Mem : null) ?? Of();
            if (mem == null || mem.FledSpots.Count == 0) return false;
            string who = !string.IsNullOrEmpty(member) ? member : AIAgent.Cur?.Id;
            var fp = AIPlanner.FightSpotParamsFor(who);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (mem.FledSpots.Count == 0) return false;
            return mem.PeekDanger(meX, meY, tx, ty, gateNow, now, fp, out _, out blockedSpot, route,
                skipSpotId: AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(now), hasExemptDest: hasExemptDest, exemptDestX: exemptDestX, exemptDestY: exemptDestY, exemptNearDest: exemptNearDest);
        }

        internal static int BlockingFledSpotId((int x, int y, int r)[] zones, int x, int y, int2 me)
        {
            if (!AITravelRules.AvoidTileBlocked(zones, x, y, me.x, me.y)) return -1;
            var mem = Of();
            if (mem == null) return -1;
            var single = new (int x, int y, int r)[1];
            foreach (var z in zones)
            {
                single[0] = z;
                if (!AITravelRules.AvoidTileBlocked(single, x, y, me.x, me.y)) continue;
                foreach (var spot in mem.FledSpots)
                {
                    var fl = spot.Ev.Fled;
                    if (z.x == (int)Math.Round(fl.X) && z.y == (int)Math.Round(fl.Y)) return spot.Id;
                }
            }
            return -1;
        }

        internal static bool IsSpotAvoidedNow(float x, float y, GoalKind step, bool workApproach, bool hasDest, float destX, float destY, bool followCloseIgnore = false)
        {
            var mem = Of();
            return mem != null && mem.SpotAvoidedForGoal(x, y, step, workApproach, hasDest, destX, destY,
                AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id), followCloseIgnore);
        }

        internal static bool IsDangerSpotActiveNow(World server, Entity player, string member, int spotId, float now, int hp, int maxHp,
            int hotPending, float hotLeft, IReadOnlyList<CombatFood> foods)
        {
            var mem = Loaded(member)?.Mem ?? Of();
            if (spotId < 0 || mem == null || mem.FledSpots.Count == 0) return false;
            var fp = AIPlanner.FightSpotParamsFor(member);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            foreach (var spot in mem.FledSpots)
            {
                if (spot.Id != spotId || !spot.Live) continue;
                if (AIBrain.Goal.kind == GoalKind.Follow && !AIBrain.DestApproachOn)
                {
                    var policy = ResolveGoalFledPolicy(server, player, GoalKind.Follow, false);
                    if (!mem.SpotAvoidedForGoal(spot, GoalKind.Follow, false, policy.hasAllyPos,
                        policy.allyX, policy.allyY, fp, policy.followCloseIgnore)) return false;
                }
                bool gate = LiveFledGate(member, hp, maxHp, hotPending, hotLeft, foods);
                return AIWayMemory.IsSpotActiveAt(spot, gate, now);
            }
            return false;
        }

        internal static bool TryFindFledSpotNear(float x, float y, out float sx, out float sy)
        {
            sx = x; sy = y;
            var mem = Of();
            if (mem == null || mem.InBase(x, y)) return false;
            float best = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id).Tiles;
            bool found = false;
            foreach (var spot in mem.FledSpots)
            {
                var fl = spot.Ev.Fled;
                float d = AIWayMemory.Dist(x, y, fl.X, fl.Y);
                if (!spot.Live || d > best || (found && d == best)) continue;
                best = d; found = true; sx = fl.X; sy = fl.Y;
            }
            return found;
        }

        internal static bool TryGetFledSpotFacts(int spotId, out FledFacts facts)
        {
            var mem = Of();
            if (mem != null && spotId >= 0)
                foreach (var spot in mem.FledSpots)
                    if (spot.Live && spot.Id == spotId) { facts = spot.Ev.Fled; return true; }
            facts = null;
            return false;
        }

        internal static bool IsDangerSpotLive(string member, int spotId)
        {
            if (spotId < 0) return false;
            var mem = (!string.IsNullOrEmpty(member) ? Loaded(member)?.Mem : null) ?? Of();
            if (mem == null) return false;
            for (int i = 0; i < mem.FledSpots.Count; i++)
                if (mem.FledSpots[i] != null && mem.FledSpots[i].Live && mem.FledSpots[i].Id == spotId) return true;
            return false;
        }

        // the member's memory in this world (member scope: its folder and its map)
        internal static AIWayMemory Of() => HeldOf(AIAgent.InScope?.Id)?.Mem;
        static Held HeldOf(string member)
        {
            if (string.IsNullOrEmpty(member) || AIAgent.InScope == null || AIAgent.InScope.Id != member) return null;
            string world = AIPlayerSpikeMod.WorldId ?? "";
            if (_held.TryGetValue(member, out var h) && h.World == world) { Tick(h); return h; }
            if (h != null) Save(h, "another world");
            h = new Held { Mem = Fresh(member), Member = member, World = world, Path = world == "" ? null : System.IO.Path.Combine(AIMemory.CharDir(world), FileName) };
            _held[member] = h;
            float now = Time.realtimeSinceStartup; h.StatsAt = now; h.NextSave = now + SaveSeconds;
            Load(h, now);
            return h;
        }
        // an empty memory whose notes and let-goes are logged
        static AIWayMemory Fresh(string member)
        {
            var mem = new AIWayMemory { InMain = AIShare.InMainBase };
            mem.InMainWithin = AIShare.InMainBaseWithin;
            mem.Noted = (r, fresh) => AIPlayerSpikeMod.Log(WayNotes.Line(member, r, fresh));
            mem.Released = r => AIPlayerSpikeMod.Log(WayNotes.ReleaseLine(member, r));
            return mem;
        }
        static void Load(Held h, float now)
        {
            if (h.Path == null) return;
            try
            {
                AIRecords.WaitPath(h.Path, "way-memory.json load");
                if (File.Exists(h.Path))
                {
                    // a file not read (cut, not JSON, another version) is put aside as .bad and the memory seeded again
                    string bad = null;
                    try
                    {
                        var rows = JsonUtility.FromJson<WayMemoryRows>(File.ReadAllText(h.Path, Encoding.UTF8));
                        if (rows == null || rows.version != 1 || rows.id == null) bad = $"version {(rows == null ? "-" : rows.version.ToString())}";
                        else
                        {
                            int n = h.Mem.FromRows(rows, now);
                            AIPlayerSpikeMod.Log($"WAY-LOAD {h.Member} world={h.World} records={n} live={h.Mem.Live.Count} ({h.Path})");
                            return;
                        }
                    }
                    catch (Exception x) { bad = x.GetType().Name + ": " + x.Message; }
                    h.Mem = Fresh(h.Member);
                    try { File.Copy(h.Path, h.Path + ".bad", true); File.Delete(h.Path); } catch (Exception x) { AIPlayerSpikeMod.LogError("way memory: the unread file not put aside", x); }
                    AIPlayerSpikeMod.Log($"WAY-LOAD {h.Member} world={h.World} not read ({bad}) — put aside as .bad, seeded again ({h.Path})");
                }
                // no file yet: the exit records' dead ends and loops, judged as a halt is, a round at a time (the file is written once
                // the seed is done: it is the mark)
                h.SeedLeft = AITravel.ExitKinds();
                SeedRound(h, now);
            }
            catch (Exception x) { AIPlayerSpikeMod.LogError("way memory: load failed", x); }
        }
        // one round of the seed: SeedLooks analyses at most; the records past them wait for the next round
        static void SeedRound(Held h, float now, bool saveOnDone = true)
        {
            var b = BodyCell(); var me = NowFor(b.cell, 0, now, b.known);
            (int n, int thing, List<(string key, ExitOutcome kind, string words)> left) r;
            using (AIFrameProf.S("way.seed")) r = WayNotes.Seed(h.Mem, h.SeedLeft, AITravel.CorridorFinder(SeedLooks), me);
            h.SeedN += r.n; h.SeedThing += r.thing;
            bool done = r.left.Count == 0;
            h.SeedLeft = done ? null : r.left; h.NextSeed = now + SeedGapSeconds;
            AIPlayerSpikeMod.Log($"WAY-SEED {h.Member} n={h.SeedN} thing={h.SeedThing} capped={r.left.Count}{(done ? " done" : "")} world={h.World}");
            if (done) { h.Mem.Dirty = true; if (saveOnDone) Save(h, "seed"); }
        }
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        static void Save(Held h, string why)
        {
            if (h == null || h.Path == null || !h.Mem.Dirty || h.SeedLeft != null) return;   // not while the seed is under way (the file marks it done)
            try
            {
                string json = JsonUtility.ToJson(h.Mem.ToRows()); h.Mem.Dirty = false; var mem = h.Mem; string path = h.Path;
                AIRecords.Writer.Replace(path, json, Utf8NoBom, null, p => { if (p == path) mem.Dirty = true; });   // failed for good: dirty again
            }
            catch (Exception x) { AIPlayerSpikeMod.LogError($"way memory: save failed ({why})", x); }
        }
        static bool SaveSync(Held h, string why)
        {
            if (h == null || h.Path == null) return true;
            try
            {
                if (!AIRecords.WaitPath(h.Path, "way-memory.json " + why)) return false;
                string json = JsonUtility.ToJson(h.Mem.ToRows());
                string dir = System.IO.Path.GetDirectoryName(h.Path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = h.Path + ".tmp";
                File.WriteAllText(tmp, json, Utf8NoBom);
                if (File.Exists(h.Path)) File.Replace(tmp, h.Path, null);
                else File.Move(tmp, h.Path);
                h.Mem.Dirty = false;
                return true;
            }
            catch (Exception x)
            {
                AIPlayerSpikeMod.LogError($"way memory: sync save failed ({why})", x);
                h.Mem.Dirty = true;
                return false;
            }
        }
        // the periodic save and the stats line, at a use
        static void Tick(Held h)
        {
            float now = Time.realtimeSinceStartup;
            if (h.SeedLeft != null && now >= h.NextSeed) { try { SeedRound(h, now); } catch (Exception x) { AIPlayerSpikeMod.LogError("way memory: seed failed", x); h.SeedLeft = null; } }
            if (h.Mem.Dirty && now >= h.NextSave) { h.NextSave = now + SaveSeconds; Save(h, "period"); }
            if (now - h.StatsAt >= h.Mem.P.StatsSeconds)
            {
                AIPlayerSpikeMod.Log($"WAY-STATS {h.Member} live={h.Mem.Live.Count} tombs={h.Mem.Tombs.Count} asks={h.Mem.Asks - h.Asks0} quick={h.Mem.QuickUse - h.Quick0} checks={h.Mem.Checks - h.Checks0} ms={h.Mem.AskMs - h.AskMs0:F1} over {now - h.StatsAt:F0}s");
                h.StatsAt = now; h.Asks0 = h.Mem.Asks; h.Quick0 = h.Mem.QuickUse; h.Checks0 = h.Mem.Checks; h.AskMs0 = h.Mem.AskMs;
            }
        }
        // the current member's memory saved now when dirty
        internal static void SaveNow() { if (AIAgent.InScope != null && _held.TryGetValue(AIAgent.InScope.Id ?? "", out var h)) Save(h, "reset"); }

        // Flushes persistent records synchronously and drops the member's cached session memory so time-capped failures do not leak across reconnects.
        internal static void ResetMember() => ResetMember(AIAgent.InScope?.Id);
        internal static void ResetMember(string member)
        {
            if (!string.IsNullOrEmpty(member))
            {
                _recoveryWait.Remove(member);
                _respawnGraceUntil.Remove(member);
            }
            if (string.IsNullOrEmpty(member) || !_held.TryGetValue(member, out var h)) return;
            h.FollowHostRev = -1;
            h.FollowHost = default;
            h.Mem?.ResetFollowCloseIgnore();
            if (h.Path == null) { _held.Remove(member); return; }
            float now = Time.realtimeSinceStartup;
            if (h.SeedLeft != null)
            {
                if (!h.Mem.Dirty) { _held.Remove(member); return; }
                try
                {
                    int guard = 0;
                    while (h.SeedLeft != null && guard++ < 256) SeedRound(h, now, saveOnDone: false);
                    h.SeedLeft = null;
                }
                catch (Exception x)
                {
                    AIPlayerSpikeMod.LogError("way memory: seed finish on reset failed", x);
                    h.SeedLeft = null;
                }
                if (SaveSync(h, "reset")) { _held.Remove(member); return; }
                h.Mem.DropTimeCapped();
                return;
            }
            if (h.Mem.Dirty)
            {
                if (SaveSync(h, "reset")) { _held.Remove(member); return; }
                h.Mem.DropTimeCapped();
                return;
            }
            _held.Remove(member);
        }

        // what the member knows now: its map and reasons, the body (and whether it was read) and its space, the decision window,
        // the base plans, the dig power the plans use now (as read: the memory keeps the session's best)
        sealed class GameNow : IWayNow, IWayBodyKnown
        {
            public float T; public (int x, int y) B; public int R; public bool K = true;
            public bool BodyKnown => K;
            public float Now => T; public long Unix => DateTimeOffset.UtcNow.ToUnixTimeSeconds(); public (int x, int y) Body => B; public int Room => R;
            public bool InRange(int x, int y) => Math.Max(Math.Abs(x - B.x), Math.Abs(y - B.y)) <= AIWindowLeg.Radius;
            public byte MapCell(int x, int y) => AITravel.MapStateSaved(new int2(x, y));   // the saved map only: the same after a reload
            public byte MapWhy(int x, int y) => AITravel.MapWhy(new int2(x, y));
            public int Tool => AIBrain.PlanDamageNow;
            public long Layer(int x, int y) => LayerSig(K, x, y); public int GroundAt(int x, int y) => AIFarm.GroundAtNow(B, K, x, y); public byte TileState(int x, int y) => AIFarm.TileStateNow(B, K, x, y);
        }
        // Returns an FNV signature of a tile's layers when currently in view; returns 0 when out of view, body is unknown, or unreadable.
        static long LayerSig(bool bodyKnown, int x, int y)
        {
            if (!bodyKnown) return 0;
            try
            {
                var m = AIAgent.InScope;
                var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
                var player = m != null ? AIPlayerSpikeMod.ServerPlayerOf(m) : Unity.Entities.Entity.Null;
                if (server == null || !server.IsCreated || player == Unity.Entities.Entity.Null || !server.EntityManager.Exists(player)) return 0;
                float3 me = AIBody.Pos(server, player);
                var p = new int2(x, y);
                if (!AIVision.CanSee(me, p)) return 0;
                var l = new List<TileCD>(8); new AITileReader(server).Read(p, out _, l);
                if (l.Count == 0) return 0;
                unchecked
                {
                    ulong h = 14695981039346656037UL;
                    foreach (var t in l) { h ^= (ulong)Convert.ToInt64(t.tileType); h *= 1099511628211UL; h ^= (ulong)Convert.ToInt64(t.tileset); h *= 1099511628211UL; }
                    return (long)h == 0 ? 1 : (long)h;
                }
            }
            catch { return 0; }
        }
        internal static IWayNow NowFor((int x, int y) body, int room, float now, bool bodyKnown = true) => new GameNow { T = now, B = body, R = room, K = bodyKnown };
        // the body's cell of the member in scope (known false: not read — the cell is (0,0) then)
        static (bool known, (int x, int y) cell) BodyCell()
        {
            try
            {
                var m = AIAgent.InScope; var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null; var player = m != null ? AIPlayerSpikeMod.ServerPlayerOf(m) : Unity.Entities.Entity.Null;
                if (server != null && server.IsCreated && player != Unity.Entities.Entity.Null && server.EntityManager.Exists(player)) { var t = AIBody.TileOf(AIBody.Pos(server, player)); return (true, (t.x, t.y)); }
            }
            catch { }
            return (false, (0, 0));
        }
        static int ActOf(GoalKind k) => k == GoalKind.Explore ? WayNotes.ActExplore : (MoveRunState.IsDest(k) || AIBrain.DestApproachOn) ? WayNotes.ActDest : WayNotes.ActOther;

        // a dead end or a loop halt (any walk): its exit's mouth, the way out at each; a dead end held by something that may move is time-capped
        internal static void FromHalt(WalkEnd e)
        {
            if (e == null || e.Halt != MoveHalt.DeadEnd && e.Halt != MoveHalt.Loop) return;
            var h = HeldOf(e.Member); if (h == null) return;
            WayNotes.NoteHalt(h.Mem, e, NowFor(e.At, e.Room, e.Time), ActOf(e.Goal));
            Save(h, "halt");
        }
        // Single entrance for skill-end failure recording and completion release via WayNotes.PlanEndRecord.
        internal static void FromEnd(WalkEnd e, AISkill s, bool notWalk, float now, (int x, int y, string key)? dest = null)
        {
            if (e == null || s == null) return;
            if (e.Status == WalkEndStatus.Done) { Done(e, notWalk, now, dest); return; }
            if (e.Status != WalkEndStatus.Failed) return;
            if (e.End == SkillEnd.TargetGone || s.End == SkillEnd.TargetGone) return;
            int preId = s is TakeSkill ts ? ts.PreRecordedWayId : -1;
            if (AIWayMemory.TakePreRecorded(s is TakeSkill, preId)) { e.WayId = preId; return; }
            bool walk = s.Walk != null && s.Walk.Owns(s.Reason) || s.IsWalkSkill;
            bool blastHeld = AIDetonateRules.HeldByBlast(1, s.Key, AIDetonate.BlastBlockAt, now);
            if (!WayNotes.PlanEndRecord(e, walk, notWalk, blastHeld, dest, out var why, out var place, out var ev)) return;
            var h = HeldOf(e.Member); if (h == null) return;
            if (AIWayMemory.TakeEndNoted(s is TakeSkill, h.TakeFrame, Time.frameCount, h.TakeAt, place)) { e.WayId = h.TakeId; return; }
            var me = NowFor(e.At, 0, now, e.AtKnown);
            int act = ActOf(e.Goal);
            var r = h.Mem.Note(place, why, WayNotes.Shape(Cut(e.FailKey, 80)), ev, act, "실패: " + (e.Reason ?? ""), now, me.Unix);
            e.WayId = r?.Id ?? -1;
            if (r != null) AIPlayerSpikeMod.Log($"WAY-END-MEM id={r.Id} run={e.Run} key={e.RunKey} place={r.Place.Text} why={why} noWayEnd={(ev.NoWayEnd ? 1 : 0)} blocks={ev.Blocks}");
        }
        static void Done(WalkEnd e, bool notWalk, float now, (int x, int y, string key)? dest = null)
        {
            string key = !string.IsNullOrEmpty(e.ChoiceKey) ? e.ChoiceKey : e.RunKey;
            if (notWalk || string.IsNullOrEmpty(key) || WayNotes.IsWaitKey(key)) return;
            var h = HeldOf(e.Member); if (h == null) return;
            var tileFromEnd = e.Place.Kind == WalkPlaceKind.Tile ? (e.Place.X, e.Place.Y) : ((int x, int y)?)null;
            var destTile = dest.HasValue ? (dest.Value.x, dest.Value.y) : ((int x, int y)?)null;
            h.Mem.ReleaseDone(key, tileFromEnd, now, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), destTile);
        }
        // a run went out by this exit into another space (TravelSkill: the branch passed): the exit's failures for that way out are
        // let go (a dead end, a loop, gone, lost again, arrived at nothing, the walk failed, no progress)
        internal static void Passed(int gx, int gy, int dir)
        {
            var mem = Of(); if (mem == null) return;
            float now = Time.realtimeSinceStartup;
            mem.Release(WayPlace.Gate(gx, gy, dir), r => r.Reason == WayReason.DeadEnd || r.Reason == WayReason.Loop || r.Reason == WayReason.DeadEndByThing || r.Reason == WayReason.ExitGone
                || r.Reason == WayReason.Relost || r.Reason == WayReason.ArrivedNothing || r.Reason == WayReason.NavFailed || r.Reason == WayReason.Failed || r.Reason == WayReason.Stall, "arrived", now, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        // the combat script's Released (any goal): a flight's start is a place fled, an 'all killed' end after its gate opened forgets
        // one; the member's memory of this world (read now in the member's scope, else the one already held)
        internal static void NoteFled(in CombatReleased r)
        {
            var h = HeldOf(r.Member) ?? Loaded(r.Member);
            if (h == null) { AIPlayerSpikeMod.Log($"way memory: Released of {r.Member} outside its scope and not loaded — not noted"); return; }
            int before = h.Mem.FledSpots.Count;
            h.Mem.NoteFled(r, FightSpotParams.Default, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (r.Fled) AIPlayerSpikeMod.Log($"SCRIPT move fight spot {r.Member} ({r.FlightX:F1},{r.FlightY:F1}) kind={r.FlightKind} why={r.Why} spots={before}->{h.Mem.FledSpots.Count}{(h.Mem.HasSay ? " say" : "")} area=move");
        }
        // the rest of the door of the places in danger (Core/AIWayMemory.Danger.cs): the main base's range for whoever keeps or reads one
        internal static bool InBase(float x, float y) => AIShare.InMainBase(x, y);
        internal static bool Home(float x, float y) => Of()?.Home(x, y) ?? false;
        internal static void NoteFight(string member, float at, float x, float y) => (HeldOf(member) ?? Loaded(member))?.Mem.NoteFight(at, x, y);
        internal static void ClearBossFledNear(float x, float y, float radius)
        {
            var mem = Of() ?? Loaded(AIAgent.Cur?.Id)?.Mem;
            if (mem == null) return;
            int cleared = mem.ClearBossFledNear(x, y, radius, Time.realtimeSinceStartup, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (cleared > 0)
                AIPlayerSpikeMod.Log($"SCRIPT move clear boss fled spot ({x:F1},{y:F1}) r={radius:F1} cleared={cleared} area=move");
        }
        internal static List<(float x, float y, float r)> ActiveFledZones(float now, float meX, float meY, bool destStep,
            bool hasDest = false, float destX = 0f, float destY = 0f, int skipSpotId = -1, bool exemptNearDest = false, bool? gateNow = null)
        {
            var mem = Of() ?? Loaded(AIAgent.Cur?.Id)?.Mem;
            if (mem == null) return null;
            var fp = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return mem.ActiveFledZones(now, meX, meY, destStep, fp, hasDest, destX, destY, skipSpotId, exemptNearDest, gateNow);
        }

        // Evaluates whether a world tile sits inside an active fled/down danger zone using caller-provided HP, HoT, and food state.
        internal static bool HasActiveDangerAt(float x, float y, float now, int hp, int maxHp, float hotLeft, bool hasHealFood)
            => TryActiveDangerSpotAt(x, y, now, hp, maxHp, hotLeft, hasHealFood, out _, out _, out _);

        internal static bool TryActiveDangerSpotAt(float x, float y, float now, int hp, int maxHp, float hotLeft, bool hasHealFood, out float sx, out float sy, out float sr,
            bool exemptNearDest = false, float allyX = 0f, float allyY = 0f)
        {
            sx = 0f; sy = 0f; sr = 0f;
            var mem = Of() ?? Loaded(AIAgent.Cur?.Id)?.Mem;
            if (mem == null || mem.FledSpots.Count == 0) return false;
            var fp = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id);
            var sp = AIPlanner.StepParamsFor(AIAgent.Cur?.Id);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (mem.FledSpots.Count == 0) return false;
            bool gateNow = AIWayMemory.EvalGate(hp, maxHp, hotLeft, RecoveryWait, hasHealFood, sp, fp);
            if (!mem.HasActiveDangerAt(x, y, gateNow, now, fp, out _, out var spot, AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(now),
                exemptNearDest, allyX, allyY, exemptNearDest) || spot == null) return false;
            sx = spot.Ev.Fled.X; sy = spot.Ev.Fled.Y; sr = fp.Tiles;
            return true;
        }

        // Marks step rows (and retreat/continue rows) whose destination enters or stays inside an active danger zone.
        internal static void MarkDangerRows(float meX, float meY, float now, StepFacts f, IList<AICandidate> cands, IEnumerable<StepRow> rows, bool exemptGoal = false, int2? runningDest = null, Func<AICandidate, int2?> candTile = null, bool? gateNowOverride = null,
            bool exemptNearDest = false, float allyX = 0f, float allyY = 0f)
        {
            var mem = Of() ?? Loaded(AIAgent.Cur?.Id)?.Mem;
            if (mem == null || mem.FledSpots.Count == 0 || rows == null) return;
            var fp = AIPlanner.FightSpotParamsFor(AIAgent.Cur?.Id);
            var sp = AIPlanner.StepParamsFor(AIAgent.Cur?.Id);
            mem.ExpireFled(now, fp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (mem.FledSpots.Count == 0) return;
            int skipSpotId = AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(now);
            var destFacts = f as MoveRunFacts;
            bool gateNow = gateNowOverride ?? AIWayMemory.EvalGate(rows, f.Hp, f.MaxHp, f.HotPending, f.HotLeft, f.RecoveryWait, f.HasHealFood, sp, fp);
            bool PointHot(float x, float y, out string why, out WayFail spot)
                => mem.HasActiveDangerAt(x, y, gateNow, now, fp, out why, out spot, skipSpotId,
                    exemptNearDest, allyX, allyY, exemptNearDest);
            var byKey = new Dictionary<string, AICandidate>(StringComparer.Ordinal);
            if (cands != null)
                for (int i = 0; i < cands.Count; i++)
                    if (cands[i] != null && !string.IsNullOrEmpty(cands[i].key) && !byKey.ContainsKey(cands[i].key))
                        byKey[cands[i].key] = cands[i];
            int2? TileOf(AICandidate c)
            {
                if (c == null) return null;
                if (c.hasTile) return c.tile;
                return candTile != null ? candTile(c) : null;
            }
            foreach (var r in rows)
            {
                if (r == null) continue;
                r.InHotZone = false;
                r.HotZoneWhy = "";
                r.HotZoneSpotId = -1;
                if (r.Kind == "eat" || r.Kind == "away" || r.Kind == "stop_action") continue;
                if (r.Kind == "retreat")
                {
                    if (byKey.TryGetValue(r.Key ?? "", out var rc))
                    {
                        var rt = TileOf(rc);
                        if (rt.HasValue && mem.HasActiveDangerAt(rt.Value.x, rt.Value.y, gateNow, now, fp, out string rwhy, out var rspot, skipSpotId))
                        {
                            r.InHotZone = true; r.HotZoneWhy = rwhy; r.HotZoneSpotId = rspot != null ? rspot.Id : -1;
                        }
                    }
                    continue;
                }
                if (exemptGoal) continue;
                if (r.Kind == "continue")
                {
                    string rk = f.RunningKey ?? "";
                    if (!rk.StartsWith("away:", StringComparison.Ordinal)
                        && !rk.StartsWith("eat:", StringComparison.Ordinal))
                    {
                        if (rk.StartsWith("retreat:", StringComparison.Ordinal))
                        {
                            if (runningDest.HasValue
                                && mem.HasActiveDangerAt(runningDest.Value.x, runningDest.Value.y, gateNow, now, fp, out string rrwhy, out var rrspot, skipSpotId))
                            {
                                r.InHotZone = true; r.HotZoneWhy = rrwhy; r.HotZoneSpotId = rrspot != null ? rrspot.Id : -1;
                            }
                        }
                        else if (rk.StartsWith("follow:", StringComparison.Ordinal))
                        {
                            if ((exemptNearDest || runningDest.HasValue)
                                && PointHot(exemptNearDest ? allyX : runningDest.Value.x, exemptNearDest ? allyY : runningDest.Value.y,
                                    out string fcwhy, out var fcspot))
                            {
                                r.InHotZone = true; r.HotZoneWhy = fcwhy; r.HotZoneSpotId = fcspot != null ? fcspot.Id : -1;
                            }
                        }
                        else if (runningDest.HasValue
                            && mem.PeekDanger(meX, meY, runningDest.Value.x, runningDest.Value.y, gateNow, now, fp, out string cwhy, out var cspot, r is MoveRow cmv ? cmv.Route : null, goesOn: rk.StartsWith("travel:", StringComparison.Ordinal),
                                skipSpotId: skipSpotId, hasExemptDest: exemptNearDest || (rk.StartsWith("destfar:", StringComparison.Ordinal) && destFacts?.HasDest == true),
                                exemptDestX: exemptNearDest ? allyX : destFacts?.DestX ?? 0f, exemptDestY: exemptNearDest ? allyY : destFacts?.DestY ?? 0f,
                                exemptNearDest: exemptNearDest))
                        {
                            r.InHotZone = true; r.HotZoneWhy = cwhy; r.HotZoneSpotId = cspot != null ? cspot.Id : -1;
                        }
                        else if ((rk.StartsWith("wait:host", StringComparison.Ordinal) || rk.StartsWith("farmwait", StringComparison.Ordinal))
                            && PointHot(meX, meY, out string wwhy, out var wspot))
                        {
                            r.InHotZone = true; r.HotZoneWhy = wwhy; r.HotZoneSpotId = wspot != null ? wspot.Id : -1;
                        }
                    }
                    continue;
                }
                if (r.Kind == "wait")
                {
                    string wk = r.Key ?? "";
                    bool stayWait = wk.StartsWith("wait:host", StringComparison.Ordinal) || wk.StartsWith("farmwait", StringComparison.Ordinal);
                    if (stayWait)
                    {
                        float wx = meX, wy = meY;
                        if (byKey.TryGetValue(wk, out var wc))
                        {
                            var wt = TileOf(wc);
                            if (wt.HasValue) { wx = wt.Value.x; wy = wt.Value.y; }
                        }
                        if (PointHot(wx, wy, out string wwhy, out var wspot))
                        {
                            r.InHotZone = true; r.HotZoneWhy = wwhy; r.HotZoneSpotId = wspot != null ? wspot.Id : -1;
                        }
                    }
                    continue;
                }
                // Exploration/travel_turn rows and non-dest exploration digs use AskFled/SpotOut (preserving polyline detours & GateWasOpen).
                if (r.Kind == "explore" || r.Kind == "travel_turn") continue;
                if (r.Kind == "dig" && r is MoveRow && !(r is MoveRunRow mr && mr.Dest)) continue;
                if (r.Kind == "dig" && r is GatherRow) continue;
                if (!byKey.TryGetValue(r.Key ?? "", out var c)) continue;
                var ct = TileOf(c);
                if (!ct.HasValue) continue;
                IReadOnlyList<int2> route = r is MoveRow mv ? mv.Route : null;
                string dwhy; WayFail dspot;
                var far = r as MoveRunRow;
                bool hot = r.Kind == "follow" && (exemptNearDest || route == null || route.Count < 2)
                    ? PointHot(exemptNearDest ? allyX : ct.Value.x, exemptNearDest ? allyY : ct.Value.y, out dwhy, out dspot)
                    : mem.PeekDanger(meX, meY, ct.Value.x, ct.Value.y, gateNow, now, fp, out dwhy, out dspot, route, skipSpotId: skipSpotId,
                        hasExemptDest: exemptNearDest || far?.DestFar == true, exemptDestX: exemptNearDest ? allyX : far?.DestFarGoalX ?? 0f,
                        exemptDestY: exemptNearDest ? allyY : far?.DestFarGoalY ?? 0f, exemptNearDest: exemptNearDest);
                if (!hot && r.Kind == "grave" && c.graveHasSafeStand)
                    hot = PointHot(c.graveSafeStand.x, c.graveSafeStand.y, out dwhy, out dspot)
                        || mem.PeekDanger(meX, meY, c.graveSafeStand.x, c.graveSafeStand.y, gateNow, now, fp, out dwhy, out dspot, route, skipSpotId: skipSpotId,
                            hasExemptDest: exemptNearDest, exemptDestX: allyX, exemptDestY: allyY, exemptNearDest: exemptNearDest);
                if (hot)
                {
                    r.InHotZone = true; r.HotZoneWhy = dwhy; r.HotZoneSpotId = dspot != null ? dspot.Id : -1;
                }
            }
        }
        static Held Loaded(string member) => !string.IsNullOrEmpty(member) && _held.TryGetValue(member, out var h) && h.World == (AIPlayerSpikeMod.WorldId ?? "") ? h : null;
        internal static AIWayMemory LoadedMem(string member) => Loaded(member)?.Mem;
        // ---- a start that halts where it began (TravelSkill: a dead end, a fork, a loop, the dark, lost — after 0 cells): its way out
        // is not offered again from that cell (ZeroStep) until the body stands on another cell, a later run through it moves or ends
        // another way, or ZeroStepSeconds
        internal static void ZeroStep(int gx, int gy, int dir, (int x, int y) from, bool zero, string outcome)
        {
            var mem = Of(); if (mem == null) return;
            float now = Time.realtimeSinceStartup; long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (zero) mem.Note(WayPlace.Gate(gx, gy, dir), WayReason.ZeroStep, "", new WayEvidence { From = from, FromKnown = true }, ActOf(AIGoals.Goal.kind), "출발 자리에서 멈춤: " + outcome, now, unix);
            else mem.Release(WayPlace.Gate(gx, gy, dir), r => r.Reason == WayReason.ZeroStep, "other", now, unix);
        }
        // the start through the gate's way out is barred now (its ZeroStep record lives)
        internal static bool ZeroStepAt(int gx, int gy, int dir)
        {
            var mem = Of(); if (mem == null) return false;
            float now = Time.realtimeSinceStartup;
            return mem.Ask(WayChooser.Code, WayPlace.Gate(gx, gy, dir), NowFor((gx, gy), 0, now), new WayAskFor { Reasons = w => w == WayReason.ZeroStep }).Skip;
        }
        // the body stands on this cell: the zero-step records made on another cell let go
        internal static void BodyAt(int x, int y) { var mem = Of(); if (mem != null) mem.BodyAt((x, y), Time.realtimeSinceStartup, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }

        // ---- the move rules' sources of exploration ends (AIBrain.Candidates.Explore.cs): a dig the code would offer that the memory
        // leaves out (a blind dig's end: its failures near it)
        internal static bool SkipTile(int x, int y, bool blind)
        {
            var mem = Of(); if (mem == null) return false;
            return mem.Ask(WayChooser.Code, WayPlace.Tile(x, y, 0f, blind), NowHere(), new WayAskFor { Reasons = AIWayMemory.NonFarmDigReasons }).Skip;
        }
        // the ends of blind digs failed again (BlindDigFail: until their ground changes) — the blind ends near them are not planned
        internal static List<(int x, int y)> BlindFails()
        {
            var l = new List<(int x, int y)>(); var mem = Of(); if (mem == null) return l;
            foreach (var r in mem.LiveWhere(w => w.Reason == WayReason.BlindDigFail, NowFor((0, 0), 0, Time.realtimeSinceStartup, bodyKnown: false))) l.Add((r.Place.X, r.Place.Y));
            return l;
        }
        // the tiles a walk failed to, made no progress to, or reached and still found at the edge of the seen map (Dark) — the far exploration's ends near them are left out
        internal static List<FarFail> TileFails()
        {
            var l = new List<FarFail>(); var mem = Of(); if (mem == null) return l;
            foreach (var r in mem.LiveWhere(w => w.Place.Kind == WayPlaceKind.Tile && (w.Reason == WayReason.Failed || w.Reason == WayReason.Stall || w.Reason == WayReason.DarkEnd), NowFor((0, 0), 0, Time.realtimeSinceStartup, bodyKnown: false)))
                l.Add(new FarFail(r.Place.X, r.Place.Y, r.Reason == WayReason.DarkEnd));
            return l;
        }
        static string Cut(string s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length <= n ? s : s.Substring(0, n);
    }
    internal static void SaveNow() { Memory.SaveNow(); Facts.ClearResume(); }
    internal static void ResetMember() { Memory.ResetMember(); Facts.ClearResume(); }
}
