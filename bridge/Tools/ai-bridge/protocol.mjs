// protocol.mjs — what the bridge sends back to the mod for POST /v1/plan (and the server's own errors): the answer's
// shape check, the CLI error words, the 200 envelope and every error envelope, in one place.
// Refactor S8 (work/2026-11/2026-11-04-리팩토링/2-계획.md): moved out of bridge.mjs unchanged; key order and values are
// the contract with the mod (AIPlanner.cs reads the reply; its old by-hand reader took the first "answer": / "error":
// key, so answer and error come before recall_summary, which stays last). test/protocol.test.mjs pins all of it.
import { recallSummary } from './recall-loop.mjs';

// Shape check only (the mod checks the facts). An "order" outside the five values is removed from the answer, and so is
// an "orders" entry; each removal is told (drops → shape_dropped).
export const ORDER_VALUES = ['follow', 'defer', 'drop', 'done', 'answered'];
const GOAL_DO = ['gather', 'explore', 'follow', 'craft', 'store', 'home', 'farm', 'cook', 'goto', 'place', 'equip', 'unequip', 'hold', 'take', 'drop', 'give', 'maintain', 'smelt', 'recover_grave', 'sleep', 'use', 'look', 'sort_chest', 'hunt', 'pickup', 'clear_floor'];
// look / sort_chest: the where's four forms (Core/AIChestPoint.cs Parse) — chest:x,y · chest:<ID>@x,y · area:x,y,size · base:area:x,y,size;
// a number has no plus sign, no leading zero, at most nine digits; a size is 1 or more
const CHEST_POINT_DO = ['look', 'sort_chest'];
const CHEST_POINT_KEYS = ['do', 'where', 'count_is'];
const WHERE_ONLY_DO = ['look', 'sort_chest', 'pickup'];
const WHERE_ONLY_KEYS = CHEST_POINT_KEYS;
const CP_N = '(?:0|-?[1-9]\\d{0,8})';
const CHEST_POINT_WHERE = new RegExp(`^(?:chest:(?:[A-Za-z][A-Za-z0-9_]*@)?${CP_N},${CP_N}|(?:base:)?area:${CP_N},${CP_N},[1-9]\\d{0,8})$`);
function parseTileWhere(str) {
  if (typeof str !== 'string') return null;
  const t = str.trim();
  const m = /^tile:([+-]?\d+),([+-]?\d+)$/.exec(t);
  if (!m) return null;
  const x = Number(m[1]), y = Number(m[2]);
  if (!Number.isInteger(x) || !Number.isInteger(y) || x < -2147483648 || x > 2147483647 || y < -2147483648 || y > 2147483647) return null;
  return { x, y, norm: t };
}
const CLEAR_FLOOR_KEYS = ['do', 'where', 'item', 'count_is'];
function parseClearFloorWhere(str) {
  if (typeof str !== 'string') return null;
  const tile = parseTileWhere(str);
  if (tile) return tile.norm;
  const t = str.trim();
  const m = /^(rect|line):([+-]?\d+),([+-]?\d+),([+-]?\d+),([+-]?\d+)$/.exec(t);
  if (!m) return null;
  const nums = m.slice(2).map(Number);
  if (nums.some(n => !Number.isInteger(n) || n < -2147483648 || n > 2147483647)) return null;
  if (m[1] === 'line' && nums[0] !== nums[2] && nums[1] !== nums[3]) return null;
  const w = Math.abs(nums[2] - nums[0]) + 1, h = Math.abs(nums[3] - nums[1]) + 1;
  if (w * h > 2147483647) return null;
  return t;
}
const INVENTORY_DO = ['equip', 'unequip', 'hold', 'take', 'drop', 'give'];
// 목표 수 규칙 (2026-11-12, goalcount-design.md 2-1 F8·R1): count_is is "total" / "more" on a gather / craft step only.
// Anything else is removed from that step (never a reason to drop the answer) and named in warn for the bridge log
// (plan.mjs count_is_dropped); the step then runs with the mod's default. A JSON null is no field.
export const COUNT_IS = ['total', 'more'];
export const BASE_ACTIONS = ['move_main', 'add_outpost', 'remove_outpost', 'area_stop', 'area_start', 'area_redo'];   // 제작쪽 실기결함 2: the answer's "base" (Core/AIWorldBases.cs); area_stop · area_start: the base range recognition stopped / started; area_redo: judged again with the host's words (note) (Core/AIBaseAreaStop.cs)
export const BASE_NOTE_MAX = 120;   // area_redo's note: the gist of the host's words, cut to this
export const COOP_OPS = ['open', 'accept', 'propose', 'decline', 'notify', 'done', 'cancel'];
export const COOP_KINDS = ['escort', 'help'];
export const COOP_MAX = 2;
export const COOP_TEXT_MAX = 100;
const COOP_KEYS = {
  open: ['op', 'kind', 'what', 'to', 'need', 'where', 'item', 'count'],
  accept: ['op', 'id', 'note'],
  propose: ['op', 'id', 'note', 'to'],
  decline: ['op', 'id', 'note'],
  notify: ['op', 'id', 'note', 'to'],
  done: ['op', 'id', 'note'],
  cancel: ['op', 'id', 'note'],
};
export const PLAN_PREF_TEXT_MAX = 100;   // plan_pref entry text: trimmed and cut to this many code points
const PLAN_PREF_KEYS = ['clear', 'remove', 'set', 'add', 'redesign'];
const PLAN_PREF_ID = /^p[1-9]\d{0,8}$/;
const PLAN_PREF_REDESIGN = ['base', 'farm', 'both'];
export const RETREAT_KEYS = ['hp_pct', 'hits', 'potion_pct', 'min_potions', 'ally_down'];

