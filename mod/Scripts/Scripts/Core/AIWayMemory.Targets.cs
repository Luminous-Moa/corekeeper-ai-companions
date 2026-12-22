// AIWayMemory.Targets — the failure memory read for the targets the code plans a way to (a remembered ore, a craft's ore, an
// expedition target, a chest). Unity-free (core-tests GWM). The game side hands its knowledge in (AIWayLayer.Targets.cs).
//   NotePlanNone  a plan found no way to a cell (null): one record at the cell, PlanNoneSeconds. Again from about the same place
//                 within PlanNoneAgainSeconds changes nothing; from past the distance rule (or with no place known before) the
//                 record takes the new place and its clock starts again
//   PlanNoneOut   a choice the code makes is left out: a way not found from about here (a far walk's stop too, alsoTrip)
//   FoundWay      a way found to the cell lets its PlanNone go
//   PlanSays      what a plan to a target says of its way: Found — a whole way; Leg — a first leg (the rest past the decision window
//                 or the known ground's end); None — no plan, or a first leg that ends in a pocket (ShutLeg) with no old edge gate's
//                 leg out of it (nothing past its end is known to walk); EnclosedWords: such a leg said as no way
//   Planned       what a plan's answer notes: no way — NotePlanNone from the body; a whole way — FoundWay; a first leg — nothing
//   PlanNoneTiles the cells the code's choosing leaves out now (a way not found from about here; a far walk's stop, alsoTrip)
//   PlanNoneFact  the record of a cell wherever the body stands (a fact read)
//   NoteTripStop  a far walk stopped on its way to a target: TripStopSeconds, or the member's seen map round the closest it got
//                 changes (SideRing tiles), a better tool, the target reached (Arrived)
//   TripNote      the stop's fact on the target's option ("" none)
//   NoteFill      a fill failed at a cell for the cell's own fault (FillFailed, the kind its sub: FillFailedSeconds, sooner when the
//                 cell's layers change); the kind turned off too (FillKindOff, FillKindOffSeconds). Neither is loaded again
//   FillBans      the cells and kinds the member's plans do not fill now
//   Recheck…      a way not found is planned again when the member's map revision or its best tool moved on since its plan: a
//                 round every RecheckSeconds (RecheckRound), the live PlanNone records within RecheckTiles of the body whose
//                 grounds moved on, the longest not rechecked first, then the nearest (RecheckPick); marked before the search
//                 (RecheckMark); a way that reaches the target lets the record go (RecheckResult, by=recheck) — no way leaves the
//                 record and its clock as they were (its time cap runs from the failure noted)
//   ChestFound    a chest reached or a way to it found: its PlanNone and the walk failure at its cell let go
//   ChestWayAt    the way to a chest as its facts read it, wherever the body stands: a way not found (PlanNone) or a walk there
//                 failed (Failed) at its cell; ChestExpiry: the earliest end of such records' time (with ChestVer, a snapshot's key)
//   NoteTakeWalk  a take's walk to a chest failed (the chest's cell, a walk failure: FailSeconds) — noted where the walk's own end may
//                 not reach the entrance (a take inside another run); TakeEndNoted: the entrance's end of that same take, in the same
//                 frame at the same cell, is the record already noted (not noted twice)
//   FactsFor      the facts of a place as the reports read them
//   ChestRec      the reason of a chest's live way record wherever the body stands (PlanNone, Failed; None: no record) — WayChestOrder ranks it
using System;
using System.Collections.Generic;

public enum WayPlanSays { None, Found, Leg }

// the order the chests of a store / take the upper model or the host asked for are tried in: no record first, then a walk failed there
// (Failed), a way not found (PlanNone) last — a past failure only orders, it never leaves a chest out
public static class WayChestOrder
{
    public static int Rank(WayReason rec) => rec == WayReason.PlanNone || rec == WayReason.NoPath ? 2 : rec == WayReason.Failed ? 1 : 0;
}

