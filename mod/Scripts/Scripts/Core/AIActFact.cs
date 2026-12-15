// AIActFact — the interaction record (Unity-free; Tools/core-tests ACTLOG). An "act" event of events.jsonl says what one action did
// to one target: a failure on a tile (the farm skill's tile failures), a failure over the tiles of a step's range (the farm step's empty
// facts and an area step's end, with the tiles its ground left out), or a ground the ground fix changed. ExpActSum is the per-run sum a
// goal_end carries for each (act, item, where): the ok tiles (a list, capped), the failures counted and the grounds of the ok tiles.
using System;
using System.Collections.Generic;
using System.Text;

public sealed class AIActFact
{
    public const int V = 1;
    public const int MaxCutTiles = 20;   // the range failure's tiles kept on the event; the rest are counted (cut_more)
    public const int MaxActs = 20;       // the failure events of one run; the rest are counted on its goal_end (acts_fail_more)

    public string Act = "", Key = "", Item = "", StepItem = "", Res = "fail";
    public string Second = "";
    public (int id, int x, int y) Way;
    public string TargetType = "", TargetName = "", Where = "";
    public int[] Rect;                   // area: the bounds of the failed tiles (shown only, never judged by)
    public bool HasTile; public int X, Y;
    // tile state (null: not written)
    public string Tileset, Crop, Was;
    public bool? Dug, Wet;
    public List<string> SeedGrounds;
    // range state (< 0 / null: not written)
    public int Empty = -1, SeedsBag = -1, FixLeft = -1, CutMore;
    public Dictionary<string, int> Cut;
    public List<(int x, int y, string ground)> CutTiles;
    public string Why = "", WhyCode = "", Detail = "", Skill = "";
    public bool HasMe; public int MeX, MeY;