// Normalizes a combat retreat parameter patch; drops invalid keys individually via onDrop without rejecting the whole answer.
export function normalizeRetreat(raw, { onDrop = null } = {}) {
  const drop = (msg) => { if (typeof onDrop === 'function') onDrop(msg); };
  if (raw === null) return { ok: true, clear: true, patch: null, given: 0, valid: 0, dropped: 0 };
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) {
    drop(`retreat ${show(raw)} 뺌(객체가 아님: {"hp_pct","hits","potion_pct","min_potions","ally_down"} 꼴)`);
    return { ok: false, clear: false, patch: null, given: 0, valid: 0, dropped: 1 };
  }
  const entries = Object.entries(raw);
  if (entries.length === 0) return { ok: true, clear: true, patch: null, given: 0, valid: 0, dropped: 0 };
  const patch = {};
  let given = 0, valid = 0, dropped = 0;
  for (const [k, v] of entries) {
    if (v === null || v === undefined) continue;
    given++;
    if (!RETREAT_KEYS.includes(k)) {
      dropped++;
      drop(`retreat의 알 수 없는 칸 ${show(k)} 뺌(쓸 수 있는 칸: ${RETREAT_KEYS.join('·')})`);
      continue;
    }
    const isInt = typeof v === 'number' && Number.isSafeInteger(v);
    let why = null;
    if (k === 'hp_pct' || k === 'potion_pct') {
      if (!isInt || v < 0 || v > 95) why = '값은 0~95 정수';
    } else if (k === 'hits') {
      if (!isInt || v < 0 || v > 4) why = '값은 0~4 정수';
    } else {
      if (!isInt || v < 0) why = '값은 0 이상의 정수';
    }
    if (why) {
      dropped++;
      drop(`retreat.${k} ${show(v)} 뺌(${why})`);
      continue;
    }
    patch[k] = v;
    valid++;
  }
  if (valid > 0) return { ok: true, clear: false, patch, given, valid, dropped };
  return { ok: false, clear: false, patch: null, given, valid: 0, dropped };
}
function countIsShape(g, warn, at) {
  if (!Object.hasOwn(g, 'count_is')) return;
  const raw = g.count_is;
  const v = typeof raw === 'string' ? raw.trim().toLowerCase() : raw;
  if (['gather', 'craft'].includes(g.do) && COUNT_IS.includes(v)) { g.count_is = v; return; }
  delete g.count_is;
  if (raw != null && warn) warn.push({ at, do: g.do, value: raw });
}
// An explore's angle (0..359, north 0, clockwise) goes to the mod as its where; one that is not such a number is taken out and named in warn.
function angleShape(g, warn, at) {
  if (!Object.hasOwn(g, 'angle')) return;
  const raw = g.angle;
  delete g.angle;
  if (g.do !== 'explore' || raw === null) return;
  if (Number.isInteger(raw) && raw >= 0 && raw <= 359) g.where = `angle:${raw}`;
  else if (warn) warn.push({ at, do: g.do, field: 'angle', value: raw });
}
export function goalShape(g, warn, at = 'goal') {
  if (!g || !GOAL_DO.includes(g.do)) return 'bad goal.do';
  countIsShape(g, warn, at);
  if (g.do === 'clear_floor') {
    for (const k of Object.keys(g)) if (!CLEAR_FLOOR_KEYS.includes(k) && g[k] != null) return 'clear_floor takes where and optional item only';
    if (typeof g.where !== 'string' || !g.where.trim()) return 'clear_floor needs where: tile:x,y, rect:x1,y1,x2,y2, or line:x1,y1,x2,y2';
    const w = parseClearFloorWhere(g.where);
    if (!w) return 'clear_floor where must be tile:x,y, rect:x1,y1,x2,y2, or line:x1,y1,x2,y2';
    g.where = w;
    if (Object.hasOwn(g, 'item')) {
      if (g.item === null || g.item === undefined) delete g.item;
      else {
        if (typeof g.item !== 'string') return 'clear_floor item must be a nonempty string';
        const it = g.item.trim();
        if (!it || it === 'null') return 'clear_floor item must be a nonempty string';
        g.item = it;
      }
    }
    return null;
  }
  angleShape(g, warn, at);
  if (g.max_count != null) {
    if (g.do !== 'gather') return 'max_count is only for an explicit gather ceiling';
    if (!Number.isInteger(g.max_count) || g.max_count < 1 || g.max_count > 2147483647) return 'max_count must be a positive integer';
    if (Number.isInteger(g.count) && g.count > g.max_count) return 'gather target exceeds explicit max_count';
  }
  if (g.max_order != null) {
    if (!Number.isInteger(g.max_order) || g.max_order < 1 || g.max_order > 2147483647) return 'max_order must be a positive HostOrder integer id';
    if (g.max_count == null) return 'max_order requires max_count';
  }
  if (WHERE_ONLY_DO.includes(g.do)) for (const k of Object.keys(g)) if (!WHERE_ONLY_KEYS.includes(k) && g[k] != null) return g.do + ' takes where only';
  for (const k of ['mode', 'second']) {
    if (g[k] === null || g[k] === '' || (g.do === 'explore' && g[k] === 'null')) delete g[k];
    else if (g[k] != null && typeof g[k] !== 'string') return k + ' must be a string';
  }
  if (!['farm', 'cook', 'craft', 'store', 'take', 'maintain', 'smelt', 'explore'].includes(g.do) && (g.mode != null || g.second != null)) return 'mode/second are only for life goals';
  if (['craft', 'store', 'take'].includes(g.do) && (g.mode != null || g.second != null)) return g.do + ' does not accept mode/second';
  if (g.do === 'explore') {
    if (g.second != null) return 'explore does not accept second';
    if (g.mode != null && g.mode !== 'dig') return 'explore mode must be dig';
  }
  if (g.do === 'craft' && g.where != null && typeof g.where !== 'string') return 'craft where must be a string';
  if (g.do === 'follow') {
    if (g.where === null) delete g.where;
    else if (g.where !== undefined) {
      if (typeof g.where !== 'string' || !g.where.trim()) return 'follow where must be a nonempty string';
      g.where = g.where.trim();
    }
  }
  if (g.do !== 'maintain' && Object.hasOwn(g, 'from')) {
    if (g.from === null) delete g.from;
    else if (g.from !== undefined) return 'from is only for maintain salvage';
  }
  // a gear set's name: equip with an item puts it into that set, with none it wears the set
  if (g.set === null) delete g.set;
  else if (g.set !== undefined) {
    if (g.do !== 'equip') return 'set is only for equip';
    if (typeof g.set !== 'string' || !g.set.trim()) return 'equip set must be a nonempty string';
    if ((typeof g.item !== 'string' || !g.item || g.item === 'null') && (g.where && g.where !== 'null' || g.slot != null)) return 'equip with set and no item takes set only';
  }
  if (g.do === 'maintain') {
    if (!['repair', 'reinforce', 'upgrade', 'recover', 'salvage'].includes(g.mode)) return 'maintain mode must be repair/reinforce/upgrade/recover/salvage';
    if (Object.hasOwn(g, 'from') && g.from === null) delete g.from;
    else if (g.from !== undefined) {
      if (g.mode !== 'salvage') return 'maintain from is only for salvage';
      if (typeof g.from !== 'string' || g.from !== 'unused') return 'maintain salvage from must be "unused"';
    }
    if (Object.hasOwn(g, 'count')) {
      if (g.mode === 'salvage' && g.from === 'unused') {
        if (!Number.isInteger(g.count) || g.count < 1 || g.count > 2147483647) return 'maintain salvage count must be an integer in 1..2147483647';
      } else if (!Number.isInteger(g.count) || g.count !== 1) {
        return 'maintain count must be 1';
      }
    }
    if (g.keep != null || g.second != null) return 'maintain does not accept keep/second';
    for (const k of ['item', 'where']) if (g[k] != null && typeof g[k] !== 'string') return 'maintain ' + k + ' must be a string';
    if (g.slot != null && (!Number.isInteger(g.slot) || g.slot < 0 || g.slot > 2147483647)) return 'maintain slot must be a nonnegative integer';
    if (Object.hasOwn(g, 'all') && g.all === null) delete g.all;
    else if (g.all !== undefined) {
      if (typeof g.all !== 'boolean') return 'maintain all must be a boolean';
      if (g.mode !== 'repair' && g.mode !== 'reinforce') return 'maintain all is only for repair/reinforce';
      if (g.all === false) delete g.all;
    }
    if (Object.hasOwn(g, 'slots') && g.slots === null) delete g.slots;
    else if (g.slots !== undefined) {
      if (g.mode !== 'repair' && g.mode !== 'reinforce' && g.mode !== 'salvage') return 'maintain slots is only for repair/reinforce/salvage';
      if (!Array.isArray(g.slots) || g.slots.length === 0 || g.slots.length > 64) return 'maintain slots must be an array of 1..64 nonnegative integers';
      const seenSlots = new Set();
      for (const s of g.slots) {
        if (!Number.isInteger(s) || s < 0 || s > 2147483647) return 'maintain slots must contain nonnegative integers';
        if (seenSlots.has(s)) return 'maintain slots must not contain duplicate slots';
        seenSlots.add(s);
      }
      if (g.slot != null) return `maintain ${g.mode} cannot specify both slot and slots`;
      if (g.item != null && g.item !== '' && g.item !== 'null') {
        return `maintain ${g.mode}에서 slots와 item은 함께 쓸 수 없음 — slots 또는 item 중 하나만 남기세요`;
      }
      if (Object.hasOwn(g, 'count') && g.count != null) return `maintain ${g.mode} cannot specify count with slots`;
      if (g.all === true) return `maintain ${g.mode} cannot specify both slots and all`;
      if (g.from != null) return 'maintain salvage cannot specify both slots and from';
    }
    if (g.all === true) {
      if (g.slot != null) return `maintain ${g.mode} cannot specify slot with all`;
      if (g.slots != null) return `maintain ${g.mode} cannot specify both slots and all`;
      if (Object.hasOwn(g, 'count') && g.count != null) return `maintain ${g.mode} cannot specify count with all`;
    }
    if ((g.mode === 'upgrade' || g.mode === 'reinforce' && g.slots == null && g.all !== true) && (!g.item || g.item === 'null' || g.slot == null))
      return g.mode === 'upgrade' ? 'maintain upgrade needs both item and slot' : 'maintain reinforce needs both item and slot, or slots, or all:true';
    // 분해: 단건(item + slot), 가방 복수(slots), 본 기지 상자의 안 씀 장비 일괄(from:"unused" + 선택 item/count)
    if (g.mode === 'salvage') {
      if (g.from === 'unused') {
        if (g.slot != null) return 'maintain salvage cannot specify slot with from';
        if (g.slots != null) return 'maintain salvage cannot specify both slots and from';
        if (g.all === true) return 'maintain salvage cannot specify all with from';
        if (g.item === null || g.item === '' || g.item === 'null') delete g.item;
      } else if (g.slots == null) {
        if (!g.item || g.item === 'null' || g.slot == null) return 'maintain salvage needs both item and slot (the exact bag slot and the name of the item in it)';
      }
    }
    // unusedfix-8c (사용자 결정 2026-11-20; a live-like reply put the equipment slot there: "where":"legs"): a where that is no station word at all
    // is taken as left out (brief: no where = the one such station known; several: the mod's rule as before) and logged (plan.jsonl
    // maintain_where_dropped); a station word that is malformed is still refused below
    if (typeof g.where === 'string' && g.where && g.where !== 'null' && !g.where.startsWith('station:')) { if (warn) warn.push({ at, do: g.do, field: 'where', value: g.where }); delete g.where; }
    if (g.where && g.where !== 'null') {
      // 가방상자 실기결함 2: the kind alone (station:UpgradeForge) is taken; the mod fills the tile when one is known
      const station = /^station:[^@]+@([+-]?\d+),([+-]?\d+)$/.exec(g.where);
      const bare = /^station:[A-Za-z0-9_]+$/.test(g.where);
      if (!bare && (!station || station.slice(1).some(x => Number(x) < -2147483648 || Number(x) > 2147483647))) return 'maintain where must be station:<ObjectID>@x,y (or station:<ObjectID> when one such station is known)';
    }
  }
  // 2026-11-08 자동 가공: smelt put (item + count: the material of count results) / take (item, count optional; shared
  // base 2026-11-09: whoever put it). where optional, station:<ObjectID>@x,y. The mod checks the station and recipe.
  if (g.do === 'smelt') {
    if (!['put', 'take'].includes(g.mode)) return 'smelt mode must be put/take';
    if (g.second != null || g.keep != null || g.slot != null) return 'smelt does not accept second/keep/slot';
    for (const k of ['item', 'where']) if (g[k] != null && typeof g[k] !== 'string') return 'smelt ' + k + ' must be a string';
    if (g.count != null && (!Number.isInteger(g.count) || g.count < 1 || g.count > 2147483647)) return 'smelt count must be an integer in 1..2147483647';
    if (g.mode === 'put' && (typeof g.item !== 'string' || !g.item || g.count == null)) return 'smelt put needs item (the result) and count';
    if (g.where && g.where !== 'null') {
      const station = /^station:[^@]+@([+-]?\d+),([+-]?\d+)$/.exec(g.where);
      if (!station || station.slice(1).some(x => Number(x) < -2147483648 || Number(x) > 2147483647)) return 'smelt where must be station:<ObjectID>@x,y';
    }
  }
  if (g.do === 'farm' || g.do === 'cook') {
    for (const k of ['item', 'where']) if (g[k] != null && typeof g[k] !== 'string') return 'life ' + k + ' must be a string';
    if (g.count != null && (!Number.isInteger(g.count) || g.count < 1 || g.count > 2147483647)) return 'life count must be an integer in 1..2147483647';
    if (g.count != null && !g.mode) return 'life count needs mode';
    if (g.keep != null || g.slot != null) return 'farm/cook do not accept keep/slot';
    if (g.do === 'farm') {
      if (g.mode != null && !['hoe', 'plant', 'water', 'fill', 'harvest'].includes(g.mode)) return 'bad farm mode';
      if (g.second != null) return 'farm does not accept second';
      if (!g.mode && g.item) return 'farm item needs mode';
      if (['hoe', 'fill'].includes(g.mode) && g.item) return 'farm hoe/fill do not accept item';
      if (g.mode === 'fill' && g.count != null && g.count !== 1) return 'farm fill count must be 1';
    } else {
      if (g.mode != null && !['put', 'fill', 'take', 'wait'].includes(g.mode)) return 'bad cook mode';
      if (g.second != null && g.mode !== 'put') return 'cook second is only for put';
      if (g.mode === 'wait' && (g.count != null || g.item)) return 'cook wait does not accept count/item';
    }
  }
  // 실기 D9 (2026-11-09): recover_grave opens this member's own grave; where optional (the grave tile, tile:x,y — the mod
  // checks the place and the grave), nothing else
  if (g.do === 'recover_grave') {
    if (g.where != null && g.where !== 'null' && typeof g.where !== 'string') return 'recover_grave where must be a string';
    for (const k of ['item', 'count', 'keep', 'slot']) if (g[k] != null) return 'recover_grave takes where only';
  }
  // sleep: the verb alone (the mod picks the bed). use: one use of a bag item, the slot optional; a count is 1 or left out
  if (g.do === 'sleep') {
    for (const k of ['item', 'count', 'slot', 'where', 'keep', 'slots', 'all']) if (g[k] != null) return 'sleep takes no arguments';
  }
  if (g.do === 'use') {
    for (const k of ['where', 'keep', 'slots', 'all']) if (g[k] != null) return 'use does not accept where/keep/slots/all';
    if (typeof g.item !== 'string' || !g.item || g.item === 'null') return 'use needs item';
    if (g.count != null && (!Number.isInteger(g.count) || g.count < 1 || g.count > 2147483647)) return 'use count must be positive integer';
    if (g.slot != null && (!Number.isInteger(g.slot) || g.slot < 0 || g.slot > 2147483647)) return 'use slot must be a nonnegative integer';
  }
  // look: open one chest and read it (nothing moved). sort_chest: open one chest and ask its sort. A where naming one chest or one
  // chest area (the mod picks one chest of an area), nothing else (the other keys: CHEST_POINT_KEYS above)
  if (CHEST_POINT_DO.includes(g.do) && (typeof g.where !== 'string' || !CHEST_POINT_WHERE.test(g.where))) return g.do + ' needs where: chest:x,y, chest:<ID>@x,y, area:x,y,size or base:area:x,y,size';
  if (g.do === 'pickup') {
    if (typeof g.where !== 'string' || !g.where.trim()) return 'pickup needs where: tile:x,y';
    const tile = parseTileWhere(g.where);
    if (!tile) return 'pickup where must be tile:x,y';
    g.where = tile.norm;
  }
  if (g.do === 'hunt') {
    for (const k of ['count', 'keep', 'slot', 'slots', 'all']) {
      if (Object.hasOwn(g, k)) {
        if (g[k] === null) delete g[k];
        else return 'hunt does not accept count/keep/slot/slots/all';
      }
    }
    if (g.item === null) delete g.item;
    if (g.where === null) delete g.where;
    if (g.item != null && typeof g.item !== 'string') return 'hunt item must be a string';
    if (g.where != null && typeof g.where !== 'string') return 'hunt where must be a string';
    if (typeof g.item === 'string') {
      const t = g.item.trim();
      if (!t || t === 'null') delete g.item;
      else g.item = t;
    }
    if (typeof g.where === 'string') {
      const t = g.where.trim();
      if (!t || t === 'null') delete g.where;
      else g.where = t;
    }
    const hasItem = typeof g.item === 'string';
    const hasWhere = typeof g.where === 'string';
    if (!hasItem && !hasWhere) return 'hunt needs item or where';
    if (hasItem && !ITEM_NAME.test(g.item)) return 'hunt item must be a valid ObjectID name';
    if (hasWhere) {
      const boss = /^boss:([A-Za-z][A-Za-z0-9_]{0,63})@([+-]?\d+),([+-]?\d+)$/.exec(g.where);
      const tile = parseTileWhere(g.where);
      if (!boss && !tile) return 'hunt where must be boss:<ObjectID>@x,y or tile:x,y';
      if (boss && [boss[2], boss[3]].some(x => Number(x) < -2147483648 || Number(x) > 2147483647)) return 'hunt where must be boss:<ObjectID>@x,y or tile:x,y';
      if (boss && hasItem && boss[1].toLowerCase() !== g.item.toLowerCase()) return 'hunt item and where boss mismatch';
    }
  }
  if (g.do === 'store' && g.item != null && typeof g.item !== 'string') return 'store item must be a string';
  if ((g.do === 'gather' || g.do === 'craft') && (typeof g.item !== 'string' || !Number.isInteger(g.count))) return g.do + ' needs item and integer count';
  // 제작대-놓기: goto needs a where; place an item, where optional (base), count optional (1). The mod checks the values.
  if (g.do === 'goto' && typeof g.where !== 'string') return 'goto needs where (a place)';
  if (g.do === 'place' && (typeof g.item !== 'string' || (g.where != null && typeof g.where !== 'string') || (g.count != null && !Number.isInteger(g.count)))) return 'place needs item (where a string, count an integer when given)';
  if (INVENTORY_DO.includes(g.do) || g.do === 'store') {
    if (g.where != null && typeof g.where !== 'string') return 'inventory where must be a string';
    for (const k of ['count', 'keep', 'slot']) if (g[k] != null && (!Number.isInteger(g[k]) || g[k] < 0 || g[k] > 2147483647)) return 'inventory ' + k + ' must be an integer in 0..2147483647';
    if (g.do !== 'store' && g.keep != null) return 'keep is only for store';
    if (g.do === 'equip' && typeof g.item !== 'string' && (g.set == null || g.item != null)) return 'equip needs item or set';
    if (!['store', 'unequip', 'equip'].includes(g.do) && typeof g.item !== 'string') return g.do + ' needs item';
    if (g.do === 'unequip' && typeof g.item !== 'string' && typeof g.where !== 'string' && g.slot == null) return 'unequip needs item or equipment slot';
    if (g.do === 'give' && (typeof g.where !== 'string' || !g.where.trim())) return 'give needs recipient in where';
    if (['equip', 'unequip', 'hold'].includes(g.do) && g.count != null && g.count !== 1) return 'equipment action count must be 1';
    if (['take', 'drop', 'give'].includes(g.do) && g.count === 0) return 'transfer count must be positive';
  }
  return null;
}

