using System.Threading;

// Process-wide monotonic sequence shared by chat and per-member timeline sources.
public static class AITimelineSeq
{
    private static long _seq;

    public static long Next() => Interlocked.Increment(ref _seq);

    public static long Current() => Volatile.Read(ref _seq);
}
