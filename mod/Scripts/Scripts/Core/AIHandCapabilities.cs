using System;
using System.Collections.Generic;

public struct MiningToolCandidate
{
    public int Slot;
    public int MiningBonus;
    public float CooldownSec;
    public bool IsHeld;
    public bool IsBag;
}

// Holding is an inventory operation available to every actual main-inventory item. An attack still needs a weapon.
// Use the game's type family rather than an allow-list of two historical types or particular item IDs.
public static class AIHandCapabilities
{
    public const float DefaultPickCooldownSec = 0.4f;
    private static Func<string, bool?> _miningWeaponCheck;

    public static void RegisterMiningWeaponCheck(Func<string, bool?> check) => _miningWeaponCheck = check;

    public static bool SwapTargetOk(bool occupied, bool held, bool toolOrGear, bool kept) => occupied && !held && !toolOrGear && !kept;
    public static int LastSwapTarget(int count, Func<int, bool> ok)
    {
        for (int i = Math.Min(9, count - 1); i >= 0; i--) if (ok(i)) return i;
        return -1;
    }
    public static bool IsWeapon(string objectType) => !string.IsNullOrEmpty(objectType) && objectType.EndsWith("Weapon", StringComparison.Ordinal);
    public static bool IsDistanceWeapon(string objectType) => IsWeapon(objectType) && objectType != "MeleeWeapon";
    public static bool IsMiningTool(string objectType) => objectType == "MiningPick" || objectType == "DrillTool" || objectType == "Sledge";

    // A beam weapon counts as a mining weapon when it grants MiningIncrease and does not consume mana.
    public static bool IsMiningWeaponData(string objectType, int miningIncrease, bool consumesMana)
        => objectType == "BeamWeapon" && miningIncrease > 0 && !consumesMana;

    public static bool IsMiningWeaponId(string objectId)
    {
        if (string.IsNullOrEmpty(objectId)) return false;
        var check = _miningWeaponCheck;
        if (check != null)
        {
            bool? res = check(objectId);
            if (res.HasValue) return res.Value;
        }
        return objectId == "LaserDrillTool" || objectId == "LightningGun";
    }

    public static bool Mines(string objectType, string objectId) => IsMiningTool(objectType) || IsMiningWeaponId(objectId);

    // A beam weapon stops on wall tiles only and passes over big roots and objects.
    public static bool MinesTarget(string objectType, string objectId, bool wall) => wall ? Mines(objectType, objectId) : IsMiningTool(objectType);

    // Gross mining damage of one hit: base damage + item mining bonus (never negative) + condition bonuses.
    public static int Gross(int bare, int itemBonus, int conditionSum = 0) => bare + Math.Max(0, itemBonus) + conditionSum;

    // One hit through a target's DamageReductionCD: damage less reduction, at most maxPerHit when it is above 0 (0: no cap),
    // at least minPerHit. A weapon hit (AICombatFacts.Dealt) and a mining hit (NetHit) both use it.
    public static int PerHit(int damage, int reduction, int maxPerHit, int minPerHit)
        => Math.Max(minPerHit, Math.Min(damage - reduction, maxPerHit > 0 ? maxPerHit : int.MaxValue));
    // Net mining damage of one hit: PerHit, not below 0.
    public static int NetHit(int gross, int reduction, int maxPerHit, int minPerHit) => Math.Max(0, PerHit(gross, reduction, maxPerHit, minPerHit));

    // Wall-breaking efficiency (damage per second). When wallReduction >= 0, uses net damage above reduction.
    public static float MiningEfficiency(int bare, int miningBonus, float cooldownSec, int wallReduction = -1)
    {
        int gross = Gross(bare, miningBonus);
        float cd = !float.IsNaN(cooldownSec) && !float.IsInfinity(cooldownSec) && cooldownSec > 0.05f
            ? cooldownSec
            : DefaultPickCooldownSec;
        if (wallReduction >= 0)
        {
            int net = gross - wallReduction;
            return net > 0 ? net / cd : 0f;
        }
        return gross / cd;
    }

    // Compares two mining tool candidates without list allocation.
    public static bool IsBetterMining(int bare, in MiningToolCandidate cur, in MiningToolCandidate best, int wallReduction = -1)
    {
        float curEff = MiningEfficiency(bare, cur.MiningBonus, cur.CooldownSec, wallReduction);
        float bestEff = MiningEfficiency(bare, best.MiningBonus, best.CooldownSec, wallReduction);
        return IsBetterMiningCandidate(cur, curEff, best, bestEff, wallReduction);
    }

    // Picks the best mining slot: net wall DPS when wallReduction >= 0, else highest mining bonus then gross DPS.
    public static int PickBestMiningSlot(int bare, IReadOnlyList<MiningToolCandidate> cands, int wallReduction = -1)
    {
        if (cands == null || cands.Count == 0) return -1;
        MiningToolCandidate best = cands[0];
        float bestEff = MiningEfficiency(bare, best.MiningBonus, best.CooldownSec, wallReduction);
        for (int i = 1; i < cands.Count; i++)
        {
            var cur = cands[i];
            float curEff = MiningEfficiency(bare, cur.MiningBonus, cur.CooldownSec, wallReduction);
            if (IsBetterMiningCandidate(cur, curEff, best, bestEff, wallReduction))
            {
                best = cur;
                bestEff = curEff;
            }
        }
        return best.Slot;
    }

