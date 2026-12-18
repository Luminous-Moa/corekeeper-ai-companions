// AIPlanner.Coop — runtime owner of the world-shared cooperation board (AICoopBoard),
// tick/alert scheduling via AlertEventQueue<CoopAlertEvent>, bidirectional coop/set apply & rollback,
// auto-completion hooks (grave opened / item delivered), and Escort join facts.
using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

public static partial class AIPlanner
{
    public const string CoopTrigger = "coop_update";
    private const float CoopTickIntervalSeconds = 0.5f;
    private const float CoopExpireIntervalSeconds = 1.0f;

    private static readonly AICoopBoard _coopBoard = new AICoopBoard();
    private static float _coopExpireNextAt;
    private static CoopApplyTxn _ansCoopTxn;

    private static void ClearCoopTxn() { _ansCoopTxn = null; }

    private static void ClearCoopEscortAbandon(string requesterId, float maxClosedAt = float.MaxValue)
    {
        if (!string.IsNullOrEmpty(requesterId))
            _coopBoard.ClearEscortAbandon(requesterId, maxClosedAt);
    }

    internal static void ResetCoop()
    {
        _coopBoard.Clear();
        _coopExpireNextAt = 0f;
        _ansCoopTxn = null;
        foreach (var a in AIAgent.All)
        {
            var st = a.Peek<State>(AISlot.Planner);
            if (st != null)
            {
                st.CoopAlert.Clear();
                st._coopNextAt = 0f;
            }
        }
    }

    internal static void CoopMemberLeft(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        _coopBoard.OnMemberLeft(memberId, now);
        var a = AIAgent.ById(memberId);
        var st = a != null ? a.Peek<State>(AISlot.Planner) : null;
        if (st != null)
        {
            st.CoopAlert.Clear();
            st._coopNextAt = 0f;
        }
        AIPlayerSpikeMod.Log($"COOP: member left cleaned up ({memberId})");
    }

    private static List<CoopMemberInfo> CollectOnlineMembers()
    {
        var list = new List<CoopMemberInfo>();
        foreach (var a in AIAgent.All)
        {
            if (AIPlayerSpikeMod.IsJoined(a))
                list.Add(new CoopMemberInfo(a.Id, a.Name));
        }
        return list;
    }

    private static List<string> CollectOnlineIds()
    {
        var list = new List<string>();
        foreach (var a in AIAgent.All)
        {
            if (AIPlayerSpikeMod.IsJoined(a))
                list.Add(a.Id);
        }
        return list;
    }

