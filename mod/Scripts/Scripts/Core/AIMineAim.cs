// 허공 곡괭이질 (실플레이 2026-11-23, work/2026-11/2026-11-23-mine-aim-impl.md): Claude stood at (11.75,-36.86) on the stand
// (12,-37) of the wall (12,-38) to its south — 0.14 north of the stand's centre, inside the arrival radius 0.3 — and swung
// 17.6 s with the wall's tile health never taken: the hits went into its own ground cell. The game's hit point
// (PlayerController.CalculateTargetHitPosition :5667-5687, the same model as AIRail.SwingPoints): position + 0.6 × the
// facing, or with wasAiming and the aim less than 110° off the facing position + the aim clamped to 0.95; the cell is the
// point rounded (DealDamageToObject :5953 RoundToInt3). Without aiming, 0.1 back from the stand's centre already rounds
// to the stand; whether the swing then goes into the floor also depends on :5994 flag6 (num < closestDistance, the floor
// tile) — the three stalls of the log were all south walls, while Gemini took health off a west wall from 0.26–0.28 back
// (L2732→L2753, L2831→L2870); why only the south failed is not explained. Aiming puts the point inside the wall cell,
// where flag6 is false whatever the floor. A mining swing therefore aims along the facing (BodyInput.aim, the root /
// object breaks do the same): the point is 0.95 ahead and the target cell is hit from anywhere within StepBack of the stand's centre.
// Unity-free; MineSkill (AIMineSkill.cs) reads it.
using System;

public static class AIMineAim
{
    public const float AimReach = 0.95f;   // the game's clamp of an aimed hit (CalculateTargetHitPosition ClampMagnitude 0.95)
    public const float FaceReach = 0.6f;   // the hit without aiming (position + facing × 0.6)
    // While swinging, the body walks back toward the stand's centre once it is farther than this (pushed by an enemy / another
    // player). With the aim the hit stays on the target up to 0.45 back (0.95 − 0.45 = 0.5 rounds to the next cell); 0.35
    // keeps 0.1 of room. The arrival radius (0.3, AIWalkStep) is inside it, so an arrival never starts with a step back.
    public const float StepBack = 0.35f;
    public const float Arrive = 0.3f;

    // the cell a swing hits from (px, py) facing (fx, fy) — the server's facing taken as the one sent (a stand is a side
    // cell: the facing is one of the four axes)
    public static (int x, int y) HitCell(float px, float py, float fx, float fy, bool aim)
    {
        var c = AIRail.SwingCells(px, py, fx, fy, aim, fx, fy, fx, fy);
        return c[0];
    }

    // whether the swing input (aimed) from this position hits the target
    public static bool HitsTarget(float px, float py, int sx, int sy, int tx, int ty)
    {
        float fx = tx - sx, fy = ty - sy;
        float l = (float)Math.Sqrt(fx * fx + fy * fy);
        if (l < 1e-4f) return false;
        return HitCell(px, py, fx / l, fy / l, true) == (tx, ty);
    }

    // the body is too far from the stand's centre to swing on: walk back (the swing goes on meanwhile)
    public static bool NeedStepBack(float px, float py, int sx, int sy)
    {
        float dx = px - sx, dy = py - sy;
        return dx * dx + dy * dy > StepBack * StepBack;
    }
}
