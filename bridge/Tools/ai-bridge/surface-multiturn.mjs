import { appendPrecisionTacticBrief } from './precision-tactic.mjs';
// surface-multiturn.mjs — stateful multi-turn surface session for /v1/plan (Sonnet):
//   1. Full fixed system prompt (selectBrief split off + brief-slim + factual multi-turn reading guide; constant sys_hash).
//   2. Turn 1 full baseline state + Turn 2..N timeline log and lossless recursive report.state delta.
//   3. Mod application settlement (detects AIPlanner silent stale drops, partial rejections, and redelivered timelines).
//   4. Same-session auxiliary rounds (recall, fail-recheck, role-check) and clean full reset on compaction or Opus goal change.
//
// Enabled by default for supported ways across all 4 members; switch off via config surfaceMultiturn: false / { on: false }
// or logs/surface-multiturn.off (when off: zero files read/written, zero prompt bytes changed).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { clockAbs } from './memrender.mjs';
import { bearingFromBase, extractGoalCoord, extractReportBase, renderBearingFactLine } from './explore-dir.mjs';
import { DEFAULT_DIRECTION } from './lasting.mjs';
import { firstJson, reportTurn } from './recall-loop.mjs';
import { cutReport } from './select-report.mjs';
import { splitBrief, addonText, slimBrief, stripSurfaceLastingAuthoring } from './select-brief.mjs';
import { parseTileXY } from './strategy-watch.mjs';

export const MARK_ON = 'surface-multiturn.on';
export const MARK_OFF = 'surface-multiturn.off';
export const SESSION_FILE = 'surface-session.json';

const WORLD_RE = /^[0-9a-f]{32}$/;
const FIVE_MIN_GUARD_MS = 285 * 1000;      // 4m 45s guard for 5m prompt cache
const THIRTY_MIN_GUARD_MS = 28 * 60 * 1000; // 28m guard for OpenAI 30m explicit prompt cache
const ONE_HOUR_GUARD_MS = 58 * 60 * 1000;  // 58m guard for 1h prompt cache
const DEFAULT_MAX_CONTEXT_TOKENS = 115000;
const DEFAULT_MAX_TURNS = 30;
const SUPPORTED_WAYS = new Set(['claude-cli', 'anthropic-api', 'codex-cli', 'openai-api', 'gemini-api']);
const DEFAULT_SURFACE_MEMBERS = ['claude', 'gpt', 'gemini', 'grok'];
const MOBILE_BOSS_IDS = new Set(['bosslarva']);
const isCliWay = (w) => w === 'claude-cli' || w === 'codex-cli';
const isApiWay = (w) => w === 'anthropic-api' || w === 'openai-api' || w === 'gemini-api';

const MULTITURN_GUIDE = [
  '- 멀티턴 세션 진행 방식: 세션의 첫 보고에는 4구역 전체 상태가 실리고, 이어지는 보고에는 그사이 일어난 사건(timeline)과 직전 보고 대비 달라진 상태·해제된 상태가 실린다.',
  '- 증분 보고에서 언급되지 않은 상태 칸은 직전 값 그대로이며, 해제되거나 사라진 상태 칸은 "없어짐(해제됨)"으로 표시된다(state.world.places의 광석·물은 가까운 항목만 실리므로 멀어진 항목은 "가까운 표시 목록 밖으로 밀려남"으로 구분된다).',
  '- 지난 답은 당시의 판단이며 실제 게임 적용 여부는 다음 보고의 timeline(my_decision·effects·answer_rejected)과 직전 답 정산 안내로 확인된다.',
].join('\n');

const STRATEGY_MULTITURN_GUIDE = '- 심층 생각 연결: 시스템 프롬프트 끝단의 공동 방향·맡은 역할과 세션 첫 보고 머리의 "심층 생각"(증분 턴에는 최상단 "심층 생각 요약" 유지, 바뀌면 갱신 블록)을 바탕으로 지금 행동을 고른다. 심층 생각이 있을 때는 답 JSON 앞머리에 "strategy_align": "follow" | "detour" | "done" | "blocked"(필요 시 "strategy_note") → "why" → "decision" 순서로, 심층 생각이 아직 없으면 "why"부터 적는다.';

const DEFAULT_STRAT_SYSTEM_TAIL = [
  '## 공동 방향과 맡은 역할·약속',
  '',
  '아래 공동 방향과 맡은 역할·약속은 심층 생각이 호스트와의 대화를 바탕으로 관리하며, 목표가 바뀌거나 재접속해도 계속 유지된다.',
  `- 공동 방향: ${DEFAULT_DIRECTION}`,
  '- 맡은 역할·약속: 따로 맡은 지속 역할·약속 없음',
].join('\n');

export { stripSurfaceLastingAuthoring };

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
const cut = (s, n) => {
  const t = String(s || '').replace(/\s+/g, ' ').trim();
  return t.length > n ? `${t.slice(0, n - 1)}…` : t;
};

function atomicWrite(file, content) {
  const dir = path.dirname(file);
  fs.mkdirSync(dir, { recursive: true });
  const tmp = `${file}.${process.pid}.${Date.now()}.tmp`;
  try {
    fs.writeFileSync(tmp, content, 'utf8');
    fs.renameSync(tmp, file);
    return true;
  } catch (e) {
    try { fs.rmSync(tmp, { force: true }); } catch { /* ignore cleanup error */ }
    throw e;
  }
}

function readJsonOr(file, fallback = null) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  } catch {
    return fallback;
  }
}

// Builds the ON-only complete fixed system prompt (identical bytes across all turns and rounds of a session).
export function buildSurfaceSystemBrief(split, { name = 'Claude', sw = { cut: true, facts: true }, itemNames = null, stratSystemTail = '', precisionTacticReady = false } = {}) {
  const hasStratTail = Boolean(str(stratSystemTail));
  const rawWhole = slimBrief(split.whole);
  const baseWhole = hasStratTail ? stripSurfaceLastingAuthoring(rawWhole) : rawWhole;
  const extra = addonText(split.extra, { cut: sw.cut !== false, facts: sw.facts !== false, brief: false }).trimEnd();
  const guide = hasStratTail ? `${MULTITURN_GUIDE}\n${STRATEGY_MULTITURN_GUIDE}` : MULTITURN_GUIDE;
  const raw = `${baseWhole}\n\n${extra}\n${guide}\n`.split('{{name}}').join(name);
  const translated = itemNames?.enabled
    ? itemNames.translateText(raw, { protectedNames: [], protectQuotes: false })
    : raw;
  const brief = hasStratTail ? `${translated.trimEnd()}\n\n${stratSystemTail.trim()}\n` : translated;
  return appendPrecisionTacticBrief(brief, precisionTacticReady);
}

// ---------------- Canonical State, Lossless Diff & Exact Reconstruction ----------------

const CHEST_SUM_RE = /^(.+?):\s*([^:]*?)상자 합(\([^)]*\))?\s+(.+)$/;

function normalizeReadSeconds(text) {
  return String(text || '')
    .replace(/\((?:방금|\d+초\s*전)\s*읽음\)/g, '(최근 읽음)')
    .replace(/,\s*(?:방금|\d+초\s*전)\s*읽음/g, ', 최근 읽음');
}

function parseChestCountFromSuffix(suffix = '') {
  const m = /상자\s*(\d+)개/.exec(String(suffix || ''));
  return m ? Number(m[1]) : null;
}

function parseChestItems(bodyText) {
  const items = {};
  const notes = [];
  for (const rawPart of String(bodyText || '').split('·')) {
    const part = rawPart.trim();
    if (!part) continue;
    if (part === '비어 있음' || part.startsWith('안을 모르는 상자') || part.startsWith('(')) {
      notes.push(part);
      continue;
    }
    const m = /^(.+?)\s+(\d+(?:\([^)]*\))?)$/.exec(part) || /^([^\s]+)\s+(.+)$/.exec(part);
    if (m) items[m[1].trim()] = m[2].trim();
    else notes.push(part);
  }
  return { items, notes };
}

export function parseTeamBase(lines) {
  if (!Array.isArray(lines)) return null;
  const facilities = [];
  const summaries = {};
  const summaryOrder = [];
  for (const line of lines) {
    const s = String(line || '');
    const m = CHEST_SUM_RE.exec(s);
    if (m) {
      const tagMatch = /^(\[[^\]]+\])/.exec(m[1].trim());
      const scopePrefix = tagMatch ? `${tagMatch[1]} ` : '';
      const scopeBase = `${scopePrefix}${str(m[2]) || '기본'}`;
      let scopeKey = `${scopeBase}상자 합`;
      let suffix = 2;
      while (Object.hasOwn(summaries, scopeKey)) scopeKey = `${scopeBase}상자 합#${suffix++}`;
      const parsed = parseChestItems(m[4]);
      const fullHeader = `${m[1]}: ${m[2]}상자 합${m[3] || ''}`;
      summaries[scopeKey] = {
        header: normalizeReadSeconds(fullHeader),
        chestCount: parseChestCountFromSuffix(m[3]),
        items: parsed.items,
        notes: parsed.notes,
      };
      summaryOrder.push(scopeKey);
    } else {
      facilities.push(normalizeReadSeconds(s));
    }
  }
  return { facilities, summaries, summaryOrder };
}

