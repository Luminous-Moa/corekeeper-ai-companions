// AIBaseAreaFlow — 기지범위LLM S4 C1 (설계 2026-11-14-기지범위LLM design-s4.md 2 · 3 · 4 · 6.1~6.4 · 6.8 · 7장, 2026-11-15): when
// the judge is called and what is done with its replies — the rules only, no game in them. Unity-free: core-tests BASEAREAFLOW.
// Nothing in the mod calls this yet (C5 wires it: AIBaseArea.cs reads, sends, writes; no behaviour changes in C1).
//   JudgeKind   what differs per kind of judgement (6.8): base_area here; base_plan / farm_plan (기지 설계) bring their own — the
//               members in order, passing on to the next member (429 · 503 login/auth/spawn · 400 unknown member), the prompt rev, the
//               auto / host gaps, the queue order, and the answer reader (a delegate: the runner knows only Accept / AskAgain /
//               AskWider / Fallback); no defaults (C1 검수 L6): every value given, registered once a flow (Register), a kind
//               not registered is refused
//   JudgeFlow   one per world: one judgement line (the bridge takes one judgement a world, judge:<world>; the busy key has no kind,
//               6.8), a generation per (kind, base id) (a late answer is dropped; T2 · a host fix · set · clear · reload bump it),
//               the triggers T1 · T2 · T3 · T4 (a host trigger within 60 s joined into one, an auto one within 30 min dropped, a
//               trigger for a job not sent yet joined into it, one after it was sent kept as 'one more': C1 검수 M1), the load
//               wait (LoadHold on the Immediate circles, the key holds the base's x · y and r; the object-count guard 10 %, by the
//               base's point), a read that cannot be judged rested longer in a row (L3), the reply sorted (6.3: the two 400s), the call tried again at
//               1 · 5 · 15 · 60 min (the stand-in meanwhile), the member order, the hourly cap 8
//   AIBaseAreaFlow  the base_area pieces: its kind (Check · Decide as the reader), the map handed to the runner, the T1 test (no
//               record, another base point, or a stand-in record: M4), the stand-in rule (6.4), the load key, the request body
// The game drives it: Trigger on the events, Tick every frame (it hands out one thing to do: read the window, send, accept, use the
// stand-in), MapRead when a read is done, Replied when the bridge answered. Times are ms on the caller's clock (a fake one in tests).
// A result carries its generation (JudgeDo.Gen): the game checks Current(d) right before it changes the record (C1 검수 M2).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

// T1 처음 · T2 기지 옮김 · T3 큰 변화 · T4 a 호스트 답 · T4 b '/ai base 범위 다시' · T4 c 시험 명령 (3장)
public enum JudgeWhy { First, Moved, Changed, HostAnswer, HostAgain, Test }
// 기지 설계 3판 2.2: AcceptThenAsk — the answer is taken now (a part: the design's zones · rows · slots) and asked once more (turn 2:
// its result laid on the map); Close — the judgement ends with nothing more to hand out (turn 2 confirmed, unreadable or failed)
public enum JudgeNext { Accept, AskAgain, AskWider, Fallback, AcceptThenAsk, Close }
public enum JudgeState { Queued, Waiting, Reading, Ready, Sent, Resting, Done }
public enum JudgeAct { None, Read, Send, Accept, StandIn, Close }   // 3판 2.2-6: Close — the judgement ended (no verdict to take)
public enum JudgeTrig { Queued, Later, Merged, Restarted, Limited, Refused }   // Refused: a kind not registered (C1 검수 L6)
// 6.3: a failed call (tried again) · this member cannot now (the next one) · the mod's request is wrong (not again) · a bad answer
// with no text to read (too_long: Decide as failed) · an answer (its raw read by the kind's reader)
public enum JudgeReplyKind { CallFailed, PassOn, BadRequest, BadAnswer, Answer }

/// <summary>
/// What differs per kind of judgement (설계 6.8): the runner is the same for every kind. C1 검수 L6: no defaults — a kind gives every
/// value (a base_plan that leaves PassOn out must not pass on to gpt; one that leaves Name out must not share base_area's generation
/// and gaps); JudgeFlow.Register refuses one that does not (Check), and Trigger refuses a kind not registered.
/// </summary>
public sealed class JudgeKind
{
    public string Name;                                          // base_area · base_plan · farm_plan
    public string LoadTag;                                       // the LoadHold key's head (4장)
    public int Order;                                            // the queue order: base_area 0 < base_plan 1 < farm_plan 2
    public string[] Members;                                     // asked in this order (Q4) when the game wires no world members (tests)
    public bool PassOn;                                          // 429 · 503 login/auth/spawn · 400 unknown member → the next member (else a failed call)
    public int PromptRev;
    public long AutoGapMs;                                       // T1 · T3: once in this a base (7장: base_area 30 min)
    public long HostGapMs;                                       // T2 · T4 a · b: once in this; those within it joined (base_area 60 s)
    public int Radius, WideRadius;                               // the window r, the wider one (staged: the first step and the last)
    // 기지범위 v2 (design-v2.md 2-1): the window's steps (base_area: 20 · 40 · 64 · 96 · 128) — null: [Radius, WideRadius] as before (the
    // base design, the farm). A staged kind also waits for its load the v2 way (2-2: the Start circles, then the disk after LoadFullWaitMs)
    // and every judgement starts from Radius again (no r carried on)
    public int[] Steps;
    public bool Staged => Steps != null && Steps.Length > 0;
    public int MaxR => Staged ? Steps[Steps.Length - 1] : WideRadius;
    /// <summary>The next window r after r (0: none — the last step read already).</summary>
    public int NextR(int r)
    {
        if (!Staged) return r < WideRadius ? WideRadius : 0;
        foreach (int x in Steps) if (x > r) return x;
        return 0;
    }
    public Func<JudgeAnswer, JudgeRead> Read;                    // the answer read: the kind's rules (base_area: Check · Decide)
    // 기지 설계 3판 2.1: the runner's lost limit of this kind (no reply this long after the send: a failed call) — above the bridge's
    // time and the mod's request time (base_plan 240 < 260 < 280 s; the others 150 < 160 < 180)
    public long LostMs = JudgeFlow.LostMs;
    // 3판 2.1 (사용자 결정 1분 간격): the retry steps of a failed call (null: JudgeFlow.RetryMs) and RetryForever — the last step again
    // and again (never given up: HourSends holds it); HourSends: this kind's sends an hour at most (0: only the runner's HourCalls)
    public long[] RetryMs; public bool RetryForever; public int HourSends;
    /// <summary>Every value given: "" — else what is missing.</summary>
    public string Check()
    {
        var l = new List<string>();
        if (string.IsNullOrEmpty(Name)) l.Add("Name");
        if (string.IsNullOrEmpty(LoadTag)) l.Add("LoadTag");
        if (Members == null || Members.Length == 0 || Array.Exists(Members, string.IsNullOrEmpty)) l.Add("Members");
        if (PromptRev <= 0) l.Add("PromptRev");
        if (AutoGapMs <= 0) l.Add("AutoGapMs");
        if (HostGapMs <= 0) l.Add("HostGapMs");
        if (Radius <= 0 || WideRadius < Radius) l.Add("Radius/WideRadius");
        if (Staged) { bool ok = Steps[0] == Radius && Steps[Steps.Length - 1] == WideRadius; for (int i = 1; i < Steps.Length; i++) ok &= Steps[i] > Steps[i - 1]; if (!ok) l.Add("Steps"); }
        if (Read == null) l.Add("Read");
        return string.Join(",", l);
    }
}

/// <summary>An answer handed to the kind's reader. Failed: no text came that can be read (too_long) — Decide's 'bad answer'.</summary>
public sealed class JudgeAnswer
{
    public JudgeJob Job; public object Map; public string Raw = ""; public bool Failed; public int Asked; public bool WiderTried;
}
public sealed class JudgeRead
{
    public JudgeNext Next; public object Verdict; public string Retry = ""; public string Why = "";
}

/// <summary>A window read handed back (MapRead): the kind's map, its hash, the objects counted, whether it can be judged.</summary>
public sealed class JudgeMap
{
    public object Payload; public string Hash = ""; public int Objects;
    public bool CanJudge = true; public string Why = "";
    public bool NeedsWider;
    public int PrevObjects = -1;     // the objects of the map judged before at this r (the saved map file; -1: the flow's own memory)
    public int Unloaded = -1;        // 검수 v2 중요 5: the tiles not seen (masked '?' included) of this read — the guard compares like with like
    public string Text;              // C5 검수 낮음 2: the map's text, made where the map was built (the worker thread), for the sends
    public JudgeRead Local;          // a verdict already verified against the read, without a bridge call
}

