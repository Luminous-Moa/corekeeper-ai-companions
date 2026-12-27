// AIGearSetBook — a member's gear sets: their form and file, the check of a received list, when each is worn (GearSetJudge) and which two
// slots to swap next so every preset holds its set (GearSetFill). No game API: AIGearSets.cs reads and moves.
// A set is worn on one equipment preset. Of a part the wanted item is the field's own choice (Hand) when it has one, else the set's (Parts).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

public static class GearParts
{
    public static readonly string[] All = { "head", "chest", "legs", "necklace", "ring1", "ring2", "offhand" };
    static readonly string[] Types = { "Helm", "BreastArmor", "PantsArmor", "Necklace", "Ring", "Ring", "Offhand" };
    static readonly string[] Names = { "머리", "상의", "하의", "목걸이", "반지1", "반지2", "보조손" };
    static int At(string part) => Array.IndexOf(All, part);
    public static bool Is(string part) => At(part) >= 0;
    public static bool Armor(string part) => part == "head" || part == "chest" || part == "legs";
    public static bool Ring(string part) => part == "ring1" || part == "ring2";
    public static string TypeOf(string part) => At(part) < 0 ? "" : Types[At(part)];
    public static string Name(string part) => At(part) < 0 ? part ?? "" : Names[At(part)];
    // a slot of a preset that is not worn: "세팅 '전투용' 머리", with no set on it "프리셋 3 머리"
    public static string SlotWords(string setName, int preset, string part)
        => (string.IsNullOrEmpty(setName) ? "프리셋 " + (preset + 1).ToString(CultureInfo.InvariantCulture) : $"세팅 '{setName}'") + " " + Name(part);
}

// one condition: every item written must hold
public sealed class GearSetWhen
{
    public bool Fight, Boss, Helping;
    public int Min;               // 0: not written
    public string Foe = "";
    public int HpBelow;           // 0: not written
    public readonly List<string> Do = new List<string>(), Area = new List<string>();

    public bool Holds(GearSetNow f)
    {
        if (Fight && !(f.Fight && (Min <= 0 || f.Threats >= Min) && (!Boss || f.Boss) && (Foe == "" || f.Foes != null && f.Foes.Contains(Foe)) && (!Helping || f.Helping))) return false;
        if (HpBelow > 0 && !(f.MaxHp > 0 && (long)f.Hp * 100 < (long)HpBelow * f.MaxHp)) return false;
        if (Do.Count > 0 && !Do.Contains(f.Do ?? "")) return false;
        return Area.Count == 0 || Area.Contains(f.Area ?? "") || f.OnMold && Area.Contains(GearSetBook.Mold);
    }
    // "싸움(적 3마리 이상)" · "체력 50% 아래" · "Desert 지역"
    public string Text()
    {
        var all = new List<string>();
        if (Fight)
        {
            var of = new List<string>();
            if (Min > 0) of.Add($"적 {Min}마리 이상");
            if (Boss) of.Add("보스");
            if (Foe != "") of.Add(Foe);
            if (Helping) of.Add("동료 돕기");
            all.Add("싸움" + (of.Count == 0 ? "" : "(" + string.Join(", ", of) + ")"));
        }
        if (HpBelow > 0) all.Add($"체력 {HpBelow}% 아래");
        if (Do.Count > 0) all.Add(string.Join("·", Do) + " 하는 중");
        if (Area.Count > 0) all.Add(string.Join("·", Area) + " 지역");
        return string.Join("이고 ", all);
    }
}

public sealed class GearSet
{
    public string Name = "", Note = "", Weapon = "";
    public int Preset = -1;
    public bool Default;
    public readonly Dictionary<string, string> Parts = new Dictionary<string, string>(StringComparer.Ordinal);
    public readonly Dictionary<string, string> Hand = new Dictionary<string, string>(StringComparer.Ordinal);   // the field's own choice of a part; "": left empty on purpose
    public readonly List<GearSetWhen> When = new List<GearSetWhen>();
    public string PartOf(string part) => Parts.TryGetValue(part, out var p) ? p : "";
    public string Want(string part) => Hand.TryGetValue(part, out var h) ? h : PartOf(part);
    public GearSetWhen Met(GearSetNow f) { foreach (var w in When) if (w.Holds(f)) return w; return null; }
    public string WhenText() { var l = new List<string>(); foreach (var w in When) l.Add(w.Text()); return string.Join(" 또는 ", l); }
}

