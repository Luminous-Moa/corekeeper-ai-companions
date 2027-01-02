// AIWayMemory.Choices — the failure memory read for the decision model's candidates (the brain's build). Unity-free (core-tests WC).
//   ChoiceKindOf  which candidates are asked: continue · wait are not; the fight options are asked but never left
//                 out (their facts only); every other one is asked
//   AskChoice     the latest live record of a candidate — at its place (an exit's mouth, else its tile) or at its key (a Choice
//                 record: the failures that are not walks, the walks of a key with no cell) — judged as Ask judges: a choice the
//                 code made is left out, but a walk or an act failed fewer than ChoiceMinFails times keeps it with its fact; a
//                 named one (or NoSkip) is never left out
//   ChoiceNote    the fact said on a candidate kept with a record
//   LastByKey     the latest live record of a key's Choice records that `which` names (the follow goal's way that failed for want
//                 of a path: NoWayEnd)
//   ReleaseDone   the key done: its walk and act failures (and those at its cell) let go
using System;
using System.Collections.Generic;

public enum WayChoiceKind { Skip, FactOnly, Ask }

// one candidate asked: its kind and key, its tile (HasTile) or an exit's mouth; NoSkip: kept whatever the record (its fact only)
public struct WayChoiceAsk { public string Kind, Key; public bool HasTile; public int X, Y; public (int x, int y, int dir)[] Mouth; public bool NoSkip; }

public sealed partial class AIWayMemory
{
    static readonly Func<WayReason, bool> ChoiceReasons = w => w != WayReason.ZeroStep && w != WayReason.Fled && w != WayReason.FillFailed && w != WayReason.FillKindOff
        && w != WayReason.GroundMismatch && w != WayReason.NoStand
        && w != WayReason.FarmNoChange && w != WayReason.FarmHarm && w != WayReason.FarmSize && w != WayReason.FarmHold;
    static bool WalkOrAct(WayReason w) => w == WayReason.Failed || w == WayReason.ActFailed;

    public static WayChoiceKind ChoiceKindOf(string kind, string key)
    {
        if (kind == "continue" || kind == "wait" || WayNotes.IsWaitKey(key)) return WayChoiceKind.Skip;
        if (AIFieldChoices.IsCombat(kind, key)) return WayChoiceKind.FactOnly;
        return WayChoiceKind.Ask;
    }

    // Whether a candidate targets the place or entity explicitly designated by the active goal (never skipped before trying).
    public static bool HasFarmCoordWhere(string where) => !string.IsNullOrEmpty(where)
        && (where.StartsWith("tile:", StringComparison.Ordinal) || where.StartsWith("rect:", StringComparison.Ordinal) || where.StartsWith("region:", StringComparison.Ordinal));

    public static bool HasDesignatedWhere(string where) => HasFarmCoordWhere(where) || !string.IsNullOrEmpty(where)
        && (where.StartsWith("line:", StringComparison.Ordinal) || where.StartsWith("plan:", StringComparison.Ordinal)
            || where.StartsWith("station:", StringComparison.Ordinal) || where.StartsWith("pot:", StringComparison.Ordinal)
            || where.StartsWith("chest:", StringComparison.Ordinal) || where.StartsWith("ore:", StringComparison.Ordinal)
            || where.StartsWith("boss:", StringComparison.Ordinal) || where.StartsWith("water:", StringComparison.Ordinal));

    public static bool IsGoalDesignated(GoalKind goalKind, string goalWhere, string candKind, string candKey, bool progress, bool digOut, int exploreDig, bool lifeMatchesGoal, WalkTargetKind walkTarget)
    {
        bool plainDig = candKind == "dig" && !digOut && exploreDig == 0;
        bool chestWalk = walkTarget == WalkTargetKind.Chest;
        if (goalKind == GoalKind.Follow) return candKind == "follow" && progress;
        if (goalKind == GoalKind.Goto || goalKind == GoalKind.Home || goalKind == GoalKind.Grave || goalKind == GoalKind.Hunt || goalKind == GoalKind.Pickup)
            return progress && (candKind == "grave" || candKind == "dropwait" || plainDig);
        if (goalKind == GoalKind.ClearFloor)
            return progress && (candKind == "clear_floor" || plainDig);
        if (goalKind == GoalKind.Farm)
            return HasFarmCoordWhere(goalWhere) && progress && (candKind == "farm" || candKind == "farmwait" || candKind == "root" || (plainDig && !chestWalk));
        if (goalKind == GoalKind.Maintenance)
            return (candKind == "maintain" && progress) || (plainDig && lifeMatchesGoal && walkTarget == WalkTargetKind.Maintenance);
        if (goalKind == GoalKind.Place || goalKind == GoalKind.Smelt || goalKind == GoalKind.Cook || goalKind == GoalKind.Craft)
        {
            if (!HasDesignatedWhere(goalWhere)) return false;
            bool act = candKind == "place" || candKind == "placetiles" || candKind == "smelt" || candKind == "smeltwait"
                || candKind == "cook" || candKind == "cookwait" || candKind == "craft";
            if (act && (progress || ((goalKind == GoalKind.Cook || goalKind == GoalKind.Craft) && lifeMatchesGoal))) return true;
            if (plainDig && !chestWalk)
            {
                if (progress) return true;
                if (lifeMatchesGoal && (goalKind == GoalKind.Cook && walkTarget == WalkTargetKind.CookPot
                    || goalKind == GoalKind.Craft && walkTarget == WalkTargetKind.CraftStation)) return true;
            }
        }
        return false;
    }

