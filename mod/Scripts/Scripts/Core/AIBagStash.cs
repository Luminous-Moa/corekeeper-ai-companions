// In-memory stash settings for an explicit store plan. True means keep zero, false means keep all.
// Ending or replacing a plan carries its settings for UnboundSeconds. Later answers overwrite only named items.
// Gear questions and carried settings track the report number so an abandoned report can be retried.
using System;
using System.Collections.Generic;

public sealed class AIBagStash
{
    public const int NoStash = -2, AllStay = -1, MaxItems = 30, MaxKeep = 9999;
    public const float UnboundSeconds = 3600f;    // 2-2: an unbound name is dropped after 60 minutes [추정 값]

    public sealed class Entry { public int Keep; public string From = ""; public string Plan = ""; public float At; }
    // sorted (ordinal): the same names give the same W text and the same report order
    readonly SortedDictionary<string, Entry> _names = new SortedDictionary<string, Entry>(StringComparer.Ordinal);

    public int Count => _names.Count;
    public IEnumerable<KeyValuePair<string, Entry>> Names => _names;

    // ---- an answer's value (bridge and mod read it alike: protocol.mjs stash)
    public static bool NameOk(string n) => AIPlanProtocol.StashNameOk(n);
    // true → 0, false → AllStay, a whole number 0 … MaxKeep → it; anything else: false (refused)
    public static bool ValueOf(object v, out int keep) { bool ok = AIPlanProtocol.StashValueOf(v, out keep); if (!ok) keep = NoStash; return ok; }
    // the words of one value for the events and the log: "전부" (all in), "n개 남김", "넣지 않음(계획이 끝나도 60분)"
    // 가방 남김 D5 (사용자 결정 2026-11-25, 재검수 5 사소-1): false lasts past its plan (carried, 60 min), so the words say so
    public static string Words(int keep) => keep == AllStay ? "넣지 않음(계획이 끝나도 60분)" : keep == 0 ? "전부" : $"{keep}개 남김";
    // 재검수 5 중요-1: the short words of the stash_kept line (the minutes left follow)
    public static string ShortWords(int keep) => keep == AllStay ? "넣지 않음" : keep == 0 ? "전부" : $"{keep}개 남김";

    // Copies carried (unbound) entries currently in the bag as structured rows and builds the report throttle signature without minutes.
    public List<AIBagTidy.KeptRow> KeptRows(Func<string, bool> inBag, float now, out string sig)
    {
        var rows = new List<AIBagTidy.KeptRow>(); var s = new List<string>();
        foreach (var kv in _names)
        {
            var e = kv.Value; if (e.Plan != "" || now - e.At > UnboundSeconds || inBag != null && !inBag(kv.Key)) continue;
            int left = (int)Math.Ceiling((UnboundSeconds - (now - e.At)) / 60f); if (left < 1) left = 1;
            rows.Add(new AIBagTidy.KeptRow { Item = kv.Key, Keep = e.Keep, LeftMinutes = left });
            s.Add(kv.Key + ":" + e.Keep);
        }
        sig = string.Join(",", s);
        return rows;
    }

    // Formats carried (unbound) names for items in the bag ("Item 전부(42분) · …"), capped at cap with " 외 n가지".
    public string KeptLine(Func<string, bool> inBag, float now, int cap, out string sig)
        => AIBagTidy.KeptLine(KeptRows(inBag, now, out sig), cap);
    // the stash_kept line's throttle (with the report that carries tidy_ask it always goes; alone: when it changed)
    public string KeptSig = ""; string _pKeptSig = ""; public int KeptReport = -1;
    public void KeptTold(int report, string sig) { _pKeptSig = KeptSig; KeptSig = sig ?? ""; KeptReport = report; }
    public void KeptDropped() { KeptSig = _pKeptSig; KeptReport = -1; }
    // 재검수 6: the line alone in a report — when it changed since last told, or the host spoke; an emptied line (nothing carried in the bag,
    // no report of it on the way) forgets the last told (사소-A), so the same names back go out again
    public bool KeptAlone(string sig, bool hostSaid) => !string.IsNullOrEmpty(sig) && (hostSaid || sig != KeptSig);
    public void KeptEmpty() { if (KeptReport < 0) KeptSig = ""; }