public sealed partial class AIWayMemory
{
    public static WayPlanSays PlanSays(bool hasPlan, bool partial, bool shutLeg, bool hasEdgeLeg)
        => !hasPlan || partial && shutLeg && !hasEdgeLeg ? WayPlanSays.None : partial ? WayPlanSays.Leg : WayPlanSays.Found;
    public static string EnclosedWords(string frontWords) => AIWindowLeg.NoCloserHead + "(" + (frontWords ?? "") + ")";
    public void Planned(IWayNow me, int x, int y, WayPlanSays says, string why, string key, int mapRev)
    {
        if (says == WayPlanSays.None) NotePlanNone(me, x, y, why, key, null, true, mapRev);
        else if (says == WayPlanSays.Found) FoundWay(me, x, y);
    }

    static readonly Func<WayReason, bool> OnlyPlanNone = w => w == WayReason.PlanNone;
    static readonly Func<WayReason, bool> PlanNoneOrTrip = w => w == WayReason.PlanNone || w == WayReason.TripStop;

    // the live PlanNone of a cell as it is (nothing let go, nothing judged)
    WayFail PlanNoneAt(int x, int y)
    {
        foreach (var r in Near(WayPlace.Tile(x, y))) if (r.Live && r.Reason == WayReason.PlanNone && r.Place.Kind == WayPlaceKind.Tile && r.Place.X == x && r.Place.Y == y) return r;
        return null;
    }

    // from: the place the plan was made from (null: the body when fromBody and known, else not known); mapRev: the member's map
    // revision now (a recheck is due once it moves on)
    public WayFail NotePlanNone(IWayNow me, int x, int y, string why, string key, (int x, int y)? from, bool fromBody, int mapRev)
    {
        float now = me.Now; why = why ?? "";
        bool known = from.HasValue || fromBody && WayNowAt.BodyKnown(me);
        var at = from ?? (known ? me.Body : default);
        var same = PlanNoneAt(x, y);
        bool elsewhere = same != null && known && (!same.Ev.FromKnown || MovedFrom(same.Ev, x, y, at, 0));
        if (same != null && !elsewhere && now - same.At < P.PlanNoneAgainSeconds) return same;
        SeeTool(me.Tool);
        var ev = new WayEvidence { From = at, FromKnown = known, FromRule = FromRule.Scaled, Tool = ToolHigh, InRange = me.InRange(x, y), Blocks = why };
        var r = Note(WayPlace.Tile(x, y, 0f, false, key ?? ""), WayReason.PlanNone, "", ev, 0, "길 못 찾음: " + why, now, me.Unix);
        if (r != null) { r.RecheckRev = mapRev; r.RecheckTool = ToolHigh; }
        return r;
    }

    public bool PlanNoneOut(IWayNow me, int x, int y, bool alsoTrip, out WayFail rec)
    {
        var v = Ask(WayChooser.Code, WayPlace.Tile(x, y), me, new WayAskFor { Reasons = alsoTrip ? PlanNoneOrTrip : OnlyPlanNone });
        rec = v.Rec;
        return v.Skip;
    }

    // a way found to the cell (a plan reached it, a recheck found it): its PlanNone lets go — how many
    public int FoundWay(IWayNow me, int x, int y, string by = "found") => Release(WayPlace.Tile(x, y), r => r.Reason == WayReason.PlanNone, by, me.Now, me.Unix);
    // A chest reached releases PlanNone and walk Failed at its cell; ChestToolSeal is released only on confirmed NoteOpened.
    public int ChestFound(IWayNow me, int x, int y) => Release(WayPlace.Tile(x, y), r => r.Reason == WayReason.PlanNone || (r.Reason == WayReason.Failed && r.Place.R <= 0f), "found", me.Now, me.Unix);

