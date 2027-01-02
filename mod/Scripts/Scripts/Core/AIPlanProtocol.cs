// AIPlanProtocol — reads the ai-bridge's reply to POST /v1/plan (refactor plan 2-계획.md S1). Unity-free on purpose:
// Tools/core-tests links Scripts/Core and checks it against the fixtures in Tools/ai-bridge/test/fixtures/plan.
// (If the game turns out not to compile Scripts/Core, this file moves flat to Scripts/AICorePlanProtocol.cs: a rename
// only, plus the core-tests link path.)
//
// Replaces AIPlanner's hand reader (Field/ObjectAt), which looked for the first "key": anywhere in the text (nested
// objects included) and cut strings at the next quote without undoing JSON escapes. This one parses the JSON
// (ExpJson.Parse) and reads top-level keys only. Accepted change (user, 2026-11-04): escaped and nested input now
// reads correctly. Everything else keeps the old values on purpose:
//   - *Raw strings are what the old Field() gave: a JSON string -> its (now decoded) text, JSON null -> "null" (so the
//     log still says error=null and a store item null is still the string "null"), a number -> its JSON text, true /
//     false -> "true" / "false", a missing key -> null. An object or array -> null (the old reader returned a cut
//     fragment there; the bridge never sends one in these keys).
//   - Integers (for.report, for.goal_rev, goal.count): an integral number in int range, or a string int.TryParse
//     accepts, else -1 (the old ToInt(Field(...))). A JSON 3.0 now reads 3 (old: -1); unreachable, the bridge
//     re-serialises with JSON.stringify.
//   - A body that is not a JSON object (cut, empty, HTML): every field null, Answer null. The old reader could still
//     pick keys out of a cut body; the bridge always sends a whole JSON body (UnityWebRequest gives the whole body).
using System.Collections.Generic;
using System.Globalization;

public sealed class PlanReply
{
    public bool PrecisionTacticReady;
    public bool Parsed;              // the body is a JSON object
    public string ErrorRaw;          // top-level "error"
    public string DetailRaw;         // top-level "detail"
    public string RetryAfterRaw;     // top-level "retry_after_s"
    public string RecallSummaryRaw;  // top-level "recall_summary"
    public string MemDbNoteRaw;      // top-level "memdb_note" (기억 SQLite B10): the bridge's note on its memory database read, only when it changed; null otherwise
    public string ShapeDroppedRaw;   // top-level "shape_dropped" (문구 BC L20): what the bridge's shape check took out of the answer (protocol.mjs shape: one line a part); null when nothing
    public PlanAnswer Answer;        // top-level "answer" when it is an object
    public DeepReply Deep;           // top-level "deep" when it is an object: the member's deep thought's judgments of its gear (beside an error too); null: none
    public HubReply Hub;             // top-level "hub" when it is an object: world-level base hub policy and shared farm_request envelope; null: none
}

// The reply's "deep": {"on":true,"seen":{"at":<s>,"next":<n>},"gear":[{"at":<ms>,"pieces":[{"id":"g412","item":"…","do":"keep","why":"…"}]}]}
//   On    the member's deep thought is on
//   Seen  the list it last saw: when it was made and the ledger's next number then (0: none)
//   Gear  its judgments not yet told as applied, a batch per turn; with "stock":{"at":<s>,"keep":[{"id":"g88","item":"…","n":2}]} when it said how many of
//         an item stay in the base's chests (at: when the list it saw was made); with "sets":"{\"sets\":[…]}" when it wrote its gear sets, the whole
//         list as a text (GearSetBook.Receive)
//   Angle the direction it set for exploring, "explore_angle":{"v":90,"at":<ms>} (null: none — not set, or no angle in the value)
public sealed class DeepReply { public bool On; public long SeenAt; public int SeenNext; public List<DeepBatch> Gear = new List<DeepBatch>(); public int? Angle; public long AngleAt; public bool HasRetreat; public long RetreatAt; public long RetreatSceneAt; public bool RetreatClear; public CombatRetreatPatch Retreat; }

public sealed class HubReply
{
    public bool On;
    public int Rev;
    public bool KeepSkip;
    public bool HasSkipArray;
    public bool HasSkip => HasSkipArray || KeepSkip;
    public List<HubSkipRule> Skip = new List<HubSkipRule>();
    public long FarmReqAt;
    public string FarmReqWhy = "";
}
public sealed class DeepBatch { public long At; public List<DeepPieceAnswer> Pieces = new List<DeepPieceAnswer>(); public long StockAt; public List<DeepStockAnswer> Stock = new List<DeepStockAnswer>(); public string Sets; }   // Sets null: none
// one piece: its ledger number, the item it was shown as, keep / share / unused, the deep thought's words
public sealed class DeepPieceAnswer { public int N; public string Item = "", Do = "", Why = ""; }
// one item of the base's chests: the ledger number that stood for it, its name, how many of it stay
public sealed class DeepStockAnswer { public int N, Keep; public string Item = ""; }

