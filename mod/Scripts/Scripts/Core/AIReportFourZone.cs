// AIReportFourZone — pure 4-zone upper-LLM report renderer (wake, timeline, state, recent) over Core DTO snapshots.
// Produces the rendered JSON together with a single-source FourZoneExposure for side-fact serialization. Unity-free.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

public sealed class FourZoneInput
{
    public string Trigger = "";
    public string BoatLine;
    public bool Slim;
    public long Unix;
    public float NowT;
    public long LastAnsweredTimelineSeq;
    public GoalFacts Goal;
    public ReportGearFacts Gear;
    public ReportStockFacts Stock;
    public ReportVitalsFacts Vitals;
    public ReportWorldFacts World;
    public ReportEventsFacts Events;
    public ReportChatFacts Chat;
    public ReportObsFacts Obs;
    public IReadOnlyList<CoopAlertEvent> CoopAlerts;
    public MeBodyFacts Me;
    public BagTidyDraft BagTidyDraft;
    public string BagLockText;
    public string HotbarPinText;
    public IReadOnlyList<string> GearSets;   // a line per gear set (null or empty: the member has none)
    public Func<string, string> ChatNameOf;
    public Func<string, string> Esc;
    public string HpNoteOverride;
}

public sealed class FourZoneExposure
{
    public bool LastEndInTimeline;
    public bool HeldStoppedWhyInFull;
    public List<long> TimelineEndSeqs = new List<long>();
    public List<long> SuppressedEndSeqs = new List<long>();
    public List<int> TimelineOrderChangedIds = new List<int>();
    public List<long> ShownFailRefs = new List<long>();
    public List<ExpRecentFact> FilteredExpRecentFacts = new List<ExpRecentFact>();
    public AIGoalCount.EndedRow RecentFirstEnded;

    public bool HasTimelineEndSeq(long endSeq) => endSeq > 0 && ContainsLong(TimelineEndSeqs, endSeq);

    internal static bool ContainsLong(IReadOnlyList<long> list, long value)
    {
        if (list == null || value <= 0) return false;
        for (int i = 0; i < list.Count; i++)
            if (list[i] == value) return true;
        return false;
    }

    internal static bool ContainsInt(IReadOnlyList<int> list, int value)
    {
        if (list == null || value <= 0) return false;
        for (int i = 0; i < list.Count; i++)
            if (list[i] == value) return true;
        return false;
    }
}

public sealed class FourZoneRenderResult
{
    public string ReportJson = "{}";
    public TeamRenderResult Team;
    public Exception TeamError;
    public string BaseFields = "";
    public FourZoneExposure Exposure = new FourZoneExposure();
    public double TimelineMs;
    public double WorkMs;
    public double BodyMs;
    public double TeamMs;
    public double WorldMs;
    public double RecentMs;
    public double JoinMs;
}

public static class AIReportFourZone
{
    public const float ClosedOrderKeepSeconds = 300f;

    private struct TimelineEntry
    {
        public long Seq;
        public int Order;
        public string Kind;
        public string Json;
    }

    private sealed class TimelineBuildResult
    {
        public List<TimelineEntry> Items;
        public List<string> RecentChat;
        public List<string> RecentFights;
        public List<string> RecentDowns;
        public string FailureOverflowJson;
        public int MyDecisionReport;
        public string ActiveExecText;
        public bool LastEndInTimeline;
        public List<long> TimelineEndSeqs;
        public List<long> SuppressedEndSeqs;
        public List<int> TimelineOrderChangedIds;
        public List<long> ShownFailRefs;
    }

    public static FourZoneRenderResult Render(FourZoneInput input)
    {
        if (input == null)
        {
            return new FourZoneRenderResult
            {
                ReportJson = "{\"wake\":{\"trigger\":\"\"},\"timeline\":[],\"state\":{\"work\":{\"goal_now\":{\"text\":\"없음\",\"by\":\"none\"}},\"body\":{},\"world\":{}},\"recent\":{}}",
            };
        }

        var esc = input.Esc ?? AIReportStock.Esc;
        var nameOf = input.ChatNameOf;
        long nowUnix = input.Unix;
        float nowT = input.NowT;
        long lastAnsweredSeq = input.LastAnsweredTimelineSeq;

        double toMs = 1000.0 / Stopwatch.Frequency;
        long t0 = Stopwatch.GetTimestamp();

        // 1. Collect timeline entries and split chat / fights / downs against the cursor.
        var built = BuildTimeline(input, esc, nameOf, nowUnix, nowT, lastAnsweredSeq);

        // Stable ascending sort in place by process-wide TimelineSeq.
        var sortedItems = built.Items;
        sortedItems.Sort((a, b) =>
        {
            int c = a.Seq.CompareTo(b.Seq);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        });

        // Place timeless failure_group overflow summary immediately after the last failure_group entry.
        var renderedTimeline = new List<string>(sortedItems.Count + (built.FailureOverflowJson != null ? 1 : 0));
        int lastFailureIdx = -1;
        for (int i = 0; i < sortedItems.Count; i++)
        {
            renderedTimeline.Add(sortedItems[i].Json);
            if (sortedItems[i].Kind == "failure_group") lastFailureIdx = i;
        }
        if (built.FailureOverflowJson != null)
        {
            if (lastFailureIdx >= 0) renderedTimeline.Insert(lastFailureIdx + 1, built.FailureOverflowJson);
            else renderedTimeline.Add(built.FailureOverflowJson);
        }
        long t1 = Stopwatch.GetTimestamp();

        // 2. Render state.work and collect any extra fail_refs exposed in full stopped.why.
        string workJson = RenderWork(
            input, esc, nowUnix, nowT,
            built.MyDecisionReport, built.ActiveExecText,
            built.LastEndInTimeline, built.TimelineEndSeqs, built.TimelineOrderChangedIds,
            out bool heldStoppedWhyInFull, out var extraShownFailRefs);

        var shownFailRefs = new List<long>(built.ShownFailRefs.Count + extraShownFailRefs.Count);
        for (int i = 0; i < built.ShownFailRefs.Count; i++)
        {
            long fid = built.ShownFailRefs[i];
            if (fid > 0 && !FourZoneExposure.ContainsLong(shownFailRefs, fid)) shownFailRefs.Add(fid);
        }
        for (int i = 0; i < extraShownFailRefs.Count; i++)
        {
            long fid = extraShownFailRefs[i];
            if (fid > 0 && !FourZoneExposure.ContainsLong(shownFailRefs, fid)) shownFailRefs.Add(fid);
        }
        long t2 = Stopwatch.GetTimestamp();

        // 3. Render state.body.
        string bodyJson = RenderBody(input, esc);
        long t3 = Stopwatch.GetTimestamp();

        // 4. Render state.world (including team rendering and fallback chest inclusion).
        var team = AIReportStock.RenderTeam(input.Stock, esc, out Exception teamError);
        long t4 = Stopwatch.GetTimestamp();
        string worldJson = RenderWorld(input, team, esc, out string baseFields);
        long t5 = Stopwatch.GetTimestamp();

        // 5. Render recent (disjoint from timeline by cursor and EndSeq exclusion).
        string recentJson = RenderRecent(
            input, esc, nowUnix, nowT, lastAnsweredSeq,
            built.RecentChat, built.RecentFights, built.RecentDowns,
            built.TimelineEndSeqs, built.SuppressedEndSeqs,
            out var filteredExpFacts, out var recentFirstEnded);
        long t6 = Stopwatch.GetTimestamp();

        // 6. Assemble top-level 4-zone JSON (exact 4 keys: wake, timeline, state, recent).
        var sb = new StringBuilder(24576);
        sb.Append("{\"wake\":{\"trigger\":\"").Append(E(esc, input.Trigger)).Append('"');
        if (input.Slim) sb.Append(",\"slim\":true");
        sb.Append("},\"timeline\":[");
        for (int i = 0; i < renderedTimeline.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(renderedTimeline[i]);
        }
        sb.Append("],\"state\":{\"work\":").Append(workJson)
          .Append(",\"body\":").Append(bodyJson)
          .Append(",\"world\":").Append(worldJson)
          .Append("},\"recent\":").Append(recentJson)
          .Append('}');
        string reportJson = sb.ToString();
        long t7 = Stopwatch.GetTimestamp();

        var exposure = new FourZoneExposure
        {
            LastEndInTimeline = built.LastEndInTimeline,
            HeldStoppedWhyInFull = heldStoppedWhyInFull,
            TimelineEndSeqs = built.TimelineEndSeqs,
            SuppressedEndSeqs = built.SuppressedEndSeqs,
            TimelineOrderChangedIds = built.TimelineOrderChangedIds,
            ShownFailRefs = shownFailRefs,
            FilteredExpRecentFacts = filteredExpFacts,
            RecentFirstEnded = recentFirstEnded,
        };

        return new FourZoneRenderResult
        {
            ReportJson = reportJson,
            Team = team,
            TeamError = teamError,
            BaseFields = baseFields,
            Exposure = exposure,
            TimelineMs = (t1 - t0) * toMs,
            WorkMs = (t2 - t1) * toMs,
            BodyMs = (t3 - t2) * toMs,
            TeamMs = (t4 - t3) * toMs,
            WorldMs = (t5 - t4) * toMs,
            RecentMs = (t6 - t5) * toMs,
            JoinMs = (t7 - t6) * toMs,
        };
    }