// what one look at the conditions reads
public sealed class GearSetNow
{
    public float Now;
    public bool Fight, Boss, Helping, OnMold;
    public int Threats, Hp, MaxHp;
    public ICollection<string> Foes;
    public string Do = "", Area = "";
    public int Worn = -1;            // the preset worn (asked for)
    public bool Held;                // the field's choice of a set still holds, or its own change of gear is the goal
    public Func<GearSet, bool> Ready = _ => false;
}

public sealed class GearSetBook
{
    public const string FileName = "gear-sets.json", Mold = "Mold", Empty = "비움";   // Empty: a received list's word for a part with nothing in it
    public const int Version = 1, MaxSets = 3, MaxName = 20, MaxNote = 60;
    public static readonly string[] Areas = { "Slime", "Larva", "Stone", "Nature", "Sea", "Desert", "Crystal", "Passage", "Excavation", Mold };
    static readonly string[] Conditions = { "fight", "hp_below", "do", "area" };

    public readonly List<GearSet> Sets = new List<GearSet>();
    public GearSet On(int preset) => Sets.Find(s => s.Preset == preset);
    public GearSet Named(string name) => Sets.Find(s => s.Name == (name ?? "").Trim());
    public GearSet Default => Sets.Find(s => s.Default);

    // ---- a received list (always the whole one). item: a name → its identifier and object type (id null: not known). Wrong anywhere:
    // nothing changes, why has every reason
    public bool Receive(string json, int worn, Func<string, (string id, string type)> item, List<string> why)
    {
        var next = new List<GearSet>();
        Parse(ExpJson.Parse(json ?? "") as Dictionary<string, object>, item, next, why);
        if (why.Count > 0) return false;
        var free = new List<int>(); for (int i = 0; i < MaxSets; i++) free.Add(i);
        foreach (var s in next)
        {
            var was = Named(s.Name); if (was == null) continue;
            s.Preset = was.Preset; free.Remove(s.Preset);
            foreach (var h in was.Hand) if (was.PartOf(h.Key) == s.PartOf(h.Key)) s.Hand[h.Key] = h.Value;
        }
        var first = next.Find(s => s.Default);
        if (first != null && first.Preset < 0 && free.Remove(worn)) first.Preset = worn;
        foreach (var s in next) if (s.Preset < 0) { s.Preset = free[0]; free.RemoveAt(0); }
        Sets.Clear(); Sets.AddRange(next);
        return true;
    }

