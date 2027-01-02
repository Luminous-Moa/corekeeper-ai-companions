// AIAvoidZones — places the upper LLM tells the field side to avoid. Unity-free (Tools/core-tests, group AV).
//
// The plan answer's "avoid": [{"at": "<place>", "r": <tiles>, "why": "<text>"}] replaces the whole list; [] clears it;
// left out (or null) = unchanged. Entries expire automatically after AIAvoidList.ExpireSeconds (30 min) and main-base
// coordinates are rejected. Pathfinding adds AvoidDetourCost inside zones (0 when escaping outward). Field filtering
// blocks non-destination choices inside/within GeneralMarginTiles or crossing a zone, while keeping explicit destination
// progress choices only when no outside progress alternative exists.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class AvoidZone
{
    public string At = "";    // the place as written back (AIPlaces.Format)
    public int X, Y, R;       // its tile and radius (tiles)
    public string Why = "";
    public long SetUnix;      // when the upper LLM set it (unix seconds)
}

// One character's avoid list (per world).
public sealed class AIAvoidList
{
    public const long ExpireSeconds = 1800L;
    private readonly List<AvoidZone> _zones = new List<AvoidZone>();
    public IReadOnlyList<AvoidZone> Zones => _zones;
    public int Count => _zones.Count;
    public void Clear() => _zones.Clear();
    public void Load(IEnumerable<AvoidZone> zones) { _zones.Clear(); if (zones != null) _zones.AddRange(zones); }

    // Replace the whole list. A zone with the same place and radius keeps its first SetUnix even if why changed.
    public string Replace(List<AvoidZone> next, long nowUnix)
    {
        next = next ?? new List<AvoidZone>();
        string before = Text();
        var old = new List<AvoidZone>(_zones);
        _zones.Clear();
        foreach (var z in next)
        {
            var same = old.Find(o => o.At == z.At && o.R == z.R);
            _zones.Add(new AvoidZone { At = z.At, X = z.X, Y = z.Y, R = z.R, Why = z.Why ?? "", SetUnix = same != null && same.SetUnix > 0 ? same.SetUnix : nowUnix });
        }
        string after = Text();
        return before == after ? "" : $"{(before == "" ? "없음" : before)} -> {(after == "" ? "없음" : after)}";
    }

    // Removes zones whose age reached expireSeconds and returns the removed zones in list order.
    public List<AvoidZone> PruneExpired(long nowUnix, long expireSeconds = ExpireSeconds)
    {
        var removed = new List<AvoidZone>();
        if (expireSeconds <= 0) return removed;
        for (int i = _zones.Count - 1; i >= 0; i--)
        {
            var z = _zones[i];
            if (z.SetUnix <= 0 || nowUnix - z.SetUnix >= expireSeconds)
            {
                removed.Add(z);
                _zones.RemoveAt(i);
            }
        }
        removed.Reverse();
        return removed;
    }

    // Removes zones matching the predicate and returns them in list order.
    public List<AvoidZone> PruneWhere(Func<AvoidZone, bool> match)
    {
        var removed = new List<AvoidZone>();
        if (match == null) return removed;
        for (int i = _zones.Count - 1; i >= 0; i--)
        {
            if (match(_zones[i]))
            {
                removed.Add(_zones[i]);
                _zones.RemoveAt(i);
            }
        }
        removed.Reverse();
        return removed;
    }

    public string Text()
    {
        var parts = new List<string>();
        foreach (var z in _zones) parts.Add($"{z.At} r{z.R}{(z.Why == "" ? "" : " (" + z.Why + ")")}");
        return string.Join(", ", parts);
    }

    // The report's "avoid": [{"at","r","why","set_ago_s"}] — [] when there is none.
    public string ReportJson(long nowUnix, Func<string, string> esc) => ReportJson(_zones, nowUnix, esc);