    private static TimelineBuildResult BuildTimeline(
        FourZoneInput input,
        Func<string, string> esc,
        Func<string, string> nameOf,
        long nowUnix,
        float nowT,
        long lastAnsweredSeq)
    {
        var timelineItems = new List<TimelineEntry>();
        var recentChat = new List<string>();
        var recentFights = new List<string>();
        var recentDowns = new List<string>();
        var timelineEndSeqs = new List<long>();
        var suppressedEndSeqs = new List<long>();
        var timelineOrderChangedIds = new List<int>();
        var shownFailRefs = new List<long>();
        string failureOverflowJson = null;
        int myDecisionReport = 0;
        string activeExecText = "";
        bool lastEndInTimeline = false;
        int nextOrder = 0;

        var g = input.Goal;
        if (g?.SuppressedEndSeqs != null)
        {
            for (int i = 0; i < g.SuppressedEndSeqs.Count; i++)
            {
                long seq = g.SuppressedEndSeqs[i];
                if (seq > 0 && !FourZoneExposure.ContainsLong(suppressedEndSeqs, seq))
                    suppressedEndSeqs.Add(seq);
            }
        }
        var evList = input.Events?.Events;
        int evCount = evList == null ? 0 : evList.Count;
        var evConsumed = new bool[evCount];

        // Collect all StepResult candidates for this interval (EndedInInterval, EventKind.StepResult, LastEnd).
        var stepCandidates = new List<StepResult>();
        void AddCandidate(StepResult r)
        {
            if (r == null) return;
            for (int i = 0; i < stepCandidates.Count; i++)
            {
                var cur = stepCandidates[i];
                bool same = (r.EndSeq > 0 && cur.EndSeq == r.EndSeq)
                    || (r.EndSeq == 0 && cur.EndSeq == 0 && r.TimelineSeq == cur.TimelineSeq && r.Shown == cur.Shown && r.Outcome == cur.Outcome);
                if (!same) continue;
                stepCandidates[i] = MergeStepCandidate(cur, r);
                return;
            }
            stepCandidates.Add(r);
        }

        if (g?.EndedInInterval != null)
        {
            for (int i = 0; i < g.EndedInInterval.Count; i++)
            {
                var r = g.EndedInInterval[i];
                if (r == null) continue;
                bool isNewEnd = r.TimelineSeq <= 0 || r.TimelineSeq > lastAnsweredSeq;
                bool isNewAccepted = r.AcceptedBy > 0 && r.AcceptedByTimelineSeq > lastAnsweredSeq;
                if (isNewEnd || isNewAccepted) AddCandidate(r);
            }
        }
        for (int i = 0; i < evCount; i++)
        {
            var ev = evList[i];
            if (ev != null && ev.Kind == EventKind.StepResult && ev.StepResult != null)
            {
                var sr = ev.StepResult;
                evConsumed[i] = true;
                if (sr.TimelineSeq > 0 && sr.TimelineSeq <= lastAnsweredSeq)
                {
                    if (sr.PlanHeldApplied)
                    {
                        string heldText = sr.PlanOf > 0
                            ? $"계획 {sr.PlanAt}/{sr.PlanOf}단계 붙잡힘 · 같은 단계 {Math.Max(1, sr.Nth)}번째"
                            : $"{StepNameOf(sr)} 붙잡힘 · 같은 단계 {Math.Max(1, sr.Nth)}번째";
                        long heldSeq = sr.HeldTimelineSeq > 0 ? sr.HeldTimelineSeq : ev.TimelineSeq;
                        long heldUnix = sr.HeldUnix > 0 ? sr.HeldUnix : ev.Unix;
                        timelineItems.Add(new TimelineEntry
                        {
                            Seq = heldSeq,
                            Order = nextOrder++,
                            Kind = "event",
                            Json = $"{{\"kind\":\"event\",\"seq\":{ev.Seq},\"ago_s\":{AgoS(heldUnix, nowUnix)},\"text\":\"{E(esc, heldText)}\"}}",
                        });
                    }
                    continue;
                }
                AddCandidate(sr);
            }
        }
        if (g?.LastEnd != null && (g.LastEnd.TimelineSeq > lastAnsweredSeq || (g.LastEnd.AcceptedBy > 0 && g.LastEnd.AcceptedByTimelineSeq > lastAnsweredSeq)))
        {
            AddCandidate(g.LastEnd);
        }
        var stepConsumed = new bool[stepCandidates.Count];

        // Track decision presence first so derived effects and replacement suppression share the same report id.
        var ld = g?.LastDecision;
        bool hasMyDecision = ld != null && ld.AppliedSeq > lastAnsweredSeq;
        if (hasMyDecision) myDecisionReport = ld.Report;

        // A. host_stop (SessionFlow / HostStopped) — absorbs cancelled goals, dropped plan, and closed orders by CauseSeq.
        for (int i = 0; i < evCount; i++)
        {
            var ev = evList[i];
            if (ev == null || ev.Kind != EventKind.SessionFlow || ev.SubKind != (int)SessionEventKind.HostStopped) continue;
            evConsumed[i] = true;
            long causeSeq = ev.CauseSeq > 0 ? ev.CauseSeq : ev.TimelineSeq;
            var effects = new List<string>();

            if (causeSeq > 0)
            {
                for (int si = 0; si < stepCandidates.Count; si++)
                {
                    if (stepConsumed[si]) continue;
                    var sr = stepCandidates[si];
                    if (sr.CauseSeq == causeSeq && sr.Outcome == "cancelled" && sr.By == EndBy.Host)
                    {
                        stepConsumed[si] = true;
                        if (sr.EndSeq > 0 && !FourZoneExposure.ContainsLong(timelineEndSeqs, sr.EndSeq))
                            timelineEndSeqs.Add(sr.EndSeq);
                        if (IsSameStepResult(sr, g?.LastEnd)) lastEndInTimeline = true;
                        effects.Add(EffectJson("goal_cancelled", StepNameOf(sr), null, sr.What, esc));
                    }
                }
            }

            if (ev.Subject != null && ev.Subject.Flag)
            {
                string detail = string.IsNullOrEmpty(ev.RawWhy) ? "호스트 멈춤" : ev.RawWhy;
                effects.Add(EffectJson("plan_dropped", "plan", null, detail, esc));
            }

            var closedOrderIds = new List<int>();
            if (ev.Subject?.OrderIds != null)
            {
                for (int oi = 0; oi < ev.Subject.OrderIds.Count; oi++)
                {
                    int oid = ev.Subject.OrderIds[oi];
                    if (oid <= 0 || FourZoneExposure.ContainsInt(closedOrderIds, oid)) continue;
                    closedOrderIds.Add(oid);
                    string state = "멈춤";
                    for (int j = 0; j < evCount; j++)
                    {
                        if (evConsumed[j]) continue;
                        var oev = evList[j];
                        if (oev == null || oev.Kind != EventKind.OrderState || oev.SubKind != (int)OrderEventKind.Changed) continue;
                        if (oev.Subject == null || oev.Subject.OrderId != oid) continue;
                        if ((causeSeq > 0 && oev.CauseSeq == causeSeq) || oev.Subject.OrderState == "멈춤")
                        {
                            evConsumed[j] = true;
                            if (!string.IsNullOrEmpty(oev.Subject.OrderState)) state = oev.Subject.OrderState;
                        }
                    }
                    if (!FourZoneExposure.ContainsInt(timelineOrderChangedIds, oid)) timelineOrderChangedIds.Add(oid);
                    effects.Add(EffectJson("order_changed", $"order#{oid}", state, null, esc));
                }
            }
            if (causeSeq > 0)
            {
                for (int j = 0; j < evCount; j++)
                {
                    if (evConsumed[j]) continue;
                    var oev = evList[j];
                    if (oev == null || oev.Kind != EventKind.OrderState || oev.SubKind != (int)OrderEventKind.Changed) continue;
                    if (oev.CauseSeq != causeSeq) continue;
                    evConsumed[j] = true;
                    int oid = oev.Subject?.OrderId ?? 0;
                    if (oid > 0 && !FourZoneExposure.ContainsInt(closedOrderIds, oid))
                    {
                        closedOrderIds.Add(oid);
                        if (!FourZoneExposure.ContainsInt(timelineOrderChangedIds, oid)) timelineOrderChangedIds.Add(oid);
                        effects.Add(EffectJson("order_changed", $"order#{oid}", oev.Subject.OrderState, null, esc));
                    }
                }
            }

            var sb = new StringBuilder();
            sb.Append("{\"kind\":\"host_stop\",\"ago_s\":").Append(AgoS(ev.Unix, nowUnix))
              .Append(",\"effects\":[").Append(string.Join(",", effects)).Append("]}");
            timelineItems.Add(new TimelineEntry
            {
                Seq = ev.TimelineSeq,
                Order = nextOrder++,
                Kind = "host_stop",
                Json = sb.ToString(),
            });
        }

        // B. my_decision — absorbs PartialRejects, first-interval plan_dropped, and immediate order changes.
        if (hasMyDecision)
        {
            var effects = new List<string>();
            bool hasPartialRejects = ld.PartialRejects != null && ld.PartialRejects.Count > 0;
            if (hasPartialRejects)
            {
                for (int i = 0; i < ld.PartialRejects.Count; i++)
                {
                    string pr = ld.PartialRejects[i];
                    if (!string.IsNullOrEmpty(pr))
                        effects.Add(EffectJson("answer_partial_rejected", null, null, pr, esc));
                }
            }

            for (int i = 0; i < evCount; i++)
            {
                if (evConsumed[i]) continue;
                var ev = evList[i];
                if (ev == null) continue;
                bool sameAnswer = ld.Report > 0 && ev.AnswerReport == ld.Report;
                bool sameCause = ld.AppliedSeq > 0 && ev.CauseSeq == ld.AppliedSeq;

                if (ev.Kind == EventKind.PlanState && ev.SubKind == (int)PlanEventKind.Dropped && (sameAnswer || sameCause))
                {
                    evConsumed[i] = true;
                    var s = ev.Subject ?? EventSubject.Empty;
                    var stepTexts = AIPlanDropped.StepTexts(s.StepRefs, s.RunningAt, s.Progress);
                    string target = stepTexts.Count > 0 ? string.Join(" → ", stepTexts) : (s.StepRef.IsNone ? "" : s.StepRef.Text);
                    string detail = ev.Code == AIPlanDropped.FromHostGoal ? "호스트 목표" : null;
                    effects.Add(EffectJson("plan_dropped", target, null, detail, esc));
                }
                else if (ev.Kind == EventKind.OrderState && ev.SubKind == (int)OrderEventKind.Changed
                    && (sameCause || (sameAnswer && ev.CauseSeq == 0)))
                {
                    evConsumed[i] = true;
                    var s = ev.Subject ?? EventSubject.Empty;
                    if (s.OrderId > 0 && !FourZoneExposure.ContainsInt(timelineOrderChangedIds, s.OrderId))
                        timelineOrderChangedIds.Add(s.OrderId);
                    effects.Add(EffectJson("order_changed", $"order#{s.OrderId}", s.OrderState, null, esc));
                }
                else if (ev.Kind == EventKind.OrderState && ev.SubKind == (int)OrderEventKind.HoldRefused
                    && (sameAnswer || sameCause))
                {
                    evConsumed[i] = true;
                    var s = ev.Subject ?? EventSubject.Empty;
                    if (s.OrderId > 0 && !FourZoneExposure.ContainsInt(timelineOrderChangedIds, s.OrderId))
                        timelineOrderChangedIds.Add(s.OrderId);
                    string running = s.RunningKind == HoldRunningKind.Goal ? $"'{s.StepRef.Text}'"
                        : s.RunningKind == HoldRunningKind.Plan ? $"계획 {s.PlanAt}/{s.PlanOf}단계"
                        : "하던 일";
                    string detail = $"hold로 지금 하지 않음(하던 {running} 계속)";
                    effects.Add(EffectJson("order_changed", $"order#{s.OrderId}", s.OrderState, detail, esc));
                }
                else if (IsDuplicatePartialRejectEvent(ev) && (sameAnswer || sameCause || (ev.AnswerReport == 0 && hasPartialRejects)))
                {
                    evConsumed[i] = true;
                    if (!hasPartialRejects)
                    {
                        string detail = RenderCleanEventText(ev);
                        if (!string.IsNullOrEmpty(detail))
                            effects.Add(EffectJson("answer_partial_rejected", null, null, detail, esc));
                    }
                }
            }

            int ago = ld.Unix > 0 && nowUnix > 0 ? AgoS(ld.Unix, nowUnix) : Math.Max(0, (int)(nowT - ld.At));
            var sb = new StringBuilder();
            sb.Append("{\"kind\":\"my_decision\",\"report\":").Append(ld.Report)
              .Append(",\"ago_s\":").Append(ago);
            if (!string.IsNullOrEmpty(ld.Decision)) sb.Append(",\"decision\":\"").Append(E(esc, ld.Decision)).Append('"');
            sb.Append(",\"what\":\"").Append(E(esc, ld.Head)).Append('"')
              .Append(",\"why\":\"").Append(E(esc, ld.Why)).Append('"');
            if (effects.Count > 0) sb.Append(",\"effects\":[").Append(string.Join(",", effects)).Append(']');
            sb.Append('}');
            timelineItems.Add(new TimelineEntry
            {
                Seq = ld.AppliedSeq,
                Order = nextOrder++,
                Kind = "my_decision",
                Json = sb.ToString(),
            });
        }

        // C. answer_rejected (FullRejected — one-shot full rejection).
        var fr = g?.FullRejected;
        if (fr != null && !string.IsNullOrEmpty(fr.Reason))
        {
            var sb = new StringBuilder();
            sb.Append("{\"kind\":\"answer_rejected\"");
            if (fr.ReportId > 0) sb.Append(",\"report\":").Append(fr.ReportId);
            sb.Append(",\"ago_s\":").Append(AgoS(fr.Unix, nowUnix))
              .Append(",\"reason\":\"").Append(E(esc, fr.Reason)).Append("\"}");
            timelineItems.Add(new TimelineEntry
            {
                Seq = fr.TimelineSeq,
                Order = nextOrder++,
                Kind = "answer_rejected",
                Json = sb.ToString(),
            });
        }

        // D. step_end — remaining step results (including orphan host-cancelled fallback), with replacement suppression.
        for (int si = 0; si < stepCandidates.Count; si++)
        {
            if (stepConsumed[si]) continue;
            var r = stepCandidates[si];
            if (r == null) continue;

            // Suppress same-goal replacement when count/count_is did not change (persisted across interval lifetime).
            if ((r.EndSeq > 0 && FourZoneExposure.ContainsLong(suppressedEndSeqs, r.EndSeq))
                || (r.SameAgain && r.By == EndBy.Replace && myDecisionReport > 0 && r.Answer == myDecisionReport && !r.CountChanged))
            {
                if (r.EndSeq > 0 && !FourZoneExposure.ContainsLong(suppressedEndSeqs, r.EndSeq))
                    suppressedEndSeqs.Add(r.EndSeq);
                continue;
            }

            bool acceptedOnly = r.TimelineSeq > 0 && r.TimelineSeq <= lastAnsweredSeq
                && r.AcceptedBy > 0 && r.AcceptedByTimelineSeq > lastAnsweredSeq;

            if (r.EndSeq > 0 && !FourZoneExposure.ContainsLong(timelineEndSeqs, r.EndSeq))
                timelineEndSeqs.Add(r.EndSeq);
            if (!acceptedOnly && IsSameStepResult(r, g?.LastEnd)) lastEndInTimeline = true;

            if (AIStepResult.HasCompleteFailureReason(r) && r.FailRefIds != null)
            {
                for (int fi = 0; fi < r.FailRefIds.Length; fi++)
                {
                    long fid = r.FailRefIds[fi];
                    if (FailRefEntry.IsSafeId(fid) && !FourZoneExposure.ContainsLong(shownFailRefs, fid))
                        shownFailRefs.Add(fid);
                }
            }

            var effects = new List<string>();
            if (r.PlanHeldApplied && !acceptedOnly && r.AcceptedBy == 0)
            {
                string target = r.PlanOf > 0 ? $"step {r.PlanAt}/{r.PlanOf}" : StepNameOf(r);
                string detail = $"같은 단계 {Math.Max(1, r.Nth)}번째 막힘";
                effects.Add(EffectJson("plan_held", target, null, detail, esc));
            }
            for (int i = 0; i < evCount; i++)
            {
                if (evConsumed[i]) continue;
                var ev = evList[i];
                if (ev == null) continue;
                bool causeMatch = ev.CauseSeq > 0 && ((r.EndSeq > 0 && ev.CauseSeq == r.EndSeq) || (r.TimelineSeq > 0 && ev.CauseSeq == r.TimelineSeq));
                if (causeMatch && ev.Kind == EventKind.PlanState && ev.SubKind == (int)PlanEventKind.AllDone)
                {
                    evConsumed[i] = true;
                    effects.Add(EffectJson("plan_done", $"계획 {ev.Subject?.PlanOf ?? 0}단계 모두 끝냄", null, null, esc));
                }
                else if (causeMatch && ev.Kind == EventKind.OrderState && ev.SubKind == (int)OrderEventKind.Changed)
                {
                    evConsumed[i] = true;
                    int oid = ev.Subject?.OrderId ?? 0;
                    if (oid > 0 && !FourZoneExposure.ContainsInt(timelineOrderChangedIds, oid))
                        timelineOrderChangedIds.Add(oid);
                    effects.Add(EffectJson("order_changed", $"order#{oid}", ev.Subject?.OrderState ?? "", null, esc));
                }
                else if (AIReportEvents.GoalConditionMatchesResult(ev, r))
                {
                    evConsumed[i] = true;
                }
            }

            var matchedEndedRow = FindEndedRowByEndSeq(g?.Ended, r.EndSeq);
            int ago = r.Unix > 0 && nowUnix > 0 ? AgoS(r.Unix, nowUnix) : Math.Max(0, (int)(nowT - r.At));
            string outcome = string.IsNullOrEmpty(r.Outcome) ? "unknown" : r.Outcome;
            string handling = AIStepResult.HandlingWord(r.Handling);
            string what = AIStepResult.EffectiveWhat(r);
            if (r.Answer > 0 && r.Answer != myDecisionReport && !string.IsNullOrEmpty(r.AnswerWhy))
            {
                what = string.IsNullOrEmpty(what) ? r.AnswerWhy : what + " · " + r.AnswerWhy;
            }
            string basis = StripBasisPrefix(r.Basis);
            string goalLabel = GoalLabelOf(r);

            var sb = new StringBuilder();
            sb.Append("{\"kind\":\"step_end\",\"ago_s\":").Append(ago)
              .Append(",\"step\":\"").Append(E(esc, StepNameOf(r))).Append('"');
            if (!string.IsNullOrEmpty(goalLabel)) sb.Append(",\"goal\":\"").Append(E(esc, goalLabel)).Append('"');
            if (!string.IsNullOrEmpty(r.Source)) sb.Append(",\"source\":\"").Append(E(esc, r.Source)).Append('"');
            sb.Append(",\"outcome\":\"").Append(E(esc, outcome)).Append('"');
            if (!string.IsNullOrEmpty(handling)) sb.Append(",\"handling\":\"").Append(E(esc, handling)).Append('"');
            if (r.DoneM >= 0) sb.Append(",\"done\":{\"n\":").Append(r.DoneN).Append(",\"m\":").Append(r.DoneM).Append('}');
            if (!string.IsNullOrEmpty(r.Where)) sb.Append(",\"where\":\"").Append(E(esc, r.Where)).Append('"');
            if (!string.IsNullOrEmpty(what)) sb.Append(",\"what\":\"").Append(E(esc, what)).Append('"');
            if (!string.IsNullOrEmpty(basis)) sb.Append(",\"basis\":\"").Append(E(esc, basis)).Append('"');
            if (r.Orders != null && r.Orders.Length > 0)
            {
                sb.Append(",\"orders\":[");
                for (int oi = 0; oi < r.Orders.Length; oi++)
                {
                    if (oi > 0) sb.Append(',');
                    sb.Append(r.Orders[oi]);
                }
                sb.Append(']');
            }
            if (!string.IsNullOrEmpty(r.Change)) sb.Append(",\"change\":\"").Append(E(esc, r.Change)).Append('"');
            if (r.Nth < 2 && !string.IsNullOrEmpty(r.AgainWords)) sb.Append(",\"again\":\"").Append(E(esc, r.AgainWords)).Append('"');
            if (r.AcceptedBy > 0) sb.Append(",\"accepted_by\":").Append(r.AcceptedBy);
            if (matchedEndedRow != null)
            {
                int haveNow = LookupHaveNow(g?.HaveNow, GoalFacts.HaveKey(matchedEndedRow.Do, matchedEndedRow.Item));
                sb.Append(",\"ended_counts\":").Append(RenderEndedCountsJson(matchedEndedRow, haveNow, esc));
            }
            if (effects.Count > 0) sb.Append(",\"effects\":[").Append(string.Join(",", effects)).Append(']');
            sb.Append('}');

            timelineItems.Add(new TimelineEntry
            {
                Seq = acceptedOnly ? r.AcceptedByTimelineSeq : r.TimelineSeq,
                Order = nextOrder++,
                Kind = "step_end",
                Json = sb.ToString(),
            });
        }

        // E. chat — split by ChatLine.Seq > SeenSeq (all speakers including is_me).
        var chat = input.Chat;
        if (chat?.Lines != null)
        {
            int seenSeq = chat.SeenSeq;
            for (int i = 0; i < chat.Lines.Count; i++)
            {
                var l = chat.Lines[i];
                if (l == null) continue;
                int ago = l.Unix > 0 && nowUnix > 0 ? AgoS(l.Unix, nowUnix) : Math.Max(0, (int)(chat.NowT - l.At));
                string to = ChatToText(l, nameOf);
                if (l.Seq > seenSeq)
                {
                    var sb = new StringBuilder(160);
                    sb.Append("{\"kind\":\"chat\",\"id\":").Append(l.Seq)
                      .Append(",\"ago_s\":").Append(ago)
                      .Append(",\"who\":\"").Append(E(esc, l.From)).Append('"')
                      .Append(",\"text\":\"").Append(E(esc, l.Text)).Append('"');
                    if (to.Length > 0) sb.Append(",\"to\":\"").Append(E(esc, to)).Append('"');
                    if (l.IsHost) sb.Append(",\"host\":true");
                    if (l.ToMe && !l.IsMe && l.IsHost) sb.Append(",\"to_me\":true");
                    if (l.IsMe) sb.Append(",\"is_me\":true");
                    sb.Append('}');
                    timelineItems.Add(new TimelineEntry
                    {
                        Seq = l.TimelineSeq,
                        Order = nextOrder++,
                        Kind = "chat",
                        Json = sb.ToString(),
                    });
                }
                else
                {
                    var sb = new StringBuilder(160);
                    sb.Append("{\"id\":").Append(l.Seq)
                      .Append(",\"ago_s\":").Append(ago)
                      .Append(",\"who\":\"").Append(E(esc, l.From)).Append('"')
                      .Append(",\"text\":\"").Append(E(esc, l.Text)).Append('"');
                    if (to.Length > 0) sb.Append(",\"to\":\"").Append(E(esc, to)).Append('"');
                    if (l.IsHost) sb.Append(",\"host\":true");
                    if (l.ToMe && !l.IsMe && l.IsHost) sb.Append(",\"to_me\":true");
                    if (l.IsMe) sb.Append(",\"is_me\":true");
                    sb.Append('}');
                    recentChat.Add(sb.ToString());
                }
            }
        }

        // F. gear_alert, smelt_alert, find_alert, smelt_overlap (one-shot queues).
        if (input.Gear?.AlertEvents != null)
        {
            for (int i = 0; i < input.Gear.AlertEvents.Count; i++)
            {
                var ev = input.Gear.AlertEvents[i];
                if (ev == null) continue;
                string text = AIReportGear.FormatAlertEvent(input.Gear, ev);
                if (string.IsNullOrEmpty(text)) continue;
                timelineItems.Add(new TimelineEntry
                {
                    Seq = ev.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "gear_alert",
                    Json = SimpleTimedText("gear_alert", AgoS(ev.Unix, nowUnix), text, esc),
                });
            }
        }
        if (input.World?.SmeltEvents?.Alerts != null)
        {
            for (int i = 0; i < input.World.SmeltEvents.Alerts.Count; i++)
            {
                var ev = input.World.SmeltEvents.Alerts[i];
                if (ev == null) continue;
                string text = AIReportWorld.FormatSmeltAlertEvent(ev);
                if (string.IsNullOrEmpty(text)) continue;
                long u = ev.AlertedAtUnix > 0 ? ev.AlertedAtUnix : ev.Unix;
                timelineItems.Add(new TimelineEntry
                {
                    Seq = ev.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "smelt_alert",
                    Json = SimpleTimedText("smelt_alert", AgoS(u, nowUnix), text, esc),
                });
            }
        }
        if (input.World?.Finds?.Bundles != null)
        {
            for (int i = 0; i < input.World.Finds.Bundles.Count; i++)
            {
                var b = input.World.Finds.Bundles[i];
                if (b == null) continue;
                string text = AIReportWorld.RenderFindBundle(b);
                if (string.IsNullOrEmpty(text)) continue;
                FindBundleTiming(b, out long bSeq, out long bUnix);
                timelineItems.Add(new TimelineEntry
                {
                    Seq = bSeq,
                    Order = nextOrder++,
                    Kind = "find_alert",
                    Json = SimpleTimedText("find_alert", AgoS(bUnix, nowUnix), text, esc),
                });
            }
        }
        if (input.World?.SmeltEvents?.Overlaps != null)
        {
            for (int i = 0; i < input.World.SmeltEvents.Overlaps.Count; i++)
            {
                var ev = input.World.SmeltEvents.Overlaps[i];
                if (ev == null) continue;
                string text = AIReportWorld.FormatOverlapAlertEvent(ev);
                if (string.IsNullOrEmpty(text)) continue;
                timelineItems.Add(new TimelineEntry
                {
                    Seq = ev.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "smelt_overlap",
                    Json = SimpleTimedText("smelt_overlap", AgoS(ev.Unix, nowUnix), text, esc),
                });
            }
        }
        if (input.CoopAlerts != null)
        {
            for (int i = 0; i < input.CoopAlerts.Count; i++)
            {
                var ev = input.CoopAlerts[i];
                if (ev == null || string.IsNullOrEmpty(ev.Text)) continue;
                int agoS = ev.CreatedAt >= 0f && nowT >= ev.CreatedAt ? (int)Math.Floor(nowT - ev.CreatedAt) : 0;
                timelineItems.Add(new TimelineEntry
                {
                    Seq = ev.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "coop_event",
                    Json = $"{{\"kind\":\"coop_event\",\"seq\":{ev.TimelineSeq},\"ago_s\":{agoS},\"id\":\"{E(esc, ev.RequestId)}\",\"text\":\"{E(esc, ev.Text)}\"}}",
                });
            }
        }

        // G. fight — split by TimelineSeq > lastAnsweredSeq (omit duplicate ago_s).
        var vitals = input.Vitals;
        if (vitals?.Fights != null)
        {
            var tally = vitals.FightTally;
            Func<string, (int fights, int downs)> tallyLookup = k => LookupFightTally(tally, k);
            for (int i = 0; i < vitals.Fights.Count; i++)
            {
                var ff = vitals.Fights[i];
                if (ff == null) continue;
                string line = AIFightLog.Line(ff, vitals.FightsNowT, tallyLookup);
                if (ff.TimelineSeq > lastAnsweredSeq)
                {
                    timelineItems.Add(new TimelineEntry
                    {
                        Seq = ff.TimelineSeq,
                        Order = nextOrder++,
                        Kind = "fight",
                        Json = $"{{\"kind\":\"fight\",\"id\":{ff.Id},\"text\":\"{E(esc, line)}\"}}",
                    });
                }
                else
                {
                    recentFights.Add($"{{\"id\":{ff.Id},\"text\":\"{E(esc, line)}\"}}");
                }
            }
        }

        // H. down — split by TimelineSeq > lastAnsweredSeq, merge CombatPlayerDown by DownId, preserve DownGoal.
        bool downGoalAttached = false;
        if (vitals?.Downs != null)
        {
            var newDowns = new List<DownFact>();
            for (int i = 0; i < vitals.Downs.Count; i++)
            {
                var d = vitals.Downs[i];
                if (d == null) continue;
                if (d.TimelineSeq > lastAnsweredSeq)
                {
                    newDowns.Add(d);
                }
                else
                {
                    string line = AIReportVitals.FormatDownLine(d);
                    recentDowns.Add($"{{\"id\":{d.Id},\"text\":\"{E(esc, line)}\"}}");
                }
            }
            for (int ni = 0; ni < newDowns.Count; ni++)
            {
                var d = newDowns[ni];
                EventRecord matchedDownEv = null;
                if (d.Id > 0 || d.TimelineSeq > 0)
                {
                    for (int ei = 0; ei < evCount; ei++)
                    {
                        if (evConsumed[ei]) continue;
                        var ev = evList[ei];
                        if (ev != null && ev.Kind == EventKind.CombatEvent && ev.SubKind == (int)CombatEventKind.PlayerDown
                            && ev.Payload is PlayerDownPayload pd
                            && ((d.Id > 0 && pd.DownId == d.Id) || (d.TimelineSeq > 0 && ev.TimelineSeq == d.TimelineSeq)))
                        {
                            evConsumed[ei] = true;
                            matchedDownEv = ev;
                            break;
                        }
                    }
                }
                string text = AIReportVitals.FormatDownLine(d);
                if (string.IsNullOrEmpty(text) && matchedDownEv != null)
                    text = AIReportEvents.RenderEvent(matchedDownEv, 0, 0);

                var effects = new List<string>();
                if (d.TimelineSeq > 0)
                {
                    for (int ei = 0; ei < evCount; ei++)
                    {
                        if (evConsumed[ei]) continue;
                        var ev = evList[ei];
                        if (ev == null || ev.CauseSeq != d.TimelineSeq) continue;
                        if (ev.Kind == EventKind.OrderState && ev.SubKind == (int)OrderEventKind.Changed)
                        {
                            evConsumed[ei] = true;
                            int oid = ev.Subject?.OrderId ?? 0;
                            if (oid > 0 && !FourZoneExposure.ContainsInt(timelineOrderChangedIds, oid))
                                timelineOrderChangedIds.Add(oid);
                            effects.Add(EffectJson("order_changed", $"order#{oid}", ev.Subject?.OrderState ?? "", null, esc));
                        }
                    }
                }

                string goalText = !string.IsNullOrEmpty(d.GoalText) ? d.GoalText
                    : (matchedDownEv?.Payload is PlayerDownPayload mpd && !string.IsNullOrEmpty(mpd.GoalText) ? mpd.GoalText
                    : (ni == newDowns.Count - 1 && !downGoalAttached && !string.IsNullOrEmpty(g?.DownGoal) ? g.DownGoal : null));
                if (!string.IsNullOrEmpty(goalText)) downGoalAttached = true;

                var sb = new StringBuilder();
                sb.Append("{\"kind\":\"down\",\"id\":").Append(d.Id)
                  .Append(",\"text\":\"").Append(E(esc, text)).Append('"');
                if (!string.IsNullOrEmpty(goalText)) sb.Append(",\"goal\":\"").Append(E(esc, goalText)).Append('"');
                if (effects.Count > 0) sb.Append(",\"effects\":[").Append(string.Join(",", effects)).Append(']');
                sb.Append('}');
                timelineItems.Add(new TimelineEntry
                {
                    Seq = d.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "down",
                    Json = sb.ToString(),
                });
            }
        }
        // Any remaining CombatPlayerDown with DownId > 0 becomes a down entry; DownId == 0 falls through to event.
        for (int ei = 0; ei < evCount; ei++)
        {
            if (evConsumed[ei]) continue;
            var ev = evList[ei];
            if (ev == null || ev.Kind != EventKind.CombatEvent || ev.SubKind != (int)CombatEventKind.PlayerDown) continue;
            if (ev.Payload is PlayerDownPayload pd && pd.DownId > 0)
            {
                evConsumed[ei] = true;
                string text = AIReportEvents.RenderEvent(ev, 0, 0);
                string goalText = !string.IsNullOrEmpty(pd.GoalText) ? pd.GoalText
                    : (!downGoalAttached && !string.IsNullOrEmpty(g?.DownGoal) ? g.DownGoal : null);
                if (!string.IsNullOrEmpty(goalText)) downGoalAttached = true;
                var sb = new StringBuilder();
                sb.Append("{\"kind\":\"down\",\"id\":").Append(pd.DownId)
                  .Append(",\"text\":\"").Append(E(esc, text)).Append('"');
                if (!string.IsNullOrEmpty(goalText)) sb.Append(",\"goal\":\"").Append(E(esc, goalText)).Append('"');
                sb.Append('}');
                timelineItems.Add(new TimelineEntry
                {
                    Seq = ev.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "down",
                    Json = sb.ToString(),
                });
            }
        }

        // I. failure_group — FailureGroup keys with ago_s, plus timeless overflow summary.
        var failures = input.Events?.Failures;
        if (failures != null && failures.HasAny)
        {
            int moreGroups = failures.MoreGroups;
            int moreCount = failures.MoreCount;
            var shown = new List<FailureGroupFact>(failures.Groups.Count);
            for (int i = 0; i < failures.Groups.Count; i++)
                if (failures.Groups[i] != null) shown.Add(failures.Groups[i]);
            while (shown.Count > 1)
            {
                int totalLen = 0;
                for (int i = 0; i < shown.Count; i++) totalLen += (shown[i].Reason ?? "").Length;
                if (totalLen <= FailureReportBuffer.ReportReasonsBudget) break;
                int oldIdx = 0;
                for (int i = 1; i < shown.Count; i++)
                {
                    var a = shown[i];
                    var b = shown[oldIdx];
                    if (a.LastAt < b.LastAt || (a.LastAt == b.LastAt && a.LastSeq < b.LastSeq)) oldIdx = i;
                }
                var old = shown[oldIdx];
                shown.RemoveAt(oldIdx);
                moreGroups++;
                moreCount += old.Count;
            }
            for (int i = 0; i < shown.Count; i++)
            {
                var fg = shown[i];
                int ago = fg.LastUnix > 0 && nowUnix > 0
                    ? AgoS(fg.LastUnix, nowUnix)
                    : Math.Max(0, (int)(failures.NowT - fg.LastAt));
                var sb = new StringBuilder();
                sb.Append("{\"kind\":\"failure_group\",\"ago_s\":").Append(ago)
                  .Append(",\"skill\":\"").Append(E(esc, fg.Skill)).Append('"')
                  .Append(",\"count\":").Append(fg.Count)
                  .Append(",\"reason\":\"").Append(E(esc, fg.Reason)).Append('"');
                if (fg.Targets != null && fg.Targets.Count > 0)
                {
                    sb.Append(",\"targets\":[");
                    for (int t = 0; t < fg.Targets.Count; t++)
                    {
                        if (t > 0) sb.Append(',');
                        sb.Append('"').Append(E(esc, fg.Targets[t])).Append('"');
                    }
                    sb.Append(']');
                }
                if (fg.ExtraTargets > 0) sb.Append(",\"targets_more\":").Append(fg.ExtraTargets);
                if (!string.IsNullOrEmpty(fg.Goal)) sb.Append(",\"goal\":\"").Append(E(esc, fg.Goal)).Append('"');
                sb.Append('}');
                timelineItems.Add(new TimelineEntry
                {
                    Seq = fg.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "failure_group",
                    Json = sb.ToString(),
                });
            }
            if (moreGroups > 0 || moreCount > 0)
                failureOverflowJson = $"{{\"kind\":\"failure_group\",\"more_groups\":{moreGroups},\"more_count\":{moreCount}}}";
        }

        // J. goal_observation (Completion / Blocked only; NoChoice goes to state.work.goal_status).
        var emittedObsSeqs = new List<long>();
        var emittedGoalBlocked = new HashSet<(int goalRev, GoalBlockedKind kind)>();
        var goalObs = input.Obs?.Goal;
        string compText = "";
        string blkText = "";
        if (goalObs != null)
        {
            compText = !goalObs.Completion.IsEmpty && goalObs.CompletionTimelineSeq > lastAnsweredSeq
                ? AIReportObs.RenderGoalCompletion(goalObs.Completion)
                : "";
            blkText = !goalObs.Blocked.IsEmpty && goalObs.BlockedTimelineSeq > lastAnsweredSeq
                ? AIReportObs.RenderGoalBlocked(goalObs.Blocked)
                : "";
            if (!string.IsNullOrEmpty(compText) && goalObs.CompletionTimelineSeq > 0 && !FourZoneExposure.ContainsLong(emittedObsSeqs, goalObs.CompletionTimelineSeq))
                emittedObsSeqs.Add(goalObs.CompletionTimelineSeq);
            if (!string.IsNullOrEmpty(blkText) && goalObs.BlockedTimelineSeq > 0 && !FourZoneExposure.ContainsLong(emittedObsSeqs, goalObs.BlockedTimelineSeq))
                emittedObsSeqs.Add(goalObs.BlockedTimelineSeq);
            if (!string.IsNullOrEmpty(blkText) && goalObs.Blocked.Kind != GoalBlockedKind.None)
            {
                int blkRev = goalObs.BlockedGoalRev > 0 ? goalObs.BlockedGoalRev : (input.Obs?.Execution?.CurrentGoalRev ?? 0);
                emittedGoalBlocked.Add((blkRev, goalObs.Blocked.Kind));
            }
            if (!string.IsNullOrEmpty(compText) && !string.IsNullOrEmpty(blkText) && goalObs.CompletionTimelineSeq == goalObs.BlockedTimelineSeq)
            {
                long obsUnix = Math.Max(goalObs.CompletionUnix, goalObs.BlockedUnix);
                timelineItems.Add(new TimelineEntry
                {
                    Seq = goalObs.CompletionTimelineSeq,
                    Order = nextOrder++,
                    Kind = "goal_observation",
                    Json = SimpleOptionalTimedText("goal_observation", obsUnix, nowUnix, compText + " / " + blkText, esc),
                });
            }
            else
            {
                if (!string.IsNullOrEmpty(compText))
                {
                    timelineItems.Add(new TimelineEntry
                    {
                        Seq = goalObs.CompletionTimelineSeq,
                        Order = nextOrder++,
                        Kind = "goal_observation",
                        Json = SimpleOptionalTimedText("goal_observation", goalObs.CompletionUnix, nowUnix, compText, esc),
                    });
                }
                if (!string.IsNullOrEmpty(blkText))
                {
                    timelineItems.Add(new TimelineEntry
                    {
                        Seq = goalObs.BlockedTimelineSeq,
                        Order = nextOrder++,
                        Kind = "goal_observation",
                        Json = SimpleOptionalTimedText("goal_observation", goalObs.BlockedUnix, nowUnix, blkText, esc),
                    });
                }
            }
        }

        // K. life_observation.
        var lifeObs = input.Obs?.Life;
        if (lifeObs != null && lifeObs.HasResult && lifeObs.TimelineSeq > lastAnsweredSeq)
        {
            string text = AIReportObs.RenderLifeResult(lifeObs.Result);
            if (!string.IsNullOrEmpty(text))
            {
                timelineItems.Add(new TimelineEntry
                {
                    Seq = lifeObs.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "life_observation",
                    Json = SimpleTimedText("life_observation", AgoS(lifeObs.ResultUnix, nowUnix), text, esc),
                });
            }
        }

        // L. maintenance_result.
        var maintRes = input.Gear?.Maintenance?.Result;
        if (maintRes != null && maintRes.Kind != MaintenanceResultKind.None && maintRes.TimelineSeq > lastAnsweredSeq)
        {
            string text = AIReportGear.MaintenanceResultText(input.Gear);
            if (!string.IsNullOrEmpty(text))
            {
                timelineItems.Add(new TimelineEntry
                {
                    Seq = maintRes.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "maintenance_result",
                    Json = SimpleTimedText("maintenance_result", AgoS(maintRes.Unix, nowUnix), text, esc),
                });
            }
        }

        // M. execution_observation (dedup against goal_observation and ExecutionObserved events by ObsSeq; active part goes to state.work.execution).
        var execObs = input.Obs?.Execution;
        if (execObs != null)
        {
            AIReportObs.SplitExecution(execObs, lifeObs, out string finishedExec, out activeExecText);
            if (!string.IsNullOrEmpty(finishedExec) && execObs.TimelineSeq > lastAnsweredSeq)
            {
                bool dupGoalObs = (execObs.ObsSeq > 0 && FourZoneExposure.ContainsLong(emittedObsSeqs, execObs.ObsSeq))
                    || (!string.IsNullOrEmpty(compText) && (string.Equals(execObs.Reason, AIPlanRules.GoalObservedHead + compText, StringComparison.Ordinal) || string.Equals(execObs.Reason, compText, StringComparison.Ordinal)))
                    || (!string.IsNullOrEmpty(blkText) && string.Equals(execObs.Reason, blkText, StringComparison.Ordinal));
                if (execObs.ObsSeq > 0 && !FourZoneExposure.ContainsLong(emittedObsSeqs, execObs.ObsSeq))
                    emittedObsSeqs.Add(execObs.ObsSeq);
                if (!dupGoalObs)
                {
                    if (execObs.ObsSeq > 0)
                    {
                        for (int i = 0; i < evCount; i++)
                        {
                            var ev = evList[i];
                            if (ev != null && ev.Kind == EventKind.ExecutionObserved
                                && ev.ObsSeq == execObs.ObsSeq
                                && ev.Payload is GoalBlockedEventPayload gb)
                                emittedGoalBlocked.Add((ev.GoalRev, gb.Kind));
                        }
                    }
                    timelineItems.Add(new TimelineEntry
                    {
                        Seq = execObs.TimelineSeq,
                        Order = nextOrder++,
                        Kind = "execution_observation",
                        Json = SimpleTimedText("execution_observation", AgoS(execObs.Unix, nowUnix), finishedExec, esc),
                    });
                }
            }
        }

        // N. event — all remaining unconsumed structured events (seq is finite integer; event_kind omitted).
        Dictionary<(int goalRev, GoalBlockedKind kind), (int latestIdx, int count)> blockedGroups = null;
        for (int i = 0; i < evCount; i++)
        {
            if (evConsumed[i]) continue;
            var ev = evList[i];
            if (ev == null || ev.Kind != EventKind.ExecutionObserved || !(ev.Payload is GoalBlockedEventPayload gb)) continue;
            if ((ev.ObsSeq > 0 && FourZoneExposure.ContainsLong(emittedObsSeqs, ev.ObsSeq))
                || emittedGoalBlocked.Contains((ev.GoalRev, gb.Kind)))
                continue;
            if (blockedGroups == null) blockedGroups = new Dictionary<(int goalRev, GoalBlockedKind kind), (int latestIdx, int count)>();
            var key = (ev.GoalRev, gb.Kind);
            if (blockedGroups.TryGetValue(key, out var grp))
            {
                var prev = evList[grp.latestIdx];
                bool newer = ev.TimelineSeq > prev.TimelineSeq
                    || (ev.TimelineSeq == prev.TimelineSeq && ev.Seq >= prev.Seq);
                blockedGroups[key] = (newer ? i : grp.latestIdx, grp.count + 1);
            }
            else
            {
                blockedGroups[key] = (i, 1);
            }
        }
        for (int i = 0; i < evCount; i++)
        {
            if (evConsumed[i]) continue;
            var ev = evList[i];
            if (ev == null) continue;
            if (ev.Kind == EventKind.ExecutionObserved && ev.Payload is GoalBlockedEventPayload gb)
            {
                if ((ev.ObsSeq > 0 && FourZoneExposure.ContainsLong(emittedObsSeqs, ev.ObsSeq))
                    || emittedGoalBlocked.Contains((ev.GoalRev, gb.Kind)))
                    continue;
                var grp = blockedGroups[(ev.GoalRev, gb.Kind)];
                if (grp.latestIdx != i) continue;
                string gText = RenderCleanEventText(ev);
                if (string.IsNullOrEmpty(gText)) continue;
                if (grp.count > 1) gText += $" (×{grp.count})";
                timelineItems.Add(new TimelineEntry
                {
                    Seq = ev.TimelineSeq,
                    Order = nextOrder++,
                    Kind = "event",
                    Json = $"{{\"kind\":\"event\",\"seq\":{ev.Seq},\"ago_s\":{AgoS(ev.Unix, nowUnix)},\"text\":\"{E(esc, gText)}\"}}",
                });
                continue;
            }
            if (ev.Kind == EventKind.ExecutionObserved && ev.ObsSeq > 0 && FourZoneExposure.ContainsLong(emittedObsSeqs, ev.ObsSeq))
                continue;
            string text = RenderCleanEventText(ev);
            if (string.IsNullOrEmpty(text)) continue;
            timelineItems.Add(new TimelineEntry
            {
                Seq = ev.TimelineSeq,
                Order = nextOrder++,
                Kind = "event",
                Json = $"{{\"kind\":\"event\",\"seq\":{ev.Seq},\"ago_s\":{AgoS(ev.Unix, nowUnix)},\"text\":\"{E(esc, text)}\"}}",
            });
        }

        return new TimelineBuildResult
        {
            Items = timelineItems,
            RecentChat = recentChat,
            RecentFights = recentFights,
            RecentDowns = recentDowns,
            FailureOverflowJson = failureOverflowJson,
            MyDecisionReport = myDecisionReport,
            ActiveExecText = activeExecText,
            LastEndInTimeline = lastEndInTimeline,
            TimelineEndSeqs = timelineEndSeqs,
            SuppressedEndSeqs = suppressedEndSeqs,
            TimelineOrderChangedIds = timelineOrderChangedIds,
            ShownFailRefs = shownFailRefs,
        };
    }