    public string ToJson()
    {
        var b = new StringBuilder(256);
        b.Append("{\"v\":").Append(V).Append(",\"act\":").Append(S(Act)).Append(",\"key\":").Append(S(Key)).Append(",\"item\":").Append(S(Item))
         .Append(",\"step_item\":").Append(S(StepItem)).Append(",\"res\":").Append(S(Res));
        if (Act == "cook.put" && Second != "") b.Append(",\"second\":").Append(S(Second));
        b.Append(",\"target\":{\"type\":").Append(S(TargetType)).Append(",\"name\":").Append(S(TargetName)).Append(",\"where\":").Append(S(Where));
        if (Rect != null && Rect.Length == 4) b.Append(",\"rect\":[").Append(Rect[0]).Append(',').Append(Rect[1]).Append(',').Append(Rect[2]).Append(',').Append(Rect[3]).Append(']');
        b.Append('}');
        if (HasTile) b.Append(",\"tile\":[").Append(X).Append(',').Append(Y).Append(']');
        b.Append(",\"state\":{");
        int n0 = b.Length;
        void Sep() { if (b.Length > n0) b.Append(','); }
        if (Way.id > 0) { Sep(); b.Append("\"way_id\":").Append(Way.id).Append(",\"way_at\":[").Append(Way.x).Append(',').Append(Way.y).Append(']'); }
        if (Tileset != null) { Sep(); b.Append("\"tileset\":").Append(S(Tileset)); }
        if (Was != null) { Sep(); b.Append("\"was\":").Append(S(Was)); }
        if (Dug.HasValue) { Sep(); b.Append("\"dug\":").Append(Dug.Value ? "true" : "false"); }
        if (Wet.HasValue) { Sep(); b.Append("\"wet\":").Append(Wet.Value ? "true" : "false"); }
        if (Crop != null) { Sep(); b.Append("\"crop\":").Append(S(Crop)); }
        if (Empty >= 0) { Sep(); b.Append("\"empty\":").Append(Empty); }
        if (SeedsBag >= 0) { Sep(); b.Append("\"seeds_bag\":").Append(SeedsBag); }
        if (Cut != null && Cut.Count > 0)
        {
            Sep(); b.Append("\"cut\":{");
            var keys = new List<string>(Cut.Keys); keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++) b.Append(i == 0 ? "" : ",").Append(S(keys[i])).Append(':').Append(Cut[keys[i]]);
            b.Append('}');
        }
        if (CutTiles != null && CutTiles.Count > 0)
        {
            Sep(); b.Append("\"cut_tiles\":[");
            for (int i = 0; i < CutTiles.Count; i++) b.Append(i == 0 ? "" : ",").Append('[').Append(CutTiles[i].x).Append(',').Append(CutTiles[i].y).Append(',').Append(S(CutTiles[i].ground)).Append(']');
            b.Append(']');
        }
        if (CutMore > 0) { Sep(); b.Append("\"cut_more\":").Append(CutMore); }
        if (SeedGrounds != null) { Sep(); b.Append("\"seed_grounds\":["); for (int i = 0; i < SeedGrounds.Count; i++) b.Append(i == 0 ? "" : ",").Append(S(SeedGrounds[i])); b.Append(']'); }
        if (FixLeft >= 0) { Sep(); b.Append("\"fix_left\":").Append(FixLeft); }
        b.Append('}');
        b.Append(",\"why\":").Append(S(Why)).Append(",\"why_code\":").Append(S(WhyCode));
        if (!string.IsNullOrEmpty(Detail)) b.Append(",\"detail\":").Append(S(Detail));
        if (!string.IsNullOrEmpty(Skill)) b.Append(",\"skill\":").Append(S(Skill));
        if (HasMe) b.Append(",\"me\":[").Append(MeX).Append(',').Append(MeY).Append(']');
        return b.Append('}').ToString();
    }

    /// <summary>An item key without its variation tail (HeartBerrySeed#v0 -> HeartBerrySeed); "" for none.</summary>
    public static string ItemName(string itemKey)
    {
        if (string.IsNullOrEmpty(itemKey)) return "";
        int i = itemKey.IndexOf("#v", StringComparison.Ordinal);
        return i < 0 ? itemKey : itemKey.Substring(0, i);
    }

    /// <summary>The tiles a ground left out, kept to those inside the step's range (inStep: the step's own where and the goal's bound,
    /// the filter the step's choice of tiles uses): the count inside, the count per ground, the first MaxCutTiles of them and how many
    /// more. A tile outside the step is no failure of this step.</summary>
    public static int RangeCut(IList<(int x, int y, string ground)> leftOut, Func<int, int, bool> inStep, out Dictionary<string, int> cut, out List<(int x, int y, string ground)> tiles, out int more)
    {
        cut = new Dictionary<string, int>(StringComparer.Ordinal); tiles = new List<(int, int, string)>(); more = 0;
        int n = 0;
        if (leftOut == null) return 0;
        foreach (var t in leftOut)
        {
            if (inStep != null && !inStep(t.x, t.y)) continue;
            n++;
            string g = t.ground ?? "";
            cut[g] = (cut.TryGetValue(g, out int c) ? c : 0) + 1;
            if (tiles.Count < MaxCutTiles) tiles.Add(t); else more++;
        }
        return n;
    }

    /// <summary>Whether a range is a failure to record: an area step's end (code "area_done") with a tile of the area left out for its
    /// ground; else the empty step's code by EmptyIsFail over the tiles of the step's range left out (RangeCut). The tiles left out
    /// (cut, tiles, more) belong to a failure for the ground only ("0", "area_done"); a step that cannot be done for another cause
    /// ("tool", "nocan", "noplot" …) carries none.</summary>
    public static bool RangeFails(string code, IList<(int x, int y, string ground)> leftOut, Func<int, int, bool> inRange, out Dictionary<string, int> cut, out List<(int x, int y, string ground)> tiles, out int more)
    {
        if (code != "0" && code != "area_done") { RangeCut(null, null, out cut, out tiles, out more); return EmptyIsFail(code, 0); }
        int n = RangeCut(leftOut, inRange, out cut, out tiles, out more);
        return code == "area_done" ? n > 0 : EmptyIsFail(code, n);
    }

    // Whether an empty farm step's code is a failure to record: the step cannot be done ("noplot", "tool", "nocan", "nowater", "noway",
    // "away"), or nothing is left to do while tiles of the step's range were left out for their ground ("0" with cut > 0). Nothing to do
    // now ("0", "0:unknown", "0:late" with no cut tile) and a full can ("full") are none. (AIFarmPlotOrder.EmptyIsFail says the same.)
    public static bool EmptyIsFail(string code, int cut) =>
        code == "noplot" || code == "tool" || code == "nocan" || code == "nowater" || code == "noway" || code == "away" || code == "0" && cut > 0;

    /// <summary>A farm skill's own end is recorded as a failure only when it failed at its start (before it ever ran: no tile tried), with
    /// no tile failure and no summary of a run; a run that stopped later (a down, an error, a lost tool) is not a farm failure.</summary>
    public static bool StartFailure(bool failed, bool ran, bool summarized, int tileFailures) => failed && !ran && !summarized && tileFailures == 0;

    /// <summary>The ok act of a ground the ground fix turned (was -> now); null when nothing changed (now empty or the same).</summary>
    public static AIActFact GroundFix(int x, int y, string was, string now)
    {
        if (string.IsNullOrEmpty(now) || now == was) return null;
        return new AIActFact { Act = "farm.groundfix", Res = "ok", TargetType = "tile", TargetName = "밭 바닥", HasTile = true, X = x, Y = y, Tileset = now, Was = was ?? "", Why = $"{was}→{now}", WhyCode = "groundfix" };
    }

    /// <summary>The bounds [minX, minY, maxX, maxY] of the tiles; null for none.</summary>
    public static int[] Bounds(IList<(int x, int y, string ground)> tiles)
    {
        if (tiles == null || tiles.Count == 0) return null;
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var t in tiles) { x0 = Math.Min(x0, t.x); y0 = Math.Min(y0, t.y); x1 = Math.Max(x1, t.x); y1 = Math.Max(y1, t.y); }
        return new[] { x0, y0, x1, y1 };
    }

    internal static string S(string s)
    {
        var b = new StringBuilder((s?.Length ?? 0) + 2).Append('"');
        foreach (char c in s ?? "")
            switch (c)
            {
                case '\\': b.Append("\\\\"); break;
                case '"': b.Append("\\\""); break;
                case '\n': b.Append("\\n"); break;
                case '\r': b.Append("\\r"); break;
                case '\t': b.Append("\\t"); break;
                default: b.Append(c < 0x20 ? ' ' : c); break;
            }
        return b.Append('"').ToString();
    }
}