    // Records a confirmed target-side tool-short wall seal on a chest tile with its wall MapRing and required damage threshold.
    public WayFail NoteChestToolSeal(IWayNow me, int x, int y, int needDamage, int testedDamage, (int x, int y)[] blockTiles, string why)
    {
        if (me == null || needDamage <= 0) return null;
        var ringAt = blockTiles != null && blockTiles.Length > 0 ? blockTiles : new[] { (x, y) };
        int ringR = blockTiles != null && blockTiles.Length > 0 ? 1 : P.DestRing;
        var ev = WayRing.Of(me, ringAt, ringR, false);
        ev.NeedDamage = needDamage;
        ev.Tool = testedDamage;
        ev.InRange = true;
        ev.From = me.Body;
        ev.FromKnown = WayNowAt.BodyKnown(me);
        ev.FromRoom = me.Room;
        ev.Blocks = why ?? "";
        ev.BlockTiles = blockTiles;
        string words = $"도구 부족 벽(필요 채굴력 >{needDamage}{(testedDamage >= 0 ? $", 현재 {testedDamage}" : "")})";
        return Note(WayPlace.Tile(x, y, 0f, false, $"chest:{x},{y}"), WayReason.NoPath, "tool-seal", ev, 0, words, me.Now, me.Unix);
    }

    public int ReleaseChestToolSeal(int x, int y, string by, float now, long unix)
        => Release(WayPlace.Tile(x, y), r => r.Reason == WayReason.NoPath && r.Ev.ChestToolSeal && r.Place.R <= 0f, by, now, unix);

    public int ReleaseImmuneCleared(int x, int y, float now, long unix)
        => Release(WayPlace.Tile(x, y), r => (r.Reason == WayReason.Failed || r.Reason == WayReason.ActFailed || r.Reason == WayReason.PlanNone) && r.Place.R <= 0f, "immune_cleared", now, unix);

    public HashSet<(int x, int y)> PlanNoneTiles(IWayNow me, bool alsoTrip)
    {
        var set = new HashSet<(int x, int y)>(); var ask = new WayAskFor { Reasons = alsoTrip ? PlanNoneOrTrip : OnlyPlanNone };
        foreach (var r in LiveWhere(w => w.Place.Kind == WayPlaceKind.Tile && (w.Reason == WayReason.PlanNone || alsoTrip && w.Reason == WayReason.TripStop), me))
            if (Meets(r, r.Place, me, ask)) set.Add((r.Place.X, r.Place.Y));
        return set;
    }
    public WayFail PlanNoneFact(IWayNow me, int x, int y, bool alsoTrip) => AskPlace(WayChooser.Code, WayPlace.Tile(x, y), me, new WayAskFor { Reasons = alsoTrip ? PlanNoneOrTrip : OnlyPlanNone, Wherever = true }, 0, false).Rec;
    // a better tool held than the one the cell's way was last planned with (a plan again is due)
    public bool PlanNoneToolRecheck(IWayNow me, int x, int y) { var r = PlanNoneAt(x, y); return r != null && SeeTool(me.Tool) > r.RecheckTool; }

    // stopAt: where the walk stopped; closest: the closest it got; best: that distance; runKey: the walk's key (the record's key is trip:x,y)
    // Watches the map ring around closest only so unrelated edits near stopAt do not release the block early.
    public WayFail NoteTripStop(IWayNow me, (int x, int y) target, (int x, int y) stopAt, (int x, int y) closest, double best, string why, string runKey)
    {
        why = why ?? "";
        var ev = WayRing.Of(me, new[] { closest }, P.SideRing, false);
        SeeTool(me.Tool); ev.Tool = ToolHigh; ev.From = stopAt; ev.FromKnown = true; ev.Blocks = why;
        return Note(WayPlace.Tile(target.x, target.y, 0f, false, $"trip:{target.x},{target.y}"), WayReason.TripStop, "", ev, 0, "구간 이동 멈춤: " + why, me.Now, me.Unix);
    }
    public string TripNote(IWayNow me, int x, int y)
    {
        var r = Find(WayPlace.Tile(x, y), me, new WayAskFor { Reasons = w => w == WayReason.TripStop });
        return r == null ? "" : WayNotes.TripLine(r, me.Now);
    }
    // the walk reached the target: its far walk's stop and its way not found let go
    public int Arrived(IWayNow me, int x, int y) => Release(WayPlace.Tile(x, y), r => r.Reason == WayReason.TripStop || r.Reason == WayReason.PlanNone, "arrived", me.Now, me.Unix);

