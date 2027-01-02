// AIFarmPlanRules — 기지 설계 ①단계 B6 (설계 2026-11-15-기지설계-1단계 design.md 5.2 · 4.2, 9장 B6 · B10 줄): the farm_plan judge's
// text and the answer read again. Unity-free: core-tests FARMPLAN and the offline run (BasePlanTool, judge-run --kind farm_plan).
// The game makes the facts (seeds in bags, remembered chests and farm tiles, GrowData, the raw effects, the grounds, the zone's ground map and
// the blocks: the fit); F1 · F2 · F5 · F6 · F8 call it. The answer's beds are read here and checked by AIFarmBeds.
//   FarmPlanInput  one FarmSeedFact per available seed kind, retaining previous crops if the zone is unread,
//                  the farm zones' room (FarmRoom, 6A.8), the plan before, the host's words
//   Prompt         the instructions (5.2: not every seed; by effect, hunger, growing time, ground; a total over the room is fine —
//                  the base is widened then; a total of 10 tiles at least — the harvest brings seeds back), the seed lines, the answer shape
//   Check          one whole JSON object (the S1 rule, AIBaseAreaRules.Object), then
//                  - a crop whose seed is not one of the facts' seeds: dropped (a warning)
//                  - tiles a whole number 1~200, else that crop dropped; a seed twice: the second dropped
//                  - keep_seeds: known seeds not in crops only
//                  - no crop left, a total under 10 or over 400: ask again (once, with why), then None
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class FarmSeedFact
{
    public string Seed = "", Crop = "", Raw = "", Grounds = "";
    public int Bag, Chest, GrowSec, GroundOk = -1, Planted;
    public string Fixable = "";   // the usable blocks of its grounds with the ground fix on ("WallStoneBlock 6"; "" none): the line says a ground fix could seat it
    public bool RootSpreads;      // true when this seed grows into a root-spreading plant
    public int Count => Bag + Chest;
}

public sealed class FarmPlanInput
{
    public readonly List<FarmSeedFact> Seeds = new List<FarmSeedFact>();
    public int FarmRoom = -1;                                                     // -1: no farm zone yet; -2: the zone not read (모름, review-b10 좋음 9)
    public bool ExpandBlocked;
    public int Members;
    public readonly List<(string seed, int tiles)> Previous = new List<(string seed, int tiles)>();   // the plan before (crops)
    public readonly List<(FarmBed bed, int done)> PreviousBeds = new List<(FarmBed bed, int done)>();   // the plan before: its beds and the fix tiles done in each
    public readonly List<string> HostNotes = new List<string>();

    public bool CanPlan(FarmSeedFact seed) => seed.Count > 0 || seed.Planted > 0
        || (FarmRoom == -2 && Previous.Exists(c => c.seed == seed.Seed));
}

public sealed class FarmPlanVerdict
{
    public enum Kind { Accept, AskAgain, None }
    public Kind Result = Kind.None;
    public bool RootConfirmAsked;
    public string Error = "", Why = "", RetryNote = "";
    public readonly List<(string seed, int tiles, string why)> Crops = new List<(string seed, int tiles, string why)>();
    public readonly List<string> KeepSeeds = new List<string>();
    public readonly List<FarmBed> Beds = new List<FarmBed>();   // the answer's beds as given (AIFarmBeds.Read; checked when applied)
    public BasePlanFarmExpand Expand;
    public readonly List<string> Warnings = new List<string>();
    public int Total { get { int n = 0; foreach (var c in Crops) n += c.tiles; return n; } }
}

public static class AIFarmPlanRules
{
    public const int BedsCoordsRev = 3;   // a plan judged before this rev: its beds not shown again (their x could be the map head's digits)
    public const int PromptRev = 5, MaxTiles = 200, MinTotal = 10, MaxTotal = 400, AskMax = 2;

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