// An answer's "about" as memory keys (2026-11-11 기억 연결), the same rule as the mod's AIPlanProtocol.AboutKey / AboutKeys:
// strings only, each made one form by aboutKey, no key twice (compared after that), the first ABOUT_MAX kept. null when
// not an array or nothing valid is left.
// aboutKey: white space around the whole and around what follows the prefix goes ("p: Host" -> "p:Host"); the
// prefix is o: / n: / area: / p: with something after it; o: is digits only and loses leading zeros ("o:007" -> "o:7");
// over ABOUT_MAX_LEN characters after that: dropped, not cut. The white space is one fixed set on both sides (the mod's
// AboutWs): String.prototype.trim and .NET's Trim differ (U+0085), so neither is used.
export const ABOUT_MAX = 6, ABOUT_MAX_LEN = 60;
const ABOUT_WS = /^[\u0009-\u000D\u0020\u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]+|[\u0009-\u000D\u0020\u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]+$/g;
const aboutTrim = (s) => s.replace(ABOUT_WS, '');
function parseAboutKey(x) {
  if (typeof x !== 'string') return { key: null, why: '글자가 아님' };
  const k = aboutTrim(x);
  const m = /^(o|n|area|p):/.exec(k);
  if (!m) return { key: null, why: '접두사는 o:·n:·area:·p: 가운데 하나' };
  let rest = aboutTrim(k.slice(m[0].length));
  if (!rest) return { key: null, why: '접두사 뒤 이름이 비어 있음' };
  if (m[1] === 'o') {
    if (!/^[0-9]+$/.test(rest)) return { key: null, why: 'o: 뒤는 숫자만 씀' };
    rest = rest.replace(/^0+(?=[0-9])/, '');
  }
  const key = m[0] + rest;
  return key.length <= ABOUT_MAX_LEN ? { key, why: null } : { key: null, why: `${ABOUT_MAX_LEN}자 초과` };
}
export function aboutKey(x) { return parseAboutKey(x).key; }
export function aboutKeys(v, onDrop = null) {
  if (!Array.isArray(v)) {
    if (v != null) onDrop?.(`about ${show(v)} 뺌(목록이 아님: ["o:번호", "n:이름", "area:바이옴", "p:이름"] 꼴)`);
    return null;
  }
  const keys = [], seen = new Set();
  for (const [i, x] of v.entries()) {
    const { key, why } = parseAboutKey(x);
    if (!key) { onDrop?.(`about[${i}] ${show(x)} 뺌(${why})`); continue; }
    if (seen.has(key)) continue;
    seen.add(key);
    if (keys.length >= ABOUT_MAX) onDrop?.(`about[${i}] ${show(x)} 뺌(최대 ${ABOUT_MAX}개까지만 받음)`);
    else keys.push(key);
  }
  return keys.length ? keys : null;
}

