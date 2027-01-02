using System;
using System.Collections.Generic;

public sealed class CoopNotice
{
    public readonly string RequestId, ActorId, Kind;
    public readonly int Dist;
    public readonly string Detail;
    internal readonly CoopNoticeTracker.Occurrence Change;

    internal CoopNotice(string requestId, string actorId, string kind, CoopNoticeTracker.Occurrence change, int dist = 0, string detail = "")
    {
        RequestId = requestId;
        ActorId = actorId;
        Kind = kind;
        Change = change;
        Dist = dist;
        Detail = detail ?? "";
    }
}

public sealed class CoopDeliveryMark
{
    internal readonly string RequestId;
    internal readonly bool? Near;
    internal readonly CoopNoticeTracker.NearTrack NearTrack;
    internal readonly int NearVersion;

    internal CoopDeliveryMark(string requestId, bool? near, CoopNoticeTracker.NearTrack nearTrack, int nearVersion)
    {
        RequestId = requestId;
        Near = near;
        NearTrack = nearTrack;
        NearVersion = nearVersion;
    }
}

public sealed class CoopNoticeBatch
{
    public readonly List<CoopNotice> Notices;
    internal readonly List<CoopDeliveryMark> Marks;

    public int Count => Notices.Count;

    internal CoopNoticeBatch(List<CoopNotice> notices, List<CoopDeliveryMark> marks)
    {
        Notices = notices ?? new List<CoopNotice>();
        Marks = marks ?? new List<CoopDeliveryMark>();
    }
}

public sealed class CoopNoticeTracker
{
    // A new occurrence for the same key must survive settlement of an older report.
    internal sealed class Occurrence { public bool Told; }

    internal sealed class NearTrack
    {
        public bool IsNear;
        public int Version;
        public Occurrence Arrival;
    }

    internal sealed class StraggleTrack
    {
        public bool Grouped;
        public Occurrence Notice;
    }

    private Dictionary<(string, string, string, string), Occurrence> _active =
        new Dictionary<(string, string, string, string), Occurrence>();
    private Dictionary<(string, string, string), NearTrack> _near =
        new Dictionary<(string, string, string), NearTrack>();
    private Dictionary<(string, string, string), StraggleTrack> _straggle =
        new Dictionary<(string, string, string), StraggleTrack>();

    public static bool IsSelfWaitingForArrival(CoopProgressView self)
        => self != null && !self.Unknown && !self.Down
           && (self.Wait == "hold"
               || (string.IsNullOrEmpty(self.GoalVerb) && string.IsNullOrEmpty(self.Wait)));

    public static bool IsPeerBasePrepVerb(string verb)
        => verb == "store" || verb == "take" || verb == "maintain"
            || verb == "craft" || verb == "cook" || verb == "farm";

    public void Clear()
    {
        _active.Clear();
        _near.Clear();
        _straggle.Clear();
    }

