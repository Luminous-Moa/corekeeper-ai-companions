// AIBasePlanTools — Unity-free C# 8.0 tool engine for base_plan.
// Pure read-only snapshot tools (find_sites, inspect_region, simulate_plan, inspect_base) + single-slot commit
// tied to (job_id, map_hash, generation). Never mutates live game state or BasePlanInput.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class BasePlanContext
{
    public BasePlanGrid Grid { get; }
    public BasePlanAsk Ask { get; }
    public string JobId { get; }
    public string MapHash { get; }
    public int Generation { get; }
    public Dictionary<(int x, int y), int> Steps { get; }
    public List<(int x, int y, string group)> RealChests { get; }
    public Dictionary<(int x, int y), ChestStockFact> ChestStockAt { get; }
    public PowerNetReport BasePowerNet { get; }
    List<AIBasePlanTools.BoundarySiteCandidate> noDig;
    internal List<AIBasePlanTools.BoundarySiteCandidate> NoDigOptions =>
        noDig ?? (noDig = AIBasePlanPerimeter.Options(this, null, 4));
    internal AIBasePlanTools.BoundarySiteCandidate NoDigReference =>
        NoDigOptions.Count == 0 ? null : NoDigOptions[0];

    public BasePlanContext(BasePlanGrid grid, BasePlanAsk ask = null, string jobId = "job", int generation = 1, string mapHash = null)
    {
        Grid = grid ?? throw new ArgumentNullException(nameof(grid));
        Ask = ask ?? new BasePlanAsk();
        JobId = jobId ?? "";
        Generation = generation;
        MapHash = string.IsNullOrEmpty(mapHash) ? AIBasePlanMap.InputHash(grid) : mapHash;
        Steps = AIBasePlanSpace.Steps(grid, (x, y) => grid.Walkable(x, y));
        RealChests = AIBasePlanSpace.RealChests(grid);
        ChestStockAt = new Dictionary<(int x, int y), ChestStockFact>();
        if (grid.In?.ChestStocks != null)
            foreach (var cs in grid.In.ChestStocks)
                if (cs != null) ChestStockAt[(cs.X, cs.Y)] = cs;
        BasePowerNet = AIFacilityRules.EvaluatePower(AIBasePlanMap.BuildPowerNodes(grid));
    }

    public int StepOf(int x, int y) => Steps.TryGetValue((x, y), out int v) ? v : -1;

    public BasePlanAsk CloneAsk(int asked = 1) => new BasePlanAsk
    {
        Asked = asked,
        FarmTotal = Ask.FarmTotal,
        FarmRoomOk = Ask.FarmRoomOk,
        DigGroundOk = Ask.DigGroundOk,
        SizeOf = Ask.SizeOf,
        StationSize = Ask.StationSize,
        ChestSize = Ask.ChestSize,
        DigFilter = Ask.DigFilter,
        RowKindOf = Ask.RowKindOf,
        Placed = Ask.Placed,
    };
}

public sealed class BasePlanToolSession
{
    public string JobId = "", MapHash = "";
    public int Generation, Round;
    public bool HasDraft, DraftCommittable;
    public string DraftRaw = "", DraftHash = "";
    public readonly List<string> CallLog = new List<string>();

    public bool Matches(BasePlanContext ctx)
        => ctx != null
        && string.Equals(JobId, ctx.JobId, StringComparison.Ordinal)
        && string.Equals(MapHash, ctx.MapHash, StringComparison.Ordinal)
        && Generation == ctx.Generation;

    public void Bind(BasePlanContext ctx)
    {
        if (ctx == null) return;
        if (!Matches(ctx))
        {
            Invalidate();
            JobId = ctx.JobId;
            MapHash = ctx.MapHash;
            Generation = ctx.Generation;
        }
    }

    public void SetDraft(BasePlanContext ctx, string draftJson, bool committable)
    {
        Bind(ctx);
        HasDraft = !string.IsNullOrEmpty(draftJson);
        DraftRaw = draftJson ?? "";
        DraftHash = HasDraft ? HashText(DraftRaw) : "";
        DraftCommittable = HasDraft && committable;
    }

    public void Invalidate()
    {
        HasDraft = false;
        DraftCommittable = false;
        DraftRaw = "";
        DraftHash = "";
    }

    public bool DraftIntact => HasDraft && !string.IsNullOrWhiteSpace(DraftRaw) && DraftHash == HashText(DraftRaw);

    static string HashText(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in s ?? "") { h ^= c; h *= 1099511628211UL; }
        return h.ToString("x16", CultureInfo.InvariantCulture);
    }

    public string WriteJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"job_id\":").Append(ExpJson.S(JobId))
          .Append(",\"map_hash\":").Append(ExpJson.S(MapHash))
          .Append(",\"generation\":").Append(Generation.ToString(CultureInfo.InvariantCulture))
          .Append(",\"round\":").Append(Round.ToString(CultureInfo.InvariantCulture))
          .Append(",\"has_draft\":").Append(HasDraft ? "true" : "false")
          .Append(",\"draft_committable\":").Append(DraftCommittable ? "true" : "false")
          .Append(",\"draft_hash\":").Append(ExpJson.S(DraftHash))
          .Append(",\"draft_raw\":").Append(ExpJson.S(DraftRaw))
          .Append(",\"call_log\":").Append(ExpJson.Arr(CallLog))
          .Append("}\n");
        return sb.ToString();
    }

    public static BasePlanToolSession ReadJson(string text)
    {
        var s = new BasePlanToolSession();
        if (string.IsNullOrWhiteSpace(text)) return s;
        var d = ExpJson.Parse(text) as Dictionary<string, object>;
        if (d == null) return s;
        s.JobId = ExpJson.GetS(d, "job_id");
        s.MapHash = ExpJson.GetS(d, "map_hash");
        s.Generation = ExpJson.GetI(d, "generation", 0);
        s.Round = ExpJson.GetI(d, "round", 0);
        s.HasDraft = d.TryGetValue("has_draft", out var hd) && hd is bool hdb && hdb;
        s.DraftCommittable = d.TryGetValue("draft_committable", out var dc) && dc is bool dcb && dcb;
        s.DraftHash = ExpJson.GetS(d, "draft_hash");
        s.DraftRaw = ExpJson.GetS(d, "draft_raw");
        s.CallLog.AddRange(ExpJson.GetSA(d, "call_log"));
        return s;
    }
}

public sealed class OrderSimResult
{
    public int Placed, Fallbacks, Unplaced;
    public readonly List<string> Details = new List<string>();
}

public sealed class BasePlanScorecard
{
    public AIBasePlanAccess Access;
    internal TenTileReport TenTiles;
    public bool Accepted, PathOk, SignalSolved, Committable;
    public int Cuts, OwnWarnings, TotalWarnings, DigTiles;
    public int CraftFragments, StoreFragments, FarmFragments, PathFragments, TotalFragments;
    public int MinAisleWidth, CoreOpenSides, CoreClearTiles;
    public double AvgWalkSteps;
    public int Real10Unmet, Overflow20Stations, Overflow20Materials, Tie20Stations, UnopenedNear;
    public int PowerGenerators, PoweredConsumers, UnpoweredConsumers, PowerOverlaps;
    public int BoundaryWalls, BoundaryDoors, BoundaryLeaks, DoorErrors, OutsideZoneTiles;
    public bool BoundaryClosed;
    public int MovesCount, RemainingMisfits;
    public bool MovesMatched = true;
    public int FarmRoom, FarmTotal, FarmRetained;
    public int WalkCount, NewDigSlots, NewDigAisles;
    public int ReferenceTiles = -1, AddedTiles, AddedZonedTiles, ExcludedTiles, DugInside, DugFitted, DugReserve, DugFarm;
    public readonly List<string> WorkRows = new List<string>();
    public readonly List<string> MoveDetails = new List<string>();
    public readonly List<string> PowerIssues = new List<string>();
    public string ChestWalk = "";
    public bool FarmOk = true;
    public readonly List<string> RemainingMisfitDetails = new List<string>();
    public readonly List<string> AutomationOverlaps = new List<string>();
    public OrderSimResult ForwardOrder = new OrderSimResult();
    public OrderSimResult ReverseOrder = new OrderSimResult();

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
    static string F(double v) => double.IsNaN(v) ? "0" : v.ToString("0.##", CultureInfo.InvariantCulture);

    static readonly string[] StockUses = { "make", "smelt", "cook" };