    private static string ResolveMemberId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var a = AIAgent.Find(raw.Trim());
        return a?.Id;
    }

    private static string ValidateCoopItem(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return AIBrain.TryItemPublic(raw.Trim(), out ObjectID oid, out _) && oid != ObjectID.None
            ? oid.ToString()
            : null;
    }

    private static string MemberNameOf(string id)
    {
        if (string.IsNullOrEmpty(id)) return "";
        return AIAgent.ById(id)?.Name ?? id;
    }

    private static void DrainBoardAlertsToState(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        var ready = _coopBoard.DrainReadyAlerts(memberId, now);
        for (int i = 0; i < ready.Count; i++)
        {
            var ev = ready[i];
            if (ev == null) continue;
            if (ev.TimelineSeq <= 0) ev.TimelineSeq = AITimelineSeq.Next();
            S.CoopAlert.Add(ev);
        }
    }

    internal static void TickCoop(World server, Entity player, float now)
    {
        if (now < S._coopNextAt) return;
        S._coopNextAt = now + CoopTickIntervalSeconds;

        if (now >= _coopExpireNextAt)
        {
            _coopExpireNextAt = now + CoopExpireIntervalSeconds;
            _coopBoard.TickExpire(now, CollectOnlineIds());
        }

        var cur = AIAgent.Cur;
        if (cur == null) return;

        DrainBoardAlertsToState(cur.Id, now);

        if (!AIPlayerSpikeMod.IsJoined(cur) || AITestControl.UpperOff || AITestControl.Held || !Watching || AIBrain.InCombatNow || S.Delivery != null)
            return;

        if (S.CoopAlert.HasPending)
            S.Inbox.Put(new PlanTrigger(CoopTrigger));
    }

    internal static bool CoopSendNow(float now, ref string pendingTrigger, ref float retryAt)
    {
        if (pendingTrigger != CoopTrigger) return true;
        if (!Watching || !S.CoopAlert.HasPending)
        {
            pendingTrigger = null;
            return false;
        }
        if (AIBrain.InCombatNow)
        {
            pendingTrigger = CoopTrigger;
            retryAt = math.max(retryAt, now + 2f);
            return false;
        }
        return true;
    }

    private static bool CoopSendNow(float now)
    {
        string pt = CoopTrigger;
        float ra = _retryAt;
        if (CoopSendNow(now, ref pt, ref ra)) return true;
        if (pt != null) { _pendingTrigger = pt; _retryAt = ra; }
        return false;
    }

    internal static IReadOnlyList<CoopAlertEvent> TakeCoopAlerts(string memberId, float now)
    {
        DrainBoardAlertsToState(memberId, now);
        return S.CoopAlert.Take();
    }

    internal static List<CoopView> CoopSnapshotFor(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId)) return new List<CoopView>();
        return _coopBoard.SnapshotFor(memberId, now, MemberNameOf);
    }

    internal static void OnCoopGraveOpened(string byId, int gx, int gy, float now)
    {
        if (string.IsNullOrEmpty(byId)) return;
        long seq = AITimelineSeq.Next();
        int completed = _coopBoard.OnGraveOpened(byId, gx, gy, now, seq);
        if (completed > 0)
            AIPlayerSpikeMod.Log($"COOP {MemberNameOf(byId)}: auto-completed {completed} escort request(s) via grave opened at ({gx},{gy})");
    }

    internal static void OnCoopItemDelivered(string fromId, string toId, string itemId, int count, float now)
    {
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId) || string.IsNullOrEmpty(itemId) || count <= 0) return;
        long seq = AITimelineSeq.Next();
        string fromName = MemberNameOf(fromId);
        int completed = _coopBoard.OnItemDelivered(fromId, fromName, toId, itemId, count, now, seq);
        if (completed > 0)
            AIPlayerSpikeMod.Log($"COOP {fromName}: auto-completed {completed} help request(s) via give {itemId}x{count} -> {MemberNameOf(toId)}");
    }

    internal static void OnCoopAnswerApplied(string actorId, long timelineSeqAtGather, float now)
    {
        if (string.IsNullOrEmpty(actorId)) return;
        int released = _coopBoard.ReleaseWaitingReply(actorId, timelineSeqAtGather, now);
        if (released > 0)
            AIPlayerSpikeMod.Log($"COOP {MemberNameOf(actorId)}: released {released} waiting completion alert(s) (gatherSeq={timelineSeqAtGather})");
    }

    private static bool TryResolveActiveGrave(World server, string where, out int gx, out int gy)
    {
        gx = 0; gy = 0;
        if (server == null || !server.IsCreated) return false;
        try
        {
            var tracked = AIVitals.TrackedGraves();
            if (tracked == null || tracked.Count == 0) return false;
            var em = server.EntityManager;
            var known = new List<AIGraveRules.Known>(tracked.Count);
            for (int i = 0; i < tracked.Count; i++)
            {
                var t = tracked[i];
                bool gone = t.loss.Gone || (t.grave != Entity.Null && !AIGrave.Alive(em, t.grave));
                known.Add(new AIGraveRules.Known { X = t.loss.GraveX, Y = t.loss.GraveZ, At = t.loss.At, Gone = gone });
            }
            int idx;
            string w = AILifeGoalForm.Text(where);
            if (w != null && AIPlaces.Parse(w, out var pr, out _) && pr.HasTile)
            {
                idx = AIGraveRules.Pick(known, true, pr.X, pr.Y);
                if (idx < 0) return false;
            }
            else
            {
                idx = AIGraveRules.Pick(known, false, 0, 0);
            }
            if (idx >= 0)
            {
                gx = known[idx].X;
                gy = known[idx].Y;
                return true;
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("coop: active grave lookup failed", e); }
        return false;
    }

    private static void ApplyCoop(
        World server,
        Entity player,
        List<CoopInput> inputs,
        string decision,
        List<PlanStep> steps,
        int cut,
        bool talkOnly,
        bool refusedAll,
        float now,
        out bool coopRefusedSet,
        out string coopRefusedWhy)
    {
        _ansCoopTxn = null;
        coopRefusedSet = false;
        coopRefusedWhy = null;
        var cur = AIAgent.Cur;
        if (cur == null || inputs == null || inputs.Count == 0) return;

        _ansCoopTxn = AICoopApply.ApplyBatch(
            _coopBoard,
            cur.Id,
            cur.Name,
            inputs,
            decision,
            steps,
            cut,
            talkOnly,
            refusedAll,
            CollectOnlineMembers(),
            now,
            ResolveMemberId,
            ValidateCoopItem,
            (string w, out int gx, out int gy) => TryResolveActiveGrave(server, w, out gx, out gy),
            AITimelineSeq.Next,
            NoteRejected,
            (op, res) => AIPlayerSpikeMod.Log($"COOP {cur.Name}: {op} [{res.RequestId}] applied"),
            out coopRefusedSet,
            out coopRefusedWhy,
            AITeammates.NormalizeTargetWhere);
    }

    private static void RollbackCoopCommit(float now)
    {
        var txn = _ansCoopTxn;
        _ansCoopTxn = null;
        if (txn == null || !txn.HasCommittedOp) return;
        AICoopApply.RollbackCommit(_coopBoard, txn, now, NoteRejected);
        AIPlayerSpikeMod.Log($"COOP {txn.ActorName}: rolled back accept/start commitment because paired set goal was not accepted");
    }

    internal static string CheckFollowGoal(World server, Entity player, string where)
    {
        if (AITeammates.IsSelf(player, where)) return "자기 자신은 따라갈 수 없음";
        if (!AITeammates.Target(server, player, where, out Entity target, out _, out string targetName, out bool isAi, out _, out _))
            return AITeammates.IsHostToken(where) ? "호스트가 없음" : $"따라갈 대상 '{where}'을(를) 월드에서 찾을 수 없음";
        if (target == player) return "자기 자신은 따라갈 수 없음";
        if (!AITeammates.IsTargetAlive(server, target))
            return $"따라갈 대상 '{(string.IsNullOrEmpty(targetName) ? where : targetName)}'이(가) 쓰러져 있음";
        if (isAi)
        {
            var cur = AIAgent.Cur;
            var peer = AIPlayerSpikeMod.AiAgentOf(target) ?? AIAgent.Find(where);
            if (peer != null && cur != null && peer != cur)
            {
                AIGoal peerGoal;
                using (AIAgent.Enter(peer)) peerGoal = AIGoals.Goal;
                if (peerGoal != null && peerGoal.IsReal && peerGoal.kind == GoalKind.Follow
                    && AICoopApply.StepWhereMatchesMember(peerGoal.where, cur.Id, cur.Name, ResolveMemberId, AITeammates.NormalizeTargetWhere))
                {
                    return $"상호 따라가기 순환 금지: {peer.Name}이(가) 이미 나를 따라가는 중임";
                }
            }
        }
        return null;
    }

    internal static void FillEscortJoinFacts(World server, Entity player, ref MoveRunFacts f, float now)
    {
        if (f == null || f.WorkApproach) return;
        var g = AIBrain.Goal;
        if (g == null || (g.kind != GoalKind.Grave && g.kind != GoalKind.Goto)) return;
        var cur = AIAgent.Cur;
        if (cur == null) return;

        var info = _coopBoard.GetActiveEscortForRequester(cur.Id, MemberNameOf);
        if (info == null || info.EscortJoined) return;

        if (info.PartnerLost || info.PartnerIds == null || info.PartnerIds.Count == 0)
        {
            f.EscortWaitActive = true;
            f.EscortRequestId = info.RequestId;
            f.EscortJoinStartedAt = info.JoinStartedAt;
            f.EscortPartnerLost = true;
            return;
        }

        float3 myPos = AIBody.Pos(server, player);
        var em = server.EntityManager;
        bool partnerLost = false;
        bool allFollowing = true;
        bool anyBusy = false;
        float maxDist = 0f;
        int count = info.PartnerIds.Count;
        var summaryParts = new List<string>(count);

        for (int i = 0; i < count; i++)
        {
            string pid = info.PartnerIds[i];
            string pName = info.PartnerNames != null && i < info.PartnerNames.Count ? info.PartnerNames[i] : MemberNameOf(pid);
            var partner = AIAgent.ById(pid);
            if (partner == null || !AIPlayerSpikeMod.IsJoined(partner))
            {
                partnerLost = true;
                allFollowing = false;
                summaryParts.Add($"{pName}(오프라인)");
                continue;
            }
            Entity pe = AIPlayerSpikeMod.ServerPlayerOf(partner);
            if (pe == Entity.Null || !em.Exists(pe) || !AITeammates.IsTargetAlive(server, pe))
            {
                partnerLost = true;
                allFollowing = false;
                summaryParts.Add($"{pName}(쓰러짐)");
                continue;
            }

            float3 pPos = AIBody.Pos(server, pe);
            float dist = math.distance(myPos.xz, pPos.xz);
            if (dist > maxDist) maxDist = dist;

            bool followingMe = false;
            bool busy = false;
            using (AIAgent.Enter(partner))
            {
                var pg = AIGoals.Goal;
                followingMe = pg != null && pg.IsReal && pg.kind == GoalKind.Follow
                    && AICoopApply.StepWhereMatchesMember(pg.where, cur.Id, cur.Name, ResolveMemberId, AITeammates.NormalizeTargetWhere);
                busy = AIBrain.InCombatNow || S.Delivery != null;
            }
            if (!followingMe) allFollowing = false;
            if (busy) anyBusy = true;
            summaryParts.Add(followingMe ? $"{pName}({dist:F0}칸)" : $"{pName}({(busy ? "전투/보고 중" : "따라가기 전")})");
        }

        bool allJoined = !partnerLost && count > 0 && allFollowing && maxDist <= FollowSafetyRules.EscortJoinRadiusTiles;
        if (allJoined)
        {
            _coopBoard.MarkEscortJoined(info.RequestId);
            f.EscortAllPartnersJoined = true;
            f.EscortWaitActive = false;
            f.EscortRequestId = info.RequestId;
            f.EscortJoinStartedAt = info.JoinStartedAt;
            f.EscortMaxPartnerDist = maxDist;
            AIPlayerSpikeMod.Log($"COOP {cur.Name}: escort [{info.RequestId}] all {count} partner(s) joined within {maxDist:F1} tiles — starting together");
            return;
        }

        f.EscortWaitActive = true;
        f.EscortRequestId = info.RequestId;
        f.EscortJoinStartedAt = info.JoinStartedAt;
        f.EscortAllPartnersFollowing = !partnerLost && allFollowing;
        f.EscortAllPartnersJoined = false;
        f.EscortMaxPartnerDist = maxDist;
        f.EscortAnyPartnerBusy = anyBusy;
        f.EscortPartnerLost = partnerLost;
        f.EscortPartnerSummary = string.Join(", ", summaryParts);
    }
}
