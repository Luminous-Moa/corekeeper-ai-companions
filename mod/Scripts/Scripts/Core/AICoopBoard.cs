// AICoopBoard — pure C# state machine for the world-shared AI teammate cooperation board.
// Unity-free so Tools/core-tests can test transitions, limits, coalescing, expiry, delivery counts, and rollbacks directly.
using System;
using System.Collections.Generic;

public enum CoopKind { Escort, Help }
public enum CoopState { Open, Active, Done, Cancelled, Expired }
public enum CoopPeerState { Propose, Partner, Decline, Left }
public enum CoopOpKind { Open, Accept, Propose, Decline, Done, Cancel, Notify }

public static class CoopParams
{
    public const int MaxOpenPerRequester = 1;
    public const float OpenCooldownSeconds = 30f;
    public const float DeclineCooldownSeconds = 180f;
    public const int MaxNegotiateRounds = 2;
    public const float CoalesceSeconds = 3.5f;
    public const float OpenIdleExpireSeconds = 180f;
    public const float OpenTotalExpireSeconds = 300f;
    public const float ActiveMaxSeconds = 600f;
    public const float EscortIdleExpireSeconds = 360f;
    public const float EscortMaxSeconds = 1800f;
    public const float EscortActiveProximityTiles = 30f;
    public const float ClosedDisplayKeepSeconds = 60f;
    public const float WaitActorReplyMaxSeconds = 10f;
    public const int MaxWhatChars = 100;
    public const int MaxNoteChars = 100;
    public const int MaxSnapshotItems = 4;
    public const float NearEnterTiles = 8f;
    public const float NearExitTiles = 28f;
    public const float StraggleRejoinTiles = 20f;
    public const float StraggleDistTiles = 40f;
    public const float StraggleTroubledDistTiles = 28f;
    public const float ChatWakeCooldownSeconds = 20f;
    public const int ChatWakeHoldMaxCount = 2;
}

public sealed class CoopMemberInfo
{
    public string Id = "";
    public string Name = "";

    public CoopMemberInfo() { }
    public CoopMemberInfo(string id, string name)
    {
        Id = id ?? "";
        Name = string.IsNullOrEmpty(name) ? Id : name;
    }
}

public sealed class CoopPeerResponse
{
    public string MemberId = "";
    public string MemberName = "";
    public CoopPeerState State;
    public string Note = "";
    public int Rounds;
    public float UpdatedAt;
    public bool PeerResponded;

    public CoopPeerResponse Clone()
    {
        return new CoopPeerResponse
        {
            MemberId = MemberId,
            MemberName = MemberName,
            State = State,
            Note = Note,
            Rounds = Rounds,
            UpdatedAt = UpdatedAt,
            PeerResponded = PeerResponded,
        };
    }
}

public sealed class CoopRequest
{
    public string Id = "";
    public CoopKind Kind;
    public string ById = "";
    public string ByName = "";
    // Empty means open to all online teammates (excluding ById and ExcludedIds).
    public List<string> InvitedIds = new List<string>();
    // Peers excluded at open time due to active (ById, PeerId, Kind) decline cooldown.
    public HashSet<string> ExcludedIds = new HashSet<string>(StringComparer.Ordinal);
    public int Need = 1;
    public string What = "";
    public string Where = "";
    public string Item = "";
    public int Count;
    public int DeliveredCount;
    public CoopState State = CoopState.Open;
    public bool RecruitmentClosed;
    public bool HasGraveLink;
    public int GraveX;
    public int GraveY;
    // Single source of truth for peer participation, negotiation, decline, partner, and leave states.
    public Dictionary<string, CoopPeerResponse> Responses = new Dictionary<string, CoopPeerResponse>(StringComparer.Ordinal);
    public float CreatedAt;
    public float StartedAt;
    public float LastActivityAt;
    public float UpdatedAt;
    public float ClosedAt;
    public long DoneSeq;
    public string CloseReason = "";
    public HashSet<string> DownIds = new HashSet<string>(StringComparer.Ordinal);
    public HashSet<string> NotifiedPartnerGraves = new HashSet<string>(StringComparer.Ordinal);
    public Dictionary<string, float> ChatWakeCooldownUntil = new Dictionary<string, float>(StringComparer.Ordinal);
    public Dictionary<string, int> ChatWakeHoldCount = new Dictionary<string, int>(StringComparer.Ordinal);

    public bool IsClosed => State == CoopState.Done || State == CoopState.Cancelled || State == CoopState.Expired;

    public bool CanAcceptMore()
    {
        if (IsClosed || RecruitmentClosed) return false;
        if (Kind == CoopKind.Help) return State == CoopState.Open && PartnerCount() < Math.Max(1, Need);
        if (State != CoopState.Open && State != CoopState.Active) return false;
        return Need <= 0 || PartnerCount() < Need;
    }

    public bool HasAnyPeerResponse()
    {
        foreach (var kv in Responses)
            if (kv.Value != null && kv.Value.PeerResponded) return true;
        return false;
    }

    public bool IsInvited(string memberId)
    {
        if (string.IsNullOrEmpty(memberId) || string.Equals(memberId, ById, StringComparison.Ordinal)) return false;
        if (ExcludedIds.Contains(memberId)) return false;
        return InvitedIds.Count == 0 || InvitedIds.Contains(memberId);
    }

    public bool IsDeclined(string memberId)
        => !string.IsNullOrEmpty(memberId) && Responses.TryGetValue(memberId, out var r) && r.State == CoopPeerState.Decline;

    public bool IsPartner(string memberId)
        => !string.IsNullOrEmpty(memberId) && Responses.TryGetValue(memberId, out var r) && r.State == CoopPeerState.Partner;

    public int PartnerCount()
    {
        int n = 0;
        foreach (var kv in Responses)
            if (kv.Value.State == CoopPeerState.Partner) n++;
        return n;
    }

    public List<string> Partners()
    {
        var list = new List<CoopPeerResponse>();
        foreach (var kv in Responses)
            if (kv.Value.State == CoopPeerState.Partner) list.Add(kv.Value);
        list.Sort((a, b) =>
        {
            int c = a.UpdatedAt.CompareTo(b.UpdatedAt);
            return c != 0 ? c : string.CompareOrdinal(a.MemberId, b.MemberId);
        });
        var ids = new List<string>(list.Count);
        for (int i = 0; i < list.Count; i++) ids.Add(list[i].MemberId);
        return ids;
    }

    public CoopRequest Clone()
    {
        var copy = new CoopRequest
        {
            Id = Id,
            Kind = Kind,
            ById = ById,
            ByName = ByName,
            InvitedIds = new List<string>(InvitedIds),
            ExcludedIds = new HashSet<string>(ExcludedIds, StringComparer.Ordinal),
            Need = Need,
            What = What,
            Where = Where,
            Item = Item,
            Count = Count,
            DeliveredCount = DeliveredCount,
            State = State,
            RecruitmentClosed = RecruitmentClosed,
            HasGraveLink = HasGraveLink,
            GraveX = GraveX,
            GraveY = GraveY,
            CreatedAt = CreatedAt,
            StartedAt = StartedAt,
            LastActivityAt = LastActivityAt,
            UpdatedAt = UpdatedAt,
            ClosedAt = ClosedAt,
            DoneSeq = DoneSeq,
            CloseReason = CloseReason,
            DownIds = new HashSet<string>(DownIds, StringComparer.Ordinal),
            NotifiedPartnerGraves = new HashSet<string>(NotifiedPartnerGraves, StringComparer.Ordinal),
            ChatWakeCooldownUntil = new Dictionary<string, float>(ChatWakeCooldownUntil, StringComparer.Ordinal),
            ChatWakeHoldCount = new Dictionary<string, int>(ChatWakeHoldCount, StringComparer.Ordinal),
        };
        foreach (var kv in Responses) copy.Responses[kv.Key] = kv.Value.Clone();
        return copy;
    }
}

public sealed class CoopAlertEvent
{
    public string RequestId = "";
    public CoopKind Kind;
    public string EventKind = "";
    public string NoticeKind = "";
    public string ActorId = "";
    public string ActorName = "";
    public string Text = "";
    public float NotifyAt;
    public bool Urgent;
    public string WaitActorId = "";
    public long WaitDoneSeq;
    public float CreatedAt;
    public long TimelineSeq;

    public CoopAlertEvent Clone()
    {
        return new CoopAlertEvent
        {
            RequestId = RequestId,
            Kind = Kind,
            EventKind = EventKind,
            NoticeKind = NoticeKind,
            ActorId = ActorId,
            ActorName = ActorName,
            Text = Text,
            NotifyAt = NotifyAt,
            Urgent = Urgent,
            WaitActorId = WaitActorId,
            WaitDoneSeq = WaitDoneSeq,
            CreatedAt = CreatedAt,
            TimelineSeq = TimelineSeq,
        };
    }
}

public sealed class CoopOpRequest
{
    public CoopOpKind Op;
    public string RequestId = "";
    public CoopKind Kind;
    public string What = "";
    public string Where = "";
    public string Item = "";
    // <= 0 means omitted (defaults to 1 when Item is set).
    public int Count = -1;
    // <= 0 means omitted (escort: unlimited 0; help: 1).
    public int Need = -1;
    public string Note = "";
    public List<string> ToIds;
    public bool BroadcastAll;
    public bool HasGraveLink;
    public int GraveX;
    public int GraveY;
}

public sealed class CoopOpResult
{
    public bool Ok;
    public int DeliveredCount;
    public int FilteredFollowCount;
    public int SuppressedEchoCount;
    public string RejectReason = "";
    public string RequestId = "";
    public CoopKind Kind;

    public static CoopOpResult Accepted(CoopRequest req)
    {
        return new CoopOpResult
        {
            Ok = true,
            RequestId = req != null ? req.Id : "",
            Kind = req != null ? req.Kind : CoopKind.Escort,
        };
    }

    public static CoopOpResult Rejected(string reason, CoopRequest req = null)
    {
        return new CoopOpResult
        {
            Ok = false,
            RejectReason = reason ?? "",
            RequestId = req != null ? req.Id : "",
            Kind = req != null ? req.Kind : CoopKind.Escort,
        };
    }
}

public sealed class CoopPeerView
{
    public string WhoName = "";
    public string State = "";
    public string Note = "";
    public int Rounds;
}

public sealed class CoopProgressView
{
    public bool WarpPursuing;
    public string MemberId = "";
    public bool Unknown;
    public bool Down;
    public bool InBase;
    public string GoalVerb = "";
    public string FollowingId = "";
    public string Who = "";
    public string At = "";
    public int? Dist;
    public string Now = "";
    public List<string> Next;
    public string Wait = "";
    public bool Blocked;
    public bool FollowBlocked;
    public bool MoreSteps;
}

public sealed class CoopNotifyContext
{
    public bool GoalChanged;
    public bool UrgentTransition;
    public bool HomeTransition;
    public Dictionary<string, CoopProgressView> Peers;
    public Dictionary<string, HashSet<string>> InFlightNotifiedSenders;
    public Dictionary<string, HashSet<string>> InFlightUrgentNotifiedSenders;
    internal Dictionary<string, HashSet<string>> DeliveredByReq;
}

public sealed class CoopView
{
    public string Id = "";
    public string Kind = "";
    public string State = "";
    public string ById = "";
    public string ByName = "";
    public List<string> ToNames = new List<string>();
    public int Need;
    public string What = "";
    public string Where = "";
    public string Item = "";
    public int Count;
    public int DeliveredCount;
    public List<string> Partners = new List<string>();
    public List<CoopPeerView> Responses = new List<CoopPeerView>();
    public int AgeSeconds;
    public string CloseReason = "";
    public string Role = "";
    public List<CoopProgressView> Progress = new List<CoopProgressView>();
    public bool Priority;
}