/// <summary>One judgement of one (kind, base): from the trigger to the range (or the stand-in).</summary>
public sealed class JudgeJob
{
    public int Id; public JudgeKind Kind; public string BaseId = "base"; public int X, Y; public JudgeWhy Why; public int Gen;
    public JudgeState State = JudgeState.Queued;
    public int R;                                    // the window r of the next read
    public int ReadSeq;                              // read attempt sequence to drop stale async map builds
    public long NotBefore, WaitSince = -1, LastLook = -1;
    public bool WaitLogged, HourLogged, ReadAgain, StoodIn;
    public object Map; public string MapHash = ""; public int Objects = -1, Defers;
    public int Unloaded = -1;   // 검수 v2 중요 5: the read's tiles not seen (the guard's key)
    public int Asked; public bool WiderTried; public int Member; public string Only;   // Only: the test command's member (no passing on)
    public string What = "first", Retry = "";       // first | retry | wider | notes; the retry note added to the prompt
    public int Fails;                                // failed calls in a row
    public int NoJudge;                              // reads in a row that could not be judged (C1 검수 L3; show: 판단 불가 n번)
    public string UnreadWhy;                         // why the last read did not start (C5 검수 H1: logged when it changes)
    public bool More; public JudgeWhy MoreWhy;       // a trigger came after this one was sent: once more after it (no queue)
    public bool BypassCap; public bool MoreBypassCap;
    public bool Review;                              // 3판 2.2: turn 2 — its answer is the turn-1 answer's review (Close on any end)
    public string NoJudgeWhy = "";                   // 3판 2.4-6: why the last read could not be judged (MapRead CanJudge false)
    public string MoreOnly; public int MoreR;        // … with the test command's member and the window r it asked for (C1 검수 L4)
    public readonly List<string> Warnings = new List<string>();
    // the world's members on (id, shown name) (AIBaseAreaFlow.WorldMembers): read again at every send and when a failed call starts the
    // members again
    public List<(string Id, string Name)> Live = new List<(string, string)>();
    // this round of members (with the world's members wired): the member asked now (null: the next one not asked yet) and those asked
    public string Asking;
    public readonly HashSet<string> AskedRound = new HashSet<string>(StringComparer.Ordinal);
    // the test command's member; else the world's members on (when the game wires them); else the kind's (tests)
    public IList<string> Members => Only != null ? (IList<string>)new[] { Only } : AIBaseAreaFlow.WorldMembers != null ? (IList<string>)Live.ConvertAll(x => x.Id) : Kind.Members;
    /// <summary>The member's shown name: from Live, else the world's members, else the id ("멤버" for none).</summary>
    public string MemberName(string id)
    {
        foreach (var m in Live) if (m.Id == id) return m.Name;
        var all = AIBaseAreaFlow.WorldMembers?.Invoke();
        if (all != null) foreach (var m in all) if (m.Id == id) return m.Name;
        return string.IsNullOrEmpty(id) ? "멤버" : id;
    }
    public string LoadKey => AIBaseAreaFlow.LoadKey(Kind.LoadTag, BaseId, X, Y, R);
}

/// <summary>The request on its way (6.1): what the reply is checked against.</summary>
public sealed class JudgeSend
{
    public int Seq; public JudgeJob Job; public string Kind = "", BaseId = "", Member = "", MapHash = "", What = "", Retry = "";
    public int X, Y, Gen, PromptRev, R; public object Map; public long SentAt;
}

/// <summary>The bridge's reply as the runner reads it: the HTTP status (0: no connection or the mod's 160 s ran out) and the envelope.</summary>
public sealed class JudgeReply
{
    public int Http; public bool TimedOut;
    public string Error = "", Detail = "", Raw = "", Kind, MapHash, Member = "";
    public bool HasBase; public int BaseX, BaseY; public int PromptRev = int.MinValue;
    public int RetryAfterS;   // 3판 2.4-6: a 429 limit's retry_after_s (protocol.mjs errLimit), 0 none — the failure notice says it
    public static JudgeReply Of(int http, string body, bool timedOut = false)
    {
        var r = new JudgeReply { Http = http, TimedOut = timedOut };
        var d = ExpJson.Parse(body ?? "") as Dictionary<string, object>;
        if (d == null) return r;
        r.Error = ExpJson.GetS(d, "error"); r.Detail = ExpJson.GetS(d, "detail"); r.Raw = ExpJson.GetS(d, "raw"); r.Member = ExpJson.GetS(d, "member");
        if (d.TryGetValue("retry_after_s", out var ra) && ra is double rad && rad > 0) r.RetryAfterS = (int)Math.Min(rad, int.MaxValue);
        if (d.TryGetValue("kind", out var k) && k is string ks) r.Kind = ks;
        if (d.TryGetValue("map_hash", out var h) && h is string hs) r.MapHash = hs;
        if (d.TryGetValue("prompt_rev", out var p) && p is double pd) r.PromptRev = (int)pd;
        var b = ExpJson.GetO(d, "base");
        if (b != null && b.TryGetValue("x", out var bx) && bx is double x && b.TryGetValue("y", out var by) && by is double y) { r.HasBase = true; r.BaseX = (int)x; r.BaseY = (int)y; }
        return r;
    }
}

/// <summary>
/// One thing for the game to do (Tick): read the window, send, accept the verdict, use the stand-in (Final: the job ended). Gen: the
/// generation of its (kind, base) when it was made — C1 검수 M2: the game checks JudgeFlow.Current(d) right before it changes the
/// record (before the save goes to the worker thread); a generation up since then (a host fix, T2, clear, reload) drops it.
/// </summary>
public sealed class JudgeDo
{
    public JudgeAct Act; public JudgeJob Job; public JudgeSend Send; public object Map; public object Verdict; public bool Final; public string Why = ""; public int Gen;
    // a failed call's or a bad request's reply, the member asked then (shown name) and the runner's code ("nomember": no member on)
    public JudgeReply Reply; public string MemberName = "멤버"; public string Code;
    public bool Partial;   // 3판 2.2-4: an Accept of turn 1 with turn 2 to come (the job stays; not final)
    public static readonly JudgeDo Nothing = new JudgeDo();
}

/// <summary>One per world (설계 6.8: one judgement line; the busy key has no kind).</summary>
public sealed class JudgeFlow
{
    public const long LookMs = 1000;                 // the load look while waiting (4장)
    public const long WaitLogMs = 5 * 60 * 1000L;    // waiting this long: one log line (show: 로드 기다림 n분)
    public const long NotJudgeableMs = 10 * 1000L;   // a read that cannot be judged (CanJudge false): look again after this
    public const long LostMs = 180 * 1000L;          // no reply this long (the mod waits 160 s): a failed call
    public const int HourCalls = 50; public const long HourMs = 60 * 60 * 1000L;   // hourly call cap across all judge kinds
    public static readonly long[] RetryMs = { 60 * 1000L, 5 * 60 * 1000L, 15 * 60 * 1000L, 60 * 60 * 1000L };   // 6.4: 1 · 5 · 15분, then 60분 once
    public const double FewObjects = 0.9;            // 4장 안전판: fewer than 90 % of the map judged before → wait once more
    public const long LoadFullWaitMs = 60 * 1000L;   // 기지범위 v2 (2-2 3, M8): a staged kind waits this long a step for its whole window, then the disk is enough
    public const int DeferMax = 2;                   // … at most twice, then judged with a warning

    public Action<string> Log;
    readonly LoadHold _hold = new LoadHold();        // its own (4장: basestock's table is cleared past 4096 keys)
    /// <summary>
    /// The game's own look at the main base's windows, kept every second whatever is judged (AIBaseArea.Drive: its own LoadHold, the
    /// window rectangle only, a Start-ring key and an Immediate-ring key per step) — (start ring?, base id, x, y, r, now) → that window has
    /// been held for 3 s already: a job waiting for it reads at its next look instead of holding 3 s again. null: none (each job holds its own).
    /// </summary>
    public Func<bool, string, int, int, int, long, bool> PreHeld;
    bool Pre(JudgeJob j, long now) => PreHeld != null && PreHeld(j.Kind.Staged, j.BaseId, j.X, j.Y, j.R, now);
    readonly Dictionary<string, int> _gen = new Dictionary<string, int>(StringComparer.Ordinal);
    readonly Dictionary<string, long> _lastStart = new Dictionary<string, long>(StringComparer.Ordinal), _lastHost = new Dictionary<string, long>(StringComparer.Ordinal);
    readonly Dictionary<string, int> _objects = new Dictionary<string, int>(StringComparer.Ordinal);
    readonly List<JudgeJob> _jobs = new List<JudgeJob>();
    readonly List<long> _calls = new List<long>();
    readonly List<(long at, string kind)> _sends = new List<(long at, string kind)>();   // 3판 2.1: the sends of the hour by kind (HourSends)
    readonly Queue<JudgeDo> _out = new Queue<JudgeDo>();
    JudgeJob _active; JudgeSend _inflight; int _seq, _jobSeq;

    public JudgeJob Active => _active;
    public JudgeSend InFlight => _inflight;
    public IReadOnlyList<JudgeJob> Jobs => _jobs;
    public int CallsInHour(long now) { Prune(now); return _calls.Count; }
    /// <summary>3판 2.1: this kind's sends in the last hour (a retry, an ask again and a turn 2 count each).</summary>
    public int SendsInHour(string kind, long now) { Prune(now); int n = 0; foreach (var s in _sends) if (s.kind == kind) n++; return n; }
    /// <summary>3판 2.1: when this kind may send again under its HourSends (now: not capped).</summary>
    public long SendAllowed(JudgeKind kind, long now)
    {
        if (kind == null || kind.HourSends <= 0) return now;
        Prune(now);
        var mine = _sends.FindAll(s => s.kind == kind.Name);
        return mine.Count < kind.HourSends ? now : mine[mine.Count - kind.HourSends].at + HourMs;
    }
    /// <summary>3판 2.1: the auto gap of this kind and base forgotten (a first design asked again a minute after two unreadable answers).</summary>
    public void ClearGap(JudgeKind kind, string baseId) { if (kind != null) _lastStart.Remove(K(kind.Name, baseId ?? "base")); }
    /// <summary>Time until the hourly cap allows the next non-bypass send (0 when not capped).</summary>
    public long HourWaitMs(long now) { Prune(now); return _calls.Count >= HourCalls ? Math.Max(1, _calls[_calls.Count - HourCalls] + HourMs - now) : 0; }
    static bool Asked(JudgeWhy w) => Host(w) || w == JudgeWhy.Test;
    static int Priority(JudgeJob j) => j == null ? -1 : (j.BypassCap || j.Why == JudgeWhy.Test) ? 2 : Asked(j.Why) ? 1 : 0;