    // ---- the file
    public string Write()
    {
        var sets = new List<string>();
        foreach (var s in Sets)
        {
            var f = new List<string> { "\"name\":" + ExpJson.S(s.Name), "\"preset\":" + I(s.Preset), "\"default\":" + (s.Default ? "true" : "false") };
            if (s.Note != "") f.Add("\"note\":" + ExpJson.S(s.Note));
            f.Add("\"parts\":" + Map(s.Parts));
            if (s.Weapon != "") f.Add("\"weapon\":" + ExpJson.S(s.Weapon));
            if (s.When.Count > 0) { var w = new List<string>(); foreach (var c in s.When) w.Add(WriteWhen(c)); f.Add("\"when\":[" + string.Join(",", w) + "]"); }
            if (s.Hand.Count > 0) f.Add("\"hand\":" + Map(s.Hand));
            sets.Add("{" + string.Join(",", f) + "}");
        }
        return "{\"version\":" + I(Version) + ",\"sets\":[" + string.Join(",", sets) + "]}";
    }
    // null: not readable (another version, a broken form)
    public static GearSetBook TryRead(string text)
    {
        var d = ExpJson.Parse(text ?? "") as Dictionary<string, object>;
        if (d == null || !d.TryGetValue("version", out var v) || !ExpJson.TryInt32(v, out int ver) || ver != Version) return null;
        var b = new GearSetBook(); var why = new List<string>();
        Parse(d, null, b.Sets, why);
        if (why.Count > 0) return null;
        var raw = (List<object>)d["sets"]; var used = new HashSet<int>();
        for (int i = 0; i < b.Sets.Count; i++)
        {
            var o = (Dictionary<string, object>)raw[i]; var s = b.Sets[i];
            if (!o.TryGetValue("preset", out var pv) || !ExpJson.TryInt32(pv, out s.Preset) || s.Preset < 0 || s.Preset >= MaxSets || !used.Add(s.Preset)) return null;
            if (!o.TryGetValue("hand", out var hv)) continue;
            if (!(hv is Dictionary<string, object> hand)) return null;
            foreach (var kv in hand) { if (!GearParts.Is(kv.Key) || !(kv.Value is string h)) return null; s.Hand[kv.Key] = h; }
        }
        return b;
    }
    static string I(int n) => n.ToString(CultureInfo.InvariantCulture);
    static string Map(Dictionary<string, string> m)
    {
        var l = new List<string>();
        foreach (var part in GearParts.All) if (m.TryGetValue(part, out var v)) l.Add(ExpJson.S(part) + ":" + ExpJson.S(v));
        return "{" + string.Join(",", l) + "}";
    }
    static string WriteWhen(GearSetWhen c)
    {
        var l = new List<string>();
        if (c.Fight)
        {
            var f = new List<string>();
            if (c.Min > 0) f.Add("\"min\":" + I(c.Min));
            if (c.Boss) f.Add("\"boss\":true");
            if (c.Foe != "") f.Add("\"foe\":" + ExpJson.S(c.Foe));
            if (c.Helping) f.Add("\"helping\":true");
            l.Add("\"fight\":" + (f.Count == 0 ? "true" : "{" + string.Join(",", f) + "}"));
        }
        if (c.HpBelow > 0) l.Add("\"hp_below\":" + I(c.HpBelow));
        if (c.Do.Count > 0) l.Add("\"do\":" + ExpJson.Arr(c.Do));
        if (c.Area.Count > 0) l.Add("\"area\":" + ExpJson.Arr(c.Area));
        return "{" + string.Join(",", l) + "}";
    }

