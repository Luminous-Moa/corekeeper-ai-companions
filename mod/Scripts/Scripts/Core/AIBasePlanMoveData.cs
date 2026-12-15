// AIBasePlanMoveData — 기지 설계 ②단계 N1 (설계 2026-11-16-기지설계-2단계 design.md 2.6 '설계 파일 꼴', 2.7 for_move, 3.3 · 3.3-2,
// 4.3 · 4.6, 6장 N1): the ②단계 fields of base-plan.json v1 (the version stays 1: ① kept them as unknown fields and writes them back).
//   slots[]        use (the station's use: smelt · cook · make · farm, or a chest's group name) · pair (the slot id it goes with) ·
//                  origin ("user": the object there was first placed by a person or is not known, moved here with the host's yes) ·
//                  moved (unix it was moved here) · for_move (the move waiting for a yes whose target this is) — each written only
//                  when set, so a record without them is written byte for byte as ① wrote it
//   moves[]        BasePlanMove — one object to move: the facts' number, the item, its tile (from) and the tile of its entity when read
//                  (ent: the tile struck), its target zone / slot, who owns it (owner) and who first placed it (origin), the state
//                  and the phase inside doing / carry, the carrier (the member holding it), the ask and the yes time
//   asks[]         BasePlanMoveAsk — the open / closed move questions (one open per base)
//   asked_objects  [[x,y,item,unix,"ok"|"no"|"none"],…] — a host's object asked once (the tile and ObjectID of the entity), 3.3-2
//   Read leniently as the rest of the file: an element out of shape (an unknown state, phase or answer) is dropped alone with a
//   warning. Read safety (2.7): a slot's for_move naming no move of the record, or a move in an end state, is cleared.
//   The lists are written only when not empty (a record with none is written as ① wrote it).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class BasePlanMove
{
    public const string Planned = "planned", Asked = "asked", Ok = "ok", OkKept = "ok_kept", Doing = "doing", Carry = "carry", Done = "done", Kept = "kept",
                        Dropped = "dropped", Failed = "failed", Lost = "lost", Paused = "paused",
                        Grave = "grave";   // review-CD2 꼭3: the carrier went down with it — in its grave (GraveX, GraveY) till it is back in that bag
    public static readonly string[] States = { Planned, Asked, Ok, OkKept, Doing, Carry, Done, Kept, Dropped, Failed, Lost, Paused, Grave };
    public static readonly string[] EndStates = { Done, Kept, Dropped, Failed, Lost };
    public static readonly string[] Phases = { "", "check", "walk", "break", "collect", "search", "place", "restore", "seek" };
    public const string OwnerAi = "ai", OwnerUnknown = "unknown";
    public string Id = "", Item = "", ToZone = "", To = "", Owner = OwnerUnknown, Origin = OwnerUnknown, State = Planned, Phase = "", Carrier = "", Ask = "", Worker = "", Why = "", By = "llm", Fail = "";
    public int N, FromX, FromY, EntX, EntY, W = 1, H = 1, Tries, Times;
    public long OkUnix, Unix;
    // review-D 꼭2: the tries after a wait or a failure (3, the gap growing) and the time the next may start (0: now); 확인2: the bag's count
    // of the item right before the first swing (Resume: in the bag = more than this). Written only when set (a record without them as before).
    public int Retry, Bag0;
    public long NextTry;
    public long HostWait;                   // 기지 넓히기 1차 X5 (plan-6 3.10 B, not saved): since when the host using it is waited for (0: not now)
    public int GraveX, GraveY;   // review-CD2 꼭3: where the carrier went down (state grave; written then only)
    public Dictionary<string, object> Extra;
    public bool Ended => Array.IndexOf(EndStates, State) >= 0;
}

public sealed class BasePlanMoveAsk
{
    public const string Open = "open", Closed = "closed";
    public string Id = "", Kind = "move", By = "", State = Open, Answer = "", Why = "";
    public readonly List<string> Moves = new List<string>();
    public long Unix, Reasked;
    public bool Shown;
    public Dictionary<string, object> Extra;
}

public sealed class AskedObject
{
    // review-C 꼭1 (HEAD): ok = the host's yes to that object → that target tile only (TX, TY: asked again when the target changes);
    // free = the host released that object ('옮겨도 돼'): moved without asking from the next design on
    public const string Yes = "ok", No = "no", None = "none", Free = "free";
    public static readonly string[] Answers = { Yes, No, None, Free };
    public int X, Y;
    public bool HasTarget; public int TX, TY;   // an ok row's target tile (written [x,y,item,unix,"ok",tx,ty])
    public string Item = "", Answer = None;
    public long Unix;
}