    private static string RenderWork(
        FourZoneInput input,
        Func<string, string> esc,
        long nowUnix,
        float nowT,
        int myDecisionReport,
        string activeExecText,
        bool lastEndInTimeline,
        IReadOnlyList<long> timelineEndSeqs,
        IReadOnlyList<int> timelineOrderChangedIds,
        out bool heldStoppedWhyInFull,
        out List<long> extraShownFailRefs)
    {
        heldStoppedWhyInFull = false;
        extraShownFailRefs = new List<long>();
        var g = input.Goal;
        var parts = new List<string>(8);

        // goal_now (always present).
        string runningLine = ExpReport.RunningLineOf(input.World?.Experience);
        var gn = new StringBuilder("\"goal_now\":{", 256);
        if (g != null && g.Real)
        {
            gn.Append("\"text\":\"").Append(E(esc, g.Text)).Append('"')
              .Append(",\"by\":\"").Append(E(esc, g.By)).Append('"');
            if (!string.IsNullOrEmpty(g.Source)) gn.Append(",\"source\":\"").Append(E(esc, g.Source)).Append('"');
            gn.Append(",\"for_s\":").Append(Math.Max(0, (int)(nowT - g.StartTime)));
            if (!string.IsNullOrEmpty(runningLine)) gn.Append(",\"running\":\"").Append(E(esc, runningLine)).Append('"');
            gn.Append(",\"mode\":\"").Append(E(esc, g.Mode)).Append('"')
              .Append(",\"second\":\"").Append(E(esc, g.Second)).Append('"');
            if (!string.IsNullOrEmpty(g.From)) gn.Append(",\"from\":\"").Append(E(esc, g.From)).Append('"');
            if (!string.IsNullOrEmpty(g.Where)) gn.Append(",\"where\":\"").Append(E(esc, g.Where)).Append('"');
            gn.Append(",\"count\":").Append(g.Count)
              .Append(",\"max_count\":").Append(g.MaxCount < 0 ? "null" : $"{g.MaxCount}")
              .Append(",\"max_order\":").Append(g.MaxOrder < 0 ? "null" : $"{g.MaxOrder}");
            if (!string.IsNullOrEmpty(g.Note)) gn.Append(",\"note\":\"").Append(E(esc, g.Note)).Append('"');
        }
        else
        {
            gn.Append("\"text\":\"없음\",\"by\":\"").Append(E(esc, g?.By ?? "none")).Append('"');
        }
        gn.Append('}');
        parts.Add(gn.ToString());
        if (g?.GoalGround != null) parts.Add("\"goal_ground\":" + AIReportGoalGround.RenderJson(g.GoalGround, esc));

        // step (conditional).
        if (g != null && g.StepOk)
            parts.Add("\"step\":" + AIGoalCount.StepJson(g.CountIs, g.Count, g.StepHave, g.StepGot, g.StepBag, g.GatherMoreWord));

        // extra (conditional, omit when empty).
        if (g?.Extra != null && g.Extra.Count > 0)
            parts.Add("\"extra\":" + AIExtraGoalList.RenderJson(g.Extra, esc));

        // plan (conditional; plan.dropped preserved while owning plan lives).
        if (g?.Plan != null && (g.Plan.IsHeld || g.Plan.Active || g.Plan.StoppedWhy != null))
        {
            string heldWhy = null;
            if (g.Plan.IsHeld)
            {
                var heldRes = g.Plan.Held?.Result;
                bool heldCauseInTimeline = heldRes != null && (
                    FourZoneExposure.ContainsLong(timelineEndSeqs, heldRes.EndSeq)
                    || ((g.HeldIsLastEnd || ReferenceEquals(g.LastEnd, heldRes)) && lastEndInTimeline));
                if (heldCauseInTimeline)
                {
                    heldWhy = "붙잡힘";
                }
                else
                {
                    heldWhy = heldRes == null
                        ? "붙잡힘"
                        : "붙잡힘 — " + AIStepResult.WhyEnded(heldRes, nowUnix)
                          + (heldRes.Path != StepPath.Unconfirmed && heldRes.Nth >= 2 ? $" · 같은 단계 {heldRes.Nth}번째 막힘" : "");
                    heldStoppedWhyInFull = true;
                    if (heldRes != null && AIStepResult.HasCompleteFailureReason(heldRes) && heldRes.FailRefIds != null)
                    {
                        for (int fi = 0; fi < heldRes.FailRefIds.Length; fi++)
                        {
                            long fid = heldRes.FailRefIds[fi];
                            if (FailRefEntry.IsSafeId(fid) && !FourZoneExposure.ContainsLong(extraShownFailRefs, fid))
                                extraShownFailRefs.Add(fid);
                        }
                    }
                }
                float resumeAt = g.Plan.Held?.ResumeAt ?? -1f;
                if (resumeAt >= 0f) heldWhy += " · " + AIPlanHoldRules.WaitWords(resumeAt - nowT);   // a keep waits (AIPlanQueue.KeepWaits)
            }
            string planShort = AIPlanMaterials.FormatShort(g.PlanShort);
            string droppedJson = PlanDroppedNote.RenderLiveJson(g.Dropped, g.Plan, esc);
            string planJson = AIPlanQueue.RenderFourZoneJson(g.Plan, esc, heldWhy, myDecisionReport, planShort, droppedJson);
            if (!string.IsNullOrEmpty(planJson)) parts.Add("\"plan\":" + planJson);
        }

        // host_orders (merged open orders + previous-interval closed latest; note emitted once when not in timeline).
        string ordersJson = RenderHostOrders(g, esc, nowT, myDecisionReport, lastEndInTimeline, timelineEndSeqs, timelineOrderChangedIds);
        if (!string.IsNullOrEmpty(ordersJson)) parts.Add("\"host_orders\":" + ordersJson);

        // avoid (conditional, omit when empty).
        if (input.World?.AvoidZones != null && input.World.AvoidZones.Count > 0)
            parts.Add("\"avoid\":" + AIAvoidList.ReportJson(input.World.AvoidZones, input.World.Unix, esc));

        // retreat (conditional, omit when effective policy equals default).
        if (!string.IsNullOrEmpty(g?.RetreatSummary))
            parts.Add($"\"retreat\":\"{E(esc, g.RetreatSummary)}\"");
        if (g?.Tactic != null) parts.Add("\"tactic\":" + PrecisionTacticJson.Surface(g.Tactic));

        // craft_needed (conditional, omit when empty).
        string craftNeeded = AIReportObs.CraftNeededText(input.Obs?.Prep);
        if (!string.IsNullOrEmpty(craftNeeded))
            parts.Add($"\"craft_needed\":\"{E(esc, craftNeeded)}\"");

        // goal_status (ongoing Place/Goto PeekNoChoice only).
        string goalStatus = AIReportObs.GoalStatusText(input.Obs?.Goal);
        if (!string.IsNullOrEmpty(goalStatus))
            parts.Add($"\"goal_status\":\"{E(esc, goalStatus)}\"");

        // expedition (conditional, omit when empty).
        string expObj = AIReportObs.RenderExpeditionObject(input.Obs?.Expedition, input.Slim, esc, omitWhenEmpty: true);
        if (!string.IsNullOrEmpty(expObj))
            parts.Add("\"expedition\":" + expObj);

        // maintenance (ongoing slots only).
        string maintOngoing = AIReportGear.MaintenanceOngoingText(input.Gear);
        if (!string.IsNullOrEmpty(maintOngoing))
            parts.Add($"\"maintenance\":\"{E(esc, maintOngoing)}\"");

        // execution (ongoing execution observations / dig summary only).
        if (!string.IsNullOrEmpty(activeExecText))
            parts.Add($"\"execution\":\"{E(esc, activeExecText)}\"");

        return "{" + string.Join(",", parts) + "}";
    }

