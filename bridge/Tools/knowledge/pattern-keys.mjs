// pattern-keys.mjs — canonical creature pattern keys shared by facts-lines.mjs, kg.mjs, and gear-attacks.mjs.

export const SPECIAL_PATTERN_MAP = {
  slimeJump: 'bossJump',
  enrage: 'enrage',
  phase: 'phase',
  vulnerable: 'vulnerable',
  explodeState: 'explode',
  explodeOnImpact: 'explodeOnImpact',
  continuous: 'continuous',
  snake: 'snake',
  damageObject: 'damageObject',
  healOther: 'healOther',
  teleport: 'teleport',
  shield: 'shield',
  beam: 'beam',
  ray: 'ray',
  touch: 'touch',
};

export const HYDRA_PATTERN_MAP = {
  buriedAppear: 'buried',
  beam: 'mortar:9313',
  stalactiteMortar: 'mortar:9314',
  shockwave: 'mortar:9315',
  iceShardMortar: 'mortar:9316',
  lavaMortar: 'mortar:9317',
  nilipedeMortar: 'mortar:9318',
};

export const HYDRA_VOID_NILIPEDE_PATTERN = 'mortar:6613';

export const RUNTIME_RANGE_PROJS = {
  'o:3028': [9201],
  'o:3190': [9284],
  'o:3157': [9257, 9259],
};

export const CORE_BOSS_PATTERN_MAP = {
  whirlwindProjectileDamage: 'range:9257',
  homingTriangleProjectileDamage: 'range:9259',
};

export const SCARAB_BOSS_PATTERN_MAP = {
  chargeDamage: 'charge',
  chargeCooldownSec: 'charge',
  buryDurationSec: 'buried',
  unearthDurationSec: 'buried',
};

export const CICADA_BOSS_PATTERN_MAP = {
  armSlamDamage: 'armSlam',
  armSlamAnticipationSec: 'armSlam',
  'stages.count': 'phase',
  'stages.transitionSec': 'phase',
};

export function attackPatternKey(a) {
  if (!a || !a.kind) return null;
  if (a.kind === 'range') return a.projectile?.id > 0 ? `range:${a.projectile.id}` : 'range';
  if (a.kind === 'mortar') return a.projectile?.id > 0 ? `mortar:${a.projectile.id}` : 'mortar';
  return a.kind;
}

export function hydraPatternKey(field, hydraTypeOrKey) {
  if (field === 'nilipedeMortar' && (hydraTypeOrKey === 'Void' || hydraTypeOrKey === 'o:3149')) {
    return HYDRA_VOID_NILIPEDE_PATTERN;
  }
  return HYDRA_PATTERN_MAP[field] || null;
}

export function summonPatternKey(targetId, variation = 0, targetName = '') {
  if (targetName === 'BirdBossBeam' || targetName === 'CoreBossBeam' || targetId === 3092 || targetId === 3158) {
    return 'beam';
  }
  return `summon:${targetId}:${variation || 0}`;
}

export function mortarFloorPatternKey(projId) {
  return projId > 0 ? `mortarFloor:${projId}` : 'mortarFloor';
}

export function hasFought(view, k) {
  if (!view) return true;
  return Boolean(view?.fought?.has?.(k));
}

export function hasAnyMortar(view, k) {
  if (!view) return true;
  const set = view?.patterns?.get?.(k);
  if (!set || !set.size) return false;
  if (set.has('mortar')) return true;
  for (const p of set) if (p.startsWith('mortar:')) return true;
  return false;
}

export function hasAnyRange(view, k) {
  if (!view) return true;
  const set = view?.patterns?.get?.(k);
  if (!set || !set.size) return false;
  if (set.has('range')) return true;
  for (const p of set) if (p.startsWith('range:')) return true;
  return false;
}

export function hasPattern(view, k, pat) {
  if (!view) return true;
  if (!pat) return false;
  const set = view?.patterns?.get?.(k);
  if (!set || !set.size) return false;
  if (set.has(pat)) return true;
  if (pat === 'mortar') return hasAnyMortar(view, k);
  if (pat.startsWith('mortar:')) return set.has('mortar');
  if (pat === 'range') return hasAnyRange(view, k);
  if (pat.startsWith('range:')) return set.has('range');
  return false;
}

export function hasStaticAttackPattern(view, k, a) {
  if (!view) return true;
  return hasPattern(view, k, attackPatternKey(a));
}

export function runtimeRangeMatches(view, k, node = null) {
  const extras = [...new Set([
    ...(RUNTIME_RANGE_PROJS[k] || []),
    ...((node?.facts?.attacks?.runtimeProjectiles || []).map((p) => p.id)),
  ])].filter((id) => id > 0);
  if (!view) return extras;
  return extras.filter((id) => hasPattern(view, k, `range:${id}`));
}

export function hasAttackPattern(view, k, a, node = null) {
  if (!view) return true;
  if (hasStaticAttackPattern(view, k, a)) return true;
  if (a?.kind === 'range') return runtimeRangeMatches(view, k, node).length > 0;
  return false;
}

export function hasVariant(view, k, variation) {
  if (!view) return true;
  if (!(variation > 0)) return true;
  return Boolean(view?.variants?.get?.(k)?.has?.(variation));
}

export function hasMortarShot(view, k, mortarShot, node = null) {
  if (!view) return true;
  if (!mortarShot) return false;
  const staticId = mortarShot.projectile?.id || 0;
  if (staticId > 0 && hasPattern(view, k, `mortar:${staticId}`)) return true;
  if (node?.facts?.special?.hydra) return false;
  const runtimeMortars = node?.facts?.special?.runtimeMortars || [];
  for (const rm of runtimeMortars) {
    if (rm.id > 0 && hasPattern(view, k, `mortar:${rm.id}`)) return true;
  }
  if (staticId === 0) return hasAnyMortar(view, k);
  return false;
}

export function hasMortarFloor(view, g, projKey) {
  if (!view) return true;
  const projId = Number(String(projKey).replace(/^o:/, ''));
  if (!(projId > 0)) return false;
  const n = g?.nodes?.[projKey];
  if (!n) return false;
  const pr = n.facts?.attacks?.projectile;
  const shooters = [...new Set([
    ...((pr?.usedBy || []).map((u) => `o:${String(u).split(':')[0]}`)),
    ...(n.shotBy || []),
  ])];
  const pat = mortarFloorPatternKey(projId);
  for (const sk of shooters) {
    if (hasPattern(view, sk, pat)) return true;
  }
  return false;
}

export function shooterExperiencedProj(g, shooterKey, projKey, view) {
  if (!view) return true;
  const shooter = g.nodes[shooterKey];
  if (!shooter) return false;
  if (shooter.type !== 'Creature') return Boolean(view?.open?.has?.(shooterKey));
  if (!view?.seen?.has?.(shooterKey)) return false;
  const projId = Number(String(projKey).replace(/^o:/, ''));
  if (!(projId > 0)) return false;
  const set = view?.patterns?.get?.(shooterKey);
  if (!set || !set.size) return false;
  if (set.has(`range:${projId}`) || set.has(`mortar:${projId}`)) return true;
  const isMortar = Boolean(
    g.nodes[projKey]?.facts?.special?.mortarProjectile
    || shooter.facts?.special?.mortarShot?.projectile?.id === projId
    || (shooter.facts?.special?.runtimeMortars || []).some((m) => m.id === projId),
  );
  return isMortar ? set.has('mortar') : set.has('range');
}