// plan.mjs joins the bounded drop messages into shape_dropped for the next report's
// timeline my_decision.effects(answer_partial_rejected).
const SHOW_MAX = 80, DROPS_MAX = 8;
const cut = (t) => {
  const cs = [...t];
  return cs.length > SHOW_MAX ? cs.slice(0, SHOW_MAX).join('') + '…' : t;
};
const show = (v) => { let t; try { t = JSON.stringify(v); } catch { t = String(v); } return cut(t === undefined ? String(v) : t); };
export function dropsText(drops) {
  if (!Array.isArray(drops) || drops.length === 0) return undefined;
  const head = drops.slice(0, DROPS_MAX).join(' / ');
  return drops.length > DROPS_MAX ? `${head} / 외 ${drops.length - DROPS_MAX}개` : head;
}
const ITEM_NAME = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;
const NAME_WHY = '영문자로 시작하고 영문·숫자·_만 쓰는 ObjectID 이름', ORDER_WHY = `값은 ${ORDER_VALUES.join('·')} 가운데 하나`;
const posInt = (v) => Number.isInteger(v) && v >= 1 && v <= 2147483647;

export function normalizeTactic(raw, { decision, onDrop = () => {} }) {
  const reject = (why) => { onDrop(why); return undefined; };
  if (!['set', 'keep', 'hold'].includes(decision)) return reject('tactic: set·keep·hold 답에서만 쓸 수 있어 제외함');
  if (raw === null) return null;
  if (typeof raw !== 'object' || Array.isArray(raw)) return reject('tactic: 객체 또는 null이 아니어서 제외함');
  if (!Object.keys(raw).length) return null;
  for (const [k, value] of Object.entries(raw)) {
    if (k !== 'intent' && k !== 'anchor' && value != null) onDrop(`tactic.${k}: 지원하지 않는 칸 제외(intent·anchor만 사용)`);
  }
  const intent = typeof raw.intent === 'string' ? raw.intent.replace(/[\x00-\x1f\x7f]/g, ' ').trim().slice(0, 120) : '';
  if (!intent) return reject('tactic.intent: 비어 있어 tactic을 제외함');
  const patch = { intent };
  if (raw.anchor != null && raw.anchor !== '') {
    const tw = parseTileWhere(raw.anchor);
    if (tw) patch.anchor = tw.norm;
    else onDrop(`tactic.anchor: 잘못된 타일 좌표 '${String(raw.anchor).slice(0, 40)}' 제외`);
  }
  return patch;
}

