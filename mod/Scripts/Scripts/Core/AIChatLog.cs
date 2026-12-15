// AIChatLog — the world's recent talk the upper LLM reads (자연어 명령, 2026-11-05 합의 0-합의.md). Unity-free
// (Tools/core-tests). One log per hosted world, shared by every AI character:
//   - the host's chat lines that mention a member ("@Claude 구리 캐 와", "@모두 …"); a line without a mention is ordinary
//     chat between people and is not kept,
//   - every AI character's say (what the upper LLM answered, shown as "[Name] …").
// Each report carries the last few lines (ReportJson): who spoke, to whom, how long ago, the text, and whether the
// line is new since this character's previous report. An AI's say never calls another character's LLM by itself; the
// others read it in their next report (periodic, about two minutes).
using System.Collections.Generic;
using System.Text;

public sealed class ChatLine
{
    public int Seq;
    public float At;            // seconds (the caller's clock, Time.realtimeSinceStartup in the mod)
    public long Unix;           // wall-clock UTC seconds captured once at Add
    public long TimelineSeq;    // process-wide timeline sequence (0 when not assigned)
    public string FromId;       // "host" or a member id
    public string From;         // shown name: the host's character name ("호스트" while it is unknown) / Claude …
    public bool FromReal;       // true when From is a known character name rather than the unknown-host fallback
    public List<string> To;     // member ids the line names (empty for an AI's say); all members for @모두
    public bool ToAll;
    public string Text;
    // 기억고침묶음 2 (사용자 결정 2026-11-25 "그렇게 해"): the members in the world when it was said (AIChatLog.PresentNow);
    // null: not known (no PresentNow — the tests of the report part) — every member sees it, as before
    public List<string> Present;
}

public sealed class AIChatLog
{
    public const string HostFallbackName = "호스트";
    private readonly List<ChatLine> _lines = new List<ChatLine>();
    private int _seq;
    public int LastSeq => _seq;
    public IReadOnlyList<ChatLine> Lines => _lines;

    // 기록 쪽 엮기 M2 L9 (2026-11-15): every line also goes to the world's chat.jsonl (AIChatFile) when the mod installed
    // one; null (the tests of the report part): memory only, as before.
    public AIChatFile File;
    // 기억고침묶음 2: who is in the world now (the mod: the members joined — AIPlayerSpikeMod.IsJoined), read for each line as it
    // is added. A member's report shows only the lines said while it was in the world (Heard), as the bridge's memory keeps
    // only those heard lines (memquery heardIn, 11-23 Q4): a member turned off by /ai off, or not joined yet, does not get
    // what was said meanwhile. null: nobody is left out (as before). A throw: the line is kept for everyone.
    public System.Func<List<string>> PresentNow;
    public static bool Heard(ChatLine l, string meId) => l.Present == null || l.FromId == meId || l.Present.Contains(meId);