    static string K(string kind, string baseId) => (kind ?? "") + "|" + (baseId ?? "");
    public int Gen(string kind, string baseId) => _gen.TryGetValue(K(kind, baseId), out int g) ? g : 0;
    public static bool Auto(JudgeWhy w) => w == JudgeWhy.First || w == JudgeWhy.Changed;
    public static bool Host(JudgeWhy w) => w == JudgeWhy.Moved || w == JudgeWhy.HostAnswer || w == JudgeWhy.HostAgain;
    static string Tag(JudgeWhy w) => w == JudgeWhy.First ? "T1" : w == JudgeWhy.Moved ? "T2" : w == JudgeWhy.Changed ? "T3" : w == JudgeWhy.HostAnswer ? "T4a" : w == JudgeWhy.HostAgain ? "T4b" : "T4c";
    void Say(string s) => Log?.Invoke("BASEAREA " + s);
    JudgeJob Find(string kind, string baseId) => _jobs.Find(j => j.Kind.Name == kind && j.BaseId == baseId);

    /// <summary>
    /// The judgement of this kind and base now: its number, and after — it was sent and a trigger since asked once more after it (the
    /// next judgement, a higher number, is the one that reads what came since). (-1, false): none.
    /// </summary>
    public (int id, bool after) JobOf(JudgeKind kind, string baseId)
    {
        var j = kind == null ? null : Find(kind.Name, baseId ?? "base");
        return j == null ? (-1, false) : (j.Id, j.State == JudgeState.Sent && j.More);
    }

    /// <summary>
    /// D4 (2026-11-17): whether a host trigger now would only join a judgement of this base already waiting — one not sent yet,
    /// one sent with 'once more' after it already, or one resting that is due now (woken already) — so nothing it starts or brings
    /// forward. Looked at before Trigger (it changes nothing).
    /// </summary>
    public bool Waiting(JudgeKind kind, string baseId, JudgeWhy why, long now)
    {
        if (kind == null) return false;
        var j = Find(kind.Name, baseId ?? "base");
        if (j == null) return false;
        switch (j.State)
        {
            case JudgeState.Queued: case JudgeState.Waiting: case JudgeState.Reading: case JudgeState.Ready: return true;
            case JudgeState.Sent: return j.More;
            case JudgeState.Resting: return j.NotBefore <= Math.Max(now, NextAllowed(kind, baseId ?? "base", why, now));
            default: return false;
        }
    }

    /// <summary>When a trigger of this kind could start a judgement of this base (show: 다음 판단 가능 n분 뒤).</summary>
    public long NextAllowed(JudgeKind kind, string baseId, JudgeWhy why, long now)
    {
        string k = K(kind.Name, baseId);
        if (Auto(why) && _lastStart.TryGetValue(k, out long a) && now - a < kind.AutoGapMs) return a + kind.AutoGapMs;
        if (Host(why) && _lastHost.TryGetValue(k, out long h) && now - h < kind.HostGapMs) return h + kind.HostGapMs;
        return now;
    }

    readonly Dictionary<string, JudgeKind> _kinds = new Dictionary<string, JudgeKind>(StringComparer.Ordinal);
    /// <summary>
    /// C1 검수 L6: a kind is registered once a flow, with every value given (JudgeKind.Check). false (and a log line): a value missing,
    /// or another kind of that name already. The same kind again: true.
    /// </summary>
    public bool Register(JudgeKind kind)
    {
        string bad = kind == null ? "null" : kind.Check();
        if (bad != "") { Say($"kind refused: {kind?.Name ?? "-"} missing {bad}"); return false; }
        if (_kinds.TryGetValue(kind.Name, out var had)) { if (had == kind) return true; Say($"kind refused: {kind.Name} is registered already (another one)"); return false; }
        _kinds[kind.Name] = kind;
        return true;
    }
    public bool Registered(JudgeKind kind) => kind != null && kind.Name != null && _kinds.TryGetValue(kind.Name, out var k) && k == kind;