    private static string RenderHostOrders(
        GoalFacts g,
        Func<string, string> esc,
        float nowT,
        int myDecisionReport,
        bool lastEndInTimeline,
        IReadOnlyList<long> timelineEndSeqs,
        IReadOnlyList<int> timelineOrderChangedIds)
    {
        var orders = g?.Orders;
        if (orders == null || orders.Count == 0) return null;
        var all = orders.All;
        var latest = orders.Latest;

        int activeOrderId = 0;
        if (latest != null && latest.Open)
        {
            activeOrderId = latest.Id;
        }
        else
        {
            for (int i = all.Count - 1; i >= 0; i--)
            {
                if (all[i] != null && all[i].Open) { activeOrderId = all[i].Id; break; }
            }
        }

        var rows = new List<string>(all.Count);
        var shownNoteReports = new List<int>();
        for (int i = 0; i < all.Count; i++)
        {
            var o = all[i];
            if (o == null) continue;
            bool isClosed = !o.Open;
            if (isClosed)
            {
                if (!ReferenceEquals(o, latest)) continue;
                if (FourZoneExposure.ContainsInt(timelineOrderChangedIds, o.Id)) continue;
                if (o.NoteReport > 0 && myDecisionReport > o.NoteReport + 1) continue;
                float closedAt = o.ClosedAt > 0f ? o.ClosedAt : o.At;
                if (nowT - closedAt > ClosedOrderKeepSeconds) continue;
            }

            bool transitionInTimeline = FourZoneExposure.ContainsInt(timelineOrderChangedIds, o.Id)
                || (o.NoteResult != null && (FourZoneExposure.ContainsLong(timelineEndSeqs, o.NoteResult.EndSeq) || (ReferenceEquals(o.NoteResult, g.LastEnd) && lastEndInTimeline)));

            string note = "";
            if (!transitionInTimeline)
            {
                if (o.NoteResult != null)
                {
                    note = AIStepResult.OrderNote(o.NoteResult);
                }
                else if (o.NoteReport > 0)
                {
                    if (!string.IsNullOrEmpty(o.NoteWhy) && !FourZoneExposure.ContainsInt(shownNoteReports, o.NoteReport))
                    {
                        shownNoteReports.Add(o.NoteReport);
                        note = o.NoteWhy;
                    }
                }
                else if (!string.IsNullOrEmpty(o.Note))
                {
                    note = o.Note;
                }
            }

            var sb = new StringBuilder();
            sb.Append("{\"id\":").Append(o.Id)
              .Append(",\"text\":\"").Append(E(esc, o.Text)).Append('"')
              .Append(",\"state\":\"").Append(E(esc, o.State)).Append('"');
            if (!isClosed && o.Id == activeOrderId) sb.Append(",\"active\":true");
            if (!isClosed && latest != null && !ReferenceEquals(o, latest)) sb.Append(",\"earlier\":true");
            sb.Append(",\"ago_s\":").Append(Math.Max(0, (int)(nowT - o.At)));
            if (o.NoteReport > 0) sb.Append(",\"answer_report\":").Append(o.NoteReport);
            if (!string.IsNullOrEmpty(note)) sb.Append(",\"note\":\"").Append(E(esc, note)).Append('"');
            if (isClosed) sb.Append(",\"closed\":true");
            sb.Append('}');
            rows.Add(sb.ToString());
        }
        return rows.Count == 0 ? null : "[" + string.Join(",", rows) + "]";
    }