    string StockLinksJson()
    {
        var sb = new StringBuilder("{");
        foreach (string use in StockUses)
        {
            var counts = TenTiles?.StockCounts(use) ?? (linked: 0, known: 0, unknown: 0);
            sb.Append(ExpJson.S(use)).Append(":{\"checked\":").Append(I(counts.known))
              .Append(",\"linked\":").Append(I(counts.linked))
              .Append(",\"unknown\":").Append(I(counts.unknown)).Append("},");
        }
        sb.Append("\"issues\":[");
        bool first = true;
        if (TenTiles != null)
            foreach (var link in TenTiles.StockLinks)
            {
                if (link.Status == "linked" || link.Status == "unknown") continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"use\":").Append(ExpJson.S(link.Use))
                  .Append(",\"x\":").Append(I(link.X)).Append(",\"y\":").Append(I(link.Y))
                  .Append(",\"reason\":").Append(ExpJson.S(link.Status))
                  .Append(",\"chest\":[").Append(I(link.ChestX)).Append(',').Append(I(link.ChestY))
                  .Append("],\"distance\":").Append(F(link.Distance))
                  .Append(",\"rank\":").Append(link.Rank == 0 ? "null" : I(link.Rank)).Append('}');
            }
        return sb.Append("]}").ToString();
    }

    internal string StockLinksText()
    {
        if (TenTiles == null || TenTiles.StockLinks.Count == 0) return "";
        var summary = new List<string>();
        foreach (string use in StockUses)
        {
            var counts = TenTiles.StockCounts(use);
            if (counts.known > 0) summary.Add($"{use} {I(counts.linked)}/{I(counts.known)}");
            if (counts.unknown > 0) summary.Add($"{use} 미확인 {I(counts.unknown)}");
        }
        var sb = new StringBuilder("[용도별 재고 연결] ").Append(string.Join(" · ", summary))
            .Append("\n- 열어 본 실상자의 재고 분류 기준이다. make는 재료·블록, smelt는 광물, cook은 음식이다. 실제 레시피 충족 여부는 별도다.\n");
        foreach (var link in TenTiles.StockLinks)
        {
            if (link.Status == "linked" || link.Status == "unknown") continue;
            string why = link.Rank == 0 ? $"{I(AIBasePlanNear.CraftRange)}칸 밖" : $"{I(AIStockScope.NearMax)}위 밖({I(link.Rank)}위)";
            sb.Append($"- {link.Use} ({I(link.X)},{I(link.Y)}) 미연동 · 가까운 해당 재고 ({I(link.ChestX)},{I(link.ChestY)})까지 {F(link.Distance)}칸 · {why}\n");
        }
        return sb.ToString();
    }

    public string ToJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"accepted\":").Append(Accepted ? "true" : "false")
          .Append(",\"committable\":").Append(Committable ? "true" : "false")
          .Append(",\"path_ok\":").Append(PathOk ? "true" : "false")
          .Append(",\"access_issues\":").Append(Access == null ? "[]" : ExpJson.Arr(Access.Issues))
          .Append(",\"access_summary\":").Append(ExpJson.S(Access?.Summary() ?? ""))
          .Append(",\"signal_solved\":").Append(SignalSolved ? "true" : "false")
          .Append(",\"farm_ok\":").Append(FarmOk ? "true" : "false")
          .Append(",\"farm_room\":").Append(I(FarmRoom))
          .Append(",\"farm_retained\":").Append(I(FarmRetained))
          .Append(",\"farm_total\":").Append(I(FarmTotal))
          .Append(",\"cuts\":").Append(I(Cuts))
          .Append(",\"own_warnings\":").Append(I(OwnWarnings))
          .Append(",\"total_warnings\":").Append(I(TotalWarnings))
          .Append(",\"dig_tiles\":").Append(I(DigTiles))
          .Append(",\"zone_fragments\":{\"craft\":").Append(I(CraftFragments))
          .Append(",\"store\":").Append(I(StoreFragments))
          .Append(",\"farm\":").Append(I(FarmFragments))
          .Append(",\"path\":").Append(I(PathFragments))
          .Append(",\"total\":").Append(I(TotalFragments)).Append('}')
          .Append(",\"min_aisle_width\":").Append(I(MinAisleWidth))
          .Append(",\"core_open_sides\":").Append(I(CoreOpenSides))
          .Append(",\"core_clear_tiles\":").Append(I(CoreClearTiles))
          .Append(",\"avg_walk_steps\":").Append(F(AvgWalkSteps))
          .Append(",\"walk_count\":").Append(I(WalkCount))
          .Append(",\"chest_walk\":").Append(ExpJson.S(ChestWalk))
          .Append(",\"work_rows\":").Append(ExpJson.Arr(WorkRows))
          .Append(",\"move_details\":").Append(ExpJson.Arr(MoveDetails))
          .Append(",\"new_dig_slots\":").Append(I(NewDigSlots))
          .Append(",\"new_dig_aisles\":").Append(I(NewDigAisles))
          .Append(",\"space\":{\"indoor\":").Append(Access != null && BoundaryClosed ? I(Access.Inside.Count) : "null")
          .Append(",\"no_dig_example\":").Append(ReferenceTiles >= 0 ? I(ReferenceTiles) : "null")
          .Append(",\"added\":").Append(ReferenceTiles >= 0 ? I(AddedTiles) : "null")
          .Append(",\"added_zoned\":").Append(ReferenceTiles >= 0 ? I(AddedZonedTiles) : "null")
          .Append(",\"outside_contacts\":").Append(Access == null ? "null" : I(Access.OutsideContacts))
          .Append(",\"lost_outside\":[").Append(Access == null ? "" : string.Join(",", Access.LostOutside.ConvertAll(t => $"[{I(t.x)},{I(t.y)}]"))).Append(']')
          .Append(",\"excluded\":").Append(ReferenceTiles >= 0 ? I(ExcludedTiles) : "null")
          .Append(",\"net\":").Append(ReferenceTiles >= 0 ? I(AddedTiles - ExcludedTiles) : "null")
          .Append(",\"dug_inside\":").Append(BoundaryClosed ? I(DugInside) : "null")
          .Append(",\"dug_fitted\":").Append(I(DugFitted))
          .Append(",\"dug_reserve\":").Append(I(DugReserve))
          .Append(",\"dug_farm\":").Append(I(DugFarm)).Append('}')
          .Append(",\"real10_unmet\":").Append(I(Real10Unmet))
          .Append(",\"stock_links\":").Append(StockLinksJson())
          .Append(",\"overflow20_stations\":").Append(I(Overflow20Stations))
          .Append(",\"overflow20_materials\":").Append(I(Overflow20Materials))
          .Append(",\"tie20_stations\":").Append(I(Tie20Stations))
          .Append(",\"unopened_near\":").Append(I(UnopenedNear))
          .Append(",\"power\":{\"generators\":").Append(I(PowerGenerators))
          .Append(",\"powered\":").Append(I(PoweredConsumers))
          .Append(",\"unpowered\":").Append(I(UnpoweredConsumers))
          .Append(",\"overlaps\":").Append(I(PowerOverlaps)).Append('}')
          .Append(",\"boundary\":{\"walls\":").Append(I(BoundaryWalls))
          .Append(",\"doors\":").Append(I(BoundaryDoors))
          .Append(",\"closed\":").Append(BoundaryClosed ? "true" : "false")
          .Append(",\"leaks\":").Append(I(BoundaryLeaks))
          .Append(",\"door_errors\":").Append(I(DoorErrors))
          .Append(",\"outside_zone_tiles\":").Append(I(OutsideZoneTiles)).Append('}')
          .Append(",\"moves_count\":").Append(I(MovesCount))
          .Append(",\"remaining_misfits\":").Append(I(RemainingMisfits))
          .Append(",\"power_issues\":").Append(ExpJson.Arr(PowerIssues))
          .Append(",\"order_sim\":{\"forward\":{\"placed\":").Append(I(ForwardOrder.Placed))
          .Append(",\"fallbacks\":").Append(I(ForwardOrder.Fallbacks))
          .Append(",\"unplaced\":").Append(I(ForwardOrder.Unplaced))
          .Append(",\"details\":").Append(ExpJson.Arr(ForwardOrder.Details)).Append('}')
          .Append(",\"reverse\":{\"placed\":").Append(I(ReverseOrder.Placed))
          .Append(",\"fallbacks\":").Append(I(ReverseOrder.Fallbacks))
          .Append(",\"unplaced\":").Append(I(ReverseOrder.Unplaced))
          .Append(",\"details\":").Append(ExpJson.Arr(ReverseOrder.Details)).Append("}}")
          .Append(",\"automation_overlaps\":").Append(ExpJson.Arr(AutomationOverlaps))
          .Append('}');
        return sb.ToString();
    }
}

public sealed class ToolBatchResult
{
    public string Status = "invalid"; // "tools" | "final" | "invalid"
    public string ToolOutput = "";
    public string FinalJson = "";
    public string CommitWhy = "";
    public string Error = "";
    public bool Committed;
    public int CallsExecuted;
    public BasePlanVerdict Verdict;
    public BasePlanScorecard Scorecard;
}

public static class AIBasePlanTools
{
    public const int MaxBatchCalls = 4;
    public const int MaxInspectSize = 17;
    public const int MaxCropSize = 21;
    static readonly int[] Dx = { 1, -1, 0, 0 };
    static readonly int[] Dy = { 0, 0, 1, -1 };

    static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ Dispatcher

    public static ToolBatchResult ExecuteBatch(BasePlanContext ctx, BasePlanToolSession session, string rawJson)
    {
        var res = new ToolBatchResult();
        if (ctx == null) { res.Error = "context 없음"; return res; }
        session = session ?? new BasePlanToolSession();
        session.Bind(ctx);
        var obj = AIBaseAreaRules.Object(rawJson, out string parseErr);
        if (obj == null)
        {
            res.Error = "JSON 해석 실패: " + parseErr;
            return res;
        }

        // Defensive rule: if top-level "zones" exists (or keep:true), ALWAYS treat as final design JSON regardless of "action".
        bool hasZones = obj.ContainsKey("zones");
        bool isKeep = obj.TryGetValue("keep", out var kv) && kv is bool kb && kb;
        if (hasZones || isKeep)
        {
            string finalRaw = SerializeJson(obj);
            var ask = ctx.CloneAsk(AIBasePlanRules.AskMax);
            var v = AIBasePlanRules.Check(ctx.Grid, finalRaw, ask);
            var sc = EvaluateScorecard(ctx, v);
            res.Status = v.Result == BasePlanVerdict.Kind.Accept ? "final" : "invalid";
            res.FinalJson = finalRaw;
            res.Verdict = v;
            res.Scorecard = sc;
            res.Error = v.Result == BasePlanVerdict.Kind.Accept ? "" : v.Error;
            if (!sc.Committable) res.ToolOutput = DescribePlan(ctx, v, sc, true);
            return res;
        }

        if (ctx.Grid.In.FirstDesign)
        {
            session.Invalidate();
            res.Error = "첫 설계는 지금 열린 칸으로 최종 zones JSON을 제출한다.";
            return res;
        }
        string action = ExpJson.GetS(obj, "action").Trim().ToLowerInvariant();
        if (action == "commit")
        {
            if (!session.Matches(ctx) || !session.DraftIntact)
            {
                session.Invalidate();
                res.Status = "invalid";
                res.Error = "확정할 검증 초안이 없거나 지도/세대가 바뀌어 무효화됨 — simulate_plan 또는 최종 zones JSON 제출 필요";
                return res;
            }
            // Re-check on commit against current immutable snapshot
            var ask = ctx.CloneAsk(AIBasePlanRules.AskMax);
            var v = AIBasePlanRules.Check(ctx.Grid, session.DraftRaw, ask);
            var sc = EvaluateScorecard(ctx, v);
            res.Verdict = v;
            res.Scorecard = sc;
            if (!session.DraftCommittable || !sc.Committable)
            {
                res.Error = (!session.DraftCommittable ? "직전 초안 검증 실패" : "commit 재검증 실패") +
                    (v.Error == "" ? " · committable=false" : " · " + v.Error) + " · 수정한 전체 설계가 필요하다.";
                res.ToolOutput = DescribePlan(ctx, v, sc, false);
                session.Invalidate();
                return res;
            }
            res.Status = "final";
            res.Committed = true;
            res.CommitWhy = ExpJson.GetS(obj, "why");
            res.FinalJson = session.DraftRaw;
            return res;
        }

        // Support {"action":"tools","calls":[...]} or single-call shorthand {"tool":"...","args":{...}}
        List<object> calls = null;
        if (obj.TryGetValue("calls", out var cv) && cv is List<object> cl) calls = cl;
        else if (obj.ContainsKey("tool")) calls = new List<object> { obj };

        if (calls == null || calls.Count == 0)
        {
            res.Status = "invalid";
            res.Error = "action이 tools/commit이 아니고 zones도 없음";
            return res;
        }

        session.Round++;
        var outSb = new StringBuilder();
        var previews = new List<(int index, BasePlanScorecard card)>();
        outSb.Append($"[도구 결과 — 라운드 {I(session.Round)}]\n");
        int count = Math.Min(MaxBatchCalls, calls.Count);
        for (int i = 0; i < count; i++)
        {
            if (!(calls[i] is Dictionary<string, object> callObj))
            {
                outSb.Append($"({I(i + 1)}) 오류: 호출 항목이 객체가 아님\n");
                continue;
            }
            string tool = ExpJson.GetS(callObj, "tool").Trim().ToLowerInvariant();
            if (tool == "") tool = ExpJson.GetS(callObj, "name").Trim().ToLowerInvariant();
            var args = ExpJson.GetO(callObj, "args") ?? callObj;
            session.CallLog.Add($"r{I(session.Round)}:{tool}");
            outSb.Append($"### ({I(i + 1)}) {tool}\n");
            switch (tool)
            {
                case "find_sites":
                    outSb.Append(FindSites(ctx, args)).Append('\n');
                    break;
                case "inspect_region":
                    outSb.Append(InspectRegion(ctx, args)).Append('\n');
                    break;
                case "simulate_plan":
                    outSb.Append(SimulatePlan(ctx, session, args, out res.Scorecard)).Append('\n');
                    previews.Add((i + 1, res.Scorecard));
                    break;
                case "inspect_base":
                    outSb.Append(InspectBase(ctx, args)).Append('\n');
                    break;
                default:
                    outSb.Append($"알 수 없는 도구 '{tool}' (사용 가능: find_sites, inspect_region, simulate_plan, inspect_base)\n");
                    break;
            }
            res.CallsExecuted++;
        }
        if (calls.Count > MaxBatchCalls)
            outSb.Append($"(라운드당 최대 {I(MaxBatchCalls)}개 호출 적용 — 뒤 {I(calls.Count - MaxBatchCalls)}개 생략)\n");
        if (previews.Count > 1)
        {
            outSb.Append("[같은 지도에서 검증한 안] 번호는 요청 순서다. 확정 대상은 마지막 초안 한 건이다.\n");
            foreach (var item in previews)
            {
                var s = item.card;
                outSb.Append("#").Append(I(item.index)).Append(" ");
                if (s == null || !s.Accepted) { outSb.Append("설계 해석 실패\n"); continue; }
                string room = s.BoundaryClosed ? I(s.Access.Inside.Count) + "칸" : "미마감";
                string steps = s.WalkCount == 0 ? "—" : s.AvgWalkSteps.ToString("0.0", CultureInfo.InvariantCulture);
                outSb.Append(s.Committable ? "확정 가능" : "수정 필요")
                    .Append($" · 실내 {room} · 굴착 {I(s.DigTiles)}칸 · 벽 {I(s.BoundaryWalls)}칸 · 문 {I(s.BoundaryDoors)}개 · 이전 {I(s.MovesCount)}개")
                    .Append($" · 정순/역순 배치 {I(s.ForwardOrder.Placed)}/{I(s.ReverseOrder.Placed)} · 새 자리 {I(s.WalkCount)}개 평균 {steps}걸음\n");
            }
        }

        res.Status = "tools";
        res.ToolOutput = outSb.ToString();
        return res;
    }

