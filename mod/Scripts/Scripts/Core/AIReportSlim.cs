// AIReportSlim (Core) — 보고 줄이기 M1 (work/2026-11/2026-11-15-기억앞단-전호출/design.md 4절, 지시
// work/2026-11/2026-11-16-보고줄이기-M1B3/brief.md). Behind AITestSwitches.ReportSlim (기본 켬 2026-11-17; AIPlayers/reportslim.off turns it off, SwitchOn):
// the upper LLM's report keeps the state now and a short recent part of each piling record; the rest is one count line
// "(… N개 더 있음 — 기억 검색으로)" (the memory graph and the front bring the older records). Off: nothing here runs and
// every report field is the bytes it was (the off path of each caller is its old code).
// The rules of the design's table 4-1 (the JS emulation of the measure tools, measure/tools/lib/slim.mjs, uses the same
// caps and count-line words):
//   places            ore: the nearest SlimOreNear of each kind + a count line per kind; water: the nearest SlimWaterNear + a
//                     count line (AIPlaces.Pick slim); fixed lines, chests, stations, pots: all
//   experience.recent the last ExpSlim.RecentLast + those ended within RecentPlaySec play seconds + the last RecentKeyLast of the
//                     goal now / the last goal (ExpReport.Build slim)
//   experience.by_goal PickKeys 1–4 (the goal now, standing blocks, worth a retry, blocked or downs in 3 play hours) + the
//                     keys of the plan's steps and the extra items, ExpSlim.ByGoalCap at most; 5–6 counted only
//   chat              every new line + the last AIChatLog.SlimLast + host lines to me within SlimHostSec + the open host orders' lines
//                     (AIChatLog.ReportJson slim)
//   expedition_observation the field observation's nearest FieldNear + the goal / plan / extra items' targets (ItemNear each) + the last
//                     item; the work log's current step + its last WorkLast earlier steps (Expedition)
//   recent_fights     the last AIFightLog.SlimLast + those ended within SlimSec (AIFightLog.ReportJson slim)
//   recent_downs      the last DownsLast + those within DownsSec wall seconds + the latest down's place (Downs)
// 검수 K1: the lists kept oldest first (chat, recent_fights, recent_downs) carry no count line — the report says how many went
// beside them (chat_more, recent_fights_more, recent_downs_more, only when some went), so their last element is the latest
// record for every reader (select-retrieve downsNear, the memory front).
// The 4-zone report signals slim trimming via wake.slim when ReportSlim is enabled.
using System;
using System.Collections.Generic;

public static class AIReportSlim
{
    // the switch (AITestSwitches.Refresh): reportslim.off wins, then reportslim.on, else the default (ReportSlimDefaultOn, on)
    public static bool SwitchOn(bool defaultOn, bool onFile, bool offFile) => !offFile && (onFile || defaultOn);
    // the caps of the other parts live beside their code (tools compile those files without this one): AIPlaces.SlimOreNear /
    // SlimWaterNear, ExpSlim.RecentLast / RecentPlaySec / RecentKeyLast / ByGoalCap, AIChatLog.SlimLast / SlimHostSec,
    // AIFightLog.SlimLast / SlimSec
    public const int DownsLast = 3;
    public const double DownsSec = 1800;
    // 검수 K2: the bridge's repeated-down fact (select-retrieve.mjs downsNear: DOWN_RADIUS, DOWN_RECENT_H) counts the downs
    // within these tiles of the latest down and these hours before it; the slim list keeps them all, so the count stays.
    // select-review checks the two values against select-retrieve.mjs.
    public const double DownsNearRadius = 6, DownsNearHours = 24;

    // the count line of a cut list ("what" names its items; ExpSlim.More is the one wording)
    public static string More(int n, string what) => ExpSlim.More(n, what);

    // indexes 0..count-1 kept: the last `last` and those `also` says yes to, in order
    public static List<int> LastAnd(int count, int last, Func<int, bool> also)
    {
        var r = new List<int>();
        for (int i = 0; i < count; i++) if (i >= count - last || also != null && also(i)) r.Add(i);
        return r;
    }

    public static List<DownEntry> Downs(IReadOnlyList<DownEntry> entries, DateTime now, out int more)
        => Downs(entries, now, ToLocalOffset(now), out more, -1);