    private static string RenderBody(FourZoneInput input, Func<string, string> esc)
    {
        var parts = new List<string>(10);

        parts.Add(TrimTrailingComma(AIReportGear.MeField(input.Me, input.Vitals, input.Gear, esc)));

        string hpNote = input.HpNoteOverride ?? (input.Vitals != null ? AIReportVitals.HpNote(input.Vitals) : "");
        if (!string.IsNullOrEmpty(hpNote))
            parts.Add($"\"hp_note\":\"{E(esc, hpNote)}\"");

        string bossCombat = input.Vitals != null ? AIReportVitals.BossCombatLine(input.Vitals) : null;
        if (!string.IsNullOrEmpty(bossCombat))
            parts.Add($"\"boss_combat\":\"{E(esc, bossCombat)}\"");

        string combatFlee = input.Vitals != null ? AIReportVitals.CombatFleeLine(input.Vitals) : null;
        if (!string.IsNullOrEmpty(combatFlee))
            parts.Add($"\"combat_flee\":\"{E(esc, combatFlee)}\"");
        if (!string.IsNullOrEmpty(input.BoatLine)) parts.Add($"\"boat\":\"{E(esc, input.BoatLine)}\"");

        string hungerNote = AIReportWorld.HungerNoteText(input.World);
        if (!string.IsNullOrEmpty(hungerNote))
            parts.Add($"\"hunger_note\":\"{E(esc, hungerNote)}\"");

        string maintOpt = TrimTrailingComma(AIReportGear.MaintainOptionsField(input.Gear, esc));
        if (!string.IsNullOrEmpty(maintOpt)) parts.Add(maintOpt);

        string reinforceOpt = TrimTrailingComma(AIReinforceOptions.Field(input.Gear?.ReinforceOptions, esc));
        if (!string.IsNullOrEmpty(reinforceOpt)) parts.Add(reinforceOpt);

        string firstRepair = TrimTrailingComma(AIReportGear.FirstRepairField(input.Gear, esc));
        if (!string.IsNullOrEmpty(firstRepair)) parts.Add(firstRepair);

        parts.Add("\"inventory_actions\":" + AIReportStock.InventoryActionsJson(input.Stock, esc));

        string gearSets = GearSetsField(input.GearSets, esc);
        if (gearSets != "") parts.Add(gearSets);

        string bagTidy = TrimTrailingComma(AIReportGear.BagTidyJson(input.BagTidyDraft, input.Gear, esc));
        if (!string.IsNullOrEmpty(bagTidy)) parts.Add(bagTidy);

        parts.Add($"\"lock\":\"{E(esc, string.IsNullOrEmpty(input.BagLockText) ? AIBagLock.NoneText : input.BagLockText)}\"");
        parts.Add($"\"hotbar\":\"{E(esc, string.IsNullOrEmpty(input.HotbarPinText) ? AIHotbarPin.NoneText : input.HotbarPinText)}\"");

        if (input.Vitals?.Losses != null && input.Vitals.Losses.Count > 0)
            parts.Add("\"lost_on_down\":" + AIReportVitals.LostOnDownJson(input.Vitals, esc));

        string openReq = TrimTrailingComma(AIReportVitals.OpenRequestsField(input.Vitals, esc));
        if (!string.IsNullOrEmpty(openReq)) parts.Add(openReq);

        return "{" + string.Join(",", parts) + "}";
    }