    /// <summary>
    /// A trigger (3장). T2 drops what this base had (its generation up: the answer on its way comes back late) and starts anew. An
    /// auto trigger within 30 min of the last judgement of this base: T3 is dropped, T1 waits for the end of it (기지설계 review-b8a-fix
    /// 꼭 1: the game looks at T1 once, so a dropped one left the base without a range until the next world entry); a host one (T2 ·
    /// T4 a · b) within 60 s waits for the end of it; T4 c (the test command) waits for neither (the one-at-a-time line and the hourly cap still hold).
    /// A trigger for a job of this (kind, base) already there (C1 검수 M1, HEAD 결정 — one judgement, not two):
    ///   - not read yet (queued, waiting for the load): joined into it — the stronger why, notes, the test command's member, the
    ///     wider r; a test trigger no longer waits for the host gap
    ///   - read but not sent (reading, ready): only what it asks is fixed (notes, the member; a wider r reads again) — the notes go
    ///     into the request when it is sent
    ///   - resting after a failed call: a host / test trigger tries it now (the map read again); an auto one adds nothing
    ///   - sent: 'one more' after it (no queue), keeping the test command's member and the r (C1 검수 L4)
    /// minR: read no narrower (6.9 max(64, r)). member: the test command's member, no passing on. A kind not registered: Refused.
    /// </summary>
    /// ownKind (review-t1low L1): a T2 bumps this kind's generation only, not every kind of the base — the T2 that First makes once the
    /// switch is on again (the base moved while it was off; the other kinds, e.g. base_plan, may already work at the new point).
    public JudgeTrig Trigger(JudgeKind kind, string baseId, int x, int y, JudgeWhy why, long now, int minR = 0, string member = null, bool ownKind = false, bool bypassCap = false, bool reread = false)
    {
        if (!Registered(kind)) { Say($"trigger {Tag(why)} refused: kind {kind?.Name ?? "-"} not registered"); return JudgeTrig.Refused; }
        baseId = baseId ?? "base";
        bool bypass = bypassCap || why == JudgeWhy.Test;
        bool restarted = false;
        if (why == JudgeWhy.Moved) restarted = Bump(ownKind ? kind.Name : null, baseId, "base moved") > 0;
        var old = Find(kind.Name, baseId);
        string head = $"trigger {Tag(why)} {kind.Name} {baseId} ({x},{y})";
        if (old != null)
        {
            bool test = why == JudgeWhy.Test;
            switch (old.State)
            {
                case JudgeState.Queued:
                case JudgeState.Waiting:
                    if (Rank(why) > Rank(old.Why)) old.Why = why;
                    if (bypass) old.BypassCap = true;
                    if (why == JudgeWhy.HostAnswer && old.What == "first") old.What = "notes";
                    if (test) { SetOnly(old, member); old.NotBefore = Math.Min(old.NotBefore, now); }
                    else if (!Auto(why)) { old.NotBefore = Math.Min(old.NotBefore, Math.Max(now, NextAllowed(kind, baseId, why, now))); }
                    if (minR > old.R) old.R = minR;
                    Say($"{head} merged into #{old.Id} ({old.State}: not read yet)");
                    return JudgeTrig.Merged;
                case JudgeState.Reading:
                case JudgeState.Ready:
                    if (bypass) old.BypassCap = true;
                    if (why == JudgeWhy.HostAnswer && old.What == "first") old.What = "notes";
                    if (test) SetOnly(old, member);
                    if (minR > old.R) { old.R = minR; old.Map = null; old.State = JudgeState.Waiting; old.LastLook = -1; old.WaitSince = -1; old.ReadSeq++; }
                    else if (reread)
                    {
                        if (old.Review || old.Asked > 0)
                        {
                            if (!old.More || Rank(why) >= Rank(old.MoreWhy)) { old.MoreWhy = why; old.MoreOnly = test ? member : null; }
                            if (bypass) old.MoreBypassCap = true;
                            old.More = true;
                            old.MoreR = Math.Max(old.MoreR, minR);
                        }
                        else
                        {
                            if (Rank(why) > Rank(old.Why)) old.Why = why;
                            old.Map = null; old.State = JudgeState.Waiting; old.LastLook = -1; old.WaitSince = -1; old.ReadSeq++;
                        }
                    }
                    Say($"{head} merged into #{old.Id} ({old.State}: not sent yet)");
                    return JudgeTrig.Merged;
                case JudgeState.Resting:
                    if (Auto(why)) { Say($"{head} merged into #{old.Id} (resting)"); return JudgeTrig.Merged; }
                    if (bypass) old.BypassCap = true;
                    old.NotBefore = Math.Min(old.NotBefore, test ? now : Math.Max(now, NextAllowed(kind, baseId, why, now))); old.ReadAgain = true;
                    if (why == JudgeWhy.HostAnswer) old.What = "notes";
                    if (test) SetOnly(old, member);
                    if (minR > old.R) old.R = minR;
                    Say($"{head} wakes #{old.Id} (resting)");
                    return JudgeTrig.Merged;
                default:   // Sent
                    if (!old.More || Rank(why) >= Rank(old.MoreWhy)) { old.MoreWhy = why; old.MoreOnly = test ? member : null; }
                    if (bypass) old.MoreBypassCap = true;
                    old.More = true; old.MoreR = Math.Max(old.MoreR, minR);
                    Say($"{head} joined: #{old.Id} was sent, once more after it");
                    return JudgeTrig.Merged;
            }
        }
        long at = why == JudgeWhy.Test ? now : NextAllowed(kind, baseId, why, now);
        if (Auto(why) && at > now && why != JudgeWhy.First) { Say($"rate-limited {Tag(why)} {kind.Name} {baseId} next in {Min(at - now)}"); return JudgeTrig.Limited; }
        var j = new JudgeJob { Id = ++_jobSeq, Kind = kind, BaseId = baseId, X = x, Y = y, Why = why, Gen = Gen(kind.Name, baseId), NotBefore = at, Only = member,
                               R = Math.Max(kind.Radius, minR), What = why == JudgeWhy.HostAnswer ? "notes" : "first", BypassCap = bypass };
        _jobs.Add(j);
        if (!_gen.ContainsKey(K(kind.Name, baseId))) _gen[K(kind.Name, baseId)] = 0;   // known: a later Bump of its base (kind null) finds it, so a result handed out goes stale (검수 M2)
        Say($"{head} #{j.Id} r={j.R}" + (at > now ? $" after {Min(at - now)} ({(Auto(why) ? "auto" : "host")} gap)" : ""));
        return restarted ? JudgeTrig.Restarted : at > now ? JudgeTrig.Later : JudgeTrig.Queued;
    }
    // the test command's member (C1 검수 L4): it replaces what the job had; null: the kind's order again
    static void SetOnly(JudgeJob j, string member) { if (j.Only != member) { j.Only = member; j.Member = 0; } }
    // the stronger why kept: the test's over the host's over the auto (a host one is not dropped by the auto gap)
    static int Rank(JudgeWhy w) => w == JudgeWhy.Test ? 3 : Host(w) ? 2 : 1;
    static string Min(long ms) => ms >= 60000 ? (ms / 60000.0).ToString("0.#", CultureInfo.InvariantCulture) + "분" : (ms / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "초";

    /// <summary>
    /// The generation up (6.2): T2, a host fix of the range ('/ai base 범위 여기 넣기|빼기', '/ai basearea set'), clear, reload, a
    /// world change. kind null: every kind of the base; baseId null: every base. The jobs of it end with nothing handed out (the
    /// answer on its way is waited for and dropped late: cutting it would keep the bridge busy, 6.1), and C1 검수 M2: a result of it
    /// waiting to be handed out (an Accept or a stand-in) is dropped too. Returns the jobs ended.
    /// </summary>
    public int Bump(string kind, string baseId, string why)
    {
        bool Of(string k, string b) => (kind == null || k == kind) && (baseId == null || b == baseId);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var j in _jobs) if (Of(j.Kind.Name, j.BaseId)) keys.Add(K(j.Kind.Name, j.BaseId));
        foreach (var d in _out) if (d.Job != null && Of(d.Job.Kind.Name, d.Job.BaseId)) keys.Add(K(d.Job.Kind.Name, d.Job.BaseId));
        if (kind != null && baseId != null) keys.Add(K(kind, baseId));
        if (_inflight != null && Of(_inflight.Kind, _inflight.BaseId)) keys.Add(K(_inflight.Kind, _inflight.BaseId));
        foreach (var k in new List<string>(_gen.Keys)) { int bar = k.IndexOf('|'); if (Of(k.Substring(0, bar), k.Substring(bar + 1))) keys.Add(k); }
        foreach (var k in keys) _gen[k] = (_gen.TryGetValue(k, out int g) ? g : 0) + 1;
        int ended = 0;
        foreach (var j in new List<JudgeJob>(_jobs))
            if (Of(j.Kind.Name, j.BaseId)) { End(j); ended++; Say($"cancel #{j.Id} {j.Kind.Name} {j.BaseId} ({why})"); }
        if (_out.Count > 0)
        {
            var keep = new List<JudgeDo>();
            foreach (var d in _out)
                if (d.Job != null && Of(d.Job.Kind.Name, d.Job.BaseId)) Say($"result dropped: {d.Act} #{d.Job.Id} {d.Job.Kind.Name} {d.Job.BaseId} ({why})");
                else keep.Add(d);
            _out.Clear(); foreach (var d in keep) _out.Enqueue(d);
        }
        if (keys.Count > 0) Say($"generation up {(kind ?? "*")} {(baseId ?? "*")} ({why})");
        return ended;
    }

    /// <summary>C1 검수 M2: the result d is still of the generation of its (kind, base) — checked right before the record is changed.</summary>
    public bool Current(JudgeDo d) => d != null && d.Job != null && d.Gen == Gen(d.Job.Kind.Name, d.Job.BaseId);

    void End(JudgeJob j)
    {
        j.State = JudgeState.Done;
        _jobs.Remove(j);
        if (_active == j) _active = null;
    }

    // C1 검수 L1: the objects remembered by the base's point too (a moved base is not held against the old point's count)
    // 검수 v2 중요 5: the guard's key holds the window r and the read's tiles not seen too (a staged judgement starts at 20; a read masked
    // more than the one judged before is not the same window) — only like with like is compared
    static string ObjKey(JudgeJob j, int unloaded) => K(j.Kind.Name, j.BaseId) + "|" + j.X.ToString(CultureInfo.InvariantCulture) + "," + j.Y.ToString(CultureInfo.InvariantCulture) + "|" + j.R.ToString(CultureInfo.InvariantCulture) + "|" + unloaded.ToString(CultureInfo.InvariantCulture);

    void Out(JudgeJob j, JudgeDo d) { d.Gen = j.Gen; _out.Enqueue(d); }

    void Finish(JudgeJob j, JudgeDo d, long now)
    {
        End(j);
        if (d != null)
        {
            Out(j, d);
            if (d.Map != null && j.Objects >= 0) _objects[ObjKey(j, j.Unloaded)] = j.Objects;   // the map judged: the next one's guard
        }
        if (!j.More) return;
        // a T1 joined while this one was sent: the judgement that just ended is the T1's — within the auto gap it is dropped as before
        // (T1 waiting for the gap's end is for the game's T1, review-b8a-fix 꼭 1; not a second call after this one)
        if (j.MoreWhy == JudgeWhy.First && NextAllowed(j.Kind, j.BaseId, JudgeWhy.First, now) > now) { Say($"rate-limited T1 {j.Kind.Name} {j.BaseId} (one more): the judgement that just ended stands for it"); return; }
        // 기지범위 v2 (M8): a staged kind starts again from its first step (only the r the trigger asked for is carried)
        Trigger(j.Kind, j.BaseId, j.X, j.Y, j.MoreWhy, now, j.Kind.Staged ? j.MoreR : Math.Max(j.R, j.MoreR), j.MoreWhy == JudgeWhy.Test ? j.MoreOnly : null, bypassCap: j.MoreBypassCap);
    }

    void Prune(long now) { _calls.RemoveAll(t => now - t >= HourMs || t > now); _sends.RemoveAll(t => now - t.at >= HourMs || t.at > now); }

