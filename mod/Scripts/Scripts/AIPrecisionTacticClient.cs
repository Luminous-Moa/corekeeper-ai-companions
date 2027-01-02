using System;
using System.Collections.Generic;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.Networking;

internal static class AIPrecisionTacticClient
{
    internal sealed class State
    {
        internal readonly PrecisionTacticBook Book = new PrecisionTacticBook();
        internal readonly List<PrecisionChoice> RawChoices = new List<PrecisionChoice>(16);
        internal readonly List<(int key, float3 pos, bool alive)> OtherPlayers = new List<(int, float3, bool)>(4);
        internal readonly List<PrecisionChoice> Choices = new List<PrecisionChoice>(8);
        internal readonly List<AICombatSense.Foe> Foes = new List<AICombatSense.Foe>();
        internal readonly List<AIHazardStep.NonCombatTellThreat> Tells = new List<AIHazardStep.NonCombatTellThreat>();
        internal readonly List<LiveProjectile> Shots = new List<LiveProjectile>();
        private int _readerFrame = -1;
        private AITileReader _contReader;
        internal AITileReader ContinuousReader(World server)
        {
            int frame = UnityEngine.Time.frameCount;
            if (_readerFrame != frame)
            {
                _contReader = new AITileReader(server);
                _readerFrame = frame;
            }
            return _contReader;
        }

        internal UnityWebRequest Request;
        internal bool Slip, BossSlot, Returning;
        internal bool SpreadActive, SawThreat;
        internal float SpreadCooldownUntil;
        internal float PauseSince = -1f;
        internal PrecisionChoice Previous;
        internal float PreviewAt = -1f;
        internal bool PreviewMovingAlong;
        internal int PreviewThreats;
        internal AISkill Move;
        internal PrecisionCode MoveCode;
        internal bool MovingAlong(AISkill current)
            => current != null && current != Move && current.Status == SkillStatus.Running
                && (current.IsWalkSkill || current is FollowSkill || current is WarpSkill);

        private readonly List<(PrecisionCode code, int2 tile, float until)> _failed = new List<(PrecisionCode, int2, float)>();

        internal void NoteMoveFailure(float now)
        {
            if (Move == null || Move.Status != SkillStatus.Failed) return;
            _failed.Add((MoveCode, Destination, now + 2.5f));
            Move = null;
        }

        internal bool Cooling(PrecisionCode code, int2 tile, float now)
        {
            for (int i = _failed.Count - 1; i >= 0; i--)
            {
                var failed = _failed[i];
                if (now >= failed.until) _failed.RemoveAt(i);
                else if (failed.code == code && failed.tile.Equals(tile)) return true;
            }
            return false;
        }

        internal World MoveServer;
        internal Entity MovePlayer;
        internal void StopMove()
        {
            if (Move != null && Move == AIBody.PeekCurrent() && Move.Status == SkillStatus.Running && MoveServer.IsCreated)
                AIBody.Stop(MoveServer, MovePlayer, UnityEngine.Time.realtimeSinceStartup, "정밀행동 종료");
            Move = null;
        }
        internal int2 Destination;
        internal string AllyNote;
    }

    static AIPrecisionTacticClient()
    {
        AIPrecisionTacticRuntime.Abort = AbortForAgent;
        AIPrecisionTacticRuntime.CombatModeChanged = OnCombatModeChanged;
        AIPrecisionTacticRuntime.OnPlanSuccess = PlanSuccess;
        AIPrecisionTacticRuntime.IsLure = IsLure;
        AIPrecisionTacticRuntime.SlipPast = () => Peek?.Slip == true;
    }
    internal static State Peek => AIAgent.InScope?.Peek<State>(AISlot.PrecisionTactic);
    internal static State Current => AIAgent.Cur.Get<State>(AISlot.PrecisionTactic);
    internal static void PlanSuccess() => Peek?.Book.PlanSuccess();