    // ---- life (U1; 가방 남김 D5 (live-result-2.md, 사용자 결정 2026-11-25): a plan's names outlive it)
    // a set answer: the names of the plans before it are carried (unbound from now: CarryOthers), not wiped; the answer's names belong to
    // the new plan (planSource) and overwrite the same items; a carried name not named again stays until its UnboundSeconds run out
    public List<string> Set(string planSource, IDictionary<string, int> stash, string from, float now)
    {
        Carry(planSource, now);
        return Add(planSource, stash, from, now);
    }
    // D5: the names bound to a plan other than running (null / "": none runs) become unbound at now — a plan that ended (done, a step
    // failed, stopped, replaced) keeps its names for UnboundSeconds; read by every tidy and report (and the 5-second tick)
    public void Carry(string running, float now)
    {
        List<string> carry = null;
        foreach (var kv in _names) if (kv.Value.Plan != "" && kv.Value.Plan != (running ?? "")) (carry ??= new List<string>()).Add(kv.Key);
        if (carry != null) foreach (var k in carry) { var e = _names[k]; e.Plan = ""; e.At = now; }
    }
    // a keep / ask / hold answer, or a set's names: added (the named ones overwritten) — planSource "" leaves them unbound. Returns
    // the names not taken because the ledger holds MaxItems already
    public List<string> Add(string planSource, IDictionary<string, int> stash, string from, float now)
    {
        var over = new List<string>();
        if (stash == null) return over;
        // 재검수 5 사소-2 · 재검수 6 사소-B: a plan that just stopped has its names carried (not dropped as another plan's below) — only with a
        // plan named: an unbound add ("", a hold) cannot tell whether a plan still runs (a Refuse hold keeps it), so its caller carries first
        if (!string.IsNullOrEmpty(planSource)) Carry(planSource, now);
        if (_names.Count + stash.Count > MaxItems)
        {
            var stale = new List<string>();
            foreach (var kv in _names) if (kv.Value.Plan != "" && kv.Value.Plan != (planSource ?? "")) stale.Add(kv.Key);
            foreach (var k in stale) _names.Remove(k);
            // D5: still full — the oldest carried (unbound) names not named again go first, to make room for the new answer's names
            var old = new List<KeyValuePair<string, Entry>>();
            foreach (var kv in _names) if (kv.Value.Plan == "" && !stash.ContainsKey(kv.Key)) old.Add(kv);
            old.Sort((a, b) => a.Value.At != b.Value.At ? a.Value.At.CompareTo(b.Value.At) : string.CompareOrdinal(a.Key, b.Key));
            int newOnes = 0; foreach (var k in stash.Keys) if (!_names.ContainsKey(k)) newOnes++;
            for (int i = 0; i < old.Count && _names.Count + newOnes > MaxItems; i++) _names.Remove(old[i].Key);
        }
        var keys = new List<string>(stash.Keys); keys.Sort(string.CompareOrdinal);
        foreach (var k in keys)
        {
            if (!_names.ContainsKey(k) && _names.Count >= MaxItems) { over.Add(k); continue; }
            _names[k] = new Entry { Keep = stash[k], From = from ?? "", Plan = planSource ?? "", At = now };
        }
        return over;
    }
    // the keep the LLM named for item in the plan planSource ("" none: the unbound names only) — a name bound to that plan first, then
    // an unbound one; NoStash: none
    public int KeepFor(string item, string planSource, float now)
    {
        if (string.IsNullOrEmpty(item) || !_names.TryGetValue(item, out var e)) return NoStash;
        if (e.Plan != "" && e.Plan == (planSource ?? "")) return e.Keep;
        if (e.Plan == "" && now - e.At <= UnboundSeconds) return e.Keep;
        return NoStash;
    }
    public bool Named(string item, string planSource, float now) => KeepFor(item, planSource, now) != NoStash;
    // the plan ended (after its T1): its names are carried — unbound from now for UnboundSeconds (D5; before: they went)
    public void PlanEnded(string planSource, float now)
    {
        if (string.IsNullOrEmpty(planSource)) return;
        foreach (var kv in _names) if (kv.Value.Plan == planSource) { kv.Value.Plan = ""; kv.Value.At = now; }
    }
    public void Expire(float now)
    {
        var gone = new List<string>();
        foreach (var kv in _names) if (kv.Value.Plan == "" && now - kv.Value.At > UnboundSeconds) gone.Add(kv.Key);
        foreach (var k in gone) _names.Remove(k);
    }