// One (act, item, where) of a goal run: the ok tiles (in order, each once, at most MaxTiles; the rest counted), the failure events
// counted, the ok tiles' grounds counted. A ground fix's tiles carry the ground they were turned to.
public sealed class ExpActSum
{
    public const int MaxTiles = 64;
    public string act = "", item = "", where = "";
    public int ok, fail, tilesMore;
    public readonly List<(int x, int y, string ground)> tiles = new List<(int, int, string)>();
    public readonly Dictionary<string, int> tilesets = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly HashSet<long> _seen = new HashSet<long>();

    static long K(int x, int y) => ((long)x << 32) ^ (uint)y;

    public static ExpActSum Of(List<ExpActSum> list, string act, string item, string where)
    {
        item = AIActFact.ItemName(item); where = where ?? "";
        foreach (var s in list) if (s.act == act && s.item == item && s.where == where) return s;
        var n = new ExpActSum { act = act ?? "", item = item, where = where };
        list.Add(n);
        return n;
    }

    /// <summary>An ok tile (each tile once per sum). ground: the ground fix's ground after (written with the tile), null for others;
    /// tileset: the tile's ground, counted ("" not counted).</summary>
    public static void AddOk(List<ExpActSum> list, string act, string item, string where, int x, int y, string tileset, string ground = null)
    {
        var s = Of(list, act, item, where);
        if (!s._seen.Add(K(x, y))) return;
        if (s.ok >= 0) s.ok++;
        if (s.tiles.Count < MaxTiles) s.tiles.Add((x, y, ground)); else s.tilesMore++;
        if (!string.IsNullOrEmpty(tileset)) s.tilesets[tileset] = (s.tilesets.TryGetValue(tileset, out int c) ? c : 0) + 1;
    }

    public static void AddFail(List<ExpActSum> list, string act, string item, string where)
    {
        var s = Of(list, act, item, where);
        if (s.fail >= 0) s.fail++;
    }

    public static int Fails(List<ExpActSum> list) { int n = 0; foreach (var s in list) if (s.fail > 0) n += s.fail; return n; }

