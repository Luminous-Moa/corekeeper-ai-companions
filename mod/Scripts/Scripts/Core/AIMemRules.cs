// AIMemRules — what the memory writer reads out of an experience event beyond its row (기억 SQLite 단계 B2, 2026-11-23;
// design work/2026-11/2026-11-16-기억조회이전/design-v2.md 2.2, 2.3, 3.2 W1, design-v3.md 2.1 W1, 2.2). Only facts the
// event's own line says for certain, written as rows beside it (the payload and ents stay as the file has them):
// - its place (event_places): the exact tile — d.tile, or a down's cause "(x,z)" rounded to even (the mod's TileOf) — and
//   the 16-tile cell in the bridge's order (MemIndex.add): the ents' cell (the last valid one), else d.c's cell (a goal_end:
//   d.c1 when it is valid — tlv >= 0 or hp > 0 — else d.c0), else the tile's cell. How each was known is kept (tile_how,
//   cell_how). The estimate of a place from the nearest event of the same run (placeOf est) is NOT a fact: not written.
// - what an answer said its words are about (d.about of chat / order / plan_result): o:<n> -> the object kind with that
//   ObjectID number (none known, a world without the catalog: the key itself as a mention), n:<name> -> the object kind of
//   that ObjectID name (a name that is not one, a Korean name: the key as a mention), p:<name> -> the player name,
//   area:<name> -> the biome (BiomeKo: the English id, the Korean name or a part of it; an unknown id: that biome; else a
//   mention). A key that is one of the event's own keys (its ents; a talk event's biome is only where it was said, not a
//   key) or came before in the list is not written again — MemIndex.add's r.about.
// - a decision's plan steps (plan_result d.goal, whatever d.result: the reader filters) -> goal_key (planGoalKeys).
// - an avoid_set / avoid_clear's zone (d.at) -> the member's avoid_zone.
// The JS originals (Tools/ai-bridge/memstore.mjs MemIndex.add / aboutKey, memderive.mjs planGoalKeys / TALK_KINDS /
// roundEven) are held to the same answers by the rule table Tools/core-tests/fixtures/memrules-table.json, read by both
// core-tests (MDB-B2) and Tools/ai-bridge/test/memrules.test.mjs. The JS reads with JS's coercions (a string number, a
// missing field): Js* below follow them for every value a JSON payload can hold.
// BiomeKo is the shared constant Tools/ai-bridge/biome-ko.json: the bridge imports the file, core-tests compares this copy
// with it byte for byte in meaning (keys, order, names), so one table decides both sides.
// FillSchema4: the 3 -> 4 migration's fill (AIMemSchema.Migrations, same transaction as the DDL): the same rows for every
// exp event already in the database, from its payload and its entity rows (the ents in their order), each with its
// event's committed_sequence. nearby (B3) is never filled for the past (no evidence).
// Unity-free (Tools/core-tests MemDbTests / MemRulesTests).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

internal static partial class AIMemRules
{
    // memderive.mjs TALK_KINDS: the talk events (their ents' biome is where it was said, never a search key)
    internal static readonly string[] TalkKinds = { "chat", "order", "plan_result" };

    // = Tools/ai-bridge/biome-ko.json (keys and order)
    internal static readonly KeyValuePair<string, string>[] BiomeKo =
    {
        P("Slime", "지하(슬라임 지대)"), P("Larva", "점토 동굴(애벌레 지대)"), P("Stone", "잊힌 유적(돌 지대)"), P("Obsidian", "흑요석 지대"),
        P("Nature", "야생(자연 지대)"), P("GreatWall", "큰 벽"), P("Sea", "잠긴 바다"), P("Desert", "사막"), P("Crystal", "수정 지대"),
        P("Passage", "통로"), P("Excavation", "발굴지"),
    };
    private static KeyValuePair<string, string> P(string k, string v) => new KeyValuePair<string, string>(k, v);