    // ---- the form. item null: the file's own text, its names taken as they are
    static void Parse(Dictionary<string, object> root, Func<string, (string id, string type)> item, List<GearSet> into, List<string> why)
    {
        if (root == null || !root.TryGetValue("sets", out var sv) || !(sv is List<object> list)) { why.Add("sets 목록을 읽지 못함"); return; }
        if (list.Count > MaxSets) why.Add($"세팅은 {MaxSets}개까지");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in list)
        {
            var d = o as Dictionary<string, object> ?? new Dictionary<string, object>();
            var s = new GearSet { Name = ExpJson.GetS(d, "name").Trim(), Note = ExpJson.GetS(d, "note").Trim(), Default = d.TryGetValue("default", out var dv) && dv is bool db && db };
            string bad = s.Name == "" ? "비어 있음" : s.Name.Length > MaxName ? $"{MaxName}자까지" : s.Name.IndexOfAny(new[] { '"', '→', '\n', '\r' }) >= 0 ? "\"·→·줄바꿈은 쓸 수 없음" : !names.Add(s.Name) ? "이름이 겹침" : item != null && HasItemName(s.Name, item) ? "품목 이름은 쓸 수 없음" : null;
            if (bad != null) why.Add($"세팅 이름 '{s.Name}': {bad}");
            if (s.Note.Length > MaxNote) why.Add($"{s.Name}: 덧붙인 말은 {MaxNote}자까지");
            ParseParts(d, item, s, why);
            ParseWeapon(d, item, s, why);
            if (d.TryGetValue("when", out var wv) && wv != null)
            {
                if (!(wv is List<object> whens)) why.Add($"{s.Name}: 조건 when 값이 맞지 않음");
                else foreach (var w in whens) ParseWhen(w as Dictionary<string, object>, item, s, why);
            }
            into.Add(s);
        }
        if (list.Count > 0 && into.FindAll(s => s.Default).Count != 1) why.Add("기본 세팅은 하나여야 함");
    }
    // The bridge turns every item name in a report into Korean; a set's name comes back in an equip as it was shown.
    static readonly Regex AsciiWord = new Regex(@"\b[A-Za-z]\w*\b", RegexOptions.ECMAScript);
    static bool HasItemName(string name, Func<string, (string id, string type)> item)
    {
        foreach (Match m in AsciiWord.Matches(name)) if (!string.IsNullOrEmpty(item(m.Value).id)) return true;
        return false;
    }
    static void ParseParts(Dictionary<string, object> d, Func<string, (string id, string type)> item, GearSet s, List<string> why)
    {
        var parts = d.TryGetValue("parts", out var pv) && pv is Dictionary<string, object> map ? map : new Dictionary<string, object>();
        bool Blank(object v) => v == null || v is string t && t.Trim() == "";
        bool None(object v) => item != null && v is string t && t.Trim() == Empty;
        foreach (var kv in parts)
        {
            if (!GearParts.Is(kv.Key)) { why.Add($"{s.Name} {kv.Key}: 모르는 부위"); continue; }
            if (Blank(kv.Value) || None(kv.Value)) continue;
            string raw = kv.Value as string, id = raw, type = GearParts.TypeOf(kv.Key);
            if (item != null) (id, type) = raw == null ? (null, "") : item(raw.Trim());
            if (string.IsNullOrEmpty(id)) { why.Add($"{s.Name} {GearParts.Name(kv.Key)}: 모르는 품목 '{raw}'"); continue; }
            s.Parts[kv.Key] = id;
            if (type != GearParts.TypeOf(kv.Key)) why.Add($"{s.Name} {GearParts.Name(kv.Key)}: {id}은(는) 이 부위의 장비가 아님");
        }
        List<string> missing = new List<string>(), unsaid = new List<string>();   // unsaid: a received list writes every part, the file only those with an item
        foreach (var part in GearParts.All)
        {
            bool blank = !parts.TryGetValue(part, out var v) || Blank(v);
            if (GearParts.Armor(part)) { if (blank || None(v)) missing.Add(GearParts.Name(part)); }
            else if (blank && item != null) unsaid.Add(GearParts.Name(part));
        }
        if (missing.Count > 0) why.Add($"{s.Name}: 머리·상의·하의를 모두 정해야 함(빠진 것: {string.Join("·", missing)})");
        if (unsaid.Count > 0) why.Add($"{s.Name}: 적지 않은 칸: {string.Join("·", unsaid)}(끼울 것이 없으면 \"{Empty}\")");
    }
    static void ParseWeapon(Dictionary<string, object> d, Func<string, (string id, string type)> item, GearSet s, List<string> why)
    {
        if (!d.TryGetValue("weapon", out var v) || v == null || v is string e && e.Trim() == "") return;
        string raw = v as string, id = raw, type = "MeleeWeapon";
        if (item != null) (id, type) = raw == null ? (null, "") : item(raw.Trim());
        if (string.IsNullOrEmpty(id)) why.Add($"{s.Name} 무기: 모르는 품목 '{raw}'");
        else if (!AICombatDecide.MeleeArm(type, false)) why.Add($"{s.Name} 무기 {id}: 근접 무기만");
        else s.Weapon = id;
    }
    static void ParseWhen(Dictionary<string, object> d, Func<string, (string id, string type)> item, GearSet s, List<string> why)
    {
        void Wrong(string key) => why.Add($"{s.Name}: 조건 {key} 값이 맞지 않음");
        if (d == null || d.Count == 0) { Wrong("when"); return; }
        var c = new GearSetWhen();
        foreach (var kv in d)
            switch (kv.Key)
            {
                case "fight":
                    c.Fight = true;
                    if (kv.Value is bool on) { if (!on) Wrong("fight"); break; }
                    if (!(kv.Value is Dictionary<string, object> f) || f.Count == 0) { Wrong("fight"); break; }
                    foreach (var x in f)
                        switch (x.Key)
                        {
                            case "min": if (!ExpJson.TryInt32(x.Value, out c.Min) || c.Min < 1) Wrong("min"); break;
                            case "boss": c.Boss = x.Value is bool b && b; if (!c.Boss) Wrong("boss"); break;
                            case "helping": c.Helping = x.Value is bool h && h; if (!c.Helping) Wrong("helping"); break;
                            case "foe":
                                c.Foe = x.Value as string ?? "";
                                if (item != null && c.Foe != "") c.Foe = item(c.Foe.Trim()).id ?? "";
                                if (c.Foe == "") Wrong("foe");
                                break;
                            default: Wrong("fight"); break;
                        }
                    break;
                case "hp_below": if (!ExpJson.TryInt32(kv.Value, out c.HpBelow) || c.HpBelow < 1 || c.HpBelow > 99) Wrong("hp_below"); break;
                case "do": if (!Words(kv.Value, w => AIGoalKinds.TryWire(w, out _), c.Do)) Wrong("do"); break;
                case "area": if (!Words(kv.Value, w => Array.IndexOf(Areas, w) >= 0, c.Area)) Wrong("area"); break;
                default: why.Add($"{s.Name}: 알 수 없는 조건 '{kv.Key}'. 쓸 수 있는 것: {string.Join(", ", Conditions)}"); break;
            }
        s.When.Add(c);
    }
    static bool Words(object v, Func<string, bool> known, List<string> into)
    {
        if (!(v is List<object> l) || l.Count == 0) return false;
        foreach (var o in l) { if (!(o is string w) || !known(w)) return false; if (!into.Contains(w)) into.Add(w); }
        return true;
    }

    // ---- the field put on or took off something in this set's slots: what they hold now is its choice. wanted: the parts the goal's where /
    // slot names; byItem: neither names one, so an empty part counts when its wanted item was the goal's. true: Hand changed
    public static bool NoteHand(GearSet s, bool takeOff, string item, Func<GearSlotNow, bool> wanted, bool byItem, IList<GearSlotNow> slots)
    {
        bool changed = false;
        foreach (var fit in GearSetFill.Fits(s, slots))
        {
            if (!wanted(fit.At)) continue;
            string now;
            if (takeOff) { if (fit.At.Thing != null || fit.Want == "" || byItem && fit.Want != item) continue; now = ""; }
            else { if (fit.Ok || fit.At.Thing == null || fit.At.Thing.Item != item || fit.Want == item) continue; now = item; }
            if (now == s.PartOf(fit.Part)) s.Hand.Remove(fit.Part); else s.Hand[fit.Part] = now;
            changed = true;
        }
        return changed;
    }
}