    // extra: what only the file keeps (the whole say, the speaker's tile, the members' play seconds); null: the line as it is.
    public ChatLine Add(float at, string fromId, string from, List<string> to, bool toAll, string text, ChatFileExtra extra = null, long unix = 0, bool? fromReal = null, long timelineSeq = 0)
    {
        long u = unix > 0 ? unix : (File?.Clock?.Invoke() ?? System.DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        bool isReal = fromReal ?? (!string.IsNullOrEmpty(from) && (fromId != "host" || from != HostFallbackName));
        var l = new ChatLine { Seq = ++_seq, At = at, Unix = u, TimelineSeq = timelineSeq, FromId = fromId, From = from, FromReal = isReal, To = to ?? new List<string>(), ToAll = toAll, Text = text ?? "" };
        try { l.Present = PresentNow?.Invoke(); } catch { l.Present = null; }
        _lines.Add(l);
        File?.Write(l, extra);   // never throws; a failed write never stops the line (nor any other record)
        return l;
    }

    // The world closed: its lines go (검수 F5); the next world's lines are a new file session (AIChatFile.Sess).
    public void Clear() { _lines.Clear(); File?.NewSession(); }

    // Captures an immutable chat snapshot for member meId at nowT with a single upper bound MaxSeq = LastSeq (G11).
    public ReportChatFacts Capture(float nowT, string meId, int seenSeq, bool slim, ICollection<int> pinSeqs = null)
    {
        var list = new List<ChatLineSnapshot>();
        int heard = 0, k = 0;
        if (slim)
            for (int i = 0; i < _lines.Count; i++) if (Heard(_lines[i], meId)) heard++;
        for (int i = 0; i < _lines.Count; i++)
        {
            var l = _lines[i];
            if (!Heard(l, meId)) continue;
            bool me = l.FromId == meId;
            bool toMe = l.ToAll || (l.To != null && l.To.Contains(meId));
            if (slim)
            {
                k++;
                bool keep = k > heard - SlimLast || l.Seq > seenSeq
                    || me && nowT - l.At <= SlimHostSec
                    || l.FromId == "host" && toMe && nowT - l.At <= SlimHostSec
                    || pinSeqs != null && pinSeqs.Contains(l.Seq);
                if (!keep) continue;
            }
            list.Add(new ChatLineSnapshot(
                seq: l.Seq,
                at: l.At,
                unix: l.Unix,
                fromId: l.FromId,
                from: l.From,
                toIds: l.To,
                toAll: l.ToAll,
                isHost: l.FromId == "host",
                isMe: me,
                toMe: toMe,
                isNew: l.Seq > seenSeq && !me,
                text: l.Text,
                fromReal: l.FromReal,
                timelineSeq: l.TimelineSeq));
        }
        int more = slim ? heard - list.Count : 0;
        return new ReportChatFacts(list, more, _seq, nowT, seenSeq);
    }

    // The "chat" array of a report for member meId: all lines, oldest first. seenSeq: the last line this
    // member's previous report carried (lines after it are "new"). esc: the report's string escaper.
    // (기억고침묶음 2: the lines it heard only — Heard)
    public string ReportJson(float now, string meId, int seenSeq, System.Func<string, string> esc, System.Func<string, string> nameOf)
        => AIReportEvents.ChatJson(Capture(now, meId, seenSeq, false, null), nameOf, esc);

    // 보고 줄이기 M1 (AITestSwitches.ReportSlim, Core/AIReportSlim): the slim "chat" — every line new to this member, the last
    // SlimLast, the host's lines that named this member within SlimHostSec and the lines of its open host orders (pinSeqs:
    // their chat seqs), each written as in ReportJson, oldest first as before. more: the lines left out (검수 K1: said beside
    // the list as chat_more, not as a line in it)
    public const int SlimLast = 10;
    public const float SlimHostSec = 1800f;
    // (기억고침묶음 2: of the lines it heard only — Heard; the last SlimLast and chat_more count those)
    public string ReportJsonSlim(float now, string meId, int seenSeq, System.Func<string, string> esc, System.Func<string, string> nameOf, ICollection<int> pinSeqs, out int more)
    {
        var facts = Capture(now, meId, seenSeq, true, pinSeqs);
        more = facts.More;
        return AIReportEvents.ChatJson(facts, nameOf, esc);
    }
}

// What the world chat file keeps of a line beyond ChatLine (the mod fills it at the line's moment; null fields: not known).
public sealed class ChatFileExtra
{
    public string Full;             // the whole text (a member's say is whole in ChatLine.Text too since 채팅-글자수, 2026-11-23); null: Text
    public int[] Tile;              // where the speaker stood (the host / the member), null: not known
    public List<KeyValuePair<string, double>> Plays = new List<KeyValuePair<string, double>>();   // member id -> its play seconds now (members whose experience record is loaded in this world)
    // 기억 SQLite B5 (design-v3 2.1 W9, N1): the members of Plays whose play clock runs now (in the world, not turned off by
    // /ai off: AIExperience.OnReset keeps the record loaded, so such a member stays in Plays with its play stopped). Filled
    // only while the memory database takes the world's talk (AIMemSql.WorldOn); null: not looked at. Never in the file.
    public List<string> Live;
}

/// 기록 쪽 엮기 M2 L9 (2026-11-15, design work/2026-11/2026-11-15-기억앞단-전호출 5-1 L9, D4): the world's chat kept on disk.
// AIChatLog lives in memory only and is cleared when the world closes; each member's events.jsonl has only its own say
// and the host lines that named it. This file has every line of the world chat this process sends or shows (user
// decision (나), 2026-11-15): every host line (with or without an @mention; /ai commands are not written — they are in
// the instruction records), every member's say, and the notices the mod or the game shows in the chat window. The
// memory graph (bridge, B4) reads it as "들은 말".
//
// File: <persistentDataPath>/AIPlayers/<world id>/chat.jsonl (next to the member folders and bases.json), UTF-8, one JSON
// object per line, append only, never rotated. Written by the host only (the mod gives a world folder only while this
// process hosts the world). Lines go through the shared record writer (Core/AIRecordWriter: its thread, in the order
// posted with the members' events); a failure is counted and said once, and never stops the line in memory, the chat
// window nor any other record.
// Line (v 2; v 1 = the first M2 commit: host lines with a mention and members' say only, no in_talk / mention / notice):
//   {"v":2,"id":"<sess>.<seq>"|"<sess>.n<k>","sess":"<8 hex>","seq":<n>,"t":<unix s>,"clock":"<local ISO 8601, ms, offset>",
//    "play":<s>,"play_of":"<member id>","plays":{"<member id>":<s>,...},"world":"<world id>",
//    "from_id":"host"|"<member id>"|"mod"|"game","from":"<shown name>","role":"host"|"member"|"notice","in_talk":<bool>,
//    [role host: "mention":<bool>] [role notice: "notice_kind":"say"|"error"|"command"|"status"|"game","source":"<where>"
//    [, "game":{"type":"<MessageTextType>","fields":[...],"rarity":"<Rarity>"}]],
//    "to":["<member id>",...],"to_names":["<name>",...],"to_all":<bool>,"text":"<the whole text>","tile":[x,y]|null}
// - role host: a line the host sent. mention true: it named members (it is in AIChatLog; their upper LLM got it as
//   host_said); false: no @mention (ordinary chat; the file only).
// - role member: a member's say (the upper LLM's words; AIChatLog).
// - role notice: a line the chat window showed that no person typed. notice_kind say / error / command / status: the
//   mod's AIPlayerSpikeMod.Reply (its ChatKind; command = an answer to a host /ai command), only when shown (lines the
//   chat window hides — status while verbose is off, the same notice within 5 minutes — are not written); from_id the
//   member whose line it is ("[Name] …"), else "mod"; source "<File.cs>:<line>" of the Reply call (AIDetonate.cs:1019 =
//   the blast wall warning). notice_kind game: the game's own notice (ChatWindow.AddInfoText: item gained, durability,
//   reconnect, …), from_id "game", source "ChatWindow.AddInfoText", game {type, fields, rarity}; its text is the type
//   and the fields as the game gave them (not the translated sentence). A member's say is not written again as a
//   notice (its chat window line).
// - in_talk: the line is in AIChatLog (the upper LLM's report chat array): host lines with a mention and members' say.
//   Only those have a seq (> 0) and the id "<sess>.<seq>" (seq: the AIChatLog line number, the host_said instruction's
//   "chat#<seq>"); the others have seq 0 and the id "<sess>.n<k>" (k: their own count in the session). id is unique in
//   the file; sess is new each time a world is opened by the mod (and after AIChatLog.Clear).
// - Times (user decision "시간도 무조건 남겨야 해", every line both): t = unix seconds (the clock of every event's t),
//   clock = the same moment as local time. play = play seconds on the clock of member play_of (that member's events'
//   play): the speaker for a member's line; for a host line the first member it named whose record is loaded, else the
//   first loaded member (also for mod / game lines). plays = every loaded member's play seconds at that moment. Only
//   when no member's record is loaded in this world at all (before any member joined) play is -1 and play_of "" (t and
//   clock are still there).
// - text: up to TextMax characters (ExpRun.Cap style tail "…(N자 생략)").
public sealed class AIChatFile
{
    public const string FileName = "chat.jsonl";
    public const int Version = 2, TextMax = 2000;

