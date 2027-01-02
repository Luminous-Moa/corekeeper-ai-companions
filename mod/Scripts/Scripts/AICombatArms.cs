// AICombatArms — 전투 스크립트 2b: the game's items for the weapon pick and the eat (design 2.5; the decisions are
// Core/AICombatDecide.PickWeapon / EatRule / EatGap). Runs only from the combat script (the brain hook's observation when it
// is about to take a fight, the combat skill's body) — nothing here with the switch off.
//   Read / Pick     the melee candidates (unbroken melee weapons AND damaging tools — HEAD 2b) of the hotbar and the bag,
//                   and the one with the shortest expected time to kill the target
//   Ranged / Spare  an unbroken ranged weapon / tome anywhere carried (the engage row 'no-melee'); another candidate (the
//                   escape row 'weapon-broken')
//   ToHotbar        one SLOT of the bag into the hotbar. AIItems.ToHotbar / AICraft.HotbarSlotFor move the first slot with
//                   that ObjectID, so a spare sword in the bag behind a broken one of the same kind in the hotbar cannot be
//                   moved with them (they return the broken one's hotbar slot); and AIItems.ToHotbar may swap a sledge /
//                   drill / shovel out of a full hotbar — here the body's own weapon slot is kept (impl-2b.md: the gap)
//   Foods / HealBuffLeft   the healing foods carried with their full heal (the user's no-waste rule); the seconds left of
//                   a heal-over-time condition running on me (read at most every BuffReadSeconds — AIItems.RunningConditions
//                   makes two queries per call)
using System;
using System.Collections.Generic;
using Unity.Entities;

public struct BossWeaponReadContext
{
    public CombatMyEffects Effects;
    public int MeleeBaseDmg;
    public float MeleeCooldown;
    public bool MeleeIsMiningTool;
    public bool MeleeWorking;
    public int RangedBaseDmg;
    public float RangedCooldown;
    public bool RangedWorking;
}

public static class AICombatArms
{
    public const int BareHandBaseDamage = 10;

    // Classifies hotbar slots safe for bare-hand primary attack: 0 empty, 1 broken weapon, 2 NonUsable, 3 Eatable/PlaceablePrefab, -1 unsafe/active tool.
    private static int BareHandSlotKind(ContainedObjectsBuffer it)
    {
        if (it.objectID == ObjectID.None) return 0;
        var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
        if (info == null) return -1;
        if (PlayerController.ItemIsBroken(it.objectData) && AIHandCapabilities.IsWeapon(info.objectType.ToString())) return 1;
        if (info.objectType == ObjectType.NonUsable) return 2;
        if (info.objectType == ObjectType.Eatable || info.objectType == ObjectType.PlaceablePrefab) return 3;
        return -1;
    }