    private static string GearSetsField(IReadOnlyList<string> lines, Func<string, string> esc)
    {
        if (lines == null || lines.Count == 0) return "";
        var rows = new List<string>();
        for (int i = 0; i < lines.Count; i++) rows.Add($"\"{E(esc, lines[i])}\"");
        return "\"gear_sets\":[" + string.Join(",", rows) + "]";
    }

    private static string RenderWorld(FourZoneInput input, TeamRenderResult team, Func<string, string> esc, out string baseFields)
    {
        var parts = new List<string>(16);

        string basePart = AIReportStock.BaseJson(input.Stock, esc);
        parts.Add(basePart);

        string boundary = TrimTrailingComma(AIReportWorld.BaseBoundaryField(input.World, esc));
        if (!string.IsNullOrEmpty(boundary)) parts.Add(boundary);
        string baseGone = TrimTrailingComma(AIReportWorld.BaseGoneField(input.World, esc));
        if (!string.IsNullOrEmpty(baseGone)) parts.Add(baseGone);

        string chestsPart = AIReportStock.ChestsJson(input.Stock, esc, team.IncludeTeamShownChests);
        parts.Add(chestsPart);

        string bagStorableText = AIReportStock.BagStorableText(input.Stock?.BagStorable);
        string bagStorablePart = !string.IsNullOrEmpty(bagStorableText) && bagStorableText != "없음"
            ? $"\"bag_storable\":\"{E(esc, bagStorableText)}\""
            : "";
        if (!string.IsNullOrEmpty(bagStorablePart)) parts.Add(bagStorablePart);

        baseFields = string.IsNullOrEmpty(bagStorablePart)
            ? basePart + "," + chestsPart
            : basePart + "," + chestsPart + "," + bagStorablePart;

        if (!string.IsNullOrEmpty(team.Json)) parts.Add(team.Json);

        string smeltStations = AIReportWorld.SmeltStationsJson(input.World, team, esc);
        if (!string.IsNullOrEmpty(smeltStations) && smeltStations != "[]")
            parts.Add("\"smelt_stations\":" + smeltStations);

        string smeltDeferred = TrimTrailingComma(AIReportWorld.SmeltDeferredField(input.World, esc));
        if (!string.IsNullOrEmpty(smeltDeferred)) parts.Add(smeltDeferred);

        parts.Add(AIReportWorld.CookField(input.World, esc));
        parts.Add(AIReportWorld.FarmField(input.World, esc));

        string foodText = AIReportWorld.FoodBagText(input.World);
        if (!string.IsNullOrEmpty(foodText)) parts.Add($"\"food\":\"{E(esc, foodText)}\"");
        string foodSources = AIReportWorld.FoodSourcesText(input.World);
        if (!string.IsNullOrEmpty(foodSources)) parts.Add($"\"food_sources\":\"{E(esc, foodSources)}\"");

        parts.Add("\"can_do\":" + AIReportWorld.CanDoObject4Zone(input.World, input.Vitals != null && input.Vitals.CanRecoverGrave, esc));
        parts.Add(AIReportWorld.PlacesFields(input.World, team, input.Slim, esc, omitEmptyMore: true));

        if (input.World?.Memory != null)
            parts.Add($"\"memory\":\"{E(esc, AIReportWorld.MemoryText(input.World.Memory))}\"");

        parts.Add("\"host\":" + AIReportWorld.HostObject4Zone(input.World, esc));

        if (input.World?.VisiblePlayers != null && input.World.VisiblePlayers.Count > 0)
            parts.Add(TrimTrailingComma(AIReportWorld.VisiblePlayersField(input.World, team, esc)));

        return "{" + string.Join(",", parts) + "}";
    }

