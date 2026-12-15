// Report once per sequence of failed preparations. A completed preparation ends the sequence.
public static class AIBuildFallback
{
    public const int ReportAfter = 3;

    public static bool Report(int failsInRow) => failsInRow == ReportAfter;

    // the error in a few words ("NullReferenceException at AIBrain.Candidates.cs:1231" or the type only)
    public static string Short(string type, string where) => string.IsNullOrEmpty(where) ? (type ?? "") : $"{type} at {where}";

    // "AIBrain.Candidates.cs:1231": the first stack frame with a source file and line ("" when none)
    public static string FirstModFrame(string stack)
    {
        if (string.IsNullOrEmpty(stack)) return "";
        foreach (var line in stack.Split('\n'))
        {
            int at = line.LastIndexOf(".cs:", System.StringComparison.Ordinal);
            if (at < 0) continue;
            int start = line.LastIndexOfAny(new[] { '\\', '/', ' ' }, at) + 1;
            int end = at + 4; while (end < line.Length && char.IsDigit(line[end])) end++;
            return line.Substring(start, end - start);
        }
        return "";
    }

    // The event line for the upper LLM and host chat, rendered from streak count, exception type, and first mod frame.
    public static string Event(int failsInRow, string errorType, string modFrame)
        => $"선택지 준비 {failsInRow}번 연속 실패({Short(errorType, modFrame)}). 잠시 뒤 다시 준비합니다.";
}
