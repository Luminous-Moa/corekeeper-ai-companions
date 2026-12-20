// select-cook.mjs — situation-aware LOD (0/1) and effect formatting for state.world.cook.ingredients.
import { baseChestLod } from './select-base-chests.mjs';
import { findMentions } from './select-retrieve.mjs';
import { cookedEffectsOf } from '../knowledge/kg.mjs';

export const COOK_MAX_ITEMS = 14;

const COOK_LOD1_TRIGGERS = new Set(['low_hunger', 'low_hp', 'fight_end']);
const COOK_ORDER_RE = /cook|요리|솥|음식|버프|이속|회복/i;

const ordinal = (a, b) => (a < b ? -1 : a > b ? 1 : 0);

// Returns 1 (detailed ingredients with cooked effects) for base/decision/cooking/hunger/combat turns, else 0 (1-line count summary).
export function cookLod(report, side) {
  if (baseChestLod(report, side) === 1) return 1;
  const trigger = report?.wake?.trigger || '';
  if (COOK_LOD1_TRIGGERS.has(trigger)) return 1;
  const wf = side?.world;
  if (wf?.known) {
    if (wf.cook?.hasOutput === true) return 1;
    if (wf.food?.hunger >= 0 && wf.food.hunger < 40) return 1;
  }
  const gf = side?.goal;
  if (gf?.known) {
    if (gf.plan_now?.do === 'cook') return 1;
    if (Array.isArray(gf.plan) && gf.plan.some((s) => s && s.do === 'cook')) return 1;
  }
  const orders = report?.state?.work?.host_orders;
  if (Array.isArray(orders) && orders.some((o) => o && !o.closed && typeof o.text === 'string' && COOK_ORDER_RE.test(o.text))) {
    return 1;
  }
  return 0;
}

function collectPinnedCookIds(report, side, game, search) {
  const out = new Set();
  const add = (id) => { if (typeof id === 'string' && id) out.add(id); };
  if (side?.goal?.known) {
    add(side.goal.now?.item);
    add(side.goal.now?.second);
    add(side.goal.plan_now?.item);
    add(side.goal.plan_now?.second);
    for (const s of side.goal.plan || []) {
      if (!s) continue;
      add(s.item);
      add(s.second);
    }
  }
  for (const s of search?.seeds || []) add(s?.name);
  if (game) {
    const orders = report?.state?.work?.host_orders;
    if (Array.isArray(orders)) {
      for (const o of orders) {
        if (!o || o.closed || typeof o.text !== 'string' || !o.text) continue;
        for (const m of findMentions(game, o.text)) {
          add(game.nodes?.[m.k]?.name);
        }
      }
    }
  }
  return out;
}

// Formats state.world.cook.ingredients from structured world_facts.cook (bag + base chest) and KG cookedEffects.
// Returns the report unchanged (applied: false) when world_facts.cook lacks structured ingredient fields.
export function formatCook(report, { side, game, search, canRecall = true } = {}) {
  const noop = { report, applied: false, lod: null, shown: 0, more: 0 };
  const cookObj = report?.state?.world?.cook;
  if (!cookObj || typeof cookObj !== 'object' || Array.isArray(cookObj)) return noop;
  const wf = side?.world;
  if (!wf?.known || !wf.cook?.ingredientsKnown) return noop;

  const merged = new Map();
  for (const [id, n] of wf.cook.bag || []) {
    if (!id || !(n > 0)) continue;
    const row = merged.get(id) || { id, bag: 0, chest: 0 };
    row.bag += n;
    merged.set(id, row);
  }
  for (const [id, n] of wf.cook.chest || []) {
    if (!id || !(n > 0)) continue;
    const row = merged.get(id) || { id, bag: 0, chest: 0 };
    row.chest += n;
    merged.set(id, row);
  }

  const lod = cookLod(report, side);
  const chestBase = wf.cook.chestBase || '';
  const chestLabel = chestBase && chestBase !== 'base' ? `전초기지 ${chestBase} 상자` : '상자';

  let ingredients = '없음';
  let shown = 0;
  let more = 0;

  if (merged.size > 0) {
    if (lod === 0) {
      let bagKinds = 0;
      let chestKinds = 0;
      for (const row of merged.values()) {
        if (row.bag > 0) bagKinds++;
        if (row.chest > 0) chestKinds++;
      }
      const parts = [];
      if (bagKinds > 0) parts.push(`가방 ${bagKinds}`);
      if (chestKinds > 0) parts.push(`${chestLabel} ${chestKinds}`);
      ingredients = `보유 재료 ${merged.size}종(${parts.join('·')})`;
    } else {
      const pinned = collectPinnedCookIds(report, side, game, search);
      const rows = [];
      for (const row of merged.values()) {
        const key = game?.byName?.get(row.id);
        const eff = key ? cookedEffectsOf(game, key, { requireKo: true }) : null;
        rows.push({
          id: row.id,
          bag: row.bag,
          chest: row.chest,
          pinned: pinned.has(row.id),
          hasBag: row.bag > 0,
          posBuffCount: eff?.posBuffCount ?? 0,
          hunger: eff?.hunger ?? 0,
          total: row.bag + row.chest,
          texts: eff?.texts ?? [],
        });
      }
      rows.sort((a, b) => {
        if (a.pinned !== b.pinned) return a.pinned ? -1 : 1;
        if (a.hasBag !== b.hasBag) return a.hasBag ? -1 : 1;
        const aHasBuff = a.posBuffCount > 0;
        const bHasBuff = b.posBuffCount > 0;
        if (aHasBuff !== bHasBuff) return aHasBuff ? -1 : 1;
        if (a.hunger !== b.hunger) return b.hunger - a.hunger;
        if (a.total !== b.total) return b.total - a.total;
        return ordinal(a.id, b.id);
      });

      const top = rows.slice(0, COOK_MAX_ITEMS);
      const dropped = rows.slice(COOK_MAX_ITEMS);
      shown = top.length;
      more = dropped.length;

      const entries = top.map((it) => {
        const qty = it.bag > 0 && it.chest > 0
          ? `가방 ${it.bag}·${chestLabel} ${it.chest}`
          : it.bag > 0
            ? `가방 ${it.bag}`
            : `${chestLabel} ${it.chest}`;
        return it.texts.length > 0 ? `${it.id}(${qty}): ${it.texts.join(', ')}` : `${it.id}(${qty})`;
      });

      if (dropped.length > 0) {
        const allChestOnly = dropped.every((x) => x.bag === 0 && x.chest > 0);
        const allBagOnly = dropped.every((x) => x.bag > 0 && x.chest === 0);
        const tailSrc = allChestOnly ? `(${chestLabel})` : allBagOnly ? '(가방)' : '';
        const recallHint = canRecall ? ' — 필요 시 recall game uses/find 조회' : '';
        entries.push(`외 ${dropped.length}종${tailSrc}${recallHint}`);
      }
      ingredients = entries.join(' / ');
    }
  }

  const nextCook = { ...cookObj, ingredients };
  delete nextCook.best;
  const out = {
    ...report,
    state: {
      ...report.state,
      world: {
        ...report.state.world,
        cook: nextCook,
      },
    },
  };
  return { report: out, applied: true, lod, shown, more };
}