    // ------------------------------------------------------------------ Tool 1: find_sites

    public static string FindSites(BasePlanContext ctx, Dictionary<string, object> args)
    {
        string kind = ExpJson.GetS(args, "kind").Trim().ToLowerInvariant();
        if (kind == "") kind = "row";
        string use = ExpJson.GetS(args, "use").Trim().ToLowerInvariant();
        bool room = kind == "expand" || kind == "boundary";
        int count = room && (args == null || !args.ContainsKey("count")) ? 0 : Math.Max(1, ExpJson.GetI(args, "count", 3));
        string nearGroup = ExpJson.GetS(args, "near_group").Trim();
        bool allowIsland = !(args != null && args.TryGetValue("allow_island", out var ai) && ai is bool aib && !aib);
        bool extendExisting = !(args != null && args.TryGetValue("extend_existing", out var ee) && ee is bool eeb && !eeb);
        int limit = Math.Max(1, Math.Min(20, ExpJson.GetI(args, "limit", kind == "expand" ? 5 : kind == "boundary" ? 4 : 8)));

        var sb = new StringBuilder();
        if (kind == "row")
        {
            var cands = AIBasePlanSpace.FindRowCandidates(ctx.Grid, count, allowIsland, extendExisting, nearGroup, use, limit);
            sb.Append($"find_sites(kind=row, use={(use == "" ? "any" : use)}, count={I(count)}, near_group={(nearGroup == "" ? "any" : nearGroup)}): {I(cands.Count)}건\n");
            if (cands.Count == 0) { sb.Append("- 조건에 맞는 빈 줄 후보 없음\n"); return sb.ToString(); }
            for (int i = 0; i < cands.Count; i++)
            {
                var c = cands[i];
                sb.Append($"- #{I(i + 1)} [{c.Kind}] {{\"from\":[{I(c.X0)},{I(c.Y0)}],\"to\":[{I(c.X1)},{I(c.Y1)}],\"front\":\"{c.Front}\"}} ")
                  .Append($"길이={I(c.Len)} · 걸음={I(c.Steps)} · 10칸실상자(상위20내)={I(c.RealChests10)}")
                  .Append(nearGroup != "" ? $"({nearGroup}:{I(c.GroupChests10)})" : "")
                  .Append($" · 통로폭={I(c.AisleWidth)} · 조각증감={I(c.FragDelta)}\n");
            }
            return sb.ToString();
        }
        if (kind == "power")
        {
            bool lowered = use == "lowered" || use == "underground" || (args != null && args.TryGetValue("walkable_power", out var wp) && wp is bool wpb && wpb);
            var sites = FindPowerSites(ctx, lowered, count, nearGroup, limit);
            sb.Append($"find_sites(kind=power, count={I(count)}): {I(sites.Count)}건\n");
            if (sites.Count == 0) { sb.Append("- 조건에 맞는 전기 자리 후보 없음\n"); return sb.ToString(); }
            for (int i = 0; i < sites.Count; i++)
            {
                var p = sites[i];
                var cons = new List<string>();
                foreach (var pt in p.Consumers) cons.Add($"[{I(pt.x)},{I(pt.y)}]");
                string source = p.BuildsGenerator ? $"{(p.Pattern == "cross-4" ? "매설형" : "일반")} 발전기 신설 generator=[{I(p.GenX)},{I(p.GenY)}]"
                    : "기존 전력망 · 발전기 신설 없음";
                sb.Append($"- #{I(i + 1)} [{p.Pattern}] {source} consumers=[{string.Join(",", cons)}] aisle=[{I(p.AisleX)},{I(p.AisleY)}] ")
                  .Append($"걸음={I(p.Steps)} · 10칸실상자={I(p.RealChests10)} · 통로폭={I(p.AisleWidth)}\n");
            }
            return sb.ToString();
        }
        if (kind == "farm")
        {
            var farms = AIBasePlanSpace.FindSprinklerFarmSites(ctx.Grid, limit);
            sb.Append($"find_sites(kind=farm, 5x5 스프링클러 모듈): {I(farms.Count)}건\n");
            sb.Append(FarmFacts(ctx, out _));
            if (farms.Count == 0) { sb.Append("- 5x5 스프링클러 밭 후보 없음(레일/깐 바닥 2칸 간격 또는 공간 부족)\n"); return sb.ToString(); }
            for (int i = 0; i < farms.Count; i++)
            {
                var f = farms[i];
                sb.Append($"- #{I(i + 1)} rect=[{I(f.X0)},{I(f.Y0)},{I(f.X1)},{I(f.Y1)}] sprinkler_center=[{I(f.CenterX)},{I(f.CenterY)}] ")
                  .Append($"작물칸={I(f.CropTiles)}/24 · 외곽맨땅통로={(f.BareAisleOk ? "양호" : $"간섭({I(f.OuterHardTiles)}칸)")} · 걸음={I(f.Steps)}\n");
            }
            return sb.ToString();
        }
        if (room)
            return AIBasePlanRooms.Describe(ctx, count, use, nearGroup, limit, kind == "expand");
        return $"find_sites: 알 수 없는 kind '{kind}' (row|power|farm|expand|boundary)";
    }

    public sealed class BoundarySiteCandidate
    {
        internal HashSet<(int x, int y)> Inside;
        public string Mode = "cave_seal"; // "cave_seal" | "perimeter_box"
        public (int x0, int y0, int x1, int y1) Box;
        public readonly List<(int x1, int y1, int x2, int y2)> WallSegments = new List<(int x1, int y1, int x2, int y2)>();
        public readonly List<(int x, int y)> WallTiles = new List<(int x, int y)>();
        public readonly List<(int x, int y)> Doors = new List<(int x, int y)>();
        public int Leaks, DoorErrors;
        public bool Closed;
    }

    public static BoundarySiteCandidate FindBoundarySite(BasePlanContext ctx)
    {
        var sites = AIBasePlanPerimeter.Options(ctx, null, 3);
        // This caller asks for a construction option. The comparison table includes natural closure first.
        return sites.Find(s => s.WallTiles.Count > 0 || s.Doors.Count > 0)
            ?? (sites.Count > 0 ? sites[0] : new BoundarySiteCandidate());
    }

    public sealed class PowerSiteCandidate
    {
        public string Pattern = "T-3"; // "T-3" | "cross-4" | "extend-powered"
        public bool BuildsGenerator => Pattern != "extend-powered";
        public int GenX, GenY, AisleX, AisleY, Steps, RealChests10, AisleWidth;
        public readonly List<(int x, int y)> Consumers = new List<(int x, int y)>();
    }