    public System.Func<string> WorldDir = () => null;          // AIPlayers/<world>; null or "": not written (not hosting)
    public System.Func<string> WorldId = () => "";
    public System.Action<string, string> Append = (path, text) => { };   // the record writer's append
    public System.Func<string, string> NameOf = id => id;
    public System.Func<long> Clock = () => System.DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public System.Func<string> ClockText = ExpClock.Now;
    public System.Func<string> NewSess = () => System.Guid.NewGuid().ToString("N").Substring(0, 8);
    public System.Action<string> Log = _ => { };
    // 기억 SQLite B5 (design-v3 2.1 W9): every line this file writes, handed over as values the moment it is made, before its
    // append (the same id, role, notice kind and unix time as the line). null: nothing. A throw is said once and never stops
    // the line (nor the file). json (기억 SQLite B11, schema 5): the file's line itself as appended, without its line break —
    // the database keeps it (utterances.line_json) so the bridge reads a heard line as the file gives it.
    public delegate void WroteLine(string id, string role, string noticeKind, ChatLine line, ChatFileExtra extra, long unix, string json);
    public WroteLine Wrote;

    private string _sess = "", _sessWorld;
    private bool _wroteFailSaid;
    private int _n;              // lines not in the talk this session (their id)
    private ChatLine _said;      // the member's say just written: its chat window line (Shown) is not written again
    private bool _failSaid;
    public string Sess => _sess;
    public int Written { get; private set; }
    public int Failures { get; private set; }