    // "HeartBerrySeed ×14(가방 9, 상자 5) → HeartBerry, 자람 약 600초, 날로: 배고픔 +8, 체력 +20 / 심는 바닥: 일군 Dirt·일군 Turf /
    //  밭 구역에 맞는 바닥 28칸 / 지금 심은 칸 4"; with Fixable "… / 지금 심은 칸 0 (바닥을 바꾸면 심을 수 있음: 쓸 수 있는 WallStoneBlock 6)"
    public static string Line(FarmSeedFact s)
    {
        var sb = new StringBuilder();
        sb.Append(s.Seed).Append(" ×").Append(I(s.Count)).Append("(가방 ").Append(I(s.Bag)).Append(", 상자 ").Append(I(s.Chest)).Append(')');
        sb.Append(" → ").Append(s.Crop == "" ? "?" : s.Crop);
        sb.Append(s.GrowSec > 0 ? $", 자람 약 {I(s.GrowSec)}초" : ", 자람 시간 모름");
        sb.Append(", 날로: ").Append(s.Raw == "" ? "효과 모름" : s.Raw);
        if (s.Grounds != "") sb.Append(" / 심는 바닥: ").Append(s.Grounds);
        if (s.GroundOk >= 0) sb.Append(" / 밭 구역에 맞는 바닥 ").Append(I(s.GroundOk)).Append("칸");
        sb.Append(" / 지금 심은 칸 ").Append(I(s.Planted));
        if (s.Fixable != "") sb.Append(" (바닥을 바꾸면 심을 수 있음: 쓸 수 있는 ").Append(s.Fixable).Append(')');
        if (s.RootSpreads) sb.Append(" [큰 뿌리 번식 — 일반 기지 밭 비권장]");
        return sb.ToString();
    }

    /// <summary>Whether the judge's text carries the ground fix's parts (the beds lines, the block line, the zone's ground map, the
    /// previous beds): a fit with the ground fix on.</summary>
    public static bool GroundText(FarmFit fit) => fit != null && fit.GroundOn;