    private static void EndSpread(State s, float now)
    {
        s.SpreadActive = false;
        if (s.Previous.Code != PrecisionCode.SpreadAlly && s.Book.Current.Code != PrecisionCode.SpreadAlly) return;
        s.SpreadCooldownUntil = math.max(s.SpreadCooldownUntil, now + PrecisionSpread.CooldownSeconds);
        if (s.Book.Current.Code == PrecisionCode.SpreadAlly) s.Book.Expire(now);
        if (s.Previous.Code == PrecisionCode.SpreadAlly) s.Previous = default;
    }

    private static void AbortForAgent(string id, string why = "abort")
    {
        var a = AIAgent.ById(id);
        var s = a?.Peek<State>(AISlot.PrecisionTactic);
        if (s == null) return;
        Close(s, why, id, s.Book.AskId);
        float now = UnityEngine.Time.realtimeSinceStartup;
        EndSpread(s, now);
        bool preserveCooldown = why == "tactic-changed" && AIPlanner.Precision?.Active != null && s.SpreadCooldownUntil > now;
        a.Slots[AISlot.PrecisionTactic] = preserveCooldown ? new State { SpreadCooldownUntil = s.SpreadCooldownUntil } : null;
        if (a == AIAgent.InScope) s.StopMove();
    }

    private static void OnCombatModeChanged(bool inCombat)
    {
        var s = Peek;
        if (s == null) return;
        if (!inCombat) EndSpread(s, UnityEngine.Time.realtimeSinceStartup);
        if (!s.Book.HasPending || s.Book.PendingCombat == inCombat) return;
        s.Book.CancelPending();
        Close(s, "context-changed", AIAgent.Cur.Id, s.Book.AskId);
    }

    private static void Close(State s, string why = null, string agentId = null, int askId = 0)
    {
        if (s.Request == null) return;
        if (!s.Request.isDone)
        {
            s.Request.Abort();
            if (why != null)
            {
                int ms = (int)((UnityEngine.Time.realtimeSinceStartup - s.Book.SentAt) * 1000f);
                AIPlayerSpikeMod.Log($"PRECISION-TACTIC @{agentId} ask={askId} abort why={why} {ms}ms");
            }
        }
        s.Request.Dispose();
        s.Request = null;
    }

    internal static bool IsLure(CombatEntityKey key)
    {
        var choice = Peek?.Book.Current ?? default;
        return choice.Code == PrecisionCode.PokeLure && choice.Target.Foe == key;
    }

    internal static void LureFired(float now)
    {
        var s = Peek;
        if (s == null) return;
        s.Book.LastActionNote = s.Book.Current.Text + " 완료";
        s.Returning = AIPlanner.Precision?.Active?.HasAnchor == true;
        s.Book.Expire(now);
        AIPrecisionClaimLedger.ReleaseMember(AIAgent.Cur.Id);
    }

    // Entry and execution use the same safe steps for this frame.
    internal static bool HasOpenPassage(World server, Entity player, AICombatSense.Reads sense, float now, SurfacePrecisionTactic tactic)
    {
        var s = Peek;
        if (s == null || !s.Book.IsModelApproved(PrecisionCode.SlipPast, now)) return false;
        s.NoteMoveFailure(now);
        s.PreviewMovingAlong = s.MovingAlong(AIBody.Current);
        s.PreviewThreats = BuildChoices(s, server, player, sense, now, tactic, sense.Foes, false,
            !s.PreviewMovingAlong, null, null, default, false, s.PreviewMovingAlong);
        s.PreviewAt = now;
        return PrecisionTacticBook.RevalidateChoice(s.Book.Current, s.RawChoices).Code == PrecisionCode.SlipPast;
    }