    public CoopNoticeBatch Refresh(string memberId, List<CoopView> views)
    {
        var pending = new List<CoopNotice>();
        var marks = new List<CoopDeliveryMark>();
        var nextActive = new Dictionary<(string, string, string, string), Occurrence>();
        var nextNear = new Dictionary<(string, string, string), NearTrack>();
        var nextStraggle = new Dictionary<(string, string, string), StraggleTrack>();

        foreach (var view in views)
        {
            view.Priority = false;
            if (view.State != "active" && view.State != "open") continue;
            if (view.Role != "requester" && view.Role != "partner") continue;

            bool active = view.State == "active";
            bool escort = view.Kind == "escort";
            CoopProgressView self = null;
            foreach (var p in view.Progress)
            {
                if (p.MemberId == memberId) { self = p; break; }
            }

            // Priority within a request: down > straggle > near_arrival.
            var viewDown = new List<CoopNotice>();
            var viewStraggle = new List<CoopNotice>();
            var viewNear = new List<CoopNotice>();

            foreach (var peer in view.Progress)
            {
                if (string.IsNullOrEmpty(peer.MemberId) || peer.MemberId == memberId) continue;

                ObserveFlag(viewDown, "down", peer.MemberId, active && peer.Down, peer.Unknown);

                if (!escort) continue;

                var pKey = (view.Id, memberId, peer.MemberId);

                // Out-of-base escort distance straggle (requester only).
                if (view.Role == "requester")
                {
                    _straggle.TryGetValue(pKey, out var st);
                    if (!active)
                    {
                        if (st != null)
                        {
                            st.Grouped = false;
                            st.Notice = null;
                            nextStraggle[pKey] = st;
                        }
                    }
                    else if (self == null || self.Unknown || peer.Unknown || !peer.Dist.HasValue)
                    {
                        if (st != null) nextStraggle[pKey] = st;
                    }
                    else
                    {
                        if (st == null) st = new StraggleTrack();
                        nextStraggle[pKey] = st;
                        if (self.Down || self.InBase || peer.Down || peer.InBase)
                        {
                            st.Grouped = false;
                            st.Notice = null;
                        }
                        else if (peer.WarpPursuing) st.Notice = null;
                        else if (self.GoalVerb == "home" && peer.GoalVerb == "home")
                        {
                            if (st.Notice != null && !st.Notice.Told) st.Notice = null;
                        }
                        else
                        {
                            int dist = peer.Dist.Value;
                            if (dist <= CoopParams.StraggleRejoinTiles)
                            {
                                st.Grouped = true;
                                st.Notice = null;
                            }
                            else if (st.Grouped && (st.Notice == null || !st.Notice.Told))
                            {
                                string detail = peer.Wait == "combat" ? "전투 중"
                                    : peer.Wait == "blocked" ? "막힘"
                                    : peer.Wait == "held" ? "보류" : "";
                                bool troubled = detail.Length > 0;
                                bool drifted = dist > CoopParams.StraggleDistTiles
                                    || (troubled && dist > CoopParams.StraggleTroubledDistTiles);
                                if (drifted)
                                {
                                    if (st.Notice == null) st.Notice = new Occurrence();
                                    viewStraggle.Add(new CoopNotice(view.Id, peer.MemberId, "straggle", st.Notice, dist, detail));
                                    view.Priority = true;
                                }
                            }
                        }
                    }
                }

                // Proximity arrival is restricted to requester-partner pairs (no partner-partner chorus).
                bool isRequesterPair = view.Role == "requester"
                    || string.Equals(peer.MemberId, view.ById, StringComparison.Ordinal);
                if (!isRequesterPair) continue;

                // Proximity arrival (<= 8 tiles enter, > 28 tiles re-arm).
                _near.TryGetValue(pKey, out var nt);
                if (peer.Unknown || !peer.Dist.HasValue)
                {
                    if (nt != null) nextNear[pKey] = nt;
                }
                else
                {
                    int dist = peer.Dist.Value;
                    bool enterNear = dist <= CoopParams.NearEnterTiles;
                    bool exitNear = dist > CoopParams.NearExitTiles;
                    bool? markNear = enterNear ? true : exitNear ? false : (bool?)null;

                    if (nt == null)
                    {
                        nt = new NearTrack { IsNear = enterNear };
                        nextNear[pKey] = nt;
                        marks.Add(new CoopDeliveryMark(view.Id, markNear, nt, nt.Version));
                    }
                    else
                    {
                        nextNear[pKey] = nt;
                        if (!active)
                        {
                            nt.Arrival = null;
                        }
                        else
                        {
                            bool suppressNear = !IsSelfWaitingForArrival(self) || IsPeerBasePrepVerb(peer.GoalVerb);

                            if (nt.IsNear)
                            {
                                if (exitNear)
                                {
                                    nt.IsNear = false;
                                    nt.Version++;
                                    nt.Arrival = null;
                                }
                                else if (nt.Arrival != null && !nt.Arrival.Told)
                                {
                                    if (suppressNear) nt.Arrival = null;
                                    else
                                    {
                                        viewNear.Add(new CoopNotice(view.Id, peer.MemberId, "near_arrival", nt.Arrival));
                                        view.Priority = true;
                                    }
                                }
                            }
                            else if (enterNear)
                            {
                                nt.IsNear = true;
                                nt.Version++;
                                if (suppressNear)
                                {
                                    nt.Arrival = null;
                                }
                                else
                                {
                                    nt.Arrival = new Occurrence();
                                    viewNear.Add(new CoopNotice(view.Id, peer.MemberId, "near_arrival", nt.Arrival));
                                    view.Priority = true;
                                }
                            }
                        }
                        marks.Add(new CoopDeliveryMark(view.Id, markNear, nt, nt.Version));
                    }
                }
            }

            pending.AddRange(viewDown);
            pending.AddRange(viewStraggle);
            pending.AddRange(viewNear);

            void ObserveFlag(List<CoopNotice> target, string kind, string actorId, bool present, bool retain)
            {
                var key = (view.Id, memberId, actorId, kind);
                _active.TryGetValue(key, out var occurrence);
                if (!present)
                {
                    if (retain && occurrence != null) nextActive[key] = occurrence;
                    return;
                }
                if (occurrence == null) occurrence = new Occurrence();
                nextActive[key] = occurrence;
                if (occurrence.Told) return;
                target.Add(new CoopNotice(view.Id, actorId, kind, occurrence));
                view.Priority = true;
            }
        }

        // Keep board order within each group, including equal timestamps.
        int firstOrdinary = 0;
        for (int i = 0; i < views.Count; i++)
        {
            var view = views[i];
            if (!view.Priority) continue;
            if (firstOrdinary != i)
            {
                views.RemoveAt(i);
                views.Insert(firstOrdinary, view);
            }
            firstOrdinary++;
        }
        _active = nextActive;
        _near = nextNear;
        _straggle = nextStraggle;
        return new CoopNoticeBatch(pending, marks);
    }

