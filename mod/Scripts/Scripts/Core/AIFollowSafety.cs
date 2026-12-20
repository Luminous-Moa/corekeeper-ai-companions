// Shared lethal-threat safety check for follow and give-recipient approach.
public static class FollowSafetyRules
{
    public const float ResumeHysteresisTiles = 3.5f;

    public static bool CheckTargetDanger(
        AIWayMemory way,
        float targetX, float targetY,
        float meX, float meY,
        float now,
        float radius,
        bool waiting,
        bool targetOneHitEnemy,
        out int spotId,
        out string why)
    {
        spotId = 0;
        why = "";
        if (way != null && way.HasLethalFledNear(targetX, targetY, meX, meY, now, radius, ResumeHysteresisTiles, waiting, out spotId, out why))
            return true;
        if (targetOneHitEnemy)
        {
            spotId = -1;
            why = "대상 근처에 한 방 치명 적이 있어 안전 거리 유지";
            return true;
        }
        return false;
    }
}