public sealed class EscortActivityMember
{
    public string MemberId = "";
    public bool Alive;
    public bool HasPos;
    public float X;
    public float Y;
    public bool InBase;
    public bool InCombat;
    public string GoalVerb = "";
    public string FollowingId = "";
}

public sealed class CoopBoardSnapshot
{
    internal int NextId;
    internal List<CoopRequest> Requests;
    internal Dictionary<string, List<CoopAlertEvent>> PendingByMember;
    internal Dictionary<string, float> DeclineCooldowns;
    internal Dictionary<string, float> LastClosedByRequester;
    internal HashSet<string> RefusedTold;
}

public sealed class AICoopBoard
{
    private int _nextId;
    private readonly List<CoopRequest> _requests = new List<CoopRequest>();
    private readonly Dictionary<string, List<CoopAlertEvent>> _pendingByMember = new Dictionary<string, List<CoopAlertEvent>>(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _declineCooldowns = new Dictionary<string, float>(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _lastClosedByRequester = new Dictionary<string, float>(StringComparer.Ordinal);
    // Applications (member, op, request) whose refusal was already told.
    private readonly HashSet<string> _refusedTold = new HashSet<string>(StringComparer.Ordinal);

    public IReadOnlyList<CoopRequest> Requests => _requests;

    public void Clear()
    {
        _nextId = 0;
        _requests.Clear();
        _pendingByMember.Clear();
        _declineCooldowns.Clear();
        _lastClosedByRequester.Clear();
        _refusedTold.Clear();
    }

    public CoopBoardSnapshot CaptureSnapshot()
    {
        var snap = new CoopBoardSnapshot
        {
            NextId = _nextId,
            Requests = new List<CoopRequest>(_requests.Count),
            PendingByMember = new Dictionary<string, List<CoopAlertEvent>>(_pendingByMember.Count, StringComparer.Ordinal),
            DeclineCooldowns = new Dictionary<string, float>(_declineCooldowns, StringComparer.Ordinal),
            LastClosedByRequester = new Dictionary<string, float>(_lastClosedByRequester, StringComparer.Ordinal),
            RefusedTold = new HashSet<string>(_refusedTold, StringComparer.Ordinal),
        };
        for (int i = 0; i < _requests.Count; i++) snap.Requests.Add(_requests[i].Clone());
        foreach (var kv in _pendingByMember)
        {
            var list = new List<CoopAlertEvent>(kv.Value.Count);
            for (int i = 0; i < kv.Value.Count; i++) list.Add(kv.Value[i].Clone());
            snap.PendingByMember[kv.Key] = list;
        }
        return snap;
    }

    public void RestoreSnapshot(CoopBoardSnapshot snap)
    {
        if (snap == null) return;
        _nextId = snap.NextId;
        _requests.Clear();
        for (int i = 0; i < snap.Requests.Count; i++) _requests.Add(snap.Requests[i].Clone());
        _pendingByMember.Clear();
        foreach (var kv in snap.PendingByMember)
        {
            var list = new List<CoopAlertEvent>(kv.Value.Count);
            for (int i = 0; i < kv.Value.Count; i++) list.Add(kv.Value[i].Clone());
            _pendingByMember[kv.Key] = list;
        }
        _declineCooldowns.Clear();
        foreach (var kv in snap.DeclineCooldowns) _declineCooldowns[kv.Key] = kv.Value;
        _lastClosedByRequester.Clear();
        foreach (var kv in snap.LastClosedByRequester) _lastClosedByRequester[kv.Key] = kv.Value;
        _refusedTold.Clear();
        if (snap.RefusedTold != null) _refusedTold.UnionWith(snap.RefusedTold);
    }

    public CoopRequest FindRequest(string requestId)
    {
        if (string.IsNullOrEmpty(requestId)) return null;
        for (int i = 0; i < _requests.Count; i++)
            if (string.Equals(_requests[i].Id, requestId, StringComparison.OrdinalIgnoreCase))
                return _requests[i];
        return null;
    }

    public static bool TryParseOp(string raw, out CoopOpKind op)
    {
        op = CoopOpKind.Open;
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s == "open") { op = CoopOpKind.Open; return true; }
        if (s == "accept") { op = CoopOpKind.Accept; return true; }
        if (s == "propose") { op = CoopOpKind.Propose; return true; }
        if (s == "decline") { op = CoopOpKind.Decline; return true; }
        if (s == "done") { op = CoopOpKind.Done; return true; }
        if (s == "cancel") { op = CoopOpKind.Cancel; return true; }
        if (s == "notify") { op = CoopOpKind.Notify; return true; }
        return false;
    }

    public static bool TryParseKind(string raw, out CoopKind kind)
    {
        kind = CoopKind.Escort;
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s == "escort") { kind = CoopKind.Escort; return true; }
        if (s == "help") { kind = CoopKind.Help; return true; }
        return false;
    }

    public static string KindWire(CoopKind k) => k == CoopKind.Escort ? "escort" : "help";

    public static string StateWire(CoopState s)
    {
        switch (s)
        {
            case CoopState.Open: return "open";
            case CoopState.Active: return "active";
            case CoopState.Done: return "done";
            case CoopState.Cancelled: return "cancelled";
            case CoopState.Expired: return "expired";
            default: return "open";
        }
    }

    public static string PeerStateWire(CoopPeerState s)
    {
        switch (s)
        {
            case CoopPeerState.Propose: return "propose";
            case CoopPeerState.Partner: return "partner";
            case CoopPeerState.Decline: return "decline";
            case CoopPeerState.Left: return "left";
            default: return "propose";
        }
    }

    public CoopOpResult TryApply(
        string actorId,
        string actorName,
        CoopOpRequest input,
        IReadOnlyList<CoopMemberInfo> online,
        float now,
        long doneSeq = 0,
        CoopNotifyContext notifyCtx = null)
    {
        if (string.IsNullOrEmpty(actorId) || input == null)
            return CoopOpResult.Rejected("잘못된 협력 요청");
        string name = string.IsNullOrEmpty(actorName) ? actorId : actorName;
        var onlineMap = BuildOnlineMap(online);

        switch (input.Op)
        {
            case CoopOpKind.Open: return ApplyOpen(actorId, name, input, onlineMap, now);
            case CoopOpKind.Accept: return ApplyAccept(actorId, name, input, onlineMap, now);
            case CoopOpKind.Propose: return ApplyPropose(actorId, name, input, onlineMap, now);
            case CoopOpKind.Decline: return ApplyDecline(actorId, name, input, onlineMap, now);
            case CoopOpKind.Done: return ApplyDone(actorId, name, input, now, doneSeq);
            case CoopOpKind.Cancel: return ApplyCancel(actorId, name, input, now, onlineMap.Keys);
            case CoopOpKind.Notify: return ApplyNotify(actorId, name, input, onlineMap, now, notifyCtx);
            default: return CoopOpResult.Rejected("알 수 없는 coop 동작");
        }
    }

    private CoopOpResult ApplyOpen(
        string actorId,
        string actorName,
        CoopOpRequest input,
        Dictionary<string, CoopMemberInfo> onlineMap,
        float now)
    {
        int openCount = 0;
        for (int i = 0; i < _requests.Count; i++)
        {
            var r = _requests[i];
            if (!r.IsClosed && string.Equals(r.ById, actorId, StringComparison.Ordinal)) openCount++;
        }
        if (openCount >= CoopParams.MaxOpenPerRequester)
            return CoopOpResult.Rejected("이미 열려 있거나 진행 중인 내 협력 요청이 있음");

        if (_lastClosedByRequester.TryGetValue(actorId, out float lastClosed) && now - lastClosed < CoopParams.OpenCooldownSeconds)
        {
            int left = Math.Max(1, (int)Math.Ceiling(CoopParams.OpenCooldownSeconds - (now - lastClosed)));
            return CoopOpResult.Rejected($"직전 협력 요청 종료 후 쿨타임({left}초 남음)");
        }

        string what = TrimCap(input.What, CoopParams.MaxWhatChars);
        if (string.IsNullOrEmpty(what))
            return CoopOpResult.Rejected("open에는 요청 요약(what)이 필요함");

        int onlinePeers = CountOnlinePeers(onlineMap, actorId);
        if (onlinePeers <= 0)
            return CoopOpResult.Rejected("초대할 수 있는 온라인 동료가 없음");

        int need;
        if (input.Kind == CoopKind.Escort)
        {
            need = input.Need <= 0 ? 0 : input.Need;
            if (need > onlinePeers)
                return CoopOpResult.Rejected($"need는 1~{onlinePeers} 범위여야 함(현재 온라인 동료 {onlinePeers}명)");
        }
        else
        {
            need = input.Need <= 0 ? 1 : input.Need;
            if (need < 1 || need > onlinePeers)
                return CoopOpResult.Rejected($"need는 1~{onlinePeers} 범위여야 함(현재 온라인 동료 {onlinePeers}명)");
        }

        string item = (input.Item ?? "").Trim();
        int count = 0;
        if (!string.IsNullOrEmpty(item))
        {
            count = input.Count <= 0 ? 1 : input.Count;
        }
        else if (input.Count > 0)
        {
            count = input.Count;
        }

        var eligible = new List<CoopMemberInfo>();
        var invitedIds = new List<string>();
        var excludedIds = new HashSet<string>(StringComparer.Ordinal);
        bool hadCooldownBlock = false;

        if (input.ToIds != null && input.ToIds.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < input.ToIds.Count; i++)
            {
                string pid = (input.ToIds[i] ?? "").Trim();
                if (string.IsNullOrEmpty(pid) || !seen.Add(pid)) continue;
                if (string.Equals(pid, actorId, StringComparison.Ordinal)) continue;
                if (!onlineMap.TryGetValue(pid, out var peer)) continue;
                if (IsDeclineBlocked(actorId, pid, input.Kind, now))
                {
                    hadCooldownBlock = true;
                    excludedIds.Add(pid);
                    continue;
                }
                eligible.Add(peer);
                invitedIds.Add(pid);
            }
        }
        else
        {
            foreach (var kv in onlineMap)
            {
                if (string.Equals(kv.Key, actorId, StringComparison.Ordinal)) continue;
                if (IsDeclineBlocked(actorId, kv.Key, input.Kind, now))
                {
                    hadCooldownBlock = true;
                    excludedIds.Add(kv.Key);
                    continue;
                }
                eligible.Add(kv.Value);
            }
        }

        if (eligible.Count == 0)
        {
            return CoopOpResult.Rejected(hadCooldownBlock
                ? "초대할 동료가 최근 거절해 재요청 제한(180초) 중임"
                : "초대할 수 있는 온라인 동료가 없음");
        }

        var req = new CoopRequest
        {
            Id = "c" + (++_nextId),
            Kind = input.Kind,
            ById = actorId,
            ByName = actorName,
            InvitedIds = invitedIds,
            ExcludedIds = excludedIds,
            Need = need,
            What = what,
            Where = (input.Where ?? "").Trim(),
            Item = item,
            Count = count,
            State = CoopState.Open,
            HasGraveLink = input.HasGraveLink,
            GraveX = input.GraveX,
            GraveY = input.GraveY,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _requests.Add(req);

        string kindLabel = req.Kind == CoopKind.Escort ? "동행·호위" : "도움";
        string itemPart = !string.IsNullOrEmpty(req.Item) ? $" ({req.Item}×{req.Count})" : "";
        string wherePart = !string.IsNullOrEmpty(req.Where) ? $" [{req.Where}]" : "";
        string text = $"[{req.Id}] {actorName}의 {kindLabel} 요청: {req.What}{itemPart}{wherePart}";
        for (int i = 0; i < eligible.Count; i++)
        {
            EnqueueAlert(eligible[i].Id, req, "opened", actorId, actorName, text, now, now);
        }
        return CoopOpResult.Accepted(req);
    }