    public static string ReportJson(IReadOnlyList<AvoidZone> zones, long nowUnix, Func<string, string> esc)
    {
        if (zones == null || zones.Count == 0) return "[]";
        var sb = new StringBuilder("[");
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"at\":\"{esc(z.At)}\",\"r\":{z.R},\"why\":\"{esc(z.Why)}\",\"set_ago_s\":{Math.Max(0L, nowUnix - z.SetUnix)}}}");
        }
        return sb.Append(']').ToString();
    }

    public static List<AvoidZone> Valid(List<AvoidInput> next, out List<AvoidDrop> dropped)
        => Valid(next, out dropped, null);

    // Keep entries with a tile, positive integer radius, and outside the main base; invalid entries are returned in order.
    public static List<AvoidZone> Valid(List<AvoidInput> next, out List<AvoidDrop> dropped, Func<int, int, bool> isInBase)
    {
        var ok = new List<AvoidZone>(); dropped = new List<AvoidDrop>();
        foreach (var e in next ?? new List<AvoidInput>())
        {
            string at = e?.At == null ? null : e.At.Trim();
            if (e == null || string.IsNullOrEmpty(at)) { dropped.Add(new AvoidDrop(at, AvoidDropKind.NoAt, e?.R ?? 0)); continue; }
            if (!AIPlaces.Read(at, out var r, out PlaceError perr)) { dropped.Add(new AvoidDrop(at, AvoidDropKind.Place, e.R, perr)); continue; }
            if (!r.HasTile && r.Kind != "core") { dropped.Add(new AvoidDrop(at, AvoidDropKind.NoTile, e.R)); continue; }
            if (e.R < 1) { dropped.Add(new AvoidDrop(at, AvoidDropKind.BadRadius, e.R)); continue; }
            if (isInBase != null && isInBase(r.X, r.Y)) { dropped.Add(new AvoidDrop(at, AvoidDropKind.InBase, e.R)); continue; }
            string norm = AIPlaces.Format(r);
            if (ok.Exists(z => z.At == norm)) { dropped.Add(new AvoidDrop(at, AvoidDropKind.Duplicate, e.R)); continue; }
            ok.Add(new AvoidZone { At = norm, X = r.X, Y = r.Y, R = e.R, Why = e.Why ?? "" });
        }
        return ok;
    }

    // The entries left out, as the model reads them: the place as written and why.
    public static string DropText(IReadOnlyList<AvoidDrop> dropped)
    {
        if (dropped == null || dropped.Count == 0) return "";
        var parts = new string[dropped.Count];
        for (int i = 0; i < dropped.Count; i++)
        {
            var d = dropped[i];
            switch (d.Kind)
            {
                case AvoidDropKind.NoAt: parts[i] = "?(at 없음)"; break;
                case AvoidDropKind.Place: parts[i] = $"{d.At}({AIPlaces.ErrorText(d.PlaceError)})"; break;
                case AvoidDropKind.NoTile: parts[i] = $"{d.At}(칸이 있는 장소가 아님: tile:x,y·ore:/station:/chest:/pot:<ID>@x,y·water:x,y·core)"; break;
                case AvoidDropKind.BadRadius: parts[i] = $"{d.At}(r은 양의 정수)"; break;
                case AvoidDropKind.InBase: parts[i] = $"{d.At}(본 기지 안쪽은 피할 곳으로 지정할 수 없음)"; break;
                default: parts[i] = $"{d.At}(중복)"; break;
            }
        }
        return string.Join(", ", parts);
    }
}

public enum AvoidDropKind { NoAt, Place, NoTile, BadRadius, Duplicate, InBase }

// One entry of an answer's "avoid" left out: the place as written (trimmed; null when none), why, its radius and, when the place
// could not be read, what of it.
public sealed class AvoidDrop
{
    public string At { get; }
    public AvoidDropKind Kind { get; }
    public int R { get; }
    public PlaceError PlaceError { get; }
    public AvoidDrop(string at, AvoidDropKind kind, int r, PlaceError placeError = null) { At = at; Kind = kind; R = r; PlaceError = placeError; }
}