    /// <summary>Every frame: one thing for the game to do (or Nothing). circles: read only when the load is looked at (once a second while waiting).</summary>
    public JudgeDo Tick(long now, Func<IList<LoadCircle>> circles)
    {
        long lost = _inflight?.Job?.Kind?.LostMs > 0 ? _inflight.Job.Kind.LostMs : LostMs;   // 3판 2.1: the kind's own
        if (_inflight != null && now - _inflight.SentAt > lost)
        {
            Say($"lost #{_inflight.Seq}: no reply in {lost / 1000} s");
            Replied(_inflight, new JudgeReply { Http = 0, TimedOut = true, Detail = "no reply" }, now);
        }
        if (_out.Count > 0) return _out.Dequeue();
        if (_active == null) _active = Pick(now);
        var j = _active;
        if (j == null) return JudgeDo.Nothing;
        switch (j.State)
        {
            case JudgeState.Waiting:
            {
                if (now < j.NotBefore || j.LastLook >= 0 && now - j.LastLook < LookMs) return JudgeDo.Nothing;
                j.LastLook = now;
                if (j.WaitSince < 0) j.WaitSince = now;
                var cs = circles?.Invoke();
                int lo = j.R; int x0 = j.X - lo, y0 = j.Y - lo, x1 = j.X + lo, y1 = j.Y + lo;
                string how = "";
                bool inside;
                if (j.Kind.Staged)
                {
                    // 기지범위 v2 (2-2 2 · 3, HEAD 결정): the whole window in the Start circles (their chunks' objects are there); after
                    // LoadFullWaitMs this step, the disk of DiskR round the base in the Immediate circles is enough (the read masks the tiles
                    // past the Start circles '?': AIBaseAreaScan.MaskUnloaded) — never waiting without end for a window no member stands over
                    inside = AILoadArea.RectInOne(cs, x0, y0, x1, y1, LoadRing.Start) || AILoadArea.RectIn(cs, x0, y0, x1, y1, LoadRing.Start);
                    if (!inside && now - j.WaitSince >= LoadFullWaitMs && AILoadArea.DiskAllIn(cs, j.X, j.Y, AIBaseAreaMap.DiskR, LoadRing.Immediate)) { inside = true; how = " (disk: the window not whole after " + Min(LoadFullWaitMs) + ")"; }
                }
                // 4장 비용: the four corners in one circle first (cheap), the union tile by tile only when that fails
                else inside = AILoadArea.RectInOne(cs, x0, y0, x1, y1, LoadRing.Immediate) || AILoadArea.RectIn(cs, x0, y0, x1, y1, LoadRing.Immediate);
                if (!_hold.Note(j.LoadKey, inside, now))
                {
                    if (Pre(j, now)) how = " (the window held already)";
                    else
                    {
                        if (!j.WaitLogged && now - j.WaitSince >= WaitLogMs) { j.WaitLogged = true; Say($"wait load key {j.LoadKey} held=false since {Min(now - j.WaitSince)}" + (j.Kind.Staged ? " disk" : "")); }
                        return JudgeDo.Nothing;
                    }
                }
                Say($"wait load key {j.LoadKey} held after {Min(now - j.WaitSince)}{how}");
                j.State = JudgeState.Reading;
                j.ReadSeq++;
                return new JudgeDo { Act = JudgeAct.Read, Job = j, Gen = j.Gen };   // C1 2차 N1: every JudgeDo carries its generation
            }
            case JudgeState.Ready:
            {
                if (_inflight != null || now < j.NotBefore) return JudgeDo.Nothing;
                Prune(now);
                bool bypass = j.BypassCap || j.Why == JudgeWhy.Test;
                if (!bypass)
                {
                    if (j.Review && (_calls.Count >= HourCalls || SendAllowed(j.Kind, now) > now))
                    {
                        Say($"rate-limited #{j.Id}: turn 2 not sent (calls {_calls.Count}/h, {j.Kind.Name} {SendsInHour(j.Kind.Name, now)}/h) — turn 1 kept");
                        Finish(j, new JudgeDo { Act = JudgeAct.Close, Job = j, Map = j.Map, Final = true, Why = "2턴 보냄 한도" }, now);
                        return _out.Count > 0 ? _out.Dequeue() : JudgeDo.Nothing;
                    }
                    long kindAt = SendAllowed(j.Kind, now);
                    if (kindAt > now)
                    {
                        j.State = JudgeState.Resting; j.NotBefore = kindAt; _active = null;
                        if (!j.HourLogged) { j.HourLogged = true; Say($"rate-limited #{j.Id} {j.Kind.Name} sends {SendsInHour(j.Kind.Name, now)}/{j.Kind.HourSends} an hour — next in {Min(kindAt - now)}"); }
                        return JudgeDo.Nothing;
                    }
                    if (_calls.Count >= HourCalls)
                    {
                        if (_jobs.Exists(o => o != j && (o.State == JudgeState.Queued || o.State == JudgeState.Resting) && now >= o.NotBefore && Priority(o) > Priority(j)))
                        {
                            j.State = JudgeState.Resting; j.NotBefore = Math.Max(j.NotBefore, _calls[_calls.Count - HourCalls] + HourMs); _active = null;
                            Say($"rate-limited #{j.Id}: the slot given to a higher-priority judgement waiting");
                            return JudgeDo.Nothing;
                        }
                        if (!j.HourLogged) { j.HourLogged = true; Say($"rate-limited #{j.Id} calls {_calls.Count}/h next in {Min(_calls[_calls.Count - HourCalls] + HourMs - now)}"); }
                        return JudgeDo.Nothing;
                    }
                }
                j.HourLogged = false;
                if (j.Only == null && AIBaseAreaFlow.WorldMembers != null)
                {
                    // the members on now (one turned off or on while this waited counts); the member asked keeps its turn while still on,
                    // else the next one on not asked in this round
                    ReadLive(j);
                    if (j.Live.Count == 0)
                    {
                        Fail(j, now, "켜진 멤버 없음", null, code: "nomember");
                        return _out.Count > 0 ? _out.Dequeue() : JudgeDo.Nothing;
                    }
                    int at = j.Asking != null ? j.Members.IndexOf(j.Asking) : -1;
                    if (at < 0) at = NextNotAsked(j);
                    if (at < 0)
                    {
                        Fail(j, now, "넘길 켜진 멤버 없음", null);
                        return _out.Count > 0 ? _out.Dequeue() : JudgeDo.Nothing;
                    }
                    j.Member = at; j.Asking = j.Members[at]; j.AskedRound.Add(j.Asking);
                }
                var s = new JudgeSend
                {
                    Seq = ++_seq, Job = j, Kind = j.Kind.Name, BaseId = j.BaseId, X = j.X, Y = j.Y, Gen = j.Gen, MapHash = j.MapHash, PromptRev = j.Kind.PromptRev,
                    Member = j.Members[Math.Min(j.Member, j.Members.Count - 1)], What = j.What, Retry = j.Retry, R = j.R, Map = j.Map, SentAt = now,
                };
                _inflight = s; _calls.Add(now); _sends.Add((now, j.Kind.Name)); j.State = JudgeState.Sent;
                Say($"send #{s.Seq} member={s.Member} hash={s.MapHash} rev={s.PromptRev} kind={s.What} {s.Kind} {s.BaseId} r={s.R}");
                return new JudgeDo { Act = JudgeAct.Send, Job = j, Send = s, Map = j.Map, Gen = j.Gen };
            }
        }
        return JudgeDo.Nothing;
    }

    // the next job to run: a queued one or one resting whose time came, by the kind's order, then the oldest (6.8: base_area >
    // base_plan > farm_plan)
    JudgeJob Pick(long now)
    {
        JudgeJob best = null;
        foreach (var j in _jobs)
        {
            if (!(j.State == JudgeState.Queued || j.State == JudgeState.Resting) || now < j.NotBefore) continue;
            if (best == null || Priority(j) > Priority(best) || Priority(j) == Priority(best) && (j.Kind.Order < best.Kind.Order || j.Kind.Order == best.Kind.Order && j.Id < best.Id)) best = j;

        }
        if (best == null) return null;
        if (best.State == JudgeState.Queued)
        {
            string k = K(best.Kind.Name, best.BaseId);
            _lastStart[k] = now;
            if (Host(best.Why)) _lastHost[k] = now;
            best.State = JudgeState.Waiting; best.WaitSince = -1; best.LastLook = -1;
        }
        else if ((best.ReadAgain || best.Map == null) && !best.Review) { best.State = JudgeState.Waiting; best.WaitSince = -1; best.LastLook = -1; best.Defers = 0; }
        else best.State = JudgeState.Ready;
        return best;
    }

    public const long UnreadMs = 5 * 1000L, UnreadLongMs = 30 * 1000L;   // C5 검수 H1: a read that did not start / stopped — the next look this later
    /// <summary>
    /// C5 검수 H1 (HEAD 결정): the read handed out could not start or stopped (no member in the world, a dump going on, the tile
    /// table differs, the world changed): back to waiting with the next look waitMs later (UnreadMs; a lasting why UnreadLongMs) —
    /// not at once (that would hand the read out again the same frame). The log line only when the why changes.
    /// </summary>
    public void Unread(JudgeJob j, long now, string why, long waitMs = UnreadMs, int readSeq = 0)
    {
        if (j == null || j != _active || j.State != JudgeState.Reading) return;
        if (readSeq > 0 && readSeq != j.ReadSeq) return;
        j.State = JudgeState.Waiting; j.LastLook = now; j.NotBefore = now + Math.Max(0, waitMs);
        if (j.UnreadWhy != why) { j.UnreadWhy = why; Say($"read #{j.Id} not read: {why} — looking again in {Min(waitMs)}"); }
    }

