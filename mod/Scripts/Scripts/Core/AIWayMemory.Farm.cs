// AIWayMemory.Farm — farm tile failure queries and summary words over AIWayMemory. Unity-free.
using System;
using System.Collections.Generic;

public sealed partial class AIWayMemory
{
    public const float FarmWhenStep = 30f;

    public static bool IsFarmShortReason(WayReason w)
        => w == WayReason.FarmNoChange || w == WayReason.FarmHarm || w == WayReason.FarmSize || w == WayReason.FarmHold;
    public static bool IsFarmTileReason(WayReason w) => w == WayReason.NoStand || IsFarmShortReason(w);
    public static readonly Func<WayReason, bool> FarmTileReasons = IsFarmTileReason;

    public WayFail NoteFarmTile(IWayNow me, int x, int y, WayReason why, string act, byte tileState, string blocks, string words, WayEvidence ev = null)
    {
        var e = ev ?? new WayEvidence();
        e.Blocks = blocks ?? "";
        if (why != WayReason.NoStand) e.TileState = tileState;
        string sub = why == WayReason.NoStand ? "" : (act ?? "");
        var r = Note(WayPlace.Tile(x, y, 0f, false, $"farm:{act ?? ""}:{x},{y}"), why, sub, e, 0, words ?? e.Blocks, me.Now, me.Unix);
        if (r != null && r.Count == 1 && IsFarmShortReason(why))
        {
            int prev = 0;
            foreach (var t in _released)
                if (t.ReleasedBy == "time" && IsFarmShortReason(t.Reason) && t.Sub == sub
                    && t.Place.Kind == WayPlaceKind.Tile && t.Place.X == x && t.Place.Y == y && t.Count > prev)
                    prev = t.Count;
            if (prev > 0) r.Count = prev + 1;
        }
        return r;
    }

    public WayFail NoteFarmGroundMismatch(IWayNow me, int x, int y, string seedName, int seedId, int groundId, string tilesetName, string seedGrounds)
    {
        seedName = seedName ?? "";
        tilesetName = tilesetName ?? "";
        var ev = new WayEvidence
        {
            Grounds = new[] { (x, y, groundId) },
            Seed = seedId,
            Blocks = $"{tilesetName} 땅({seedName} 불가)"
        };
        string words = $"({x},{y}) {tilesetName} 땅 — {seedName}은(는) {seedGrounds ?? ""}에서만 자람";
        return Note(WayPlace.Tile(x, y, 0f, false, $"farm:plant:{seedName}"), WayReason.GroundMismatch, seedName, ev, 0, words, me.Now, me.Unix);
    }

    public WayVerdict AskFarmTile(WayChooser who, int x, int y, string act, IWayNow me)
        => Ask(who, WayPlace.Tile(x, y), me, new WayAskFor { Reasons = FarmTileReasons, Act = act ?? "" });

    public bool FarmTileHeld(string act, int x, int y, IWayNow me) => AskFarmTile(WayChooser.Code, x, y, act, me).Skip;

    public float FarmTileCap(string act, int x, int y, IWayNow me)
    {
        var r = AskFarmTile(WayChooser.Named, x, y, act, me).Rec;
        return r == null ? 0f : Cap(r);
    }

    static float RoundFarmStep(float sec) => (float)Math.Ceiling(Math.Max(1f, sec) / FarmWhenStep) * FarmWhenStep;

    string FarmUntilSummary(List<WayFail> recs, float now)
    {
        float lo = float.MaxValue, hi = 0f; int finite = 0, again = 0, noStand = 0; WayReason rep = WayReason.FarmHold;
        foreach (var r in recs)
        {
            float rem = ReleaseIn(r, now);
            if (float.IsPositiveInfinity(rem)) { noStand++; continue; }
            finite++; rep = r.Reason;
            if (Cap(r) >= P.FarmAgainSeconds) again++;
            float s = RoundFarmStep(rem);
            if (s < lo) lo = s;
            if (s > hi) hi = s;
        }
        var parts = new List<string>();
        if (finite > 0)
        {
            string u = lo == hi ? WayNotes.UntilSay(rep, hi) : $"그 밭 칸 상태가 바뀌거나 {(int)lo}~{(int)hi}초 뒤 다시 고름";
            if (again > 0) u += $"(다시 실패한 {again}칸은 {(int)(P.FarmAgainSeconds / 60f)}분)";
            parts.Add(u);
        }
        if (noStand > 0) parts.Add(WayNotes.UntilSay(WayReason.NoStand, float.PositiveInfinity));
        return string.Join("; ", parts);
    }

    public string FarmHeldText(string act, IEnumerable<(int x, int y)> tiles, IWayNow me)
    {
        if (tiles == null || me == null) return "";
        var counts = new List<(string cause, int n)>(); var recs = new List<WayFail>();
        foreach (var t in tiles)
        {
            var r = AskFarmTile(WayChooser.Named, t.x, t.y, act, me).Rec;
            if (r == null) continue;
            recs.Add(r);
            string cause = !string.IsNullOrEmpty(r.Ev.Blocks) ? r.Ev.Blocks : WayNotes.Say(r.Reason);
            int i = counts.FindIndex(c => c.cause == cause);
            if (i < 0) counts.Add((cause, 1)); else counts[i] = (cause, counts[i].n + 1);
        }
        if (counts.Count == 0) return "";
        string until = FarmUntilSummary(recs, me.Now);
        return string.Join(", ", counts.ConvertAll(c => $"{c.cause} {c.n}칸")) + (until == "" ? "" : "; " + until);
    }