    public static bool ShouldHold(string decision, bool host, bool holdStop, bool planActive, bool goalReal, bool idleActive)
        => host && (decision == "hold" ? holdStop
            : (decision == "keep" || decision == "ask") && !planActive && !goalReal && !idleActive);

    public static bool ShouldAskGear(bool atPlanEnd, bool hostPlan) => atPlanEnd && !hostPlan;

    public string T1Plan = "";
    public bool EndAsk;

    // The report number and trigger coordinate retry of gear questions. AIUnusedAsked owns the signature.
    public int AskReport = -1;
    public bool RetryOnce;          // HEAD 11-19: a dropped (가)·(나) report's lines go again in the very next retry report, once
    public bool AnswerTalkOnly;     // the answer being handled was stale twice (its stash dropped, the lines put back: L2)
    public Dictionary<string, int> PendingSet;   // a set answer's stash, taken with the plan it sets (U1)
    // 고침 1 (검수 중-1, HEAD 결정): the trigger of the report that carries tidy_ask; a report not taken gives its lines back once to the very
    // next report when that is a retry or the same trigger sent again (a bridge error, 409, a time-out send the same trigger again)
    public string AskTrigger = "", RetryTrigger = "";
    public void Asked(int report, string trigger)
    {
        AskTrigger = trigger ?? "";
        AskReport = report;
    }
    public void AskTaken() => AskReport = -1;
    // sameAgain (고침 2, 검수 하-6): the same trigger is queued again for this report (a bridge error, 409, a time-out) — only then does the
    // same trigger carry the lines; else only a retry report does (a dropped answer: as before)
    public void AskDropped(bool sameAgain = false)
    {
        AskReport = -1; RetryOnce = true; RetryTrigger = sameAgain ? AskTrigger : "";
    }
    // the report being built reads the marks once (each is that report's only): which tidy_ask case it is — "가" (the LLM plan's end mark on
    // plan_done / goal_done), "retry" (the very next report after one not taken: a retry, or the same trigger sent again), "나" (a periodic
    // report while idle work or a standing hold runs), or null. Both marks are gone after any report
    public string TakeAsk(string trigger, bool standing)
    {
        bool end = EndAsk; EndAsk = false;
        bool retry = RetryOnce && (trigger == "retry" || trigger == RetryTrigger && RetryTrigger != ""); RetryOnce = false; RetryTrigger = "";
        if (end && (trigger == "plan_done" || trigger == "goal_done")) return "가";
        if (retry) return "retry";
        if (trigger == "periodic" && standing) return "나";
        return null;
    }
    // stored_special (2-8): the Special items a tidy put in (item → where it went); BAGTIDY-MISSING: every item a tidy put in, when (60 min)
    public readonly SortedDictionary<string, string> Stored = new SortedDictionary<string, string>(StringComparer.Ordinal);
    public readonly SortedDictionary<string, float> Puts = new SortedDictionary<string, float>(StringComparer.Ordinal);
    public int PutSeq;
    public readonly SortedDictionary<string, int> PutNo = new SortedDictionary<string, int>(StringComparer.Ordinal);
    public void Put(string item, bool special, string where, float now)
    {
        if (string.IsNullOrEmpty(item)) return;
        Puts[item] = now; PutNo[item] = ++PutSeq;
        if (special) Stored[item] = where ?? "";
    }
    public const float MissingSeconds = 3600f;   // 7-3: a '가방에 없음' within 60 minutes of a tidy put of it counts

    public void Clear()
    {
        _names.Clear(); T1Plan = ""; EndAsk = false;
        AskReport = -1; RetryOnce = false; RetryTrigger = ""; AskTrigger = ""; AnswerTalkOnly = false; PendingSet = null;
        Stored.Clear(); Puts.Clear(); PutNo.Clear();
        KeptSig = ""; _pKeptSig = ""; KeptReport = -1;
    }
}
