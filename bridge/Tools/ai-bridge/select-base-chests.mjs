// select-base-chests.mjs — situation-aware base chest LOD (0/1) and chest-role folding on team.base.
import { hostMentions } from './select-retrieve.mjs';

export const FOLD_MIN_KINDS = 30;

export const LOD1_TRIGGERS = new Set([
  'host_said',
  'host_goal',
  'auto_on',
  'goal_done',
  'plan_done',
  'goal_stalled',
  'plan_step_failed',
  'plan_step_unused',
  'retry',
  'action_replan',
  'gear_worn',
  'gear_broken',
  'smelt_ready',
  'smelt_overlap',
  'station_taken',
  'back_up',
]);

export const BASE_CHEST_DO = new Set([
  'craft',
  'smelt',
  'cook',
  'take',
  'store',
  'maintain',
  'sort_chest',
  'look',
  'pickup',
]);

const EXPAND_GROUPS = new Set(['mineral', 'material', 'food']);
const FOLD_GROUP_ORDER = ['block', 'gear', 'placeable'];
const FOLD_GROUP_KO = { block: '블록', gear: '장비', placeable: '설치물' };
const SINGLE_BUCKET_ORDER = ['블록', '설치물', '장비'];

const ordinal = (a, b) => (a < b ? -1 : a > b ? 1 : 0);

// Returns 1 (role-folded detail) for decision/base/chest turns, or 0 (1-line summary) while away on non-base work.
export function baseChestLod(report, side) {
  const trigger = report?.wake?.trigger || '';
  if (LOD1_TRIGGERS.has(trigger)) return 1;
  const gf = side?.goal;
  if (!gf?.known || gf.now === null || gf.now.do === 'none') return 1;
  if (side?.stock?.standing) return 1;
  if (BASE_CHEST_DO.has(gf.now.do)) return 1;
  const nextStep = Array.isArray(gf.plan) ? gf.plan.find((s) => s && s.at === 'next') : null;
  if (nextStep && BASE_CHEST_DO.has(nextStep.do)) return 1;
  return 0;
}

function classifyChest(c) {
  const r = c.role;
  if (!r || r.kind === 'none' || r.kind === 'keep') return { bucket: 'EXPAND', label: '', hasPlaceable: false };
  if (r.kind === 'unused') return { bucket: 'UNUSED', label: '안 씀', hasPlaceable: false };
  if (r.kind === 'groups') {
    const gs = Array.isArray(r.groups) ? r.groups : [];
    if (!gs.length || gs.some((g) => EXPAND_GROUPS.has(g))) {
      return { bucket: 'EXPAND', label: '', hasPlaceable: false };
    }
    const ordered = FOLD_GROUP_ORDER.filter((g) => gs.includes(g));
    if (!ordered.length) return { bucket: 'EXPAND', label: '', hasPlaceable: false };
    return {
      bucket: 'FOLDABLE',
      label: ordered.map((g) => FOLD_GROUP_KO[g]).join('·'),
      hasPlaceable: ordered.includes('placeable'),
    };
  }
  return { bucket: 'EXPAND', label: '', hasPlaceable: false };
}

function sameItemTotals(accessible, scopeItems) {
  const sum = new Map();
  for (const c of accessible) {
    if (!c.items) return false;
    for (const [id, n] of Object.entries(c.items)) {
      if (n > 0) sum.set(id, (sum.get(id) || 0) + n);
    }
  }
  const want = Object.entries(scopeItems || {}).filter(([, n]) => n > 0);
  if (sum.size !== want.length) return false;
  for (const [id, n] of want) {
    if (sum.get(id) !== n) return false;
  }
  return true;
}

function collectPinnedItems(report, side, game, search) {
  const out = new Set();
  const add = (nm) => { if (typeof nm === 'string' && nm) out.add(nm); };
  for (const s of search?.seeds || []) add(s?.name);
  for (const nm of search?.lack || []) add(nm);
  if (game) {
    for (const m of hostMentions(game, report, null, null, side)) {
      add(game.nodes?.[m.k]?.name);
    }
  }
  if (side?.goal?.known) {
    add(side.goal.now?.item);
    for (const s of side.goal.plan || []) {
      if (s && (s.at === 'next' || s.at === 'left')) add(s.item);
    }
  }
  return out;
}

function isStationItem(game, id) {
  const k = game?.byName?.get(id);
  const role = k ? game.nodes?.[k]?.role : null;
  return Array.isArray(role) && role.includes('station');
}

