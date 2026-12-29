// gear-reckon.mjs — what an outfit gives, reckoned as the game does: the effects of its pieces and sets added up
// (SummarizeConditionsSystem), and the values they make (EntityUtility.CalculateDamage, HealthCD, MeleeWeaponSlot,
// RangeWeaponSlot).
// The mod has the armour, the damage taken, a reinforced weapon and a swing too (Core/AICombatFacts.cs, Core/AIGearWear.cs): both
// sides' tests read Tools/core-tests/fixtures/gear-reckon-table.json.
// Every value below only gets better as an effect gets better: gear-calc.mjs leaves out what cannot win by it.

import { roundEven as round } from './memderive.mjs';   // math.round

// The effects the values are made of, each by the name of a condition that has it (the effect's number is the game data's).
const CONDITION_OF = {
  maxHp: 'IncreasedMaxHealth', hpPerm: 'IncreasedMaxHealthPermanent', hpPct: 'IncreasedMaxHealthPercentage',
  armor: 'ArmorIncrease', armorPct: 'ArmorPercentageIncrease', armorByMove: 'ArmorIncreaseFromMovementSpeed', move: 'MovementSpeedIncrease',
  dodge: 'DodgeChance', takenPct: 'IncreasedDamageTakenPercentage', lessBoss: 'ReducedDamageFromBosses', barrier: 'MagicBarrier',
  dmg: 'AllDamageIncrease', phys: 'PhysicalMeleeDamageIncrease', meleePct: 'MeleeDamageIncrease',
  crit: 'CritChance', critDmg: 'CriticalDamagePercentageIncrease',
  meleeSpd: 'MeleeAttackSpeedIncrease', atkSpd: 'AttackSpeed',
  physRange: 'PhysicalRangeDamageIncrease', rangePct: 'RangeDamageIncrease', rangeSpd: 'RangeAttackSpeedIncrease',
  fishAsRange: 'PercentageOfFishingAsRange', fishing: 'IncreasedFishing',
  mineAsMelee: 'PercentageOfMiningAsMelee', thornsAdd: 'ThornsDamageAddedToMeleeAndRange', thorns: 'ThornsDamage',
  mining: 'MiningIncrease', miningPct: 'MiningPercentageIncrease',
};
const MAX_MINIONS = 'IncreasedMaxMinions';   // the one effect a reinforcement leaves as it is
// An aura that reaches its wearer too: the condition a piece gives has no effect of its own, the game puts another one on the wearer
// (AuraConditionsSystem). Its other auras reach foes alone or give what no value here reads.
const AURA = { AuraApplyDamageIncrease: 'AuraDamageIncrease' };
export const WORSE_WHEN_HIGHER = 'takenPct';

const f32 = Math.fround;
const within = (v, lo, hi) => Math.min(hi, Math.max(lo, v));

// ---------------------------------------------------------------- the values, from the summed effects
// The game multiplies in single precision and rounds what comes out: 30 armour with +5 % is 31, not the 32 of 31.5. Each step here is
// rounded to a float as there, in its order.

const times = (a, b) => f32(a * b);
const factor = (v, whole) => f32(1 + f32(v / whole));   // 1f + v / 1000f
export const maxHpOf = (e) => round(Math.max(1, times(Math.max(0, factor(e.hpPct, 100)), 100 + e.maxHp + e.hpPerm)));
export function armorOf(e) {
  const armor = e.armorByMove > 0 ? e.armor + round(times(e.armor, times(f32(e.armorByMove / 1000), Math.max(0, f32(e.move / 1000))))) : e.armor;
  return round(times(armor, factor(e.armorPct, 1000)));
}
// the middle of the ±10 % one hit of an attack ({ hit, boss }) takes, past `armor`
export function takenOf(e, attack, armor = armorOf(e)) {
  let taken = Math.trunc(attack.hit - 0.75 * Math.min(attack.hit, Math.max(0, armor)));
  if (e.takenPct) taken = round(times(taken, f32((1000 + Math.min(900, e.takenPct)) / 1000)));
  if (attack.boss && e.lessBoss > 0) taken = Math.max(1, round(times(taken, f32((100 - Math.min(90, e.lessBoss)) / 100))));
  return taken;
}
export const dodgeOf = (e) => within(e.dodge, 0, 90);
// How many times over its health outlasts one hit of each attack: only ever shown as a share of another outfit's. The damage is averaged
// first, so the hard hitters weigh the most.
function toughOf(e, attacks) {
  const armor = armorOf(e), taken = attacks.reduce((n, a) => n + Math.max(1, takenOf(e, a, armor)), 0) / attacks.length;
  return (maxHpOf(e) + e.barrier) / (taken * (1 - dodgeOf(e) / 100));
}
const mined = (e) => times(20 + e.mining, factor(e.miningPct, 100));
// faster: the attack speed of the weapon's own kind (melee, unless said)
export function ticksOf(e, cooldown, faster = e.meleeSpd) {
  const speed = Math.max(f32(0.1), f32(factor(faster, 1000) + f32(e.atkSpd / 1000)));
  return round(times(20, f32(f32(cooldown) / speed)));
}
const critOf = (e) => within(e.crit, 0, 100) / 100;
// one hit, before the foe's own reduction; pct: 1000 = 100 %
function hitOf(e, damage, pct, crit) {
  const struck = times(damage + (e.thornsAdd > 0 ? e.thorns : 0), crit ? f32(1.5 + f32(e.critDmg / 100)) : 1);
  return round(times(struck, factor(pct, 1000)));
}
export const swingOf = (e, damage, crit = false) => hitOf(e, damage + round(times(f32(e.mineAsMelee / 100), mined(e))), e.dmg + e.phys + e.meleePct, crit);
// one shot, not wound up (the body never winds up): one projectile
export const shotOf = (e, damage, crit = false) => hitOf(e, damage + round(times(f32(e.fishAsRange / 100), e.fishing)), e.dmg + e.physRange + e.rangePct, crit);
const perSecond = (e, hit, damage, ticks) => (hit(e, damage) * (1 - critOf(e)) + hit(e, damage, true) * critOf(e)) / (ticks / 20);
export const reinforcedDamage = (damage) => round(times(damage, f32(1.15)));
// what a reinforcement makes of a condition's value (0.14999998 is the game's number: 10 armour gives 11, not 12)
function reinforcedValue(v, condition) {
  const more = times(v, f32(0.14999998));
  if (v >= 0) return v + round(Math.max(1, more));
  return v + round(Math.min(-1, more)) * (condition.neg ? -1 : 1);
}