    public string ToJson()
    {
        var b = new StringBuilder(64);
        b.Append("{\"act\":").Append(AIActFact.S(act)).Append(",\"item\":").Append(AIActFact.S(item)).Append(",\"where\":").Append(AIActFact.S(where));
        if (ok >= 0) b.Append(",\"ok\":").Append(ok);
        if (fail >= 0) b.Append(",\"fail\":").Append(fail);
        b.Append(",\"tiles\":[");
        for (int i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            b.Append(i == 0 ? "" : ",").Append('[').Append(t.x).Append(',').Append(t.y);
            if (t.ground != null) b.Append(',').Append(AIActFact.S(t.ground));
            b.Append(']');
        }
        b.Append(']');
        if (tilesMore < 0) b.Append(",\"tiles_more\":null");
        else if (tilesMore > 0) b.Append(",\"tiles_more\":").Append(tilesMore);
        if (tilesets.Count > 0)
        {
            var keys = new List<string>(tilesets.Keys); keys.Sort(StringComparer.Ordinal);
            b.Append(",\"tilesets\":{");
            for (int i = 0; i < keys.Count; i++) b.Append(i == 0 ? "" : ",").Append(AIActFact.S(keys[i])).Append(':').Append(tilesets[keys[i]]);
            b.Append('}');
        }
        return b.Append('}').ToString();
    }

    public static string ListJson(List<ExpActSum> list)
    {
        var b = new StringBuilder("[");
        for (int i = 0; i < list.Count; i++) b.Append(i == 0 ? "" : ",").Append(list[i].ToJson());
        return b.Append(']').ToString();
    }

    // a parsed JSON object (ExpJson.Parse: numbers are double, arrays List<object>) -> a sum; null when it is not one
    public static ExpActSum From(Dictionary<string, object> d)
    {
        if (d == null) return null;
        string Str(string k) => d.TryGetValue(k, out var v) && v is string s ? s : "";
        var r = new ExpActSum
        {
            act = Str("act"), item = Str("item"), where = Str("where"),
            ok = ExpJson.ReadCount(d, "ok"), fail = ExpJson.ReadCount(d, "fail"),
            tilesMore = ExpJson.ReadCount(d, "tiles_more", missing: 0),
        };
        if (r.act == "") return null;
        // An omitted overflow count means zero on disk. An invalid one cannot certify any of these coordinates.
        if (r.tilesMore >= 0 && d.TryGetValue("tiles", out var tv) && tv is List<object> tl)
            foreach (var o in tl)
            {
                if (!(o is List<object> p) || p.Count < 2 || !ExpJson.TryInt32(p[0], out var px) || !ExpJson.TryInt32(p[1], out var py)) continue;
                r.tiles.Add((px, py, p.Count > 2 ? p[2] as string : null));
                r._seen.Add(K(px, py));
            }
        if (d.TryGetValue("tilesets", out var sv) && sv is Dictionary<string, object> sd)
            foreach (var kv in sd) if (kv.Value is double c) r.tilesets[kv.Key] = (int)c;
        return r;
    }

    public static List<ExpActSum> ListFrom(object o)
    {
        var l = new List<ExpActSum>();
        if (o is List<object> ol) foreach (var x in ol) { var s = From(x as Dictionary<string, object>); if (s != null) l.Add(s); }
        return l;
    }
}

// The failures a character's skills saw, held until written (each with its skill and the goal run open when it happened), and the range
// failures already written for the run open now (one per act, item, where and code). AIActLog keeps one per character.
public sealed class ActHeldBook<T>
{
    public const int MaxHeld = 200;   // held and not yet written; past it the oldest is dropped
    private readonly List<(object owner, string run, T item)> _held = new List<(object, string, T)>();
    private string _onceRun;
    private readonly HashSet<string> _once = new HashSet<string>(StringComparer.Ordinal);
    public int Count => _held.Count;
    public void Hold(object owner, string run, T item)
    {
        _held.Add((owner, run, item));
        if (_held.Count > MaxHeld) _held.RemoveAt(0);
    }
    /// <summary>The held items of owner (null: every one), in the order held, taken out.</summary>
    public List<(string run, T item)> Take(object owner)
    {
        var res = new List<(string run, T item)>();
        for (int i = 0; i < _held.Count; i++) if (owner == null || ReferenceEquals(_held[i].owner, owner)) res.Add((_held[i].run, _held[i].item));
        _held.RemoveAll(h => owner == null || ReferenceEquals(h.owner, owner));
        return res;
    }
    public void Clear() => _held.Clear();
    public static string OnceKey(string act, string item, string where, string code) => $"{act}|{AIActFact.ItemName(item)}|{where}|{code}";
    /// <summary>Whether key was written for run (the run open now).</summary>
    public bool Written(string run, string key) => _onceRun == run && _once.Contains(key);
    /// <summary>Marks key written for run; false when it already was. A new run starts the marks over.</summary>
    public bool Once(string run, string key)
    {
        if (_onceRun != run) { _onceRun = run; _once.Clear(); }
        return _once.Add(key);
    }
}