    private CoopOpResult ApplyAccept(
        string actorId,
        string actorName,
        CoopOpRequest input,
        Dictionary<string, CoopMemberInfo> onlineMap,
        float now)
    {
        var req = FindRequest(input.RequestId);
        if (req == null)
        {
            string reqKey = (input.RequestId ?? "").Trim();
            if (IsPrunedPastRequestId(reqKey))
                return CoopOpResult.Rejected("이미 종료·정리된 협력 요청임");
            return CoopOpResult.Rejected("해당 협력 요청을 찾을 수 없음");
        }
        if (req.IsClosed) return CoopOpResult.Rejected("이미 닫힌 협력 요청", req);
        if (req.Responses.TryGetValue(actorId, out var prevPartner) && prevPartner.State == CoopPeerState.Partner)
            return CoopOpResult.Rejected("이미 확정된 파트너임", req);
        if (string.Equals(actorId, req.ById, StringComparison.Ordinal))
            return CoopOpResult.Rejected("요청자 본인은 수락할 수 없음", req);
        if (!req.IsInvited(actorId))
            return CoopOpResult.Rejected("초대 대상이 아닌 협력 요청", req);
        if (req.IsDeclined(actorId))
            return CoopOpResult.Rejected("이미 거절한 협력 요청", req);
        if (!onlineMap.ContainsKey(actorId))
            return CoopOpResult.Rejected("온라인 동료만 수락할 수 있음", req);

        string note = TrimCap(input.Note, CoopParams.MaxNoteChars);
        var prev = prevPartner;

        if (req.Kind == CoopKind.Help)
        {
            if (req.State != CoopState.Open)
                return CoopOpResult.Rejected("이미 모집이 마감된 도움 요청", req);
            if (req.PartnerCount() >= req.Need)
                return CoopOpResult.Rejected("도움 요청 정원이 이미 찼음", req);

            var resp = prev ?? new CoopPeerResponse { MemberId = actorId };
            resp.MemberName = actorName;
            resp.State = CoopPeerState.Partner;
            resp.PeerResponded = true;
            resp.Note = note;
            resp.UpdatedAt = now;
            req.Responses[actorId] = resp;
            req.UpdatedAt = now;

            bool filled = req.PartnerCount() >= req.Need;
            if (filled)
            {
                req.State = CoopState.Active;
                req.RecruitmentClosed = true;
                if (req.StartedAt <= 0f) req.StartedAt = now;
            }

            bool immediate = filled || !IsMultiInvited(req, onlineMap) || AllInvitedOnlineResponded(req, onlineMap.Keys);
            float notifyAt = immediate ? now : CoalescedNotifyAt(req.ById, req.Id, now);
            string text = FormatNoteText($"[{req.Id}] {actorName}이(가) 도움 요청을 수락함", note);
            EnqueueAlert(req.ById, req, "accepted", actorId, actorName, text, notifyAt, now);
            if (immediate) AdvanceCoalescedAlerts(req.ById, req.Id, now);
            return CoopOpResult.Accepted(req);
        }
        else
        {
            if (!req.CanAcceptMore())
                return CoopOpResult.Rejected("동행 요청 정원이 이미 찼음", req);

            bool wasActive = req.State == CoopState.Active;
            var existingPartners = wasActive ? req.Partners() : null;

            var resp = prev ?? new CoopPeerResponse { MemberId = actorId };
            resp.MemberName = actorName;
            resp.State = CoopPeerState.Partner;
            resp.PeerResponded = true;
            resp.Note = note;
            resp.UpdatedAt = now;
            req.Responses[actorId] = resp;
            req.UpdatedAt = now;
            if (req.Need > 0 && req.PartnerCount() >= req.Need)
                req.RecruitmentClosed = true;

            if (!wasActive)
            {
                req.State = CoopState.Active;
                req.StartedAt = now;
                req.LastActivityAt = now;
                string text = FormatNoteText($"[{req.Id}] {actorName}이(가) 동행 요청을 수락함(동행 시작)", note);
                EnqueueAlert(req.ById, req, "accepted", actorId, actorName, text, now, now);
                AdvanceCoalescedAlerts(req.ById, req.Id, now);
            }
            else
            {
                req.LastActivityAt = now;
                bool immediate = req.RecruitmentClosed || !IsMultiInvited(req, onlineMap) || AllInvitedOnlineResponded(req, onlineMap.Keys);
                string text = FormatNoteText($"[{req.Id}] {actorName}이(가) 진행 중인 동행에 합류함", note);
                void NotifyJoin(string recipientId)
                {
                    float notifyAt = immediate ? now : CoalescedNotifyAt(recipientId, req.Id, now);
                    EnqueueAlert(recipientId, req, "accepted", actorId, actorName, text, notifyAt, now);
                    if (immediate) AdvanceCoalescedAlerts(recipientId, req.Id, now);
                }
                NotifyJoin(req.ById);
                foreach (var pid in existingPartners) NotifyJoin(pid);
            }
            return CoopOpResult.Accepted(req);
        }
    }

    private CoopOpResult ApplyPropose(
        string actorId,
        string actorName,
        CoopOpRequest input,
        Dictionary<string, CoopMemberInfo> onlineMap,
        float now)
    {
        var req = FindRequest(input.RequestId);
        if (req == null) return CoopOpResult.Rejected("해당 협력 요청을 찾을 수 없음");
        if (!req.CanAcceptMore())
            return CoopOpResult.Rejected("열린 요청이나 정원이 남은 진행 중 동행에서만 조건을 조율할 수 있음", req);

        string note = TrimCap(input.Note, CoopParams.MaxNoteChars);
        if (string.IsNullOrEmpty(note))
            return CoopOpResult.Rejected("propose에는 조건 내용(note)이 필요함", req);

        if (string.Equals(actorId, req.ById, StringComparison.Ordinal))
        {
            if (input.ToIds == null || input.ToIds.Count != 1 || string.IsNullOrEmpty(input.ToIds[0]))
                return CoopOpResult.Rejected("요청자 역제안은 대상 동료 1명(to)을 지정해야 함", req);

            string peerId = input.ToIds[0].Trim();
            if (!onlineMap.TryGetValue(peerId, out var peerInfo))
                return CoopOpResult.Rejected("역제안 대상 동료가 온라인이 아님", req);
            if (!req.IsInvited(peerId))
                return CoopOpResult.Rejected("역제안 대상이 초대된 동료가 아님", req);
            if (req.IsDeclined(peerId))
                return CoopOpResult.Rejected("이미 거절한 동료에게는 역제안할 수 없음", req);

            req.Responses.TryGetValue(peerId, out var existing);
            if (existing != null && existing.State == CoopPeerState.Partner)
                return CoopOpResult.Rejected("이미 확정 참여 중인 동료에게는 역제안할 수 없음", req);
            if (existing != null && existing.State == CoopPeerState.Left)
                return CoopOpResult.Rejected("이미 이탈한 동료에게는 역제안할 수 없음", req);
            if (existing != null && existing.Rounds >= CoopParams.MaxNegotiateRounds)
                return CoopOpResult.Rejected($"해당 동료와의 조건 조율 상한({CoopParams.MaxNegotiateRounds}회)을 초과함", req);

            var resp = existing ?? new CoopPeerResponse
            {
                MemberId = peerId,
                MemberName = peerInfo.Name,
                State = CoopPeerState.Propose,
            };
            resp.Rounds++;
            resp.UpdatedAt = now;
            req.Responses[peerId] = resp;
            req.UpdatedAt = now;
            if (req.State == CoopState.Active) req.LastActivityAt = now;

            string text = $"[{req.Id}] {actorName}의 조건 역제안: {note}";
            EnqueueAlert(peerId, req, "proposed", actorId, actorName, text, now, now);
            return CoopOpResult.Accepted(req);
        }
        else
        {
            if (!req.IsInvited(actorId))
                return CoopOpResult.Rejected("초대 대상이 아닌 협력 요청", req);
            if (req.IsDeclined(actorId))
                return CoopOpResult.Rejected("이미 거절한 협력 요청", req);
            if (!onlineMap.ContainsKey(actorId))
                return CoopOpResult.Rejected("온라인 동료만 제안할 수 있음", req);

            req.Responses.TryGetValue(actorId, out var existing);
            if (existing != null && existing.State == CoopPeerState.Partner)
                return CoopOpResult.Rejected("이미 확정 참여 중인 협력 요청", req);
            if (existing != null && existing.State == CoopPeerState.Left)
                return CoopOpResult.Rejected("이미 취소한 협력 요청", req);
            if (existing != null && existing.Rounds >= CoopParams.MaxNegotiateRounds)
                return CoopOpResult.Rejected($"조건 조율 상한({CoopParams.MaxNegotiateRounds}회)을 초과함", req);

            var resp = existing ?? new CoopPeerResponse { MemberId = actorId };
            resp.MemberName = actorName;
            resp.State = CoopPeerState.Propose;
            resp.PeerResponded = true;
            resp.Note = note;
            resp.Rounds++;
            resp.UpdatedAt = now;
            req.Responses[actorId] = resp;
            req.UpdatedAt = now;
            if (req.State == CoopState.Active) req.LastActivityAt = now;

            bool immediate = !IsMultiInvited(req, onlineMap) || AllInvitedOnlineResponded(req, onlineMap.Keys);
            float notifyAt = immediate ? now : CoalescedNotifyAt(req.ById, req.Id, now);
            string text = $"[{req.Id}] {actorName}의 조건 제안: {note}";
            EnqueueAlert(req.ById, req, "proposed", actorId, actorName, text, notifyAt, now);
            if (immediate) AdvanceCoalescedResponses(req, now);
            return CoopOpResult.Accepted(req);
        }
    }

    private CoopOpResult ApplyDecline(
        string actorId,
        string actorName,
        CoopOpRequest input,
        Dictionary<string, CoopMemberInfo> onlineMap,
        float now)
    {
        var req = FindRequest(input.RequestId);
        if (req == null) return CoopOpResult.Rejected("해당 협력 요청을 찾을 수 없음");
        if (req.IsClosed || req.State != CoopState.Open)
            return CoopOpResult.Rejected("열린 협력 요청에서만 거절할 수 있음", req);
        if (string.Equals(actorId, req.ById, StringComparison.Ordinal))
            return CoopOpResult.Rejected("요청자 본인은 거절할 수 없음(cancel 사용)", req);
        if (!req.IsInvited(actorId))
            return CoopOpResult.Rejected("초대 대상이 아닌 협력 요청", req);
        if (req.IsDeclined(actorId))
            return CoopOpResult.Rejected("이미 거절한 협력 요청", req);
        if (req.IsPartner(actorId))
            return CoopOpResult.Rejected("이미 참여 중인 요청은 cancel로 취소해야 함", req);

        string note = TrimCap(input.Note, CoopParams.MaxNoteChars);
        req.Responses.TryGetValue(actorId, out var prev);
        var resp = prev ?? new CoopPeerResponse { MemberId = actorId };
        resp.MemberName = actorName;
        resp.State = CoopPeerState.Decline;
        resp.PeerResponded = true;
        resp.Note = note;
        resp.UpdatedAt = now;
        req.Responses[actorId] = resp;
        req.UpdatedAt = now;

        _declineCooldowns[DeclineKey(req.ById, actorId, req.Kind)] = now + CoopParams.DeclineCooldownSeconds;

        if (AllInvitedOnlineDeclined(req, onlineMap))
        {
            req.State = CoopState.Expired;
            req.ClosedAt = now;
            req.CloseReason = "전원 거절";
            _lastClosedByRequester[req.ById] = now;
            string text = FormatNoteText($"[{req.Id}] {actorName} 거절로 초대된 동료 전원 거절 — 요청 만료", note);
            EnqueueAlert(req.ById, req, "expired", actorId, actorName, text, now, now);
            AdvanceCoalescedAlerts(req.ById, req.Id, now);
        }
        else
        {
            bool immediate = !IsMultiInvited(req, onlineMap) || AllInvitedOnlineResponded(req, onlineMap.Keys);
            float notifyAt = immediate ? now : CoalescedNotifyAt(req.ById, req.Id, now);
            string text = FormatNoteText($"[{req.Id}] {actorName}이(가) 요청을 거절함", note);
            EnqueueAlert(req.ById, req, "declined", actorId, actorName, text, notifyAt, now);
            if (immediate) AdvanceCoalescedAlerts(req.ById, req.Id, now);
        }

        return CoopOpResult.Accepted(req);
    }

