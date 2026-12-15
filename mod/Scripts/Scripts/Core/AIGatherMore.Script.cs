// AIGatherMore.Script — 채집 이어 캐기's part of the gather script (Core/AIGatherMore.cs has the rules). Unity-free (core-tests GM).
using System;
using System.Collections.Generic;

// the gather script's side (Core/AIGatherScript.cs Pick1 calls these only with GatherFacts.More): the lists of a keep-going
// look, its pick and its verdict. Private state only (_more), so the script's pick and state are the old ones without More
public sealed partial class GatherScriptState
{
    sealed class MoreState { public string Done = ""; public float NoTargetSince = -1f, LastLook = -99f; public int Out; public readonly SortedDictionary<string, int> OutBy = new SortedDictionary<string, int>(StringComparer.Ordinal); }
    MoreState _more = new MoreState();
    // the verdict of the last keep-going look ("" go on): none / hits / bag / slow
    public string MoreDone => _more.Done;
    public string MoreOutText { get { var l = new List<string>(); foreach (var kv in _more.OutBy) l.Add(kv.Key + " " + kv.Value); return string.Join(", ", l); } }

    // the targets of a keep-going look: rows of the step's item or an extra item (More), not left out (MoreOut), never an
    // explosive way, a preparation step (R6p) or new ground (R6c~f); a remembered one at most NearCost tiles of way
    void MoreLists(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, Func<GatherRow, bool> usable, List<int> visible, List<int> remembered, List<int> byItself, ref int step, ref int resume)
    {
        visible.Clear(); remembered.Clear(); byItself.Clear(); step = -1; resume = -1;
        _more.Out = 0; _more.OutBy.Clear(); _more.Done = "";   // the verdict is this look's (the brain keeps the one it saw)
        if (f.Now - _more.LastLook > 15f) _more.NoTargetSince = -1f;   // a stretch (over 15 s) not going on (the count raised, a fight): the no-target clock starts over
        _more.LastLook = f.Now;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!r.More || r.DigMark != 0 || r.ExitMark != 0 || r.Explosive || !usable(r)) continue;
            if (r.Kind == "expedition_resume") { if (resume < 0) resume = i; continue; }
            if (!TargetKind(r.Kind)) continue;
            if (!string.IsNullOrEmpty(r.MoreOut)) { _more.Out++; _more.OutBy[r.MoreOut] = _more.OutBy.TryGetValue(r.MoreOut, out int n) ? n + 1 : 1; continue; }
            if (r.Kind == "pickup" && r.ComesByItself) byItself.Add(i);
            else if (r.Remembered) { if (CostOf(r, P) <= AIGatherMore.NearCost) remembered.Add(i); }
            else visible.Add(i);
        }
    }

    // a keep-going look after G (what runs is kept by R6-하던채집계속 before): a visible target, a near remembered one, a drop
    // coming by itself — else none: the verdict (none / hits) at once, or after NoTargetWait while some are left out a while
    GatherPick MorePick(IList<GatherRow> rows, GatherFacts f, GatherScriptParams P, List<int> visible, List<int> remembered, List<int> byItself, int resume, bool targetsOk, int cont, int wait,
        GatherPick pick, Func<int, string, string, string, string, GatherPick> take, string stepNote)
    {
        float now = f.Now;
        if (targetsOk)
        {
            if (resume >= 0 && visible.Count == 0) { _more.NoTargetSince = -1f; return take(resume, "M-하던채집재개", "목표 수에 닿아 이어 캐기: 먹기·물러나기로 멈췄던 채집을 다시 이음", CatTarget, "visible"); }
            if (visible.Count > 0)
            {
                _more.NoTargetSince = -1f;
                int n = Nearest(rows, visible, P, pick, out string how);
                return take(n, "M-보이는대상", $"목표 수에 닿아 이어 캐기: 보이는 대상 {visible.Count}개 가운데 {how}", CatTarget, "visible");
            }
            if (remembered.Count > 0)
            {
                _more.NoTargetSince = -1f;
                int n = Nearest(rows, remembered, P, pick, out string how);
                HeadKey = rows[n].ExKey;
                return take(n, "M-기억한대상", $"목표 수에 닿아 이어 캐기: 보이는 대상은 없고 가는 비용 {AIGatherMore.NearCost:F0}칸 안 기억한 대상 {remembered.Count}개 가운데 {how}", CatTarget, "remembered");
            }
            if (byItself.Count > 0) { _more.NoTargetSince = -1f; return take(byItself[0], "M-저절로들어올것", "목표 수에 닿아 이어 캐기: 저절로 들어올 거리의 물건뿐이라 그쪽으로 감", CatTarget, "visible"); }
        }
        int resting = 0;
        foreach (var r in rows) if (r.More && TryGetDefer(r.ExKey, now, out var ex) && ex.Until - now <= P.FailExcludeSeconds) resting++;
        if (!targetsOk) foreach (var r in rows) if (r.More && TargetKind(r.Kind) && !Excluded(r.ExKey, now) && string.IsNullOrEmpty(r.MoreOut)) resting++;
        if (_more.NoTargetSince < 0f) _more.NoTargetSince = now;
        int idle = wait >= 0 ? wait : cont;
        if (resting == 0 || now - _more.NoTargetSince >= AIGatherMore.NoTargetWait)
        {
            bool byHits = _more.Out > 0 && (_more.OutBy.ContainsKey("hits") || _more.OutBy.ContainsKey("pick") || _more.OutBy.ContainsKey("tool"));
            if (_more.Done == "") _more.Done = byHits ? AIGatherMore.Hits : AIGatherMore.None;
            string why = $"목표 수에 닿은 뒤 이어 캘 대상이 없음({AIGatherMore.StopWords(_more.Done, null)}{(_more.Out > 0 ? "; 뺀 대상 " + MoreOutText : "")}{(resting > 0 ? $"; 잠시 뺀 것 {resting}개는 {AIGatherMore.NoTargetWait:F0}초 기다림" : "")}) — 프로그램이 이 단계를 완료함";
            ClearCommit();
            if (idle >= 0) return take(idle, "M-이어캐기끝", why, null, "");
            pick.Rule = "M-이어캐기끝"; pick.Why = why + stepNote; Count(pick.Rule); return pick;
        }
        string wwhy = $"목표 수에 닿아 이어 캐기: 지금 고를 대상은 없고 잠시 뺀 것 {resting}개가 풀리기를 기다림({now - _more.NoTargetSince:F0}/{AIGatherMore.NoTargetWait:F0}초)";
        if (idle >= 0) return take(idle, "M-잠시뺀것기다림", wwhy, null, "");
        pick.Rule = "M-잠시뺀것기다림"; pick.Why = wwhy + stepNote; Count(pick.Rule); return pick;
    }

    // the bag takes no more of the step's item: the keep-going ends (bag), no request upward
    GatherPick MoreBagFull(int wait, GatherPick pick, Func<int, string, string, string, string, GatherPick> take, string stepNote)
    {
        if (_more.Done == "") _more.Done = AIGatherMore.Bag;
        string why = "목표 수에 닿은 뒤 가방이 가득 차 더 들어오지 않음 — 프로그램이 이 단계를 완료함";
        ClearCommit();
        if (wait >= 0) return take(wait, "M-이어캐기끝", why, null, "");
        pick.Rule = "M-이어캐기끝"; pick.Why = why + stepNote; Count(pick.Rule); return pick;
    }

    // the self-recovery steps used up while going on: the keep-going ends (slow) instead of a request upward
    bool MoreUsedUp() { if (_more.Done == "") _more.Done = AIGatherMore.Slow; return false; }
}