    public void NoteFill(IWayNow me, int x, int y, FillKind k, string why, bool kindOff)
    {
        long layer = me.Layer(x, y);
        var ev = new WayEvidence { Layer = layer, LayerKnown = layer != 0, From = me.Body, FromKnown = WayNowAt.BodyKnown(me), Blocks = why ?? "" };
        Note(WayPlace.Tile(x, y, 0f, false, $"fill:{x},{y}"), WayReason.FillFailed, k.ToString(), ev, 0, "메우지 못함: " + (why ?? ""), me.Now, me.Unix);
        if (kindOff) Note(WayPlace.NoPlace("fill-kind"), WayReason.FillKindOff, k.ToString(), new WayEvidence { Blocks = why ?? "" }, 0, AIFillCross.KindOffWords(k, x, y, why ?? ""), me.Now, me.Unix);
    }
    public (HashSet<(int x, int y)> Cells, HashSet<FillKind> Kinds) FillBans(IWayNow me)
    {
        var cells = new HashSet<(int x, int y)>(); var kinds = new HashSet<FillKind>();
        foreach (var r in LiveWhere(w => w.Reason == WayReason.FillFailed && w.Place.Kind == WayPlaceKind.Tile || w.Reason == WayReason.FillKindOff, me))
        {
            if (r.Reason == WayReason.FillFailed) cells.Add((r.Place.X, r.Place.Y));
            else if (Enum.TryParse(r.Sub, out FillKind k) && k != FillKind.None) kinds.Add(k);
        }
        return (cells, kinds);
    }

    public float LastRecheckAt = -999f;
    public bool RecheckRound(float now)
    {
        if (now - LastRecheckAt < P.RecheckSeconds) return false;
        LastRecheckAt = now; return true;
    }
    public List<WayFail> RecheckPick(IWayNow me, int mapRev, int maxRecords)
    {
        var l = new List<WayFail>();
        if (!WayNowAt.BodyKnown(me) || maxRecords <= 0) return l;
        int tool = SeeTool(me.Tool); var b = me.Body;
        foreach (var r in LiveWhere(w => w.Reason == WayReason.PlanNone && w.Place.Kind == WayPlaceKind.Tile, me))
            if ((r.RecheckRev != mapRev || tool > r.RecheckTool) && Cheb(r.Place.X, r.Place.Y, b.x, b.y) <= P.RecheckTiles) l.Add(r);
        l.Sort((x, y) => x.RecheckAt != y.RecheckAt ? x.RecheckAt.CompareTo(y.RecheckAt) : Cheb(x.Place.X, x.Place.Y, b.x, b.y).CompareTo(Cheb(y.Place.X, y.Place.Y, b.x, b.y)));
        if (l.Count > maxRecords) l.RemoveRange(maxRecords, l.Count - maxRecords);
        return l;
    }
    public bool RecheckCellDone(WayFail r, IWayNow me, int mapRev, int x, int y)
    {
        if (r == null) return false;
        int tool = SeeTool(me != null ? me.Tool : -1);
        if (r.RecheckKeyRev != mapRev || r.RecheckKeyTool != tool)
        {
            r.RecheckKeyRev = mapRev;
            r.RecheckKeyTool = tool;
            r.RecheckDone?.Clear();
        }
        return r.RecheckDone != null && r.RecheckDone.Contains((x, y));
    }
    public void RecheckCellNote(WayFail r, IWayNow me, int mapRev, int x, int y)
    {
        if (r == null) return;
        int tool = SeeTool(me != null ? me.Tool : -1);
        if (r.RecheckKeyRev != mapRev || r.RecheckKeyTool != tool)
        {
            r.RecheckKeyRev = mapRev;
            r.RecheckKeyTool = tool;
            r.RecheckDone?.Clear();
        }
        if (r.RecheckDone == null) r.RecheckDone = new HashSet<(int x, int y)>();
        r.RecheckDone.Add((x, y));
    }
    public void RecheckMark(WayFail r, IWayNow me, int mapRev, float now)
    {
        if (r == null) return;
        SeeTool(me.Tool); r.RecheckRev = mapRev; r.RecheckTool = ToolHigh; r.RecheckAt = now;
        r.RecheckDone?.Clear();
    }
    public bool RecheckResult(WayFail r, bool reaches, IWayNow me) => reaches && Release(r, "recheck", me.Now, me.Unix);