export function shape(a, warn, drops, opts = null) {
  const drop = (t) => { if (drops) drops.push(t); };
  if (!a || typeof a !== 'object') return 'no-json';
  if (!['set', 'keep', 'hold', 'ask'].includes(a.decision)) return 'bad decision';   // keep: go on (자연어 명령)
  if (a.decision === 'set') {
    // a plan (합의 3e): "plan" is a list of goal steps (the mod takes up to its upperPlanMaxSteps); else the one "goal"
    if (a.plan != null) {
      if (!Array.isArray(a.plan) || a.plan.length === 0) return `plan must be a nonempty list of goals`;
      for (let i = 0; i < a.plan.length; i++) { const e = goalShape(a.plan[i], warn, `plan[${i}]`); if (e) return `plan[${i}]: ${e}`; }
    } else if (a.goal && typeof a.goal === 'object' && !Array.isArray(a.goal) && a.goal.do === 'hold'
      && Object.entries(a.goal).every(([k, v]) => k === 'do' || v === null || v === undefined)) {
      // Bare {"do":"hold"} with no arguments is normalized to a wait decision.
      a.decision = 'hold';
      delete a.goal;
      drop('goal.do "hold"(인자 없음)을 대기(decision "hold")로 정규화함 — 손에 들기는 item 필수');
    } else {
      const e = goalShape(a.goal, warn, 'goal');
      if (e) return e;
    }
  }
  // a JSON null text field is no field (재검수 작은 지적 5: the mod read "say": null as the text "null")
  for (const k of ['say', 'why', 'problem', 'order', 'orders']) if (a[k] === null) delete a[k];
  if (a.say != null && typeof a.say !== 'string') return 'bad say';
  if (a.problem != null && typeof a.problem !== 'string') return 'bad problem';   // a problem report (자연어 명령)
  // the host instruction (자연어 명령); a value outside the five is dropped and told, not a reason to ask again (검수 작은 지적 2)
  if (a.order != null && !ORDER_VALUES.includes(a.order)) { drop(`order ${show(a.order)} 뺌(${ORDER_WHY}: order 없는 답으로 처리됨)`); delete a.order; }
  // valuable kinds (2026-11-08): {"<ObjectID>": true|false}; entries that are not booleans are dropped, a non-object too
  if (a.valuable != null) {
    if (typeof a.valuable !== 'object' || Array.isArray(a.valuable)) { drop(`valuable ${show(a.valuable)} 뺌(객체가 아님: {"<ObjectID>": true|false} 꼴)`); delete a.valuable; }
    else {
      for (const [k, v] of Object.entries(a.valuable)) {
        const why = !ITEM_NAME.test(k) ? NAME_WHY : typeof v !== 'boolean' ? '값은 true나 false' : null;
        if (why) { drop(`valuable의 ${show(k)}: ${show(v)} 뺌(${why})`); delete a.valuable[k]; }
      }
      if (Object.keys(a.valuable).length === 0) delete a.valuable;
    }
  }
  // "lock": {"<ObjectID>": true | false | 0 … 9999} — how much of each named item a store without an item keeps in the bag (true: all,
  // n: n of them, false / 0: unlocked). Like valuable: an entry of a bad name or value is dropped (the rest stays), a non-object or an
  // empty one too. The mod reads it the same way (AIPlanProtocol.LockNameOk · LockValueOf) and refuses gear names and a new item past 30
  if (a.lock != null) {
    if (typeof a.lock !== 'object' || Array.isArray(a.lock)) { drop(`lock ${show(a.lock)} 뺌(객체가 아님: {"<품목>": 남길 수|true|false} 꼴)`); delete a.lock; }
    else {
      for (const [k, v] of Object.entries(a.lock)) {
        const why = !ITEM_NAME.test(k) ? NAME_WHY : !(typeof v === 'boolean' || (Number.isInteger(v) && v >= 0 && v <= 9999)) ? '값은 남길 수(0~9999 정수)·true·false' : null;
        if (why) { drop(`lock의 ${show(k)}: ${show(v)} 뺌(${why})`); delete a.lock[k]; }
      }
      if (Object.keys(a.lock).length === 0) delete a.lock;
    }
  }
  if (a.hotbar != null) {
    if (typeof a.hotbar !== 'object' || Array.isArray(a.hotbar)) { drop(`hotbar ${show(a.hotbar)} 뺌(객체가 아님: {"<품목>": true|false} 꼴)`); delete a.hotbar; }
    else {
      for (const [k, v] of Object.entries(a.hotbar)) {
        const why = !ITEM_NAME.test(k) ? NAME_WHY : typeof v !== 'boolean' ? '값은 true·false' : null;
        if (why) { drop(`hotbar의 ${show(k)}: ${show(v)} 뺌(${why})`); delete a.hotbar[k]; }
      }
      if (Object.keys(a.hotbar).length === 0) delete a.hotbar;
    }
  } else delete a.hotbar;
  // 안 쓰는 물건 정리 X6 (2026-11-19, design.md 4-3, 결정 N3): "gear": {"u1": "keep" | "share" | "unused"} — the LLM's judgment of the gear pieces
  // its report numbered in tidy_ask.gear. A value is read without case and spaces at the ends (kept lower case); an entry of a bad key
  // (^u[0-9]{1,3}$) or value is dropped (the rest stays), a non-object or an empty one too. The mod reads it the same way
  // (AIPlanProtocol.GearKeyOk · GearValueOf) and refuses another report's numbers, changed pieces and the 21st on by number in its next report
  if (a.gear != null) {
    if (typeof a.gear !== 'object' || Array.isArray(a.gear)) { drop(`gear ${show(a.gear)} 뺌(객체가 아님: {"u1": "keep"|"share"|"unused"} 꼴)`); delete a.gear; }
    else {
      for (const [k, v] of Object.entries(a.gear)) {
        const w = typeof v === 'string' ? v.trim().toLowerCase() : null;
        const why = !/^u[0-9]{1,3}$/.test(k) ? '번호는 tidy_ask.gear의 u1 꼴' : !['keep', 'share', 'unused'].includes(w) ? '값은 keep·share·unused' : null;
        if (why) { drop(`gear의 ${show(k)}: ${show(v)} 뺌(${why})`); delete a.gear[k]; } else a.gear[k] = w;
      }
      if (Object.keys(a.gear).length === 0) delete a.gear;
    }
  }
  // "gone": {"f12": "forget"} — base facilities gone from their tile that are forgotten, by the number of their row in
  // state.world.base_gone. Read like gear: an entry of a bad key (^f[0-9]{1,6}$) or value is dropped (the rest stays), a non-object
  // or an empty one too. The mod reads it the same way (AIPlanProtocol.GoneKeyOf · GoneValueOk)
  if (a.gone != null) {
    if (typeof a.gone !== 'object' || Array.isArray(a.gone)) { drop(`gone ${show(a.gone)} 뺌(객체가 아님: {"f12": "forget"} 꼴)`); delete a.gone; }
    else {
      for (const [k, v] of Object.entries(a.gone)) {
        const w = typeof v === 'string' ? v.trim().toLowerCase() : null;
        const why = !/^f[0-9]{1,6}$/.test(k) ? '번호는 state.world.base_gone의 f12 꼴' : w !== 'forget' ? '값은 forget' : null;
        if (why) { drop(`gone의 ${show(k)}: ${show(v)} 뺌(${why})`); delete a.gone[k]; } else a.gone[k] = w;
      }
      if (Object.keys(a.gone).length === 0) delete a.gone;
    }
  }
  // 2026-11-08 목표계층: "step" (keep / ask only; the mod refuses it with set / hold and says so in the next report)
  // and "extra" (the whole secondary-goal list). No caps on counts or list length: positive integers and ObjectID names.
  // Review 작은 것 3 (2026-11-08): like the game, a bad step / extra part is dropped, never the whole answer (set, say and
  // order stay). step: unknown keys and "stop": false go; a bad count goes; count with stop true, or nothing left: no step.
  // extra: entries of a bad shape go (the game drops unknown items / bad counts by name in the next report); a list whose
  // every entry was bad is left out (unchanged), so a bad answer never clears the secondary goals.
  // 문구 BC L20: every such drop (not "stop": false alone, not a non-string why) is one line in drops.
  if (a.step === null) delete a.step;
  if (a.step != null) {
    const s = a.step;
    if (typeof s !== 'object' || Array.isArray(s)) { drop(`step ${show(s)} 뺌(객체가 아님: {"count": N} 또는 {"stop": true})`); delete a.step; }
    else {
      const given = show(s);
      const noop = Object.keys(s).length === 1 && s.stop === false;   // 검수 사소 3: {"stop": false} alone means nothing to do — no line
      for (const k of Object.keys(s)) if (k !== 'count' && k !== 'stop') { drop(`step의 ${cut(k)} 칸 뺌(step은 count나 stop만 받음)`); delete s[k]; }
      if (s.count != null && !posInt(s.count)) { drop(`step.count ${show(s.count)} 뺌(1 이상의 정수여야 함)`); delete s.count; }
      if (s.stop != null && s.stop !== true && s.stop !== false) drop(`step.stop ${show(s.stop)} 뺌(true만 받음)`);
      if (s.stop !== true) delete s.stop;
      if (s.count != null && s.stop) { drop(`step ${given} 통째로 뺌(count와 stop을 함께 줌: 둘 가운데 하나만)`); delete a.step; }
      else if (s.count == null && !s.stop) { if (!noop) drop(`step ${given} 통째로 뺌(남은 칸 없음: {"count": N} 또는 {"stop": true})`); delete a.step; }
    }
  }
  if (a.extra === null) delete a.extra;
  if (a.extra != null) {
    if (!Array.isArray(a.extra)) { drop(`extra ${show(a.extra)} 뺌(목록이 아님: [{"item", "count", "why"}] 꼴)`); delete a.extra; }
    else {
      const given = a.extra.length, seen = new Set();
      a.extra = a.extra.filter((e, i) => {
        const bad = (why) => { drop(`extra[${i}] ${show(e)} 뺌(${why})`); return false; };
        if (!e || typeof e !== 'object' || Array.isArray(e)) return bad('객체가 아님');
        if (typeof e.item !== 'string' || !ITEM_NAME.test(e.item)) return bad('item은 영문자로 시작하고 영문·숫자·_만 쓰는 ObjectID 이름');
        if (!posInt(e.count)) return bad('count는 1 이상의 정수');
        if (e.why != null && typeof e.why !== 'string') delete e.why;
        if (seen.has(e.item)) return bad('같은 item이 앞에 있음');
        seen.add(e.item);
        return true;
      });
      if (given > 0 && a.extra.length === 0) { drop('extra의 모든 항목이 잘못되어 보조 목표를 바꾸지 않음'); delete a.extra; }
    }
  }
  // 실기 D7 (2026-11-09): "avoid" — the whole avoid-zone list [{at, r, why}] (kept until changed, no expiry; [] clears).
  // Like extra: entries of a bad shape go (at a nonempty string, r a positive integer, why a string; other keys dropped;
  // a place given twice keeps the first); a list whose every entry was bad is left out (unchanged). The game checks the
  // place form and names what it drops in the next report.
  if (a.avoid === null) delete a.avoid;
  if (a.avoid != null) {
    if (!Array.isArray(a.avoid)) { drop(`avoid ${show(a.avoid)} 뺌(목록이 아님: [{"at", "r", "why"}] 꼴)`); delete a.avoid; }
    else {
      const given = a.avoid.length, seen = new Set();
      a.avoid = a.avoid.filter((e, i) => {
        const bad = (why) => { drop(`avoid[${i}] ${show(e)} 뺌(${why})`); return false; };
        if (!e || typeof e !== 'object' || Array.isArray(e)) return bad('객체가 아님');
        if (typeof e.at !== 'string' || !e.at.trim()) return bad('at은 비지 않은 장소 글');
        if (!posInt(e.r)) return bad('r은 1 이상의 정수');
        if (e.why != null && typeof e.why !== 'string') delete e.why;
        for (const k of Object.keys(e)) if (!['at', 'r', 'why'].includes(k)) delete e[k];
        const key = e.at.trim();
        if (seen.has(key)) return bad('같은 at이 앞에 있음');
        seen.add(key);
        return true;
      });
      if (given > 0 && a.avoid.length === 0) { drop('avoid의 모든 항목이 잘못되어 피할 곳을 바꾸지 않음'); delete a.avoid; }
    }
  }
  // 제작쪽 실기결함 2 (2026-11-13): "base" — the world's base actions the host asked for, [{do, at}] (one object alone is one
  // action). Entries of a bad shape go, each told (do one of BASE_ACTIONS, at a nonempty string or absent = the host's tile; other keys
  // dropped, but area_redo's note: a string, trimmed, BASE_NOTE_MAX chars at most, gone when empty); nothing left: no base
  // field. The game applies them only while the answer follows or ends a host instruction (order / orders follow or done)
  // and names what it did not apply in the next report.
  if (a.base === null) delete a.base;
  if (a.base != null) {
    const list = Array.isArray(a.base) ? a.base : typeof a.base === 'object' ? [a.base] : null;
    if (!list) { drop(`base ${show(a.base)} 뺌(목록이 아님: [{"do", "at"}] 꼴)`); delete a.base; }
    else {
      const one = !Array.isArray(a.base);
      a.base = list.filter((e, i) => {
        const label = one ? 'base' : `base[${i}]`;
        const bad = (why) => { drop(`${label} ${show(e)} 뺌(${why})`); return false; };
        if (!e || typeof e !== 'object' || Array.isArray(e)) return bad('객체가 아님');
        if (!BASE_ACTIONS.includes(e.do)) return bad(`do는 ${BASE_ACTIONS.join('·')}`);
        if (e.at === null) delete e.at;
        if (e.at != null && (typeof e.at !== 'string' || !e.at.trim())) return bad('at은 비지 않은 장소 글');
        const keep = e.do === 'area_redo' ? ['do', 'at', 'note'] : ['do', 'at'];
        for (const k of Object.keys(e)) if (!keep.includes(k)) {
          drop(`${label}의 알 수 없는 칸 ${show(k)} 뺌(쓸 수 있는 칸: ${keep.join('·')})`);
          delete e[k];
        }
        if (Object.hasOwn(e, 'note')) {
          const note = e.note;
          const trimmed = typeof note === 'string' ? note.trim() : '';
          if (!trimmed) {
            if (note != null) drop(`${label}의 note ${show(note)} 뺌(${typeof note === 'string' ? '비지 않은 글자' : '글자가 아님'})`);
            delete e.note;
          } else {
            const chars = [...trimmed];
            if (chars.length > BASE_NOTE_MAX) drop(`${label}의 note는 앞 ${BASE_NOTE_MAX}자만 유지했고 초과분은 잘림`);
            e.note = chars.slice(0, BASE_NOTE_MAX).join('');
          }
        }
        return true;
      });
      if (a.base.length === 0) delete a.base;
    }
  }
  // "plan_pref": host base/farm design preference updates and optional immediate redesign request.
  // Accepts clear, remove, set, add, redesign; bad parts are dropped individually and reported in drops.
  if (a.plan_pref === null) delete a.plan_pref;
  if (a.plan_pref !== undefined) {
    const p = a.plan_pref;
    if (!p || typeof p !== 'object' || Array.isArray(p)) {
      drop(`plan_pref ${show(p)} 뺌(객체가 아님: {"add","set","remove","clear","redesign"} 꼴)`);
      delete a.plan_pref;
    } else {
      for (const k of Object.keys(p)) if (!PLAN_PREF_KEYS.includes(k)) {
        drop(`plan_pref의 알 수 없는 칸 ${show(k)} 뺌(쓸 수 있는 칸: ${PLAN_PREF_KEYS.join('·')})`);
        delete p[k];
      }
      if (Object.hasOwn(p, 'clear')) {
        if (p.clear === false || p.clear === null || p.clear === undefined) delete p.clear;
        else if (p.clear !== true) { drop(`plan_pref.clear ${show(p.clear)} 뺌(true만 받음)`); delete p.clear; }
      }
      if (Object.hasOwn(p, 'remove')) {
        if (p.remove === null || p.remove === undefined) delete p.remove;
        else if (typeof p.remove !== 'string' && !Array.isArray(p.remove)) {
          drop(`plan_pref.remove ${show(p.remove)} 뺌(목록이나 문자열이 아님: ["p1"] 꼴)`);
          delete p.remove;
        } else {
          const one = typeof p.remove === 'string';
          const list = one ? [p.remove] : p.remove;
          const out = [];
          for (const [i, v] of list.entries()) {
            const label = one ? 'plan_pref.remove' : `plan_pref.remove[${i}]`;
            const id = typeof v === 'string' ? v.trim().toLowerCase() : '';
            if (!PLAN_PREF_ID.test(id)) drop(`${label} ${show(v)} 뺌(번호는 p1 꼴)`);
            else out.push(id);
          }
          if (out.length) p.remove = out; else delete p.remove;
        }
      }
      if (Object.hasOwn(p, 'set')) {
        if (p.set === null || p.set === undefined) delete p.set;
        else if (typeof p.set !== 'object' || Array.isArray(p.set)) {
          drop(`plan_pref.set ${show(p.set)} 뺌(객체가 아님: {"p1": "내용"} 꼴)`);
          delete p.set;
        } else {
          const out = {};
          for (const [k, v] of Object.entries(p.set)) {
            const id = k.trim().toLowerCase();
            if (!PLAN_PREF_ID.test(id)) { drop(`plan_pref.set의 ${show(k)}: ${show(v)} 뺌(번호는 p1 꼴)`); continue; }
            const trimmed = typeof v === 'string' ? v.trim() : '';
            if (!trimmed) { drop(`plan_pref.set의 ${show(id)}: ${show(v)} 뺌(${typeof v === 'string' ? '비지 않은 글자' : '글자가 아님'})`); continue; }
            const chars = [...trimmed];
            if (chars.length > PLAN_PREF_TEXT_MAX) drop(`plan_pref.set의 ${show(id)}는 앞 ${PLAN_PREF_TEXT_MAX}자만 유지했고 초과분은 잘림`);
            out[id] = chars.slice(0, PLAN_PREF_TEXT_MAX).join('');
          }
          if (Object.keys(out).length) p.set = out; else delete p.set;
        }
      }
      if (Object.hasOwn(p, 'add')) {
        if (p.add === null || p.add === undefined) delete p.add;
        else if (typeof p.add !== 'string' && !Array.isArray(p.add)) {
          drop(`plan_pref.add ${show(p.add)} 뺌(목록이나 문자열이 아님: ["내용"] 꼴)`);
          delete p.add;
        } else {
          const one = typeof p.add === 'string';
          const list = one ? [p.add] : p.add;
          const out = [];
          for (const [i, v] of list.entries()) {
            const label = one ? 'plan_pref.add' : `plan_pref.add[${i}]`;
            const trimmed = typeof v === 'string' ? v.trim() : '';
            if (!trimmed) { drop(`${label} ${show(v)} 뺌(${typeof v === 'string' ? '비지 않은 글자' : '글자가 아님'})`); continue; }
            const chars = [...trimmed];
            if (chars.length > PLAN_PREF_TEXT_MAX) drop(`${label}는 앞 ${PLAN_PREF_TEXT_MAX}자만 유지했고 초과분은 잘림`);
            out.push(chars.slice(0, PLAN_PREF_TEXT_MAX).join(''));
          }
          if (out.length) p.add = out; else delete p.add;
        }
      }
      if (Object.hasOwn(p, 'redesign')) {
        const raw = p.redesign;
        if (raw === null || raw === undefined || raw === false) delete p.redesign;
        else if (typeof raw === 'string') {
          const w = raw.trim().toLowerCase();
          if (!w || w === 'none') delete p.redesign;
          else if (PLAN_PREF_REDESIGN.includes(w)) p.redesign = w;
          else { drop(`plan_pref.redesign ${show(raw)} 뺌(값은 ${PLAN_PREF_REDESIGN.join('·')} 가운데 하나)`); delete p.redesign; }
        } else {
          drop(`plan_pref.redesign ${show(raw)} 뺌(값은 ${PLAN_PREF_REDESIGN.join('·')} 가운데 하나)`);
          delete p.redesign;
        }
      }
      if (Object.keys(p).length === 0) delete a.plan_pref;
    }
  }
  // "farm_plan": "again" — any member asks the base design for the farm plan made again (the mod: AIPlanner.ApplyFarmPlanAsk). "again"
  // (case and spaces aside) or true is kept as "again"; anything else is dropped and told (shape_dropped). A JSON null is no field.
  if (a.farm_plan === null || a.farm_plan === false) delete a.farm_plan;
  if (a.farm_plan !== undefined) {
    if (a.farm_plan === true || (typeof a.farm_plan === 'string' && a.farm_plan.trim().toLowerCase() === 'again')) a.farm_plan = 'again';
    else { drop(`farm_plan은 "again"만 씀: ${show(a.farm_plan)}은 적용하지 않음`); delete a.farm_plan; }
  }
  // earlier open host instructions (재검수 R3): {"<id>": value}; entries with a bad id or value are dropped, a non-object too
  if (a.orders != null) {
    if (typeof a.orders !== 'object' || Array.isArray(a.orders)) { drop(`orders ${show(a.orders)} 뺌(객체가 아님: {"<id>": "follow"} 꼴)`); delete a.orders; }
    else {
      for (const [id, v] of Object.entries(a.orders)) {
        const why = !/^[1-9]\d{0,8}$/.test(id) ? 'id는 state.work.host_orders의 지시 번호' : !ORDER_VALUES.includes(v) ? `${ORDER_WHY}: 그 id 없는 답으로 처리됨` : null;
        if (why) { drop(`orders의 ${show(id)}: ${show(v)} 뺌(${why})`); delete a.orders[id]; }
      }
      if (Object.keys(a.orders).length === 0) delete a.orders;
    }
  }
  // "about" (2026-11-11 기억 연결): the memory keys the answer is about. A bad part is dropped, never the whole answer:
  // the mod writes the keys into the d.about of the chat / order / plan_result events this answer makes.
  if (a.about !== undefined) { const k = aboutKeys(a.about, drop); if (k) a.about = k; else delete a.about; }
  // "coop": shared cooperation board operations (single object or array <= COOP_MAX). Invalid entries are dropped into drops without rejecting the answer.
  if (a.coop === null) delete a.coop;
  if (a.coop != null) {
    const list = Array.isArray(a.coop) ? a.coop : (typeof a.coop === 'object' ? [a.coop] : null);
    if (!list) {
      drop(`coop ${show(a.coop)} 뺌(객체 또는 배열이 아님)`);
      delete a.coop;
    } else {
      const one = !Array.isArray(a.coop);
      const kept = [];
      const trimCap = (raw, label, field) => {
        const t = raw.trim();
        const chars = Array.from(t);
        if (chars.length > COOP_TEXT_MAX) {
          drop(`${label}의 ${field}는 앞 ${COOP_TEXT_MAX}자만 유지했고 초과분은 잘림`);
          return chars.slice(0, COOP_TEXT_MAX).join('');
        }
        return t;
      };
      const parseTo = (v) => {
        if (typeof v === 'string') {
          const t = v.trim();
          return t ? [t] : null;
        }
        if (Array.isArray(v) && v.length > 0) {
          const out = [], seen = new Set();
          for (const x of v) {
            if (typeof x !== 'string' || !x.trim()) return null;
            const t = x.trim();
            if (!seen.has(t)) { seen.add(t); out.push(t); }
          }
          return out.length > 0 ? out : null;
        }
        return null;
      };
      for (let i = 0; i < list.length; i++) {
        const e = list[i];
        const label = one ? 'coop' : `coop[${i}]`;
        const bad = (why) => { drop(`${label} ${show(e)} 뺌(${why})`); };
        if (kept.length >= COOP_MAX) { bad(`한 답에 최대 ${COOP_MAX}개까지만 받음`); continue; }
        if (!e || typeof e !== 'object' || Array.isArray(e)) { bad('객체가 아님'); continue; }
        const op = typeof e.op === 'string' ? e.op.trim().toLowerCase() : '';
        if (!COOP_OPS.includes(op)) { bad(`op는 ${COOP_OPS.join('·')}`); continue; }
        e.op = op;
        const allow = COOP_KEYS[op];
        for (const k of Object.keys(e)) {
          if (allow.includes(k)) continue;
          if (e[k] !== null) drop(`${label}의 알 수 없는 칸 ${show(k)} 뺌(쓸 수 있는 칸: ${allow.join('·')})`);
          delete e[k];
        }
        if (op === 'open') {
          const kind = typeof e.kind === 'string' ? e.kind.trim().toLowerCase() : '';
          if (!COOP_KINDS.includes(kind)) { bad(`kind는 ${COOP_KINDS.join('·')}`); continue; }
          e.kind = kind;
          if (typeof e.what !== 'string' || !e.what.trim()) { bad('open에는 비지 않은 what이 필요함'); continue; }
          e.what = trimCap(e.what, label, 'what');
          if (e.need === null) delete e.need;
          else if (e.need !== undefined && !posInt(e.need)) { bad('need는 1 이상의 정수'); continue; }
          if (e.where === null) delete e.where;
          else if (e.where !== undefined) {
            if (typeof e.where !== 'string' || !e.where.trim()) { bad('where는 비지 않은 문자열'); continue; }
            e.where = e.where.trim();
          }
          if (e.item === null) delete e.item;
          else if (e.item !== undefined) {
            if (typeof e.item !== 'string' || !ITEM_NAME.test(e.item)) { bad(`item은 ${NAME_WHY}`); continue; }
          }
          if (e.count === null) delete e.count;
          else if (e.count !== undefined && !posInt(e.count)) { bad('count는 1 이상의 정수'); continue; }
          if (e.to === null) delete e.to;
          else if (e.to !== undefined) {
            const to = parseTo(e.to);
            if (!to) { bad('to는 비지 않은 이름 또는 이름 배열'); continue; }
            e.to = to;
          }
        } else {
          if (typeof e.id !== 'string' || !e.id.trim()) { bad(`${op}에는 비지 않은 id가 필요함`); continue; }
          e.id = e.id.trim();
          if (op === 'propose' || op === 'notify') {
            if (typeof e.note !== 'string' || !e.note.trim()) { bad(`${op}에는 비지 않은 note가 필요함`); continue; }
            e.note = trimCap(e.note, label, 'note');
          } else if (Object.hasOwn(e, 'note')) {
            if (e.note === null) delete e.note;
            else if (typeof e.note !== 'string' || !e.note.trim()) {
              drop(`${label}의 note ${show(e.note)} 뺌(${typeof e.note === 'string' ? '비지 않은 글자' : '글자가 아님'})`);
              delete e.note;
            } else {
              e.note = trimCap(e.note, label, 'note');
            }
          }
          if (op === 'propose' || op === 'notify') {
            if (e.to === null) delete e.to;
            else if (e.to !== undefined) {
              const to = parseTo(e.to);
              if (!to) { bad('to는 비지 않은 이름 또는 이름 배열'); continue; }
              e.to = to;
            }
          }
        }
        kept.push(e);
      }
      if (kept.length > 0) a.coop = kept;
      else delete a.coop;
    }
  }
  if (a.retreat !== undefined) {
    const r = normalizeRetreat(a.retreat, { onDrop: drop });
    if (r.clear) a.retreat = {};
    else if (r.ok && r.patch) a.retreat = r.patch;
    else delete a.retreat;
  }
  if (opts?.precisionTacticReady === false) delete a.tactic;
  else if (a.tactic !== undefined) {
    const patch = normalizeTactic(a.tactic, { decision: a.decision, onDrop: drop });
    if (patch === undefined) delete a.tactic;
    else a.tactic = patch;
  }
  return null;
}