    private static string RenderRecent(
        FourZoneInput input,
        Func<string, string> esc,
        long nowUnix,
        float nowT,
        long lastAnsweredSeq,
        IReadOnlyList<string> recentChat,
        IReadOnlyList<string> recentFights,
        IReadOnlyList<string> recentDowns,
        IReadOnlyList<long> timelineEndSeqs,
        IReadOnlyList<long> suppressedEndSeqs,
        out List<ExpRecentFact> filteredExpFacts,
        out AIGoalCount.EndedRow recentFirstEnded)
    {
        recentFirstEnded = null;
        var parts = new List<string>(8);

        if (recentChat != null && recentChat.Count > 0)
            parts.Add("\"chat\":[" + string.Join(",", recentChat) + "]");
        if (input.Chat != null && input.Chat.More > 0)
            parts.Add($"\"chat_more\":{input.Chat.More}");

        // recent.ended (previous interval only, excluding current timeline and suppressed EndSeqs).
        var g = input.Goal;
        if (g?.Ended != null && g.Ended.Count > 0)
        {
            var prevEnded = new List<AIGoalCount.EndedRow>(g.Ended.Count);
            for (int i = 0; i < g.Ended.Count; i++)
            {
                var row = g.Ended[i];
                if (row == null) continue;
                if (row.TimelineSeq > lastAnsweredSeq) continue;
                if (FourZoneExposure.ContainsLong(timelineEndSeqs, row.EndSeq)) continue;
                if (FourZoneExposure.ContainsLong(suppressedEndSeqs, row.EndSeq)) continue;
                prevEnded.Add(row);
            }
            if (prevEnded.Count > 0)
            {
                var kept = AIGoalCount.Recent(prevEnded, nowT);
                if (kept.Count > 0)
                {
                    recentFirstEnded = kept[0];
                    var endedParts = new List<string>(kept.Count);
                    for (int i = 0; i < kept.Count; i++)
                    {
                        var e = kept[i];
                        int hn = LookupHaveNow(g.HaveNow, GoalFacts.HaveKey(e.Do, e.Item));
                        endedParts.Add(RenderRecentEndedRowJson(e, hn, nowUnix, esc));
                    }
                    parts.Add("\"ended\":[" + string.Join(",", endedParts) + "]");
                }
            }
        }

        // recent.experience (without now/running; recent filtered to previous interval & excluded EndSeqs).
        var excludedEndSeqs = new List<long>((timelineEndSeqs?.Count ?? 0) + (suppressedEndSeqs?.Count ?? 0));
        if (timelineEndSeqs != null)
            for (int i = 0; i < timelineEndSeqs.Count; i++) excludedEndSeqs.Add(timelineEndSeqs[i]);
        if (suppressedEndSeqs != null)
            for (int i = 0; i < suppressedEndSeqs.Count; i++) excludedEndSeqs.Add(suppressedEndSeqs[i]);

        string expJson = ExpReport.RenderFourZoneJson(input.World?.Experience, lastAnsweredSeq, excludedEndSeqs, out filteredExpFacts);
        if (filteredExpFacts == null) filteredExpFacts = new List<ExpRecentFact>();
        if (!string.IsNullOrEmpty(expJson))
            parts.Add("\"experience\":" + expJson);

        if (recentFights != null && recentFights.Count > 0)
            parts.Add("\"fights\":[" + string.Join(",", recentFights) + "]");
        if (input.Vitals != null && input.Vitals.FightsMore > 0)
            parts.Add($"\"fights_more\":{input.Vitals.FightsMore}");

        if (recentDowns != null && recentDowns.Count > 0)
            parts.Add("\"downs\":[" + string.Join(",", recentDowns) + "]");
        if (input.Vitals != null && input.Vitals.DownsMore > 0)
            parts.Add($"\"downs_more\":{input.Vitals.DownsMore}");

        return "{" + string.Join(",", parts) + "}";
    }

