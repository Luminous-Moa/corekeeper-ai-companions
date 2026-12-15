// AIGraveAsk — 무덤 도움 요청 (2026-11-16 user decision (라) via dev-1b): a member that went down 3 times or more while
// recovering one grave asks the host for help. Whether a say is such a request is the fast decision model's yes/no
// (무덤도움판정 2026-11-23 user decision; wording V1 of work/2026-11/2026-11-23-무덤도움판정-celeris시험 render-grave.mjs:
// Text, "yes" when p >= HelpThreshold over HelpSamples samples) — no longer the answer's "help": "grave" mark or decision set
// with a first step follow (the mark is only logged). The say always goes out at once; the question is asked beside it and
// its answer, a frame or more later, is counted with the values of the moment the say was said (HelpSaid → Verdict →
// Judged → Ask); a failed, timed-out or switched-off question counts nothing. That request is kept as one open request: the
// report's "open_requests" shows when it was asked, what was said, which grave and the host's reply, so the upper LLM knows
// it already asked. Without a reply every say judged a help request counts again (Times, Said, SaidUnix): no gap and no cap
// any more (2026-11-23 — the 3-minute gap, the 3 says of 2026-11-19 and the held say are gone). Unity-free (core-tests GRA).
//
// (라) review fixes (review-grave-la, HEAD 2026-11-16):
// - a new request opens only when the place's recovery downs went up since the member's last request there closed — a
//   thank-you or a follow-up say after the host's reply is neither a new request nor held;
// - (decision ask was not a help request — 2026-11-23: the model's yes/no decides, whatever the decision);
// - only the host's line naming this member (@member) is a reply, not @모두;
// - the reply closes the request (answered) only when a model answer to a report that carried it was taken (Carried →
//   Answered(taken)); a reply that came while a report was on the way, or a report whose answer was lost, shows again.
//
// The shape follows 기지범위 24b5f845's AreaAsk (Core/AIBaseAreaAsk.cs, not merged yet — copied, not shared): a request
// opened by a member to the host (By, Unix in seconds), the host's @member line marks it heard (Heard), states open ·
// answered · stale (a day open) · session_end, plus grave_gone (the grave was opened or is gone) in place of base_moved.
// Unlike AreaAsk the host's reply is not classified here: it is put in the request as it was said and the upper LLM reads
// it. What still differs from AreaAsk and is decided at the merge: impl-grave.md "합본 때 정할 것".
// TODO(합본 뒤 리팩토링, dev-1b 2026-11-16): merge with AreaAsk into one "member → host open request".
using System;
using System.Collections.Generic;
using System.Text;

public sealed class GraveAsk
{
    public string State = AIGraveAsk.StOpen, By = "", Said = "", Reply = "";
    public int X, Z;                 // the grave's tile (the place: graves within AIDownLossRules.SameGrave of it)
    public int Downs;                // the place's recovery downs when it was (last) said
    public int ClosedDowns;          // the place's recovery downs when it closed (a new request needs more: Ask)
    public int Times;                // how many says were judged a help request while it was open without a reply
    public long Unix, SaidUnix, ReplyUnix;   // opened, last said, the host's reply (unix seconds, as AreaAsk)
    public bool Heard;               // the host's @member line came after it
    public bool Carried;             // the report on the way carries the reply (its taken answer closes it as answered)
    public bool Open => State == AIGraveAsk.StOpen;
}

// A say about a help grave whose yes/no question is on the way (2026-11-23): the values of the moment it was said, kept in the
// member's own state until the answer comes (AIGraveAsk.Judged counts them, not the values at the answer).
public sealed class GraveHelpSaid
{
    public string By = "", Say = "", Key = "", Decision = "";
    public int X, Z, Downs;
    public long Unix;
    public bool Marked;              // the answer's "help": "grave" (logged only)
    public AIYesNoHandle Handle;
    // 검수 1-1: the host's line naming this member that came after the say and before its answer (AIGraveAsk.HeardSaid) —
    // put in the request the answer opens (Judged), dropped when the say is not judged a help request
    public bool Heard;
    public string Reply = "";
    public long ReplyUnix;
}

public static class AIGraveAsk
{
    public const string StOpen = "open", StAnswered = "answered", StStale = "stale", StSessionEnd = "session_end", StGraveGone = "grave_gone";
    public const long OpenSec = 24L * 60 * 60;   // as AreaAsk: closed a day after it was opened
    public const int SaidChars = 60, ReplyChars = 80, Kept = 8;

    // What Ask did with a say judged a help request (for the log).
    public const string WhyNew = "new", WhyReminder = "reminder", WhyReplied = "replied", WhyNoNewDown = "no-new-down";

    static string Cut(string s, int n) { s = (s ?? "").Trim(); return s.Length <= n ? s : s.Substring(0, n - 1) + "…"; }