public sealed class PlanAnswer
{
    public string Decision, Say, Why;            // *Raw rule (see above)
    public string Problem;                       // "problem": a problem the upper LLM reports (자연어 명령 decision 6)
    public string Order;                         // "order": what the answer does with the host's instruction (follow / defer / drop / done / answered), 자연어 명령
    // "orders": {"<id>": value} for earlier open host instructions (재검수 R3); null when missing or not an object. Keys
    // that are not integers and values that are not strings are left out.
    public Dictionary<int, string> Orders;
    // "valuable": {"<ObjectID>": true|false} — kinds the upper LLM adds to / removes from the valuable set (2026-11-08).
    // Entries that are not booleans are left out; null when missing or not an object.
    public Dictionary<string, bool> Valuable;
    // "lock": {"<ObjectID>": true | false | 0 … 9999} — how many of each named item a store that names no item leaves in the bag
    // (LockValueOf). Entries of a bad name or value go to LockBad (the planner names them in an event); null when missing or not an object
    public Dictionary<string, int> Lock; public List<string> LockBad;
    public Dictionary<string, bool> Hotbar; public List<string> HotbarBad;
    // 안 쓰는 물건 정리 X6 (design.md 4-3, 결정 N3): "gear": {"u1": "keep" | "share" | "unused"} — the LLM's judgment of the gear pieces its report
    // numbered (lower case, spaces at the ends off). Entries of a bad key or value go to GearBad (named in an event); null when missing
    public Dictionary<string, string> Gear; public List<string> GearBad;
    // "gone": {"f12": "forget"} — base facilities gone from their tile that are forgotten, by the number of their row in state.world.base_gone.
    // Entries of a bad key or value go to GoneBad (named in an event); null when missing or not an object
    public List<int> Gone; public List<string> GoneBad;
    // "step" (2026-11-08 목표계층): {"count": N} changes the current gather/craft step's quantity (StepCount, -2 when not a
    // positive integer), {"stop": true} ends the current step now. HasStep false when missing or not an object.
    public bool HasStep; public int StepCount = -1; public bool StepStop;
    // "extra": the whole secondary-goal list [{item, count, why}]; null when missing or not an array (an empty array
    // clears). An entry that is not an object or has a bad count is kept with Count -2 (the planner drops it by name).
    public List<ExtraGoal> Extra;
    // "avoid" (실기 D7, 2026-11-09): the whole avoid-zone list [{at, r, why}]; null when missing or not an array (an empty
    // array clears). An entry that is not an object keeps At null; a missing / bad r is -1 / -2 (the planner drops it by name).
    public List<AvoidInput> Avoid;
    // "base" (제작쪽 실기결함 2, 2026-11-13): the world's base actions the host asked for, [{do, at}] (an object alone is one
    // action); null when missing or neither. An entry that is not an object keeps Do null (the planner names it). Applied
    // only while the answer follows or ends a host instruction (AIWorldBaseRules.OrderFor).
    public List<BaseInput> Base;
    // "coop": shared cooperation board operations (single object or array up to 2); null when missing or neither.
    public List<CoopInput> Coop;
    public PlanPrefInput PlanPref;
    public bool HasTactic, TacticClear;
    public SurfacePrecisionTactic Tactic;
    public bool HasRetreat; public bool RetreatClear; public CombatRetreatPatch Retreat;
    // "farm_plan": "again" — the member asks the base design for the farm plan made again for the seeds now (any member; a JSON true
    // reads the same). Anything else, or missing: false (AIPlanner.ApplyFarmPlanAsk).
    public bool FarmPlanAgain;
    public bool HasFor; public int ForReport = -1, ForGoalRev = -1;     // "for" when it is an object
    public bool HasGoal; public string GoalDo, GoalItem, GoalWhere, GoalMode, GoalSecond; public int GoalCount = -1;   // "goal" when it is an object (where: goto / place, 제작대-놓기)
    public int GoalKeep = -1, GoalSlot = -1;
    public int[] GoalSlots;
    public bool GoalAll, GoalSlotsInvalid, GoalAllInvalid, GoalAllGiven, GoalCountGiven;
    public string GoalFrom;
    public bool GoalFromInvalid;
    public string GoalGearSet;   // equip: the gear set it names ("set")
    public bool GoalGearSetInvalid;
    public bool GoalOtherField;   // look / sort_chest / pickup: the goal carried a field these verbs do not take (WhereOnlyOtherField)
    public int GoalMaxCount = -1;
    public int GoalMaxOrder = -1;
    public string GoalCountIs;   // 목표 수 규칙: gather / craft "total" / "more"; null = left out or not one of the two (AIGoalCount)
    // "plan": goal steps in order (합의 3e), each read like "goal"; null when the key is missing or not an array. A step
    // that is not an object is kept as an empty step (the planner rejects it with its number).
    public List<PlanStep> Plan;
    // "about" (2026-11-11 기억 연결): the memory keys the answer says it is about (o:<number> / n:<name> / area:<name> /
    // p:<name>), as AIPlanProtocol.AboutKeys read them; null when missing, not an array or nothing valid in it. They go
    // into the d.about of the chat / order / plan_result events this answer makes, never into their ents.
    public List<string> About;
    // "help" (무덤 채팅 요청, 2026-11-17): the upper LLM marks its say as a help request to the host about a grave — "grave"
    // (case and white space aside; a JSON true reads the same). Anything else, or missing: false. Since 무덤도움판정
    // (2026-11-23) it is only logged: whether the say is a help request is the yes/no model's (AIVitals.GraveHelpSaid).
    public bool HelpGrave;
}

// One entry of an answer's "avoid" as read (실기 D7; validated by AIAvoidList.Valid in Core/AIAvoidZones): R -1 missing,
// -2 not a positive integer. Kept here so the test projects that link this reader alone still build.
public sealed class AvoidInput
{
    public string At;
    public int R = -1;
    public string Why = "";
}