public static class BasePlanMoveJson
{
    public static readonly string[] SlotKeys = { "use", "pair", "origin", "moved", "for_move" };
    public static readonly string[] RecordKeys = { "moves", "asks", "asked_objects" };

    // ------------------------------------------------------------------ slots

    public static void WriteSlot(StringBuilder sb, BasePlanSlot s)
    {
        if (s.Use != "") sb.Append(",\"use\":").Append(ExpJson.S(s.Use));
        if (s.Pair != "") sb.Append(",\"pair\":").Append(ExpJson.S(s.Pair));
        if (s.Origin != "") sb.Append(",\"origin\":").Append(ExpJson.S(s.Origin));
        if (s.Moved > 0) sb.Append(",\"moved\":").Append(L(s.Moved));
        if (s.ForMove != "") sb.Append(",\"for_move\":").Append(ExpJson.S(s.ForMove));
    }

    // false: a field out of shape (the slot is dropped as any slot out of shape)
    public static bool ReadSlot(Dictionary<string, object> d, BasePlanSlot s)
    {
        if (!Str(d, "use", out s.Use) || !Str(d, "pair", out s.Pair) || !Str(d, "origin", out s.Origin) || !Str(d, "for_move", out s.ForMove) || !Long(d, "moved", out s.Moved) || s.Moved < 0) return false;
        return true;
    }

    // ------------------------------------------------------------------ record