    public static string Prompt(FarmPlanInput input, FarmFit fit = null, string retryNote = null)
    {
        var sb = new StringBuilder();
        bool ground = GroundText(fit);
        sb.Append("너는 Core Keeper 월드에서 AI 멤버들이 같이 쓰는 본 기지 밭에 어느 작물을 몇 칸 심을지 정한다.\n");
        sb.Append("- 모든 씨앗을 다 심지 말 것. 효과·배고픔·자람 시간·심을 바닥을 보고 몇 종을 몇 칸씩 고른다.\n");
        sb.Append("- 합계가 밭 구역 자리보다 커도 된다(그러면 기지를 넓힌다). 한 작물 1~").Append(I(MaxTiles)).Append("칸, 합계 ").Append(I(MaxTotal)).Append("칸까지.\n");
        sb.Append("- 합계는 ").Append(I(MinTotal)).Append("칸 이상으로 정한다(씨앗이 적어도 거두면 씨앗이 다시 나오니 밭을 미리 잡는다).\n");
        sb.Append("- 심지 않을 씨앗 가운데 나중을 위해 남겨 둘 것은 keep_seeds에 적는다(상자에 둔다).\n");
        sb.Append("- 주변 칸으로 통행을 막는 큰 뿌리를 번식시키는 씨앗은 일반 기지 밭에 심지 않고 keep_seeds에 둔다(호스트가 요청했거나 다른 심을 씨앗이 없을 때만 고른다).\n");
        sb.Append("- 씨앗 이름은 [씨앗] 줄의 이름을 그대로 쓴다.\n");
        if (ground)
        {
            sb.Append("- 밭 구역 칸에 작물을 앉히려면 beds에 작물·바닥·직사각형을 준다. 그 칸의 바닥이 다르면 프로그램이 삽으로 파고 맞는 블록으로 메운다(칸당 블록 1개).\n");
            sb.Append("- 칸을 파면 그 칸의 원래 바닥 블록(Wall…Block) 1개가 나오고, 다른 칸을 그 바닥으로 바꾸는 데 쓸 수 있다.\n");
            sb.Append("- #(쓸 수 없음) 칸은 쓰지 않고, @(작물) 칸과 '못 바꿈' 줄의 칸은 바닥을 바꾸지 않는다(이미 바닥이 맞는 @(작물) 칸은 그 작물 구역에 넣을 수 있다). 이미 맞는 칸을 먼저 쓴다. 한 번에 바꾸는 칸은 ").Append(I(AIFarmBeds.MaxFixes)).Append("칸까지. 앞서 바꾼 칸은 되도록 그대로 둔다.\n");
            sb.Append("- 블록은 기지 안 것만 쓴다. 모자라면 그만큼 줄이고 why에 적는다.\n");
            sb.Append("- 같은 작물·같은 바닥의 맞붙은 칸은 가능하면 큰 직사각형으로 합쳐 rects 수를 줄여 적는다(구역당 최대 ").Append(I(AIFarmBeds.MaxRects)).Append("개).\n");
            sb.Append("- beds의 rects는 직사각형 [x1,y1,x2,y2](양끝 포함) 목록이고, [밭 구역] 지도의 월드 칸 좌표로 준다: x는 지도 머리의 x= 범위 안 값, y는 줄 앞 숫자. 맨 윗줄의 끝자리 숫자를 그대로 좌표로 쓰지 않는다.\n");
            sb.Append("답은 JSON 하나만: {\"crops\":[{\"seed\":\"씨앗 이름\",\"tiles\":12,\"why\":\"한 줄\"}],\"beds\":[{\"seed\":\"씨앗 이름\",\"ground\":\"바닥 이름\",\"rects\":[[x1,y1,x2,y2]]}],\"keep_seeds\":[\"씨앗 이름\"],\"why\":\"한두 문장\"}\n\n");
        }
        else sb.Append("답은 JSON 하나만: {\"crops\":[{\"seed\":\"씨앗 이름\",\"tiles\":12,\"why\":\"한 줄\"}],\"keep_seeds\":[\"씨앗 이름\"],\"why\":\"한두 문장\"}\n\n");
        sb.Append("[사실]\n");
        sb.Append("멤버 ").Append(I(input.Members)).Append("명 · 밭 구역 자리 ").Append(input.FarmRoom == -2 ? "모름" : input.FarmRoom < 0 ? "아직 없음" : I(input.FarmRoom) + "칸").Append('\n');
        sb.Append(input.Previous.Count == 0 ? "앞 계획: 없음\n" : "앞 계획: " + string.Join(", ", input.Previous.ConvertAll(p => $"{p.seed} {I(p.tiles)}칸")) + '\n');
        if (ground) foreach (var p in PrevBeds(input, fit)) sb.Append(AIFarmBeds.PrevLine(p.bed, p.done)).Append('\n');
        sb.Append("호스트 말: ").Append(PlanHostNotes.Display(input.HostNotes)).Append("\n\n");
        sb.Append("[씨앗]\n");
        foreach (var s in input.Seeds) sb.Append(Line(s)).Append('\n');
        if (ground) sb.Append('\n').Append(AIFarmBeds.BlockLine(fit)).Append('\n').Append(MapOf(input, fit)).Append('\n');
        if (!string.IsNullOrEmpty(retryNote)) sb.Append('\n').Append(retryNote).Append('\n');
        return sb.ToString();
    }

    // the previous beds the text shows: the ones holding a zone tile now (a bed outside the zone now — an old answer's coordinates — not
    // shown again, nor in the map's window)
    static List<(FarmBed bed, int done)> PrevBeds(FarmPlanInput input, FarmFit fit) => input.PreviousBeds.FindAll(p => p.bed != null && AIFarmBeds.InZone(fit, p.bed));

    static string MapOf(FarmPlanInput input, FarmFit fit)
    {
        var prev = new List<FarmBed>();
        foreach (var p in PrevBeds(input, fit)) prev.Add(p.bed);
        return AIFarmBeds.MapText(fit, prev);
    }

    // A reread compares the displayed host notes and, when shown, the ground map and block line.
    public static string InputHash(FarmPlanInput input, FarmFit fit = null)
    {
        ulong h = 14695981039346656037UL;
        void Add(string s) { foreach (char c in s ?? "") { h ^= c; h *= 1099511628211UL; } h ^= 0xff; h *= 1099511628211UL; }
        Add(I(input.Members)); Add(I(input.FarmRoom));
        foreach (var s in input.Seeds) Add(Line(s));
        foreach (var p in input.Previous) Add(p.seed + ":" + I(p.tiles));
        if (GroundText(fit))
        {
            foreach (var p in PrevBeds(input, fit)) Add(AIFarmBeds.PrevLine(p.bed, p.done));
            Add(AIFarmBeds.BlockLine(fit)); Add(MapOf(input, fit));
        }
        Add("host_notes"); Add(PlanHostNotes.Display(input.HostNotes));
        if (input.ExpandBlocked) Add("expand_blocked");
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }

