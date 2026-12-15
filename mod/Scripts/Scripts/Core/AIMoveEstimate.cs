// Display estimates (and the one comparison below made with them). Route search costs and the detour-offer threshold stay
// in AITunnelSearch.
public static class AIMoveEstimate
{
    public const float WalkSpeed = 5.7f; // open ground, movetrace 2026-11-04 p50 5.72 tiles/s
    public const float SecondsPerHit = 0.5f;
    public static float Seconds(float tiles, int hits = 0) => tiles / WalkSpeed + hits * SecondsPerHit;

    // 검수 작은 것 11 (review-smelting.md, 2026-11-09): a dig option toward an enemy / an object / a dropped item that breaks
    // something beside an open known route (검수 F1 left it out then) stays when that open route is much longer: by these
    // estimates it takes at least twice as long as the dig way and at least 5 s more (about 28 walking tiles). Why these:
    // twice keeps a long trip whose open route is a little longer from swapping to breaking things; 5 s keeps a few tiles'
    // difference (the breaking may be someone's jar, and the hits are an estimate) from mattering. 3 tiles + one jar
    // (about 1.5 s) against an 80-tile detour (about 14 s) keeps the dig option. The retreat still takes the open route.
    public const float OpenFarFactor = 2f, OpenFarSeconds = 5f;
    public static bool OpenWayFarLonger(int openTiles, int digTiles, int digHits)
    {
        float open = Seconds(openTiles), dig = Seconds(digTiles, digHits);
        return open >= OpenFarFactor * dig && open - dig >= OpenFarSeconds;
    }
}
