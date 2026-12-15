// AIJoinEnd — the host's instructions still open when a join ends (접속 끝 지시 처리, 2026-11-15; session 코어키퍼-AI-캐릭터
// work/2026-11/2026-11-15-접속끝-지시/design.md 2판). Unity-free so Tools/core-tests pins the shapes.
//
// - When the join ends (AIPlanner.Reset, first thing) every open instruction (받음 / 따름 / 미룸 / 막힘) closes as 접속끝: one
//   "order" event each (src game, trigger session_end), written whatever the bridge's switch says. The instructions are
//   not brought back on the next join; the bridge (lastjoin.mjs) gives the next join's first calls a hint from these
//   events, while its switch lastJoinOrders is on.
// - Then, for a join that reached Walking (AIPlanner.MarkJoined), one "session_end" event: the join's boundary (a join
//   again into the same world in the same process keeps the same sess, so sess alone cannot tell the joins apart).
// - 접속끝 is closed (AIHostOrders.IsOpen does not list it) and is never an answer's order word.
// - The order event's d keeps the old fields and bytes (OrderD with no extra = the shape AIExperience.Order wrote before).
using System;
using System.Collections.Generic;
using System.Globalization;

public static class AIJoinEnd
{
    public const string State = "접속끝";
    public const string Note = "접속이 끝나 닫힘";
    public const string Trigger = "session_end";
    public const int NoteMax = 120;

    // One instruction closed at the join's end, with what it was just before (its state and the note of that state:
    // AIHostOrders.Change overwrites the note, so it is taken before).
    public sealed class Closed
    {
        public int Id;
        public string Text, Was, Note, Why;
        public double AgoS;   // real seconds since it was given
    }

    // 검수 M1 (HEAD 결정 1, 잠정 A): whether the join-end records (the 접속끝 order events and session_end) are written.
    // Now always: "off" on the bridge means the same bytes as the record without these lines (the event ids still move
    // on by them). If the user's answer is B (ids the same as before the feature as well), this becomes
    //   File.Exists(Path.Combine(<AIPlayers>, "lastjoin.on"))
    // (the mod side's own mark file) and nothing else changes: the instructions still close (the list is cleared), only
    // the two kinds of records are not written. The one place that decides it.
    public static bool ShouldRecord() => true;

    // The join mark (design 2.2, F4): set as the stage becomes Walking; taken (read and cleared) by the first Reset of a
    // leave, so the second and third Reset of the same leave find it off and write no second session_end.
    public sealed class JoinMark
    {
        private bool _on;
        public bool On => _on;
        public void Set() => _on = true;
        public bool Take() { bool j = _on; _on = false; return j; }
    }

    // The first step of AIPlanner.Reset (검수 권고 1, HEAD 결정 3): close the open instructions (CloseAll) inside a try, then
    // take the join mark whatever happened. An exception (from a callback: the log line, the event) never stops the rest of
    // the reset (the run's end, the save, the list cleared, the request aborted): it goes to onError and the ids closed
    // so far are kept. Returns whether this join reached Walking; closedIds: the instructions closed.
    public static bool ResetStep(AIHostOrders orders, JoinMark mark, string reason, float now, Action<HostOrder, Closed> each, Action<Exception> onError, out List<int> closedIds)
    {
        var ids = new List<int>();
        try
        {
            CloseAll(orders, reason, now, (o, c) => { ids.Add(c.Id); each?.Invoke(o, c); });
        }
        catch (Exception e) { try { onError?.Invoke(e); } catch { } }
        closedIds = ids;
        return mark != null && mark.Take();
    }

    // the order event's why: a game fact, not the LLM's reading
    public static string Why(string reason) => $"접속이 끝나 지시 목록을 비움({(string.IsNullOrEmpty(reason) ? "reset" : reason)})";

    // Every open instruction closes as 접속끝 (AIHostOrders.CloseAll, then Prune). each(c): once per closed one, in the list's
    // order (oldest first), after its state changed. Returns what closed (empty when nothing was open).
    public static List<Closed> CloseAll(AIHostOrders orders, string reason, float now, Action<HostOrder, Closed> each)
    {
        var r = new List<Closed>();
        if (orders == null) return r;
        var before = new Dictionary<HostOrder, string>();
        foreach (var o in orders.OpenAll()) before[o] = OrderNoteOf(o);
        string why = Why(reason);
        orders.CloseAll(State, Note, why, (o, was, w, _src) =>
        {
            var c = new Closed { Id = o.Id, Text = o.Text ?? "", Was = was ?? "", Note = before.TryGetValue(o, out var n) ? n : "", Why = w ?? why, AgoS = Math.Max(0.0, now - o.At) };
            r.Add(c);
            each?.Invoke(o, c);
        });
        return r;
    }

    private static string OrderNoteOf(HostOrder o)
    {
        if (o == null) return "";
        if (o.NoteResult != null) return AIStepResult.OrderNote(o.NoteResult);
        if (o.NoteReport > 0) return string.IsNullOrEmpty(o.NoteWhy) ? "" : $"네 지난 답(보고 #{o.NoteReport})의 까닭: {o.NoteWhy}";
        return o.Note ?? "";
    }

    // The order event's d (AIExperience.Order). With extra null / "" it is the shape written before this feature, byte for
    // byte: text, was, now, why, report, trigger, host, the place (",\"tile\":[x,y]" or ""), the answer's about.
    public static string OrderD(string text, string was, string now, string why, int report, string trigger, string host, string place, string extra, string aboutJson)
        => $"{{\"text\":{ExpJson.S(ExpRun.Trim(text, 160))},\"was\":{ExpJson.S(was)},\"now\":{ExpJson.S(now)},\"why\":{ExpJson.S(ExpRun.Trim(why, 160))},\"report\":{report},\"trigger\":{ExpJson.S(trigger)},\"host\":{ExpJson.S(host)}{place}{extra}{aboutJson}}}";

    public static string OrderIdExtra(int id) => id > 0 ? ",\"id\":" + id.ToString(CultureInfo.InvariantCulture) : "";

    // The extra fields of a close at the join's end: the instruction's id (unique within one process only), the note of
    // the state it was in (cut here to NoteMax), seconds since given, and the last report built (_reportId; report keeps
    // its old meaning, the last report sent).
    public static string CloseExtra(Closed c, int lastReport)
        => $"{OrderIdExtra(c.Id)},\"note\":{ExpJson.S(Cut(c.Note, NoteMax))},\"ago_s\":{ExpJson.N(Math.Round(c.AgoS))},\"last_report\":{lastReport}";

    // The session_end event's d: why the join ended, the last report built, how many closed and their ids.
    public static string SessionEndD(string reason, int lastReport, IList<int> closedIds)
    {
        var ids = new List<string>();
        if (closedIds != null) foreach (int i in closedIds) ids.Add(i.ToString(CultureInfo.InvariantCulture));
        return $"{{\"reason\":{ExpJson.S(reason ?? "")},\"last_report\":{lastReport},\"closed\":{ids.Count},\"orders\":[{string.Join(",", ids)}]}}";
    }

    // the Player.log line of the boundary (the live scenes look for it once per leave)
    public static string LogLine(string reason, int closed) => $"EXP: session end ({reason}): closed {closed}";

    // cut at n characters without splitting a surrogate pair, "…" after a cut (AIPlanner.Trim's rule)
    public static string Cut(string s, int n)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= n) return s ?? "";
        if (n > 0 && char.IsHighSurrogate(s[n - 1])) n--;
        return s.Substring(0, n) + "…";
    }
}