    public static FarmPlanVerdict Check(FarmPlanInput input, string raw, int asked = 1)
        => Check(input, raw, asked, asked > 1);

    public static FarmPlanVerdict Check(FarmPlanInput input, string raw, int asked, bool rootConfirmed)
    {
        var v = new FarmPlanVerdict();
        int smallBlockedRoom = input.FarmRoom > 0 && input.FarmRoom < MinTotal && input.ExpandBlocked ? input.FarmRoom : 0;
        var d = AIBaseAreaRules.Object(raw, out string bad);
        if (d == null) return Fail(v, bad, asked, smallBlockedRoom);
        v.Why = ExpJson.GetS(d, "why");
        var known = new HashSet<string>(StringComparer.Ordinal);
        var rootSpread = new HashSet<string>(StringComparer.Ordinal);
        bool hasNonRoot = false;
        foreach (var s in input.Seeds)
        {
            if (!input.CanPlan(s)) continue;
            known.Add(s.Seed);
            if (s.RootSpreads) rootSpread.Add(s.Seed);
            else hasNonRoot = true;
        }
        if (!(d.TryGetValue("crops", out var cv) && cv is List<object> cl)) return Fail(v, "crops 칸(작물 목록)이 없음", asked, smallBlockedRoom);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < cl.Count; i++)
        {
            if (!(cl[i] is Dictionary<string, object> c)) { v.Warnings.Add($"crops[{i}] 버림: 객체가 아님"); continue; }
            string seed = ExpJson.GetS(c, "seed").Trim();
            if (!known.Contains(seed)) { v.Warnings.Add($"crops[{i}] 버림: 모르는 씨앗 '{seed}'"); continue; }
            if (!AIBasePlanSet.Num(c.TryGetValue("tiles", out var tv) ? tv : null, out int tiles) || tiles < 1 || tiles > MaxTiles) { v.Warnings.Add($"crops[{i}] {seed} 버림: tiles가 1~{MaxTiles} 정수가 아님"); continue; }
            if (!seen.Add(seed)) { v.Warnings.Add($"crops[{i}] {seed} 버림: 같은 씨앗이 또 나옴"); continue; }
            v.Crops.Add((seed, tiles, ExpJson.GetS(c, "why")));
        }
        foreach (var k in ExpJson.GetSA(d, "keep_seeds"))
        {
            string s = (k ?? "").Trim();
            if (!known.Contains(s)) { v.Warnings.Add($"keep_seeds '{s}' 버림: 모르는 씨앗"); continue; }
            if (seen.Contains(s)) { v.Warnings.Add($"keep_seeds '{s}' 버림: crops에 있음"); continue; }
            if (!v.KeepSeeds.Contains(s)) v.KeepSeeds.Add(s);
        }
        v.Beds.AddRange(AIFarmBeds.Read(d, v.Warnings));
        if (d.TryGetValue("expand", out var ev) && ev != null)
        {
            if (!(ev is Dictionary<string, object> ed)) return Fail(v, "expand가 객체가 아님", asked, smallBlockedRoom);
            if (!AIBasePlanSet.Num(ed.TryGetValue("need_tiles", out var ntv) ? ntv : null, out int needTiles) || needTiles < 1 || needTiles > MaxTotal)
                return Fail(v, $"expand.need_tiles가 1~{I(MaxTotal)} 정수가 아님", asked, smallBlockedRoom);
            var expand = new BasePlanFarmExpand { NeedTiles = needTiles };
            if (ed.TryGetValue("prefer_grounds", out var pgv) && pgv != null)
            {
                if (!(pgv is List<object> pgl)) return Fail(v, "expand.prefer_grounds가 배열이 아님", asked, smallBlockedRoom);
                foreach (var item in pgl)
                {
                    if (!(item is string gs)) return Fail(v, "expand.prefer_grounds는 문자열 배열이어야 함", asked, smallBlockedRoom);
                    string trimmed = gs.Trim();
                    if (trimmed.Length == 0 || expand.PreferGrounds.Contains(trimmed)) continue;
                    if (expand.PreferGrounds.Count < 8) expand.PreferGrounds.Add(trimmed);
                }
            }
            if (ed.TryGetValue("why", out var ewv) && ewv != null)
            {
                if (!(ewv is string ews)) return Fail(v, "expand.why가 문자열이 아님", asked, smallBlockedRoom);
                string wt = ews.Trim();
                expand.Why = wt.Length > 200 ? wt.Substring(0, 200) : wt;
            }
            v.Expand = expand;
        }
        if (v.Crops.Count == 0) return Fail(v, "쓸 수 있는 작물이 없음", asked, smallBlockedRoom);
        bool smallFirstExpand = v.Expand != null && v.Expand.NeedTiles >= MinTotal;
        bool smallBlockedOk = smallBlockedRoom > 0 && v.Total >= 1 && v.Total <= smallBlockedRoom;
        if (!smallFirstExpand && !smallBlockedOk && v.Total < MinTotal)
            return Fail(v, smallBlockedRoom > 0 ? $"합계 {I(v.Total)}칸 > 현재 밭 구역 {I(smallBlockedRoom)}칸" : $"합계 {I(v.Total)}칸 < {I(MinTotal)}", asked, smallBlockedRoom);
        if (v.Total > MaxTotal) return Fail(v, $"합계 {I(v.Total)}칸 > {I(MaxTotal)}", asked, smallBlockedRoom);
        if (!rootConfirmed && hasNonRoot && rootSpread.Count > 0)
        {
            var chosenRoots = new List<(string seed, int tiles)>();
            foreach (var c in v.Crops)
                if (rootSpread.Contains(c.seed)) chosenRoots.Add((c.seed, c.tiles));
            if (chosenRoots.Count > 0)
            {
                var parts = new List<string>(chosenRoots.Count);
                foreach (var r in chosenRoots) parts.Add($"{r.seed} {I(r.tiles)}칸");
                string picked = string.Join(", ", parts);
                v.Result = FarmPlanVerdict.Kind.AskAgain;
                v.RootConfirmAsked = true;
                v.Error = $"큰 뿌리 번식 씨앗 포함 1회 확인: {picked}";
                v.RetryNote = RootConfirmNote(picked, smallBlockedRoom);
                return v;
            }
        }
        v.Result = FarmPlanVerdict.Kind.Accept;
        return v;
    }

    static string RootConfirmNote(string picked, int smallBlockedRoom = 0)
    {
        string range = smallBlockedRoom > 0 ? $"1~{I(smallBlockedRoom)}" : $"{I(MinTotal)}~{I(MaxTotal)}";
        return
            $"[큰 뿌리 번식 씨앗 포함 1회 확인]\n" +
            $"앞선 답의 작물 계획에 큰 뿌리 번식 씨앗({picked})이 들어 있습니다. 이 씨앗은 자라면서 주변 칸으로 큰 뿌리가 번식해 기지 통로·시설·다른 작물 구역을 막을 수 있습니다.\n" +
            $"- 위 '호스트 말:'에 플레이어의 요청이 있거나, 기지 밭에 심어야 할 명확한 이유가 있어 의도적으로 고른 것이라면: 이번 답에 그대로 포함해(필요하면 칸 수나 통로·시설에서 떨어진 구역으로 배치 조정 가능) JSON을 다시 내면 이번에는 그대로 채택합니다.\n" +
            $"- 실수로 넣었거나 기지 밭에 심을 필요가 없다면: 해당 씨앗을 보관 목록(keep_seeds)으로 옮기고 다른 씨앗으로 합계 {range}칸을 채워 JSON을 다시 내세요. 답은 JSON 하나만.";
    }

    static FarmPlanVerdict Fail(FarmPlanVerdict v, string why, int asked, int smallBlockedRoom = 0)
    {
        v.Error = why;
        v.Result = asked < AskMax ? FarmPlanVerdict.Kind.AskAgain : FarmPlanVerdict.Kind.None;
        string range = smallBlockedRoom > 0 ? $"1~{I(smallBlockedRoom)}" : $"{I(MinTotal)}~{I(MaxTotal)}";
        v.RetryNote = $"[앞 답을 쓰지 못함: {why}] 작물은 [씨앗] 줄의 씨앗 이름과 1~{I(MaxTiles)} 칸 수로, 합계 {range}칸으로 준다. 답은 JSON 하나만.";
        return v;
    }
}