function diffTeamBase(prev, curr) {
  if (prev === null && curr === null) return null;
  if (curr === null) return { mode: 'cleared' };
  if (prev === null) return { mode: 'full', value: structuredClone(curr) };

  const facilitiesChanged = JSON.stringify(prev.facilities) !== JSON.stringify(curr.facilities);
  const summaryDiffs = {};
  const clearedSummaries = [];
  let hasSummaryChange = JSON.stringify(prev.summaryOrder) !== JSON.stringify(curr.summaryOrder);

  for (const key of Object.keys(prev.summaries)) {
    if (!Object.hasOwn(curr.summaries, key)) {
      clearedSummaries.push(key);
      hasSummaryChange = true;
    }
  }
  for (const key of curr.summaryOrder) {
    const cs = curr.summaries[key];
    const ps = prev.summaries[key];
    if (!ps) {
      summaryDiffs[key] = { mode: 'full', header: cs.header, chestCount: cs.chestCount ?? null, items: structuredClone(cs.items), notes: [...(cs.notes || [])] };
      hasSummaryChange = true;
      continue;
    }
    const headerChanged = ps.header !== cs.header;
    const notesChanged = JSON.stringify(ps.notes || []) !== JSON.stringify(cs.notes || []);
    const scopeShrank = Number.isInteger(ps.chestCount) && Number.isInteger(cs.chestCount) && cs.chestCount < ps.chestCount;
    const upserted = {};
    const prevCounts = {};
    const removed = [];
    for (const [item, countStr] of Object.entries(cs.items)) {
      if (!Object.hasOwn(ps.items, item) || ps.items[item] !== countStr) {
        upserted[item] = countStr;
        if (Object.hasOwn(ps.items, item)) prevCounts[item] = ps.items[item];
      }
    }
    for (const item of Object.keys(ps.items)) {
      if (!Object.hasOwn(cs.items, item)) {
        removed.push(item);
        prevCounts[item] = ps.items[item];
      }
    }
    if (headerChanged || notesChanged || Object.keys(upserted).length > 0 || removed.length > 0) {
      summaryDiffs[key] = {
        mode: 'patch',
        ...(headerChanged ? { header: cs.header, chestCount: cs.chestCount ?? null } : {}),
        ...(notesChanged ? { notes: [...(cs.notes || [])], notesCleared: (ps.notes?.length > 0 && !(cs.notes?.length > 0)) } : {}),
        ...(scopeShrank ? { scopeShrank: true } : {}),
        upserted,
        prevCounts,
        removed,
      };
      hasSummaryChange = true;
    }
  }

  if (!facilitiesChanged && !hasSummaryChange) return null;
  return {
    mode: 'patch',
    ...(facilitiesChanged ? { facilities: structuredClone(curr.facilities) } : {}),
    summaryOrder: [...curr.summaryOrder],
    clearedSummaries,
    summaryDiffs,
  };
}

function applyTeamBaseDelta(prev, delta) {
  if (!delta) return prev ? structuredClone(prev) : null;
  if (delta.mode === 'cleared') return null;
  if (delta.mode === 'full') return structuredClone(delta.value);
  const base = prev ? structuredClone(prev) : { facilities: [], summaries: {}, summaryOrder: [] };
  if (delta.facilities !== undefined) base.facilities = structuredClone(delta.facilities);
  for (const k of delta.clearedSummaries || []) delete base.summaries[k];
  for (const [k, sd] of Object.entries(delta.summaryDiffs || {})) {
    if (sd.mode === 'full') {
      base.summaries[k] = { header: sd.header, chestCount: sd.chestCount ?? null, items: structuredClone(sd.items), notes: [...(sd.notes || [])] };
    } else {
      const target = base.summaries[k] || { header: '', chestCount: null, items: {}, notes: [] };
      if (sd.header !== undefined) target.header = sd.header;
      if (sd.chestCount !== undefined) target.chestCount = sd.chestCount;
      if (sd.notes !== undefined) target.notes = [...sd.notes];
      for (const rem of sd.removed || []) delete target.items[rem];
      for (const [item, val] of Object.entries(sd.upserted || {})) target.items[item] = val;
      base.summaries[k] = target;
    }
  }
  if (Array.isArray(delta.summaryOrder)) base.summaryOrder = [...delta.summaryOrder];
  return base;
}

const SIGHT_RE = /,\s*(방금|(\d+)(초|분|시간|일))\s*전에\s*봄|,\s*(방금)\s*봄/;

export function parsePlaces(lines) {
  if (!Array.isArray(lines)) return null;
  const entries = {};
  const rawLines = {};
  const summaries = [];
  for (const raw of lines) {
    const line = String(raw || '');
    if (line.startsWith('(')) {
      summaries.push(line);
      continue;
    }
    const tok0 = line.split(/\s+/)[0] || 'place';
    let baseKey = tok0;
    if (!tok0.includes('@') && !/:[-+]?\d+,[-+]?\d+/.test(tok0)) {
      const cm = /\((-?\d+,-?\d+)\)/.exec(line);
      if (cm) baseKey = `${tok0}@${cm[1]}`;
    }
    let key = baseKey;
    let dup = 2;
    while (Object.hasOwn(entries, key)) key = `${baseKey}#${dup++}`;

    let fresh = null;
    const sm = SIGHT_RE.exec(line);
    if (sm) {
      if (sm[1] === '방금' || sm[4] === '방금') fresh = true;
      else if (sm[3] === '초' && Number(sm[2]) <= 60) fresh = true;
      else fresh = false;
    }
    const coreDesc = line
      .replace(/,\s*\d+칸/g, '')
      .replace(SIGHT_RE, '')
      .trim();
    entries[key] = { coreDesc, fresh };
    rawLines[key] = line;
  }
  return { canonical: { entries, summaries }, rawLines };
}

function isCappedPlaceKey(key, currSummaries = [], placesMore = null) {
  if (key.startsWith('ore:')) {
    const oreType = key.split('@')[0]; // exact ore type, e.g. ore:IronOre
    if (currSummaries.length) return currSummaries.some((s) => s.includes(`${oreType} `));
    return Number(placesMore?.ore) > 0;
  }
  if (key.startsWith('water:')) {
    return (Number(placesMore?.water) > 0) || currSummaries.some((s) => s.includes('아는 물') || s.includes('water'));
  }
  if (key.startsWith('chest:')) {
    return true; // outside chests enter/leave places by sight/recent-open without being destroyed
  }
  return false;
}

function isPromotedToBase(key, teamBaseLines = []) {
  if (!Array.isArray(teamBaseLines) || !teamBaseLines.length) return false;
  const baseId = key.split('#')[0];
  return teamBaseLines.some((l) => typeof l === 'string' && l.includes(baseId));
}

function diffPlaces(prev, currParsed, placesMore = null, teamBaseLines = []) {
  const curr = currParsed ? currParsed.canonical : null;
  const rawLines = currParsed ? currParsed.rawLines : {};
  if (prev === null && curr === null) return null;
  if (curr === null) return { mode: 'cleared' };
  if (prev === null) return { mode: 'full', value: structuredClone(curr), rawLines };

  const upserted = {};
  const upsertedRaw = {};
  const reobserved = [];
  const pushedOut = [];
  const promotedToBase = [];
  const removed = [];

  for (const [key, val] of Object.entries(curr.entries)) {
    const pv = prev.entries[key];
    if (!pv || pv.coreDesc !== val.coreDesc || pv.fresh !== val.fresh) {
      upserted[key] = structuredClone(val);
      upsertedRaw[key] = rawLines[key] || val.coreDesc;
      if (pv && pv.fresh === false && val.fresh === true) reobserved.push(key);
    }
  }
  for (const key of Object.keys(prev.entries)) {
    if (!Object.hasOwn(curr.entries, key)) {
      if (isPromotedToBase(key, teamBaseLines)) promotedToBase.push(key);
      else if (isCappedPlaceKey(key, curr.summaries, placesMore)) pushedOut.push(key);
      else removed.push(key);
    }
  }
  const summariesChanged = JSON.stringify(prev.summaries) !== JSON.stringify(curr.summaries);
  if (!Object.keys(upserted).length && !pushedOut.length && !promotedToBase.length && !removed.length && !summariesChanged) return null;
  return {
    mode: 'patch',
    upserted,
    upsertedRaw,
    reobserved,
    pushedOut,
    promotedToBase,
    removed,
    ...(summariesChanged ? { summaries: [...curr.summaries] } : {}),
  };
}

function applyPlacesDelta(prev, delta) {
  if (!delta) return prev ? structuredClone(prev) : null;
  if (delta.mode === 'cleared') return null;
  if (delta.mode === 'full') return structuredClone(delta.value);
  const base = prev ? structuredClone(prev) : { entries: {}, summaries: [] };
  for (const k of delta.pushedOut || []) delete base.entries[k];
  for (const k of delta.promotedToBase || []) delete base.entries[k];
  for (const k of delta.removed || []) delete base.entries[k];
  for (const [k, v] of Object.entries(delta.upserted || {})) base.entries[k] = structuredClone(v);
  if (delta.summaries !== undefined) base.summaries = [...delta.summaries];
  return base;
}

