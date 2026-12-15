// AIUnusedAsk — 안 쓰는 물건 정리 X6 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 4-2 · 4-3 · 2-7; 묶음 ②): what a report asked of gear and how its
// answer "gear" is taken — Unity-free (core-tests UNUSED-X6). The game side: AIPlanner.Unused.cs (tidy_ask.gear, the answer's end).
//   AIUnusedAsked   the member's u numbers of the report that carried gear lines (W: UnusedAsked, captured only while chest sorting is active), the
//                   lines' 30-minute signature (put back with a dropped answer), the answer's gear held until the answer's end
//   AIUnusedAsk     the answer's value form (bridge and mod alike: protocol.mjs gear), Take (this report's numbers only, the piece still the
//                   same — slot · item · variation and durability not above the shown one —, a guarded or plan piece keep only; the best piece
//                   is never refused, Q3 (a); a chest piece's share is read as keep), the event words
//   UnusedAskLease  결정 Q6 (a): one asking member per base for the chest pieces — the first member whose report may carry tidy_ask, 15
//                   minutes, renewed at each of its reports there, released when it leaves or after 15 minutes with no report
using System;
using System.Collections.Generic;


public sealed class AskedPiece
{
    public string Key = "", Item = "", Kind = "", Owner = "", Chest = "";
    public int Variation, Slot, Dur, Max;
    public bool AtChest;
    public GearPlanUse PlanUse = GearPlanUse.None;
    public static AskedPiece Of(GearPiece p) => new AskedPiece { Key = p.Key, Item = p.Item, Kind = p.Kind, Owner = p.Owner, Chest = p.Chest, Variation = p.Variation, Slot = p.Slot, Dur = p.Amount, Max = p.Max, AtChest = p.At == GearAt.Chest, PlanUse = p.PlanUse };
}

public sealed class AIUnusedAsked
{
    public int Report = -1;
    public readonly SortedDictionary<string, AskedPiece> Shown = new SortedDictionary<string, AskedPiece>(StringComparer.Ordinal);   // "u1" → the piece
    public string Sig = ""; public float SigAt = -1e9f;
    string _pSig = ""; float _pSigAt = -1e9f;
    // the answer's gear, held from Apply to the answer's end (taken there, or put back with the lines)
    public Dictionary<string, string> Pending; public List<string> PendingBad; public bool PendingTalkOnly; public int PendingReport = -1;

    // 4-2 조건 4: not the same lines within 30 minutes (the signature is made of the pieces and their durability words, AIUnusedGear)
    public bool Shows(string sig, float now) => sig != Sig || now - SigAt >= AIBagTidy.SigSeconds;
    public void Asked(int report, GearLines gl, float now)
    {
        _pSig = Sig; _pSigAt = SigAt;
        Report = report; Shown.Clear();
        if (gl == null) return;
        for (int i = 0; i < gl.Asked.Count; i++) Shown["u" + (i + 1)] = AskedPiece.Of(gl.Asked[i]);
        Sig = gl.Sig; SigAt = now;
    }
    // the answer was taken: the numbers are this report's only (the next report numbers anew)
    public void Taken() { Report = -1; Shown.Clear(); }
    // 4-3 버린 답: the lines and their signature put back — the next (가)·(나) report or the very next retry carries them again
    public void Dropped() { Sig = _pSig; SigAt = _pSigAt; Report = -1; Shown.Clear(); }
    public void Clear() { Report = -1; Shown.Clear(); Sig = ""; SigAt = -1e9f; _pSig = ""; _pSigAt = -1e9f; Pending = null; PendingBad = null; PendingTalkOnly = false; PendingReport = -1; }
}

public static class AIUnusedAsk
{
    public const int GearMax = 20;
    public static readonly string[] Values = { "keep", "share", "unused" };
    public static bool KeyOk(string k) => AIPlanProtocol.GearKeyOk(k);
    // keep / share / unused (case and spaces at the ends ignored); false: not one of the three
    public static bool ValueOf(object v, out string w) => AIPlanProtocol.GearValueOf(v, out w);
    public static Judge JudgeOf(string w, bool atChest) => w == "unused" ? Judge.Unused : w == "share" && !atChest ? Judge.Share : Judge.Use;

