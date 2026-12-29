// worldfacts.mjs — reads the mod's body.world_facts v5 side value (Core/AIReportWorld.BridgeJson) under sidefacts.mjs.
// Missing, mismatched version, or malformed required fields return known: false with a warning and never fall back to report text.
import { readSide, markSide } from './sidefacts.mjs';

export const WORLD_FACTS_V = 5;

const isObj = (v) => v != null && typeof v === 'object' && !Array.isArray(v);
const isIntMin = (v, min) => Number.isInteger(v) && v >= min;
const isInt32 = (v) => isIntMin(v, -0x80000000) && v <= 0x7fffffff;
const isSafeNonNegInt = (v) => Number.isSafeInteger(v) && v >= 0;
const MEMBER_ID_RE = /^[a-z0-9_-]+$/;
const FARM_EXPAND_STATUSES = new Set(['none', 'digging', 'waiting', 'stuck']);

function parseFarmDeep(raw) {
  if (!isObj(raw) || !isSafeNonNegInt(raw.applied)) return null;
  let cooldown_left_s = 0;
  if (raw.cooldown_left_s !== undefined) {
    if (!isIntMin(raw.cooldown_left_s, 0)) return null;
    cooldown_left_s = raw.cooldown_left_s;
  }
  let expand_status = 'none';
  if (raw.expand_status !== undefined) {
    if (typeof raw.expand_status !== 'string' || !FARM_EXPAND_STATUSES.has(raw.expand_status)) return null;
    expand_status = raw.expand_status;
  }
  let expand_why = '';
  if (raw.expand_why !== undefined) {
    if (typeof raw.expand_why !== 'string') return null;
    expand_why = raw.expand_why;
  }
  let plan_why = '';
  if (raw.plan_why !== undefined) {
    if (typeof raw.plan_why !== 'string') return null;
    plan_why = raw.plan_why;
  }
  let plan_at = 0;
  if (raw.plan_at !== undefined) {
    if (!isSafeNonNegInt(raw.plan_at)) return null;
    plan_at = raw.plan_at;
  }
  return { applied: raw.applied, cooldown_left_s, expand_status, expand_why, plan_why, plan_at };
}

export function parseWorldHub(raw) {
  if (!isObj(raw) || !isSafeNonNegInt(raw.applied_rev) || typeof raw.stock_ready !== 'boolean') return null;
  if (!Array.isArray(raw.released) || !isObj(raw.shared_stock) || !Array.isArray(raw.gear_needed)) return null;
  const released = [];
  for (const s of raw.released) {
    if (typeof s !== 'string' || !s.trim()) return null;
    released.push(s);
  }
  const sharedStock = {};
  for (const [k, v] of Object.entries(raw.shared_stock)) {
    if (!k || !k.trim() || k === '__proto__' || !isSafeNonNegInt(v)) return null;
    sharedStock[k] = v;
  }
  const gearNeeded = [];
  for (const s of raw.gear_needed) {
    if (typeof s !== 'string' || !s.trim()) return null;
    gearNeeded.push(s);
  }
  let mainStations = null;
  if (raw.main_stations !== undefined) {
    if (!Array.isArray(raw.main_stations)) return null;
    mainStations = [];
    for (const s of raw.main_stations) {
      if (typeof s !== 'string' || !s.trim()) return null;
      mainStations.push(s);
    }
  }
  return {
    appliedRev: raw.applied_rev,
    released,
    stockReady: raw.stock_ready,
    sharedStock,
    gearNeeded,
    mainStations,
  };
}

function livePaths(rows) {
  if (!Array.isArray(rows)) return null;
  const live = new Set(), ids = new Set();
  for (const row of rows) {
    if (!Array.isArray(row) || row.length !== 3 || !row.every(isInt32)
        || row[0] <= 0 || ids.has(row[0])) return null;
    ids.add(row[0]);
    live.add(row.join(','));
  }
  return live;
}

