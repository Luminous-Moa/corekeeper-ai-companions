// AIPlanner.Coop — runtime owner of the world-shared cooperation board (AICoopBoard),
// tick/alert scheduling via AlertEventQueue<CoopAlertEvent>, bidirectional coop/set apply & rollback,
// auto-completion hooks (grave opened / item delivered), and progress/proximity notifications.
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

    internal static void ResetCoop()
    {
        _coopBoard.Clear();
        _mentionWake.Clear();
        _coopExpireNextAt = 0f;
        _ansCoopTxn = null;
        foreach (var a in AIAgent.All)
        {
            var st = a.Peek<State>(AISlot.Planner);
            if (st != null)
            {
                st.CoopAlert.Clear();
                st.CoopNotices.Clear();
                st.ItemReceived.Clear();
                st.LightweightWake.Clear();
                st._coopNextAt = 0f;
            }
        }
    }

    internal static void CoopMemberLeft(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        _coopBoard.OnMemberLeft(memberId, now);
        _mentionWake.OnMemberLeftHold(memberId);
        var a = AIAgent.ById(memberId);
        var st = a != null ? a.Peek<State>(AISlot.Planner) : null;
        if (st != null)
        {
            st.CoopAlert.Clear();
            st.CoopNotices.Clear();
            st.ItemReceived.Clear();
            st.LightweightWake.Clear();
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

    private static bool HasCoopParticipant(string memberId)
    {
        var requests = _coopBoard.Requests;
        for (int i = 0; i < requests.Count; i++)
            if (AICoopBoard.ParticipantRole(requests[i], memberId) != "") return true;
        return false;
    }

    private static List<CoopView> RefreshCoop(World server, string memberId, float now,
        bool gathering, out CoopNoticeBatch batch)
    {
        batch = null;
        DrainBoardAlertsToState(memberId, now);
        List<CoopView> views = null;
        if (gathering || HasCoopParticipant(memberId))
        {
            try
            {
                views = BuildCoopViews(server, memberId, now);
                batch = S.CoopNotices.Refresh(memberId, views);
            }
            catch (Exception e)
            {
                AIPlayerSpikeMod.LogError("planner: coop progress failed", e);
                views = new List<CoopView>();
            }
        }
        else S.CoopNotices.Clear();

        if (S.Delivery == null && (S.CoopAlert.HasPending || batch?.Count > 0))
            ReplaceCoopProgress(memberId, batch?.Notices, now);
        return views;
    }

    private static bool SupersededCoopAlert(CoopAlertEvent ev, string memberId)
    {
        var req = _coopBoard.FindRequest(ev.RequestId);
        if (ev.EventKind == "opened") return req == null || !req.CanAcceptMore();
        if (ev.EventKind == "notified" || ev.EventKind == "grave_opened" || ev.EventKind == "revived")
            return req == null || req.State != CoopState.Active
                || (!string.Equals(req.ById, memberId, StringComparison.Ordinal) && !req.IsPartner(memberId));
        if (ev.EventKind == "chat_wake")
            return req == null || req.State != CoopState.Active
                || (!string.Equals(req.ById, memberId, StringComparison.Ordinal) && !req.IsPartner(memberId))
                || !IsPureHeldWatch(AIAgent.ById(memberId));
        return (ev.EventKind == "accepted" || ev.EventKind == "proposed")
            && req?.IsClosed == true;
    }

    private static string CoopNoticeReason(CoopNotice notice, string actor)
    {
        switch (notice.Kind)
        {
            case "down": return actor + " 쓰러짐";
            case "straggle":
                string tail = !string.IsNullOrEmpty(notice.Detail)
                    ? $"({notice.Dist}칸, {notice.Detail})"
                    : notice.Dist > 0 ? $"({notice.Dist}칸)" : "";
                return actor + " 동행에서 멀리 떨어짐" + tail;
            case "near_arrival": return actor + " 근처 도착";
            default: return actor + " 진행 상태 변경";
        }
    }

    private static void ReplaceCoopProgress(string memberId, List<CoopNotice> notices, float now)
    {
        var old = S.CoopAlert.Pending;
        var pending = new List<CoopAlertEvent>();
        foreach (var ev in old)
            if (ev.EventKind != "progress" && !SupersededCoopAlert(ev, memberId)) pending.Add(ev);
        if (notices != null)
        {
            string targetReqId = null;
            foreach (var notice in notices)
            {
                string id = notice.RequestId;
                if (targetReqId == null)
                {
                    var req0 = _coopBoard.FindRequest(id);
                    if (req0 == null || req0.IsClosed) continue;
                    targetReqId = id;
                }
                else if (!string.Equals(id, targetReqId, StringComparison.Ordinal))
                {
                    continue;
                }
                var req = _coopBoard.FindRequest(id);
                if (req == null || req.IsClosed) continue;
                string actor = MemberNameOf(notice.ActorId);
                string text = "[" + id + "] " + CoopNoticeReason(notice, actor);
                CoopAlertEvent progress = null;
                foreach (var ev in old)
                {
                    if (ev.EventKind == "progress"
                        && string.Equals(ev.RequestId, id, StringComparison.Ordinal)
                        && string.Equals(ev.ActorId, notice.ActorId, StringComparison.Ordinal)
                        && string.Equals(ev.NoticeKind, notice.Kind, StringComparison.Ordinal))
                    {
                        progress = ev;
                        break;
                    }
                }
                if (progress != null)
                {
                    progress.Text = text;
                    pending.Add(progress);
                }
                else
                {
                    pending.Add(new CoopAlertEvent
                    {
                        RequestId = id, Kind = req.Kind, EventKind = "progress", NoticeKind = notice.Kind,
                        ActorId = notice.ActorId, ActorName = actor, Text = text,
                        CreatedAt = now, NotifyAt = now, TimelineSeq = AITimelineSeq.Next()
                    });
                }
            }
        }
        S.CoopAlert.ReplacePending(pending);
    }

    private static EscortActivityMember ReadEscortActivityMember(World server, string id)
    {
        var m = new EscortActivityMember { MemberId = id ?? "" };
        if (string.IsNullOrEmpty(id)) return m;
        try
        {
            var agent = AIAgent.ById(id);
            if (agent == null || !AIPlayerSpikeMod.IsJoined(agent)) return m;
            if (!TryReadMemberSpatial(server, id, out float3 pos, out bool alive)) return m;
            m.Alive = alive;
            m.HasPos = true;
            m.X = pos.x;
            m.Y = pos.z;
            m.InBase = AIShare.InSharedBase((int)math.round(pos.x), (int)math.round(pos.z));
            if (!alive) return m;
            using (AIAgent.Enter(agent))
            {
                m.InCombat = AIBrain.InCombatNow;
                var goal = AIGoals.Goal;
                if (goal != null && goal.IsReal)
                {
                    m.GoalVerb = AIGoalKinds.Of(goal.kind)?.WireName ?? "";
                    if (goal.kind == GoalKind.Follow)
                        m.FollowingId = ResolveMemberId(goal.where) ?? "";
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("coop: escort activity lookup failed", e); }
        return m;
    }

    private static void RefreshEscortActivities(World server, float now)
    {
        if (server == null || !server.IsCreated) return;
        try
        {
            var requests = _coopBoard.Requests;
            for (int i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                if (req.State != CoopState.Active || req.Kind != CoopKind.Escort) continue;
                var partners = req.Partners();
                var members = new List<EscortActivityMember>(1 + partners.Count);
                members.Add(ReadEscortActivityMember(server, req.ById));
                for (int p = 0; p < partners.Count; p++)
                    members.Add(ReadEscortActivityMember(server, partners[p]));
                if (AICoopBoard.IsEscortActivityLive(members))
                    _coopBoard.TouchEscortActivity(req.Id, now);
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("coop: escort activity refresh failed", e); }
    }

    internal static void TickCoop(World server, Entity player, float now)
    {
        if (now < S._coopNextAt) return;
        S._coopNextAt = now + CoopTickIntervalSeconds;

        if (now >= _coopExpireNextAt)
        {
            _coopExpireNextAt = now + CoopExpireIntervalSeconds;
            RefreshEscortActivities(server, now);
            _coopBoard.TickExpire(now, CollectOnlineIds());
        }

        var cur = AIAgent.Cur;
        if (cur == null) return;

        RefreshCoop(server, cur.Id, now, false, out _);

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

    private static bool CoopSendNow(World server, float now)
    {
        RefreshCoop(server, AIAgent.Cur?.Id, now, false, out _);
        string pt = CoopTrigger;
        float ra = _retryAt;
        if (CoopSendNow(now, ref pt, ref ra)) return true;
        if (pt != null) { _pendingTrigger = pt; _retryAt = ra; }
        return false;
    }

    private static bool CoopHeldCurrent(InFlightReport d, float now)
    {
        // Gather has already moved the report's alerts from Pending to InFlight.
        RefreshCoop(d.CoopServer, AIAgent.Cur?.Id, now, false, out var currentBatch);
        var current = currentBatch?.Notices;
        var sentNotices = d.CoopShown?.Notices;
        if (!Watching || AIBrain.InCombatNow || !S.CoopAlert.HasInFlight || S.CoopAlert.HasPending) return false;
        if (sentNotices != null)
            foreach (var sent in sentNotices)
                if (current == null || !current.Exists(n => n.Change == sent.Change))
                    return false;
        var priority = current != null && current.Count > 0 ? current[0] : null;
        string memberId = AIAgent.Cur?.Id;
        foreach (var ev in S.CoopAlert.InFlight)
        {
            if (ev.EventKind == "progress" && priority?.RequestId != ev.RequestId) return false;
            if (SupersededCoopAlert(ev, memberId)) return false;
        }
        if (priority == null) return true;
        if (sentNotices == null) return false;
        // Other requests may have been omitted by the team budget.
        foreach (var notice in current)
        {
            if (notice.RequestId != priority.RequestId && !sentNotices.Exists(n => n.RequestId == notice.RequestId)) continue;
            if (!sentNotices.Exists(n => n.Change == notice.Change)) return false;
        }
        return true;
    }

    internal static IReadOnlyList<CoopAlertEvent> TakeCoopAlerts(World server, string memberId, float now,
        out List<CoopView> views, out CoopNoticeBatch batch)
    {
        views = RefreshCoop(server, memberId, now, true, out batch);
        return S.CoopAlert.Take();
    }

    internal static List<CoopView> CoopSnapshotFor(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId)) return new List<CoopView>();
        return _coopBoard.SnapshotFor(memberId, now, MemberNameOf);
    }

    internal static bool IsMyEscortGrave(int gx, int gy) => _coopBoard.IsActiveEscortGrave(AIAgent.Cur?.Id, gx, gy);

    internal static void OnCoopGraveOpened(string byId, int gx, int gy, float now, string graveKey = "", bool confirmedOpened = true)
    {
        if (string.IsNullOrEmpty(byId)) return;
        long seq = AITimelineSeq.Next();
        string byName = MemberNameOf(byId);
        var notified = new List<string>();
        int completed = _coopBoard.OnGraveOpened(byId, gx, gy, now, seq, byName, graveKey, confirmedOpened, notified);
        if (completed > 0)
            AIPlayerSpikeMod.Log($"COOP {byName}: auto-completed {completed} escort request(s) via grave opened at ({gx},{gy})");
        if (notified.Count > 0)
        {
            for (int i = 0; i < notified.Count; i++)
                WakeCoopTick(notified[i], byId);
            AIPlayerSpikeMod.Log($"COOP {byName}: notified {notified.Count} escort participant(s) about own grave at ({gx},{gy})");
        }
    }

    internal static void OnCoopItemDelivered(string fromId, string toId, string itemId, int count, float now)
    {
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId) || string.IsNullOrEmpty(itemId) || count <= 0) return;
        long seq = AITimelineSeq.Next();
        string fromName = MemberNameOf(fromId);
        int completed = _coopBoard.OnItemDelivered(fromId, fromName, toId, itemId, count, now, seq);
        if (completed > 0)
            AIPlayerSpikeMod.Log($"COOP {fromName}: auto-completed {completed} help request(s) via give {itemId}x{count} -> {MemberNameOf(toId)}");
        else
            OnItemReceived(fromId, fromName, toId, itemId, count, now);
        AIAgent toAgent = AIAgent.ById(toId);
        if (toAgent != null)
        {
            using (AIAgent.Enter(toAgent))
            {
                AIVitals.NoteReturnedFromPicker(fromName, itemId, count);
                AIGrave.NoteExternalBagGain(itemId, count);
            }
        }
    }

    internal static void OnCoopAnswerApplied(string actorId, long timelineSeqAtGather, float now)
    {
        if (string.IsNullOrEmpty(actorId)) return;
        int released = _coopBoard.ReleaseWaitingReply(actorId, timelineSeqAtGather, now);
        if (released > 0)
            AIPlayerSpikeMod.Log($"COOP {MemberNameOf(actorId)}: released {released} waiting completion alert(s) (gatherSeq={timelineSeqAtGather})");
    }

    private static bool TryResolveActiveGrave(World server, string where, out int gx, out int gy, bool recovery = false)
    {
        gx = 0; gy = 0;
        string w = AILifeGoalForm.Text(where);
        if (server == null || !server.IsCreated) return false;
        bool hasWhere = false;
        int wx = 0, wy = 0;
        if (w != null)
        {
            if (!AIPlaces.Parse(w, out var pr, out _) || !(recovery ? pr.HasTile : pr.Kind == "tile"))
                return false;
            hasWhere = true;
            wx = pr.X;
            wy = pr.Y;
        }
        else if (!recovery)
        {
            return false;
        }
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
            int idx = AIGraveRules.Pick(known, hasWhere, wx, wy);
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

    private static void LinkEscortGrave(World server)
    {
        var id = AIAgent.Cur?.Id;
        var g = AIGoals.Goal;
        if (string.IsNullOrEmpty(id) || g == null || g.kind != GoalKind.Grave) return;
        if (!TryResolveActiveGrave(server, g.where, out int x, out int y, recovery: true)) return;
        foreach (var req in _coopBoard.Requests)
        {
            if (req.IsClosed || req.Kind != CoopKind.Escort || req.ById != id || req.HasGraveLink) continue;
            string rw = AILifeGoalForm.Text(req.Where);
            if (rw != null && (!AIPlaces.Parse(rw, out var rp, out _) || !rp.HasTile
                || Math.Abs(rp.X - x) > 2 || Math.Abs(rp.Y - y) > 2)) continue;
            req.HasGraveLink = true;
            req.GraveX = x;
            req.GraveY = y;
        }
    }

    private static void ApplyCoop(
        World server,
        Entity player,
        List<CoopInput> inputs,
        string decision,
        bool talkOnly,
        bool refusedAll,
        float now)
    {
        _ansCoopTxn = null;
        var cur = AIAgent.Cur;
        if (cur == null || inputs == null || inputs.Count == 0) return;

        _ansCoopTxn = AICoopApply.ApplyBatch(
            _coopBoard,
            cur.Id,
            cur.Name,
            inputs,
            decision,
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
            why => AIPlayerSpikeMod.Log($"COOP {cur.Name}: refused notice sent ({why})"));
        if (decision != "set") LinkEscortGrave(server);
    }

    private static void RollbackCoopCommit(float now)
    {
        var txn = _ansCoopTxn;
        _ansCoopTxn = null;
        if (txn == null || !txn.HasCommittedOp) return;
        AICoopApply.RollbackCommit(
            _coopBoard,
            txn,
            now,
            NoteRejected,
            why => AIPlayerSpikeMod.Log($"COOP {txn.ActorName}: rollback refused notice sent ({why})"));
        AIPlayerSpikeMod.Log($"COOP {txn.ActorName}: rolled back accept commitment because paired set goal was not accepted");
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

    // Active coop stays open on down so teammates decide whether to regroup or cancel; wake them on the next tick.
    internal static void OnCoopDown(string id, float now)
    {
        if (string.IsNullOrEmpty(id)) return;
        _coopBoard.OnMemberDown(id, now);
        HashSet<string> activeCoopPeers = null;
        foreach (var req in _coopBoard.Requests)
        {
            if (req.State != CoopState.Active) continue;
            bool isRequester = string.Equals(req.ById, id, StringComparison.Ordinal);
            bool isPartner = req.IsPartner(id);
            if (!isRequester && !isPartner) continue;
            if (activeCoopPeers == null) activeCoopPeers = new HashSet<string>(StringComparer.Ordinal);
            if (isPartner && !isRequester) activeCoopPeers.Add(req.ById);
            WakeCoopTick(req.ById, id);
            bool sharePartnerDown = isRequester || req.Kind == CoopKind.Escort;
            foreach (var pid in req.Partners())
            {
                if (sharePartnerDown && !string.Equals(pid, id, StringComparison.Ordinal)) activeCoopPeers.Add(pid);
                WakeCoopTick(pid, id);
            }
        }
        NotifyPeersBossDown(id, MemberNameOf(id), now, activeCoopPeers);
    }

    internal static void OnCoopRevived(string id, float now)
    {
        if (string.IsNullOrEmpty(id)) return;
        var recipients = _coopBoard.OnMemberRevived(id, MemberNameOf(id), now);
        for (int i = 0; i < recipients.Count; i++)
            WakeCoopTick(recipients[i], id);
    }

    private static bool IsPureHeldWatch(AIAgent peer)
    {
        if (peer == null || !AIPlayerSpikeMod.IsJoined(peer)) return false;
        var st = peer.Peek<State>(AISlot.Planner);
        if (st == null || !st.HeldWatch || st.Plan.Active || st.Plan.IsHeld || st.Idle.Active) return false;
        using (AIAgent.Enter(peer))
        {
            var goal = AIGoals.Goal;
            if (goal != null && goal.IsReal) return false;
            if (AIBrain.InCombatNow) return false;
            var cur = AIBody.Current;
            if (cur != null && cur.Status == SkillStatus.Running && !WayNotes.IsWaitKey(cur.Key))
                return false;
        }
        return true;
    }

    private static void OnCoopChatSaid(string speakerId, string speakerName, float now)
    {
        if (string.IsNullOrEmpty(speakerId)) return;
        var woken = _coopBoard.TryEnqueueChatWake(speakerId, speakerName, (pid, reqId) =>
        {
            var peer = AIAgent.ById(pid);
            if (!IsPureHeldWatch(peer)) return false;
            var st = peer.Peek<State>(AISlot.Planner);
            return st != null && !st.CoopAlert.HasPending;
        }, now);
        for (int i = 0; i < woken.Count; i++)
            WakeCoopTick(woken[i], speakerId);
    }

    private static void OnCoopPeerLeftHold(string memberId)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        _coopBoard.OnMemberLeftHold(memberId);
        _mentionWake.OnMemberLeftHold(memberId);
        AIAgent.ById(memberId)?.Peek<State>(AISlot.Planner)?.LightweightWake.ClearDirectChat();
    }

    internal static bool SharesActiveEscortWith(string aId, string bId)
        => _coopBoard.SharesActiveRequest(aId, bId, CoopKind.Escort);

    private readonly struct CoopChatWakeScope : IDisposable
    {
        private readonly string _speakerId;
        private readonly string _speakerName;
        private readonly string _say;
        private readonly bool _suppressDirectWake;
        private readonly float _now;

        public CoopChatWakeScope(string speakerId, string speakerName, string say, bool suppressDirectWake, float now)
        {
            _speakerId = speakerId;
            _speakerName = speakerName;
            _say = say;
            _suppressDirectWake = suppressDirectWake;
            _now = now;
        }

        public void Dispose()
        {
            if (string.IsNullOrEmpty(_speakerId)) return;
            OnCoopChatSaid(_speakerId, _speakerName, _now);
            if (!_suppressDirectWake)
                TryDirectMentionHoldWake(_speakerId, _say, Chat.LastSeq, _now);
        }
    }

    private static void WakeCoopTick(string targetId, string excludeId)
    {
        if (string.IsNullOrEmpty(targetId) || string.Equals(targetId, excludeId, StringComparison.Ordinal)) return;
        var st = AIAgent.ById(targetId)?.Peek<State>(AISlot.Planner);
        if (st != null) st._coopNextAt = 0f;
    }
}