    public static List<PowerSiteCandidate> FindPowerSites(BasePlanContext ctx, bool loweredGenerator, int needConsumers, string nearGroup, int limit)
    {
        var list = new List<PowerSiteCandidate>();
        var g = ctx.Grid;
        var b = AIBasePlanSpace.Box(g);
        var usedGen = new HashSet<(int x, int y)>();

        // 1. Free slots already powered by existing generators/wires
        var existing = new List<PowerSiteCandidate>();
        foreach (var pt in ctx.BasePowerNet.PoweredTiles)
        {
            if (!AIBasePlanSpace.Free(g, pt.x, pt.y)) continue;
            if (g.In.Wires.Contains(pt) || g.In.AncientWires.Contains(pt)) continue;
            int step = -1; int ax = pt.x, ay = pt.y;
            for (int k = 0; k < 4; k++)
            {
                int nx = pt.x + Dx[k], ny = pt.y + Dy[k];
                if (!g.Walkable(nx, ny)) continue;
                int st = ctx.StepOf(nx, ny);
                if (st >= 0 && (step < 0 || st < step)) { step = st; ax = nx; ay = ny; }
            }
            if (step < 0) continue;
            AIBasePlanSpace.CountNearRealChests(ctx.RealChests, pt.x, pt.y, nearGroup, out int rc10, out _);
            var cand = new PowerSiteCandidate
            {
                Pattern = "extend-powered", AisleX = ax, AisleY = ay,
                Steps = step, RealChests10 = rc10, AisleWidth = 1,
            };
            cand.Consumers.Add(pt);
            existing.Add(cand);
        }
        existing.Sort((p, q) => p.RealChests10 != q.RealChests10 ? q.RealChests10.CompareTo(p.RealChests10)
            : p.Steps != q.Steps ? p.Steps.CompareTo(q.Steps)
            : p.Consumers[0].x != q.Consumers[0].x ? p.Consumers[0].x.CompareTo(q.Consumers[0].x)
            : p.Consumers[0].y != q.Consumers[0].y ? p.Consumers[0].y.CompareTo(q.Consumers[0].y)
            : p.AisleX != q.AisleX ? p.AisleX.CompareTo(q.AisleX)
            : p.AisleY.CompareTo(q.AisleY));
        foreach (var cand in existing)
        {
            if (list.Count >= limit) break;
            list.Add(cand);
        }

        // 2. New generator clusters: 3-neighbor T-cluster (regular, 1 open walkable aisle) or 4-neighbor cross (walkable lowered)
        int maxCons = loweredGenerator ? 4 : 3;
        int want = Math.Max(1, Math.Min(maxCons, needConsumers));
        var raw = new List<PowerSiteCandidate>();
        for (int y = b.y0 + 1; y <= b.y1 - 1; y++)
            for (int x = b.x0 + 1; x <= b.x1 - 1; x++)
            {
                if (!AIBasePlanSpace.Free(g, x, y)) continue;
                var freeNbrs = new List<(int x, int y)>();
                var walkNbrs = new List<(int x, int y)>();
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if (AIBasePlanSpace.Free(g, nx, ny)) freeNbrs.Add((nx, ny));
                    if (g.InPlan(nx, ny) && g.InRange(nx, ny) && g.Walkable(nx, ny)) walkNbrs.Add((nx, ny));
                }
                if (loweredGenerator)
                {
                    if (freeNbrs.Count < want || walkNbrs.Count == 0) continue;
                    int st = ctx.StepOf(x, y);
                    if (st < 0) continue;
                    AIBasePlanSpace.CountNearRealChests(ctx.RealChests, x, y, nearGroup, out int rc10, out _);
                    var c = new PowerSiteCandidate
                    {
                        Pattern = "cross-4", GenX = x, GenY = y, AisleX = x, AisleY = y,
                        Steps = st, RealChests10 = rc10, AisleWidth = 2,
                    };
                    for (int i = 0; i < Math.Min(4, freeNbrs.Count); i++) c.Consumers.Add(freeNbrs[i]);
                    raw.Add(c);
                }
                else
                {
                    // Regular non-walkable generator: at least 1 walkable neighbor reserved as open aisle, up to 3 consumers (T-cluster)
                    if (walkNbrs.Count == 0) continue;
                    foreach (var aisle in walkNbrs)
                    {
                        int st = ctx.StepOf(aisle.x, aisle.y);
                        if (st < 0) continue;
                        var cons = new List<(int x, int y)>();
                        foreach (var fn in freeNbrs)
                            if (fn != aisle) cons.Add(fn);
                        if (cons.Count < want) continue;
                        AIBasePlanSpace.CountNearRealChests(ctx.RealChests, x, y, nearGroup, out int rc10, out _);
                        var c = new PowerSiteCandidate
                        {
                            Pattern = "T-3", GenX = x, GenY = y, AisleX = aisle.x, AisleY = aisle.y,
                            Steps = st, RealChests10 = rc10, AisleWidth = 1,
                        };
                        for (int i = 0; i < Math.Min(3, cons.Count); i++) c.Consumers.Add(cons[i]);
                        raw.Add(c);
                        break;
                    }
                }
            }

        raw.Sort((p, q) => p.Consumers.Count != q.Consumers.Count ? q.Consumers.Count.CompareTo(p.Consumers.Count)
            : p.RealChests10 != q.RealChests10 ? q.RealChests10.CompareTo(p.RealChests10)
            : p.Steps != q.Steps ? p.Steps.CompareTo(q.Steps)
            : p.GenX != q.GenX ? p.GenX.CompareTo(q.GenX)
            : p.GenY != q.GenY ? p.GenY.CompareTo(q.GenY)
            : p.AisleX != q.AisleX ? p.AisleX.CompareTo(q.AisleX)
            : p.AisleY.CompareTo(q.AisleY));