    private static bool IsBetterMiningCandidate(MiningToolCandidate a, float aEff, MiningToolCandidate b, float bEff, int wallReduction)
    {
        const float eps = 0.01f;
        if (wallReduction >= 0)
        {
            if (Math.Abs(aEff - bEff) > eps) return aEff > bEff;
        }
        else
        {
            if (a.MiningBonus != b.MiningBonus) return a.MiningBonus > b.MiningBonus;
            if (Math.Abs(aEff - bEff) > eps) return aEff > bEff;
        }
        if (a.IsBag != b.IsBag) return !a.IsBag;
        if (a.IsHeld != b.IsHeld) return a.IsHeld;
        return a.Slot < b.Slot;
    }

    // the fact when the chosen beam weapon does not serve a root / object (the choice stays for walls)
    public static string BeamNotForTarget(string objectId) => $"고른 {objectId}은(는) 광선 무기라 벽만 캠(광선은 벽 칸에서만 멈춰 뿌리·물체를 지나침) — 뿌리·물체는 캐는 도구(곡괭이·망치·드릴)로";
    // 검수 1 F2: the fact when an object (a crate, a crop hit to harvest) is hit with the pick / bare hands instead of the beam weapon
    public static string BeamObjectText(string beam, string hand) => $"광선 무기 {beam}은(는) 물체를 지나쳐 {(string.IsNullOrEmpty(hand) ? "캐는 도구" : hand)}(으)로 침";
    // Fact when a non-melee weapon is replaced by a melee weapon, mining tool, or bare hand for hitting an object.
    public static string NonMeleeObjectText(string weapon, string hand) => $"원거리 무기 {weapon}은(는) 근접 물체 타격에 쓰지 않고 {(string.IsNullOrEmpty(hand) ? "근접 도구" : hand)}(으)로 침";
    // 가방상자 실기결함 1: a root cut that has not cut in this long while swinging in reach ends as failed (the reason is
    // said) instead of going on: the live run continued 20 times after "12초 동안 휘둘러도 안 캐짐".
    public const float RootNoProgressSeconds = 12f;
    public static string RootNoProgressText(string tool, int x, int y) => $"{RootNoProgressSeconds:F0}초 동안 휘둘러도 큰 뿌리 ({x},{y})가 안 캐짐(손 {(string.IsNullOrEmpty(tool) ? "맨손" : tool)}) — 이 손으로는 이 뿌리를 못 캘 수 있음";
    public static string RootNoProgressShape(string tool) => $"#초 동안 휘둘러도 큰 뿌리 (#,#)가 안 캐짐(손 {(string.IsNullOrEmpty(tool) ? "맨손" : tool)}) — 이 손으로는 이 뿌리를 못 캘 수 있음";
    // 검수 1 s2: the no-progress clock of a root cut. It runs only while swinging in reach: leaving reach (pushed back by an
    // enemy, a knock-back) starts it again on return, and a drop of the root's health (hp >= 0 when the game shows a damaged
    // root tile entity; -1 unknown) starts it again too, so a weak pick still cutting a hard root is not stopped.
    public sealed class RootCutClock
    {
        private float _since = -1f;
        private int _hp = -1;
        public bool NoProgress(bool inReach, float now, int hp)
        {
            if (!inReach) { _since = -1f; return false; }
            if (_since < 0f || hp >= 0 && _hp >= 0 && hp < _hp) _since = now;
            if (hp >= 0) _hp = hp;
            return now - _since > RootNoProgressSeconds;
        }
    }
    // A hand item the AI uses as such: a weapon or something that mines (anything else in the hand is "무기 아님").
    public static bool IsHandTool(string objectType, string objectId) => IsWeapon(objectType) || Mines(objectType, objectId);
    // 가방상자 실기3 결함 8 (necklace / shield '손에 들기' before wearing, 3b-noswap: IronBar held into the helm's hotbar slot): what
    // the bag menu offers to hold — a hand tool, or a tool used from the hand (the menu's '도구' kinds); never gear or a material
    public static bool Holdable(string objectType, string objectId)
    {
        if (IsHandTool(objectType, objectId)) return true;
        switch (objectType)
        {
            case "Shovel": case "Hoe": case "PaintTool": case "FishingRod": case "BugNet": case "RoofingTool": case "WaterCan": case "Bucket": case "Seeder": return true;
            default: return false;
        }
    }
    // V6 6: a hotbar slot holding gear (wearable kinds) is never taken to bring a weapon or tool into the hotbar.
    public static bool IsGearKind(string objectType)
    {
        switch (objectType)
        {
            case "Helm": case "BreastArmor": case "PantsArmor": case "Necklace": case "Ring": case "Offhand": case "Bag": case "Lantern": case "Pouch": case "Pet": return true;
            default: return false;
        }
    }
}