    private CoopOpResult ApplyDone(
        string actorId,
        string actorName,
        CoopOpRequest input,
        float now,
        long doneSeq)
    {
        var req = FindRequest(input.RequestId);
        if (req == null) return CoopOpResult.Rejected("해당 협력 요청을 찾을 수 없음");
        if (req.IsClosed) return CoopOpResult.Rejected("이미 닫힌 협력 요청", req);

        bool isBy = string.Equals(actorId, req.ById, StringComparison.Ordinal);
        bool isPartner = req.IsPartner(actorId);
        if (!isBy && !isPartner)
            return CoopOpResult.Rejected("요청자 또는 확정 파트너만 완료(done)할 수 있음", req);

        string note = TrimCap(input.Note, CoopParams.MaxNoteChars);
        req.State = CoopState.Done;
        req.ClosedAt = now;
        req.UpdatedAt = now;
        req.DoneSeq = doneSeq;
        req.CloseReason = string.IsNullOrEmpty(note) ? "완료" : note;
        _lastClosedByRequester[req.ById] = now;

        string text = FormatNoteText($"[{req.Id}] {actorName}이(가) 협력을 완료로 닫음", note);
        var partners = req.Partners();
        if (isBy)
        {
            for (int i = 0; i < partners.Count; i++)
                EnqueueAlert(partners[i], req, "done", actorId, actorName, text, now, now);
        }
        else
        {
            EnqueueAlert(req.ById, req, "done", actorId, actorName, text, now, now);
            for (int i = 0; i < partners.Count; i++)
            {
                if (!string.Equals(partners[i], actorId, StringComparison.Ordinal))
                    EnqueueAlert(partners[i], req, "done", actorId, actorName, text, now, now);
            }
        }
        return CoopOpResult.Accepted(req);
    }

    private void CloseParty(CoopRequest req, CoopState state, string reason, float now,
        string actorId, string actorName, string text, bool notifyRequester, HashSet<string> online = null)
    {
        var peers = ActivePartyPeerIds(req);
        req.State = state;
        req.ClosedAt = now;
        req.UpdatedAt = now;
        req.CloseReason = reason;
        _lastClosedByRequester[req.ById] = now;

        string kind = state == CoopState.Expired ? "expired" : "cancelled";
        if (notifyRequester && (online == null || online.Contains(req.ById)))
            EnqueueAlert(req.ById, req, kind, actorId, actorName, text, now, now);
        foreach (string id in peers)
            if (online == null || online.Contains(id))
                EnqueueAlert(id, req, kind, actorId, actorName, text, now, now);
    }

    private CoopOpResult ApplyCancel(
        string actorId,
        string actorName,
        CoopOpRequest input,
        float now,
        ICollection<string> onlineIds)
    {
        var req = FindRequest(input.RequestId);
        if (req == null) return CoopOpResult.Rejected("해당 협력 요청을 찾을 수 없음");
        if (req.IsClosed) return CoopOpResult.Rejected("이미 닫힌 협력 요청", req);

        string note = TrimCap(input.Note, CoopParams.MaxNoteChars);
        if (string.Equals(actorId, req.ById, StringComparison.Ordinal))
        {
            string text = FormatNoteText($"[{req.Id}] {actorName}이(가) 협력 요청을 취소함", note);
            CloseParty(req, CoopState.Cancelled, string.IsNullOrEmpty(note) ? "요청자 취소" : note,
                now, actorId, actorName, text, notifyRequester: false);
            return CoopOpResult.Accepted(req);
        }

        if (!LeaveParty(req, actorId, actorName, now, onlineIds, disconnected: false, note: note))
            return CoopOpResult.Rejected("참여 또는 조율 중인 협력 요청만 취소할 수 있음", req);
        return CoopOpResult.Accepted(req);
    }

    public static bool IsSmoothlyFollowing(CoopProgressView peer, string actorId)
        => peer != null && !peer.Unknown && !peer.Down && peer.GoalVerb == "follow" && peer.FollowingId == actorId
            && !peer.Blocked && !peer.FollowBlocked && peer.Wait != "blocked" && peer.Wait != "held"
            && peer.Wait != "hold" && peer.Wait != "paused" && peer.Wait != "down"
            && peer.Dist.HasValue && (peer.WarpPursuing || peer.Dist.Value <= (int)CoopParams.StraggleDistTiles)
            && !(peer.Wait == "combat" && peer.Dist.Value > (int)CoopParams.StraggleTroubledDistTiles);

    public static bool IsSetStepGoalChanged(string prevDo, string prevItem, string prevWhere, string prevMode,
        PlanStep nextStep, Func<string, string> resolveMemberId, Func<string, string> normalizeTargetWhere = null)
    {
        if (nextStep == null) return false;
        bool Same(string a, string b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(prevDo) || !Same(prevDo, nextStep.Do)) return true;
        switch (prevDo.Trim().ToLowerInvariant())
        {
            case "home": case "sleep": return false;
            case "follow": case "give":
                string Target(string where) => normalizeTargetWhere?.Invoke(where) ?? where;
                bool sameTarget = AICoopApply.StepWhereMatchesMember(nextStep.Where, resolveMemberId?.Invoke(prevWhere),
                    Target(prevWhere), resolveMemberId, normalizeTargetWhere) || Same(Target(prevWhere), Target(nextStep.Where));
                return !sameTarget || (Same(prevDo, "give") && !Same(prevItem, nextStep.Item));
            case "goto": case "recover_grave": case "pickup": case "explore":
                return !Same(prevWhere, nextStep.Where) || !Same(prevMode, nextStep.Mode);
            default:
                return !Same(prevItem, nextStep.Item) || !Same(prevWhere, nextStep.Where) || !Same(prevMode, nextStep.Mode);
        }
    }

    private int CountOnlineParticipants(CoopRequest req, Dictionary<string, CoopMemberInfo> onlineMap)
    {
        int count = onlineMap.ContainsKey(req.ById) ? 1 : 0;
        foreach (var id in req.Partners()) if (onlineMap.ContainsKey(id)) count++;
        return count;
    }