// the set the field chose (equip with a set alone): it holds until its plan ends; chosen in the plan's last step, until the next plan ends
public sealed class GearSetPick
{
    public string Set = "", Source = "";
    public bool UntilNext;
    // plan: the source of the plan kept now (null: none)
    public bool Holds(string plan)
    {
        if (plan == Source && plan != null) return true;
        if (!UntilNext) return false;
        if (plan != null) { Source = plan; UntilNext = false; }
        return true;
    }
}

// when to change to which set. Rule: the set worn because its condition held ("": none) · KeepAt: when there was last a reason to keep the gear worn
public sealed class GearSetJudge
{
    public const float BackSeconds = 5f;
    public string Rule = "", Why = "";   // Why: that condition's words
    public float KeepAt = -999f;

    // the set to change to (null: stay)
    public GearSet Next(GearSetBook book, GearSetNow f, out string why)
    {
        why = "";
        if (f.Held) { KeepAt = f.Now; return null; }
        GearSet first = null; GearSetWhen met = null;
        foreach (var s in book.Sets) if ((met = s.Met(f)) != null && f.Ready(s)) { first = s; break; }
        var back = book.Default; var cur = book.On(f.Worn);
        if (cur == null)
        {
            var to = first ?? back; if (to == null || first == null && !f.Ready(to)) return null;
            Keep(first, met); why = first != null ? met.Text() : "입은 세팅이 목록에 없음";
            return to;
        }
        if (!book.Sets.Exists(s => s.When.Count > 0)) return null;
        if (first == cur) { Keep(cur, met); KeepAt = f.Now; return null; }
        if (first != null && (Rule != cur.Name || book.Sets.IndexOf(first) < book.Sets.IndexOf(cur))) { Keep(first, met); KeepAt = f.Now; why = met.Text(); return first; }
        if (f.Fight && cur != back || cur.Met(f) != null) { KeepAt = f.Now; return null; }   // the default whose own condition is over waits its five seconds in a fight too
        if (f.Now - KeepAt < BackSeconds) return null;
        var next = first ?? back; if (next == cur) { Keep(null, null); return null; }   // the default is worn already: its condition is over
        if (next == null || first == null && !f.Ready(next)) return null;
        Keep(first, met); why = first != null ? met.Text() : "조건이 끝나 기본으로";
        return next;
    }
    public void Keep(GearSet by, GearSetWhen met) { Rule = by?.Name ?? ""; Why = by == null ? "" : met.Text(); }
}