function parsePeerBaseLive(raw) {
  if (!isObj(raw) || !isIntMin(raw.active_base, 0) || !isObj(raw.peers)) return null;
  const peers = new Map();
  for (const [memberId, entry] of Object.entries(raw.peers)) {
    if (!MEMBER_ID_RE.test(memberId) || !isObj(entry)) return null;
    let noPath;
    if (entry.no_path === undefined) {
      noPath = new Set();
    } else {
      noPath = livePaths(entry.no_path);
      if (!noPath) return null;
    }
    const farmGm = [];
    if (entry.farm_gm !== undefined) {
      if (!Array.isArray(entry.farm_gm)) return null;
      for (const row of entry.farm_gm) {
        if (!Array.isArray(row) || row.length !== 4
          || !isInt32(row[0]) || !isInt32(row[1])
          || typeof row[2] !== 'string'
          || !isIntMin(row[3], 0)) return null;
        farmGm.push([row[0], row[1], row[2], row[3]]);
      }
    }
    const farmNs = [];
    if (entry.farm_ns !== undefined) {
      if (!Array.isArray(entry.farm_ns)) return null;
      for (const row of entry.farm_ns) {
        if (!Array.isArray(row) || row.length !== 3
          || !isInt32(row[0]) || !isInt32(row[1])
          || !isIntMin(row[2], 0)) return null;
        farmNs.push([row[0], row[1], row[2]]);
      }
    }
    if (noPath.size || farmGm.length || farmNs.length) {
      peers.set(memberId, { noPath, farmGm, farmNs });
    }
  }
  return { activeBase: raw.active_base, peers };
}