// 기록 쪽 엮기 M2 L8 (2026-11-15, design work/2026-11/2026-11-15-기억앞단-전호출 5-1): what one change of the list did, zone by
// zone, for the avoid_set / avoid_clear events of the experience record (avoid-zones.json keeps only the zones in force:
// a zone taken off leaves no trace there). A place is one zone (Valid keeps one entry per place):
//   - a place not in the list before: avoid_set;
//   - a place in both whose radius or why changed: avoid_set with was {r, why};
//   - a place no longer in the list: avoid_clear (Old: the zone as it was, its set time included).
// The same place, radius and why again is no change (Replace keeps its set time).
public sealed class AvoidChange
{
    public const string SetKind = "avoid_set", ClearKind = "avoid_clear";
    public string Kind = "";
    public AvoidZone Zone;   // set: the zone now; clear: the zone taken off
    public AvoidZone Was;    // set over an older zone of the same place: that one; else null

    public static List<AvoidChange> Diff(IList<AvoidZone> before, IList<AvoidZone> after)
    {
        var l = new List<AvoidChange>();
        before = before ?? new List<AvoidZone>(); after = after ?? new List<AvoidZone>();
        foreach (var z in after)
        {
            AvoidZone o = null; foreach (var b in before) if (b.At == z.At) { o = b; break; }
            if (o == null) l.Add(new AvoidChange { Kind = SetKind, Zone = z });
            else if (o.R != z.R || (o.Why ?? "") != (z.Why ?? "")) l.Add(new AvoidChange { Kind = SetKind, Zone = z, Was = o });
        }
        foreach (var b in before)
        {
            bool kept = false; foreach (var z in after) if (z.At == b.At) { kept = true; break; }
            if (!kept) l.Add(new AvoidChange { Kind = ClearKind, Zone = b });
        }
        return l;
    }

    // The event's d. Times (user decision "시간도 무조건 남겨야 해"): the event line has t (unix) and play; d adds clock (the
    // local ISO time of the change), set (unix: when the zone was set — now for a new one) and, for a clear, held_s (how
    // long it was in force). zones: how many zones the list has after the change; report: the plan report it answered.
    // spot: the d parts of where the character stood and who was near (,"me":[x,y],"with":[…]).
    public static string Json(AvoidChange c, int zonesAfter, int report, long nowUnix, string clock, string spot = "")
    {
        var z = c.Zone ?? new AvoidZone();
        bool tile = AIPlaces.Parse(z.At ?? "", out var pr, out _) && pr.HasTile;
        var sb = new StringBuilder();
        sb.Append("{\"at\":").Append(ExpJson.S(z.At));
        if (tile) sb.Append(",\"tile\":[").Append(z.X).Append(',').Append(z.Y).Append(']');
        sb.Append(",\"r\":").Append(z.R).Append(",\"why\":").Append(ExpJson.S(z.Why));
        sb.Append(",\"set\":").Append(z.SetUnix.ToString(CultureInfo.InvariantCulture));
        if (c.Kind == ClearKind) sb.Append(",\"held_s\":").Append(Math.Max(0L, nowUnix - z.SetUnix).ToString(CultureInfo.InvariantCulture));
        if (c.Was != null) sb.Append(",\"was\":{\"r\":").Append(c.Was.R).Append(",\"why\":").Append(ExpJson.S(c.Was.Why)).Append(",\"set\":").Append(c.Was.SetUnix.ToString(CultureInfo.InvariantCulture)).Append('}');
        sb.Append(",\"zones\":").Append(zonesAfter).Append(",\"report\":").Append(report).Append(",\"clock\":").Append(ExpJson.S(clock ?? "")).Append(spot);
        return sb.Append('}').ToString();
    }
}

// avoid-zones.json: {"version":1,"zones":[{"at":"tile:54,5","x":54,"y":5,"r":6,"why":"…","set":1762650000}]}. A missing,
// unreadable or other-version file means no zones.
public static class AvoidStore
{
    public const int Version = 1;
    public const string FileName = "avoid-zones.json";

    // B13 세 번째 실기 (HEAD 2026-11-25): the attach snapshot's avoid part from the file itself, read only — for a member whose
    // planner has not read its list yet (held the whole play: 'avoid zones not read yet'), the zones the planner would load
    // (AIPlanner.AvoidSync: TryRead, Load as is). text null (no file) or unreadable: no zones, as the planner. The planner's
    // own load order is not touched (no AvoidSync call).
    public static AIMemSnapshot Snapshot(string text, long utc)
    {
        var s = new AIMemSnapshot { Part = "avoid", Utc = utc };
        if (text != null && TryRead(text, out var zones))
            foreach (var z in zones)
            {
                bool tile = AIPlaces.Parse(z.At ?? "", out var pr, out _) && pr.HasTile;
                s.Zones.Add(new AIMemSnapshot.Zone { At = z.At, X = z.X, Y = z.Y, HasTile = tile, R = z.R, Why = z.Why ?? "", Set = z.SetUnix });
            }
        return s;
    }