function normalizeBagSlots(slots) {
  if (!Array.isArray(slots)) return null;
  return slots.map((s) => ({
    slot: s.slot,
    item: s.item,
    variation: s.variation ?? 0,
    ...(s.state !== undefined ? { state: s.state } : {}),
    count: s.count ?? 1,
    ...(s.usable !== undefined ? { usable: s.usable } : {}),
  })).sort((a, b) => a.slot - b.slot);
}

function diffBagSlots(prev, curr) {
  if (prev === null && curr === null) return null;
  if (curr === null) return { mode: 'cleared' };
  if (prev === null) return { mode: 'full', slots: structuredClone(curr), cleared: [] };

  const prevBySlot = new Map(prev.map((s) => [s.slot, s]));
  const currBySlot = new Map(curr.map((s) => [s.slot, s]));
  const changed = [];
  const cleared = [];

  for (const [slot, cs] of currBySlot.entries()) {
    const ps = prevBySlot.get(slot);
    if (!ps || JSON.stringify(ps) !== JSON.stringify(cs)) changed.push(structuredClone(cs));
  }
  for (const slot of prevBySlot.keys()) {
    if (!currBySlot.has(slot)) cleared.push(slot);
  }
  if (!changed.length && !cleared.length) return null;

  const fullLen = JSON.stringify(curr).length;
  const patchLen = JSON.stringify({ changed, cleared }).length;
  if (fullLen > 0 && patchLen > fullLen * 0.6) {
    return { mode: 'full', slots: structuredClone(curr), cleared };
  }
  return { mode: 'patch', changed, cleared };
}

// The bag delta as it is shown: each slot in it with its item's grade.
function gradedBagDelta(delta, gradedSlot) {
  if (!delta) return delta;
  return { ...delta, ...(delta.slots ? { slots: delta.slots.map(gradedSlot) } : {}), ...(delta.changed ? { changed: delta.changed.map(gradedSlot) } : {}) };
}

function applyBagSlotsDelta(prev, delta) {
  if (!delta) return prev ? structuredClone(prev) : null;
  if (delta.mode === 'cleared') return null;
  if (delta.mode === 'full') return structuredClone(delta.slots);
  const bySlot = new Map((prev || []).map((s) => [s.slot, structuredClone(s)]));
  for (const slot of delta.cleared || []) bySlot.delete(slot);
  for (const s of delta.changed || []) bySlot.set(s.slot, structuredClone(s));
  return [...bySlot.values()].sort((a, b) => a.slot - b.slot);
}

function diffTree(prev, curr, prefix = '') {
  const ops = [];
  if (isObj(prev) && isObj(curr)) {
    const prevKeys = Object.keys(prev);
    const currKeys = Object.keys(curr);
    if (currKeys.length === 0 && prevKeys.length > 0) {
      ops.push({ op: 'set', path: prefix, value: {}, prev: structuredClone(prev) });
      return ops;
    }
    const allKeys = new Set([...prevKeys, ...currKeys]);
    for (const k of allKeys) {
      const p = prefix ? `${prefix}.${k}` : k;
      if (!Object.hasOwn(curr, k) || curr[k] === undefined) {
        if (Object.hasOwn(prev, k) && prev[k] !== undefined) {
          ops.push({ op: 'delete', path: p, prev: structuredClone(prev[k]) });
        }
      } else if (!Object.hasOwn(prev, k) || prev[k] === undefined) {
        ops.push({ op: 'set', path: p, value: structuredClone(curr[k]) });
      } else if (isObj(prev[k]) && isObj(curr[k])) {
        ops.push(...diffTree(prev[k], curr[k], p));
      } else if (JSON.stringify(prev[k]) !== JSON.stringify(curr[k])) {
        ops.push({ op: 'set', path: p, value: structuredClone(curr[k]), prev: structuredClone(prev[k]) });
      }
    }
    return ops;
  }
  if (JSON.stringify(prev) !== JSON.stringify(curr)) {
    ops.push({ op: 'set', path: prefix, value: structuredClone(curr), prev: structuredClone(prev) });
  }
  return ops;
}

function setPathMut(root, dotPath, val) {
  const parts = dotPath.split('.');
  let cur = root;
  for (let i = 0; i < parts.length - 1; i++) {
    const k = parts[i];
    if (!isObj(cur[k])) cur[k] = {};
    cur = cur[k];
  }
  cur[parts[parts.length - 1]] = structuredClone(val);
}

function deletePathMut(root, dotPath) {
  const parts = dotPath.split('.');
  const stack = [];
  let cur = root;
  for (let i = 0; i < parts.length - 1; i++) {
    const k = parts[i];
    if (!isObj(cur[k])) return;
    stack.push([cur, k]);
    cur = cur[k];
  }
  delete cur[parts[parts.length - 1]];
}

function applyTreeOps(prevTree, ops = []) {
  const out = structuredClone(prevTree || {});
  for (const op of ops) {
    if (!op.path) continue;
    if (op.op === 'delete') deletePathMut(out, op.path);
    else if (op.op === 'set') setPathMut(out, op.path, op.value);
  }
  return out;
}

export function withHostName(report, hostName = '') {
  if (!isObj(report)) return {};
  const hostObj = report.state?.world?.host;
  if (hostName && isObj(hostObj) && !('name' in hostObj)) {
    return {
      ...report,
      state: {
        ...report.state,
        world: {
          ...report.state.world,
          host: { ...hostObj, name: hostName },
        },
      },
    };
  }
  return report;
}

// Extracts the canonical state representation of a report (exact across state.work, state.body, state.world, and recent.ended).
export function canonicalizeReportState(rawReport, { hostName = '' } = {}) {
  const report = withHostName(rawReport, hostName);
  const state = isObj(report.state) ? report.state : {};
  const work = structuredClone(isObj(state.work) ? state.work : {});

  const bodyClone = structuredClone(isObj(state.body) ? state.body : {});
  let rawBagSlots = null;
  if (isObj(bodyClone.inventory_actions) && Object.hasOwn(bodyClone.inventory_actions, 'bag_slots')) {
    rawBagSlots = bodyClone.inventory_actions.bag_slots;
    delete bodyClone.inventory_actions.bag_slots;
  }
  let tidyAsk = null;
  if (Object.hasOwn(bodyClone, 'tidy_ask')) {
    tidyAsk = bodyClone.tidy_ask ?? null;
    delete bodyClone.tidy_ask;
  }

  const worldClone = structuredClone(isObj(state.world) ? state.world : {});
  let rawTeamBase = null;
  if (isObj(worldClone.team) && Object.hasOwn(worldClone.team, 'base')) {
    rawTeamBase = worldClone.team.base;
    delete worldClone.team.base;
  }
  let rawPlaces = null;
  if (Object.hasOwn(worldClone, 'places')) {
    rawPlaces = worldClone.places;
    delete worldClone.places;
  }

  const tree = {
    body: bodyClone,
    world: worldClone,
    ...(report.recent?.ended !== undefined ? { recent_ended: structuredClone(report.recent.ended) } : {}),
  };

  const placesParsed = rawPlaces !== null ? parsePlaces(rawPlaces) : null;
  return {
    canonical: {
      work,
      bagSlots: rawBagSlots !== null ? normalizeBagSlots(rawBagSlots) : null,
      tidyAsk,
      baseStock: rawTeamBase !== null ? parseTeamBase(rawTeamBase) : null,
      places: placesParsed ? placesParsed.canonical : null,
      tree,
    },
    placesParsed,
    placesMore: report.state?.world?.places_more || null,
    rawTeamBase: Array.isArray(rawTeamBase) ? rawTeamBase : [],
  };
}

export function diffReportState(prevCanonical, currExtracted) {
  const curr = currExtracted.canonical;
  const workCleared = Object.keys(prevCanonical.work || {}).filter((k) => !Object.hasOwn(curr.work, k));
  const bagSlots = diffBagSlots(prevCanonical.bagSlots, curr.bagSlots);

  let tidyAsk = null;
  if (curr.tidyAsk !== null) {
    tidyAsk = { mode: 'present', value: structuredClone(curr.tidyAsk) };
  } else if (prevCanonical.tidyAsk !== null) {
    tidyAsk = { mode: 'cleared' };
  }

  const baseStock = diffTeamBase(prevCanonical.baseStock, curr.baseStock);
  const places = diffPlaces(prevCanonical.places, currExtracted.placesParsed, currExtracted.placesMore, currExtracted.rawTeamBase || []);
  const treeOps = diffTree(prevCanonical.tree, curr.tree, '');

  return {
    work: { current: structuredClone(curr.work), cleared: workCleared },
    bagSlots,
    tidyAsk,
    baseStock,
    places,
    treeOps,
  };
}

export function applyStateDelta(prevCanonical, delta) {
  return {
    work: structuredClone(delta.work.current),
    bagSlots: applyBagSlotsDelta(prevCanonical.bagSlots, delta.bagSlots),
    tidyAsk: delta.tidyAsk
      ? (delta.tidyAsk.mode === 'cleared' ? null : structuredClone(delta.tidyAsk.value))
      : (prevCanonical.tidyAsk ? structuredClone(prevCanonical.tidyAsk) : null),
    baseStock: applyTeamBaseDelta(prevCanonical.baseStock, delta.baseStock),
    places: applyPlacesDelta(prevCanonical.places, delta.places),
    tree: applyTreeOps(prevCanonical.tree, delta.treeOps),
  };
}