    static string FarmActFromKey(string key)
    {
        if (string.IsNullOrEmpty(key) || !key.StartsWith("farm:", StringComparison.Ordinal)) return "";
        int end = key.IndexOf(':', 5);
        if (end <= 5) return "";
        string act = key.Substring(5, end - 5);
        return act == "plant" || act == "hoe" || act == "water" || act == "harvest" || act == "fill" ? act : "";
    }

    // Matches explicit coordinate where forms (tile:, rect:, region:) only; empty or "farm" returns false.
    public static bool TileInCoordWhere(int x, int y, string where)
    {
        if (!HasFarmCoordWhere(where)) return false;
        if (where.StartsWith("tile:", StringComparison.Ordinal))
        {
            var p = where.Substring(5).Split(',');
            return p.Length == 2 && int.TryParse(p[0], out int tx) && int.TryParse(p[1], out int ty) && tx == x && ty == y;
        }
        if (where.StartsWith("rect:", StringComparison.Ordinal))
        {
            var p = where.Substring(5).Split(',');
            if (p.Length != 4 || !int.TryParse(p[0], out int x1) || !int.TryParse(p[1], out int y1)
                || !int.TryParse(p[2], out int x2) || !int.TryParse(p[3], out int y2)) return false;
            return x >= Math.Min(x1, x2) && x <= Math.Max(x1, x2) && y >= Math.Min(y1, y2) && y <= Math.Max(y1, y2);
        }
        if (where.StartsWith("region:", StringComparison.Ordinal))
        {
            foreach (var seg in where.Substring(7).Split(';'))
            {
                if (string.IsNullOrEmpty(seg)) continue;
                var p = seg.Split(',');
                if (p.Length == 2 && int.TryParse(p[0], out int rx) && int.TryParse(p[1], out int ry) && rx == x && ry == y) return true;
            }
        }
        return false;
    }

    public static bool TileInCurrentWhere(int x, int y, GoalKind goalKind, string goalWhere, IEnumerable<(GoalKind kind, string where)> planSteps = null)
    {
        if (goalKind == GoalKind.Farm && TileInCoordWhere(x, y, goalWhere)) return true;
        if (planSteps != null)
        {
            foreach (var s in planSteps)
                if (s.kind == GoalKind.Farm && TileInCoordWhere(x, y, s.where)) return true;
        }
        return false;
    }

    // Read-only snapshot of live farm tile failures scoped to the current base or explicit farm where.
    public List<FarmTileFailFact> CollectFarmTileFails(
        float now,
        Func<int, int, bool> inCurrentBase,
        GoalKind goalKind,
        string goalWhere,
        IEnumerable<(GoalKind kind, string where)> planSteps = null,
        Func<int, string> groundNameOf = null)
    {
        var res = new List<FarmTileFailFact>();
        for (int i = 0; i < _live.Count; i++)
        {
            var r = _live[i];
            if (!r.Live || r.Place.Kind != WayPlaceKind.Tile) continue;
            if (!IsFarmTileReason(r.Reason) && r.Reason != WayReason.GroundMismatch) continue;
            float cap = Cap(r);
            if (!float.IsPositiveInfinity(cap) && ReleaseIn(r, now) <= 0f) continue;

            int x = r.Place.X, y = r.Place.Y;
            bool inWhere = TileInCurrentWhere(x, y, goalKind, goalWhere, planSteps);
            if (!inWhere && (inCurrentBase == null || !inCurrentBase(x, y))) continue;

            string act = r.Reason == WayReason.GroundMismatch
                ? "plant"
                : r.Reason == WayReason.NoStand ? FarmActFromKey(r.Place.Key) : (r.Sub ?? "");
            string seedId = r.Reason == WayReason.GroundMismatch ? (r.Sub ?? "") : "";
            int groundId = r.Reason == WayReason.GroundMismatch && r.Ev.Grounds != null && r.Ev.Grounds.Length > 0
                ? r.Ev.Grounds[0].ground : -1;
            string groundName = groundId >= 0 && groundNameOf != null ? (groundNameOf(groundId) ?? "") : "";

            res.Add(new FarmTileFailFact
            {
                X = x,
                Y = y,
                Reason = r.Reason,
                Act = act,
                SeedId = seedId,
                GroundName = groundName,
                Count = r.Count,
                LastUnix = r.LastUnix,
                InCurrentWhere = inWhere,
            });
        }
        return res;
    }
}

public sealed class FarmGroundGate
{
    int _rev = int.MinValue;
    int _attempt = int.MinValue;
    readonly HashSet<string> _keys = new HashSet<string>(StringComparer.Ordinal);
    public bool TryMark(int rev, int attempt, string key)
    {
        if (_rev != rev || _attempt != attempt) { _rev = rev; _attempt = attempt; _keys.Clear(); }
        return _keys.Add(key ?? "");
    }
    public void Clear() { _rev = int.MinValue; _attempt = int.MinValue; _keys.Clear(); }
}
