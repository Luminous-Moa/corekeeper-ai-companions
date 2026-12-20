using System;
using System.Collections.Generic;

public sealed class CoopNotice
{
    public readonly string RequestId, ActorId, Kind, Detail;
    internal readonly CoopNoticeTracker.Occurrence Change;

    internal CoopNotice(string requestId, string actorId, string kind, string detail, CoopNoticeTracker.Occurrence change)
    {
        RequestId = requestId;
        ActorId = actorId;
        Kind = kind;
        Detail = detail ?? "";
        Change = change;
    }
}

public sealed class CoopDeliveryMark
{
    internal readonly string RequestId, Bucket;
    internal readonly bool? Near;
    internal readonly CoopNoticeTracker.BucketTrack BucketTrack;
    internal readonly CoopNoticeTracker.NearTrack NearTrack;

    internal CoopDeliveryMark(
        string requestId, string bucket, bool? near,
        CoopNoticeTracker.BucketTrack bucketTrack, CoopNoticeTracker.NearTrack nearTrack)
    {
        RequestId = requestId;
        Bucket = bucket ?? "";
        Near = near;
        BucketTrack = bucketTrack;
        NearTrack = nearTrack;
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

    internal sealed class BucketTrack
    {
        public string ToldBucket = "";
        public string PendingBucket = "";
        public Occurrence Pending;
    }

    internal sealed class NearTrack
    {
        public bool IsNear;
        public Occurrence Arrival;
    }

    private Dictionary<(string, string, string, string), Occurrence> _active =
        new Dictionary<(string, string, string, string), Occurrence>();
    private Dictionary<(string, string, string), BucketTrack> _buckets =
        new Dictionary<(string, string, string), BucketTrack>();
    private Dictionary<(string, string, string), NearTrack> _near =
        new Dictionary<(string, string, string), NearTrack>();

    public void Clear()
    {
        _active.Clear();
        _buckets.Clear();
        _near.Clear();
    }

    private static bool IsPrepVerb(string verb)
        => verb == "use" || verb == "maintain" || verb == "equip" || verb == "unequip"
            || verb == "take" || verb == "craft" || verb == "cook" || verb == "sleep"
            || verb == "store" || verb == "tidy";

    private static bool IsMoveVerb(string verb)
        => verb == "follow" || verb == "goto" || verb == "recover_grave" || verb == "explore" || verb == "home";

    internal static string BucketOf(CoopProgressView peer)
    {
        if (peer == null || peer.Unknown || peer.Down) return "";
        string verb = peer.GoalVerb ?? "";
        if (IsMoveVerb(verb))
        {
            string now = string.IsNullOrEmpty(peer.Now) ? verb : peer.Now;
            return "move:" + now;
        }
        if (verb == "hold" || peer.Wait == "hold") return "hold";
        if (IsPrepVerb(verb)) return "prep";
        if (!string.IsNullOrEmpty(verb)) return "other:" + verb;
        return "";
    }

    private static bool IsFollowSuppressedBucket(string bucket)
        => bucket.StartsWith("move:goto", StringComparison.Ordinal)
            || bucket.StartsWith("move:recover_grave", StringComparison.Ordinal)
            || bucket.StartsWith("move:explore", StringComparison.Ordinal);

    private static string BucketDetail(CoopProgressView peer, string bucket)
    {
        if (bucket.StartsWith("move:", StringComparison.Ordinal)) return bucket.Substring(5);
        if (bucket == "hold") return "대기";
        if (bucket == "prep") return string.IsNullOrEmpty(peer?.Now) ? "준비" : peer.Now;
        if (bucket.StartsWith("other:", StringComparison.Ordinal)) return string.IsNullOrEmpty(peer?.Now) ? bucket.Substring(6) : peer.Now;
        return peer?.Now ?? "";
    }

    public CoopNoticeBatch Refresh(string memberId, List<CoopView> views)
    {
        var pending = new List<CoopNotice>();
        var marks = new List<CoopDeliveryMark>();
        var nextActive = new Dictionary<(string, string, string, string), Occurrence>();
        var nextBuckets = new Dictionary<(string, string, string), BucketTrack>();
        var nextNear = new Dictionary<(string, string, string), NearTrack>();

        foreach (var view in views)
        {
            view.Priority = false;
            if (view.State != "active" && view.State != "open") continue;
            if (view.Role != "requester" && view.Role != "partner" && view.Role != "ready") continue;

            bool active = view.State == "active";
            bool escort = view.Kind == "escort";
            CoopProgressView self = null;
            foreach (var p in view.Progress)
            {
                if (p.MemberId == memberId) { self = p; break; }
            }

            // Priority within a request: down > blocked > near_arrival > progress_change.
            var viewDown = new List<CoopNotice>();
            var viewBlocked = new List<CoopNotice>();
            var viewNear = new List<CoopNotice>();
            var viewChange = new List<CoopNotice>();

            foreach (var peer in view.Progress)
            {
                if (string.IsNullOrEmpty(peer.MemberId) || peer.MemberId == memberId) continue;

                ObserveFlag(viewDown, "down", peer.MemberId, active && peer.Down, peer.Unknown);
                ObserveFlag(viewBlocked, "blocked", peer.MemberId, peer.Blocked && !peer.Unknown && !peer.Down,
                    peer.Unknown || peer.Deferred || peer.FollowUndecided);

                if (!escort) continue;

                var pKey = (view.Id, memberId, peer.MemberId);

                // 1) Action / plan bucket transitions.
                string bucket = BucketOf(peer);
                _buckets.TryGetValue(pKey, out var bt);
                if (string.IsNullOrEmpty(bucket))
                {
                    if (bt != null)
                    {
                        if (peer.Down) { bt.Pending = null; bt.PendingBucket = ""; }
                        nextBuckets[pKey] = bt;
                    }
                }
                else if (bt == null)
                {
                    bt = new BucketTrack { ToldBucket = bucket };
                    nextBuckets[pKey] = bt;
                    marks.Add(new CoopDeliveryMark(view.Id, bucket, null, bt, null));
                }
                else
                {
                    nextBuckets[pKey] = bt;
                    marks.Add(new CoopDeliveryMark(view.Id, bucket, null, bt, null));
                    if (!active)
                    {
                        bt.Pending = null;
                        bt.PendingBucket = "";
                    }
                    else if (bucket == bt.ToldBucket)
                    {
                        bt.Pending = null;
                        bt.PendingBucket = "";
                    }
                    else
                    {
                        bool iFollowPeer = self != null && self.FollowingId == peer.MemberId;
                        if (iFollowPeer && IsFollowSuppressedBucket(bucket))
                        {
                            bt.ToldBucket = bucket;
                            bt.Pending = null;
                            bt.PendingBucket = "";
                        }
                        else
                        {
                            if (bt.Pending == null || bt.PendingBucket != bucket)
                            {
                                bt.PendingBucket = bucket;
                                bt.Pending = new Occurrence();
                            }
                            if (!bt.Pending.Told)
                            {
                                viewChange.Add(new CoopNotice(view.Id, peer.MemberId, "progress_change",
                                    BucketDetail(peer, bucket), bt.Pending));
                                view.Priority = true;
                            }
                        }
                    }
                }

                // 2) Proximity arrival (<= 8 tiles enter, > 12 tiles re-arm).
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
                        marks.Add(new CoopDeliveryMark(view.Id, "", markNear, null, nt));
                    }
                    else
                    {
                        nextNear[pKey] = nt;
                        marks.Add(new CoopDeliveryMark(view.Id, "", markNear, null, nt));
                        if (!active)
                        {
                            nt.Arrival = null;
                        }
                        else
                        {
                            bool suppressNear = (self != null && self.FollowingId == peer.MemberId)
                                || (self != null && (self.GoalVerb == "goto" || self.GoalVerb == "recover_grave")
                                    && peer.FollowingId == memberId);

                            if (nt.IsNear)
                            {
                                if (exitNear)
                                {
                                    nt.IsNear = false;
                                    nt.Arrival = null;
                                }
                                else if (nt.Arrival != null && !nt.Arrival.Told)
                                {
                                    if (suppressNear) nt.Arrival = null;
                                    else
                                    {
                                        viewNear.Add(new CoopNotice(view.Id, peer.MemberId, "near_arrival", "", nt.Arrival));
                                        view.Priority = true;
                                    }
                                }
                            }
                            else if (enterNear)
                            {
                                nt.IsNear = true;
                                if (suppressNear)
                                {
                                    nt.Arrival = null;
                                }
                                else
                                {
                                    nt.Arrival = new Occurrence();
                                    viewNear.Add(new CoopNotice(view.Id, peer.MemberId, "near_arrival", "", nt.Arrival));
                                    view.Priority = true;
                                }
                            }
                        }
                    }
                }
            }

            pending.AddRange(viewDown);
            pending.AddRange(viewBlocked);
            pending.AddRange(viewNear);
            pending.AddRange(viewChange);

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
                target.Add(new CoopNotice(view.Id, actorId, kind, "", occurrence));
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
        _buckets = nextBuckets;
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
            if (mark.BucketTrack != null && !string.IsNullOrEmpty(mark.Bucket))
            {
                mark.BucketTrack.ToldBucket = mark.Bucket;
                if (mark.BucketTrack.PendingBucket == mark.Bucket && mark.BucketTrack.Pending != null)
                    mark.BucketTrack.Pending.Told = true;
            }
            if (mark.NearTrack != null && mark.Near.HasValue
                && (mark.NearTrack.Arrival == null || mark.NearTrack.Arrival.Told))
            {
                if (mark.Near.Value)
                {
                    mark.NearTrack.IsNear = true;
                }
                else
                {
                    mark.NearTrack.IsNear = false;
                    mark.NearTrack.Arrival = null;
                }
            }
        }
    }
}
