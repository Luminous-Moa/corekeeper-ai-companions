// AIGiveSpot — unusedfix-8 결함 A (합본 ⑧ 실기 90018423, cause-8.md 문제 2). Unity-free (core-tests UF8).
// A give is a put-down at the giver's own feet (AIInventory DropTick); the game's auto-pickup pulls a floor item to a player within
// that player's pickup reach (AutoPickUpItemCD.pickupDistance, base 1.4 tiles). Live, the giver stood within a tile of the recipient
// and ~1.1 tiles of another AI waiting beside the furnace; that AI took the bars ('지정 수령자 이외의 플레이어가 가져감'), the give
// row was left out and the step ended '건네기 줄 없음' (goal_stalled).
//   Spot        another player (not the giver, not the recipient) within its reach + Margin of the giver → a stand point around the
//               recipient (two rings inside the give's 1-tile approach) that no such player reaches, whose way from the giver is clear
//               (ok: the game side's straight-line walk check — tiles walkable, no object, no shut door) and not a spot that failed
//               before (avoid); the nearest to the giver (Move); none → Crowded; nobody near → Here
//   Stepper     the step aside over time (code-review-8 중-1 · 중-2): put down as soon as nobody else reaches the feet (the arrival is
//               that, not a distance to the point); MoveSeconds at most, then the put-down as before with its fact once and the
//               point it was going to kept as failed (the retry picks another); the seconds it spent (Spent) are not the approach's
//   Memo        a member's failed spots (a timed-out point, a put-down another player took from) for MemoSeconds — a retry avoids them
//   OtherTaken  the give skill's failure words for it (the ① rules read them: the give again, OtherTakenRetries more at most)
using System;
using System.Collections.Generic;

public static class AIGiveSpot
{
    public const string OtherTakenWords = "내려놓은 물건을 지정 수령자 이외의 플레이어가 가져감";
    public static bool OtherTaken(string reason) => reason != null && reason.Contains(OtherTakenWords);
    public const string RecipientStaleWords = "선택한 수령자가 현재 보이지 않거나 달라짐";

    public const float Margin = 0.3f;        // past another player's pickup reach by this much (the floor item lands near the feet, not on them)
    public static readonly float[] Rings = { 0.5f, 0.85f };   // stand points this far from the recipient (within the give's 1-tile approach and the recipient's reach)
    public const int RingPoints = 16;        // stand points tried per ring
    public const float Arrive = 0.2f;        // at the stand point and still reached: that point is given up (another is picked)
    public const float MoveSeconds = 3f;     // the step aside (or the wait while crowded) at most this long, then the put-down as before
    public const float AvoidRadius = 0.45f;  // a failed spot rules out the stand points this near it
    public const float MemoSeconds = 60f;    // a failed spot is remembered this long

    public struct Other { public string Name; public float X, Y, Reach; }
    public enum Act { Here, Move, Crowded }
    public struct Verdict { public Act Act; public float X, Y; public string Who; public float WhoDist; }

    static float Dist(float ax, float ay, float bx, float by) { float dx = ax - bx, dy = ay - by; return (float)Math.Sqrt(dx * dx + dy * dy); }
    // the first other player whose reach (+ Margin) covers (x, y); -1 none
    static int Reaches(float x, float y, IList<Other> others)
    {
        if (others == null) return -1;
        for (int i = 0; i < others.Count; i++) if (Dist(x, y, others[i].X, others[i].Y) <= others[i].Reach + Margin) return i;
        return -1;
    }
    static bool Avoided(float x, float y, IList<(float X, float Y)> avoid)
    {
        if (avoid == null) return false;
        foreach (var a in avoid) if (Dist(x, y, a.X, a.Y) <= AvoidRadius) return true;
        return false;
    }
    public static bool Safe(float x, float y, IList<Other> others) => Reaches(x, y, others) < 0;

    // (sx, sy) the giver, (rx, ry) the recipient, others: every other player in the world but these two (their own reach);
    // ok(x, y): the giver can walk straight to (x, y) (null: any); avoid: spots that failed before
    public static Verdict Spot(float sx, float sy, float rx, float ry, IList<Other> others, Func<float, float, bool> ok = null, IList<(float X, float Y)> avoid = null)
    {
        int near = Reaches(sx, sy, others);
        if (near < 0) return new Verdict { Act = Act.Here, X = sx, Y = sy, Who = "" };
        var v = new Verdict { Act = Act.Crowded, X = sx, Y = sy, Who = others[near].Name ?? "", WhoDist = Dist(sx, sy, others[near].X, others[near].Y) };
        float best = float.MaxValue;
        foreach (float ring in Rings)
            for (int k = 0; k < RingPoints; k++)
            {
                double a = 2 * Math.PI * k / RingPoints;
                float x = rx + ring * (float)Math.Cos(a), y = ry + ring * (float)Math.Sin(a);
                if (Reaches(x, y, others) >= 0 || Avoided(x, y, avoid)) continue;
                float d = Dist(sx, sy, x, y);
                if (d >= best || ok != null && !ok(x, y)) continue;
                best = d; v.Act = Act.Move; v.X = x; v.Y = y;
            }
        return v;
    }

