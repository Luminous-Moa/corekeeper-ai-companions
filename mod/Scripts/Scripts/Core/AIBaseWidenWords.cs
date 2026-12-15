// AIBaseWidenWords — 기지 넓히기 1차 X6 (plan-6 3.1 · 3.2 · 3.11; 4.2 X6): the switch on — what a job opened to the outside keeps (opened,
// an old put_back turned into it), and the words the host sees (the start notice's added lines, the first opening, a dig ended midway, the
// two-step stop, the show line). Unity-free: core-tests BASEWIDENFLOW.
using System;
using System.Collections.Generic;
using System.Globalization;

public static partial class AIBaseWiden
{
    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string Xy(int x, int y) => "(" + I(x) + "," + I(y) + ")";

    /// <summary>plan-6 3.1 '읽을 때 한 번 opened·area로 옮김' (X6, SealFlow): a put_back left by an older build is a tile open to the outside —
    /// into opened (and the area when the job has a snapshot), put_back emptied. true: something moved (the caller saves).</summary>
    public static bool PutBackToOpened(BasePlanDig d)
    {
        if (d == null || d.PutBack.Count == 0) return false;
        var op = new List<(int x, int y)>(Tiles(d.Opened)); var area = new List<(int x, int y)>(Tiles(d.Area));
        foreach (var p in d.PutBack) { if (!op.Contains((p.X, p.Y))) op.Add((p.X, p.Y)); if (d.Snap && !area.Contains((p.X, p.Y))) area.Add((p.X, p.Y)); }
        d.Opened.Clear(); d.Opened.AddRange(AIBasePlanRules.ToRuns(op));
        if (d.Snap) { d.Area.Clear(); d.Area.AddRange(AIBasePlanRules.ToRuns(area)); }
        d.PutBack.Clear();
        return true;
    }

    /// <summary>plan-6 3.2-1: a dug tile open to the outside — into opened (no put-back). Returns true the first time the job opens (the one line).</summary>
    public static bool OpenedTile(BasePlanDig d, (int x, int y) t)
    {
        if (d == null) return false;
        var op = new List<(int x, int y)>(Tiles(d.Opened));
        bool first = op.Count == 0;
        if (op.Contains(t)) return false;
        op.Add(t); d.Opened.Clear(); d.Opened.AddRange(AIBasePlanRules.ToRuns(op));
        return first;
    }
    public static string OpenedText((int x, int y) at) => $"[기지 설계] 벽을 캐다가 {Xy(at.x, at.y)} 쪽이 바깥과 이어졌어. 다 캔 뒤 막을게 — 그동안 몹이 들어오면 싸울게.";

    /// <summary>
    /// plan-6 3.11 '일감 시작' (X6): the start notice's added words — the seal after the dig, about k tiles open to the outside, an exit door
    /// whose side wall is dug (it falls: hung again on the new edge), a partition door the same (picked up: an exit's when one is short, else a
    /// chest). "" with the switch off.
    /// </summary>
    public static string StartMore(BasePlanDig d)
    {
        if (!SealFlow || d == null) return "";
        var T = new HashSet<(int x, int y)>(Tiles(d.Snap ? d.Area : d.Todo));
        var s = " 다 캔 뒤 넓힌 곳 둘레를 막을게.";
        int k = StartK(d);
        if (k > 0) s += $" 바깥과 맞닿은 곳 약 {I(k)}칸도 막을 거야.";
        foreach (var e in d.Exits0)
        {
            var s1 = e.EW ? (e.X, e.Y - 1) : (e.X - 1, e.Y); var s2 = e.EW ? (e.X, e.Y + 1) : (e.X + 1, e.Y);
            if (T.Contains(s1) || T.Contains(s2)) s += $" 문 {Xy(e.X, e.Y)}은 받침벽을 캐서 떨어지니 새 둘레에 다시 달게.";
        }
        foreach (var p in d.Parts0) s += $" 방 사이 문 {Xy(p.X, p.Y)}은 떨어지면 주워서 출구에 모자라면 쓰고, 남으면 상자에 넣을게.";
        return s;
    }

    /// <summary>plan-6 3.11 '캐기가 중간에 끝남': the dig ended for why (no_worker · no_facts · dig_off) with n tiles dug — the seal goes on.</summary>
    public static string DigEndText(string why, int dug) => $"[기지 설계] 넓히기 캐기를 {(why == BasePlanDig.NoWorker ? "일꾼이 30분 없어서" : why == NoFacts ? "판단 지도를 못 읽어서" : why == DigOff ? "캐기 꺼짐으로" : "멈춤")} 멈췄어(캔 칸 {I(dug)}칸). 열린 곳은 막고 끝낼게.";
    /// <summary>The why a job's dig ended for, read from its skips ("캐기 끝 — X"); "" when none (todo empty).</summary>
    public static string DigEndWhy(BasePlanDig d)
    {
        if (d == null) return "";
        foreach (var k in d.Skip)
        {
            string w = k.Why ?? "";
            if (w.StartsWith("캐기 끝 — 일꾼 없음", StringComparison.Ordinal)) return BasePlanDig.NoWorker;
            if (w.StartsWith("캐기 끝 — 판단 지도", StringComparison.Ordinal)) return NoFacts;
            if (w.StartsWith("캐기 끝 — 캐기 꺼짐", StringComparison.Ordinal)) return DigOff;
            if (w.StartsWith("캐기 끝 — 호스트", StringComparison.Ordinal)) return BasePlanDig.ByHost;
        }
        return "";
    }