// One entry of an answer's "base" as read (제작쪽 실기결함 2; checked by AIWorldBaseRules): Do null when the entry is not an
// object, At null when missing (the host's tile), Note null when missing (area_redo's gist of the host's words). Kept here like AvoidInput.
public sealed class BaseInput
{
    public string Do;
    public string At;
    public string Note;
}

// One entry of an answer's "coop" as read (validated by AICoopBoard): Op null when the entry is not an object;
// Count / Need -1 when missing, -2 when not a positive integer; To normalized to a list of trimmed strings.
public sealed class CoopInput
{
    public string Op;
    public string Id;
    public string Kind;
    public string What;
    public string Where;
    public string Item;
    public int Count = -1;
    public int Need = -1;
    public string Note;
    public List<string> To;
    public bool Invalid;
    public string InvalidReason;
}

public static class AIPlanProtocol
{
    public static PlanReply Read(string body)
    {
        var r = new PlanReply();
        var d = string.IsNullOrEmpty(body) ? null : ExpJson.Parse(body) as Dictionary<string, object>;
        if (d == null) return r;
        r.Parsed = true;
        r.PrecisionTacticReady = AISceneJson.GetB(d, "precision_tactic");
        r.ErrorRaw = Raw(d, "error");
        r.DetailRaw = Raw(d, "detail");
        r.RetryAfterRaw = Raw(d, "retry_after_s");
        r.RecallSummaryRaw = Raw(d, "recall_summary");
        r.MemDbNoteRaw = Raw(d, "memdb_note");
        r.ShapeDroppedRaw = Raw(d, "shape_dropped");
        r.Deep = ReadDeep(d);
        r.Hub = ReadHub(d);
        if (d.TryGetValue("answer", out var av) && av is Dictionary<string, object> a)
        {
            var p = new PlanAnswer { Decision = Raw(a, "decision"), Say = Raw(a, "say"), Why = Raw(a, "why"), Order = Raw(a, "order"), Problem = Raw(a, "problem") };
            if (a.TryGetValue("for", out var fv) && fv is Dictionary<string, object> f)
            {
                p.HasFor = true;
                p.ForReport = Int(f, "report");
                p.ForGoalRev = Int(f, "goal_rev");
            }
            if (a.TryGetValue("goal", out var gv) && gv is Dictionary<string, object> g)
            {
                p.HasGoal = true;
                p.GoalDo = Raw(g, "do");
                p.GoalMode = Selector(g, "mode");
                p.GoalSecond = Selector(g, "second");
                p.GoalItem = GoalText(g, "item");
                p.GoalCount = GoalCount(g);
                p.GoalWhere = GoalText(g, "where");
                p.GoalKeep = GoalOptionalInt(g, "keep");
                p.GoalSlot = GoalOptionalInt(g, "slot");
                p.GoalSlots = GoalOptionalIntArray(g, "slots", out p.GoalSlotsInvalid);
                p.GoalAll = GoalOptionalBool(g, "all", out p.GoalAllGiven, out p.GoalAllInvalid);
                p.GoalFrom = GoalOptionalString(g, "from", out p.GoalFromInvalid);
                p.GoalGearSet = GearSetName(g, out p.GoalGearSetInvalid);
                p.GoalCountGiven = g.ContainsKey("count");
                p.GoalOtherField = WhereOnlyOtherField(g);
                p.GoalMaxCount = ExplicitMaxCount(g);
                p.GoalMaxOrder = ExplicitPositive(g, "max_order");
                p.GoalCountIs = AIGoalCount.Counted(p.GoalDo) ? AIGoalCount.Normalize(Raw(g, "count_is")) : null;   // 목표 수 규칙
            }
            if (a.TryGetValue("orders", out var ov) && ov is Dictionary<string, object> om)
            {
                p.Orders = new Dictionary<int, string>();
                foreach (var kv in om) if (int.TryParse(kv.Key, out int id) && kv.Value is string sv) p.Orders[id] = sv;
            }
            if (a.TryGetValue("valuable", out var vv) && vv is Dictionary<string, object> vm)
            {
                p.Valuable = new Dictionary<string, bool>();
                foreach (var kv in vm) if (kv.Value is bool b) p.Valuable[kv.Key] = b;
            }
            if (a.TryGetValue("lock", out var lockv) && lockv is Dictionary<string, object> lockm)
            {
                p.Lock = new Dictionary<string, int>(System.StringComparer.Ordinal); p.LockBad = new List<string>();
                foreach (var kv in lockm)
                {
                    if (LockNameOk(kv.Key) && LockValueOf(kv.Value, out int keep)) p.Lock[kv.Key] = keep;
                    else p.LockBad.Add(kv.Key);
                }
            }
            if (a.TryGetValue("hotbar", out var hotbarValue) && hotbarValue is Dictionary<string, object> hotbarMap)
            {
                p.Hotbar = new Dictionary<string, bool>(System.StringComparer.Ordinal); p.HotbarBad = new List<string>();
                foreach (var kv in hotbarMap)
                {
                    if (LockNameOk(kv.Key) && kv.Value is bool pin) p.Hotbar[kv.Key] = pin;
                    else p.HotbarBad.Add(kv.Key);
                }
            }
            if (a.TryGetValue("gear", out var gearv) && gearv is Dictionary<string, object> gearm)   // 안 쓰는 물건 정리 X6
            {
                p.Gear = new Dictionary<string, string>(System.StringComparer.Ordinal); p.GearBad = new List<string>();
                foreach (var kv in gearm)
                {
                    if (GearKeyOk(kv.Key) && GearValueOf(kv.Value, out string w)) p.Gear[kv.Key] = w;
                    else p.GearBad.Add(kv.Key);
                }
            }
            if (a.TryGetValue("gone", out var gonev) && gonev is Dictionary<string, object> gonem)
            {
                p.Gone = new List<int>(); p.GoneBad = new List<string>();
                foreach (var kv in gonem)
                {
                    if (GoneKeyOf(kv.Key, out int n) && GoneValueOk(kv.Value)) p.Gone.Add(n);
                    else p.GoneBad.Add(kv.Key);
                }
            }
            if (a.TryGetValue("step", out var sv2) && sv2 is Dictionary<string, object> sm)
            {
                p.HasStep = true;
                if (sm.ContainsKey("count")) p.StepCount = ExplicitPositive(sm, "count");
                p.StepStop = sm.TryGetValue("stop", out var stopv) && stopv is bool sb && sb;
            }
            if (a.TryGetValue("extra", out var ev) && ev is List<object> el)
            {
                p.Extra = new List<ExtraGoal>();
                foreach (var x in el)
                {
                    var e = x as Dictionary<string, object>;
                    if (e == null) { p.Extra.Add(new ExtraGoal { Item = null, Count = -2 }); continue; }
                    string why = Raw(e, "why");
                    p.Extra.Add(new ExtraGoal { Item = e.TryGetValue("item", out var iv) ? iv as string : null, Count = ExplicitPositive(e, "count"), Why = why == null || why == "null" ? "" : why });
                }
            }
            if (a.TryGetValue("avoid", out var avv) && avv is List<object> avl)
            {
                p.Avoid = new List<AvoidInput>();
                foreach (var x in avl)
                {
                    var e = x as Dictionary<string, object>;
                    if (e == null) { p.Avoid.Add(new AvoidInput { At = null, R = -2 }); continue; }
                    string why = Raw(e, "why");
                    p.Avoid.Add(new AvoidInput { At = e.TryGetValue("at", out var atv) ? atv as string : null, R = ExplicitPositive(e, "r"), Why = why == null || why == "null" ? "" : why });
                }
            }
            if (a.TryGetValue("base", out var bv) && (bv is List<object> || bv is Dictionary<string, object>))
            {
                p.Base = new List<BaseInput>();
                foreach (var x in bv is List<object> bl ? bl : new List<object> { bv })
                {
                    var e = x as Dictionary<string, object>;
                    p.Base.Add(e == null ? new BaseInput() : new BaseInput { Do = e.TryGetValue("do", out var dv) ? dv as string : null, At = e.TryGetValue("at", out var atv2) ? atv2 as string : null,
                                                             Note = e.TryGetValue("note", out var nv2) ? nv2 as string : null });
                }
            }
            if (a.TryGetValue("coop", out var cv)) p.Coop = ReadCoop(cv);
            if (a.TryGetValue("plan_pref", out var ppv) && ppv is Dictionary<string, object> ppm)
                p.PlanPref = ReadPlanPref(ppm);
            if (a.TryGetValue("tactic", out var tv))
            {
                p.TacticClear = tv == null || (tv is Dictionary<string, object> tm && tm.Count == 0);
                p.HasTactic = p.TacticClear || PrecisionTacticJson.TryReadSurfaceTactic(tv, out p.Tactic);
            }
            if (a.TryGetValue("retreat", out var rtv))
            {
                if (rtv == null)
                {
                    p.HasRetreat = true;
                    p.RetreatClear = true;
                }
                else if (rtv is Dictionary<string, object> rtm && AICombatRetreatPolicy.ParsePatch(rtm, out var rPatch, out bool rClear))
                {
                    p.HasRetreat = true;
                    p.RetreatClear = rClear;
                    p.Retreat = rPatch;
                }
            }
            if (a.TryGetValue("plan", out var pv) && pv is List<object> pl)
            {
                p.Plan = new List<PlanStep>();
                foreach (var x in pl)
                {
                    var st = x as Dictionary<string, object>;
                    var step = st == null ? new PlanStep(null, null, -1) : new PlanStep(Raw(st, "do"), GoalText(st, "item"), GoalCount(st), GoalText(st, "where"), GoalOptionalInt(st, "keep"), GoalOptionalInt(st, "slot"), Selector(st, "mode"), Selector(st, "second"), ExplicitMaxCount(st), ExplicitPositive(st, "max_order"));
                    if (st != null)
                    {
                        step.Slots = GoalOptionalIntArray(st, "slots", out step.SlotsInvalid);
                        step.All = GoalOptionalBool(st, "all", out step.AllGiven, out step.AllInvalid);
                        step.From = GoalOptionalString(st, "from", out step.FromInvalid);
                        step.GearSet = GearSetName(st, out step.GearSetInvalid);
                        step.CountGiven = st.ContainsKey("count");
                        step.OtherField = WhereOnlyOtherField(st);
                        if (AIGoalCount.Counted(step.Do)) step.CountIs = AIGoalCount.Normalize(Raw(st, "count_is"));
                    }
                    p.Plan.Add(step);
                }
            }
            if (a.TryGetValue("about", out var abv)) p.About = AboutKeys(abv);
            if (a.TryGetValue("farm_plan", out var fpv)) p.FarmPlanAgain = fpv is bool fb ? fb : fpv is string fs && fs.Trim().ToLowerInvariant() == "again";
            if (a.TryGetValue("help", out var hv)) p.HelpGrave = hv is bool hb ? hb : hv is string hs && hs.Trim().ToLowerInvariant() == "grave";
            r.Answer = p;
        }
        return r;
    }

