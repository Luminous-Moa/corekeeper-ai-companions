// CombatScriptSkill (partial) — 전투 스크립트 2b: the weapon in the hand and the eat of the fighting body (design 2.5; the
// decisions are Core/AICombatDecide.PickWeapon / EatRule / EatGap, the game's items S/AICombatArms.cs).
//   KeepWeapon  every frame of the fighting body, before the escape rows: a pick still in the bag goes into the hotbar; the
//               held weapon broke or is gone → the pick again (a spare in the bag takes the broken one's hotbar slot) —
//               instead of swinging a broken weapon until the 15 s no-progress door; the target changed → the pick again;
//               (2b 실기 중-2) the GAME swapped a broken weapon for a spare of the same kind → why=replaced, counted as a
//               swap, the seen swings start again, and the pick once more (a better spare than the game's is taken)
//   EatStep     every RuleSeconds the eat rows (no eat while running away); an eat = the 1a measure program's procedure as
//               a body state: the food into the hand (the body's weapon slot is kept) → the secondary from the frame it is
//               in the hand → the count dropped → back to the weapon slot; NoteAte / AIExperience.Ate at once,
//               NoteAteHealth 1 s later. The fighting body keeps stepping meanwhile (a wind-up is still dodged — eating
//               works while walking, measured 1a); only its primary is let go.
//   EatLock     after an eat: the attack lockout as measured (design guesses 0.4 s on the attack cooldown timer) — one
//               COMBAT-MEASURE eatlock line per eat
using System;
using Unity.Entities;
using Unity.Mathematics;

public sealed partial class CombatScriptSkill
{
    // the weapon
    private Entity _armFor; private float _armAt = -99f; private bool _armNoneSaid;
    // 2b 실기 중-2: the weapon slot's item at the last look (ObjectID as int, variation, amount = durability), of which fight
    // (검수 낮-6: Core AICombatDecide.CombatArmSeen, with 낮-1's count of broken ones of that id elsewhere)
    private AICombatDecide.CombatArmSeen _armSeen = AICombatDecide.ArmNone;
    // the eat
    private int _ceStage, _ceVar, _ceSlot = -1, _ceCount0, _ceHp0, _ceSeq0; private ObjectID _ceId, _ceLockId;
    private float _ceRuleAt = -99f, _ceRetryAt = -99f, _ceAt, _ceHandAt = -1f, _ceEatenAt, _ceBackAt = -1f, _cePressAt = -1f, _ceTimerLeft, _ceTimerLen, _ceBuff, _ceDoorPauseAt = -1f;
    private bool _ceLockActive, _ceIsInstantPotion; private string _ceRuleSaid = ""; private float _ceHeldSaidAt = -99f;
    private bool _ceTempSwap;
    private int _ceTempHot = -1, _ceTempBag = -1;
    private InventoryStamp _ceTempDisp;
    private Entity _cePlayer = Entity.Null;
    private World _ceWorld;

    private struct EatOut { public bool Active; public int Slot; public bool Secondary; public bool JustAteInstantPotion; }

    private void StartEatLockWatch(ObjectID id, float now)
    {
        _ceLockActive = true; _ceLockId = id;
        _ceEatenAt = now; _ceBackAt = -1f; _cePressAt = -1f; _ceTimerLeft = 0f; _ceTimerLen = 0f;
        _ceSeq0 = AIMotion.SwingSeq;
    }

