using System.Collections.Generic;

// Experience values written alongside ExpRecorder's files.
public interface IExpSink
{
    void Session(string sess, long utc, double play);
    void Begin(string kind);
    void End();
    void ExpEvent(long id, string sess, long t, double play, string kind, string run, IList<string> ents, string src, string dJson);
    void GoalRun(string phase, string run, string key, string goalKind, string item, string to, string source, string sourceRaw, int count,
        string outcome = null, string cls = null, string cause = null, int got = -1, int took = -1, int moved = -1, string summaryJson = null);
    void LoadClose(long id, string sess, long t, double play, string run, IList<string> ents, string dJson, string key, string goalKind, string item, string to,
        string source, string sourceRaw, int count, string outcome, string cls, string cause, int got, int took, int moved, string summaryJson);
    // 기억 SQLite B1 (ExpRecorder.ReplayLoadStart, after LoadClose): the session_start line Load wrote before the attach —
    // its id, session, time and play; d only {"play":…} (design v1 4.1, D3)
    void LoadStart(long id, string sess, long t, double play, string dJson);
}