    // the one judgement of a record (Ask and AskChoice): none → Use; a named choice or one kept whatever (noSkip) → UseWithFact; a walk
    // or an act failed fewer than minFails times → UseWithFact; else Skip
    WayVerdict JudgeRecord(WayChooser who, WayFail rec, IWayNow me, int minFails, bool noSkip)
    {
        if (rec == null) return new WayVerdict { Kind = WayVerdictKind.Use };
        float left = ReleaseIn(rec, me.Now);
        bool keep = who == WayChooser.Named || noSkip || minFails > 0 && WalkOrAct(rec.Reason) && rec.Count < minFails;
        return new WayVerdict { Kind = keep ? WayVerdictKind.UseWithFact : WayVerdictKind.Skip, Rec = rec, ReleaseIn = left };
    }

    // whether any record is indexed where AskChoice looks (Near's cells of the mouth, the tile's cell and 16-cell block, the Choice key):
    // none — no Find can meet one, nothing to let go there, the verdict Use
    bool AnyIndexed(in WayChoiceAsk c)
    {
        if (c.Mouth != null && c.Mouth.Length > 0) { foreach (var m in c.Mouth) if (_cells.ContainsKey(CellKey(m.x, m.y))) return true; }
        else if (c.HasTile && (_cells.ContainsKey(CellKey(c.X, c.Y)) || _blocks.ContainsKey(BlockKey(c.X, c.Y)))) return true;
        return !string.IsNullOrEmpty(c.Key) && _keys.ContainsKey(WayNotes.ChoiceKey(c.Key));
    }

    // Asks: the asks that searched the records; QuickUse: the asks answered Use before any search (AnyIndexed none). AskMs: both
    public WayVerdict AskChoice(WayChooser who, in WayChoiceAsk c, IWayNow me)
    {
        long t0 = Tick0();
        if (!AnyIndexed(c)) { QuickUse++; Took(t0); return new WayVerdict { Kind = WayVerdictKind.Use }; }
        Asks++;
        var ask = new WayAskFor { Reasons = ChoiceReasons };
        var best = new WayVerdict { Kind = WayVerdictKind.Use };
        if (c.Mouth != null && c.Mouth.Length > 0) best = AskPlace(who, WayPlace.Exit(c.Mouth), me, ask, P.ChoiceMinFails, c.NoSkip);
        else if (c.HasTile) best = AskPlace(who, WayPlace.Tile(c.X, c.Y), me, ask, P.ChoiceMinFails, c.NoSkip);
        if (!string.IsNullOrEmpty(c.Key))
        {
            var k = AskPlace(who, WayPlace.Choice(WayNotes.ChoiceKey(c.Key), c.HasTile ? (c.X, c.Y) : ((int x, int y)?)null), me, ask, P.ChoiceMinFails, c.NoSkip);
            if (BetterVerdict(k, best)) best = k;
        }
        Took(t0);
        return best;
    }

    // the fact on a candidate kept with its record: how many times and when, what blocked, what lets it go
    public string ChoiceNote(WayFail r, WayChooser who, long nowUnix)
    {
        if (r == null) return "";
        string what = Plain(r.Ev.Blocks != "" ? r.Ev.Blocks : r.Words != "" ? r.Words : WayNotes.Say(r.Reason));
        bool once = who == WayChooser.Code && WalkOrAct(r.Reason) && r.Count < P.ChoiceMinFails;
        string then = once ? $"같은 까닭으로 {Cap(r):F0}초 안에 한 번 더 실패하면 {Cap(r):F0}초 동안 후보에서 빠짐" : "그 뒤 바뀐 것 없음";
        return $" 최근 이 대상에서 실패 {r.Count}회({Ago(r.LastUnix, nowUnix)}): {what}. {then}. 현재 상태에서 다시 시도할지는 직접 선택.";
    }
    static string Plain(string s) => (s ?? "").TrimEnd(' ', ',', ';', '·', '(', ':', '.');
    static string Ago(long unix, long nowUnix) { long s = Math.Max(0, nowUnix - unix); return s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전"; }

    public WayFail LastByKey(string key, Func<WayFail, bool> which, IWayNow me)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var at = WayPlace.Choice(WayNotes.ChoiceKey(key), null);
        WayFail best = null; var gone = new List<(WayFail r, string by)>();
        foreach (var r in Near(at))
        {
            if (!r.Live || !PlaceMeets(r, at, P.ChoiceMovedTiles) || !(r.Reason == WayReason.Failed || r.Reason == WayReason.ActFailed) || which != null && !which(r)) continue;
            if (LetsGo(r, me, out string by)) { gone.Add((r, by)); continue; }
            if (best == null || r.At > best.At || r.At == best.At && r.Id > best.Id) best = r;
        }
        foreach (var g in gone) Let(g.r, g.by, me.Now, me.Unix);
        return best;
    }

    // Releases live walk/act failure records for a completed key (Choice, KeyPlace, and optional destination tile).
    public int ReleaseDone(string key, (int x, int y)? offered, float now, long unix, (int x, int y)? destTile = null)
    {
        if (string.IsNullOrEmpty(key)) return 0;
        int n = Release(WayPlace.Choice(WayNotes.ChoiceKey(key), null), r => WalkOrAct(r.Reason), "done", now, unix);
        var p = WayNotes.KeyPlace(key, offered);
        if (p.Kind != WayPlaceKind.None) n += Release(p, r => WalkOrAct(r.Reason) && (r.Place.Kind != WayPlaceKind.Tile || r.Place.R <= 0f), "done", now, unix);
        if (destTile.HasValue)
            n += Release(WayPlace.Tile(destTile.Value.x, destTile.Value.y), r => WalkOrAct(r.Reason) && (r.Place.Kind != WayPlaceKind.Tile || r.Place.R <= 0f), "done", now, unix);
        return n;
    }
}
