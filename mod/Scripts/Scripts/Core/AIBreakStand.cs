// 버섯 부수기 무진척 (실플레이 2026-11-22, work/2026-11/2026-11-22-버섯-부수기-오류): where BreakSkill stands to swing,
// when it gives a stand up, and how it reports a target that went away. Unity-free (core-tests BRS).
//
// The game's melee hit (PlayerController.TryDealDamageToAnyEntity → DoHitCollisionCheck / FigureOutWhichObjectToDamage):
// only bodies inside the hand's hit box are candidates, and that box is laid along the player's four-way facing
// (EquipmentSlot.GetCenterOfHitCollider / GetSizeOfHitCollider: centre = facing × reach / 2, the size across the facing
// is the weapon's base size; Direction.Id is right / left / forward / back). The aim (wasAiming, clamped to 0.95 tiles)
// only picks the nearest body among those already in the box. Standing on a diagonal cell of the target (offset about
// one tile on both axes, d ≈ 1.34–1.38, inside the old 1.4 reach) puts the target about one tile beside the facing axis,
// outside the box: the live run swung a WoodSword 22–31 s from such cells at four mushrooms (ChatGPT (10,1) and (28,8),
// Claude (10,1) and (6,8)) with health 10→10, while the same sword broke five mushrooms from a side cell (offset across
// the facing ≤ 0.21) in 0.5–3.6 s. The weapon's own box sizes are prefab data and are not read here: the rule below is
// what the body sees — no health drop at a stand for RestandSeconds of swinging moves the swing to a side cell.
using System;
using System.Collections.Generic;

public static class AIBreakStand
{
    public const float Reach = 1.4f;              // swing when this near the target (as before)
    public const float RestandSeconds = 2f;       // swinging in reach this long with no health drop: try another stand (≈ 4 swings)
    public const int MaxRestands = 2;             // side cells tried after the first stand
    public const float FailSeconds = 5f;          // no stand left and no health drop this long: the break fails
    public const float StandArrive = 0.35f;       // a side cell is reached when the body is this near its centre

    // the target lies about one tile off both axes from the body (a diagonal cell), where a four-way hit box misses it
    public static bool Diagonal(float dx, float dy) => Math.Min(Math.Abs(dx), Math.Abs(dy)) > 0.5f;

    // the four side cells of the target tile (right, left, forward, back) a stand may be, nearest to the body first, equal
    // distances in that fixed order (검수 2 중4: deterministic); ok: the cell can be stood on; tried: cells given up (the stand
    // just left among them); later: cells the walk could not reach once — offered only after every other side cell (검수 1
    // 하9: a way that was blocked for a moment may be tried again, but never before a cell not yet tried, 검수 2 중4)
    public static readonly (int x, int y)[] SideOrder = { (1, 0), (-1, 0), (0, 1), (0, -1) };
    public static List<(int x, int y)> SideCells(int tx, int ty, float mx, float my, Func<int, int, bool> ok, ICollection<(int x, int y)> tried, ICollection<(int x, int y)> later = null)
    {
        var keyed = new List<((int x, int y) c, int late, float d2, int i)>();
        for (int i = 0; i < SideOrder.Length; i++)
        {
            var c = (tx + SideOrder[i].x, ty + SideOrder[i].y);
            if (tried != null && tried.Contains(c)) continue;
            if (ok != null && !ok(c.Item1, c.Item2)) continue;
            keyed.Add((c, later != null && later.Contains(c) ? 1 : 0, Dist2(c, mx, my), i));
        }
        keyed.Sort((a, b) => a.late != b.late ? a.late.CompareTo(b.late) : Math.Abs(a.d2 - b.d2) > 1e-4f ? a.d2.CompareTo(b.d2) : a.i.CompareTo(b.i));
        var res = new List<(int x, int y)>(keyed.Count);
        foreach (var k in keyed) res.Add(k.c);
        return res;
    }
    // 검수 2 중4: a side cell the walk failed to reach — once: kept for later (SideCells' later); twice: given up for this break
    public const int UnreachTries = 2;
    static float Dist2((int x, int y) c, float mx, float my) { float dx = c.x - mx, dy = c.y - my; return dx * dx + dy * dy; }

    // 사용자 결정 (2026-11-22): at the first reach, a body on a diagonal cell of the target walks to the nearest side cell
    // before its first swing (sides: AIBreakStand.SideCells, nearest first); no side cell open, or already on a side
    // cell: it swings where it is. This first move is not one of the MaxRestands (the clock only starts over: Restart).
    public static bool FirstStand(float dx, float dy, IList<(int x, int y)> sides, out (int x, int y) to)
    {
        to = default;
        if (!Diagonal(dx, dy) || sides == null || sides.Count == 0) return false;
        to = sides[0];
        return true;
    }

    public static string FirstStandText(int fromX, int fromY, int toX, int toY)
        => $"({fromX},{fromY})은 대상의 대각선 칸(정면 판정 밖)이라 첫 휘두름 전에 옆 칸 ({toX},{toY})로 옮김";
    public const string FirstStandNoneText = "대상의 대각선 칸이지만 설 수 있는 옆 칸이 없어 제자리에서 침";

    public enum Verdict { Swing, Restand, Fail }