    public sealed class Result
    {
        public readonly List<(string u, GearPiece p, Judge v, string w)> Taken = new List<(string, GearPiece, Judge, string)>();
        public readonly List<GearRefusal> Refused = new List<GearRefusal>();
        public readonly List<GearPiece> NoAnswer = new List<GearPiece>();   // shown, still there, no value taken: Q2 (a) once more after 30 minutes
        public string Event;
    }
    // the answer's gear for report (its asked table): now(p) is the piece in that place now (null: gone; its Guard and PlanUse as now)
    public static Result Take(AIUnusedAsked asked, int report, IDictionary<string, string> gear, IList<string> bad, Func<AskedPiece, GearPiece> now)
    {
        var r = new Result(); var answered = new HashSet<string>(StringComparer.Ordinal);
        bool mine = asked != null && asked.Report == report;
        if (bad != null) foreach (var b in bad) r.Refused.Add(new GearRefusal(b, GearRefuseKind.BadForm));
        if (gear != null)
        {
            var keys = new List<string>(gear.Keys);
            keys.Sort((a, b) => { int x = a.Length.CompareTo(b.Length); return x != 0 ? x : string.CompareOrdinal(a, b); });
            int n = 0;
            foreach (var u in keys)
            {
                if (++n > GearMax) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.OverMax, limit: GearMax)); continue; }
                if (!mine || !asked.Shown.TryGetValue(u, out var ap)) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.NotThisReport)); continue; }
                answered.Add(u);
                var cur = now?.Invoke(ap);
                if (cur == null) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.NotThere)); continue; }
                if (cur.Max > 0 && cur.Amount > ap.Dur) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.OtherPiece)); continue; }
                string w = gear[u];
                if (w != "keep" && cur.Guard) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.Guarded)); r.NoAnswer.Add(cur); continue; }
                if (w != "keep" && cur.PlanUse.Any) { r.Refused.Add(new GearRefusal(u, GearRefuseKind.PlanUse, planUse: cur.PlanUse)); r.NoAnswer.Add(cur); continue; }
                r.Taken.Add((u, cur, JudgeOf(w, ap.AtChest), w));
            }
        }
        if (mine) foreach (var kv in asked.Shown) if (!answered.Contains(kv.Key)) { var cur = now?.Invoke(kv.Value); if (cur != null && !(cur.Max > 0 && cur.Amount > kv.Value.Dur)) r.NoAnswer.Add(cur); }
        r.Event = Event(r);
        return r;
    }
    public static string Event(Result r)
    {
        if (r == null) return null;
        var taken = new (string u, Judge v, string w)[r.Taken.Count];
        for (int i = 0; i < r.Taken.Count; i++) taken[i] = (r.Taken[i].u, r.Taken[i].v, r.Taken[i].w);
        return FormatEvent(taken, r.Refused);
    }

    public static string FormatEvent(IReadOnlyList<(string u, Judge v, string w)> taken, IReadOnlyList<GearRefusal> refused)
    {
        var mark = new List<string>(); var use = new List<string>(); var refList = new List<string>();
        if (taken != null)
        {
            for (int i = 0; i < taken.Count; i++)
            {
                var t = taken[i];
                if (t.v == Judge.Unused) mark.Add($"{t.u} 안 씀");
                else if (t.v == Judge.Share) mark.Add($"{t.u} 나눔");
                else use.Add(t.w == "share" ? $"{t.u} 나눔 = 그대로 둠" : $"{t.u} 씀");
            }
        }
        if (refused != null)
        {
            for (int i = 0; i < refused.Count; i++) if (refused[i] != null) refList.Add($"{refused[i].U} 거절({refused[i].Why})");
        }
        var head = new List<string>();
        if (mark.Count > 0) head.Add(string.Join("·", mark) + " 받음(옮김 기다림)");
        if (use.Count > 0) head.Add(string.Join(", ", use));
        if (head.Count == 0 && refList.Count == 0) return null;
        return "gear: " + string.Join(", ", head) + (head.Count > 0 && refList.Count > 0 ? " / " : "") + string.Join(", ", refList);
    }
}

public enum GearRefuseKind { BadForm = 1, OverMax = 2, NotThisReport = 3, NotThere = 4, OtherPiece = 5, Guarded = 6, PlanUse = 7 }

