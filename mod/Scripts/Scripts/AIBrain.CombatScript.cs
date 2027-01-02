// AIBrain — the combat script's wiring (전투 스크립트 1a · 1b-1, 2026-11-13; the rules and their numbers are
// Core/AICombatScript.cs, design: work/2026-11/2026-11-13-전투스크립트-설계/design.md 개정 2.1, 2.2 · 2.7 · 5절).
// One call per brain frame after goal completion and upper stop checks.
//
// CombatScriptTick, every brain frame:
//   - the enemies' attacks are read (AICombatSense) and measured (COMBAT-MEASURE lines)
//   - the decision is Core's (AICombatScript.Hook). The heavy observation (the threat reading of every enemy in view —
//     4~5 ms measured — through the combat mode, and the safety valve) runs only at an event of the sense (taking a fight,
//     an enemy came or went, one began or stopped targeting this character, a hit) and at most once a second otherwise; in
//     between a light keep tells the mode "the threat is there" while the sense says so. A fight with no enemy that targets
//     this character (one after the host or a mate, a mode started by a hit) is "not yet": nothing is taken and nothing is
//     released, and the next event looks again. Whether an enemy targets this character is read afresh at the observation
//     (AIEdge.TargetsMe), not from the sense's 0.2 s value (review 3 F1).
//   - a combat skill that no longer runs is started again; a door-closing tail is cut when a hit is coming or a threat
//     that targets this character is within 6 tiles, and left to finish otherwise
//   - taking over: drop the running preparation and every waiting choice before starting the combat skill.
//   - true ends the brain tick while combat owns the body.
// State belongs to the member and the fight number comes from the combat mode.
// CombatScriptSkill.Cleanup reports skill ends to CombatScriptSkillEnded.
// The script runs the fighting body (Core/AICombatBody.cs, driven by CombatScriptSkill) unconditionally in combat;
// the measure mode's programs take the body instead only while combatmeasure.on is honoured with testcmds.on.
//   - the weapon: the hotbar pick is checked again when a fight is taken
//   - the held enemy: the one the fight was taken against is fought on while it is alive near (its zone + a pad) and
//     targeted this character within the last 3 s — the Caveling drops and takes up its target many times a fight. While
//     in charge that flicker is no event for the heavy observation, and the light keep also holds the no-goal
//     self-defence episode (its own 3 s rule would otherwise cancel the skill while the enemy stands beside the character)
//   - one "round" line per fight (taken or not): killed, seconds, wind-ups, hits, release
using System;
using System.Collections.Generic;
using PugTilemap;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static partial class AIBrain
{
    internal static void ReadUsableCombatArms(World server, Entity player, float now, out bool melee, out bool ranged)
    {
        melee = AICombatArms.Pick(server, player, null, null, now, out _, out _, out _) >= 0;
        ranged = AICombatArms.PickRangedQuiet(server, player, -1) >= 0;
    }

    internal static List<string> GatherCanDoTacticCodes(World server, Entity player, float now)
    {
        ReadUsableCombatArms(server, player, now, out bool melee, out bool ranged);
        return PrecisionCodesMask.Available(melee, ranged, AIHoeFloor.HasWorkingHoe(server, player));
    }

    internal static bool PrecisionHoeReady(World server, Entity player)
    {
        AICombatArms.ReadHoeCooldown(server, player, out _, out float left);
        return left <= 0.05f;
    }

    internal static int PrecisionPotionCount(World server, Entity player, int maxHp)
        => AICombatBoss.CountInstantHealPotions(AICombatArms.Foods(server, player, maxHp, AICombatArms.HealEffectiveness(server, player)));

    internal static bool PrecisionSafe(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        var retreat = AIPlanner.CombatParamsFor(AIAgent.Cur.Id).Retreat;
        int max = CombatScriptMyMaxHp(server, player);
        if (max <= 0 || sense.Hp <= max * retreat.HpFracThreshold) return false;
        if (retreat.MinPotions > 0 && PrecisionPotionCount(server, player, max) < retreat.MinPotions) return false;
        if (retreat.HitsFleeOff) return true;
        foreach (var f in sense.Foes)
        {
            if (f.Hp <= 0 || !AIVision.CanSee(sense.Me, f.Pos.xz)) continue;
            var hit = AICombatRules.TakenOf(server, player, f, CombatScriptActiveState, now, 0);
            if (!hit.Ok || hit.Taken.OneHit <= 0 || AICombatFacts.HitsICanTake(sense.Hp, hit.Taken.OneHit) <= retreat.Hits) return false;
        }
        return true;
    }

    private static bool CanSuppressNonCombatThreatForSlipPast(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        var tactic = AIPlanner.Precision?.Active;
        if (tactic == null || AICombatChoices.On || _inCombat || AIWayLayer.Memory.InBase(sense.Me.x, sense.Me.z)) return false;
        if (CombatScriptRecoveryWait) return false;
        var s = AIPrecisionTacticClient.Peek;
        if (s == null) return false;
        var book = s.Book;
        if (book.InBackoff(now) || !book.IsModelApproved(PrecisionCode.SlipPast, now)) return false;
        foreach (var f in sense.Foes) if (AICombatSense.IsBossEntity(server.EntityManager, f.E, f.Id)) return false;
        return PrecisionSafe(server, player, sense, now)
            && !AICombatBossRead.TryReadNonTargetPassByDodge(server, player, sense, now, out _, out _, out _, includeNonAllowedTargets: true)
            && AIPrecisionTacticClient.HasOpenPassage(server, player, sense, now, tactic);
    }

    internal static bool PrecisionRoute(World server, Entity player, out int2 dest)
    {
        if (MoveDest(server, player, out dest, out _)) return true;
        if (Goal.kind != GoalKind.Follow || !AITeammates.Target(server, player, Goal.where ?? "",
            out _, out float3 pos, out _, out _, out _, out _)) return false;
        dest = AIBody.TileOf(pos);
        return true;
    }

    private static bool TickNonCombatPrecisionTactic(World server, Entity player, float now)
    {
        if (AIPlanner.Precision?.Active == null || AICombatChoices.On || _inCombat || AIDetonate.Waiting || AIDetonate.Locked
            || (AIBody.Current is EatSkill && AIBody.Current.Status == SkillStatus.Running)) return false;
        var s = AIPrecisionTacticClient.Current;
        s.NoteMoveFailure(now);
        var sense = AICombatSense.Frame(server, player, now);
        if (CombatScriptRecoveryWait || (!s.Slip && !PrecisionSafe(server, player, sense, now)))
        {
            s.StopMove();
            return false;
        }
        if (!s.Slip && CombatScriptHasAnyThreat(server, player, sense, now))
        {
            s.StopMove();
            _inCombat = AICombatChoices.Observe(server, true, now, "precision-watch");
            return _inCombat;
        }
        var current = AIBody.Current;
        if (s.Move != null && s.Move == current && s.Move.Status == SkillStatus.Running && s.Move is HoeFloorSkill) return true;
        bool movingAlong = s.MovingAlong(current);
        bool waiting = AIPlanner.Precision.Active.Waiting;
        var pick = AIPrecisionTacticClient.Tick(server, player, sense, now, "이동", sense.Foes, false,
            canHoe: !movingAlong, shotClear: null, movingAlong: movingAlong);
        if (pick.Code == PrecisionCode.None)
        {
            s.StopMove();
            return false;
        }
        if (pick.Target.Kind == PrecisionTargetKind.Foe)
        {
            if (pick.Code != PrecisionCode.PokeLure) return false;
            foreach (var f in sense.Foes)
            {
                if (EntityKey(f.E) != pick.Target.Foe) continue;
                CombatScriptSetHeld(f.E);
                _inCombat = AICombatChoices.Observe(server, true, now, "precision-lure");
                return _inCombat;
            }
            return false;
        }
        if (movingAlong && (pick.Code == PrecisionCode.SlipPast || pick.Code == PrecisionCode.HoeHazard
            || (pick.Code == PrecisionCode.MoveSpot && !s.Returning && !waiting))) return false;
        var tile = pick.Target.Tile;
        bool holding = pick.Code == PrecisionCode.HoldSpot;
        if (holding && math.distance(sense.Me.xz, (float2)tile) <= 2f)
        {
            if (AIBody.Current != null && (AIBody.Current.IsWalkSkill || AIBody.Current is FollowSkill))
                RunExternalMoveCancel(() => AIBody.Stop(server, player, now, "정밀행동 자리 사수", false));
            return true;
        }
        if (s.Move == AIBody.Current && s.Move != null && s.Move.Status == SkillStatus.Running && s.Destination.Equals(tile)) return true;
        AISkill move;
        if (pick.Code == PrecisionCode.HoeHazard)
            move = new HoeFloorSkill(new HoeFloorRequest { Targets = new List<int2> { tile },
                InArea = t => sense.Ground.IsDamageFloor(t.x, t.y) || sense.Ground.IsSlow(t.x, t.y),
                SafeStandOnly = true, Key = $"precision-hoe:{tile.x},{tile.y}" });
        else move = TunnelSkill.FastWalk(tile, "정밀행동");
        s.MoveServer = server;
        s.MovePlayer = player;
        s.Move = move;
        s.Destination = tile;
        s.MoveCode = pick.Code;
        _applying = true;
        try { RunExternalMoveCancel(() => AIBody.StartSkill(server, player, move, now)); }
        finally { _applying = false; }
        s.NoteMoveFailure(now);
        return move.Status == SkillStatus.Running;
    }

    private sealed class CombatScriptRun
    {
        public CombatScriptState St; public object Brain;          // the brain state the fight numbers belong to (a re-join starts them over)
        public readonly HashSet<Entity> Threats = new HashSet<Entity>();   // the threat enemies of the last heavy observation
        public readonly List<ObjectID> ThreatIds = new List<ObjectID>(); public bool ThreatBoss;   // … their kinds, and whether a boss is among them
        public readonly List<CombatThreatInfo> Mine = new List<CombatThreatInfo>();   // … those of them that targeted this character then
        public readonly List<string> Names = new List<string>(); public int Others;   // every threat's name (with what it targets); threats not targeting this character
        public Entity MineEntity; public string WeaponName = "";   // the (last) threat that targeted this character at the observation; the picked melee weapon's name
        public bool Restarting;                                    // the hook is starting a new combat skill over the running one
        public string WasKey = "";                                 // what ran when the script took the fight (the log; resume is stage 3)
        public readonly SortedDictionary<string, int> HeavyBy = new SortedDictionary<string, int>(StringComparer.Ordinal);   // heavy observations of this fight by what brought them
        public readonly List<string> EventsPending = new List<string>();   // the sense's events not looked at yet
        public Entity Held = Entity.Null; public int HeldHp;       // the enemy the fight was taken against, and its health as last read
        public float FightAt = -1f; public bool RoundSaid;   // when this fight was first seen
        public bool GapStartLogged, GapEndLogged; public string GapActiveSkill = "-";   // combat takeover gap telemetry per fight
        public int ProbeTileX = int.MinValue, ProbeTileY, ProbeVersion = -1; public float ProbeAt = -99f;   // the last ground probe (measure line "ground")
        public readonly List<int> HitValues = new List<int>();     // the health lost at each hit of this fight (round line)
        public readonly List<ObjectID> Hands = new List<ObjectID>(); public int Downs0;   // what the hand held during this fight; the down count at its start
        public int OpenFight = -1, OpenStarts; public bool WaitSaid;   // the fight seen on (its summary is owed at its end when no skill of ours ran in it); "not yet" was logged for it
        // 2a-2: the held stretch the events are about (Taken … one Released; it outlives the fight state and the brain state),
        // the last escape (the enemy, when) and how often the same enemy was taken again within 30 s of it (design 6, cs-flee)
        public readonly CombatEpisode Ep = new CombatEpisode();
        public int LastEscFoe = -1; public float LastEscAt = -99f; public int Reentries; public int FleeReentries; public bool ReentryNow;
        // Recovery wait state across fights (persists across BeginFight; cleared on recovery, down, reset, or world change).
        public string World = "";
        public int LastDowns = -1;
        public bool RecoveryWait;
        public float RespawnGraceUntil = -99f;
        public bool RespawnEvacuateDone;
        public float RespawnBoxedCheckAt = -99f;
        public float RespawnDangerCheckAt = -99f;
        public bool RespawnDangerCached;
        public float RespawnDangerX, RespawnDangerY, RespawnDangerR;
        public readonly Dictionary<Entity, (float firstAt, int count, float reportedAt)> RecoveryFleeRepeats = new Dictionary<Entity, (float, int, float)>();
        public readonly Dictionary<Entity, (float firstAt, int count, float reportedAt)> StuckRepeats = new Dictionary<Entity, (float, int, float)>();
        public readonly Dictionary<Entity, (float firstAt, int count, float reportedAt)> FleeLimitRepeats = new Dictionary<Entity, (float, int, float)>();
        public float NoThreatCooldownUntil = -99f;
        public float NoThreatSuppressUntil = -99f;
        public NonCombatHazardTracker NonCombatHazard;
        public readonly Queue<float> RestartBurstTimes = new Queue<float>();
        public int RestartBurstStrikes;
        public float BurstCooldownUntil = -1f;
        public bool BurstStopped;
        public string EmergencyWhy = "";
        public string LastPassWhy = "";                            // 2c-p: the engage leave of the last observation (the answer line)
        // live-2d1a-2 결함 A (판단): the charge body's place counts of the last brute fight, carried into a new fight against the same brute soon after
        public int CarryFoe = -1, CarryForced, CarryForcedTotal, CarryRelocations; public float CarryAt = -99f;
        // this observation's '유효 safety' — the many body takes it (Many: ManyThreats with ManyBodyOk, or one enemy left of a many fight);
        // ManyRanged: it starts with the ranged weapon (⑥r), else in melee (⑥m); the ranged candidate read before the valve (ManySlot, -1 none) and why
        public bool Many, ManyRanged; public int ManySlot = -1; public string ManyWhy = "";
        public int BossId = -1;   // the boss of the last boss leave (its report key)
        // P1a (전투 전종 설계 3.5.1): the largest hit of each enemy on this character seen in this fight, also while the script does
        // not hold it (R2-S3: the sense's drop and the measure's attacker); the threats that targeted this character at the last
        // heavy observation (entities); the escapes of health flights from one enemy in 60 s (3.5.1-6: the third flight retreats);
        // the leave of the eat wait said once
        public readonly Dictionary<int, int> SeenBy = new Dictionary<int, int>();
        public readonly List<Entity> MineFoes = new List<Entity>();
        public readonly List<(Entity e, ObjectID id, float3 pos, float dist)> BaseIdleFoes = new List<(Entity, ObjectID, float3, float)>();
        public int HealthEscCountFoe = -1, HealthEscCount; public float HealthEscFirstAt = -99f;
        public bool LeaveEatSaid; public string LeaveLight = "";
        public readonly Dictionary<int, float> BossReportAt = new Dictionary<int, float>(); public string BossName;   // 검수 1 S4 · I4
        public readonly Dictionary<string, float> UnwinnableReportAt = new Dictionary<string, float>(StringComparer.Ordinal);
        public float QuietEatFor = -999f;   // 검수 4 S15: the escape the quiet's eat was tried for
        public float QuietSaidFor = -999f;  // e96808fd 실기 결함 3: the escape whose quiet after the fight was said
        public GuardBreachPlan GuardPlan;
        public readonly GuardBreachCooldowns GuardBreachCooldowns = new GuardBreachCooldowns();
        public readonly Dictionary<Entity, (int frame, float at, bool ok, CombatGuardEval eval)> GuardEvals = new Dictionary<Entity, (int, float, bool, CombatGuardEval)>();   // cached mate-guard entry checks
        public float NonCombatRangedClearRetryAt = -99f;
        public float NonCombatContHazardRetryAt = -99f;
        public int NonCombatContHazardRepeats;
        public float NonCombatContHazardLastAt = -99f;
        public int2 NonCombatContHazardLastTile;
        public int NonCombatLiveSide;
        public readonly ProjectileLagTail NonCombatLiveTail = new ProjectileLagTail();
        public int NonCombatProjHoldFrame = -1;
        public readonly List<LiveProjectile> NonCombatProjHoldProjs = new List<LiveProjectile>(8);
        public readonly Dictionary<int, BossAllowSource> LastBossAllowSource = new Dictionary<int, BossAllowSource>();
        public int UnguardedRangedFrame = -1;
        public readonly List<AIHazardStep.UnguardedRangedFoe> UnguardedRangedAll = new List<AIHazardStep.UnguardedRangedFoe>(8);
        public readonly List<bool> UnguardedRangedBlockedAtMe = new List<bool>(8);
        public int FastHasWeaponFrame = -1;
        public bool FastHasWeapon;
        public AISkill SuppressGuardEndSkill;
        public ObjectID BossAttemptId = ObjectID.None;
        public int2 BossAttemptArena;
        public Entity BossAttemptEntity = Entity.Null;
        public bool HasBossAttempt;
        public float BossRetreatEscapedAt = -999f;
        public float BossRetreatDisengageUntil = -999f;
        public float BossRetreatEscapeX, BossRetreatEscapeY;
        public float BossRetreatArenaX, BossRetreatArenaY, BossRetreatArenaRadius;
        public bool HasBossRetreatArena;

        public void ResetBossRetreat()
        {
            BossRetreatEscapedAt = -999f;
            BossRetreatDisengageUntil = -999f;
            BossRetreatEscapeX = BossRetreatEscapeY = 0f;
            BossRetreatArenaX = BossRetreatArenaY = BossRetreatArenaRadius = 0f;
            HasBossRetreatArena = false;
        }
        public int EntryRangedFightN = -1;
        public Entity EntryRangedFoe = Entity.Null;
        public int PrevEntryRangedFightN = -1;
        public Entity PrevEntryRangedFoe = Entity.Null;
        public int AssistEndSuppressBossId = -1;
        public float AssistEndSuppressUntil = -1f;
        public CombatFleeStatus ActiveFleeStatus;
    }
    private static readonly Dictionary<string, CombatScriptRun> _cbRuns = new Dictionary<string, CombatScriptRun>(StringComparer.Ordinal);
    private static CombatScriptRun CbRun
    {
        get
        {
            string id = AIAgent.Cur.Id ?? "";
            if (!_cbRuns.TryGetValue(id, out var r)) _cbRuns[id] = r = new CombatScriptRun();
            var s = S;
            string world = AIPlayerSpikeMod.WorldId ?? "";
            if (r.St == null || !ReferenceEquals(r.Brain, s) || r.World != world)
            {
                if (r.Ep.Open) CombatScriptReleased(r, CombatReleaseWhy.Dropped, "brain state replaced");   // design 9.6-7: an owed Released is not lost with the old state
                r.Brain = s; r.World = world; r.Threats.Clear(); r.ThreatIds.Clear(); r.ThreatBoss = false; r.BaseIdleFoes.Clear();
                r.RecoveryWait = false; r.RecoveryFleeRepeats.Clear(); r.StuckRepeats.Clear(); r.FleeLimitRepeats.Clear();
                r.NoThreatCooldownUntil = -99f; r.NoThreatSuppressUntil = -99f;
                r.NonCombatHazard.Reset();
                r.GapStartLogged = false; r.GapEndLogged = false; r.GapActiveSkill = "-";
                r.RestartBurstTimes.Clear(); r.RestartBurstStrikes = 0; r.BurstCooldownUntil = -1f; r.BurstStopped = false; r.EmergencyWhy = "";
                r.LastDowns = AIVitals.Downs;
                r.GuardPlan = null; r.GuardBreachCooldowns.Clear(); r.GuardEvals.Clear(); r.SuppressGuardEndSkill = null;
                r.NonCombatRangedClearRetryAt = -99f; r.NonCombatContHazardRetryAt = -99f; r.NonCombatContHazardRepeats = 0; r.NonCombatContHazardLastAt = -99f; r.NonCombatContHazardLastTile = default; r.NonCombatLiveSide = 0; r.NonCombatLiveTail.Clear(); r.NonCombatProjHoldFrame = -1; r.NonCombatProjHoldProjs.Clear(); r.LastBossAllowSource.Clear();
                r.UnguardedRangedFrame = -1; r.UnguardedRangedAll.Clear(); r.UnguardedRangedBlockedAtMe.Clear();
                r.FastHasWeaponFrame = -1; r.FastHasWeapon = false;
                r.BossAttemptId = ObjectID.None; r.BossAttemptArena = default; r.BossAttemptEntity = Entity.Null; r.HasBossAttempt = false;
                r.ResetBossRetreat();
                r.EntryRangedFightN = -1; r.EntryRangedFoe = Entity.Null;
                r.PrevEntryRangedFightN = -1; r.PrevEntryRangedFoe = Entity.Null;
                r.AssistEndSuppressBossId = -1; r.AssistEndSuppressUntil = -1f;
                r.ActiveFleeStatus = default;
                AIApproachRules.ResetRangedQuiet();
                r.UnwinnableReportAt.Clear();
                r.St = new CombatScriptState((uint)Environment.TickCount ^ (uint)id.GetHashCode());
            }
            return r;
        }
    }

    internal static int CombatModeNumber => AICombatChoices.N;
    // the enemy was a combat threat at the script's last heavy observation
    internal static bool CombatScriptIsThreat(Entity e) => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.Threats.Contains(e);
    // True while the combat script holds this character's active fight.
    internal static bool CombatScriptInCharge => AICombatChoices.On && _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && ReferenceEquals(r.Brain, S) && r.St.FightN == AICombatChoices.N && r.St.InCharge && !r.St.Released;
    // The fight as a gear set's condition reads it: the threats of the last heavy observation are this fight's, or none.
    internal static void GearSetFight(out bool on, out int threats, out IReadOnlyList<ObjectID> ids, out bool boss, out bool helping)
    {
        on = AICombatChoices.On; threats = 0; ids = null; boss = false; helping = false;
        if (!on || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) || r.St == null || !ReferenceEquals(r.Brain, S) || r.St.FightN != AICombatChoices.N) return;
        threats = r.Threats.Count; ids = r.ThreatIds; boss = r.ThreatBoss; helping = r.St.GuardOnly;
    }
    internal static bool CombatScriptBossAllowed => AICombatChoices.On && _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && ReferenceEquals(r.Brain, S) && r.St.FightN == AICombatChoices.N && r.St.BossAllowed && !r.St.BossFlee;

    internal static bool CombatScriptBossAllowedForAgent(string agentId)
    {
        if (string.IsNullOrEmpty(agentId)) return false;
        var agent = AIAgent.Find(agentId);
        if (agent == null || !AICombatChoices.TryPeekForAgent(agent, out bool on, out int fightN) || !on) return false;
        return _cbRuns.TryGetValue(agentId, out var r)
            && r.St != null
            && r.St.FightN == fightN
            && r.St.InCharge
            && r.St.BossAllowed
            && !r.St.BossFlee;
    }

    internal static void UpdateActiveFleeStatus(in CombatFleeStatus status)
    {
        var cur = AIAgent.Cur;
        if (cur == null) return;
        if (_cbRuns.TryGetValue(cur.Id ?? "", out var r))
            r.ActiveFleeStatus = status;
    }

    internal static void ClearActiveFleeStatus()
    {
        var cur = AIAgent.Cur;
        if (cur == null) return;
        if (_cbRuns.TryGetValue(cur.Id ?? "", out var r))
            r.ActiveFleeStatus = default;
    }

    // Read-only active flee status snapshot for the current agent (no state writes).
    public static bool TryGetActiveFleeStatus(out CombatFleeStatus status)
    {
        var cur = AIAgent.Cur;
        if (cur == null)
        {
            status = default;
            return false;
        }
        return TryGetActiveFleeStatusForAgent(cur.Id, out status);
    }

    // Read-only active flee status snapshot for a specific agent (no state writes).
    public static bool TryGetActiveFleeStatusForAgent(string agentId, out CombatFleeStatus status)
    {
        status = default;
        if (string.IsNullOrEmpty(agentId)) return false;
        var agent = AIAgent.Find(agentId);
        if (agent == null || !AICombatChoices.TryPeekForAgent(agent, out bool on, out int fightN) || !on) return false;
        if (!_cbRuns.TryGetValue(agentId, out var r) || r.St == null || r.St.FightN != fightN) return false;
        if (r.Ep == null || !r.Ep.FlightOn || !r.ActiveFleeStatus.Active || r.ActiveFleeStatus.FightN != fightN) return false;
        float now = UnityEngine.Time.realtimeSinceStartup;
        if (now < r.ActiveFleeStatus.UpdatedAt || now - r.ActiveFleeStatus.UpdatedAt > 2.0f) return false;
        status = r.ActiveFleeStatus;
        return true;
    }

    internal static bool CombatScriptTryGetBossAttempt(out ObjectID bossId, out int2 arenaTile, out Entity bossEntity)
    {
        bossId = ObjectID.None;
        arenaTile = default;
        bossEntity = Entity.Null;
        if (!AICombatChoices.On) return false;
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return false;
        if (r.OpenFight != AICombatChoices.N || r.St == null || r.St.FightN != AICombatChoices.N || !r.St.InCharge || !r.St.BossAllowed || r.St.BossFlee || !r.HasBossAttempt)
            return false;
        bossId = r.BossAttemptId;
        arenaTile = r.BossAttemptArena;
        bossEntity = r.BossAttemptEntity;
        return true;
    }

    internal static void CombatScriptOnExplicitBossRetreat(Entity bossEntity, float now)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        if (r.St != null)
        {
            r.St.BossAllowGraceUntil = -1f;
            r.St.BossAllowNoGrace = true;
        }
        Entity supEnt = bossEntity != Entity.Null ? bossEntity : (r.HasBossAttempt ? r.BossAttemptEntity : r.Held);
        if (supEnt != Entity.Null) CombatScriptSuppressBossFleeReport(supEnt, now);
    }

    internal static void CombatScriptSetBossAttempt(ObjectID bossId, int2 arenaTile, Entity bossEntity = default)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        r.BossAttemptId = bossId;
        r.BossAttemptArena = arenaTile;
        r.BossAttemptEntity = bossEntity;
        r.HasBossAttempt = bossId != ObjectID.None;
    }

    internal static bool CombatScriptBossRetreatDanger(World server, AICombatSense.Reads sense, CombatScriptState st)
    {
        if (st == null || !(st.BossFlee || st.FleeByBoss || st.FleeByBossDisengage) || st.RespawnEvacuate || sense == null) return false;
        var em = server.EntityManager;
        var live = sense.Nearest(f => f.Hp > 0 && f.Kind != null && f.Kind.Boss);
        if (live != null)
        {
            bool bound = AICombatBoss.TryGetSpec((int)live.Id, out var spec)
                && (!spec.HasPatrolToEnrage || (em.Exists(live.E) && AICombatBossRead.IsBossEnraged(em, live.E)));
            int2 arena = bound ? AICombatBossRead.ResolveBossArenaTile(server, live.E, live.Pos) : default;
            if (AICombatFlee.BossInRetreatDanger(true, true, live.Dist, bound, sense.Me.x, sense.Me.z,
                arena.x, arena.y, spec.ResetRadius)) return true;
        }
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || !run.HasBossAttempt
            || run.St != st || !AICombatBoss.TryGetSpec((int)run.BossAttemptId, out var attempt)) return false;
        Entity boss = run.BossAttemptEntity;
        if (!em.Exists(boss) || !em.HasComponent<HealthCD>(boss) || em.GetComponentData<HealthCD>(boss).health <= 0) return false;
        bool hasArena = !attempt.HasPatrolToEnrage || AICombatBossRead.IsBossEnraged(em, boss);
        float dist = em.HasComponent<LocalTransform>(boss)
            ? math.distance(sense.Me.xz, em.GetComponentData<LocalTransform>(boss).Position.xz) : float.MaxValue;
        return AICombatFlee.BossInRetreatDanger(true, true, dist, hasArena, sense.Me.x, sense.Me.z,
            run.BossAttemptArena.x, run.BossAttemptArena.y, attempt.ResetRadius);
    }

    private static void NoteBossRetreatEscaped(CombatScriptRun run, float now, float meX, float meY)
    {
        run.BossRetreatEscapeX = meX;
        run.BossRetreatEscapeY = meY;
        run.BossRetreatEscapedAt = now;
        run.BossRetreatDisengageUntil = now + AICombatBoss.BossRetreatDisengageSeconds;
        run.HasBossRetreatArena = false;
        if (!run.HasBossAttempt || !AICombatBoss.TryGetSpec((int)run.BossAttemptId, out var spec)) return;
        run.BossRetreatArenaX = run.BossAttemptArena.x;
        run.BossRetreatArenaY = run.BossAttemptArena.y;
        run.BossRetreatArenaRadius = spec.ResetRadius;
        run.HasBossRetreatArena = true;
    }

    private static void CombatScriptTickBossRetreatDisengageEarlyClear(CombatScriptRun run, AICombatSense.Reads sense, float now)
    {
        var P = CombatScriptParams.Default;
        bool anyChaserActive = false;
        foreach (var f in sense.Foes)
        {
            if (f.Hp <= 0) continue;
            if (f.Dist <= P.FleeClearTiles || f.TargetsMe || now - f.TargetsMeAt <= P.FleeAggroOffSeconds)
            {
                anyChaserActive = true;
                break;
            }
        }
        if (!AICombatBoss.ShouldClearBossRetreatDisengageEarly(sense.Me.x, sense.Me.z, now,
            run.BossRetreatEscapedAt, run.BossRetreatDisengageUntil, run.BossRetreatEscapeX, run.BossRetreatEscapeY,
            run.HasBossRetreatArena, run.BossRetreatArenaX, run.BossRetreatArenaY, run.BossRetreatArenaRadius, anyChaserActive)) return;
        run.BossRetreatDisengageUntil = -999f;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss-retreat-disengage clear after {now - run.BossRetreatEscapedAt:F1}s");
    }

    internal static bool CombatScriptInBossRetreatDisengage(float meX, float meY, float now)
        => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)
            && AICombatBoss.IsInBossRetreatDisengageZone(meX, meY, now, run.BossRetreatDisengageUntil,
                run.BossRetreatEscapeX, run.BossRetreatEscapeY, run.HasBossRetreatArena,
                run.BossRetreatArenaX, run.BossRetreatArenaY, run.BossRetreatArenaRadius);

    internal static void CombatScriptSuppressBossFleeReport(Entity boss, float now)
    {
        if (boss == Entity.Null || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        r.BossReportAt[boss.Index] = now;
    }

    internal static void CombatScriptSuppressAssistEndFleeForBoss(int bossEntityIndex, float now)
    {
        if (bossEntityIndex < 0 || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        if (r.St != null) r.St.SuppressAssistEndFleeForBoss(bossEntityIndex);
        r.AssistEndSuppressBossId = bossEntityIndex;
        r.AssistEndSuppressUntil = now + AICombatScript.AssistEndSuppressSeconds;
    }

    internal static void CombatScriptNoteBossAllowSource(int bossEntityIndex, BossAllowSource source)
    {
        if (bossEntityIndex < 0 || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        if (r.LastBossAllowSource.Count > 32) r.LastBossAllowSource.Clear();
        r.LastBossAllowSource[bossEntityIndex] = source;
    }

    private static bool WasLastAllowAllyHunt(CombatScriptRun run, int bossKey)
        => run != null && bossKey >= 0
            && run.LastBossAllowSource.TryGetValue(bossKey, out var src)
            && src == BossAllowSource.AllyHunt;

    internal static void CombatScriptClearHeldIfBoss(Entity boss)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        if (r.Held == Entity.Null) return;
        if (boss != Entity.Null && r.Held != boss) return;
        r.Held = Entity.Null;
        r.HeldHp = 0;
        if (r.St != null && !r.St.BossFlee) r.St.HeldId = -1;
    }

    internal static void CombatScriptSetHeldBoss(Entity boss)
    {
        if (boss == Entity.Null || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        r.Held = boss;
        r.HeldHp = 0;
        if (r.St != null) r.St.HeldId = boss.Index;
    }

    private static bool CombatScriptIsBossEntity(EntityManager em, CombatScriptRun run, AICombatSense.Reads sense, Entity e)
    {
        if (e == Entity.Null) return false;
        if (run != null && run.HasBossAttempt && run.BossAttemptEntity == e) return true;
        if (sense != null && sense.By.TryGetValue(e, out var sf) && sf.Kind != null && sf.Kind.Boss) return true;
        try
        {
            if (em.Exists(e))
            {
                ObjectID oid = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                return AICombatSense.IsBossEntity(em, e, oid);
            }
        }
        catch { }
        return false;
    }

    internal static CombatEntityKey EntityKey(Entity e) => e == Entity.Null ? CombatEntityKey.Null : new CombatEntityKey(e.Index, e.Version);

    internal static bool CombatScriptRecoveryWait => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.RecoveryWait;
    internal static CombatScriptState CombatScriptActiveState => _cbRuns.TryGetValue(AIAgent.Cur?.Id ?? "", out var r) ? r.St : null;

    internal static void SetCombatRecoveryWait(bool value, string why = "")
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        AIWayLayer.Memory.SetRecoveryWait(value);
        if (r.RecoveryWait == value) return;
        r.RecoveryWait = value;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT RecoveryWait={(value ? 1 : 0)}{(string.IsNullOrEmpty(why) ? "" : " why=" + why)}");
    }

    internal static void CombatScriptOnRespawnEvacuateDone()
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        r.RespawnEvacuateDone = true;
        r.RespawnGraceUntil = -99f;
        if (r.St != null) { r.St.RespawnEvacuate = false; r.St.FleeOrder = false; }
        AIWayLayer.Memory.SetRespawnGraceUntil(-99f);
        AIPlayerSpikeMod.Log("COMBAT-SCRIPT respawn-evacuate done — grace ended");
    }

    // The enemy joined the guard fight that is on (whatever it does now).
    internal static bool CombatScriptIsGuarding(Entity e)
        => e != Entity.Null && AICombatChoices.On && _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)
           && r.St != null && ReferenceEquals(r.Brain, S) && r.St.FightN == AICombatChoices.N
           && r.St.InCharge && r.St.GuardOnly && r.St.GuardFoes.Contains(EntityKey(e));

    // True when this enemy was latched as a main-base foe in the active fight.
    internal static bool CombatScriptIsBaseFoe(Entity e)
        => e != Entity.Null && AICombatChoices.On && _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)
           && r.St != null && ReferenceEquals(r.Brain, S) && r.St.FightN == AICombatChoices.N
           && r.St.IsBaseFoe(EntityKey(e));

    // True when a foe has active combat engagement against me, a mate/host, or is an active guard target.
    private static bool CombatScriptFoeAggroActive(AICombatSense.Foe f, CombatScriptState st, CombatEntityKey key, float now, CombatScriptParams P)
    {
        if (f != null && f.Hp > 0 && (f.TargetsMe
            || (f.TargetsMeAt > -900f && now - f.TargetsMeAt <= P.TargetHoldSeconds)
            || (f.HitMeAt > -900f && now - f.HitMeAt <= P.TargetHoldSeconds)
            || f.TargetsMate
            || (f.TargetsMateAt > -900f && now - f.TargetsMateAt <= P.TargetHoldSeconds)))
            return true;
        return st != null && st.GuardOnly && st.GuardFoes.Contains(key);
    }

    // True when a latched foe still has active combat engagement (targeting me/mate, recent aggro/hit, or active guard target).
    internal static bool CombatScriptBaseFoeEngaged(Entity e, float now)
    {
        if (e == Entity.Null || AIApproachRules.IsStuckPassed(e, now)) return false;
        var P = CombatScriptParams.Default;
        var sense = AICombatSense.Cur;
        AICombatSense.Foe f = null;
        if (sense != null) sense.By.TryGetValue(e, out f);
        CombatScriptState st = _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) ? r.St : null;
        return CombatScriptFoeAggroActive(f, st, EntityKey(e), now, P);
    }

    private static void CombatScriptCancelBaseFlightIfNeeded(CombatScriptRun run, AICombatSense.Reads sense, float now, string from)
    {
        if (!run.St.CancelBaseGeneralFlight(now)) return;
        if (run.Ep.FlightOn)
            CombatScriptFlightEndAt(run, CombatFlightEnd.FoughtOn, "본 기지 적 교전 전환으로 일반 도주 취소", now, sense != null ? sense.Me.x : run.Ep.LastX, sense != null ? sense.Me.z : run.Ep.LastY, from);
        if (AIBody.Current is CombatScriptSkill activeCombat && activeCombat.Status == SkillStatus.Running)
            activeCombat.ResetFlightStateForAssist();
        run.St.ObserveOwed = true;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT base-fight cancel-flight fight=#{run.St.FightN} from={from}");
    }

    private static void CombatScriptSyncObserveBaseLatch(EntityManager em, CombatScriptRun run, float now, bool taking)
    {
        var sense = AICombatSense.Cur;
        var activeNonBoss = new List<CombatEntityKey>(run.MineFoes.Count + run.BaseIdleFoes.Count + 4);
        for (int mi = 0; mi < run.MineFoes.Count; mi++)
        {
            var e = run.MineFoes[mi];
            if (e == Entity.Null || AIApproachRules.IsStuckPassed(e, now)) continue;
            bool isBoss = CombatScriptIsBossEntity(em, run, sense, e);
            float3 pos = default; bool hasPos = false;
            if (sense != null && sense.By.TryGetValue(e, out var sf)) { pos = sf.Pos; hasPos = true; }
            else { try { if (em.Exists(e) && em.HasComponent<LocalTransform>(e)) { pos = em.GetComponentData<LocalTransform>(e).Position; hasPos = true; } } catch { } }
            var key = EntityKey(e);
            if (hasPos) run.St.NoteBaseFoe(key, AIWayLayer.Memory.InBase(pos.x, pos.z), isBoss);
            if (!isBoss) activeNonBoss.Add(key);
        }
        for (int bi = 0; bi < run.BaseIdleFoes.Count; bi++)
        {
            var bf = run.BaseIdleFoes[bi];
            if (AIApproachRules.IsStuckPassed(bf.e, now)) continue;
            bool isBoss = CombatScriptIsBossEntity(em, run, sense, bf.e);
            var key = EntityKey(bf.e);
            run.St.NoteBaseFoe(key, AIWayLayer.Memory.InBase(bf.pos.x, bf.pos.z), isBoss);
            if (!isBoss) activeNonBoss.Add(key);
        }
        if (sense != null && run.St.GuardOnly)
        {
            for (int si = 0; si < sense.Foes.Count; si++)
            {
                var sf = sense.Foes[si];
                if (sf == null || sf.Hp <= 0 || AIApproachRules.IsStuckPassed(sf.E, now)) continue;
                var key = EntityKey(sf.E);
                if (!run.St.GuardFoes.Contains(key)) continue;
                bool isBoss = (sf.Kind != null && sf.Kind.Boss) || CombatScriptIsBossEntity(em, run, sense, sf.E);
                run.St.NoteBaseFoe(key, AIWayLayer.Memory.InBase(sf.Pos.x, sf.Pos.z), isBoss);
                if (!isBoss) activeNonBoss.Add(key);
            }
        }
        if (run.Held != Entity.Null && !AIApproachRules.IsStuckPassed(run.Held, now) && sense != null && sense.By.TryGetValue(run.Held, out var hfHeld) && hfHeld.Hp > 0)
        {
            bool isBoss = (hfHeld.Kind != null && hfHeld.Kind.Boss) || CombatScriptIsBossEntity(em, run, sense, hfHeld.E);
            var key = EntityKey(hfHeld.E);
            bool inBaseHeld = AIWayLayer.Memory.InBase(hfHeld.Pos.x, hfHeld.Pos.z);
            run.St.NoteBaseFoe(key, inBaseHeld, isBoss);
            if (!isBoss && (inBaseHeld || CombatScriptBaseFoeEngaged(hfHeld.E, now))) activeNonBoss.Add(key);
        }
        run.St.SyncActiveBaseFight(activeNonBoss);
        if (!taking && run.St.BaseFight)
            CombatScriptCancelBaseFlightIfNeeded(run, sense, now, "observe");
    }

    // The entry check's answer for one enemy, cached with frame and timestamp for same-frame sharing and non-combat TTL reuse.
    internal static void CombatScriptNoteGuardEval(Entity e, bool ok, CombatGuardEval eval)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        if (r.GuardEvals.Count > 32) r.GuardEvals.Clear();
        r.GuardEvals[e] = (Time.frameCount, Time.realtimeSinceStartup, ok, eval);
    }
    internal static bool CombatScriptGuardEvalNow(Entity e, out bool ok, out CombatGuardEval eval)
    {
        ok = false; eval = default;
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) || !r.GuardEvals.TryGetValue(e, out var g) || g.frame != Time.frameCount) return false;
        ok = g.ok; eval = g.eval;
        return true;
    }
    internal static bool CombatScriptGuardEvalRecent(Entity e, float now, float maxAgeSeconds, out bool ok, out CombatGuardEval eval)
    {
        ok = false; eval = default;
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) || !r.GuardEvals.TryGetValue(e, out var g)) return false;
        if (now - g.at > maxAgeSeconds || g.at > now + 0.1f) return false;
        ok = g.ok; eval = g.eval;
        return true;
    }
    internal static bool CombatScriptApplyGuardRetreatPolicy(World server, Entity player, Entity foe, ObjectID id, float3 pos, float dist, EnemyReach reach, float now, bool recoveryWait, bool baseOk, ref CombatGuardEval eval)
        => AICombatRules.ApplyGuardRetreatPolicy(server, player, foe, id, pos, dist, reach, now, recoveryWait, CombatScriptActiveState, baseOk, ref eval);
    internal static void SetNonCombatRangedClearRetry(float until)
    {
        CbRun.NonCombatRangedClearRetryAt = until;
    }

    internal static void SetNonCombatContHazardRetry(float until)
    {
        CbRun.NonCombatContHazardRetryAt = until;
    }

    internal static GuardBreachCooldowns CombatScriptGuardBreachCooldowns => CbRun.GuardBreachCooldowns;

    internal static int CombatScriptGuardBaseWallsUsedOrReserved
        => AICombatChoices.On && _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null && r.St.FightN == AICombatChoices.N
           ? r.St.GuardBaseWallsDug + r.St.GuardBaseWallsReserved : 0;

    internal static void CombatScriptClearGuardPlan() { if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) r.GuardPlan = null; }
    internal static void SuppressNextGuardEndCall(AISkill skill, Entity? failedFoe = null)
    {
        if (skill == null || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        r.SuppressGuardEndSkill = skill;
        Entity absorb = failedFoe.HasValue && failedFoe.Value != Entity.Null ? failedFoe.Value : r.Held;
        if (absorb != Entity.Null) _seenEnemies.Add(absorb);
    }
    internal static bool ConsumeSuppressGuardEndCall(AISkill s)
    {
        if (s == null || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return false;
        if (!ReferenceEquals(r.SuppressGuardEndSkill, s)) return false;
        r.SuppressGuardEndSkill = null;
        return true;
    }

    internal static void CombatScriptAdjustGuardBaseWallCounts(string who, int fightN, int reservedDelta, int dugDelta)
    {
        if (string.IsNullOrEmpty(who) || !_cbRuns.TryGetValue(who, out var r) || r.St == null || r.St.FightN != fightN) return;
        if (reservedDelta != 0) r.St.GuardBaseWallsReserved = Math.Max(0, r.St.GuardBaseWallsReserved + reservedDelta);
        if (dugDelta != 0) r.St.GuardBaseWallsDug = Math.Max(0, r.St.GuardBaseWallsDug + dugDelta);
    }

    internal static void SyncCombatModeOff() { _inCombat = AICombatChoices.On; }

    internal static bool CombatScriptNoThreatCooling(float now) => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && now < r.NoThreatCooldownUntil;
    internal static void SetCombatNoThreatCooldown(float until) { if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) r.NoThreatCooldownUntil = until; }
    internal static void SetCombatNoThreatSuppress(float until) { if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) r.NoThreatSuppressUntil = until; }
    internal static bool CombatScriptSuppressesHurt(float now) => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && now < r.NoThreatSuppressUntil;
    internal static void CombatScriptClearRestarting() { if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) r.Restarting = false; }
    internal static void CombatScriptClearBurstStrikes() { if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) { r.RestartBurstTimes.Clear(); r.RestartBurstStrikes = 0; } }
    internal static bool CombatScriptHasBurstStrikes => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && (r.RestartBurstStrikes > 0 || r.RestartBurstTimes.Count > 0);
    internal static void CombatScriptWakeObserve() { if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.St != null) r.St.ObserveOwed = true; }
    internal static string CombatScriptBossName => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && !string.IsNullOrEmpty(r.BossName) ? r.BossName : "보스";
    internal static string CombatScriptBossNameRaw => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) ? r.BossName : null;
    internal static void CombatScriptSetBossName(string name) { if (!string.IsNullOrEmpty(name) && _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) r.BossName = name; }

    // Immediately ends the current fight and combat mode on /ai stop while preserving recovery wait and 15s stuck-pass safeguards.
    internal static void CombatScriptHostStop(float now)
    {
        if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run))
        {
            run.RestartBurstTimes.Clear(); run.RestartBurstStrikes = 0; run.BurstCooldownUntil = -1f; run.BurstStopped = false; run.EmergencyWhy = "";
            if (run.St != null)
            {
                run.St.EmergencyStopped = false;
                run.St.EmergencyCooldownUntil = -1f;
                run.St.InCharge = false;
                run.St.NoThreatOnly = false;
                run.St.NoThreatPromoting = false;
            }
        }
        AICombatChoices.End("호스트 /ai stop");
        SyncCombatModeOff();
    }

    internal static int NoteCombatStuckRepeat(World server, Entity player, Entity foe, string foeName, int hp, float now, bool oneSided = false)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return 1;
        if (foe == Entity.Null) return 1;
        if (run.StuckRepeats.Count > 64) run.StuckRepeats.Clear();
        bool existed = run.StuckRepeats.TryGetValue(foe, out var rec);
        if (!existed || now - rec.firstAt > 60f)
            rec = (now, 1, existed ? rec.reportedAt : -999f);
        else
            rec = (rec.firstAt, rec.count + 1, rec.reportedAt);
        if (rec.count >= 2 && now - rec.reportedAt >= 60f)
        {
            rec.reportedAt = now;
            int maxHp = 0;
            try { var em = server.EntityManager; if (em.HasComponent<HealthCD>(player)) maxHp = AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)); } catch { }
            string text = oneSided
                ? $"전투 정체 {rec.count}회 반복(대상 {foeName}, HP {hp}/{maxHp}): 12초 일방 피격 무타격 정체 — 도주 시도 유지"
                : $"전투 정체 {rec.count}회 반복(대상 {foeName}, HP {hp}/{maxHp}): 15초 진척 없음 — 15초 지나치기 후 비전투 복귀";
            ReportCombatUpper(server, player, text, immediate: false);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT stuck-repeat e={foe.Index} count={rec.count} oneSided={(oneSided ? 1 : 0)} reported upward: '{text}'");
        }
        run.StuckRepeats[foe] = rec;
        return rec.count;
    }

    internal static int NoteCombatFleeLimitRepeat(World server, Entity player, Entity foe, string foeName, int hp, string why, float now)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return 1;
        if (foe == Entity.Null) return 1;
        if (run.FleeLimitRepeats.Count > 64) run.FleeLimitRepeats.Clear();
        bool existed = run.FleeLimitRepeats.TryGetValue(foe, out var rec);
        if (!existed || now - rec.firstAt > 120f)
            rec = (now, 1, existed ? rec.reportedAt : -999f);
        else
            rec = (rec.firstAt, rec.count + 1, rec.reportedAt);
        if (rec.count >= 2 && now - rec.reportedAt >= 60f)
        {
            rec.reportedAt = now;
            int maxHp = 0;
            try { var em = server.EntityManager; if (em.HasComponent<HealthCD>(player)) maxHp = AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)); } catch { }
            string text = $"전투 도주 한도 {rec.count}회 반복(대상 {foeName}, HP {hp}/{maxHp}, 사유 {why}) — 15초 지나치기 후 비전투 복귀";
            ReportCombatUpper(server, player, text, immediate: false);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee-limit-repeat e={foe.Index} count={rec.count} reported upward: '{text}'");
        }
        run.FleeLimitRepeats[foe] = rec;
        return rec.count;
    }

    private static void CombatScriptReportEmergency(World server, Entity player, CombatScriptState st, string why)
    {
        if (st == null || st.EmergencyReported) return;
        st.EmergencyReported = true;
        int hp = 0, maxHp = 0;
        try
        {
            var em = server.EntityManager;
            if (em.HasComponent<HealthCD>(player))
            {
                var h = em.GetComponentData<HealthCD>(player);
                hp = h.health; maxHp = AIExperience.MaxHp(em, player, h);
            }
        }
        catch { }
        string w = string.IsNullOrEmpty(why) ? "예외" : why;
        string text = $"전투 스크립트 비상 정지(fight=#{st.FightN}, 예외 {st.Exceptions}회, HP {hp}/{maxHp}): {w} — 적 반대 방향 뒷걸음 유지";
        ReportCombatUpper(server, player, text, immediate: true);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT emergency-stop fight=#{st.FightN} exceptions={st.Exceptions} reported upward: '{text}'");
    }

    private static void CombatScriptLogGapStart(CombatScriptRun run, int fightN, float now, string skillName)
    {
        if (run == null || run.GapStartLogged) return;
        run.GapStartLogged = true;
        string sk = string.IsNullOrEmpty(skillName) ? "-" : skillName;
        run.GapActiveSkill = sk;
        float obsStart = run.FightAt >= 0f ? run.FightAt : now;
        double gapMs = Math.Max(0.0, (now - obsStart) * 1000.0);
        AIPlayerSpikeMod.Log($"COMBAT-GAP fight=#{fightN} phase=start obsStart={AIFmt.F(obsStart, 3)} activeAt={AIFmt.F(now, 3)} gapMs={AIFmt.F(gapMs, 1)} skill={sk}");
    }

    private static void CombatScriptLogGapEnd(CombatScriptRun run, int fightN, float now)
    {
        if (run == null || run.GapEndLogged) return;
        run.GapEndLogged = true;
        float obsStart = run.FightAt >= 0f ? run.FightAt : now;
        string sk = string.IsNullOrEmpty(run.GapActiveSkill) ? "-" : run.GapActiveSkill;
        AIPlayerSpikeMod.Log($"COMBAT-GAP fight=#{fightN} phase=end obsStart={AIFmt.F(obsStart, 3)} endAt={AIFmt.F(now, 3)} activeSkill={sk}");
    }

    private static void CombatScriptCancelPendingChoices(CombatScriptState st)
    {
        CancelPendingChoices("전투 스크립트가 맡음");
        StepScriptDropPicks("combat takeover");
        AIMoveTacticClient.AbortForCurrent(clearBlockFailures: false);
        if (st.FirstTakeHandled) return;
        ConsumeCombatIssue();
        st.FirstTakeHandled = true;
    }

    private static void CombatScriptEnsureEmergencyBack(World server, Entity player, float now, CombatScriptRun run)
    {
        if (run == null || run.St == null) return;
        if (AIBody.Current is CombatEmergencyBackSkill && AIBody.Current.Status == SkillStatus.Running) return;
        CombatScriptCancelPendingChoices(run.St);
        var back = new CombatEmergencyBackSkill(run);
        _applying = true;
        try { AIBody.StartSkill(server, player, back, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: emergency back skill start failed", e); }
        finally { _applying = false; }
        if (AIBody.Current == back)
        {
            run.GapActiveSkill = back.Key;
            CombatScriptLogGapStart(run, run.St.FightN, now, back.Key);
        }
    }

    internal static void ReportCombatUpper(World server, Entity player, string text, bool immediate)
    {
        if (string.IsNullOrEmpty(text)) return;
        var ev = EventRecord.ExecObserved(text, S.ExecutionGoalRevision, false, 0);
        try
        {
            if (immediate) AIPlanner.RequestReplan(server, player, ev, aboutGoal: false);
            else AIPlanner.AddEventRecord(ev, force: true, preserveGoalRev: true);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: upper report failed", e); }
    }

    internal static void CombatScriptNoteRecoveryFlee(World server, Entity player, Entity foe, string foeName, int hp, int maxHp, int hict, float now)
    {
        if (foe == Entity.Null || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) return;
        if (run.RecoveryFleeRepeats.Count > 64) run.RecoveryFleeRepeats.Clear();
        bool existed = run.RecoveryFleeRepeats.TryGetValue(foe, out var rec);
        if (!existed || now - rec.firstAt > 60f)
            rec = (now, 1, existed ? rec.reportedAt : -999f);
        else
            rec = (rec.firstAt, rec.count + 1, rec.reportedAt);
        if (rec.count >= 2 && now - rec.reportedAt >= 60f)
        {
            rec.reportedAt = now;
            string hStr = hict == int.MaxValue ? "?" : hict.ToString();
            string text = $"회복 대기 중 반복 도주 {rec.count}회(대상 {foeName}, HP {hp}/{maxHp}, {hStr}대에 쓰러짐) — 4대 이상 또는 95% 완충(강적) 전 재교전 보류";
            ReportCombatUpper(server, player, text, immediate: false);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT recovery-flee-repeat e={foe.Index} count={rec.count} reported upward: '{text}'");
        }
        run.RecoveryFleeRepeats[foe] = rec;
    }

    private static List<CombatEntityKey> CombatScriptMineKeys(CombatScriptRun run)
    {
        var keys = new List<CombatEntityKey>(run.MineFoes.Count + 1);
        foreach (var e in run.MineFoes) if (e != Entity.Null) keys.Add(EntityKey(e));
        if (keys.Count == 0 && run.Held != Entity.Null) keys.Add(EntityKey(run.Held));
        return keys;
    }

    internal static List<CombatEntityKey> CombatScriptEngageClockKeys()
        => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) ? CombatScriptMineKeys(r) : new List<CombatEntityKey>();

    private static int CombatScriptMyMaxHp(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            if (em.HasComponent<HealthCD>(player)) return AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player));
        }
        catch { }
        return 0;
    }

    private static void CombatScriptCheckNonCombatRecovery(World server, Entity player, AICombatSense.Reads sense, CombatScriptRun run, float now)
    {
        if (AICombatChoices.On || !run.RecoveryWait) return;
        var P = CombatScriptParams.Default;
        int maxHp = CombatScriptMyMaxHp(server, player);
        if (maxHp <= 0 || sense.Hp <= 0 || sense.Hp / (float)maxHp < P.RecoveryFullHpRatio) return;
        float range = Settings().combatRange;
        foreach (var f in sense.Foes)
        {
            if (AIApproachRules.IsStuckPassed(f.E, now)) continue;
            bool threat = false;
            try { threat = AIEdge.ObserveThreat(server, player, f.E, f.Id, f.Pos, f.Dist, range); } catch { }
            if (threat || RangedOpenFoe(f, now)) return;
            if (f.Dist <= range)
            {
                try { if (AIEdge.TargetsMate(server, f.E, player) != MateTarget.None) return; } catch { }
            }
        }
        SetCombatRecoveryWait(false, "non-combat-full-hp");
    }

    private static void CombatScriptCheckNewThreatsFor(World server, Entity player, AICombatSense.Reads sense, CombatScriptRun run, IList<Entity> foes, float now)
    {
        if (sense == null || run.St == null || run.St.EngageStartedAt < 0f || foes == null) return;
        var P = CombatScriptParams.Default;
        var st = run.St;
        CombatMyEffects me = default; int maxHp = -1;
        foreach (var e in foes)
        {
            if (!sense.By.TryGetValue(e, out var f) || f.Kind == null) continue;
            var key = EntityKey(e);
            if (st.TakeFoes.Contains(key)) continue;
            if (maxHp < 0)
            {
                me = AICombatRules.MyEffects(server, player, now);
                var em = server.EntityManager;
                maxHp = em.HasComponent<HealthCD>(player) ? AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player)) : 0;
            }
            int seen = run.SeenBy.TryGetValue(e.Index, out int sv) ? sv : 0;
            int oneHit = AICombatFacts.Taken(AICombatRules.TakenIn(server, player, f, me, maxHp, seen, st.WeaponSlot, now), P).OneHit;
            int hict = AICombatFacts.HitsICanTake(sense.Hp, oneHit);
            if (st.NoteNewThreat(key, hict, P))
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT new-threat-onehit fight=#{st.FightN} e={e.Index} {f.Name} hp={sense.Hp} oneHit={oneHit} hitsICanTake={hict}");
        }
    }

    private static readonly List<TileCD> _ncHazardLayers = new List<TileCD>(8);

    internal static bool RecentHurtNow(float now)
    {
        var sense = AICombatSense.Cur;
        if (sense == null) return false;
        if (sense.HurtNow) return true;
        return sense.LastHurtAt >= 0f && now - sense.LastHurtAt <= AIBaseGuard.HurtSeconds;
    }

    private static bool CombatScriptHasAnyThreat(World server, Entity player, AICombatSense.Reads sense, float now, bool forEntry = true)
    {
        if (forEntry && AIPrecisionTacticRuntime.SuppressThreat) return false;
        if (sense == null) return false;
        float range = Settings().combatRange;
        foreach (var f in sense.Foes)
        {
            if (AIApproachRules.IsStuckPassed(f.E, now)) continue;
            bool threat = false;
            try { threat = AIEdge.ObserveThreat(server, player, f.E, f.Id, f.Pos, f.Dist, range); } catch { }
            if (threat || RangedOpenFoe(f, now)) return true;
        }
        return false;
    }

    private static bool HasDamageFloorNear(World server, int2 meTile)
    {
        AITileReader tr = null;
        try { tr = new AITileReader(server); } catch { tr = null; }
        if (tr == null || !tr.Ok) return false;
        return AIHazardStep.HasDamageFloorNear((meTile.x, meTile.y), (x, y) =>
        {
            _ncHazardLayers.Clear();
            tr.Read(new int2(x, y), out _, _ncHazardLayers);
            for (int k = 0; k < _ncHazardLayers.Count; k++)
                if (AIHazardStep.IsDamageFloor((int)_ncHazardLayers[k].tileType, _ncHazardLayers[k].tileset))
                    return true;
            return false;
        });
    }

    private static void NonCombatYieldActiveMoveTactic(World server, Entity player, float now, string reason)
    {
        var block = AIMoveTacticClient.ActiveBlockForCurrent(now);
        if (block != MoveTacticBlock.FledPush && block != MoveTacticBlock.HoeFloor) return;
        AIMoveTacticClient.CancelActiveBlock(reason);
        StopMoveTacticSkill(server, player, now, block, reason);
    }

    private static void NonCombatFledPushSafetyTick(World server, Entity player, AICombatSense.Reads curSense, float now, bool contPointHazard)
    {
        if (AIMoveTacticClient.ExpireFledPushIfTimedOut(now))
        {
            StopMoveTacticSkill(server, player, now, MoveTacticBlock.FledPush, "fled_push 상한 20초 초과");
            return;
        }
        var block = AIMoveTacticClient.ActiveBlockForCurrent(now);
        if (block != MoveTacticBlock.FledPush && block != MoveTacticBlock.HoeFloor) return;
        bool threat = CombatScriptHasAnyThreat(server, player, curSense, now, forEntry: false);
        if (block == MoveTacticBlock.HoeFloor)
        {
            if (threat || contPointHazard || _inCombat || AICombatChoices.On)
                NonCombatYieldActiveMoveTactic(server, player, now, "hoe_floor 안전선 해제");
            return;
        }
        int id = AIMoveTacticClient.ActiveFledPushSpotIdForCurrent(now);
        if (!LiveFledPushSafe(server, player, id, now, curSense.Hp, CombatScriptMyMaxHp(server, player), threat, contPointHazard))
            NonCombatYieldActiveMoveTactic(server, player, now, "fled_push 안전선 해제");
    }

    // Handles non-combat damage-floor step-off and recovery; returns true when HazardStepSkill owns the frame.
    private static bool NonCombatHazardTick(World server, Entity player, float now)
    {
        using var prof = AIFrameProf.D("brain", "hazard");
        try
        {
            if (AITestControl.Held || AIDetonate.Locked) return false;
            var run = CbRun;
            var sense = AICombatSense.Cur;
            float hurtAt = -1f;
            if (sense != null && sense.HurtNow) hurtAt = now;
            else if (sense != null && sense.LastHurtAt >= 0f && now - sense.LastHurtAt <= AIBaseGuard.HurtSeconds) hurtAt = sense.LastHurtAt;
            if (AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, now))
            {
                float vAt = AIVitals.LastHurtAt;
                if (vAt >= 0f && now - vAt <= AIBaseGuard.HurtSeconds) hurtAt = Math.Max(hurtAt, vAt);
                else hurtAt = now;
            }
            bool hurtRecent = hurtAt >= 0f;
            if (hurtRecent) run.NonCombatHazard.NoteHurt(hurtAt);
            else run.NonCombatHazard.CheckQuietReset(now);

            AITileReader ncTr = null;
            if (AIBody.Current is HazardStepSkill hs && hs.Status == SkillStatus.Running)
            {
                if (AICombatChoices.On || _inCombat || CombatScriptHasAnyThreat(server, player, sense, now))
                {
                    AIBody.Stop(server, player, now, "위협 적 감지: 비전투 비킴 중단", false);
                    return false;
                }
                if (hs.IsContHazardMode && !_wasDown && !AIDetonate.Waiting)
                {
                    var curSenseC = sense ?? AICombatSense.Frame(server, player, now);
                    bool bossPassOver = AICombatBossRead.TryReadNonTargetPassByDodge(server, player, curSenseC, now, out _, out _, out _, includeNonAllowedTargets: true);
                    bool immDodgeOver = !bossPassOver
                        && EvaluateNonCombatImmediateDodge(server, player, curSenseC, now, out var immOver, out _)
                        && !AIHazardStep.IsPassiveProjectileHold(in immOver);
                    if (bossPassOver || immDodgeOver)
                        AIBody.Stop(server, player, now, bossPassOver ? "비표적 보스 통과 우선: 지속 피해 비킴 중단" : "실탄/전조 회피 우선: 지속 피해 비킴 중단", false);
                    else
                        return true;
                }
                else if ((hs.IsRangedClearMode || hs.IsProjDodgeMode) && !_wasDown && !AIDetonate.Waiting)
                {
                    var curSenseR = sense ?? AICombatSense.Frame(server, player, now);
                    bool bossPassOver = AICombatBossRead.TryReadNonTargetPassByDodge(server, player, curSenseR, now, out _, out _, out _, includeNonAllowedTargets: true);
                    if (bossPassOver)
                        AIBody.Stop(server, player, now, hs.IsProjDodgeMode ? "비표적 보스 통과 우선: 비전투 탄 비킴 중단" : "비표적 보스 통과 우선: 원거리 사선 이탈 중단", false);
                    else if (hs.IsRangedClearMode && now >= run.NonCombatContHazardRetryAt)
                    {
                        if (ncTr == null) try { ncTr = new AITileReader(server); } catch { ncTr = null; }
                        if (AIContinuousHazard.IsPointInHazard(server, curSenseR.Me.xz, ncTr, useNonCombatRadius: true, checkWallOcclusion: true))
                            AIBody.Stop(server, player, now, "지속 피해 우선: 원거리 사선 이탈 중단", false);
                        else
                            return true;
                    }
                    else
                        return true;
                }
                else if (!hs.IsPassByMode && !hs.IsTellStepMode && !_wasDown && !AIDetonate.Waiting
                    && now >= run.NonCombatContHazardRetryAt)
                {
                    var curSenseL = sense ?? AICombatSense.Frame(server, player, now);
                    if (ncTr == null) try { ncTr = new AITileReader(server); } catch { ncTr = null; }
                    if (AIContinuousHazard.IsPointInHazard(server, curSenseL.Me.xz, ncTr, useNonCombatRadius: true, checkWallOcclusion: true))
                        AIBody.Stop(server, player, now, "지속 피해 우선: 위험 바닥 비킴 중단", false);
                    else
                        return true;
                }
                else
                {
                    return true;
                }
            }

            bool eating = AIBody.Current is EatSkill && AIBody.Current.Status == SkillStatus.Running;
            bool goalEligible = Goal.kind == GoalKind.None || StepScriptInCharge() || IdleInCharge;
            bool blastWait = AIDetonate.Waiting;
            int2 meTile = AIBody.TileOf(sense != null ? sense.Me : AIBody.Pos(server, player));
            bool isStanding = AIBody.Current == null
                || AIBody.Current is WaitSkill
                || AIBody.Current is HostWatchSkill
                || AIBody.Current is EatSkill
                || (AIBody.Current is TravelSkill trSk && !trSk.Moving);

            // Non-combat priority: 1) boss pass-by, 2) live projectile / attack tell immediate dodge, 3) continuous hazard or standing damage-floor step-off, 4) unguarded ranged clear (!eating).
            bool breachActive = false;
            bool contPointHazard = false;
            if (!AICombatChoices.On && !_inCombat && !_wasDown && !AIDetonate.Waiting)
            {
                var curSense = sense ?? AICombatSense.Frame(server, player, now);
                meTile = AIBody.TileOf(curSense.Me);
                breachActive = AIMoveTacticClient.ActiveBlockForCurrent(now) == MoveTacticBlock.BreachFloor;
                if (breachActive || AIMoveTacticClient.ActiveBlockForCurrent(now) == MoveTacticBlock.FledPush
                    || AIMoveTacticClient.ActiveBlockForCurrent(now) == MoveTacticBlock.HoeFloor)
                {
                    if (ncTr == null) try { ncTr = new AITileReader(server); } catch { ncTr = null; }
                    contPointHazard = AIContinuousHazard.IsPointInHazard(server, curSense.Me.xz, ncTr, useNonCombatRadius: true, checkWallOcclusion: true);
                }
                NonCombatFledPushSafetyTick(server, player, curSense, now, contPointHazard);
                if (breachActive)
                {
                    bool breachThreat = CombatScriptHasAnyThreat(server, player, curSense, now, forEntry: false);
                    int breachHp = curSense.Hp;
                    int breachMaxHp = CombatScriptMyMaxHp(server, player);
                    if (!AIMoveTactic.IsSafeForBreach(breachHp, breachMaxHp, _inCombat, breachThreat, contPointHazard))
                    {
                        AIMoveTacticClient.CancelActiveBlock("breach_floor 안전선 해제");
                        breachActive = false;
                    }
                }
                if (AICombatBossRead.TryReadNonTargetPassByDodge(server, player, curSense, now, out _, out Entity passBoss, out string passName, includeNonAllowedTargets: true))
                {
                    if (CombatScriptHasAnyThreat(server, player, curSense, now))
                    {
                        _inCombat = AICombatChoices.Observe(server, true, now, "hazard-threat");
                        return false;
                    }
                    RunExternalMoveCancel(() => NonCombatYieldActiveMoveTactic(server, player, now, "보스 통과 양보"));
                    if (breachActive) { AIMoveTacticClient.CancelActiveBlock("breach_floor 보스 통과 양보"); breachActive = false; }
                    CancelPendingChoices("비표적 보스 통과 횡회피");
                    StepScriptDropPicks("비표적 보스 통과 횡회피");
                    S._reflexStart = true;
                    try { AIBody.StartSkill(server, player, new HazardStepSkill(passBoss, passName), now); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("hazard step: boss pass-by start failed", e); }
                    finally { S._reflexStart = false; }
                    if (AIBody.Current is HazardStepSkill curPass && curPass.Status == SkillStatus.Running)
                        return true;
                }
                if (EvaluateNonCombatImmediateDodge(server, player, curSense, now, out var immDodge, out var immName)
                    && !AIHazardStep.IsPassiveProjectileHold(in immDodge))
                {
                    if (CombatScriptHasAnyThreat(server, player, curSense, now))
                    {
                        _inCombat = AICombatChoices.Observe(server, true, now, "hazard-threat");
                        return false;
                    }
                    RunExternalMoveCancel(() => NonCombatYieldActiveMoveTactic(server, player, now, "실탄·전조 양보"));
                    if (breachActive) { AIMoveTacticClient.CancelActiveBlock("breach_floor 실탄·전조 양보"); breachActive = false; }
                    bool isProj = immDodge.Kind == AIHazardStep.NonCombatDodgeKind.Projectile;
                    string reason = isProj ? "비전투 실탄 비킴" : "비전투 공격 전조 비킴";
                    CancelPendingChoices(reason);
                    StepScriptDropPicks(reason);
                    S._reflexStart = true;
                    try
                    {
                        var skill = isProj
                            ? HazardStepSkill.ForProjectileDodge()
                            : new HazardStepSkill(immName, immDodge.TellBlocked);
                        AIBody.StartSkill(server, player, skill, now);
                    }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("hazard step: immediate dodge start failed", e); }
                    finally { S._reflexStart = false; }
                    if (AIBody.Current is HazardStepSkill curImm && curImm.Status == SkillStatus.Running)
                        return true;
                }
                if (now >= run.NonCombatContHazardRetryAt)
                {
                    if (ncTr == null) try { ncTr = new AITileReader(server); } catch { ncTr = null; }
                    contPointHazard = AIContinuousHazard.IsPointInHazard(server, curSense.Me.xz, ncTr, useNonCombatRadius: true, checkWallOcclusion: true);
                    bool coolingOrSuppressed = CombatScriptNoThreatCooling(now) || CombatScriptSuppressesHurt(now);
                    bool standingFloorHazard = !breachActive && !contPointHazard && isStanding && goalEligible && !blastWait
                        && (!hurtRecent || coolingOrSuppressed)
                        && AIContinuousHazard.IsTileDamageFloor(ncTr, meTile.x, meTile.y);
                    if (contPointHazard || standingFloorHazard)
                    {
                        if (CombatScriptHasAnyThreat(server, player, curSense, now))
                        {
                            _inCombat = AICombatChoices.Observe(server, true, now, "hazard-threat");
                            return false;
                        }
                        if (!HazardStepSkill.TryPickContHazardDest(server, player, curSense, ncTr, now, out int2 contDest))
                        {
                            run.NonCombatContHazardRetryAt = now + AIHazardStep.ContHazardBoxedRetrySeconds;
                            return false;
                        }
                        if (contPointHazard)
                        {
                            if (run.NonCombatContHazardLastAt >= 0f
                                && now - run.NonCombatContHazardLastAt <= 8f
                                && math.abs(meTile.x - run.NonCombatContHazardLastTile.x) <= 4
                                && math.abs(meTile.y - run.NonCombatContHazardLastTile.y) <= 4)
                                run.NonCombatContHazardRepeats++;
                            else
                                run.NonCombatContHazardRepeats = 1;
                            run.NonCombatContHazardLastAt = now;
                            run.NonCombatContHazardLastTile = meTile;
                            if (run.NonCombatContHazardRepeats > 2)
                            {
                                run.NonCombatContHazardRetryAt = now + 6f;
                                run.NonCombatContHazardRepeats = 0;
                                return false;
                            }
                        }
                        string chReason = contPointHazard ? "비전투 지속 피해 선제 비킴" : "비전투 피해 바닥 선제 비킴";
                        CancelPendingChoices(chReason);
                        StepScriptDropPicks(chReason);
                        S._reflexStart = true;
                        try { AIBody.StartSkill(server, player, HazardStepSkill.ForContinuousHazard(contDest), now); }
                        catch (Exception e) { AIPlayerSpikeMod.LogError("hazard step: cont-hazard start failed", e); }
                        finally { S._reflexStart = false; }
                        if (AIBody.Current is HazardStepSkill curCh && curCh.Status == SkillStatus.Running)
                            return true;
                        run.NonCombatContHazardRetryAt = now + AIHazardStep.ContHazardBoxedRetrySeconds;
                    }
                }
                if (!eating && now >= run.NonCombatRangedClearRetryAt && !AIPrecisionTacticRuntime.SuppressThreat
                    && TryFindUnguardedRangedHazards(server, player, curSense, now, _ncRangedScratch) > 0)
                {
                    if (CombatScriptHasAnyThreat(server, player, curSense, now))
                    {
                        _inCombat = AICombatChoices.Observe(server, true, now, "hazard-threat");
                        return false;
                    }
                    var nearest = _ncRangedScratch[0];
                    for (int ri = 1; ri < _ncRangedScratch.Count; ri++)
                        if (_ncRangedScratch[ri].Dist < nearest.Dist) nearest = _ncRangedScratch[ri];
                    CancelPendingChoices("돕지 않는 원거리 적 사선 이탈");
                    StepScriptDropPicks("돕지 않는 원거리 적 사선 이탈");
                    S._reflexStart = true;
                    try { AIBody.StartSkill(server, player, HazardStepSkill.ForRangedClear(nearest.Name), now); }
                    catch (Exception e) { AIPlayerSpikeMod.LogError("hazard step: ranged-clear start failed", e); }
                    finally { S._reflexStart = false; }
                    if (AIBody.Current is HazardStepSkill curRc && curRc.Status == SkillStatus.Running)
                        return true;
                }
            }

            if (breachActive && !contPointHazard && hurtRecent && HasDamageFloorNear(server, meTile))
            {
                SetCombatNoThreatSuppress(now + AIBaseGuard.HurtSeconds);
                return false;
            }

            if (!AIHazardStep.ShouldStartNonCombat(AICombatChoices.On, _inCombat, _wasDown, goalEligible, blastWait,
                hurtRecent, onDamageFloor: true, CombatScriptSuppressesHurt(now), CombatScriptNoThreatCooling(now), hasThreat: false))
                return false;

            if (CombatScriptHasAnyThreat(server, player, sense, now))
                return false;

            bool onDamageFloor = HasDamageFloorNear(server, meTile);
            if (!AIHazardStep.ShouldStartNonCombat(AICombatChoices.On, _inCombat, _wasDown, goalEligible, blastWait,
                hurtRecent, onDamageFloor, CombatScriptSuppressesHurt(now), CombatScriptNoThreatCooling(now), hasThreat: false))
                return false;

            float baseCd = CombatScriptParams.Default.NoThreatCooldownSeconds;
            SetCombatNoThreatCooldown(now + baseCd);
            SetCombatNoThreatSuppress(now + AIBaseGuard.HurtSeconds);
            CancelPendingChoices("비전투 위험 바닥 비킴");
            StepScriptDropPicks("비전투 위험 바닥 비킴");
            S._reflexStart = true;
            try { AIBody.StartSkill(server, player, new HazardStepSkill(), now); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("hazard step: start failed", e); }
            finally { S._reflexStart = false; }

            bool started = AIBody.Current is HazardStepSkill cur && cur.Status == SkillStatus.Running;
            if (!started)
            {
                run.NonCombatContHazardRetryAt = now + AIHazardStep.ContHazardBoxedRetrySeconds;
                return false;
            }

            float cd = run.NonCombatHazard.NoteSuccessStart(now, baseCd, out bool shouldReport);
            if (cd > baseCd) SetCombatNoThreatCooldown(now + cd);
            if (shouldReport)
            {
                int hp = sense != null ? sense.Hp : 0;
                if (sense == null)
                {
                    try { var em = server.EntityManager; if (em.HasComponent<HealthCD>(player)) hp = em.GetComponentData<HealthCD>(player).health; } catch { }
                }
                int maxHp = CombatScriptMyMaxHp(server, player);
                ReportCombatUpper(server, player, $"위험 바닥 피해 {run.NonCombatHazard.WindowCount}회 반복(HP {hp}/{maxHp}): 자리를 피해도 계속 맞아 {AIHazardStep.NonCombatRepeatLongCooldownSeconds:F0}초간 비킴을 잠시 멈춤", immediate: false);
            }
            return true;
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("noncombat hazard tick failed", e);
            return false;
        }
    }

    // The attacks foretold near me by living enemies: a melee attack's circle, a jump's (where it lands; on the ground the landing is not set yet:
    // where it stands), a charge's lane. covering: what the non-combat step asks — a melee attack only while its circle covers me, its strike too,
    // and the pure chargers, all with nothing between. Else what a fight's dodge may walk into: every melee wind-up near, in it or not, also round
    // a corner (the game's melee hit asks for no clear line: MeleeAttackStateSystem), and any charger that is no boss.
    private static readonly List<AIHazardStep.NonCombatTellThreat> _tellScratch = new List<AIHazardStep.NonCombatTellThreat>(8);
    internal static void ReadTells(Entity player, AICombatSense.Reads sense, bool covering, List<AIHazardStep.NonCombatTellThreat> into)
    {
        into.Clear();
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.Hp <= 0 || f.Dist > 12f) continue;

            bool meleeTell = f.Dist <= 10f && f.Zone > 0.3f && (covering ? (f.Phase == 1 || f.Phase == 2) && f.Dist <= f.Zone + 0.5f : f.Phase == 1);
            bool jumpTell = !f.Blocked && f.Dist <= 6.5f && (f.JumpPhase == CombatJumpPhase.Windup || f.JumpPhase == CombatJumpPhase.Air);
            ChargeView chargeView = null;
            bool chargeTell = false;
            if (!f.Blocked && (CombatScriptSkill.CommitKind(f) || !covering && CombatScriptSkill.HasChargeDodge(f)))
            {
                chargeView = CombatScriptSkill.CommitView(f, player, out _);
                chargeTell = chargeView != null
                    && (chargeView.phase == ChargePhase.Anticipation || chargeView.phase == ChargePhase.Charging)
                    && (chargeView.dir.x * chargeView.dir.x + chargeView.dir.y * chargeView.dir.y > 1e-4f);
            }
            if (meleeTell)
            {
                into.Add(new AIHazardStep.NonCombatTellThreat
                {
                    EntityId = f.E.Index,
                    X = f.Pos.x,
                    Y = f.Pos.z,
                    Radius = f.Zone + 0.5f,
                    Pad = 0.5f,
                    Left = f.Phase == 1 && f.PhaseLeft >= 0f ? f.PhaseLeft : -1f,
                    Blocked = f.Blocked,
                });
            }
            if (jumpTell)
            {
                // Use JumpLand only during active Air phase; Windup may still hold a stale previous landing coordinate.
                bool useAirLand = f.JumpPhase == CombatJumpPhase.Air && f.JumpHasLand;
                float lx = useAirLand ? f.JumpLand.x : f.Pos.x;
                float ly = useAirLand ? f.JumpLand.y : f.Pos.z;
                float r = (f.Kind != null && f.Kind.JumpP != null ? f.Kind.JumpP.ClearTiles : 2.1f) + 0.6f;
                float jumpLeft = f.JumpPhase == CombatJumpPhase.Air ? f.JumpStateLeft : f.JumpLeft;
                into.Add(new AIHazardStep.NonCombatTellThreat
                {
                    EntityId = f.E.Index,
                    X = lx,
                    Y = ly,
                    Radius = r,
                    Pad = 0.6f,
                    Left = jumpLeft >= 0f ? jumpLeft : -1f,
                });
            }
            if (chargeTell)
            {
                float cdl = (float)Math.Sqrt(chargeView.dir.x * chargeView.dir.x + chargeView.dir.y * chargeView.dir.y);
                var cp = f.Kind != null ? f.Kind.CommitP : null;
                float laneLen = (cp != null && cp.SpeedRead ? AIChargeMath.RunLeft(chargeView, cp.ChargeSpeed, cp.MaxRun) : 8f) + 1.5f;   // tiles
                float laneHalfW = (cp != null && cp.HitReach > 0.5f ? cp.HitReach : 1.5f) + 0.6f;
                bool aims = chargeView.phase == ChargePhase.Anticipation && chargeView.phaseElapsed >= 0f;
                into.Add(new AIHazardStep.NonCombatTellThreat
                {
                    EntityId = f.E.Index,
                    X = chargeView.pos.x,
                    Y = chargeView.pos.y,
                    IsLane = true,
                    DirX = chargeView.dir.x / cdl,
                    DirY = chargeView.dir.y / cdl,
                    LaneLen = laneLen,
                    LaneHalfW = laneHalfW,
                    Pad = 0.6f,
                    Left = aims ? Math.Max(0f, CombatScriptSkill.CommitProfileOf(f).Anticipation - chargeView.phaseElapsed) : -1f,
                });
            }
        }
    }

    // Detects any nearby living enemy currently in an active attack wind-up/strike/jump/charge covering my tile (melee includes through-wall hits).
    internal static bool TryReadNonCombatTellSidestep(World server, Entity player, AICombatSense.Reads sense, float now, out float2 dodgeMove, out int threatId, out string threatName, out bool threatBlocked)
    {
        dodgeMove = float2.zero;
        threatId = -1;
        threatName = "";
        threatBlocked = false;
        if (server == null || !server.IsCreated || sense == null || sense.Foes == null || sense.Foes.Count == 0) return false;

        var threats = _tellScratch;
        ReadTells(player, sense, true, threats);
        if (threats.Count == 0) return false;

        CombatGround g = AICombatSense.Ground(server, player, sense, now);
        if (!AIHazardStep.EvaluateNonCombatTellSidestep(sense.Me.x, sense.Me.z, threats, g, out float mx, out float my, out int chosenId))
            return false;
        dodgeMove = new float2(mx, my);
        threatId = chosenId;
        for (int i = 0; i < threats.Count; i++)
        {
            if (threats[i].EntityId == threatId && threats[i].Blocked) { threatBlocked = true; break; }
        }
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f != null && f.E.Index == threatId) { threatName = f.Name ?? f.Id.ToString(); break; }
        }
        return true;
    }

    internal static void RemoveBlockedProjectiles(World server, AICombatSense.Reads sense, List<LiveProjectile> shots)
    {
        if (shots.Count == 0) return;
        AITileReader tr;
        try { tr = new AITileReader(server); } catch { return; }
        if (tr == null || !tr.Ok) return;
        for (int i = shots.Count - 1; i >= 0; i--)
        {
            var shot = shots[i];
            if (AICombatSense.Blocked(tr, new float2(shot.X, shot.Y), sense.Me.xz)) shots.RemoveAt(i);
        }
    }

    private static readonly List<LiveProjectile> _ncLiveProjs = new List<LiveProjectile>(16);
    private static readonly List<AIHazardStep.UnguardedRangedFoe> _ncRangedScratch = new List<AIHazardStep.UnguardedRangedFoe>(8);
    private static readonly Dictionary<int, int> _ncShotHitCache = new Dictionary<int, int>(8);

    private static int NonCombatOneHitOf(World server, Entity player, AICombatSense.Reads sense, CombatScriptRun run, int entityIndex, float now)
    {
        if (entityIndex < 0 || sense == null || sense.Foes == null) return AIHazardStep.UnknownHitWeight;
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.E.Index != entityIndex) continue;
            var fo = AICombatRules.TakenOf(server, player, f, run != null ? run.St : null, now, 0);
            return fo.Ok && fo.Taken.OneHit > 0 ? fo.Taken.OneHit : AIHazardStep.UnknownHitWeight;
        }
        return AIHazardStep.UnknownHitWeight;
    }

    // Shared non-combat immediate dodge evaluation combining live enemy projectiles and nearby attack tells.
    internal static bool EvaluateNonCombatImmediateDodge(
        World server, Entity player, AICombatSense.Reads sense, float now,
        out AIHazardStep.NonCombatDodgeOut result, out string threatName)
    {
        result = default;
        threatName = "";
        var run = CbRun;
        run.NonCombatProjHoldFrame = -1;
        if (server == null || !server.IsCreated || sense == null) return false;
        var P = CombatScriptParams.Default;

        bool hasProj = false;
        RangeLiveOut liveOut = default;
        CombatGround g = null;
        float walk = P.Walk * (sense.MySlow > 0f ? sense.MySlow : 1f);
        float body = sense.BodyRadius > 0f ? sense.BodyRadius : P.BodyRadiusFallback;

        float hitLagSec = sense.ProjHitLagSec;
        if (AICombatBossRead.CollectEnemyProjectiles(server, sense.Me, AICombatRange.LiveMaxAheadTiles, _ncLiveProjs))
        {
            RemoveBlockedProjectiles(server, sense, _ncLiveProjs);
            run.NonCombatLiveTail.Merge(now, hitLagSec, new V2(sense.Me.x, sense.Me.z), body, _ncLiveProjs);
            if (_ncLiveProjs.Count > 0)
            {
                g = AICombatSense.Ground(server, player, sense, now);
                hasProj = AICombatRange.EvaluateLiveProjectiles(new V2(sense.Me.x, sense.Me.z), body, walk, 0f, g, _ncLiveProjs, ref run.NonCombatLiveSide, out liveOut, hitLagSec: hitLagSec, stepLook: P.StepLook);
            }
        }

        ReadTells(player, sense, covering: true, _tellScratch);
        if (!hasProj && _tellScratch.Count == 0) return false;

        if (g == null) g = AICombatSense.Ground(server, player, sense, now);

        Func<int, int> shotHitOf = null;
        if (hasProj && _tellScratch.Count > 0)
        {
            for (int i = 0; i < _tellScratch.Count; i++)
            {
                var t = _tellScratch[i];
                t.Hit = NonCombatOneHitOf(server, player, sense, run, t.EntityId, now);
                _tellScratch[i] = t;
            }
            _ncShotHitCache.Clear();
            shotHitOf = ownerId =>
            {
                if (_ncShotHitCache.TryGetValue(ownerId, out int cached)) return cached;
                int h = NonCombatOneHitOf(server, player, sense, run, ownerId, now);
                _ncShotHitCache[ownerId] = h;
                return h;
            };
        }

        result = AIHazardStep.PickNonCombatDodge(sense.Me.x, sense.Me.z, body, walk, g, _ncLiveProjs, liveOut, hasProj, shotHitOf, _tellScratch, P, hitLagSec);
        if (result.Kind == AIHazardStep.NonCombatDodgeKind.None) return false;
        if (AIHazardStep.IsPassiveProjectileHold(in result))
        {
            run.NonCombatProjHoldProjs.Clear();
            run.NonCombatProjHoldProjs.AddRange(_ncLiveProjs);
            run.NonCombatProjHoldFrame = Time.frameCount;
        }
        if (result.TellId >= 0)
        {
            for (int i = 0; i < sense.Foes.Count; i++)
            {
                var f = sense.Foes[i];
                if (f != null && f.E.Index == result.TellId) { threatName = f.Name ?? f.Id.ToString(); break; }
            }
        }
        return true;
    }

    // Reuses recent GuardEvals cache or evaluates AICombatDecide.GuardRule directly (no combatRange distance cap).
    private static bool CanGuardHelpFast(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe f, float now, CombatScriptRun run)
    {
        if (f == null || f.Kind == null || f.Kind.Boss) return false;
        bool inBase = AIWayLayer.Memory.InBase(f.Pos.x, f.Pos.z) || CombatScriptIsBaseFoe(f.E);
        if (!inBase && AIWayLayer.Memory.InRespawnGrace(now)) return false;
        if (run != null)
        {
            var key = EntityKey(f.E);
            if (run.GuardBreachCooldowns.IsFoeBlocked(key, now) || run.GuardBreachCooldowns.IsApproachHeld(key, now))
                return false;
        }
        if (CombatScriptGuardEvalRecent(f.E, now, AIHazardStep.GuardEvalCacheSeconds, out bool cachedOk, out _))
            return cachedOk;
        var P = CombatScriptParams.Default;
        int frame = sense.Frame;
        bool hasWeapon;
        if (run != null && frame >= 0 && run.FastHasWeaponFrame == frame)
        {
            hasWeapon = run.FastHasWeapon;
        }
        else
        {
            hasWeapon = false;
            try { hasWeapon = AICombatArms.HasAnyUsableWeapon(server, player); } catch { }
            if (run != null) { run.FastHasWeaponFrame = frame; run.FastHasWeapon = hasWeapon; }
        }
        var fo = AICombatRules.TakenOf(server, player, f, run != null ? run.St : null, now, 0);
        int oneHit = fo.Ok ? fo.Taken.OneHit : 0;
        int myMaxHp = CombatScriptMyMaxHp(server, player);
        int hict = oneHit > 0 ? AICombatFacts.HitsICanTake(sense.Hp, oneHit) : int.MaxValue;
        int maxHict = myMaxHp > 0 && oneHit > 0 ? AICombatFacts.HitsICanTake(myMaxHp, oneHit) : int.MaxValue;
        float hpRatio = myMaxHp > 0 && sense.Hp > 0 ? sense.Hp / (float)myMaxHp : 0f;
        var call = AICombatDecide.GuardRule(new CombatEngageFacts
        {
            HasWeapon = hasWeapon,
            Boss = false,
            NoDamage = false,
            HitsICanTake = hict,
            MaxHpHitsICanTake = maxHict,
            HpRatio = hpRatio,
            OnlyOthers = true,
            RecoveryWait = run != null && run.RecoveryWait,
            RangedKiteOk = false,
            BaseFight = inBase,
        }, P);
        return call.Decided && call.Fight;
    }

    // Builds the per-member, per-frame cache of unguarded ranged foes targeting teammates (independent of viewport bounds).
    private static void EnsureUnguardedRangedCache(World server, Entity player, AICombatSense.Reads sense, float now, CombatScriptRun run)
    {
        if (run == null || sense == null) return;
        if (sense.Frame >= 0 && run.UnguardedRangedFrame == sense.Frame) return;
        run.UnguardedRangedFrame = sense.Frame;
        run.UnguardedRangedAll.Clear();
        run.UnguardedRangedBlockedAtMe.Clear();
        if (sense.Foes == null || sense.Foes.Count == 0) return;

        var P = CombatScriptParams.Default;
        for (int i = 0; i < sense.Foes.Count; i++)
        {
            var f = sense.Foes[i];
            if (f == null || f.Hp <= 0 || f.Kind == null || !f.Kind.IsRanged || f.Kind.Boss) continue;
            if (f.TargetsMe || (f.HitMeAt > -900f && now - f.HitMeAt <= P.LightHitSeconds)) continue;
            bool targetsMate = false;
            try { targetsMate = AIEdge.TargetsMate(server, f.E, player) != MateTarget.None; } catch { }
            if (!targetsMate) continue;
            if (CombatScriptIsGuarding(f.E)) continue;
            if (CanGuardHelpFast(server, player, sense, f, now, run)) continue;
            float effRange = f.Kind.RangeMax > 0f ? f.Kind.RangeMax : P.ShootMaxTiles;
            run.UnguardedRangedAll.Add(new AIHazardStep.UnguardedRangedFoe
            {
                EntityId = f.E.Index,
                Name = f.Name ?? f.Id.ToString(),
                X = f.Pos.x,
                Y = f.Pos.z,
                Dist = f.Dist,
                RangeMax = effRange,
                Zone = f.Zone,
            });
            run.UnguardedRangedBlockedAtMe.Add(f.Blocked);
        }
    }

    // Collects unguarded ranged foes currently threatening the character's position (open line and in range).
    internal static int TryFindUnguardedRangedHazards(World server, Entity player, AICombatSense.Reads sense, float now, List<AIHazardStep.UnguardedRangedFoe> into)
    {
        into.Clear();
        if (server == null || !server.IsCreated || sense == null) return 0;
        var P = CombatScriptParams.Default;
        var run = CbRun;
        EnsureUnguardedRangedCache(server, player, sense, now, run);
        var all = run.UnguardedRangedAll;
        var blocked = run.UnguardedRangedBlockedAtMe;
        for (int i = 0; i < all.Count; i++)
        {
            var f = all[i];
            if (!AIHazardStep.IsUnguardedRangedHazard(
                alive: true, isRanged: true, isBoss: false, targetsMe: false, recentlyHitMe: false,
                targetsMateInView: true, isGuarding: false, canGuardHelp: false,
                distAtCheck: f.Dist, blockedAtCheck: blocked[i], effRange: f.RangeMax, P: P))
                continue;
            into.Add(f);
        }
        return into.Count;
    }

    // Collects all unguarded ranged foes within cover-search reach (including currently wall-blocked foes) so cover avoids stepping into another line.
    internal static int TryFindUnguardedRangedInRange(World server, Entity player, AICombatSense.Reads sense, float now, List<AIHazardStep.UnguardedRangedFoe> into)
    {
        into.Clear();
        if (server == null || !server.IsCreated || sense == null) return 0;
        var P = CombatScriptParams.Default;
        var run = CbRun;
        EnsureUnguardedRangedCache(server, player, sense, now, run);
        var all = run.UnguardedRangedAll;
        for (int i = 0; i < all.Count; i++)
        {
            var f = all[i];
            if (f.Dist <= f.RangeMax + P.RangedClearPad + AIHazardStep.RangedCoverScratch.Half)
                into.Add(f);
        }
        return into.Count;
    }

    private static bool CheckUnguardedRangedPoint(
        World server, AICombatSense.Reads sense, CombatScriptRun run, float2 checkPos,
        CombatScriptParams P, ref AITileReader tr, out string why)
    {
        why = "";
        var all = run.UnguardedRangedAll;
        var blockedList = run.UnguardedRangedBlockedAtMe;
        bool atMe = math.distancesq(checkPos, sense.Me.xz) <= 0.01f;
        for (int i = 0; i < all.Count; i++)
        {
            var f = all[i];
            float distAt = atMe ? f.Dist : math.distance(checkPos, new float2(f.X, f.Y));
            if (distAt > f.RangeMax + P.RangedClearPad) continue;
            bool blockedAt;
            if (atMe) blockedAt = blockedList[i];
            else
            {
                if (tr == null) { try { tr = new AITileReader(server); } catch { tr = null; } }
                blockedAt = tr != null && tr.Ok && AICombatSense.Blocked(tr, checkPos, new float2(f.X, f.Y));
            }
            if (!AIHazardStep.IsUnguardedRangedHazard(
                alive: true, isRanged: true, isBoss: false, targetsMe: false, recentlyHitMe: false,
                targetsMateInView: true, isGuarding: false, canGuardHelp: false,
                distAtCheck: distAt, blockedAtCheck: blockedAt, effRange: f.RangeMax, P: P))
                continue;
            why = $"돕지 않는 원거리 적 {f.Name} 사선 안";
            return true;
        }
        return false;
    }

    // Checks whether any unguarded ranged foe threatens checkPos (re-evaluates line-of-sight from checkPos).
    internal static bool HasUnguardedRangedHazardAt(World server, Entity player, float2 checkPos, float now, out string why)
    {
        why = "";
        if (server == null || !server.IsCreated) return false;
        var sense = AICombatSense.Cur;
        if (sense == null) return false;
        var run = CbRun;
        EnsureUnguardedRangedCache(server, player, sense, now, run);
        if (run.UnguardedRangedAll.Count == 0) return false;
        AITileReader tr = null;
        return CheckUnguardedRangedPoint(server, sense, run, checkPos, CombatScriptParams.Default, ref tr, out why);
    }

    private static bool CheckUnguardedRangedPath(
        World server, AICombatSense.Reads sense, CombatScriptRun run, float2 fromPos, float2 toPos,
        IReadOnlyList<int2> route, CombatScriptParams P, ref AITileReader tr, out string why)
    {
        if (CheckUnguardedRangedPoint(server, sense, run, toPos, P, ref tr, out why))
            return true;
        if (route != null && route.Count >= 2)
        {
            for (int i = 0; i < route.Count; i++)
            {
                var pt = new float2(route[i].x, route[i].y);
                if (math.distancesq(pt, fromPos) <= 0.01f || math.distancesq(pt, toPos) <= 0.01f) continue;
                if (CheckUnguardedRangedPoint(server, sense, run, pt, P, ref tr, out why))
                    return true;
            }
            return false;
        }
        float len = math.distance(fromPos, toPos);
        if (len > 1.25f)
        {
            int steps = Math.Min(24, (int)Math.Ceiling(len));
            for (int s = 1; s < steps; s++)
            {
                float2 pt = math.lerp(fromPos, toPos, s / (float)steps);
                if (CheckUnguardedRangedPoint(server, sense, run, pt, P, ref tr, out why))
                    return true;
            }
        }
        return false;
    }

    // Checks whether the destination or walking path enters any unguarded ranged foe's line-of-sight and range.
    internal static bool HasUnguardedRangedHazardOnPath(
        World server, Entity player, float2 fromPos, float2 toPos, IReadOnlyList<int2> route, float now, out string why)
    {
        why = "";
        if (server == null || !server.IsCreated) return false;
        var sense = AICombatSense.Cur;
        if (sense == null) return false;
        var run = CbRun;
        EnsureUnguardedRangedCache(server, player, sense, now, run);
        if (run.UnguardedRangedAll.Count == 0) return false;
        AITileReader tr = null;
        return CheckUnguardedRangedPath(server, sense, run, fromPos, toPos, route, CombatScriptParams.Default, ref tr, out why);
    }

    // Marks non-follow, non-exploration step rows whose destination or path enters an unguarded ranged foe's line-of-sight and range.
    internal static void MarkUnguardedRangedDangerRows(
        World server, Entity player, float now, StepFacts f,
        IList<AICandidate> cands, IEnumerable<StepRow> rows,
        bool exemptGoal = false, int2? runningDest = null, Func<AICandidate, int2?> candTile = null)
    {
        if (exemptGoal || rows == null || server == null || !server.IsCreated) return;
        var sense = AICombatSense.Cur;
        if (sense == null) return;
        var run = CbRun;
        EnsureUnguardedRangedCache(server, player, sense, now, run);
        if (run.UnguardedRangedAll.Count == 0) return;

        var P = CombatScriptParams.Default;
        float2 mePos = sense.Me.xz;
        AITileReader tr = null;

        Dictionary<string, AICandidate> byKey = null;
        if (cands != null)
        {
            byKey = new Dictionary<string, AICandidate>(cands.Count, StringComparer.Ordinal);
            for (int i = 0; i < cands.Count; i++)
                if (cands[i] != null && !string.IsNullOrEmpty(cands[i].key) && !byKey.ContainsKey(cands[i].key))
                    byKey[cands[i].key] = cands[i];
        }
        int2? TileOf(AICandidate c)
        {
            if (c == null) return null;
            if (c.hasTile) return c.tile;
            return candTile != null ? candTile(c) : null;
        }

        foreach (var r in rows)
        {
            if (r == null || (r.InHotZone && (Goal.kind != GoalKind.Follow || r.HotZoneSpotId < 0))) continue;
            if (r.Kind == "eat" || r.Kind == "away" || r.Kind == "retreat" || r.Kind == "stop_action" || r.Kind == "wait") continue;
            if (r.Kind == "explore" || r.Kind == "travel_turn") continue;
            if (r.Kind == "dig" && r is GatherRow gr && !gr.Progress) continue;
            if (r.Kind == "dig" && r is MoveRow && !(r is GatherRow) && !(r is MoveRunRow mr && mr.Dest)) continue;
            if (r.Kind == "continue")
            {
                string rk = f != null ? (f.RunningKey ?? "") : "";
                if (rk.StartsWith("away:", StringComparison.Ordinal)
                    || rk.StartsWith("eat:", StringComparison.Ordinal)
                    || rk.StartsWith("retreat:", StringComparison.Ordinal)
                    || rk.StartsWith("follow:", StringComparison.Ordinal))
                    continue;
                IReadOnlyList<int2> route = r is MoveRow cmv ? cmv.Route : null;
                if (runningDest.HasValue
                    && CheckUnguardedRangedPath(server, sense, run, mePos, new float2(runningDest.Value.x, runningDest.Value.y), route, P, ref tr, out string cwhy))
                {
                    r.InHotZone = true;
                    r.HotZoneWhy = cwhy;
                    r.HotZoneSpotId = -1;
                }
                continue;
            }
            if (byKey != null && byKey.TryGetValue(r.Key ?? "", out var cand))
            {
                var tile = TileOf(cand);
                if (!tile.HasValue) continue;
                IReadOnlyList<int2> route = r is MoveRow mv ? mv.Route : null;
                if (CheckUnguardedRangedPath(server, sense, run, mePos, new float2(tile.Value.x, tile.Value.y), route, P, ref tr, out string rwhy))
                {
                    r.InHotZone = true;
                    r.HotZoneWhy = rwhy;
                    r.HotZoneSpotId = -1;
                }
            }
        }
    }

    // Keep non-combat movement outside the same clearance used to end a projectile dodge.
    internal static float2 FilterNonCombatProjectileMove(World server, Entity player, float2 move, float now)
    {
        if (math.lengthsq(move) < 1e-6f || AICombatChoices.On || _inCombat) return move;
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.NonCombatProjHoldFrame != Time.frameCount) return move;
        if (run.NonCombatProjHoldProjs.Count == 0) return move;
        var sense = AICombatSense.Cur;
        if (sense == null) return move;
        var P = CombatScriptParams.Default;
        float walk = P.Walk * (sense.MySlow > 0f ? sense.MySlow : 1f);
        float body = sense.BodyRadius > 0f ? sense.BodyRadius : P.BodyRadiusFallback;
        if (!AICombatRange.LiveKeepsClear(new V2(sense.Me.x, sense.Me.z), new V2(move.x, move.y), walk, body,
            run.NonCombatProjHoldProjs, hitLagSec: sense.ProjHitLagSec, extraClearPad: AICombatRange.LiveHoldPad))
            return float2.zero;
        return move;
    }

    // Records ranged hitrec entries and a hit's damage in the active fight's per-enemy max and hit list.
    private static void RecordCombatHit(CombatScriptRun run, AICombatSense.Reads sense)
    {
        if (run == null || sense == null) return;
        bool actualHurt = sense.Drop > 0 || (sense.HurtNow && sense.Hp <= 0);
        if (run.St != null && actualHurt && sense.Measure.FrameRecHits.Count > 0)
        {
            for (int i = 0; i < sense.Measure.FrameRecHits.Count; i++)
            {
                var (foeId, recTick) = sense.Measure.FrameRecHits[i];
                for (int j = 0; j < sense.Foes.Count; j++)
                {
                    var f = sense.Foes[j];
                    if (f.E.Index != foeId) continue;
                    if (AICombatRange.IsRangedRecHit(CombatScriptSkill.Shooter(f), f.RecIsShot, f.Dist, f.Zone, f.Phase))
                    {
                        run.St.QueueRangeRecHit(foeId, recTick, sense.Now, sense.Me.x, sense.Me.z);
                        sense.Trail.Keep(foeId, recTick, sense.Trail.At(sense.Now, sense.Me.x, sense.Me.z, foeId, AICombatSense.ShotOf(sense, f)));
                    }
                    break;
                }
            }
        }
        if (sense.Measure.LastHitFoe < 0 || sense.Drop <= 0) return;
        run.SeenBy.TryGetValue(sense.Measure.LastHitFoe, out int sv);
        if (sense.Drop > sv) run.SeenBy[sense.Measure.LastHitFoe] = sense.Drop;
        if (run.HitValues.Count < 32) run.HitValues.Add(sense.Drop);
    }

    // Observes the fatal hit frame once before down handling closes the active combat skill.
    private static void CombatScriptOnDown(World server, Entity player, float now)
    {
        try
        {
            bool hasRun = _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) && run.St != null;
            bool active = AICombatChoices.On
                || (hasRun && run.St.InCharge)
                || (AIBody.Current is CombatScriptSkill cur && cur.Status == SkillStatus.Running);
            if (!active) return;
            if (!hasRun) run = CbRun;
            bool envDamage = CombatScriptSuppressesHurt(now)
                || AIVitals.HasActiveDotCondition(server, player)
                || HasDamageFloorNear(server, AIBody.TileOf(AIBody.Pos(server, player)));
            var sense = AICombatSense.Frame(server, player, now, suppressDropHeuristic: envDamage);
            if (run.St != null && sense != null) run.St.UpdateMaxFromTake(sense.Me.x, sense.Me.z);
            run.ActiveFleeStatus = default;
            RecordCombatHit(run, sense);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError("combat script: fatal frame sense failed", e);
        }
    }

    // Returns true when the combat script holds control and the brain tick ends here.
    private static bool CombatScriptTick(World server, Entity player, float now)
    {
        using var prof = AIFrameProf.D("brain", "combat");
        CombatScriptRun run = null;
        try
        {
            run = CbRun;
            return CombatScriptStep(server, player, now, run);
        }
        catch (Exception e)
        {
            // Hook exceptions count toward the emergency stop limit.
            AIPlayerSpikeMod.LogError("combat script: hook failed (emergency back-off)", e);
            try
            {
                if (run != null && run.St != null && AICombatChoices.On)
                {
                    var P = CombatScriptParams.Default;
                    run.St.BeginFight(AICombatChoices.N, now);
                    run.St.Exceptions++;
                    run.St.AttackSkillCleanSince = -1f;
                    run.EmergencyWhy = "갈고리 오류: " + e.GetType().Name;
                    if (run.St.Exceptions < P.MaxEmergencyStops)
                        run.St.EmergencyCooldownUntil = now + P.EmergencyCooldownSeconds;
                    else
                    {
                        run.St.EmergencyStopped = true;
                        run.St.HadEmergencyStop = true;
                        run.St.EmergencyStopWhy = run.EmergencyWhy;
                        run.St.EmergencyCooldownUntil = -1f;
                        run.St.InCharge = false;
                        CombatScriptReportEmergency(server, player, run.St, run.EmergencyWhy);
                    }
                    CombatScriptEnsureEmergencyBack(server, player, now, run);
                    return true;
                }
            }
            catch { }
            return AICombatChoices.On;
        }
    }

    // S/AIApproachRules.cs Frame, every frame before the hook: a threat it finds starts the combat mode here (as the light keep)
    private static void CombatScriptEarlyEntry(World server, Entity player, AICombatSense.Reads sense, float now)
    {
        try { AIApproachRules.Frame(server, player, sense, now, Settings().combatRange, why => { _inCombat = AICombatChoices.Observe(server, true, now, why); if (_sd) _sdLastThreat = now; return AICombatChoices.On; }); }
        catch (Exception e) { if (now - _earlyErrAt >= 30f) { _earlyErrAt = now; AIPlayerSpikeMod.LogError("combat script: the approach rules failed (the usual watch goes on; this line at most every 30 s)", e); } }
    }
    private static float _earlyErrAt = -99f;

    private static bool CombatScriptStep(World server, Entity player, float now, CombatScriptRun run)
    {
        var st = run.St;
        var P = CombatScriptParams.Default;
        if (run.LastDowns >= 0 && AIVitals.Downs != run.LastDowns)
        {
            run.RecoveryWait = false;
            AIWayLayer.Memory.SetRecoveryWait(false);
            run.RecoveryFleeRepeats.Clear();
            run.NonCombatHazard.Reset();
            run.NonCombatLiveTail.Clear();
            run.RespawnGraceUntil = now + P.RespawnGraceSeconds;
            run.RespawnEvacuateDone = false;
            run.RespawnBoxedCheckAt = -99f;
            AIWayLayer.Memory.SetRespawnGraceUntil(run.RespawnGraceUntil);
            AICombatBossRead.OnPlayerDowned();
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT respawn-grace start={P.RespawnGraceSeconds:F0}s downs={AIVitals.Downs}");
        }
        run.LastDowns = AIVitals.Downs;
        var sense = AICombatSense.Frame(server, player, now);   // every frame: the reads and the measure lines
        if (!_wasDown && sense != null)
        {
            if (now < run.BossRetreatDisengageUntil) CombatScriptTickBossRetreatDisengageEarlyClear(run, sense, now);
            AITravel.NoteVisited(AIBody.TileOf(sense.Me));
            AICombatBossRead.TickExplicitRetreats(server, player, sense.Me, now);
            if (!AICombatChoices.On || run.OpenFight != AICombatChoices.N || (!st.BossAllowed && !st.BossFlee))
                AICombatBossRead.NoteAgentWalkTile(server, player, sense.Me, now);
        }
        if (now < run.RespawnGraceUntil && !run.RespawnEvacuateDone && !_wasDown && sense != null && CombatScriptRespawnEvacuate(server, player, sense, run, now))
            return true;
        CombatScriptCheckNonCombatRecovery(server, player, sense, run, now);
        if (AIPlanner.Precision?.Active != null)
            AIPrecisionTacticClient.Current.Slip = CanSuppressNonCombatThreatForSlipPast(server, player, sense, now);
        CombatScriptEarlyEntry(server, player, sense, now);   // the approach rules: the entry at once, the walk past, the pre-strike
        if (!AICombatChoices.On && !_wasDown)
            AICombatBossRead.TickOutOfCombatBossState(server, player, now);
        if (!AICombatChoices.On && sense != null)
        {
            foreach (var bf in sense.Foes)
            {
                if (!AICombatBoss.IsSupported((int)bf.Id)) continue;
                float bfDist = AICombatBossRead.EffectiveBossDist(server.EntityManager, bf.E, bf.Id, sense.Me, bf.Pos, bf.Dist);
                if (bfDist > AICombatBoss.BossSenseRange) continue;
                if (!AICombatBossRead.IsBossAllowed(server, bf.E, bf.Id, bf.Pos, out _, out _, out var bfAllowSource)) continue;
                CombatScriptNoteBossAllowSource(bf.E.Index, bfAllowSource);
                bool bossHitNow = AICombatBossRead.BossHitMeRecently(bf.E, now);
                if (!AICombatBossRead.CanEnterBossProactive(server, player, bf.E, bf.Id, bf.Pos, bfDist, bf.DirectTargetsMe, bossHitNow)) continue;
                AIEdge.ObserveThreat(server, player, bf.E, bf.Id, bf.Pos, bfDist, AICombatBoss.BossSenseRange);
                _inCombat = AICombatChoices.Observe(server, true, now, "boss-allowed");
                if (_sd) _sdLastThreat = now;
                break;
            }
        }
        if (AICombatSwitch.Measure && AICombatSwitch.Plan.Mode == CombatMeasurePlan.Ground && !AICombatChoices.On) CombatScriptGroundProbe(server, player, now, run, sense);
        // a new fight: the measure's summary and the cost lines are of this fight only (구현 검수 A2 · A5)
        bool newFight = AICombatChoices.On && st.FightN != AICombatChoices.N;
        if (newFight && run.OpenFight >= 0 && run.OpenFight != AICombatChoices.N)
        {
            sense.DotSeen = 0;
            if (AIBody.Current is CombatScriptSkill openSkill)
            {
                try { openSkill.FlushShotsNow(server, now); } catch { }
                try { openSkill.FlushRangeNow(now); } catch { }
            }
            if (run.Ep.FlightOn && run.Ep.FightN == run.OpenFight) CombatScriptFlightOver(run, AICombatFlee.FlightEndFor(st.Downed ? CombatReleaseWhy.Down : CombatReleaseWhy.Escaped), "새 전투 시작", now, "hook newFight");
            CombatScriptRound(run, st, sense, now, st.Downed ? "Down" : (run.OpenStarts == 0 ? "notTaken" : "fightEnded"));
            CombatScriptLogGapEnd(run, run.OpenFight, now);
            run.OpenFight = -1;
        }
        if (newFight) { AICombatSense.NewStretch(sense, now); st.BeginFight(AICombatChoices.N, now); run.ActiveFleeStatus = default; run.NonCombatRangedClearRetryAt = -99f; run.NonCombatContHazardRetryAt = -99f; run.NonCombatContHazardRepeats = 0; run.NonCombatContHazardLastAt = -99f; run.NonCombatContHazardLastTile = default; run.WaitSaid = false; run.Threats.Clear(); run.ThreatIds.Clear(); run.ThreatBoss = false; run.HeavyBy.Clear(); run.EventsPending.Clear(); run.Held = Entity.Null; run.FightAt = now; run.RoundSaid = false; run.GapStartLogged = false; run.GapEndLogged = false; run.GapActiveSkill = "-"; run.HitValues.Clear(); run.Hands.Clear(); run.Downs0 = AIVitals.Downs; run.SeenBy.Clear(); run.MineFoes.Clear(); run.BaseIdleFoes.Clear(); run.LeaveEatSaid = false; run.LeaveLight = ""; run.RestartBurstTimes.Clear(); run.RestartBurstStrikes = 0; run.BurstCooldownUntil = -1f; run.BurstStopped = false; run.EmergencyWhy = ""; run.BossAttemptId = ObjectID.None; run.BossAttemptArena = default; run.BossAttemptEntity = Entity.Null; run.HasBossAttempt = false; }
        if (AICombatChoices.On && sense != null)
        {
            var activeNonBoss = new List<CombatEntityKey>(sense.Foes.Count);
            for (int bi = 0; bi < sense.Foes.Count; bi++)
            {
                var bf = sense.Foes[bi];
                if (bf == null || bf.Hp <= 0 || AIApproachRules.IsStuckPassed(bf.E, now)) continue;
                bool isBoss = (bf.Kind != null && bf.Kind.Boss) || CombatScriptIsBossEntity(server.EntityManager, run, sense, bf.E);
                var bkey = EntityKey(bf.E);
                bool inBase = !isBoss && AIWayLayer.Memory.InBase(bf.Pos.x, bf.Pos.z);
                bool aggroOn = CombatScriptFoeAggroActive(bf, st, bkey, now, P);
                bool activeThreat = aggroOn
                    || (inBase && (bf.E == run.Held || run.MineFoes.Contains(bf.E) || run.Threats.Contains(bf.E) || st.IsBaseFoe(bkey)));
                if (!activeThreat) continue;
                st.NoteBaseFoe(bkey, inBase, isBoss);
                if (!isBoss) activeNonBoss.Add(bkey);
            }
            st.SyncActiveBaseFight(activeNonBoss);
            if (st.BaseFight) CombatScriptCancelBaseFlightIfNeeded(run, sense, now, "step");
        }
        if (AICombatChoices.On) RecordCombatHit(run, sense);
        // P1a (3.5.1-3): the light leave check of a fight the script does not hold (held / released; not "not yet"), every 0.25 s —
        // the sense's reads only (no way-to-me reading): the hook takes the fight to run away at its next heavy observation
        bool leaveNow = false;
        if (!st.BaseFight)
        if (AICombatScript.LeaveCheckDue(st, AICombatChoices.On && !newFight, AICombatChoices.N, now, P))
        {
            st.LeaveCheckAt = now;
            var lm = new List<AICombatSense.Foe>();
            foreach (var f in sense.Foes) if (f.TargetsMe && f.Kind != null) lm.Add(f);
            if (lm.Count > 0)
            {
                var lc = AICombatRules.LeaveCheck(server, player, sense, lm, ix => run.SeenBy.TryGetValue(ix, out int v) ? v : 0, now);
                leaveNow = lc.Leave;
                if (leaveNow) run.LeaveLight = lc.Text();
            }
        }
        if (AICombatChoices.On)
        {
            try
            {
                var emH = server.EntityManager;
                var hand = emH.HasComponent<EquippedObjectCD>(player) ? emH.GetComponentData<EquippedObjectCD>(player).containedObject.objectID : ObjectID.None;
                if (run.Hands.Count < 8 && !run.Hands.Contains(hand)) run.Hands.Add(hand);
                if (sense.Gone.Count > 0 && sense.Event.Contains("gone"))
                    foreach (var ge in sense.Gone)
                        if (AITargetEnd.How(emH, ge, 0, out _) == SkillEnd.Killed) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT killed fight=#{AICombatChoices.N} e={ge.Index} {(run.FightAt >= 0f ? (now - run.FightAt).ToString("F2") : "-")}s after the fight was first seen (this line's time is the kill's)");
            }
            catch { }
        }
        bool holding = !newFight && st.InCharge;
        // the held enemy: its health while it is read; seen killed when it is gone from the sense
        if (holding && run.Held != Entity.Null)
        {
            if (sense.By.TryGetValue(run.Held, out var hf)) run.HeldHp = hf.Hp;
            else if (st.KilledAt < 0f || st.EngageKilledAt < 0f) { try { if (AITargetEnd.How(server.EntityManager, run.Held, run.HeldHp, out _) == SkillEnd.Killed) { if (st.KilledAt < 0f) st.KilledAt = now; if (st.EngageKilledAt < 0f) st.EngageKilledAt = now; } } catch { } }
        }
        // While guarding a mate, targetsMe transitions must trigger heavy observation immediately; in non-guard fights, a newly targeting foe also triggers immediately.
        bool newTargetsMe = false;
        if (holding && !st.GuardOnly && sense.Event.Contains("targetsMe"))
        {
            for (int fi = 0; fi < sense.Foes.Count; fi++)
            {
                var sf = sense.Foes[fi];
                if (sf.TargetsMe && sf.E != run.Held && !run.MineFoes.Contains(sf.E))
                {
                    newTargetsMe = true;
                    break;
                }
            }
        }
        bool anyEvent = false, targetFlip = false;
        if (sense.Event != "" && AICombatChoices.On)
            foreach (var ev in sense.Event.Split('+'))
            {
                string name = ev.StartsWith("new:", StringComparison.Ordinal) ? "new" : ev;
                if (holding && !st.GuardOnly && (name == "targetsMeOff" || (name == "targetsMe" && !newTargetsMe))) continue;
                anyEvent = true;
                if (name == "new" || name == "targetsMe" || name == "targetsMeOff") targetFlip = true;   // review-2cp 상-1
                if (run.EventsPending.Count < 16 && !run.EventsPending.Contains(name)) run.EventsPending.Add(name);
            }
        // a threat of the last heavy observation that was in the sense is gone from it this frame (it died): looked at now
        bool urgent = newTargetsMe;
        if (!urgent && sense.Event.Contains("gone")) foreach (var e in sense.Gone) if (run.Threats.Contains(e)) { urgent = true; break; }
        if (!urgent && AICombatChoices.On && !newFight && st.BossFlee && !st.FleePriorSurvival && sense != null)
        {
            foreach (var bf in sense.Foes)
            {
                if (!AICombatBoss.IsSupported((int)bf.Id)) continue;
                float bfDist = AICombatBossRead.EffectiveBossDist(server.EntityManager, bf.E, bf.Id, sense.Me, bf.Pos, bf.Dist);
                if (bfDist > AICombatBoss.BossSenseRange) continue;
                if (!AICombatBossRead.IsBossAllowed(server, bf.E, bf.Id, bf.Pos)) continue;
                bool bossHitNow = AICombatBossRead.BossHitMeRecently(bf.E, now);
                if (!AICombatBossRead.CanEnterBossProactive(server, player, bf.E, bf.Id, bf.Pos, bfDist, bf.DirectTargetsMe, bossHitNow)) continue;
                urgent = true;
                anyEvent = true;
                break;
            }
        }
        if (run.BurstCooldownUntil >= 0f && now >= run.BurstCooldownUntil) run.BurstCooldownUntil = -1f;
        bool burstHold = run.BurstStopped || (run.BurstCooldownUntil >= 0f && now < run.BurstCooldownUntil);
        bool mine = AIBody.Current is CombatScriptSkill && AIBody.Current.Status == SkillStatus.Running;
        bool wasCharge = !newFight && st.InCharge;
        bool hurtRecent = !CombatScriptSuppressesHurt(now)
            && (sense.HurtNow || (sense.LastHurtAt >= 0f && now - sense.LastHurtAt <= AIBaseGuard.HurtSeconds) || AIVitals.HurtRecently(AIBaseGuard.HurtSeconds, now));
        float retreatAt = run.Ep.FlightOn ? run.Ep.FlightAt : st.BossFleeStartAt;
        bool keepBossRetreat = wasCharge && st.IsFleeingNow && retreatAt >= 0f && now - retreatAt < P.FleeMaxSeconds
            && CombatScriptBossRetreatDanger(server, sense, st);
        var i = new CombatHookIn
        {
            Supported = true, FightOn = AICombatChoices.On, FightN = AICombatChoices.N,
            Held = AITestControl.Held, Locked = AIDetonate.Locked, Down = false,
            SkillMine = mine, TailRunning = AIBody.TailRunning, Now = now,
            Urgent = urgent, NoFoe = sense.Foes.Count == 0, TargetFlip = targetFlip, Event = anyEvent, Candidate = CombatScriptCandidate(server, player, sense, run, now, P), LightThreat = CombatScriptLightThreat(sense, run, now, P, player) || keepBossRetreat,
            LeaveNow = leaveNow, Dodging = st.InCharge && st.Dodging && !newFight,   // P2 (3.5.3 I9a)
            HurtNow = hurtRecent, NoThreatCooling = now < run.NoThreatCooldownUntil, BurstStopped = burstHold,
        };
        bool wasReleased = st.Released && st.FightN == AICombatChoices.N, wasHeld = st.SafetyHeld && st.FightN == AICombatChoices.N;
        bool wasBossAllowed = !newFight && st.BossAllowed;
        var o = AICombatScript.Hook(i, st, P,
            taking => CombatScriptObserve(server, player, now, run, taking, keepBossRetreat),
            () => { _inCombat = AICombatChoices.Observe(server, true, now, "script"); if (_sd) _sdLastThreat = now; return AICombatChoices.On; },   // the light keep: no way-to-me reading; the no-goal self-defence episode is held with the fight
            () => CombatScriptTailDanger(sense, run));
        if (o.CancelBossFleeToAssist)
        {
            if (run.Ep.FlightOn)
                CombatScriptFlightEndAt(run, CombatFlightEnd.FoughtOn, "리더 보스 사냥 가세로 도주 종료", now, sense.Me.x, sense.Me.z, "hook bossAssist");
            if (run.Ep.FlightKind == CombatFleeCause.Boss)
                run.Ep.Fled = false;
            if (AIBody.Current is CombatScriptSkill activeCombat && activeCombat.Status == SkillStatus.Running)
                activeCombat.ResetFlightStateForAssist();
        }
        if ((wasBossAllowed && !st.BossAllowed) || o.BossAssistEnded)
        {
            var emDrop = server.EntityManager;
            if (run.Held != Entity.Null && CombatScriptIsBossEntity(emDrop, run, sense, run.Held))
            {
                Entity prevBoss = run.Held;
                run.Held = Entity.Null;
                run.HeldHp = 0;
                if (!st.BossFlee) st.HeldId = -1;
                if (!keepBossRetreat && !st.BossFlee && !st.FleeOrder && !st.FleeRetry)
                {
                    run.Threats.Remove(prevBoss);
                    bool hasNonBossThreat = false;
                    foreach (var te in run.Threats)
                    {
                        if (!CombatScriptIsBossEntity(emDrop, run, sense, te)) { hasNonBossThreat = true; break; }
                    }
                    if (!hasNonBossThreat && AICombatChoices.On)
                    {
                        AICombatChoices.End("보스 교전 허용 해제");
                        SyncCombatModeOff();
                    }
                }
            }
        }
        if (o.Observed)
        {
            // what brought this heavy observation: the events waiting, else the clock ("timer": once a second, or every 0.2 s while no threat is left) or the fight's first look
            if (run.EventsPending.Count == 0) run.EventsPending.Add(st.Heavies <= 1 ? "first" : "timer");
            foreach (var name in run.EventsPending) { run.HeavyBy.TryGetValue(name, out int c); run.HeavyBy[name] = c + 1; }
            run.EventsPending.Clear();
        }
        // a fight the script's skill never ran in (watched, passed, waited to its end): its measure summary at its end
        if (!AICombatChoices.On && run.OpenFight >= 0)
        {
            sense.DotSeen = 0;   // 1378e7fe 검수 7 S19: the burn seen belongs to this fight — cleared at its end
            if (AIBody.Current is CombatScriptSkill openSkill)
            {
                try { openSkill.FlushShotsNow(server, now); } catch { }
                try { openSkill.FlushRangeNow(now); } catch { }
            }
            // 실기 뒤 고침 D: the mode ended while the body was running away — its flight ends here (Escaped, as the event's Why
            // will be: AICombatFlee.EndEvent / SweepDue), BEFORE the round line reads escaped=
            if (run.Ep.FlightOn && run.Ep.FightN == run.OpenFight) CombatScriptFlightOver(run, AICombatFlee.FlightEndFor(CombatReleaseWhy.Escaped), "전투 모드 끝", now, "hook fightEnded");
            CombatScriptRound(run, st, sense, now, run.OpenStarts == 0 ? "notTaken" : "fightEnded");
            if (run.OpenStarts == 0)
            {
                AICombatSense.SummaryLine(sense, $"fight #{run.OpenFight} not taken"); AICombatSense.CostLine(sense, now, "fight end");
                if (st.Heavies > 0) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT notaken fight=#{run.OpenFight} observations: heavy={st.Heavies} by [{CombatScriptHeavyBy(run)}]{(st.Waiting ? $" — waited to the end: {st.WaitWhy}" : st.Released ? $" — {st.ReleaseWhy}" : st.SafetyHeld ? $" — held to the end (the safety valve; holds {st.SafetyHolds}): {st.HeldWhy}" : "")}");
            }
            CombatScriptLogGapEnd(run, run.OpenFight, now);
            run.OpenFight = -1;
        }
        if (AICombatChoices.On) { run.OpenFight = AICombatChoices.N; run.OpenStarts = st.FightN == AICombatChoices.N ? st.Starts : 0; }
        if (o.Waiting && !run.WaitSaid)
        {
            run.WaitSaid = true;
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wait fight=#{st.FightN} why='{st.WaitWhy}' threats={run.Threats.Count} [{string.Join(", ", run.Names)}] — not taken yet; looked at again when the sense reports an event (an enemy comes or goes, one turns to this character, a hit)");
        }
        if (o.HeldNow)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT safetyheld fight=#{st.FightN} why='{st.HeldWhy}' cat={AICombatHandoff.Word(st.HeldCategory)} threats={run.Threats.Count} [{string.Join(", ", run.Names)}] holds={st.SafetyHolds} — {(wasCharge ? "let go" : "not taken")} while the safety valve says no; looked at again at the sense's events and taken again when the valve passes (design-2c 8.3: retake)");
        if (o.Start && o.Retake)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT retake fight=#{st.FightN} why='the valve passes again ({AICombatHandoff.Word(st.Category)}); held for: {st.HeldWhy}' heldFor={(st.HeldAt >= 0f ? (now - st.HeldAt).ToString("F1") : "-")}s retakes={st.Retakes} threats={run.Threats.Count} [{string.Join(", ", run.Names)}]");
        if (o.Start && o.Answered)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT answer fight=#{st.FightN} branch=cannotflee answer={st.PassAnswer} leave='{run.LastPassWhy}' cat={AICombatHandoff.Word(st.Category)} — taken");
        if (o.ReleasedNow)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT {(wasCharge ? "release" : "pass")} fight=#{st.FightN} why='{st.ReleaseWhy}' threats={run.Threats.Count} [{string.Join(", ", run.Names)}]");
        if (o.Unreleased && !o.Start)
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT leave-held fight=#{st.FightN} src=released light=[{(run.LeaveLight == "" ? "-" : run.LeaveLight)}] — the release is lifted and the fight observed (R2-I1); not taken at this observation{(o.Observed ? (o.HeldNow ? " (held by the safety valve)" : o.Waiting ? " (nobody targets this character now)" : o.ReleasedNow ? " (released again: " + st.ReleaseWhy + ")" : "") : "")}");
        if (o.Start && st.BossAllowed && st.BossAllowedId >= 0 && run.AssistEndSuppressBossId == st.BossAllowedId)
        {
            run.AssistEndSuppressBossId = -1;
            run.AssistEndSuppressUntil = -1f;
        }
        if (o.LeaveTake)
        {
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT leave-held fight=#{st.FightN} src={(wasReleased ? "released" : wasHeld ? "held" : "escaped")} {run.LastPassWhy} → take body={(st.FleeOrder ? "flee" : st.FleeRetry ? "fleeRetry" : st.HoldNoStrike ? "hold" : "fightOn")} cat={AICombatHandoff.Word(st.Category)}{(st.RetreatToEnd ? " retreatToEnd=1" : "")} light=[{(run.LeaveLight == "" || !wasHeld && !wasReleased ? "-" : run.LeaveLight)}]"); run.LeaveLight = "";   // ace247e3 결함 3: the light check's values only for the take it brought (an escape / a boss: -)
            if (st.BossFlee)
            {
                string bn = run.BossName ?? "?";
                int bossKey = run.BossId >= 0 ? run.BossId : st.HeldId;
                bool suppressedBySt = st.ConsumeAssistEndFleeSuppression(bossKey);
                bool suppressedByRun = AICombatScript.TryConsumeAssistEndRunSuppression(ref run.AssistEndSuppressBossId, ref run.AssistEndSuppressUntil, bossKey, now);
                bool assistEndedAlly = o.BossAssistEnded && WasLastAllowAllyHunt(run, bossKey);
                if (assistEndedAlly || suppressedBySt || suppressedByRun)
                {
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT boss assist end fight=#{st.FightN} e={st.HeldId} {bn} — leader hunt ended (suppressed solo boss-flee report)");
                }
                else
                {
                    bool report = AICombatScript.BossReportDue(run.BossReportAt.TryGetValue(bossKey, out float ra) ? ra : -999f, now, CombatScriptParams.Default);
                    if (report)
                    {
                        run.BossReportAt[bossKey] = now;
                        try { AIPlanner.AddEventRecord(EventRecord.CombatBossFled(bn), force: false); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the boss report failed", e); }
                    }
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT bossflee fight=#{st.FightN} e={st.HeldId} {bn} — {(report ? $"reported upward: '보스 {bn}: 맞서지 않고 물러남' why=boss-flee" : "reported already (within " + CombatScriptParams.Default.BossReportSeconds.ToString("F0") + "s): not again")}");
                }
            }
        }
        if (o.CloseModeNoThreat && !keepBossRetreat)
        {
            run.NoThreatSuppressUntil = now + AIBaseGuard.HurtSeconds;
            string closeWhy = i.NoThreatCooling ? "무위협 피격 쿨다운 중 — 비전투 복귀" : "위협 없음 — 즉시 비전투 복귀";
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT close-no-threat fight=#{st.FightN} cooling={(i.NoThreatCooling ? 1 : 0)} why='{closeWhy}'");
            if (S.Preparation != null) CancelPreparation(closeWhy);
            if (!_issuePending) { _needCall = false; _needReason = ""; S._needEmergency = false; }
            if (_sd)
                SelfDefenceEnd(server, player, now, "위협 없음", "위협 없음 — 즉시 비전투 복귀", "위협 없음");
            else
                AICombatChoices.End(closeWhy);
            SyncCombatModeOff();
            if (st.EscapedByBossRetreat) AIGoals.CheckSoon();
        }
        if (o.EmergencyBack)
        {
            if (st.EmergencyStopped && !st.EmergencyReported) CombatScriptReportEmergency(server, player, st, run.EmergencyWhy);
            CombatScriptEnsureEmergencyBack(server, player, now, run);
        }
        if (o.Start) CombatScriptStart(server, player, now, run, o.StartWhy, sense);
        // 2a-2 (design 9.6-7): an end that no Cleanup of ours reports — the hook's own release (the restart limit), a fight over
        // after the skill was cleared without its Cleanup (AIBody.Reset) — sends the one Released here
        if (run.Ep.Open)
        {
            bool runningNow = AIBody.Current is CombatScriptSkill && AIBody.Current.Status == SkillStatus.Running;
            if (AICombatFlee.SweepDue(true, runningNow, AICombatChoices.On, run.Ep.FightN == AICombatChoices.N, (st.Released || st.SafetyHeld && !st.InCharge) && st.FightN == run.Ep.FightN, run.Ep.Escaped, run.Ep.Fleeing, CombatScriptAllKilled(run, st), out var swhy))
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT handback fight=#{run.Ep.FightN}: by the hook (no skill end of ours reported it: {swhy})");   // 고침 D: every hand-back has its line
                CombatScriptReleased(run, swhy, "hook");
            }
        }
        if (!o.Handled)
        {
            // design 5.2-4: the fight ended (not a release) while our skill still runs — it ends itself in this frame's body tick.
            // Leave one frame for the skill to end before ordinary work resumes.
            if (mine && wasCharge && !AICombatChoices.On && !st.Released)
            {
                S._needEmergency = false;
                return true;
            }
            // The outer loop checks hazards when ordinary work resumes.
            if (AICombatScript.QuietAfterFight(st, AICombatChoices.On, now, P))
            {
                if (AICombatScript.QuietEatDue(st, now, run.QuietEatFor, P)) { run.QuietEatFor = st.EscapedAt; CombatScriptQuietEat(server, player, now, st); }
                if (TryFinishEscapeQuiet(run, now, P)) return false;
                if (NonCombatHazardTick(server, player, now)) return true;
                if (Math.Abs(run.QuietSaidFor - st.EscapedAt) > 1e-4f) { run.QuietSaidFor = st.EscapedAt; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT quiet fight=#{st.FightN} the fight is over {now - st.EscapedAt:F1}s after an escape: waiting for the meal until at most {P.EscapeQuietSeconds:F0}s after escape"); }
                return true;
            }
            return false;
        }
        // what the brain tick does below for a fight, and the step scripts' frame hooks, do not run while the script is in charge.
        // design 5.2-7 / 5.3: the gather and craft scripts' time away (and the gather script's place of the fight) come from
        // Taken / Released, which they register on themselves (gatherreg · combatreg 2026-11-14) — no per-frame call from here.
        // A health flight allows one quiet eat per escape.
        if (!o.Start && AICombatScript.QuietEatDue(st, now, run.QuietEatFor, P)) { run.QuietEatFor = st.EscapedAt; CombatScriptQuietEat(server, player, now, st); }
        TryFinishEscapeQuiet(run, now, P);
        if (st.InCharge) NpWatchObserveCombat(now);
        CombatTrack(now, _inCombat, "적이 범위 밖");
        run.Ep.Note(now, sense.Me.x, sense.Me.z);   // Released's At / X / Y: the last frame held (the gather script's FightAt / X / Y, design 9.6-8)
        return true;
    }

    private static bool TryFinishEscapeQuiet(CombatScriptRun run, float now, CombatScriptParams P)
    {
        var st = run.St;
        if (st.InCharge) return false;
        bool quietEatChecked = Math.Abs(run.QuietEatFor - st.EscapedAt) <= 1e-4f;
        bool eatRunning = AIBody.Current is EatSkill && AIBody.Current.Status == SkillStatus.Running;
        if (!AICombatScript.ShouldFinishEscapeQuiet(st, now, quietEatChecked, eatRunning, P)) return false;
        st.FinishEscapeQuiet();
        return true;
    }

    // Drops stale execution and call reasons originated by this combat script skill on hand-back or down.
    private static void CombatScriptDropWalkObservations(CombatScriptSkill s, CombatScriptState st)
    {
        bool reason = !string.IsNullOrEmpty(s.Name) && S.ExecutionSkillName == s.Name;
        bool need = !string.IsNullOrEmpty(s.Name) && S._needSkillName == s.Name;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT handback fight=#{st.FightN}: {(!reason && !need ? "no walk observation of this skill to drop" : $"the walk's observations of this skill are dropped (execution reason {(reason ? "'" + S.ExecutionReason + "'" : "-")}, call reason {(need ? 1 : 0)})")}");
        if (reason) { S.ExecutionReason = ""; S.ExecutionSkillName = ""; ClearUpperExecutionMirror(); S.AskedExecutionRevision = S.ExecutionRevision; }
        if (need) _needReason = "전투 스크립트가 싸움을 되돌려줌";
    }

    // ---- 2a-2: the events (design 5.3; Core/AICombatEvents.cs). A handler's exception is swallowed; one line per event.
    // Every foe seen dead: the combat mode's own end says so (AICombatChoices.Observe). One enemy's death (st.KilledAt) is for the round line only.
    private static bool CombatScriptAllKilled(CombatScriptRun run, CombatScriptState st)
        => run.Ep.TakenAt >= 0f && AICombatChoices.AllKilledAt >= run.Ep.TakenAt;
    private static void CombatScriptTaken(CombatScriptRun run, CombatScriptState st, float now, float x, float y, string cutKey)
    {
        // 검수 S1: a stretch of an earlier fight still open (its skill ended as the hook's own restart at this takeover) is
        // released first, so the new fight gets its own Taken and, later, its own Released
        if (run.Ep.StaleFor(st.FightN)) CombatScriptReleased(run, AICombatFlee.StaleWhy(run.Ep.Escaped, run.Ep.Fleeing, run.Ep.TakenAt >= 0f && AICombatChoices.AllKilledAt >= run.Ep.TakenAt), "new fight");
        if (!run.Ep.Take(st.FightN, st.HeldId, now, x, y, keepPriorEscape: st.NoThreatOnly)) return;
        var ev = new CombatTaken { Member = AIAgent.Cur.Id ?? "", At = now, CutKey = cutKey ?? "", X = x, Y = y };
        int bad = 0; string err = "";
        try { bad = AICombatEvents.RaiseTaken(ev, out err); } catch (Exception e) { bad = 1; err = e.GetType().Name; }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT event taken fight=#{st.FightN} e={st.HeldId} at={now:F2} ({x:F1},{y:F1}) cut={(ev.CutKey == "" ? "-" : ev.CutKey)}{(bad > 0 ? $" — {bad} handler(s) threw (swallowed): {err}" : "")}");
    }
    // the ONE place a Released is sent: at most once per Taken (CombatEpisode)
    private static void CombatScriptReleased(CombatScriptRun run, CombatReleaseWhy why, string where)
    {
        // 고침 D: a flight still on ends with the same value as this event's Why (one `flee end` line; usually written earlier)
        if (run.Ep.Open && run.Ep.FlightOn) CombatScriptFlightOver(run, AICombatFlee.FlightEndFor(why), "풀림 " + why, run.Ep.LastAt, "release " + where);
        if (!run.Ep.Release(AIAgent.Cur.Id ?? "", why, out var ev)) return;
        if (why == CombatReleaseWhy.Escaped) { run.LastEscFoe = run.Ep.FoeId; run.LastEscAt = ev.At; }
        int bad = 0; string err = "";
        try { bad = AICombatEvents.RaiseReleased(ev, out err); } catch (Exception e) { bad = 1; err = e.GetType().Name; }
        if (ev.Fled && ev.FlightKind == CombatFleeCause.Unwinnable && ev.Why != CombatReleaseWhy.Down)
        {
            string foeKey = string.IsNullOrEmpty(ev.FlightFoe) ? "?" : ev.FlightFoe;
            float lastAt = run.UnwinnableReportAt.TryGetValue(foeKey, out float prevAt) ? prevAt : -999f;
            float deferSec = FightSpotParams.Default.DeferSeconds;
            bool reportDue = lastAt < -900f || ev.At - lastAt >= deferSec;
            string status;
            if (!reportDue)
            {
                status = $"suppressed (within {deferSec:F0}s)";
            }
            else
            {
                long added = 0; bool failed = false;
                bool recorded = AIWayLayer.Memory.TryFindFledSpotNear(ev.FlightX, ev.FlightY, out float sx, out float sy);
                bool unwInBase = AIWayLayer.Memory.InBase(sx, sy);
                AIGoalCountSources.Current(out var server, out var player);
                bool hasDest = MoveDest(server, player, out int2 dest, out _);
                var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, Goal.kind, DestApproachOn);
                bool unwAvoided = recorded && !unwInBase && AIWayLayer.Memory.IsSpotAvoidedNow(sx, sy, Goal.kind, DestApproachOn,
                    policy.hasAllyPos || hasDest, policy.hasAllyPos ? policy.allyX : dest.x,
                    policy.hasAllyPos ? policy.allyY : dest.y, policy.followCloseIgnore);
                try { added = AIPlanner.AddEventRecord(EventRecord.CombatUnwinnableFled(foeKey, (int)Math.Round(sx), (int)Math.Round(sy), inBase: unwInBase, noAvoid: !unwAvoided), force: false); }
                catch (Exception e) { failed = true; AIPlayerSpikeMod.LogError("combat script: unwinnable flee report failed", e); }
                if (added > 0)
                {
                    if (run.UnwinnableReportAt.Count > 64) run.UnwinnableReportAt.Clear();
                    run.UnwinnableReportAt[foeKey] = ev.At;
                    status = !unwAvoided ? "reported upward (no avoidance)" : $"reported upward ({deferSec:F0}s avoid)";
                }
                else
                {
                    status = failed ? "report failed" : "not queued (planner inactive)";
                }
            }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT unwinnable-flee fight=#{run.Ep.FightN} foe={foeKey} at=({ev.FlightX:F0},{ev.FlightY:F0}) — {status}");
        }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT event released fight=#{run.Ep.FightN} e={run.Ep.FoeId} why={why} at={ev.At:F2} ({ev.X:F1},{ev.Y:F1}) moved={ev.Moved:F1} fled={(ev.Fled ? 1 : 0)} from={where}{(bad > 0 ? $" — {bad} handler(s) threw (swallowed): {err}" : "")}");
    }

    // 실기 뒤 고침 D: THE end of a flight — one `flee end` line (why, distance, time, plans, outcome) for every end: the body's
    // own (escaped, cannot flee, the 30 s limit), the mode's end, a down, a drop. Escaped on the episode is set from it, and
    // the round line's escaped= and the event's Why read that one value.
    internal static void CombatScriptFlightEnd(CombatFlightEnd end, string why, float now, float x, float y, string from)
    {
        if (_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run)) CombatScriptFlightEndAt(run, end, why, now, x, y, from);
    }
    private static void CombatScriptFlightOver(CombatScriptRun run, CombatFlightEnd end, string why, float now, string from)
        => CombatScriptFlightEndAt(run, end, why, now, run.Ep.LastX, run.Ep.LastY, from);
    private static void CombatScriptFlightEndAt(CombatScriptRun run, CombatFlightEnd end, string why, float now, float x, float y, string from)
    {
        var ep = run.Ep;
        if (!ep.FlightOn) return;
        string line = AICombatFlee.FlightEndLine(ep, end, why, now, x, y, from);
        if (end == CombatFlightEnd.Escaped && run.St != null && !run.St.RespawnEvacuate
            && (ep.FlightKind == CombatFleeCause.Boss || run.St.BossFlee || run.St.FleeByBoss))
            NoteBossRetreatEscaped(run, now, x, y);
        ep.EndFlight(end);
        run.ActiveFleeStatus = default;
        if (end == CombatFlightEnd.Escaped && run.St != null && run.St.FleeHealth) AICombatFlee.NoteHealthEscape(ref run.HealthEscCountFoe, ref run.HealthEscFirstAt, ref run.HealthEscCount, ep.FoeId, now, CombatScriptParams.Default);
        AIPlayerSpikeMod.Log(line);
    }

    private static string CombatScriptHeavyBy(CombatScriptRun run)
    {
        var l = new List<string>();
        foreach (var kv in run.HeavyBy) l.Add($"{kv.Key} {kv.Value}");
        return string.Join(", ", l);
    }

    // The sense's cheap reads for the hook (design 2.2).
    // a fight worth a heavy look while nothing is taken: an enemy within the combat range targets this character, or a hit lately
    // Open-line ranged/beam/mortar threat check (AICombatScript.RangedOpenEntry) for threats the way-to-me check misses.
    internal static bool CombatScriptRangedOpen(Entity e, float now, bool allowMemory = false)
    {
        var sense = AICombatSense.Cur;
        if (now - sense.Now > 1f || !sense.By.TryGetValue(e, out var f)) return false;
        return RangedOpenFoe(f, now, allowMemory);
    }
    internal static bool CombatScriptRangedOpenAny(float now) => CombatScriptRangedOpenAny(AICombatSense.Cur, now);
    internal static bool CombatScriptRangedOpenAny(AICombatSense.Reads sense, float now)
    {
        if (sense == null || now - sense.Now > 1f) return false;
        bool allowMem = AICombatChoices.On;
        foreach (var f in sense.Foes) if (RangedOpenFoe(f, now, allowMem)) { if (now - _rangedOpenSaidAt >= 5f) { _rangedOpenSaidAt = now; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT rangedopen e={f.E.Index} {f.Name} {f.Dist:F1} tiles targetsMe={(f.TargetsMe ? 1 : 0)} hitAgo={(f.HitMeAt > -900f ? (now - f.HitMeAt).ToString("F1") : "-")} — a ranged/beam/mortar foe with its line open: a combat threat with no known way"); } return true; }
        return false;
    }
    private static float _rangedOpenSaidAt = -99f;
    internal static void NoteCombatEntryRanged(Entity foe)
    {
        if (foe == Entity.Null || !AICombatChoices.On) return;
        var r = CbRun;
        int n = AICombatChoices.N;
        if (r.EntryRangedFightN >= 0 && r.EntryRangedFightN != n && r.EntryRangedFoe != Entity.Null)
        {
            r.PrevEntryRangedFightN = r.EntryRangedFightN;
            r.PrevEntryRangedFoe = r.EntryRangedFoe;
        }
        r.EntryRangedFightN = n;
        r.EntryRangedFoe = foe;
    }

    internal static bool CombatScriptRangedOpenFoe(AICombatSense.Foe f, float now, bool allowMemory = false)
    {
        if (f == null || f.Kind == null || AIApproachRules.IsStuckPassed(f.E, now)) return false;
        if (!allowMemory && AIApproachRules.IsRangedQuietPassed(f.E, now, f.HitMeAt, f.RangedAttackingMe, f.Blocked)) return false;
        var k = f.Kind;
        bool rangedCapable = k.IsRanged;
        float rangedAttackAgo = f.RangedAttackAt > -900f ? now - f.RangedAttackAt : -1f;
        float hitAgo = f.HitMeAt > -900f ? now - f.HitMeAt : -1f;
        return AICombatScript.RangedOpenEntry(rangedCapable, CombatScriptSkill.Shooter(f), f.RangedAttackingMe, rangedAttackAgo,
            f.TargetsMe, hitAgo, f.Blocked, f.Dist, k.RangeMax, CombatScriptParams.Default, allowMemory);
    }
    private static bool RangedOpenFoe(AICombatSense.Foe f, float now, bool allowMemory = false) => CombatScriptRangedOpenFoe(f, now, allowMemory);

    private static bool CombatScriptCandidate(World server, Entity player, AICombatSense.Reads sense, CombatScriptRun run, float now, CombatScriptParams P)
    {
        if (AIPrecisionTacticRuntime.SuppressThreat) return false;
        if (now - sense.LastHurtAt <= P.LightHitSeconds) return true;
        float range = Settings().combatRange;
        foreach (var f in sense.Foes)
        {
            if (AIApproachRules.IsStuckPassed(f.E, now)) continue;
            BossSpec candSpec = default;
            bool supportedBoss = f.Kind != null && f.Kind.Boss && AICombatBoss.TryGetSpec((int)f.Id, out candSpec);
            if (supportedBoss && AICombatBossRead.IsBossAllowed(server, f.E, f.Id, f.Pos))
            {
                bool alreadyFightingBoss = run != null && run.St != null && run.St.InCharge && run.St.BossAllowed && run.Held == f.E;
                float effDist = AICombatBossRead.EffectiveBossDist(server.EntityManager, f.E, f.Id, sense.Me, f.Pos, f.Dist);
                if (alreadyFightingBoss
                    || ((effDist <= candSpec.SenseRange || candSpec.HasMultiSegments)
                        && AICombatBossRead.CanEnterBossProactive(server, player, f.E, f.Id, f.Pos, effDist, f.DirectTargetsMe, AICombatBossRead.BossHitMeRecently(f.E, now))))
                    return true;
                continue;
            }
            if (AIPrecisionTacticClient.IsLure(EntityKey(f.E))) return true;
            if (f.TargetsMe && f.Dist <= range) return true;
            if (RangedOpenFoe(f, now)) return true;
            if ((f.Kind == null || !f.Kind.Boss) && AIWayLayer.Memory.InBase(f.Pos.x, f.Pos.z)) return true;
            if (supportedBoss && (f.Dist <= candSpec.SenseRange || candSpec.HasMultiSegments)) return true;
        }
        return false;
    }
    // the light keep's condition: a threat enemy of the last heavy observation is alive in the sense, targets this character
    // (or hit it lately), is within LightTiles and the straight line to it is open — or (1b-2) the HELD enemy is alive within
    // its zone + TargetHoldPad and targeted this character within TargetHoldSeconds (it drops its target for a moment, often)
    private static bool CombatScriptLightThreat(AICombatSense.Reads sense, CombatScriptRun run, float now, CombatScriptParams P, Entity player)
    {
        bool fleeingRanged = run.St != null && (run.St.InCharge || run.St.RespawnEvacuate) && run.St.Fleeing;
        foreach (var f in sense.Foes)
        {
            // live-2d1a-2 결함 A: the hold of the held brute comes BEFORE the "nothing between" skip — at a 1-tile corridor's mouth the
            // straight line grazes the corridor's wall (narrow1: AI (-13.4,88), brute (-13.9,91.9) → blocked) and the fight closed
            if (f.E == run.Held && run.St != null && run.St.InCharge && run.St.BossAllowed && AICombatBoss.TryGetSpec((int)f.Id, out var heldSpec) && (f.Dist <= heldSpec.SenseRange || heldSpec.HasMultiSegments)) return true;
            if (f.E == run.Held && run.St != null && run.St.InCharge && CombatScriptSkill.CommitKind(f))
            {
                var cv0 = CombatScriptSkill.CommitView(f, player, out _);
                if (AICombatCommit.KeepsHeld(true, true, f.Dist, P.LightTiles, now - Math.Max(f.TargetsMeAt, f.HitMeAt), cv0 != null && cv0.targetsOther, CombatScriptSkill.CommitProfileOf(f))) return true;
                if (AICombatCommit.KeepsHeldPursuit(true, true, f.Dist, P.RangedSenseTiles, now - Math.Max(f.TargetsMeAt, f.HitMeAt), cv0, CombatScriptSkill.CommitProfileOf(f))) return true;
            }
            if (!AIApproachRules.IsStuckPassed(f.E, now) && run.St != null && run.St.IsBaseFoe(EntityKey(f.E)) && (f.Kind == null || !f.Kind.Boss)
                && (AIWayLayer.Memory.InBase(f.Pos.x, f.Pos.z) || CombatScriptFoeAggroActive(f, run.St, EntityKey(f.E), now, P)))
                return true;
            if (f.Blocked) continue;
            if (fleeingRanged && CombatScriptIsTrackedRangedFlightFoe(f.E, f.Dist, now)) return true;
            if (run.Threats.Contains(f.E) && (f.TargetsMe || now - f.HitMeAt <= P.LightHitSeconds) && f.Dist <= P.LightTiles) return true;
            if (f.E == run.Held && f.Dist <= f.Zone + P.TargetHoldPad && (now - f.TargetsMeAt <= P.TargetHoldSeconds || now - f.HitMeAt <= P.TargetHoldSeconds)) return true;
        }
        return false;
    }
    // 검수 4 S15: an eat in the quiet after a health flight's escape — the script's own no-waste pick (AICombatDecide.PickFood, the
    // running heal buff not longer than EatBuffSeconds); the eat itself is the eat skill (the brain tick stays held meanwhile)
    private static void CombatScriptQuietEat(World server, Entity player, float now, CombatScriptState st)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        try
        {
            if (AIBody.Current is EatSkill && AIBody.Current.Status == SkillStatus.Running) return;
            var em = server.EntityManager;
            if (!em.HasComponent<HealthCD>(player)) return;
            var h = em.GetComponentData<HealthCD>(player); int max = AIExperience.MaxHp(em, player, h), missing = Math.Max(0, max - h.health);
            var foods = AICombatArms.Foods(server, player, max, AICombatArms.HealEffectiveness(server, player));
            if (AICombatArms.HealingPotionCooldownLeft(server, player) > 0f)
                foods.RemoveAll(x => StepHealRule.IsMedicine(x.Id) && !x.HealsOverTime);
            int dotNow = AICombatSense.Cur != null ? Math.Max(0, AICombatSense.Cur.DotNow) : 0;
            int k = AICombatDecide.PickFoodOrPotion(foods, h.health, max, missing, P, out string potWhy, () => AICombatArms.HealBuffLeft(server, player, new CombatFood { HealsOverTime = true }, now), st.LastOneHit, dotNow);
            if (k < 0) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT quiet eat fight=#{st.FightN} none: missing {missing}, foods {foods.Count} (none heals without waste{(potWhy != "" ? "; " + potWhy : "")})"); return; }
            var food = foods[k];
            bool isInstantPot = StepHealRule.IsMedicine(food.Id) && !food.HealsOverTime;
            if (AICombatDecide.EatJustAteFor(isInstantPot, AIVitals.LastAteAgo(now), AIVitals.LastInstantPotionAteAgo(now), P)) return;
            float buff = AICombatArms.HealBuffLeft(server, player, food, now);
            if (buff > P.EatBuffSeconds) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT quiet eat fight=#{st.FightN} none: {food.Id}'s heal still runs {buff:F1}s"); return; }
            if (!Enum.TryParse(food.Id, out ObjectID id)) return;
            _applying = true;
            try { AIBody.StartSkill(server, player, new EatSkill(id, food.Variation), now); if (AIBody.Current is EatSkill quietEat) quietEat.CombatOwned = true; } finally { _applying = false; }
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT quiet eat fight=#{st.FightN} {food.Id} heal {food.Heal} missing {missing} — in the {P.EscapeQuietSeconds:F0}s after a health flight's escape (검수 4 S15){(potWhy != "" ? "; " + potWhy : "")}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the quiet eat failed", e); }
    }

    // the enemy the fight was taken against (the skill's target when the last heavy observation no longer lists it)
    internal static Entity CombatScriptHeld => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) ? r.Held : Entity.Null;
    internal static bool CombatScriptIsFleeing()
        => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) && run.St != null
            && (run.St.InCharge || run.St.RespawnEvacuate) && run.St.Fleeing;

    internal static bool CombatScriptIsTrackedRangedFlightFoe(Entity e, float dist, float now)
    {
        if (!CombatScriptIsFleeing()) return false;
        var sense = AICombatSense.Cur;
        if (sense == null || !sense.By.TryGetValue(e, out var f) || f.Kind == null || !(f.Kind.RangeMax > 0f)) return false;
        var P = CombatScriptParams.Default;
        bool tracked = f.TargetsMe || now - Math.Max(f.TargetsMeAt, f.HitMeAt) <= P.RangedMemorySeconds
            || AIBody.Current is CombatScriptSkill skill && skill.TracksRangedFlightFoe(e);
        return tracked && dist <= Math.Min(P.RangedFlightSenseMaxTiles, f.Kind.RangeMax + P.RangedClearPad + 2f);
    }

    // Returns whether the held charger target satisfies KeepsHeldPursuit within RangedSenseTiles.
    internal static bool CombatScriptIsHeldCommit(Entity e, Entity player, float dist, float now)
    {
        if (e == Entity.Null || !_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) || r.St == null || !r.St.InCharge || r.Held != e) return false;
        var cur = AICombatSense.Cur;
        if (cur == null || !cur.By.TryGetValue(e, out var f)) return false;
        if (r.St.Category != CombatFightCategory.Charge && !CombatScriptSkill.CommitKind(f)) return false;
        var cv = CombatScriptSkill.CommitView(f, player, out _);
        var cp = CombatScriptSkill.CommitProfileOf(f);
        return AICombatCommit.KeepsHeldPursuit(true, true, dist, CombatScriptParams.Default.RangedSenseTiles, now - Math.Max(f.TargetsMeAt, f.HitMeAt), cv, cp);
    }
    // ⑥r (design 3.1판 3.9): the many body's target becomes the held enemy (the round line, the engage record and Target() see the same one)
    // 재검수 2 차단 1: the held one's seen hit follows it (st.OneHitSeen = its own run.SeenBy, 0 none) — called only by the ⑥r body and its shifts
    internal static void CombatScriptSetHeld(Entity e)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r)) return;
        if (r.St != null) r.St.OneHitSeen = e != Entity.Null && r.SeenBy.TryGetValue(e.Index, out int v) ? v : 0;
        if (r.Held == e) return;
        r.Held = e; r.HeldHp = 0; if (r.St != null) r.St.HeldId = e == Entity.Null ? -1 : e.Index;
    }
    // ⑥r (design 3.1판 3.10): the other threats that targeted me at the last heavy observation (the escape's worst one hit)
    internal static bool CombatScriptMine(Entity e) => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.MineFoes.Contains(e);
    // ⑥r 검수 1 차단 1: the largest hit of that enemy seen in this fight (run.SeenBy; 0 none — the reckoned one is used)
    internal static int CombatScriptSeen(int index) => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) && r.SeenBy.TryGetValue(index, out int v) ? v : 0;
    // 2a-2: the held stretch the events are about (the running-away body marks Fleeing / Fled / Escaped on it)
    internal static CombatEpisode CombatScriptEpisode => _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var r) ? r.Ep : null;

    // TEST ONLY (measure line "ground", no fight): the walk map of where the character stands, once per tile — for picking a
    // place for the scenes (open cells, free runs in eight directions, what the nearest closed cells are).
    private static void CombatScriptGroundProbe(World server, Entity player, float now, CombatScriptRun run, AICombatSense.Reads sense)
    {
        var t = AIBody.TileOf(sense.Me);
        // once per tile, and again on the same tile after 5 s (a second run of the scene on the same place gets its line)
        if (run.ProbeVersion == AICombatSwitch.PlanVersion && run.ProbeTileX == t.x && run.ProbeTileY == t.y && now - run.ProbeAt < 5f) { run.ProbeAt = now; return; }
        run.ProbeVersion = AICombatSwitch.PlanVersion; run.ProbeTileX = t.x; run.ProbeTileY = t.y; run.ProbeAt = now;
        var g = AICombatSense.Ground(server, player, sense, now);
        if (!g.Built) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT ground probe at ({sense.Me.x:F1},{sense.Me.z:F1}): the walk map could not be read"); return; }
        int tiles = 0, objects = 0, doors = 0; var near = new List<string>();
        for (int ring = 1; ring <= g.Half; ring++)
            for (int dx = -ring; dx <= ring; dx++)
                for (int dy = -ring; dy <= ring; dy++)
                {
                    if (math.max(math.abs(dx), math.abs(dy)) != ring) continue;
                    byte c = g.Cell(t.x + dx, t.y + dy);
                    if (c == CombatGround.Open) continue;
                    if (c == CombatGround.Tile) tiles++; else if (c == CombatGround.Object) objects++; else if (c == CombatGround.Door) doors++;
                    if (near.Count < 6) near.Add(AICombatSense.CellText(server, t.x + dx, t.y + dy, c));
                }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT ground probe at ({sense.Me.x:F1},{sense.Me.z:F1}) tile ({t.x},{t.y}): open cells {g.OpenCount}/{(2 * g.Half + 1) * (2 * g.Half + 1)} of the {2 * g.Half + 1}x{2 * g.Half + 1} around; closed: tiles {tiles}, objects {objects}, doors {doors}; nearest closed [{string.Join(" ", near)}]; free runs (tiles, up to {g.Half}) {g.RunsText(sense.Me.x, sense.Me.z, g.Half)}; enemies in the sense {sense.Foes.Count}");
    }

    // whether the kind a downBy= names is a boss (1): the game facts, the game's own mark, the bosses fought by their own body
    private static int CombatScriptDownBoss(string downBy)
    {
        if (!Enum.TryParse(AICombatBoss.StripDownByPrefix(downBy), out ObjectID dk)) return 0;
        bool factBoss = AIGameFacts.Monster((int)dk, 0, out var dgm) == GameFactsHit.Found && dgm != null && dgm.isBoss == true;
        bool dbBoss = false;
        try
        {
            bool worldReady = Manager.ecs != null
                && ((Manager.ecs.ClientWorld != null && Manager.ecs.ClientWorld.IsCreated)
                    || (Manager.ecs.ServerWorld != null && Manager.ecs.ServerWorld.IsCreated));
            if (worldReady) dbBoss = PugDatabase.HasComponent<BossCD>(dk);
        }
        catch { }
        return factBoss || dbBoss || AICombatBoss.IsSupported((int)dk) || AICombatBoss.IsBossAttackObjectId((int)dk) ? 1 : 0;
    }

    // A down (AIVitals, the frame it is seen) with no combat round open: its own line, since no round line will tell it. Log only — no
    // report and no count of a boss attempt.
    internal static void CombatScriptDownOutside(List<DownBy> by, string near, float3 pos)
    {
        bool ours = _cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) && run.St != null && ReferenceEquals(run.Brain, S) && run.World == (AIPlayerSpikeMod.WorldId ?? "");
        if (!AIDownCause.OutsideRound(ours ? run.OpenFight : -1, ours && run.RoundSaid)) return;
        string word = AIDownCause.DownByWord(by, near);
        AIPlayerSpikeMod.Log(AIDownCause.OutsideLine(by, word, CombatScriptDownBoss(word), pos.x, pos.z));
    }

    // One summary per fight, including fights observed without a takeover.
    //   killed / secondsToKill   from the first brain frame that saw the fight to the enemy seen killed (the held enemy; for a
    //                            fight not taken: the combat mode's "every foe killed" end)
    //   tells / hits             the measure's wind-ups and hits (a health drop of MinHitDrop or more, or the game's damage
    //                            record) — of the whole fight, and afterTake = since the script took it
    //   downed / hitValues       the character went down in this fight (1b-2: a hit does not end the script's fight — a down is
    //                            recorded, not avoided by letting go); the health lost at each of the enemy's hits
    //   hands                    what the hand held during the fight
    // The measure's counts start over at every new fight, so wind-ups and hits before a fight or between two fights of one
    // round are on no round line: the pass criteria count the COMBAT-MEASURE tell / hit lines of the round (measure-1b2.md).
    // "COMBAT-SCRIPT killed" (the hook, any mode) is the line whose time is the kill's.
    private static void CombatScriptRound(CombatScriptRun run, CombatScriptState st, AICombatSense.Reads sense, float now, string how)
    {
        if (run.RoundSaid) return;
        run.RoundSaid = true;
        st.FlushPendingRangeRecHits((foeId, recTick) =>
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT dodge kind=range end fight=#{st.FightN} e={foeId} #0 body=untracked moved=0 start=untracked pick=- forced=0 gap0=- gap=- hit=1 drop=0 hitGap=- hitAt=- earliest=- {sense.Trail.Kept(foeId, recTick)} hp={sense.Hp} (shots {st.RangeShots}, hits {st.RangeHits})"));
        var m = sense.Measure;
        bool taken = st.TookAt >= 0f;
        float killedAt = st.KilledAt >= 0f ? st.KilledAt : AICombatChoices.AllKilledAt >= run.FightAt && run.FightAt >= 0f ? AICombatChoices.AllKilledAt : -1f;
        string sec(float a, float b) => a >= 0f && b >= 0f ? (a - b).ToString("F1") : "-";
        bool downed = st.Downed || how == "Down" || AIVitals.Downs > run.Downs0;
        // 2c-p (design-2c.md 11.3): what downed the character — the kind on the round line (downBy=, the last field) and whether
        // that kind is a boss (the game facts); "unread" when the down is not on record yet, "-" without a down
        string downBy = "-"; int downBoss = 0;
        if (downed)
        {
            downBy = "unread";
            try
            {
                var ld = AIVitals.LastDown;
                if (AIVitals.Downs > run.Downs0 && ld != null) downBy = AIDownCause.DownByWord(ld.By, ld.Near);
                downBoss = CombatScriptDownBoss(downBy);
            }
            catch { }
        }
        int roundHp = downed ? 0 : sense.Hp;
        bool fled = AICombatFlee.RoundFled(taken, run.Ep, st.FightN);
        bool escaped = AICombatFlee.RoundEscaped(taken, run.Ep, st.FightN);
        bool stretchFled = AICombatFlee.StretchFled(taken, run.Ep, st.FightN);
        bool stretchEscaped = AICombatFlee.StretchEscaped(taken, run.Ep, st.FightN);
        bool emergencyStopped = st.EmergencyStopped || st.HadEmergencyStop || run.BurstStopped;
        string emergencyWhy = !string.IsNullOrEmpty(run.EmergencyWhy) ? run.EmergencyWhy : st.EmergencyStopWhy;
        bool released = AICombatDecide.OutcomeReleased(taken, st.Released, st.ReleaseWhy, st.EndedByEscape, stretchEscaped, st.EscapeWhy, emergencyStopped, emergencyWhy, out string releaseWhy);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT round fight=#{st.FightN} mode={(AICombatSwitch.Measure ? "measure:" + AICombatSwitch.Plan.Mode : "fight")} how={how} taken={(taken ? 1 : 0)} killed={(killedAt >= 0f ? 1 : 0)} secondsToKill={sec(killedAt, run.FightAt)} secondsToKillAfterTake={(taken ? sec(killedAt, st.TookAt) : "-")}"
            + $" tells={m.Tells} hits={m.HitsCounted} tellsAfterTake={(taken ? (m.Tells - st.Tells0).ToString() : "-")} hitsAfterTake={(taken ? (m.HitsCounted - st.Hits0).ToString() : "-")} smallDropsLeftOut={m.SmallDrops}"
            + $" released={(released ? 1 : 0)}{(released && !string.IsNullOrEmpty(releaseWhy) ? $" why='{releaseWhy}'" : "")}"
            + $" swings={st.Swings} swingsUnderGate={st.SwingsUnderGate} swingsUnderGateOverTick={st.SwingsUnderGateOverTick} maxFromTake={st.MaxFromTake:F1} restarts={st.Restarts} exceptions={st.Exceptions} hp={roundHp} downed={(downed ? 1 : 0)} hitValues=[{string.Join(",", run.HitValues)}] weapon={(st.MeleeSlot >= 0 ? "slot" + st.MeleeSlot : "-")} weaponSwaps={st.WeaponSwaps} eats={st.Eats} hands=[{string.Join(",", run.Hands)}] engageRule={(st.EngageRule == "" ? "-" : st.EngageRule)} retreatRule={(st.RetreatRule == "" ? "-" : st.RetreatRule)} leaveRule={(st.LeaveRule == "" ? "-" : st.LeaveRule)} heldBack={(st.HeldBackSaid ? 1 : 0)} fled={(fled ? 1 : 0)} escaped={(escaped ? 1 : 0)} flights={AICombatFlee.RoundFlights(run.Ep, st.FightN)} reentry={(taken && run.ReentryNow ? 1 : 0)} reentries={run.Reentries}"
            + $" holds={st.SafetyHolds} retakes={st.Retakes} heldAtEnd={(st.SafetyHeld ? 1 : 0)} answers={st.Answers} stuckAnswers={st.StuckAnswers} leaveHeld={st.LeaveHelds} fleeRetry={st.FleeRetries} bossFlee={st.BossFlees} cat={AICombatHandoff.Word(st.Category)}{CombatScriptJumpRound(st)}{CombatScriptRangeRound(st)}{CombatScriptShootRound(st)}{CombatScriptCommitRound(st)} downByBoss={downBoss} downBy={downBy}");
        AICombatRules.NoteOutcome(st, taken, killedAt, run.FightAt, roundHp, m.HitsCounted, downed, stretchFled, stretchEscaped, released, releaseWhy);   // the fight's outcome on its engage record (yes/no record)
        Entity entryFoe = Entity.Null;
        if (run.PrevEntryRangedFoe != Entity.Null && (run.PrevEntryRangedFightN == st.FightN || run.PrevEntryRangedFightN == run.OpenFight))
        {
            entryFoe = run.PrevEntryRangedFoe;
            run.PrevEntryRangedFightN = -1;
            run.PrevEntryRangedFoe = Entity.Null;
        }
        else if (run.EntryRangedFoe != Entity.Null && (run.EntryRangedFightN == st.FightN || run.EntryRangedFightN == run.OpenFight))
        {
            entryFoe = run.EntryRangedFoe;
            run.EntryRangedFightN = -1;
            run.EntryRangedFoe = Entity.Null;
        }
        if (entryFoe != Entity.Null)
        {
            bool normalEnd = how == "ModeEnded" || how == "fightEnded" || how == "notTaken";
            bool zeroContact = normalEnd && !downed && !fled && killedAt < 0f && st.Swings == 0 && st.Shots == 0 && m.HitsCounted == 0;
            if (zeroContact) AIApproachRules.NoteRangedQuietEnd(entryFoe, now, CombatScriptParams.Default);
            else AIApproachRules.ClearRangedQuiet(entryFoe);
        }
    }

    // 2d-1a (design-2d.md 4.9): the charge body's counts on the round line, before downByBoss= (charges of the held one when it
    // was read; after the take; its charges that hit me; my swings in its window / out of it; forced side picks; relocations)
    // P2 (3.3 J, 6.2 cs-redslime): the jump body's counts — the jumps it saw the air of, the landings that hit me, forced picks, the
    // keep-aways (the walk could not make the dodge) and the moves off the slow floor
    private static string CombatScriptJumpRound(CombatScriptState st)
        => st.Jumps == 0 && st.JumpKeepAways == 0 && st.JumpRelocations == 0 ? "" : $" jumps={st.Jumps} jumpHits={st.JumpHits} jumpForced={st.JumpForced} jumpKeepAway={st.JumpKeepAways} jumpRelocations={st.JumpRelocations}";
    // R 몸 (3.3 R): the straight shots — those at me that passed, that hit me, the dodges walked, the forced picks ("" none)
    private static string CombatScriptRangeRound(CombatScriptState st)
        => st.RangeShots == 0 && st.RangeDodges == 0 && st.RangeHits == 0 ? "" : $" rangeShots={st.RangeShots} rangeHits={st.RangeHits} rangeDodges={st.RangeDodges} rangeForced={st.RangeForced}";
    // 원거리 R1 (design-2c 8.1, 11.3): our shots — the mode at the end, the shots and their fates, the shots fired with the line shut
    // (should be 0), the weapon-mode changes, the learned blocks and the shrunk reach ("" when the ranged weapon was not used)
    private static string CombatScriptShootRound(CombatScriptState st)
        => st.RangedSlot < 0 && st.Shots == 0 && st.Wields == 0 ? "" : $" mode={(st.Ranged ? "ranged:" + st.RangedWhy : "melee")} rangedWeapon=slot{st.RangedSlot} shots={st.Shots} shotHits={st.ShotHits} shotStopped={st.ShotStopped} shotLost={st.ShotLost} shotOther={st.ShotOther} shotUnread={st.ShotUnread} shotsLineShut={st.ShotsLineShut} wields={st.Wields} learned={st.Fire.Blocks} shrinks={st.Fire.Shrinks}";
    private static string CombatScriptCommitRound(CombatScriptState st)
    {
        var m = st.CommitBody;
        string c(int v) => v < 0 ? "-" : v.ToString();
        return $" charges={c(st.CommitCharges)} chargesAfterTake={(st.CommitCharges >= 0 && st.CommitCharges0 >= 0 ? (st.CommitCharges - st.CommitCharges0).ToString() : "-")} chargeHits={m.ChargeHits} punishSwings={st.PunishSwings} offWindowSwings={st.OffWindowSwings} forced={m.ForcedTotal} relocations={m.Relocations}";
    }

    // The heavy observation: the threat reading (the idle watch's way: enemies within the view's corner, AIEdge.ObserveThreat —
    // its way-to-me reading is what costs) through the combat mode, whether each threat targets this character (read now), and
    // the safety valve over those that do.
    private static CombatObserved CombatScriptObserve(World server, Entity player, float now, CombatScriptRun run, bool taking, bool keepBossRetreat)
    {
        if (PendingBaseWallBook.Count > 0) PendingBaseWallBook.Drain(server, now);
        var em = server.EntityManager;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        run.Threats.Clear(); run.ThreatIds.Clear(); run.ThreatBoss = false; run.Mine.Clear(); run.Names.Clear(); run.Others = 0; run.MineFoes.Clear(); run.BaseIdleFoes.Clear();
        var guardFoes = new List<(Entity e, ObjectID id, float3 pos, float dist)>();
        float range = Settings().combatRange;
        float2 vh = AIVision.HalfExtents();
        float scanRange = math.max(math.max(range, math.length(vh)), CombatScriptParams.Default.RangedSenseTiles);
        bool fleeingRanged = run.St != null && (run.St.InCharge || run.St.RespawnEvacuate) && run.St.Fleeing;
        float queryRange = math.max(scanRange, AICombatBossRead.MaxBossScanRange);
        if (fleeingRanged) queryRange = math.max(queryRange, CombatScriptParams.Default.RangedFlightSenseMaxTiles);
        float3 mePos = AIBody.Pos(server, player);
        foreach (var enemy in EnemiesWithin(server, player, queryRange))
        {
            if (AIApproachRules.IsStuckPassed(enemy.e, now)) continue;
            bool supportedBoss = AICombatBoss.TryGetSpec((int)enemy.id, out var bossSpec);
            bool trackedRangedFlight = fleeingRanged && CombatScriptIsTrackedRangedFlightFoe(enemy.e, enemy.d, now);
            if (enemy.d > scanRange && !supportedBoss && !trackedRangedFlight) continue;
            var epos = em.GetComponentData<LocalTransform>(enemy.e).Position;
            if (supportedBoss && (enemy.d > scanRange || bossSpec.HasMultiSegments)
                && !AICombatBossRead.IsBossInSenseRange(em, enemy.e, enemy.id, mePos, epos, enemy.d))
            {
                continue;
            }
            if (supportedBoss && AICombatBossRead.IsBossAllowed(server, enemy.e, enemy.id, epos, out bool bossUsesGrace, out float bossHostGraceUntil, out BossAllowSource bossAllowSource))
            {
                CombatScriptNoteBossAllowSource(enemy.e.Index, bossAllowSource);
                bool targetsMeBoss = false;
                try { targetsMeBoss = AIEdge.TargetsMe(server, enemy.e, player); } catch { }
                bool bossHit = AICombatBossRead.BossHitMeRecently(enemy.e, now);
                bool alreadyFightingBoss = run.St != null && run.St.InCharge && run.St.BossAllowed && run.Held == enemy.e;
                if (alreadyFightingBoss || AICombatBossRead.CanEnterBossProactive(server, player, enemy.e, enemy.id, epos, enemy.d, targetsMeBoss, bossHit))
                {
                    run.Threats.Add(enemy.e); run.ThreatIds.Add(enemy.id); run.ThreatBoss = true;
                    var bti = AICombatSense.ThreatOf(em, enemy.e, enemy.id);
                    bti.BossAllowed = true;
                    bti.BossAllowNoGrace = !bossUsesGrace;
                    bti.BossAllowHostGrace = bossUsesGrace && bossHostGraceUntil > 0f;
                    bti.BossAllowHostGraceUntil = bti.BossAllowHostGrace ? bossHostGraceUntil : -1f;
                    bti.ObjectId = (int)enemy.id;
                    run.Mine.Add(bti);
                    run.MineEntity = enemy.e;
                    run.MineFoes.Add(enemy.e);
                    run.Names.Add($"{enemy.id} {enemy.d:F1} bossAllowed");
                    var bArena = AICombatBossRead.ResolveBossArenaTile(server, enemy.e, epos);
                    run.BossAttemptId = enemy.id;
                    run.BossAttemptArena = bArena;
                    run.BossAttemptEntity = enemy.e;
                    run.HasBossAttempt = true;
                    continue;
                }
                continue;
            }
            else if (supportedBoss && !taking && run.St != null && run.St.InCharge && run.St.BossAllowed && !run.St.BossFlee)
            {
                var bArena = AICombatBossRead.ResolveBossArenaTile(server, enemy.e, epos);
                if (AICombatBossRead.IsExplicitlyRetreated(server, enemy.id, bArena, enemy.e, epos, now))
                {
                    float dArena = bossSpec.HasPatrolToEnrage && !AICombatBossRead.IsBossEnraged(em, enemy.e)
                        ? enemy.d
                        : math.distance(mePos.xz, (float2)bArena);
                    if (dArena <= bossSpec.ResetRadius)
                    {
                        run.Threats.Add(enemy.e); run.ThreatIds.Add(enemy.id); run.ThreatBoss = true;
                        var bti = AICombatSense.ThreatOf(em, enemy.e, enemy.id);
                        bti.Boss = true; bti.BossAllowed = false; bti.ObjectId = (int)enemy.id;
                        run.Mine.Add(bti);
                        run.MineEntity = enemy.e;
                        run.MineFoes.Add(enemy.e);
                        run.Names.Add($"{enemy.id} {enemy.d:F1} bossExplicitRetreat");
                        continue;
                    }
                }
            }
            if (enemy.d > scanRange && !trackedRangedFlight) continue;
            bool lure = AIPrecisionTacticRuntime.IsLure?.Invoke(EntityKey(enemy.e)) == true;
            bool observedThreat = AIEdge.ObserveThreat(server, player, enemy.e, enemy.id, epos, enemy.d, range);
            if (lure) observedThreat = true;
            if (observedThreat) AIApproachRules.ClearRangedQuiet(enemy.e);
            bool allowRangedMem = !taking;
            bool rangedOpen = !observedThreat && CombatScriptRangedOpen(enemy.e, now, allowRangedMem);
            if (!observedThreat && !rangedOpen) continue;
            if (rangedOpen) AIEdge.RecordRangedOpenThreat(enemy.e, enemy.id, enemy.d);
            bool enemyIsBoss = AICombatSense.IsBossEntity(em, enemy.e, enemy.id);
            run.Threats.Add(enemy.e); run.ThreatIds.Add(enemy.id); run.ThreatBoss |= enemyIsBoss;
            bool targetsMe = false;
            try { targetsMe = AIEdge.TargetsMe(server, enemy.e, player); } catch { }
            if (!targetsMe && AICombatSense.Cur.By.TryGetValue(enemy.e, out var hf0) && AICombatScript.HitTargetsMe(false, hf0.HitMeAt > -900f ? now - hf0.HitMeAt : -1f, CombatScriptParams.Default)) targetsMe = true;
            if (!targetsMe && rangedOpen && allowRangedMem)
            {
                bool targetsMate = false;
                try { targetsMate = AIEdge.TargetsMate(server, enemy.e, player) != MateTarget.None; } catch { }
                if (!targetsMate) targetsMe = true;
            }
            bool pre = !targetsMe && AIApproachRules.IsPreStrike(enemy.e);
            if (lure && !targetsMe) pre = true;
            if (targetsMe || pre) { run.Mine.Add(AICombatSense.ThreatOf(em, enemy.e, enemy.id)); run.MineEntity = enemy.e; run.MineFoes.Add(enemy.e); } else run.Others++;
            if (!targetsMe && !pre)
            {
                bool inBaseNow = !enemyIsBoss && AIWayLayer.Memory.InBase(epos.x, epos.z);
                bool latchedActive = !enemyIsBoss && CombatScriptIsBaseFoe(enemy.e) && CombatScriptBaseFoeEngaged(enemy.e, now);
                bool inBaseFoe = inBaseNow || latchedActive;
                bool targetsMateNow = false;
                if (enemy.d <= range || CombatScriptIsGuarding(enemy.e) || inBaseFoe)
                {
                    try { targetsMateNow = AIEdge.TargetsMate(server, enemy.e, player) != MateTarget.None; } catch { }
                    if (targetsMateNow) guardFoes.Add((enemy.e, enemy.id, epos, enemy.d));
                }
                if (!targetsMateNow && inBaseFoe)
                    run.BaseIdleFoes.Add((enemy.e, enemy.id, epos, enemy.d));
            }
            run.Names.Add($"{enemy.id} {enemy.d:F1}{(targetsMe ? " targetsMe" : pre ? " preStrike" : " notMe")}");
        }
        if (keepBossRetreat)
        {
            _inCombat = AICombatChoices.Observe(server, true, now, "script");
            if (_sd) _sdLastThreat = now;
        }
        else _inCombat = AICombatChoices.Observe(server, run.Threats.Count > 0, now, "script");
        AICombatSense.Cur.ObserveCost.Add((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        AIGearSets.Judge(server, player, now);   // before the weapon of this fight is picked
        CombatScriptObserveGuardPromote(server, player, AICombatSense.Cur, run, taking, now);
        // Promote from NoThreatOnly only when a real targeting threat or an approved mate-guard target is present.
        bool guardTook = false; CombatGuardEval guardEval = default;
        bool fromNoThreat = !taking && (run.St.NoThreatOnly || run.St.NoThreatPromoting);
        if (fromNoThreat && run.Mine.Count > 0)
        {
            run.St.NoThreatOnly = false;
            run.St.NoThreatPromoting = false;
            taking = true;
        }
        else if ((taking || fromNoThreat) && run.Mine.Count == 0 && guardFoes.Count > 0)
        {
            guardFoes.Sort((a, b) => a.dist.CompareTo(b.dist));
            foreach (var g in guardFoes)
            {
                bool gInBase = !AICombatSense.IsBossEntity(em, g.e, g.id) && (AIWayLayer.Memory.InBase(g.pos.x, g.pos.z) || CombatScriptIsBaseFoe(g.e));
                if (!(gInBase || now >= run.RespawnGraceUntil)) continue;
                if (!CombatScriptGuardEntry(server, player, now, run, g.e, g.id, g.pos, g.dist, out var eval)) continue;
                var threat = AICombatSense.ThreatOf(em, g.e, g.id);
                if (guardTook)
                {
                    CombatScriptJoinGuard(run, g.e, g.dist, eval);
                    run.Mine.Add(threat);
                    run.St.GuardMany = true;
                    continue;
                }
                CombatScriptAssignGuardTake(server, player, run, g.e, threat, eval);
                // a set worn for helping a mate: its weapon
                if (AIGearSets.Judge(server, player, now) && !eval.UseRanged)
                {
                    int gSlot = AICombatArms.PickAtTake(server, player, g.e, run.St, now, out string gWeapon);
                    if (gSlot >= 0) { run.St.MeleeSlot = gSlot; run.St.BareHand = false; run.WeaponName = gWeapon; }
                }
                guardTook = true; guardEval = eval;
                if (fromNoThreat)
                {
                    run.St.NoThreatOnly = false;
                    run.St.NoThreatPromoting = false;
                    taking = true;
                }
            }
        }
        else if (!taking && run.St.InCharge && run.St.GuardOnly)
            CombatScriptObserveGuardFoes(server, player, now, run, guardFoes);
        if (run.Mine.Count == 0 && !guardTook && !run.St.GuardOnly && run.BaseIdleFoes.Count > 0)
        {
            run.BaseIdleFoes.Sort((a, b) => a.dist.CompareTo(b.dist));
            foreach (var bf in run.BaseIdleFoes)
            {
                run.Mine.Add(AICombatSense.ThreatOf(em, bf.e, bf.id));
                run.MineFoes.Add(bf.e);
            }
            run.MineEntity = run.BaseIdleFoes[0].e;
            run.Others = Math.Max(0, run.Others - run.BaseIdleFoes.Count);
            if (fromNoThreat)
            {
                run.St.NoThreatOnly = false;
                run.St.NoThreatPromoting = false;
                taking = true;
            }
        }
        CombatScriptSyncObserveBaseLatch(em, run, now, taking);
        run.Many = false; run.ManyRanged = false; run.ManySlot = -1; run.ManyWhy = "";
        bool anyBoss = AICombatScript.BossIndex(run.Mine) >= 0;
        bool bossAllowed = anyBoss && AICombatBoss.AllBossesAllowed(run.Mine);
        bool bossAllowNoGrace = (bossAllowed && AICombatBoss.AllBossesNoGrace(run.Mine))
            || (!bossAllowed && run.St != null && run.St.BossAllowNoGrace);
        var safety = AICombatScript.Safety(run.Mine, run.Others, taking, CombatScriptParams.Default, out string why);
        if (!anyBoss && (run.Mine.Count > 1 || AICombatScript.SingleGuessMany(run.Mine.Count, anyBoss, safety)))
        {
            int rslot = guardTook ? (guardEval.UseRanged ? guardEval.ArmSlot : -1) : -1;
            if (!guardTook) { try { rslot = AICombatArms.PickRangedQuiet(server, player, -1); } catch { rslot = -1; } }
            run.ManySlot = rslot;
            bool hasRanged = rslot >= 0;
            if (run.Mine.Count > 1 && AICombatScript.ManyBodyOk(run.Mine, hasRanged, true, CombatScriptParams.Default, out run.ManyRanged, out run.ManyWhy))
            {
                run.Many = true; safety = CombatSafety.Ok; why = run.ManyWhy;
            }
            else if (AICombatScript.SingleGuessMany(run.Mine.Count, anyBoss, safety))
            {
                run.Many = true; run.ManyRanged = hasRanged && CombatScriptParams.Default.ManyRangedOn; safety = CombatSafety.Ok;
                why = run.ManyWhy = run.ManyRanged ? "1:1 비전용 종 — 공용 원거리 몸(⑥r)으로 맡음" : "1:1 비전용 종 — 공용 근접 몸(⑥m)으로 맡음";
            }
        }
        else if (!anyBoss && run.Mine.Count == 1 && run.St.GuardOnly && run.St.GuardMany)
        {
            // one enemy left to help against in a guard fight that had more, or began with another: the many body stays
            run.Many = true; why = run.ManyWhy = "동료 돕기 — 처음 맡은 적 하나가 아님: 여럿 몸으로 이어 감";
        }
        bool noMelee = false;
        // Defer the weapon pick and engage decision until a retake is due.
        bool retakeWaits = taking && safety == CombatSafety.Ok && run.St.SafetyHeld && !AICombatScript.RetakeDue(run.St, now, CombatScriptParams.Default);
        // P1a (전투 전종 설계 3.5.1-3 · 4 · 7): the leave of a fight the script does not hold, judged BEFORE the safety valve's no — a
        // held fight, a released one whose leave check said leave, the first look after an escape (LeaveAsk), a boss
        var lv = CombatScriptLeave(server, player, now, run, taking, safety, retakeWaits);
        if (lv.LeaveNow) return lv;
        bool reuseEngageFacts = taking;
        bool pass = false, flee = false, fleeHealth = false, fleeUnwinnable = false; string passWhy = "", fleeFoeName = "";
        if (!guardTook)
        {
            if (taking && safety == CombatSafety.Ok && !retakeWaits)
            {
                run.GuardPlan = null;
                // the fight would be taken: the enemy it is taken against, and the melee weapon the body will hold (2b: the weapon
                // decision point AICombatDecide.PickWeapon — weapons and damaging tools of the hotbar AND the bag; one line)
                int bossIdx = bossAllowed ? AICombatScript.BossIndex(run.Mine) : -1;
                run.Held = bossIdx >= 0 && bossIdx < run.MineFoes.Count ? run.MineFoes[bossIdx] : run.Many ? CombatScriptNearestMine(run) : run.MineEntity; run.HeldHp = 0;
                run.St.HeldId = run.Held.Index;
                run.St.BossAllowed = bossAllowed;
                run.St.BareHand = false;
                run.St.MeleeSlot = AICombatArms.PickAtTake(server, player, run.Held, run.St, now, out run.WeaponName);
                noMelee = run.St.MeleeSlot < 0;
                // 원거리 R1 (전투 전종 설계 4.3 rows 1 · 10): the ranged weapon of the fight — taken with it when I cannot walk to the enemy
                // and the line is open, or when there is no melee weapon and R1 has a body for the kind; the engage rows reckon with it
                if (bossAllowed)
                {
                    run.St.RangedSlot = AICombatArms.PickRanged(server, player, run.St, "boss", out var barm);
                    run.St.Ranged = run.St.RangedSlot >= 0;
                    run.St.RangedWhy = run.St.Ranged ? "boss" : "";
                    run.St.RangedRecoil = run.St.Ranged ? barm.Recoil : 0f;
                    run.St.RangedLast = false; run.St.RangedFirst = false; run.St.SwitchBacks = 0;
                }
                else if (run.Many) { try { CombatScriptManyTake(server, player, run); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the many take's ranged pick failed (melee: ⑥m)", e); run.St.Ranged = false; } }
                else
                try { CombatScriptRangedTake(server, player, now, run); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the ranged take failed (melee / flight as before)", e); run.St.Ranged = false; }
                if (run.St.Ranged) noMelee = false;
                if (noMelee && run.St.BaseFight && !anyBoss && !bossAllowed)
                {
                    int bslot = AICombatArms.PickBareHand(server, player, run.St.RangedSlot, out string bname);
                    if (bslot >= 0)
                    {
                        run.St.MeleeSlot = bslot;
                        run.St.BareHand = true;
                        run.WeaponName = bname;
                        noMelee = false;
                        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{run.St.FightN} pick=slot{bslot}:{bname} why='base-bare-hand'");
                    }
                }
            }
            bool baseBareBlocked = taking && safety == CombatSafety.Ok && !retakeWaits && noMelee && run.St.BaseFight && !anyBoss && !bossAllowed;
            if (baseBareBlocked)
            {
                reuseEngageFacts = false;
                noMelee = false;
                pass = false;
                flee = false;
                fleeUnwinnable = false;
                fleeFoeName = "";
                passWhy = "본 기지 맨손 빈 칸 확보 불가(활성 도구 가득)";
            }
            // 2a-1: the engage decision point (AICombatDecide.Engage — the rules, then the interim rule; stage 3: the question)
            // 2a-2: a leave runs away (flee) unless it cannot flee
            else if (taking && safety == CombatSafety.Ok && !retakeWaits) { try { pass = AICombatRules.Engage(server, player, now, run.St, run.Held, noMelee, out passWhy, out flee, out fleeHealth, out fleeUnwinnable, out fleeFoeName, run.Ep); } catch (Exception e) { reuseEngageFacts = false; AIPlayerSpikeMod.LogError("combat script: the engage rules failed (the fight is taken as before)", e); } }
            if (run.St.RangedKiteOnly) noMelee = false;
            // ⑥r (design 3.1판 3.10): the engage's health row with the worst one hit of ALL that target me (the leave check's reckoning)
            if (run.Many && taking && safety == CombatSafety.Ok && !retakeWaits)
            {
                if (!pass) { try { CombatScriptManyEngage(server, player, now, run, ref pass, ref passWhy, ref flee, ref fleeHealth, ref fleeUnwinnable, ref fleeFoeName); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the ⑥r engage leave failed (taken)", e); } }
                else if ((flee || noMelee) && !fleeUnwinnable) { try { CombatScriptManyPromoteUnwinnable(server, player, now, run, ref fleeUnwinnable, ref fleeFoeName); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the ⑥r unwinnable check failed", e); } }
            }
        }
        else if (taking && safety == CombatSafety.Ok && !retakeWaits)
        {
            try { AICombatRules.NoteGuardEngage(server, player, now, run.St, run.Held, run.Ep, guardEval.Rule); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: guard engage note failed", e); }
        }
        var cat = CombatScriptCategoryOf(server, player, run, run.St.MeleeSlot >= 0, guardTook ? (bool?)guardEval.UseRanged : null, out bool hasOtherArm);
        bool jumpFlee = false;
        if (taking && safety == CombatSafety.Ok && !retakeWaits && noMelee)
        {
            AICombatSense.Cur.By.TryGetValue(run.Held, out var jf);
            pass = true; fleeHealth = false; jumpFlee = true; noMelee = false;   // the hook's no-melee release is not this fight's
            flee = !AICombatRules.CannotFleeNow(AICombatSense.Cur, run.St, now) && CombatScriptSkill.FleeCanStart(server, player, AICombatSense.Cur, jf, run.St, now);
            if (!flee) { fleeUnwinnable = false; fleeFoeName = ""; }
            passWhy = $"{(cat == CombatFightCategory.Jump ? "점프 종" : AICombatHandoff.Word(cat))} — 근접 무기 없음({(hasOtherArm ? "원거리만" : "무기 없음")}): 달아남{(cat == CombatFightCategory.Jump ? " + 착지 비킴" : "")} (P2 3.3 J · 3.7 G2)";
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT {(cat == CombatFightCategory.Jump ? "jump noMelee" : "noMelee")} fight=#{run.St.FightN} e={run.St.HeldId} cat={AICombatHandoff.Word(cat)} otherArm={(hasOtherArm ? 1 : 0)} flee={(flee ? 1 : 0)}{(flee ? "" : $" cannotFlee='{run.St.CannotFleeWhy}' answer={AICombatHandoff.CannotFleeAnswer(cat, false, run.St.BossFlee)}")} — taken to run away");
        }
        run.LastPassWhy = passWhy ?? "";
        var passAnswer = !pass ? CombatHandAnswer.None : fleeHealth ? CombatHandAnswer.None : AICombatHandoff.Answer(CombatHandBranch.NonHealthCannotFlee, cat);
        bool retreat = pass && flee && fleeHealth && AICombatFlee.RetreatFlight(run.HealthEscCountFoe, run.HealthEscFirstAt, run.HealthEscCount, run.St.HeldId, now, CombatScriptParams.Default);
        if (jumpFlee && !flee) passAnswer = AICombatHandoff.CannotFleeAnswer(cat, CombatScriptSkill.LastResortPick(server, player, run.St, now, run.St.CannotFleeWhy), run.St.BossFlee);
        int obsBossIdx = bossAllowed ? AICombatScript.BossIndex(run.Mine) : -1;
        bool obsHasBossId = obsBossIdx >= 0 && obsBossIdx < run.MineFoes.Count;
        int obsBossEntityId = obsHasBossId ? run.MineFoes[obsBossIdx].Index : -1;
        bool survivalFlee = run.St.IsFleeingNow && (run.St.FleePriorSurvival || run.St.FleeHealth || run.St.FleeEarlyHealth || run.St.FleeUnwinnable);
        if (!taking && bossAllowed && obsHasBossId && !survivalFlee && (run.St.BossFlee || run.Held != run.MineFoes[obsBossIdx]))
        {
            run.Held = run.MineFoes[obsBossIdx];
            run.HeldHp = 0;
            run.St.HeldId = run.Held.Index;
        }
        bool bossAllowHostGrace = bossAllowed && obsBossIdx >= 0 && obsBossIdx < run.Mine.Count && run.Mine[obsBossIdx].BossAllowHostGrace;
        float bossAllowHostGraceUntil = bossAllowHostGrace ? run.Mine[obsBossIdx].BossAllowHostGraceUntil : -1f;
        var obs = new CombatObserved { FightOn = AICombatChoices.On, FightN = AICombatChoices.N, Threats = run.Threats.Count, Mine = run.Mine.Count, Safety = safety, SafetyWhy = why, NoMelee = noMelee, Pass = pass, PassWhy = passWhy, Flee = flee, FleeHealth = fleeHealth, FleeUnwinnable = fleeUnwinnable, FleeFoeName = fleeFoeName, FleeEarlyHealth = flee && fleeHealth, BossAllowed = bossAllowed, BossAllowNoGrace = bossAllowNoGrace, BossAllowHostGrace = bossAllowHostGrace, BossAllowHostGraceUntil = bossAllowHostGraceUntil, HasBossEntityId = obsHasBossId, BossEntityId = obsBossEntityId, PassAnswer = passAnswer, Category = cat, RetreatToEnd = retreat };
        if (run.RecoveryWait && run.MineFoes.Count > 0 && run.St != null)
        {
            bool canCheck = taking
                ? safety == CombatSafety.Ok && !retakeWaits && !pass && !noMelee && !guardTook
                : !AICombatDecide.IsRecoveryFlight(run.St, now);
            var bossEntity = bossAllowed && obsHasBossId ? run.MineFoes[obsBossIdx] : Entity.Null;
            if (canCheck && CombatScriptTrySampleRecovery(server, player, now, run, bossEntity, reuseEngageFacts, out var facts, out var recP))
            {
                facts.Boss = anyBoss;
                facts.BossAllowed = bossAllowed;
                if (AICombatDecide.CanClearRecoveryInCombat(facts, recP))
                    SetCombatRecoveryWait(false, "combat-worst-allows");
            }
        }
        return obs;
    }

    private static void CombatScriptObserveGuardPromote(World server, Entity player, AICombatSense.Reads sense, CombatScriptRun run, bool taking, float now)
    {
        if (!taking && run.St.InCharge && run.St.GuardOnly && run.MineFoes.Count > 0)
        {
            CombatScriptGuardPromote(run.MineFoes.Contains(run.Held) ? run.Held : CombatScriptNearestMine(run), run.MineFoes.Count);
            CombatScriptCheckNewThreatsFor(server, player, sense, run, run.MineFoes, now);
        }
        else if (!taking && run.St.InCharge && run.St.EngageStartedAt >= 0f && run.MineFoes.Count > 0)
        {
            CombatScriptCheckNewThreatsFor(server, player, sense, run, run.MineFoes, now);
        }
    }

    private static bool CombatScriptTrySampleRecovery(World server, Entity player, float now, CombatScriptRun run,
        Entity bossEntity, bool reuseEngageFacts, out CombatEngageFacts facts, out CombatScriptParams P)
    {
        facts = default;
        P = CombatScriptParams.Default;
        try
        {
            var sense = AICombatSense.Cur;
            var em = server.EntityManager;
            if (sense == null || !em.HasComponent<HealthCD>(player)) return false;
            var health = em.GetComponentData<HealthCD>(player);
            int curHp = health.health;
            int maxHp = AIExperience.MaxHp(em, player, health);
            if (maxHp <= 0 || curHp <= 0) return false;

            var effects = AICombatRules.MyEffects(server, player, now);
            int worstOne = 0;
            foreach (var foe in run.MineFoes)
            {
                if (!sense.By.TryGetValue(foe, out var sf) || sf.Kind == null) continue;
                int seen = run.SeenBy.TryGetValue(foe.Index, out int sv) ? sv : 0;
                int oneHit = AICombatFacts.Taken(AICombatRules.TakenIn(server, player, sf, effects, maxHp, seen, run.St.WeaponSlot, now), P).OneHit;
                if (oneHit > worstOne) worstOne = oneHit;
            }
            if (worstOne <= 0) return false;
            facts.HitsICanTake = AICombatFacts.HitsICanTake(curHp, worstOne);
            facts.MaxHpHitsICanTake = AICombatFacts.HitsICanTake(maxHp, worstOne);
            facts.HpRatio = curHp / (float)maxHp;
            facts.BossRetreatDisengage = !run.St.BaseFight && CombatScriptInBossRetreatDisengage(sense.Me.x, sense.Me.z, now);
            facts.InPotionSettle = run.St.IsInPotionSettle(now);
            if (reuseEngageFacts && !AICombatSwitch.Measure && run.St.ActiveParams != null)
            {
                P = run.St.ActiveParams;
                facts.HasPotionCount = run.St.FightHasPotionCount;
                facts.InstantPotionsLeft = run.St.FightInstantPotionsLeft;
                facts.DownedAllies = run.St.FightDownedAllies;
            }
            else
            {
                P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
                AICombatRules.SampleRetreatFightFacts(server, player, sense.Me, curHp, maxHp, run.St, P, now, 24f,
                    out facts.HasPotionCount, out facts.InstantPotionsLeft, out _, out facts.DownedAllies);
            }
            if (bossEntity != Entity.Null && P.Retreat.AllyDown >= 1 && sense.By.TryGetValue(bossEntity, out var bossFoe)
                && AICombatBoss.TryGetSpec((int)bossFoe.Id, out var bossSpec))
            {
                var arenaTile = AICombatBossRead.ResolveBossArenaTile(server, bossFoe.E, bossFoe.Pos);
                var bossTracker = AICombatBossRead.BossAllyDownTrackerFor(bossFoe.Id, arenaTile, bossFoe.E, out int attemptSeq);
                float allyRadius = math.max(bossSpec.ResetRadius + 12f, 32f);
                facts.DownedAllies = CombatScriptSkill.SampleDownedAllies(server, player, bossFoe.Pos, allyRadius, bossTracker, attemptSeq, now);
            }
            return true;
        }
        catch { return false; }
    }

    // The one change of a guard fight into self-defence, whoever sees it first (the observation, the body): it is held against `foe`, one of the
    // `onMe` enemies that target this character. The ranged-only way stays only against the very enemy it was chosen for, alone. The body
    // follows by CombatScriptState.GuardPromoted.
    internal static void CombatScriptGuardPromote(Entity foe, int onMe)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.St == null) return;
        if (run.Held != foe || onMe > 1) run.St.RangedKiteOnly = false;
        run.St.EndGuard();
        run.St.GuardPromoted = true;
        run.GuardPlan = null;
        CombatScriptSetHeld(foe);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard promote fight=#{run.St.FightN} to=e{foe.Index} onMe={onMe}");
    }

    // Whether one enemy after a mate may join (or start) the guard fight: this frame's answer when the threat reading already has one.
    private static bool CombatScriptGuardEntry(World server, Entity player, float now, CombatScriptRun run, Entity e, ObjectID id, float3 pos, float dist, out CombatGuardEval eval)
    {
        if (CombatScriptGuardEvalNow(e, out bool ok, out eval)) return ok;
        var reach = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, pos), id, e);
        ok = AICombatRules.EvaluateGuardHelpForAgent(server, player, e, id, pos, dist, reach, now, run.RecoveryWait, run.St, out eval);
        CombatScriptNoteGuardEval(e, ok, eval);
        return ok;
    }

    private static void CombatScriptJoinGuard(CombatScriptRun run, Entity e, float dist, CombatGuardEval eval)
    {
        if (!run.St.GuardFoes.Add(EntityKey(e))) return;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT guard join fight=#{run.St.FightN} e={e.Index} dist={AIFmt.F(dist, 1)} kite={(eval.RangedKiteOnly ? 1 : 0)} joined={run.St.GuardFoes.Count}");
    }

    // An observation of a guard fight in charge: an enemy after a mate that is not joined yet passes the entry check first; every joined one after
    // a mate counts for the fight's category (run.Mine), none of them is one that targets this character (run.MineFoes).
    private static void CombatScriptObserveGuardFoes(World server, Entity player, float now, CombatScriptRun run, List<(Entity e, ObjectID id, float3 pos, float dist)> guardFoes)
    {
        foreach (var g in guardFoes)
        {
            if (!run.St.GuardFoes.Contains(EntityKey(g.e)))
            {
                bool gInBase = !AICombatSense.IsBossEntity(server.EntityManager, g.e, g.id) && (AIWayLayer.Memory.InBase(g.pos.x, g.pos.z) || CombatScriptIsBaseFoe(g.e));
                if ((!gInBase && now < run.RespawnGraceUntil) || !CombatScriptGuardEntry(server, player, now, run, g.e, g.id, g.pos, g.dist, out var eval)) continue;
                CombatScriptJoinGuard(run, g.e, g.dist, eval);
            }
            run.Mine.Add(AICombatSense.ThreatOf(server.EntityManager, g.e, g.id));
        }
        if (run.Mine.Count > 1) run.St.GuardMany = true;
    }

    // The body's change of target in a guard fight: the held enemy, its weapon and its approach plan change together.
    internal static void CombatScriptGuardAssign(World server, Entity player, Entity foe, CombatGuardEval eval)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.St == null) return;
        CombatScriptSetHeld(foe);
        CombatScriptGuardArm(server, player, run, foe, eval);
    }

    private static void CombatScriptAssignGuardTake(World server, Entity player, CombatScriptRun run, Entity foe, CombatThreatInfo threat, CombatGuardEval eval)
    {
        run.Mine.Add(threat);
        run.MineEntity = foe;
        run.MineFoes.Add(foe);
        run.Held = foe; run.HeldHp = 0; run.St.HeldId = foe.Index;
        run.St.BeginGuard(EntityKey(foe));
        run.St.SwitchBacks = 0;
        CombatScriptGuardArm(server, player, run, foe, eval);
    }

    // The weapon mode and the approach plan the entry check chose for this enemy.
    private static void CombatScriptGuardArm(World server, Entity player, CombatScriptRun run, Entity foe, CombatGuardEval eval)
    {
        run.GuardPlan = eval.BreachPlan;
        if (run.GuardPlan != null) run.GuardPlan.Foe = EntityKey(foe);
        run.St.MeleeSlot = -1; run.St.BareHand = false; run.St.RangedSlot = -1; run.St.Ranged = false; run.St.RangedLast = false; run.St.RangedWhy = ""; run.St.RangedRecoil = 0f; run.St.RangedFirst = false; run.St.RangedKiteOnly = false;
        if (eval.UseRanged)
        {
            run.St.RangedSlot = eval.ArmSlot;
            run.St.Ranged = true;
            run.St.RangedWhy = eval.RangedKiteOnly ? "guard-kite" : "guard";
            run.St.RangedKiteOnly = eval.RangedKiteOnly;
            var ra = AICombatArms.RangedAt(server, player, eval.ArmSlot);
            run.St.RangedRecoil = ra.Recoil;
            run.WeaponName = ra.Id ?? "";
        }
        else if (eval.BareHand)
        {
            int bslot = AICombatArms.PickBareHand(server, player, -1, out string bname);
            run.St.MeleeSlot = bslot;
            run.St.BareHand = bslot >= 0;
            run.St.Ranged = false;
            run.WeaponName = bslot >= 0 ? bname : "";
        }
        else
        {
            run.St.MeleeSlot = eval.ArmSlot;
            run.St.Ranged = false;
            AICombatArms.IsArm(server, player, eval.ArmSlot, out _, out run.WeaponName);
        }
    }

    // Projects current threats into one fight category, giving any boss priority over count, ManyBody, and arms.
    private static CombatFightCategory CombatScriptCategoryOf(World server, Entity player, CombatScriptRun run, bool hasMelee, bool? hasOtherArm, out bool otherArm)
    {
        int bossAt = AICombatScript.BossIndex(run.Mine);
        bool anyBoss = bossAt >= 0;
        var cin = new CombatCategoryIn
        {
            Mine = run.Mine.Count,
            Others = run.Others,
            Foe = anyBoss ? run.Mine[bossAt] : run.Mine.Count == 1 ? run.Mine[0] : default,
            HasMelee = hasMelee,
            ManyBody = !anyBoss && run.Many,
        };
        otherArm = false;
        if (!anyBoss && !cin.HasMelee && cin.Mine == 1)
        {
            if (hasOtherArm.HasValue) cin.HasOtherArm = hasOtherArm.Value;
            else { try { cin.HasOtherArm = AICombatArms.Ranged(server, player, out _); } catch { } }
            otherArm = cin.HasOtherArm;
            if (!cin.HasOtherArm) { try { cin.HasOddArm = AICombatArms.OddArm(server, player); } catch { } }
        }
        return AICombatHandoff.CategoryOf(cin);
    }

    // 원거리 R1 (전투 전종 설계 4.3 rows 1 · 10, design-2c 3.2 · 3.3): the ranged pick and the weapon mode at the take. I cannot walk to it:
    // its reach kind (AIEdge.ReachOf — my way to its tile) is neither Open nor Door. The line: Core/AICombatFire.FireLine over the walk map.
    private static void CombatScriptRangedTake(World server, Entity player, float now, CombatScriptRun run)
    {
        var st = run.St; var P = CombatScriptParams.Default;
        st.RangedSlot = -1; st.Ranged = false; st.RangedLast = false; st.RangedWhy = ""; st.RangedRecoil = 0f; st.RangedFirst = false; st.SwitchBacks = 0;
        if (run.Mine.Count != 1) return;
        var sense = AICombatSense.Cur;
        sense.By.TryGetValue(run.Held, out var foe);
        bool hasMelee = st.MeleeSlot >= 0;
        var arms = AICombatArms.ReadRanged(server, player);
        int k = AICombatFire.PickRanged(arms, P, out _);
        var cat = CombatScriptCategoryOf(server, player, run, hasMelee, k >= 0, out _);
        if (k < 0) return;
        bool unreachable = false; string reach = "-"; var line = new FireLineOut { Open = true, Why = "" };
        var ti = new AICombatFire.TakeIn { Cat = cat, HasMelee = hasMelee, HasRanged = true, RangedOn = P.RangedOn };
        if (foe != null)
        {
            if (hasMelee)
            {
                var r = AIEdge.ReachOf(server, player, AIEdge.EnemyTile(server, foe.Pos), foe.Id, foe.E);
                reach = r.kind.ToString(); unreachable = r.kind != ReachKind.Open && r.kind != ReachKind.Door;
            }
            AICombatSense.Ground(server, player, sense, now); line = CombatScriptSkill.FireLineOf(server, player, sense, foe, st.Fire, now);
            // 원거리 R2 (4.3): the reckoning of this enemy with the melee weapon (row 2 one swing; row 5 the hits I can take), its walk and reach
            var f = AICombatRules.Of(server, player, foe, sense, st, now);
            ti.OneSwing = f.Ok && f.HitsToKill == 1 && hasMelee;
            ti.Careful = f.Ok && AICombatFire.Careful(f.HitsICanTake, P);
            ti.Dist = foe.Dist; ti.Chase = foe.Kind != null && foe.Kind.Chase > 0f ? foe.Kind.Chase : P.FoeChaseFallback; ti.Reach = foe.Kind != null && foe.Kind.Reach > 0f ? foe.Kind.Reach : P.FoeReachFallback;
            ti.Slow = foe.Kind != null && AICombatFire.KeepsOff(foe.Kind.Chase, P.Walk, foe.Kind.Range || foe.Kind.RangeMax > 0f, P);
        }
        ti.Unreachable = unreachable; ti.LineOpen = line.Open;
        var mode = AICombatFire.TakeMode(ti, P, out string why);
        if (mode == CombatWeaponMode.None) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT ranged take fight=#{st.FightN} e={st.HeldId} cat={AICombatHandoff.Word(cat)} mode=None why={why} — not R1/R2's (the flight as P2)"); return; }
        // 원거리 R2: the ranged weapon is kept beside the melee one (the switch, the charge body's Keep shots)
        st.RangedSlot = AICombatArms.PickRanged(server, player, st, why, out var arm);
        if (st.RangedSlot < 0) return;
        st.RangedRecoil = arm.Recoil; st.RangedWhy = why;
        st.RangedFirst = cat == CombatFightCategory.Melee1 && hasMelee && (why == "first" || why == "first:near");   // design-2c 5.5: ranged first, back to it when far (E1)
        st.Ranged = mode == CombatWeaponMode.Ranged;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT wield fight=#{st.FightN} to={(st.Ranged ? "ranged" : "melee")} why={why} {(st.Ranged ? "slot" + st.RangedSlot + ":" + arm.Id : "slot" + st.MeleeSlot)} ranged=slot{st.RangedSlot}:{arm.Id} melee={(hasMelee ? "slot" + st.MeleeSlot : "-")} cat={AICombatHandoff.Word(cat)} reach={reach} line {line.Text()} d={(foe != null ? foe.Dist.ToString("F1") : "-")} chase={ti.Chase:F1} switchTiles={AICombatFire.SwitchTiles(0f, 0f, ti.Chase, ti.Reach, P):F1} firstShotMin={AICombatFire.FirstShotMin(ti.Chase, ti.Reach, P):F1} slow={(ti.Slow ? 1 : 0)} careful={(ti.Careful ? 1 : 0)} oneSwing={(ti.OneSwing ? 1 : 0)} (원거리 R2 4.3)");
    }

    // Picks the nearest threat targeting this character as the initial target for the many body.
    private static Entity CombatScriptNearestMine(CombatScriptRun run)
    {
        var sense = AICombatSense.Cur; Entity best = run.MineEntity; float bd = float.MaxValue;
        foreach (var e in run.MineFoes) if (sense.By.TryGetValue(e, out var f) && f.Dist < bd) { bd = f.Dist; best = e; }
        return best;
    }
    // the take's ranged weapon (instead of CombatScriptRangedTake, which is 1:1's): the pick, RangedWhy "many" (no first / unreachable branch)
    // the many body's take: ⑥r with the ranged weapon (run.ManyRanged and one picked), else ⑥m with the melee pick (or none: the no-melee flight)
    private static void CombatScriptManyTake(World server, Entity player, CombatScriptRun run)
    {
        var st = run.St;
        st.RangedSlot = -1; st.Ranged = false; st.RangedLast = false; st.RangedWhy = ""; st.RangedRecoil = 0f; st.RangedFirst = false; st.SwitchBacks = 0;
        string arm = "";
        if (run.ManyRanged)
        {
            st.RangedSlot = AICombatArms.PickRanged(server, player, st, "many", out var a);
            if (st.RangedSlot >= 0) { st.Ranged = true; st.RangedWhy = "many"; st.RangedRecoil = a.Recoil; arm = a.Id.ToString(); }
        }
        var kinds = new List<ManyThreat>(run.Mine.Count);
        foreach (var t in run.Mine) kinds.Add(new ManyThreat { Kind = AICombatMany.KindOf(t) });
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many take fight=#{st.FightN} foes={run.Mine.Count} kinds={AICombatMany.KindsText(kinds)} weapon={(st.Ranged ? $"slot{st.RangedSlot}:{arm}" : "melee")} melee={(st.MeleeSlot >= 0 ? "slot" + st.MeleeSlot : "-")} why='{run.ManyWhy}' ({(st.Ranged ? "⑥r" : "⑥m")})");
    }
    // the engage's health row with the worst one hit of all that target me (AICombatRules.LeaveCheck — the same reckoning as the escape's)
    private static void CombatScriptManyEngage(World server, Entity player, float now, CombatScriptRun run, ref bool pass, ref string passWhy, ref bool flee, ref bool fleeHealth, ref bool fleeUnwinnable, ref string fleeFoeName)
    {
        if (run.St.BaseFight) return;
        var sense = AICombatSense.Cur;
        var mine = new List<AICombatSense.Foe>();
        foreach (var e in run.MineFoes) if (sense.By.TryGetValue(e, out var f) && f.Kind != null) mine.Add(f);
        var lc = AICombatRules.LeaveCheck(server, player, sense, mine, ix => run.SeenBy.TryGetValue(ix, out int v) ? v : 0, now, true);   // 검수 1 사소 4: the swings summed (R1)
        if (lc.HitsICanTake != int.MaxValue) run.St.HitsICanTakeNow = lc.HitsICanTake;
        bool recLeave = false; int maxHp = 0;
        if (!lc.Leave && run.RecoveryWait && lc.OneHit > 0)
        {
            var em = server.EntityManager;
            if (em.HasComponent<HealthCD>(player)) maxHp = AIExperience.MaxHp(em, player, em.GetComponentData<HealthCD>(player));
            int maxHict = maxHp > 0 ? AICombatFacts.HitsICanTake(maxHp, lc.OneHit) : int.MaxValue;
            float hpRatio = maxHp > 0 && lc.Hp > 0 ? lc.Hp / (float)maxHp : 0f;
            var manyP = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
            recLeave = !AICombatDecide.RecoveryAllows(lc.HitsICanTake, maxHict, hpRatio, manyP);
        }
        // 결함 3 (2026-11-26): the stay too — the one hit the take reckoned, to hold against the hits taken (no flight reckoned)
        if (!lc.Leave && !recLeave) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many engage fight=#{run.St.FightN} stay worst={(string.IsNullOrEmpty(lc.Worst) ? "-" : lc.Worst)} oneHit={lc.OneHit} hitsICanTake={lc.HitsICanTake}"); return; }
        sense.By.TryGetValue(run.Held, out var held);
        // 'cannot flee' ④: a ranged chaser would down me in the flight — the health leave stays (taken, the rows say ranged-pursuit)
        bool pursued = AICombatRules.PursuedNow(server, player, sense, run.St, now, ix => run.SeenBy.TryGetValue(ix, out int v) ? v : 0);
        bool canFlee = !pursued && !AICombatRules.CannotFleeNow(sense, run.St, now) && CombatScriptSkill.FleeCanStart(server, player, sense, held, run.St, now);
        // If no safe escape exists, keep control to handle the fight.
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT many engage fight=#{run.St.FightN} leave worst={(string.IsNullOrEmpty(lc.Worst) ? "-" : lc.Worst)} oneHit={lc.OneHit} hitsICanTake={lc.HitsICanTake} sumHitsToKill={lc.HitsToKill} flee={(canFlee ? 1 : 0)}{(canFlee ? "" : pursued ? " — a ranged chaser (④): taken, the fight's rows answer ranged-pursuit" : " — no way to run: taken, the fight's rows answer cannot-flee")} (⑥r 3.10)");
        if (!AICombatMany.EngagePass(lc.Leave || recLeave, canFlee)) return;
        pass = true; fleeHealth = true; flee = true;
        run.St.LeaveRule = recLeave ? "recovery-wait-flee:leave" : "one-hit-down:leave";
        run.St.EngageLeaveRule = run.St.LeaveRule;
        var unwP = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        bool unw = !lc.WorstIsBoss && AICombatDecide.IsUnwinnableFlee(lc.MaxHpHitsICanTake, false, unwP);
        fleeUnwinnable = unw;
        fleeFoeName = unw ? (lc.Worst ?? "") : "";
        if (recLeave)
        {
            Entity worstE = run.Held;
            foreach (var m in mine) if (m.E.Index == lc.WorstId) { worstE = m.E; break; }
            CombatScriptNoteRecoveryFlee(server, player, worstE, lc.Worst ?? "?", lc.Hp, maxHp, lc.HitsICanTake, now);
        }
        passWhy = recLeave ? $"회복 대기 중({lc.Worst} {lc.HitsICanTake}대에 쓰러짐) — 도주" : $"여럿 — 가장 센 한 대({lc.Worst} {lc.OneHit})에 버팀 {lc.HitsICanTake}대 (⑥r 3.10)";
    }

    // Promotes a multi-foe engage flight to Unwinnable when any targeting threat one-shots at full HP.
    private static void CombatScriptManyPromoteUnwinnable(World server, Entity player, float now, CombatScriptRun run, ref bool fleeUnwinnable, ref string fleeFoeName)
    {
        var sense = AICombatSense.Cur;
        var mine = new List<AICombatSense.Foe>();
        foreach (var e in run.MineFoes) if (sense.By.TryGetValue(e, out var f) && f.Kind != null) mine.Add(f);
        if (mine.Count == 0) return;
        var lc = AICombatRules.LeaveCheck(server, player, sense, mine, ix => run.SeenBy.TryGetValue(ix, out int v) ? v : 0, now, false);
        var promP = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        if (!lc.WorstIsBoss && AICombatDecide.IsUnwinnableFlee(lc.MaxHpHitsICanTake, false, promP))
        {
            fleeUnwinnable = true;
            fleeFoeName = lc.Worst ?? "";
        }
    }

    // ---- P1a (전투 전종 설계 개정 2, 3.5.1-3 · 4 · 6 · 7): the leave of a fight the script does not hold, at the heavy observation —
    // judged when the fight is about to be taken and the safety valve says no (a held fight: SafetyHeld, a released one lifted by
    // its leave check), the retake still waits, the first look after an escape (LeaveAsk) asks, or the enemy is a boss. The
    // threats are those read afresh as targeting this character; the one hit is the worst of them (3.5.1-1). A leave:
    //   1. the real weapon pick (PickAtTake: MeleeSlot), 2. the flight planned here (FleeCanStart → PlanFlight; R2-I4) — the rest
    //   of a health flight and the third flight from the same enemy are the same count as the engage's (R2-I3), 3. no way to run:
    //   the 'cannot flee' answer (FightOn / Hold / FleeRetry — never a release, R2-B1). A running eat with the food in
    //   the hand finishing within 0.2 s goes first (the observation is owed again next frame).
    private static CombatObserved CombatScriptLeave(World server, Entity player, float now, CombatScriptRun run, bool taking, CombatSafety safety, bool retakeWaits)
    {
        var P = CombatScriptParams.Default;
        var st = run.St; var sense = AICombatSense.Cur;
        var none = new CombatObserved { FightOn = AICombatChoices.On, FightN = AICombatChoices.N, Threats = run.Threats.Count, Mine = run.Mine.Count, Safety = safety };
        bool ask = st.LeaveAsk; st.LeaveAsk = false;
        if (safety == CombatSafety.NotYet || run.Mine.Count == 0) return none;
        // 검수 1 I4: a boss among those that target me comes before their count — the boss's flight (with its category as one)
        int bossAt = AICombatBoss.FirstDisallowedBossIndex(run.Mine);
        bool boss = bossAt >= 0 && bossAt < run.MineFoes.Count;
        // While in charge, promote once when a boss joins (including while already fleeing/retrying).
        if (!taking && !(boss && st.FightN == AICombatChoices.N && !st.BossFlee)) return none;
        if (boss && AICombatBoss.AllBossesAllowed(run.Mine)) return none;
        if (!boss && st.BaseFight) return none;
        run.BossName = boss ? run.Mine[bossAt].Name : null;
        if (!(boss || safety != CombatSafety.Ok || retakeWaits || ask)) return none;
        var mine = new List<AICombatSense.Foe>();
        foreach (var e in run.MineFoes) if (sense.By.TryGetValue(e, out var f) && f.Kind != null) mine.Add(f);
        var lc = AICombatRules.LeaveCheck(server, player, sense, mine, ix => run.SeenBy.TryGetValue(ix, out int v) ? v : 0, now);
        if (!boss && lc.HitsICanTake != int.MaxValue) st.HitsICanTakeNow = lc.HitsICanTake;
        if (!boss && !lc.Leave) return none;
        // A ranged pursuer that would down the character during flight prevents a health leave.
        if (!boss && AICombatRules.PursuedNow(server, player, sense, st, now, ix => run.SeenBy.TryGetValue(ix, out int v) ? v : 0))
        {
            if (!st.PursuedLeaveSaid) { st.PursuedLeaveSaid = true; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT leave-held fight=#{st.FightN} why='{st.PursuedWhy}' rule={lc.Call.Rule} worst={lc.Worst ?? "-"} oneHit={lc.OneHit} hp={lc.Hp} — a health leave from a ranged chaser (④): no flight, the fight goes on as it is ({(taking ? "the take" : "in charge")}, safety={safety})"); }
            return none;
        }
        // 3.5.1-5: an eat about to finish goes first (one frame at a time, LeaveEatWaitSeconds at most)
        if (AIBody.Current is EatSkill es && es.Status == SkillStatus.Running && AICombatScript.LeaveWaitsForEat(true, es.HeldFor(now), P))
        {
            st.ObserveOwed = true; st.LeaveAsk = true;
            if (!run.LeaveEatSaid) { run.LeaveEatSaid = true; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT leave-held fight=#{st.FightN} wait=eat held {es.HeldFor(now):F2}s — the running eat finishes first (3.5.1-5)"); }
            return none;
        }
        // 1. the enemy it is taken against, the real weapon pick
        Entity held = run.MineEntity;
        if (lc.TargetId >= 0) foreach (var f in mine) if (f.E.Index == lc.TargetId) held = f.E;
        if (boss) held = run.MineFoes[bossAt];
        if (boss) run.BossId = run.MineFoes[bossAt].Index;
        // in charge the held enemy and the weapon stay the skill's
        if (taking) { run.Held = held; run.HeldHp = 0; st.HeldId = held.Index; st.MeleeSlot = AICombatArms.PickAtTake(server, player, held, st, now, out run.WeaponName); if (!boss && run.Many) { try { CombatScriptManyTake(server, player, run); } catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: the many take's ranged pick failed (melee: ⑥m)", e); st.Ranged = false; } } }
        if (run.SeenBy.TryGetValue(held.Index, out int seen) && seen > st.OneHitSeen) st.OneHitSeen = seen;
        var cat = CombatScriptCategoryOf(server, player, run, st.MeleeSlot >= 0, null, out _);
        var ans = CombatHandAnswer.Flee; bool retreat = false;
        if (!boss) retreat = AICombatFlee.RetreatFlight(run.HealthEscCountFoe, run.HealthEscFirstAt, run.HealthEscCount, held.Index, now, P);
        string cannot = "";
        if (ans == CombatHandAnswer.Flee && !(boss && !taking && (st.Fleeing || st.FleeOrder)))
        {
            sense.By.TryGetValue(held, out var hf);
            bool can = !AICombatRules.CannotFleeNow(sense, st, now) && CombatScriptSkill.FleeCanStart(server, player, sense, hf, st, now);
            if (!can) { ans = AICombatHandoff.CannotFleeAnswer(cat, st.HasArm, st.BossFlee); cannot = $" cannotFlee=1('{st.CannotFleeWhy}') answer={ans}"; }
        }
        string why = boss ? $"보스 {run.BossName}: 맞서지 않고 물러남" : $"이탈 규칙 — {lc.Call.Why} (규칙 {lc.Call.Rule}, 맡지 않은 싸움)";
        run.LastPassWhy = $"why='{why}' worst={lc.Worst ?? "-"} oneHit={lc.OneHit} taken src={lc.Src ?? "-"} hp={lc.Hp} hitsICanTake={(lc.HitsICanTake == int.MaxValue ? "?" : lc.HitsICanTake.ToString())} hitsToKill={(lc.HitsToKill == int.MaxValue ? "?" : lc.HitsToKill.ToString())} weapon=slot{st.MeleeSlot}{cannot}";
        string leaveRule = boss ? "boss:leave" : "one-hit-down:leave";
        if (taking)
        {
            if (!st.EngageNoted || st.EndedByEscape)
            {
                try { AICombatRules.NoteLeaveEngage(server, player, now, st, held, leaveRule, boss, why, run.Ep); }
                catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: leave engage note failed", e); }
            }
            st.LeaveRule = leaveRule;
            st.EngageLeaveRule = leaveRule;
            if (!st.EngageNoted) st.EngageRule = leaveRule;
            if (st.HpAtFight < 0) st.HpAtFight = sense.Hp;
        }
        bool unw = !boss && !lc.WorstIsBoss && AICombatDecide.IsUnwinnableFlee(lc.MaxHpHitsICanTake, false, P);
        return new CombatObserved
        {
            FightOn = AICombatChoices.On, FightN = AICombatChoices.N, Threats = run.Threats.Count, Mine = run.Mine.Count, Safety = safety, SafetyWhy = "", Category = cat,
            LeaveNow = true, LeaveWhy = why, LeaveBoss = boss, LeaveAnswer = ans, RetreatToEnd = AICombatScript.LeaveRetreat(retreat, ans),   // 검수 1 I2
            FleeEarlyHealth = !boss, FleeUnwinnable = unw, FleeFoeName = unw ? (lc.Worst ?? "") : "",
            BossAllowNoGrace = boss && !taking && st.BossAllowNoGrace,
            HasBossEntityId = boss,
            BossEntityId = boss ? run.MineFoes[bossAt].Index : -1,
        };
    }

    // design 2.1: while the door-closing tail runs the skill's Tick is not called — a hit that is coming (an enemy in its
    // wind-up or attack with this character inside its zone) or a threat that targets this character within TailCutTiles
    // cuts the tail (the door stays owed); otherwise the close finishes.
    private static bool CombatScriptTailDanger(AICombatSense.Reads sense, CombatScriptRun run)
    {
        var P = CombatScriptParams.Default;
        foreach (var f in sense.Foes)
        {
            if (f.Phase > 0 && f.Dist <= f.Zone) return true;
            if (f.TargetsMe && f.Dist <= P.TailCutTiles && run.Threats.Contains(f.E)) return true;
        }
        return false;
    }

    private static void CombatScriptApplyTakeoverState(CombatScriptRun run, float now)
    {
        var st = run.St;
        if (st.FleeOrder && st.FleeHealth) SetCombatRecoveryWait(true, "engage-health-flee");
        if (st.GuardOnly && !st.BaseFight && run.RecoveryWait) SetCombatRecoveryWait(false, "guard-allows");
        if (!st.NoThreatOnly && !st.FleeOrder && !st.FleeRetry && !st.HoldNoStrike) st.BeginEngageClock(now, CombatScriptMineKeys(run));
    }

    // Executes first-move respawn evacuation (using respawn immunity) or holds motionless when completely boxed in.
    private static bool CombatScriptRespawnEvacuate(World server, Entity player, AICombatSense.Reads sense, CombatScriptRun run, float now)
    {
        var st = run.St;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        bool IsBaseOrLatchedFoe(AICombatSense.Foe sf)
            => (sf.Kind == null || !sf.Kind.Boss)
               && (AIWayLayer.Memory.InBase(sf.Pos.x, sf.Pos.z) || CombatScriptIsBaseFoe(sf.E) || (st != null && st.IsBaseFoe(EntityKey(sf.E))));
        if (cur is CombatScriptSkill activeEvac && st.RespawnEvacuate && st.FleeOrder)
        {
            float evacRange = Settings().combatRange;
            bool hasBaseFoe = false;
            foreach (var sf in sense.Foes)
            {
                if (sf.Dist > evacRange) continue;
                if (IsBaseOrLatchedFoe(sf)) { hasBaseFoe = true; break; }
            }
            if (!hasBaseFoe) return true;
            st.RespawnEvacuate = false;
            st.FleeOrder = false;
            run.RespawnEvacuateDone = true;
            activeEvac.ResetFlightStateForAssist();
            AIPlayerSpikeMod.Log("COMBAT-SCRIPT respawn-evacuate cancel — main-base non-boss foe present");
            return false;
        }
        float range = Settings().combatRange;
        AICombatSense.Foe nearNonBoss = null;
        foreach (var sf in sense.Foes)
        {
            if (sf.Dist > range) continue;
            if (sf.Kind != null && sf.Kind.Boss) continue;
            if (IsBaseOrLatchedFoe(sf)) continue;
            if (nearNonBoss == null || sf.Dist < nearNonBoss.Dist) nearNonBoss = sf;
        }
        bool inDanger = false;
        if (nearNonBoss == null)
        {
            if (AIWayLayer.Memory.InBase(sense.Me.x, sense.Me.z) || !AIWayLayer.Memory.HasFledSpots) return false;
            var policy = AIWayLayer.Memory.ResolveGoalFledPolicy(server, player, Goal.kind, DestApproachOn);
            if (policy.followCloseIgnore) return false;
            if (Goal.kind == GoalKind.Follow || now - run.RespawnDangerCheckAt >= 0.5f)
            {
                run.RespawnDangerCheckAt = now;
                run.RespawnDangerCached = TryActiveDangerSpotLive(server, player, sense.Me.x, sense.Me.z, now, out run.RespawnDangerX, out run.RespawnDangerY, out run.RespawnDangerR,
                    policy.exemptNearDest, policy.allyX, policy.allyY);
            }
            inDanger = run.RespawnDangerCached;
        }
        if (nearNonBoss == null && !inDanger) return false;
        if (now - run.RespawnBoxedCheckAt < 0.5f) return true;
        run.RespawnBoxedCheckAt = now;
        bool prevRespawn = CombatScriptSkill.SetPlanRespawnEvacuate(true);
        CombatFlightPlan plan;
        try
        {
            plan = CombatScriptSkill.PlanFlight(server, player, sense, nearNonBoss, st.FightN, now, awayOnly: true, retreatOnly: false, wide: true, hasAvoidSpot: nearNonBoss == null && inDanger, avoidX: run.RespawnDangerX, avoidY: run.RespawnDangerY, avoidRadius: run.RespawnDangerR);
        }
        finally
        {
            CombatScriptSkill.SetPlanRespawnEvacuate(prevRespawn);
        }
        if (!plan.Ok)
        {
            if (cur != null && !(cur is CombatScriptSkill))
            {
                _applying = true;
                try { AIBody.Stop(server, player, now, "부활 무적 유지: 탈출 경로 없음", hard: true); }
                finally { _applying = false; }
            }
            CombatScriptCancelPendingChoices(st);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT respawn-hold boxed-in why='{plan.Why}' foe={(nearNonBoss != null ? nearNonBoss.Name : "-")} inDanger={(inDanger ? 1 : 0)}");
            return true;
        }
        CombatScriptCancelPendingChoices(st);
        st.RespawnEvacuate = true;
        st.FleeOrder = true;
        st.FleeHealth = false;
        st.FleeEarlyHealth = false;
        st.FleeUnwinnable = false;
        st.FleeFoeName = "";
        st.FleePlanned = plan;
        st.FleeWhy = nearNonBoss != null ? $"부활 직후 위협({nearNonBoss.Name} {nearNonBoss.Dist:F1}칸) 대피" : "부활 직후 활성 위험 구역 대피";
        var skill = new CombatScriptSkill(st, "respawn-evacuate");
        run.Restarting = cur is CombatScriptSkill;
        _applying = true;
        try { AIBody.StartSkill(server, player, skill, now); }
        finally { _applying = false; run.Restarting = false; }
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT respawn-evacuate start to=({plan.Dest.x},{plan.Dest.y}) door={(plan.HasDoor ? 1 : 0)} foe={(nearNonBoss != null ? nearNonBoss.Name : "-")} inDanger={(inDanger ? 1 : 0)}");
        return true;
    }

    private static void CombatScriptStart(World server, Entity player, float now, CombatScriptRun run, string why, AICombatSense.Reads sense)
    {
        var st = run.St;
        var cur = AIBody.Current != null && AIBody.Current.Status == SkillStatus.Running ? AIBody.Current : null;
        if (why == "takeover")
        {
            run.WasKey = cur != null && !(cur is CombatScriptSkill) ? $"{cur.Name}({cur.Key})" : "";
            CombatScriptCancelPendingChoices(st);
            try { AIVitals.NoteChoice(AICombatSwitch.Measure ? $"전투 스크립트(측정: {AICombatSwitch.Plan.Text})" : "전투 스크립트(싸움)"); } catch { }
            st.Tells0 = sense.Measure.Tells; st.Hits0 = sense.Measure.HitsCounted;
            st.TakeX = sense.Me.x; st.TakeY = sense.Me.z;
            // how late the script is: the enemies read every frame before this (the first one within reach of the sense, a wind-up
            // running now). senseTargetsMe is the sense's 0.2 s value (stale at this moment); the valve used the one read now.
            var near = sense.Nearest(f => run.Threats.Contains(f.E));
            string foe = near == null ? "threat not read by the sense yet"
                : $"{near.Id} {near.Dist:F2} tiles phase={near.Phase} left={near.PhaseLeft:F3} cooldownLeft={near.CooldownLeft:F3} senseTargetsMe={(near.TargetsMe ? 1 : 0)} blocked={(near.Blocked ? 1 : 0)} hitMeAgo={(near.HitMeAt > -900f ? (now - near.HitMeAt).ToString("F2") : "-")} zone={near.Zone:F2} zoneOf={AICombatSense.ZoneOf(near, sense)}";
            // 2a-2: the same enemy taken again soon after an escape from it (design 6 / cs-flee: counted)
            run.ReentryNow = AICombatFlee.Reentry(run.LastEscFoe, run.LastEscAt, st.HeldId, now, CombatScriptParams.Default);
            // live-2d1a-2 결함 A (판단): the same charger taken again soon after its fight closed — the place's forced count goes on
            var heldFoe = run.Held != Entity.Null && sense.By.TryGetValue(run.Held, out var hfCarry) ? hfCarry : null;
            if (st.Category == CombatFightCategory.Charge && st.CommitBody.ForcedTotal == 0 && AICombatCommit.CarriesOver(run.CarryFoe, run.CarryAt, st.HeldId, now, CombatScriptSkill.CommitProfileOf(heldFoe)))
            {
                st.CommitBody.Forced = run.CarryForced; st.CommitBody.ForcedTotal = run.CarryForcedTotal; st.CommitBody.Relocations = run.CarryRelocations;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT commit carry fight=#{st.FightN} e={st.HeldId} {now - run.CarryAt:F1}s after its last fight closed: forced {run.CarryForced} (in fight {run.CarryForcedTotal}), relocations {run.CarryRelocations} go on");
            }
            if (run.ReentryNow && (st.FleeOrder || st.FleeRetry))
            {
                run.ReentryNow = false;
                run.FleeReentries++;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT flee-reentry fight=#{st.FightN} e={st.HeldId} {now - run.LastEscAt:F1}s after escaping from it (flee-reentries {run.FleeReentries}) body=flee why='{st.FleeWhy}'");
            }
            if (run.ReentryNow) { run.Reentries++; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT reentry fight=#{st.FightN} e={st.HeldId} {now - run.LastEscAt:F1}s after escaping from it (re-entries {run.Reentries}) body={(st.HoldNoStrike ? "hold" : "fight")}"); }
            CombatScriptApplyTakeoverState(run, now);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT take fight=#{st.FightN} entry='{AICombatChoices.Why}' was={(run.WasKey == "" ? "-" : run.WasKey)} body={(AICombatSwitch.Measure ? "measure:'" + AICombatSwitch.Plan.Text + "'" : st.NoThreatOnly ? "noThreatHurt" : st.FleeOrder ? "flee:'" + st.FleeWhy + "'" : st.HoldNoStrike ? "hold:'cannotflee'" : st.PassAnswer == CombatHandAnswer.FightOn ? "fightOn:'" + run.LastPassWhy + "'" : "fight")} cat={AICombatHandoff.Word(st.Category)} retakes={st.Retakes}{(st.GuardOnly ? " guardOnly=1" : "")}{(st.BaseFight ? " baseFight=1" : "")} weapon=slot{st.MeleeSlot}:{run.WeaponName}{(st.Ranged ? $" ranged=slot{st.RangedSlot}:{st.RangedWhy}" : "")} fightSeenToTake={AIFmt.F(now - st.FightSeenAt, 3)}s waited={(run.WaitSaid ? 1 : 0)} heavyObservations={st.Heavies} mine={run.Mine.Count} others={run.Others} threats=[{string.Join(", ", run.Names)}] myRadius={AIFmt.F(sense.BodyRadiusRead, 2)}(read){(sense.BodyAssumed ? $"→{AIFmt.F(sense.BodyRadius, 2)}(assumed)" : "")} firstEnemyInSense={(sense.FirstFoeAt >= 0f ? AIFmt.F(now - sense.FirstFoeAt, 2) + "s ago" : "-")} foe=[{foe}] {sense.Clock.Text()}");
        }
        else
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT {why} fight=#{st.FightN} (starts {st.Starts}, restarts {st.Restarts}, tail cuts {st.TailCuts}, exceptions {st.Exceptions}){(cur != null ? $" over '{cur.Name}'{(AIBody.TailRunning ? " closing its door" : "")}" : "")}");
        var skill = new CombatScriptSkill(st, why, st.GuardOnly ? run.GuardPlan : null);
        run.SuppressGuardEndSkill = null;
        run.Restarting = cur is CombatScriptSkill;
        _applying = true;   // the skill this one cuts is the brain's own switch: its end asks nothing (as Apply does)
        try { AIBody.StartSkill(server, player, skill, now); }
        finally { _applying = false; run.Restarting = false; }
        if (AIBody.Current == skill)
        {
            run.GapActiveSkill = skill.Key;
            CombatScriptLogGapStart(run, st.FightN, now, skill.Key);
        }
        if (st.EmergencyStopped && !st.EmergencyReported) CombatScriptReportEmergency(server, player, st, run.EmergencyWhy);
        if (st.EmergencyStopped || (st.EmergencyCooldownUntil >= 0f && now < st.EmergencyCooldownUntil)) CombatScriptEnsureEmergencyBack(server, player, now, run);
        if (why == "takeover") CombatScriptTaken(run, st, now, sense.Me.x, sense.Me.z, cur != null && !(cur is CombatScriptSkill) ? cur.Key : "");   // 2a-2 (design 5.3): at the takeover only, not at a restart
        if (AIBody.Current != skill) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT start refused or ended at once (fight=#{st.FightN}, {why}): status {skill.Status} '{skill.Reason}'");
    }

    // From CombatScriptSkill.Cleanup, for every end of the combat skill. The hook's own restart cleans nothing; the fight's
    // end, a release and the switch going off hand the fight back (the brain's own "기술 끝" call follows from OnSkillEnded).
    internal static void CombatScriptSkillEnded(CombatScriptSkill s, float now)
    {
        if (!_cbRuns.TryGetValue(AIAgent.Cur.Id ?? "", out var run) || run.St == null) return;
        var st = run.St;
        if (s != null && s.Why == "respawn-evacuate")
        {
            st.RespawnEvacuate = false; st.FleeOrder = false; st.Fleeing = false;
            return;
        }
        var cause = AICombatScript.EndCause(s.Status == SkillStatus.Done, s.Status == SkillStatus.Failed, s.ThrewException, s.End == SkillEnd.Down, run.Restarting, s.SelfEnd);
        // 1b-2 (measured: 11 of 14 ends were OutsideStop '자기 방어 끝…'): a stop from outside after the fight itself has ended —
        // the no-goal self-defence episode ends the combat mode and then stops the skill — is the fight's end, not an
        // interruption: handed back, no restart
        bool fightOver = cause == CombatEndCause.OutsideStop && !AICombatChoices.On;
        if (fightOver) cause = CombatEndCause.ModeEnded;
        bool wasReleased = st.Released;
        var fx = st.ApplyEnd(cause, CombatScriptParams.Default, now, s.Reason ?? "");
        if (fx.HandBack) S._needEmergency = false;
        if (fx.HandBack || cause == CombatEndCause.Down) CombatScriptDropWalkObservations(s, st);   // 검수 S5: the Down end too
        if (fx.EmergencyReport)
        {
            run.EmergencyWhy = string.IsNullOrEmpty(s.Reason) ? "예외" : s.Reason;
            st.HadEmergencyStop = true;
            st.EmergencyStopWhy = run.EmergencyWhy;
        }
        if (cause == CombatEndCause.OutsideStop && !fx.HandBack)
        {
            var P = CombatScriptParams.Default;
            int burst = AICombatScript.NoteRestartBurst(run.RestartBurstTimes, ref run.RestartBurstStrikes, now, P);
            if (burst == 1)
            {
                run.BurstCooldownUntil = now + P.EmergencyCooldownSeconds;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT burst-cooldown fight=#{st.FightN} strikes={run.RestartBurstStrikes}/{P.MaxRestartBursts}");
            }
            else if (burst == 2)
            {
                run.BurstStopped = true; run.BurstCooldownUntil = -1f;
                st.HadEmergencyStop = true;
                st.EmergencyStopWhy = "외부 중단 반복";
                run.EmergencyWhy = st.EmergencyStopWhy;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT burst-stop fight=#{st.FightN} strikes={run.RestartBurstStrikes}");
            }
        }
        if (cause == CombatEndCause.Down)
        {
            run.ResetBossRetreat();
            if (st.BossAllowed && run.HasBossAttempt)
                AICombatBossRead.NoteAttemptDown(run.BossAttemptId, run.BossAttemptArena, run.BossAttemptEntity);
            AICombatBossRead.ClearActiveBossStatus();
            AICombatBossRead.ClearBossEntryTile();
            run.RecoveryWait = false; run.RecoveryFleeRepeats.Clear(); run.RestartBurstTimes.Clear(); run.RestartBurstStrikes = 0; run.BurstCooldownUntil = -1f; run.BurstStopped = false; run.LastDowns = AIVitals.Downs;
            run.AssistEndSuppressBossId = -1; run.AssistEndSuppressUntil = -1f;
        }
        // 실기 뒤 고침 D: when this end releases the stretch, a flight still on ends now with the value the event's Why will
        // have (the mode's end while running = Escaped, a down = Down, the rest Dropped) — before the round line reads it
        bool releases = AICombatFlee.EndEvent(cause, st.Released, run.Ep.Escaped, run.Ep.Fleeing, CombatScriptAllKilled(run, st), out var endWhy);
        if (releases && run.Ep.Open && run.Ep.FlightOn) CombatScriptFlightOver(run, AICombatFlee.FlightEndFor(endWhy), "기술 끝 " + cause + (string.IsNullOrEmpty(s.Reason) ? "" : ": " + s.Reason), now, "skill end " + cause);
        st.Fleeing = false;
        if (cause != CombatEndCause.HookRestart && st.Category == CombatFightCategory.Charge && st.HeldId >= 0) { run.CarryFoe = st.HeldId; run.CarryAt = now; run.CarryForced = st.CommitBody.Forced; run.CarryForcedTotal = st.CommitBody.ForcedTotal; run.CarryRelocations = st.CommitBody.Relocations; }   // live-2d1a-2 결함 A
        float held = st.TookAt >= 0f ? now - st.TookAt : 0f;
        var gc = AICombatSense.Cur.GroundCost;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT end fight=#{st.FightN} cause={cause} after {now - s.StartTime:F1}s status={s.Status} reason='{s.Reason}'{(fightOver ? " (the fight had ended before this stop: counted as its end)" : "")} handBack={(fx.HandBack ? 1 : 0)} (starts {st.Starts}, restarts {st.Restarts}, tail cuts {st.TailCuts}, exceptions {st.Exceptions}) observations: heavy={st.Heavies} light={st.Lights} in {held:F1}s held ({(held > 0.5f ? (st.Heavies / held).ToString("F2") : "-")} heavy/s) heavyBy=[{CombatScriptHeavyBy(run)}] groundReads={gc.Calls} ({(held > 0.5f ? (gc.Calls / held).ToString("F1") : "-")}/s, mean {gc.Mean:F3}ms, max {gc.Max:F3}ms, failed {AICombatSense.Cur.Ground.Fails}){(st.Released && !wasReleased ? $" — released: {st.ReleaseWhy}" : "")}");
        if (cause == CombatEndCause.ModeEnded || cause == CombatEndCause.Down) CombatScriptLogGapEnd(run, st.FightN, now);
        if (cause != CombatEndCause.HookRestart)
        {
            try
            {
                var sense = AICombatSense.Cur; AICombatSense.SummaryLine(sense, $"fight #{st.FightN} {cause}"); AICombatSense.CostLine(sense, now, "skill end");
                // the round line when the fight is over for the script (not when the hook will start the skill again)
                // 2c-p: not at a safety hold's end — the script may take the fight again; the round line comes at the fight's end
                // P1a (3.5.1-6): not at an escape's end either — the fight goes on (a new take may follow); its round line at its end
                if ((cause != CombatEndCause.OutsideStop && cause != CombatEndCause.Exception || st.Released) && !(cause == CombatEndCause.Released && st.EndedByEscape) && !(cause == CombatEndCause.Released && st.SafetyHeld && !st.Released) && cause != CombatEndCause.Down) CombatScriptRound(run, st, sense, now, cause.ToString());
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: summary failed", e); }
        }
        // 2a-2 (design 5.3, 9.6-7): the one Released of this held stretch when the skill's end is the fight's end for the
        // script — none at the hook's own restart, an outside stop it restarts, a first exception
        if (AICombatFlee.EndEvent(cause, st.Released, run.Ep.Escaped, run.Ep.Fleeing, CombatScriptAllKilled(run, st), out var rwhy)) CombatScriptReleased(run, rwhy, "skill end " + cause);
    }

    private static bool CombatScriptCheckEmergencyAutoClear(World server, Entity player, CombatScriptRun run, float now)
    {
        if (run == null || run.St == null) return false;
        var st = run.St;
        if (!st.EmergencyStopped && !run.BurstStopped) return false;
        var o = AIObservation.Take(server, player, false);
        bool threat = AIEdge.ObserveAnyThreat(server, player, o.enemies, Settings().combatRange) || CombatScriptRangedOpenAny(AICombatSense.Cur, now);
        bool on = AICombatChoices.Observe(server, threat, now, "emergency");
        if (on) return false;
        st.EmergencyStopped = false;
        run.BurstStopped = false;
        run.RestartBurstStrikes = 0;
        run.RestartBurstTimes.Clear();
        run.BurstCooldownUntil = -1f;
        SyncCombatModeOff();
        return true;
    }

    // Lightweight emergency back-off skill: does not use AICombatSense; backs away from nearest EnemyCD
    // and polls combat end every 0.5s while EmergencyStopped or BurstStopped. Not included in SkillMine so cooldown expiry restarts CombatScriptSkill.
    private sealed class CombatEmergencyBackSkill : AISkill
    {
        private readonly CombatScriptRun _run;
        private readonly CombatScriptState _st;
        private float _lastCheckAt = -99f;

        public CombatEmergencyBackSkill(CombatScriptRun run)
        {
            Name = "전투 비상 뒷걸음";
            Key = "combat_emergency_back";
            _run = run;
            _st = run.St;
        }

        public override bool Start(World server, Entity player, float now) => true;

        public override BodyInput Tick(World server, Entity player, float now)
        {
            try
            {
                if (!AICombatChoices.On || CombatModeNumber != _st.FightN)
                {
                    if (_st.EmergencyStopped || _run.BurstStopped)
                    {
                        _st.EmergencyStopped = false;
                        _run.BurstStopped = false;
                        _run.RestartBurstStrikes = 0;
                        _run.RestartBurstTimes.Clear();
                        _run.BurstCooldownUntil = -1f;
                        SyncCombatModeOff();
                    }
                    return Finish(SkillStatus.Done, "전투 모드 끝");
                }
                if ((_st.EmergencyStopped || _run.BurstStopped) && now - _lastCheckAt >= 0.5f)
                {
                    _lastCheckAt = now;
                    try
                    {
                        if (CombatScriptCheckEmergencyAutoClear(server, player, _run, now))
                            return Finish(SkillStatus.Done, "비상 정지 자동 해제(전투 종료)");
                    }
                    catch { }
                }
                var em = server.EntityManager;
                if (!em.Exists(player) || !em.HasComponent<LocalTransform>(player)) return BodyInput.Idle;
                float3 me = em.GetComponentData<LocalTransform>(player).Position;
                float bestSq = float.MaxValue;
                float3 bestPos = float3.zero;
                bool found = false;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
                using (var ents = q.ToEntityArray(Allocator.Temp))
                using (var hps = q.ToComponentDataArray<HealthCD>(Allocator.Temp))
                using (var xfs = q.ToComponentDataArray<LocalTransform>(Allocator.Temp))
                {
                    for (int k = 0; k < hps.Length; k++)
                    {
                        if (hps[k].health <= 0) continue;
                        if (k < ents.Length && !AIEnemyFilter.IsHostileEnemy(em, ents[k], player)) continue;
                        float dx = me.x - xfs[k].Position.x, dz = me.z - xfs[k].Position.z;
                        float sq = dx * dx + dz * dz;
                        if (sq < bestSq) { bestSq = sq; bestPos = xfs[k].Position; found = true; }
                    }
                }
                if (!found) return BodyInput.Idle;
                if (!AICombatScript.EmergencyBackDir(me.x, me.z, bestPos.x, bestPos.z, out float mx, out float my))
                    return BodyInput.Idle;
                return new BodyInput { move = new float2(mx, my), face = new float2(-mx, -my) };
            }
            catch
            {
                return BodyInput.Idle;
            }
        }
    }
}