    public void NewSession() { _sess = ""; _sessWorld = null; _n = 0; _said = null; }

    // A write the writer gave up on (its onFailed, at Pump on the main thread): counted, said once.
    public void Failed(string path)
    {
        Failures++;
        if (_failSaid) return;
        _failSaid = true;
        try { Log($"CHATFILE: {path} not written (said once; the line stays in memory, the other records go on)"); } catch { }
    }

    // A line of the talk (AIChatLog.Add): a host line with a mention or a member's say.
    public bool Write(ChatLine l, ChatFileExtra x)
    {
        if (l == null) return false;
        bool host = l.FromId == "host";
        _said = host ? null : l;
        return Put(l, x, host ? "host" : "member", true, host ? ",\"mention\":true" : "");
    }

    // A host line without an @mention (ordinary chat: not in the talk, no member was told): the file only.
    public bool WriteHostLine(string from, string text, ChatFileExtra x)
        => Put(new ChatLine { FromId = "host", From = string.IsNullOrEmpty(from) ? "호스트" : from, To = new List<string>(), Text = text ?? "" }, x, "host", false, ",\"mention\":false");

    // A line the mod showed in the chat window (AIPlayerSpikeMod.Reply, after its hide rules). kind: the ChatKind in lower
    // case; fromId: the member in scope or "mod"; source: where it was said ("AIDetonate.cs:1019"). The chat window line of
    // the member's say just written (AIPlanner.Say -> Chat.Add, then Reply as say) is that say: not written again. extra is
    // made only when the line is written.
    public bool Shown(string fromId, string from, string shown, string kind, string source, System.Func<ChatFileExtra> extra)
    {
        var said = _said; _said = null;
        try
        {
            if (said != null && kind == "say" && said.FromId == fromId && (shown ?? "").EndsWith(ChatPolicy.FontSafe(said.Text ?? ""), System.StringComparison.Ordinal)) return false;
            if (string.IsNullOrEmpty(WorldDir())) return false;
            return Notice(fromId, from, shown, kind, source, null, extra?.Invoke());
        }
        catch (System.Exception e) { return Fail(e); }
    }

    // The game's own notice in the chat window (ChatWindow.AddInfoText): its type, format fields and rarity as given.
    public bool GameNotice(string type, IList<string> fields, string rarity, ChatFileExtra x)
    {
        try
        {
            var f = new List<string>();
            if (fields != null) foreach (var s in fields) f.Add(s ?? "");
            string text = (type ?? "") + (f.Count > 0 ? ": " + string.Join(" | ", f) : "");
            string game = "{\"type\":" + ExpJson.S(type ?? "") + ",\"fields\":" + ExpJson.Arr(f) + ",\"rarity\":" + ExpJson.S(rarity ?? "") + "}";
            return Notice("game", "게임", text, "game", "ChatWindow.AddInfoText", game, x);
        }
        catch (System.Exception e) { return Fail(e); }
    }

    private bool Notice(string fromId, string from, string text, string kind, string source, string gameJson, ChatFileExtra x)
        => Put(new ChatLine { FromId = fromId ?? "mod", From = from ?? "", To = new List<string>(), Text = text ?? "" }, x, "notice", false,
            ",\"notice_kind\":" + ExpJson.S(kind ?? "") + ",\"source\":" + ExpJson.S(source ?? "") + (gameJson != null ? ",\"game\":" + gameJson : ""), kind ?? "");

