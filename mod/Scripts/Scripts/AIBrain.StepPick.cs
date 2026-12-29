using System;
using Unity.Entities;

public static partial class AIBrain
{
    private static readonly (string Area, string WatchError, string Retry) GatherPickWords =
        ("", "gather script: no-progress note failed", "스크립트 선택 버림(");
    private static readonly (string Area, string WatchError, string Retry) MovePickWords =
        (" area=move", "move rules: no-progress note failed", "이동탐험 스크립트 선택 버림(");
    private static readonly (string Area, string WatchError, string Retry) CraftPickWords =
        (" area=craft", "① rules: no-progress note failed", "① 실행기 선택 버림(");

    private class StepPickRun<TState> where TState : StepScriptState
    {
        public int Id, Rev;
        public TState St;
        private readonly (string Area, string WatchError, string Retry) words;

        public StepPickRun((string Area, string WatchError, string Retry) words) { this.words = words; }

        public bool Recheck(World server, Entity player, float now, AICandidate c, StepRow row)
        {
            try { NpWatch.Note(now, AIBody.Pos(server, player).x, AIBody.Pos(server, player).z, c.kind, c.key, NpFacts(server, player)); }
            catch (Exception e) { AIPlayerSpikeMod.LogError(words.WatchError, e); }
            AIExpedition.LowerAnswered(c, now);
            string stale = StaleReason(server, player, c, Rev);
            if (stale == null) return true;

            const int excludeSeconds = 5;
            if (c != null && c.kind == "eat") St.RollbackUnappliedEat(c.key);
            if (St is MoveScriptState ms) ms.RollbackUnappliedExitPick(row?.ExKey);
            if (c != null && c.kind == "eat" && stale.Contains("재사용 대기 중"))
                St.ClearCommit();
            else
                St.Leave(row?.ExKey ?? "", excludeSeconds, "고른 뒤 다시 보니 못 함: " + stale, now);
            AIPlayerSpikeMod.Log($"DECISION #{Id} SCRIPT DISCARD: {stale} (left out {excludeSeconds}s){words.Area}");
            _needCall = true; _needReason = words.Retry + stale + ")";
            return false;
        }

        public string ResultLine(AICandidate c, string rule) =>
            $"DECISION #{Id} SCRIPT RESULT rule={rule} ({Trim(Summary(c), 80)}){words.Area}";
    }

    private class WalkingPickRun<TState> : StepPickRun<TState> where TState : MoveScriptState
    {
        public float IdleSince = -1f;
        public WalkingPickRun((string Area, string WatchError, string Retry) words) : base(words) { }

        public void ApplyPick(World server, Entity player, float now, AICandidate c, StepRow row, string rule)
        {
            if (!Recheck(server, player, now, c, row)) return;
            IdleSince = -1f;
            string head = ResultLine(c, rule);
            if (c.kind == "travel_turn")
            {
                AIPlayerSpikeMod.Log($"{head} TURN");
                Apply(server, player, now, c);
                St.ConfirmExitPickApplied(row?.ExKey);
                return;
            }
            var outcome = ApplyOrHold(server, player, now, c, head);
            if (outcome == AnswerOutcome.ApplyNow || outcome == AnswerOutcome.Continue)
                St.ConfirmExitPickApplied(row?.ExKey);
            else if (outcome != AnswerOutcome.Hold)
                St.RollbackUnappliedExitPick(row?.ExKey);
        }
    }
}
