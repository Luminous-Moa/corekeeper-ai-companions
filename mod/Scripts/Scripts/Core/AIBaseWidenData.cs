// AIBaseWidenData — 기지 넓히기 1차 X1 (plan-6 3.1 '새 필드', 3.5 · 3.6 · 3.7 · 3.9; 4.2 X1): the saved fields of a widen job after its
// dig (seal → door → edge → store) and the record's door_wait · door_store. Unity-free: core-tests BASEWIDEN2.
//   On BasePlanDig (AIBasePlanData.cs): phase (dig when absent), the snapshot made with the job (area · base0 · rim0, exits0 · parts0),
//   opened, seal_short, block_chest, lost_doors, part_doors, door_start, door_tried, pulls, left_open, fails, reseal, resealed, fail_unix
//   and phase_unix · phase_said (when the phase began / its 30 min notice said — the clock's edge 5 min, store 10 min, seal notice),
//   doors_judged (X2, HEAD 2026-11-19: lost_doors · part_doors judged once at the seal's start — kept even when both came out empty).
//   Every field is written only when set: a file with none of them reads and writes back the same bytes (put_back as it was).
//   A new field out of shape is kept as read (the job's Extra, written back) and the job is Broken (not written): the steps after dig
//   cannot be counted on it (plan-6 3.1 '저장 필드 깨짐' → seal_fail after 30 min). An old build keeps every field it does not know
//   (AIBasePlanSet.Dig's Extra — the same lines in 531d87a8).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>A door the job saw when made (exits0: an exit door between the base and the outside; parts0: a partition door inside).</summary>
public sealed class WidenDoor
{
    public int X, Y;
    public bool EW;                 // the passage runs east-west (its sides are north and south)
    public int AX, AY, OX, OY;      // exits0: the passage tile inside (a, in B0) and outside (o); parts0: the two passage tiles
    public string Owner = "", Item = "";   // owner: "ai" (a member's own door, owndoor) · "host" (door); item: the ObjectID name
    public Dictionary<string, object> Extra;
}

/// <summary>plan-6 3.5: an exit lost by the dig (fell · side · inside), judged once at the seal's start.</summary>
public sealed class WidenLostDoor
{
    public const string Fell = "fell", Side = "side", Inside = "inside";
    public const string Pending = "pending", Hung = "hung", Kept = "kept", Shared = "shared", Open = "open";
    public static readonly string[] Ends = { Hung, Kept, Shared, Open };
    public int EX, EY;
    public string Kind = Fell, State = Pending, Src = "", Holder = "";
    public bool HasSpot; public int SX, SY; public bool SpotEW; public int AX, AY, OX, OY;   // the new door spot, its axis, inside a / outside o
    public bool HasKeep; public int KX, KY;                                                  // side: o kept open
    public readonly List<(int x, int y)> Make = new List<(int x, int y)>();                  // X14 (HEAD 2026-11-19): the spot's side tiles the seal walls to make it one door wide
    public int Fails;
    public Dictionary<string, object> Extra;
    public bool Ended => Array.IndexOf(Ends, State) >= 0;
}

/// <summary>plan-6 3.6: a partition door whose side wall the dig took (judged once at the seal's start).</summary>
public sealed class WidenPartDoor
{
    public const string Pending = "pending", Picked = "picked", Used = "used", Stored = "stored", Gone = "gone", Left = "left";
    public static readonly string[] Ends = { Picked, Used, Stored, Gone, Left };
    public int X, Y;
    public string Item = "", State = Pending, Holder = "";
    public bool HasUsedAt; public int UX, UY;
    public bool HasSpot; public int SX, SY;   // 2차 (답1): the design's door spot — null in 1차
    public Dictionary<string, object> Extra;
    public bool Ended => Array.IndexOf(Ends, State) >= 0;
}

public sealed class WidenPull { public int UX, UY, NX, NY; public Dictionary<string, object> Extra; }          // a pulled wall at u for n
public sealed class WidenLeftOpen { public int X, Y; public string Why = ""; public Dictionary<string, object> Extra; }
public sealed class WidenFail { public int X, Y, N; public Dictionary<string, object> Extra; }