function formatTreePathLabel(p) {
  if (p.startsWith('body.')) return `state.${p}`;
  if (p.startsWith('world.')) return `state.${p}`;
  if (p === 'recent_ended' || p.startsWith('recent_ended.')) return p.replace(/^recent_ended/, 'recent.ended');
  return p;
}

function formatSlotLine(s) {
  const parts = [`[${s.slot}] ${s.item}×${s.count}`];
  if (s.variation) parts.push(`변형 ${s.variation}`);
  if (s.grade) parts.push(s.grade);
  if (s.state) parts.push(s.state);
  if (s.usable) parts.push('usable:true');
  return parts.join(' · ');
}

function parseLeadingInt(s) {
  const m = /^(\d+)/.exec(String(s || '').trim());
  return m ? Number(m[1]) : null;
}

export function renderStateDeltaSection(delta, { translate = (x) => x } = {}) {
  const tr = (x) => (typeof x === 'string' && x ? translate(x) : x);
  const lines = [];

  // 1. state.work (always shown in full because it is ~288 chars and directly governs keep/set/orders)
  lines.push(`현재 작업 상태(state.work): ${JSON.stringify(delta.work.current)}`);
  if (delta.work.cleared?.length) {
    lines.push(`해제된 작업 칸: ${delta.work.cleared.map((k) => `state.work.${k}: 없어짐(해제됨)`).join(', ')}`);
  }

  const changes = [];

  // 2. state.body & state.world & recent.ended recursive ops
  for (const op of delta.treeOps || []) {
    const label = formatTreePathLabel(op.path);
    if (op.op === 'delete') {
      if (op.path === 'body.maintain_options') {
        changes.push(`- ${label}: 이번 보고에서는 정비 선택지 표 생략(장비 내구도는 equipment·bag_slots 그대로 유효)`);
      } else if (op.path === 'body.reinforce_options') {
        changes.push(`- ${label}: 이번 보고에서는 강화 목록 생략(본 기지 안이나 수리대 가까이에서, 재료가 있는 장비가 있을 때만 실림)`);
      } else {
        changes.push(`- ${label}: 없어짐(해제됨)`);
      }
    } else if (op.path.startsWith('body.me.bag.') && typeof op.value === 'number') {
      const prevN = typeof op.prev === 'number' ? op.prev : 0;
      const d = op.value - prevN;
      changes.push(`- ${label}: ${prevN} → ${op.value} (${d >= 0 ? `+${d}` : d})`);
    } else {
      changes.push(`- ${label}: ${JSON.stringify(op.value)}`);
    }
  }

  // 3. bag_slots
  if (delta.bagSlots) {
    if (delta.bagSlots.mode === 'cleared') {
      changes.push('- state.body.inventory_actions.bag_slots: 없어짐(해제됨)');
    } else if (delta.bagSlots.mode === 'full') {
      changes.push(tr(`- state.body.inventory_actions.bag_slots(전체 갱신): ${JSON.stringify(delta.bagSlots.slots)}`));
    } else {
      if (delta.bagSlots.changed.length) {
        changes.push(tr(`- 가방 슬롯 변경(bag_slots): ${delta.bagSlots.changed.map(formatSlotLine).join(' / ')}`));
      }
      if (delta.bagSlots.cleared.length) {
        changes.push(`- 비워진 가방 슬롯(bag_slots): 슬롯 ${delta.bagSlots.cleared.join(', ')} 비워짐(없어짐)`);
      }
    }
  }

  // 4. tidy_ask (full unit whenever present because u-numbers reassign every report)
  if (delta.tidyAsk) {
    if (delta.tidyAsk.mode === 'cleared') {
      changes.push('- state.body.tidy_ask: 없어짐(해제됨)');
    } else {
      changes.push(tr(`- state.body.tidy_ask(이번 보고 번호 기준 전체): ${JSON.stringify(delta.tidyAsk.value)}`));
    }
  }

  // 5. team.base (per-item chest stock diff + facilities; diffed on raw ObjectIDs, translated on display)
  if (delta.baseStock) {
    if (delta.baseStock.mode === 'cleared') {
      changes.push('- state.world.team.base: 없어짐(해제됨)');
    } else if (delta.baseStock.mode === 'full') {
      const v = delta.baseStock.value;
      if (v.facilities.length) changes.push(tr(`- 기지 시설·상자 현황: ${JSON.stringify(v.facilities)}`));
      for (const k of v.summaryOrder) {
        const s = v.summaries[k];
        const parts = [...Object.entries(s.items).map(([it, cnt]) => `${it} ${cnt}`), ...(s.notes || [])];
        changes.push(tr(`- ${s.header} ${parts.join('·')}`.trimEnd()));
      }
    } else {
      if (delta.baseStock.facilities) {
        changes.push(tr(`- 기지 시설·상자 현황 갱신: ${JSON.stringify(delta.baseStock.facilities)}`));
      }
      for (const k of delta.baseStock.clearedSummaries || []) {
        changes.push(tr(`- 기지 상자 합계(${k}): 없어짐(해제됨)`));
      }
      for (const [k, sd] of Object.entries(delta.baseStock.summaryDiffs || {})) {
        if (sd.mode === 'full') {
          const parts = [...Object.entries(sd.items).map(([it, cnt]) => `${it} ${cnt}`), ...(sd.notes || [])];
          changes.push(tr(`- 기지 상자 합계(${k} 새로 읽음): ${sd.header} ${parts.join('·')}`.trimEnd()));
        } else {
          const itemParts = [];
          for (const [it, cnt] of Object.entries(sd.upserted || {})) {
            const prevCnt = sd.prevCounts?.[it];
            const cn = parseLeadingInt(cnt);
            const pn = prevCnt !== undefined ? parseLeadingInt(prevCnt) : null;
            if (prevCnt === undefined) itemParts.push(`${it}: 0 → ${cnt} (새로 들어옴)`);
            else if (cn !== null && pn !== null && String(cn) === cnt && String(pn) === prevCnt) {
              const d = cn - pn;
              itemParts.push(`${it}: ${prevCnt} → ${cnt} (${d >= 0 ? `+${d}` : d})`);
            } else {
              itemParts.push(`${it}: ${prevCnt} → ${cnt}`);
            }
          }
          for (const it of sd.removed || []) {
            const prevCnt = sd.prevCounts?.[it] ?? '?';
            itemParts.push(sd.scopeShrank
              ? `${it}: ${prevCnt} → 합계 미포함(일부 상자 미열람·길막힘 변동)`
              : `${it}: ${prevCnt} → 0 (없어짐)`);
          }
          if (sd.notes?.length) itemParts.push(`비고: ${sd.notes.join(' · ')}`);
          else if (sd.notesCleared) itemParts.push('비고: 미확인·빈 상자 비고 해소');
          const headNote = sd.header ? ` (${sd.header})` : '';
          if (itemParts.length) {
            changes.push(tr(`- 기지 상자 품목 수량 변화[${k}]${headNote}: ${itemParts.join(', ')}`));
          } else if (sd.header) {
            changes.push(tr(`- 기지 상자 상태[${k}]: ${sd.header}`));
          }
        }
      }
    }
  }

  for (const line of delta.baseGrades || []) changes.push(`- ${line}`);

  // 6. places (coordinate-keyed on raw ObjectIDs, translated on display)
  if (delta.places) {
    if (delta.places.mode === 'cleared') {
      changes.push('- state.world.places: 없어짐(해제됨)');
    } else if (delta.places.mode === 'full') {
      const rawList = Object.values(delta.places.rawLines || {});
      changes.push(tr(`- state.world.places: ${JSON.stringify([...rawList, ...(delta.places.value.summaries || [])])}`));
    } else {
      const addedOrUpdated = Object.entries(delta.places.upsertedRaw || {});
      if (addedOrUpdated.length) {
        const reobsSet = new Set(delta.places.reobserved || []);
        const formatted = addedOrUpdated.map(([k, line]) => (reobsSet.has(k) ? `${line} [직접 재관측]` : line));
        changes.push(tr(`- 새로 보이거나 갱신된 장소(places): ${formatted.join(' / ')}`));
      }
      if (delta.places.removed?.length) {
        changes.push(tr(`- 사라진 장소(places): ${delta.places.removed.map((k) => `${k}: 없어짐(해제됨)`).join(', ')}`));
      }
      if (delta.places.promotedToBase?.length) {
        changes.push(tr(`- 공용 기지 시설·상자(team.base)로 편입된 장소: ${delta.places.promotedToBase.join(', ')}`));
      }
      if (delta.places.pushedOut?.length) {
        changes.push(tr(`- 가까운 표시 목록 밖으로 밀려난 항목(소멸 아님, 기억 검색 가능): ${delta.places.pushedOut.join(', ')}`));
      }
      if (delta.places.summaries) {
        changes.push(tr(`- 장소 생략 요약 갱신: ${delta.places.summaries.join(' / ')}`));
      }
    }
  }

  if (changes.length) {
    lines.push('직전 보고 대비 달라진 상태(언급되지 않은 상태 칸은 직전 값 그대로):');
    lines.push(...changes);
  } else {
    lines.push('직전 보고 대비 달라진 상태: state.work 외 다른 상태 칸 변화 없음.');
  }
  return lines.join('\n');
}

