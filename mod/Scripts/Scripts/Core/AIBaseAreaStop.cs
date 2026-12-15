// AIBaseAreaStop — the base range recognition stopped by the host: what a stopped world still judges and what it leaves alone, the
// state kept in base-areas.json ("stopped":{unix, by}), the words.
// Unity-free: core-tests BASEAREASTOP. The game side (AIBaseArea, AIBaseAreaStopApply) asks Judges / Watches / Asks here.
//   stopped   the watch (10 min), the automatic judgements (T1 on entering, the wider window, a move T2, an answer T4) and the questions
//             stop; the range there stays in use (every 'in the base' test), and so do the base design and the farm plan.
//   once      judged once with no question while stopped: a record of an older prompt rev or one whose drop pins hold the base point
//             on entering (FirstWhy), the host's '/ai base 범위 다시' or the answer's base area_redo. A move (T2) is not: the host
//             makes the base point and runs '/ai base 범위 다시'
//   start     the host's '/ai base 범위 켜기' or the answer's base area_start: the state cleared, the watch from its start, one judgement
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>The host stopped the base range recognition (base-areas.json "stopped"): when and by whom ("host" or a member's id).</summary>
public sealed class AreaStopped { public long Unix; public string By = ""; }

public static class AIBaseAreaStop
{
    public const string Stop = "area_stop", Start = "area_start", Redo = "area_redo";   // the answer's base actions (Tools/ai-bridge/brief.md base)
    public const string StStopped = "stopped";                     // an open question closed by the stop
    public static bool IsAction(string act) => act == Stop || act == Start || act == Redo;

    /// <summary>
    /// Whether a judgement of this why starts while stopped: '/ai base 범위 다시' · area_redo (HostAgain) and the test command once; T1
    /// only for a record of an older prompt rev or one whose drop pins hold the base point (oldRev: FirstWhy said so); T2 · T3 · T4 not.
    /// Not stopped: every one.
    /// </summary>
    public static bool Judges(AreaStopped st, JudgeWhy why, bool oldRev = false)
    {
        if (st == null) return true;
        if (why == JudgeWhy.HostAgain || why == JudgeWhy.Test) return true;
        if (why == JudgeWhy.First) return oldRev;
        return false;
    }
    /// <summary>The watch rounds (and the wider window's look) — none while stopped.</summary>
    public static bool Watches(AreaStopped st) => st == null;
    /// <summary>Questions opened after a judgement — none while stopped (an accepted judgement changes the range only).</summary>
    public static bool Asks(AreaStopped st) => st == null;

    /// <summary>The open questions of a record closed by the stop (state "stopped": not open, Settle · Expire · MemberGone pass them).</summary>
    public static int CloseAsks(AreaRecord rec)
    {
        int n = 0;
        if (rec != null) foreach (var a in rec.Asks) if (a.Open) { a.State = StStopped; a.Heard = false; n++; }
        return n;
    }

    // base-areas.json's top field (written only when stopped: a file of a world not stopped as before)
    public static void Write(StringBuilder sb, AreaStopped st)
    {
        if (st == null) return;
        sb.Append(",\n\"stopped\":{\"unix\":").Append(st.Unix.ToString(CultureInfo.InvariantCulture)).Append(",\"by\":").Append(ExpJson.S(st.By ?? "")).Append('}');
    }
    public static AreaStopped Read(Dictionary<string, object> d, List<string> warn)
    {
        if (d == null || !d.TryGetValue("stopped", out var v) || v == null) return null;
        if (!(v is Dictionary<string, object> sd)) { warn?.Add("base-areas.json: stopped 모양이 틀려 버림(켜진 것으로 읽음)"); return null; }
        return new AreaStopped { Unix = ExpJson.GetL(sd, "unix"), By = ExpJson.GetS(sd, "by") };
    }

    static string Who(string by) => string.IsNullOrEmpty(by) || by == "host" ? "호스트" : AIBaseAreaAsk.ChooserName(by);
    static string Ago(long sec) => sec < 60 ? "방금" : sec < 3600 ? $"{sec / 60}분 전" : $"{sec / 3600}시간 전";

    /// <summary>The report's area line's tail while stopped (and '/ai base 범위').</summary>
    public static string Note(AreaStopped st, long nowSec) => st == null ? ""
        : $" · 인식 멈춤({Ago(nowSec - st.Unix)} {Who(st.By)}가 멈춤 — 감시·다시 판단·질문 안 함, 지금 범위는 그대로 둠; 다시 켜기: 답의 base에 area_start 또는 호스트가 /ai base 범위 켜기)";

    /// <summary>
    /// The log line of a base move while the recognition is stopped (no judgement): keptTiles — the range of the record of that point,
    /// kept (the base moved back to it); -1: none there, no range till '/ai base 범위 다시'.
    /// </summary>
    public static string MovedLine(int x, int y, int keptTiles) => keptTiles >= 0
        ? $"T2 not judged: the recognition is stopped — base ({x},{y}) keeps the range of its record ({keptTiles} tiles); '/ai base 범위 다시' judges it again"
        : $"T2 not judged: the recognition is stopped — base ({x},{y}) has no range until '/ai base 범위 다시'";

    /// <summary>What the mod says when the stop was applied (in the member's name; each line 80 chars at most).</summary>
    public static List<string> StoppedLines(int zones, int tiles, bool already)
    {
        if (already) return new List<string> { "기지 범위 인식은 이미 멈춰 둔 상태야. 다시 하려면 '기지범위 인식 다시 해'." };
        return new List<string>
        {
            $"기지 범위 인식 멈췄어 — 지금 범위(구역 {zones}개 {tiles}칸)는 그대로 쓰고,",
            "감시·다시 판단·질문은 안 해. 다시 하려면 '기지범위 인식 다시 해' 또는 /ai base 범위 켜기.",
        };
    }
    // the lines the mod says of a stop / start / judge-again reply
    public static List<string> ReplyLines(BaseAreaReply r)
    {
        if (r == null) return new List<string>();
        switch (r.Kind)
        {
            case BaseAreaReplyKind.NotRead:
                return new List<string> { r.Act == Stop ? "기지 범위를 아직 읽지 못해 지금은 멈출 수 없어(조금 뒤 다시)." : r.Act == Start ? "기지 범위를 아직 읽지 못해 지금은 켤 수 없어(조금 뒤 다시)." : "기지 범위를 아직 읽지 못해 지금은 다시 볼 수 없어(조금 뒤 다시)." };
            case BaseAreaReplyKind.Stopped: return StoppedLines(r.Zones, r.Tiles, false);
            case BaseAreaReplyKind.AlreadyStopped: return StoppedLines(r.Zones, r.Tiles, true);
            case BaseAreaReplyKind.Started: return new List<string> { StartedLine(false) };
            case BaseAreaReplyKind.AlreadyOn: return new List<string> { StartedLine(true) };
            default: return new List<string> { AIBaseAreaReport.Again(r.Trig, r.Waiting, r.WaitSec) };
        }
    }
    public static string ReplyFirstLine(BaseAreaReply r) { var l = ReplyLines(r); return l.Count > 0 ? l[0] : ""; }
    /// <summary>What the mod says when the recognition was started again.</summary>
    public static string StartedLine(bool wasOn) => wasOn ? "기지 범위 인식은 이미 켜져 있어." : "기지 범위 인식 다시 켰어 — 지금 한 번 다시 볼게.";
    /// <summary>
    /// What the mod says at once when the answer's area_stop / area_start was not applied (M4-4: the upper LLM's own say may have told
    /// it was done) — the why cut to fit, and the host's command that does it.
    /// </summary>
    public static string RefusedLine(string act, string why)
    {
        string what = act == Start ? "인식 다시 켜기" : act == Redo ? "다시 보기" : "인식 멈춤";
        string cmd = act == Start ? "/ai base 범위 켜기" : act == Redo ? "/ai base 범위 다시" : "/ai base 범위 멈춤";
        string j = act == Redo ? "는" : "은";
        string s = $"기지 범위 {what}{j} 적용 안 됐어({(why ?? "").Trim()}). {cmd}로 할 수 있어.";
        return s.Length <= AIBaseAreaAsk.LineChars ? s : $"기지 범위 {what}{j} 적용 안 됐어. {cmd}로 할 수 있어.";
    }
    /// <summary>The base field's gate in a few words: the answer follows no host line, the line has no base word, or it was applied once already.</summary>
    public static string RefusedWhy(bool noOrder, bool baseWord, bool appliedOnce) =>
        noOrder ? "답이 그 지시를 따르지 않음" : !baseWord ? "지시에 기지·범위 말 없음" : appliedOnce ? "그 지시로 이미 한 번 적용함" : "기지 행동 조건 밖";
}

public enum BaseAreaReplyKind { NotRead, Stopped, AlreadyStopped, Started, AlreadyOn, Judged }

// What one stop / start / judge-again of the base range recognition came to (the host's '/ai base 범위 …' or the answer's base
// area_stop · area_start · area_redo): the action, the outcome, whether the state changed, and the values the lines are drawn from
// (the range in use when stopped; the judgement trigger, whether one was waiting and the seconds to the next allowed one).
public sealed class BaseAreaReply
{
    public string Act { get; }
    public BaseAreaReplyKind Kind { get; }
    public bool Changed { get; }
    public int Zones { get; }
    public int Tiles { get; }
    public JudgeTrig Trig { get; }
    public bool Waiting { get; }
    public long WaitSec { get; }
    public BaseAreaReply(string act, BaseAreaReplyKind kind, bool changed, int zones = 0, int tiles = 0, JudgeTrig trig = JudgeTrig.Queued, bool waiting = false, long waitSec = 0)
    { Act = act ?? ""; Kind = kind; Changed = changed; Zones = zones; Tiles = tiles; Trig = trig; Waiting = waiting; WaitSec = waitSec; }

    public List<string> Lines() => AIBaseAreaStop.ReplyLines(this);
    public string FirstLine => AIBaseAreaStop.ReplyFirstLine(this);
}