    // True when hotbar slot holds an empty or primary-attack-safe item that executes a bare-hand punch.
    public static bool IsBareHandSlot(World server, Entity player, int slot)
    {
        var em = server.EntityManager;
        if (slot < 0 || slot >= 10 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        return slot < buf.Length && BareHandSlotKind(buf[slot]) >= 0;
    }

    // Scans hotbar 0..9 once for an empty hand slot (preferring held) and the safest full-bag punch fallback.
    private static void ScanBareHandSlots(DynamicBuffer<ContainedObjectsBuffer> buf, int held, int keepRangedSlot, out int emptySlot, out int fallbackSlot)
    {
        emptySlot = -1;
        fallbackSlot = -1;
        int hotEnd = Math.Min(10, buf.Length);
        if (held >= 0 && held < hotEnd && held != keepRangedSlot && buf[held].objectID == ObjectID.None)
        {
            emptySlot = held;
            return;
        }
        int bestKind = int.MaxValue;
        for (int i = 0; i < hotEnd; i++)
        {
            if (i == keepRangedSlot) continue;
            int k = BareHandSlotKind(buf[i]);
            if (k == 0)
            {
                emptySlot = i;
                return;
            }
            if (k > 0 && (k < bestKind || (k == bestKind && i == held)))
            {
                bestKind = k;
                fallbackSlot = i;
            }
        }
    }

    // Read-only lookup for a hotbar slot usable for bare-hand combat without moving items.
    public static int PeekBareHand(World server, Entity player, int keepRangedSlot = -1)
    {
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int held = AIBody.HeldHotbarSlot(em, player);
        ScanBareHandSlots(buf, held, keepRangedSlot, out int emptySlot, out int fallbackSlot);
        if (emptySlot >= 0) return emptySlot;
        int end = AIBody.MainEnd(em, player, buf.Length);
        int freed = AIBody.PeekFreeHand(em, player, buf, end, out _, keepRangedSlot);
        return freed >= 0 ? freed : fallbackSlot;
    }

    // Secures a hotbar slot for bare-hand combat: empty slot, freeing one via AIBody.FreeHand, or safe full-bag fallback.
    public static int PickBareHand(World server, Entity player, int keepRangedSlot, out string name)
    {
        name = "";
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int held = AIBody.HeldHotbarSlot(em, player);
        ScanBareHandSlots(buf, held, keepRangedSlot, out int emptySlot, out int fallbackSlot);
        if (emptySlot >= 0) { name = "맨손"; return emptySlot; }
        int end = AIBody.MainEnd(em, player, buf.Length);
        int freed = AIBody.FreeHand(em, player, buf, end, out _, out _, keepRangedSlot);
        int picked = freed >= 0 ? freed : fallbackSlot;
        if (picked >= 0) { name = "맨손"; return picked; }
        return -1;
    }

    // ---- the carried items (hotbar 0-9 and the main bag) that are weapons or tools, one entry per slot
    public static List<CombatArm> Read(World server, Entity player, CombatScriptState st, bool hotbarOnly = false)
    {
        var res = new List<CombatArm>();
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = hotbarOnly ? Math.Min(10, buf.Length) : AIBody.MainEnd(em, player, buf.Length);
        var P = CombatScriptParams.Default;
        for (int k = 0; k < end; k++)
        {
            var it = buf[k];
            if (it.objectID == ObjectID.None) continue;
            var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
            if (info == null) continue;
            string type = info.objectType.ToString();
            if (!AIHandCapabilities.IsWeapon(type) && !AICombatDecide.DamagingTool(type)) continue;
            var a = new CombatArm { Slot = k, Id = it.objectID.ToString(), Type = type, Broken = PlayerController.ItemIsBroken(it.objectData) };
            if (AICombatDecide.MeleeArm(type, a.Broken))
            {
                if (AIVitals.WeaponData(server, it.objectID, out int d, out _, it.variation)) a.Base = d;
                a.HasStats = AIVitals.HitStats(AIVitals.HitKey(it.objectID, false), out a.StatsPerHit, out _);
                float cd = AIMotion.CooldownOf(it.objectID);
                a.SwingSeconds = cd > 0f ? cd : P.SwingSeconds;
                if (st != null && k == st.MeleeSlot)
                {
                    a.Current = true;
                    if (st.MyHitN > 0
                        && string.Equals(st.MyHitWeaponId, a.Id, StringComparison.Ordinal)
                        && st.MyHitWeaponVar == it.variation)
                    {
                        a.SeenSum = st.MyHitSum;
                        a.SeenN = st.MyHitN;
                    }
                }
            }
            res.Add(a);
        }
        return res;
    }

    // Reads target DamageReductionCD into CombatDealtIn (single source across melee pick, boss combat, and summon gates).
    private static void FillReduction(World server, Entity target, ref CombatDealtIn di)
    {
        try
        {
            var em = server.EntityManager;
            if (target != Entity.Null && em.Exists(target) && em.HasComponent<DamageReductionCD>(target))
            {
                var dr = em.GetComponentData<DamageReductionCD>(target);
                di.HasReduction = true;
                di.Reduction = dr.reduction;
                di.MaxPerHit = dr.maxDamagePerHit;
                di.MinPerHit = dr.minDamagePerHit;
            }
        }
        catch { }
    }

    internal static CombatDealtIn ReductionOf(World server, Entity target, bool capWindow = false)
    {
        var di = new CombatDealtIn { CapWindow = capWindow };
        FillReduction(server, target, ref di);
        return di;
    }

    // the target's damage reduction (R11) as the pick reckons through it
    internal static CombatDealtIn ReductionOf(World server, AICombatSense.Foe foe)
    {
        var di = new CombatDealtIn { CapWindow = foe != null && AICombatCommit.HasCapWindow(foe.Id.ToString()) };
        FillReduction(server, foe != null ? foe.E : Entity.Null, ref di);
        return di;
    }

    // ---- the weapon decision point (Core/AICombatDecide.PickWeapon): the slot (10.. = in the bag), -1 none
    public static int Pick(World server, Entity player, AICombatSense.Foe foe, CombatScriptState st, float now, out string name, out string why, out string list, bool hotbarOnly = false)
    {
        name = ""; why = ""; list = "";
        var arms = Read(server, player, st, hotbarOnly);
        var me = AICombatRules.MyEffects(server, player, now);
        var red = ReductionOf(server, foe);
        int foeHp = foe != null ? foe.Hp : 0;
        var P = CombatScriptParams.Default;
        int k = AICombatDecide.PickWeapon(arms, foeHp, me, red, P, out why, AIGearSets.WeaponNow);
        list = AICombatDecide.ArmsText(arms, foeHp, me, red, P);
        if (k < 0) return -1;
        name = arms[k].Id;
        return arms[k].Slot;
    }

    // At the take (the hook's heavy observation): the pick, with one line. The body moves a bag pick into the hotbar.
    public static int PickAtTake(World server, Entity player, Entity held, CombatScriptState st, float now, out string name)
    {
        AICombatSense.Cur.By.TryGetValue(held, out var foe);
        st.MeleeSlot = -1;   // nothing is held yet: no candidate is "the current one"
        int slot = Pick(server, player, foe, st, now, out name, out string why, out string list);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{st.FightN} pick={(slot >= 0 ? $"slot{slot}:{name}{(slot >= 10 ? "(bag: into the hotbar when the body starts)" : "")}" : "none")} why='{why}' foeHp={(foe != null ? foe.Hp : -1)} candidates=[{list}]");
        return slot;
    }

    // whether the item in `slot` is a melee candidate now (unbroken melee weapon / tool); broken / id say what is there
    public static bool IsArm(World server, Entity player, int slot, out bool broken, out string id)
    {
        broken = false; id = "";
        var em = server.EntityManager;
        if (slot < 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot >= buf.Length || buf[slot].objectID == ObjectID.None) return false;
        id = buf[slot].objectID.ToString();
        var info = PugDatabase.GetObjectInfo(buf[slot].objectID, buf[slot].variation);
        if (info == null) return false;
        broken = PlayerController.ItemIsBroken(buf[slot].objectData);
        return AICombatDecide.MeleeArm(info.objectType.ToString(), broken);
    }

    // P1a (전투 전종 설계 3.5.1-2 ⑥): my weapon's item level — the slot's (the fight's weapon), else the highest of the hotbar's melee
    // arms; 0 when none is read
    public static int GearLevel(World server, Entity player, int slot)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return 0;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
            if (slot >= 0 && slot < buf.Length && buf[slot].objectID != ObjectID.None) { int l = AIExperience.ItemLevel(buf[slot].objectData); if (l > 0) return l; }
            int best = 0;
            for (int k = 0; k < Math.Min(10, buf.Length); k++)
                if (IsArm(server, player, k, out _, out _)) best = Math.Max(best, AIExperience.ItemLevel(buf[k].objectData));
            return best;
        }
        catch { return 0; }
    }

    // 2b 실기 중-2: what one slot holds — its ObjectID (as int), variation and amount (a weapon's / tool's amount is its
    // durability); 0 / 0 / 0 for an empty slot or none (Core/AICombatDecide.HeldReplaced compares two of these)
    public static void SlotItem(World server, Entity player, int slot, out int id, out int variation, out int amount)
    {
        id = 0; variation = 0; amount = 0;
        var em = server.EntityManager;
        if (slot < 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (slot >= buf.Length || buf[slot].objectID == ObjectID.None) return;
        id = (int)buf[slot].objectID; variation = buf[slot].variation; amount = buf[slot].amount;
    }

    // 2b 실기 중-2: where a broken item of this id is now (hotbar or bag, not `notSlot`) — after the game's swap the broken one
    // sits in the slot the spare came from. -1: none found.
    public static int BrokenOf(World server, Entity player, int id, int notSlot)
    {
        var em = server.EntityManager;
        if (id == 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        for (int k = 0; k < end; k++)
            if (k != notSlot && (int)buf[k].objectID == id && PlayerController.ItemIsBroken(buf[k].objectData)) return k;
        return -1;
    }

    // 검수 낮-1 (2026-11-16): how many broken items of this id are carried (hotbar or bag, not `notSlot`) — KeepWeapon counts
    // them while the held one may break, so the game's swap of a spare as worn as the held one (no durability rise) is seen
    // 검수 새-1 (2026-11-16): SpareCount, the unbroken ones of this id carried the same way — the game's swap takes one of them
    // (the broken one goes into its slot); a broken one picked up does not
    public static int BrokenCount(World server, Entity player, int id, int notSlot) => SameIdCount(server, player, id, notSlot, true);
    public static int SpareCount(World server, Entity player, int id, int notSlot) => SameIdCount(server, player, id, notSlot, false);
    private static int SameIdCount(World server, Entity player, int id, int notSlot, bool broken)
    {
        var em = server.EntityManager;
        if (id == 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length), n = 0;
        for (int k = 0; k < end; k++)
            if (k != notSlot && (int)buf[k].objectID == id && PlayerController.ItemIsBroken(buf[k].objectData) == broken) n++;
        return n;
    }

    // another melee candidate than `notSlot`, hotbar or bag (the escape row 'weapon-broken')
    public static bool Spare(World server, Entity player, int notSlot)
    {
        foreach (var a in Read(server, player, null)) if (a.Slot != notSlot && AICombatDecide.MeleeArm(a.Type, a.Broken)) return true;
        return false;
    }

    private static readonly Dictionary<ObjectType, byte> _usableTypeCache = new Dictionary<ObjectType, byte>();

    private static byte UsableTypeOf(ObjectType ot)
    {
        if (_usableTypeCache.TryGetValue(ot, out byte kind)) return kind;
        string s = ot.ToString();
        kind = AICombatDecide.MeleeArm(s, broken: false) ? (byte)1
            : s == "RangeWeapon" ? (byte)2
            : (byte)0;
        _usableTypeCache[ot] = kind;
        return kind;
    }

    // Zero-allocation check for whether the hotbar or main bag carries at least one unbroken melee or ranged weapon candidate.
    public static bool HasAnyUsableWeapon(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        var P = CombatScriptParams.Default;
        for (int k = 0; k < end; k++)
        {
            var it = buf[k];
            if (it.objectID == ObjectID.None || PlayerController.ItemIsBroken(it.objectData)) continue;
            var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
            if (info == null) continue;
            byte kind = UsableTypeOf(info.objectType);
            if (kind == 1) return true;
            if (kind == 2)
            {
                var a = RangedKind(server, it.objectID, it.variation, "RangeWeapon");
                a.Slot = k;
                a.Broken = false;
                a.Durability = it.amount;
                if (AICombatFire.RangedOk(a, out _) && !AICombatFire.Worn(a, P)) return true;
            }
        }
        return false;
    }

    // 원거리 R1 (design-2c 3.1, 전투 전종 설계 4.2): a ranged CANDIDATE, hotbar or bag (Core/AICombatFire.RangedOk, not worn) — the
    // category's ② and the take's ranged weapon; a magic weapon / mortar / tome alone is no candidate (④: no weapon, runs away)
    public static bool Ranged(World server, Entity player, out string what)
    {
        what = "";
        var P = CombatScriptParams.Default;
        foreach (var a in ReadRanged(server, player)) if (AICombatFire.RangedOk(a, out _) && !AICombatFire.Worn(a, P)) { what = $"slot{a.Slot}:{a.Id}({a.Type})"; return true; }
        return false;
    }
    // 원거리 R1: another unbroken distance weapon that is no candidate (④ magic only: the line says so; it still runs away)
    public static bool OddArm(World server, Entity player)
    {
        foreach (var a in Read(server, player, null)) if (AICombatDecide.OtherArm(a.Type, a.Broken)) return true;
        return false;
    }

    // ---- 원거리 R1: the carried RangeWeapon items (hotbar 0-9 and the bag) with their prefab's components (read once per kind)
    static readonly Dictionary<(ObjectID, int), CombatRangedArm> _rangedKind = new Dictionary<(ObjectID, int), CombatRangedArm>();
    public static List<CombatRangedArm> ReadRanged(World server, Entity player)
    {
        var res = new List<CombatRangedArm>();
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        for (int k = 0; k < end; k++)
        {
            var it = buf[k];
            if (it.objectID == ObjectID.None) continue;
            var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
            if (info == null || !AIHandCapabilities.IsDistanceWeapon(info.objectType.ToString())) continue;
            var a = RangedKind(server, it.objectID, it.variation, info.objectType.ToString());
            a.Slot = k; a.Broken = PlayerController.ItemIsBroken(it.objectData); a.Durability = it.amount;
            if (AIVitals.WeaponData(server, it.objectID, out int dmg, out float cd, it.variation)) { a.Damage = dmg; if (cd > 0f) a.Cooldown = cd; }
            res.Add(a);
        }
        return res;
    }
    // every ranged weapon of the game that is a candidate and stays after a shot (Core/AICombatFire RangedOk, Stays); made once
    static List<string> _shootable;
    internal static List<string> Shootable(World server)
    {
        if (_shootable != null) return _shootable;
        var l = new List<string>();
        foreach (ObjectID id in Enum.GetValues(typeof(ObjectID)))
        {
            var info = id == ObjectID.None ? null : PugDatabase.GetObjectInfo(id, 0);
            if (info == null || info.objectType != ObjectType.RangeWeapon) continue;
            var a = RangedKind(server, id, 0, ObjectType.RangeWeapon.ToString());
            if (AICombatFire.Stays(a.MaxDurability, info.rarity == Rarity.Legendary) && AICombatFire.RangedOk(a, out _)) l.Add(id.ToString());
        }
        return _shootable = l;
    }
    static CombatRangedArm RangedKind(World server, ObjectID id, int variation, string type)
    {
        if (_rangedKind.TryGetValue((id, variation), out var c)) return c;
        c = new CombatRangedArm { Id = id.ToString(), Type = type };
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                    Entity p = PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
                    if (p == Entity.Null) p = PugDatabase.GetPrimaryPrefabEntity(id, bank, 0);
                    if (p != Entity.Null)
                    {
                        c.Read = true;
                        c.Mana = em.HasComponent<ConsumesManaCD>(p);
                        c.Warmup = em.HasComponent<WarmupCD>(p);
                        if (em.HasComponent<CooldownCD>(p)) c.Cooldown = em.GetComponentData<CooldownCD>(p).cooldown;
                        if (em.HasComponent<DurabilityCD>(p)) c.MaxDurability = em.GetComponentData<DurabilityCD>(p).maxDurability;
                        if (em.HasComponent<RangeWeaponCD>(p))
                        {
                            var rw = em.GetComponentData<RangeWeaponCD>(p);
                            c.Recoil = rw.recoilForce; c.Explosion = rw.explosionSize; c.Extra = rw.extraProjectiles;
                            c.Curved = rw.mortarRaycastToTarget;
                            Entity pr = rw.projectileID != ObjectID.None ? PugDatabase.GetPrimaryPrefabEntity(rw.projectileID, bank, 0) : Entity.Null;
                            if (pr != Entity.Null && (em.HasComponent<MortarProjectileCD>(pr) || em.HasComponent<IndirectProjectileCD>(pr))) c.Curved = true;
                            c.WindupBounce = rw.bounceAtMaxWindup;
                            if (pr != Entity.Null) c.Bend = BendOf(em, pr);
                        }
                        else c.Read = false;   // no RangeWeaponCD: not a projectile weapon this reads
                    }
                }
            }
        }
        catch (Exception e) { c.Read = false; AIPlayerSpikeMod.LogError($"combat script: the ranged weapon {id} could not be read (no candidate)", e); }
        _rangedKind[(id, variation)] = c;
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT ranged kind {id}:{variation} type={type} read={(c.Read ? 1 : 0)} mana={(c.Mana ? 1 : 0)} curved={(c.Curved ? 1 : 0)} bend={(string.IsNullOrEmpty(c.Bend) ? "-" : c.Bend)} windupBounce={(c.WindupBounce ? 1 : 0)} warmup={(c.Warmup ? 1 : 0)} explosion={c.Explosion} recoil={c.Recoil:F2} extra={c.Extra} cooldown={c.Cooldown:0.##} maxDurability={c.MaxDurability} candidate={(AICombatFire.RangedOk(c, out string w) ? 1 : 0)}{(w != "" ? " (" + w + ")" : "")} (원거리 R1, once per kind)");
        return c;
    }
    // 검수 r1-1 I1: what bends or returns a projectile (its prefab), comma separated; "" straight. PingPongProjectileCD is the projectile's
    // settings bag (it may be on a straight one too): only its values count
    static string BendOf(EntityManager em, Entity pr)
    {
        var l = new List<string>();
        if (em.HasComponent<HomingProjectileCD>(pr)) l.Add("homing");
        bool zig = em.HasComponent<ZigZagProjectileCD>(pr), bounce = em.HasComponent<BouncingProjectileCD>(pr) && em.GetComponentData<BouncingProjectileCD>(pr).maxBounceCount > 0, curve = false;
        if (em.HasComponent<PingPongProjectileCD>(pr))
        {
            var pp = em.GetComponentData<PingPongProjectileCD>(pr);
            if (pp.pingPongDuration > 0f) l.Add("pingPong");
            zig |= pp.zigZag; bounce |= pp.maxBounceCount > 0; curve = pp.useSpeedCurve;
        }
        if (zig) l.Add("zigZag");
        if (bounce) l.Add("bounce");
        if (em.HasComponent<GroundBouncableProjectileCD>(pr)) l.Add("groundBounce");
        if (em.HasComponent<ContinouslyDamagingProjectileCD>(pr)) l.Add("continuous");
        if (curve) l.Add("speedCurve");
        return string.Join(",", l);
    }

    // the ranged pick at the take / again (worn, broken): the slot (10.. bag), -1 none; one line
    public static int PickRanged(World server, Entity player, CombatScriptState st, string why, out CombatRangedArm arm, int notSlot = -1)
    {
        arm = default;
        var arms = ReadRanged(server, player);
        var P = CombatScriptParams.Default;
        CombatMyEffects me = default;
        try { me = AICombatRules.MyEffects(server, player, UnityEngine.Time.realtimeSinceStartup); } catch { }
        int k = AICombatFire.PickRanged(arms, in me, P, out string pw, notSlot);
        AIPlayerSpikeMod.Log($"COMBAT-SCRIPT weapon fight=#{st.FightN} ranged={(k >= 0 ? $"slot{arms[k].Slot}:{arms[k].Id}" : "none")} why={why} pick='{pw}' candidates=[{AICombatFire.RangedText(arms, P)}]");
        if (k < 0) return -1;
        arm = arms[k];
        return arms[k].Slot;
    }
    // another ranged candidate than notSlot (no line)
    public static int PickRangedQuiet(World server, Entity player, int notSlot)
    {
        var arms = ReadRanged(server, player);
        CombatMyEffects me = default;
        try { me = AICombatRules.MyEffects(server, player, UnityEngine.Time.realtimeSinceStartup); } catch { }
        int k = AICombatFire.PickRanged(arms, in me, CombatScriptParams.Default, out _, notSlot);
        return k >= 0 ? arms[k].Slot : -1;
    }
    // Direct O(1) single-slot ranged arm read without full bag list allocation (Read false when not a distance weapon).
    public static CombatRangedArm RangedAt(World server, Entity player, int slot)
    {
        if (server == null || !server.IsCreated || slot < 0) return default;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return default;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        if (slot >= end) return default;
        var it = buf[slot];
        if (it.objectID == ObjectID.None) return default;
        var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
        if (info == null) return default;
        string type = info.objectType.ToString();
        if (!AIHandCapabilities.IsDistanceWeapon(type)) return default;
        var a = RangedKind(server, it.objectID, it.variation, type);
        a.Slot = slot;
        a.Broken = PlayerController.ItemIsBroken(it.objectData);
        a.Durability = it.amount;
        if (AIVitals.WeaponData(server, it.objectID, out int dmg, out float cd, it.variation)) { a.Damage = dmg; if (cd > 0f) a.Cooldown = cd; }
        return a;
    }

    // Reads cached player condition effects and O(1) direct melee/ranged slot data for boss combat DPS evaluation.
    public static BossWeaponReadContext ReadBossWeaponContext(World server, Entity player, int meleeSlot, int rangedSlot, float now)
    {
        var ctx = new BossWeaponReadContext();
        if (server == null || !server.IsCreated || player == Entity.Null) return ctx;
        try { ctx.Effects = AICombatRules.MyEffects(server, player, now); }
        catch { ctx.Effects = default; }

        try
        {
            var em = server.EntityManager;
            if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return ctx;
            var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);

            if (meleeSlot >= 0 && meleeSlot < buf.Length)
            {
                var it = buf[meleeSlot];
                if (it.objectID != ObjectID.None && !PlayerController.ItemIsBroken(it.objectData))
                {
                    var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
                    if (info != null)
                    {
                        string type = info.objectType.ToString();
                        if (AICombatDecide.MeleeArm(type, false)
                            && AIVitals.WeaponData(server, it.objectID, out int dmg, out float cd, it.variation)
                            && dmg > 0)
                        {
                            int maxDur = AIGearState.MaxDurability(it);
                            ctx.MeleeBaseDmg = AIGearWear.WeaponDamage(dmg, it.amount, maxDur);
                            ctx.MeleeCooldown = cd > 0f ? cd : AIMotion.CooldownOf(it.objectID);
                            ctx.MeleeIsMiningTool = AIHandCapabilities.IsMiningTool(type);
                            ctx.MeleeWorking = ctx.MeleeBaseDmg > 0;
                        }
                    }
                }
            }

            if (rangedSlot >= 0 && rangedSlot < buf.Length)
            {
                var it = buf[rangedSlot];
                if (it.objectID != ObjectID.None && !PlayerController.ItemIsBroken(it.objectData))
                {
                    var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
                    if (info != null)
                    {
                        string type = info.objectType.ToString();
                        if (AIHandCapabilities.IsDistanceWeapon(type))
                        {
                            var a = RangedKind(server, it.objectID, it.variation, type);
                            a.Slot = rangedSlot;
                            a.Broken = false;
                            a.Durability = it.amount;
                            if (AICombatFire.RangedOk(in a, out _) && !AICombatFire.Worn(in a, CombatScriptParams.Default)
                                && AIVitals.WeaponData(server, it.objectID, out int dmg, out float cd, it.variation)
                                && dmg > 0)
                            {
                                ctx.RangedBaseDmg = AIGearWear.WeaponDamage(dmg, it.amount, a.MaxDurability);
                                ctx.RangedCooldown = cd > 0f ? cd : a.Cooldown;
                                ctx.RangedWorking = ctx.RangedBaseDmg > 0;
                            }
                        }
                    }
                }
            }
        }
        catch { }

        return ctx;
    }

    // Read-only lookup for the strongest unbroken single-tile mining tool (Sledge excluded) usable without displacing kept weapon slots.
    internal static bool PeekPick(World server, Entity player, int keepMeleeSlot, int keepRangedSlot, out int slot, out int estDamage)
    {
        slot = -1; estDamage = 0;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        int held = AIBody.HeldHotbarSlot(em, player);
        bool bagRoomChecked = false, hasBagRoom = false;
        int bestSlot = -1, bestDmg = 0;
        for (int k = 0; k < end; k++)
        {
            var it = buf[k];
            if (it.objectID == ObjectID.None || PlayerController.ItemIsBroken(it.objectData)) continue;
            var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
            if (info == null) continue;
            string type = info.objectType.ToString();
            if (!AIGuardBreach.CanUseToolForBreach(type, it.objectID.ToString())) continue;
            if (k >= 10)
            {
                if (!bagRoomChecked)
                {
                    bagRoomChecked = true;
                    var bar = ReadHotbarSlots(server, player, buf);
                    hasBagRoom = AICombatDecide.HotbarRoom(bar, keepMeleeSlot, keepRangedSlot, held, -1) >= 0
                        || AIHotbarPinGame.CanBorrowHotbarSlot(server, player, buf, keepMeleeSlot, keepRangedSlot, held, true);
                }
                if (!hasBagRoom) continue;
            }
            int dmg = k == held
                ? AIWallData.EstimateMiningDamage(server, player, out _)
                : (AITunnel.KnownBonus(server, it.objectID, it.variation, out int bonus, out _) ? AIHandCapabilities.Gross(AIMiningData.Bare, bonus) : AIMiningData.Bare);
            if (dmg > bestDmg || (dmg == bestDmg && k < 10 && bestSlot >= 10))
            {
                bestDmg = dmg;
                bestSlot = k;
            }
        }
        if (bestSlot < 0) return false;
        slot = bestSlot;
        estDamage = bestDmg;
        return true;
    }

    private static List<CombatSlotItem> ReadHotbarSlots(World server, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf)
    {
        int pinnedMask = AIHotbarPinGame.ProtectedMask(server, player, buf);
        var bar = new List<CombatSlotItem>(10);
        for (int i = 0; i < 10 && i < buf.Length; i++)
        {
            var it = new CombatSlotItem { Empty = buf[i].objectID == ObjectID.None };
            it.Pinned = (pinnedMask & (1 << i)) != 0;
            if (!it.Empty)
            {
                var info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
                string type = info != null ? info.objectType.ToString() : "";
                it.Arm = info != null && (AIHandCapabilities.IsHandTool(type, buf[i].objectID.ToString()) || AICombatDecide.DamagingTool(type));
                it.Weapon = info != null && AIHandCapabilities.IsWeapon(type);
                it.Gear = info != null && AIHandCapabilities.IsGearKind(type);
                it.Broken = PlayerController.ItemIsBroken(buf[i].objectData);
            }
            bar.Add(it);
        }
        return bar;
    }

    private static void NoteSlotSwap(int hot, ContainedObjectsBuffer a, int from, ContainedObjectsBuffer b)
        => AIMaintenance.NoteSwap(hot, a, from, b);

    // ---- one bag slot into the hotbar, as a player drags it (the slots' contents are swapped, the way AIBody's weapon swap
    // does): the slot is Core's AICombatDecide.HotbarRoom (prefer → empty → last plain slot → last broken weapon / tool;
    // never keep / keep2, the held slot or gear). A hotbar slot is returned as it is. -1: no room.
    public static int ToHotbar(World server, Entity player, int from, int keep, int prefer, out string swap, int keep2 = -1)
        => ToHotbarCore(server, player, from, keep, prefer, out swap, keep2, allowBorrowPinned: true);

    public static int ToHotbarNoBorrow(World server, Entity player, int from, int keep, int prefer, out string swap, int keep2 = -1)
        => ToHotbarCore(server, player, from, keep, prefer, out swap, keep2, allowBorrowPinned: false);

    private static int ToHotbarCore(World server, Entity player, int from, int keep, int prefer, out string swap, int keep2, bool allowBorrowPinned)
    {
        swap = "";
        var em = server.EntityManager;
        if (from < 0 || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return -1;
        if (from < 10) return from;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        if (from >= buf.Length || buf[from].objectID == ObjectID.None) return -1;
        int held = AIBody.HeldHotbarSlot(em, player);
        var bar = ReadHotbarSlots(server, player, buf);
        if (prefer >= 0 && prefer < bar.Count && bar[prefer].Pinned && bar[prefer].Broken
            && buf[prefer].objectID == buf[from].objectID && !PlayerController.ItemIsBroken(buf[from].objectData))
        {
            var same = bar[prefer]; same.Pinned = false; bar[prefer] = same;
        }
        int hot = AICombatDecide.HotbarRoom(bar, keep, keep2, held, prefer);
        if (hot < 0)
        {
            if (!allowBorrowPinned || !AIHotbarPinGame.TryBorrowHotbarSlot(server, player, buf, from, keep, keep2,
                held, true, "combat-arms", out hot)) return -1;
            swap = $"borrowed hotbar slot {hot} for bag slot {from}";
            return hot;
        }
        var a = buf[hot]; var b = buf[from];
        AIQuickStack.SwapSlots(em, player, buf, hot, from);
        NoteSlotSwap(hot, a, from, b);
        swap = $"moved {b.objectID} from bag slot {from} into hotbar slot {hot} ({(a.objectID == ObjectID.None ? "it was empty" : a.objectID + " went to slot " + from)})";
        return hot;
    }

    // Moves a bag food slot into a temporarily borrowed hotbar slot when HotbarRoom finds no room.
    public static int ToHotbarTempEat(World server, Entity player, int from, int keep, int keep2, out InventoryStamp displacedStamp, out string swap)
        => ToHotbarTemp(server, player, from, keep, keep2, false, out displacedStamp, out swap);

    public static int ToHotbarTempTool(World server, Entity player, int from, int keep, int keep2, out InventoryStamp displacedStamp, out string swap)
        => ToHotbarTemp(server, player, from, keep, keep2, true, out displacedStamp, out swap);

    private static bool TryTempBuffer(World server, Entity player, out DynamicBuffer<ContainedObjectsBuffer> buf, out string note)
    {
        buf = default;
        if (server == null || !server.IsCreated) { note = "no-world"; return false; }
        var em = server.EntityManager;
        if (player == Entity.Null || !em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) { note = "no-player"; return false; }
        buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        note = "";
        return true;
    }

    private static void SwapTempSlots(EntityManager em, Entity player, DynamicBuffer<ContainedObjectsBuffer> buf, int hot, int bag)
    {
        var a = buf[hot]; var b = buf[bag];
        AIQuickStack.SwapSlots(em, player, buf, hot, bag);
        NoteSlotSwap(hot, a, bag, b);
    }

    private static int ToHotbarTemp(World server, Entity player, int from, int keep, int keep2, bool tool,
        out InventoryStamp displacedStamp, out string swap)
    {
        displacedStamp = default;
        swap = "";
        if (from < 0 || !TryTempBuffer(server, player, out var buf, out _)) return -1;
        if (from < 10) return from;
        if (from >= buf.Length || buf[from].objectID == ObjectID.None) return -1;
        var em = server.EntityManager;
        int held = AIBody.HeldHotbarSlot(em, player);
        var bar = ReadHotbarSlots(server, player, buf);
        int hot = tool ? AICombatDecide.HotbarRoom(bar, keep, keep2, held, -1) : -1;
        if (hot < 0) hot = AICombatDecide.HotbarTempEatRoom(bar, keep, keep2, held);
        if (hot < 0) return -1;
        var a = buf[hot]; var b = buf[from];
        displacedStamp = AIInventory.Stamp(a);
        SwapTempSlots(em, player, buf, hot, from);
        swap = $"temp-{(tool ? "tool" : "eat")} {b.objectID} bag{from}<->hot{hot} ({a.objectID})";
        return hot;
    }

    // Read-only hotbar staging check matching ToHotbar and ToHotbarTempEat slot protection.
    public static bool CanStageToHotbar(World server, Entity player, int from, int keep, int keep2 = -1)
    {
        if (server == null || !server.IsCreated || from < 0) return false;
        if (from < 10) return true;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return false;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        if (from >= buf.Length || buf[from].objectID == ObjectID.None) return false;
        int held = AIBody.HeldHotbarSlot(em, player);
        var bar = ReadHotbarSlots(server, player, buf);
        return AICombatDecide.HotbarRoom(bar, keep, keep2, held, -1) >= 0
            || AICombatDecide.HotbarTempEatRoom(bar, keep, keep2, held) >= 0;
    }

    // Restores a temporarily displaced hotbar item after verifying both slots via InventoryStamp.
    public static bool RestoreTempEatSlot(World server, Entity player, int hotbarSlot, int bagSlot, in InventoryStamp expectedDisplaced, ObjectID foodId, int foodVar, out string note)
        => RestoreTempSlot(server, player, hotbarSlot, bagSlot, expectedDisplaced, foodId, foodVar, false, out note);

    public static bool RestoreTempToolSlot(World server, Entity player, int hotbarSlot, int bagSlot, in InventoryStamp expectedDisplaced, ObjectID toolId, int toolVar, out string note)
        => RestoreTempSlot(server, player, hotbarSlot, bagSlot, expectedDisplaced, toolId, toolVar, true, out note);

    private static bool RestoreTempSlot(World server, Entity player, int hotbarSlot, int bagSlot,
        in InventoryStamp expectedDisplaced, ObjectID id, int variation, bool tool, out string note)
    {
        if (!TryTempBuffer(server, player, out var buf, out note)) return false;
        if (hotbarSlot < 0 || hotbarSlot >= 10 || hotbarSlot >= buf.Length || bagSlot < 10 || bagSlot >= buf.Length)
        {
            note = "slot-range";
            return false;
        }
        var curBag = AIInventory.Stamp(buf[bagSlot]);
        var curHot = AIInventory.Stamp(buf[hotbarSlot]);
        if (tool)
        {
            // A broken hoe can be replaced in the same slot by a different grade.
            bool hotIsSameToolType = AIInventory.Info(buf[hotbarSlot])?.objectType == ObjectType.Hoe;
            if (!AICombatDecide.TempToolRestoreOk(curBag, expectedDisplaced, curHot, (int)id, variation, hotIsSameToolType, out note)) return false;
        }
        else if (!AICombatDecide.TempEatRestoreOk(curBag, expectedDisplaced, curHot, (int)id, variation, out note)) return false;
        SwapTempSlots(server.EntityManager, player, buf, hotbarSlot, bagSlot);
        note = $"restored {(ObjectID)expectedDisplaced.Id} bag{bagSlot}->hot{hotbarSlot}";
        return true;
    }

    // ---- the eat (the user's no-waste rule): the healing foods on hand, one entry per kind (its first slot, hotbar first),
    // each with its FULL heal by the game's rules (Core/AICombatDecide.FoodHeal over the food's consumed conditions —
    // GivesConditionsWhenConsumedBuffer through AIItems.ConsumedConditions, raw values; a cooked dish's conditions are in its
    // variation, which ConsumedConditions reads per variation). A food whose own effects lower health is left out.
    // effectivenessPct: the heal-over-time multiplier's % (ConditionEffect 105, extraction R20; 0 normally).
    public static List<CombatFood> Foods(World server, Entity player, int maxHp, float effectivenessPct)
    {
        var res = new List<CombatFood>();
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        int end = AIBody.MainEnd(em, player, buf.Length);
        bool poisoned = IsPoisonedHealingReduced(server, player);
        var seenIdx = new Dictionary<long, int>();
        for (int k = 0; k < end; k++)
        {
            var it = buf[k];
            if (it.objectID == ObjectID.None) continue;
            long key = ((long)it.objectID << 16) | (uint)(it.variation & 0xffff);
            if (seenIdx.TryGetValue(key, out int existingIdx))
            {
                if (existingIdx >= 0)
                {
                    var prev = res[existingIdx];
                    prev.Amount += Math.Max(1, it.amount);
                    res[existingIdx] = prev;
                }
                continue;
            }
            var info = PugDatabase.GetObjectInfo(it.objectID, it.variation);
            if (info == null || info.objectType != ObjectType.Eatable) { seenIdx[key] = -1; continue; }
            var conds = GameConds(server, player, it.objectID, it.variation, out string skip);
            if (conds == null)
            {
                seenIdx[key] = -1;
                if (_skipSaid.Add(it.objectID + ":" + it.variation)) AIPlayerSpikeMod.Log($"COMBAT-SCRIPT eat food {it.objectID}:{it.variation} left out of the eat candidates: {skip}");
                continue;
            }
            bool hot = false, hurts = false;
            foreach (var c in conds)
            {
                if ((c.id == "HealOverTime" || c.id == "HealOverTimePercentage") && c.value > 0) hot = true;
                if (c.value < 0 && (c.id == "HealthAddition" || c.id == "HealthAdditionPercentage" || c.id == "HealOverTime")) hurts = true;
            }
            if (hurts) { seenIdx[key] = -1; continue; }
            int heal = AICombatDecide.FoodHeal(conds, maxHp, effectivenessPct, CombatScriptParams.Default.EatHotExtraTicks, poisoned);
            if (heal <= 0) { seenIdx[key] = -1; continue; }
            seenIdx[key] = res.Count;
            res.Add(new CombatFood
            {
                Slot = k,
                Id = it.objectID.ToString(),
                Variation = it.variation,
                Heal = heal,
                HealsOverTime = hot,
                Medicine = StepHealRule.IsMedicine(it.objectID.ToString(), true, AIFood.HungerAdd(server, it.objectID, it.variation)),
                Amount = Math.Max(1, it.amount),
            });
        }
        return res;
    }

    // Returns remaining seconds on the shared healing potion cooldown timer, or 0 when ready/unavailable.
    public static float HealingPotionCooldownLeft(World server, Entity player)
    {
        if (server == null || !server.IsCreated || player == Entity.Null) return 0f;
        try
        {
            if (!AIMotion.TryServerTick(server, out var tick)) return 0f;
            uint rate = AIMotion.TickRate(server);
            if (rate == 0) return 0f;
            var em = server.EntityManager;
            if (!em.Exists(player) || !em.HasBuffer<SyncedPlayerSharedCooldownTimersCD>(player)) return 0f;
            var b = em.GetBuffer<SyncedPlayerSharedCooldownTimersCD>(player, true);
            int idx = (int)SyncedSharedCooldownType.HealingPotion;
            if (idx < 0 || idx >= b.Length) return 0f;
            var t = b[idx].cooldown;
            if (!t.isRunning) return 0f;
            int rem = (int)t.targetTicks - t.GetElapsedTicks(tick);
            return rem > 0 ? rem / (float)rate : 0f;
        }
        catch { return 0f; }
    }

    public static void ReadHoeCooldown(World server, Entity player, out uint startTick, out float cooldownLeft)
    {
        startTick = 0;
        cooldownLeft = 0f;
        if (server == null || !server.IsCreated || player == Entity.Null) return;
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasBuffer<SyncedPlayerSharedCooldownTimersCD>(player)) return;
        if (!AIMotion.TryServerTick(server, out var tick)) return;
        uint rate = AIMotion.TickRate(server);
        var timers = em.GetBuffer<SyncedPlayerSharedCooldownTimersCD>(player, true);
        int idx = (int)SyncedSharedCooldownType.HoeSlot;
        if (idx >= timers.Length) return;
        var timer = timers[idx].cooldown;
        startTick = timer.startTick.SerializedData;
        if (timer.isRunning && rate > 0)
            cooldownLeft = Math.Max(0, (int)timer.targetTicks - timer.GetElapsedTicks(tick)) / (float)rate;
    }

    // Returns true when live Poisoned reduces all healing (instant and over-time) to 25% without poison immunity.
    public static bool IsPoisonedHealingReduced(World server, Entity player)
    {
        try
        {
            return EntityUtility.GetConditionValue(ConditionID.Poisoned, player, server) > 0
                && EntityUtility.GetConditionValue(ConditionID.ImmuneToPoison, player, server) == 0;
        }
        catch { return false; }
    }

    // Returns the heal-over-time effectiveness modifier (%) from IncreasedHealthRegenEffectiveness.
    public static float HealEffectiveness(World server, Entity player)
    {
        if (!CombatScriptParams.Default.EatHealEffectiveness) return 0f;
        try { return EntityUtility.GetConditionValue(ConditionID.IncreasedHealthRegenEffectiveness, player, server); }
        catch { return 0f; }
    }

    // 재확인 S7: the conditions eating this food gives, as GetConditionsOnConsume makes them (null + why when a part cannot be
    // read). Cached per (id, variation) — a cooked dish's variation holds its two ingredients; the player's
    // LongerCookedFoodBuffs is read each time (gear can change it).
    static readonly HashSet<string> _skipSaid = new HashSet<string>(StringComparer.Ordinal);
    static readonly Dictionary<(ObjectID, int), (bool cooked, List<(string, int, float)> food, List<(string, int, float)> a, List<(string, int, float)> b, float rarity, bool both, string skip)> _gameConds = new Dictionary<(ObjectID, int), (bool, List<(string, int, float)>, List<(string, int, float)>, List<(string, int, float)>, float, bool, string)>();
    public static List<(string id, int value, float duration)> GameConds(World server, Entity player, ObjectID id, int variation, out string skip)
    {
        skip = "";
        if (!_gameConds.TryGetValue((id, variation), out var g)) _gameConds[(id, variation)] = g = ReadConds(server, id, variation);
        if (g.skip != "") { skip = g.skip; return null; }
        if (!g.cooked) return g.food;
        float longer = 0f;
        try { longer = EntityUtility.GetConditionValue(ConditionID.LongerCookedFoodBuffs, player, server); } catch (Exception e) { skip = "LongerCookedFoodBuffs not read: " + e.Message; return null; }
        return AICombatDecide.CookedConditions(new[] { g.food, g.a, g.b }, g.rarity, g.both, longer, c => c.EndsWith("Permanent", StringComparison.Ordinal));
    }
    static (bool, List<(string, int, float)>, List<(string, int, float)>, List<(string, int, float)>, float, bool, string) ReadConds(World server, ObjectID id, int variation)
    {
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return (false, null, null, null, 1f, false, "no database bank");
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
                if (prefab == Entity.Null) return (false, null, null, null, 1f, false, "no prefab");
                bool cooked = em.HasComponent<CookedFoodCD>(prefab);
                if (!cooked) return (false, Of(em, prefab, false), null, null, 1f, false, "");
                ObjectID p = CookedFoodCD.GetPrimaryIngredientFromVariation(variation), s2 = CookedFoodCD.GetSecondaryIngredientFromVariation(variation);
                var rar = PugDatabase.GetEntityObjectInfo(id, bank).rarity;
                float rarity = rar == Rarity.Rare ? 1.25f : rar == Rarity.Epic ? 1.5f : 1f;
                bool both = CookedFoodCD.IngredientShouldBePrimary(p) && CookedFoodCD.IngredientShouldBePrimary(s2);
                var la = Of(em, PugDatabase.GetPrimaryPrefabEntity(p, bank, 0), true);
                var lb = Of(em, PugDatabase.GetPrimaryPrefabEntity(s2, bank, 0), true);
                return (true, Of(em, prefab, true), la, lb, rarity, both, "");
            }
        }
        catch (Exception e) { return (false, null, null, null, 1f, false, "read failed: " + e.GetType().Name + " " + e.Message); }
    }
    // a prefab's consumed conditions, raw (conditionData) or cooked (conditionDataWhenCooked); none → empty
    static List<(string, int, float)> Of(EntityManager em, Entity prefab, bool cooked)
    {
        var l = new List<(string, int, float)>();
        if (prefab == Entity.Null || !em.HasBuffer<GivesConditionsWhenConsumedBuffer>(prefab)) return l;
        var b = em.GetBuffer<GivesConditionsWhenConsumedBuffer>(prefab, true);
        for (int i = 0; i < b.Length; i++)
        {
            var cd = cooked ? b[i].conditionDataContainer.conditionDataWhenCooked : b[i].conditionDataContainer.conditionData;
            if (cd.conditionID != ConditionID.None) l.Add((cd.conditionID.ToString(), cd.value, cd.duration));
        }
        return l;
    }

    static readonly Dictionary<long, List<(ConditionID id, int value, float duration)>> _consumed = new Dictionary<long, List<(ConditionID, int, float)>>();
    public static List<(ConditionID id, int value, float duration)> Consumed(World server, ObjectID id, int variation)
    {
        long key = ((long)id << 16) | (uint)(variation & 0xffff);
        if (!_consumed.TryGetValue(key, out var l)) _consumed[key] = l = AIItems.ConsumedConditions(server, id, variation);
        return l;
    }
    // the food's own consumed effects lower health (game data) — as EatSkill.FoodHurts
    public static bool Hurts(World server, ObjectID id, int variation)
    {
        foreach (var cc in Consumed(server, id, variation))
            if (cc.value < 0 && (cc.id == ConditionID.HealthAddition || cc.id == ConditionID.HealthAdditionPercentage || cc.id == ConditionID.HealOverTime)) return true;
        return false;
    }

    // design 2.5: the seconds left of the food's heal condition (its consumed HealOverTime) running on me — by the condition's
    // id, any value above 0 (the user: eating again only renews the heal's time) [설계 읽기]. 0: none running, or the food gives
    // no heal over time. The running conditions are read at most every BuffReadSeconds per member.
    static readonly Dictionary<string, (float at, List<(ConditionID id, int value, float left)> l)> _running = new Dictionary<string, (float, List<(ConditionID, int, float)>)>(StringComparer.Ordinal);
    public static float HealBuffLeft(World server, Entity player, in CombatFood food, float now)
    {
        if (!food.HealsOverTime) return 0f;
        string who = AIAgent.Cur.Id ?? "";
        if (!_running.TryGetValue(who, out var r) || now < r.at || now - r.at >= CombatScriptParams.Default.BuffReadSeconds)
            _running[who] = r = (now, AIItems.RunningConditions(server, player));
        float left = 0f;
        foreach (var c in r.l) if ((c.id == ConditionID.HealOverTime || c.id.ToString() == "HealOverTimePercentage") && c.value > 0 && c.left > left) left = c.left;
        return left;
    }
    // 2b 실기 낮-1: how old this member's read of the running conditions is (-1: none yet), and forgetting it so the next
    // HealBuffLeft reads them afresh (Core/AICombatDecide.EatReadBuffAgain: once, right before an eat)
    public static float BuffReadAge(float now) => _running.TryGetValue(AIAgent.Cur.Id ?? "", out var r) ? now - r.at : -1f;
    public static void ForgetBuff() => _running.Remove(AIAgent.Cur.Id ?? "");
}