    // ---- the weapon. Returns a leave's reason when the body has no melee weapon it can hold (a bag pick with no hotbar room
    // and no candidate in the hotbar), else null.
    // 2b 실기 중-2: after every look (the script's own moves included) the weapon slot's item is remembered (RememberArm), so the
    // game's swap of a broken weapon is seen on the next frame (why=replaced) and the script's own swap never counts twice.
    // While an eat runs (stage 1) the memory is kept as it was: nothing is looked at then (WeaponCheck), the look after it compares.
    private string KeepWeapon(World server, Entity player, AICombatSense.Foe target, float now)
    {
        string r = KeepWeaponStep(server, player, target, now);
        RememberArm(server, player);   // kept as it was while an eat runs (AICombatDecide.ArmRemember)
        return r;
    }
    private void RememberArm(World server, Entity player)
    {
        var seen = new AICombatDecide.CombatArmSeen { Slot = _st.MeleeSlot, Fight = _st.FightN, Broken = -1, Spare = -1 };
        if (seen.Slot >= 0 && seen.Slot < 10)
        {
            AICombatArms.SlotItem(server, player, seen.Slot, out seen.Id, out seen.Var, out seen.Dur);
            if (AICombatDecide.ArmCountBroken(seen.Id, seen.Dur)) { seen.Broken = AICombatArms.BrokenCount(server, player, seen.Id, seen.Slot); seen.Spare = AICombatArms.SpareCount(server, player, seen.Id, seen.Slot); }   // 낮-1, 새-1
        }
        _armSeen = AICombatDecide.ArmRemember(_armSeen, _ceStage == 1, seen);
    }
    private string KeepWeaponStep(World server, Entity player, AICombatSense.Foe target, float now)
    {
        var P = CombatScriptParams.Default;
        int s = _st.MeleeSlot;
        bool bareOk = AllowBareHand(target);
        if (_st.BareHand && bareOk)
        {
            if (_ceStage == 1) return null;
            bool slotOk = AICombatArms.IsBareHandSlot(server, player, s);
            if (slotOk && now - _armAt < P.RuleSeconds) return null;
            _armAt = now;
            if (target != null) _armFor = target.E;
            int pk = AICombatArms.Pick(server, player, target, _st, now, out string pname, out string ppw, out string plist);
            if (pk >= 0)
            {
                string pswap = "";
                if (pk >= 10)
                {
                    int h = AICombatArms.ToHotbar(server, player, pk, -1, -1, out pswap, _st.RangedSlot);
                    if (h < 0) pk = AICombatArms.Pick(server, player, target, _st, now, out pname, out ppw, out plist, hotbarOnly: true);
                    else pk = h;
                }
                if (pk >= 0)
                {
                    _st.MeleeSlot = pk;
                    _st.BareHand = false;
                    _st.WeaponSwaps++;
                    NewWeapon();
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bare-promote slot{s}->slot{pk}:{pname}{(pswap != "" ? " (" + pswap + ")" : "")} pick='{ppw}' swaps={_st.WeaponSwaps}");
                    return null;
                }
            }
            if (!slotOk)
            {
                int bslot = AICombatArms.PickBareHand(server, player, _st.RangedSlot, out _);
                if (bslot >= 0)
                {
                    _st.MeleeSlot = bslot;
                    _st.SwapAt = now;
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bare-reacquire slot{s}->slot{bslot}:맨손");
                }
                else
                {
                    _st.MeleeSlot = -1;
                    _st.BareHand = false;
                }
            }
            return null;
        }
        if (_st.BareHand && !bareOk)
        {
            _st.BareHand = false;
            _st.MeleeSlot = -1;
            _armAt = -99f;
            int realK = AICombatArms.Pick(server, player, target, _st, now, out string rname, out string rpw, out string rlist);
            if (realK >= 0)
            {
                string rswap = "";
                if (realK >= 10)
                {
                    int h = AICombatArms.ToHotbar(server, player, realK, -1, -1, out rswap, _st.RangedSlot);
                    if (h < 0) realK = AICombatArms.Pick(server, player, target, _st, now, out rname, out rpw, out rlist, hotbarOnly: true);
                    else realK = h;
                }
                if (realK >= 0)
                {
                    _st.MeleeSlot = realK;
                    _st.WeaponSwaps++;
                    NewWeapon();
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bare-exit slot{s}->slot{realK}:{rname}{(rswap != "" ? " (" + rswap + ")" : "")} pick='{rpw}' swaps={_st.WeaponSwaps}");
                    return null;
                }
            }
            return "쓸 근접 무기·도구가 없음";
        }
        bool broken = false;
        bool isArm = s >= 0 && s < 10 && AICombatArms.IsArm(server, player, s, out broken, out _);
        bool targetChanged = target != null && _armFor != Entity.Null && target.E != _armFor;
        // 2b 실기 중-2: the game's own swap of a broken weapon (the slot still holds a candidate) against the last look at this slot
        int curId = 0, curVar = 0, curDur = 0, curBroken = -1, curSpare = -1;
        if (isArm) AICombatArms.SlotItem(server, player, s, out curId, out curVar, out curDur);
        if (isArm && _armSeen.Broken >= 0 && curId == _armSeen.Id) { curBroken = AICombatArms.BrokenCount(server, player, curId, s); curSpare = AICombatArms.SpareCount(server, player, curId, s); }   // 검수 낮-1: a worn spare of the same id (새-1: it left its slot)
        bool replaced = AICombatDecide.ArmReplaced(_armSeen, s, _st.FightN, isArm, curId, curVar, curDur, curBroken, curSpare);
        // 검수 S4 / S3: the decision is Core's (AICombatDecide.WeaponCheck); nothing is looked at while an eat runs
        string why = AICombatDecide.WeaponCheck(s, isArm, broken, targetChanged, now - _armAt >= P.RuleSeconds, _ceStage == 1, replaced);
        if (_armFor == Entity.Null && target != null) _armFor = target.E;
        if (why == null) return null;
        _armAt = now;
        if (target != null) _armFor = target.E;
        string swap = "";
        int k = s, before = s;
        int brokenAt = -1;
        if (why == "replaced")
        {
            // counted as a swap (the hand holds another weapon), its seen swings start again; then the pick once more below
            // (사용자 결정 3 '나', 2026-11-15): a better candidate than the one the game put in is taken
            brokenAt = AICombatArms.BrokenOf(server, player, _armSeen.Id, s);
            _st.WeaponSwaps++;
            NewWeapon();
            string was = ((ObjectID)_armSeen.Id).ToString(), got = ((ObjectID)curId).ToString();
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=replaced slot{s} ({(brokenAt >= 0 ? $"the game swapped {got} dur {curDur} in from slot{brokenAt}; the broken one is in slot{brokenAt}" : $"the item changed from {was} dur {_armSeen.Dur} to {got} dur {curDur}, not by this script")}) swaps={_st.WeaponSwaps}");
        }
        if (why == "bag")
        {
            int h = AICombatArms.ToHotbar(server, player, s, -1, -1, out swap, _st.RangedSlot);   // 원거리 R1: the ranged slot is kept
            if (h >= 0) { _st.MeleeSlot = h; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bag slot{before}->slot{h} ({swap})"); return null; }
            k = AICombatArms.Pick(server, player, target, _st, now, out string n2, out string w2, out string l2, hotbarOnly: true);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bag-no-room: the pick in bag slot {before} has no hotbar room (the rest is weapons, tools, gear or the held item); hotbar pick={(k >= 0 ? "slot" + k + ":" + n2 : "none")} why='{w2}' candidates=[{l2}]");
            if (k < 0)
            {
                if (bareOk)
                {
                    int bslot = AICombatArms.PickBareHand(server, player, _st.RangedSlot, out _);
                    if (bslot >= 0)
                    {
                        _st.MeleeSlot = bslot; _st.BareHand = true; _st.WeaponSwaps++; _st.SwapAt = now; NewWeapon();
                        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why=bag-bare slot{before}->slot{bslot}:맨손");
                        return null;
                    }
                    _st.MeleeSlot = -1; _st.BareHand = false;
                    return null;
                }
                _st.MeleeSlot = -1; return "가방의 무기를 꺼낼 핫바 칸이 없고 핫바에 쓸 근접 무기·도구가 없음";
            }
            _st.MeleeSlot = k; _st.BareHand = false; NewWeapon(); return null;
        }
        k = AICombatArms.Pick(server, player, target, _st, now, out string name, out string pw, out string list);
        if (k < 0)
        {
            if (bareOk)
            {
                int bslot = AICombatArms.PickBareHand(server, player, _st.RangedSlot, out _);
                if (bslot >= 0)
                {
                    _st.MeleeSlot = bslot; _st.BareHand = true;
                    if (before >= 0) _st.WeaponSwaps++;
                    _st.SwapAt = now; NewWeapon();
                    AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why={why}-bare slot{before}->slot{bslot}:맨손 swaps={_st.WeaponSwaps}");
                    return null;
                }
                _st.MeleeSlot = -1; _st.BareHand = false;
                return null;
            }
            if (!_armNoneSaid) { _armNoneSaid = true; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why={why} slot{before}: no other melee weapon / tool (the escape rows decide: weapon-broken) candidates=[{list}]"); }
            return null;
        }
        _armNoneSaid = false;
        if (k == s) return null;
        if (k >= 10)
        {
            int prefer = (why == "broken" || why == "gone") && s >= 0 && s < 10 ? s : -1;   // a spare from the bag takes the broken one's slot (as the game's TryReplaceBrokenObject, ChangeDurabilitySystem)
            if (why == "replaced" && brokenAt >= 0 && brokenAt < 10) prefer = brokenAt;   // 중-2: the game left the broken one in the hotbar — the bag pick takes that slot (the game's pick stays)
            else if (why == "replaced" && brokenAt >= 10 && s >= 0 && s < 10) prefer = s;   // 검수 낮-3: the broken one went to the bag — the bag pick takes the weapon slot and the game's weaker pick goes where it was (as broken), no other hotbar item pushed out
            int h = AICombatArms.ToHotbar(server, player, k, prefer >= 0 ? -1 : s, prefer, out swap, _st.RangedSlot);
            if (h < 0)
            {
                k = AICombatArms.Pick(server, player, target, _st, now, out name, out pw, out list, hotbarOnly: true);
                if (k < 0 || k == s) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why={why}: the pick in the bag has no hotbar room; kept slot{s}"); return null; }
            }
            else k = h;
        }
        _st.MeleeSlot = k;
        _st.BareHand = false;
        if (before >= 0) _st.WeaponSwaps++;
        NewWeapon();
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{_st.FightN} why={why} slot{before}->slot{k}:{name}{(swap != "" ? " (" + swap + ")" : "")} pick='{pw}' swaps={_st.WeaponSwaps} candidates=[{list}]");
        return null;
    }
    // this fight's seen swings were the old weapon's
    private void NewWeapon() { _st.MyHitSum = 0; _st.MyHitN = 0; _st.PerSwingSeen = 0; }

    // Runs in-combat or fleeing eat step without interrupting movement.
    private EatOut EatStep(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, bool fleeing = false)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        var em = server.EntityManager;
        var eo = new EatOut { Slot = -1 };
        _ceDoorPauseAt = -1f;
        if (_ceTempSwap && sense.Hp <= 0)
        {
            RestoreTempEatSlot(server, player, "down");
            return eo;
        }
        var eatTarget = fleeing ? null : target;
        if (_ceStage == 0)
        {
            if (now < _ceRetryAt || now - _ceRuleAt < P.RuleSeconds) return eo;
            _ceRuleAt = now;
            var f = EatFacts(server, player, sense, eatTarget, now, out ObjectID id, out int variation, out int slot, out string foods, !fleeing);
            var c = AICombatDecide.EatRule(f, P);
            // 2b 실기 낮-1: about to eat on a buff read from the cache → the running conditions afresh, the rows once more
            bool reread = false;
            if (f.FoodHeal > 0 && AICombatDecide.EatReadBuffAgain(c, AICombatArms.BuffReadAge(now), P))
            {
                AICombatArms.ForgetBuff();
                f = EatFacts(server, player, sense, eatTarget, now, out id, out variation, out slot, out foods, !fleeing);
                c = AICombatDecide.EatRule(f, P); reread = true;
            }
            string word = c.Rule == "" ? "" : c.Rule + ":" + (c.Eat ? "eat" : c.Wait ? "wait" : "no");
            if (word != _ceRuleSaid)
            {
                _ceRuleSaid = word;
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eatrule fight=#{_st.FightN} rule={(c.Rule == "" ? "-" : c.Rule)} call={(c.Decided ? (c.Eat ? "eat" : c.Wait ? "wait" : "no") : "none")} why='{c.Why}' hp={sense.Hp} missing={f.Missing} food={(f.FoodHeal > 0 ? id + "@slot" + slot + " heal " + f.FoodHeal : "-")} foods=[{foods}] buffLeft={(f.FoodHot ? f.BuffLeft.ToString("F1") + "s" : "-")} attached={(f.Attached ? 1 : 0)} gap={(f.Gap ? 1 : 0)}('{f.GapWhy}'){(reread ? " buffReread=1" : "")}{(fleeing ? " flee=1" : "")}");
            }
            if (!c.Eat) return eo;
            bool isInstantPot = f.FoodMed && !f.FoodHot;
            float ateAgo = AIVitals.LastAteAgo(now);
            float potAgo = AIVitals.LastInstantPotionAteAgo(now);
            if (AICombatDecide.EatJustAteFor(isInstantPot, ateAgo, potAgo, P))
            {
                if (now - _ceHeldSaidAt >= 1f) { _ceHeldSaidAt = now; AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat held fight=#{_st.FightN} rule={c.Rule}: {(isInstantPot ? $"instant potion {potAgo:F2}s ago" : $"a food was eaten {ateAgo:F2}s ago")} — its buff may not be on yet (looked at again in {P.RuleSeconds:F2}s)"); }
                return eo;
            }
            if (_bossHoeActive)
            {
                int restoredSlot = _bossHoeTempSwap && slot == _bossHoeBagSlot ? _bossHoeSlot : slot;
                if (!AbortBossHoe(server, player, "eat-stage")) return eo;
                slot = restoredSlot;
                if (!AIInventory.Read(server, player, slot, out var stagedFood)
                    || stagedFood.objectID != id || stagedFood.variation != variation) return eo;
            }
            string swap;
            _ceSlot = AICombatArms.ToHotbarNoBorrow(server, player, slot, _st.WeaponSlot, -1, out swap, _st.Ranged ? _st.MeleeSlot : _st.RangedSlot);   // 원거리 R1: both weapon slots kept (design-2c 3.1, 검수 하-3)
            if (_ceSlot < 0 && slot >= 10)
            {
                _ceSlot = AICombatArms.ToHotbarTempEat(server, player, slot, _st.WeaponSlot, _st.Ranged ? _st.MeleeSlot : _st.RangedSlot, out var disp, out swap);
                if (_ceSlot >= 0) { _ceTempSwap = true; _ceTempHot = _ceSlot; _ceTempBag = slot; _ceTempDisp = disp; _cePlayer = player; _ceWorld = server; }
            }
            if (_ceSlot < 0) { AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat none fight=#{_st.FightN}: {id} in bag slot {slot} has no hotbar room (tried again in {P.EatRetrySeconds:F0}s)"); _ceRetryAt = now + P.EatRetrySeconds; return eo; }
            _ceId = id; _ceVar = variation; _ceCount0 = CountOf(server, player, id); _ceHp0 = sense.Hp; _ceAt = now; _ceHandAt = -1f; _ceBuff = f.BuffLeft; _ceIsInstantPotion = f.FoodMed && !f.FoodHot;
            _st.InstantPotionEating = _ceIsInstantPotion;
            _ceStage = 1; _st.Stance = fleeing ? "달아남: 먹기" : "싸움: 먹기";
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat start fight=#{_st.FightN} rule={c.Rule} {id} count {_ceCount0} slot {_ceSlot}{(swap != "" ? " (" + swap + ")" : "")} hp {_ceHp0} missing={f.Missing} heal={f.FoodHeal} buffLeft={(f.FoodHot ? f.BuffLeft.ToString("F1") + "s" : "-")} gap='{f.GapWhy}' foePhase={(target != null ? target.Phase : 0)} dist={(target != null ? target.Dist.ToString("F2") : "-")}{(fleeing ? " flee=1" : "")}");
        }
        if (_ceStage == 1)
        {
            eo.Active = true; eo.Slot = _ceSlot;
            bool inHand = AIBody.HeldHotbarSlot(em, player) == _ceSlot;
            if (inHand && _ceHandAt < 0f) _ceHandAt = now;
            eo.Secondary = inHand;   // the game eats on the frame the secondary is held with the food in the hand (EatableSlot)
            var stepNow = AICombatDecide.EatProgress(CountOf(server, player, _ceId) < _ceCount0, now - _ceAt, P);   // 검수 S4
            if (stepNow == CombatEatStep.Eaten)
            {
                FinishEatConsumed(server, player, sense, target, now, fleeing, "eaten", out bool wasInstant);
                if (wasInstant) eo.JustAteInstantPotion = true;
                eo.Active = false; eo.Secondary = false;
                _st.Stance = fleeing ? "달아남" : "싸움";
            }
            else if (stepNow == CombatEatStep.GiveUp)
            {
                AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat none fight=#{_st.FightN}: {_ceId} was not eaten within {P.EatGiveUpSeconds:F0} s (in hand {(_ceHandAt >= 0f ? $"after {_ceHandAt - _ceAt:F3}s" : "never")}); tried again in {P.EatRetrySeconds:F0}s");
                _ceStage = 0; _ceIsInstantPotion = false; _st.InstantPotionEating = false; _ceRetryAt = now + P.EatRetrySeconds; eo.Active = false; eo.Secondary = false; _st.Stance = fleeing ? "달아남" : "싸움";
                RestoreTempEatSlot(server, player, "giveup");
            }
            return eo;
        }
        return eo;
    }

    // Completes a consumed stage-1 eat, immediately returns to stage 0, and arms EatLock and deferred health observation.
    private void FinishEatConsumed(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, bool fleeing, string restoreWhy, out bool wasInstant)
    {
        wasInstant = _ceIsInstantPotion;
        ObjectID eatenId = _ceId; int eatenVar = _ceVar; int eatenHp0 = _ceHp0;
        _ceStage = 0; _ceIsInstantPotion = false; _ceRuleSaid = ""; _ceRuleAt = -99f;
        _st.InstantPotionEating = false;
        if (wasInstant) _st.LastInstantPotionAteAt = now;
        _st.Eats++;
        StartEatLockWatch(eatenId, now);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat done fight=#{_st.FightN} id={eatenId} askToInHand={(_ceHandAt >= 0f ? (_ceHandAt - _ceAt).ToString("F3") : "-")}s inHandToEaten={(_ceHandAt >= 0f ? (now - _ceHandAt).ToString("F3") : "-")}s total={now - _ceAt:F3}s hp {eatenHp0}->{sense.Hp} eats={_st.Eats} foePhase={(target != null ? target.Phase : 0)} dist={(target != null ? target.Dist.ToString("F2") : "-")}{(fleeing ? " flee=1" : "")}");
        try
        {
            AIVitals.NoteAte(eatenId, now, wasInstant); AIExperience.Ate(server, player, eatenId, eatenVar);
            AIVitals.ScheduleEatHealthCheck(eatenId, eatenHp0, true, AICombatArms.Hurts(server, eatenId, eatenVar), now, _st.FightN);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("combat script: eat record failed", e); }
        RestoreTempEatSlot(server, player, restoreWhy);
    }

    // Finalizes an in-flight stage-1 eat whose item count already decreased before the flight ends.
    private void SettleEatenStage1(World server, Entity player, AICombatSense.Reads sense, float now, bool fleeing)
    {
        if (_ceStage != 1) return;
        if (CountOf(server, player, _ceId) >= _ceCount0) return;
        FinishEatConsumed(server, player, sense, null, now, fleeing, "settle", out _);
    }

    // Freezes the stage-1 give-up clock while a fleeing door step yields the secondary input to door interaction.
    private void PauseEatForDoor(float now)
    {
        if (_ceStage == 1)
        {
            if (_ceDoorPauseAt >= 0f && now > _ceDoorPauseAt)
                _ceAt += Math.Min(0.25f, now - _ceDoorPauseAt);
            _ceDoorPauseAt = now;
        }
        else _ceDoorPauseAt = -1f;
    }

    private void RestoreTempEatSlot(World server, Entity player, string why)
    {
        if (!_ceTempSwap) return;
        int hot = _ceTempHot, bag = _ceTempBag, fvar = _ceVar;
        var disp = _ceTempDisp; var fid = _ceId;
        var w = server != null && server.IsCreated ? server : _ceWorld;
        var p = player != Entity.Null ? player : _cePlayer;
        _ceTempSwap = false; _ceTempHot = -1; _ceTempBag = -1; _ceTempDisp = default; _cePlayer = Entity.Null; _ceWorld = null;
        try
        {
            bool ok = AICombatArms.RestoreTempEatSlot(w, p, hot, bag, disp, fid, fvar, out string note);
            AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat-restore fight=#{_st.FightN} why={why} ok={(ok ? 1 : 0)} {note}");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"combat script: eat-restore failed ({why})", e); }
    }

    private void DropEat(string why, float now)
    {
        RestoreTempEatSlot(_ceWorld, _cePlayer, "drop:" + why);
        _ceDoorPauseAt = -1f;
        if (why == "leave") _ceRuleAt = now - 99f;
        if (_ceStage != 1) return;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat none fight=#{_st.FightN}: {_ceId} dropped before it was eaten ({why}; the next eat looks at its gap again)");
        _ceStage = 0; _ceRuleSaid = ""; _ceRuleAt = now - 99f; _ceIsInstantPotion = false; _st.InstantPotionEating = false;
        if (_st.Stance == "싸움: 먹기" || _st.Stance == "달아남: 먹기") _st.Stance = "싸움";
    }

    private const float BossPotionInputLeadSeconds = 0.05f;

    // Builds eat-decision facts (missing HP, best food/potion, heal buff left, threat attachment, and gap).
    private CombatEatFacts EatFacts(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out ObjectID id, out int variation, out int slot, out string foods, bool checkAttached = true)
        => BuildEatFacts(server, player, sense, target, now, out id, out variation, out slot, out foods, checkAttached: checkAttached, oneHit: _st.LastOneHit,
            finishingPotionHold: _st.BossAllowed && !_st.BossFlee && _st.BossBody.PotionCdHoldSince >= 0f);

    internal static CombatEatFacts BuildEatFacts(World server, Entity player, AICombatSense.Reads sense, AICombatSense.Foe target, float now, out ObjectID id, out int variation, out int slot, out string foods, bool checkAttached = true, int oneHit = 0, bool finishingPotionHold = false)
    {
        var P = AIPlanner.CombatParamsFor(AIAgent.Cur?.Id);
        var em = server.EntityManager;
        var f = new CombatEatFacts { GapWhy = "" };
        id = ObjectID.None; variation = 0; slot = -1; foods = "";
        int max = 0, hp = sense.Hp;
        try { if (em.HasComponent<HealthCD>(player)) { var h = em.GetComponentData<HealthCD>(player); max = AIExperience.MaxHp(em, player, h); hp = h.health; } } catch { }
        if (sense != null && (sense.HurtNow || (sense.LastHurtAt >= 0f && now - sense.LastHurtAt <= 0.5f)))
            AICombatSense.RefreshBurnNow(server, player, sense);
        f.Missing = Math.Max(0, max - hp);
        var list = AICombatArms.Foods(server, player, max, AICombatArms.HealEffectiveness(server, player));
        if (finishingPotionHold
            ? AICombatArms.HealingPotionCooldownLeft(server, player) > BossPotionInputLeadSeconds
            : AICombatArms.HealingPotionCooldownLeft(server, player) > 0f)
            list.RemoveAll(x => StepHealRule.IsMedicine(x.Id) && !x.HealsOverTime);
        f.HasFood = list.Count > 0;
        var parts = new System.Collections.Generic.List<string>(); f.SmallestHeal = 0;
        foreach (var x in list) { parts.Add(x.Id + ":" + x.Heal); if (f.SmallestHeal == 0 || x.Heal < f.SmallestHeal) f.SmallestHeal = x.Heal; }
        foods = string.Join(",", parts);
        int dotNow = sense != null ? Math.Max(0, sense.DotNow) : 0;
        f.DotNow = dotNow;
        int k = AICombatDecide.PickFoodOrPotion(list, hp, max, f.Missing, P, out f.PotionWhy, () => AICombatArms.HealBuffLeft(server, player, new CombatFood { HealsOverTime = true }, now), oneHit, dotNow);
        if (k >= 0)
        {
            var food = list[k];
            f.FoodHeal = food.Heal; slot = food.Slot; variation = food.Variation; Enum.TryParse(food.Id, out id);
            f.BuffLeft = AICombatArms.HealBuffLeft(server, player, food, now);
            f.FoodHot = food.HealsOverTime;
            f.FoodMed = food.Medicine;
        }
        if (checkAttached)
        {
            var near = sense.Nearest(x => AIBrain.CombatScriptIsThreat(x.E)) ?? target;
            f.Attached = near != null && near.Dist <= P.EatNearTiles && !near.Blocked;
            foreach (var x in sense.Foes)
            {
                if (x == null || x.Blocked || !HasChargeDodge(x)) continue;
                if (!(AIBrain.CombatScriptIsThreat(x.E) || x == target)) continue;
                var xv = CommitView(x, player, out _);
                if (xv != null && (xv.phase == ChargePhase.Anticipation || xv.phase == ChargePhase.Charging))
                {
                    f.ChargeDanger = true;
                    f.ChargeDangerWhy = xv.phase == ChargePhase.Charging ? $"{x.Name} 돌진 중" : $"{x.Name} 돌진 전조 중";
                    break;
                }
            }
        }
        else f.Attached = false;
        if (target != null)
        {
            var r = AICombatSense.ReadOf(target, sense, now);
            bool meleeGap = AICombatDecide.EatGap(r, target.Zone, P, out string meleeWhy);
            if (HasChargeDodge(target))
            {
                var cv = CommitView(target, player, out _);
                bool chargeGap = AICombatDecide.ChargeEatGap(cv, target.Dist, CommitProfileOf(target), P, out string chargeWhy);
                f.Gap = AICombatDecide.CombineChargeEatGap(CommitKind(target), chargeGap, chargeWhy, meleeGap, meleeWhy, out f.GapWhy);
            }
            else { f.Gap = meleeGap; f.GapWhy = meleeWhy; }
        }
        else { f.Gap = true; f.GapWhy = "대상 없음"; }
        return f;
    }

    // Decides and stages a single non-combat recovery food/potion into the hotbar.
    internal static bool PrepareNonCombatEat(World server, Entity player, AICombatSense.Reads sense, float now, CombatScriptParams P, int keepSlot, out ObjectID id, out int variation, out int eatSlot)
    {
        eatSlot = -1;
        var f = BuildEatFacts(server, player, sense, null, now, out id, out variation, out int slot, out _, checkAttached: false);
        var c = AICombatDecide.EatRule(f, P);
        if (f.FoodHeal > 0 && AICombatDecide.EatReadBuffAgain(c, AICombatArms.BuffReadAge(now), P))
        {
            AICombatArms.ForgetBuff();
            f = BuildEatFacts(server, player, sense, null, now, out id, out variation, out slot, out _, checkAttached: false);
            c = AICombatDecide.EatRule(f, P);
        }
        if (!c.Eat || AICombatDecide.EatJustAteFor(f.FoodMed && !f.FoodHot, AIVitals.LastAteAgo(now), AIVitals.LastInstantPotionAteAgo(now), P)) return false;
        eatSlot = AICombatArms.ToHotbar(server, player, slot, keepSlot, -1, out _);
        return eatSlot >= 0;
    }

    // ---- after an eat: the first swing (the attack lockout). bodyOut / handReady: this frame's fighting body.
    private void EatLock(World server, Entity player, in CombatBodyOut o, bool handReady, float swingLeft, float swingLen, float now)
    {
        if (!_ceLockActive) return;
        if (AIMotion.SwingSeq != _ceSeq0 && !AICombatDecide.CountsAsSwing(AIBody.HeldHotbarSlot(server.EntityManager, player), _st.MeleeSlot, false)) _ceSeq0 = AIMotion.SwingSeq;
        var P = CombatScriptParams.Default;
        if (_ceBackAt < 0f && handReady) _ceBackAt = now;
        if (now - _ceEatenAt <= 0.25f && swingLeft > _ceTimerLeft) { _ceTimerLeft = swingLeft; _ceTimerLen = swingLen; }
        if (_cePressAt < 0f && o.Primary && handReady) _cePressAt = now;
        string f3(float t) => t >= 0f ? t.ToString("F3") : "-";
        if (AIMotion.SwingSeq != _ceSeq0)
        {
            _ceLockActive = false;
            AIPlayerSpikeMod.Log($"COMBAT-MEASURE eatlock fight=#{_st.FightN} id={_ceLockId} eatenToHandBack={f3(_ceBackAt >= 0f ? _ceBackAt - _ceEatenAt : -1f)}s eatenToFirstPress={f3(_cePressAt >= 0f ? _cePressAt - _ceEatenAt : -1f)}s eatenToSwing={now - _ceEatenAt:F3}s pressToSwing={f3(_cePressAt >= 0f ? now - _cePressAt : -1f)}s attackTimerAfterEat={_ceTimerLeft:F3}/{_ceTimerLen:F3}s (left/length of the larger swing timer within 0.25 s of the eat; the press waits for the strike gate, so pressToSwing is the lockout when the press came early)");
        }
        else if (now - _ceEatenAt > P.EatLockWatchSeconds)
        {
            _ceLockActive = false;
            AIPlayerSpikeMod.Log($"COMBAT-MEASURE eatlock fight=#{_st.FightN} id={_ceLockId} none: no swing within {P.EatLockWatchSeconds:F0} s of the eat (eatenToHandBack={f3(_ceBackAt >= 0f ? _ceBackAt - _ceEatenAt : -1f)}s eatenToFirstPress={f3(_cePressAt >= 0f ? _cePressAt - _ceEatenAt : -1f)}s attackTimerAfterEat={_ceTimerLeft:F3}/{_ceTimerLen:F3}s)");
        }
    }
}
