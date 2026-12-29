// gear-attacks.mjs — attacks of foes this character has fought or witnessed attacking, with pre-armor hit damage.
// Reads persistent experience from the character's knowledge view (fought, patterns, variants).
import { ATTACK_KIND } from '../knowledge/facts-lines.mjs';
import {
  hasPattern,
  hasAttackPattern,
  hasMortarShot,
  hydraPatternKey,
} from '../knowledge/pattern-keys.mjs';

const NO_ATTACK = new Set(['boss', 'damageObject']);
const SPECIAL = [
  ['slimeJump.damage', ATTACK_KIND.bossJump, 'bossJump'],
  ['snake.damage', ATTACK_KIND.snake, 'snake'],
  ['explodeOnImpact.damage', '터짐', 'explodeOnImpact'],
  ['continuous.damage', '닿기', 'continuous'],
  ['scarabBoss.chargeDamage', ATTACK_KIND.charge, 'charge'],
  ['coreBoss.whirlwindProjectileDamage', '회오리 탄', 'range:9257'],
  ['coreBoss.homingTriangleProjectileDamage', '유도 삼각 탄', 'range:9259'],
  ['giantCicada.armSlamDamage', '팔 내려치기', 'armSlam'],
];
const HYDRA_WORD = {
  buriedAppear: '솟아오르기',
  beam: '광선 박격포',
  stalactiteMortar: '종유석 박격포',
  shockwave: '충격파',
  lavaMortar: '용암 박격포',
  nilipedeMortar: '소환 박격포',
};
const HYDRA = {
  Nature: ['buriedAppear', 'beam', 'stalactiteMortar', 'shockwave', 'nilipedeMortar'],
  Sea: ['buriedAppear', 'beam'],
  Desert: ['buriedAppear', 'beam', 'lavaMortar'],
  Void: ['buriedAppear', 'beam', 'nilipedeMortar'],
};
const at = (facts, path) => path.split('.').reduce((x, key) => x?.[key], facts);

// Attacks in one variant's facts filtered by experienced patterns: [[name, damage (null: unknown)]].
function attacksIn({ attacks, special = {} }, k, view, node) {
  const { hydra, mortarShot, snake } = special;
  const unused = new Set([
    ...NO_ATTACK,
    ...(hydra || mortarShot ? ['mortar'] : []),
    ...(snake?.damageDisabled ? ['snake'] : []),
  ]);
  return [
    ...(attacks?.attacks || [])
      .filter((a) => !unused.has(a.kind) && !a.disabled && a.damage !== 0 && hasAttackPattern(view, k, a, node))
      .map((a) => [ATTACK_KIND[a.kind] || a.kind, a.damage ?? null]),
    ...(mortarShot && !hydra && hasMortarShot(view, k, mortarShot, node)
      ? [[ATTACK_KIND.mortar, mortarShot.shotsPerUse?.[1] > 0 ? mortarShot.damage : null]]
      : []),
    ...(hydra
      ? (HYDRA[hydra.type?.name] || [])
        .filter((hk) => hasPattern(view, k, hydraPatternKey(hk, hydra.type?.name || k)))
        .map((hk) => [HYDRA_WORD[hk], hydra.damages[hk]])
      : []),
    ...SPECIAL
      .filter(([path, , patKey]) => !(unused.has('snake') && path === 'snake.damage') && hasPattern(view, k, patKey))
      .map(([path, word]) => [word, at(special, path)])
      .filter(([, damage]) => damage > 0),
  ];
}

// view: knowledge view { fought, patterns, variants } -> [{ foe, word, hit (null: unknown), boss, strong }].
export function attacksMet(view, game) {
  if (!view || !game) return [];
  const keys = new Set();
  if (view.fought?.size) for (const k of view.fought) keys.add(k);
  if (view.patterns?.size) {
    for (const [k, set] of view.patterns) if (set && set.size > 0) keys.add(k);
  }
  if (!keys.size) return [];
  const out = [];
  for (const k of keys) {
    const node = game.nodes[k];
    if (!node) continue;
    const foe = node.name;
    const factsOf = (variation) => Object.assign({}, ...(node.variants || []).filter((v) => v.var === variation).map((v) => ({ [v.b]: v.facts })));
    const plain = [node.facts || {}, factsOf(0)];
    const found = new Map();
    const add = ([word, hit], strong = false) => {
      const was = found.get(word);
      if (!was || hit > (was.hit ?? 0)) found.set(word, { hit, strong: strong && was?.hit != null });
    };
    for (const a of plain.flatMap((f) => attacksIn(f, k, view, node))) add(a);
    const varMap = view.variants?.get?.(k);
    if (varMap) {
      for (const [variation, melee] of varMap) {
        if (variation > 0) for (const a of attacksIn(factsOf(variation), k, view, node)) add(a, true);
        if (melee > 0 && found.has(ATTACK_KIND.melee)) add([ATTACK_KIND.melee, melee], true);
      }
    }
    const boss = plain.some((f) => f.attacks?.boss || f.special?.boss);
    for (const [word, a] of found) out.push({ foe, word, boss, ...a });
  }
  return out;
}