function parseWorldV5(raw) {
  if (!isObj(raw.smelt)) return { why: 'invalid smelt' };
  const sm = raw.smelt;
  if (typeof sm.has_alert !== 'boolean' || typeof sm.has_overlap !== 'boolean' || typeof sm.has_deferred !== 'boolean') {
    return { why: 'invalid smelt flags' };
  }
  if (!Array.isArray(sm.stations)) return { why: 'invalid smelt.stations' };
  const stations = [];
  const seenKeys = new Set();
  const totals = new Map();
  const addTot = (item, outN, pendN) => {
    if (!item || (outN <= 0 && pendN <= 0)) return;
    const t = totals.get(item) || { out: 0, pending: 0 };
    t.out += outN;
    t.pending += pendN;
    totals.set(item, t);
  };
  let unknownCount = 0;
  for (const s of sm.stations) {
    if (!isObj(s) || typeof s.key !== 'string' || !s.key) {
      return { why: 'invalid smelt.stations entry' };
    }
    if (seenKeys.has(s.key)) {
      return { why: 'duplicate smelt.stations key' };
    }
    seenKeys.add(s.key);
    if ('unknown' in s) {
      if (s.unknown !== true || Object.keys(s).length !== 2) {
        return { why: 'invalid smelt.stations entry' };
      }
      unknownCount++;
      stations.push({
        key: s.key,
        unknown: true,
        pendingItem: '',
        pending: 0,
        outItem: '',
        outNow: 0,
        leftS: -1,
        doneEst: false,
        stalled: false,
      });
      continue;
    }
    if (typeof s.pending_item !== 'string' || !isIntMin(s.pending, 0)
      || typeof s.out_item !== 'string' || !isIntMin(s.out_now, 0)
      || !isIntMin(s.left_s, -1)
      || typeof s.done_est !== 'boolean' || typeof s.stalled !== 'boolean'
      || (s.out_now > 0 && !s.out_item.trim())
      || (s.pending > 0 && !s.pending_item.trim())) {
      return { why: 'invalid smelt.stations entry' };
    }
    if (s.out_item && s.out_now > 0) addTot(s.out_item, s.out_now, 0);
    if (s.pending_item && s.pending > 0) addTot(s.pending_item, 0, s.pending);
    stations.push({
      key: s.key,
      unknown: false,
      pendingItem: s.pending_item,
      pending: s.pending,
      outItem: s.out_item,
      outNow: s.out_now,
      leftS: s.left_s,
      doneEst: s.done_est,
      stalled: s.stalled,
    });
  }
  if (!isObj(sm.usable)) return { why: 'invalid smelt.usable' };
  const usable = Object.create(null);
  const invalidUsable = new Set();
  const usableWarnings = [];
  for (const [k, pair] of Object.entries(sm.usable)) {
    if (!k || !Array.isArray(pair) || pair.length !== 2 || !isIntMin(pair[0], 0) || !isIntMin(pair[1], 0)) {
      return { why: 'invalid smelt.usable entry' };
    }
    const tot = totals.get(k) || { out: 0, pending: 0 };
    if (pair[0] > tot.out || pair[1] > tot.pending) {
      invalidUsable.add(k);
      usableWarnings.push(`smelt.usable exceeds total (${k}: [${pair[0]},${pair[1]}] > [${tot.out},${tot.pending}])`);
      continue;
    }
    usable[k] = [pair[0], pair[1]];
  }
  for (const [k] of totals) {
    if (!Object.prototype.hasOwnProperty.call(sm.usable, k)) {
      invalidUsable.add(k);
      usableWarnings.push(`smelt.usable missing item (${k})`);
    }
  }
  if (!isObj(raw.cook) || typeof raw.cook.has_output !== 'boolean') return { why: 'invalid cook' };
  const cookHasBag = Object.prototype.hasOwnProperty.call(raw.cook, 'bag') && raw.cook.bag !== undefined;
  const cookHasChest = Object.prototype.hasOwnProperty.call(raw.cook, 'chest') && raw.cook.chest !== undefined;
  const cookHasBase = Object.prototype.hasOwnProperty.call(raw.cook, 'chest_base') && raw.cook.chest_base !== undefined;
  const cookFieldCount = (cookHasBag ? 1 : 0) + (cookHasChest ? 1 : 0) + (cookHasBase ? 1 : 0);
  if (cookFieldCount !== 0 && cookFieldCount !== 3) return { why: 'invalid cook' };
  let cookIngredientsKnown = false;
  let cookBag = [];
  let cookChest = [];
  let cookChestBase = '';
  if (cookFieldCount === 3) {
    const parseCookItems = (arr) => {
      if (!Array.isArray(arr)) return null;
      const out = [];
      const seen = new Set();
      for (const pair of arr) {
        if (!Array.isArray(pair) || pair.length !== 2
          || typeof pair[0] !== 'string' || !pair[0].trim()
          || !isIntMin(pair[1], 1)
          || seen.has(pair[0])) return null;
        seen.add(pair[0]);
        out.push([pair[0], pair[1]]);
      }
      return out;
    };
    const bagParsed = parseCookItems(raw.cook.bag);
    const chestParsed = parseCookItems(raw.cook.chest);
    if (!bagParsed || !chestParsed || typeof raw.cook.chest_base !== 'string') {
      return { why: 'invalid cook' };
    }
    if (chestParsed.length > 0 && !raw.cook.chest_base.trim()) {
      return { why: 'invalid cook' };
    }
    cookIngredientsKnown = true;
    cookBag = bagParsed;
    cookChest = chestParsed;
    cookChestBase = raw.cook.chest_base;
  }
  if (!isObj(raw.food) || !isIntMin(raw.food.hunger, -1)) return { why: 'invalid food' };
  if (!isObj(raw.farm) || typeof raw.farm.has_work !== 'boolean') return { why: 'invalid farm' };
  if (!isObj(raw.experience) || !Array.isArray(raw.experience.recent)) return { why: 'invalid experience.recent' };
  const recent = [];
  for (const e of raw.experience.recent) {
    if (!isObj(e) || !isIntMin(e.i, 0)
      || typeof e.kind !== 'string' || !e.kind
      || typeof e.item !== 'string' || !e.item
      || !isIntMin(e.count, 0)
      || !isIntMin(e.ago_s, -1)
      || typeof e.done !== 'boolean') {
      return { why: 'invalid experience.recent entry' };
    }
    recent.push({
      i: e.i,
      kind: e.kind,
      item: e.item,
      count: e.count,
      agoS: e.ago_s,
      done: e.done,
    });
  }
  const warning = usableWarnings.length > 0
    ? `body.world_facts ${usableWarnings.join('; ')}: 제련 사용 가능량을 확정할 수 없음`
    : '';
  return {
    value: {
      warning,
      smelt: { hasAlert: sm.has_alert, hasOverlap: sm.has_overlap, hasDeferred: sm.has_deferred, stations, usable, invalidUsable, unknownCount },
      cook: {
        hasOutput: raw.cook.has_output,
        ingredientsKnown: cookIngredientsKnown,
        bag: cookBag,
        chest: cookChest,
        chestBase: cookChestBase,
      },
      food: { hunger: raw.food.hunger },
      farm: {
        hasWork: raw.farm.has_work,
        ...(raw.farm.deep === undefined ? {} : { deep: parseFarmDeep(raw.farm.deep) }),
      },
      hub: raw.hub === undefined ? null : parseWorldHub(raw.hub),
      experience: { recent },
      ...(raw.no_path_live === undefined ? {} : { noPathLive: livePaths(raw.no_path_live) }),
      ...(raw.peer_base_live === undefined ? {} : { peerBaseLive: parsePeerBaseLive(raw.peer_base_live) }),
    },
  };
}