    public static string NearWords(Verdict v) => $"{(string.IsNullOrEmpty(v.Who) ? "다른 플레이어" : v.Who)}({v.WhoDist:F1}칸)";

    // a member's failed spots
    public sealed class Memo
    {
        readonly List<(float X, float Y, float At)> _l = new List<(float, float, float)>();
        public void Fail(float x, float y, float now) { _l.Add((x, y, now)); }
        public List<(float X, float Y)> Avoid(float now)
        {
            _l.RemoveAll(e => now - e.At > MemoSeconds);
            var r = new List<(float X, float Y)>(); foreach (var e in _l) r.Add((e.X, e.Y)); return r;
        }
    }

    public enum Do { Drop, Walk, Wait }
    public struct Step { public Do Do; public float DirX, DirY; public string Fact; public bool TimedOut; }

    // one give skill's step aside (a new give: a new Stepper)
    public sealed class Stepper
    {
        public float Since = -1f;          // when another player was first seen in reach of the feet (-1: not yet)
        public bool HasTarget; public float TX, TY;
        readonly List<(float X, float Y)> _gaveUp = new List<(float, float)>();
        // the seconds this give spent stepping aside / waiting so far (not counted in the 20 s approach limit, code-review-8 하-1)
        // at most MoveSeconds (code-review-8 재검수 신-중-1): after the step aside, or once the recipient walked off and the approach runs again, the limit counts on
        public float Spent(float now) => Since >= 0f ? Math.Min(MoveSeconds, Math.Max(0f, now - Since)) : 0f;

        public Step Tick(float now, float sx, float sy, float rx, float ry, IList<Other> others, Func<float, float, bool> ok, IList<(float X, float Y)> avoid, Memo memo)
        {
            if (Safe(sx, sy, others))
                return new Step { Do = Do.Drop, Fact = Since >= 0f ? $"비켜 선 자리 ({sx:F1},{sy:F1})에서 내려놓음 — 수령자 말고 줍는 거리 안의 플레이어 없음({now - Since:F1}초)" : null };
            string first = null;
            if (Since < 0f) Since = now;
            if (now - Since > MoveSeconds)
            {
                if (HasTarget) memo?.Fail(TX, TY, now);
                var near = Spot(sx, sy, rx, ry, others);
                return new Step { Do = Do.Drop, TimedOut = true, Fact = $"{MoveSeconds:F0}초 안에 비켜 서지 못해 그대로 내려놓음 — 곁에 {NearWords(near)}{(HasTarget ? $", 가려던 자리 ({TX:F1},{TY:F1})" : ", 비켜 설 자리 없음")}" };
            }
            // the target reached and still in reach (should not be): given up, another picked
            if (HasTarget && Dist(sx, sy, TX, TY) <= Arrive) { _gaveUp.Add((TX, TY)); HasTarget = false; }
            // keep the target while it is still out of every reach and its way still clear; else pick again
            if (HasTarget && (!Safe(TX, TY, others) || ok != null && !ok(TX, TY))) HasTarget = false;
            if (!HasTarget)
            {
                var all = new List<(float X, float Y)>(_gaveUp); if (avoid != null) all.AddRange(avoid);
                var v = Spot(sx, sy, rx, ry, others, ok, all);
                if (v.Act == Act.Move) { HasTarget = true; TX = v.X; TY = v.Y; }
                if (now == Since) first = $"내려놓을 자리 ({sx:F1},{sy:F1})가 {NearWords(v)}의 줍는 거리 안 — {(v.Act == Act.Move ? $"수령자 곁 ({v.X:F1},{v.Y:F1})로 비켜 섬" : "비켜 설 자리가 없어 잠시 기다림")}(최대 {MoveSeconds:F0}초, 그 뒤 그대로 내려놓음)";
            }
            if (!HasTarget) return new Step { Do = Do.Wait, Fact = first };
            float dx = TX - sx, dy = TY - sy, len = (float)Math.Sqrt(dx * dx + dy * dy);
            return new Step { Do = Do.Walk, DirX = dx / len, DirY = dy / len, Fact = first };
        }
    }
}