    // noticeKind: a notice line's notice_kind as written in more (B5: handed to Wrote as a value); null for a host / member line
    private bool Put(ChatLine l, ChatFileExtra x, string role, bool inTalk, string more, string noticeKind = null)
    {
        try
        {
            string dir = WorldDir();
            if (string.IsNullOrEmpty(dir)) return false;
            string w = WorldId() ?? "";
            if (_sess == "" || _sessWorld != w) { _sess = NewSess(); _sessWorld = w; _n = 0; }
            string id = inTalk ? _sess + "." + l.Seq : _sess + ".n" + (++_n);
            var append = Append;
            string path = System.IO.Path.Combine(dir, FileName);
            long unix = l.Unix > 0 ? l.Unix : Clock();
            if (l.Unix <= 0) l.Unix = unix;
            string json = Json(l, x, _sess, w, unix, ClockText() ?? "", NameOf, role, inTalk, id, more);
            string line = json + "\n";
            var wrote = Wrote;
            if (wrote != null)
            {
                try { wrote(id, role, noticeKind, l, x, unix, json); }
                catch (System.Exception e) { if (!_wroteFailSaid) { _wroteFailSaid = true; try { Log($"CHATFILE: a line not handed to the memory database ({e.GetType().Name}: {e.Message}; said once; the file goes on)"); } catch { } } }
            }
            append(path, line);
            Written++;
            return true;
        }
        catch (System.Exception e) { return Fail(e); }
    }

    private bool Fail(System.Exception e)
    {
        Failures++;
        if (!_failSaid) { _failSaid = true; try { Log($"CHATFILE: line not written ({e.GetType().Name}: {e.Message}; said once; the line stays in memory, the other records go on)"); } catch { } }
        return false;
    }

    // 기억 SQLite B5 W9: the utterance of a line of this file (Wrote: its id, role, notice kind, the line, its extra, its unix time) —
    // the same text as written (AIChatFile.TextOf, cut flagged), the speaker's tile, the names it was to (JSON array; null:
    // none) — and its audience (design-v3 2.1 W9, D2, N1): each member of extra.Plays that is attached to this writer
    // (attached) and whose clock runs now (extra.Live) — said: the member whose own line (role member) it is; addressed: a
    // host line naming it or to all; present: anyone else. A notice is never said (a notice is not filtered by its speaker,
    // memory.mjs heardOf). Left out: a member not attached (notAttached, design v2 3.1a-2: counted, never a row the
    // database has no member for) and one turned off or not in the world (notRunning: its play stopped — the file's
    // timeline rule calls it away, and the small fix hides those lines; D2).
    // lineJson (기억 SQLite B11, schema 5): the chat file's line as written (Wrote's json; null: none — the column stays NULL).
    public static AIMemUtterance ToUtterance(string id, string role, string noticeKind, ChatLine l, ChatFileExtra x, long unix, System.Func<string, string> nameOf,
        System.Func<string, bool> attached, out int notAttached, out int notRunning, List<string> notAttachedIds = null, string lineJson = null)
    {
        notAttached = 0; notRunning = 0;
        if (string.IsNullOrEmpty(id) || l == null) return null;
        string text = TextOf(l, x, out bool cut);
        // (B11 mono64 경계: the record itself is built in AIChatReplay.Utterance — the writer's set, which never needs this file)
        return AIChatReplay.Utterance(id, role, noticeKind, l.Seq, l.FromId, l.From, l.To, l.ToAll, text, cut, unix, x?.Tile, x?.Plays, x?.Live, nameOf, attached,
            out notAttached, out notRunning, notAttachedIds, lineJson);
    }

    // The text a line is written with (the whole one, else the chat line's; over TextMax cut ExpRun.Cap style): cut true then.
    public static string TextOf(ChatLine l, ChatFileExtra x, out bool cut)
    {
        string text = x?.Full ?? l.Text ?? "";
        cut = text.Length > TextMax;
        if (cut) text = text.Substring(0, TextMax) + $"…({text.Length - TextMax}자 생략)";
        return text;
    }

    // The play seconds a line is put at (see the header): (play, play_of).
    public static KeyValuePair<string, double> PlayOf(ChatLine l, ChatFileExtra x)
    {
        var plays = x?.Plays ?? new List<KeyValuePair<string, double>>();
        string Find(string id) { foreach (var p in plays) if (p.Key == id) return id; return null; }
        string who = l.FromId != "host" ? Find(l.FromId) : null;
        if (who == null && l.To != null) foreach (var id in l.To) if ((who = Find(id)) != null) break;
        if (who == null && plays.Count > 0) who = plays[0].Key;
        if (who == null) return new KeyValuePair<string, double>("", -1);
        foreach (var p in plays) if (p.Key == who) return new KeyValuePair<string, double>(who, p.Value);
        return new KeyValuePair<string, double>("", -1);
    }

