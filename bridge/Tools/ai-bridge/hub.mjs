// hub.mjs — per-world multi-turn Base Hub coordinator: model resolution/validation,
// 3-tier cadence scheduler (initial/50m periodic, 12m inbox batch, 45s verified host debounce),
// 4-member world snapshot + delta assembly, unbounded game knowledge batch tool loop, and /v1/plan hubReply.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { EFFORTS, WAYS, cliName, modelWarning, upperStrategyEntry, upperStrategyEntryProblem } from './llm/table.mjs';
import { STOP_AFTER, createRepeatGuard, usageSum } from './recall-loop.mjs';
import { oneObject } from './judge.mjs';
import { buildOpenWorldView } from './farm-cook.mjs';
import { runFarmToolCall } from './farm-judge.mjs';
import { createItemNames } from './item-names.mjs';
import { readState as readLastingState, DEFAULT_DIRECTION } from './lasting.mjs';
import { ensureDurableStateAt } from './strategy-store.mjs';
import { DIRS, angleOf, dirOfAngle, isAngle } from './explore-dir.mjs';
import { asOfSec } from './select.mjs';
import { isInBaseBounds } from './stock.mjs';
import { clockAbs } from './memrender.mjs';
import { cliErr } from './protocol.mjs';
import {
  HOST_SPEECH_SKEW_SEC,
  HUB_SESSION_FILE,
  createHubStore,
  makeHostToken,
  shortHostHash,
} from './hub-store.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const WORLD_RE = /^[0-9a-f]{32}$/;
const DEFAULT_MEMBERS = ['claude', 'gpt', 'gemini', 'grok'];
const DEFAULT_MEMBER_NAMES = { claude: 'Claude', gpt: 'ChatGPT', gemini: 'Gemini', grok: 'Grok' };
const ONE_HOUR_WAYS = ['claude-cli', 'anthropic-api', 'codex-cli'];
const OPEN_ORDER_STATES = new Set(['받음', '따름', '미룸', '막힘']);

export const MARK_OFF = 'hub.off';
export const DEFAULT_HUB_TIMEOUT_SEC = 240;
export const MIN_HUB_TIMEOUT_SEC = 30;
export const MAX_HUB_TIMEOUT_SEC = 600;
export const DEFAULT_WRAP_RESERVE_MS = 35_000;
export const HUB_PERIODIC_MS = 50 * 60_000;
export const HUB_INBOX_COOLDOWN_MS = 12 * 60_000;
export const HUB_URGENT_DEBOUNCE_MS = 45_000;

const ONE_HOUR_TTL_MS = 58 * 60_000;
const THIRTY_MIN_TTL_MS = 28 * 60_000;
const COMPACT_TOKEN_LIMIT = 180_000;
const MIN_TURN_TIMEOUT_MS = 5_000;

const isCliWay = (w) => w === 'claude-cli' || w === 'codex-cli';
const isApiWay = (w) => w === 'anthropic-api' || w === 'openai-api' || w === 'gemini-api';
const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
const cut = (s, n) => {
  const t = String(s || '').replace(/\s+/g, ' ').trim();
  return t.length > n ? `${t.slice(0, n - 1)}…` : t;
};

let cachedHubBrief = null;
export function loadHubBrief() {
  if (cachedHubBrief === null) {
    const f = path.join(HERE, 'hub-brief.md');
    cachedHubBrief = fs.existsSync(f) ? fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').trim() : '';
  }
  return cachedHubBrief;
}

function readJsonSafe(file) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  } catch {
    return null;
  }
}

export function resolveHubEntry(cfg = {}, table = null, { logsDir = null, strategyOnFn = null } = {}) {
  const stratOffFile = Boolean(logsDir && fs.existsSync(path.join(logsDir, 'upper-strategy.off')));
  const stratOnFile = Boolean(logsDir && fs.existsSync(path.join(logsDir, 'upper-strategy.on')));
  const hubOffFile = Boolean(logsDir && fs.existsSync(path.join(logsDir, MARK_OFF)));

  const effStrategyOn = typeof strategyOnFn === 'function'
    ? strategyOnFn
    : (m) => {
      if (stratOffFile) return false;
      const u = cfg?.upperStrategy;
      if (!stratOnFile && (u === false || (isObj(u) && u.on === false))) return false;
      const list = Array.isArray(u?.members) ? u.members : DEFAULT_MEMBERS;
      return list.includes(m);
    };

  const active = DEFAULT_MEMBERS.filter((m) => effStrategyOn(m));
  const hubCfg = isObj(cfg?.hub) ? cfg.hub : {};
  const explicitHubOn = isObj(cfg?.hub) && cfg.hub.on === true;

  let on = true;
  if (hubOffFile) {
    on = false;
  } else if (cfg?.hub === false || (isObj(cfg?.hub) && cfg.hub.on === false)) {
    on = false;
  } else if (
    !explicitHubOn
    && (
      stratOffFile
      || (!stratOnFile && (cfg?.upperStrategy === false || (isObj(cfg?.upperStrategy) && cfg.upperStrategy.on === false)))
      || active.length === 0
    )
  ) {
    on = false;
  }

  let baseMember = 'claude';
  if (active.includes('claude')) {
    baseMember = 'claude';
  } else if (active.length > 0) {
    let picked = '';
    for (const prefWay of ONE_HOUR_WAYS) {
      const hit = active.find((m) => upperStrategyEntry(m, cfg, table).way === prefWay);
      if (hit) { picked = hit; break; }
    }
    baseMember = picked || active[0];
  }

  const base = upperStrategyEntry(baseMember, cfg, table);
  const hubWay = str(hubCfg.way);
  const way = hubWay || base.way;
  let model = str(hubCfg.model);
  if (!model) {
    if (hubWay) {
      const baseUpper = isObj(cfg?.upperStrategy) ? cfg.upperStrategy : {};
      const { model: _m, byMember: _bm, ...restUpper } = baseUpper;
      model = upperStrategyEntry(baseMember, { ...cfg, upperStrategy: { ...restUpper, way } }, table).model;
    } else {
      model = base.model;
    }
  }
  let effort = str(hubCfg.effort) || base.effort || 'medium';
  if (!(EFFORTS[way] || []).includes(effort)) effort = 'medium';

  const rawTimeout = Number(hubCfg.timeoutSec);
  const timeoutSec = rawTimeout > 0
    ? Math.min(MAX_HUB_TIMEOUT_SEC, Math.max(MIN_HUB_TIMEOUT_SEC, rawTimeout))
    : DEFAULT_HUB_TIMEOUT_SEC;

  return {
    on,
    baseMember,
    way,
    model,
    effort,
    timeoutSec,
    periodicMs: HUB_PERIODIC_MS,
  };
}

export function checkHubConfig(cfg, table = null, opts = {}) {
  const hc = cfg?.hub;
  if (hc === undefined || hc === null || hc === false) return;
  if (!isObj(hc)) throw new Error('설정 hub: 객체가 아님');
  const allowedKeys = ['on', 'way', 'model', 'effort', 'timeoutSec'];
  const extra = Object.keys(hc).filter((k) => !allowedKeys.includes(k));
  if (extra.length) throw new Error(`설정 hub: 모르는 칸 ${extra.join(', ')} (${allowedKeys.join(', ')})`);
  if (hc.on !== undefined && typeof hc.on !== 'boolean') {
    throw new Error(`설정 hub.on: 불리언이어야 함 (${JSON.stringify(hc.on)})`);
  }
  if (hc.timeoutSec !== undefined && (!Number.isInteger(hc.timeoutSec) || hc.timeoutSec < MIN_HUB_TIMEOUT_SEC)) {
    throw new Error(`설정 hub.timeoutSec: ${MIN_HUB_TIMEOUT_SEC} 이상의 정수여야 함 (${JSON.stringify(hc.timeoutSec)})`);
  }
  if (hc.way !== undefined && !WAYS.includes(hc.way)) {
    throw new Error(`설정 hub.way: 모르는 방식 ${JSON.stringify(hc.way)} (${WAYS.join(', ')})`);
  }

  const entry = resolveHubEntry(cfg, table, opts);
  if (hc.on === false && hc.way === undefined && hc.model === undefined && hc.effort === undefined) return;

  const checkModel = hc.model !== undefined ? (typeof hc.model === 'string' ? hc.model.trim() : hc.model) : entry.model;
  const checkEntry = { way: entry.way, model: checkModel, effort: entry.effort };
  const prob = upperStrategyEntryProblem(checkEntry);
  if (prob) throw new Error(`설정 hub.${prob}`);
  const warn = modelWarning(checkEntry);
  if (warn) throw new Error(`설정 hub.model: ${warn}`);
  if (hc.effort !== undefined && (typeof hc.effort !== 'string' || !(EFFORTS[entry.way] || []).includes(hc.effort.trim()))) {
    throw new Error(`설정 hub.effort: ${entry.way}에 없는 강도 ${JSON.stringify(hc.effort)}`);
  }
}

function extractHubToolCalls(obj) {
  if (!isObj(obj)) return null;
  if ('skip' in obj || 'keep_skip' in obj) return null;

  const normOne = (q, defaultTool = 'game') => {
    if (!isObj(q)) return null;
    const tool = str(q.tool || q.name || defaultTool).toLowerCase() || 'game';
    const op = str(q.op).toLowerCase();
    const target = str(q.target ?? q.query ?? q.name ?? q.item);
    return { tool, op, target };
  };

  if (Array.isArray(obj.queries) && obj.queries.length > 0) {
    const defaultTool = str(obj.tool || 'game').toLowerCase() || 'game';
    const list = obj.queries.map((q) => normOne(q, defaultTool)).filter(Boolean);
    return list.length ? list : null;
  }
  if (Array.isArray(obj.calls) && obj.calls.length > 0) {
    const defaultTool = str(obj.tool || 'game').toLowerCase() || 'game';
    const list = obj.calls.map((q) => normOne(q, defaultTool)).filter(Boolean);
    return list.length ? list : null;
  }
  if (Array.isArray(obj.tool_calls) && obj.tool_calls.length > 0) {
    const list = obj.tool_calls.map((q) => normOne(q, 'game')).filter(Boolean);
    return list.length ? list : null;
  }
  if (typeof obj.tool === 'string' && str(obj.tool)) {
    const single = normOne(obj, str(obj.tool));
    return single ? [single] : null;
  }
  return null;
}

