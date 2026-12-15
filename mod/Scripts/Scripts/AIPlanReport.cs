// AIPlanReport — builds the report JSON the upper LLM gets (refactor plan 2-계획.md S4). Moved from AIPlanner with the
// code text kept: the report state (report id, last goal, events, rejected answer, gather food, health timer) stays in
// AIPlanner's per-character state and is read through same-named members below. The report bytes and the
// "PLANNER: report #n sent" line (read by replay.mjs) do not change.
using System;
using System.Collections.Generic;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

// One built report and its side-fact snapshots, returned locally to the planner for HTTP serialization.
internal sealed class BuiltReport
{
    public int ReportId;
    public string ReportJson;
    public long Unix;
    public long TimelineSeqAtGather;
    public ReportEventsFacts EventsFacts;
    public ReportChatFacts ChatFacts;
    public int SentChestHostGen;
    public int DownGoalGenSnapshot;
    public bool BuiltHeld;
    public string BuiltHeldSource;
    public float BuiltHeldAt;
    public bool BuiltPaused;
    public string BuiltPauseSource;
    public int BuiltPauseIndex;
    public float BuiltPausedAt;
    public string MaintOptSigNext;
    public bool FarmFixNotesTaken;
    public bool FirstRepairCarried;
    public GoalFacts Goal;
    public ReportGearFacts Gear;
    public ReportStockFacts Stock;
    public ReportVitalsFacts Vitals;
    public ReportWorldFacts World;
    public ReportObsFacts Obs;
    public FourZoneExposure Exposure;
    public bool TeamSucceeded;
}

public static partial class AIPlanReport
{
    private static AIPlanner.State S => AIPlanner.Cur;
    private static int _reportId { get => S._reportId; set => S._reportId = value; }
    internal static readonly AIBuildLap Lap = new AIBuildLap { Sink = (n, ms) => AIFrameProf.Add(n, ms) };

    internal static BuiltReport BuildReport(World server, Entity player, string trigger, out int reportId)
    {
        Lap.Start();
        var f = AIReportGather.Run(server, player, trigger, out reportId);
        string report = Render(f, Lap, out string teamJson, out string baseFields, out var exposure, out bool teamSucceeded);
        Settle(f, teamJson, baseFields);
        var built = new BuiltReport
        {
            ReportId = f.ReportId,
            ReportJson = report,
            Unix = f.Unix,
            TimelineSeqAtGather = f.TimelineSeqAtGather,
            EventsFacts = f.EventsFacts,
            ChatFacts = f.ChatFacts,
            SentChestHostGen = f.SentChestHostGen,
            DownGoalGenSnapshot = f.DownGoalGenSnapshot,
            BuiltHeld = f.BuiltHeld,
            BuiltHeldSource = f.BuiltHeldSource,
            BuiltHeldAt = f.BuiltHeldAt,
            BuiltPaused = f.BuiltPaused,
            BuiltPauseSource = f.BuiltPauseSource,
            BuiltPauseIndex = f.BuiltPauseIndex,
            BuiltPausedAt = f.BuiltPausedAt,
            MaintOptSigNext = f.MaintOptSigNext,
            FarmFixNotesTaken = f.FarmFixNotesTaken,
            FirstRepairCarried = f.FirstRepair != null && f.FirstRepair.Carry,
            Goal = f.Goal,
            Gear = f.Gear,
            Stock = f.Stock,
            Vitals = f.Vitals,
            World = f.World,
            Obs = f.Obs,
            Exposure = exposure,
            TeamSucceeded = teamSucceeded,
        };
        return built;
    }

    // Renders the 4-zone report JSON purely from one Gather's values (f).
    internal static string Render(ReportFacts f, AIBuildLap lap, out string teamJson, out string baseFields)
        => Render(f, lap, out teamJson, out baseFields, out _, out _);

    internal static string Render(ReportFacts f, AIBuildLap lap, out string teamJson, out string baseFields, out FourZoneExposure exposure, out bool teamSucceeded)
    {
        lap?.Mark("rp.obs");
        string hpNote = AIReportVitals.HpNote(f.Vitals);
        var input = new FourZoneInput
        {
            Trigger = f.Trigger,
            Slim = f.Slim,
            Unix = f.Unix,
            NowT = f.NowT,
            LastAnsweredTimelineSeq = f.LastAnsweredTimelineSeq,
            Goal = f.Goal,
            Gear = f.Gear,
            Stock = f.Stock,
            Vitals = f.Vitals,
            World = f.World,
            Events = f.EventsFacts,
            Chat = f.ChatFacts,
            Obs = f.Obs ?? ReportObsFacts.Empty,
            Me = f.Me,
            BagTidyDraft = f.BagTidyDraft,
            ChatNameOf = id => AIAgent.ById(id)?.Name ?? id,
            Esc = s => Esc(s),
            HpNoteOverride = hpNote,
        };
        var rendered = AIReportFourZone.Render(input);
        if (rendered.TeamError != null) AIPlayerSpikeMod.LogError("planner: team failed", rendered.TeamError);
        teamJson = rendered.Team.Json;
        baseFields = rendered.BaseFields;
        exposure = rendered.Exposure;
        teamSucceeded = rendered.Team.Succeeded;
        lap?.Mark("rp.mates");
        return rendered.ReportJson;
    }

    // After Render: the report size line (BASESTOCK … report #n), from the fields as drawn.
    private static void Settle(ReportFacts f, string teamJson, string baseFields)
    {
        int reportId = f.ReportId;
        AIBaseStockReader.NoteReportSize(reportId, teamJson, baseFields);
    }

    // 보고 줄이기 M1: the keys and items the slim report keeps past its recent part — the plan's steps and the extra goals
    // (by_goal), and those with the goal now (the field observation's targets)
    internal static List<string> SlimPinKeys()
    {
        var steps = new List<(string, string, string)>();
        var g = AIBrain.Goal;
        if (g != null && g.IsReal)
        {
            string goalDo = AIGoalKinds.Of(g.kind)?.WireName;
            if (!string.IsNullOrEmpty(goalDo))
                steps.Add((goalDo, g.item != ObjectID.None ? g.item.ToString() : null, g.mode));
        }
        foreach (var st in S.Plan.KeepsSteps()) if (st != null) steps.Add((st.Do, st.Item, st.Mode));   // a held plan's steps too
        var extra = new List<string>();
        foreach (var x in S.Extra.Items) extra.Add(x.Item);
        return AIReportSlim.PinKeys(steps, extra);
    }

    public const int CraftMax = int.MaxValue;   // 제작대-놓기 §2.8: can_do.craft items in all (the rest counted in craft_more)
    public const int CraftChars = int.MaxValue, PlaceChars = int.MaxValue;   // 검수 보고 길이: can_do.craft / can_do.place characters (the rest counted)

    // Escapes report strings and replaces raw control characters (U+0000-U+001F) with spaces via AIReportStock.Esc.
    internal static string EscOf(string s) => Esc(s);
    private static string Esc(string s) => AIReportStock.Esc(s);
}