    // role null: host / member by from_id (a line of the talk). id null: "<sess>.<seq>". more: the role's own fields.
    public static string Json(ChatLine l, ChatFileExtra x, string sess, string world, long unix, string clock, System.Func<string, string> nameOf,
        string role = null, bool inTalk = true, string id = null, string more = null)
    {
        string text = TextOf(l, x, out _);
        var play = PlayOf(l, x);
        var to = l.To ?? new List<string>();
        var sb = new StringBuilder();
        sb.Append("{\"v\":").Append(Version).Append(",\"id\":").Append(ExpJson.S(id ?? sess + "." + l.Seq)).Append(",\"sess\":").Append(ExpJson.S(sess)).Append(",\"seq\":").Append(inTalk ? l.Seq : 0);
        sb.Append(",\"t\":").Append(unix).Append(",\"clock\":").Append(ExpJson.S(clock)).Append(",\"play\":").Append(ExpJson.N(System.Math.Round(play.Value, 1))).Append(",\"play_of\":").Append(ExpJson.S(play.Key));
        sb.Append(",\"plays\":{");
        var plays = x?.Plays ?? new List<KeyValuePair<string, double>>();
        for (int i = 0; i < plays.Count; i++) { if (i > 0) sb.Append(','); sb.Append(ExpJson.S(plays[i].Key)).Append(':').Append(ExpJson.N(System.Math.Round(plays[i].Value, 1))); }
        sb.Append("},\"world\":").Append(ExpJson.S(world));
        role = role ?? (l.FromId == "host" ? "host" : "member");
        sb.Append(",\"from_id\":").Append(ExpJson.S(l.FromId)).Append(",\"from\":").Append(ExpJson.S(l.From)).Append(",\"role\":").Append(ExpJson.S(role)).Append(",\"in_talk\":").Append(inTalk ? "true" : "false");
        if (!string.IsNullOrEmpty(more)) sb.Append(more);
        sb.Append(",\"to\":").Append(ExpJson.Arr(to)).Append(",\"to_names\":").Append(ExpJson.Arr(to.ConvertAll(i => nameOf != null ? nameOf(i) : i)));
        sb.Append(",\"to_all\":").Append(l.ToAll ? "true" : "false").Append(",\"text\":").Append(ExpJson.S(text));
        var t = x?.Tile;
        sb.Append(",\"tile\":").Append(t != null && t.Length == 2 ? "[" + t[0] + "," + t[1] + "]" : "null");
        return sb.Append('}').ToString();
    }
}

// What the chat window shows (합의 4). Say from the upper LLM, errors and limits, and answers to the host's /ai
// commands stay; the program's own status lines (skill ended, goal set/done/stopped, down, self-defence, "thinking",
// free time, the upper LLM's goal) go to the log only, and to the chat as well when the host turned verbose on.
// Memsql (기억 SQLite B10): a note on the memory database (the bridge's memdb_note, the writer off for this play) — shown like a
// command answer; its world chat file line (notice_kind memsql) is never read back as heard
public enum ChatKind { Say, Error, Command, Status, Memsql }

public static class ChatPolicy
{
    public static bool Show(ChatKind k, bool verbose) => k != ChatKind.Status || verbose;

    // The game font has no arrows and a few other signs (실게임2 N5: "투구→갑옷" showed as "투구?갑옷"): every chat line
    // the mod shows (say included) is written with signs the font has.
    public static string FontSafe(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '→': case '⇒': case '➜': case '➔': case '➡': sb.Append('>'); break;   // → ⇒ ➜ ➔ ➡
                case '←': case '⇐': case '⬅': sb.Append('<'); break;                       // ← ⇐ ⬅
                case '↔': sb.Append("<>"); break;                                                   // ↔
                case '…': sb.Append("..."); break;                                                  // …
                case '–': case '—': sb.Append('-'); break;                                  // – —
                case '“': case '”': sb.Append('"'); break;                                 // “ ”
                case '‘': case '’': sb.Append('\''); break;                             // ‘ ’
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }
}

// The same kind of error or limit notice is shown at most once per character in five minutes (실게임2 N6: the action
// judge's HTTP 503 retries showed 8 lines in 21 minutes); the rest go to the log only.
public sealed class ChatRepeatGate
{
    public const float Gap = 300f;
    private readonly System.Collections.Generic.Dictionary<string, float> _last = new System.Collections.Generic.Dictionary<string, float>();
    public int Hidden { get; private set; }
    public bool Allow(string key, float now)
    {
        if (_last.TryGetValue(key, out float t) && now - t < Gap) { Hidden++; return false; }
        _last[key] = now;
        return true;
    }
}