/// <summary>plan-6 3.7: an exit door spot left open (no door to hang) — the record keeps it after the job is done.</summary>
public sealed class WidenDoorWait
{
    public int X, Y; public bool EW; public int AX, AY, OX, OY;
    public string Item = "", Dig = "", Holder = "";
    public string Craft = "";   // X15 (HEAD 2026-11-19): after the one full look — "judge" · "want" (a member to make it) · "never" (told once) · "goal:<member>"
    public long CraftAt;   // review-impl2 꼭C: when the craft state last changed (a goal given, the goal seen gone, judged never) — 0 in an older file
    public int CraftN;     // review-impl2 꼭C: the craft goals given (at most AIBaseWiden.CraftTries; a never judged again with a station: from 0)
    public long Unix, NextUnix, LookStart;
    public int Step, Fails;
    public readonly List<string> Skip = new List<string>();
    public readonly List<(int x, int y)> Tried = new List<(int x, int y)>();
    public Dictionary<string, object> Extra;
}

/// <summary>plan-6 3.9 (review-plan6 하1): a leftover door a member still has to put in a chest.</summary>
public sealed class WidenDoorStore { public string Member = "", Item = "", Dig = ""; public int N; public long Unix; public Dictionary<string, object> Extra; }

public static class WidenJson
{
    public static readonly string[] DigKeys = { "phase", "phase_unix", "phase_said", "area", "base0", "rim0", "exits0", "parts0", "opened", "seal_short", "block_chest",
        "lost_doors", "part_doors", "door_start", "door_tried", "pulls", "left_open", "fails", "reseal", "resealed", "fail_unix", "doors_judged" };
    public static readonly string[] Phases = { AIBaseWiden.PhDig, AIBaseWiden.PhSeal, AIBaseWiden.PhDoor, AIBaseWiden.PhEdge, AIBaseWiden.PhStore };

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string L(long v) => v.ToString(CultureInfo.InvariantCulture);
    static string Tile(int x, int y) => "[" + I(x) + "," + I(y) + "]";
    static string Tiles(List<(int x, int y)> l) { var sb = new StringBuilder("["); for (int i = 0; i < l.Count; i++) sb.Append(i > 0 ? "," : "").Append(Tile(l[i].x, l[i].y)); return sb.Append(']').ToString(); }

    // ------------------------------------------------------------------ write (each only when set; after put_back, before the job's Extra)