// Extracts timeline fingerprints to detect unsettled timeline redeliveries.
function timelineFingerprints(timeline = []) {
  const out = new Set();
  for (const ev of Array.isArray(timeline) ? timeline : []) {
    if (!isObj(ev)) continue;
    if (ev.kind === 'chat' && Number.isInteger(ev.id)) out.add(`chat:${ev.id}`);
    else if (ev.kind === 'fight' && Number.isInteger(ev.id)) out.add(`fight:${ev.id}`);
    else if (ev.kind === 'down' && Number.isInteger(ev.id)) out.add(`down:${ev.id}`);
    else if (ev.kind === 'event' && Number.isInteger(ev.seq)) out.add(`seq:${ev.seq}`);
  }
  return out;
}

// Checks how the mod actually settled the immediately preceding accepted decision.
export function settlePendingDecision(pending, report, prevTimelineIds = []) {
  const tl = Array.isArray(report?.timeline) ? report.timeline : [];
  const currIds = timelineFingerprints(tl);
  const prevSet = new Set(prevTimelineIds || []);
  let overlapCount = 0;
  for (const id of currIds) if (prevSet.has(id)) overlapCount++;
  const redelivered = overlapCount > 0;

  if (!pending || !Number.isInteger(pending.reportId)) {
    return { status: 'none', notice: '', redelivered, timelineIds: [...currIds] };
  }

  const myDec = tl.find((ev) => ev?.kind === 'my_decision' && ev.report === pending.reportId);
  if (myDec) {
    const effects = Array.isArray(myDec.effects) ? myDec.effects : [];
    const partials = effects.filter((e) => e?.kind === 'answer_partial_rejected').map((e) => e.detail).filter(Boolean);
    const dropped = effects.filter((e) => e?.kind === 'plan_dropped').map((e) => e.detail || '일부 단계 제외').filter(Boolean);
    if (partials.length) {
      const noStepsTaken = partials.some((d) => typeof d === 'string' && d.includes('계획을 받지 않음'));
      // C# RefusedNote appends '직전 say는 채팅에 나가지 않음' exclusively when dropRetrySay suppressed the plan's own say;
      // prefer that authoritative C# marker so unrelated automated SayFor notices in timeline cannot hide it.
      const sayUnsent = partials.some((d) => typeof d === 'string' && d.includes('직전 say는 채팅에 나가지 않음'));
      const headPhrase = noStepsTaken
        ? (report?.wake?.trigger === 'retry' ? '계획이 현장에서 채택되지 않아 즉시 다시 묻는다' : '계획이 현장에서 채택되지 않음')
        : '일부가 현장에서 거절됨';
      return {
        status: 'partial_rejected',
        detail: partials.join('; '),
        notice: `[직전 답 정산] 보고 #${pending.reportId} 답 중 ${headPhrase}: ${partials.join('; ')}${sayUnsent ? ' (직전 답의 say는 채팅에 나가지 않았으므로 최종 발화는 이번 답에 적는다).' : ' (적용된 내용은 아래 timeline의 my_decision 확인).'}`,
        redelivered,
        timelineIds: [...currIds],
      };
    }
    if (dropped.length) {
      return { status: 'plan_dropped', detail: dropped.join('; '), notice: '', redelivered, timelineIds: [...currIds] };
    }
    return { status: 'applied', notice: '', redelivered, timelineIds: [...currIds] };
  }

  const rej = tl.find((ev) => ev?.kind === 'answer_rejected' && (ev.report === pending.reportId || (ev.report == null && report?.wake?.trigger === 'retry')));
  if (rej) {
    return {
      status: 'rejected',
      detail: str(rej.reason),
      notice: `[직전 답 정산] 보고 #${pending.reportId}에 보낸 앞선 답은 거절되어 적용되지 않았다(${str(rej.reason) || 'timeline의 answer_rejected 참고'}).`,
      redelivered,
      timelineIds: [...currIds],
    };
  }

  // Silent drop by AIPlanner.cs when goal/situation changed before the reply arrived.
  return {
    status: 'dropped_stale',
    notice: `[직전 답 정산] 보고 #${pending.reportId}에 보낸 앞선 답(${pending.summary || pending.decision})은 그사이 현장 상태가 바뀌어 게임에 적용되지 않았고, 말(say)·협동·지시 변경도 전달되지 않았다.`,
    redelivered,
    timelineIds: [...currIds],
  };
}

function summarizeDecision(answer) {
  if (!isObj(answer)) return '없음';
  const parts = [str(answer.decision) || '?'];
  if (answer.decision === 'set') {
    if (Array.isArray(answer.plan) && answer.plan.length) {
      parts.push(answer.plan.map((s) => `${s?.do || '?'}${s?.item ? `:${s.item}` : ''}${s?.mode ? `(${s.mode})` : ''}`).join('→'));
    } else if (isObj(answer.goal)) {
      parts.push(`${answer.goal.do || '?'}${answer.goal.item ? `:${answer.goal.item}` : ''}${answer.goal.mode ? `(${answer.goal.mode})` : ''}`);
    }
  }
  if (str(answer.say)) parts.push(`say:"${cut(answer.say, 45)}"`);
  return parts.join(' ');
}

export const MOVE_GOAL_DOS = new Set(['explore', 'goto', 'follow', 'hunt', 'recover_grave', 'home']);
const MOVE_REPORT_TRIGGERS = new Set(['periodic', 'action_replan']);

function formatMovePoint(base, xy) {
  const b = bearingFromBase(base, xy[0], xy[1]);
  if (b.dist === 0) return `기준점 0칸 (${xy[0]},${xy[1]})`;
  return `${b.dir}(${b.angle}°) ${b.dist}칸 (${xy[0]},${xy[1]})`;
}