    private bool AllOnlinePartnersHavePendingCoalescingNotify(string recipientId, CoopRequest req,
        ICollection<string> onlineIds, float now)
    {
        if (!_pendingByMember.TryGetValue(recipientId, out var box)) return false;
        var senders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ev in box)
            if (ev.EventKind == "notified" && ev.RequestId == req.Id && string.IsNullOrEmpty(ev.WaitActorId) && ev.NotifyAt > now)
                senders.Add(ev.ActorId);
        if (senders.Count == 0) return false;
        foreach (var id in req.Partners())
            if ((onlineIds == null || onlineIds.Contains(id)) && !senders.Contains(id)) return false;
        return true;
    }

    private CoopOpResult ApplyNotify(
        string actorId,
        string actorName,
        CoopOpRequest input,
        Dictionary<string, CoopMemberInfo> onlineMap,
        float now,
        CoopNotifyContext notifyCtx)
    {
        var req = FindRequest(input.RequestId);
        if (req == null) return CoopOpResult.Rejected("해당 협력 요청을 찾을 수 없음");
        if (req.IsClosed) return CoopOpResult.Rejected("이미 닫힌 협력 요청", req);
        if (req.State != CoopState.Active)
            return CoopOpResult.Rejected("진행 중(active) 협력 요청에서만 알림(notify)을 보낼 수 있음", req);

        bool isBy = string.Equals(actorId, req.ById, StringComparison.Ordinal);
        bool isPartner = req.IsPartner(actorId);
        if (!isBy && !isPartner)
            return CoopOpResult.Rejected("요청자 또는 확정 파트너만 알림(notify)을 보낼 수 있음", req);

        string note = TrimCap(input.Note, CoopParams.MaxNoteChars);
        if (string.IsNullOrEmpty(note))
            return CoopOpResult.Rejected("notify에는 알림 내용(note)이 필요함", req);

        HashSet<string> wokenSenders = null, urgentWokenSenders = null, alreadyDelivered = null;
        notifyCtx?.InFlightNotifiedSenders?.TryGetValue(req.Id, out wokenSenders);
        notifyCtx?.InFlightUrgentNotifiedSenders?.TryGetValue(req.Id, out urgentWokenSenders);
        notifyCtx?.DeliveredByReq?.TryGetValue(req.Id, out alreadyDelivered);
        bool changed = alreadyDelivered == null && notifyCtx?.GoalChanged == true;
        bool home = alreadyDelivered == null && notifyCtx?.HomeTransition == true;
        bool urgent = alreadyDelivered == null && (notifyCtx?.UrgentTransition == true || home);
        bool partnerNarrowedAll = !isBy && input.BroadcastAll && !urgent && !changed;

        var partners = req.Partners();
        var recipients = new List<string>();
        bool explicitTo = !input.BroadcastAll && input.ToIds != null && input.ToIds.Count > 0;
        if (explicitTo)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < input.ToIds.Count; i++)
            {
                string pid = (input.ToIds[i] ?? "").Trim();
                if (string.IsNullOrEmpty(pid) || !seen.Add(pid)) continue;
                if (string.Equals(pid, actorId, StringComparison.Ordinal))
                    return CoopOpResult.Rejected("자기 자신에게는 알림(notify)을 보낼 수 없음", req);
                if (pid != req.ById && !partners.Contains(pid))
                    return CoopOpResult.Rejected("알림 대상이 참여 중인 동료가 아님", req);
                if (!onlineMap.ContainsKey(pid))
                    return CoopOpResult.Rejected("알림 대상 동료가 온라인이 아님", req);
                recipients.Add(pid);
            }
        }
        else
        {
            if (!isBy && onlineMap.ContainsKey(req.ById)) recipients.Add(req.ById);
            if (isBy || (input.BroadcastAll && !partnerNarrowedAll))
                foreach (var pid in partners)
                    if (pid != actorId && onlineMap.ContainsKey(pid)) recipients.Add(pid);
        }

        if (recipients.Count == 0)
            return CoopOpResult.Rejected("알림을 보낼 온라인 참여자가 없음", req);

        bool singleExplicitTo = explicitTo && recipients.Count == 1;
        bool filterFollow = !urgent && !singleExplicitTo && notifyCtx?.Peers != null;
        bool echo = !urgent && !changed && wokenSenders != null && wokenSenders.Count > 0;
        var result = CoopOpResult.Accepted(req);
        var targets = new List<string>();
        foreach (var pid in recipients)
        {
            if (alreadyDelivered?.Contains(pid) == true)
                result.SuppressedEchoCount++;
            else if (home && (urgentWokenSenders?.Contains(pid) == true
                || (notifyCtx.Peers != null && notifyCtx.Peers.TryGetValue(pid, out var homePeer)
                    && !homePeer.Unknown && homePeer.GoalVerb == "home" && !homePeer.Down && !homePeer.Blocked)))
                result.SuppressedEchoCount++;
            else if (filterFollow && notifyCtx.Peers.TryGetValue(pid, out var peer) && IsSmoothlyFollowing(peer, actorId))
                result.FilteredFollowCount++;
            else if (echo && (!explicitTo || wokenSenders.Contains(pid)))
                result.SuppressedEchoCount++;
            else targets.Add(pid);
        }
        result.DeliveredCount = targets.Count;
        if (targets.Count == 0) return result;

        req.UpdatedAt = now;
        if (req.Kind == CoopKind.Escort) req.LastActivityAt = now;
        if (notifyCtx != null)
        {
            notifyCtx.DeliveredByReq ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            if (alreadyDelivered == null) notifyCtx.DeliveredByReq[req.Id] = alreadyDelivered = new HashSet<string>(StringComparer.Ordinal);
            alreadyDelivered.UnionWith(targets);
        }
        bool coalesce = !urgent && !explicitTo && !changed && !isBy
            && CountOnlineParticipants(req, onlineMap) > 2;
        string text = $"[{req.Id}] {actorName}의 알림: {note}";
        foreach (var pid in targets)
        {
            float notifyAt = coalesce ? CoalescedNotifyAt(pid, req.Id, now) : now;
            EnqueueAlert(pid, req, "notified", actorId, actorName, text, notifyAt, now, urgent: urgent);
            if (!coalesce || (pid == req.ById && AllOnlinePartnersHavePendingCoalescingNotify(pid, req, onlineMap.Keys, now)))
                AdvanceCoalescedAlerts(pid, req.Id, now);
        }
        return result;
    }

    private bool LeaveParty(CoopRequest req, string actorId, string actorName, float now,
        ICollection<string> onlineIds, bool disconnected, string note = "")
    {
        if (!req.Responses.TryGetValue(actorId, out var resp)
            || (resp.State != CoopPeerState.Partner && resp.State != CoopPeerState.Propose))
            return false;
        if (disconnected) actorName = string.IsNullOrEmpty(resp.MemberName) ? actorId : resp.MemberName;

        bool wasPartner = resp.State == CoopPeerState.Partner;
        string pendingKind = wasPartner ? "accepted" : "proposed";
        foreach (var recipient in new List<string>(_pendingByMember.Keys))
        {
            var box = _pendingByMember[recipient];
            box.RemoveAll(ev => ev.EventKind == pendingKind && ev.RequestId == req.Id
                && (ev.ActorId == actorId || (!wasPartner && recipient == actorId)));
            if (box.Count == 0) _pendingByMember.Remove(recipient);
        }
        resp.State = CoopPeerState.Left;
        if (!disconnected && (req.State == CoopState.Open || req.CanAcceptMore())) resp.PeerResponded = true;
        req.DownIds.Remove(actorId);
        if (!disconnected) resp.Note = note;
        resp.UpdatedAt = now;
        req.UpdatedAt = now;

        if (req.State == CoopState.Active)
        {
            if (!wasPartner)
            {
                if (onlineIds != null && AllInvitedOnlineResponded(req, onlineIds, disconnected ? actorId : null))
                    AdvanceCoalescedResponses(req, now);
                return true;
            }
            if (AllOnlinePartnersHavePendingCoalescingNotify(req.ById, req, onlineIds, now))
                AdvanceCoalescedAlerts(req.ById, req.Id, now);
            if (req.PartnerCount() == 0)
            {
                string cause = disconnected ? "접속 종료" : "취소";
                string text = FormatNoteText($"[{req.Id}] 파트너 {actorName} {cause}로 협력이 종료됨", note);
                CloseParty(req, CoopState.Cancelled, string.IsNullOrEmpty(note) ? "파트너 " + cause : note,
                    now, actorId, actorName, text, notifyRequester: true);
                return true;
            }
        }

        string leaveText = disconnected ? $"[{req.Id}] {actorName} 접속 종료로 참여에서 제외됨"
            : FormatNoteText($"[{req.Id}] {actorName}이(가) 참여를 취소함", note);
        EnqueueAlert(req.ById, req, "peer_left", actorId, actorName, leaveText, now, now);
        if (wasPartner)
        {
            var remaining = req.Partners();
            for (int i = 0; i < remaining.Count; i++)
                EnqueueAlert(remaining[i], req, "peer_left", actorId, actorName, leaveText, now, now);
        }
        return true;
    }

    // The request is byId's active escort to the grave at (gx, gy).
    private static bool IsActiveEscortGrave(CoopRequest req, string byId, int gx, int gy)
        => req.State == CoopState.Active && req.Kind == CoopKind.Escort && req.HasGraveLink
            && string.Equals(req.ById, byId, StringComparison.Ordinal)
            && Math.Abs(req.GraveX - gx) <= 2 && Math.Abs(req.GraveY - gy) <= 2;

    public bool IsActiveEscortGrave(string byId, int gx, int gy)
    {
        if (string.IsNullOrEmpty(byId)) return false;
        for (int i = 0; i < _requests.Count; i++)
            if (IsActiveEscortGrave(_requests[i], byId, gx, gy)) return true;
        return false;
    }

    public int OnGraveOpened(
        string byId,
        int gx,
        int gy,
        float now,
        long doneSeq,
        string byName = "",
        string graveKey = "",
        bool confirmedOpened = true,
        List<string> notifiedRecipients = null)
    {
        if (string.IsNullOrEmpty(byId)) return 0;
        int completed = 0;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (!IsActiveEscortGrave(req, byId, gx, gy)) continue;

            req.State = CoopState.Done;
            req.ClosedAt = now;
            req.UpdatedAt = now;
            req.DoneSeq = doneSeq;
            req.CloseReason = "무덤 회수 완료";
            _lastClosedByRequester[req.ById] = now;

            string text = $"[{req.Id}] {req.ByName}의 무덤 회수 완료 — 동행 자동 종료";
            var partners = req.Partners();
            for (int p = 0; p < partners.Count; p++)
            {
                EnqueueAlert(
                    partners[p], req, "done", req.ById, req.ByName, text,
                    now + CoopParams.WaitActorReplyMaxSeconds, now,
                    waitActorId: req.ById, waitDoneSeq: doneSeq);
            }
            completed++;
        }

        string actorName = string.IsNullOrEmpty(byName) ? byId : byName;
        string dedupKey = !string.IsNullOrEmpty(graveKey) ? $"{byId}|gid:{graveKey}" : $"{byId}@{gx},{gy}";
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.State != CoopState.Active || req.Kind != CoopKind.Escort) continue;
            if (!req.IsPartner(byId)) continue;
            if (!req.NotifiedPartnerGraves.Add(dedupKey)) continue;

            req.UpdatedAt = now;
            req.LastActivityAt = now;
            string text = confirmedOpened
                ? $"[{req.Id}] {actorName}이(가) ({gx},{gy}) 자기 무덤을 엶"
                : $"[{req.Id}] {actorName}의 ({gx},{gy}) 무덤이 사라진 것을 확인함";
            EnqueueAlert(req.ById, req, "grave_opened", byId, actorName, text, now, now);
            if (notifiedRecipients != null && !notifiedRecipients.Contains(req.ById))
                notifiedRecipients.Add(req.ById);
            var partners = req.Partners();
            for (int p = 0; p < partners.Count; p++)
            {
                string pid = partners[p];
                if (string.Equals(pid, byId, StringComparison.Ordinal)) continue;
                EnqueueAlert(pid, req, "grave_opened", byId, actorName, text, now, now);
                if (notifiedRecipients != null && !notifiedRecipients.Contains(pid))
                    notifiedRecipients.Add(pid);
            }
        }
        return completed;
    }

    public void OnMemberDown(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.State != CoopState.Active) continue;
            if (!string.Equals(req.ById, memberId, StringComparison.Ordinal) && !req.IsPartner(memberId)) continue;
            req.DownIds.Add(memberId);
            if (req.Kind == CoopKind.Escort) req.LastActivityAt = now;
        }
    }

    public List<string> OnMemberRevived(string memberId, string memberName, float now)
    {
        var recipients = new List<string>();
        if (string.IsNullOrEmpty(memberId)) return recipients;
        string actorName = string.IsNullOrEmpty(memberName) ? memberId : memberName;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.State != CoopState.Active) continue;
            if (!string.Equals(req.ById, memberId, StringComparison.Ordinal) && !req.IsPartner(memberId)) continue;
            if (!req.DownIds.Remove(memberId)) continue;

            req.UpdatedAt = now;
            if (req.Kind == CoopKind.Escort) req.LastActivityAt = now;
            string text = $"[{req.Id}] {actorName}이(가) 부활해 복귀함";
            if (!string.Equals(req.ById, memberId, StringComparison.Ordinal))
            {
                EnqueueAlert(req.ById, req, "revived", memberId, actorName, text, now, now);
                if (!recipients.Contains(req.ById)) recipients.Add(req.ById);
            }
            var partners = req.Partners();
            for (int p = 0; p < partners.Count; p++)
            {
                string pid = partners[p];
                if (string.Equals(pid, memberId, StringComparison.Ordinal)) continue;
                EnqueueAlert(pid, req, "revived", memberId, actorName, text, now, now);
                if (!recipients.Contains(pid)) recipients.Add(pid);
            }
        }
        return recipients;
    }

    private static bool IsEscortExpeditionVerb(string verb)
        => verb == "goto" || verb == "home" || verb == "explore" || verb == "hunt" || verb == "recover_grave";

    private static bool IsEscortActiveVerb(string verb)
        => IsEscortExpeditionVerb(verb) || verb == "follow" || verb == "gather";

    // True when an active escort has ongoing joint expedition activity (excluding in-base orphan follows).
    public static bool IsEscortActivityLive(IList<EscortActivityMember> members)
    {
        if (members == null || members.Count < 2) return false;
        for (int i = 0; i < members.Count; i++)
        {
            var m = members[i];
            if (m == null || !m.Alive || m.GoalVerb != "follow" || string.IsNullOrEmpty(m.FollowingId)) continue;
            for (int j = 0; j < members.Count; j++)
            {
                if (i == j) continue;
                var t = members[j];
                if (t == null || !t.Alive || !string.Equals(t.MemberId, m.FollowingId, StringComparison.Ordinal)) continue;
                if (!m.InBase || !t.InBase || t.InCombat || IsEscortExpeditionVerb(t.GoalVerb)) return true;
            }
        }
        float maxDistSq = CoopParams.EscortActiveProximityTiles * CoopParams.EscortActiveProximityTiles;
        for (int i = 0; i < members.Count; i++)
        {
            var a = members[i];
            if (a == null || !a.Alive || !a.HasPos || a.InBase) continue;
            for (int j = i + 1; j < members.Count; j++)
            {
                var b = members[j];
                if (b == null || !b.Alive || !b.HasPos || b.InBase) continue;
                float dx = a.X - b.X, dy = a.Y - b.Y;
                if (dx * dx + dy * dy > maxDistSq) continue;
                if (a.InCombat || b.InCombat || IsEscortActiveVerb(a.GoalVerb) || IsEscortActiveVerb(b.GoalVerb))
                    return true;
            }
        }
        return false;
    }

    public bool TouchEscortActivity(string requestId, float now)
    {
        var req = FindRequest(requestId);
        if (req == null || req.State != CoopState.Active || req.Kind != CoopKind.Escort) return false;
        if (now <= req.LastActivityAt) return false;
        req.LastActivityAt = now;
        return true;
    }

    public bool SharesActiveRequest(string aId, string bId, CoopKind? kind = null)
    {
        if (string.IsNullOrEmpty(aId) || string.IsNullOrEmpty(bId) || string.Equals(aId, bId, StringComparison.Ordinal))
            return false;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.State != CoopState.Active) continue;
            if (kind.HasValue && req.Kind != kind.Value) continue;
            bool aIn = string.Equals(req.ById, aId, StringComparison.Ordinal) || req.IsPartner(aId);
            if (!aIn) continue;
            bool bIn = string.Equals(req.ById, bId, StringComparison.Ordinal) || req.IsPartner(bId);
            if (bIn) return true;
        }
        return false;
    }

    public bool HasPendingAlertsFor(string memberId, string requestId)
    {
        if (string.IsNullOrEmpty(memberId) || !_pendingByMember.TryGetValue(memberId, out var box)) return false;
        for (int i = 0; i < box.Count; i++)
        {
            if (string.IsNullOrEmpty(requestId) || string.Equals(box[i].RequestId, requestId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public List<string> TryEnqueueChatWake(
        string speakerId,
        string speakerName,
        Func<string, string, bool> isEligibleHeldPeer,
        float now)
    {
        var woken = new List<string>();
        if (string.IsNullOrEmpty(speakerId) || isEligibleHeldPeer == null) return woken;
        string actorName = string.IsNullOrEmpty(speakerName) ? speakerId : speakerName;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.State != CoopState.Active) continue;
            if (!string.Equals(req.ById, speakerId, StringComparison.Ordinal) && !req.IsPartner(speakerId)) continue;

            var targets = new List<string>();
            if (!string.Equals(req.ById, speakerId, StringComparison.Ordinal)) targets.Add(req.ById);
            var partners = req.Partners();
            for (int p = 0; p < partners.Count; p++)
            {
                if (!string.Equals(partners[p], speakerId, StringComparison.Ordinal))
                    targets.Add(partners[p]);
            }

            for (int t = 0; t < targets.Count; t++)
            {
                string pid = targets[t];
                if (HasPendingAlertsFor(pid, req.Id)) continue;
                if (req.ChatWakeCooldownUntil.TryGetValue(pid, out float coolUntil) && now < coolUntil) continue;
                int cnt = req.ChatWakeHoldCount.TryGetValue(pid, out int curCnt) ? curCnt : 0;
                if (cnt >= CoopParams.ChatWakeHoldMaxCount) continue;
                if (!isEligibleHeldPeer(pid, req.Id)) continue;

                req.ChatWakeCooldownUntil[pid] = now + CoopParams.ChatWakeCooldownSeconds;
                req.ChatWakeHoldCount[pid] = cnt + 1;
                string text = $"[{req.Id}] {actorName}이(가) 말을 걸어옴";
                EnqueueAlert(pid, req, "chat_wake", speakerId, actorName, text, now, now);
                if (!woken.Contains(pid)) woken.Add(pid);
            }
        }
        return woken;
    }

    public void OnMemberLeftHold(string memberId)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.IsClosed) continue;
            req.ChatWakeHoldCount.Remove(memberId);
        }
    }

    public int OnItemDelivered(string fromId, string fromName, string toId, string itemId, int count, float now, long doneSeq)
    {
        if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId) || string.IsNullOrEmpty(itemId) || count <= 0)
            return 0;
        string actorName = string.IsNullOrEmpty(fromName) ? fromId : fromName;
        int completed = 0;
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.Kind != CoopKind.Help) continue;
            if (req.State != CoopState.Open && req.State != CoopState.Active) continue;
            if (!string.Equals(req.ById, toId, StringComparison.Ordinal)) continue;
            if (!req.IsPartner(fromId)) continue;
            if (string.IsNullOrEmpty(req.Item) || !string.Equals(req.Item, itemId, StringComparison.OrdinalIgnoreCase)) continue;

            req.DeliveredCount += count;
            req.UpdatedAt = now;

            if (req.DeliveredCount >= Math.Max(1, req.Count))
            {
                req.State = CoopState.Done;
                req.ClosedAt = now;
                req.DoneSeq = doneSeq;
                req.CloseReason = "물품 전달 완료";
                _lastClosedByRequester[req.ById] = now;

                string text = $"[{req.Id}] {actorName}이(가) {req.Item} {req.DeliveredCount}/{Math.Max(1, req.Count)} 전달 완료 — 도움 자동 종료";
                EnqueueAlert(
                    req.ById, req, "done", fromId, actorName, text,
                    now + CoopParams.WaitActorReplyMaxSeconds, now,
                    waitActorId: fromId, waitDoneSeq: doneSeq);

                var partners = req.Partners();
                for (int p = 0; p < partners.Count; p++)
                {
                    if (!string.Equals(partners[p], fromId, StringComparison.Ordinal))
                    {
                        EnqueueAlert(
                            partners[p], req, "done", fromId, actorName, text,
                            now + CoopParams.WaitActorReplyMaxSeconds, now,
                            waitActorId: fromId, waitDoneSeq: doneSeq);
                    }
                }
                completed++;
            }
        }
        return completed;
    }

    public int ReleaseWaitingReply(string actorId, long timelineSeqAtGather, float now)
    {
        if (string.IsNullOrEmpty(actorId)) return 0;
        int released = 0;
        foreach (var kv in _pendingByMember)
        {
            var list = kv.Value;
            for (int i = 0; i < list.Count; i++)
            {
                var ev = list[i];
                if (string.IsNullOrEmpty(ev.WaitActorId)) continue;
                if (!string.Equals(ev.WaitActorId, actorId, StringComparison.Ordinal)) continue;
                if (timelineSeqAtGather < ev.WaitDoneSeq) continue;
                if (ev.NotifyAt > now) ev.NotifyAt = now;
                ev.WaitActorId = "";
                released++;
            }
        }
        return released;
    }

    public void OnMemberLeft(string memberId, float now, ICollection<string> onlineIds = null)
    {
        if (string.IsNullOrEmpty(memberId)) return;
        _pendingByMember.Remove(memberId);

        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.IsClosed) continue;

            if (string.Equals(req.ById, memberId, StringComparison.Ordinal))
            {
                string text = $"[{req.Id}] {req.ByName} 접속 종료로 협력 요청이 취소됨";
                CloseParty(req, CoopState.Cancelled, "요청자 접속 종료", now, req.ById, req.ByName,
                    text, notifyRequester: false);
                continue;
            }

            if (LeaveParty(req, memberId, null, now, onlineIds, disconnected: true) && req.State == CoopState.Active)
                continue;
            if (onlineIds == null || !req.IsInvited(memberId)
                || (req.Responses.TryGetValue(memberId, out var response) && response?.PeerResponded == true)
                || !AllInvitedOnlineResponded(req, onlineIds, memberId)) continue;

            AdvanceCoalescedResponses(req, now);
        }
    }

    public void TickExpire(float now, IReadOnlyCollection<string> onlineIds = null)
    {
        HashSet<string> onlineSet = null;
        if (onlineIds != null)
        {
            onlineSet = new HashSet<string>(onlineIds, StringComparer.Ordinal);
        }

        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.State == CoopState.Open)
            {
                bool totalExpired = now - req.CreatedAt >= CoopParams.OpenTotalExpireSeconds;
                bool idleExpired = now - req.UpdatedAt >= CoopParams.OpenIdleExpireSeconds;
                if (totalExpired || idleExpired)
                {
                    string reason;
                    if (totalExpired) reason = "모집 시간 만료";
                    else if (!req.HasAnyPeerResponse()) reason = "무응답 만료";
                    else if (req.PartnerCount() > 0) reason = "정원 미달 만료";
                    else reason = "조율 미완료 만료";
                    string text = $"[{req.Id}] 협력 요청 만료({reason})";
                    CloseParty(req, CoopState.Expired, reason, now, req.ById, req.ByName,
                        text, notifyRequester: true, online: onlineSet);
                }
            }
            else if (req.State == CoopState.Active)
            {
                float startAt = req.StartedAt > 0f ? req.StartedAt : req.CreatedAt;
                if (req.Kind == CoopKind.Escort)
                {
                    float lastAct = req.LastActivityAt > 0f ? req.LastActivityAt : startAt;
                    if (now - startAt >= CoopParams.EscortMaxSeconds)
                    {
                        string text = $"[{req.Id}] 진행 중 동행 요청 시간 상한 만료(30분)";
                        CloseParty(req, CoopState.Expired, "진행 시간 상한 만료", now, req.ById, req.ByName,
                            text, notifyRequester: true, online: onlineSet);
                    }
                    else if (now - lastAct >= CoopParams.EscortIdleExpireSeconds)
                    {
                        string text = $"[{req.Id}] 진행 중 동행 요청 유휴 만료(동행 활동 없음)";
                        CloseParty(req, CoopState.Expired, "활동 없음 만료", now, req.ById, req.ByName,
                            text, notifyRequester: true, online: onlineSet);
                    }
                }
                else if (now - startAt >= CoopParams.ActiveMaxSeconds)
                {
                    string text = $"[{req.Id}] 진행 중 도움 요청 시간 만료";
                    CloseParty(req, CoopState.Expired, "진행 시간 만료", now, req.ById, req.ByName,
                        text, notifyRequester: true, online: onlineSet);
                }
            }
        }

        // Prune closed display records after 60s; pending alerts remain in _pendingByMember until drained.
        for (int i = _requests.Count - 1; i >= 0; i--)
        {
            var req = _requests[i];
            if (req.IsClosed && now - req.ClosedAt > CoopParams.ClosedDisplayKeepSeconds)
            {
                _requests.RemoveAt(i);
            }
        }

        if (_declineCooldowns.Count > 0)
        {
            var expiredKeys = new List<string>();
            foreach (var kv in _declineCooldowns)
                if (now >= kv.Value) expiredKeys.Add(kv.Key);
            for (int i = 0; i < expiredKeys.Count; i++)
                _declineCooldowns.Remove(expiredKeys[i]);
        }
    }

    public List<CoopAlertEvent> DrainReadyAlerts(string memberId, float now)
    {
        var ready = new List<CoopAlertEvent>();
        if (string.IsNullOrEmpty(memberId) || !_pendingByMember.TryGetValue(memberId, out var box) || box.Count == 0)
            return ready;

        var keep = new List<CoopAlertEvent>();
        for (int i = 0; i < box.Count; i++)
        {
            if (box[i].NotifyAt <= now) ready.Add(box[i]);
            else keep.Add(box[i]);
        }
        if (keep.Count == 0) _pendingByMember.Remove(memberId);
        else _pendingByMember[memberId] = keep;
        return ready;
    }

    public bool HasReadyAlerts(string memberId, float now)
    {
        if (string.IsNullOrEmpty(memberId) || !_pendingByMember.TryGetValue(memberId, out var box)) return false;
        for (int i = 0; i < box.Count; i++)
            if (box[i].NotifyAt <= now) return true;
        return false;
    }

    internal static string ParticipantRole(CoopRequest req, string memberId)
    {
        if (req.IsClosed || string.IsNullOrEmpty(memberId)) return "";
        if (req.ById == memberId) return "requester";
        if (!req.Responses.TryGetValue(memberId, out var response)) return "";
        return response.State == CoopPeerState.Partner ? "partner" : "";
    }

    internal static string SnapshotRole(CoopRequest req, string memberId)
    {
        string role = ParticipantRole(req, memberId);
        if (role != "") return role;
        if (!req.CanAcceptMore() || !req.IsInvited(memberId) || req.IsDeclined(memberId)) return "";
        return !req.Responses.TryGetValue(memberId, out var response) || response.State == CoopPeerState.Propose
            ? "invited" : "";
    }

    public List<CoopView> SnapshotFor(string memberId, float now, Func<string, string> nameOf = null)
    {
        int Priority(string role) => role == "" ? 0 : role == "invited" ? 1 : 2;
        var candidates = new List<CoopRequest>();
        for (int i = 0; i < _requests.Count; i++)
        {
            var req = _requests[i];
            if (req.IsClosed && now - req.ClosedAt > CoopParams.ClosedDisplayKeepSeconds) continue;
            candidates.Add(req);
        }
        candidates.Sort((a, b) =>
        {
            int involved = Priority(SnapshotRole(b, memberId)).CompareTo(Priority(SnapshotRole(a, memberId)));
            if (involved != 0) return involved;
            int closedCmp = a.IsClosed.CompareTo(b.IsClosed);
            if (closedCmp != 0) return closedCmp;
            int tCmp = b.UpdatedAt.CompareTo(a.UpdatedAt);
            return tCmp != 0 ? tCmp : string.CompareOrdinal(b.Id, a.Id);
        });

        int take = Math.Min(CoopParams.MaxSnapshotItems, candidates.Count);
        var views = new List<CoopView>(take);
        for (int i = 0; i < take; i++)
        {
            var req = candidates[i];
            var view = new CoopView
            {
                Id = req.Id,
                Kind = KindWire(req.Kind),
                State = StateWire(req.State),
                ById = req.ById,
                ByName = ResolveName(req.ById, req.ByName, nameOf),
                Need = req.Need,
                What = req.What,
                Where = req.Where,
                Item = req.Item,
                Count = req.Count,
                DeliveredCount = req.DeliveredCount,
                AgeSeconds = Math.Max(0, (int)Math.Floor(now - req.CreatedAt)),
                CloseReason = req.CloseReason,
                Role = SnapshotRole(req, memberId),
            };
            for (int t = 0; t < req.InvitedIds.Count; t++)
            {
                string tid = req.InvitedIds[t];
                view.ToNames.Add(ResolveName(tid, tid, nameOf));
            }
            var partnerIds = req.Partners();
            for (int p = 0; p < partnerIds.Count; p++)
            {
                string pid = partnerIds[p];
                string fallback = req.Responses.TryGetValue(pid, out var pr) ? pr.MemberName : pid;
                view.Partners.Add(ResolveName(pid, fallback, nameOf));
            }
            var respList = new List<CoopPeerResponse>(req.Responses.Values);
            respList.Sort((a, b) =>
            {
                int c = a.UpdatedAt.CompareTo(b.UpdatedAt);
                return c != 0 ? c : string.CompareOrdinal(a.MemberId, b.MemberId);
            });
            for (int r = 0; r < respList.Count; r++)
            {
                var resp = respList[r];
                view.Responses.Add(new CoopPeerView
                {
                    WhoName = ResolveName(resp.MemberId, resp.MemberName, nameOf),
                    State = PeerStateWire(resp.State),
                    Note = resp.Note,
                    Rounds = resp.Rounds,
                });
            }
            views.Add(view);
        }
        return views;
    }

    public bool IsDeclineBlocked(string byId, string peerId, CoopKind kind, float now)
    {
        string key = DeclineKey(byId, peerId, kind);
        return _declineCooldowns.TryGetValue(key, out float until) && now < until;
    }

    private static string DeclineKey(string byId, string peerId, CoopKind kind)
        => (byId ?? "") + "|" + (peerId ?? "") + "|" + KindWire(kind);

    private static Dictionary<string, CoopMemberInfo> BuildOnlineMap(IReadOnlyList<CoopMemberInfo> online)
    {
        var map = new Dictionary<string, CoopMemberInfo>(StringComparer.Ordinal);
        if (online == null) return map;
        for (int i = 0; i < online.Count; i++)
        {
            var m = online[i];
            if (m != null && !string.IsNullOrEmpty(m.Id) && !map.ContainsKey(m.Id))
                map[m.Id] = m;
        }
        return map;
    }

    private static int CountOnlinePeers(Dictionary<string, CoopMemberInfo> onlineMap, string excludeId)
    {
        int count = 0;
        foreach (var kv in onlineMap)
            if (!string.Equals(kv.Key, excludeId, StringComparison.Ordinal)) count++;
        return count;
    }

    private static List<string> EligibleOnlinePeerIds(CoopRequest req, ICollection<string> onlineIds, string excludeId = null)
    {
        var list = new List<string>();
        foreach (var id in onlineIds)
            if (id != excludeId && req.IsInvited(id)) list.Add(id);
        return list;
    }

    private static bool IsMultiInvited(CoopRequest req, Dictionary<string, CoopMemberInfo> onlineMap)
        => EligibleOnlinePeerIds(req, onlineMap.Keys).Count > 1;

    private static bool AllInvitedOnlineResponded(CoopRequest req, ICollection<string> onlineIds, string excludeId = null)
    {
        var eligible = EligibleOnlinePeerIds(req, onlineIds, excludeId);
        for (int i = 0; i < eligible.Count; i++)
            if (!req.Responses.TryGetValue(eligible[i], out var r) || r == null || !r.PeerResponded) return false;
        return true;
    }

    private static bool AllInvitedOnlineDeclined(CoopRequest req, Dictionary<string, CoopMemberInfo> onlineMap)
    {
        var eligible = EligibleOnlinePeerIds(req, onlineMap.Keys);
        if (eligible.Count == 0) return false;
        for (int i = 0; i < eligible.Count; i++)
        {
            if (!req.Responses.TryGetValue(eligible[i], out var r)) return false;
            if (r.State != CoopPeerState.Decline && r.State != CoopPeerState.Left) return false;
        }
        return true;
    }

    private static List<string> ActivePartyPeerIds(CoopRequest req)
    {
        if (req.State == CoopState.Active) return req.Partners();
        var list = new List<string>();
        foreach (var kv in req.Responses)
        {
            var st = kv.Value.State;
            if (st == CoopPeerState.Partner || st == CoopPeerState.Propose)
                list.Add(kv.Key);
        }
        return list;
    }

    // A refused accept is news to the member that applied, told once per request when not already a partner.
    public bool TellRefused(string actorId, string actorName, CoopOpKind op, string requestId, string reason, float now)
    {
        if (string.IsNullOrEmpty(actorId) || op != CoopOpKind.Accept) return false;
        string id = (requestId ?? "").Trim().ToLowerInvariant();
        if (id == "") return false;
        var req = FindRequest(id);
        string role = req != null ? ParticipantRole(req, actorId) : "";
        if (role == "partner") return false;
        if (!_refusedTold.Add(actorId + "|" + op + "|" + id)) return false;
        bool stillOpen = req != null && req.CanAcceptMore();
        string text = $"[{id}] 내 참가 신청이 받아들여지지 않음: {reason}" + (stillOpen ? "" : " (이 요청에는 더 신청할 수 없음)");
        EnqueueAlert(actorId, req ?? new CoopRequest { Id = id }, "refused", actorId, actorName, text, now, now);
        return true;
    }

    private void EnqueueAlert(
        string recipientId,
        CoopRequest req,
        string eventKind,
        string actorId,
        string actorName,
        string text,
        float notifyAt,
        float createdAt,
        string waitActorId = "",
        long waitDoneSeq = 0,
        bool urgent = false)
    {
        if (string.IsNullOrEmpty(recipientId)) return;
        if (!_pendingByMember.TryGetValue(recipientId, out var box))
        {
            box = new List<CoopAlertEvent>();
            _pendingByMember[recipientId] = box;
        }
        box.Add(new CoopAlertEvent
        {
            RequestId = req != null ? req.Id : "",
            Kind = req != null ? req.Kind : CoopKind.Escort,
            EventKind = eventKind ?? "",
            ActorId = actorId ?? "",
            ActorName = actorName ?? "",
            Text = text ?? "",
            NotifyAt = notifyAt,
            Urgent = urgent,
            WaitActorId = waitActorId ?? "",
            WaitDoneSeq = waitDoneSeq,
            CreatedAt = createdAt,
        });
    }

    private bool IsPrunedPastRequestId(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length < 2 || (raw[0] != 'c' && raw[0] != 'C')) return false;
        return int.TryParse(raw.Substring(1), out int n) && n >= 1 && n <= _nextId;
    }

    private float CoalescedNotifyAt(string recipientId, string requestId, float now)
    {
        if (!string.IsNullOrEmpty(recipientId) && _pendingByMember.TryGetValue(recipientId, out var box))
        {
            float earliest = float.MaxValue;
            for (int i = 0; i < box.Count; i++)
            {
                var ev = box[i];
                if (string.Equals(ev.RequestId, requestId, StringComparison.Ordinal)
                    && string.IsNullOrEmpty(ev.WaitActorId)
                    && ev.NotifyAt > now
                    && ev.NotifyAt < earliest)
                {
                    earliest = ev.NotifyAt;
                }
            }
            if (earliest < float.MaxValue) return earliest;
        }
        return now + CoopParams.CoalesceSeconds;
    }

    private void AdvanceCoalescedResponses(CoopRequest req, float now)
    {
        AdvanceCoalescedAlerts(req.ById, req.Id, now, responsesOnly: true);
        if (req.State == CoopState.Active && req.Kind == CoopKind.Escort)
            foreach (var pid in req.Partners()) AdvanceCoalescedAlerts(pid, req.Id, now, responsesOnly: true);
    }

    private void AdvanceCoalescedAlerts(string recipientId, string requestId, float now, bool responsesOnly = false)
    {
        if (string.IsNullOrEmpty(recipientId) || !_pendingByMember.TryGetValue(recipientId, out var box)) return;
        for (int i = 0; i < box.Count; i++)
        {
            var ev = box[i];
            if (responsesOnly && ev.EventKind != "accepted" && ev.EventKind != "proposed" && ev.EventKind != "declined") continue;
            if (string.Equals(ev.RequestId, requestId, StringComparison.Ordinal)
                && string.IsNullOrEmpty(ev.WaitActorId)
                && ev.NotifyAt > now)
            {
                ev.NotifyAt = now;
            }
        }
    }

    private static string ResolveName(string id, string fallback, Func<string, string> nameOf)
    {
        if (nameOf != null && !string.IsNullOrEmpty(id))
        {
            string resolved = nameOf(id);
            if (!string.IsNullOrEmpty(resolved)) return resolved;
        }
        return !string.IsNullOrEmpty(fallback) ? fallback : (id ?? "");
    }

    private static string TrimCap(string raw, int maxChars)
    {
        string s = (raw ?? "").Trim();
        if (maxChars <= 0) return "";
        int codePoints = 0;
        int i = 0;
        while (i < s.Length)
        {
            if (codePoints >= maxChars) return s.Substring(0, i);
            i += char.IsSurrogatePair(s, i) ? 2 : 1;
            codePoints++;
        }
        return s;
    }

    private static string FormatNoteText(string head, string note)
        => string.IsNullOrEmpty(note) ? head : head + " — " + note;
}