    public static void WriteRecord(StringBuilder sb, BasePlanRecord b)
    {
        if (b.MovesLeft > 0) sb.Append(",\"moves_left\":").Append(I(b.MovesLeft));   // N6: only when set
        if (b.P7) sb.Append(",\"p7\":true");
        if (b.Members0) sb.Append(",\"members0\":true");   // only when set
        if (b.Moves.Count > 0)
        {
            sb.Append(",\n \"moves\":[");
            for (int i = 0; i < b.Moves.Count; i++)
            {
                var m = b.Moves[i];
                sb.Append(i > 0 ? ",\n  " : "").Append("{\"id\":").Append(ExpJson.S(m.Id)).Append(",\"n\":").Append(I(m.N)).Append(",\"item\":").Append(ExpJson.S(m.Item))
                  .Append(",\"from\":[").Append(I(m.FromX)).Append(',').Append(I(m.FromY)).Append("],\"ent\":[").Append(I(m.EntX)).Append(',').Append(I(m.EntY)).Append(']')
                  .Append(",\"w\":").Append(I(m.W)).Append(",\"h\":").Append(I(m.H)).Append(",\"to_zone\":").Append(ExpJson.S(m.ToZone)).Append(",\"to\":").Append(ExpJson.S(m.To))
                  .Append(",\"owner\":").Append(ExpJson.S(m.Owner)).Append(",\"origin\":").Append(ExpJson.S(m.Origin)).Append(",\"state\":").Append(ExpJson.S(m.State))
                  .Append(",\"phase\":").Append(ExpJson.S(m.Phase)).Append(",\"carrier\":").Append(ExpJson.S(m.Carrier)).Append(",\"ask\":").Append(ExpJson.S(m.Ask))
                  .Append(",\"ok_unix\":").Append(L(m.OkUnix)).Append(",\"worker\":").Append(ExpJson.S(m.Worker)).Append(",\"why\":").Append(ExpJson.S(m.Why))
                  .Append(",\"by\":").Append(ExpJson.S(m.By)).Append(",\"unix\":").Append(L(m.Unix)).Append(",\"tries\":").Append(I(m.Tries)).Append(",\"times\":").Append(I(m.Times))
                  .Append(",\"fail\":").Append(ExpJson.S(m.Fail));
                if (m.Retry > 0) sb.Append(",\"retry\":").Append(I(m.Retry));
                if (m.NextTry > 0) sb.Append(",\"next_try\":").Append(L(m.NextTry));
                if (m.Bag0 > 0) sb.Append(",\"bag0\":").Append(I(m.Bag0));
                if (m.State == BasePlanMove.Grave) sb.Append(",\"grave\":[").Append(I(m.GraveX)).Append(',').Append(I(m.GraveY)).Append(']');
                BPJson.Extra(sb, m.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
        if (b.Asks.Count > 0)
        {
            sb.Append(",\n \"asks\":[");
            for (int i = 0; i < b.Asks.Count; i++)
            {
                var a = b.Asks[i];
                sb.Append(i > 0 ? "," : "").Append("{\"id\":").Append(ExpJson.S(a.Id)).Append(",\"kind\":").Append(ExpJson.S(a.Kind)).Append(",\"moves\":").Append(ExpJson.Arr(a.Moves))
                  .Append(",\"by\":").Append(ExpJson.S(a.By)).Append(",\"state\":").Append(ExpJson.S(a.State)).Append(",\"unix\":").Append(L(a.Unix)).Append(",\"answer\":").Append(ExpJson.S(a.Answer))
                  .Append(",\"reasked\":").Append(L(a.Reasked)).Append(",\"shown\":").Append(a.Shown ? "true" : "false").Append(",\"why\":").Append(ExpJson.S(a.Why));
                BPJson.Extra(sb, a.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
        if (b.AskedObjects.Count > 0)
        {
            sb.Append(",\n \"asked_objects\":[");
            for (int i = 0; i < b.AskedObjects.Count; i++)
            {
                var o = b.AskedObjects[i];
                sb.Append(i > 0 ? "," : "").Append('[').Append(I(o.X)).Append(',').Append(I(o.Y)).Append(',').Append(ExpJson.S(o.Item)).Append(',').Append(L(o.Unix)).Append(',').Append(ExpJson.S(o.Answer));
                if (o.HasTarget) sb.Append(',').Append(I(o.TX)).Append(',').Append(I(o.TY));
                sb.Append(']');
            }
            sb.Append(']');
        }
    }

    public static void ReadRecord(Dictionary<string, object> b, BasePlanRecord r, List<string> w, string at)
    {
        if (!Int(b, "moves_left", out r.MovesLeft) || r.MovesLeft < 0) { w.Add($"{at}: moves_left가 틀림 — 0으로"); r.MovesLeft = 0; }   // N6
        if (b.TryGetValue("p7", out var p7) && p7 != null) { if (p7 is bool pb) r.P7 = pb; else w.Add($"{at}: p7이 틀림 — 버림"); }
        if (b.TryGetValue("members0", out var m0) && m0 != null) { if (m0 is bool mb) r.Members0 = mb; else w.Add($"{at}: members0이 틀림 — 버림"); }
        foreach (var o in List(b, "moves", w, at))
        {
            var m = Move(o);
            if (m == null) { w.Add($"{at}: moves 한 칸이 틀림 — 그 옮기기 버림"); continue; }
            if (r.Moves.Exists(x => x.Id == m.Id)) { w.Add($"{at}: moves id '{m.Id}'가 둘 — 뒤의 것 버림"); continue; }
            r.Moves.Add(m);
        }
        foreach (var o in List(b, "asks", w, at))
        {
            var a = Ask(o);
            if (a == null) { w.Add($"{at}: asks 한 칸이 틀림 — 그 질문 버림"); continue; }
            r.Asks.Add(a);
        }
        foreach (var o in List(b, "asked_objects", w, at))
        {
            if (!(o is List<object> p) || p.Count != 5 && p.Count != 7 || !AIBasePlanSet.Num(p[0], out int x) || !AIBasePlanSet.Num(p[1], out int y) || !(p[2] is string item) || item == ""
                || !(p[3] is double u) || u != Math.Floor(u) || !(p[4] is string ans) || Array.IndexOf(AskedObject.Answers, ans) < 0)
            { w.Add($"{at}: asked_objects 한 칸이 틀림 — 버림"); continue; }
            var row = new AskedObject { X = x, Y = y, Item = item, Unix = (long)u, Answer = ans };
            if (p.Count == 7)   // review-C 꼭1: an ok row with its target tile
            {
                if (ans != AskedObject.Yes || !AIBasePlanSet.Num(p[5], out row.TX) || !AIBasePlanSet.Num(p[6], out row.TY)) { w.Add($"{at}: asked_objects 한 칸이 틀림 — 버림"); continue; }
                row.HasTarget = true;
            }
            r.AskedObjects.Add(row);
        }
        // 2.7 read safety: a for_move naming no move of this record, or a move that has ended, is cleared
        foreach (var s in r.Slots)
        {
            if (s.ForMove == "") continue;
            var m = r.Moves.Find(x => x.Id == s.ForMove);
            if (m == null || m.Ended) { w.Add($"{at}: 자리 {s.Id}의 for_move '{s.ForMove}' — {(m == null ? "없는 옮기기" : "끝난 옮기기")}라 지움"); s.ForMove = ""; }
        }
    }

    static BasePlanMove Move(object o)
    {
        if (!(o is Dictionary<string, object> d) || ExpJson.GetS(d, "id") == "" || ExpJson.GetS(d, "item") == "") return null;
        if (!Pair(d, "from", out int fx, out int fy) || !Pair(d, "ent", out int ex, out int ey)) return null;
        var m = new BasePlanMove { Id = ExpJson.GetS(d, "id"), Item = ExpJson.GetS(d, "item"), FromX = fx, FromY = fy, EntX = ex, EntY = ey };
        if (!Int(d, "n", out m.N) || !Int(d, "w", out m.W, 1) || !Int(d, "h", out m.H, 1) || m.W < 1 || m.H < 1 || !Int(d, "tries", out m.Tries) || !Int(d, "times", out m.Times)
            || !Long(d, "ok_unix", out m.OkUnix) || !Long(d, "unix", out m.Unix)
            || !Str(d, "to_zone", out m.ToZone) || !Str(d, "to", out m.To) || !Str(d, "phase", out m.Phase) || !Str(d, "carrier", out m.Carrier) || !Str(d, "ask", out m.Ask)
            || !Str(d, "worker", out m.Worker) || !Str(d, "why", out m.Why) || !Str(d, "fail", out m.Fail)
            || !Int(d, "retry", out m.Retry) || !Long(d, "next_try", out m.NextTry) || !Int(d, "bag0", out m.Bag0) || m.Retry < 0 || m.Bag0 < 0) return null;
        if (d.ContainsKey("grave") && !Pair(d, "grave", out m.GraveX, out m.GraveY)) return null;
        m.By = d.ContainsKey("by") ? ExpJson.GetS(d, "by") : "llm";
        m.Owner = d.ContainsKey("owner") ? ExpJson.GetS(d, "owner") : BasePlanMove.OwnerUnknown;
        m.Origin = d.ContainsKey("origin") ? ExpJson.GetS(d, "origin") : BasePlanMove.OwnerUnknown;
        m.State = d.ContainsKey("state") ? ExpJson.GetS(d, "state") : BasePlanMove.Planned;
        if (Array.IndexOf(BasePlanMove.States, m.State) < 0 || Array.IndexOf(BasePlanMove.Phases, m.Phase) < 0) return null;
        if (m.Owner != BasePlanMove.OwnerAi && m.Owner != BasePlanMove.OwnerUnknown || m.Origin != BasePlanMove.OwnerAi && m.Origin != BasePlanMove.OwnerUnknown) return null;
        m.Extra = BPJson.Unknown(d, "id", "n", "item", "from", "ent", "w", "h", "to_zone", "to", "owner", "origin", "state", "phase", "carrier", "ask", "ok_unix", "worker", "why", "by", "unix", "tries", "times", "fail", "retry", "next_try", "bag0", "grave");
        return m;
    }

    static BasePlanMoveAsk Ask(object o)
    {
        if (!(o is Dictionary<string, object> d) || ExpJson.GetS(d, "id") == "") return null;
        var a = new BasePlanMoveAsk { Id = ExpJson.GetS(d, "id") };
        if (!Str(d, "by", out a.By) || !Str(d, "answer", out a.Answer) || !Str(d, "why", out a.Why) || !Long(d, "unix", out a.Unix) || !Long(d, "reasked", out a.Reasked)) return null;
        a.Kind = d.ContainsKey("kind") ? ExpJson.GetS(d, "kind") : "move";
        a.State = d.ContainsKey("state") ? ExpJson.GetS(d, "state") : BasePlanMoveAsk.Open;
        if (a.State != BasePlanMoveAsk.Open && a.State != BasePlanMoveAsk.Closed) return null;
        if (d.TryGetValue("shown", out var sv) && sv != null) { if (!(sv is bool sb)) return null; a.Shown = sb; }
        if (d.TryGetValue("moves", out var mv) && mv != null)
        {
            if (!(mv is List<object> ml)) return null;
            foreach (var x in ml) { if (!(x is string id) || id == "") return null; a.Moves.Add(id); }
        }
        a.Extra = BPJson.Unknown(d, "id", "kind", "moves", "by", "state", "unix", "answer", "reasked", "shown", "why");
        return a;
    }

    static List<object> List(Dictionary<string, object> d, string k, List<string> w, string at)
    {
        if (!d.TryGetValue(k, out var v) || v == null) return new List<object>();
        if (v is List<object> l) return l;
        w.Add($"{at}: {k}가 목록이 아님 — 버림");
        return new List<object>();
    }
    static bool Pair(Dictionary<string, object> d, string k, out int x, out int y)
    {
        x = y = 0;
        return d.TryGetValue(k, out var v) && v is List<object> p && p.Count == 2 && AIBasePlanSet.Num(p[0], out x) && AIBasePlanSet.Num(p[1], out y);
    }
    static bool Int(Dictionary<string, object> d, string k, out int v, int def = 0) { v = def; return !d.TryGetValue(k, out var o) || o == null || AIBasePlanSet.Num(o, out v); }
    static bool Long(Dictionary<string, object> d, string k, out long v) { v = 0; if (!d.TryGetValue(k, out var o) || o == null) return true; if (!(o is double x) || x != Math.Floor(x)) return false; v = (long)x; return true; }
    static bool Str(Dictionary<string, object> d, string k, out string v) { v = ""; if (!d.TryGetValue(k, out var o) || o == null) return true; if (!(o is string s)) return false; v = s; return true; }
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
}