export function updateMoveTrack(prevTrack, {
  report = null,
  stock = null,
  goal = null,
  goalRev = null,
  joinSess = '',
  sessionEndId = 0,
  prevJoinSess = undefined,
  prevSessionEndId = undefined,
  prevRawState = null,
} = {}) {
  const hasPrevBoundary = prevTrack != null || prevJoinSess !== undefined || prevSessionEndId !== undefined;
  const effPrevJoin = prevTrack?.join_sess !== undefined ? prevTrack.join_sess : (prevJoinSess ?? '');
  const effPrevEndId = prevTrack?.last_session_end_id !== undefined ? prevTrack.last_session_end_id : prevSessionEndId;
  const joinChanged = hasPrevBoundary && (
    (Boolean(effPrevJoin || joinSess) && effPrevJoin !== joinSess)
    || (effPrevEndId !== undefined && effPrevEndId !== null && effPrevEndId !== sessionEndId)
  );
  const cleanPrev = joinChanged ? null : (isObj(prevTrack) ? prevTrack : null);
  const prevSameJoinXY = joinChanged
    ? null
    : ((Array.isArray(cleanPrev?.last_xy) && cleanPrev.last_xy.length === 2 ? [cleanPrev.last_xy[0], cleanPrev.last_xy[1]] : null)
      || parseTileXY(prevRawState?.state?.body?.me?.tile));

  const currXY = parseTileXY(report?.state?.body?.me?.tile);
  const g = goal?.known ? goal : null;
  const goalDo = g ? str(g.now?.do || g.plan_now?.do).toLowerCase() : '';
  const isMoveGoal = MOVE_GOAL_DOS.has(goalDo);
  const trig = str(report?.wake?.trigger);

  if (!currXY) {
    return {
      nextTrack: {
        join_sess: joinSess || '',
        last_session_end_id: sessionEndId ?? 0,
        last_xy: prevSameJoinXY,
        active: isMoveGoal ? (cleanPrev?.active ? structuredClone(cleanPrev.active) : null) : null,
      },
      line: '',
    };
  }

  if (!isMoveGoal) {
    return {
      nextTrack: {
        join_sess: joinSess || '',
        last_session_end_id: sessionEndId ?? 0,
        last_xy: [currXY[0], currXY[1]],
        active: null,
      },
      line: '',
    };
  }

  const base = extractReportBase(report, stock);
  const normGoalRev = Number.isInteger(goalRev) ? goalRev : null;
  const prevActive = isObj(cleanPrev?.active) ? cleanPrev.active : null;
  const sameGoalRun = Boolean(
    prevActive
    && prevActive.do === goalDo
    && prevActive.goal_rev === normGoalRev
    && Array.isArray(prevActive.start) && prevActive.start.length === 2
    && Array.isArray(prevActive.max) && prevActive.max.length === 2,
  );

  const startXY = sameGoalRun
    ? [prevActive.start[0], prevActive.start[1]]
    : (prevSameJoinXY ? [prevSameJoinXY[0], prevSameJoinXY[1]] : [currXY[0], currXY[1]]);
  const comparePrevXY = sameGoalRun && Array.isArray(prevActive.prev) && prevActive.prev.length === 2
    ? [prevActive.prev[0], prevActive.prev[1]]
    : [startXY[0], startXY[1]];

  const hypotOf = (pt) => Math.hypot(pt[0] - base.x, pt[1] - base.y);
  const baseChanged = sameGoalRun && (
    !Array.isArray(prevActive.base)
    || prevActive.base.length !== 2
    || prevActive.base[0] !== base.x
    || prevActive.base[1] !== base.y
  );
  const maxCandidates = sameGoalRun
    ? (baseChanged
      ? [startXY, prevActive.max, ...(Array.isArray(prevActive.prev) && prevActive.prev.length === 2 ? [prevActive.prev] : []), currXY]
      : [startXY, prevActive.max, currXY])
    : [startXY, currXY];
  let maxXY = [maxCandidates[0][0], maxCandidates[0][1]];
  let maxDist = hypotOf(maxXY);
  for (let i = 1; i < maxCandidates.length; i++) {
    const cand = maxCandidates[i];
    const d = hypotOf(cand);
    if (d > maxDist) {
      maxXY = [cand[0], cand[1]];
      maxDist = d;
    }
  }

  const goalWhere = str(report?.state?.work?.goal_now?.where || g.now?.where || g.plan_now?.where);
  let goalTargetKey = '';
  let goalTargetXY = null;
  let goalDistNow = null;
  if (goalDo === 'home') {
    goalTargetXY = [base.x, base.y];
    goalTargetKey = `home:${base.x},${base.y}`;
    goalDistNow = Math.round(Math.hypot(currXY[0] - base.x, currXY[1] - base.y));
  } else if (goalDo === 'goto' || goalDo === 'recover_grave' || goalDo === 'hunt') {
    const bm = goalDo === 'hunt' ? /^boss:([^@\s]+)/i.exec(goalWhere) : null;
    const isMobileBoss = Boolean(bm && MOBILE_BOSS_IDS.has(bm[1].toLowerCase()));
    if (!isMobileBoss) {
      const targetXY = extractGoalCoord(goalWhere, base);
      if (targetXY) {
        goalTargetXY = targetXY;
        goalTargetKey = `xy:${targetXY[0]},${targetXY[1]}`;
        goalDistNow = Math.round(Math.hypot(currXY[0] - targetXY[0], currXY[1] - targetXY[1]));
      }
    }
  } else if (goalDo === 'follow') {
    const host = isObj(report?.state?.world?.host) ? report.state.world.host : null;
    const hostName = str(host?.name);
    const followsHost = !goalWhere || goalWhere.toLowerCase() === 'host' || (hostName && goalWhere === hostName);
    if (followsHost && host?.in_world === true && Number.isFinite(host.distance)) {
      goalTargetKey = 'host';
      goalDistNow = Math.round(host.distance);
    }
  }

  let goalDistStart = null;
  let goalDistMin = null;
  let goalDistComparePrev = null;
  if (goalTargetKey && goalDistNow !== null) {
    const sameGoalTarget = sameGoalRun
      && prevActive.goal_target === goalTargetKey
      && Number.isFinite(prevActive.goal_dist_start)
      && Number.isFinite(prevActive.goal_dist_min);
    if (sameGoalTarget) {
      goalDistStart = prevActive.goal_dist_start;
      goalDistMin = Math.min(prevActive.goal_dist_min, goalDistNow);
      goalDistComparePrev = Number.isFinite(prevActive.goal_dist_prev) ? prevActive.goal_dist_prev : goalDistStart;
    } else {
      goalDistStart = goalTargetXY
        ? Math.round(Math.hypot(startXY[0] - goalTargetXY[0], startXY[1] - goalTargetXY[1]))
        : goalDistNow;
      goalDistMin = Math.min(goalDistStart, goalDistNow);
      goalDistComparePrev = goalDistStart;
    }
  }

  let line = '';
  if (MOVE_REPORT_TRIGGERS.has(trig)) {
    const currB = bearingFromBase(base, currXY[0], currXY[1]);
    const prevB = bearingFromBase(base, comparePrevXY[0], comparePrevXY[1]);
    const distDiff = currB.dist - prevB.dist;
    const stepDisp = Math.round(Math.hypot(currXY[0] - comparePrevXY[0], currXY[1] - comparePrevXY[1]));
    const deltaWords = distDiff < 0
      ? `직전 보고보다 기준점 쪽으로 ${Math.abs(distDiff)}칸 가까워짐`
      : distDiff > 0
        ? `직전 보고보다 기준점에서 ${distDiff}칸 멀어짐`
        : '직전 보고와 기준점 거리 같음';
    const baseName = base.main ? '본 기지' : '코어';
    line = `- 이동 경로 관측(기준: ${baseName} (${base.x},${base.y})): 목표 시작 ${formatMovePoint(base, startXY)} → 최대 도달 ${formatMovePoint(base, maxXY)} → 현재 ${formatMovePoint(base, currXY)} (${deltaWords}, 위치 변위 ${stepDisp}칸)`;
    if (goalTargetKey && goalDistNow !== null) {
      const goalDiff = goalDistNow - goalDistComparePrev;
      const goalDeltaWords = goalDiff < 0
        ? `직전 보고보다 목표에 ${Math.abs(goalDiff)}칸 가까워짐`
        : goalDiff > 0
          ? `직전 보고보다 목표에서 ${goalDiff}칸 멀어짐`
          : '직전 보고와 목표 거리 같음';
      line += `; 목표까지 남은 거리: 시작 ${goalDistStart}칸 → 최소 ${goalDistMin}칸 → 현재 ${goalDistNow}칸 (${goalDeltaWords})`;
    }
  }

  const nextTrack = {
    join_sess: joinSess || '',
    last_session_end_id: sessionEndId ?? 0,
    last_xy: [currXY[0], currXY[1]],
    active: {
      goal_rev: normGoalRev,
      do: goalDo,
      base: [base.x, base.y],
      start: startXY,
      max: maxXY,
      prev: [currXY[0], currXY[1]],
      ...(goalTargetKey && goalDistNow !== null ? {
        goal_target: goalTargetKey,
        goal_dist_start: goalDistStart,
        goal_dist_min: goalDistMin,
        goal_dist_prev: goalDistNow,
      } : {}),
    },
  };
  return { nextTrack, line };
}

export function renderSurfaceStrategyBlock(stratIn, { isFirstTurn = false, prevStratVersion = null } = {}) {
  if (!stratIn?.active) return '';
  const baseBlock = str(stratIn.block);
  if (isFirstTurn) {
    const pLine = str(stratIn.pausedLine);
    if (baseBlock && pLine) return `${baseBlock}\n${pLine}`;
    if (baseBlock) return baseBlock;
    if (pLine) return `심층 생각:\n${pLine}`;
    return '';
  }
  if (!baseBlock) return '';
  const changed = prevStratVersion !== stratIn.version;
  if (changed) return `[방금 심층 생각이 새로 정리됨]\n${baseBlock}`;
  return str(stratIn.compactBlock);
}

export function surfaceAssistantMessage(reply, precisionTacticReady) {
  const content = String(reply.text || '').trim();
  if (!precisionTacticReady) {
    const answer = firstJson(content);
    if (answer && Object.hasOwn(answer, 'tactic')) {
      delete answer.tactic;
      // Gemini replays parts in preference to content. Keep only the cleaned answer.
      return { role: 'assistant', content: JSON.stringify(answer) };
    }
  }
  return { role: 'assistant', content,
    ...(Array.isArray(reply.raw_parts) && reply.raw_parts.length ? { parts: reply.raw_parts } : {}) };
}

