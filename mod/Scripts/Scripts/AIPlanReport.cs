// AIPlanReport builds the upper LLM's JSON from each character's report state.
// Tools/ai-bridge/nsobs-agg.mjs reads the "PLANNER: report #n sent" line.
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
    public bool HasMainBase;
    public int MainBaseX, MainBaseY, MainBaseMoveVer;
    public GoalFacts Goal;
    public ReportGearFacts Gear;
    public ReportStockFacts Stock;
    public ReportVitalsFacts Vitals;
    public ReportWorldFacts World;
    public ReportObsFacts Obs;
    public FourZoneExposure Exposure;
    public bool TeamSucceeded;
    public CoopNoticeBatch CoopShown;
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
        string report = Render(f, Lap, out string teamJson, out string baseFields, out var exposure, out bool teamSucceeded, out var rendered);
        Settle(f, teamJson, baseFields, rendered);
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
            HasMainBase = f.BaseBasesLoaded,
            MainBaseX = f.BaseTile.x,
            MainBaseY = f.BaseTile.y,
            MainBaseMoveVer = f.BaseMainMoveVer,
            Goal = f.Goal,
            Gear = f.Gear,
            Stock = f.Stock,
            Vitals = f.Vitals,
            World = f.World,
            Obs = f.Obs,
            Exposure = exposure,
            TeamSucceeded = teamSucceeded,
            CoopShown = teamSucceeded ? CoopNoticeTracker.Shown(f.CoopNotices, rendered.Team.CoopShown, f.CoopAlertEvents) : null,
        };
        return built;
    }

    // Renders the 4-zone report JSON purely from one Gather's values (f).
    internal static string Render(ReportFacts f, AIBuildLap lap, out string teamJson, out string baseFields)
        => Render(f, lap, out teamJson, out baseFields, out _, out _);

    internal static string Render(ReportFacts f, AIBuildLap lap, out string teamJson, out string baseFields, out FourZoneExposure exposure, out bool teamSucceeded)
        => Render(f, lap, out teamJson, out baseFields, out exposure, out teamSucceeded, out _);

    internal static string Render(ReportFacts f, AIBuildLap lap, out string teamJson, out string baseFields, out FourZoneExposure exposure, out bool teamSucceeded, out FourZoneRenderResult rendered)
    {
        lap?.Mark("rp.obs");
        string hpNote = AIReportVitals.HpNote(f.Vitals);
        var input = new FourZoneInput
        {
            Trigger = f.Trigger,
            BoatLine = f.BoatLine,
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
            CoopAlerts = f.CoopAlertEvents,
            Me = f.Me,
            BagTidyDraft = f.BagTidyDraft,
            BagLockText = f.BagLockText,
            HotbarPinText = f.HotbarPinText,
            GearSets = f.GearSets,
            ChatNameOf = id => AIAgent.ById(id)?.Name ?? id,
            Esc = AIReportStock.Esc,
            HpNoteOverride = hpNote,
        };
        rendered = AIReportFourZone.Render(input);
        if (rendered.TeamError != null) AIPlayerSpikeMod.LogError("planner: team failed", rendered.TeamError);
        teamJson = rendered.Team.Json;
        baseFields = rendered.BaseFields;
        exposure = rendered.Exposure;
        teamSucceeded = rendered.Team.Succeeded;
        lap?.Mark("rp.render");
        return rendered.ReportJson;
    }

    // After Render: the report size line (BASESTOCK … report #n) and per-zone render timings.
    private static void Settle(ReportFacts f, string teamJson, string baseFields, FourZoneRenderResult rendered)
    {
        int reportId = f.ReportId;
        AIBaseStockReader.NoteReportSize(reportId, teamJson, baseFields);
        if (rendered != null)
        {
            AIFrameProf.Add("rp.time", rendered.TimelineMs);
            AIFrameProf.Add("rp.work", rendered.WorkMs);
            AIFrameProf.Add("rp.body", rendered.BodyMs);
            AIFrameProf.Add("rp.team", rendered.TeamMs);
            AIFrameProf.Add("rp.world", rendered.WorldMs);
            AIFrameProf.Add("rp.recent", rendered.RecentMs);
            AIFrameProf.Add("rp.join", rendered.JoinMs);
            double totalMs = rendered.TimelineMs + rendered.WorkMs + rendered.BodyMs + rendered.TeamMs
                + rendered.WorldMs + rendered.RecentMs + rendered.JoinMs;
            if (totalMs >= 10.0)
            {
                AIPlayerSpikeMod.Log(string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "REPORT-ZONES #{0}: time={1:F2} work={2:F2} body={3:F2} team={4:F2} world={5:F2} recent={6:F2} join={7:F2}",
                    reportId, rendered.TimelineMs, rendered.WorkMs, rendered.BodyMs, rendered.TeamMs,
                    rendered.WorldMs, rendered.RecentMs, rendered.JoinMs));
            }
        }
    }

    // the keys and items the slim report keeps past its recent part — the plan's steps and the extra goals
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

    public const int CraftMax = int.MaxValue;   // can_do.craft items in all (the rest counted in craft_more)
    public const int CraftChars = int.MaxValue, PlaceChars = int.MaxValue;   // can_do.craft / can_do.place characters (the rest counted)

    // Escapes report strings and replaces raw control characters (U+0000-U+001F) with spaces via AIReportStock.Esc.
    internal static string EscOf(string s) => Esc(s);
    private static string Esc(string s) => AIReportStock.Esc(s);
}