    internal static PrecisionChoice Tick(World server, Entity player, AICombatSense.Reads sense, float now,
        string mode, List<AICombatSense.Foe> candidates, bool guard, bool canHoe, Func<float2, bool> shotClear,
        AICombatSense.Foe boss = null, BossFrameIn frame = default, bool meleeWindow = false, bool movingAlong = false)
    {
        var store = AIPlanner.Precision;
        if (store?.Active == null) return default;
        var s = Current;
        var book = s.Book;
        var agent = AIAgent.Cur;
        int rev = AIBrain.GoalRevision, down = AIPlanner.PrecisionDownSeq;
        string world = AIPlayerSpikeMod.WorldId ?? "";
        bool inCombat = AICombatChoices.On;
        if (book.HasPending && !book.MatchesPending(world, rev, store.TacticSeq, down, inCombat))
        {
            book.CancelPending();
            Close(s, "context-changed", agent.Id, book.AskId);
        }
        int threats = !inCombat && s.PreviewAt == now && s.PreviewMovingAlong == movingAlong ? s.PreviewThreats
            : BuildChoices(s, server, player, sense, now, store.Active, candidates, guard, canHoe, shotClear, boss, frame, meleeWindow, movingAlong);
        if (s.Request != null && (s.Request.isDone || now - book.SentAt >= 2.5f))
        {
            var req = s.Request;
            var d = req.isDone && req.responseCode == 200 ? ExpJson.Parse(req.downloadHandler.text) as Dictionary<string, object> : null;
            string error = req.responseCode == 409 ? "busy" : d == null ? "timeout" : ExpJson.GetS(d, "error");
            string id = ExpJson.GetS(d, "id");
            int index = id.Length == 2 && id[0] == 'c' ? id[1] - '1' : -1;
            bool matches = d == null || (ExpJson.GetI(d, "goal_rev", -1) == rev && ExpJson.GetI(d, "tactic_seq", -1) == store.TacticSeq);
            int ask = d == null ? book.AskId : ExpJson.GetI(d, "ask_id");
            var outcome = book.CompleteReply(world, matches ? ask : -1, rev, store.TacticSeq, down, index,
                ExpJson.GetS(d, "code"), error, s.RawChoices, now);
            Close(s);
            AIPlayerSpikeMod.Log($"PRECISION-TACTIC @{agent.Id} ask={ask} {outcome} {id} {error} {ExpJson.GetI(d, "ms")}ms");
            if (outcome == PrecisionTacticBook.ReplyOutcome.NotReady)
            {
                AIPlanner.ClearPrecisionTacticOnBridgeNotReady();
                return default;
            }
        }
        if (book.Evaluate(s.RawChoices, s.Choices, threats, now))
        {
            book.BeginRequest(world, rev, store.TacticSeq, down, s.Choices, now, inCombat);
            var tile = AIBody.TileOf(sense.Me);
            int hpPct = sense.PrevMax > 0 ? 100 * sense.Hp / sense.PrevMax : 0;
            int potions = AIBrain.PrecisionPotionCount(server, player, sense.PrevMax);
            string situation = $"{mode} | 내 HP {hpPct}%(물약 {potions}) 위치 ({tile.x},{tile.y}) | 시야 적 {threats}, 투사체 {s.Shots.Count} | {s.AllyNote}직전 동작: {book.LastActionNote}";
            string json = PrecisionTacticJson.SerializeRequest(world, agent.Id, book.AskId, rev, store.TacticSeq, store.CachedReportFact, situation, s.Choices);
            var req = new UnityWebRequest(AIPlanner.BridgeUrl + "/v1/precision-tactic", "POST");
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = 3;
            s.Request = req;
            req.SendWebRequest();
            AIPlayerSpikeMod.Log($"PRECISION-TACTIC @{agent.Id} ask={book.AskId} send mode={mode} choices={s.Choices.Count} threats={threats}");
        }
        if (!book.HasPending) Close(s, book.Current.Code == PrecisionCode.Done ? "done" : "close", agent.Id, book.AskId);
        var pick = book.Current;
        if (pick.Code == PrecisionCode.Done)
        {
            AIPlanner.CompleteActivePrecisionTactic("주변 위협 정리 완료");
            return default;
        }
        if (s.Previous.Code == PrecisionCode.SpreadAlly && pick.Code != PrecisionCode.SpreadAlly) EndSpread(s, now);
        if (pick.Code != PrecisionCode.None && !pick.Same(s.Previous))
            AIPlayerSpikeMod.Log($"PRECISION-TACTIC @{agent.Id} {mode} {pick.Code} {pick.Text}");
        s.Previous = pick;
        if (pick.Code != PrecisionCode.None) book.LastActionNote = pick.Text;
        AIPrecisionClaimLedger.Claim(agent.Id, agent.Name, pick.Target, now);
        return pick;
    }