    WayFail BestChestRec(IWayNow me, int x, int y)
    {
        var at = WayPlace.Tile(x, y);
        var ask = new WayAskFor
        {
            Reasons = w => w == WayReason.PlanNone || w == WayReason.Failed || w == WayReason.NoPath,
            Ignore = r => r.Reason == WayReason.NoPath && !r.Ev.ChestToolSeal,
            Wherever = true,
        };
        WayFail best = null;
        int bestRank = 0;
        float bestLeft = -1f;
        List<(WayFail r, string by)> gone = null;
        foreach (var r in Near(at))
        {
            if (!r.Live || !Meets(r, at, me, ask)) continue;
            if (LetsGo(r, me, out string by)) { (gone ?? (gone = new List<(WayFail, string)>())).Add((r, by)); continue; }
            int rank = WayChestOrder.Rank(r.Reason);
            float left = ReleaseIn(r, me.Now);
            if (best == null || rank > bestRank
                || (rank == bestRank && (left > bestLeft
                    || (left == bestLeft && (r.At > best.At || (r.At == best.At && r.Id > best.Id))))))
            {
                best = r; bestRank = rank; bestLeft = left;
            }
        }
        if (gone != null) foreach (var g in gone) Let(g.r, g.by, me.Now, me.Unix);
        return best;
    }

    public ChestWay ChestWayAt(IWayNow me, int x, int y) => WayNotes.ChestWayOf(BestChestRec(me, x, y));
    public WayReason ChestRec(IWayNow me, int x, int y) => BestChestRec(me, x, y)?.Reason ?? WayReason.None;
    public float ChestExpiry(float now)
    {
        float e = float.PositiveInfinity;
        foreach (var r in _live) if (ChestKind(r)) { float end = r.At + Cap(r); if (end > now && end < e) e = end; }
        return e;
    }

    public WayFail NoteTakeWalk(IWayNow me, int x, int y, string why, int act, bool noWayEnd = false, string failKey = "", string blocks = null)
    {
        string blk = blocks ?? why ?? "";
        var ev = new WayEvidence { From = me.Body, FromKnown = WayNowAt.BodyKnown(me), Blocks = blk, NoWayEnd = noWayEnd };
        string sub = string.IsNullOrEmpty(failKey) ? "" : WayNotes.Shape(failKey.Length <= 80 ? failKey : failKey.Substring(0, 80));
        return Note(WayPlace.Tile(x, y, 0f, false, $"chest:{x},{y}"), WayReason.Failed, sub, ev, act, "실패: " + (why ?? ""), me.Now, me.Unix);
    }
    public static bool TakePreRecorded(bool isTake, int preRecordedWayId)
        => isTake && preRecordedWayId > 0;
    public static bool TakeEndNoted(bool isTake, int notedFrame, int frame, (int x, int y) notedAt, in WayPlace end)
        => isTake && notedFrame == frame && end.Kind == WayPlaceKind.Tile && end.X == notedAt.x && end.Y == notedAt.y;

    public List<WayFact> FactsFor(in WayPlace at, IWayNow me)
    {
        var l = new List<WayFact>();
        foreach (var r in Facts(at, me)) l.Add(WayFact.Of(r));
        return l;
    }
}