public sealed class CoopApplyTxn
{
    public List<CoopInput> PendingNotifies;
    public bool NotifyArmed;
    public bool NotifyGoalChanged;
    public bool NotifyUrgentTransition;
    public bool NotifyHomeTransition;
    public CoopBoardSnapshot SnapBefore;
    public bool HasCommittedOp;
    public string ActorId = "";
    public string ActorName = "";
    public List<CoopMemberInfo> Online;
    public List<CoopOpRequest> NonCommitOps = new List<CoopOpRequest>();
    public List<long> NonCommitDoneSeqs = new List<long>();
    public List<CoopOpRequest> CommitOps = new List<CoopOpRequest>();
    public List<(CoopOpKind op, string id, string reason)> RefusedOps = new List<(CoopOpKind op, string id, string reason)>();
}

// Pure bidirectional atomic apply and rollback for answer.coop paired with decision=set.
public static class AICoopApply
{
    public const string RollbackCommitWhy = "관련 목표가 접수되지 않아 수락을 보류함";

    public delegate bool GraveResolver(string where, out int gx, out int gy);

    public static bool StepWhereMatchesMember(
        string stepWhere,
        string memberId,
        string memberName,
        Func<string, string> resolveMemberId,
        Func<string, string> normalizeTargetWhere = null)
    {
        if (string.IsNullOrWhiteSpace(stepWhere)) return false;
        string w = stepWhere.Trim();
        if (resolveMemberId != null)
        {
            string resolved = resolveMemberId(w);
            if (!string.IsNullOrEmpty(resolved))
                return string.Equals(resolved, memberId, StringComparison.OrdinalIgnoreCase);
        }
        if (!string.IsNullOrEmpty(memberId) && string.Equals(w, memberId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(memberName) && string.Equals(w, memberName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (normalizeTargetWhere != null)
        {
            string norm = normalizeTargetWhere(w);
            if (!string.IsNullOrEmpty(norm) && !string.IsNullOrEmpty(memberName)
                && string.Equals(norm, memberName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool HasPotentialCommitOp(IList<CoopInput> inputs, int limit)
    {
        for (int i = 0; i < limit; i++)
        {
            var ci = inputs[i];
            if (ci == null || ci.Invalid) continue;
            if (AICoopBoard.TryParseOp(ci.Op, out CoopOpKind op) && op == CoopOpKind.Accept)
                return true;
        }
        return false;
    }

    private static bool IsCommitmentOp(AICoopBoard board, CoopOpKind op, string requestId)
    {
        if (op != CoopOpKind.Accept) return false;
        var req = board.FindRequest(requestId);
        return req != null && (req.Kind == CoopKind.Help || req.Kind == CoopKind.Escort);
    }

    private static bool TryBuildOp(
        CoopInput ci,
        Func<string, string> resolveMemberId,
        Func<string, string> validateItem,
        GraveResolver tryResolveGrave,
        out CoopOpRequest opReq,
        out string err)
    {
        opReq = null;
        err = null;
        if (ci == null) { err = "coop 항목이 비어 있음"; return false; }
        if (ci.Invalid) { err = string.IsNullOrEmpty(ci.InvalidReason) ? "잘못된 coop 형식" : ci.InvalidReason; return false; }
        if (string.Equals((ci.Op ?? "").Trim(), "start", StringComparison.OrdinalIgnoreCase))
        {
            err = "start는 폐지됨(동행은 첫 수락 즉시 시작)";
            return false;
        }
        if (!AICoopBoard.TryParseOp(ci.Op, out CoopOpKind op)) { err = $"알 수 없는 coop.op '{ci.Op}'"; return false; }
        if (ci.Count == -2) { err = "coop.count는 양의 정수여야 함"; return false; }
        if (ci.Need == -2) { err = "coop.need는 1 이상의 정수여야 함"; return false; }

        CoopKind kind = CoopKind.Escort;
        string item = "";
        bool hasGrave = false;
        int gx = 0, gy = 0;

        if (op == CoopOpKind.Open)
        {
            if (!AICoopBoard.TryParseKind(ci.Kind, out kind))
            {
                err = $"coop.kind는 escort 또는 help여야 함('{ci.Kind}')";
                return false;
            }
            if (!string.IsNullOrWhiteSpace(ci.Item))
            {
                string rawItem = ci.Item.Trim();
                string canonical = validateItem != null ? validateItem(rawItem) : rawItem;
                if (string.IsNullOrEmpty(canonical))
                {
                    err = $"알 수 없는 coop.item '{rawItem}'";
                    return false;
                }
                item = canonical;
            }
            if (kind == CoopKind.Escort && tryResolveGrave != null && tryResolveGrave(ci.Where, out gx, out gy))
                hasGrave = true;
        }

        List<string> toIds = null;
        bool broadcastAll = op == CoopOpKind.Notify && ci.To != null
            && ci.To.Exists(t => string.Equals((t ?? "").Trim(), "all", StringComparison.OrdinalIgnoreCase));
        if (broadcastAll && ci.To.Count != 1)
        {
            err = "coop.to에서 'all'은 단독으로만 사용할 수 있음";
            return false;
        }
        if (!broadcastAll && ci.To != null && ci.To.Count > 0)
        {
            toIds = new List<string>(ci.To.Count);
            for (int i = 0; i < ci.To.Count; i++)
            {
                string raw = (ci.To[i] ?? "").Trim();
                if (raw.Length == 0) continue;
                string resolved = resolveMemberId != null ? resolveMemberId(raw) : raw;
                if (string.IsNullOrEmpty(resolved))
                {
                    err = $"coop.to 대상 '{raw}'은(는) 동료 AI가 아님";
                    return false;
                }
                toIds.Add(resolved);
            }
            if (toIds.Count == 0)
            {
                err = "coop.to에 유효한 동료 AI가 없음";
                return false;
            }
        }

        opReq = new CoopOpRequest
        {
            Op = op,
            RequestId = (ci.Id ?? "").Trim(),
            Kind = kind,
            What = ci.What ?? "",
            Where = ci.Where ?? "",
            Item = item,
            Count = ci.Count,
            Need = ci.Need,
            Note = ci.Note ?? "",
            ToIds = toIds,
            BroadcastAll = broadcastAll,
            HasGraveLink = hasGrave,
            GraveX = gx,
            GraveY = gy,
        };
        return true;
    }

    public static CoopApplyTxn ApplyBatch(
        AICoopBoard board,
        string actorId,
        string actorName,
        IList<CoopInput> inputs,
        string decision,
        bool talkOnly,
        bool refusedAll,
        IReadOnlyList<CoopMemberInfo> online,
        float now,
        Func<string, string> resolveMemberId,
        Func<string, string> validateItem,
        GraveResolver tryResolveGrave,
        Func<long> nextSeq,
        Action<string> onReject,
        Action<CoopOpKind, CoopOpResult> onApplied,
        Action<string> onRefusedLog = null,
        CoopNotifyContext notifyCtx = null)
    {
        if (board == null || string.IsNullOrEmpty(actorId) || inputs == null || inputs.Count == 0) return null;

        bool pairedWithSet = string.Equals(decision, "set", StringComparison.Ordinal);
        bool setAlreadyRefused = pairedWithSet && (talkOnly || refusedAll);
        var onlineCopy = online != null ? new List<CoopMemberInfo>(online) : new List<CoopMemberInfo>();

        int limit = Math.Min(2, inputs.Count);
        bool mayCommit = pairedWithSet && !setAlreadyRefused && HasPotentialCommitOp(inputs, limit);

        var txn = new CoopApplyTxn
        {
            SnapBefore = mayCommit ? board.CaptureSnapshot() : null,
            ActorId = actorId,
            ActorName = string.IsNullOrEmpty(actorName) ? actorId : actorName,
            Online = onlineCopy,
        };

        bool TellAndTrack(CoopOpKind op, string id, string reason)
        {
            if (board.TellRefused(txn.ActorId, txn.ActorName, op, id, reason, now))
            {
                txn.RefusedOps.Add((op, id, reason));
                return true;
            }
            return false;
        }

        for (int i = 0; i < limit; i++)
        {
            if (!TryBuildOp(inputs[i], resolveMemberId, validateItem, tryResolveGrave, out var opReq, out string buildErr))
            {
                bool told = inputs[i] != null && AICoopBoard.TryParseOp(inputs[i].Op, out CoopOpKind badOp)
                    && TellAndTrack(badOp, inputs[i].Id, buildErr);
                if (told) onRefusedLog?.Invoke(buildErr);
                else onReject?.Invoke(buildErr);
                continue;
            }

            bool isCommit = IsCommitmentOp(board, opReq.Op, opReq.RequestId);
            if (isCommit && setAlreadyRefused)
            {
                if (TellAndTrack(opReq.Op, opReq.RequestId, RollbackCommitWhy))
                    onRefusedLog?.Invoke(RollbackCommitWhy);
                else
                    onReject?.Invoke(RollbackCommitWhy);
                continue;
            }

            long doneSeq = opReq.Op == CoopOpKind.Done && nextSeq != null ? nextSeq() : 0;
            if (opReq.Op == CoopOpKind.Notify) notifyCtx ??= new CoopNotifyContext();
            var res = board.TryApply(txn.ActorId, txn.ActorName, opReq, onlineCopy, now, doneSeq, notifyCtx);
            if (res.Ok)
            {
                if (mayCommit && isCommit)
                {
                    txn.HasCommittedOp = true;
                    txn.CommitOps.Add(opReq);
                }
                else
                {
                    txn.NonCommitOps.Add(opReq);
                    txn.NonCommitDoneSeqs.Add(doneSeq);
                }
                onApplied?.Invoke(opReq.Op, res);
            }
            else
            {
                string rejectMsg = $"coop {opReq.Op}: {res.RejectReason}";
                if (TellAndTrack(opReq.Op, opReq.RequestId, res.RejectReason))
                    onRefusedLog?.Invoke(rejectMsg);
                else
                    onReject?.Invoke(rejectMsg);
            }
        }

        return txn;
    }

    public static void RollbackCommit(
        AICoopBoard board,
        CoopApplyTxn txn,
        float now,
        Action<string> onReject,
        Action<string> onRefusedLog = null)
    {
        if (board == null || txn == null || !txn.HasCommittedOp || txn.SnapBefore == null) return;
        board.RestoreSnapshot(txn.SnapBefore);
        txn.HasCommittedOp = false;
        if (txn.NonCommitOps != null)
        {
            for (int i = 0; i < txn.NonCommitOps.Count; i++)
            {
                var op = txn.NonCommitOps[i];
                long seq = txn.NonCommitDoneSeqs != null && i < txn.NonCommitDoneSeqs.Count ? txn.NonCommitDoneSeqs[i] : 0;
                var rr = board.TryApply(txn.ActorId, txn.ActorName, op, txn.Online, now, seq);
                if (!rr.Ok) onReject?.Invoke($"coop {op.Op}: {rr.RejectReason}");
            }
        }
        for (int i = 0; i < txn.RefusedOps.Count; i++)   // the restore took back their news too
            board.TellRefused(txn.ActorId, txn.ActorName, txn.RefusedOps[i].op, txn.RefusedOps[i].id, txn.RefusedOps[i].reason, now);
        for (int i = 0; i < txn.CommitOps.Count; i++)
        {
            bool told = board.TellRefused(txn.ActorId, txn.ActorName, txn.CommitOps[i].Op, txn.CommitOps[i].RequestId, RollbackCommitWhy, now);
            if (told) onRefusedLog?.Invoke(RollbackCommitWhy);
            else onReject?.Invoke(RollbackCommitWhy);
        }
    }
}