export function readWorldFacts(raw) {
  const r = readSide({ world_facts: raw }, 'world_facts', {
    v: WORLD_FACTS_V,
    parse: parseWorldV5,
    unknown: '제련·요리·음식·밭·경험 값을 알 수 없음',
  });
  if (!r.known) {
    return markSide('world_facts', {
      known: false,
      warning: r.warning,
      smelt: { hasAlert: false, hasOverlap: false, hasDeferred: false, stations: [], usable: Object.create(null), invalidUsable: new Set(), unknownCount: 0 },
      cook: { hasOutput: false, ingredientsKnown: false, bag: [], chest: [], chestBase: '' },
      food: { hunger: -1 },
      farm: { hasWork: false },
      hub: null,
      experience: { recent: [] },
    }, { provided: raw != null });
  }
  return markSide('world_facts', { known: true, ...r.value }, { provided: raw != null });
}

export function smeltOf(wf, nm) {
  const unknownCount = wf?.known ? (wf.smelt.unknownCount ?? wf.smelt.stations.filter((s) => s.unknown).length) : 0;
  const res = {
    known: Boolean(wf?.known),
    pending: 0,
    out: 0,
    outNow: 0,
    usableNow: 0,
    usablePending: 0,
    usableKnown: false,
    secs: null,
    doneEst: false,
    stalled: false,
    unknownCount,
  };
  if (!wf?.known || !nm) return res;
  for (const s of wf.smelt.stations) {
    if (s.unknown) continue;
    if (s.outItem === nm && s.outNow > 0) res.out += s.outNow;
    if (s.pendingItem !== nm || s.pending <= 0) continue;
    res.pending += s.pending;
    if (s.stalled || s.leftS < 0) res.stalled = true;
    else if (s.doneEst) res.doneEst = true;
    else res.secs = Math.max(res.secs ?? 0, s.leftS);
  }
  res.outNow = res.out;
  if (wf.smelt.invalidUsable && wf.smelt.invalidUsable.has(nm)) {
    res.usableKnown = false;
    return res;
  }
  const usableMap = wf.smelt.usable;
  if (usableMap && Object.prototype.hasOwnProperty.call(usableMap, nm)) {
    const pair = usableMap[nm];
    res.usableNow = pair[0];
    res.usablePending = pair[1];
    res.usableKnown = true;
  } else if (res.outNow === 0 && res.pending === 0) {
    res.usableKnown = true;
  }
  return res;
}