// One gear answer entry refused: its u number as written, why, the limit it went past (OverMax) and what of a plan uses the piece (PlanUse).
public sealed class GearRefusal
{
    public string U { get; }
    public GearRefuseKind Kind { get; }
    public int Limit { get; }
    public GearPlanUse PlanUse { get; }

    public GearRefusal(string u, GearRefuseKind kind, int limit = 0, GearPlanUse planUse = null)
    {
        U = u ?? "";
        Kind = kind;
        Limit = limit;
        PlanUse = planUse ?? GearPlanUse.None;
    }

    public string Why
    {
        get
        {
            switch (Kind)
            {
                case GearRefuseKind.BadForm: return "꼴이 아님(u번호: keep|share|unused)";
                case GearRefuseKind.OverMax: return $"{Limit}개 넘음";
                case GearRefuseKind.NotThisReport: return "이 보고 번호 아님";
                case GearRefuseKind.NotThere: return "그 칸에 없음";
                case GearRefuseKind.OtherPiece: return "다른 조각(내구도가 실을 때보다 높음)";
                case GearRefuseKind.Guarded: return "손·고른 손·하나뿐인 도구·정리 운반 — keep만";
                case GearRefuseKind.PlanUse: return PlanUse.Text + "가 씀 — keep만";
                default: return "";
            }
        }
    }
}

// 결정 Q6 (a): the asking member of a base (the chest pieces go to that member's reports only)
public sealed class UnusedAskLease
{
    public const long LeaseMs = 15L * 60 * 1000;
    sealed class E { public string Member = ""; public long UntilMs; }
    readonly Dictionary<string, E> _m = new Dictionary<string, E>(StringComparer.Ordinal);
    // a report of member at base whose conditions 1 · 2 hold: the asking member when it holds the lease (renewed) or none holds it (taken)
    public bool Try(string baseId, string member, long nowMs)
    {
        string b = baseId ?? "";
        if (_m.TryGetValue(b, out var e) && e.UntilMs > nowMs && e.Member != member) return false;
        _m[b] = new E { Member = member ?? "", UntilMs = nowMs + LeaseMs }; return true;
    }
    // 고침 1 (검수 중-1, HEAD 결정): one report of member — outside the base it releases the lease; only a report that may carry the gear
    // lines (conditions 1 · 2 held, not the host's stop) takes or renews it. A member that cannot judge (the host's stop, a plan running,
    // host_said …) renews nothing: after 15 minutes another member takes it
    public bool Look(string baseId, string member, bool inMain, bool mayAsk, long nowMs)
    {
        if (!inMain) { Release(baseId, member); return false; }
        return mayAsk && Try(baseId, member, nowMs);
    }
    // 고침 1 (검수 하-1): the world the lease is of — another world (the first look of a session too) clears it before any Look of that world
    string _world;
    public void World(string world) { if (_world != (world ?? "")) { _m.Clear(); _world = world ?? ""; } }
    // the holder left the base
    public void Release(string baseId, string member) { if (_m.TryGetValue(baseId ?? "", out var e) && e.Member == member) _m.Remove(baseId ?? ""); }
    public string Holder(string baseId, long nowMs) => _m.TryGetValue(baseId ?? "", out var e) && e.UntilMs > nowMs ? e.Member : null;
    public void Clear() => _m.Clear();
}

// A gear answer belongs to the report that showed the pieces or received their numbers.
public enum AskEndAct { None, Take, Drop }
public static class AITidyAskEnd
{
    public static AskEndAct Decide(AIUnusedAsked asked, int report, bool taken)
    {
        if (asked == null) return AskEndAct.None;
        bool pending = asked.PendingReport == report;
        bool given = pending && (asked.Pending?.Count > 0 || asked.PendingBad?.Count > 0);
        if (asked.Report != report && !given) return AskEndAct.None;
        return !taken || (pending && asked.PendingTalkOnly) ? AskEndAct.Drop : AskEndAct.Take;
    }
    // the asked table's pending answer is this answer's only (cleared at every end)
    public static void ClearPending(AIUnusedAsked asked) { if (asked == null) return; asked.Pending = null; asked.PendingBad = null; asked.PendingTalkOnly = false; asked.PendingReport = -1; }
}