    public static string Write(IEnumerable<AvoidZone> zones)
    {
        var parts = new List<string>();
        foreach (var z in zones ?? new List<AvoidZone>())
            parts.Add($"{{\"at\":{ExpJson.S(z.At)},\"x\":{z.X},\"y\":{z.Y},\"r\":{z.R},\"why\":{ExpJson.S(z.Why)},\"set\":{z.SetUnix.ToString(CultureInfo.InvariantCulture)}}}");
        return "{\"version\":" + Version + ",\"zones\":[" + string.Join(",", parts) + "]}";
    }

    public static bool TryRead(string text, out List<AvoidZone> zones)
    {
        zones = new List<AvoidZone>();
        if (string.IsNullOrWhiteSpace(text)) return false;
        Dictionary<string, object> d;
        try { d = ExpJson.Parse(text) as Dictionary<string, object>; } catch { return false; }
        if (d == null || !(d.TryGetValue("version", out var v) && v is double ver && ver == Version)) return false;
        if (!(d.TryGetValue("zones", out var zv) && zv is List<object> list)) return false;
        foreach (var x in list)
        {
            var e = x as Dictionary<string, object>;
            if (e == null || !(e.TryGetValue("at", out var a) && a is string at) || !(e.TryGetValue("r", out var rv) && rv is double r) || r < 1 || r != Math.Floor(r))
            { zones.Clear(); return false; }
            if (!AIPlaces.Parse(at, out var pr, out _) || (!pr.HasTile && pr.Kind != "core")) { zones.Clear(); return false; }
            zones.Add(new AvoidZone { At = AIPlaces.Format(pr), X = pr.X, Y = pr.Y, R = (int)r, Why = ExpJson.GetS(e, "why"), SetUnix = ExpJson.GetL(e, "set") });
        }
        return true;
    }
}

// One option as the avoid rule sees it.
public sealed class AvoidRow
{
    public string kind = "", label = "";
    public bool hasTile;       // the option has a destination tile (x, y)
    public int x, y;
    public bool progress;      // the builder marked it as moving the current goal forward
    public bool headedGrave;   // the own grave this member is heading to (its recovery step, or its active escort's grave)
    public IReadOnlyList<(int x, int y)> route;
    public bool removed;       // out: left out
    public string note = "";   // out: the fact appended to a kept option inside a zone ("" none)
}

public static class AIAvoidRules
{
    public const int GeneralMarginTiles = 3;
    public const int AvoidDetourCost = AIWayRules.AvoidDetourCost;

    // The options with a destination judged by the rule (the walk to an enemy, "dig" labelled "적 …", is a combat approach).
    public static readonly string[] MoveKinds = { "dig", "explore", "travel_turn", "mine", "break", "root", "pickup", "gather_group", "grave", "hoe_tile" };
    public const string EnemyLabel = "적 ";
    public static bool Judged(AvoidRow r) => r != null && r.hasTile && Array.IndexOf(MoveKinds, r.kind ?? "") >= 0
        && !(r.kind == "dig" && (r.label ?? "").StartsWith(EnemyLabel, StringComparison.Ordinal));

    public static bool Inside(AvoidZone z, int x, int y) { long dx = x - z.X, dy = y - z.Y; return dx * dx + dy * dy <= (long)z.R * z.R; }

    static float Dist(float ax, float ay, float bx, float by)
        => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    static float SegDist(float ax, float ay, float bx, float by, float px, float py)
    {
        float dx = bx - ax, dy = by - ay, l = dx * dx + dy * dy;
        float t = l < 1e-6f ? 0f : Math.Max(0f, Math.Min(1f, ((px - ax) * dx + (py - ay) * dy) / l));
        return Dist(ax + t * dx, ay + t * dy, px, py);
    }