// ---- the slots as they are now: a part of a preset, or a slot of the main bag (Part "", Preset -1)
public sealed class GearThing
{
    public string Item = ""; public int Variation, Dur; public bool Broken;
    public bool Free = true;   // a bag piece that may be taken (no step left keeps it, not 안 씀 / 나눔)
}
public sealed class GearSlotNow { public int Slot; public string Part = ""; public int Preset = -1; public GearThing Thing; }
// one slot of a set: the part whose wanted item goes there (the two rings may stand crosswise) and whether it is there unbroken
public struct GearFit { public GearSlotNow At; public string Part, Want; public bool Ok; }
public sealed class GearFillState
{
    public IList<GearSet> Sets = new List<GearSet>();
    public int Worn = -1;
    public List<GearSlotNow> Slots = new List<GearSlotNow>(), Bag = new List<GearSlotNow>();
    public HashSet<int> Rest = new HashSet<int>();   // slots a swap failed on lately: neither given nor taken from
}
public struct GearSwap { public GearSlotNow From, To; }

// a set as the report's gear_sets says it
public static class GearSetReport
{
    // slots: as the fill reads them · filled, kept: GearSetFill.FromBag · why: what it is worn for ("": nothing to say) · weaponHere: its weapon is in the bag ·
    // pieces: what the slots of a set not worn hold, in the equipment line's form
    public static string Line(GearSet s, bool worn, string why, IList<GearSlotNow> slots, ICollection<int> filled, ICollection<int> kept, bool weaponHere, IList<string> pieces)
    {
        List<string> away = new List<string>(), coming = new List<string>(), here = new List<string>(), changed = new List<string>();
        foreach (var fit in GearSetFill.Fits(s, slots))
        {
            if (fit.Ok || fit.Want == "") continue;
            var into = filled.Contains(fit.At.Slot) ? coming : kept.Contains(fit.At.Slot) ? here : fit.At.Thing?.Item != fit.Want ? away : null;   // broken in its own slot is not away
            into?.Add(GearParts.Name(fit.Part) + " " + fit.Want);
        }
        foreach (var part in GearParts.All)
            if (s.Hand.TryGetValue(part, out var h)) changed.Add($"{GearParts.Name(part)} {(h == "" ? "비움" : h)}(세팅은 {(s.PartOf(part) == "" ? "정하지 않음" : s.PartOf(part))})");
        var l = new List<string>();
        void Say(string head, IList<string> of, string tail = "") { if (of != null && of.Count > 0) l.Add(head + string.Join(", ", of) + tail); }
        if (worn) l.Add("입는 중" + (string.IsNullOrEmpty(why) ? "" : $"({why})"));
        if (!GearSetFill.Ready(s, slots)) l.Add($"준비 중({GearSetFill.NotReadyText(s, slots)})");
        if (s.When.Count > 0) l.Add("쓸 때: " + s.WhenText());
        if (s.Note != "") l.Add(s.Note);
        Say("없음: ", away);
        Say("가방에 있음: ", coming, "(다음 단계 전에 채움)");
        Say("가방에 있음: ", here);
        if (s.Weapon != "") l.Add($"무기 {s.Weapon}{(weaponHere ? "" : " 없음")}");
        Say("달라진 부위: ", changed);
        if (!worn) Say("칸: ", pieces);
        return s.Name + (s.Default ? "(기본)" : "") + (l.Count == 0 ? "" : " — " + string.Join(" · ", l));
    }
}

public static class GearSetFill
{
    public static List<GearFit> Fits(GearSet s, IList<GearSlotNow> slots)
    {
        var l = new List<GearFit>();
        bool Has(GearSlotNow at, string want) => want != "" && at?.Thing != null && !at.Thing.Broken && at.Thing.Item == want;
        GearSlotNow Of(string part) { foreach (var x in slots) if (x.Preset == s.Preset && x.Part == part) return x; return null; }
        var r1 = Of("ring1"); var r2 = Of("ring2"); string w1 = s.Want("ring1"), w2 = s.Want("ring2");
        bool cross = r1 != null && r2 != null && (Has(r1, w2) ? 1 : 0) + (Has(r2, w1) ? 1 : 0) > (Has(r1, w1) ? 1 : 0) + (Has(r2, w2) ? 1 : 0);
        foreach (var part in GearParts.All)
        {
            var at = Of(part); if (at == null) continue;
            string of = !cross ? part : part == "ring1" ? "ring2" : part == "ring2" ? "ring1" : part, want = s.Want(of);
            l.Add(new GearFit { At = at, Part = of, Want = want, Ok = Has(at, want) });
        }
        return l;
    }