    public static CoopNoticeBatch Shown(CoopNoticeBatch batch, ICollection<string> shown, IReadOnlyList<CoopAlertEvent> deliveredAlerts)
    {
        if (batch == null || shown == null) return null;
        var delivered = new List<CoopNotice>();
        if (deliveredAlerts != null && deliveredAlerts.Count > 0)
        {
            for (int i = 0; i < batch.Notices.Count; i++)
            {
                var n = batch.Notices[i];
                if (!shown.Contains(n.RequestId)) continue;
                bool found = false;
                for (int j = 0; j < deliveredAlerts.Count; j++)
                {
                    var ev = deliveredAlerts[j];
                    if (ev != null && ev.EventKind == "progress"
                        && string.Equals(ev.RequestId, n.RequestId, StringComparison.Ordinal)
                        && string.Equals(ev.ActorId, n.ActorId, StringComparison.Ordinal)
                        && string.Equals(ev.NoticeKind, n.Kind, StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }
                if (found) delivered.Add(n);
            }
        }
        return new CoopNoticeBatch(delivered, batch.Marks.FindAll(m => shown.Contains(m.RequestId)));
    }

    public static void Accept(CoopNoticeBatch shown)
    {
        if (shown == null) return;
        foreach (var notice in shown.Notices) notice.Change.Told = true;
        foreach (var mark in shown.Marks)
        {
            if (mark.NearTrack != null && mark.Near.HasValue
                && mark.NearVersion == mark.NearTrack.Version
                && (mark.NearTrack.Arrival == null || mark.NearTrack.Arrival.Told))
            {
                if (mark.NearTrack.IsNear != mark.Near.Value)
                {
                    mark.NearTrack.IsNear = mark.Near.Value;
                    mark.NearTrack.Version++;
                }
                if (!mark.Near.Value) mark.NearTrack.Arrival = null;
            }
        }
    }
}

public sealed class DirectMentionWakeTracker
{
    public const float CooldownSeconds = 25f;
    public const int HoldMaxCount = 2;

    private readonly Dictionary<(string speakerId, string targetId), float> _cooldownUntil =
        new Dictionary<(string speakerId, string targetId), float>();
    private readonly Dictionary<string, int> _holdCount =
        new Dictionary<string, int>(StringComparer.Ordinal);

    public bool CanWake(string speakerId, string targetId, float now)
    {
        if (string.IsNullOrEmpty(speakerId) || string.IsNullOrEmpty(targetId)
            || string.Equals(speakerId, targetId, StringComparison.Ordinal))
            return false;
        if (_cooldownUntil.TryGetValue((speakerId, targetId), out float until) && now < until)
            return false;
        int cnt = _holdCount.TryGetValue(targetId, out int cur) ? cur : 0;
        return cnt < HoldMaxCount;
    }

    public bool TryConsume(string speakerId, string targetId, float now)
    {
        if (!CanWake(speakerId, targetId, now)) return false;
        _cooldownUntil[(speakerId, targetId)] = now + CooldownSeconds;
        int prev = _holdCount.TryGetValue(targetId, out int cur) ? cur : 0;
        _holdCount[targetId] = prev + 1;
        return true;
    }

    public void OnMemberLeftHold(string memberId)
    {
        if (!string.IsNullOrEmpty(memberId)) _holdCount.Remove(memberId);
    }

    public void Clear()
    {
        _cooldownUntil.Clear();
        _holdCount.Clear();
    }
}