    /// <summary>
    /// A read handed back (4장): dropped when the window is no longer held (everyone went away while it was read), back to waiting
    /// when it cannot be judged (CanJudge) or the base clue reaches the window's edge (NeedsWider: once more at the wider r), or —
    /// the object-count guard — when it holds fewer than 90 % of the objects of the map judged before at this r (at most twice; then
    /// judged with a warning).
    /// </summary>
    public void MapRead(JudgeJob j, JudgeMap m, long now, int readSeq = 0)
    {
        if (j == null || j != _active || j.State != JudgeState.Reading || (readSeq > 0 && readSeq != j.ReadSeq))
        {
            // C1 2차 N4: a job still there (a wider r joined in while it was read) reads again — not gone
            bool alive = j != null && j.State != JudgeState.Done && _jobs.Contains(j);
            Say(!alive ? $"read dropped #{j?.Id}: the job is gone"
                : readSeq > 0 && readSeq != j.ReadSeq ? $"read dropped #{j.Id}: stale read #{readSeq} (now #{j.ReadSeq})"
                : j.State == JudgeState.Waiting ? $"read dropped #{j.Id}: 작업이 남아 다시 읽는 중 (r={j.R})"
                : $"read dropped #{j.Id}: not reading ({j.State})");
            return;
        }
        j.State = JudgeState.Waiting; j.LastLook = -1;
        if (m == null) { Say($"read #{j.Id} none"); return; }
        // 기지범위 v2: a staged kind's read masks what is not loaded (the Start circles at its end) — no hold at the end asked
        if (!j.Kind.Staged && !_hold.Held(j.LoadKey, now) && !Pre(j, now)) { Say($"read dropped #{j.Id}: window {j.LoadKey} not held at the end"); return; }
        if (!m.CanJudge)
        {
            // C1 검수 L3 (HEAD 결정): the first time 10 s (and a fresh 3 s hold); in a row after it the retry steps 1 · 5 · 15 · 60 min
            // (60 min on), resting — the line is let go for the other kinds; never given up (no call is made, a read costs ~11 ms)
            j.NoJudge++; j.NoJudgeWhy = m.Why ?? "";
            if (j.NoJudge == 1) { j.NotBefore = now + NotJudgeableMs; Say($"read #{j.Id} cannot judge: {m.Why} — waiting {Min(NotJudgeableMs)}"); return; }
            long wait = RetryMs[Math.Min(j.NoJudge - 2, RetryMs.Length - 1)];
            j.NotBefore = now + wait; j.State = JudgeState.Resting; j.ReadAgain = true;
            if (_active == j) _active = null;
            Say($"read #{j.Id} cannot judge {j.NoJudge} times: {m.Why} — resting {Min(wait)}");
            return;
        }
        j.NoJudge = 0; j.NoJudgeWhy = "";
        // 기지범위 v2 (2-1, M8): the next step (a staged kind: 20 → 40 → 64 → 96 → 128), the load waited for again from now
        int nextR = j.Kind.NextR(j.R);
        if (m.NeedsWider && nextR > 0) { j.R = nextR; j.WaitSince = -1; j.WaitLogged = false; Say($"read #{j.Id} needs_wider → r={j.R}"); return; }
        int prev = m.PrevObjects >= 0 ? m.PrevObjects : _objects.TryGetValue(ObjKey(j, m.Unloaded), out int p) ? p : -1;
        if (prev > 0 && m.Objects < prev * FewObjects)
        {
            int pct = (int)Math.Round(100.0 * (prev - m.Objects) / prev);
            if (j.Defers < DeferMax)
            {
                j.Defers++;
                _hold.Note(j.LoadKey, false, now);   // a fresh 3 s hold before it is read again
                Say($"deferred #{j.Id} objects {m.Objects}<{prev}×0.9 ({j.Defers}/{DeferMax})");
                return;
            }
            string w = $"물체 수가 앞 판단보다 {pct}% 적음({m.Objects}/{prev})";
            if (!j.Warnings.Contains(w)) j.Warnings.Add(w);
            Say($"read #{j.Id} {w} — judged anyway");
        }
        Say($"read #{j.Id} r={j.R} objects={m.Objects}" + (prev >= 0 ? $" (앞 판단 {prev})" : ""));
        if (m.Hash != j.MapHash) { j.Asked = 0; j.Retry = ""; }
        j.Map = m.Payload; j.MapHash = m.Hash ?? ""; j.Objects = m.Objects; j.Unloaded = m.Unloaded; j.ReadAgain = false; j.Defers = 0; j.UnreadWhy = null;
        if (m.Local?.Next == JudgeNext.Accept && j.Only == null)
        {
            Finish(j, new JudgeDo { Act = JudgeAct.Accept, Job = j, Map = j.Map, Verdict = m.Local.Verdict, Final = true, Why = m.Local.Why }, now);
            return;
        }
        j.State = JudgeState.Ready;
    }

    /// <summary>
    /// Whether a reply is to the request on its way now (6.2): the generation of its (kind, base) unchanged, and for an answer (200)
    /// the kind, base x · y, map_hash and prompt_rev it gives back the ones sent. "": not late; else why.
    /// </summary>
    public static string Late(JudgeSend s, JudgeReply r, int genNow)
    {
        if (s.Gen != genNow) return $"세대 {s.Gen}≠{genNow}";
        if (r == null || r.Http != 200) return "";
        if (r.Kind != s.Kind) return $"kind {r.Kind ?? "-"}≠{s.Kind}";
        if (!r.HasBase || r.BaseX != s.X || r.BaseY != s.Y) return r.HasBase ? $"기지 ({r.BaseX},{r.BaseY})≠({s.X},{s.Y})" : "기지 없음";
        if (r.MapHash != s.MapHash) return $"해시 {r.MapHash ?? "-"}≠{s.MapHash}";
        if (r.PromptRev != s.PromptRev) return $"rev {(r.PromptRev == int.MinValue ? "-" : r.PromptRev.ToString(CultureInfo.InvariantCulture))}≠{s.PromptRev}";
        return "";
    }

    /// <summary>6.3: what a reply is (S3 contract: impl-s3.md 2장; the error envelopes of protocol.mjs).</summary>
    public static JudgeReplyKind Classify(JudgeReply r)
    {
        if (r == null || r.TimedOut || r.Http == 0) return JudgeReplyKind.CallFailed;   // no bridge, the mod's 160 s ran out
        string e = r.Error ?? "";
        if (r.Http == 400) return e == "unknown member" ? JudgeReplyKind.PassOn : JudgeReplyKind.BadRequest;   // 검수 M8: the two 400s
        if (r.Http == 429) return JudgeReplyKind.PassOn;                                                      // limit
        // C1 검수 L5 (HEAD 결정): the bridge's 503 spawn is preflight's 'CLI not found' (judge.mjs !m.found, protocol.mjs errSpawn) —
        // this member cannot, the next one (a kind with no passing on: a failed call). The plan cut that kills the CLI is 200 + spawn /
        // interrupted (below). 설계 6.3 had it the other way round.
        if (r.Http == 503) return e == "login" || e == "auth" || e == "spawn" ? JudgeReplyKind.PassOn : JudgeReplyKind.CallFailed;
        if (r.Http != 200) return JudgeReplyKind.CallFailed;                                                  // 409 busy, 404, 500 bridge
        if (e == "" || e == "parse") return JudgeReplyKind.Answer;                                            // the raw read by C# (the bridge's parse is advice)
        if (e == "too_long") return JudgeReplyKind.BadAnswer;
        if (e == "limit" || e == "login" || e == "auth") return JudgeReplyKind.PassOn;                        // the CLI said it (cliErr): this member cannot now
        return JudgeReplyKind.CallFailed;                                                                     // timeout · spawn · interrupted: text kept or not
    }