    public static List<DownEntry> Downs(IReadOnlyList<DownEntry> entries, DateTime nowLocal, DateTimeOffset nowUtc, out int more, long preserveAfterSeq = -1)
    {
        more = 0;
        if (entries == null) return new List<DownEntry>();
        int li = -1; double lx = 0, ly = 0; DownEntry latest = null;
        for (int i = entries.Count - 1; i >= 0 && li < 0; i--)
        {
            var e = entries[i];
            if (e != null && e.HasSpot && HasTime(e)) { li = i; lx = e.X; ly = e.Z; latest = e; }
        }
        bool KeepPrev(DownEntry e)
        {
            if (!HasTime(e)) return false;
            if (WithinRecentWindow(e, nowLocal, nowUtc)) return true;
            return li >= 0 && e.HasSpot
                && Math.Sqrt((e.X - lx) * (e.X - lx) + (e.Z - ly) * (e.Z - ly)) <= DownsNearRadius
                && WithinNearHours(e, latest);
        }
        if (preserveAfterSeq < 0)
        {
            var keep = LastAnd(entries.Count, DownsLast, i => KeepPrev(entries[i]));
            var r = new List<DownEntry>(keep.Count);
            foreach (int i in keep) r.Add(entries[i]);
            more = entries.Count - keep.Count;
            return r;
        }
        var prevIndices = new List<int>();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e == null || e.TimelineSeq <= preserveAfterSeq) prevIndices.Add(i);
        }
        var keptFlags = new bool[entries.Count];
        var keptPrev = LastAnd(prevIndices.Count, DownsLast, pi => KeepPrev(entries[prevIndices[pi]]));
        for (int ki = 0; ki < keptPrev.Count; ki++) keptFlags[prevIndices[keptPrev[ki]]] = true;
        var res = new List<DownEntry>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e != null && e.TimelineSeq > preserveAfterSeq) res.Add(e);
            else if (keptFlags[i]) res.Add(e);
        }
        more = entries.Count - res.Count;
        return res;
    }

    private static bool HasExactTime(DownEntry e) => e != null && e.HasExactUnix && AIDownLog.IsValidUnixSeconds(e.Unix);

    private static bool HasTime(DownEntry e) => HasExactTime(e) || (e != null && e.HasWall);

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        if (dt.Kind == DateTimeKind.Utc) return new DateTimeOffset(dt, TimeSpan.Zero);
        try { return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Local)); }
        catch { return new DateTimeOffset(dt, TimeSpan.Zero); }
    }

    private static bool WithinRecentWindow(DownEntry e, DateTime nowLocal, DateTimeOffset nowUtc)
    {
        if (HasExactTime(e))
        {
            var atUtc = DateTimeOffset.FromUnixTimeSeconds(e.Unix);
            double delta = (nowUtc - atUtc).TotalSeconds;
            return delta <= DownsSec && delta >= -60.0;
        }
        if (e == null || !e.HasWall) return false;
        var at = e.WallTime;
        return (nowLocal - at).TotalSeconds <= DownsSec && at <= nowLocal.AddSeconds(60);
    }

    private static bool WithinNearHours(DownEntry e, DownEntry latest)
    {
        bool eExact = HasExactTime(e);
        bool latExact = HasExactTime(latest);
        if (eExact && latExact)
        {
            var atUtc = DateTimeOffset.FromUnixTimeSeconds(e.Unix);
            var latUtc = DateTimeOffset.FromUnixTimeSeconds(latest.Unix);
            return (latUtc - atUtc).TotalHours <= DownsNearHours && atUtc <= latUtc;
        }
        if ((!eExact && (e == null || !e.HasWall)) || (!latExact && (latest == null || !latest.HasWall)))
            return false;
        var at = eExact ? DateTimeOffset.FromUnixTimeSeconds(e.Unix).ToLocalTime().DateTime : e.WallTime;
        var lat = latExact ? DateTimeOffset.FromUnixTimeSeconds(latest.Unix).ToLocalTime().DateTime : latest.WallTime;
        return (lat - at).TotalHours <= DownsNearHours && at <= lat;
    }

    // The experience keys the plan's steps and the extra goals name (by_goal keeps them past the 1–4 order). steps: (do
    // word, item) of each plan step; extra: the extra goals' items (a gather and a craft key each).
    public static List<string> PinKeys(IEnumerable<(string doWord, string item)> steps, IEnumerable<string> extra)
    {
        if (steps == null) return PinKeys((IEnumerable<(string doWord, string item, string mode)>)null, extra);
        var withMode = new List<(string doWord, string item, string mode)>();
        foreach (var (d, it) in steps) withMode.Add((d, it, null));
        return PinKeys(withMode, extra);
    }

    // Experience keys for steps that also carry a mode selector (such as explore mode=dig -> explore:dig).
    public static List<string> PinKeys(IEnumerable<(string doWord, string item, string mode)> steps, IEnumerable<string> extra)
    {
        var r = new List<string>();
        void Add(string k) { if (!string.IsNullOrEmpty(k) && !r.Contains(k)) r.Add(k); }
        if (steps != null)
            foreach (var (d, it, mode) in steps)
                if (AIGoalKinds.TryWire(d ?? "", out var kind)) Add(AIGoalKinds.ExperienceKey(kind, it ?? "", !string.IsNullOrEmpty(it), mode));
        if (extra != null)
            foreach (var it in extra)
                if (!string.IsNullOrEmpty(it)) { Add(AIGoalKinds.ExperienceKey(GoalKind.Gather, it, true)); Add(AIGoalKinds.ExperienceKey(GoalKind.Craft, it, true)); }
        return r;
    }
}