    // ---------------------------------------------------------------- the yes/no question (2026-11-23)

    // V1 of the out-of-game test (결과.md "최종 문구"): no criterion line, threshold 0.85 (train best 0.8545), 10 samples
    // (5 per order, AIYesNoOptions.Samples). The limit is longer than the default 0.8 s: the say is already out, nothing
    // waits on the answer, and a first connection took 0.72–0.79 s in the test.
    public const double HelpThreshold = 0.85;
    public const int HelpSamples = 10;
    public const double HelpLimitSec = 3;
    public const string QuestionId = "grave.help";
    public const string Question = "이 말은 호스트에게 이 무덤을 되찾는 일을 도와 달라고 청하는 말인가?";
    public const string YesText = "예 — 호스트에게 무덤 회수를 도와 달라고(같이 가 달라, 와 달라, 적을 치워 달라, 대신 꺼내 달라 등) 청하는 말이다.";
    public const string NoText = "아니오 — 무덤 회수 도움을 청하는 말이 아니다(무덤과 무관한 말, 알림·주의, 포기, 감사, 혼자 하겠다는 말 등).";

    /// <summary>The situation text, line for line render-grave.mjs render(f): member, host, the other AI members, the grave tile
    /// (x,z), the place's recovery downs and their causes (AIDownLossRules.CausesText; "" → 원인 모름), the say as it was.</summary>
    public static string Situation(string member, string host, IList<string> others, int x, int z, int downs, string causes, string say)
    {
        var sb = new StringBuilder();
        sb.Append("너는 Core Keeper(2D 탑뷰 채굴·생존 게임)에서 AI 멤버가 채팅에 한 말을 읽고 물음에 답만 정한다.\n");
        sb.Append($"사실: AI 멤버 {member}의 무덤(쓰러질 때 떨어뜨린 물건이 든 무덤)이 tile:{x},{z}에 있다. {member}는 이 무덤을 되찾으려다 {downs}번 쓰러졌다(쓰러뜨린 것: {(string.IsNullOrEmpty(causes) ? "원인 모름" : causes)}).\n");
        string o = others == null || others.Count == 0 ? "" : string.Join(", ", others);
        sb.Append($"호스트(사람 플레이어)는 {host}다. 다른 AI 멤버: {(o == "" ? "없음" : o)}.\n");
        sb.Append($"{member}가 방금 채팅에 한 말: \"{say}\"");
        return sb.ToString();
    }

    public static AIYesNoText Text(string member, string host, IList<string> others, int x, int z, int downs, string causes, string say)
        => new AIYesNoText { Situation = Situation(member, host, others, x, z, downs, causes, say), Question = Question, Yes = YesText, No = NoText };

    // keys are one per say (a second say while the first is asked is its own question, not the first one's handle)
    public static AIYesNoOptions Options() => new AIYesNoOptions { Samples = HelpSamples, Threshold = HelpThreshold, LimitSeconds = HelpLimitSec, ReuseSeconds = 0, QuestionId = QuestionId, NoEarly = true };   // 검수 1-3: all 10, as the test averaged

    public enum Verdict { Help, NotHelp, Failed }