    /// <summary>plan-6 3.11 '멈춤 명령' (P3): the host stop's reply — some job sealed (its dig stopped, the open places sealed; a second stop
    /// stops that) and / or stopped (after its dig: the seal stopped, the tiles still open told).</summary>
    /// <summary>고침4 (⑨′ 12-2): the dug tiles of the jobs the stop touched (not every job's of the record).</summary>
    public static int DugOf(BasePlanRecord rec, IEnumerable<string> ids)
    {
        int n = 0; if (rec == null || ids == null) return 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids) { if (id == null || !seen.Add(id)) continue; var d = rec.Dig(id); if (d != null) n += Progress(d).dug; }
        return n;
    }
    /// <summary>고침4 (⑨′ 12-3): the seal's end — the tiles walled (n; 0 or not known after a restart: no count said) and the one-tile-in ones.</summary>
    public static string SealDoneText(int walled, int pulls)
    {
        string inner = pulls > 0 ? $"안쪽 한 칸에 막은 곳 {I(pulls)}칸(바닥·물건·밭 옆)" : "";
        if (walled > 0) return $"[기지 설계] 넓힌 곳 둘레를 막았어({I(walled)}칸{(inner != "" ? ", " + inner : "")}).";
        return $"[기지 설계] 넓힌 곳 둘레를 막았어{(inner != "" ? "(" + inner + ")" : "")}.";
    }
    public static string StopText(int dug, IList<string> sealedNow, IList<string> stopped, int openLeft, IList<(int x, int y)> openAt)
    {
        if ((sealedNow == null || sealedNow.Count == 0) && (stopped == null || stopped.Count == 0)) return "기지 넓히기: 캐는 일감이 없음";
        var at = openAt == null ? "" : string.Join(" ", new List<(int x, int y)>(openAt).GetRange(0, Math.Min(4, openAt.Count)).ConvertAll(t => Xy(t.x, t.y)));
        if (sealedNow != null && sealedNow.Count > 0) return $"기지 넓히기: 캐기를 멈췄어(캔 칸 {I(dug)}칸). 열린 곳은 막고 끝낼게 — 막기도 멈추려면 한 번 더.";
        return $"기지 넓히기: 막기도 멈췄어. 아직 열린 곳 {I(openLeft)}칸{(at != "" ? " " + at + (openLeft > 4 ? " …" : "") : "")}" + (openLeft > 0 ? " — 직접 막아 줘." : ".");
    }

    /// <summary>
    /// plan-6 3.11 show · '/ai base 캐기': "캐기 일감 d&lt;n&gt;: {단계} — 캔 a/b칸 · 막을 칸 r칸 남음(물림 p, 열어 둠 o) · 문 hung/all · 일꾼 X" and the
    /// record's door_wait (how many, the next full look in minutes). sealLeft: the tiles still to wall (the last count; -1 not counted).
    /// </summary>
    public static string ShowLine(BasePlanDig d, BasePlanRecord rec, int sealLeft, string worker, long unix)
    {
        if (d == null) return "";
        var p = Progress(d);
        string ph = d.Phase == PhDig ? "캐기" : d.Phase == PhSeal ? "막기" : d.Phase == PhDoor ? "문" : d.Phase == PhEdge ? "둘레 다시 고르기" : d.Phase == PhStore ? "넣기" : d.Phase;
        string s = $"캐기 일감 {d.Id}: {ph} — 캔 {I(p.dug)}/{I(p.all)}칸";
        if (d.Phase != PhDig) s += $" · 막을 칸 {(sealLeft >= 0 ? I(sealLeft) + "칸 남음" : "세는 중")}(물림 {I(d.Pulls.Count)}, 열어 둠 {I(d.LeftOpen.Count)})";
        int all = 0, hung = 0; foreach (var e in d.LostDoors) { if (e.Kind == WidenLostDoor.Side) continue; all++; if (e.State == WidenLostDoor.Hung || e.State == WidenLostDoor.Shared) hung++; }
        if (all > 0) s += $" · 문 {I(hung)}/{I(all)}";
        if (!string.IsNullOrEmpty(worker)) s += " · 일꾼 " + worker;
        if (rec != null && rec.DoorWait.Count > 0)
        {
            long next = long.MaxValue; foreach (var w in rec.DoorWait) next = Math.Min(next, w.NextUnix);
            s += next == long.MaxValue ? $" · 열어 둔 출구 {I(rec.DoorWait.Count)}곳(문·재료가 생기면 닮)" : $" · 열어 둔 출구 {I(rec.DoorWait.Count)}곳(다음 전체 보기 {I((int)Math.Max(0, (next - unix + 59) / 60))}분 뒤)";   // X15: after the one full look
        }
        return s;
    }
}

