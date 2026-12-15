// AICombatKind — 전투 전종 P2 (2026-11-22; 전투 전종 설계 개정 2, 3.2 KindProfile의 작은 시작, 3.3 J). Unity-free (core-tests CJT).
// The kind profile starts with the jump kinds only (P0 makes the rest): the jump attack's numbers from the game facts record —
// the wind-up (tell), the air time (the record's active), the start range — and the numbers of the jump body (Core/AICombatJump.cs)
// that were measured on the red slime 3008 (design-2d.md 5.2: the air seen at its start, the landing's centre distance 1.91
// not hit / 0.92 hit, the side step 8/8).
//   JumpProfile.FromFacts   the record's jump attack (normal difficulty) over the measured defaults
//   JumpKind                a kind the jump body takes: its only attack is a jump (no melee / range / charge / touch), no boss
using System;

public sealed class JumpProfile
{
    public float Tell = 0.55f;              // the wind-up before the air [자료: all seven jump slimes 0.55, Electro-Pest 0.4]
    public float Air = 0.45f;               // the air time [자료: red / orange / purple / royal 0.45, blue 1.0, lava 0.7, Electro-Pest 0.7]
    public float Range = 1.7321f;           // the start range (√3) [자료]
    public float ClearTiles = 2.0f;         // the landing's centre to mine at the landing: 1.91 not hit, 0.92 hit [측정, 2d 5.2]
    public float ClearPad = 0.1f;           // a dodge candidate must reach ClearTiles + this (3.3 J: 2.0 + 0.1)
    public float StopBeforeAir = 0.45f;     // no new swing when the air starts within this (a swing walks 40 % [측정])
    public float SwingReach = 1.3f, ApproachInside = 0.1f;
    public float StartDelay = 0.05f;        // move input → first move [측정 1b-1]
    public float SlowCellMult = 0.6f;       // a slow cell's walk multiplier (slime floor, shallow water) [짐작 — the live 'slow cell' line measures it]
    public float KeepPad = 0.3f;            // the pre-retreat distance = Range + ClearTiles + this (3.3 J)
    public float JumpTiles = 1.9f;          // one jump covers at most this [측정 1.6~1.9]
    public float RelocateTiles = 3f;        // a cell off the slow floor is looked for this far at most
    public float SlowDebounce = 0.25f;      // TPC 실기 결함 3: a slow cell under me counts after this long on it
    public float RelocateHold = 1.0f;       // … and after a move off it the body does not close in again for this long
    public float LandPause = 0.5f;          // the landing's pause before the cooldown starts [디컴파일 JumpAttackStateSystem: internalState 3, 0.5 s × 1/(1 + attack speed)]
    public float CooldownMin = -1f;         // the cooldown's low end after the pause [자료; -1 none in the record] (Electro-Pest 1.0)
    public string Source = "default";
    public static readonly JumpProfile Red = new JumpProfile { Source = "measured:3008" };

    // the record's jump attack (normal difficulty) over the measured defaults; null record → the defaults
    public static JumpProfile FromFacts(GameFactsMonster gm)
    {
        var j = new JumpProfile();
        if (gm == null) return j;
        foreach (var a in gm.attacks)
        {
            if (a.kind != "jump") continue;
            if (a.tell.HasValue && a.tell.Value > 0f) j.Tell = a.tell.Value;
            if (a.active.HasValue && a.active.Value > 0f) j.Air = a.active.Value;
            if (a.rangeMax.HasValue && a.rangeMax.Value > 0f) j.Range = a.rangeMax.Value;
            if (a.cooldownMin.HasValue && a.cooldownMin.Value >= 0f) j.CooldownMin = a.cooldownMin.Value;
            j.Source = "facts:" + gm.objectId;
            break;
        }
        return j;
    }

    // (Air − StartDelay) × walk: how far a side step from the air's first frame gets (0.40 × 5.7 = 2.28 for the 0.45 s kinds)
    public float Reach(float walk) => Math.Max(0f, Air - StartDelay) * Math.Max(0f, walk);
    // 3.3 J: the walk makes the dodge (2.1 tiles from the landing's centre) — below it the strike gate shuts and the body keeps away
    public bool CanClear(float walk) => Reach(walk) >= ClearTiles + ClearPad - 1e-4f;
    public float KeepOut => Range + ClearTiles + KeepPad;
    public string Text() => $"tell={Tell:0.00} air={Air:0.00} range={Range:0.00} clear={ClearTiles:0.0}+{ClearPad:0.0} stop={StopBeforeAir:0.00} src={Source}";
}

public static class AICombatKind
{
    // P2 (3.3 J, design-2d 5.3): the jump body takes a kind whose only attack is a jump — no melee, range, charge or touch, no boss
    public static bool JumpKind(bool jump, bool melee, bool range, bool charge, bool touch, bool boss, string otherAttacks)
        => jump && !melee && !range && !charge && !touch && !boss && ((otherAttacks ?? "") == "jump" || (otherAttacks ?? "") == "");
    // the valve: the record must say the attack is a jump (OtherAttacks "jump") — the components alone do not make a kind the jump body's
    public static bool JumpOk(in CombatThreatInfo t) => JumpRead(t) && JumpTellOk(t.JumpTell);
    // the jump body can read this kind's jump (its hazard, its dodge, its range): a found record whose only attack is a jump.
    // Whether the body may also strike it is JumpOk's (the wind-up gate below)
    public static bool JumpRead(in CombatThreatInfo t) => t.Facts == GameFactsHit.Found && (t.OtherAttacks ?? "") == "jump" && JumpKind(true, t.Melee, t.Range, t.Charge, t.Touch, t.Boss, t.OtherAttacks);
    // 검수 1 I1: the strike gate opens only while the air is more than StopBeforeAir away — a kind whose whole wind-up is shorter
    // (Electro-Pest: 0.4) could never be struck: not the jump body's until measured (R7). tell ≤ 0: not read (the measured 0.55)
    public static bool JumpTellOk(float tell) => !(tell > 0f) || tell > JumpProfile.Red.StopBeforeAir + 1e-4f;
}