    /// <summary>The bridge answered the request s (or it failed: Http 0). A stale s (not the one on its way) is ignored.</summary>
    public void Replied(JudgeSend s, JudgeReply r, long now)
    {
        if (s == null || s != _inflight) { Say($"reply #{s?.Seq} ignored: not the request on its way"); return; }
        _inflight = null;
        var j = s.Job;
        string late = Late(s, r, Gen(s.Kind, s.BaseId));
        bool mine = j != null && j == _active && j.State == JudgeState.Sent;
        string head = $"reply #{s.Seq} ms={now - s.SentAt} http={r?.Http ?? 0} error={(string.IsNullOrEmpty(r?.Error) ? "-" : r.Error)}";
        if (late != "" || !mine)
        {
            Say($"{head} next=Late"); Say($"late #{s.Seq} ({(late != "" ? late : "the job is gone")})");
            // the generation is the same but what came back is not what was sent (a bridge fault): a failed call, not a stuck job
            if (mine) Fail(j, now, "late: " + late, r);
            return;
        }
        var kind = Classify(r);
        switch (kind)
        {
            case JudgeReplyKind.CallFailed: Say($"{head} next=CallFailed"); Fail(j, now, Why(r), r); return;
            case JudgeReplyKind.PassOn:
                if (j.Kind.PassOn && j.Only == null && AIBaseAreaFlow.WorldMembers != null)
                {
                    ReadLive(j);
                    int next = NextNotAsked(j);
                    if (next >= 0)
                    {
                        j.Asking = null; j.State = JudgeState.Ready;
                        Say($"{head} next=PassOn → member={j.Members[next]}");
                        return;
                    }
                }
                else if (j.Kind.PassOn && j.Only == null && j.Member + 1 < j.Members.Count)
                {
                    j.Member++; j.State = JudgeState.Ready;
                    Say($"{head} next=PassOn → member={j.Members[j.Member]}");
                    return;
                }
                Say($"{head} next=CallFailed ({(j.Kind.PassOn && j.Only == null ? "no member left" : "no passing on")})"); Fail(j, now, Why(r), r); return;
            case JudgeReplyKind.BadRequest:
                Say($"{head} next=Fallback"); Say($"bad-request #{s.Seq} {r.Detail} (다시 안 부름)");
                Finish(j, new JudgeDo { Act = j.Review ? JudgeAct.Close : JudgeAct.StandIn, Job = j, Map = j.Map, Final = true, Why = "요청 꼴이 틀림(bad request: " + r.Detail + ")",
                                        Reply = r, MemberName = j.MemberName(j.Members.Count > 0 ? j.Members[j.Member] : "") }, now);
                return;
        }
        j.Fails = 0;
        var read = j.Kind.Read?.Invoke(new JudgeAnswer { Job = j, Map = j.Map, Raw = kind == JudgeReplyKind.Answer ? r.Raw ?? "" : "", Failed = kind == JudgeReplyKind.BadAnswer,
                                                           Asked = ++j.Asked, WiderTried = j.R >= j.Kind.MaxR })   // 기지범위 v2 (M6): 'the last window read' only
                   ?? new JudgeRead { Next = JudgeNext.Fallback, Why = "답 읽는 함수 없음" };
        Say($"{head} next={read.Next}");
        switch (read.Next)
        {
            case JudgeNext.AskAgain: j.Retry = read.Retry ?? ""; j.What = "retry"; j.State = JudgeState.Ready; return;
            case JudgeNext.AcceptThenAsk:
                // 3판 2.2-4 (N1): no Finish (End would drop the job) — the part handed out, the job kept active and sent again as turn 2
                // (the ask-again way: Ready, the same map; no other judgement comes between)
                Out(j, new JudgeDo { Act = JudgeAct.Accept, Job = j, Map = j.Map, Verdict = read.Verdict, Final = false, Partial = true, Why = read.Why ?? "" });
                j.Retry = read.Retry ?? ""; j.What = "review"; j.Review = true; j.State = JudgeState.Ready;
                return;
            case JudgeNext.Close:
                Finish(j, new JudgeDo { Act = JudgeAct.Close, Job = j, Map = j.Map, Verdict = read.Verdict, Final = true, Why = read.Why ?? "" }, now);
                return;
            case JudgeNext.AskWider:
                // 기지범위 v2 (M6): the next step (a staged kind asks again at every step up to MaxR; the others once, at WideRadius)
                { int nr = j.Kind.NextR(j.R); j.R = nr > 0 ? nr : j.Kind.MaxR; }
                j.WiderTried = j.R >= j.Kind.MaxR; j.Asked = 0; j.Retry = ""; j.What = "wider"; j.Map = null; j.MapHash = "";
                j.State = JudgeState.Waiting; j.WaitSince = -1; j.LastLook = -1; j.Defers = 0;
                return;
            case JudgeNext.Accept:
                Finish(j, new JudgeDo { Act = JudgeAct.Accept, Job = j, Map = j.Map, Verdict = read.Verdict, Final = true, Why = read.Why ?? "" }, now);
                return;
            default:
                Say($"fallback #{j.Id} why={read.Why}");
                Finish(j, new JudgeDo { Act = JudgeAct.StandIn, Job = j, Map = j.Map, Verdict = read.Verdict, Final = true, Why = read.Why ?? "" }, now);
                return;
        }
    }
    // the world's members on, for this round of members (no supply wired: the kind's members, nothing read)
    static void ReadLive(JudgeJob j)
    {
        var supply = AIBaseAreaFlow.WorldMembers;
        if (supply != null) j.Live = new List<(string, string)>(supply() ?? new List<(string, string)>());
    }
    // the first member on not asked in this round; -1 none
    static int NextNotAsked(JudgeJob j)
    {
        var m = j.Members;
        for (int i = 0; i < m.Count; i++) if (!j.AskedRound.Contains(m[i])) return i;
        return -1;
    }
    static string Why(JudgeReply r) => r == null ? "no reply" : r.TimedOut ? "시간 지남" : r.Http == 0 ? "브리지 연결 안 됨" : $"http {r.Http} {r.Error}" + (r.RetryAfterS > 0 ? $" retry_after={r.RetryAfterS}" : "") + (string.IsNullOrEmpty(r.Detail) ? "" : ": " + r.Detail);

    // 6.4: a failed call — the stand-in handed out once (the range used meanwhile), then tried again at 1 · 5 · 15 · 60 min with the
    // first member again (the world's members on read again); the 15 and 60 min tries read the map again; after them it rests until
    // the next trigger. reply: the reply that failed (null: none came); code "nomember": no member on — not sent, the members not read
    // again here (the next send reads them)
    void Fail(JudgeJob j, long now, string why, JudgeReply reply, string code = null)
    {
        // 3판 2.2-6: turn 2 failed — the judgement ends with turn 1 (no stand-in, no retry)
        if (j.Review) { Say($"turn 2 #{j.Id} failed ({why}) — turn 1 kept"); Finish(j, new JudgeDo { Act = JudgeAct.Close, Job = j, Map = j.Map, Final = true, Why = "2턴 호출 실패: " + why }, now); return; }
        j.Fails++;
        // 3판 2.4-6: a kind retried for ever hands out each failure (its why told at once); else the first only (the stand-in meanwhile)
        if ((!j.StoodIn || j.Kind.RetryForever) && j.Map != null)
        {
            j.StoodIn = true;
            string asked = j.Members.Count > 0 ? j.Members[Math.Min(j.Member, j.Members.Count - 1)] : "";
            Out(j, new JudgeDo { Act = JudgeAct.StandIn, Job = j, Map = j.Map, Final = false, Why = "판단 호출 실패: " + why, Reply = reply, Code = code, MemberName = j.MemberName(asked) });
        }
        var steps = j.Kind.RetryMs ?? RetryMs;
        int i = j.Fails - 1;
        if (j.Kind.RetryForever && i >= steps.Length) i = steps.Length - 1;
        if (i >= steps.Length)
        {
            Say($"gave up #{j.Id} after {j.Fails} failed calls — until the next trigger");
            Finish(j, null, now);
            return;
        }
        j.NotBefore = now + steps[i]; j.State = JudgeState.Resting; j.Member = 0; j.Asking = null; j.AskedRound.Clear(); j.ReadAgain = j.Fails >= 3;
        if (code != "nomember") ReadLive(j);
        if (_active == j) _active = null;
        Say($"retry #{j.Id} at +{Min(steps[i])} ({why})" + (j.ReadAgain ? " — the map read again" : ""));
    }
}

/// <summary>The base_area pieces of the runner (설계 3 · 4 · 6.3 · 6.4).</summary>
public static class AIBaseAreaFlow
{
    // 기지범위 S4 기본 켬 (사용자 결정 2026-11-15): the base area (judging, saving, asking the host, the 10-minute watch, the report's
    // area fields, '/ai base 범위') is on unless AIPlayers\basearea.off is there — that file is the one switch. The old switch file
    // basearea.on (on only with it, before 2026-11-15) is not looked at: left behind it does nothing (on, as with no file). This
    // rule takes a look that throws as off, but the game's look never throws: AIFileFlags.Exists (the file poll thread's snapshot;
    // AIFileWatch.Look catches every error) tells a look that fails as 'no file', so in the game a failed look is on (검수 L1,
    // review-s4-defaulton.md). The game's one reader is AIBaseArea.On. C8's switch (InBase) is a file of its own, ShareOffFile.
    public const string OffFile = "basearea.off";
    /// <summary>The world's members on now (id, shown name) in the members' table order — the game registers it; null (tests): the
    /// judge kinds' own members.</summary>
    public static Func<IList<(string Id, string Name)>> WorldMembers;
    sealed class PathCache { public readonly string Dir, Path; public PathCache(string d, string p) { Dir = d; Path = p; } }
    static PathCache _offCache, _shareOffCache;
    static string CachedPath(ref PathCache slot, string aiPlayersDir, string file)
    {
        var c = System.Threading.Volatile.Read(ref slot);
        if (c != null && string.Equals(c.Dir, aiPlayersDir, StringComparison.Ordinal)) return c.Path;
        string p = Path.Combine(aiPlayersDir, file);
        if (aiPlayersDir != null) System.Threading.Volatile.Write(ref slot, new PathCache(aiPlayersDir, p));
        return p;
    }
    public static string OffPath(string aiPlayersDir) => CachedPath(ref _offCache, aiPlayersDir, OffFile);
    /// <summary>The base area switch: true (on) unless the off file is there; false when the look throws (the game's look does not
    /// throw: a look that fails there reads as no file — on).</summary>
    public static bool SwitchOn(string aiPlayersDir, Func<string, bool> exists)
    {
        try { return !exists(OffPath(aiPlayersDir)); } catch { return false; }
    }
    // 기지범위 C8 (사용자 확인 "기본 켬으로", 2026-11-15): the shared side's base judgement (AIShareBases.InBase) on the range — on unless
    // AIPlayers/basearea-share.off is there; on with basearea.off too (then the record is read for it alone, AIBaseArea.ShareRead).
    // 기지범위-판정-통일 (2026-11-26, HEAD 결정): with the file there the shared judgement and the base design's InMain both take the radius 20
    // (an emergency off — every 'inside the base' test goes through it); the design's slot placing and the widen's Breach keep the range.
    public const string ShareOffFile = "basearea-share.off";
    public static string ShareOffPath(string aiPlayersDir) => CachedPath(ref _shareOffCache, aiPlayersDir, ShareOffFile);
    /// <summary>C8's switch: true unless basearea-share.off is there; false when the look throws (as SwitchOn).</summary>
    public static bool ShareSwitchOn(string aiPlayersDir, Func<string, bool> exists)
    {
        try { return !exists(ShareOffPath(aiPlayersDir)); } catch { return false; }
    }

    /// <summary>The base_area kind: the world's members on (WorldMembers; with none wired the members below, in the table order), passing
    /// on, rev 5, its answers read by Check · Decide (S1); 기지범위 v2: the window from 20 to 128 by steps (AIBaseAreaMap.AreaSteps).</summary>
    public static JudgeKind BaseArea() => new JudgeKind
    {
        Name = "base_area", LoadTag = "basearea", Order = 0, Members = new[] { "claude", "gpt", "gemini", "grok" }, PassOn = true,
        PromptRev = AIBaseAreaMap.PromptRev, AutoGapMs = 30 * 60 * 1000L, HostGapMs = 60 * 1000L,
        Radius = AIBaseAreaMap.AreaSteps[0], WideRadius = AIBaseAreaMap.AreaMaxR, Steps = AIBaseAreaMap.AreaSteps, Read = Read,
    };