export function createSurfaceMultiturn({
  root,
  logsDir = null,
  home,
  cfg = {},
  table = null,
  briefRaw = '',
  now = () => Date.now(),
}) {
  const split = splitBrief(briefRaw);
  const bootId = crypto.randomUUID();
  // Tracks whether each pk was active on the immediately preceding /v1/plan call to detect OFF -> ON transitions.
  const activeLastCall = new Map();
  const forceRotateNext = new Set();

  const sCfg = () => (isObj(cfg?.surfaceMultiturn) ? cfg.surfaceMultiturn : {});

  function isOn(member, wayOverride = null) {
    if (logsDir && fs.existsSync(path.join(logsDir, MARK_OFF))) return false;
    const markOn = !!(logsDir && fs.existsSync(path.join(logsDir, MARK_ON)));
    const u = cfg?.surfaceMultiturn;
    if (!markOn && (u === false || u?.on === false)) return false;
    const members = Array.isArray(u?.members) ? u.members : DEFAULT_SURFACE_MEMBERS;
    if (!members.includes(member)) return false;
    const way = wayOverride || table?.characters?.[member]?.way || 'claude-cli';
    return SUPPORTED_WAYS.has(way);
  }

  const sessionPath = (world, member) => path.join(root, world, member, SESSION_FILE);
  const workDirOf = (world, member) => path.join(home, 'surface-work', `${world}-${String(member).replace(/[^A-Za-z0-9_-]/g, '-')}`);

  function noteOffCall(world, member) {
    if (!WORLD_RE.test(String(world || ''))) return;
    activeLastCall.set(`${world}/${member}`, false);
  }

  // The conversation the next /v1/plan call of a member goes into: the stored session, the system prompt, and why a new one
  // starts (rotateReason; '': the stored one goes on).
  function sessionFor({ precisionTacticReady, body, member, memberName, way, sw = { cut: true, facts: true }, itemNames = null, stratIn = null, joinSess = '', sessionEndId = 0 }) {
    const world = String(body?.world || '');
    const pk = `${world}/${member}`;
    const tMs = now();
    const sFile = WORLD_RE.test(world) ? sessionPath(world, member) : null;
    const prev = sFile ? readJsonOr(sFile, null) : null;

    const stratSystemTail = stratIn?.active ? (str(stratIn.systemTail) || DEFAULT_STRAT_SYSTEM_TAIL) : '';
    const system = buildSurfaceSystemBrief(split, { name: memberName, sw, itemNames, stratSystemTail, precisionTacticReady });
    const sysHash = crypto.createHash('sha256').update(system).digest('hex').slice(0, 8);

    const cacheTtl = sCfg().cacheTtl === '1h' ? '1h' : '5m';
    const ttlGuardMs = (way === 'openai-api' || way === 'gemini-api')
      ? THIRTY_MIN_GUARD_MS
      : (cacheTtl === '1h' ? ONE_HOUR_GUARD_MS : FIVE_MIN_GUARD_MS);
    const maxTokens = Number(sCfg().maxContextTokens) > 0 ? Number(sCfg().maxContextTokens) : DEFAULT_MAX_CONTEXT_TOKENS;
    const maxTurns = Number(sCfg().maxTurns) > 0 ? Number(sCfg().maxTurns) : DEFAULT_MAX_TURNS;

    const trig = body?.report?.wake?.trigger || 'unknown';
    const wasOff = activeLastCall.get(pk) === false;
    const currStratId = stratIn?.active ? (stratIn.briefId || null) : null;
    const stratGoalChanged = Boolean((currStratId || prev?.last_strat_id) && prev?.last_strat_id !== currStratId);

    let rotateReason = '';
    if (!prev || !prev.valid) rotateReason = prev ? (prev.invalid_reason || 'prev_invalid') : 'initial';
    else if (forceRotateNext.has(pk)) rotateReason = 'write_error_recovery';
    else if (prev.boot_id !== bootId) rotateReason = 'bridge_restarted';
    else if (wasOff) rotateReason = 'switch_reenabled';
    else if (trig === 'auto_on') rotateReason = 'auto_on_rejoin';
    else if (prev.last_session_end_id !== undefined && prev.last_session_end_id !== sessionEndId) rotateReason = 'session_end_boundary';
    else if (prev.rotate_next) rotateReason = prev.rotate_reason || 'scheduled_rotate';
    else if (prev.way !== way) rotateReason = 'way_changed';
    else if (joinSess && prev.join_sess && prev.join_sess !== joinSess) rotateReason = 'join_sess_changed';
    else if (stratGoalChanged) rotateReason = 'strategy_goal_changed';
    else if (prev.sys_hash !== sysHash) rotateReason = 'sys_hash_changed';
    else if (isCliWay(way) && !prev.cli_session_id) rotateReason = 'missing_cli_session';
    else if (isApiWay(way) && (!Array.isArray(prev.api_messages) || !prev.api_messages.length)) rotateReason = 'missing_api_history';
    else if ((prev.last_context_tokens || 0) >= maxTokens) rotateReason = 'max_context_tokens';
    else if ((prev.turn_count || 0) >= maxTurns) rotateReason = 'max_turns';
    else if (prev.last_call_ms && (tMs - prev.last_call_ms >= ttlGuardMs)) rotateReason = 'cache_ttl_expired';
    else if (!prev.prev_canonical) rotateReason = 'missing_canonical_state';
    return { world, pk, tMs, prev, wasOff, system, sysHash, cacheTtl, trig, currStratId, rotateReason };
  }

  // Prepares the fixed system prompt and Turn 1 baseline or Turn N delta for one /v1/plan request. held: what the conversation
  // holds before this turn (recall-loop.mjs contextMeter) — the tokens of its last call, the system text among them, or that text's
  // characters when none are known.
  function prepareTurn({
    precisionTacticReady = false,
    body,
    member,
    memberName,
    way,
    hostName = '',
    nowSec,
    sw = { cut: true, facts: true },
    cutForced = new Map(),
    itemNames = null,
    stock = null,
    goal = null,
    externalMoveTrack = null,
    prefetched = '',
    searchNote = '',
    facts = '',
    stratIn = null,
    lasting = '',
    joinSess = '',
    sessionEndId = 0,
  }) {
    const { world, pk, tMs, prev, wasOff, system, sysHash, cacheTtl, trig, currStratId, rotateReason } = sessionFor({ precisionTacticReady, body, member, memberName, way, sw, itemNames, stratIn, joinSess, sessionEndId });
    const rawReport = withHostName(body?.report || {}, hostName);

    const currExtracted = canonicalizeReportState(rawReport, { hostName });
    const settlement = settlePendingDecision(prev?.pending_decision || null, rawReport, prev?.last_timeline_ids || []);
    const baseMoveTrack = (wasOff && isObj(externalMoveTrack))
      ? externalMoveTrack
      : (prev?.move_track || (isObj(externalMoveTrack) ? externalMoveTrack : null));
    const moveRes = updateMoveTrack(baseMoveTrack, {
      report: rawReport,
      stock,
      goal,
      goalRev: body?.goal_rev,
      joinSess,
      sessionEndId,
      prevJoinSess: baseMoveTrack?.join_sess ?? prev?.join_sess,
      prevSessionEndId: baseMoveTrack?.last_session_end_id ?? prev?.last_session_end_id,
      prevRawState: prev?.prev_raw_state || null,
    });
    const effectiveFacts = [facts, moveRes.line].filter(Boolean).join('\n');

    const protectedNames = itemNames?.enabled
      ? new Set([...itemNames.protectedNames(rawReport), hostName, memberName].filter(Boolean))
      : null;
    const trText = (txt, protectQuotes = true) => (itemNames?.enabled && txt
      ? itemNames.translateText(txt, { protectedNames, protectQuotes })
      : txt);
    const trReport = (rep, baseLines = []) => (itemNames?.enabled && rep
      ? itemNames.translateReport(rep, { protectedNames, baseLines })
      : rep);
    // The base chests' grades as this conversation has been told them: from none in a new one, as before while the stock is not known.
    const toldGrades = (!rotateReason && prev.base_grades) || {};
    const baseGrades = currExtracted.canonical.baseStock ? itemNames?.baseGrades(stock) || toldGrades : {};

    const timeText = clockAbs(Math.floor(nowSec > 0 ? nowSec : tMs / 1000), true);
    const bearingLine = renderBearingFactLine({
      report: rawReport,
      stock,
      goal,
      stratBrief: stratIn?.active ? (stratIn.brief || null) : null,
    });

    // Clean full reset: keep report.state 100% uncut so Turn 1 baseline state matches currCanonical byte-for-byte,
    // while allowing cutReport to cap oversized historical recent.* lists.
    const buildBaselineTurnText = () => {
      const cutRes = sw.cut !== false
        ? cutReport(rawReport, { forced: cutForced, skipNames: [hostName, memberName] })
        : { report: rawReport };
      const baselineReport = {
        ...cutRes.report,
        state: rawReport.state,
      };
      const headNotice = bearingLine
        ? `[보고 시각: ${timeText} · 계기: ${trig} · 세션 기준 보고]\n${bearingLine}`
        : `[보고 시각: ${timeText} · 계기: ${trig} · 세션 기준 보고]`;
      const stratBlock = renderSurfaceStrategyBlock(stratIn, { isFirstTurn: true, prevStratVersion: null });
      const displayBody = { ...body, report: trReport(baselineReport, itemNames?.baseGradeLines({}, baseGrades)) };
      const topLead = stratIn?.active && stratBlock
        ? `${trText(stratBlock)}\n\n${trText(headNotice, false)}`
        : trText(headNotice, false);
      const baseParts = {
        lead: topLead,
        numberLast: true,
        prefetched: trText(prefetched),
        searchNote: trText(searchNote),
        facts: trText(effectiveFacts),
        strategy: stratIn?.active ? '' : trText(stratBlock),
        lasting: stratIn?.active ? '' : lasting,
      };
      return reportTurn(displayBody, baseParts);
    };

    const isFresh = !!rotateReason;
    let turnText = '';
    let stateDelta = null;
    if (isFresh) {
      turnText = buildBaselineTurnText();
    } else {
      stateDelta = diffReportState(prev.prev_canonical, currExtracted);
      // Keep baseStock, places, bagSlots, and tidyAsk diffed on collision-free raw ObjectIDs (preserving @x,y coordinates
      // and multi-word Korean items like 구리 주괴 vs 구리 광석), while translating work & treeOps structurally via translateReport
      // so host_orders.text, coop, avoid, and goal_ground terrain names keep Turn 1's exact protection rules.
      let displayDelta = stateDelta;
      if (itemNames?.enabled && prev.prev_raw_state) {
        const prevDisp = canonicalizeReportState(trReport(prev.prev_raw_state), { hostName }).canonical;
        const currDisp = canonicalizeReportState(trReport(rawReport), { hostName }).canonical;
        displayDelta = {
          ...stateDelta,
          work: { current: currDisp.work, cleared: stateDelta.work.cleared },
          treeOps: diffTree(prevDisp.tree, currDisp.tree, ''),
          bagSlots: gradedBagDelta(stateDelta.bagSlots, itemNames.gradedSlot),
          baseGrades: currExtracted.canonical.baseStock ? itemNames.baseGradeLines(toldGrades, baseGrades) : [],
        };
      }
      const deltaStateText = renderStateDeltaSection(displayDelta, {
        translate: (s) => trText(s, false),
      });
      const stratBlock = renderSurfaceStrategyBlock(stratIn, {
        isFirstTurn: false,
        prevStratVersion: prev.last_strat_version || null,
      });

      const gear = rawReport.state?.body?.tidy_ask?.gear;
      const tidyLine = Array.isArray(gear) && gear.length
        ? '이번 보고에 tidy_ask가 있으니 답에 "gear"(tidy_ask.gear의 u번호마다 keep|share|unused)도 넣는다.'
        : '';

      const headLines = [
        `[보고 시각: ${timeText} · 계기: ${trig} · 증분 턴 ${(prev.turn_count || 1) + 1}]`,
        ...(prev.adopt_notice ? [prev.adopt_notice] : []),
        ...(settlement.notice ? [settlement.notice] : []),
        ...(settlement.redelivered ? ['[직전 미정산 구간의 사건 재전달 포함]'] : []),
        ...(bearingLine ? [bearingLine] : []),
      ];

      const rawTimeline = Array.isArray(rawReport.timeline) ? rawReport.timeline : [];
      const displayTimeline = itemNames?.enabled
        ? (trReport({ timeline: rawTimeline })?.timeline ?? rawTimeline)
        : rawTimeline;

      const sections = [
        trText(headLines.join('\n'), false),
        ...(stratIn?.active && stratBlock ? [trText(stratBlock)] : []),
        `이번 구간 사건(timeline JSON, ${displayTimeline.length}건):\n${JSON.stringify(displayTimeline)}`,
        deltaStateText,
        ...(effectiveFacts ? [trText(effectiveFacts)] : []),
        ...(prefetched ? [trText(prefetched)] : []),
        ...(searchNote ? [trText(searchNote)] : []),
        ...(!stratIn?.active && stratBlock ? [trText(stratBlock)] : []),
        ...(!stratIn?.active && lasting ? [lasting] : []),
        `보고 번호 ${body.report_id}, 목표 수정 번호 ${body.goal_rev}.\n답은 JSON 하나만. "for"에는 {"report": ${body.report_id}, "goal_rev": ${body.goal_rev}}를 그대로 넣는다.${tidyLine ? `\n${tidyLine}` : ''}`,
      ];
      turnText = sections.join('\n\n');
    }

    const prevContextTokens = !isFresh && Number(prev?.last_context_tokens) > 0 ? prev.last_context_tokens : 0;
    const surfaceSessionId = isFresh ? crypto.randomUUID() : (prev?.surface_session_id || crypto.randomUUID());
    const recoverySessionId = crypto.randomUUID();
    return {
      pk,
      world,
      member,
      way,
      cacheTtl,
      system,
      sysHash,
      turn: turnText,
      isDelta: !isFresh,
      rotated: !!(isFresh && prev),
      rotateReason: isFresh ? rotateReason : null,
      turnIdx: isFresh ? 1 : ((prev?.turn_count || 1) + 1),
      surfaceSessionId,
      recoverySessionId,
      sessionTag: `surface:${surfaceSessionId}`,
      recoverySessionTag: `surface:${recoverySessionId}`,
      workDir: WORLD_RE.test(world) ? workDirOf(world, member) : null,
      resumeId: isFresh ? '' : (prev?.cli_session_id || ''),
      priorApiMessages: isFresh ? [] : structuredClone(prev?.api_messages || []),
      prevCliCostUsd: (!isFresh && typeof prev?.last_cli_cost_usd === 'number') ? prev.last_cli_cost_usd : 0,
      prevContextTokens,
      held: { tokens: prevContextTokens, chars: prevContextTokens ? 0 : system.length },
      currCanonical: currExtracted.canonical,
      currRawState: { state: rawReport.state, ...(rawReport.recent?.ended !== undefined ? { recent: { ended: rawReport.recent.ended } } : {}) },
      moveTrack: moveRes.nextTrack,
      baseGrades,
      stateDelta,
      settlement,
      joinSess,
      sessionEndId,
      stratId: currStratId,
      stratVersion: stratIn?.version || null,
      timeText,
      trigger: trig,
      rebuildFreshBaseline: () => buildBaselineTurnText(),
    };
  }

  // Persists or invalidates the surface session at the end of /v1/plan.
  function finishTurn(prep, {
    ok,
    accepted,
    answer = null,
    cliSessionId = null,
    apiMessages = null,
    lastCallUsage = null,
    recoveredFresh = false,
    anyCallFailed = false,
    reaskFellBackToFirst = false,
    reaskSayDiscarded = false,
    peerFailRecheckShown = false,
    aborted = false,
    report = null,
  } = {}) {
    if (!WORLD_RE.test(prep.world)) return null;
    activeLastCall.set(prep.pk, true);
    const sFile = sessionPath(prep.world, prep.member);
    const tMs = now();

    const baseCliCost = recoveredFresh ? 0 : prep.prevCliCostUsd;
    const rawCliCost = typeof lastCallUsage?.cost_usd === 'number' ? lastCallUsage.cost_usd : null;
    const deltaCostUsd = rawCliCost !== null
      ? Math.max(0, Number((rawCliCost - baseCliCost).toFixed(6)))
      : null;

    if (!ok || aborted) {
      const invalidState = {
        v: 1,
        valid: false,
        boot_id: bootId,
        invalid_reason: aborted ? 'aborted' : 'call_failed',
        way: prep.way,
        sys_hash: prep.sysHash,
        join_sess: prep.joinSess,
        last_session_end_id: prep.sessionEndId,
        pending_decision: null,
        last_timeline_ids: prep.settlement.timelineIds,
        ...(prep.moveTrack ? { move_track: prep.moveTrack } : {}),
      };
      try { atomicWrite(sFile, `${JSON.stringify(invalidState, null, 1)}\n`); forceRotateNext.delete(prep.pk); }
      catch (e) { forceRotateNext.add(prep.pk); console.error(`surface-multiturn write failed: ${String(e?.message || e).slice(0, 160)}`); }
      return {
        turn_idx: prep.turnIdx,
        is_delta: prep.isDelta && !recoveredFresh,
        rotated: prep.rotated || recoveredFresh,
        rotate_reason: recoveredFresh ? 'resume_recovery' : prep.rotateReason,
        ...(deltaCostUsd !== null ? { delta_cost_usd: deltaCostUsd } : {}),
        session_valid: false,
      };
    }

    const contextTokens = lastCallUsage
      ? ((Number(lastCallUsage.input) || 0) + (Number(lastCallUsage.output) || 0))
      : (prep.isDelta && !recoveredFresh ? (prep.prevContextTokens || 0) : 0);
    const summary = summarizeDecision(answer);
    const scheduleRotate = Boolean(peerFailRecheckShown || anyCallFailed);
    const scheduleReason = peerFailRecheckShown ? 'peer_fail_recheck' : (anyCallFailed ? 'aux_call_failed' : '');

    const nextState = {
      v: 1,
      valid: true,
      boot_id: bootId,
      way: prep.way,
      sys_hash: prep.sysHash,
      cli_session_id: isCliWay(prep.way) ? (cliSessionId || prep.resumeId || null) : null,
      api_messages: isApiWay(prep.way) ? (apiMessages || []) : null,
      turn_count: recoveredFresh ? 1 : prep.turnIdx,
      surface_session_id: recoveredFresh ? prep.recoverySessionId : prep.surfaceSessionId,
      last_call_ms: tMs,
      last_context_tokens: contextTokens,
      last_cli_cost_usd: rawCliCost,
      join_sess: prep.joinSess,
      last_session_end_id: prep.sessionEndId,
      last_strat_id: prep.stratId,
      last_strat_version: prep.stratVersion,
      prev_canonical: prep.currCanonical,
      prev_raw_state: prep.currRawState,
      ...(prep.moveTrack ? { move_track: prep.moveTrack } : {}),
      base_grades: prep.baseGrades,
      last_timeline_ids: prep.settlement.timelineIds,
      pending_decision: accepted && answer ? {
        reportId: report?.report_id,
        goalRev: report?.goal_rev,
        decision: answer.decision,
        hadSay: Boolean(str(answer.say)),
        summary,
      } : null,
      adopt_notice: reaskFellBackToFirst
        ? `[직전 판단 참고] 보고 #${report?.report_id}의 재확인 호출이 ${anyCallFailed ? '실패·시간초과로 끝나' : '형식에 맞지 않아'} ${reaskSayDiscarded ? `앞선 행동(${summary})만 채택되고 첫 답의 say는 전달되지 않았다.` : `앞선 답(${summary})이 최종 채택되었다.`}`
        : '',
      rotate_next: scheduleRotate,
      rotate_reason: scheduleReason,
    };
    try { atomicWrite(sFile, `${JSON.stringify(nextState, null, 1)}\n`); forceRotateNext.delete(prep.pk); }
    catch (e) { forceRotateNext.add(prep.pk); console.error(`surface-multiturn write failed: ${String(e?.message || e).slice(0, 160)}`); }

    return {
      turn_idx: nextState.turn_count,
      is_delta: prep.isDelta && !recoveredFresh,
      rotated: prep.rotated || recoveredFresh,
      rotate_reason: recoveredFresh ? 'resume_recovery' : prep.rotateReason,
      session_id: nextState.cli_session_id || undefined,
      context_tokens: contextTokens,
      delta_cost_usd: deltaCostUsd,
      settlement: prep.settlement.status !== 'none' ? prep.settlement.status : undefined,
      rotate_next: scheduleRotate || undefined,
    };
  }

  return {
    on: isOn,
    noteOffCall,
    prepareTurn,
    finishTurn,
    split,
  };
}