// A failed LLM call (recallLoop error "cli"): uses the LLM layer's error word directly when given, else infers from detail.
const LLM_ERRORS = new Set(['timeout', 'login', 'limit', 'server', 'refusal', 'empty', 'spawn', 'aborted']);
export const cliErr = (d, err = null) => (err && LLM_ERRORS.has(err) ? err : /timeout/.test(d) ? 'timeout' : /not logged in/.test(d) ? 'login' : /usage limit|rate[ _-]?limit|\b402\b|\b429\b|exhausted|limit reached|quota exceeded|hit your (usage )?limit/i.test(d) ? 'limit' : 'spawn');

// The 200 envelope of one decision (also when the decision failed: error parse/timeout/aborted/limit/login/spawn).
// memdbNote (기억 SQLite B10, design-v3 3.3 D7): the memory database's state changed for this member with the read switch on
// ("[기억] Claude: 기억 DB를 못 읽어 파일 기억으로 답함(뒤처짐: 3개)", "… 기억 DB 읽기 돌아옴"): memdb_note, just before
// recall_summary (the mod's reader takes top-level keys; an older one drops a key it does not know). Absent otherwise —
// off and shadow never have it (the reply's keys as before).
// shapeDropped (문구 BC L20): what shape() took out of this answer's parts (its drops joined); only with an answer
// that goes to the mod. The mod adds it to the next report's timeline my_decision.effects(answer_partial_rejected). Absent otherwise (the reply's keys as before).
// deep: the member's deep thought's gear judgments for the mod's ledger (strategy.mjs deepReply), beside an error too. Absent when null.
// hub: the world's shared Base Hub policy and farm_request sync (hub.mjs hubReply), beside an error too. Absent when null.
export function envelope({ error, member, cli, r, totalMs, body, answer, bad, loop, brief, lastTurnChars, usage, pfUsed, memdbNote, shapeDropped, deep, hub }) {
  return {
    ok: !error, member, cli, model: r.model, effort: r.effort, ms: totalMs, report_id: body.report_id, goal_rev: body.goal_rev,
    answer: error ? null : answer, raw: String(r.text || '').slice(0, 1500), error,
    detail: error ? (loop.error && loop.error !== 'cli' ? loop.detail : bad || String(r.detail || '').slice(0, 300)) : null,
    prompt_chars: brief.length + lastTurnChars, turn_chars: lastTurnChars, answer_chars: String(r.text || '').length, usage, usage_last: r.usage,
    stderr_api_override: /api key|API_KEY/i.test(r.detail || ''),
    calls: loop.calls.length, searches: loop.searches, prefetch_used: !!pfUsed,
    ...(memdbNote ? { memdb_note: memdbNote } : {}),
    ...(!error && shapeDropped ? { shape_dropped: shapeDropped } : {}),
    ...(deep ? { deep } : {}),
    ...(hub ? { hub } : {}),
    recall_summary: recallSummary(loop.rounds, !!pfUsed),   // last: the mod reads it with its by-hand Field()
  };
}

// Error envelopes: {status, out}. Before a decision (plan.mjs) and in the server (bridge.mjs).
export const errUnknownMember = (MEMBERS) => ({ status: 400, out: { ok: false, error: 'unknown member', detail: `members: ${Object.keys(MEMBERS).join(', ')}` } });
export const errBusy = () => ({ status: 409, out: { ok: false, error: 'busy' } });
export const errSpawn = (cli, m) => ({ status: 503, out: { ok: false, error: 'spawn', detail: m?.detail || `${cli} CLI not found` } });
export const errLogin = (m) => ({ status: 503, out: { ok: false, error: 'login', detail: m?.detail || m?.authNote || '' } });
export const errAuth = (cli, m) => ({ status: 503, out: { ok: false, error: 'auth', detail: m?.detail || `${cli}: authMethod=${m?.authMethod} (refusing: not the subscription)` } });
export const errNotFound = () => ({ status: 404, out: { ok: false, error: 'not found' } });
export const errBridge = (e) => ({ status: 500, out: { ok: false, error: 'bridge', detail: String(e.message || e).slice(0, 300) } });
