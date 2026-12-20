// Crossing blocks are protected across all wall kinds when tidying the bag.
using System;

public static class AIBlockCarry
{
    public const int Keep = 200;

    /// <summary>Design 4-2: the keep of one fill-block row of the bag at a tidy — the first rows take what they hold of Keep, the next the
    /// rest (left: -1 before the first). The widen keep's rule (AIBaseWiden.KeepShare).</summary>
    public static int KeepShare(int bag, ref int left)
    {
        if (bag <= 0) return 0;
        if (left < 0) left = Keep;
        int k = Math.Min(left, bag); left -= k;
        return k;
    }

    // Text of previously recorded refill events.
    public static string TakeWords(string item, int have, int n, int x, int y) => $"메우기 블록 {have}→{have + n} 채움({item} {n}개, 상자 {x},{y})";
    public static string NoneWords(int have) => $"메우기 블록 가방 {have}개, 기지 상자에 꺼낼 메우기 블록 없음(일부러 캐러 가지 않음)";
}