function canonicalHubToolKey(c) {
  if (!isObj(c)) return c;
  return {
    tool: str(c.tool || 'game').toLowerCase(),
    op: str(c.op).toLowerCase(),
    target: str(c.target).toLowerCase(),
  };
}

function resolveHubItemId(rawName, itemNames, game) {
  const s = str(rawName);
  if (!s) return { ok: false, reason: '빈 품목명' };
  if (itemNames?.enabled) {
    const r = itemNames.resolveOne(s);
    if (r?.ok && r.id) {
      const bareId = r.id.replace(/#v\d+$/, '');
      if (!game?.byName || game.byName.has(bareId)) return { ok: true, id: bareId };
    }
  }
  if (game?.byName?.has?.(s)) return { ok: true, id: s };
  if (game?.nodes) {
    const low = s.toLowerCase();
    for (const [k, n] of Object.entries(game.nodes)) {
      if (k.startsWith('o:') && n?.name && n.name.toLowerCase() === low) return { ok: true, id: n.name };
    }
  }
  if (!itemNames?.enabled && !game && /^[A-Za-z][A-Za-z0-9_]*$/.test(s)) {
    return { ok: true, id: s };
  }
  return { ok: false, reason: `알 수 없는 품목명 '${s}'` };
}

export function parseHubFinalAnswer(obj, { itemNames = null, game = null, allowDropInvalidItems = false } = {}) {
  if (!isObj(obj)) return { ok: false, fatal: true, errors: ['최종 답이 JSON 객체가 아님'] };
  const hasSkipArr = Array.isArray(obj.skip);
  const rawKeepSkip = obj.keep_skip === true;
  if (!hasSkipArr && !rawKeepSkip) {
    if ('skip' in obj && obj.skip != null) {
      return { ok: false, fatal: true, errors: ['skip이 배열이 아님'] };
    }
    return { ok: false, fatal: true, errors: ['skip 배열 또는 "keep_skip": true 중 하나가 필요함'] };
  }

  const errors = [];
  const warnings = [];
  const hasNonEmptyExplicitSkip = hasSkipArr && obj.skip.length > 0;
  const keepSkip = rawKeepSkip && !hasNonEmptyExplicitSkip;

  const skipByItem = new Map();
  if (!keepSkip && hasSkipArr) {
    for (let i = 0; i < obj.skip.length; i++) {
      const entry = obj.skip[i];
      if (!isObj(entry)) {
        const msg = `skip[${i}]가 객체가 아님`;
        if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
        continue;
      }
      const rItem = resolveHubItemId(entry.item, itemNames, game);
      if (!rItem.ok) {
        const msg = `skip[${i}].item: ${rItem.reason}`;
        if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
        continue;
      }
      const itemKo = itemNames?.displayOf ? itemNames.displayOf(rItem.id) : (str(entry.item) || rItem.id);
      const rb = entry.resume_below;
      if (!Number.isInteger(rb) || rb < 1) {
        const msg = `skip[${i}].resume_below(${itemKo}): 1 이상의 정수여야 함 (${JSON.stringify(rb)})`;
        if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
        continue;
      }
      const why = str(entry.why).slice(0, 160);
      if (skipByItem.has(rItem.id)) skipByItem.delete(rItem.id);
      skipByItem.set(rItem.id, {
        item: rItem.id,
        resume_below: rb,
        ...(why ? { why } : {}),
      });
    }
    if (hasNonEmptyExplicitSkip && skipByItem.size === 0 && allowDropInvalidItems) {
      return { ok: false, fatal: true, errors: warnings.length ? warnings : ['유효한 skip 항목이 0개임'] };
    }
  }

  const hasReviewAt = obj.review_at !== undefined && obj.review_at !== null;
  const reviewByItem = new Map();
  if (hasReviewAt) {
    if (!Array.isArray(obj.review_at)) {
      const msg = 'review_at이 배열이 아님';
      if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
    } else {
      for (let i = 0; i < obj.review_at.length; i++) {
        const entry = obj.review_at[i];
        if (!isObj(entry)) {
          const msg = `review_at[${i}]가 객체가 아님`;
          if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
          continue;
        }
        const rItem = resolveHubItemId(entry.item, itemNames, game);
        if (!rItem.ok) {
          const msg = `review_at[${i}].item: ${rItem.reason}`;
          if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
          continue;
        }
        const itemKo = itemNames?.displayOf ? itemNames.displayOf(rItem.id) : (str(entry.item) || rItem.id);
        const at = entry.at;
        if (!Number.isInteger(at) || at < 1) {
          const msg = `review_at[${i}].at(${itemKo}): 1 이상의 정수여야 함 (${JSON.stringify(at)})`;
          if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
          continue;
        }
        if (reviewByItem.has(rItem.id)) reviewByItem.delete(rItem.id);
        reviewByItem.set(rItem.id, { item: rItem.id, at });
      }
    }
  }

  let farmRequestWhy = '';
  if (obj.farm_request !== undefined && obj.farm_request !== null) {
    if (!isObj(obj.farm_request)) {
      const msg = 'farm_request가 객체가 아님';
      if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
    } else if (obj.farm_request.why !== undefined && obj.farm_request.why !== null && typeof obj.farm_request.why !== 'string') {
      const msg = 'farm_request.why가 문자열이 아님';
      if (allowDropInvalidItems) warnings.push(msg); else errors.push(msg);
    } else {
      farmRequestWhy = str(obj.farm_request.why).slice(0, 300);
    }
  }

  const summary = typeof obj.summary === 'string' ? str(obj.summary).slice(0, 240) : '';

  if (errors.length > 0) {
    return { ok: false, fatal: false, errors };
  }

  return {
    ok: true,
    warnings,
    keepSkip,
    skip: [...skipByItem.values()],
    hasReviewAt: hasReviewAt && Array.isArray(obj.review_at),
    reviewAt: [...reviewByItem.values()],
    farmRequestWhy,
    summary,
  };
}

function readMainBaseCoord(root, world, latestObsList) {
  if (root && WORLD_RE.test(String(world || ''))) {
    const basesDoc = readJsonSafe(path.join(root, world, 'bases.json'));
    if (isObj(basesDoc) && basesDoc.version === 1) {
      if (isObj(basesDoc.main) && Number.isInteger(basesDoc.main.x) && Number.isInteger(basesDoc.main.y)) {
        return { x: basesDoc.main.x, y: basesDoc.main.y };
      }
      return { x: 0, y: 0 };
    }
  }
  for (const obs of latestObsList) {
    const bounds = obs?.side?.stock?.baseBounds;
    if (Array.isArray(bounds)) {
      const mb = bounds.find((b) => b?.id === 'base' && Number.isInteger(b.x) && Number.isInteger(b.y));
      if (mb) return { x: mb.x, y: mb.y };
    }
  }
  return { x: 0, y: 0 };
}

function readMainBasePrefs(root, world, mainCoord, tr) {
  if (!root || !WORLD_RE.test(String(world || ''))) return [];
  const doc = readJsonSafe(path.join(root, world, 'base-plan.json'));
  if (!isObj(doc) || doc.v !== 1 || !Array.isArray(doc.prefs) || !doc.prefs.length) return [];
  if (isObj(doc.pref_base) && Number.isInteger(doc.pref_base.x) && Number.isInteger(doc.pref_base.y)) {
    if (doc.pref_base.x !== mainCoord.x || doc.pref_base.y !== mainCoord.y) return [];
  }
  const out = [];
  for (const p of doc.prefs) {
    const text = isObj(p) ? str(p.text) : str(p);
    if (text) out.push(tr(text));
  }
  return out;
}

function readMemberGearSetsSummary(root, world, member, disp) {
  if (!root || !WORLD_RE.test(String(world || ''))) return [];
  const doc = readJsonSafe(path.join(root, world, member, 'gear-sets.json'));
  if (!isObj(doc) || doc.version !== 1 || !Array.isArray(doc.sets) || !doc.sets.length) return [];
  const lines = [];
  for (const s of doc.sets) {
    if (!isObj(s) || !str(s.name)) continue;
    const parts = isObj(s.parts) ? Object.values(s.parts).map((x) => str(x)).filter((x) => x && x !== '비움').map(disp) : [];
    const weapon = str(s.weapon) ? disp(str(s.weapon)) : '';
    const items = [...parts, ...(weapon ? [weapon] : [])];
    lines.push(`${str(s.name)}${s.default ? '(기본)' : ''}: ${items.length ? items.join('·') : '비어 있음'}`);
  }
  return lines;
}

function collectLiveStationsAndSeeds(latestObsList, sharedStock, worldHub = null) {
  const stationSet = new Set();
  if (Array.isArray(worldHub?.mainStations)) {
    for (const id of worldHub.mainStations) {
      if (typeof id === 'string' && str(id)) stationSet.add(str(id));
    }
  } else {
    for (const obs of latestObsList) {
      const st = obs?.side?.stock;
      if (st?.has && Array.isArray(st.stations)) {
        const mainBound = Array.isArray(st.baseBounds) ? st.baseBounds.find((b) => b?.id === 'base') : null;
        if (!mainBound) continue;
        const mainOnly = { has: true, baseBounds: [mainBound] };
        for (const s of st.stations) {
          if (!s?.id || !s.key) continue;
          if (isInBaseBounds(mainOnly, s.x, s.y)) {
            stationSet.add(s.id);
          }
        }
      }
    }
  }

  const seedSet = new Set();
  if (isObj(sharedStock)) {
    for (const [itemId, cnt] of Object.entries(sharedStock)) {
      if (cnt > 0 && /Seed$/.test(itemId)) seedSet.add(itemId);
    }
  }
  for (const obs of latestObsList) {
    const f = obs?.report?.state?.world?.farm;
    for (const field of [f?.seeds, f?.seeds_in_chests, f?.plan]) {
      if (typeof field !== 'string') continue;
      for (const m of field.matchAll(/\b([A-Za-z][A-Za-z0-9_]*Seed)\b/g)) seedSet.add(m[1]);
    }
  }

  return {
    liveStations: [...stationSet].sort(),
    ownedSeeds: [...seedSet].sort(),
  };
}

function formatWaterCan(wc, tr, disp) {
  if (wc === undefined || wc === null) return '모름';
  if (typeof wc === 'boolean') return wc ? '있음' : '없음';
  const s = str(String(wc));
  if (!s) return '모름';
  if (s.toLowerCase() === 'none') return '없음';
  const m = /^([A-Za-z][A-Za-z0-9_]*)(\b.*)$/.exec(s);
  if (m && disp) {
    const ko = disp(m[1]);
    if (ko && ko !== m[1]) return `${ko}${tr(m[2])}`;
  }
  return tr(s);
}

function formatTriggerLabel(triggerWhy, takenInbox) {
  if (triggerWhy === 'initial') return '초기 점검';
  if (triggerWhy === 'urgent_host') return '호스트 지시 긴급 점검';
  if (triggerWhy === 'periodic_50m') return '50분 정기 점검';
  if (triggerWhy === 'inbox_batch') {
    const onlyStock = takenInbox.length > 0 && takenInbox.every((x) => x.member === 'stock');
    return onlyStock ? '재고 기준 도달 재점검' : '안건함 묶음 점검';
  }
  return str(triggerWhy) || '점검';
}

function diffStockCounts(curr = {}, prev = {}, disp = (x) => x) {
  const changes = [];
  const keys = [...new Set([...Object.keys(prev || {}), ...Object.keys(curr || {})])].sort();
  for (const k of keys) {
    const c = Number(curr?.[k]) || 0;
    const p = Number(prev?.[k]) || 0;
    if (c === p) continue;
    const label = disp(k);
    if (c <= 0 && p > 0) changes.push(`${label}: 0(-${p})`);
    else if (p <= 0 && c > 0) changes.push(`${label}: ${c}(+${c})`);
    else {
      const d = c - p;
      changes.push(`${label}: ${c}(${d >= 0 ? `+${d}` : d})`);
    }
  }
  return changes;
}

export function buildHubWorldSnapshot({
  root,
  world,
  state,
  worldHub = null,
  stockFallback = null,
  latestObsByMember = new Map(),
  names = DEFAULT_MEMBER_NAMES,
  itemNames = null,
  lastingEnabled = true,
} = {}) {
  const disp = (id) => (id ? (itemNames?.displayOf ? itemNames.displayOf(id) : id) : '');
  const tr = (s) => (itemNames?.enabled && typeof s === 'string' ? itemNames.translateText(s, { protectQuotes: false }) : str(s));
  const memberLabel = (m) => names?.[m] || DEFAULT_MEMBER_NAMES[m] || m;

  const latestObsList = [...latestObsByMember.values()].sort((a, b) => (b.atMs || 0) - (a.atMs || 0));
  const newestObs = latestObsList[0] || null;
  const mainCoord = readMainBaseCoord(root, world, latestObsList);
  const prefs = readMainBasePrefs(root, world, mainCoord, tr);

  let direction = DEFAULT_DIRECTION;
  const standingByMember = {};
  if (lastingEnabled && root && WORLD_RE.test(String(world || ''))) {
    const ls = readLastingState(root, world).state;
    if (isObj(ls)) {
      if (str(ls.direction?.text)) direction = tr(str(ls.direction.text));
      for (const m of DEFAULT_MEMBERS) {
        const list = Array.isArray(ls.members?.[m]?.standing)
          ? ls.members[m].standing.map((x) => tr(str(x?.text))).filter(Boolean)
          : [];
        if (list.length) standingByMember[m] = list;
      }
    }
  }

  const memberStrategies = {};
  const groupedOrders = new Map();
  const observedHostUtterances = [];

  for (const m of DEFAULT_MEMBERS) {
    const ens = (root && WORLD_RE.test(String(world || '')))
      ? ensureDurableStateAt(root, world, m)
      : { ok: false, state: null };
    const st = ens.ok ? ens.state : null;
    const brief = st?.latest_brief || null;
    const ang = angleOf(st);
    const angleText = ang && isAngle(ang.v) ? `${DIRS[dirOfAngle(ang.v)]}(${ang.v}°)` : '';
    memberStrategies[m] = {
      goal: brief?.goal ? tr(str(brief.goal)) : '',
      roadmap: Array.isArray(brief?.roadmap) ? brief.roadmap.map((r) => tr(str(r))).filter(Boolean) : [],
      exploreAngle: angleText,
    };

    const liveObs = latestObsByMember.get(m) || null;
    let rawOrders = [];
    if (liveObs) {
      if (liveObs.side?.goal?.orders instanceof Map && (liveObs.side.goal.known || liveObs.side.goal.orders.size > 0)) {
        rawOrders = [...liveObs.side.goal.orders.values()];
      } else if (!liveObs.side?.goal?.known && Array.isArray(liveObs.report?.state?.work?.host_orders)) {
        rawOrders = liveObs.report.state.work.host_orders.filter((o) => o && o.closed !== true);
      }
      for (const hc of liveObs.hostChats || []) {
        if (hc.unix > (state?.last_host_unix || 0) && str(hc.text)) {
          observedHostUtterances.push(hc);
        }
      }
    } else if (Array.isArray(st?.open_orders)) {
      rawOrders = st.open_orders;
    }

    for (const o of rawOrders) {
      if (!isObj(o)) continue;
      const oState = str(o.state);
      const oText = str(o.text);
      if (!OPEN_ORDER_STATES.has(oState) || !oText) continue;
      const oUnix = Number.isFinite(o.unix) && o.unix > 0 ? Math.floor(o.unix) : 0;
      const explicitLine = o.line !== undefined && o.line !== null && str(String(o.line)) ? str(String(o.line)) : '';
      const rawLineKey = explicitLine
        || (oUnix > 0 ? `${oUnix}:${shortHostHash(oText)}` : `text:${shortHostHash(oText)}`);
      const existing = groupedOrders.get(rawLineKey) || {
        line: rawLineKey,
        rawLine: explicitLine,
        unix: oUnix,
        text: oText,
        recipients: [],
      };
      if (!existing.rawLine && explicitLine) existing.rawLine = explicitLine;
      if (oUnix > existing.unix) existing.unix = oUnix;
      if (!existing.recipients.some((r) => r.member === m)) {
        existing.recipients.push({ member: m, label: `${memberLabel(m)}:${oState}` });
      }
      groupedOrders.set(rawLineKey, existing);
    }
  }

  const openOrders = [...groupedOrders.values()];

  const stockReady = worldHub
    ? worldHub.stockReady === true
    : Boolean(stockFallback?.stockReady);
  const rawSharedStock = worldHub
    ? (isObj(worldHub.sharedStock) ? worldHub.sharedStock : {})
    : (isObj(stockFallback?.sharedStock) ? stockFallback.sharedStock : {});
  const prevSharedStock = isObj(state?.last_snapshot?.sharedStock) ? state.last_snapshot.sharedStock : null;
  const sharedStock = {};
  if (stockReady) {
    for (const [k, v] of Object.entries(rawSharedStock)) {
      const n = Number(v) || 0;
      if (k && n > 0) sharedStock[k] = n;
    }
  } else if (prevSharedStock) {
    for (const [k, v] of Object.entries(prevSharedStock)) {
      const n = Number(v) || 0;
      if (k && n > 0) sharedStock[k] = n;
    }
  }

  const { liveStations, ownedSeeds } = collectLiveStationsAndSeeds(latestObsList, sharedStock, worldHub);
  const gearSetsByMember = {};
  for (const m of DEFAULT_MEMBERS) {
    const gs = readMemberGearSetsSummary(root, world, m, disp);
    if (gs.length) gearSetsByMember[m] = gs;
  }
  const gearNeededIds = Array.isArray(worldHub?.gearNeeded) ? [...new Set(worldHub.gearNeeded.filter(Boolean))].sort() : [];

  const repFarm = isObj(newestObs?.report?.state?.world?.farm) ? newestObs.report.state.world.farm : null;
  const farmDeep = isObj(newestObs?.side?.world?.farm?.deep) ? newestObs.side.world.farm.deep : null;
  const farmApplied = Number(farmDeep?.applied) || 0;
  const pendingFarmWhy = state?.farm_out && !(farmApplied >= state.farm_out.at) ? str(state.farm_out.why) : '';

  const farm = {
    plan: repFarm?.plan !== undefined ? tr(String(repFarm.plan)) : '',
    planWhy: str(farmDeep?.plan_why) ? tr(str(farmDeep.plan_why)) : '',
    planAt: Number.isSafeInteger(farmDeep?.plan_at) && farmDeep.plan_at > 0 ? clockAbs(farmDeep.plan_at) : '',
    plotsLine: repFarm
      ? `총 ${repFarm.plots ?? 0}칸 (성숙 ${repFarm.ripe ?? 0}, 성장 ${repFarm.growing ?? 0}, 빈칸 ${repFarm.empty ?? 0}, 물뿌리개 ${formatWaterCan(repFarm.water_can, tr, disp)})`
      : '',
    seeds: repFarm?.seeds !== undefined ? tr(String(repFarm.seeds)) : '',
    seedsInChests: repFarm?.seeds_in_chests !== undefined ? tr(String(repFarm.seeds_in_chests)) : '',
    dry: repFarm?.dry !== undefined ? Number(repFarm.dry) || 0 : 0,
    tileFails: repFarm?.tile_fails !== undefined ? tr(String(repFarm.tile_fails)) : '',
    expandStatus: str(farmDeep?.expand_status) || 'none',
    expandWhy: str(farmDeep?.expand_why) === 'dig_off'
      ? '기지 땅 파기 설정 꺼짐'
      : (str(farmDeep?.expand_why) ? tr(str(farmDeep.expand_why)) : ''),
    cooldownLeftS: Number.isInteger(farmDeep?.cooldown_left_s) && farmDeep.cooldown_left_s > 0 ? farmDeep.cooldown_left_s : 0,
    pendingRequest: pendingFarmWhy,
  };

  const policy = {
    rev: state?.rev || 0,
    skip: (state?.skip || []).map((s) => ({
      item: s.item,
      ko: disp(s.item),
      resume_below: s.resume_below,
      why: str(s.why),
      released: (state?.released || []).includes(s.item),
    })),
    released: (state?.released || []).map((id) => ({ item: id, ko: disp(id) })),
    reviewAt: (state?.review_at || []).map((r) => ({ item: r.item, ko: disp(r.item), at: r.at })),
  };

  const uniqueHostChats = [];
  const seenChatTokens = new Set();
  for (const hc of observedHostUtterances) {
    const tok = hc.token || makeHostToken(hc.unix, shortHostHash(hc.text));
    if (seenChatTokens.has(tok)) continue;
    seenChatTokens.add(tok);
    uniqueHostChats.push({ unix: hc.unix, text: hc.text, token: tok });
  }

  const snapshotForDelta = {
    prefs,
    direction,
    standingByMember,
    memberStrategies,
    openOrders: openOrders.map((o) => ({ line: o.line, text: o.text, recipients: o.recipients.map((r) => r.label) })),
    stockReady,
    sharedStock,
    liveStations,
    gearSetsByMember,
    gearNeededIds,
    farm,
    policy,
  };

  return {
    snapshotForDelta,
    liveStations,
    ownedSeeds,
    farmApplied,
    openOrders,
    uniqueHostChats,
  };
}

export function formatHubPromptTurn({
  snap,
  prevSnap = null,
  prevState = null,
  takenInbox = [],
  uniqueHostChats = [],
  triggerWhy = 'periodic_50m',
  needFreshSession = true,
  names = DEFAULT_MEMBER_NAMES,
  itemNames = null,
} = {}) {
  const disp = (id) => (id ? (itemNames?.displayOf ? itemNames.displayOf(id) : id) : '');
  const tr = (s) => (itemNames?.enabled && typeof s === 'string' ? itemNames.translateText(s, { protectQuotes: false }) : str(s));
  const memberLabel = (m) => names?.[m] || DEFAULT_MEMBER_NAMES[m] || m;

  const lines = [];

  if (needFreshSession && prevState && prevState.rev > 0) {
    lines.push('[직전 확정 중추 방침 복구]');
    lines.push(`- 방침 번호: rev ${prevState.rev}`);
    if (prevState.summary) lines.push(`- 직전 요약: ${prevState.summary}`);
    const prevSkipTxt = prevState.skip?.length
      ? prevState.skip.map((s) => `${disp(s.item)}(<${s.resume_below}${(prevState.released || []).includes(s.item) ? ', 자동 해제됨' : ''})`).join(', ')
      : '없음';
    lines.push(`- 직전 제외 목록: ${prevSkipTxt}`);
    if (prevState.review_at?.length) {
      lines.push(`- 직전 재점검 기준: ${prevState.review_at.map((r) => `${disp(r.item)} >= ${r.at}`).join(', ')}`);
    }
    lines.push('');
  }

  lines.push('[계기·안건]');
  lines.push(`- 호출 계기: ${formatTriggerLabel(triggerWhy, takenInbox)}`);
  if (takenInbox.length) {
    lines.push('- 접수된 안건:');
    for (const item of takenInbox) {
      if (item.member === 'stock') {
        lines.push(`  · [창고 재고 알림] ${tr(item.why)}`);
      } else {
        lines.push(`  · ${memberLabel(item.member)}${item.host_verified ? ' [신규 호스트 발화 확인]' : ''}: ${tr(item.why)}`);
      }
    }
  } else {
    lines.push('- 접수된 안건: 없음');
  }
  if (uniqueHostChats.length) {
    lines.push('- 최근 관측 호스트 채팅:');
    for (const hc of uniqueHostChats) lines.push(`  · "${hc.text}"`);
  }

  const renderStockSummary = (stockObj) => {
    const entries = Object.entries(stockObj || {})
      .filter(([, cnt]) => Number(cnt) > 0)
      .map(([id, cnt]) => ({ id, ko: disp(id), count: Number(cnt) }))
      .sort((a, b) => (b.count - a.count) || a.ko.localeCompare(b.ko, 'ko'));
    return entries.length ? entries.map((e) => `${e.ko} ×${e.count}`).join(', ') : '비어 있음';
  };

  const renderMembersLines = (msObj) => DEFAULT_MEMBERS.map((m) => {
    const ms = msObj?.[m] || {};
    const road = Array.isArray(ms.roadmap) && ms.roadmap.length ? ` (흐름: ${ms.roadmap.join(' → ')})` : '';
    const ang = ms.exploreAngle ? ` · 탐험 방위: ${ms.exploreAngle}` : '';
    return `- ${memberLabel(m)}: ${ms.goal || '휴식/대기'}${road}${ang}`;
  });

  const renderFarmLines = (f) => [
    `- 현재 작물 계획: ${f.plan || '없음'}${f.planWhy ? ` (이유: ${f.planWhy})` : ''}${f.planAt ? ` [갱신 ${f.planAt}]` : ''}`,
    ...(f.plotsLine ? [`- 밭 칸 현황: ${f.plotsLine}`] : []),
    `- 보유 씨앗(가방): ${f.seeds || '없음'} | 상자 씨앗: ${f.seedsInChests || '없음'}`,
    `- 물 부족(건조): ${f.dry || 0}칸 | 심기·바닥 실패: ${f.tileFails || '없음'}`,
    `- 밭 확장 상태: ${f.expandStatus || 'none'}${f.expandWhy ? ` (${f.expandWhy})` : ''}`,
    `- 밭 재판정 쿨다운: ${f.cooldownLeftS > 0 ? `${f.cooldownLeftS}초 남음` : '없음'} | 대기 중인 중추 밭 요청: ${f.pendingRequest || '없음'}`,
  ];

  const renderPolicyLines = (pol) => {
    const out = [`- 방침 판 번호: rev ${pol.rev}`];
    if (pol.skip.length) {
      out.push('- 현재 skip 규칙:');
      for (const s of pol.skip) {
        out.push(`  · ${s.ko}: 하한 ${s.resume_below}개${s.why ? ` (${s.why})` : ''}${s.released ? ' — [자동 해제됨]' : ''}`);
      }
    } else {
      out.push('- 현재 skip 규칙: 없음');
    }
    out.push(`- 모드 자동 해제 품목(자동 해제됨): ${pol.released.length ? pol.released.map((r) => r.ko).join(', ') : '없음'}`);
    out.push(`- 미제외 품목 재점검 기준(review_at): ${pol.reviewAt.length ? pol.reviewAt.map((r) => `${r.ko} ${r.at}개 이상`).join(', ') : '없음'}`);
    return out;
  };

  if (needFreshSession || !isObj(prevSnap)) {
    lines.push('');
    lines.push('[호스트 기지·밭 선호]');
    lines.push(snap.prefs.length ? snap.prefs.map((p) => `- ${p}`).join('\n') : '- 없음');

    lines.push('');
    lines.push('[팀 공동 방향·역할]');
    lines.push(`- 공동 방향: ${snap.direction}`);
    for (const m of DEFAULT_MEMBERS) {
      const roles = snap.standingByMember?.[m];
      if (Array.isArray(roles) && roles.length) {
        lines.push(`- ${memberLabel(m)}: ${roles.join(' / ')}`);
      }
    }

    lines.push('');
    lines.push('[동료 작전·탐험 방위]');
    lines.push(...renderMembersLines(snap.memberStrategies));

    lines.push('');
    lines.push('[열린 호스트 부탁]');
    if (snap.openOrders.length) {
      for (const o of snap.openOrders) {
        lines.push(`- [${o.recipients.join(', ')}] "${o.text}"`);
      }
    } else {
      lines.push('- 없음');
    }

    lines.push('');
    lines.push('[본 기지 공용 창고·제작대·장비 세팅]');
    lines.push(`- 상자 판독 상태: ${snap.stockReady ? '완료' : '미판독(본 기지 상자 미로드 — 직전 확인 재고 참고)'}`);
    if (snap.stockReady) {
      lines.push(`- 공용 창고 품목별 재고: ${renderStockSummary(snap.sharedStock)}`);
    } else if (Object.keys(snap.sharedStock || {}).length > 0) {
      lines.push(`- 공용 창고 품목별 재고(직전 확인): ${renderStockSummary(snap.sharedStock)}`);
    } else {
      lines.push('- 공용 창고 품목별 재고: 미판독(확인된 재고 없음)');
    }
    lines.push(`- 본 기지 설치 제작대: ${snap.liveStations.length ? [...new Set(snap.liveStations.map(disp))].join(', ') : '없음'}`);
    const gsEntries = Object.entries(snap.gearSetsByMember || {});
    if (gsEntries.length) {
      lines.push('- 동료 목표 장비 세팅:');
      for (const [m, gLines] of gsEntries) {
        lines.push(`  · ${memberLabel(m)}: ${gLines.join(' / ')}`);
      }
    } else {
      lines.push('- 동료 목표 장비 세팅: 등록된 세팅 없음');
    }
    lines.push(`- 세팅 미보유 대기 장비: ${snap.gearNeededIds.length ? [...new Set(snap.gearNeededIds.map(disp))].join(', ') : '없음'}`);

    lines.push('');
    lines.push('[공용 밭 현황]');
    lines.push(...renderFarmLines(snap.farm));

    lines.push('');
    lines.push('[현재 중추 수집 방침]');
    lines.push(...renderPolicyLines(snap.policy));

    return lines.join('\n');
  }

  // Incremental delta for active multi-turn session
  const deltas = [];
  if (JSON.stringify(snap.prefs) !== JSON.stringify(prevSnap.prefs)) {
    deltas.push(`[호스트 기지·밭 선호 변경]\n${snap.prefs.length ? snap.prefs.map((p) => `- ${p}`).join('\n') : '- 없음'}`);
  }
  if (snap.direction !== prevSnap.direction || JSON.stringify(snap.standingByMember) !== JSON.stringify(prevSnap.standingByMember)) {
    const roleLines = DEFAULT_MEMBERS
      .filter((m) => snap.standingByMember?.[m]?.length)
      .map((m) => `- ${memberLabel(m)}: ${snap.standingByMember[m].join(' / ')}`);
    deltas.push(`[팀 공동 방향·역할 변경]\n- 공동 방향: ${snap.direction}${roleLines.length ? `\n${roleLines.join('\n')}` : ''}`);
  }
  if (JSON.stringify(snap.memberStrategies) !== JSON.stringify(prevSnap.memberStrategies)) {
    deltas.push(`[동료 작전·탐험 방위 변경]\n${renderMembersLines(snap.memberStrategies).join('\n')}`);
  }
  if (JSON.stringify(snap.openOrders) !== JSON.stringify(prevSnap.openOrders)) {
    const ordTxt = snap.openOrders.length
      ? snap.openOrders.map((o) => `- [${o.recipients.join(', ')}] "${o.text}"`).join('\n')
      : '- 없음';
    deltas.push(`[열린 호스트 부탁 변경]\n${ordTxt}`);
  }

  const stockDiff = snap.stockReady ? diffStockCounts(snap.sharedStock, prevSnap.sharedStock, disp) : [];
  const stockStatusNotice = !snap.stockReady || snap.stockReady !== prevSnap.stockReady;
  const stockMetaChanged = stockStatusNotice
    || JSON.stringify(snap.liveStations) !== JSON.stringify(prevSnap.liveStations)
    || JSON.stringify(snap.gearSetsByMember) !== JSON.stringify(prevSnap.gearSetsByMember)
    || JSON.stringify(snap.gearNeededIds) !== JSON.stringify(prevSnap.gearNeededIds);
  if (stockDiff.length || stockMetaChanged) {
    const sLines = ['[본 기지 공용 창고·제작대·장비 세팅 변경]'];
    if (stockStatusNotice) {
      sLines.push(`- 상자 판독 상태: ${snap.stockReady ? '완료' : '미판독(본 기지 상자 미로드 — 직전 확인 재고 참고)'}`);
    }
    if (stockDiff.length) {
      sLines.push(`- 창고 재고 변경분: ${stockDiff.join(', ')}`);
    }
    if (JSON.stringify(snap.liveStations) !== JSON.stringify(prevSnap.liveStations)) {
      sLines.push(`- 본 기지 설치 제작대: ${snap.liveStations.length ? [...new Set(snap.liveStations.map(disp))].join(', ') : '없음'}`);
    }
    if (JSON.stringify(snap.gearSetsByMember) !== JSON.stringify(prevSnap.gearSetsByMember)) {
      const gsEntries = Object.entries(snap.gearSetsByMember || {});
      sLines.push(`- 동료 목표 장비 세팅: ${gsEntries.length ? gsEntries.map(([m, gl]) => `${memberLabel(m)}(${gl.join(' / ')})`).join(', ') : '없음'}`);
    }
    if (JSON.stringify(snap.gearNeededIds) !== JSON.stringify(prevSnap.gearNeededIds)) {
      sLines.push(`- 세팅 미보유 대기 장비: ${snap.gearNeededIds.length ? [...new Set(snap.gearNeededIds.map(disp))].join(', ') : '없음'}`);
    }
    deltas.push(sLines.join('\n'));
  }

  if (JSON.stringify(snap.farm) !== JSON.stringify(prevSnap.farm)) {
    deltas.push(`[공용 밭 현황 변경]\n${renderFarmLines(snap.farm).join('\n')}`);
  }
  if (JSON.stringify(snap.policy) !== JSON.stringify(prevSnap.policy)) {
    deltas.push(`[현재 중추 수집 방침 변경]\n${renderPolicyLines(snap.policy).join('\n')}`);
  }

  lines.push('');
  if (deltas.length) {
    lines.push(...deltas.join('\n\n').split('\n'));
  } else {
    lines.push('[직전 차례 대비 현황 변화]');
    lines.push('- 큰 변화 없음');
  }

  return lines.join('\n');
}

export function createHub({
  root,
  logsDir = null,
  home = null,
  cfg = {},
  table = null,
  names = DEFAULT_MEMBER_NAMES,
  game = null,
  itemNames = createItemNames(game),
  llmCall,
  wayReady = null,
  wayRecheck = null,
  strategyOnFn = null,
  lastingOn = null,
  now = () => Date.now(),
  urgentDebounceMs = HUB_URGENT_DEBOUNCE_MS,
  wrapReserveMs = DEFAULT_WRAP_RESERVE_MS,
} = {}) {
  const store = createHubStore({ root, now });
  const busyWorlds = new Set();
  const inFlightPromises = new Map();
  const urgentTimers = new Map(); // world -> { timer, dueAt }
  const backoffUntil = new Map(); // world -> ms
  const failStreaks = new Map();  // world -> count
  const latestMemberObs = new Map(); // `${world}:${member}` -> { atMs, member, report, side, hostChats }
  const latestWorldHub = new Map();  // world -> parsed world_facts.hub
  const latestStockFallback = new Map(); // world -> { stockReady, sharedStock }
  const lastWorldHubSeq = new Map(); // world -> monotonic request seq captured at /v1/plan start

  const disp = (id) => (id ? (itemNames?.displayOf ? itemNames.displayOf(id) : id) : '');
  const resolveEntry = () => resolveHubEntry(cfg, table, { logsDir, strategyOnFn });
  const isOn = () => resolveEntry().on;

  const isLastingOn = () => (typeof lastingOn === 'function'
    ? Boolean(lastingOn())
    : (cfg?.lasting?.on !== false && !(logsDir && fs.existsSync(path.join(logsDir, 'lasting.off')))));

  function entryStatus() {
    const entry = resolveEntry();
    if (!entry.on) return { ...entry, ready: false, error: 'off', detail: 'hub off' };
    const prob = upperStrategyEntryProblem(entry);
    if (prob) return { ...entry, ready: false, error: 'config', detail: prob };
    if (typeof wayReady === 'function') {
      const ws = wayReady(entry.way);
      if (!ws?.ready) {
        const err = str(ws?.error || ws?.reason) || 'not_ready';
        return { ...entry, ready: false, error: err, detail: ws?.detail || err };
      }
    }
    return { ...entry, ready: true, error: null, detail: '' };
  }

  function computeBackoffMs(errCode, streak) {
    if (['login', 'limit', 'auth', 'spawn', 'config'].includes(errCode)) {
      return 10 * 60_000;
    }
    const schedule = [30_000, 120_000, 300_000];
    return schedule[Math.min(schedule.length - 1, Math.max(0, streak - 1))];
  }

  function setWorldBackoff(world, errCode) {
    const streak = (failStreaks.get(world) || 0) + 1;
    failStreaks.set(world, streak);
    const waitMs = computeBackoffMs(errCode, streak);
    backoffUntil.set(world, now() + waitMs);
    return waitMs;
  }

  async function ensureEntryReady() {
    const st = entryStatus();
    if (!st.on) return false;
    if (st.ready) return true;
    if (typeof wayRecheck === 'function' && st.way && st.error !== 'config' && st.error !== 'spawn') {
      await wayRecheck(st.way);
      return entryStatus().ready;
    }
    return false;
  }

  function clearUrgentTimer(world) {
    const cur = urgentTimers.get(world);
    if (cur) {
      clearTimeout(cur.timer);
      urgentTimers.delete(world);
    }
  }

  function isWorldStockReady(world) {
    const wh = latestWorldHub.get(world);
    if (wh) return wh.stockReady === true;
    const fb = latestStockFallback.get(world);
    return Boolean(fb?.stockReady);
  }

  function getLatestObsMapForWorld(world) {
    const out = new Map();
    for (const m of DEFAULT_MEMBERS) {
      const obs = latestMemberObs.get(`${world}:${m}`);
      if (obs) out.set(m, obs);
    }
    return out;
  }

  async function executeHubRefresh(world, triggerWhy = 'periodic_50m') {
    if (!WORLD_RE.test(String(world || ''))) return { ok: false, error: 'bad_world', ms: 0 };
    if (!(await ensureEntryReady())) {
      const st = entryStatus();
      if (!st.on) return { ok: false, error: 'off', detail: 'hub off', ms: 0 };
      const errKind = st.error || 'not_ready';
      const waitMs = setWorldBackoff(world, errKind);
      return { ok: false, error: 'not_ready', reason: errKind, detail: st.detail || '', backoffMs: waitMs, ms: 0 };
    }

    const entry = resolveEntry();
    const t0 = now();
    const stRes = store.readState(world);
    if (!stRes.ok) {
      const errCode = stRes.error || 'store_read';
      const waitMs = setWorldBackoff(world, errCode);
      store.appendLog(world, { ok: false, trigger: triggerWhy, error: errCode, detail: stRes.detail || '', backoff_ms: waitMs, ms: now() - t0 });
      return { ok: false, error: errCode, detail: stRes.detail || '', ms: now() - t0 };
    }
    const sessRes = store.readSession(world);
    if (!sessRes.ok) {
      const errCode = sessRes.error || 'store_read';
      const waitMs = setWorldBackoff(world, errCode);
      store.appendLog(world, { ok: false, trigger: triggerWhy, error: errCode, detail: sessRes.detail || '', backoff_ms: waitMs, ms: now() - t0 });
      return { ok: false, error: errCode, detail: sessRes.detail || '', ms: now() - t0 };
    }

    const prevState = stRes.state;
    const prevSession = sessRes.session;
    const takenInbox = prevState.inbox.map((x) => ({ ...x }));
    const takenInboxSeqs = takenInbox.map((x) => x.seq);
    const maxTakenSeq = takenInboxSeqs.length ? Math.max(...takenInboxSeqs) : 0;

    const obsMap = getLatestObsMapForWorld(world);
    const built = buildHubWorldSnapshot({
      root,
      world,
      state: prevState,
      worldHub: latestWorldHub.get(world) || null,
      stockFallback: latestStockFallback.get(world) || null,
      latestObsByMember: obsMap,
      names,
      itemNames,
      lastingEnabled: isLastingOn(),
    });

    // Compute host speech watermark covered by this Hub snapshot (taken inbox + open host orders + observed host chats).
    const hostCandidates = [];
    for (const item of takenInbox) {
      if (item.host_unix > 0) {
        hostCandidates.push({ unix: item.host_unix, token: item.host_token || '' });
      }
    }
    for (const ord of built.openOrders) {
      if (ord.unix > 0) {
        hostCandidates.push({ unix: ord.unix, token: makeHostToken(ord.unix, shortHostHash(ord.text), ord.rawLine || '') });
      }
    }
    for (const hc of built.uniqueHostChats) {
      if (hc.unix > 0) {
        hostCandidates.push({ unix: hc.unix, token: hc.token || makeHostToken(hc.unix, shortHostHash(hc.text)) });
      }
    }

    let snapHostUnix = 0;
    for (const c of hostCandidates) {
      if (c.unix > snapHostUnix) snapHostUnix = c.unix;
    }
    const snapHostTokens = snapHostUnix > 0
      ? [...new Set(hostCandidates.filter((c) => Math.abs(c.unix - snapHostUnix) <= HOST_SPEECH_SKEW_SEC && c.token).map((c) => c.token))]
      : [];

    store.beginActiveRun(world, { maxTakenSeq, snapHostUnix, snapHostTokens });

    try {
      const system = loadHubBrief();
      const sysHash = crypto.createHash('sha256').update(system).digest('hex').slice(0, 8);
      const sysHashChanged = Boolean(prevSession?.sys_hash && prevSession.sys_hash !== sysHash)
        || Boolean(prevSession && !prevSession.sys_hash && isCliWay(entry.way));
      const ttlLimitMs = (entry.way === 'openai-api' || entry.way === 'gemini-api') ? THIRTY_MIN_TTL_MS : ONE_HOUR_TTL_MS;
      const cacheExpired = Boolean(prevSession?.last_call_ms && (t0 - prevSession.last_call_ms > ttlLimitMs));
      const overTokens = (prevSession?.last_context_tokens || 0) >= COMPACT_TOKEN_LIMIT;
      const wayChanged = Boolean((prevSession?.way && prevSession.way !== entry.way) || (prevSession?.model && prevSession.model !== entry.model));
      const missingHistory = (isCliWay(entry.way) && !prevSession?.cli_session_id)
        || (isApiWay(entry.way) && (!Array.isArray(prevSession?.turns) || !prevSession.turns.length));

      const needFreshSession = !prevSession
        || Boolean(prevSession.force_fresh_next)
        || sysHashChanged
        || overTokens
        || (cacheExpired && (prevSession.turn_count || 0) >= 1)
        || wayChanged
        || missingHistory
        || !isObj(prevState.last_snapshot);

      const buildFirstTurn = (freshFlag) => formatHubPromptTurn({
        snap: built.snapshotForDelta,
        prevSnap: freshFlag ? null : prevState.last_snapshot,
        prevState,
        takenInbox,
        uniqueHostChats: built.uniqueHostChats,
        triggerWhy,
        needFreshSession: freshFlag,
        names,
        itemNames,
      });

      let sentFirstTurn = buildFirstTurn(needFreshSession);
      const openView = game
        ? buildOpenWorldView(game, {
          aiPlayers: root,
          world,
          members: DEFAULT_MEMBERS,
          liveStations: built.liveStations,
          ownedSeeds: built.ownedSeeds,
        })
        : null;

      const workDir = home ? path.join(home, 'hub-work', world) : null;
      if (workDir && isCliWay(entry.way)) fs.mkdirSync(workDir, { recursive: true });
      const tag = `hub:${world}`;

      let liveResumeId = needFreshSession ? '' : str(prevSession?.cli_session_id);
      let liveMessages = needFreshSession ? [] : [...(Array.isArray(prevSession?.turns) ? prevSession.turns : [])];
      let cliDirty = false;
      let resumedExistingCli = false;

      if (liveResumeId && isCliWay(entry.way) && prevSession?.cli_session_id === liveResumeId) {
        const guardRes = store.writePreResumeGuard(world, prevSession);
        if (!guardRes.ok) {
          const errCode = guardRes.error || 'session_write';
          const waitMs = setWorldBackoff(world, errCode);
          store.appendLog(world, { ok: false, trigger: triggerWhy, error: errCode, detail: guardRes.detail || '', backoff_ms: waitMs, ms: now() - t0 });
          return { ok: false, error: errCode, detail: guardRes.detail || '', ms: now() - t0 };
        }
        resumedExistingCli = true;
      }

      const markCliDirty = () => {
        if (isCliWay(entry.way) && (liveResumeId || prevSession?.cli_session_id)) {
          cliDirty = true;
          store.writePreResumeGuard(world, prevSession || {
            v: 1, rev: prevState.rev, way: entry.way, model: entry.model, sys_hash: sysHash, cli_session_id: liveResumeId,
          });
        }
      };

      const recordFailure = (errCode, detail, extraLog = {}) => {
        if (resumedExistingCli || cliDirty) markCliDirty();
        const waitMs = setWorldBackoff(world, errCode);
        store.appendLog(world, {
          ok: false,
          trigger: triggerWhy,
          inbox_count: takenInbox.length,
          way: entry.way,
          model: entry.model,
          error: errCode,
          detail: String(detail || '').slice(0, 300),
          backoff_ms: waitMs,
          ms: now() - t0,
          ...extraLog,
        });
        return { ok: false, error: errCode, detail: String(detail || '').slice(0, 300), ms: now() - t0 };
      };

      const callTurn = async (turnText, timeoutMs, resId, msgs) => llmCall({
        tag,
        way: entry.way,
        model: entry.model,
        effort: entry.effort,
        system,
        turn: turnText,
        timeoutMs,
        session: {
          ...(workDir ? { dir: workDir } : {}),
          persist: true,
          resumeId: isCliWay(entry.way) ? (resId || '') : '',
          cacheTtl: '1h',
          messages: isApiWay(entry.way) ? [...msgs] : null,
        },
      });

      const deadlineMs = t0 + entry.timeoutSec * 1000;
      const guard = createRepeatGuard(canonicalHubToolKey);
      const callUsages = [];
      const toolCallsLog = [];
      let rounds = 0;
      let toolCallsCount = 0;
      let nextTurn = sentFirstTurn;
      let lastToolResultBlock = '';
      let wrapped = false;
      let parseRetried = false;
      let validationRetried = false;
      let recoveredFromResumeErr = false;
      let lastContextTokens = needFreshSession ? 0 : (prevSession?.last_context_tokens || 0);
      let lastCliCost = null;

      for (;;) {
        if (!isOn()) {
          if (resumedExistingCli || rounds > 0) markCliDirty();
          return { ok: false, error: 'off', detail: 'hub turned off', ms: now() - t0 };
        }
        const remTotal = deadlineMs - now();
        if (remTotal <= 0) {
          return recordFailure('timeout', `hub timeout after ${entry.timeoutSec} s`, {
            rounds, tool_calls: toolCallsCount, queries: toolCallsLog, usage: usageSum(callUsages),
          });
        }

        const turnTimeoutMs = wrapped
          ? Math.max(MIN_TURN_TIMEOUT_MS, remTotal)
          : Math.max(MIN_TURN_TIMEOUT_MS, remTotal > wrapReserveMs ? (remTotal - wrapReserveMs) : remTotal);

        rounds++;
        let r = await callTurn(nextTurn, turnTimeoutMs, liveResumeId, liveMessages);

        if (!r?.ok && rounds === 1 && liveResumeId && isCliWay(entry.way) && !['login', 'limit', 'aborted', 'timeout'].includes(r?.error)) {
          recoveredFromResumeErr = true;
          liveResumeId = '';
          liveMessages = [];
          sentFirstTurn = buildFirstTurn(true);
          nextTurn = sentFirstTurn;
          r = await callTurn(nextTurn, turnTimeoutMs, '', []);
        }

        if (r?.usage) {
          callUsages.push({ usage: r.usage });
          lastContextTokens = (r.usage.input || 0) + (r.usage.output || 0);
          if (typeof r.usage.cost_usd === 'number') lastCliCost = r.usage.cost_usd;
        }
        if (r?.session_id) {
          liveResumeId = r.session_id;
          if (isCliWay(entry.way)) cliDirty = true;
        }

        if (!r?.ok) {
          const errCode = cliErr(r?.detail || '', r?.error);
          if (!wrapped && errCode === 'timeout' && (toolCallsCount > 0 || rounds > 1) && (deadlineMs - now()) >= 10_000) {
            wrapped = true;
            nextTurn = lastToolResultBlock
              ? `[도구 결과]\n${lastToolResultBlock}\n\n[마감 안내]\n이전 조회 턴이 시간 초과되었습니다. 위 결과와 지금까지 확인한 정보만 바탕으로 도구 호출 없이 최종 중추 방침 JSON 객체 하나만 출력하세요.`
              : '[마감 안내]\n이전 조회 턴이 시간 초과되었습니다. 지금까지 확인한 정보만 바탕으로 도구 호출 없이 최종 중추 방침 JSON 객체 하나만 출력하세요.';
            continue;
          }
          return recordFailure(errCode, r?.detail || 'hub llm error', {
            rounds, tool_calls: toolCallsCount, queries: toolCallsLog, usage: usageSum(callUsages),
          });
        }

        const replyText = String(r.text || '');
        liveMessages.push(
          { role: 'user', content: nextTurn },
          {
            role: 'assistant',
            content: replyText.trim(),
            ...(Array.isArray(r.raw_parts) && r.raw_parts.length ? { parts: r.raw_parts } : {}),
          },
        );
        lastToolResultBlock = '';

        const parsed = oneObject(replyText);
        if (!parsed.obj) {
          if (!wrapped && !parseRetried && (deadlineMs - now()) > wrapReserveMs) {
            parseRetried = true;
            nextTurn = `[형식 오류] ${parsed.why}. 설명 문장 없이 단일 JSON 객체 하나만 출력하세요.`;
            continue;
          }
          return recordFailure('parse', parsed.why || 'JSON 객체 파싱 실패', {
            rounds, tool_calls: toolCallsCount, queries: toolCallsLog, usage: usageSum(callUsages),
          });
        }

        const calls = extractHubToolCalls(parsed.obj);
        if (calls) {
          if (wrapped) {
            return recordFailure('parse', '마감 턴에서도 도구 호출이 반환됨', {
              rounds, tool_calls: toolCallsCount, queries: toolCallsLog, usage: usageSum(callUsages),
            });
          }
          if (deadlineMs - now() <= wrapReserveMs) {
            wrapped = true;
            nextTurn = '[마감 안내]\n남은 시간이 부족해 추가 도구 호출을 종료합니다. 지금까지 확인한 정보만 바탕으로 도구 호출 없이 최종 중추 방침 JSON 객체 하나만 출력하세요.';
            continue;
          }

          const { fresh, seen } = guard.split(calls);
          if (!fresh.length) {
            if (guard.repeats >= STOP_AFTER) {
              wrapped = true;
              nextTurn = '[조회 반복 종료]\n이미 실행한 동일한 도구 호출이 반복되어 추가 조회를 마칩니다. 지금까지 확인한 결과로 도구 호출 없이 최종 중추 방침 JSON 객체 하나만 출력하세요.';
            } else {
              nextTurn = '[조회 안내]\n이미 조회한 동일한 도구 호출이 반복되어 생략했습니다. 새 조회가 필요하면 다른 인자로 호출하고, 충분하면 최종 중추 방침 JSON을 출력하세요.';
            }
            continue;
          }

          const resultLines = [];
          for (const c of fresh) {
            toolCallsCount++;
            const normCall = { tool: 'game', op: c.op, target: c.target };
            const res = c.tool === 'game'
              ? runFarmToolCall(normCall, { game, openView, itemNames })
              : { ok: false, tool: c.tool, text: `알 수 없는 도구 '${c.tool}'. 기지 중추에서는 game 도구만 사용할 수 있음` };
            toolCallsLog.push({ tool: c.tool, op: c.op, target: c.target, hits: res.hits ?? 0, ok: Boolean(res.ok) });
            const header = c.tool === 'game' ? `[game:${c.op} ${c.target}]` : `[${c.tool || 'tool'}]`;
            resultLines.push(`${header}\n${res.text}`);
          }
          guard.sent(fresh, true);
          if (seen.length) resultLines.push(`(이미 조회해 생략한 중복 호출 ${seen.length}건)`);

          lastToolResultBlock = resultLines.join('\n\n');
          if (deadlineMs - now() <= wrapReserveMs) {
            wrapped = true;
            nextTurn = `[도구 결과]\n${lastToolResultBlock}\n\n[마감 안내]\n남은 시간이 부족하므로 위 결과를 반영해 도구 호출 없이 최종 중추 방침 JSON 객체 하나만 출력하세요.`;
          } else {
            nextTurn = `[도구 결과]\n${lastToolResultBlock}\n\n더 확인할 것이 있으면 추가 game 조회 JSON을, 충분하면 최종 중추 방침 JSON 객체 하나만 출력하세요.`;
          }
          continue;
        }

        const canRetryValidation = !wrapped && !validationRetried && (deadlineMs - now()) > wrapReserveMs;
        const resolved = parseHubFinalAnswer(parsed.obj, {
          itemNames,
          game,
          allowDropInvalidItems: !canRetryValidation,
        });

        if (!resolved.ok) {
          if (canRetryValidation) {
            validationRetried = true;
            nextTurn = `[품목·형식 오류]\n- ${resolved.errors.join('\n- ')}\n입력과 게임 지식에 있는 정확한 한글 품목명 및 1 이상의 정수로 수정해 최종 중추 방침 JSON 객체 하나만 다시 출력하세요.`;
            continue;
          }
          return recordFailure('parse', resolved.errors.join('; '), {
            rounds, tool_calls: toolCallsCount, queries: toolCallsLog, usage: usageSum(callUsages),
          });
        }

        if (!isOn()) {
          markCliDirty();
          return { ok: false, error: 'off', detail: 'hub turned off before commit', ms: now() - t0 };
        }

        const atMs = now();
        const totalUsage = usageSum(callUsages);
        const latestObsMapNow = getLatestObsMapForWorld(world);
        let latestFarmApplied = built.farmApplied;
        for (const obs of latestObsMapNow.values()) {
          const app = Number(obs?.side?.world?.farm?.deep?.applied) || 0;
          if (app > latestFarmApplied) latestFarmApplied = app;
        }

        const nextSession = {
          v: 1,
          way: entry.way,
          model: entry.model,
          sys_hash: sysHash,
          cli_session_id: isCliWay(entry.way) ? (liveResumeId || null) : null,
          last_call_ms: atMs,
          last_context_tokens: lastContextTokens,
          last_cli_cost_usd: lastCliCost,
          turn_count: Math.floor(liveMessages.length / 2),
          turns: isApiWay(entry.way) ? liveMessages : liveMessages.slice(-16),
        };

        const commitRes = store.commitTurn(world, {
          maxTakenSeq,
          takenInboxSeqs,
          snapHostUnix,
          snapHostTokens,
          keepSkip: resolved.keepSkip,
          skip: resolved.skip,
          hasReviewAt: resolved.hasReviewAt,
          reviewAt: resolved.reviewAt,
          farmRequestWhy: resolved.farmRequestWhy,
          lastFarmApplied: latestFarmApplied,
          summary: resolved.summary,
          lastSnapshot: built.snapshotForDelta,
          atMs,
          nextSession,
          cliDirty: false,
          itemDisplay: disp,
          logEntry: {
            ok: true,
            trigger: triggerWhy,
            inbox_count: takenInbox.length,
            way: entry.way,
            model: entry.model,
            effort: entry.effort,
            is_delta: !needFreshSession && !recoveredFromResumeErr,
            compacted: Boolean(needFreshSession && prevState.rev > 0) || recoveredFromResumeErr,
            rounds,
            tool_calls: toolCallsCount,
            ...(toolCallsLog.length ? { queries: toolCallsLog } : {}),
            keep_skip: resolved.keepSkip,
            skip: resolved.keepSkip ? prevState.skip : resolved.skip,
            ...(resolved.farmRequestWhy ? { farm_request: resolved.farmRequestWhy } : {}),
            ...(resolved.warnings.length ? { warnings: resolved.warnings } : {}),
            ms: atMs - t0,
            usage: totalUsage,
          },
        });

        if (!commitRes.ok) {
          return recordFailure(commitRes.error || 'session_write', commitRes.detail || 'commit failed', {
            rounds, tool_calls: toolCallsCount, usage: totalUsage,
          });
        }

        failStreaks.delete(world);
        backoffUntil.delete(world);
        return {
          ok: true,
          rev: commitRes.state.rev,
          state: commitRes.state,
          rounds,
          toolCalls: toolCallsCount,
          usage: totalUsage,
          ms: atMs - t0,
        };
      }
    } finally {
      store.endActiveRun(world);
    }
  }

  function launchBackgroundRefresh(world, triggerWhy) {
    if (busyWorlds.has(world)) return inFlightPromises.get(world) || null;
    clearUrgentTimer(world);
    busyWorlds.add(world);
    const p = (async () => {
      try {
        return await executeHubRefresh(world, triggerWhy);
      } catch (e) {
        const waitMs = setWorldBackoff(world, 'internal');
        store.appendLog(world, { ok: false, trigger: triggerWhy, error: 'internal', detail: String(e?.message || e).slice(0, 200), backoff_ms: waitMs });
        return { ok: false, error: 'internal', detail: String(e?.message || e).slice(0, 200) };
      } finally {
        busyWorlds.delete(world);
        inFlightPromises.delete(world);
        if (isOn() && now() >= (backoffUntil.get(world) || 0)) {
          maybeSchedule(world);
        }
      }
    })();
    inFlightPromises.set(world, p);
    return p;
  }

  function maybeSchedule(world) {
    if (!WORLD_RE.test(String(world || ''))) return null;
    if (!isOn()) {
      clearUrgentTimer(world);
      return null;
    }
    const nowMs = now();
    if (nowMs < (backoffUntil.get(world) || 0)) return null;
    if (busyWorlds.has(world)) return null;

    const stRes = store.readState(world);
    if (!stRes.ok) return null;
    const state = stRes.state;

    const stockReady = isWorldStockReady(world);
    if (state.rev === 0 && !stockReady) {
      clearUrgentTimer(world);
      return null;
    }

    if (state.rev === 0) {
      return launchBackgroundRefresh(world, 'initial');
    }

    const verified = state.inbox.filter((x) => x.host_verified === true);
    if (verified.length > 0) {
      const firstVerifiedAt = Math.min(...verified.map((x) => (Number.isSafeInteger(x.at_ms) && x.at_ms > 0 ? x.at_ms : nowMs)));
      const dueAt = firstVerifiedAt + urgentDebounceMs;
      if (nowMs >= dueAt) {
        return launchBackgroundRefresh(world, 'urgent_host');
      }
      const existingTimer = urgentTimers.get(world);
      if (!existingTimer || existingTimer.dueAt > dueAt) {
        clearUrgentTimer(world);
        const delayMs = Math.max(1, dueAt - nowMs);
        const timer = setTimeout(() => {
          urgentTimers.delete(world);
          maybeSchedule(world);
        }, delayMs);
        timer.unref?.();
        urgentTimers.set(world, { timer, dueAt });
      }
      return null;
    }

    clearUrgentTimer(world);

    const sinceLastCall = state.last_call_ms > 0 ? (nowMs - state.last_call_ms) : Infinity;
    if (sinceLastCall >= HUB_PERIODIC_MS && stockReady) {
      return launchBackgroundRefresh(world, 'periodic_50m');
    }
    if (state.inbox.length > 0 && sinceLastCall >= HUB_INBOX_COOLDOWN_MS) {
      return launchBackgroundRefresh(world, 'inbox_batch');
    }
    return null;
  }

  function submitRequest(req = {}) {
    const world = req?.world;
    if (!WORLD_RE.test(String(world || ''))) return { ok: false, error: 'bad_world', detail: 'invalid world' };
    const enq = store.enqueueRequest(world, {
      member: req.member,
      at: req.at,
      why: req.why,
      host_directed: req.host_directed === true,
      host_unix: req.host_unix,
      host_token: req.host_token,
      at_ms: Number.isSafeInteger(req.at_ms) && req.at_ms > 0 ? req.at_ms : now(),
    });
    if (!enq.ok) return enq;
    if (!enq.duplicate) maybeSchedule(world);
    return enq;
  }

  function afterPlan({ world, member, body = null, report = null, side = null, recvAt = now(), reqSeq = null } = {}) {
    if (!WORLD_RE.test(String(world || ''))) return;
    const nowMs = now();

    const hostChats = [];
    const tl = Array.isArray(report?.timeline) ? report.timeline : [];
    if (tl.some((ev) => ev?.kind === 'chat' && ev.host && str(ev.text))) {
      const reportNowSec = Math.round(asOfSec(body || {}, recvAt || nowMs));
      for (const ev of tl) {
        if (ev?.kind === 'chat' && ev.host && str(ev.text)) {
          const cText = str(ev.text);
          const agoSec = Number.isFinite(Number(ev.ago_s)) ? Math.max(0, Math.round(Number(ev.ago_s))) : 0;
          const chatUnix = Math.max(1, reportNowSec - agoSec);
          hostChats.push({
            unix: chatUnix,
            text: cText,
            token: makeHostToken(chatUnix, shortHostHash(cText)),
          });
        }
      }
    }

    if (str(member)) {
      const prevObs = latestMemberObs.get(`${world}:${member}`);
      const mergedChats = hostChats.length ? hostChats : (prevObs?.hostChats || []);
      latestMemberObs.set(`${world}:${member}`, {
        atMs: recvAt || nowMs,
        member: str(member),
        report,
        side,
        hostChats: mergedChats,
      });
    }

    const hasExplicitSeq = Number.isSafeInteger(reqSeq) && reqSeq > 0;
    const prevWorldSeq = lastWorldHubSeq.get(world) || 0;
    const isStaleWorldObs = hasExplicitSeq && reqSeq < prevWorldSeq;
    if (!isStaleWorldObs) {
      if (hasExplicitSeq && reqSeq > prevWorldSeq) {
        lastWorldHubSeq.set(world, reqSeq);
      }
      let stockReady = false;
      let sharedStock = null;
      const worldHub = side?.world?.hub || null;
      if (worldHub) {
        latestWorldHub.set(world, worldHub);
        stockReady = worldHub.stockReady === true;
        sharedStock = worldHub.sharedStock || null;
      } else {
        const mainScope = side?.stock?.bases?.get?.('base');
        stockReady = Boolean(
          side?.stock?.has
          && mainScope
          && !mainScope.stale
          && mainScope.summed > 0
          && Array.isArray(mainScope.unseen)
          && mainScope.unseen.length === 0,
        );
        sharedStock = stockReady && isObj(mainScope?.items) ? mainScope.items : null;
        if (side?.stock?.has) {
          latestStockFallback.set(world, { stockReady, sharedStock });
        }
      }

      const farmApplied = side?.world?.farm?.deep?.applied ?? 0;
      store.syncObservation(world, {
        worldHub,
        farmApplied,
        stockReady,
        sharedStock,
        itemDisplay: disp,
        nowMs,
      });
    }

    maybeSchedule(world);
  }

  function extractNonSkipSummaryTail(rawSummary, hasActiveFarmOut) {
    const s = str(rawSummary);
    if (!s) return '';
    const clauses = s
      .split(/(?<=[.!?])\s+|\s*\|\s*/)
      .map((c) => str(c))
      .filter(Boolean);
    const kept = [];
    for (const c of clauses) {
      if (/^(?:원정\s*제외|현재\s*자동\s*해제됨|자동\s*해제됨)\b/.test(c)) continue;
      if (/줍지\s*않|안\s*줍|수거\s*제외|제외\s*유지|자동\s*해제/.test(c)) continue;
      if (hasActiveFarmOut && /^(?:밭\s*요청|밭\s*:)/.test(c)) continue;
      kept.push(c);
    }
    return kept.length ? cut(kept.join(' '), 140) : '';
  }

  function summaryForMember(world, member = '') {
    if (!isOn() || !WORLD_RE.test(String(world || ''))) return '';
    const stRes = store.readState(world);
    if (!stRes.ok) return '';
    const state = stRes.state;
    const mine = Boolean(member && state.inbox.some((x) => x.member === member));
    const inboxPart = state.inbox.length > 0
      ? ` | 안건함 대기 ${state.inbox.length}건${mine ? '(내 건의 포함)' : ''}`
      : '';

    if (state.rev === 0) {
      return `기지 중추 초기 점검 대기 중${inboxPart}`;
    }

    const skipList = Array.isArray(state.skip) ? state.skip : [];
    const relList = Array.isArray(state.released) ? state.released.filter(Boolean) : [];
    const relSet = new Set(relList);
    const active = skipList.filter((s) => !relSet.has(s.item));

    const parts = [];
    if (active.length > 0) {
      const head = active.slice(0, 6).map((s) => `${disp(s.item)}(<${s.resume_below})`).join('·');
      parts.push(active.length > 6
        ? `원정 제외 ${active.length}종: ${head} 외 ${active.length - 6}종`
        : `원정 제외: ${head}`);
    } else {
      parts.push('원정 제외: 없음');
    }

    if (relList.length > 0) {
      parts.push(`현재 자동 해제됨: ${relList.map(disp).join('·')}`);
    }

    const hasActiveFarmOut = Boolean(state.farm_out?.why);
    if (hasActiveFarmOut) {
      parts.push(`밭 요청: ${cut(state.farm_out.why, 50)}`);
    }

    const memoTail = extractNonSkipSummaryTail(state.summary, hasActiveFarmOut);
    if (memoTail) {
      parts.push(memoTail);
    }

    return `${parts.join(' | ')}${inboxPart}`.replace(/\s+/g, ' ').trim();
  }

  function hubReply({ world, appliedRev = -1, farmApplied = 0 } = {}) {
    if (!isOn() || !WORLD_RE.test(String(world || ''))) {
      return { on: false };
    }
    const stRes = store.readState(world);
    const state = stRes.ok ? stRes.state : null;
    const rev = Number.isInteger(state?.rev) && state.rev >= 0 ? state.rev : 0;
    const includeSkip = rev > 0 && appliedRev !== rev;
    const farmOut = state?.farm_out || null;
    const includeFarmReq = Boolean(
      farmOut
      && farmOut.at > 0
      && str(farmOut.why)
      && !(Number.isSafeInteger(farmApplied) && farmApplied >= farmOut.at),
    );
    return {
      on: true,
      rev,
      ...(includeSkip ? {
        keep_skip: Boolean(state?.keep_skip),
        skip: (Array.isArray(state?.skip) ? state.skip : []).map((r) => ({
          item: r.item,
          resume_below: r.resume_below,
        })),
      } : {}),
      ...(includeFarmReq ? {
        farm_request: {
          at: farmOut.at,
          why: farmOut.why,
        },
      } : {}),
    };
  }

  function activeCliSessionIds() {
    const ids = new Set();
    if (!root || typeof root !== 'string') return [];
    const tNow = now();
    try {
      const stRoot = fs.lstatSync(root);
      if (stRoot.isSymbolicLink() || !stRoot.isDirectory()) return [];
      for (const wEnt of fs.readdirSync(root, { withFileTypes: true })) {
        if (wEnt.isSymbolicLink() || !wEnt.isDirectory() || !WORLD_RE.test(wEnt.name)) continue;
        const sFile = path.join(root, wEnt.name, HUB_SESSION_FILE);
        try {
          const st = fs.lstatSync(sFile);
          if (st.isSymbolicLink() || !st.isFile()) continue;
          const sess = readJsonSafe(sFile);
          if (
            sess?.way === 'codex-cli'
            && !sess.force_fresh_next
            && typeof sess.cli_session_id === 'string' && sess.cli_session_id.trim()
            && sess.last_call_ms && (tNow - sess.last_call_ms <= ONE_HOUR_TTL_MS)
            && (sess.last_context_tokens || 0) < COMPACT_TOKEN_LIMIT
          ) {
            ids.add(sess.cli_session_id.trim());
          }
        } catch { /* ignore unreadable session file */ }
      }
    } catch { /* root not created yet */ }
    return [...ids];
  }

  return {
    on: isOn,
    settings: resolveEntry,
    status: entryStatus,
    store,
    isBusy: (world) => busyWorlds.has(world),
    waitForIdle: (world) => inFlightPromises.get(world) || Promise.resolve(null),
    runOnce: async (world, triggerWhy = 'manual') => {
      if (busyWorlds.has(world)) return inFlightPromises.get(world);
      return launchBackgroundRefresh(world, triggerWhy);
    },
    submitRequest,
    afterPlan,
    summaryForMember,
    hubReply,
    activeCliSessionIds,
    cli: () => cliName(resolveEntry().way),
  };
}