    // an entity named by a rule: object_kind / player_name / biome (scope game / world as AIMemApply.EntOf) or mention
    internal struct Ref
    {
        public string Kind, Source;
        public Ref(string kind, string source) { Kind = kind; Source = source; }
        public override string ToString() => Kind + ":" + Source;
    }

    internal sealed class Place
    {
        public double? X, Y, Cx, Cy;     // null: not a number (the JS NaN / undefined)
        public string TileHow, CellHow;  // d.tile | cause; ents.cell | c.cell | tile (null: that part is not known)
    }

    internal sealed class Derived
    {
        public Place Place;                              // null: neither a tile nor a cell
        public readonly List<Ref> Keys = new List<Ref>();   // the event's own keys (MemIndex.add r.keys, before objKey)
        public readonly List<Ref> About = new List<Ref>();
        public readonly List<string> PlanSteps = new List<string>();
        public string Zone;                              // avoid_set / avoid_clear: d.at (null: none)
        public readonly List<string> With = new List<string>();   // d.with: the people there, as written ("Gemini(AI)", "Luminous(호스트)"); a name without its tail is left out
    }

    // tests: thrown inside the 3 -> 4 fill (the migration's failure path)
    internal static Action<AISqlite> FillFault;

    // The rules on one event line: kind, ents as the line has them, d as JSON. kindOfNumber: an ObjectID number -> the
    // name of the object kind that has it (null: not known). Null when d is not JSON (the bridge skips such a line).
    internal static Derived Derive(string kind, IList<string> ents, string dJson, Func<long, string> kindOfNumber)
    {
        object root;
        try { root = Js.Parse(string.IsNullOrEmpty(dJson) ? "{}" : dJson); } catch { return null; }
        var d = root as Dictionary<string, object> ?? new Dictionary<string, object>();   // e.d || {}: a d that is no object reads as {}
        var r = new Derived();
        bool talk = Array.IndexOf(TalkKinds, kind) >= 0;
        double? cx = null, cy = null; string cellHow = null;
        if (ents != null)
            foreach (var x in ents)
            {
                if (x == null) continue;
                int i = x.IndexOf(':');
                string t = i >= 0 ? x.Substring(0, i) : (x.Length > 0 ? x.Substring(0, x.Length - 1) : ""), v = i >= 0 ? x.Substring(i + 1) : x;   // JS slice(0, -1) / slice(0) for -1
                if (t == "enemy" || t == "item") r.Keys.Add(new Ref("object_kind", v));
                else if (t == "area") { if (!talk) r.Keys.Add(new Ref("biome", v)); }
                else if (t == "cell")
                {
                    var p = v.Split(',');
                    double a = Js.Number(p[0]), b = p.Length > 1 ? Js.Number(p[1]) : double.NaN;
                    if (Js.Finite(a) && Js.Finite(b)) { cx = a; cy = b; cellHow = "ents.cell"; }
                }
                else if (t == "player") r.Keys.Add(new Ref("player_name", v));
            }
        if (Js.Get(d, "about") is List<object> about)
            foreach (var x in about)
            {
                if (!(x is string s)) continue;
                var k = AboutRef(s.Trim(), kindOfNumber);
                if (k.HasValue && !Has(r.Keys, k.Value) && !Has(r.About, k.Value)) r.About.Add(k.Value);
            }
        object c;
        if (kind == "goal_end")
        {
            object c1 = Js.Get(d, "c1");
            c = Js.Truthy(c1) && (Js.ToNumber(Js.Get(c1, "tlv")) >= 0 || Js.ToNumber(Js.Get(c1, "hp")) > 0) ? c1 : Js.Get(d, "c0");
        }
        else c = Js.Get(d, "c");
        object cc = Js.Get(c, "cell");
        if (Js.Truthy(cc) && cellHow == null)
        {
            var p = Js.ToStr(cc).Split(',');
            double a = Js.Number(p[0]), b = p.Length > 1 ? Js.Number(p[1]) : double.NaN;
            if (Js.Finite(a)) { cx = a; cy = b; cellHow = "c.cell"; }
        }
        double? tx = null, ty = null; string tileHow = null;
        if (kind == "down" && Js.Get(d, "cause") is string cause)
        {
            var m = CauseRe.Match(cause);
            if (m.Success) { tx = RoundEven(Js.Number(m.Groups[1].Value)); ty = RoundEven(Js.Number(m.Groups[2].Value)); tileHow = "cause"; }
        }
        if (Js.Get(d, "tile") is List<object> tl)
        {
            tx = Js.ToNumber(tl.Count > 0 ? tl[0] : Js.Undefined); ty = Js.ToNumber(tl.Count > 1 ? tl[1] : Js.Undefined); tileHow = "d.tile";
        }
        if (tileHow != null && cellHow == null) { cx = Math.Floor(tx.Value / 16); cy = Math.Floor(ty.Value / 16); cellHow = "tile"; }
        if (tileHow != null || cellHow != null)
            r.Place = new Place { X = tileHow != null ? N(tx) : null, Y = tileHow != null ? N(ty) : null, TileHow = tileHow, Cx = N(cx), Cy = N(cy), CellHow = cellHow };
        if (kind == "plan_result")
        {
            object g = Js.Get(d, "goal");
            r.PlanSteps.AddRange(PlanGoalKeys(Js.Truthy(g) ? Js.ToStr(g) : ""));
        }
        if (kind == "avoid_set" || kind == "avoid_clear")
        {
            object at = Js.Get(d, "at");
            string a = Js.Truthy(at) ? Js.ToStr(at) : "";
            if (a.Length > 0) r.Zone = a;
        }
        if (Js.Get(d, "with") is List<object> people)
            foreach (var x in people) if (x is string n && NearbyName(n) is string name && name.Length > 0 && name.Length < n.Length) r.With.Add(n);
        return r;
    }