// 1차 X7 (독립 검수 반영)
public static partial class AIBaseWiden
{
    /// <summary>review 하11 (plan-6 3.11): what the clock after the dig tells the host — the seal 30 min notice, the door step's time-out (the
    /// exits left open, the partition doors left where they fell). "" nothing to tell.</summary>
    /// <summary>X11 (review-impl1 하10, plan-6 3.1 · 3.4): the base moved while a job after its dig was open — its open tiles told (as the stop's words).</summary>
    public static string MovedText(IList<(int x, int y)> open)
    {
        if (open == null || open.Count == 0) return "";
        var at = string.Join(" ", new List<(int x, int y)>(open).GetRange(0, Math.Min(4, open.Count)).ConvertAll(t => Xy(t.x, t.y)));
        return $"[기지 설계] 기지를 옮겨서 넓힌 곳 막기를 멈췄어. 아직 열린 곳 {I(open.Count)}칸 {at}{(open.Count > 4 ? " …" : "")} — 직접 막아 줘.";
    }

    public static string ClockText(BasePlanDig d, string ch)
    {
        if (d == null) return "";
        if (ch == "seal 30min") return $"[기지 설계] 넓힌 곳 막기가 30분째 끝나지 않았어 — 블록이 모자라거나 막지 못하는 칸이 있어(남은 칸은 /ai base 캐기).";
        if (ch != "door timeout") return "";
        var open = d.LostDoors.FindAll(e => e.State == WidenLostDoor.Open && e.HasSpot); var left = d.PartDoors.FindAll(p => p.State == WidenPartDoor.Left);
        if (open.Count + left.Count == 0) return "";
        string s = "[기지 설계] 문 달기가 30분 안에 끝나지 않았어.";
        if (open.Count > 0) s += $" 출구 {string.Join(" ", open.ConvertAll(e => Xy(e.SX, e.SY)))}은 열어 뒀어 — 문이나 재료가 생기면 달게(상자는 늦어도 한 시간 안에 열어 봐).";
        if (left.Count > 0) s += $" 방 사이 문 {string.Join(" ", left.ConvertAll(p => Xy(p.X, p.Y)))}은 떨어진 자리에 있어.";
        return s;
    }

    /// <summary>
    /// X11 (review-impl1 꼭4 · 하10, plan-6 3.11): what a job after its dig leaves open when it is stopped now (the host's second stop, seal_fail, the
    /// base moved) — its last counted R (lastR) and the door places no door closes yet: an exit's spot still pending, a shared spot whose partner
    /// is not hung, a spot left open that no door_wait looks after, a side's kept tile not ended. Each tile once, in that order.
    /// </summary>
    public static List<(int x, int y)> OpenLeft(BasePlanDig d, WidenState s, BasePlanRecord rec)
    {
        var l = new List<(int x, int y)>();
        if (d == null) return l;
        void Add((int x, int y) t) { if (!l.Contains(t)) l.Add(t); }
        if (s != null && s.LastR.TryGetValue(d.Id, out var r)) foreach (var t in r) Add(t);
        foreach (var e in d.LostDoors)
        {
            if (e.Kind == WidenLostDoor.Side) { if (e.HasKeep && !e.Ended) Add((e.KX, e.KY)); continue; }
            if (!e.HasSpot || e.State == WidenLostDoor.Hung) continue;
            if (e.State == WidenLostDoor.Shared && d.LostDoors.Exists(x => x.State == WidenLostDoor.Hung && x.HasSpot && x.SX == e.SX && x.SY == e.SY)) continue;
            if (e.State == WidenLostDoor.Open && rec != null && rec.DoorWait.Exists(w => w.X == e.SX && w.Y == e.SY)) continue;
            Add((e.SX, e.SY));
        }
        return l;
    }

    // A host stop or a base move reports the union in job order, each spot once.
    public static List<(int x, int y)> OpenAtStop(BasePlanRecord rec, WidenState state)
    {
        var tiles = new List<(int x, int y)>();
        if (rec == null) return tiles;
        foreach (var job in rec.Digs)
        {
            if (!job.Open || job.Phase == PhDig) continue;
            foreach (var tile in OpenLeft(job, state, rec))
                if (!tiles.Contains(tile)) tiles.Add(tile);
        }
        return tiles;
    }

    /// <summary>review 꼭2 (plan-6 3.5 spot 차례 4): exits judged with no door spot anywhere (open at once) — their spot is left open (left_open,
    /// told once: '직접 막아 줘'), never silently. Returns the spots newly left open.</summary>
    public static List<(int x, int y)> JudgedOpen(BasePlanDig d)
    {
        var l = new List<(int x, int y)>();
        if (d == null) return l;
        foreach (var e in d.LostDoors)
        {
            if (e.State != WidenLostDoor.Open || !e.HasSpot || d.LeftOpen.Exists(x => x.X == e.SX && x.Y == e.SY)) continue;
            d.LeftOpen.Add(new WidenLeftOpen { X = e.SX, Y = e.SY, Why = "문 자리가 없어" });
            l.Add((e.SX, e.SY));
        }
        return l;
    }
}