    private static StepResult MergeStepCandidate(StepResult cur, StepResult next)
    {
        if (cur == null) return next;
        if (next == null) return cur;
        bool preferNext = (!cur.PlanHeldApplied && next.PlanHeldApplied)
            || next.Nth > cur.Nth
            || (string.IsNullOrEmpty(cur.Change) && !string.IsNullOrEmpty(next.Change))
            || (cur.Handling == StepHandling.None && next.Handling != StepHandling.None)
            || (cur.AcceptedBy == 0 && next.AcceptedBy > 0)
            || next.AcceptedByTimelineSeq > cur.AcceptedByTimelineSeq
            || ((cur.FailRefIds == null || cur.FailRefIds.Length == 0) && next.FailRefIds != null && next.FailRefIds.Length > 0)
            || (string.IsNullOrEmpty(cur.What) && !string.IsNullOrEmpty(next.What))
            || (cur.CauseSeq == 0 && next.CauseSeq > 0);
        var primary = preferNext ? next : cur;
        var secondary = preferNext ? cur : next;
        bool needFailRefs = (primary.FailRefIds == null || primary.FailRefIds.Length == 0) && secondary.FailRefIds != null && secondary.FailRefIds.Length > 0;
        bool needWhat = string.IsNullOrEmpty(primary.What) && !string.IsNullOrEmpty(secondary.What);
        bool needCause = primary.CauseSeq == 0 && secondary.CauseSeq > 0;
        bool needHeld = !primary.PlanHeldApplied && secondary.PlanHeldApplied;
        bool needNth = secondary.Nth > primary.Nth;
        bool needChange = string.IsNullOrEmpty(primary.Change) && !string.IsNullOrEmpty(secondary.Change);
        bool needHandling = primary.Handling == StepHandling.None && secondary.Handling != StepHandling.None;
        bool needAccepted = primary.AcceptedBy == 0 && secondary.AcceptedBy > 0;
        if (!needFailRefs && !needWhat && !needCause && !needHeld && !needNth && !needChange && !needHandling && !needAccepted)
            return primary;
        return StepResult.MergeCopy(primary, secondary);
    }

    private static bool IsSameStepResult(StepResult a, StepResult b)
    {
        if (a == null || b == null) return false;
        if (ReferenceEquals(a, b)) return true;
        if (a.EndSeq > 0 && b.EndSeq > 0) return a.EndSeq == b.EndSeq;
        return a.TimelineSeq > 0 && a.TimelineSeq == b.TimelineSeq && a.Shown == b.Shown && a.Outcome == b.Outcome;
    }

    private static bool IsDuplicatePartialRejectEvent(EventRecord ev)
    {
        if (ev.Kind == EventKind.PlanState)
            return ev.SubKind == (int)PlanEventKind.Cut || ev.SubKind == (int)PlanEventKind.LimitRejected;
        if (ev.Kind == EventKind.PolicyChanged)
            return ev.SubKind == (int)PolicyEventKind.ExtraAllInvalid
                || ev.SubKind == (int)PolicyEventKind.ExtraDropped
                || ev.SubKind == (int)PolicyEventKind.AvoidAllInvalid
                || ev.SubKind == (int)PolicyEventKind.AvoidDropped
                || ev.SubKind == (int)PolicyEventKind.BaseGateRefused;
        if (ev.Kind == EventKind.CraftSmeltEvent)
            return ev.SubKind == (int)CraftSmeltEventKind.StationIntentTaken;
        return false;
    }

    private static string RenderCleanEventText(EventRecord ev)
    {
        if (ev.Kind == EventKind.PlanState && ev.SubKind == (int)PlanEventKind.Cut)
            return $"계획을 {ev.Subject?.Count ?? 0}단계까지만 받음";
        return AIReportEvents.RenderEvent(ev, 0, 0);
    }

    private static string StepNameOf(StepResult r)
        => !string.IsNullOrEmpty(r.Shown) ? r.Shown : (r.Step ?? "");

    private static string GoalLabelOf(StepResult r)
    {
        if (r.Ended != null && !string.IsNullOrEmpty(r.Ended.Do))
            return string.IsNullOrEmpty(r.Ended.Item) ? r.Ended.Do : r.Ended.Do + " " + r.Ended.Item;
        return r.GoalDo ?? "";
    }

    private static string StripBasisPrefix(string basis)
    {
        if (string.IsNullOrEmpty(basis)) return "";
        const string prefix = "근거: ";
        if (basis.StartsWith(prefix, StringComparison.Ordinal))
            return basis.Substring(prefix.Length);
        return basis;
    }

    private static AIGoalCount.EndedRow FindEndedRowByEndSeq(IReadOnlyList<AIGoalCount.EndedRow> ended, long endSeq)
    {
        if (ended == null || endSeq <= 0) return null;
        for (int i = ended.Count - 1; i >= 0; i--)
        {
            var row = ended[i];
            if (row != null && row.EndSeq == endSeq) return row;
        }
        return null;
    }

    private static int LookupHaveNow(IReadOnlyDictionary<string, int> dict, string key)
    {
        if (dict == null || string.IsNullOrEmpty(key)) return 0;
        foreach (var kv in dict)
            if (string.Equals(kv.Key, key, StringComparison.Ordinal)) return kv.Value;
        return 0;
    }

    private static (int fights, int downs) LookupFightTally(Dictionary<string, (int Fights, int Downs)> dict, string key)
    {
        if (dict == null || string.IsNullOrEmpty(key)) return (0, 0);
        foreach (var kv in dict)
            if (string.Equals(kv.Key, key, StringComparison.Ordinal)) return (kv.Value.Fights, kv.Value.Downs);
        return (0, 0);
    }

    private static string RenderEndedCountsJson(AIGoalCount.EndedRow e, int haveNow, Func<string, string> esc)
    {
        var sb = new StringBuilder();
        sb.Append("{\"do\":\"").Append(E(esc, e.Do)).Append('"')
          .Append(",\"item\":\"").Append(E(esc, e.Item)).Append('"')
          .Append(",\"count\":").Append(e.Count)
          .Append(",\"count_is\":\"").Append(E(esc, e.CountIs)).Append('"')
          .Append(",\"got\":").Append(e.Got < 0 ? "null" : $"{e.Got}")
          .Append(",\"have_then\":").Append(e.HaveThen < 0 ? "null" : $"{e.HaveThen}")
          .Append(",\"have_now\":").Append(haveNow);
        if (e.MoreStop != null)
        {
            sb.Append(",\"over\":").Append(e.Over < 0 ? "null" : $"{e.Over}")
              .Append(",\"more_stop\":\"").Append(E(esc, e.MoreStop)).Append('"');
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string RenderRecentEndedRowJson(AIGoalCount.EndedRow e, int haveNow, long nowUnix, Func<string, string> esc)
    {
        var sb = new StringBuilder();
        sb.Append("{\"do\":\"").Append(E(esc, e.Do)).Append('"')
          .Append(",\"item\":\"").Append(E(esc, e.Item)).Append('"')
          .Append(",\"count\":").Append(e.Count)
          .Append(",\"count_is\":\"").Append(E(esc, e.CountIs)).Append('"')
          .Append(",\"end\":\"").Append(E(esc, e.End)).Append('"')
          .Append(",\"by\":").Append(e.By == null ? "null" : "\"" + E(esc, e.By) + "\"")
          .Append(",\"got\":").Append(e.Got < 0 ? "null" : $"{e.Got}")
          .Append(",\"have_then\":").Append(e.HaveThen < 0 ? "null" : $"{e.HaveThen}")
          .Append(",\"have_now\":").Append(haveNow)
          .Append(",\"ago_s\":").Append(AgoS(e.Unix, nowUnix))
          .Append(",\"orders\":[");
        if (e.Orders != null)
        {
            for (int i = 0; i < e.Orders.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(e.Orders[i]);
            }
        }
        sb.Append(']');
        if (e.MoreStop != null)
        {
            sb.Append(",\"over\":").Append(e.Over < 0 ? "null" : $"{e.Over}")
              .Append(",\"more_stop\":\"").Append(E(esc, e.MoreStop)).Append('"');
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string EffectJson(string kind, string target, string state, string detail, Func<string, string> esc)
    {
        var sb = new StringBuilder();
        sb.Append("{\"kind\":\"").Append(E(esc, kind)).Append('"');
        if (!string.IsNullOrEmpty(target)) sb.Append(",\"target\":\"").Append(E(esc, target)).Append('"');
        if (!string.IsNullOrEmpty(state)) sb.Append(",\"state\":\"").Append(E(esc, state)).Append('"');
        if (!string.IsNullOrEmpty(detail)) sb.Append(",\"detail\":\"").Append(E(esc, detail)).Append('"');
        sb.Append('}');
        return sb.ToString();
    }

    private static string SimpleTimedText(string kind, int agoS, string text, Func<string, string> esc)
        => $"{{\"kind\":\"{E(esc, kind)}\",\"ago_s\":{agoS},\"text\":\"{E(esc, text)}\"}}";

    private static string SimpleOptionalTimedText(string kind, long eventUnix, long nowUnix, string text, Func<string, string> esc)
        => eventUnix > 0 && nowUnix > 0
            ? SimpleTimedText(kind, AgoS(eventUnix, nowUnix), text, esc)
            : $"{{\"kind\":\"{E(esc, kind)}\",\"text\":\"{E(esc, text)}\"}}";

    private static string ChatToText(ChatLineSnapshot l, Func<string, string> nameOf)
    {
        if (l.ToAll) return "모두";
        if (l.ToIds == null || l.ToIds.Count == 0) return "";
        if (l.ToIds.Count == 1)
            return (nameOf != null ? nameOf(l.ToIds[0]) : l.ToIds[0]) ?? "";
        var sb = new StringBuilder(l.ToIds.Count * 12);
        for (int i = 0; i < l.ToIds.Count; i++)
        {
            if (i > 0) sb.Append(',');
            string nm = nameOf != null ? nameOf(l.ToIds[i]) : l.ToIds[i];
            if (nm != null) sb.Append(nm);
        }
        return sb.ToString();
    }

    private static void FindBundleTiming(FindAlertBundle bundle, out long seq, out long unix)
    {
        seq = 0;
        unix = 0;
        if (bundle == null) return;
        if (bundle.IsGroup)
        {
            for (int i = 0; i < bundle.Parts.Count; i++)
            {
                FindBundleTiming(bundle.Parts[i], out long ps, out long pu);
                if (ps > seq) seq = ps;
                if (pu > unix) unix = pu;
            }
            return;
        }
        if (bundle.Items == null) return;
        for (int i = 0; i < bundle.Items.Count; i++)
        {
            var it = bundle.Items[i];
            if (it == null) continue;
            if (it.TimelineSeq > seq) seq = it.TimelineSeq;
            if (it.Unix > unix) unix = it.Unix;
        }
    }

    private static int AgoS(long eventUnix, long nowUnix)
        => eventUnix > 0 && nowUnix > 0 ? (int)Math.Min(int.MaxValue, Math.Max(0L, nowUnix - eventUnix)) : 0;

    private static string TrimTrailingComma(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s[s.Length - 1] == ',' ? s.Substring(0, s.Length - 1) : s;
    }

    private static string E(Func<string, string> esc, string s)
        => esc == null ? (s ?? "") : esc(s ?? "");
}