    private static double? N(double? v) => v.HasValue && Js.Finite(v.Value) ? v : null;
    private static bool Has(List<Ref> l, Ref k) { foreach (var x in l) if (x.Kind == k.Kind && x.Source == k.Source) return true; return false; }

    private static readonly Regex CauseRe = new Regex(@"\((-?[0-9.]+),(-?[0-9.]+)\)", RegexOptions.CultureInvariant);
    private static readonly Regex ONum = new Regex(@"^o:[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex NKey = new Regex(@"^n:\s*\S", RegexOptions.CultureInvariant), PKey = new Regex(@"^p:\s*\S", RegexOptions.CultureInvariant), AreaKey = new Regex(@"^area:\s*\S", RegexOptions.CultureInvariant);
    // an ObjectID name (every o: node of the knowledge graph has one of this shape; memderive.mjs planGoalKeys' item word too)
    private static readonly Regex Ident = new Regex(@"^[A-Z][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);

    // MemIndex.aboutKey of one trimmed key, as the entity the writer links (null: a key the bridge does not read)
    internal static Ref? AboutRef(string k, Func<long, string> kindOfNumber)
    {
        if (ONum.IsMatch(k))
        {
            string name = long.TryParse(k.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? kindOfNumber?.Invoke(n) : null;
            return name != null ? new Ref("object_kind", name) : new Ref("mention", k);
        }
        if (NKey.IsMatch(k)) { string name = k.Substring(2).Trim(); return Ident.IsMatch(name) ? new Ref("object_kind", name) : new Ref("mention", "n:" + name); }
        if (PKey.IsMatch(k)) return new Ref("player_name", k.Substring(2).Trim());
        if (AreaKey.IsMatch(k))
        {
            string a = k.Substring(5).Trim(), en = Biome(a);
            return en != null ? new Ref("biome", en) : Ident.IsMatch(a) ? new Ref("biome", a) : new Ref("mention", "area:" + a);
        }
        return null;
    }

    // BiomeKo: the English id itself, its case-insensitive match, the Korean name, or a part of the Korean name between
    // ( ) · — the first row that matches (MemIndex.aboutKey). Null: no row
    internal static string Biome(string a)
    {
        foreach (var kv in BiomeKo) if (kv.Key == a) return a;
        string la = a.ToLowerInvariant();
        foreach (var kv in BiomeKo)
        {
            if (kv.Key.ToLowerInvariant() == la || kv.Value == a) return kv.Key;
            foreach (var p in kv.Value.Split('(', ')', '·')) if (p.Length > 0 && p == a) return kv.Key;
        }
        return null;
    }

    private static readonly Regex Arrow = new Regex(@"\s*→\s*", RegexOptions.CultureInvariant), Ws = new Regex(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex Verb = new Regex(@"^[a-z_]+\z", RegexOptions.CultureInvariant);

    // memderive.mjs planGoalKeys: "<do> <Item> …" -> do:Item, a step whose second word is not an item name -> do; each once,
    // in plan order
    internal static List<string> PlanGoalKeys(string goal)
    {
        var keys = new List<string>();
        foreach (var st in Arrow.Split(goal ?? ""))
        {
            var w = Ws.Split(st.Trim());
            if (!Verb.IsMatch(w[0])) continue;
            string k = w[0] == "explore" && w.Length > 1 && Array.IndexOf(w, "mode=dig", 1) >= 0
                ? "explore:dig"
                : (w.Length > 1 && Ident.IsMatch(w[1]) ? w[0] + ":" + w[1] : w[0]);
            if (!keys.Contains(k)) keys.Add(k);
        }
        return keys;
    }

    // memderive.mjs roundEven (Unity math.round: half to even), the same steps in doubles
    internal static double RoundEven(double v)
    {
        double f = Math.Floor(v), d = v - f;
        return d > 0.5 ? f + 1 : d < 0.5 ? f : f % 2 == 0 ? f : f + 1;   // C# % on doubles is JS % (the sign of f; NaN stays NaN)
    }

    // 기억 SQLite B3 W2: a name of AITeammates.NearbyNames ("Gemini(AI)", "Luminous(호스트)") as the player_name entity's name —
    // the one tail NearbyNames puts on (the events' player:<name> has none); another text as it is
    internal static string NearbyName(string n)
    {
        if (n == null) return null;
        if (n.EndsWith("(AI)", StringComparison.Ordinal)) n = n.Substring(0, n.Length - 4);
        else if (n.EndsWith("(호스트)", StringComparison.Ordinal)) n = n.Substring(0, n.Length - 5);
        return n;
    }

    // 기억 SQLite 묶음④ (bundle-3 review 중요-1, HEAD decision 2026-11-23): the role of one name of NearbyNames — the host as
    // AITeammates told it at that moment (its "(호스트)" tail: not an AI player then) is nearby_host, an AI nearby. A fact of
    // the moment, kept on the row: a reader never guesses it later from the host's name (it reads role LIKE 'nearby%')
    internal const string NearbyRoleAi = "nearby", NearbyRoleHost = "nearby_host";
    internal static string NearbyRole(string n) => n != null && n.EndsWith("(호스트)", StringComparison.Ordinal) ? NearbyRoleHost : NearbyRoleAi;

    // ------------------------------------------------------------------ the 3 -> 4 fill

    // The rows of Derive for every exp event already in the database (in event order). The ents are read back from the
    // event's entity rows in their order (AIMemApply.EntOf's prefixes); a payload kept as unparsed (not JSON) gives none.
    internal static void FillSchema4(AISqlite c)
    {
        FillFault?.Invoke(c);
        var evs = c.Rows("SELECT event_id, member_id, kind, payload_json, committed_sequence FROM events WHERE source = 'exp' AND payload_schema <> 'unparsed/1' ORDER BY event_id");
        foreach (var e in evs)
        {
            long id = long.Parse(e[0], CultureInfo.InvariantCulture), seq = long.Parse(e[4], CultureInfo.InvariantCulture);
            var ents = new List<string>(); int ord = 0;
            foreach (var x in c.Rows("SELECT ee.ord, ee.role, en.kind, en.source_id FROM event_entities ee JOIN entities en ON en.entity_id = ee.entity_id WHERE ee.event_id = ? ORDER BY ee.ord", id))
            {
                ord = Math.Max(ord, int.Parse(x[0], CultureInfo.InvariantCulture) + 1);
                string ent = EntText(x[1], x[2], x[3]);
                if (ent != null) ents.Add(ent);
            }
            new AIMemApply(c, seq, 0, null).Derive(id, e[1], e[2], ents, e[3], ord);
        }
    }

    // an entity row back to the ents text AIMemApply.EntOf made it from (the goal_run role is not an ent)
    internal static string EntText(string role, string kind, string source)
    {
        switch (role)
        {
            case "object": return "item:" + source;
            case "enemy": return "enemy:" + source;
            case "location": return kind == "cell16" ? "cell:" + source : "area:" + source;
            case "person": return "player:" + source;
            case "mention": return kind + ":" + source;
            default: return null;
        }
    }

    // ------------------------------------------------------------------ JSON read the way the bridge's JS reads it

    internal static class Js
    {
        public static readonly object Undefined = new object();

        // a field of an object; anything else (a missing field, a field of a non-object) is undefined
        public static object Get(object o, string k) => o is Dictionary<string, object> d && d.TryGetValue(k, out var v) ? v : Undefined;

        public static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        public static bool Truthy(object v)
        {
            if (v == null || v == Undefined) return false;
            if (v is bool b) return b;
            if (v is double n) return n != 0 && !double.IsNaN(n);
            if (v is string s) return s.Length > 0;
            return true;   // an object or an array
        }

        // JS ToNumber of a JSON value (undefined: NaN, null: 0)
        public static double ToNumber(object v)
        {
            if (v == Undefined) return double.NaN;
            if (v == null) return 0;
            if (v is bool b) return b ? 1 : 0;
            if (v is double n) return n;
            if (v is string s) return Number(s);
            if (v is List<object>) return Number(ToStr(v));
            return double.NaN;
        }

        // JS String(v)
        public static string ToStr(object v)
        {
            if (v == Undefined) return "undefined";
            if (v == null) return "null";
            if (v is bool b) return b ? "true" : "false";
            if (v is double n) return NumStr(n);
            if (v is string s) return s;
            if (v is List<object> l)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < l.Count; i++) { if (i > 0) sb.Append(','); if (l[i] != null && l[i] != Undefined) sb.Append(ToStr(l[i])); }
                return sb.ToString();
            }
            return "[object Object]";
        }

        private static string NumStr(double n)
        {
            if (double.IsNaN(n)) return "NaN";
            if (double.IsInfinity(n)) return n > 0 ? "Infinity" : "-Infinity";
            if (n == Math.Floor(n) && Math.Abs(n) < 1e21) return n == 0 ? "0" : n.ToString("0", CultureInfo.InvariantCulture);
            return n.ToString("R", CultureInfo.InvariantCulture).Replace("E+", "e+").Replace("E-", "e-");
        }

        private static readonly Regex Dec = new Regex(@"^[+-]?([0-9]+\.?[0-9]*|\.[0-9]+)([eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);

        // JS Number(string): trimmed, "" is 0, decimal (exponent), Infinity, 0x / 0o / 0b; anything else NaN
        public static double Number(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0) return 0;
            if (s == "Infinity" || s == "+Infinity") return double.PositiveInfinity;
            if (s == "-Infinity") return double.NegativeInfinity;
            if (s.Length > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X' || s[1] == 'o' || s[1] == 'O' || s[1] == 'b' || s[1] == 'B'))
            {
                int radix = s[1] == 'x' || s[1] == 'X' ? 16 : s[1] == 'o' || s[1] == 'O' ? 8 : 2; double v = 0;
                for (int i = 2; i < s.Length; i++)
                {
                    int dgt = s[i] >= '0' && s[i] <= '9' ? s[i] - '0' : s[i] >= 'a' && s[i] <= 'f' ? s[i] - 'a' + 10 : s[i] >= 'A' && s[i] <= 'F' ? s[i] - 'A' + 10 : 99;
                    if (dgt >= radix) return double.NaN;
                    v = v * radix + dgt;
                }
                return v;
            }
            if (!Dec.IsMatch(s)) return double.NaN;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double r) ? r : (s.StartsWith("-") ? double.NegativeInfinity : double.PositiveInfinity);
        }

        // JSON.parse: objects (a later key wins), arrays, strings, numbers (double), true / false / null. Throws on bad text
        public static object Parse(string t)
        {
            int i = 0;
            object v = Val(t, ref i);
            W(t, ref i);
            if (i != t.Length) throw new FormatException("json: text after the value");
            return v;
        }

        private static void W(string t, ref int i) { while (i < t.Length && (t[i] == ' ' || t[i] == '\t' || t[i] == '\n' || t[i] == '\r')) i++; }

        private static object Val(string t, ref int i)
        {
            W(t, ref i);
            if (i >= t.Length) throw new FormatException("json: unexpected end");
            char c = t[i];
            if (c == '{')
            {
                var o = new Dictionary<string, object>(StringComparer.Ordinal);
                i++; W(t, ref i);
                if (i < t.Length && t[i] == '}') { i++; return o; }
                while (true)
                {
                    W(t, ref i);
                    string k = Str(t, ref i);
                    W(t, ref i);
                    if (i >= t.Length || t[i] != ':') throw new FormatException("json: ':' expected");
                    i++;
                    o[k] = Val(t, ref i);
                    W(t, ref i);
                    if (i < t.Length && t[i] == ',') { i++; continue; }
                    if (i < t.Length && t[i] == '}') { i++; return o; }
                    throw new FormatException("json: ',' or '}' expected");
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++; W(t, ref i);
                if (i < t.Length && t[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Val(t, ref i));
                    W(t, ref i);
                    if (i < t.Length && t[i] == ',') { i++; continue; }
                    if (i < t.Length && t[i] == ']') { i++; return l; }
                    throw new FormatException("json: ',' or ']' expected");
                }
            }
            if (c == '"') return Str(t, ref i);
            if (string.CompareOrdinal(t, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(t, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(t, i, "null", 0, 4) == 0) { i += 4; return null; }
            int s = i;
            while (i < t.Length && ((t[i] >= '0' && t[i] <= '9') || t[i] == '-' || t[i] == '+' || t[i] == '.' || t[i] == 'e' || t[i] == 'E')) i++;
            if (i == s) throw new FormatException("json: value expected");
            string num = t.Substring(s, i - s);
            if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out double r))
            {
                if (!Dec.IsMatch(num)) throw new FormatException("json: bad number");
                r = num.StartsWith("-") ? double.NegativeInfinity : double.PositiveInfinity;   // out of range (JS: Infinity)
            }
            return r;
        }

        private static string Str(string t, ref int i)
        {
            if (i >= t.Length || t[i] != '"') throw new FormatException("json: string expected");
            i++;
            var sb = new StringBuilder();
            while (true)
            {
                if (i >= t.Length) throw new FormatException("json: unterminated string");
                char c = t[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= t.Length) throw new FormatException("json: unterminated string");
                char e = t[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > t.Length) throw new FormatException("json: bad \\u");
                        sb.Append((char)int.Parse(t.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                    default: throw new FormatException("json: bad escape");
                }
            }
        }
    }
}