function compareBuckets(a, b) {
  const ia = SINGLE_BUCKET_ORDER.indexOf(a);
  const ib = SINGLE_BUCKET_ORDER.indexOf(b);
  if (ia >= 0 && ib >= 0) return ia - ib;
  if (ia >= 0) return -1;
  if (ib >= 0) return 1;
  return ordinal(a, b);
}

function formatLod1Body(base, scope, allBaseChests, accessible, game, pinnedItems, pinnedTiles) {
  const scopeItems = scope.items || {};
  const positiveIds = Object.keys(scopeItems).filter((id) => scopeItems[id] > 0).sort(ordinal);
  const totalKinds = positiveIds.length;

  const expandChests = [];
  const unusedChests = [];
  const foldableChests = [];
  for (const c of accessible) {
    const cls = classifyChest(c);
    if (cls.bucket === 'UNUSED') unusedChests.push(c);
    else if (cls.bucket === 'FOLDABLE') foldableChests.push({ c, label: cls.label, hasPlaceable: cls.hasPlaceable });
    else expandChests.push(c);
  }

  if (unusedChests.length === 0 && totalKinds <= FOLD_MIN_KINDS) return null;
  if (unusedChests.length === 0 && foldableChests.length === 0) return null;

  const expandedIds = new Set();
  for (const c of expandChests) {
    for (const [id, n] of Object.entries(c.items || {})) {
      if (n > 0 && scopeItems[id] > 0) expandedIds.add(id);
    }
  }
  const pinnedIds = new Set();
  for (const id of pinnedItems) {
    if (!expandedIds.has(id) && scopeItems[id] > 0) pinnedIds.add(id);
  }
  const shownIds = new Set([...expandedIds, ...pinnedIds]);

  // Attribute each remaining ObjectID to a single folded bucket to prevent any double-counting.
  const foldableMeta = new Map(); // label -> { hasPlaceable, counts: Map<id, qtyInBucket>, ids: [] }
  for (const { c, label, hasPlaceable } of foldableChests) {
    let meta = foldableMeta.get(label);
    if (!meta) {
      meta = { hasPlaceable: false, counts: new Map(), ids: [] };
      foldableMeta.set(label, meta);
    }
    if (hasPlaceable) meta.hasPlaceable = true;
    for (const [id, n] of Object.entries(c.items || {})) {
      if (n > 0 && !shownIds.has(id) && scopeItems[id] > 0) {
        meta.counts.set(id, (meta.counts.get(id) || 0) + n);
      }
    }
  }
  const unusedCounts = new Map();
  for (const c of unusedChests) {
    for (const [id, n] of Object.entries(c.items || {})) {
      if (n > 0 && !shownIds.has(id) && scopeItems[id] > 0) {
        unusedCounts.set(id, (unusedCounts.get(id) || 0) + n);
      }
    }
  }

  const orderedLabels = [...foldableMeta.keys()].sort(compareBuckets);
  const unusedIds = [];
  for (const id of positiveIds) {
    if (shownIds.has(id)) continue;
    let bestLabel = null;
    let bestQty = 0;
    for (const label of orderedLabels) {
      const q = foldableMeta.get(label).counts.get(id) || 0;
      if (q > bestQty) { bestQty = q; bestLabel = label; }
    }
    const uq = unusedCounts.get(id) || 0;
    if (uq > bestQty) {
      unusedIds.push(id);
    } else if (bestLabel !== null) {
      foldableMeta.get(bestLabel).ids.push(id);
    } else if (uq > 0) {
      unusedIds.push(id);
    }
  }

  const segments = [];
  const expandedList = [...expandedIds].sort(ordinal);
  if (expandedList.length) {
    segments.push(expandedList.map((id) => `${id} ${scopeItems[id]}`).join('·'));
  }
  const pinnedList = [...pinnedIds].sort(ordinal);
  if (pinnedList.length) {
    segments.push(`관련 보유: ${pinnedList.map((id) => `${id} ${scopeItems[id]}`).join('·')}`);
  }
  for (const label of orderedLabels) {
    const meta = foldableMeta.get(label);
    if (!meta.ids.length) continue;
    const qty = meta.ids.reduce((a, id) => a + scopeItems[id], 0);
    const stations = meta.hasPlaceable
      ? meta.ids.filter((id) => isStationItem(game, id)).map((id) => `${id} ${scopeItems[id]}`)
      : [];
    const detail = stations.length ? `, 제작대: ${stations.join('·')}` : '';
    segments.push(`[${label}] ${meta.ids.length}종(${qty}점${detail}) — recall 조회`);
  }
  let validFree = 0, validSlots = 0;
  for (const c of unusedChests) {
    if (typeof c.free === 'number' && Number.isFinite(c.free) && c.free >= 0
      && typeof c.slots === 'number' && Number.isFinite(c.slots) && c.slots > 0) {
      validFree += c.free;
      validSlots += c.slots;
    }
  }
  const saturated = validSlots > 0 && (validFree === 0 || (validSlots - validFree) * 100 >= validSlots * 80);
  if (unusedIds.length) {
    const uQty = unusedIds.reduce((a, id) => a + scopeItems[id], 0);
    if (saturated) {
      segments.push(`[안 씀] ${unusedIds.length}종(${uQty}점, 빈칸 ${validFree}/${validSlots} · 포화 — 분해 가능한 장비가 있으면 maintain salvage from:"unused"로 일괄 분해 정리 가능) — recall 조회`);
    } else {
      segments.push(`[안 씀] ${unusedIds.length}종(${uQty}점) — recall 조회`);
    }
  } else if (unusedChests.length) {
    if (saturated) {
      segments.push(`[안 씀] 빈칸 ${validFree}/${validSlots} · 포화 — 분해 가능한 장비가 있으면 maintain salvage from:"unused"로 일괄 분해 정리 가능`);
    } else {
      segments.push('[안 씀] 0종');
    }
  }

  if (pinnedTiles && pinnedTiles.size) {
    const pinnedChests = allBaseChests
      .filter((c) => pinnedTiles.has(`${c.x},${c.y}`))
      .sort((a, b) => ordinal(a.key || `${a.x},${a.y}`, b.key || `${b.x},${b.y}`));
    for (const c of pinnedChests) {
      const idText = c.key || `chest:${c.id || 'InventoryChest'}@${c.x},${c.y}`;
      const freeText = c.free != null && c.slots != null ? ` 빈 칸 ${c.free}/${c.slots}` : '';
      segments.push(`지목 상자 ${idText}${freeText}`);
    }
  }

  if (!segments.length) return null;
  const prefix = scope.label ? `${scope.label}(상자 ${scope.summed}개) ` : '';
  return `${prefix}${segments.join(' · ')}`;
}