    private static int BuildChoices(State s, World server, Entity player, AICombatSense.Reads sense, float now,
        SurfacePrecisionTactic tactic, List<AICombatSense.Foe> candidates, bool guard, bool canHoe,
        Func<float2, bool> shotClear, AICombatSense.Foe boss, BossFrameIn frame, bool meleeWindow, bool movingAlong)
    {
        s.RawChoices.Clear();
        s.Choices.Clear();
        var me = sense.Me.xz;
        var here = AIBody.TileOf(sense.Me);
        var P = CombatScriptParams.Default;
        string member = AIAgent.Cur.Id;
        var ground = AICombatSense.Ground(server, player, sense, now);
        AIBrain.ReadUsableCombatArms(server, player, now, out bool melee, out bool ranged);
        bool hoe = AIHoeFloor.HasWorkingHoe(server, player);
        bool inCombat = AICombatChoices.On, moving = !inCombat;
        bool waiting = tactic.Waiting;
        bool hasContHazards = boss == null && AIContinuousHazard.TryGetFrameSnapshot(server, out var contSnap)
            && contSnap != null && contSnap.Count > 0;
        AITileReader contTr = hasContHazards ? s.ContinuousReader(server) : null;
        AICombatBossRead.CollectEnemyProjectiles(server, sense.Me, 18f, s.Shots);
        if (moving) AIBrain.RemoveBlockedProjectiles(server, sense, s.Shots);
        AIBrain.ReadTells(player, sense, true, s.Tells);
        var foes = s.Foes;
        foes.Clear();
        if (boss == null)
        {
            foreach (var f in candidates)
                if (f.Hp > 0 && !AIApproachRules.IsStuckPassed(f.E, now) && AIVision.CanSee(sense.Me, f.Pos.xz)
                    && !AICombatSense.IsBossEntity(server.EntityManager, f.E, f.Id))
                    foes.Add(f);
            foes.Sort(ByDistance);
        }
        else
        {
            foes.Add(boss);
            melee &= frame.HasMelee;
            ranged &= frame.HasRanged;
        }
        var priority = AICombatBossRead.PrecisionTargets;
        int threats = foes.Count + (boss != null ? priority.Count : 0);
        bool danger = threats > 0 || s.Shots.Count > 0;
        float radius = math.max(2f, frame.Spec.SafeRadius - 0.5f);
        var center = new float2(frame.ArenaX, frame.ArenaY);
        bool Inside(int2 tile) => boss == null || math.distance((float2)tile, center) <= radius;
        int2 anchor = tactic.HasAnchor ? tactic.AnchorTile : here;
        if (!Inside(anchor))
            anchor = (int2)math.round(center + math.normalizesafe((float2)anchor - center) * math.max(0f, radius - 0.71f));
        float dist = math.distance(me, (float2)anchor);
        if (dist <= 1.5f) s.Returning = false;
        string Suffix(PrecisionTargetKey key) => AIPrecisionClaimLedger.Suffix(member, key, now);
        int Pack()
        {
            PrecisionChoicePacker.Pack(s.RawChoices, s.Choices, s.Book.Current, 8);
            return threats;
        }
        bool HasRawMoveTile(int2 t) => PrecisionChoicePacker.HasMoveTile(s.RawChoices, t);
        void Add(PrecisionCode code, PrecisionTargetKey key, string text)
            => s.RawChoices.Add(new PrecisionChoice(code, key, text + Suffix(key)));
        void TileRaw(PrecisionCode code, int2 t, string text, PrecisionTargetKind kind = PrecisionTargetKind.SpotTile)
        {
            if (moving && s.Cooling(code, t, now)) return;
            Add(code, new PrecisionTargetKey(kind, t), text);
        }
        bool KnownSpot(int2 t) => !moving || (AITravel.KnownWalkable(t) && !AITravel.KnownDamageFloor(t));
        bool Dry(int2 t) => Inside(t) && ground.IsOpen(t.x, t.y) && !ground.IsSlow(t.x, t.y) && !ground.IsDamageFloor(t.x, t.y)
            && (boss == null
                ? !hasContHazards || !AIContinuousHazard.IsTileInHazard(server, t.x, t.y, contTr, useNonCombatRadius: moving, checkWallOcclusion: true)
                : AICombatBoss.CountHazardsAt(t.x, t.y, frame.Hazards, frame.HazardCount) == 0);
        bool OpenStep(int2 t)
        {
            float2 dir = math.normalizesafe((float2)t - me);
            int2 step = (int2)math.round(me + dir * P.StepLook);
            if (!Dry(step) || (shotClear != null && !shotClear(dir))) return false;
            if (s.Shots.Count > 0 && !AICombatRange.LiveKeepsClear(new V2(me.x, me.y), new V2(dir.x, dir.y),
                P.Walk * sense.MySlow, sense.BodyRadius, s.Shots, hitLagSec: sense.ProjHitLagSec)) return false;
            return s.Tells.Count == 0 || AIHazardStep.Remains(me.x, me.y, dir.x, dir.y, P.Walk * sense.MySlow, 0, ground, s.Tells, P) == 0;
        }

        int2 floor1 = default, floor2 = default;
        int floors = 0;
        if (hoe)
        {
            foreach (var offset in Nearby)
            {
                var t = here + offset;
                if (!AIHoeFloorRules.IsStartInHoeBounds(me, t, 1) || !ground.IsNaturalFloor(t.x, t.y)
                    || !(ground.IsDamageFloor(t.x, t.y) || ground.IsSlow(t.x, t.y))) continue;
                if (floors == 0) { floor1 = t; floors++; }
                else if (math.distance((float2)t, (float2)floor1) > 2f) { floor2 = t; floors++; break; }
            }
        }
        if (danger || inCombat) s.SawThreat = true;
        bool clear = !danger && floors == 0 && (!tactic.HasAnchor || dist <= 1.5f) && s.SawThreat;
        if (s.Book.Done(clear, now))
        {
            var done = new PrecisionChoice(PrecisionCode.Done, default, "주변 위협 정리 및 목표 위치 도달 완료 — 정밀행동 종료");
            s.RawChoices.Add(done);
            s.Choices.Add(done);
            return threats;
        }
        s.AllyNote = "";
        if (!inCombat) s.SpreadActive = false;
        if (!danger && floors == 0 && !waiting && !s.Returning) return threats;

        if (tactic.HasAnchor && dist > 1.5f && (inCombat || (danger && !movingAlong) || waiting || s.Returning)
            && KnownSpot(anchor) && OpenStep(anchor))
        {
            TileRaw(PrecisionCode.MoveSpot, anchor, $"기준 자리 ({anchor.x},{anchor.y}) 쪽으로 이동 (거리 {dist:F1}칸)");
            if (s.Returning && s.RawChoices.Count > 0) return Pack();
        }
        if ((tactic.HasAnchor || waiting) && danger)
        {
            void Hold(int2 t) => TileRaw(PrecisionCode.HoldSpot, t, $"기준 자리 ({t.x},{t.y}) 반경 2칸 사수(추격 멈추고 사거리 안 적만 응사)");
            bool CanHold(int2 t) => KnownSpot(t) && Dry(t) && !HasRawMoveTile(t);
            if (tactic.HasAnchor && dist > 2f)
            {
                if (waiting && CanHold(here)) Hold(here);
            }
            else if (tactic.HasAnchor && !here.Equals(anchor) && CanHold(here)) Hold(here);
            else
            {
                int2 holdBase = tactic.HasAnchor ? anchor : s.Previous.Code == PrecisionCode.HoldSpot ? s.Previous.Target.Tile : here;
                foreach (var offset in Nearby)
                {
                    var t = holdBase + offset;
                    if (!CanHold(t) || (math.distance(me, (float2)t) > 2f && !OpenStep(t))) continue;
                    Hold(t);
                    break;
                }
            }
        }
        if ((s.Shots.Count > 0 || threats > (boss == null ? 0 : 1))
            && (moving || AIBrain.PrecisionSafe(server, player, sense, now)))
        {
            int2 dest = anchor;
            bool route = boss == null && AIBrain.PrecisionRoute(server, player, out dest);
            if (!route) dest = anchor;
            bool hasDest = route || tactic.HasAnchor;
            if (hasDest && Inside(dest) && KnownSpot(dest) && math.distance(me, (float2)dest) > 1.5f
                && !HasRawMoveTile(dest) && OpenStep(dest))
                TileRaw(PrecisionCode.SlipPast, dest, $"교전하지 않고 목표 경로 ({dest.x},{dest.y}) 쪽으로 돌파 이동", PrecisionTargetKind.Step);
            else
            {
                int bestRank = 4;
                int2 best = default;
                foreach (var offset in Nearby)
                {
                    if (offset.Equals(int2.zero)) continue;
                    bool away = foes.Count > 0 && math.dot((float2)offset, me - foes[0].Pos.xz) > 0;
                    if (!away && !(hasDest && math.dot((float2)offset, (float2)dest - me) > 0)) continue;
                    int rank = (away ? 0 : 2) + (math.lengthsq((float2)offset) >= 4f ? 0 : 1);
                    var t = here + offset;
                    if (rank >= bestRank || HasRawMoveTile(t) || !KnownSpot(t) || !Dry(t) || !OpenStep(t)) continue;
                    best = t;
                    bestRank = rank;
                    if (rank == 0) break;
                }
                if (bestRank < 4)
                    TileRaw(PrecisionCode.SlipPast, best, $"교전 멈추고 열린 통로 ({best.x},{best.y})로 이탈", PrecisionTargetKind.Step);
            }
        }
        if (inCombat)
        {
            bool hasAlly = NearestAlly(s, server, player, sense.Me, out string allyName, out float2 allyPos, out float allyDist);
            if (hasAlly && allyDist <= PrecisionSpread.OffDist) s.AllyNote = $"가까운 동료: {allyName} {allyDist:F1}칸 | ";
            bool holdingSpread = s.Book.Current.Code == PrecisionCode.SpreadAlly && s.Book.HasActiveLatch(now);
            var prevTile = s.Book.Current.Target.Tile;
            bool arrived = holdingSpread && math.distance(me, (float2)prevTile) <= PrecisionSpread.ArriveDist;
            if (arrived || !hasAlly || allyDist >= PrecisionSpread.OffDist) s.SpreadActive = false;
            else
            {
                s.SpreadActive = PrecisionSpread.UpdateActive(s.SpreadActive, allyDist, now, s.SpreadCooldownUntil, holdingSpread);
                if (s.SpreadActive)
                {
                    float rangeCap = boss != null ? radius : (AIBrain.CombatScriptActiveState?.Fire.Max(P) ?? P.ShootMaxTiles);
                    bool InRange(int2 t) => foes.Count == 0 || math.distance((float2)t, foes[0].Pos.xz) <= rangeCap;
                    void Spread(int2 t) => TileRaw(PrecisionCode.SpreadAlly, t, $"가까운 동료({allyName}, {allyDist:F1}칸)와 겹치지 않게 ({t.x},{t.y})로 산개");
                    if (holdingSpread && !HasRawMoveTile(prevTile) && Dry(prevTile) && InRange(prevTile)
                        && math.distance((float2)prevTile, allyPos) > allyDist && OpenStep(prevTile))
                        Spread(prevTile);
                    else
                    {
                        float bestMe = float.MaxValue, bestAlly = -1f;
                        int2 bestTile = default;
                        foreach (var offset in SpreadOffsets)
                        {
                            var t = here + offset;
                            if (HasRawMoveTile(t) || !Dry(t) || !InRange(t)) continue;
                            float distMe = math.distance(me, (float2)t), distAlly = math.distance(allyPos, (float2)t);
                            if (!PrecisionSpread.QualifiesTarget(distMe, distAlly, allyDist)
                                || !PrecisionSpread.IsBetterTarget(distMe, distAlly, bestMe, bestAlly) || !OpenStep(t)) continue;
                            bestTile = t;
                            bestMe = distMe;
                            bestAlly = distAlly;
                        }
                        if (bestAlly >= 0f) Spread(bestTile);
                    }
                }
            }
        }
        if (floors > 0 && canHoe && AIBrain.PrecisionHoeReady(server, player))
            for (int i = 0; i < floors; i++)
            {
                var t = i == 0 ? floor1 : floor2;
                TileRaw(PrecisionCode.HoeHazard, t, $"위험 바닥 ({t.x},{t.y}) 일대를 괭이로 긁어 제거", PrecisionTargetKind.TileCluster);
            }

        if (!melee && !ranged) return Pack();
        PrecisionTargetKey Key(AICombatSense.Foe f) => new PrecisionTargetKey(AIBrain.EntityKey(f.E));
        string Label(AICombatSense.Foe f) => $"{f.Name}(#{f.E.Index}, {f.Dist:F1}칸";
        if (boss == null && !guard && ranged)
        {
            float shootMax = AIBrain.CombatScriptActiveState?.Fire.Max(P) ?? P.ShootMaxTiles;
            int Isolation(AICombatSense.Foe f)
            {
                int n = f.TargetsMe || f.TargetsMate ? foes.Count : 0;
                foreach (var other in foes) if (other != f && math.distance(f.Pos.xz, other.Pos.xz) <= 3f) n++;
                return n;
            }
            foes.Sort((a, b) => CompareRank(Isolation(a), Isolation(b), a, b));
            int n = 0;
            foreach (var f in foes)
            {
                if (f.Dist > shootMax || (moving && f.Blocked)) continue;
                Add(PrecisionCode.PokeLure, Key(f), $"{Label(f)}, {(f.TargetsMe || f.TargetsMate ? "교전 중" : "미교전")})에게 원거리 1발 견제 사격해 유인");
                if (++n == 2) break;
            }
            foes.Sort(ByDistance);
        }
        if (!inCombat) return Pack();
        if (melee && (boss == null || meleeWindow))
            for (int i = 0; i < Math.Min(foes.Count, 2); i++)
            {
                var f = foes[i];
                int max = server.EntityManager.GetComponentData<HealthCD>(f.E).maxHealth;
                Add(PrecisionCode.EngageMelee, Key(f), $"{Label(f)}, HP {(max > 0 ? f.Hp * 100 / max : 100)}%)에게 근접 무기로 접근·타격");
            }
        if (ranged)
            for (int i = 0; i < Math.Min(foes.Count, 2); i++)
            {
                var f = foes[i];
                Add(PrecisionCode.EngageRanged, Key(f), $"{Label(f)}, 사선 {(f.Blocked ? "가림" : "열림")})에게 거리 유지하며 원거리 집중 사격");
            }
        if (boss == null && (foes.Count >= 2 || foes.Exists(f => f.TargetsMate)))
        {
            int Rank(AICombatSense.Foe f) => (Suffix(Key(f)).Length > 0 ? 2 : 0) + (f.TargetsMate ? 0 : 1);
            foes.Sort((a, b) => CompareRank(Rank(a), Rank(b), a, b));
            for (int i = 0; i < Math.Min(foes.Count, 3); i++)
            {
                var f = foes[i];
                Add(PrecisionCode.MarkApart, Key(f), $"{Label(f)}{(f.TargetsMate ? ", 동료 공격 중" : "")}) 분산 마크·교전");
            }
            foes.Sort(ByDistance);
        }
        if (boss != null)
        {
            foreach (var p in priority)
            {
                if (p.target.Kind == BossPriorityKind.Add)
                    Add(PrecisionCode.MarkApart, new PrecisionTargetKey(p.key), $"{p.name}(#{p.key.Index}, {p.target.Dist:F1}칸) 분산 마크·교전");
                else
                    Add(PrecisionCode.FocusSummon, new PrecisionTargetKey(p.key), $"소환물·알 {p.name}(#{p.key.Index}, {p.target.Dist:F1}칸) 최우선 파괴");
            }
        }
        else
        {
            int n = 0;
            var em = server.EntityManager;
            foreach (var f in foes)
            {
                if (!em.HasComponent<LarvaHiveEggHatchStateCD>(f.E) && !em.HasComponent<HatchWhenPlayerNearbyStateCD>(f.E)
                    && !em.HasComponent<ExplodeOnImpactWithEntityCD>(f.E)) continue;
                Add(PrecisionCode.FocusSummon, Key(f), $"소환물·알 {Label(f)}) 최우선 파괴");
                if (++n == 3) break;
            }
        }
        return Pack();
    }

