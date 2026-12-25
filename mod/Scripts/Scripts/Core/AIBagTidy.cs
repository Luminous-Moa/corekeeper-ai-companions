// The gear questions' ledger and the confirmed storage results for the upper AI.
using System;
using System.Collections.Generic;

public static partial class AIBagTidy
{
    public const int StoredChars = 150;
    public const float SigSeconds = 1800f;

    // stored_special: "상자에 넣은 귀한 물건: <item> <n> → chest:<ID>@x,y · … (꺼내려면 take)", 150 chars at most ("" none)
    public static string StoredLine(IList<(string item, int n, string where)> found)
    {
        if (found == null || found.Count == 0) return "";
        const string head = "상자에 넣은 귀한 물건: ", tail = " (꺼내려면 take)";
        var parts = new List<string>(); int len = head.Length + tail.Length;
        foreach (var f in found)
        {
            string t = $"{f.item} {f.n} → {f.where}";
            if (parts.Count > 0 && len + 3 + t.Length > StoredChars) break;
            parts.Add(t); len += (parts.Count > 1 ? 3 : 0) + t.Length;
        }
        return head + string.Join(" · ", parts) + tail;
    }
}

public sealed class BagTidyLedger
{
    public static bool ShouldHold(string decision, bool host, bool holdStop, bool planActive, bool goalReal, bool idleActive)
        => host && (decision == "hold" ? holdStop
            : (decision == "keep" || decision == "ask") && !planActive && !goalReal && !idleActive);

    public static bool ShouldAskGear(bool atPlanEnd, bool hostPlan) => atPlanEnd && !hostPlan;

    public string T1Plan = "";
    public bool EndAsk;

    // The report number and trigger coordinate retry of gear questions. AIUnusedAsked owns the signature.
    public int AskReport = -1;
    public bool RetryOnce;          // a dropped (가)·(나) report's lines go again in the very next retry report, once
    // the trigger of the report that carries tidy_ask; a report not taken gives its lines back once to the very next report when that is
    // a retry or the same trigger sent again (a bridge error, 409, a time-out send the same trigger again)
    public string AskTrigger = "", RetryTrigger = "";
    public void Asked(int report, string trigger)
    {
        AskTrigger = trigger ?? "";
        AskReport = report;
    }
    public void AskTaken() => AskReport = -1;
    // sameAgain: the same trigger is queued again for this report (a bridge error, 409, a time-out) — only then does the same trigger
    // carry the lines; else only a retry report does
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
    // stored_special: the Special items a tidy put in (item → where it went); BAGTIDY-MISSING: every item a tidy put in, when (60 min)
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
    public const float MissingSeconds = 3600f;   // a '가방에 없음' within 60 minutes of a tidy put of it counts

    public void Clear()
    {
        T1Plan = ""; EndAsk = false;
        AskReport = -1; RetryOnce = false; RetryTrigger = ""; AskTrigger = "";
        Stored.Clear(); Puts.Clear(); PutNo.Clear();
    }
}
