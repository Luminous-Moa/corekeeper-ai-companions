using System;
using System.Collections.Generic;

public sealed class CoopNotice
{
    public readonly string RequestId, ActorId, Kind;
    internal readonly CoopNoticeTracker.Occurrence Change;

    internal CoopNotice(string requestId, string actorId, string kind, CoopNoticeTracker.Occurrence change)
    {
        RequestId = requestId;
        ActorId = actorId;
        Kind = kind;
        Change = change;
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

    private Dictionary<(string, string, string, string), Occurrence> _active =
        new Dictionary<(string, string, string, string), Occurrence>();
    private Dictionary<(string, string, string), NearTrack> _near =
        new Dictionary<(string, string, string), NearTrack>();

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
    }

    public CoopNoticeBatch Refresh(string memberId, List<CoopView> views)
    {
        var pending = new List<CoopNotice>();
        var marks = new List<CoopDeliveryMark>();
        var nextActive = new Dictionary<(string, string, string, string), Occurrence>();
        var nextNear = new Dictionary<(string, string, string), NearTrack>();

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

            // Priority within a request: down > near_arrival.
            var viewDown = new List<CoopNotice>();
            var viewNear = new List<CoopNotice>();

            foreach (var peer in view.Progress)
            {
                if (string.IsNullOrEmpty(peer.MemberId) || peer.MemberId == memberId) continue;

                ObserveFlag(viewDown, "down", peer.MemberId, active && peer.Down, peer.Unknown);

                if (!escort) continue;

                var pKey = (view.Id, memberId, peer.MemberId);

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
        return new CoopNoticeBatch(pending, marks);
    }

    public static CoopNoticeBatch Shown(CoopNoticeBatch batch, ICollection<string> shown)
    {
        if (batch == null || shown == null) return null;
        return new CoopNoticeBatch(
            batch.Notices.FindAll(n => shown.Contains(n.RequestId)),
            batch.Marks.FindAll(m => shown.Contains(m.RequestId)));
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