    // The no-damage clock of one break: runs only while in reach at one stand and only from the first swing that goes
    // out there (검수 1 중2 (a): the swing counter AIMotion.SwingSeq moved after the stand was reached — not the arrival,
    // not the reach), starts over at a health drop and at a new stand; Restand while side cells may be tried, Fail when
    // none is left. Stands counts the stands where a swing went out (검수 하3: a side cell never reached is not one).
    public sealed class Clock
    {
        public int Hp0 { get; private set; }
        public int LowestHp { get; private set; }
        public bool Damaged => LowestHp < Hp0;
        public int Restands { get; private set; }
        public int Stands { get; private set; }
        float _since = -1f, _reachAt = -1f;
        int _seqAtReach = int.MinValue;
        bool _swung;
        // 검수 2 하14: no swing seen this long in reach (the swing counter not read, the hand held back) — the clock starts
        // anyway, as it did from the reach before (06815569), so the break still ends by itself
        public const float NoSwingSeconds = 3f;
        public Clock(int hp0) { Hp0 = hp0; LowestHp = hp0; }
        // seconds swung at this stand without a health drop, from its first swing (0 before it / out of reach)
        public float Stalled(float now) => _since < 0f ? 0f : now - _since;
        public Verdict Tick(bool inReach, int hp, bool standsLeft, float now, int swingSeq)
        {
            if (!inReach) { _since = -1f; _reachAt = -1f; _seqAtReach = int.MinValue; if (hp < LowestHp) LowestHp = hp; return Verdict.Swing; }
            if (_seqAtReach == int.MinValue) { _seqAtReach = swingSeq; _reachAt = now; }
            if (!_swung && (swingSeq != _seqAtReach || now - _reachAt >= NoSwingSeconds)) { _swung = true; Stands++; }
            if (hp < LowestHp) { LowestHp = hp; _since = _swung ? now : -1f; return Verdict.Swing; }
            if (!_swung) return Verdict.Swing;
            if (_since < 0f) { _since = now; return Verdict.Swing; }
            float t = now - _since;
            if (standsLeft && Restands < MaxRestands && t >= RestandSeconds) return Verdict.Restand;
            if ((!standsLeft || Restands >= MaxRestands) && t >= FailSeconds) return Verdict.Fail;
            return Verdict.Swing;
        }
        void NewStand() { _since = -1f; _reachAt = -1f; _seqAtReach = int.MinValue; _swung = false; }
        public void Moved() { Restands++; NewStand(); }
        public void Restart() { NewStand(); }   // the first move off a diagonal cell: not counted as a restand
    }

    // The target is gone (검수 1 중2 (b)): whose break it was, from what the body sees —
    //   the bag changed: mine; a new drop by the target pulled to someone else: another's (the game pulls a break's loot
    //   to the player who broke it: PickUpItemCD ForcePickUp, targetEntity); its health seen to drop: mine; a new drop by
    //   the target not pulled to another (a full bag leaves it on the ground): mine; gone within RestandSeconds of this
    //   stand's first swing (one hit takes a 10-health mushroom: no drop is seen before it goes): mine; else another's
    //   (swung longer with no drop, nothing new on the ground, bag unchanged: someone else broke it or it was taken away).
    public enum Gone { Mine, Other }
    public static Gone WhoseBreak(bool damaged, bool bagChanged, bool newDropMine, bool newDropOther, float stalledSeconds)
    {
        if (bagChanged) return Gone.Mine;
        if (newDropOther) return Gone.Other;
        if (damaged || newDropMine || stalledSeconds < RestandSeconds) return Gone.Mine;
        return Gone.Other;
    }

    // the fixed words the gather script reads in a failure (Core/AIGatherScript.cs NoteEnd1): a break that never took the
    // target's health from any stand (the object is left out, also inside groups), and a target someone else took (no
    // failure of the object: it is gone)
    public const string NoHitMark = "휘둘렀지만 체력이 줄지 않음";
    public const string GoneOtherMark = "대상 사라짐(남이 부숨)";
    public static bool IsNoHit(string reason) => reason != null && reason.Contains(NoHitMark);
    public static bool IsGoneOther(string reason) => reason != null && reason.Contains(GoneOtherMark);

    public static string GoneNotMineText(string id, int hp0, int hp, float stalledSeconds, bool pulledToOther)
        => $"{GoneOtherMark}: {id} 없어졌지만 " + (pulledToOther ? "떨어진 것이 다른 이에게 끌려감" : $"내가 {stalledSeconds:F0}초 휘두르는 동안 체력이 줄지 않았고(체력 {hp0}→{hp}) 근처에 새로 떨어진 것도 없음") + " · 가방 변화 없음 — 내가 부순 것이 아님";
    public static string GoneNotMineShape(string id, bool pulledToOther)
        => $"{GoneOtherMark}: {id} 없어졌지만 " + (pulledToOther ? "떨어진 것이 다른 이에게 끌려감" : "내가 #초 휘두르는 동안 체력이 줄지 않았고(체력 #→#) 근처에 새로 떨어진 것도 없음");

    public static string FailText(string id, int hp0, int hp, int stands, float seconds)
        => $"{id}: 선 자리 {stands}곳에서 {NoHitMark}(체력 {hp0}→{hp}, 마지막 자리에서 첫 휘두름부터 {seconds:F0}초) — 이 손·자리로는 맞지 않음";
    public static string FailShape(string id)
        => $"{id}: 선 자리 #곳에서 {NoHitMark}(체력 #→#, 마지막 자리에서 첫 휘두름부터 #초) — 이 손·자리로는 맞지 않음";

    public static string RestandText(int fromX, int fromY, int toX, int toY, float seconds, bool diagonal)
        => $"({fromX},{fromY})에서 {seconds:F1}초 휘둘러도 체력이 줄지 않아{(diagonal ? "(대상이 대각선 칸)" : "")} 옆 칸 ({toX},{toY})로 옮겨 침";
}
