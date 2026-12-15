// AIViewRect — the rule of what the AI can see (a point within the view's half size of the body's position, on each axis)
// and the tiles it sees as one rectangle. Unity-free (Unity.Mathematics only), so the rule is checked offline
// (Tools/core-tests ViewRectTests). AIVision.CanSee and AIVision.ViewRect go through here.
using Unity.Mathematics;

public readonly struct AIViewRect
{
    // inclusive tile bounds; X0 > X1 or Y0 > Y1: no tile
    public readonly int X0, Y0, X1, Y1;

    public AIViewRect(int x0, int y0, int x1, int y1) { X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; }

    public bool Empty => X0 > X1 || Y0 > Y1;
    public int Count => Empty ? 0 : (X1 - X0 + 1) * (Y1 - Y0 + 1);
    public bool Contains(int2 t) => t.x >= X0 && t.x <= X1 && t.y >= Y0 && t.y <= Y1;

    // the point is seen from at (the body's x, z) with the view's half size h
    public static bool Sees(float2 at, float2 point, float2 h)
    {
        float2 d = math.abs(point - at);
        return d.x <= h.x && d.y <= h.y;
    }

    // the tiles t with Sees(at, t, h), exactly: each axis's bounds are estimated and then set by Sees' own arithmetic
    public static AIViewRect Of(float2 at, float2 h)
    {
        if (!(h.x >= 0f && h.y >= 0f) || float.IsInfinity(h.x) || float.IsInfinity(h.y)
            || float.IsNaN(at.x) || float.IsNaN(at.y) || float.IsInfinity(at.x) || float.IsInfinity(at.y))
            return new AIViewRect(0, 0, -1, -1);
        Axis(at.x, h.x, out int x0, out int x1);
        Axis(at.y, h.y, out int y0, out int y1);
        return new AIViewRect(x0, y0, x1, y1);
    }

    // Shrunk view rectangle for candidate novelty checks (2-tile margin; returns empty if either axis < 2).
    public static AIViewRect NoveltyRect(float2 at, float2 half) => Of(at, half - new float2(2f, 2f));

    static bool SeesAxis(float a, int t, float h) => math.abs(t - a) <= h;

    static void Axis(float a, float h, out int lo, out int hi)
    {
        lo = (int)math.ceil(a - h); hi = (int)math.floor(a + h);
        while (SeesAxis(a, lo - 1, h)) lo--;
        while (lo <= hi && !SeesAxis(a, lo, h)) lo++;
        while (SeesAxis(a, hi + 1, h)) hi++;
        while (hi >= lo && !SeesAxis(a, hi, h)) hi--;
    }
}
