// AIMemRules.Exit — the class of an exit result the memory writer keeps (기억 SQLite B3 W8, 2026-11-23; design
// work/2026-11/2026-11-16-기억조회이전/design-v3.md 2.1 W8, D10, J1), read from the result's kind (ExitOutcome, Core/AIWalkEnd.cs).
// A part of its own: the writer files (Tools/core-tests/monocheck/memdb.rsp) never need it — the class is decided where the hook
// is (AIMemSql.ExitResult) and handed to the feed as a value.
// - dead_end: a dead end (taken first: it is one of the blocked kinds too)
// - blocked: the rest of the blocked kinds (ExitOutcomes.Blocked: the loop included, as the bridge's BLOCKED_RE after the small
//   fix), and the two old words an old world's travel-memory may still hold (OldBlocked: still blocked, as the bridge reads them)
// - passed: the run went on into a space ("공간 N로 이어짐")
// - stopped: anything else (a fork, dark, lost, the map changed — Relost —, an exit left, words not known)
// The bridge reads blocked / dead with its own BLOCKED_RE / DEAD_RE (memquery.mjs) on the words; the table
// Tools/core-tests/fixtures/exit-class-table.json holds both sides to one answer (core-tests MDB-P5 and WE6, exitclass.test.mjs).
// Unity-free (Tools/core-tests).
internal static partial class AIMemRules
{
    internal static readonly string[] OldBlocked = { "고른 출구가 막힘", "고른 쪽 끝이 막힘" };

    internal static string ExitClass(ExitOutcome kind)
    {
        if (kind == ExitOutcome.DeadEnd) return "dead_end";
        if (ExitOutcomes.Blocked(kind) || kind == ExitOutcome.OldBlocked) return "blocked";
        return kind == ExitOutcome.Passed ? "passed" : "stopped";
    }
}