    // Decide only for an answer that came back (S1 검수 낮음 4); too_long is a bad answer with no text (Failed)
    static JudgeRead Read(JudgeAnswer a)
    {
        var m = a.Map as AreaMap;
        var v = a.Failed ? new AreaVerdict { Error = "답이 너무 김" } : AIBaseAreaRules.Check(m, a.Raw);
        var n = AIBaseAreaRules.Decide(v, a.Asked, a.WiderTried);
        return new JudgeRead
        {
            Next = n == AIBaseAreaRules.Next.Accept ? JudgeNext.Accept : n == AIBaseAreaRules.Next.AskAgain ? JudgeNext.AskAgain : n == AIBaseAreaRules.Next.AskWider ? JudgeNext.AskWider : JudgeNext.Fallback,
            Verdict = v, Retry = n == AIBaseAreaRules.Next.AskAgain ? AIBaseAreaRules.RetryNote(v) : "",
            Why = n == AIBaseAreaRules.Next.Fallback ? $"나쁜 답 {a.Asked}번: {v.Error}" : v.Why ?? "",
        };
    }

    /// <summary>
    /// A read window as the runner takes it: the map (built off the game thread in C4), its hash, the objects, CanJudge, NeedsWider.
    /// local (the game decides it on the game thread: an automatic judgement — T1 · T2 · T3 —, no test command, no host note): with no
    /// trace linked to the base point the code decides at once (JudgeMap.Local), no call made — the base point's zone of the enclosure
    /// (the core room) when it is WideTiles at most, else an empty verdict (the disk of 20: no zone there, or it is too big).
    /// </summary>
    public static JudgeMap MapOf(AreaInput a, AreaMap m, int prevObjects = -1, bool local = false)
    {
        var j = new JudgeMap { Payload = m, PrevObjects = prevObjects };
        if (a == null) { j.CanJudge = false; j.Why = "지도 없음"; return j; }
        j.Hash = AIBaseAreaMap.MapHash(a); j.Objects = a.objects.Count; j.Unloaded = a.unloaded;
        j.CanJudge = AIBaseAreaMap.CanJudge(a, out string why) && m != null; j.Why = m == null && why == "" ? "구역 없음" : why;
        j.NeedsWider = m != null && AIBaseAreaMap.NeedsWider(m, out _, AIBaseAreaMap.AreaMaxR);   // 기지범위 v2: up to 128
        if (local && m?.Encl != null && m.Encl.NoTrace && j.CanJudge)
        {
            var core = m.Base;
            bool room = core != null && core.OwnArea <= AIBaseAreaMap.WideTiles;
            var v = new AreaVerdict { Ok = true, Local = true, Empty = !room, Why = room ? LocalWhy : LocalDiskWhy };
            if (room) v.Base.Add(core.id);
            v.Warnings.AddRange(m.Warnings);
            j.Local = new JudgeRead { Next = JudgeNext.Accept, Verdict = v, Why = v.Why };
        }
        return j;
    }
    public const string LocalWhy = "흔적 없음 — 코어 방", LocalDiskWhy = "흔적 없음 — 기지점 방이 없거나 넓어 둘레 20칸";
    /// <summary>The judgement's why that lets the code decide with no trace (MapOf local): T1 · T2 · T3, not a host's nor a test's.</summary>
    public static bool LocalWhyOk(JudgeWhy w) => w == JudgeWhy.First || w == JudgeWhy.Moved || w == JudgeWhy.Changed;

    /// <summary>
    /// 4장 (검수 M2): the LoadHold key of a window — the base's id, x · y (a moved base does not carry the old window's hold on) and r
    /// (r=64 and r=96 are two keys).
    /// </summary>
    public static string LoadKey(string tag, string baseId, int x, int y, int r)
        => (tag ?? "basearea") + ":" + (baseId ?? "base") + ":" + x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture) + ":r" + r.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// T1 (3장, 검수 M4): why entering the world judges this base — no record, its base point is not the base's now, or it is a
    /// stand-in (source fallback: 'for a while' only). null: an llm / host record of this point (not judged at every entry).
    /// </summary>
    public static string FirstWhy(AreaRecord rec, int x, int y)
    {
        if (rec == null) return "기록 없음";
        if (rec.X != x || rec.Y != y) return $"기록의 기지 지점 ({rec.X},{rec.Y})이 지금 ({x},{y})와 다름";
        if (rec.Source == "fallback") return "임시 범위(fallback)";
        // 기지범위 v2 (M1): the judge's record of an older prompt (rev 4 put the base point's zone in whatever the answer) — judged once more
        if (rec.Source == "llm" && rec.PromptRev < AIBaseAreaMap.PromptRev) return $"옛 판단 문구(rev {rec.PromptRev})";
        if (CoreDropped(rec)) return CoreDroppedWhy;
        return null;
    }

    public const string CoreDroppedWhy = "기지점 방을 뺀 옛 기록";
    /// <summary>
    /// A judge's record whose host drop pins hold its base point (a record with the core room dropped), not judged again for it yet
    /// (core_redo). Judged once on entering (FirstWhy), quietly, the stop or not.
    /// </summary>
    public static bool CoreDropped(AreaRecord rec) =>
        rec != null && rec.Source == "llm" && !rec.CoreRedone && AIBaseAreaRecheck.BaseDropped(rec);

    /// <summary>
    /// 기지설계 review-b8a-fix 꼭 1: how a T1 that FirstWhy wants is judged — a record of another base point (the base moved while the
    /// switch was off, or before the world was entered) as T2 (Moved: the host gap, the old point's questions closed, as a move with the
    /// switch on); no record or a stand-in of this point as T1 (First: the auto gap, waiting for its end).
    /// </summary>
    public static JudgeWhy FirstAs(AreaRecord rec, int x, int y) => rec != null && (rec.X != x || rec.Y != y) ? JudgeWhy.Moved : JudgeWhy.First;

    public enum StandInUse { Keep, Save, None }
    /// <summary>
    /// 6.4: the range used while the judge cannot answer (a failed call, two bad answers, a bad request). 기지범위 v2 (M7, D6): the record
    /// of this base point there is kept whatever its source (an old stand-in too) — Keep; else an empty stand-in record is saved (Save:
    /// source fallback, no zone — the disk of 20 round the base point, which the base design starts in too); the base point's zone is no
    /// stand-in any more (사용자 결정 2026-11-26). No map: nothing (None).
    /// </summary>
    public static StandInUse StandIn(AreaRecord prev, AreaMap m, out AreaRange range, out string why)
    {
        range = null; why = "";
        int bx = m?.Input?.baseX ?? int.MinValue, by = m?.Input?.baseY ?? int.MinValue;
        if (prev != null && (m == null || prev.X == bx && prev.Y == by)) { why = $"앞 범위 그대로({prev.Source})"; return StandInUse.Keep; }
        if (m == null) { why = "지도 없음 — 범위 없음"; return StandInUse.None; }
        // map version 3 (재검수 N3, 사용자 결정 2026-11-29): the core room (the base point's zone of the enclosure), else the disk of 20
        range = AIBaseAreaRules.CoreRoom(m, "fallback");
        if (range != null) { why = $"앞 기록 없음 — 기지점이 있는 방 {range.Inside.Count}칸(임시 기록)"; range.Why = why; return StandInUse.Save; }
        why = $"앞 기록 없음 — 기준점 둘레 {AIBaseAreaMap.DiskR}칸(빈 임시 기록)";
        range = AIBaseAreaRules.Disk(bx, by, AIBaseAreaMap.DiskR, "fallback", m.Input.At);
        range.Why = why;
        return StandInUse.Save;
    }

    /// <summary>6.1: the POST /v1/judge body of a request (S3 contract): map_text = the prompt (+ "\n" + the retry note).</summary>
    public static string Body(JudgeSend s, string world, string mapText, IList<string> hostNotes)
    {
        string text = mapText ?? "";
        if (!string.IsNullOrEmpty(s.Retry)) text += "\n" + s.Retry;
        var b = new StringBuilder();
        b.Append("{\"member\":").Append(ExpJson.S(s.Member)).Append(",\"world\":").Append(ExpJson.S(world ?? "")).Append(",\"kind\":").Append(ExpJson.S(s.Kind))
         .Append(",\"base\":{\"id\":").Append(ExpJson.S(s.BaseId)).Append(",\"x\":").Append(s.X.ToString(CultureInfo.InvariantCulture)).Append(",\"y\":").Append(s.Y.ToString(CultureInfo.InvariantCulture)).Append('}')
         .Append(",\"map_text\":").Append(ExpJson.S(text)).Append(",\"map_hash\":").Append(ExpJson.S(s.MapHash))
         .Append(",\"prompt_rev\":").Append(s.PromptRev.ToString(CultureInfo.InvariantCulture)).Append(",\"images\":[]")
         .Append(",\"host_notes\":").Append(ExpJson.Arr(hostNotes)).Append('}');
        return b.ToString();
    }
}