    // the set's head, chest and legs slots all hold an unbroken piece, the wanted one or not
    public static bool Ready(GearSet s, IList<GearSlotNow> slots)
    {
        int n = 0;
        foreach (var x in slots) if (x.Preset == s.Preset && GearParts.Armor(x.Part) && x.Thing != null && !x.Thing.Broken) n++;
        return n == 3;
    }
    // "머리 IronHelm 없음, 하의 IronPantsArmor 부서짐, 상의 비움"
    public static string NotReadyText(GearSet s, IList<GearSlotNow> slots)
    {
        var l = new List<string>();
        foreach (var fit in Fits(s, slots))
        {
            if (!GearParts.Armor(fit.At.Part) || fit.At.Thing != null && !fit.At.Thing.Broken) continue;
            l.Add(GearParts.Name(fit.At.Part) + " " + (fit.At.Thing != null ? fit.At.Thing.Item + " 부서짐" : fit.Want == "" ? "비움" : fit.Want + " 없음"));
        }
        return string.Join(", ", l);
    }
    // the sets, the worn one first
    public static List<GearSet> WornFirst(GearFillState f)
    {
        var l = new List<GearSet>();
        foreach (var s in f.Sets) if (s.Preset == f.Worn) l.Add(s);
        foreach (var s in f.Sets) if (s.Preset != f.Worn) l.Add(s);
        return l;
    }