// The values compared: the effects each reads, and how it is reckoned from { effects: with the weapon in hand, tooled: with the
// mining tool in hand, aimed: with the ranged weapon in hand, weapon, bow (null: none), attacks: the attacks met }.
export const VALUES = {
  melee: { reads: ['dmg', 'phys', 'meleePct', 'crit', 'critDmg', 'meleeSpd', 'atkSpd', 'mineAsMelee', 'mining', 'miningPct', 'thornsAdd', 'thorns'], of: (s) => perSecond(s.effects, swingOf, s.weapon.damage, ticksOf(s.effects, s.weapon.cooldown)) },
  ranged: { reads: ['dmg', 'physRange', 'rangePct', 'crit', 'critDmg', 'rangeSpd', 'atkSpd', 'fishAsRange', 'fishing', 'thornsAdd', 'thorns'], of: (s) => (s.bow ? perSecond(s.aimed, shotOf, s.bow.damage, ticksOf(s.aimed, s.bow.cooldown, s.aimed.rangeSpd)) : 0) },
  mine: { reads: ['mining', 'miningPct'], of: (s) => round(mined(s.tooled)) },
  tough: { reads: ['maxHp', 'hpPerm', 'hpPct', 'armor', 'armorPct', 'armorByMove', 'move', 'dodge', 'takenPct', 'lessBoss', 'barrier'], of: (s) => (s.attacks.length ? toughOf(s.effects, s.attacks) : 0) },
  armor: { reads: ['armor', 'armorPct', 'armorByMove', 'move'], of: (s) => armorOf(s.effects) },
  hp: { reads: ['maxHp', 'hpPerm', 'hpPct'], of: (s) => maxHpOf(s.effects) },
  speed: { reads: ['move'], of: (s) => s.effects.move / 10 },
};

// Everything an answer shows of an outfit.
export function valuesOf(s) {
  const { effects, aimed, weapon, bow, attacks } = s, armor = armorOf(effects);
  return {
    ...Object.fromEntries(Object.entries(VALUES).map(([v, { of }]) => [v, of(s)])),
    swing: swingOf(effects, weapon.damage), ticks: ticksOf(effects, weapon.cooldown), crit: critOf(effects), aimedCrit: critOf(aimed),
    shot: bow ? shotOf(aimed, bow.damage) : 0, shotTicks: bow ? ticksOf(aimed, bow.cooldown, aimed.rangeSpd) : 0,
    barrier: effects.barrier, dodge: dodgeOf(effects), taken: attacks.map((a) => takenOf(effects, a, armor)),
  };
}

// ---------------------------------------------------------------- the pieces, from the game data

export const BARE = { damage: 10, cooldown: 0.4 };   // a hit with what is no weapon, or a broken one (QueueHitSystem, EquipmentSlot.AttackWithItem)
const PART_OF_SLOT = {
  Equipment_Helm: 'head', Equipment_BreastArmor: 'chest', Equipment_PantsArmor: 'legs', Equipment_Necklace: 'necklace', Equipment_Ring: 'ring',
  Equipment_Offhand: 'offhand', Weapon_Melee: 'weapon', Weapon_Ranged: 'bow',
};