    private static DeepReply ReadDeep(Dictionary<string, object> d)
    {
        var o = ExpJson.GetO(d, "deep"); if (o == null) return null;
        var r = new DeepReply { On = o.TryGetValue("on", out var on) && on is bool b && b };
        var seen = ExpJson.GetO(o, "seen");
        if (seen != null) { r.SeenAt = ExpJson.GetL(seen, "at"); r.SeenNext = ExpJson.GetI(seen, "next"); }
        if (o.TryGetValue("gear", out var gv) && gv is List<object> gear)
            foreach (var x in gear)
            {
                if (!(x is Dictionary<string, object> g)) continue;
                var batch = new DeepBatch { At = ExpJson.GetL(g, "at") };
                if (g.TryGetValue("pieces", out var pv) && pv is List<object> pieces)
                    foreach (var y in pieces)
                        if (y is Dictionary<string, object> p && GearNumberOf(ExpJson.GetS(p, "id"), out int n) && GearValueOf(p.TryGetValue("do", out var dv) ? dv : null, out string w))
                            batch.Pieces.Add(new DeepPieceAnswer { N = n, Item = ExpJson.GetS(p, "item"), Do = w, Why = ExpJson.GetS(p, "why") });
                var stock = ExpJson.GetO(g, "stock");
                if (stock != null && stock.TryGetValue("keep", out var kv) && kv is List<object> keep)
                {
                    batch.StockAt = ExpJson.GetL(stock, "at");
                    foreach (var y in keep)
                        if (y is Dictionary<string, object> k && GearNumberOf(ExpJson.GetS(k, "id"), out int number) && ExpJson.TryInt32(k.TryGetValue("n", out var cv) ? cv : null, out int count) && count >= 0)
                            batch.Stock.Add(new DeepStockAnswer { N = number, Item = ExpJson.GetS(k, "item"), Keep = count });
                }
                if (g.TryGetValue("sets", out var sv) && sv is string sets) batch.Sets = sets;
                r.Gear.Add(batch);
            }
        var angle = ExpJson.GetO(o, "explore_angle");
        if (angle != null && ExpJson.TryInt32(angle.TryGetValue("v", out var av) ? av : null, out int degrees) && degrees >= 0 && degrees <= 359) { r.Angle = degrees; r.AngleAt = ExpJson.GetL(angle, "at"); }
        var ret = ExpJson.GetO(o, "retreat");
        if (ret != null)
        {
            long at = ExpJson.GetL(ret, "at");
            long sceneAt = ExpJson.GetL(ret, "scene_at");
            if (at > 0 && ret.TryGetValue("patch", out var rpv))
            {
                if (rpv == null)
                {
                    r.HasRetreat = true;
                    r.RetreatAt = at;
                    r.RetreatSceneAt = sceneAt;
                    r.RetreatClear = true;
                }
                else if (rpv is Dictionary<string, object> rpm && AICombatRetreatPolicy.ParsePatch(rpm, out var dPatch, out bool dClear))
                {
                    r.HasRetreat = true;
                    r.RetreatAt = at;
                    r.RetreatSceneAt = sceneAt;
                    r.RetreatClear = dClear;
                    r.Retreat = dPatch;
                }
            }
        }
        return r;
    }