public struct FacilityNoPathRef
{
    public string WorkKey;
    public string Where;
    public (int id, int x, int y) Way;
    public long ActId;

    public bool HasValue => Way.id > 0 && !string.IsNullOrEmpty(WorkKey) && !string.IsNullOrEmpty(Where);
}

public readonly struct FailRefEntry
{
    public const long MaxSafeJsInt = 9007199254740991L;
    public static bool IsSafeId(long id) => id > 0 && id <= MaxSafeJsInt;

    public readonly long ActId;
    public readonly bool IsTile;
    public readonly bool HasTile;
    public readonly int X;
    public readonly int Y;
    public readonly string Why;

    public FailRefEntry(long actId, bool isTile, int x, int y, string why = "", bool hasTile = true)
    {
        ActId = actId;
        IsTile = isTile;
        HasTile = isTile && hasTile;
        X = x;
        Y = y;
        Why = why ?? "";
    }
}

public static class AIFacilityNoPath
{
    public const string JudgedLine = "이 목적지까지 길 없음으로 판정.";
    public const string StillLiveLine = "이 목적지까지 길 없음 판정이 아직 유효함.";

    public static bool IsFacilityAct(string act)
        => act == "craft" || act == "smelt.put" || act == "smelt.take"
            || act == "cook.put" || act == "cook.fill" || act == "cook.take"
            || act == "store" || act == "take"
            || act == "maintain.repair" || act == "maintain.upgrade" || act == "maintain.salvage";

    public static bool IsPlaceAct(string act)
        => act == "store" || act == "take"
            || act == "maintain.repair" || act == "maintain.upgrade" || act == "maintain.salvage";

    public static bool TryParseWhere(string act, string where, out int x, out int y)
        => TryParseWhere(act, where, out _, out x, out y);