// missing: the name of a condition the game data has no effect for ('': none) — nothing can be reckoned then.
export function createReckoner(game) {
  const conditions = new Map(Object.entries(game.nodes).filter(([k]) => k.startsWith('c:')).map(([, n]) => [n.name, n]));
  const missing = [...Object.values(CONDITION_OF), ...Object.values(AURA), MAX_MINIONS].find((name) => !conditions.get(name)?.effect)
    || Object.keys(AURA).find((name) => !conditions.has(name)) || '';
  const nameOf = new Map(missing ? [] : Object.entries(CONDITION_OF).map(([name, condition]) => [conditions.get(condition).effect, name]));
  const maxMinions = conditions.get(MAX_MINIONS)?.effect;
  const conditionOf = (c) => game.nodes[`c:${c}`] || {};
  const effectName = (c) => { const condition = conditionOf(c); return nameOf.get((conditions.get(AURA[condition.name]) || condition).effect); };
  const fromAura = (c) => Object.values(AURA).includes(conditionOf(c).name);   // what an aura put on the wearer: the piece that gives it has it already
  const nodeOf = (item) => game.nodes[game.byName.get(item)];

  function partOf(item) {
    const node = nodeOf(item);
    return node?.wMagic ? null : PART_OF_SLOT[node?.slot] || null;
  }

  // One piece as it is: { id, item, variation, state (1 reinforced, 0, -1 broken), part, node, set, conds: [[condition, value]],
  // effects: {name: sum}, damage, cooldown }. A broken one counts as repaired (brokenNow: as it is now). null: not in the game data.
  const pieces = new Map();
  function piece(item, variation = 0, state = 0) {
    const id = `${item}#${variation}#${state}`;
    if (!pieces.has(id)) pieces.set(id, makePiece(id, item, variation, state));
    return pieces.get(id);
  }
  function makePiece(id, item, variation, state) {
    const node = nodeOf(item);
    if (!node) return null;
    const level = variation > 0 ? Math.min(variation, game.game.levelMax) : node.lv;
    const conds = (node.eqLv?.[level] ?? []).map(([c, v]) => {
      const condition = conditionOf(c);
      return [c, state === 1 && !condition.uniq && condition.effect !== maxMinions ? reinforcedValue(v, condition) : v];
    });
    const damage = node.wdmgLv?.[level] ?? node.wdmg ?? 0;
    return {
      id, item, variation, state, part: partOf(item), node, set: game.out[game.byName.get(item)]?.set_piece?.[0]?.[2] || null,
      conds, effects: addConds({}, conds), damage: state === 1 ? reinforcedDamage(damage) : damage, cooldown: node.cd || BARE.cooldown,
    };
  }
  // the same piece reinforced, a broken one repaired too; one with no durability as it is
  const full = (p) => (p?.node.dur > 0 ? piece(p.item, p.variation, 1) : p);
  // a broken piece as it is worn now: no effects, no part of a set, a weapon a bare hit
  const brokenNow = (p) => (p?.state === -1 ? { ...p, set: null, conds: [], effects: {}, ...BARE } : p);
  // whether it gives its effects from the hand
  const inHand = (p) => (p?.node?.facts?.damage?.givesWhenHeldInHand ? [p] : []);

  function addConds(effects, conds) {
    for (const [c, v] of conds) { const name = effectName(c); if (name) effects[name] = (effects[name] || 0) + v; }
    return effects;
  }
  const bonusesOf = (set) => (game.out[set]?.set_bonus || []).map(([, , c, { n, v }]) => ({ set, n, c: Number(c.slice(2)), v }));
  // the set bonuses lit: by the number of different items, each stage reached
  function setsOn(worn) {
    const count = new Map();
    for (const set of new Map(worn.filter((p) => p.set).map((p) => [p.item, p.set])).values()) count.set(set, (count.get(set) || 0) + 1);
    return [...count].flatMap(([set, n]) => bonusesOf(set).filter((b) => n >= b.n));
  }
  const NONE = Object.fromEntries(Object.keys(CONDITION_OF).map((name) => [name, 0]));
  // conds: values besides the pieces' (what is always there); on: the set bonuses lit
  function sum(worn, conds = []) {
    const on = setsOn(worn), effects = addConds({ ...NONE }, conds);
    for (const p of worn) addConds(effects, p.conds);
    return { effects: addConds(effects, on.map((b) => [b.c, b.v])), on };
  }

  // An outfit on this character. weapon null: its bare hands; bow null: no ranged weapon; tool: what it mines with.
  // me: { always: [[condition, value]], pack: [backpack, lantern], attacks }
  function outfit({ worn, weapon, bow, tool }, me) {
    const holding = (p) => sum([...worn, ...me.pack, ...inHand(p)], me.always), fight = holding(weapon), mining = holding(tool), aiming = holding(bow);
    const s = { effects: fight.effects, tooled: mining.effects, aimed: aiming.effects, weapon: weapon || BARE, bow, attacks: me.attacks };
    return { ...s, worn, on: fight.on, miningOn: mining.on, aimingOn: aiming.on, ...valuesOf(s) };
  }

  return { missing, piece, partOf, full, brokenNow, inHand, effectName, fromAura, addConds, bonusesOf, setsOn, sum, outfit };
}