    // the next two slots to swap; false: nothing to do. Every swap puts one more wanted item in its slot, or takes out one no set wants
    public static bool Next(GearFillState f, out GearSwap swap)
    {
        swap = default;
        var fits = new List<(GearSet set, List<GearFit> fits)>(); var right = new HashSet<int>();
        foreach (var s in WornFirst(f))
        {
            var l = Fits(s, f.Slots); fits.Add((s, l));
            foreach (var x in l) if (x.Ok) right.Add(x.At.Slot);
        }
        // a wanted item from the bag, else from a slot of another preset where it is not the wanted one
        foreach (var (set, l) in fits)
            foreach (var x in l)
            {
                if (x.Ok || x.Want == "" || f.Rest.Contains(x.At.Slot)) continue;
                var from = Best(f, f.Bag, x.Want, b => b.Thing.Free)
                    ?? Best(f, f.Slots, x.Want, b => b.Preset != set.Preset && !right.Contains(b.Slot)
                        && (!GearParts.Armor(x.At.Part) || x.At.Thing != null && !x.At.Thing.Broken || b.Preset != f.Worn && !fits.Exists(o => o.set.Preset == b.Preset)));
                if (from == null) continue;
                swap = new GearSwap { From = from, To = x.At }; return true;
            }
        var room = Room(f); if (room == null) return false;
        // an accessory or offhand its set does not want
        foreach (var (_, l) in fits)
        {
            GearSlotNow ring = null; int rings = 0, ringWants = 0;
            foreach (var x in l)
            {
                if (x.Ok || GearParts.Armor(x.At.Part)) continue;
                if (GearParts.Ring(x.At.Part))
                {
                    if (x.Want != "") ringWants++;
                    if (x.At.Thing == null) continue;
                    rings++; if (!f.Rest.Contains(x.At.Slot)) ring = x.At;   // ring2 comes last
                }
                else if (x.Want == "" && x.At.Thing != null && !f.Rest.Contains(x.At.Slot)) { swap = new GearSwap { From = x.At, To = room }; return true; }
            }
            if (ring != null && rings > ringWants) { swap = new GearSwap { From = ring, To = room }; return true; }
        }
        // everything in a preset with no set that is not worn
        foreach (var x in f.Slots)
            if (x.Thing != null && x.Preset != f.Worn && !f.Rest.Contains(x.Slot) && !fits.Exists(o => o.set.Preset == x.Preset)) { swap = new GearSwap { From = x, To = room }; return true; }
        return false;
    }
    // every swap made (f is changed to that)
    static void RunOut(GearFillState f)
    {
        for (int i = 0; i < 64 && Next(f, out var sw); i++)
        {
            var t = sw.From.Thing; sw.From.Thing = sw.To.Thing; sw.To.Thing = t;
        }
    }
    // whether the set would be ready once every swap was made (f is changed to that)
    public static bool CanReady(GearFillState f, GearSet s) { RunOut(f); return Ready(s, f.Slots); }
    // the preset slots whose wanted piece is in the bag: filled — the fill puts it there; kept — it stays in the bag. missing: the wanted item of each slot
    // whose piece is not in it once every swap was made, nor in the bag. One piece counts for one slot
    public static (HashSet<int> filled, HashSet<int> kept, List<string> missing) FromBag(GearFillState f)
    {
        List<GearSlotNow> Copy(List<GearSlotNow> l) => l.ConvertAll(x => new GearSlotNow { Slot = x.Slot, Part = x.Part, Preset = x.Preset, Thing = x.Thing });
        var end = new GearFillState { Sets = f.Sets, Worn = f.Worn, Rest = f.Rest, Slots = Copy(f.Slots), Bag = Copy(f.Bag) };
        RunOut(end);
        var bag = new List<GearThing>(); foreach (var x in f.Bag) if (x.Thing != null && !x.Thing.Broken) bag.Add(x.Thing);
        var filled = new HashSet<int>(); var kept = new HashSet<int>(); var missing = new List<string>();
        foreach (var x in end.Slots) if (x.Thing != null && bag.Remove(x.Thing)) filled.Add(x.Slot);
        foreach (var s in WornFirst(end))
            foreach (var fit in Fits(s, end.Slots))
            {
                if (fit.Ok || fit.Want == "") continue;
                int k = bag.FindIndex(t => t.Item == fit.Want);
                if (k >= 0) { bag.RemoveAt(k); kept.Add(fit.At.Slot); } else missing.Add(fit.Want);
            }
        return (filled, kept, missing);
    }
    // what the sets wait for: FromBag's missing, then each weapon the sets name that is not here, once
    public static List<string> Missing(GearFillState f, Func<string, bool> weaponHere)
    {
        var missing = FromBag(f).missing; var weapons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in f.Sets) if (s.Weapon != "" && weapons.Add(s.Weapon) && !weaponHere(s.Weapon)) missing.Add(s.Weapon);
        return missing;
    }
    // a bag piece stays for a step left that uses it, that makes or gathers its item (the bag's are counted), or that names its slot and no item
    public static bool StepKeeps(GearPiece p, List<PlanStep> left)
        => AIUnusedGear.PlanUseOf(p, left, null, false).Kind == GearPlanUseKind.Step
            || left.Exists(st => st.Do == "craft" || st.Do == "gather" ? string.Equals(st.Item, p.Item, StringComparison.OrdinalIgnoreCase) : AIInventoryGoalForm.NoItem(st.Item) && AISlotPins.Names(st, p.Slot));
    static GearSlotNow Best(GearFillState f, List<GearSlotNow> among, string item, Func<GearSlotNow, bool> may)
    {
        GearSlotNow best = null;
        foreach (var x in among)
        {
            if (x.Thing == null || x.Thing.Broken || x.Thing.Item != item || f.Rest.Contains(x.Slot) || !may(x)) continue;
            if (best == null || Before(x.Thing.Variation, x.Thing.Dur, x.Slot, best.Thing.Variation, best.Thing.Dur, best.Slot)) best = x;
        }
        return best;
    }
    // of the same item: the higher variation, then the more durability, then the lower slot
    public static bool Before(int variation, int dur, int slot, int variationB, int durB, int slotB)
        => variation != variationB ? variation > variationB : dur != durB ? dur > durB : slot < slotB;
    // an empty bag slot: past the hotbar first
    static GearSlotNow Room(GearFillState f)
    {
        GearSlotNow hot = null;
        foreach (var x in f.Bag)
        {
            if (x.Thing != null || f.Rest.Contains(x.Slot)) continue;
            if (x.Slot >= 10) return x;
            hot = hot ?? x;
        }
        return hot;
    }
}