    private static bool NearestAlly(State s, World server, Entity player, float3 me,
        out string name, out float2 pos, out float dist)
    {
        AITeammates.CollectOtherPlayers(server, player, s.OtherPlayers);
        int key = -1;
        pos = default;
        dist = float.MaxValue;
        foreach (var other in s.OtherPlayers)
        {
            if (!other.alive || !AIVision.CanSee(me, other.pos.xz)) continue;
            float d = math.distance(me.xz, other.pos.xz);
            if (d >= dist) continue;
            key = other.key;
            pos = other.pos.xz;
            dist = d;
        }
        name = "";
        if (key < 0) return false;
        foreach (var agent in AIAgent.All)
            if (AIPlayerSpikeMod.ServerPlayerOf(agent).Index == key) { name = agent.Name; return true; }
        foreach (var seen in AITeammates.Last)
            if (seen.entity.Index == key) { name = seen.name; return true; }
        name = $"플레이어 #{key}";
        return true;
    }

    private static int CompareRank(int a, int b, AICombatSense.Foe left, AICombatSense.Foe right)
        => a == b ? ByDistance(left, right) : a.CompareTo(b);
    private static int ByDistance(AICombatSense.Foe a, AICombatSense.Foe b)
        => a.Dist == b.Dist ? a.E.Index.CompareTo(b.E.Index) : a.Dist.CompareTo(b.Dist);

    private static readonly List<int2> Nearby = Offsets(0, 3);
    private static readonly List<int2> SpreadOffsets = Offsets(2, 5);
    private static List<int2> Offsets(int min, int max)
    {
        var result = new List<int2>();
        for (int y = -max; y <= max; y++)
            for (int x = -max; x <= max; x++)
            {
                int d2 = x * x + y * y;
                if (d2 >= min * min && d2 <= max * max) result.Add(new int2(x, y));
            }
        result.Sort((a, b) => math.lengthsq((float2)a).CompareTo(math.lengthsq((float2)b)));
        return result;
    }
}