    private static HubReply ReadHub(Dictionary<string, object> d)
    {
        var o = ExpJson.GetO(d, "hub");
        if (o == null) return null;
        var r = new HubReply { On = o.TryGetValue("on", out var on) && on is bool b && b };
        if (!r.On) return r;
        if (o.TryGetValue("rev", out var rv) && ExpJson.TryInt32(rv, out int rev) && rev >= 0)
            r.Rev = rev;
        if (o.TryGetValue("keep_skip", out var kv) && kv is bool kb && kb)
            r.KeepSkip = true;
        if (o.TryGetValue("skip", out var sv) && sv is List<object> skipList)
        {
            r.HasSkipArray = true;
            for (int i = 0; i < skipList.Count; i++)
            {
                if (!(skipList[i] is Dictionary<string, object> e)) continue;
                string item = ExpJson.GetS(e, "item").Trim();
                if (item.Length == 0) continue;
                if (!e.TryGetValue("resume_below", out var rbRaw) || !ExpJson.TryInt32(rbRaw, out int rb) || rb < 1)
                    continue;
                r.Skip.Add(new HubSkipRule { Item = item, ResumeBelow = rb });
            }
        }
        var farmReq = ExpJson.GetO(o, "farm_request");
        if (farmReq != null)
        {
            long at = ExpJson.GetL(farmReq, "at");
            string why = ExpJson.GetS(farmReq, "why").Trim();
            if (at > 0 && why.Length > 0)
            {
                r.FarmReqAt = at;
                r.FarmReqWhy = why;
            }
        }
        return r;
    }
    // "g412" → 412
    static bool GearNumberOf(string id, out int n)
    {
        n = 0;
        return id != null && id.Length > 1 && id[0] == 'g' && int.TryParse(id.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out n) && n > 0;
    }