    public static bool TryParseWhere(string act, string where, out string normalized, out int x, out int y)
    {
        normalized = "";
        x = 0; y = 0;
        if (!IsFacilityAct(act) || string.IsNullOrEmpty(where)) return false;
        if (act == "store" || act == "take")
        {
            if (!where.StartsWith("chest:", StringComparison.Ordinal)) return false;
            string rest = where.Substring(6);
            int at = rest.IndexOf('@');
            if (at >= 0)
            {
                if (at == 0 || !IsIdentSpan(rest, 0, at)) return false;
                rest = rest.Substring(at + 1);
            }
            int comma = rest.IndexOf(',');
            if (comma <= 0 || comma >= rest.Length - 1 || rest.IndexOf(',', comma + 1) >= 0) return false;
            if (!int.TryParse(rest.Substring(0, comma), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out x)
                || !int.TryParse(rest.Substring(comma + 1), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out y))
                return false;
            normalized = $"chest:{x},{y}";
            return true;
        }
        string prefix = act.StartsWith("cook.", StringComparison.Ordinal) ? "pot:" : "station:";
        if (!where.StartsWith(prefix, StringComparison.Ordinal)) return false;
        int atPos = where.IndexOf('@');
        if (atPos <= prefix.Length || !IsIdentSpan(where, prefix.Length, atPos - prefix.Length)) return false;
        if (act == "maintain.repair" || act == "maintain.salvage")
        {
            if (where.Substring(prefix.Length, atPos - prefix.Length) != "SalvageAndRepairStation") return false;
        }
        else if (act == "maintain.upgrade")
        {
            if (where.Substring(prefix.Length, atPos - prefix.Length) != "UpgradeForge") return false;
        }
        int cPos = where.IndexOf(',', atPos + 1);
        if (cPos <= atPos + 1 || cPos >= where.Length - 1 || where.IndexOf(',', cPos + 1) >= 0) return false;
        if (!int.TryParse(where.Substring(atPos + 1, cPos - atPos - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out x)
            || !int.TryParse(where.Substring(cPos + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out y))
            return false;
        normalized = where;
        return true;
    }

    static bool IsIdentSpan(string s, int start, int length)
    {
        if (length <= 0) return false;
        char first = s[start];
        if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z'))) return false;
        for (int i = 1; i < length; i++)
        {
            char c = s[start + i];
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    public static string WorkKey(string act, string item, string second, string where)
    {
        if (!TryParseWhere(act, where, out string normWhere, out _, out _)) return "";
        if (act == "store" || act == "take") return $"chest|{normWhere}";
        if (act == "maintain.repair" || act == "maintain.upgrade" || act == "maintain.salvage") return $"maintain|{normWhere}";
        string cleanItem = AIActFact.ItemName(item);
        string cleanSecond = act == "cook.put" ? AIActFact.ItemName(second) : "";
        if (cleanItem == "" || (act == "cook.put" && cleanSecond == "")) return "";
        return $"{act}|{cleanItem}|{cleanSecond}|{normWhere}";
    }
}

public sealed class FacilityNoPathBook
{
    private readonly Dictionary<string, FacilityNoPathRef> _byWork = new Dictionary<string, FacilityNoPathRef>(StringComparer.Ordinal);

    public void Note(string workKey, string where, (int id, int x, int y) way, long actId)
    {
        if (string.IsNullOrEmpty(workKey) || string.IsNullOrEmpty(where) || way.id <= 0) return;
        _byWork[workKey] = new FacilityNoPathRef
        {
            WorkKey = workKey,
            Where = where,
            Way = way,
            ActId = actId > 0 ? actId : 0,
        };
    }

    public void ClearWhere(string where)
    {
        if (string.IsNullOrEmpty(where) || _byWork.Count == 0) return;
        List<string> remove = null;
        foreach (var kv in _byWork)
            if (kv.Value.Where == where) (remove ?? (remove = new List<string>())).Add(kv.Key);
        if (remove != null)
            for (int i = 0; i < remove.Count; i++) _byWork.Remove(remove[i]);
    }

    public void Clear() => _byWork.Clear();

    public void CopyFrom(FacilityNoPathBook src)
    {
        _byWork.Clear();
        if (src == null) return;
        foreach (var kv in src._byWork) _byWork[kv.Key] = kv.Value;
    }

    public bool TryGet(string workKey, out FacilityNoPathRef entry)
    {
        entry = default;
        return !string.IsNullOrEmpty(workKey) && _byWork.TryGetValue(workKey, out entry);
    }

    public bool TryGetLive(string workKey, IReadOnlyList<(int id, int x, int y)> liveNoPaths, out FacilityNoPathRef entry)
    {
        entry = default;
        if (liveNoPaths == null || liveNoPaths.Count == 0 || !TryGet(workKey, out var cur)) return false;
        if (!ContainsWay(liveNoPaths, cur.Way)) return false;
        entry = cur;
        return true;
    }

    public Dictionary<string, FacilityNoPathRef> SnapshotEntries()
        => new Dictionary<string, FacilityNoPathRef>(_byWork, StringComparer.Ordinal);

    public static bool ContainsWay(IReadOnlyList<(int id, int x, int y)> liveNoPaths, (int id, int x, int y) way)
    {
        if (liveNoPaths == null || way.id <= 0) return false;
        for (int i = 0; i < liveNoPaths.Count; i++)
            if (liveNoPaths[i] == way) return true;
        return false;
    }
}

public sealed class FailRefBatchBook
{
    private long _nextToken = 1;
    private string _activeRun;
    private long _activeToken;
    private readonly Dictionary<long, List<FailRefEntry>> _batches = new Dictionary<long, List<FailRefEntry>>();

    public long StartRun(string run)
    {
        if (string.IsNullOrEmpty(run)) { _activeRun = null; _activeToken = 0; return 0; }
        if (_activeRun == run && _activeToken > 0) return _activeToken;
        _activeRun = run;
        _activeToken = _nextToken++;
        return _activeToken;
    }

    public long CurrentToken(string run)
    {
        if (string.IsNullOrEmpty(run)) return 0;
        if (_activeRun == run && _activeToken > 0) return _activeToken;
        return StartRun(run);
    }

    public void Record(string run, long actId, bool isTile, int x, int y, string why = "", bool hasTile = true)
    {
        if (!FailRefEntry.IsSafeId(actId) || string.IsNullOrEmpty(run)) return;
        long token = CurrentToken(run);
        if (token <= 0) return;
        if (!_batches.TryGetValue(token, out var list)) _batches[token] = list = new List<FailRefEntry>();
        for (int i = 0; i < list.Count; i++) if (list[i].ActId == actId) return;
        list.Add(new FailRefEntry(actId, isTile, x, y, why, hasTile));
    }

    public void EndRun(string run)
    {
        if (!string.IsNullOrEmpty(run) && _activeRun == run)
        {
            _activeRun = null;
            _activeToken = 0;
        }
    }

    public void Clear()
    {
        _activeRun = null;
        _activeToken = 0;
        _batches.Clear();
    }

    public void Prune(HashSet<long> keepTokens)
    {
        if (_batches.Count == 0) return;
        List<long> drop = null;
        foreach (var kv in _batches)
        {
            if (kv.Key == _activeToken) continue;
            if (keepTokens != null && keepTokens.Contains(kv.Key)) continue;
            (drop ?? (drop = new List<long>())).Add(kv.Key);
        }
        if (drop != null)
            for (int i = 0; i < drop.Count; i++) _batches.Remove(drop[i]);
    }

    public Dictionary<long, FailRefEntry[]> SnapshotBatches()
    {
        var copy = new Dictionary<long, FailRefEntry[]>(_batches.Count);
        foreach (var kv in _batches)
            if (kv.Value != null && kv.Value.Count > 0) copy[kv.Key] = kv.Value.ToArray();
        return copy;
    }
}

public sealed class ReportFailRefSnapshot
{
    private readonly long[] _batchTokens;
    private readonly FailRefEntry[][] _batchEntries;
    private readonly FacilityNoPathRef[] _liveWorks;
    private readonly (int id, int x, int y)[] _liveNoPaths;

    public ReportFailRefSnapshot(
        Dictionary<long, FailRefEntry[]> batches,
        Dictionary<string, FacilityNoPathRef> liveNoPathByWork,
        IReadOnlyList<(int id, int x, int y)> liveNoPaths)
    {
        if (batches != null && batches.Count > 0)
        {
            _batchTokens = new long[batches.Count];
            _batchEntries = new FailRefEntry[batches.Count][];
            int idx = 0;
            foreach (var kv in batches)
            {
                _batchTokens[idx] = kv.Key;
                _batchEntries[idx] = kv.Value;
                idx++;
            }
        }
        if (liveNoPathByWork != null && liveNoPathByWork.Count > 0)
        {
            _liveWorks = new FacilityNoPathRef[liveNoPathByWork.Count];
            int idx = 0;
            foreach (var kv in liveNoPathByWork)
                _liveWorks[idx++] = kv.Value;
        }
        if (liveNoPaths != null && liveNoPaths.Count > 0)
        {
            _liveNoPaths = new (int id, int x, int y)[liveNoPaths.Count];
            for (int i = 0; i < liveNoPaths.Count; i++)
                _liveNoPaths[i] = liveNoPaths[i];
        }
    }

    public static bool IsLiveNoPathOf(ReportFailRefSnapshot snapshot, in FacilityNoPathRef entry)
    {
        if (snapshot == null || !entry.HasValue) return false;
        var works = snapshot._liveWorks;
        var ways = snapshot._liveNoPaths;
        if (works == null || ways == null || ways.Length == 0) return false;
        bool matchedWork = false;
        for (int i = 0; i < works.Length; i++)
        {
            var cur = works[i];
            if (cur.WorkKey == entry.WorkKey && cur.Where == entry.Where && cur.Way == entry.Way && cur.ActId == entry.ActId)
            {
                matchedWork = true;
                break;
            }
        }
        if (!matchedWork) return false;
        for (int i = 0; i < ways.Length; i++)
            if (ways[i] == entry.Way) return true;
        return false;
    }

    public static FailRefEntry[] BatchEntriesOf(ReportFailRefSnapshot snapshot, long token)
    {
        if (snapshot == null || token <= 0 || snapshot._batchTokens == null) return null;
        var tokens = snapshot._batchTokens;
        for (int i = 0; i < tokens.Length; i++)
            if (tokens[i] == token) return snapshot._batchEntries[i];
        return null;
    }
}