// Rewrites only the structured base_lines indices in state.world.team.base.
export function formatBaseChests(report, { side, game, search, sw, canRecall } = {}) {
  const noop = { report, applied: false, lod: null, changed: 0, warns: [] };
  if (!sw?.cut || !sw?.facts || !game || canRecall !== true) return noop;
  const st = side?.stock;
  if (!st?.has || !st.hasChestDetail) return noop;
  const teamBase = report?.state?.world?.team?.base;
  if (!Array.isArray(teamBase) || !teamBase.length) return noop;

  const lod = baseChestLod(report, side);
  const pinnedItems = lod === 1 ? collectPinnedItems(report, side, game, search) : new Set();
  const pinnedTiles = st.targeted || new Set();

  const nextBase = [...teamBase];
  const warns = [];
  let changed = 0;

  for (const entry of st.baseLines) {
    const { base, line, head, tail } = entry;
    if (line < 0 || line >= nextBase.length || typeof nextBase[line] !== 'string' || !nextBase[line].startsWith(head)) {
      warns.push(`base_lines mismatch (${base}#${line})`);
      continue;
    }
    const scope = st.bases.get(base);
    if (!scope) {
      warns.push(`missing base scope (${base})`);
      continue;
    }
    const scopeItems = scope.items || {};
    const totalKinds = Object.values(scopeItems).filter((n) => n > 0).length;

    if (lod === 0) {
      if (totalKinds === 0) continue;
      nextBase[line] = `${head}: 총 ${totalKinds}종 — 상세는 recall로 조회${tail}`;
      changed++;
      continue;
    }

    const allBaseChests = st.chests.filter((c) => c.base === base);
    const accessible = allBaseChests.filter((c) => c.opened === true && !c.noway);
    if (!sameItemTotals(accessible, scopeItems)) {
      warns.push(`item sum mismatch (${base})`);
      continue;
    }

    const body = formatLod1Body(base, scope, allBaseChests, accessible, game, pinnedItems, pinnedTiles);
    if (body == null) continue;
    nextBase[line] = `${head}: ${body}${tail}`;
    changed++;
  }

  if (!changed) {
    return { report, applied: true, lod, changed: 0, warns };
  }

  const out = {
    ...report,
    state: {
      ...report.state,
      world: {
        ...report.state.world,
        team: {
          ...report.state.world.team,
          base: nextBase,
        },
      },
    },
  };
  return { report: out, applied: true, lod, changed, warns };
}