    private static PlanPrefInput ReadPlanPref(Dictionary<string, object> d)
    {
        var pp = new PlanPrefInput();
        bool any = false;
        if (d.TryGetValue("clear", out var cv) && cv is bool cb && cb) { pp.Clear = true; any = true; }
        if (d.TryGetValue("remove", out var rv) && rv != null)
        {
            if (rv is string rs) { pp.Remove = new List<string> { rs }; any = true; }
            else if (rv is List<object> rl)
            {
                var list = new List<string>();
                foreach (var x in rl) if (x is string s) list.Add(s);
                if (list.Count > 0) { pp.Remove = list; any = true; }
            }
        }
        if (d.TryGetValue("set", out var sv) && sv is Dictionary<string, object> sm)
        {
            var list = new List<(string Id, string Text)>();
            foreach (var kv in sm) if (kv.Value is string s) list.Add((kv.Key, s));
            if (list.Count > 0) { pp.Set = list; any = true; }
        }
        if (d.TryGetValue("add", out var av) && av != null)
        {
            if (av is string s1) { pp.Add = new List<string> { s1 }; any = true; }
            else if (av is List<object> al)
            {
                var list = new List<string>();
                foreach (var x in al) if (x is string s) list.Add(s);
                if (list.Count > 0) { pp.Add = list; any = true; }
            }
        }
        if (d.TryGetValue("redesign", out var rdv) && rdv is string rds && !string.IsNullOrWhiteSpace(rds))
        {
            pp.Redesign = rds;
            any = true;
        }
        return any ? pp : null;
    }

