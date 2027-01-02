using System;
using System.Collections.Generic;

public static class AIBoatRules
{
    public const int BoatId = 6580, SpeederBoatId = 6581;
    public const float DisembarkMaxSpeed = 7.5f, DisembarkMaxSpeedSq = 56.25f;
    public const int SeaWaterMaxFillWidth = 3, LaunchCost = 7, BoardOnlyCost = 4, DisembarkRecoverCost = 7, WaterStepCost = 1;
    public const float StopCoastDist = 1.5f, HighSpeedCoastDist = 2f;
    public const int MaxOwnBoatRecords = 4;

    public static bool IsSupportedBoat(int id) => id == BoatId || id == SpeederBoatId;
    public static int PickBoatItem(bool hasBoat, bool hasSpeeder) => hasSpeeder ? SpeederBoatId : hasBoat ? BoatId : 0;
    public static bool CanUseInBoat(string kind) => kind != "OffHand" && kind != "Offhand" && kind != "RecallIdol" && kind != "CastingItem" && kind != "CastingItemSlot";
    public static bool CanDisembark(float speedSq) => speedSq <= DisembarkMaxSpeedSq;
    public static (float x, float y) SteerBoat(float x, float y, float distance, float speedSq)
        => distance <= (CanDisembark(speedSq) ? StopCoastDist : HighSpeedCoastDist) ? (0f, 0f) : (x, y);

    // null marks an unobserved cell at the edge of the sea.
    public static bool IsWideWaterSpan(int x, int y, Func<int, int, bool?> water, bool sea)
    {
        int Span(int dx, int dy)
        {
            int n = 1;
            for (int sign = -1; sign <= 1; sign += 2)
                for (int i = 1; n <= SeaWaterMaxFillWidth; i++)
                {
                    bool? w = water(x + dx * sign * i, y + dy * sign * i);
                    if (!w.HasValue && sea) return SeaWaterMaxFillWidth + 1;
                    if (w != true) break;
                    n++;
                }
            return n;
        }
        return Span(1, 0) > SeaWaterMaxFillWidth && Span(0, 1) > SeaWaterMaxFillWidth;
    }

    public static bool FindConsecutiveWaterFillViolation(IReadOnlyList<(int x, int y)> path,
        Func<int, int, bool> isWaterFill, Func<int, int, bool> isLimitedWater, int maxWidth,
        out (int x, int y) fourthTile, int alreadyFilled = 0, Func<int, int, bool> alreadyBridged = null)
    {
        fourthTile = default;
        int run = alreadyFilled;
        if (path == null) return false;
        foreach (var t in path)
        {
            if (alreadyBridged?.Invoke(t.x, t.y) == true) continue;
            if (!isWaterFill(t.x, t.y) || !isLimitedWater(t.x, t.y)) { run = 0; continue; }
            if (++run > maxWidth) { fourthTile = t; return true; }
        }
        return false;
    }

    public static bool SeaBlocked(bool blocked, bool capped, bool protectedWall, bool explosive,
        bool toolShort, bool immune, bool hasBoat, bool riding)
        => blocked && !capped && !protectedWall && !explosive && !toolShort && !immune && !hasBoat && !riding;

    public enum Recovery { Break, Sort, Notify }
    public static Recovery RecoveryStepDecide(bool room, bool carriedFull, bool canTidy, bool tried)
        => room ? Recovery.Break : carriedFull && canTidy && !tried ? Recovery.Sort : Recovery.Notify;
    public static bool KeepRecovery(float now, float until, bool sameTile) => sameTile && now < until;
    public static bool DropGone(bool gained, bool visible, float missingSeconds) => gained || visible && missingSeconds >= 1f;

    public static string FormatBodyBoatLine(string ridingItem, IEnumerable<(string item, int x, int y, string reason, bool dropped)> left)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(ridingItem)) lines.Add(ridingItem + " 탑승 중");
        if (left != null)
            foreach (var r in left)
                lines.Add($"미회수 자기 {r.item}{(r.dropped ? " 드롭" : "")} tile:{r.x},{r.y} ({r.reason})");
        return string.Join("; ", lines);
    }
}