    /// <summary>What the model's answer says of the say: Help only for a model answer (both orders, not the default) whose p
    /// is HelpThreshold or more; a timeout, an error, the switch off, a per-minute or cost limit, one order only or too few
    /// samples is Failed (nothing is counted). why: for the log.</summary>
    public static Verdict Judge(AIYesNoResult r, out string why)
    {
        if (r == null) { why = "no answer"; return Verdict.Failed; }
        if (r.Source != AIYesNoSource.Model || r.UsedDefault || !r.HasP)
        {
            why = $"{r.Source.ToString().ToLowerInvariant()}{(string.IsNullOrEmpty(r.Detail) ? "" : " " + r.Detail)}{(r.HasP ? $" p {r.P.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)}" : "")}";
            return Verdict.Failed;
        }
        why = $"p {r.P.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} ({r.Received}/{r.Sent})";
        return r.P >= HelpThreshold ? Verdict.Help : Verdict.NotHelp;
    }

    /// <summary>The judged say counted (Help) with the values of the moment it was said: the open request opened or
    /// counted again (Ask). NotHelp / Failed: nothing, null (why "not-help" / "failed").</summary>
    public static GraveAsk Judged(List<GraveAsk> asks, GraveHelpSaid s, Verdict v, out string why)
    {
        if (v != Verdict.Help || s == null) { why = v == Verdict.Failed ? "failed" : "not-help"; return null; }
        var a = Ask(asks, s.By, s.X, s.Z, s.Downs, s.Say, s.Unix, out why);
        // 검수 1-1: a new request carries the host's reply that came while the say was being judged (an open request
        // already took it by Heard: its SaidUnix is before the line)
        if (a != null && why == WhyNew && s.Heard) { a.Heard = true; a.Carried = false; a.Reply = s.Reply; a.ReplyUnix = s.ReplyUnix; }
        return a;
    }

    /// <summary>검수 1-1: the host's line naming this member (direct, not @모두) after a say still being judged is kept with
    /// that say (a later line replaces it), for the request its answer may open. How many.</summary>
    public static int HeardSaid(List<GraveHelpSaid> said, string member, string text, long unix, bool direct)
    {
        if (!direct || said == null) return 0;
        int n = 0;
        foreach (var s in said)
            if (s.By == member && unix >= s.Unix) { s.Heard = true; s.Reply = Cut(text, ReplyChars); s.ReplyUnix = unix; n++; }
        return n;
    }

    /// <summary>
    /// A say judged a help request about the grave at (x,z) (downs: the place's recovery downs when it was said, unix: when
    /// it was said). Returns the open request it belongs to, or null when none. why: WhyNew (opened), WhyReminder (the open
    /// request without a reply: counted again — Times, Said, SaidUnix, Downs), WhyReplied (the host replied to the open
    /// request: not counted), WhyNoNewDown (no down since the member's last request there closed: no request).
    /// </summary>
    public static GraveAsk Ask(List<GraveAsk> asks, string member, int x, int z, int downs, string say, long unix, out string why)
    {
        GraveAsk a = null, last = null;
        foreach (var q in asks)
        {
            if (q.By != member || !Same(q, x, z)) continue;
            if (q.Open) { a = q; break; }
            last = q;   // the latest closed one at this place (asks are in the order they were opened)
        }
        if (a != null)
        {
            if (a.Heard) { why = WhyReplied; return a; }
            a.Times++; a.SaidUnix = unix; a.Said = Cut(say, SaidChars); a.Downs = downs;
            why = WhyReminder; return a;
        }
        if (last != null && downs <= last.ClosedDowns) { why = WhyNoNewDown; return null; }
        a = new GraveAsk { By = member, X = x, Z = z, Downs = downs, Said = Cut(say, SaidChars), Unix = unix, SaidUnix = unix, Times = 1 };
        asks.Add(a);
        while (asks.Count > Kept)
        {
            // drop the oldest closed one — but keep the latest closed per member and place (it says whether downs went up)
            int i = asks.FindIndex(q => !q.Open && asks.FindLastIndex(r => !r.Open && r.By == q.By && Same(r, q.X, q.Z)) != asks.IndexOf(q));
            if (i < 0) i = asks.FindIndex(q => !q.Open);
            asks.RemoveAt(i >= 0 ? i : 0);
        }
        why = WhyNew; return a;
    }

    static bool Same(GraveAsk a, int x, int z)
        => Math.Sqrt((double)(a.X - x) * (a.X - x) + (double)(a.Z - z) * (a.Z - z)) <= AIDownLossRules.SameGrave;

    /// <summary>The host's line: only a line naming this member (direct, not @모두) is the reply to its open requests (the
    /// reply kept as said; a later reply replaces it and shows again). How many.</summary>
    public static int Heard(List<GraveAsk> asks, string member, string text, long unix, bool direct)
    {
        if (!direct) return 0;
        int n = 0;
        foreach (var a in asks)
            if (a.Open && a.By == member && unix >= a.SaidUnix) { a.Heard = true; a.Carried = false; a.Reply = Cut(text, ReplyChars); a.ReplyUnix = unix; n++; }
        return n;
    }

    /// <summary>
    /// The report on the way was answered and the answer taken (taken), or it was lost: a reply it carried closes as answered,
    /// or shows again in the next report. Returns the requests closed.
    /// </summary>
    public static List<GraveAsk> Answered(List<GraveAsk> asks, bool taken, IList<DownLoss> losses)
    {
        var closed = new List<GraveAsk>();
        foreach (var a in asks)
        {
            if (!a.Open || !a.Carried) continue;
            a.Carried = false;
            if (taken && a.Heard) { a.State = StAnswered; a.Heard = false; a.ClosedDowns = DownsAt(losses, a); closed.Add(a); }
        }
        return closed;
    }

    /// <summary>
    /// Before a report: a day open closes (stale); a request whose grave is gone — opened (recovered) or no longer tracked —
    /// closes (grave_gone); empty graves of the place (nothing lost at that down) do not keep it open (GraveThere). Answered closes by Answered, not here. Returns the requests closed.
    /// </summary>
    public static List<GraveAsk> Settle(List<GraveAsk> asks, IList<DownLoss> losses, long unix)
    {
        var closed = new List<GraveAsk>();
        foreach (var a in asks)
        {
            if (!a.Open) continue;
            if (unix - a.Unix >= OpenSec) a.State = StStale;
            else if (!GraveThere(losses, a.X, a.Z)) a.State = StGraveGone;
            if (!a.Open) { a.Heard = false; a.Carried = false; a.ClosedDowns = DownsAt(losses, a); closed.Add(a); }
        }
        return closed;
    }

    // the place's recovery downs now (when it closes), at least the ones it was said with
    static int DownsAt(IList<DownLoss> losses, GraveAsk a) => Math.Max(a.Downs, losses == null ? 0 : AIDownLossRules.RecoverSum(losses, a.X, a.Z));

    // grave_gone 실기 (brief실기 ce26fa2a report #22, 2026-11-23): the game makes a grave at every down, an empty one too (a
    // down with nothing past the hotbar: the record's Items {}). The recovery opens the step's grave and ends; the place's
    // empty graves on the same tile stayed (their records "남아 있음"), so the request stayed open to session_end. Only a
    // grave that took something from the bag keeps the request open — one of those not opened yet still does
    // (AIDownLossRules.HoldsSomething: a PlayerGrave item alone is nothing; a record without a bag sample is "not known" and
    // keeps it). HEAD 결정 (gravegone2): a grave opened with items left on the ground for a full bag closes it as well — the
    // request is for the way to the grave; what lies on the ground is grave-recover's record (GroundLeft).
    static bool GraveThere(IList<DownLoss> losses, int x, int z)
    {
        if (losses != null)
            foreach (var l in losses)
                if (l.GraveFound && !l.Gone && AIDownLossRules.HoldsSomething(l) && Math.Sqrt((double)(l.GraveX - x) * (l.GraveX - x) + (double)(l.GraveZ - z) * (l.GraveZ - z)) <= AIDownLossRules.SameGrave) return true;
        return false;
    }

    /// <summary>Every open request closes (state: session_end when the connection ends). How many.</summary>
    public static int Close(List<GraveAsk> asks, string state)
    {
        int n = 0; foreach (var a in asks) if (a.Open) { a.State = state; a.Heard = false; a.Carried = false; a.ClosedDowns = a.Downs; n++; }
        return n;
    }

    /// <summary>Marks open requests with a host reply as carried by the outgoing report.</summary>
    public static void MarkCarried(List<GraveAsk> asks)
    {
        if (asks == null) return;
        foreach (var a in asks) if (a.Open && a.Heard) a.Carried = true;
    }

    /// <summary>The report's "open_requests": the open requests, "" when none (read only).</summary>
    public static string Json(List<GraveAsk> asks, long unix, Func<string, string> esc)
    {
        var open = asks?.FindAll(a => a.Open);
        if (open == null || open.Count == 0 || esc == null) return "";
        var sb = new StringBuilder("[");
        for (int i = 0; i < open.Count; i++)
        {
            var a = open[i];
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"about\":\"grave\",\"grave\":\"{AIPlaces.TileId(a.X, a.Z)}\",\"asked_ago_s\":{Math.Max(0, unix - a.Unix)},\"said_ago_s\":{Math.Max(0, unix - a.SaidUnix)},\"times\":{a.Times},\"downs\":{a.Downs},\"said\":\"{esc(a.Said)}\",");
            if (a.Heard) sb.Append($"\"reply\":\"{esc(a.Reply)}\",\"reply_ago_s\":{Math.Max(0, unix - a.ReplyUnix)}}}");
            else sb.Append("\"reply\":null}");
        }
        return sb.Append(']').ToString();
    }

    /// <summary>Pure renderer for immutable GraveAskFact snapshots, "" when none.</summary>
    public static string Json(IReadOnlyList<GraveAskFact> asks, long unix, Func<string, string> esc)
    {
        if (asks == null || asks.Count == 0 || esc == null) return "";
        var sb = new StringBuilder("[");
        int written = 0;
        for (int i = 0; i < asks.Count; i++)
        {
            var a = asks[i];
            if (a == null) continue;
            if (written++ > 0) sb.Append(',');
            sb.Append($"{{\"about\":\"grave\",\"grave\":\"{a.GraveTile ?? ""}\",\"asked_ago_s\":{Math.Max(0, unix - a.AskedUnix)},\"said_ago_s\":{Math.Max(0, unix - a.SaidUnix)},\"times\":{a.Times},\"downs\":{a.Downs},\"said\":\"{esc(a.Said ?? "")}\",");
            if (a.Heard) sb.Append($"\"reply\":\"{esc(a.Reply ?? "")}\",\"reply_ago_s\":{Math.Max(0, unix - a.ReplyUnix)}}}");
            else sb.Append("\"reply\":null}");
        }
        return written == 0 ? "" : sb.Append(']').ToString();
    }
}