    // a lock name is of the ObjectID form (as valuable: ^[A-Za-z][A-Za-z0-9_]{0,63}$); a value is true (AIBagLock.All: every one stays), false
    // or 0 (unlocked) or a whole 1 … 9999 (that many stay). The bridge reads it alike (protocol.mjs lock)
    public static bool LockNameOk(string n)
    {
        if (string.IsNullOrEmpty(n) || n.Length > 64 || !(n[0] >= 'A' && n[0] <= 'Z' || n[0] >= 'a' && n[0] <= 'z')) return false;
        foreach (char c in n) if (!(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_')) return false;
        return true;
    }
    // 안 쓰는 물건 정리 X6 (design 4-3): a gear key is ^u[0-9]{1,3}$; a value keep / share / unused (case and spaces at the ends ignored).
    // The bridge reads it alike (protocol.mjs gear); AIUnusedAsk uses these
    public static bool GearKeyOk(string k)
    {
        if (k == null || k.Length < 2 || k.Length > 4 || k[0] != 'u') return false;
        for (int i = 1; i < k.Length; i++) if (k[i] < '0' || k[i] > '9') return false;
        return true;
    }
    public static bool GearValueOf(object v, out string w)
    {
        w = (v as string)?.Trim().ToLowerInvariant();
        if (w == "keep" || w == "share" || w == "unused") return true;
        w = null; return false;
    }
    // a gone key is ^f[0-9]{1,6}$; its value forget (case and spaces at the ends ignored). The bridge reads it alike (protocol.mjs gone)
    public static bool GoneKeyOf(string k, out int n)
    {
        n = 0;
        if (k == null || k.Length < 2 || k.Length > 7 || k[0] != 'f') return false;
        for (int i = 1; i < k.Length; i++) { if (k[i] < '0' || k[i] > '9') return false; n = n * 10 + (k[i] - '0'); }
        return true;
    }
    public static bool GoneValueOk(object v) => (v as string)?.Trim().ToLowerInvariant() == "forget";
    public static bool LockValueOf(object v, out int keep)
    {
        keep = 0;
        if (v is bool b) { keep = b ? AIBagLock.All : 0; return true; }
        if (v is double d && d >= 0 && d <= AIBagLock.MaxKeep && d == System.Math.Floor(d)) { keep = (int)d; return true; }
        return false;
    }

    // An answer's "about" as memory keys: strings only, each made one form by AboutKey, no key twice (compared after
    // that), the first AboutMax kept. Null when the value is not an array or nothing valid is left. The bridge cleans it
    // by the same rule (Tools/ai-bridge/protocol.mjs aboutKey / aboutKeys).
    public const int AboutMax = 6, AboutMaxLen = 60;
    public static List<string> AboutKeys(object value)
    {
        var list = value as List<object>;
        if (list == null) return null;
        var keys = new List<string>();
        foreach (var x in list)
        {
            if (keys.Count >= AboutMax) break;
            string k = AboutKey(x as string);
            if (k == null || keys.Contains(k)) continue;
            keys.Add(k);
        }
        return keys.Count > 0 ? keys : null;
    }

    // One about key in its one form, or null: white space around the whole and around what follows the prefix goes
    // ("p: Luminous" -> "p:Luminous"); the prefix is o: / n: / area: / p: (as written, lower case) with something after
    // it; o: is digits only and loses leading zeros ("o:007" -> "o:7"); over AboutMaxLen characters after that: dropped,
    // not cut.
    public static string AboutKey(string raw)
    {
        if (raw == null) return null;
        string k = AboutTrim(raw);
        foreach (string pre in new[] { "o:", "n:", "area:", "p:" })
        {
            if (!k.StartsWith(pre, System.StringComparison.Ordinal)) continue;
            string rest = AboutTrim(k.Substring(pre.Length));
            if (rest.Length == 0) return null;
            if (pre == "o:")
            {
                for (int i = 0; i < rest.Length; i++) if (rest[i] < '0' || rest[i] > '9') return null;
                rest = rest.TrimStart('0');
                if (rest.Length == 0) rest = "0";
            }
            k = pre + rest;
            return k.Length <= AboutMaxLen ? k : null;
        }
        return null;
    }

    // The white space of an about key, the same fixed set as the bridge's (protocol.mjs ABOUT_WS): string.Trim and
    // JavaScript's trim differ (U+0085), so neither is used.
    private static bool AboutWs(char c) =>
        (c >= '\u0009' && c <= '\u000D') || c == '\u0020' || c == '\u0085' || c == '\u00A0' || c == '\u1680' || (c >= '\u2000' && c <= '\u200A')
        || c == '\u2028' || c == '\u2029' || c == '\u202F' || c == '\u205F' || c == '\u3000' || c == '\uFEFF';
    private static string AboutTrim(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && AboutWs(s[a])) a++;
        while (b > a && AboutWs(s[b - 1])) b--;
        return s.Substring(a, b - a);
    }

    // New life fields have a strict string contract. Keep invalid input distinguishable from omission.
    private static int ExplicitMaxCount(Dictionary<string, object> goal) => ExplicitPositive(goal, "max_count");
    private static int ExplicitPositive(Dictionary<string, object> goal, string key)
    {
        if (!goal.TryGetValue(key, out var value) || value == null) return -1;
        return value is double n && n >= 1 && n <= int.MaxValue && n == System.Math.Floor(n) ? (int)n : -2;
    }

    private static string Selector(Dictionary<string, object> d, string key)
    {
        if (!d.TryGetValue(key, out var value) || value == null) return null;
        return value is string text ? AILifeGoalForm.Text(text) : AILifeGoalForm.InvalidSelector;
    }

    private static int GoalCount(Dictionary<string, object> d)
    {
        string action = Raw(d, "do");
        if (action == "maintain")
        {
            if (!d.TryGetValue("count", out var maintenanceCount)) return -1;
            return maintenanceCount is double mn && mn >= 1 && mn <= int.MaxValue && mn == System.Math.Floor(mn) ? (int)mn : -2;
        }
        if (action != "farm" && action != "cook" && action != "smelt" && !Direct(action)) return Int(d, "count");
        if (!d.TryGetValue("count", out var value) || value == null) return -1;
        return value is double n && n >= 1 && n <= int.MaxValue && n == System.Math.Floor(n) ? (int)n : -2;
    }

    private static string DirectText(Dictionary<string, object> d, string key)
    {
        if (!d.TryGetValue(key, out var value) || value == null) return null;
        if (!(value is string text)) return AILifeGoalForm.InvalidSelector;
        string norm = AILifeGoalForm.Text(text);
        return norm ?? AILifeGoalForm.InvalidSelector;
    }

    private static string GoalText(Dictionary<string, object> d, string key)
    {
        string action = Raw(d, "do");
        if (Direct(action)) return DirectText(d, key);
        return action == "maintain" ? Selector(d, key) : Raw(d, key);
    }
    // sleep / use / look / sort_chest / pickup / clear_floor read their fields strictly: a field of the wrong type stays distinguishable from one left out
    private static bool Direct(string action) => action == "sleep" || action == "use" || action == "look" || action == "sort_chest" || action == "pickup" || action == "clear_floor";

    // look / sort_chest / pickup take where only; clear_floor takes where and optional item (any other non-null key outside count_is is rejected).
    public static bool WhereOnlyOtherField(Dictionary<string, object> d)
    {
        if (d == null) return false;
        string action = Raw(d, "do");
        if (action == "clear_floor")
        {
            foreach (var kv in d) if (kv.Value != null && kv.Key != "do" && kv.Key != "where" && kv.Key != "item" && kv.Key != "count_is") return true;
            return false;
        }
        if (action != "look" && action != "sort_chest" && action != "pickup") return false;
        foreach (var kv in d) if (kv.Value != null && kv.Key != "do" && kv.Key != "where" && kv.Key != "count_is") return true;
        return false;
    }

    private static int GoalOptionalInt(Dictionary<string, object> d, string key)
    {
        if (Raw(d, "do") != "maintain" && !Direct(Raw(d, "do"))) return Int(d, key);
        if (!d.TryGetValue(key, out var value) || value == null) return -1;
        return value is double n && n >= 0 && n <= int.MaxValue && n == System.Math.Floor(n) ? (int)n : -2;
    }

    // Parses an optional nonnegative unique int array (1..64); omitted or null is valid omission.
    private static int[] GoalOptionalIntArray(Dictionary<string, object> d, string key, out bool invalid)
    {
        invalid = false;
        if (d == null || !d.TryGetValue(key, out var value) || value == null) return null;
        var list = value as List<object>;
        if (list == null || list.Count == 0 || list.Count > 64) { invalid = true; return null; }
        var result = new int[list.Count];
        var seen = new HashSet<int>();
        for (int i = 0; i < list.Count; i++)
        {
            if (!(list[i] is double n) || n < 0 || n > int.MaxValue || n != System.Math.Floor(n)) { invalid = true; return null; }
            int v = (int)n;
            if (!seen.Add(v)) { invalid = true; return null; }
            result[i] = v;
        }
        return result;
    }

    // Parses an optional boolean field; omitted or null is valid omission, non-boolean sets invalid.
    private static bool GoalOptionalBool(Dictionary<string, object> d, string key, out bool given, out bool invalid)
    {
        given = false;
        invalid = false;
        if (d == null || !d.TryGetValue(key, out var value) || value == null) return false;
        if (value is bool b) { given = true; return b; }
        invalid = true;
        return false;
    }

    // Parses an optional string field; omitted or null is valid omission, non-string sets invalid.
    private static string GoalOptionalString(Dictionary<string, object> d, string key, out bool invalid)
    {
        invalid = false;
        if (d == null || !d.TryGetValue(key, out var value) || value == null) return null;
        if (value is string text) return text;
        invalid = true;
        return null;
    }
    // "set": a gear set's name with its ends trimmed; an empty one is as wrong as a value that is no text
    private static string GearSetName(Dictionary<string, object> d, out bool invalid)
    {
        string name = GoalOptionalString(d, "set", out invalid)?.Trim();
        if (name != "") return name;
        invalid = true;
        return null;
    }

    public static List<CoopInput> ReadCoop(object value)
    {
        if (value == null) return null;
        List<object> rawList;
        if (value is List<object> list) rawList = list;
        else if (value is Dictionary<string, object> single) rawList = new List<object> { single };
        else return null;

        var result = new List<CoopInput>(rawList.Count);
        for (int i = 0; i < rawList.Count; i++)
        {
            if (i >= 2)
            {
                result.Add(new CoopInput { Invalid = true, InvalidReason = "coop은 한 답에 최대 2개까지" });
                continue;
            }
            var e = rawList[i] as Dictionary<string, object>;
            if (e == null)
            {
                result.Add(new CoopInput { Invalid = true, InvalidReason = "객체가 아님" });
                continue;
            }
            var item = new CoopInput
            {
                Op = CoopString(e, "op", lower: true, out bool opBad),
                Id = CoopString(e, "id", lower: false, out bool idBad),
                Kind = CoopString(e, "kind", lower: true, out bool kindBad),
                What = CoopString(e, "what", lower: false, out bool whatBad),
                Where = CoopString(e, "where", lower: false, out bool whereBad),
                Item = CoopString(e, "item", lower: false, out bool itemBad),
                Note = CoopString(e, "note", lower: false, out bool noteBad),
                Count = ExplicitPositive(e, "count"),
                Need = ExplicitPositive(e, "need"),
                To = CoopToList(e, out bool toBad),
            };
            if (opBad) { item.Invalid = true; item.InvalidReason = "op은 문자열이어야 함"; }
            else if (idBad) { item.Invalid = true; item.InvalidReason = "id는 문자열이어야 함"; }
            else if (kindBad) { item.Invalid = true; item.InvalidReason = "kind는 문자열이어야 함"; }
            else if (whatBad) { item.Invalid = true; item.InvalidReason = "what은 문자열이어야 함"; }
            else if (whereBad) { item.Invalid = true; item.InvalidReason = "where는 문자열이어야 함"; }
            else if (itemBad) { item.Invalid = true; item.InvalidReason = "item은 문자열이어야 함"; }
            else if (noteBad) { item.Invalid = true; item.InvalidReason = "note는 문자열이어야 함"; }
            else if (toBad) { item.Invalid = true; item.InvalidReason = "to는 비지 않은 문자열 또는 문자열 배열이어야 함"; }
            result.Add(item);
        }
        return result;
    }

    private static string CoopString(Dictionary<string, object> d, string key, bool lower, out bool badType)
    {
        badType = false;
        if (d == null || !d.TryGetValue(key, out var v) || v == null) return null;
        if (!(v is string s)) { badType = true; return null; }
        string t = s.Trim();
        if (t.Length == 0) return null;
        return lower ? t.ToLowerInvariant() : t;
    }

    private static List<string> CoopToList(Dictionary<string, object> d, out bool bad)
    {
        bad = false;
        if (d == null || !d.TryGetValue("to", out var v) || v == null) return null;
        if (v is string s)
        {
            string t = s.Trim();
            if (t.Length == 0) { bad = true; return null; }
            return new List<string> { t };
        }
        if (v is List<object> list)
        {
            if (list.Count == 0) { bad = true; return null; }
            var res = new List<string>(list.Count);
            var seen = new HashSet<string>(System.StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i] is string es)) { bad = true; return null; }
                string t = es.Trim();
                if (t.Length == 0) { bad = true; return null; }
                if (seen.Add(t)) res.Add(t);
            }
            return res;
        }
        bad = true;
        return null;
    }

    // What the old Field(text, key) gave for this key (see the header).
    public static string Raw(Dictionary<string, object> d, string key)
    {
        if (d == null || !d.TryGetValue(key, out var v)) return null;
        if (v == null) return "null";
        if (v is string s) return s;
        if (v is bool b) return b ? "true" : "false";
        if (v is double x) return x.ToString("R", CultureInfo.InvariantCulture);
        return null;
    }

    // The old ToInt(Field(...)): -1 unless an int.
    public static int Int(Dictionary<string, object> d, string key)
    {
        if (d == null || !d.TryGetValue(key, out var v) || v == null) return -1;
        if (v is double x) return x >= int.MinValue && x <= int.MaxValue && x == System.Math.Floor(x) ? (int)x : -1;
        if (v is string s) return int.TryParse(s, out int i) ? i : -1;
        return -1;
    }
}