        foreach (var p in raw)
        {
            if (list.Count >= limit) break;
            bool tooClose = false;
            foreach (var u in usedGen) if (Math.Abs(u.x - p.GenX) <= 2 && Math.Abs(u.y - p.GenY) <= 2) { tooClose = true; break; }
            if (tooClose) continue;
            usedGen.Add((p.GenX, p.GenY));
            list.Add(p);
        }
        if (list.Count > limit) list.RemoveRange(limit, list.Count - limit);
        return list;
    }

    // ------------------------------------------------------------------ Tool 2: inspect_region

    public static string InspectRegion(BasePlanContext ctx, Dictionary<string, object> args)
    {
        var g = ctx.Grid;
        var a = g.A;
        if (args == null || !args.TryGetValue("rect", out var rv) || !(rv is List<object> rl) || rl.Count != 4
            || !AIBasePlanSet.Num(rl[0], out int rx1) || !AIBasePlanSet.Num(rl[1], out int ry1)
            || !AIBasePlanSet.Num(rl[2], out int rx2) || !AIBasePlanSet.Num(rl[3], out int ry2))
            return "inspect_region 오류: rect는 [x1,y1,x2,y2] 정수 4개여야 함";

        int x0 = Math.Min(rx1, rx2), x1 = Math.Max(rx1, rx2);
        int y0 = Math.Min(ry1, ry2), y1 = Math.Max(ry1, ry2);
        bool clamped = false;
        if ((long)x1 - x0 + 1 > MaxInspectSize) { int cx = (int)(((long)x0 + x1) / 2); x0 = cx - MaxInspectSize / 2; x1 = x0 + MaxInspectSize - 1; clamped = true; }
        if ((long)y1 - y0 + 1 > MaxInspectSize) { int cy = (int)(((long)y0 + y1) / 2); y0 = cy - MaxInspectSize / 2; y1 = y0 + MaxInspectSize - 1; clamped = true; }

        int ax0 = Math.Max(a.loX, x0), ax1 = Math.Min(a.loX + a.n - 1, x1);
        int ay0 = Math.Max(a.loY, y0), ay1 = Math.Min(a.loY + a.n - 1, y1);
        if (ax0 > ax1 || ay0 > ay1)
            return $"inspect_region([{I(x0)},{I(y0)},{I(x1)},{I(y1)}]): AreaInput 로드 범위(x={I(a.loX)}..{I(a.loX + a.n - 1)}, y={I(a.loY)}..{I(a.loY + a.n - 1)}) 밖";

        bool outOfWindow = ax0 < g.Main.x0 || ax1 > g.Main.x1 || ay0 < g.Main.y0 || ay1 > g.Main.y1;
        var sb = new StringBuilder();
        sb.Append($"[확대 지도] 현재 지형 x={I(ax0)}..{I(ax1)}, y={I(ay0)}..{I(ay1)} ({I(ax1 - ax0 + 1)}×{I(ay1 - ay0 + 1)})")
          .Append(clamped ? $" [최대 {I(MaxInspectSize)}×{I(MaxInspectSize)}로 자름]" : "")
          .Append(outOfWindow ? " [64×64 본 창 밖 영역 포함, 관측용]" : "");
        if (clamped || (x0, y0, x1, y1) != (ax0, ay0, ax1, ay1))
            sb.Append($" [요청 범위 {I(rx1)},{I(ry1)}~{I(rx2)},{I(ry2)} 중 일부만 표시]");
        sb.Append('\n');
        sb.Append(AIBasePlanMap.RowsTwoLine(g, (ax0, ay0, ax1, ay1)));

        int diggable = 0, userWalls = 0, hardWalls = 0, hoeable = 0, nearHard = 0;
        var soils = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int y = ay0; y <= ay1; y++)
            for (int x = ax0; x <= ax1; x++)
            {
                char c = g.At(x, y);
                if (AIBasePlanMap.IsMaterial(c)) diggable++;
                else if (c == 'U' || c == 'B') userWalls++;
                else if (c == 'H' || c == 'S' || c == 'f') hardWalls++;
                if (AIBasePlanSpace.HoeGround(c))
                {
                    if (AIBasePlanRules.NearRailOrFloor(g, x, y)) nearHard++;
                    else hoeable++;
                }
                if (g.In.Tiles.TryGetValue((x, y), out var pt) && !string.IsNullOrEmpty(pt.Ground))
                    soils[pt.Ground] = (soils.TryGetValue(pt.Ground, out int sn) ? sn : 0) + 1;
            }
        sb.Append($"[지형·채굴] 재료벽={I(diggable)} · 사람벽 추정(U/B)={I(userWalls)} · 불가벽(H/S/f)={I(hardWalls)} · 경작후보={I(hoeable)} · 레일/바닥2칸내={I(nearHard)}");
        if (soils.Count > 0)
        {
            var sp = new List<string>();
            foreach (var kv in soils) sp.Add($"{kv.Key}:{I(kv.Value)}");
            sb.Append(" · 토양=").Append(string.Join(",", sp));
        }
        sb.Append('\n');

        // Objects & power roles in region
        var objs = new List<string>();
        foreach (var o in a.objects)
        {
            if (o.tiles.Count == 0) continue;
            var bx = AIBasePlanMap.Box(o.tiles);
            if (bx.x1 < ax0 || bx.x0 > ax1 || bx.y1 < ay0 || bx.y0 > ay1) continue;
            var role = g.In.PowerRoleOf(o.id);
            string extra = "";
            if (o.kind == "chest" && ctx.ChestStockAt.TryGetValue((bx.x0, bx.y0), out var cs))
            {
                string grp = string.IsNullOrEmpty(cs.Group) ? "미분류" : cs.Group;
                extra = $" [{grp}] 총{I(cs.Total)} {(cs.Opened ? "열람" : "미열람")}{(cs.EmptyMovable60s ? " 60초빈상자" : "")}";
            }
            else if (role == PowerRole.Source || role == PowerRole.Consumer)
            {
                int pw = ctx.BasePowerNet.PowerOf(bx.x0, bx.y0);
                extra = $" power={role.ToString().ToLowerInvariant()}(P={I(pw)})";
            }
            objs.Add($"- {o.id} ({I(bx.x0)},{I(bx.y0)}) kind={o.kind}{extra}");
        }
        if (objs.Count > 0) { sb.Append("[물체]\n"); foreach (var line in objs) sb.Append(line).Append('\n'); }

        // Active automation / wire / sprinkler / portal facts (pure facts, no hard lock)
        var devs = new List<string>();
        foreach (var dev in g.In.Devices)
        {
            if (dev.X < ax0 || dev.X > ax1 || dev.Y < ay0 || dev.Y > ay1) continue;
            devs.Add($"- {dev.Id} ({I(dev.X)},{I(dev.Y)}) [{dev.Category}] power={dev.PowerRole.ToString().ToLowerInvariant()}{(dev.Active ? " 가동 중" : "")}{(dev.Detail != "" ? " — " + dev.Detail : "")}");
        }
        int wiresInRect = 0, ancientInRect = 0;
        for (int y = ay0; y <= ay1; y++)
            for (int x = ax0; x <= ax1; x++)
            {
                if (g.In.Wires.Contains((x, y))) wiresInRect++;
                if (g.In.AncientWires.Contains((x, y))) ancientInRect++;
            }
        if (devs.Count > 0 || wiresInRect > 0 || ancientInRect > 0)
        {
            sb.Append($"[공용 장치·회로 사실] 전선={I(wiresInRect)}칸 · 고대전선={I(ancientInRect)}칸\n");
            foreach (var d in devs) sb.Append(d).Append('\n');
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Tool 3: simulate_plan

    public static string SimulatePlan(BasePlanContext ctx, BasePlanToolSession session, Dictionary<string, object> args)
        => SimulatePlan(ctx, session, args, out _);

    static string SimulatePlan(BasePlanContext ctx, BasePlanToolSession session, Dictionary<string, object> args, out BasePlanScorecard scorecard)
    {
        session?.Invalidate();
        scorecard = null;
        if (args == null) return "simulate_plan 오류: 인자가 없음";
        string draftJson;
        if (args.TryGetValue("draft", out var dv) && dv is Dictionary<string, object> draftObj)
            draftJson = SerializeJson(draftObj);
        else if (args.TryGetValue("draft", out var ds) && ds is string draftStr)
            draftJson = draftStr;
        else if (args.ContainsKey("zones"))
            draftJson = SerializeJson(args);
        else
            return "simulate_plan 오류: draft 객체가 없음";

        bool renderCrop = !(args.TryGetValue("render_crop", out var rc) && rc is bool rcb && !rcb);
        var ask = ctx.CloneAsk(AIBasePlanRules.AskMax);
        var v = AIBasePlanRules.Check(ctx.Grid, draftJson, ask);
        var sc = EvaluateScorecard(ctx, v);
        scorecard = sc;
        session?.SetDraft(ctx, draftJson, sc.Committable);
        return DescribePlan(ctx, v, sc, renderCrop) + CompareBoundaries(ctx, v, sc, draftJson);
    }

    // Change only walls and doors, then recheck the whole answer. These comparisons never replace the submitted draft.
    static string CompareBoundaries(BasePlanContext ctx, BasePlanVerdict v, BasePlanScorecard sc, string raw)
    {
        if (!sc.Accepted || ctx.Grid.In.FirstDesign || !ctx.Grid.In.Move ||
            !sc.SignalSolved || sc.Cuts > 0 || v.Keep || v.Unplaced.Count > 0) return "";
        var obj = AIBaseAreaRules.Object(raw, out _);
        if (obj == null || !obj.ContainsKey("zones")) return "";
        var sites = v.DigTiles == 0 ? ctx.NoDigOptions : AIBasePlanPerimeter.Options(ctx, v, 3);
        var askedWalls = new HashSet<(int, int)>(v.Walls);
        var askedDoors = new HashSet<(int, int)>(v.Doors);
        var sb = new StringBuilder();
        int count = 0;
        foreach (var site in sites)
        {
            if (askedWalls.SetEquals(site.WallTiles) && askedDoors.SetEquals(site.Doors)) continue;
            string fields = AIBasePlanPerimeter.Fields(site);
            var changes = AIBaseAreaRules.Object("{" + fields + "}", out _);
            obj["walls"] = changes["walls"];
            obj["doors"] = changes["doors"];
            var other = AIBasePlanRules.Check(ctx.Grid, SerializeJson(obj), ctx.CloneAsk(AIBasePlanRules.AskMax));
            var card = EvaluateScorecard(ctx, other);
            if (!card.Committable || !card.BoundaryClosed || card.DigTiles != sc.DigTiles ||
                card.MovesCount != sc.MovesCount || !SameSlots(v, other)) continue;
            if (count++ == 0) sb.Append("[구역·자리 그대로 경계만 바꾼 검증 결과] 초안은 그대로다. 변경하려면 전체 안을 다시 제출한다.\n");
            sb.Append($"- 실내 {I(card.Access.Inside.Count)}칸 · 벽 {I(card.BoundaryWalls)}칸 · 문 {I(card.BoundaryDoors)}개");
            if (card.Access.OutsideContacts > 0) sb.Append(" · ").Append(card.Access.OutsideSummary());
            if (card.WalkCount > 0) sb.Append($" · 새 자리 평균 {card.AvgWalkSteps.ToString("0.0", CultureInfo.InvariantCulture)}걸음");
            sb.Append(" · ").Append(fields).Append('\n');
            if (count == 2) break;
        }
        return sb.ToString();

        bool SameSlots(BasePlanVerdict first, BasePlanVerdict second)
        {
            if (first.Slots.Count != second.Slots.Count || first.ZoneTiles.Count != second.ZoneTiles.Count) return false;
            foreach (var z in first.ZoneTiles)
                if (!second.ZoneTiles.TryGetValue(z.Key, out var tiles) || !z.Value.SetEquals(tiles)) return false;
            for (int i = 0; i < first.Slots.Count; i++)
            {
                var a = first.Slots[i];
                var b = second.Slots[i];
                if (a.X != b.X || a.Y != b.Y || a.Item != b.Item || a.Use != b.Use || a.ForMove != b.ForMove) return false;
            }
            return true;
        }
    }

    static string DescribePlan(BasePlanContext ctx, BasePlanVerdict v, BasePlanScorecard sc, bool renderCrop)
    {
        var sb = new StringBuilder();
        void Examples<T>(List<T> items, Func<T, string> text)
        {
            int shown = Math.Min(items.Count, 12);
            for (int i = 0; i < shown; i++) sb.Append("- ").Append(text(items[i])).Append('\n');
            if (items.Count > shown) sb.Append($"… 같은 목록에서 {I(items.Count - shown)}건 더 있음\n");
        }
        sb.Append($"[시뮬레이션 결과] result={v.Result} · committable={(sc.Committable ? "true" : "false")} · cuts={I(v.Cuts.Count)} · own_warnings={I(sc.OwnWarnings)} · path_ok={(sc.PathOk ? "true" : "false")} · signal_solved={(v.SignalSolved ? "true" : "false")}\n");
        if (v.Result != BasePlanVerdict.Kind.Accept)
        {
            sb.Append("- 해석 오류: ").Append(v.Error).Append('\n');
            return sb.ToString();
        }
        sb.AppendLine(sc.Access.Summary());
        if (sc.ReferenceTiles >= 0)
        {
            int change = sc.AddedTiles - sc.ExcludedTiles;
            sb.Append($"[실내 면적] 무굴착 경계 예시 {I(sc.ReferenceTiles)}칸 → 이 안 {I(sc.Access.Inside.Count)}칸 · 편입 {I(sc.AddedTiles)}칸(구역 지정 {I(sc.AddedZonedTiles)}칸) · 제외 {I(sc.ExcludedTiles)}칸 · 순변화 {(change > 0 ? "+" : "")}{I(change)}칸\n");
        }
        sb.Append($"[공사 결과] 굴착 {I(sc.DigTiles)}칸(사람 벽 추정 {I(v.UserWallTiles.Count)}) · 새 벽 {I(sc.BoundaryWalls)}칸 · 새 문 {I(sc.BoundaryDoors)}개 · 이전 {I(sc.MovesCount)}개\n");
        foreach (var d in v.Digs)
            sb.Append($"- {d.forZone}에 반영한 굴착 {AIBasePlanMap.Rects(AIBasePlanRules.ToRectangles(d.tiles))}\n");
        if (sc.DigTiles > 0)
            sb.Append($"- 판 곳을 쓰는 자리 {I(sc.NewDigSlots)}개(시설·이전 {I(sc.DugFitted)}칸, 예비 {I(sc.DugReserve)}칸) · 통행 가능한 path·줄 앞 {I(sc.NewDigAisles)}칸 · 밭 구역 {I(sc.DugFarm)}칸\n");
        sb.Append($"[밭] 유효 {I(sc.FarmRoom)}/{I(sc.FarmTotal)}칸 · 기존 밭 유지 {I(sc.FarmRetained)}칸 · 추가 필요 {I(Math.Max(0, sc.FarmTotal - sc.FarmRoom))}칸\n");

        string average = sc.WalkCount == 0 ? "측정할 자리 없음" : $"{I(sc.WalkCount)}자리 평균 {sc.AvgWalkSteps.ToString("0.0", CultureInfo.InvariantCulture)}걸음";
        sb.Append($"[정돈 성적표] 구역 조각 craft {I(sc.CraftFragments)}, store {I(sc.StoreFragments)}, farm {I(sc.FarmFragments)}, path {I(sc.PathFragments)} · 코어 외곽 {I(sc.CoreOpenSides)}/4면 {I(sc.CoreClearTiles)}칸 열림\n");
        sb.Append($"- 기지에서 새 자리 곁까지 {average}");
        if (sc.ChestWalk != "") sb.Append(" · ").Append(sc.ChestWalk);
        sb.Append('\n');
        foreach (var line in sc.WorkRows) sb.Append("- ").Append(line).Append('\n');
        foreach (var line in sc.MoveDetails) sb.Append("- ").Append(line).Append('\n');
        if (sc.TenTiles != null)
        {
            var tt = sc.TenTiles;
            sb.Append($"[10칸·20상자 연동] 기준={tt.Basis} · 실상자 {I(tt.RealChestCount)}개 · 예정 {I(tt.PlannedChestCount)}개 · 20개 초과 시설 {I(sc.Overflow20Stations)}개 · 20/21위 동률 {I(sc.Tie20Stations)}건 · 근접 미열람 {I(sc.UnopenedNear)}건\n");
        }
        sb.Append(sc.StockLinksText());
        sb.Append($"[전력망 시뮬레이션] 발전기 {I(sc.PowerGenerators)}대 · 통전 {I(sc.PoweredConsumers)}대 · 미통전 {I(sc.UnpoweredConsumers)}대 · 중첩 {I(sc.PowerOverlaps)}건\n");
        sb.Append($"[설치 순서 시뮬레이션] 정순 배치 {I(sc.ForwardOrder.Placed)} 폴백 {I(sc.ForwardOrder.Fallbacks)} 미배치 {I(sc.ForwardOrder.Unplaced)} | 역순 배치 {I(sc.ReverseOrder.Placed)} 폴백 {I(sc.ReverseOrder.Fallbacks)} 미배치 {I(sc.ReverseOrder.Unplaced)}\n");
        if (v.Unplaced.Count > 0) sb.Append("- 맞는 줄을 못 찾은 수요 ").Append(string.Join(", ", v.Unplaced)).Append('\n');
        foreach (var d in sc.ForwardOrder.Details) sb.Append("- 정순 ").Append(d).Append('\n');
        foreach (var d in sc.ReverseOrder.Details) sb.Append("- 역순 ").Append(d).Append('\n');
        if (v.Warnings.Count != 0) sb.Append("[경고]\n");
        Examples(v.Warnings, w => v.Mine(w) ? w : "기존 " + w);

        if (!sc.Committable)
        {
            sb.Append("[수정 필요]\n");
            Examples(sc.Access.Issues, issue => issue);
            Examples(v.Cuts, cut => $"줄에서 빠진 칸 ({I(cut.x)},{I(cut.y)}) · {cut.why}");
            if (!sc.SignalSolved) sb.Append($"- 넓힐 까닭 미해결 · {v.SignalWhy}\n");
            if (sc.Real10Unmet > 0) sb.Append($"- 실제 상자 10칸 이탈 · {string.Join(", ", sc.TenTiles.RealUnmet)}\n");
            if (sc.Overflow20Materials > 0) sb.Append($"- 상자 연동 순위 20위 밖에 재료 상자 {I(sc.Overflow20Materials)}건\n");
            if (sc.UnpoweredConsumers > 0) sb.Append($"- 미통전 전기 소비 시설 {I(sc.UnpoweredConsumers)}대 · 발전기나 전선과의 연결 확인\n");
            foreach (var power in sc.PowerIssues) sb.Append("- ").Append(power).Append('\n');
            if (!sc.FarmOk) sb.Append($"- 밭 부족 {I(sc.FarmRoom)}/{I(sc.FarmTotal)}칸 · 레일과 깐 바닥, 벽과 문 위치 확인\n");
            foreach (var dev in sc.AutomationOverlaps) sb.Append("- 공용 장치 ").Append(dev).Append('\n');
            if (sc.DoorErrors > 0) sb.Append($"- 출입문 오류 {I(sc.DoorErrors)}건 · 양옆 벽과 앞뒤로 이어지는 길 확인\n");
            if (NeedsBoundary(ctx.Grid, sc))
            {
                if (!sc.BoundaryClosed || sc.BoundaryLeaks > 0)
                    sb.Append($"- 경계 미마감 · 열린 연결 {I(sc.BoundaryLeaks)}곳 {string.Join(" ", v.BoundaryLeakSamples.ConvertAll(t => $"({I(t.x)},{I(t.y)})"))} · 남길 동굴 입구와 닫을 틈 확인\n");
                if (sc.OutsideZoneTiles > 0) sb.Append($"- 경계 밖 구역·자리 {I(sc.OutsideZoneTiles)}칸 · 실내의 쓰임에 맞게 구역과 출입구 조정\n");
            }
            if (sc.RemainingMisfits > 0) sb.Append($"- 미해결 동떨어진/꼬인 시설 {I(sc.RemainingMisfits)}개 · {string.Join(", ", sc.RemainingMisfitDetails)} · moves와 받을 줄의 용도 및 빈자리 확인\n");
        }
        if (renderCrop) sb.Append(RenderResultCrop(ctx.Grid, v, sc, MaxCropSize));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Tool 4: inspect_base (Pure arm C)

    public static string InspectBase(BasePlanContext ctx, Dictionary<string, object> args)
    {
        string detail = ExpJson.GetS(args, "detail").Trim().ToLowerInvariant();
        var sb = new StringBuilder();
        sb.Append(AIBasePlanMap.FactsText(ctx.Grid));
        sb.Append(FarmFacts(ctx, out bool needFarm));
        sb.Append(AIBasePlanMap.FixedFeaturesText(ctx.Grid));
        string cs = AIBasePlanMap.ChestStockText(ctx.Grid);
        if (cs != "") sb.Append('\n').Append(cs);
        string fp = AIBasePlanMap.FacilityPowerText(ctx.Grid);
        if (fp != "") sb.Append('\n').Append(fp);
        string pi = AIBasePlanMap.PreviousIssuesText(ctx.Grid);
        if (pi != "") sb.Append('\n').Append(pi);
        if (detail == "full") sb.Append(AIBasePlanMap.OfflineTables(ctx, needFarm));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Scorecard & Simulations

    static bool NeedsBoundary(BasePlanGrid g, BasePlanScorecard sc) =>
        sc.BoundaryWalls > 0 || sc.BoundaryDoors > 0 ||
        !g.In.FirstDesign && g.In.OfflineAllMoves;

    static bool IsCurrentFarm(BasePlanGrid g, int x, int y) =>
        g.At(x, y) == 'p' || g.In.Previous?.Zones.Exists(z => z.Kind == "farm" && z.ContainsUsable(x, y)) == true;

    static bool FarmTile(BasePlanContext ctx, int x, int y)
    {
        var g = ctx.Grid;
        return g.InPlan(x, y) && !AIBasePlanRules.NearRailOrFloor(g, x, y)
            && (ctx.Ask.FarmRoomOk?.Invoke(x, y) ?? AIBasePlanSpace.HoeGround(g.At(x, y)));
    }

    internal static string FarmFacts(BasePlanContext ctx, out bool needFarm)
    {
        var g = ctx.Grid;
        var b = AIBasePlanSpace.Box(g);
        var existing = new List<(int x, int y)>();
        int crops = 0;
        for (int y = b.y0; y <= b.y1; y++)
            for (int x = b.x0; x <= b.x1; x++)
            {
                if (!IsCurrentFarm(g, x, y) || !FarmTile(ctx, x, y)) continue;
                existing.Add((x, y));
                if (g.At(x, y) == 'p') crops++;
            }
        int need = ctx.Ask.FarmTotal;
        needFarm = existing.Count == 0 || existing.Count < need;
        if (need <= 0 && existing.Count == 0) return "";
        string rects = AIBasePlanMap.Rects(AIBasePlanRules.ToRectangles(existing));
        string demand = need > 0 ? $" · 수요 {I(need)}칸 · 이 땅을 farm에 남기면 추가 {I(Math.Max(0, need - existing.Count))}칸" : "";
        return $"[기존 밭] 유효 {I(existing.Count)}칸(작물 {I(crops)}) {rects}{demand}\n";
    }

    public static BasePlanScorecard EvaluateScorecard(BasePlanContext ctx, BasePlanVerdict v)
    {
        var sc = new BasePlanScorecard();
        if (ctx == null || v == null) return sc;
        sc.Accepted = v.Result == BasePlanVerdict.Kind.Accept;
        sc.Cuts = v.Cuts.Count;
        sc.TotalWarnings = v.Warnings.Count;
        sc.OwnWarnings = v.Warnings.FindAll(v.Mine).Count;
        sc.DigTiles = v.DigTiles;
        sc.SignalSolved = v.SignalSolved;
        if (!sc.Accepted) return sc;

        var g = ctx.Grid;
        // Zone connected components (fragmentation)
        sc.CraftFragments = CountKindFragments(v, "craft");
        sc.StoreFragments = CountKindFragments(v, "store");
        sc.FarmFragments = CountKindFragments(v, "farm");
        sc.PathFragments = CountKindFragments(v, "path");
        sc.TotalFragments = sc.CraftFragments + sc.StoreFragments + sc.FarmFragments + sc.PathFragments;

        var digSet = new HashSet<(int x, int y)>();
        foreach (var d in v.Digs) digSet.UnionWith(d.tiles);
        var movedFrom = new HashSet<(int x, int y)>();
        foreach (var m in v.Moves)
            for (int x = m.FromX; x < m.FromX + m.W; x++)
                for (int y = m.FromY; y < m.FromY + m.H; y++) movedFrom.Add((x, y));

        sc.Access = AIBasePlanAccess.Analyze(g, v);
        sc.PathOk = sc.Access.Ok;
        sc.CoreOpenSides = sc.Access.CoreOpenSides;
        sc.CoreClearTiles = sc.Access.CoreClearTiles;
        if (v.BoundaryClosed)
        {
            var inside = sc.Access.Inside;
            foreach (var tile in digSet) if (inside.Contains(tile)) sc.DugInside++;
            // Unsealed maps have no reliable indoor area. Compare two verified closures of the same snapshot.
            var reference = g.In.FirstDesign || !g.In.Move ? null : ctx.NoDigReference?.Inside;
            if (reference != null)
            {
                sc.ReferenceTiles = reference.Count;
                foreach (var tile in inside)
                {
                    if (reference.Contains(tile)) continue;
                    sc.AddedTiles++;
                    foreach (var zone in v.ZoneTiles.Values)
                        if (zone.Contains(tile)) { sc.AddedZonedTiles++; break; }
                }
                foreach (var tile in reference) if (!inside.Contains(tile)) sc.ExcludedTiles++;
            }
        }
        MeasureWork(ctx, v, sc, digSet, movedFrom);
        // TenTiles + 20-chest overflow (accounting for accepted moves)
        var tt = v.TenTilesInfo ?? AIBasePlanRules.AnalyzeTenTiles(g, v.Slots, v.Moves);
        sc.TenTiles = tt;
        sc.Real10Unmet = tt.RealUnmet.Count;
        sc.UnopenedNear = tt.UnopenedNearTotal;
        foreach (var sr in tt.Stations)
        {
            if (sr.OverflowCount > 0) sc.Overflow20Stations++;
            sc.Overflow20Materials += sr.OverflowMaterialCount;
            if (sr.Rank20Tie) sc.Tie20Stations++;
        }

        // Power simulation (existing minus moved-away + planned power_src / power_use)
        var pNodes = AIBasePlanMap.BuildPowerNodes(g);
        pNodes.RemoveAll(n => !n.IsWire && !n.IsAncientWire && movedFrom.Contains((n.X, n.Y)));
        var seenPos = new HashSet<(int x, int y, string id)>();
        foreach (var n in pNodes) seenPos.Add((n.X, n.Y, n.Id));
        foreach (var s in v.Slots)
        {
            if (s.By == "seen") continue;
            var role = s.Use == "power_src" ? PowerRole.Source : s.Use == "power_use" ? PowerRole.Consumer : g.In.PowerRoleOf(s.Item);
            if (role == PowerRole.Source || role == PowerRole.Consumer)
            {
                string id = s.Item == "station" ? s.Use : s.Item;
                if (seenPos.Add((s.X, s.Y, id)))
                    pNodes.Add(new PowerNode { X = s.X, Y = s.Y, Id = id, Role = role, WalkablePower = AIFacilityRules.WalkablePowerByName(s.Item) });
            }
        }
        var pNet = AIFacilityRules.EvaluatePower(pNodes);
        sc.PowerGenerators = pNet.GeneratorCount;
        sc.PoweredConsumers = pNet.PoweredConsumers.Count;
        sc.UnpoweredConsumers = pNet.UnpoweredConsumers.Count;
        sc.PowerOverlaps = pNet.ElectronicOverlaps.Count;
        foreach (var n in pNet.UnpoweredConsumers) sc.PowerIssues.Add($"미통전 {n.Id} ({I(n.X)},{I(n.Y)})");
        foreach (var p in pNet.ElectronicOverlaps) sc.PowerIssues.Add($"중첩 ({I(p.x)},{I(p.y)}) {p.detail}");

        // Ordered placement simulation (forward & reverse) on cloned slots
        var demandItems = new List<(string item, int w, int h, string use)>();
        foreach (var p in g.In.ToPlace)
        {
            string u = AIBasePlanRules.KindOf(p.item) == "store" ? "" : (ctx.Ask.RowKindOf?.Invoke(p.item) ?? AIBasePlanRules.RowKindByName(p.item));
            demandItems.Add((p.item, p.w, p.h, u));
        }
        sc.ForwardOrder = SimulateOrder(v.Slots, demandItems, pNet, reverse: false);
        sc.ReverseOrder = SimulateOrder(v.Slots, demandItems, pNet, reverse: true);

        var barriers = new HashSet<(int x, int y)>(v.Walls);
        barriers.UnionWith(v.Doors);
        foreach (var dev in g.In.Devices)
        {
            if (movedFrom.Contains((dev.X, dev.Y))) continue;
            bool hitSlot = v.Slots.Exists(s => s.By != "seen" && s.Covers(dev.X, dev.Y));
            bool hitDig = digSet.Contains((dev.X, dev.Y));
            if (hitSlot || hitDig || barriers.Contains((dev.X, dev.Y)))
                sc.AutomationOverlaps.Add($"{dev.Id} ({I(dev.X)},{I(dev.Y)}) [{dev.Category}] — {(hitSlot ? "새 자리" : hitDig ? "굴착" : "벽·문")} 겹침");
        }

        foreach (var z in v.Zones)
        {
            if (z.Kind != "farm" || !v.ZoneTiles.TryGetValue(z.Id, out var ft)) continue;
            foreach (var t in ft)
            {
                if (barriers.Contains(t)) continue;
                if (digSet.Contains(t))
                {
                    if (ctx.Ask.DigGroundOk == null || ctx.Ask.DigGroundOk(t.x, t.y)) sc.FarmRoom++;
                }
                else if (FarmTile(ctx, t.x, t.y))
                {
                    sc.FarmRoom++;
                    if (IsCurrentFarm(g, t.x, t.y)) sc.FarmRetained++;
                }
            }
        }
        sc.FarmTotal = ctx.Ask.FarmTotal;
        sc.FarmOk = sc.FarmRoom >= sc.FarmTotal;

        // Boundary metrics
        sc.BoundaryWalls = v.Walls.Count;
        sc.BoundaryDoors = v.Doors.Count;
        sc.BoundaryClosed = v.BoundaryClosed;
        sc.BoundaryLeaks = v.BoundaryLeaks;
        sc.DoorErrors = v.DoorErrors;
        sc.OutsideZoneTiles = v.OutsideZoneTiles;

        // Moves & remaining misfits check
        sc.MovesCount = v.Moves.Count;
        if (g.In.Move)
        {
            var allObjs = AIBasePlanMove.AllObjects(g);
            var numbered = AIBasePlanMove.Objects(g);
            var movedKeys = new HashSet<(int x, int y, string id)>();
            foreach (var m in v.Moves) movedKeys.Add((m.FromX, m.FromY, m.Item));
            var enclosed = v.BoundaryClosed ? sc.Access.Inside : null;
            foreach (var o in allObjs)
            {
                if (!o.Movable || o.Misfit.Count == 0 || o.Obj.kind == "chest") continue;
                if (movedKeys.Contains((o.X, o.Y, o.Obj.id))) continue;
                bool stillMisfit = false;
                foreach (var reason in o.Misfit)
                {
                    if (reason == "기지 범위 밖" || reason == "기지 지점 4방" || reason == "문 둘레"
                        || reason == "실제 상자 10칸 밖" || reason == "발전기 옆 비전기 시설(전기 자리 낭비)" || reason == "본 기지에서 동떨어짐")
                    { stillMisfit = true; break; }
                }
                if (!stillMisfit)
                {
                    bool onBad = v.Zones.Exists(z => (z.Kind == "path" || z.Kind == "farm") && v.ZoneTiles.TryGetValue(z.Id, out var zt) && zt.Contains((o.X, o.Y)));
                    bool inCraft = v.Zones.Exists(z => z.Kind == "craft" && v.ZoneTiles.TryGetValue(z.Id, out var zt) && zt.Contains((o.X, o.Y)));
                    if (onBad || !inCraft) stillMisfit = true;
                }
                if (!stillMisfit && enclosed != null && !enclosed.Contains((o.X, o.Y))) stillMisfit = true;
                if (stillMisfit)
                {
                    sc.RemainingMisfits++;
                    var numObj = numbered.Find(x => x.X == o.X && x.Y == o.Y && x.Obj.id == o.Obj.id);
                    string numTag = numObj != null ? $"#{I(numObj.N)} " : "";
                    sc.RemainingMisfitDetails.Add($"{numTag}{o.Obj.id} ({I(o.X)},{I(o.Y)})");
                }
            }
        }

        bool boundaryOk = sc.DoorErrors == 0 && (!NeedsBoundary(g, sc) ||
            (sc.BoundaryClosed && sc.BoundaryLeaks == 0 && sc.OutsideZoneTiles == 0));

        sc.Committable = sc.Accepted
            && sc.PathOk
            && sc.SignalSolved
            && sc.Cuts == 0
            && v.Unplaced.Count == 0
            && sc.ForwardOrder.Unplaced == 0 && sc.ReverseOrder.Unplaced == 0
            && sc.Real10Unmet == 0
            && sc.Overflow20Materials == 0
            && sc.UnpoweredConsumers == 0
            && sc.PowerOverlaps == 0
            && sc.FarmOk
            && sc.AutomationOverlaps.Count == 0
            && boundaryOk
            && sc.MovesMatched
            && sc.RemainingMisfits == 0;
        return sc;
    }

    static int StandSteps(Dictionary<(int x, int y), int> steps, int x, int y, int w, int h)
    {
        int best = int.MaxValue;
        void Try(int px, int py)
        {
            if (steps.TryGetValue((px, py), out int n)) best = Math.Min(best, n);
        }
        for (int i = x; i < x + w; i++) { Try(i, y - 1); Try(i, y + h); }
        for (int j = y; j < y + h; j++) { Try(x - 1, j); Try(x + w, j); }
        return best == int.MaxValue ? -1 : best;
    }

    // Multi-source distances between standing tiles. Crafting range uses the separate Euclidean check.
    static Dictionary<(int x, int y), int> ChestSteps(BasePlanContext ctx, Func<int, int, bool> reachable)
    {
        var dist = new Dictionary<(int x, int y), int>();
        var queue = new Queue<(int x, int y)>();
        void AddSides(int x, int y, int steps)
        {
            for (int k = 0; k < 4; k++)
            {
                var side = (x: x + Dx[k], y: y + Dy[k]);
                if (dist.ContainsKey(side) || !reachable(side.x, side.y)) continue;
                dist[side] = steps;
                queue.Enqueue(side);
            }
        }
        foreach (var c in ctx.RealChests)
        {
            if (!ctx.ChestStockAt.TryGetValue((c.x, c.y), out var stock) || !stock.Opened || stock.Total <= 0) continue;
            if (ctx.Grid.ObjAt.TryGetValue((c.x, c.y), out var chest))
                foreach (var t in chest.tiles) AddSides(t.x, t.y, 0);
        }
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            AddSides(t.x, t.y, dist[t] + 1);
        }
        return dist;
    }

    static void MeasureWork(BasePlanContext ctx, BasePlanVerdict v, BasePlanScorecard sc,
        HashSet<(int x, int y)> digs, HashSet<(int x, int y)> movedFrom)
    {
        var g = ctx.Grid;
        var steps = sc.Access.Steps;
        var stockSteps = ChestSteps(ctx, (x, y) => steps.ContainsKey((x, y)));
        var active = new HashSet<(int x, int y, string kind)>();
        int total = 0, chestTotal = 0, chestCount = 0;
        foreach (var s in v.Slots)
        {
            if (s.State == BasePlanSlot.Bad || s.By == "seen" && movedFrom.Contains((s.X, s.Y))) continue;
            string use = s.Use != "" ? s.Use : AIBasePlanRules.RowKindByName(s.Item);
            active.Add((s.X, s.Y, use));
            if (s.By == "seen") continue;
            int distance = StandSteps(steps, s.X, s.Y, s.W, s.H);
            if (distance < 0) continue;
            total += distance;
            sc.WalkCount++;
            if (digs.Overlaps(SlotTiles(s)))
            {
                sc.NewDigSlots++;
                foreach (var t in SlotTiles(s))
                {
                    if (!digs.Contains(t)) continue;
                    if (s.Item == "station" || s.Item == "chest") sc.DugReserve++;
                    else sc.DugFitted++;
                }
            }
            if (use == "chest" || use == "power_src") continue;
            int fromChest = StandSteps(stockSteps, s.X, s.Y, s.W, s.H);
            if (fromChest >= 0) { chestTotal += fromChest; chestCount++; }
        }
        if (sc.WalkCount > 0) sc.AvgWalkSteps = (double)total / sc.WalkCount;
        if (chestCount > 0) sc.ChestWalk = $"재고 있는 가까운 실상자↔공방 {I(chestCount)}자리 평균 {((double)chestTotal / chestCount).ToString("0.0", CultureInfo.InvariantCulture)}걸음";

        var opened = new HashSet<(int x, int y)>();
        foreach (var z in v.Zones)
        {
            if (z.Kind == "farm" && v.ZoneTiles.TryGetValue(z.Id, out var farm))
                foreach (var t in farm) if (digs.Contains(t)) sc.DugFarm++;
            if (z.Kind == "path" && v.ZoneTiles.TryGetValue(z.Id, out var path))
                foreach (var t in path) if (digs.Contains(t) && steps.ContainsKey(t)) opened.Add(t);
        }
        int min = int.MaxValue;
        foreach (var r in v.Rows)
        {
            int fx = BasePlanRow.Dx(r.Front), fy = BasePlanRow.Dy(r.Front);
            int length = 0, longest = 0, width = int.MaxValue;
            var blocked = new List<string>();
            foreach (var t in r.Tiles())
            {
                if (!active.Contains((t.x, t.y, r.Kind))) { length = 0; continue; }
                var front = (x: t.x + fx, y: t.y + fy);
                int w = 0;
                while (w < g.A.n && steps.ContainsKey((front.x + fx * w, front.y + fy * w))) w++;
                width = Math.Min(width, w);
                if (w == 0)
                {
                    length = 0;
                    blocked.Add($"({I(front.x)},{I(front.y)})");
                    continue;
                }
                if (digs.Contains(front)) opened.Add(front);
                longest = Math.Max(longest, ++length);
            }
            min = Math.Min(min, width);
            sc.WorkRows.Add($"{r.Kind} ({I(r.X0)},{I(r.Y0)}) {r.Front} 쪽 통행 가능 최장 연속 {I(longest)}자리 · 앞 최소 폭 {(width == int.MaxValue ? "—" : I(width))}" +
                (blocked.Count == 0 ? "" : $" · 앞길 단절 {string.Join(" ", blocked)}"));
        }
        sc.MinAisleWidth = min == int.MaxValue ? 0 : min;
        sc.NewDigAisles = opened.Count;
        if (v.Moves.Count == 0) return;

        var oldStockSteps = ChestSteps(ctx, (x, y) => sc.Access.CurrentSteps.ContainsKey((x, y)));
        string Distance(int d) => d < 0 ? "미확인" : I(d);
        foreach (var m in v.Moves)
        {
            var dest = v.Slots.Find(s => s.Id == m.To && s.ForMove == m.Id);
            if (dest == null)
            {
                sc.MovesMatched = false;
                sc.MoveDetails.Add($"이전 #{I(m.N)} {m.Item} 목적지 {m.To} 없음");
                continue;
            }
            int was = StandSteps(oldStockSteps, m.FromX, m.FromY, m.W, m.H);
            int now = StandSteps(stockSteps, dest.X, dest.Y, dest.W, dest.H);
            string stock = was < 0 && now < 0 ? "" : $" · 재고 상자까지 {Distance(was)}→{Distance(now)}걸음";
            string oldRoom = !v.BoundaryClosed ? "경계 미확인" : sc.Access.Inside.Contains((m.FromX, m.FromY)) ? "실내" : "실내 밖";
            sc.MoveDetails.Add($"이전 #{I(m.N)} {m.Item} ({I(m.FromX)},{I(m.FromY)})→({I(dest.X)},{I(dest.Y)}) · 옛자리 {oldRoom}{stock}");
        }
    }

    static IEnumerable<(int x, int y)> SlotTiles(BasePlanSlot s)
    {
        for (int x = s.X; x < s.X + s.W; x++)
            for (int y = s.Y; y < s.Y + s.H; y++) yield return (x, y);
    }

    static OrderSimResult SimulateOrder(IList<BasePlanSlot> sourceSlots, List<(string item, int w, int h, string use)> demand, PowerNetReport pNet, bool reverse)
    {
        var res = new OrderSimResult();
        if (demand == null || demand.Count == 0) return res;
        // Deep-clone slots so simulation NEVER mutates verdict or live state
        var cloned = new List<BasePlanSlot>(sourceSlots.Count);
        foreach (var s in sourceSlots)
            cloned.Add(new BasePlanSlot
            {
                Id = s.Id, Zone = s.Zone, Item = s.Item, By = s.By, State = s.State,
                Seen = s.Seen, X = s.X, Y = s.Y, W = s.W, H = s.H, Use = s.Use, ForMove = s.ForMove,
            });
        var seq = new List<(string item, int w, int h, string use)>(demand);
        if (reverse) seq.Reverse();
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in seq) if (d.use == "make" || d.use == "smelt" || d.use == "cook") reserved.Add(d.use);

        for (int i = 0; i < seq.Count; i++)
        {
            var d = seq[i];
            var opts = new SlotMatchOptions
            {
                HasPowerSource = pNet != null && pNet.GeneratorCount > 0,
                AllowUnpoweredFallback = pNet == null || pNet.GeneratorCount == 0,
                IsPowered = pNet != null ? (Func<BasePlanSlot, bool>)(sl => pNet.IsPowered(sl.X, sl.Y)) : null,
                ReservedUses = reserved,
            };
            var list = AIBasePlanSlots.Ordered(cloned, d.item, d.w, d.h, "sim", 0, null, null, d.use, null, null, null, opts);
            if (list.Count == 0)
            {
                res.Unplaced++;
                res.Details.Add($"{d.item}: 자리 없음");
                continue;
            }
            var chosen = list[0];
            chosen.State = BasePlanSlot.Placed;
            chosen.Seen = d.item;
            res.Placed++;
            bool isFallback = opts.UsedUnpoweredFallback || (!string.IsNullOrEmpty(d.use) && !string.IsNullOrEmpty(chosen.Use) && chosen.Use != d.use);
            if (isFallback)
            {
                res.Fallbacks++;
                res.Details.Add($"{d.item}→({I(chosen.X)},{I(chosen.Y)}) 폴백(use={chosen.Use})");
            }
        }
        return res;
    }

    static int CountKindFragments(BasePlanVerdict v, string kind)
    {
        var tiles = new HashSet<(int x, int y)>();
        foreach (var z in v.Zones)
            if (z.Kind == kind && v.ZoneTiles.TryGetValue(z.Id, out var zt))
                tiles.UnionWith(zt);
        if (tiles.Count == 0) return 0;
        var seen = new HashSet<(int x, int y)>();
        int comps = 0;
        foreach (var t in tiles)
        {
            if (!seen.Add(t)) continue;
            comps++;
            var q = new Queue<(int x, int y)>();
            q.Enqueue(t);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                for (int k = 0; k < 4; k++)
                {
                    var n = (cur.x + Dx[k], cur.y + Dy[k]);
                    if (tiles.Contains(n) && seen.Add(n)) q.Enqueue(n);
                }
            }
        }
        return comps;
    }

    static string RenderResultCrop(BasePlanGrid g, BasePlanVerdict v, BasePlanScorecard sc, int maxSize)
    {
        var focus = new HashSet<(int x, int y)>();
        (int x, int y)? anchor = null;
        void Add(int x, int y)
        {
            if (!g.A.In(x, y)) return;
            if (!anchor.HasValue) anchor = (x, y);
            focus.Add((x, y));
        }
        foreach (var error in sc.Access.Issues)
        {
            var point = System.Text.RegularExpressions.Regex.Match(error, @"\((-?\d+),\s*(-?\d+)\)");
            if (point.Success && int.TryParse(point.Groups[1].Value, out int x) && int.TryParse(point.Groups[2].Value, out int y)) Add(x, y);
        }
        foreach (var c in v.Cuts) Add(c.x, c.y);
        foreach (var skip in v.DigSkips) Add(skip.X, skip.Y);
        if (NeedsBoundary(g, sc)) foreach (var t in v.BoundaryLeakSamples) Add(t.x, t.y);
        foreach (var d in v.Digs) foreach (var t in d.tiles) Add(t.x, t.y);
        foreach (var s in v.Slots) if (s.By != "seen") foreach (var t in SlotTiles(s)) Add(t.x, t.y);
        foreach (var m in v.Moves) Add(m.FromX, m.FromY);
        foreach (var d in v.Doors) Add(d.x, d.y);
        foreach (var w in v.Walls) Add(w.x, w.y);
        if (!anchor.HasValue) return "";

        var b = AIBasePlanMap.Box(focus);
        (int lo, int hi) Crop(int lo, int hi, int origin, int center)
        {
            int size = Math.Min(g.A.n, maxSize);
            int start = hi - lo + 1 <= size ? lo - (size - (hi - lo + 1)) / 2 : center - size / 2;
            start = Math.Max(origin, Math.Min(start, origin + g.A.n - size));
            return (start, start + size - 1);
        }
        var xs = Crop(b.x0, b.x1, g.A.loX, anchor.Value.x);
        var ys = Crop(b.y0, b.y1, g.A.loY, anchor.Value.y);
        var box = (x0: xs.lo, y0: ys.lo, x1: xs.hi, y1: ys.hi);
        focus.RemoveWhere(t => BasePlanGrid.InRect(box, t.x, t.y));
        var sb = new StringBuilder();
        sb.Append($"[변경부 미니 결과 지도] 공사 후 예상 x={I(xs.lo)}..{I(xs.hi)}, y={I(ys.lo)}..{I(ys.hi)}\n");
        sb.Append("# 신설벽 · D 문 · g 굴착면 · @ 이전한 옛자리 · : 줄 앞 · X 잘림 · M 제작 F 제련 Q 조리 G 발전 E 소비 V 상자 Z 기타 · + 공방 & 창고 \" 밭 _ 길\n");
        sb.Append(AIBasePlanMap.RowsTwoLine(AIBasePlanMap.ResultGrid(g, v, true), box));
        if (focus.Count > 0)
            sb.Append($"표시 범위 밖 변경·문제 {I(focus.Count)}칸 {AIBasePlanMap.Rects(AIBasePlanRules.ToRectangles(focus))}\n");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ JSON Serializer (ExpJson-compatible)

    public static string SerializeJson(object val)
    {
        var sb = new StringBuilder();
        WriteValue(sb, val);
        return sb.ToString();
    }

    static void WriteValue(StringBuilder sb, object val)
    {
        if (val == null) { sb.Append("null"); return; }
        if (val is bool b) { sb.Append(b ? "true" : "false"); return; }
        if (val is string s) { sb.Append(ExpJson.S(s)); return; }
        if (val is int iv) { sb.Append(iv.ToString(CultureInfo.InvariantCulture)); return; }
        if (val is long lv) { sb.Append(lv.ToString(CultureInfo.InvariantCulture)); return; }
        if (val is double dv)
        {
            if (Math.Abs(dv - Math.Floor(dv)) < 1e-9 && Math.Abs(dv) < 1e15)
                sb.Append(((long)Math.Round(dv)).ToString(CultureInfo.InvariantCulture));
            else
                sb.Append(dv.ToString("G", CultureInfo.InvariantCulture));
            return;
        }
        if (val is List<object> list)
        {
            sb.Append('[');
            for (int i = 0; i < list.Count; i++) { if (i > 0) sb.Append(','); WriteValue(sb, list[i]); }
            sb.Append(']');
            return;
        }
        if (val is Dictionary<string, object> dict)
        {
            sb.Append('{');
            bool first = true;
            foreach (var kv in dict)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(ExpJson.S(kv.Key)).Append(':');
                WriteValue(sb, kv.Value);
            }
            sb.Append('}');
            return;
        }
        sb.Append(ExpJson.S(val.ToString()));
    }
}