    public static void WriteDig(StringBuilder sb, BasePlanDig d)
    {
        if (d.Phase != AIBaseWiden.PhDig) sb.Append(",\"phase\":").Append(ExpJson.S(d.Phase));
        if (d.PhaseUnix != 0) sb.Append(",\"phase_unix\":").Append(L(d.PhaseUnix));
        if (d.PhaseSaid) sb.Append(",\"phase_said\":true");
        if (d.Snap) sb.Append(",\"area\":").Append(AIBasePlanSet.Runs(d.Area)).Append(",\"base0\":").Append(AIBasePlanSet.Runs(d.Base0)).Append(",\"rim0\":").Append(AIBasePlanSet.Runs(d.Rim0));
        if (d.DoorsSnap) { sb.Append(",\"exits0\":"); Doors(sb, d.Exits0, true); sb.Append(",\"parts0\":"); Doors(sb, d.Parts0, false); }
        if (d.Opened.Count > 0) sb.Append(",\"opened\":").Append(AIBasePlanSet.Runs(d.Opened));
        if (d.SealShort > 0) sb.Append(",\"seal_short\":").Append(I(d.SealShort));
        if (d.HasBlockChest) sb.Append(",\"block_chest\":").Append(Tile(d.BlockChestX, d.BlockChestY));
        if (d.LostDoors.Count > 0)
        {
            sb.Append(",\"lost_doors\":[");
            for (int i = 0; i < d.LostDoors.Count; i++)
            {
                var e = d.LostDoors[i];
                sb.Append(i > 0 ? "," : "").Append("{\"e\":").Append(Tile(e.EX, e.EY)).Append(",\"kind\":").Append(ExpJson.S(e.Kind)).Append(",\"state\":").Append(ExpJson.S(e.State));
                if (e.HasSpot) sb.Append(",\"spot\":").Append(Tile(e.SX, e.SY)).Append(",\"spot_ew\":").Append(e.SpotEW ? "true" : "false").Append(",\"a\":").Append(Tile(e.AX, e.AY)).Append(",\"o\":").Append(Tile(e.OX, e.OY));
                if (e.HasKeep) sb.Append(",\"keep\":").Append(Tile(e.KX, e.KY));
                if (e.Make.Count > 0) sb.Append(",\"make\":").Append(Tiles(e.Make));
                if (e.Src != "") sb.Append(",\"src\":").Append(ExpJson.S(e.Src));
                if (e.Fails > 0) sb.Append(",\"fails\":").Append(I(e.Fails));
                if (e.Holder != "") sb.Append(",\"holder\":").Append(ExpJson.S(e.Holder));
                BPJson.Extra(sb, e.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
        if (d.PartDoors.Count > 0)
        {
            sb.Append(",\"part_doors\":[");
            for (int i = 0; i < d.PartDoors.Count; i++)
            {
                var p = d.PartDoors[i];
                sb.Append(i > 0 ? "," : "").Append("{\"d\":").Append(Tile(p.X, p.Y)).Append(",\"item\":").Append(ExpJson.S(p.Item)).Append(",\"state\":").Append(ExpJson.S(p.State));
                if (p.HasUsedAt) sb.Append(",\"used_at\":").Append(Tile(p.UX, p.UY));
                if (p.HasSpot) sb.Append(",\"spot\":").Append(Tile(p.SX, p.SY));
                if (p.Holder != "") sb.Append(",\"holder\":").Append(ExpJson.S(p.Holder));
                BPJson.Extra(sb, p.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
        if (d.DoorStart != 0) sb.Append(",\"door_start\":").Append(L(d.DoorStart));
        if (d.DoorTried.Count > 0) sb.Append(",\"door_tried\":").Append(Tiles(d.DoorTried));
        if (d.Pulls.Count > 0)
        {
            sb.Append(",\"pulls\":[");
            for (int i = 0; i < d.Pulls.Count; i++) { var p = d.Pulls[i]; sb.Append(i > 0 ? "," : "").Append("{\"u\":").Append(Tile(p.UX, p.UY)).Append(",\"for\":").Append(Tile(p.NX, p.NY)); BPJson.Extra(sb, p.Extra); sb.Append('}'); }
            sb.Append(']');
        }
        if (d.LeftOpen.Count > 0)
        {
            sb.Append(",\"left_open\":[");
            for (int i = 0; i < d.LeftOpen.Count; i++) { var p = d.LeftOpen[i]; sb.Append(i > 0 ? "," : "").Append("{\"n\":").Append(Tile(p.X, p.Y)).Append(",\"why\":").Append(ExpJson.S(p.Why)); BPJson.Extra(sb, p.Extra); sb.Append('}'); }
            sb.Append(']');
        }
        if (d.Fails.Count > 0)
        {
            sb.Append(",\"fails\":[");
            for (int i = 0; i < d.Fails.Count; i++) { var p = d.Fails[i]; sb.Append(i > 0 ? "," : "").Append("{\"n\":").Append(Tile(p.X, p.Y)).Append(",\"count\":").Append(I(p.N)); BPJson.Extra(sb, p.Extra); sb.Append('}'); }
            sb.Append(']');
        }
        if (d.Reseal.Count > 0) sb.Append(",\"reseal\":").Append(AIBasePlanSet.Runs(d.Reseal));
        if (d.Resealed) sb.Append(",\"resealed\":true");
        if (d.FailUnix != 0) sb.Append(",\"fail_unix\":").Append(L(d.FailUnix));
        if (d.DoorsJudged) sb.Append(",\"doors_judged\":true");
    }

    static void Doors(StringBuilder sb, List<WidenDoor> l, bool exit)
    {
        sb.Append('[');
        for (int i = 0; i < l.Count; i++)
        {
            var e = l[i];
            sb.Append(i > 0 ? "," : "").Append("{\"x\":").Append(I(e.X)).Append(",\"y\":").Append(I(e.Y)).Append(",\"ew\":").Append(e.EW ? "true" : "false")
              .Append(",\"a\":").Append(Tile(e.AX, e.AY)).Append(",\"o\":").Append(Tile(e.OX, e.OY));
            if (exit) sb.Append(",\"owner\":").Append(ExpJson.S(e.Owner));
            sb.Append(",\"item\":").Append(ExpJson.S(e.Item));
            BPJson.Extra(sb, e.Extra); sb.Append('}');
        }
        sb.Append(']');
    }

    public static void WriteRecord(StringBuilder sb, BasePlanRecord r)
    {
        if (r.DoorWait.Count > 0)
        {
            sb.Append(",\n \"door_wait\":[");
            for (int i = 0; i < r.DoorWait.Count; i++)
            {
                var w = r.DoorWait[i];
                sb.Append(i > 0 ? "," : "").Append("{\"spot\":").Append(Tile(w.X, w.Y)).Append(",\"ew\":").Append(w.EW ? "true" : "false").Append(",\"a\":").Append(Tile(w.AX, w.AY)).Append(",\"o\":").Append(Tile(w.OX, w.OY))
                  .Append(",\"item\":").Append(ExpJson.S(w.Item)).Append(",\"dig\":").Append(ExpJson.S(w.Dig)).Append(",\"unix\":").Append(L(w.Unix)).Append(",\"next_unix\":").Append(L(w.NextUnix))
                  .Append(",\"step\":").Append(I(w.Step)).Append(",\"fails\":").Append(I(w.Fails));
                if (w.Skip.Count > 0) sb.Append(",\"skip\":").Append(ExpJson.Arr(w.Skip));
                if (w.Tried.Count > 0) sb.Append(",\"tried\":").Append(Tiles(w.Tried));
                if (w.LookStart != 0) sb.Append(",\"look_start\":").Append(L(w.LookStart));
                if (w.Holder != "") sb.Append(",\"holder\":").Append(ExpJson.S(w.Holder));
                if (w.Craft != "") sb.Append(",\"craft\":").Append(ExpJson.S(w.Craft));
                if (w.CraftAt != 0) sb.Append(",\"craft_at\":").Append(L(w.CraftAt));
                if (w.CraftN != 0) sb.Append(",\"craft_n\":").Append(I(w.CraftN));
                BPJson.Extra(sb, w.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
        var liveStores = r.DoorStore.FindAll(s => s != null && s.N > 0);
        if (liveStores.Count > 0)
        {
            sb.Append(",\n \"door_store\":[");
            for (int i = 0; i < liveStores.Count; i++)
            {
                var s = liveStores[i];
                sb.Append(i > 0 ? "," : "").Append("{\"member\":").Append(ExpJson.S(s.Member)).Append(",\"item\":").Append(ExpJson.S(s.Item)).Append(",\"n\":").Append(I(s.N))
                  .Append(",\"dig\":").Append(ExpJson.S(s.Dig)).Append(",\"unix\":").Append(L(s.Unix));
                BPJson.Extra(sb, s.Extra); sb.Append('}');
            }
            sb.Append(']');
        }
    }

    // ------------------------------------------------------------------ read

    static bool Num(object o, out int v) => AIBasePlanSet.Num(o, out v);
    static bool Long(object o, out long v) { v = 0; if (!(o is double x) || x != Math.Floor(x)) return false; v = (long)x; return true; }
    static bool TileOf(object o, out int x, out int y) { x = y = 0; return o is List<object> p && p.Count == 2 && Num(p[0], out x) && Num(p[1], out y); }
    static bool TileAt(Dictionary<string, object> d, string k, out int x, out int y) { x = y = 0; return d.TryGetValue(k, out var o) && TileOf(o, out x, out y); }
    static bool TileList(object o, List<(int x, int y)> into)
    {
        if (!(o is List<object> l)) return false;
        foreach (var t in l) { if (!TileOf(t, out int x, out int y)) return false; into.Add((x, y)); }
        return true;
    }
    static bool Str(Dictionary<string, object> d, string k, out string s) { s = ""; if (!d.TryGetValue(k, out var o) || o == null) return true; if (!(o is string x)) return false; s = x; return true; }
    static bool OptBool(Dictionary<string, object> d, string k, out bool b) { b = false; if (!d.TryGetValue(k, out var o) || o == null) return true; if (!(o is bool x)) return false; b = x; return true; }
    static bool OptNum(Dictionary<string, object> d, string k, out int v) { v = 0; return !d.TryGetValue(k, out var o) || o == null || Num(o, out v); }

    /// <summary>The new fields of a dig job: each read alone; one out of shape is kept as read in g.Extra and g.Broken is set.</summary>
    public static void ReadDig(Dictionary<string, object> d, BasePlanDig g, List<string> warn = null)
    {
        foreach (var k in DigKeys)
        {
            if (!d.TryGetValue(k, out var v) || v == null) continue;
            bool ok;
            try { ok = One(k, v, g); } catch { ok = false; }
            if (ok) continue;
            if (g.Extra == null) g.Extra = new Dictionary<string, object>(StringComparer.Ordinal);
            g.Extra[k] = v; g.Broken = true;
            warn?.Add($"digs {g.Id}: {k}가 틀림 — 읽은 그대로 두고 막기 뒤 단계는 계산하지 않음");
        }
        if (g.Broken && g.Phase == AIBaseWiden.PhDig && g.Extra != null && g.Extra.ContainsKey("phase")) g.Phase = AIBaseWiden.PhSeal;   // an unknown phase: after dig (never finished as dig)
    }

    static bool One(string k, object v, BasePlanDig g)
    {
        switch (k)
        {
            case "phase": if (!(v is string ph) || Array.IndexOf(Phases, ph) < 0) return false; g.Phase = ph; return true;
            case "phase_unix": return Long(v, out g.PhaseUnix);
            case "phase_said": if (!(v is bool ps)) return false; g.PhaseSaid = ps; return true;
            case "area": return Runs(v, g.Area, () => g.Snap = true);
            case "base0": return Runs(v, g.Base0, () => g.Snap = true);
            case "rim0": return Runs(v, g.Rim0, () => g.Snap = true);
            case "exits0": return DoorList(v, g.Exits0, () => g.DoorsSnap = true);
            case "parts0": return DoorList(v, g.Parts0, () => g.DoorsSnap = true);
            case "opened": return Runs(v, g.Opened, null);
            case "seal_short": return Num(v, out g.SealShort) && g.SealShort >= 0;
            case "block_chest": if (!TileOf(v, out g.BlockChestX, out g.BlockChestY)) return false; g.HasBlockChest = true; return true;
            case "lost_doors":
            {
                if (!(v is List<object> l)) return false;
                var into = new List<WidenLostDoor>();
                foreach (var o in l)
                {
                    if (!(o is Dictionary<string, object> e) || !TileAt(e, "e", out int ex, out int ey) || !Str(e, "kind", out string kind) || !Str(e, "state", out string st) || !Str(e, "src", out string src)
                        || !Str(e, "holder", out string holder) || !OptNum(e, "fails", out int fails) || !OptBool(e, "spot_ew", out bool sew)) return false;
                    if (kind != WidenLostDoor.Fell && kind != WidenLostDoor.Side && kind != WidenLostDoor.Inside) return false;
                    var x = new WidenLostDoor { EX = ex, EY = ey, Kind = kind, State = st == "" ? WidenLostDoor.Pending : st, Src = src, Holder = holder, Fails = fails, SpotEW = sew,
                                                Extra = BPJson.Unknown(e, "e", "kind", "state", "spot", "spot_ew", "a", "o", "keep", "make", "src", "fails", "holder") };
                    if (e.ContainsKey("spot")) { if (!TileAt(e, "spot", out x.SX, out x.SY) || !TileAt(e, "a", out x.AX, out x.AY) || !TileAt(e, "o", out x.OX, out x.OY)) return false; x.HasSpot = true; }
                    if (e.ContainsKey("keep")) { if (!TileAt(e, "keep", out x.KX, out x.KY)) return false; x.HasKeep = true; }
                    if (e.TryGetValue("make", out var mk) && mk != null && !TileList(mk, x.Make)) return false;
                    into.Add(x);
                }
                g.LostDoors.AddRange(into); return true;
            }
            case "part_doors":
            {
                if (!(v is List<object> l)) return false;
                var into = new List<WidenPartDoor>();
                foreach (var o in l)
                {
                    if (!(o is Dictionary<string, object> e) || !TileAt(e, "d", out int px, out int py) || !Str(e, "item", out string item) || !Str(e, "state", out string st) || !Str(e, "holder", out string holder)) return false;
                    var x = new WidenPartDoor { X = px, Y = py, Item = item, State = st == "" ? WidenPartDoor.Pending : st, Holder = holder, Extra = BPJson.Unknown(e, "d", "item", "state", "used_at", "spot", "holder") };
                    if (e.ContainsKey("used_at")) { if (!TileAt(e, "used_at", out x.UX, out x.UY)) return false; x.HasUsedAt = true; }
                    if (e.ContainsKey("spot")) { if (!TileAt(e, "spot", out x.SX, out x.SY)) return false; x.HasSpot = true; }
                    into.Add(x);
                }
                g.PartDoors.AddRange(into); return true;
            }
            case "door_start": return Long(v, out g.DoorStart);
            case "door_tried": { var l = new List<(int x, int y)>(); if (!TileList(v, l)) return false; g.DoorTried.AddRange(l); return true; }
            case "pulls":
            {
                if (!(v is List<object> l)) return false;
                var into = new List<WidenPull>();
                foreach (var o in l) { if (!(o is Dictionary<string, object> e) || !TileAt(e, "u", out int ux, out int uy) || !TileAt(e, "for", out int nx, out int ny)) return false; into.Add(new WidenPull { UX = ux, UY = uy, NX = nx, NY = ny, Extra = BPJson.Unknown(e, "u", "for") }); }
                g.Pulls.AddRange(into); return true;
            }
            case "left_open":
            {
                if (!(v is List<object> l)) return false;
                var into = new List<WidenLeftOpen>();
                foreach (var o in l) { if (!(o is Dictionary<string, object> e) || !TileAt(e, "n", out int nx, out int ny) || !Str(e, "why", out string why)) return false; into.Add(new WidenLeftOpen { X = nx, Y = ny, Why = why, Extra = BPJson.Unknown(e, "n", "why") }); }
                g.LeftOpen.AddRange(into); return true;
            }
            case "fails":
            {
                if (!(v is List<object> l)) return false;
                var into = new List<WidenFail>();
                foreach (var o in l) { if (!(o is Dictionary<string, object> e) || !TileAt(e, "n", out int nx, out int ny) || !e.TryGetValue("count", out var c) || !Num(c, out int n)) return false; into.Add(new WidenFail { X = nx, Y = ny, N = n, Extra = BPJson.Unknown(e, "n", "count") }); }
                g.Fails.AddRange(into); return true;
            }
            case "reseal": return Runs(v, g.Reseal, null);
            case "resealed": if (!(v is bool rs)) return false; g.Resealed = rs; return true;
            case "fail_unix": return Long(v, out g.FailUnix);
            case "doors_judged": if (!(v is bool dj)) return false; g.DoorsJudged = dj; return true;
        }
        return false;
    }

    static bool Runs(object v, List<(int y, int x0, int x1)> into, Action seen)
    {
        var l = AIBasePlanSet.ReadRunsValue(v);
        if (l == null) return false;
        into.AddRange(l); seen?.Invoke();
        return true;
    }

    static bool DoorList(object v, List<WidenDoor> into, Action seen)
    {
        if (!(v is List<object> l)) return false;
        var got = new List<WidenDoor>();
        foreach (var o in l)
        {
            if (!(o is Dictionary<string, object> e) || !e.TryGetValue("x", out var xo) || !Num(xo, out int x) || !e.TryGetValue("y", out var yo) || !Num(yo, out int y) || !OptBool(e, "ew", out bool ew)
                || !TileAt(e, "a", out int ax, out int ay) || !TileAt(e, "o", out int ox, out int oy) || !Str(e, "owner", out string owner) || !Str(e, "item", out string item)) return false;
            got.Add(new WidenDoor { X = x, Y = y, EW = ew, AX = ax, AY = ay, OX = ox, OY = oy, Owner = owner, Item = item, Extra = BPJson.Unknown(e, "x", "y", "ew", "a", "o", "owner", "item") });
        }
        into.AddRange(got); seen?.Invoke();
        return true;
    }

    /// <summary>The record's door_wait · door_store: an element out of shape is dropped alone with a warning.</summary>
    public static void ReadRecord(Dictionary<string, object> b, BasePlanRecord r, List<string> w, string at)
    {
        if (b.TryGetValue("door_wait", out var dv) && dv != null)
        {
            if (!(dv is List<object> l)) w.Add($"{at}: door_wait가 목록이 아님 — 버림");
            else foreach (var o in l)
            {
                if (!(o is Dictionary<string, object> e) || !TileAt(e, "spot", out int x, out int y) || !OptBool(e, "ew", out bool ew) || !TileAt(e, "a", out int ax, out int ay) || !TileAt(e, "o", out int ox, out int oy)
                    || !Str(e, "item", out string item) || !Str(e, "dig", out string dig) || !Str(e, "holder", out string holder) || !OptNum(e, "step", out int step) || !OptNum(e, "fails", out int fails)
                    || !OptL(e, "unix", out long u) || !OptL(e, "next_unix", out long nu) || !OptL(e, "look_start", out long ls) || !Str(e, "craft", out string craft) || !OptL(e, "craft_at", out long ca) || !OptNum(e, "craft_n", out int cn)) { w.Add($"{at}: door_wait 한 칸이 틀림 — 버림"); continue; }
                var x2 = new WidenDoorWait { X = x, Y = y, EW = ew, AX = ax, AY = ay, OX = ox, OY = oy, Item = item, Dig = dig, Holder = holder, Craft = craft, CraftAt = ca, CraftN = cn, Step = step, Fails = fails, Unix = u, NextUnix = nu, LookStart = ls,
                                             Extra = BPJson.Unknown(e, "spot", "ew", "a", "o", "item", "dig", "unix", "next_unix", "step", "fails", "skip", "tried", "look_start", "holder", "craft", "craft_at", "craft_n") };
                bool bad = false;
                if (e.TryGetValue("skip", out var sk) && sk != null) { if (sk is List<object> sl) foreach (var s in sl) { if (s is string ss) x2.Skip.Add(ss); else bad = true; } else bad = true; }
                if (e.TryGetValue("tried", out var tr) && tr != null && !TileList(tr, x2.Tried)) bad = true;
                if (bad) { w.Add($"{at}: door_wait 한 칸이 틀림 — 버림"); continue; }
                r.DoorWait.Add(x2);
            }
        }
        if (b.TryGetValue("door_store", out var sv) && sv != null)
        {
            if (!(sv is List<object> l)) w.Add($"{at}: door_store가 목록이 아님 — 버림");
            else foreach (var o in l)
            {
                if (!(o is Dictionary<string, object> e) || !Str(e, "member", out string m) || !Str(e, "item", out string item) || !Str(e, "dig", out string dig) || !OptNum(e, "n", out int n) || !OptL(e, "unix", out long u))
                { w.Add($"{at}: door_store 한 칸이 틀림 — 버림"); continue; }
                if (n <= 0) continue;
                r.DoorStore.Add(new WidenDoorStore { Member = m, Item = item, Dig = dig, N = n, Unix = u, Extra = BPJson.Unknown(e, "member", "item", "n", "dig", "unix") });
            }
        }
    }
    static bool OptL(Dictionary<string, object> d, string k, out long v) { v = 0; return !d.TryGetValue(k, out var o) || o == null || Long(o, out v); }
}
