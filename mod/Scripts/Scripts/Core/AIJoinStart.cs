// AIJoinStart — a member that joined starts on its own. Once its join has settled (the stage Walking for SettleSeconds)
// the upper LLM's auto mode goes on and one report is sent, as "/ai goal 알아서" does but with no chat reply. Until then the
// start is owed (Mark); "/ai stop" and the join's end drop it. Unity-free: the rule is here (Tools/core-tests
// JoinStartTests), the game side is AIPlanner.JoinStart.cs.
//
// The switch: on unless AIPlayers/joinstart.off is there. With the file a joined member stands until the host speaks to
// it or turns auto on.
using System;
using System.IO;

public static class AIJoinStart
{
    public const string OffFile = "joinstart.off";
    public const float SettleSeconds = 3f;      // after the stage became Walking: the first brain and body ticks have run
    public const string Why = "join";           // TurnOn's reason: Player.log "PLANNER: auto on (join)"
    public const string Trigger = "auto_on";    // the report's trigger, the same as the command's
    public const string Event = "이번 접속을 시작함(호스트의 말이나 명령 없이 알아서 모드로 시작)";

    public static string OffPath(string aiPlayersDir) => Path.Combine(aiPlayersDir, OffFile);

    /// <summary>True (on) unless the off file is there; a look that throws reads as off.</summary>
    public static bool SwitchOn(string aiPlayersDir, Func<string, bool> exists)
    {
        try { return !exists(OffPath(aiPlayersDir)); } catch { return false; }
    }

    // The owed start of one join: set as the stage becomes Walking, cleared when it is decided, by "/ai stop" and by Reset.
    public sealed class Mark
    {
        private float _at = -1f;
        public bool Owed => _at >= 0f;
        public float At => _at;
        public void Set(float now) => _at = now < 0f ? 0f : now;
        public void Clear() => _at = -1f;
    }

    public enum Go
    {
        None,          // nothing owed
        Wait,          // owed, the join has not settled yet
        Skip,          // decided: not started (why says which)
        On,            // auto on, no report of its own (one is on the way or was sent already this join: the periodic look follows)
        OnAndReport,   // auto on and the report
    }

    /// <summary>What the owed start does now. Every answer but None and Wait decides it (the caller clears the mark).</summary>
    /// <param name="switchOn">no joinstart.off</param>
    /// <param name="auto">auto is on already (the host's command came first)</param>
    /// <param name="requestOnTheWay">a report is on the way, or the host's words wait for one (the host spoke first)</param>
    /// <param name="reportedThisJoin">a report was sent since the join began</param>
    public static Go Decide(Mark mark, float now, bool switchOn, bool auto, bool requestOnTheWay, bool reportedThisJoin, out string why)
    {
        why = "";
        if (mark == null || !mark.Owed) return Go.None;
        if (now - mark.At < SettleSeconds) return Go.Wait;
        if (!switchOn) { why = OffFile; return Go.Skip; }
        if (auto) { why = "auto is on already"; return Go.Skip; }
        if (requestOnTheWay) { why = "a report is on the way"; return Go.On; }
        if (reportedThisJoin) { why = "a report was sent already"; return Go.On; }
        return Go.OnAndReport;
    }
}