    // Returns the first avoid zone entered (endpoint within r + extraMargin) or crossed (polyline or straight segment within r),
    // allowing strictly outward escape moves when already inside r + extraMargin.
    public static AvoidZone CrossedZone(IReadOnlyList<AvoidZone> zones, float meX, float meY, int rowX, int rowY, int extraMargin, IReadOnlyList<(int x, int y)> route = null)
    {
        if (zones == null || zones.Count == 0) return null;
        int margin = Math.Max(0, extraMargin);
        for (int zi = 0; zi < zones.Count; zi++)
        {
            var z = zones[zi];
            float effR = z.R + margin;
            float dMe = Dist(meX, meY, z.X, z.Y);
            if (dMe <= effR)
            {
                if (Dist(rowX, rowY, z.X, z.Y) <= dMe) return z;
                if (route != null && route.Count >= 2)
                {
                    var end = route[route.Count - 1];
                    if (Dist(end.x, end.y, z.X, z.Y) <= dMe) return z;
                    float innerLimit = dMe - 1f;
                    if (innerLimit > 0f)
                    {
                        if (SegDist(meX, meY, route[0].x, route[0].y, z.X, z.Y) < innerLimit) return z;
                        for (int i = 0; i < route.Count - 1; i++)
                            if (SegDist(route[i].x, route[i].y, route[i + 1].x, route[i + 1].y, z.X, z.Y) < innerLimit) return z;
                    }
                }
                else if (dMe > 1f && SegDist(meX, meY, rowX, rowY, z.X, z.Y) < dMe - 1f)
                {
                    return z;
                }
                continue;
            }
            if (Dist(rowX, rowY, z.X, z.Y) <= effR) return z;
            if (route != null && route.Count >= 2)
            {
                var end = route[route.Count - 1];
                if (Dist(end.x, end.y, z.X, z.Y) <= effR) return z;
                if (SegDist(meX, meY, route[0].x, route[0].y, z.X, z.Y) <= z.R) return z;
                for (int i = 0; i < route.Count - 1; i++)
                    if (SegDist(route[i].x, route[i].y, route[i + 1].x, route[i + 1].y, z.X, z.Y) <= z.R) return z;
            }
            else
            {
                if (SegDist(meX, meY, rowX, rowY, z.X, z.Y) <= z.R) return z;
            }
        }
        return null;
    }

    public static string Fact(AvoidZone z) => $" (상위가 피하라고 한 곳: {(z.Why == "" ? "까닭 없음" : z.Why)} — {z.At} 반경 {z.R}칸 안)";

    // Filters move/goal options against avoid zones using polyline/segment crossings and GeneralMarginTiles
    // for non-destination choices; explicit destination progress rows are kept only when the destination tile
    // itself is inside the zone and no outside progress alternative exists. The grave being headed to is always kept.
    public static string Apply(List<AvoidRow> rows, IReadOnlyList<AvoidZone> zones, float meX, float meY, bool destStep = false)
    {
        if (rows == null || zones == null || zones.Count == 0) return "";
        bool outsideAny = false, outsideProgress = false;
        var inside = new List<(AvoidRow row, AvoidZone zone)>();
        foreach (var r in rows)
        {
            if (!Judged(r)) continue;
            AvoidZone z = CrossedZone(zones, meX, meY, r.x, r.y, destStep ? 0 : GeneralMarginTiles, r.route);
            if (z == null) { outsideAny = true; if (r.progress) outsideProgress = true; continue; }
            inside.Add((r, z));
        }
        if (inside.Count == 0) return "";
        int dropped = 0, kept = 0;
        foreach (var (r, z) in inside)
        {
            bool keep = r.headedGrave || (destStep && r.progress && !outsideProgress && Inside(z, r.x, r.y));
            if (keep) { r.note = Fact(z); kept++; }
            else { r.removed = true; dropped++; }
        }
        return $"inside avoid zones: left out {dropped}, kept with the fact {kept} (outside: move {(outsideAny ? "yes" : "no")}, goal {(outsideProgress ? "yes" : "no")})";
    }
}
