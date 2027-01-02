// strategy.mjs — upper multi-turn deep-thought session (Opus, 1h prompt cache) + game-ID-linked memory graph
// + deterministic no-summary session recovery.
//
// Enabled by default for all 4 members; switch off via config upperStrategy: false / { on: false } or logs/upper-strategy.off
// (when off: zero files read/written, zero logs, zero prompt bytes changed).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { clockAbs, evLine, oneMeal, rowLine } from './memrender.mjs';
import { BIOME_KO, talkNames } from './memderive.mjs';
import { createMemoryOpener, extractJoinBoundary, fitRoom, runQueries, withQueryGuide } from './memory.mjs';
import { PAGE_CHARS, verbOf } from './memquery.mjs';
import { createItemNames, displayKo, normKey } from './item-names.mjs';
import { STOP_AFTER, contextMeter, createRepeatGuard, firstJson, listed, narrowNote, seenNote } from './recall-loop.mjs';
import { readState as readLastingState, fileOf as lastingFileOf, sameWords, DEFAULT_DIRECTION } from './lasting.mjs';
import { parseTeamBase } from './surface-multiturn.mjs';
import { STRATEGY_PRECISION_TACTIC_BRIEF_TAIL, cleanRejection, stripPrecisionTacticReport } from './precision-tactic.mjs';
import { asOfSec } from './select.mjs';
import { viewForCall } from './select-retrieve.mjs';
import { baseChestKeysOf } from './stock.mjs';
import { gearAnswer } from './gear-calc.mjs';
import { emptySlotLine, setLines, setsForMod, setsListing } from './gear-sets.mjs';
import {
  parseRawWatch, normalizeMemoWatch, isWatchActive, isWatchDropped, formatWatchTag, watchDedupKey, VALID_WATCH_DO, MEMO_NOTE, supersedesIdsOf,
} from './strategy-watch.mjs';
import { upperStrategyEntry, upperStrategyEntryProblem } from './llm/table.mjs';
import { angleOf, isAngle, renderDeepBlock } from './explore-dir.mjs';
import { RETREAT_KEYS, normalizeRetreat } from './protocol.mjs';
import {
  STATE_FILE, SESSION_FILE, HISTORY_FILE, MEMOS_FILE, PENDING_FILE,
  appendHubOutQueue, createStrategyStore, ensureDurableStateAt, mergeWatchEventBuckets, normalizeHubOutQueue, normalizeRetreatOut, normalizeRetreatZeroCleared,
} from './strategy-store.mjs';
import { HOST_SPEECH_SKEW_SEC, makeHostToken, mergeHostTokens, parseHostToken, shortHostHash } from './hub-store.mjs';

export { STATE_FILE, SESSION_FILE, HISTORY_FILE, MEMOS_FILE, PENDING_FILE, supersedesIdsOf };

const HERE = path.dirname(fileURLToPath(import.meta.url));
let cachedBriefTpl = null;
function loadBriefTpl() {
  if (cachedBriefTpl === null) {
    const f = path.join(HERE, 'strategy-brief.md');
    cachedBriefTpl = fs.existsSync(f) ? withQueryGuide(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').trim()) : '';
  }
  return cachedBriefTpl;
}
export const BRIEF_TPL = loadBriefTpl();
export const MARK_ON = 'upper-strategy.on';
export const MARK_OFF = 'upper-strategy.off';
export const LOG_FILE = 'strategy.jsonl';

const WORLD_RE = /^[0-9a-f]{32}$/;
const ONE_HOUR_MS = 58 * 60 * 1000;   // refresh session cleanly before 1h cache TTL expires
const THIRTY_MIN_MS = 28 * 60 * 1000; // refresh OpenAI/Gemini API session cleanly before 30m cache TTL expires
const DEFAULT_COMPACT_TOKENS = 170000;
const DEFAULT_CONTEXT_MAX_TOKENS = 200000;
const CONTEXT_OUTPUT_RESERVE_TOKENS = 4000;
const DEFAULT_LOOKUP_CONTEXT_TOKENS = DEFAULT_CONTEXT_MAX_TOKENS - CONTEXT_OUTPUT_RESERVE_TOKENS;
const DEFAULT_STRATEGY_MEMBERS = ['claude', 'gpt', 'gemini', 'grok'];
const DEFAULT_MEMBER_NAMES = { claude: 'Claude', gpt: 'ChatGPT', gemini: 'Gemini', grok: 'Grok' };
const isCliWay = (w) => w === 'claude-cli' || w === 'codex-cli';
const isApiWay = (w) => w === 'anthropic-api' || w === 'openai-api' || w === 'gemini-api';

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
const cut = (s, n) => { const t = String(s || '').replace(/\s+/g, ' ').trim(); return t.length > n ? `${t.slice(0, n - 1)}…` : t; };

function readJsonOr(file, fallback = null) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  } catch { return fallback; }
}

function readDiskJoinTail(evFile) {
  if (!evFile || !fs.existsSync(evFile)) return null;
  try {
    const st = fs.statSync(evFile);
    if (st.size <= 0) return { joinSess: '', sessionEndId: 0, maxEventId: 0, truncated: false };
    const readLen = Math.min(st.size, 16384);
    const truncated = readLen < st.size;
    const buf = Buffer.alloc(readLen);
    const fd = fs.openSync(evFile, 'r');
    try { fs.readSync(fd, buf, 0, readLen, st.size - readLen); }
    finally { fs.closeSync(fd); }
    const lines = buf.toString('utf8').split('\n').map((l) => l.trim()).filter(Boolean);
    const slice = (truncated && lines.length > 1) ? lines.slice(1) : lines;
    let joinSess = '';
    let sessionEndId = truncated ? null : 0;
    let maxEventId = 0;
    for (const line of slice) {
      try {
        const obj = JSON.parse(line.replace(/^\uFEFF/, ''));
        if (obj?.sess) joinSess = String(obj.sess);
        if (Number.isInteger(obj?.id) && obj.id > maxEventId) maxEventId = obj.id;
        if (obj?.kind === 'session_end' && Number.isInteger(obj.id) && (sessionEndId === null || obj.id > sessionEndId)) {
          sessionEndId = obj.id;
        }
      } catch { /* ignore partial line */ }
    }
    return { joinSess, sessionEndId, maxEventId, truncated };
  } catch {
    return null;
  }
}

export function strategyBriefFor(name, { precisionTacticReady = false } = {}) {
  const brief = loadBriefTpl().split('{{name}}').join(name || 'Claude');
  return precisionTacticReady ? `${brief}\n\n${STRATEGY_PRECISION_TACTIC_BRIEF_TAIL}` : brief;
}

export function tileToCellKey(tileStr) {
  const cleaned = String(tileStr || '').replace(/^\s*tile:/i, '');
  const m = /^\s*(-?\d+)\s*,\s*(-?\d+)\s*$/.exec(cleaned);
  if (!m) return null;
  return `cell:${Math.floor(Number(m[1]) / 16)},${Math.floor(Number(m[2]) / 16)}`;
}

// Allowed object keys for this character's open knowledge (creatures require direct sight in view.seen).
export function allowedObjectsOf(game, view, extraKeys = []) {
  const out = new Set();
  const coreKey = game?.byName?.get?.('TheCore');
  if (coreKey) out.add(coreKey);
  const allow = (k) => {
    if (typeof k !== 'string' || !/^o:\d+$/.test(k)) return;
    const n = game?.nodes?.[k];
    if (n?.type === 'Creature' && view && (!view.seen || !view.seen.has(k))) return;
    out.add(k);
  };
  if (view?.open) {
    for (const k of view.open) allow(k);
  } else {
    for (const k of extraKeys) allow(k);
  }
  return out;
}

const SANITIZE_JOSA = '이랑|으로|에서|에게|한테|까지|부터|처럼|보다|하고|이나|이야|이에요|예요|이라도|라도|이|가|은|는|을|를|의|에|께|로|와|과|랑|도|만|나|야|요|들|좀';
const SANITIZE_JOSA_END_RE = new RegExp(`(?:${SANITIZE_JOSA})+$`);
const SANITIZE_SINGLE_JOSA_END = /[로이가도는은을를의에와과만나야]$/;
const SANITIZE_NEAR_OK = new Set(['그', '저', '이', '요', '그런', '저런', '이런', '그냥', '좀', '또', '다시', '더', '빨리', '먼저', '일단', '아까', '지금', '여기', '거기', '저기', '다', '한', '두', '세', '네', '몇', '여러', '많이', '조금', '하나', '둘', '셋', '넷', '모든', '각']);
const squashName = (v) => String(v || '').toLowerCase().replace(/\s+/g, '');
const escRe = (x) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const SANITIZE_CACHE = new WeakMap();

function getSanitizeMatcher(game) {
  if (SANITIZE_CACHE.has(game)) return SANITIZE_CACHE.get(game);
  const list = [], vocab = new Set(), first = new Set(), last = new Map();
  const kindOf = (n) => ((n.role || []).includes('creature') || n.type === 'Creature' ? 'creature' : 'thing');
  for (const n of Object.values(game.nodes || {})) {
    for (const rawKo of [n?.ko, displayKo(n), ...(Array.isArray(n?.alias) ? n.alias : [])]) {
      if (!rawKo || typeof rawKo !== 'string') continue;
      const w = rawKo.trim().split(/\s+/);
      for (const x of w) if (x) vocab.add(x);
      if (w.length > 1) {
        first.add(w[0]);
        if (!last.has(w.at(-1))) last.set(w.at(-1), new Set());
        last.get(w.at(-1)).add(kindOf(n));
      }
    }
  }
  for (const [k, n] of Object.entries(game.nodes || {})) {
    if (!k.startsWith('o:') || !n) continue;
    const seen = new Set();
    const candidates = [n.name, n.ko, displayKo(n), n.en, ...(Array.isArray(n.alias) ? n.alias : [])];
    for (const rawX of candidates) {
      if (typeof rawX !== 'string' || !rawX.trim()) continue;
      const x = rawX.trim();
      const sq = squashName(x);
      if (seen.has(sq)) continue;
      seen.add(sq);
      const hangul = /[가-힣]/.test(x);
      if (/^\d+$/.test(sq) || (hangul ? sq.length < 2 : sq.length < 3)) continue;
      if (hangul && sq.length === 2 && SANITIZE_SINGLE_JOSA_END.test(sq) && vocab.has(sq[0])) continue;
      if (hangul && !/\s/.test(x) && last.has(x) && [...last.get(x)].some((kd) => kd !== kindOf(n))) continue;
      const body = x.split(/\s+/).map(escRe).join('\\s*');
      // Allow stacked Korean particles (e.g. "아제오스와의", "용광로에서는") while still blocking word-internal prefixes ("그림자").
      const re = hangul
        ? new RegExp(`(?<![가-힣A-Za-z0-9])(${body})(?=(?:${SANITIZE_JOSA})*(?![가-힣]))`, 'g')
        : new RegExp(`(?<![A-Za-z])(${body})(?![A-Za-z])`, 'gi');
      const one = hangul && !/\s/.test(x);
      list.push({ sq, k, re, hangul, isFirst: one && first.has(x), isLast: one && last.has(x) });
    }
  }
  list.sort((a, b) => b.sq.length - a.sq.length);
  const built = { list, vocab };
  SANITIZE_CACHE.set(game, built);
  return built;
}

// Extracts game object keys (`o:<id>`) explicitly named in host speech, host orders, or already-saved lasting entries.
export function extractMentionedObjectKeys(texts = [], game = null) {
  const out = new Set();
  if (!game?.nodes || !Array.isArray(texts) || !texts.length) return out;
  const joined = texts.map((x) => str(x)).filter(Boolean).join('\n');
  if (!joined) return out;
  const { list, vocab } = getSanitizeMatcher(game);
  const st = squashName(joined);
  const taken = [];
  for (const e of list) {
    if (!st.includes(e.sq)) continue;
    for (const m of joined.matchAll(e.re)) {
      const a = m.index, b = a + m[1].length;
      if (taken.some(([x, y]) => a < y && b > x)) continue;
      if (e.isFirst) {
        const nx = /^\s+([가-힣]+)/.exec(joined.slice(b));
        if (nx && vocab.has(nx[1]) && !SANITIZE_NEAR_OK.has(nx[1])) continue;
      }
      if (e.isLast) {
        const pv = /([가-힣]+)\s+$/.exec(joined.slice(0, a));
        if (pv && !SANITIZE_NEAR_OK.has(pv[1]) && !SANITIZE_JOSA_END_RE.test(pv[1])) continue;
      }
      taken.push([a, b]);
      out.add(e.k);
    }
  }
  return out;
}

// Extracts all supported boss object keys from `report.state.world.can_do.hunt` without talkNames's 6-item cap.
function extractHuntObjectKeys(huntVal, game) {
  const out = new Set();
  if (!game?.nodes || !huntVal) return out;
  const items = Array.isArray(huntVal) ? huntVal : [huntVal];
  for (const raw of items) {
    const s = typeof raw === 'string' ? raw.trim() : JSON.stringify(raw || '');
    if (!s) continue;
    for (const m of s.matchAll(/(?:boss:)?([A-Za-z][A-Za-z0-9_]*)(?:@-?\d+,-?\d+)?/g)) {
      const k = game.byName?.get?.(m[1]);
      if (typeof k === 'string' && /^o:\d+$/.test(k)) out.add(k);
    }
    for (const k of extractMentionedObjectKeys([s], game)) out.add(k);
  }
  return out;
}

const BIOME_PHRASES = (() => {
  const entries = [];
  const seen = new Set();
  const push = (phrase, en) => {
    const p = str(phrase);
    if (!p) return;
    const low = p.toLowerCase();
    if (seen.has(low)) return;
    seen.add(low);
    entries.push({ phrase: p, low, en });
  };
  for (const [en, ko] of Object.entries(BIOME_KO || {})) {
    push(en, en);
    if (typeof ko === 'string' && ko.trim()) {
      push(ko, en);
      push(ko.replace(/\([^)]*\)/g, ''), en);
      for (const part of ko.split(/[()·]/)) {
        if (str(part).length >= 2) push(part, en);
      }
    }
  }
  entries.sort((a, b) => b.phrase.length - a.phrase.length);
  return entries;
})();

function resolveBiomeCode(raw) {
  const a = str(raw);
  if (!a) return null;
  if (BIOME_KO[a]) return a;
  const low = a.toLowerCase();
  const hit = BIOME_PHRASES.find((e) => e.low === low);
  return hit ? hit.en : null;
}

// Converts Korean biome labels after `area:` (including multi-word names like `area:잊힌 유적`, `area:흑요석 지대`, `area:잠긴 바다`) into canonical English `area:<Biome>`.
export function normalizeAreaInQueryString(val) {
  if (typeof val !== 'string' || !/area:\s*\S/i.test(val)) return val;
  const re = /area:\s*/gi;
  let out = '';
  let lastIdx = 0;
  let m;
  while ((m = re.exec(val)) !== null) {
    out += val.slice(lastIdx, m.index);
    const afterPrefix = m.index + m[0].length;
    const rest = val.slice(afterPrefix);
    let matched = null;
    for (const entry of BIOME_PHRASES) {
      if (rest.slice(0, entry.phrase.length).toLowerCase() !== entry.low) continue;
      const nextCh = rest[entry.phrase.length] || '';
      if (nextCh && /[가-힣A-Za-z0-9_]/.test(nextCh)) continue;
      matched = entry;
      break;
    }
    if (matched) {
      out += `area:${matched.en}`;
      lastIdx = afterPrefix + matched.phrase.length;
      re.lastIndex = lastIdx;
    } else {
      const tok = /^([^\s,;|)\]]+)/.exec(rest);
      if (tok) {
        const code = resolveBiomeCode(tok[1]);
        out += `area:${code || tok[1]}`;
        lastIdx = afterPrefix + tok[1].length;
        re.lastIndex = lastIdx;
      } else {
        out += m[0];
        lastIdx = afterPrefix;
      }
    }
  }
  out += val.slice(lastIdx);
  return out;
}

// Official token-based cost calculation for models whose price is missing/misreported in pinned CLI binaries (Opus 5.6 = $4/$0.2/$8(1h)|$5(5m)/$20 per MTok).
export function estimateStrategyCostUsd({ model = '', usage = null, cacheTtl = '1h' } = {}) {
  if (!usage || typeof usage !== 'object') return null;
  if (/claude-opus-5-6/i.test(String(model || ''))) {
    const cached = Math.max(0, Number(usage.cached) || 0);
    const write = Math.max(0, Number(usage.cache_write) || 0);
    const uncached = Math.max(0, (Number(usage.input) || 0) - cached - write);
    const out = Math.max(0, Number(usage.output) || 0);
    const writeRate = cacheTtl === '1h' ? 8 : 5;
    return Number(((uncached * 4 + cached * 0.2 + write * writeRate + out * 20) / 1e6).toFixed(6));
  }
  return null;
}

// Resolves a single raw link token into normalized game/memory keys within the character's observed scope.
export function normalizeLinkToken(raw, { game = null, allowedObjects = new Set(), eventIds = null, memoIds = null, historyIds = null, knownPeople = new Set(), knownBiomes = null } = {}) {
  let q = str(raw);
  if (!q) return [];
  { const m = /^(o:\d+)\s+\S/.exec(q); if (m) q = m[1]; }
  if (/^m:?\d+$/i.test(q)) {
    const id = `m${q.replace(/^m:?/i, '')}`;
    return !memoIds || memoIds.has(id) ? [id] : [];
  }
  if (/^s:?\d+$/i.test(q)) {
    const id = `s${q.replace(/^s:?/i, '')}`;
    return !historyIds || historyIds.has(id) ? [id] : [];
  }
  if (/^e:\d+(?:~\d+)?$/i.test(q)) {
    const body = q.slice(2);
    if (body.includes('~')) {
      const [a, b] = body.split('~').map(Number);
      if (!Number.isSafeInteger(a) || !Number.isSafeInteger(b)) return [];
      if (!eventIds) return [`e:${a}`];
      const lo = Math.min(a, b), hi = Math.max(a, b);
      const hit = [];
      for (const id of eventIds) {
        if (id >= lo && id <= hi) {
          hit.push(`e:${id}`);
          if (hit.length >= 16) break;
        }
      }
      return hit;
    }
    const id = Number(body);
    if (!Number.isSafeInteger(id)) return [];
    return !eventIds || eventIds.has(id) ? [`e:${id}`] : [];
  }
  if (/^cell:-?\d+,-?\d+$/.test(q)) return [q];
  if (/^tile:-?\d+,-?\d+$/.test(q)) {
    const c = tileToCellKey(q.slice(5));
    return c ? [c] : [];
  }
  if (/^\(?\s*-?\d+\s*,\s*-?\d+\s*\)?$/.test(q)) {
    const c = tileToCellKey(q.replace(/[()]/g, ''));
    return c ? [c] : [];
  }
  if (/^area:\s*\S/i.test(q)) {
    const a = q.replace(/^area:\s*/i, '').trim();
    const hit = resolveBiomeCode(a);
    if (!hit) return knownBiomes?.has(`area:${a}`) ? [`area:${a}`] : [];
    const key = `area:${hit}`;
    return !knownBiomes || knownBiomes.has(key) ? [key] : [];
  }
  if (/^(p|player):\s*\S/i.test(q)) {
    const name = q.replace(/^(p|player):\s*/i, '').replace(/\s*\([^)]*\)\s*$/, '').trim();
    if (!name) return [];
    const match = [...knownPeople].find((p) => p.toLowerCase() === name.toLowerCase());
    return match ? [`p:${match}`] : (knownPeople.size === 0 ? [`p:${name}`] : []);
  }
  if (/^o:\d+$/.test(q)) return allowedObjects.has(q) ? [q] : [];

  // Bare name resolution: biomes, people, or allowed game objects.
  const ql = q.toLowerCase(), qn = normKey(q);
  const out = [];
  const bareBiome = resolveBiomeCode(q);
  if (bareBiome) {
    const key = `area:${bareBiome}`;
    if (!knownBiomes || knownBiomes.has(key)) out.push(key);
  }
  for (const p of knownPeople) {
    if (p.toLowerCase() === ql) out.push(`p:${p}`);
  }
  if (game?.nodes) {
    const exact = [];
    for (const k of allowedObjects) {
      const n = game.nodes[k];
      if (!n) continue;
      const names = [n.name, n.ko, displayKo(n), n.en].filter(Boolean);
      if (names.some((x) => x.toLowerCase() === ql || normKey(x) === qn)) exact.push(k);
    }
    if (exact.length === 1) out.push(exact[0]);
    else if (exact.length > 1) out.push(...exact);
  }
  return [...new Set(out)];
}

export function normalizeMemoLinks(rawLinks, env) {
  if (!Array.isArray(rawLinks)) return [];
  const out = [];
  for (const raw of rawLinks) {
    for (const k of normalizeLinkToken(raw, env)) {
      if (!out.includes(k)) out.push(k);
    }
  }
  return out;
}

// Active memos excluding any superseded by a later memo or explicitly dropped via drop_memos.
export function activeMemos(memos = []) {
  const replaced = new Set();
  for (const m of memos) {
    for (const sid of supersedesIdsOf(m?.supersedes)) replaced.add(sid);
  }
  return memos.filter((m) => m && m.id && !replaced.has(m.id) && !(Number.isInteger(m.dropped_at_rev) && m.dropped_at_rev > 0));
}

export function keyLabel(k, game) {
  if (!k) return '';
  if (k.startsWith('o:') && game?.nodes?.[k]) return displayKo(game.nodes[k]) || game.nodes[k].name || k;
  if (k.startsWith('area:')) { const a = k.slice(5); return BIOME_KO[a] ? `${BIOME_KO[a]}(${a})` : k; }
  return k;
}

function isDeepRetreatNonDefault(patch) {
  if (!isObj(patch)) return false;
  if (patch.hp_pct !== undefined) return true;
  if (patch.hits !== undefined && patch.hits !== 2) return true;
  if (patch.potion_pct !== undefined) return true;
  if (patch.min_potions !== undefined && patch.min_potions > 0) return true;
  if (patch.ally_down !== undefined && patch.ally_down > 0) return true;
  return false;
}

function formatRetreatPatch(patch) {
  if (!isObj(patch)) return '';
  const parts = [];
  for (const k of RETREAT_KEYS) {
    if (patch[k] !== undefined) parts.push(`${k}=${patch[k]}`);
  }
  return parts.join(', ');
}

function formatClockHM(ms) {
  const d = new Date(ms);
  return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}

// Extracts a compact, JSON-comparable strategic state snapshot from a 4-zone report.
export function extractSnapshot(report = {}, { worldLasting = null, member = 'claude', names = DEFAULT_MEMBER_NAMES, hostName = '', answeredIds = null, recentHostSpeech = null, retreatOut = null, retreatZeroCleared = null, hubPolicy = '', precisionTacticReady = false } = {}) {
  const work = report?.state?.work || {};
  const body = report?.state?.body || {};
  const world = report?.state?.world || {};
  const me = body?.me || {};

  const vitals = {
    hp: me.hp ?? null,
    hunger: me.hunger ?? null,
    tile: me.tile ?? null,
    core_dist: me.core_dist ?? null,
  };
  const worn = body?.inventory_actions?.equipment ?? me.equipment ?? null;
  const gear = me.gear ?? null;
  const bag = me.bag ?? {};
  const bagFree = str(me.bag_free) || null;
  const graves = Array.isArray(body.lost_on_down) ? body.lost_on_down : [];

  // Base stock & facilities summary: preserve mod notices without arbitrary slicing.
  const stockLines = Array.isArray(world?.team?.base) ? [...world.team.base] : [];
  const facilities = {
    base: world.base ?? null,
    memory: world.memory ?? null,
    smelt: world.smelt_stations ?? null,
    cook: world.cook ? { pots: world.cook.pots, ready: world.cook.ready, cooking: world.cook.cooking } : null,
  };
  const canDo = {
    hunt: world?.can_do?.hunt ?? null,
    smelt: world?.can_do?.smelt ?? null,
    gather: world?.can_do?.gather ?? null,
    craft: world?.can_do?.craft ?? null,
    craft_short: world?.can_do?.craft_short ?? null,
    ...(precisionTacticReady ? { tactic: world?.can_do?.tactic ?? null } : {}),
  };
  const places = [], warps = [];
  for (const p of Array.isArray(world.places) ? world.places : []) {
    (String(p).trimStart().startsWith('warp:') ? warps : places).push(p);
  }
  const mates = isObj(world?.team?.members) || Array.isArray(world?.team?.members)
    ? world.team.members
    : null;
  const coop = world?.team?.coop ?? null;
  const activeTactic = precisionTacticReady && isObj(work.tactic) ? work.tactic : null;
  const workNow = (work.goal_now || work.plan || activeTactic) ? {
    goal_now: work.goal_now ?? null, plan: work.plan ?? null,
    ...(activeTactic ? { tactic: activeTactic } : {}),
  } : null;
  const hostOrders = Array.isArray(work.host_orders)
    ? work.host_orders.filter((o) => o && o.closed !== true && !['답함', '끝남', '밀려남'].includes(o.state) && !(answeredIds && answeredIds.has(o.id)))
    : [];
  const avoid = Array.isArray(work.avoid) ? work.avoid : [];
  const workRetreat = str(work.retreat) || null;
  const normRetreatOut = normalizeRetreatOut(retreatOut);
  const deepRetreatPatch = normRetreatOut?.patch && isDeepRetreatNonDefault(normRetreatOut.patch) ? normRetreatOut.patch : null;
  const normZeroCleared = normalizeRetreatZeroCleared(retreatZeroCleared);
  const unreadZeroCleared = normZeroCleared && normZeroCleared.at > 0 && !(normZeroCleared.seen_rev > 0) ? normZeroCleared : null;

  let direction = DEFAULT_DIRECTION;
  let isDefaultDirection = true;
  let standing = [];
  const peerStanding = [];
  if (isObj(worldLasting)) {
    if (isObj(worldLasting.direction) && str(worldLasting.direction.text)) {
      direction = str(worldLasting.direction.text);
      isDefaultDirection = false;
    }
    const mine = Array.isArray(worldLasting?.members?.[member]?.standing) ? worldLasting.members[member].standing : [];
    standing = mine.map((it) => str(it?.text)).filter(Boolean);
    if (isObj(worldLasting.members)) {
      for (const peerId of Object.keys(worldLasting.members)) {
        if (peerId === member) continue;
        const pList = Array.isArray(worldLasting.members[peerId]?.standing)
          ? worldLasting.members[peerId].standing.map((it) => str(it?.text)).filter(Boolean)
          : [];
        if (pList.length) peerStanding.push(`${names?.[peerId] || DEFAULT_MEMBER_NAMES[peerId] || peerId}: ${pList.join(', ')}`);
      }
    }
  }

  return {
    hubPolicy: str(hubPolicy),
    vitals, worn, gear, bag, bagFree, graves, stockLines, facilities, canDo, places, warps, mates, coop, workNow,
    host: world.host ?? (hostName ? { name: hostName } : null),
    hostOrders, avoid,
    ...(deepRetreatPatch ? { retreatDeep: deepRetreatPatch } : {}),
    ...(workRetreat ? { workRetreat } : {}),
    ...(unreadZeroCleared ? { retreatZeroCleared: unreadZeroCleared } : {}),
    lasting: {
      direction,
      isDefaultDirection,
      standing,
      ...(peerStanding.length ? { peerStanding } : {}),
    },
    ...(Array.isArray(recentHostSpeech) && recentHostSpeech.length ? { recentHostSpeech } : {}),
  };
}

function diffMap(curr = {}, prev = {}) {
  const out = [];
  const keys = new Set([...Object.keys(prev || {}), ...Object.keys(curr || {})]);
  for (const k of keys) {
    const c = curr?.[k], p = prev?.[k];
    if (JSON.stringify(c) === JSON.stringify(p)) continue;
    if (c === undefined || c === null) out.push(`${k}: 없음(이전 ${JSON.stringify(p)})`);
    else if (typeof c === 'number' && typeof p === 'number') {
      const d = c - p;
      out.push(`${k}: ${c}(${d >= 0 ? `+${d}` : d})`);
    } else out.push(`${k}: ${typeof c === 'object' ? JSON.stringify(c) : c}`);
  }
  return out;
}

function stripReadAge(s) {
  return String(s || '').replace(/\(\d+(?:초|분|시간)\s*전\s*읽음\)/g, '(읽음)').replace(/,\s*(?:방금|\d+(?:초|분|시간)\s*전)\s*읽음/g, '');
}

function parseLeadingInt(val) {
  const m = /^(\d+)/.exec(String(val ?? '').trim());
  return m ? Number(m[1]) : null;
}

function diffStockLines(curr = [], prev = []) {
  if (!Array.isArray(curr) || !curr.length) {
    return Array.isArray(prev) && prev.length ? ['기지 상자·재고 요약: 없음(이전 상자 해제 또는 표시 범위 밖)'] : [];
  }
  if (!Array.isArray(prev) || !prev.length) return curr;
  const pParsed = parseTeamBase(prev);
  const cParsed = parseTeamBase(curr);
  if (!pParsed || !cParsed) {
    const prevNorm = new Set((prev || []).map(stripReadAge));
    const currNorm = new Set((curr || []).map(stripReadAge));
    const added = (curr || []).filter((line) => !prevNorm.has(stripReadAge(line)));
    const removed = (prev || []).filter((line) => !currNorm.has(stripReadAge(line))).map((line) => `빠짐: ${stripReadAge(line)}`);
    return [...added, ...removed];
  }

  const out = [];
  const prevFac = new Set((pParsed.facilities || []).map(stripReadAge));
  const currFac = new Set((cParsed.facilities || []).map(stripReadAge));
  for (const f of cParsed.facilities || []) {
    if (!prevFac.has(stripReadAge(f))) out.push(f);
  }
  for (const f of pParsed.facilities || []) {
    if (!currFac.has(stripReadAge(f))) out.push(`시설 줄 빠짐: ${stripReadAge(f)}`);
  }
  for (const key of Object.keys(pParsed.summaries || {})) {
    if (!Object.hasOwn(cParsed.summaries, key)) out.push(`${key}: 없어짐(해제됨)`);
  }
  for (const key of cParsed.summaryOrder || []) {
    const cs = cParsed.summaries[key];
    const ps = pParsed.summaries[key];
    if (!ps) {
      const itemsText = Object.entries(cs.items || {}).map(([it, cnt]) => `${it} ${cnt}`).join('·');
      const notesText = cs.notes?.length ? (itemsText ? `·${cs.notes.join('·')}` : cs.notes.join('·')) : '';
      out.push(`${cs.header} ${itemsText}${notesText}`.trim());
      continue;
    }
    const scopeShrank = Number.isInteger(ps.chestCount) && Number.isInteger(cs.chestCount) && cs.chestCount < ps.chestCount;
    const itemParts = [];
    for (const [it, cnt] of Object.entries(cs.items || {})) {
      if (!Object.hasOwn(ps.items, it)) {
        itemParts.push(`${it}: 0 → ${cnt}`);
      } else if (ps.items[it] !== cnt) {
        const pn = parseLeadingInt(ps.items[it]), cn = parseLeadingInt(cnt);
        if (pn !== null && cn !== null && String(pn) === ps.items[it] && String(cn) === cnt) {
          const d = cn - pn;
          itemParts.push(`${it}: ${ps.items[it]} → ${cnt} (${d >= 0 ? `+${d}` : d})`);
        } else {
          itemParts.push(`${it}: ${ps.items[it]} → ${cnt}`);
        }
      }
    }
    for (const it of Object.keys(ps.items || {})) {
      if (!Object.hasOwn(cs.items, it)) {
        itemParts.push(scopeShrank ? `${it}: ${ps.items[it]} → 합계 미포함` : `${it}: ${ps.items[it]} → 0`);
      }
    }
    const notesChanged = JSON.stringify(ps.notes || []) !== JSON.stringify(cs.notes || []);
    if (notesChanged && cs.notes?.length) itemParts.push(`비고: ${cs.notes.join(' · ')}`);
    if (itemParts.length) {
      out.push(`${key} 수량 변화(${stripReadAge(cs.header)}): ${itemParts.join(', ')}`);
    } else if (stripReadAge(ps.header) !== stripReadAge(cs.header) || notesChanged) {
      out.push(stripReadAge(cs.header));
    }
  }
  return out;
}

export function formatStateDelta(curr, prev = null) {
  const v = curr.vitals || {};
  const vitalsLine = `체력 ${v.hp ?? '모름'} · 배고픔 ${v.hunger ?? '모름'} · 위치 (${v.tile ?? '모름'})${v.core_dist != null ? ` · 코어 거리 ${v.core_dist}` : ''}`;
  const dirSuffix = curr.lasting?.isDefaultDirection === false ? '' : ((curr.lasting?.direction && curr.lasting.direction !== DEFAULT_DIRECTION) ? '' : ' (기본값)');
  const currentTailBlock = [
    '현재 현장 판단 시스템 프롬프트 끝단(생략 시 그대로 유지):',
    `  공동 방향(direction): ${curr.lasting?.direction || DEFAULT_DIRECTION}${dirSuffix}`,
    `  내 맡은 역할·약속(standing): ${curr.lasting?.standing?.length ? JSON.stringify(curr.lasting.standing) : '없음'}`,
  ].join('\n');
  const retreatLines = [];
  if (curr.retreatDeep) {
    const deepText = formatRetreatPatch(curr.retreatDeep);
    if (deepText) retreatLines.push(`현재 도주·물약 고정 기준(retreat): ${deepText}${curr.workRetreat ? ` (현장 적용: ${curr.workRetreat})` : ''}`);
  } else if (curr.workRetreat) {
    retreatLines.push(`현재 유효 도주·물약 기준(retreat): ${curr.workRetreat}`);
  }
  if (curr.retreatZeroCleared?.at > 0 && curr.retreatZeroCleared.keys?.length) {
    const hm = formatClockHM(curr.retreatZeroCleared.at);
    const ks = curr.retreatZeroCleared.keys.map((k) => `${k}=0`).join(', ');
    retreatLines.push(`최근 쓰러짐 자동 해제(retreat): ${hm} 쓰러짐으로 ${ks} 해제됨(기본값 복귀)`);
  }
  const warpLine = curr.warps?.length ? `워프 지점: ${curr.warps.join(' / ')}` : '';
  if (!prev) {
    const lines = [
      `내 몸: ${vitalsLine}`,
      `착용 장비: ${curr.worn ? JSON.stringify(curr.worn) : '확인된 착용 정보 없음'}`,
      `도구·무기: ${curr.gear ? JSON.stringify(curr.gear) : '없음'}`,
      `가방${curr.bagFree ? `(빈칸 ${curr.bagFree})` : ''}: ${Object.keys(curr.bag || {}).length ? JSON.stringify(curr.bag) : '비어 있음'}`,
    ];
    if (curr.graves?.length) lines.push(`회수할 무덤: ${JSON.stringify(curr.graves)}`);
    if (curr.hubPolicy) lines.push(`[중추 방침]\n${curr.hubPolicy}`);
    lines.push(`기지·시설: ${JSON.stringify(curr.facilities)}`);
    if (curr.stockLines?.length) lines.push(`기지 상자·재고 요약:\n${curr.stockLines.map((l) => `  ${l}`).join('\n')}`);
    lines.push(`가능한 일(열린 범위): ${JSON.stringify(curr.canDo)}`);
    if (warpLine) lines.push(warpLine);
    if (curr.places?.length) lines.push(`알려진 주요 위치: ${curr.places.join(' / ')}`);
    if (curr.workNow) lines.push(`지금 진행 중인 작업: ${JSON.stringify(curr.workNow)}`);
    if (curr.mates) lines.push(`동료 상태: ${JSON.stringify(curr.mates)}`);
    if (curr.coop) lines.push(`진행 중인 협동: ${JSON.stringify(curr.coop)}`);
    if (curr.host) lines.push(`호스트: ${JSON.stringify(curr.host)}`);
    if (curr.hostOrders?.length) lines.push(`열린 호스트 부탁: ${JSON.stringify(curr.hostOrders)}`);
    if (curr.recentHostSpeech?.length) lines.push(`이번 점검 구간 호스트 대화·현장 메모: ${curr.recentHostSpeech.join(' / ')}`);
    if (curr.avoid?.length) lines.push(`피할 곳: ${JSON.stringify(curr.avoid)}`);
    for (const rl of retreatLines) lines.push(rl);
    lines.push(currentTailBlock);
    if (curr.lasting?.peerStanding?.length) lines.push(`동료가 맡은 역할·약속(참고): ${curr.lasting.peerStanding.join(' / ')}`);
    return lines.join('\n');
  }

  const changes = [];
  if (JSON.stringify(curr.worn) !== JSON.stringify(prev.worn)) changes.push(`착용 장비 변경: ${JSON.stringify(curr.worn)}`);
  if (JSON.stringify(curr.gear) !== JSON.stringify(prev.gear)) changes.push(`도구·무기 변경: ${JSON.stringify(curr.gear)}`);
  const bagDiff = diffMap(curr.bag, prev.bag);
  if (bagDiff.length) changes.push(`가방 현재값(변경분): ${bagDiff.join(', ')}`);
  if ((curr.bagFree ?? null) !== (prev.bagFree ?? null)) changes.push(`가방 빈칸 변경: ${curr.bagFree ?? '없음'}`);
  const hubPolicyChanged = (curr.hubPolicy || '') !== (prev.hubPolicy || '');
  if (JSON.stringify(curr.graves) !== JSON.stringify(prev.graves)) changes.push(`무덤 상태 변경: ${curr.graves?.length ? JSON.stringify(curr.graves) : '모두 회수됨/없음'}`);
  if (JSON.stringify(curr.facilities) !== JSON.stringify(prev.facilities)) changes.push(`기지·시설 변경: ${JSON.stringify(curr.facilities)}`);
  const stockAdded = diffStockLines(curr.stockLines, prev.stockLines);
  if (stockAdded.length) changes.push(`기지 상자·재고 갱신 줄:\n${stockAdded.map((l) => `  ${l}`).join('\n')}`);
  for (const sub of ['hunt', 'smelt', 'craft', 'craft_short', 'gather', 'tactic']) {
    if (JSON.stringify(curr.canDo?.[sub]) !== JSON.stringify(prev.canDo?.[sub])) {
      changes.push(`가능한 일(${sub}) 변경: ${JSON.stringify(curr.canDo?.[sub])}`);
    }
  }
  if (warpLine) changes.push(warpLine);
  const placeIdOf = (p) => String(p || '').trim().split(/\s+/)[0] || '';
  const prevPlaceById = new Map((prev.places || []).map((p) => [placeIdOf(p), p]));
  const currPlaceById = new Map((curr.places || []).map((p) => [placeIdOf(p), p]));
  const addedPlaces = (curr.places || []).filter((p) => !prevPlaceById.has(placeIdOf(p)));
  const removedPlaces = (prev.places || []).filter((p) => !currPlaceById.has(placeIdOf(p)));
  if (addedPlaces.length) changes.push(`새로 확인한 주요 위치: ${addedPlaces.join(' / ')}`);
  if (removedPlaces.length) changes.push(`표시에서 빠진 주요 위치: ${removedPlaces.join(' / ')}`);
  if (JSON.stringify(curr.workNow) !== JSON.stringify(prev.workNow)) changes.push(`진행 중인 작업 변경: ${JSON.stringify(curr.workNow)}`);
  if (JSON.stringify(curr.mates) !== JSON.stringify(prev.mates)) changes.push(`동료 상태 변경: ${JSON.stringify(curr.mates)}`);
  if (JSON.stringify(curr.coop) !== JSON.stringify(prev.coop)) changes.push(`협동 상태 변경: ${curr.coop ? JSON.stringify(curr.coop) : '없음'}`);
  if (JSON.stringify(curr.host) !== JSON.stringify(prev.host)) changes.push(`호스트 상태 변경: ${JSON.stringify(curr.host)}`);
  if (JSON.stringify(curr.hostOrders) !== JSON.stringify(prev.hostOrders)) changes.push(`열린 호스트 부탁 변경: ${curr.hostOrders?.length ? JSON.stringify(curr.hostOrders) : '없음'}`);
  if (curr.recentHostSpeech?.length && JSON.stringify(curr.recentHostSpeech) !== JSON.stringify(prev.recentHostSpeech)) {
    changes.push(`이번 점검 구간 호스트 대화·현장 메모: ${curr.recentHostSpeech.join(' / ')}`);
  }
  if (JSON.stringify(curr.avoid) !== JSON.stringify(prev.avoid)) changes.push(`피할 곳 변경: ${curr.avoid?.length ? JSON.stringify(curr.avoid) : '없음'}`);
  if ((curr.lasting?.direction || DEFAULT_DIRECTION) !== (prev.lasting?.direction || DEFAULT_DIRECTION)
    || JSON.stringify(curr.lasting?.standing || []) !== JSON.stringify(prev.lasting?.standing || [])) {
    changes.push(`현장 판단 시스템 프롬프트 끝단(공동 방향·내 역할) 변경: 공동 방향="${curr.lasting?.direction || DEFAULT_DIRECTION}", 내 역할·약속=${curr.lasting?.standing?.length ? JSON.stringify(curr.lasting.standing) : '없음'}`);
  }
  if (JSON.stringify(curr.lasting?.peerStanding || []) !== JSON.stringify(prev.lasting?.peerStanding || [])) {
    changes.push(`동료가 맡은 역할·약속 변경: ${curr.lasting?.peerStanding?.length ? curr.lasting.peerStanding.join(' / ') : '없음'}`);
  }
  return [
    `내 몸: ${vitalsLine}`,
    ...retreatLines,
    currentTailBlock,
    ...(hubPolicyChanged ? [`[중추 방침 변경]\n${curr.hubPolicy || '없음'}`] : []),
    ...(changes.length ? ['직전 점검 대비 달라진 상태:', ...changes.map((c) => `- ${c}`)] : (hubPolicyChanged ? [] : ['직전 점검 대비 달라진 상태: 큰 변화 없음'])),
  ].join('\n');
}

function memoNum(id) {
  return Number(String(id || '').replace(/\D+/g, '')) || 0;
}

function memoStateInfo(m, { activeIds = null, currentGoalId = null, playSec = null } = {}) {
  const isDropped = Number.isInteger(m?.dropped_at_rev) && m.dropped_at_rev > 0;
  const isReplaced = !isDropped && Boolean(activeIds && m?.id && !activeIds.has(m.id));
  const isInactive = isDropped || isReplaced;
  const stateTag = isDropped ? '정리됨' : (isReplaced ? '대체됨' : '');
  const wDropped = isWatchDropped(m);
  const wActive = m?.watch ? (!isInactive && !wDropped && isWatchActive(m, { currentGoalId, playSec })) : null;
  return { isDropped, isReplaced, isInactive, stateTag, wDropped, wActive };
}

function renderMemoLine(m, game, { activeIds = null, currentGoalId = null, playSec = null } = {}) {
  const { isInactive, stateTag, wDropped, wActive } = memoStateInfo(m, { activeIds, currentGoalId, playSec });
  const watchTag = m.watch
    ? `watch(${formatWatchTag(m.watch, (k) => keyLabel(k, game), { active: wActive, dropped: wDropped, inactiveReason: stateTag, playSec, currentGoalId })})`
    : '';
  const basedTag = Array.isArray(m.based_on) && m.based_on.length ? `근거:${m.based_on.join(',')}` : '';
  const staleTag = (!isInactive && isObj(m.stale)) ? '재검토 필요' : '';
  const tags = [m.situation, stateTag, ...(m.links || []).map((k) => keyLabel(k, game)), basedTag, staleTag, watchTag].filter(Boolean).join(' · ');
  return `- ${m.id}${tags ? ` [${tags}]` : ''} (${m.at_text || m.at_utc || ''}): ${cut(m.text, 160)}`;
}

// Renders memo table-of-contents (1 line per active memo, newest-first) for on-demand lookup("memos").
export function renderMemoIndex(memos, game, { currentGoalId = null, playSec = null, sortedActive = null } = {}) {
  const active = Array.isArray(sortedActive)
    ? sortedActive
    : activeMemos(memos).sort((a, b) => memoNum(b.id) - memoNum(a.id));
  if (!active.length) return '남겨 둔 기억 메모: 아직 없음';
  const lines = [`남겨 둔 기억 목차 (유효 ${active.length}개, 최신순, ${MEMO_NOTE}):`];
  for (const m of active) {
    lines.push(renderMemoLine(m, game, { currentGoalId, playSec }));
  }
  return lines.join('\n');
}

// Renders objective per-memo surface watch execution & cooldown log for the next Deep-Thought turn.
export function renderWatchFeedbackBlock(buckets, allMemos = [], game = null, { currentGoalId = null, playSec = null } = {}) {
  const merged = mergeWatchEventBuckets(buckets);
  if (!merged.length) return '';
  merged.sort((a, b) => {
    const totalDiff = (b.changed + b.unchanged + b.failed + b.cooldownSkipped)
      - (a.changed + a.unchanged + a.failed + a.cooldownSkipped);
    return totalDiff !== 0 ? totalDiff : (memoNum(b.memoId) - memoNum(a.memoId));
  });
  const activeIds = new Set(activeMemos(allMemos).map((m) => m.id));
  const byId = new Map((allMemos || []).filter((m) => m?.id).map((m) => [m.id, m]));
  const lines = [
    '[지난 구간 재확인 조건(watch) 반응 로그]',
    '지난 점검 이후 표층 계획에 맞물려 동작한 재확인 조건 기록이다(바꾸려면 새 메모의 supersedes, 기록은 남기고 알람만 끄려면 drop_watches, 메모와 알람을 함께 정리하려면 drop_memos).',
  ];
  for (const b of merged) {
    const m = byId.get(b.memoId);
    if (m) {
      const { stateTag, wDropped, wActive } = memoStateInfo(m, { activeIds, currentGoalId, playSec });
      const tag = m.watch
        ? formatWatchTag(m.watch, (k) => keyLabel(k, game), { active: wActive, dropped: wDropped, inactiveReason: stateTag, playSec, currentGoalId })
        : stateTag;
      const summary = m.text ? ` — 메모 요약: ${cut(m.text, 100)}` : '';
      lines.push(`- ${b.memoId}${tag ? ` [${tag}]` : ''}${summary}`);
    } else {
      lines.push(`- ${b.memoId} — (메모 기록 없음)`);
    }
    const parts = [];
    const reaskTotal = b.changed + b.unchanged + b.failed;
    if (reaskTotal > 0) {
      const breakdown = [
        `계획 변경 ${b.changed}회`,
        `계획 유지 ${b.unchanged}회`,
        ...(b.failed > 0 ? [`재질의 실패 ${b.failed}회`] : []),
      ].join(' / ');
      parts.push(`재질의 ${reaskTotal}회(${breakdown})`);
    }
    if (b.cooldownSkipped > 0) {
      parts.push(`쿨타임 스킵 ${b.cooldownSkipped}회`);
    }
    if (b.minMs !== null && b.maxMs !== null) {
      const minS = (b.minMs / 1000).toFixed(1);
      const maxS = (b.maxMs / 1000).toFixed(1);
      parts.push(minS === maxS ? `재질의 소요 ${minS}s` : `재질의 소요 ${minS}~${maxS}s`);
    }
    if (b.lastAction) parts.push(`최근 표층 최종 행동: ${b.lastAction}`);
    if (b.lastWhy) parts.push(`표층 이유: "${cut(b.lastWhy, 120)}"`);
    else if (b.lastSay) parts.push(`표층 말: "${cut(b.lastSay, 120)}"`);
    if (b.failed > 0 && b.lastError) parts.push(`최근 실패: ${cut(b.lastError, 100)}`);
    lines.push(`  · ${parts.join(' · ')}`);
  }
  return lines.join('\n');
}

export function renderStaleMemosReviewBlock(activeList = [], allMemos = [], game = null) {
  const staleList = (activeList || []).filter((m) => isObj(m?.stale));
  if (!staleList.length) return '';
  const byId = new Map((allMemos || []).map((m) => [m.id, m]));
  const lines = ['[근거가 바뀌어 다시 볼 내 메모]'];
  for (const m of staleList) {
    const hasUndroppedWatch = Boolean(m.watch && !isWatchDropped(m));
    const wParts = [];
    if (hasUndroppedWatch) {
      if (m.watch?.do?.length) wParts.push(m.watch.do.join(','));
      if (m.watch?.keys?.length) wParts.push(m.watch.keys.map((k) => keyLabel(k, game)).join(','));
      if (!wParts.length && m.watch?.note) wParts.push(cut(m.watch.note, 40));
    }
    const watchPart = hasUndroppedWatch ? ` (watch: ${wParts.join(' · ') || '있음'})` : '';
    const sitPart = m.situation ? ` [${m.situation}]` : '';
    lines.push(`- ${m.id}${sitPart}${watchPart}: ${cut(m.text, 180)}`);
    const changes = Array.isArray(m.stale?.changes) ? m.stale.changes : [];
    if (changes.length) {
      const chText = changes.map((c) => {
        const oldM = byId.get(c.from);
        const oldQuote = oldM?.text ? `("${cut(oldM.text, 80)}")` : '';
        if (c.by) {
          const newM = byId.get(c.by);
          const newQuote = newM?.text ? `("${cut(newM.text, 80)}")` : '';
          return `${c.from}${oldQuote} → ${c.by}${newQuote}`;
        }
        return `${c.from}${oldQuote} → 정리됨`;
      }).join(', ');
      lines.push(`  · 바뀐 근거: ${chText}`);
    }
    const children = (activeList || []).filter((ch) => ch?.id !== m.id && Array.isArray(ch?.based_on) && ch.based_on.includes(m.id));
    if (children.length) {
      const chDesc = children.map((ch) => `${ch.id}(${(ch.watch && !isWatchDropped(ch)) ? 'watch 있음 · ' : ''}"${cut(ch.text, 60)}")`).join(', ');
      lines.push(`  · 이 메모를 근거로 삼는 활성 하위 메모: ${chDesc}`);
    }
  }
  lines.push('그대로 유지할 메모는 "keep_memos": ["m번호"], 마친 메모는 "drop_memos": ["m번호"], 새 내용으로 바꿀 메모는 "memos"의 "supersedes": "m번호"로 적는다.');
  return lines.join('\n');
}

function resolvePausedMemoStatusTag(basedOnIds = [], allMemos = []) {
  if (!Array.isArray(basedOnIds) || !basedOnIds.length || !Array.isArray(allMemos) || !allMemos.length) return '';
  const byId = new Map(allMemos.map((m) => [m.id, m]));
  const supBy = new Map();
  for (const m of allMemos) {
    for (const sid of supersedesIdsOf(m?.supersedes)) supBy.set(sid, m.id);
  }
  const notes = [];
  for (const mid of basedOnIds) {
    let cur = mid;
    const seen = new Set([cur]);
    while (supBy.has(cur) && !seen.has(supBy.get(cur))) {
      cur = supBy.get(cur);
      seen.add(cur);
    }
    const latestM = byId.get(cur);
    const isDropped = Number.isInteger(latestM?.dropped_at_rev) && latestM.dropped_at_rev > 0;
    if (cur !== mid) {
      notes.push(isDropped ? `연결 메모 ${mid} 정리됨` : `연결 메모 ${mid}→${cur} 변경됨`);
    } else if (isDropped) {
      notes.push(`연결 메모 ${mid} 정리됨`);
    }
  }
  return notes.length ? ` (${notes.join(', ')})` : '';
}

export function renderPausedWorkBlock(pausedWork = [], allMemos = []) {
  const list = Array.isArray(pausedWork) ? pausedWork.filter((it) => isObj(it) && str(it.title)) : [];
  if (!list.length) return '';
  const lines = [`[보류해 둔 내 일] (4칸 중 ${list.length}칸)`];
  for (const it of list) {
    const kindLabel = it.auto ? '자동 책갈피' : '보류';
    const headMeta = [kindLabel, str(it.at_text)].filter(Boolean).join(' · ');
    const parts = [str(it.title)];
    if (str(it.progress)) parts.push(`진행: ${str(it.progress)}`);
    if (str(it.next)) parts.push(`이어 갈 일: ${str(it.next)}`);
    if (str(it.why)) parts.push(`까닭: ${str(it.why)}`);
    const basedTag = Array.isArray(it.based_on) && it.based_on.length ? ` [근거:${it.based_on.join(',')}]` : '';
    const changeTag = resolvePausedMemoStatusTag(it.based_on, allMemos);
    lines.push(`- ${it.id || 'p1'} [${headMeta}] ${parts.join(' · ')}${basedTag}${changeTag}`);
  }
  return lines.join('\n');
}

export function renderPausedSurfaceLine(pausedWork = []) {
  const list = Array.isArray(pausedWork) ? pausedWork.filter((it) => isObj(it) && str(it.title)) : [];
  if (!list.length) return '';
  const items = list.map((it) => {
    const nextOrProg = str(it.next) ? ` → ${str(it.next)}` : (str(it.progress) ? ` (${str(it.progress)})` : '');
    const whyPart = str(it.why) ? ` (${str(it.why)})` : '';
    return `[${it.id || 'p1'}] ${str(it.title)}${nextOrProg}${whyPart}`;
  });
  return `- 보류해 둔 일(참고): ${items.join(' / ')}`;
}

// Deterministic no-summary session recovery:
// 1. Session recovery anchor (initial start + latest active direction)
// 2. Strategy history 1-line flow map with lookup pointers, budget-fitted (memories stay 0-token on-demand via lookup)
// 3. Last 2 verbatim exchanges from the previous session
const RECOVERY_FIT_STEPS = [
  { recentTurns: 2, mapLines: 20, turnChars: 3000 },
  { recentTurns: 2, mapLines: 15, turnChars: 2000 },
  { recentTurns: 1, mapLines: 12, turnChars: 1600 },
  { recentTurns: 1, mapLines: 8, turnChars: 1000 },
  { recentTurns: 0, mapLines: 6, turnChars: 0 },
];

export function renderHistoryMap(history = [], maxLines = 20) {
  if (!history.length) return '심층 생각 흐름 지도: 첫 기록 전';
  const shown = history.length > maxLines ? history.slice(-maxLines) : history;
  const omitted = history.length - shown.length;
  const lines = [`심층 생각 흐름 지도 (총 ${history.length}개${omitted > 0 ? `, 최근 ${shown.length}개 표시 — 이전 기록은 lookup "s번호"로 조회` : ''}):`];
  for (const h of shown) {
    const kept = h.turns_kept > 1 ? `, ${h.turns_kept}차례 이어짐` : '';
    const goalText = h.goal || '(쉬어 가는 흐름)';
    lines.push(`- ${h.id} [${h.at_text || h.at_utc || ''}${kept}] ${cut(goalText, 90)}${h.why ? ` — ${cut(h.why, 70)}` : ''}`);
  }
  return lines.join('\n');
}

export function stripEphemeralStrategyBlocks(turnText) {
  if (typeof turnText !== 'string' || !turnText) return '';
  return turnText
    .split('\n\n')
    .filter((blk) => (
      !blk.startsWith('[근거가 바뀌어 다시 볼 내 메모]')
      && !blk.startsWith('[보류해 둔 내 일]')
      && !blk.startsWith('[지난 구간 재확인 조건(watch) 반응 로그]')
      && !blk.startsWith('[걸려 있는 재확인 조건]')
    ))
    .join('\n\n');
}

function stripRecoveryTacticState(text) {
  if (typeof text !== 'string' || !text.includes('tactic')) return text;
  return text.split('\n')
    .filter(line => !line.startsWith('- 가능한 일(tactic) 변경:'))
    .map(line => {
      const prefix = line.startsWith('- ') ? '- ' : '';
      const body = line.slice(prefix.length);
      if (REJECTION_LABEL.test(body)) {
        const cleaned = cleanPendingRejection(body);
        return cleaned ? prefix + cleaned : null;
      }
      const match = /^(가능한 일\(열린 범위\): |지금 진행 중인 작업: |- 진행 중인 작업 변경: )(\{.*)$/.exec(line);
      if (!match || !match[2].includes('"tactic":')) return line;
      try {
        const state = JSON.parse(match[2]);
        if (!Object.hasOwn(state, 'tactic')) return line;
        delete state.tactic;
        return match[1] + JSON.stringify(state);
      } catch {
        // A nested recovery prefix may have clipped the final field at its character limit.
        return line.replace(/,"tactic":.* …\(생략\)$/, ' …(생략)');
      }
    }).filter(line => line !== null).join('\n');
}

export function buildRecoveryPrefix({ history = [], memos = [], latestBrief = null, prevTurns = [], completedExchanges = null, currLasting = null, game = null, budgetChars = 14000 } = {}) {
  const pairs = [];
  if (Array.isArray(completedExchanges) && completedExchanges.length) {
    for (const ex of completedExchanges) {
      if (str(ex?.user) && str(ex?.assistant)) {
        pairs.push({ user: stripEphemeralStrategyBlocks(ex.user), assistant: ex.assistant });
      }
    }
  } else {
    for (let i = 0; i + 1 < prevTurns.length; i += 2) {
      if (prevTurns[i]?.role === 'user' && prevTurns[i + 1]?.role === 'assistant') {
        pairs.push({ user: stripEphemeralStrategyBlocks(prevTurns[i].content), assistant: prevTurns[i + 1].content });
      }
    }
  }
  const firstOpen = history[0];
  const latest = history.at(-1) || latestBrief;
  const anchorLines = ['[세션 복원 기준점]'];
  if (firstOpen) anchorLines.push(`- 출발 기록(${firstOpen.id}): ${cut(firstOpen.goal || '자율 생활 시작', 120)}`);
  if (latest) {
    anchorLines.push(`- 직전 방향(${latest.id}): ${cut(latest.goal || '쉬어 가는 흐름', 140)}${latest.done_when ? ` (마무리 기준: ${cut(latest.done_when, 90)})` : ''}`);
    if (Array.isArray(latest.action_rules) && latest.action_rules.length > 0) {
      anchorLines.push(`- 직전 행동 조건(${latest.id}): ${latest.action_rules.join(' / ')}`);
    }
  }
  if (currLasting) {
    const dirSuf = currLasting.isDefaultDirection === false ? '' : ((currLasting.direction && currLasting.direction !== DEFAULT_DIRECTION) ? '' : ' (기본값)');
    anchorLines.push(`- 현재 공동 방향(direction): ${currLasting.direction || DEFAULT_DIRECTION}${dirSuf}`);
    anchorLines.push(`- 현재 내 맡은 역할·약속(standing): ${currLasting.standing?.length ? JSON.stringify(currLasting.standing) : '없음'}`);
  }
  const anchor = anchorLines.join('\n');

  let built = '';
  for (const step of RECOVERY_FIT_STEPS) {
    const mapText = renderHistoryMap(history, step.mapLines);
    const recentSlice = step.recentTurns > 0 ? pairs.slice(-step.recentTurns) : [];
    const droppedPairs = pairs.length - recentSlice.length;
    const recentLines = [];
    if (recentSlice.length) {
      recentLines.push(`[직전 심층 대화 ${recentSlice.length}차례 원문${droppedPairs > 0 ? ` (앞선 ${droppedPairs}차례는 위 흐름 지도에 있음)` : ''}]`);
      recentSlice.forEach((p, idx) => {
        const u = step.turnChars && p.user.length > step.turnChars ? `${p.user.slice(0, step.turnChars)} …(생략)` : p.user;
        recentLines.push(`--- 직전 차례 ${idx + 1} 입력 ---\n${u}\n--- 직전 차례 ${idx + 1} 내 답 ---\n${p.assistant}`);
      });
    }
    built = [anchor, mapText, recentLines.join('\n')].filter(Boolean).join('\n\n');
    if (built.length <= budgetChars) return built;
  }
  return built;
}

const MEMO_LOOKUP_HINT_KEYS = ['tag', 'situation', 'do', 'watch', 'all', 'keyword'];
const OTHER_LOOKUP_OWN_KEYS = ['op', 'key', 'place', 'id', 'ago_min', 't', 'up'];

function hasNonEmptyLookupValue(val) {
  if (Array.isArray(val)) return val.length > 0;
  return val !== undefined && val !== null && val !== '';
}

function normalizeLookupItem(x) {
  if (typeof x === 'string') {
    const s = str(x);
    return s || null;
  }
  if (!isObj(x)) return null;
  const c = { ...x };
  if (!str(c.q)) {
    const hasMemoHint = MEMO_LOOKUP_HINT_KEYS.some((k) => hasNonEmptyLookupValue(c[k]));
    const hasOtherOwn = OTHER_LOOKUP_OWN_KEYS.some((k) => hasNonEmptyLookupValue(c[k]));
    if (hasMemoHint && !hasOtherOwn) c.q = 'memos';
    else if (str(c.op)) c.q = 'game';
    else if (str(c.key)) c.q = 'goal';
    else if (c.place != null && c.place !== '') c.q = 'near';
    else if (c.id != null && c.id !== '') c.q = 'follow';
    else if (str(c.text)) c.q = 'find';
    else if (c.ago_min != null || c.t != null) c.q = 'when';
    else if (str(c.target)) c.q = 'about';
  }
  return str(c.q) ? c : null;
}

const GEAR_DOS = new Set(['keep', 'share', 'unused']);

function normActionRules(arr) {
  if (!Array.isArray(arr)) return [];
  const out = [];
  const seen = new Set();
  for (const x of arr) {
    if (typeof x !== 'string') continue;
    const t = x.replace(/\s+/g, ' ').trim();
    if (!t) continue;
    const k = t.toLowerCase();
    if (seen.has(k)) continue;
    seen.add(k);
    out.push(t);
    if (out.length >= 3) break;
  }
  return out;
}

export function parseStrategyJson(text) {
  const j = firstJson(text);
  if (!isObj(j)) return null;
  const hasKnownKey = ['goal', 'roadmap', 'lookup', 'memos', 'keep_memos', 'drop_memos', 'drop_watches', 'paused_work', 'direction', 'standing', 'keep_goal', 'cautions', 'action_rules', 'why', 'done_when', 'free', 'gear', 'gear_stock', 'gear_sets', 'explore_angle', 'hub_request', 'retreat'].some((k) => k in j);
  if (!hasKnownKey) return null;
  const arrStr = (v) => (Array.isArray(v) ? v.map((x) => str(x)).filter(Boolean) : []);
  const memos = Array.isArray(j.memos)
    ? j.memos.filter((m) => isObj(m) && str(m.text)).map((m) => {
      const parsedWatch = parseRawWatch(m.watch);
      const supIds = supersedesIdsOf(m.supersedes);
      const basedIds = supersedesIdsOf(m.based_on).filter((id) => !supIds.includes(id));
      return {
        situation: str(m.situation) || '경험',
        text: str(m.text),
        links: Array.isArray(m.links) ? m.links.map((x) => str(x)).filter(Boolean) : [],
        ...(basedIds.length ? { based_on: basedIds } : {}),
        ...(supIds.length === 1 ? { supersedes: supIds[0] } : (supIds.length > 1 ? { supersedes: supIds } : {})),
        ...(parsedWatch ? { watch: parsedWatch } : {}),
      };
    })
    : [];
  const hasExplicitKeepMemos = Object.hasOwn(j, 'keep_memos') && (Array.isArray(j.keep_memos) || typeof j.keep_memos === 'string');
  const keepMemos = hasExplicitKeepMemos ? supersedesIdsOf(j.keep_memos) : [];
  const hasExplicitDropMemos = Object.hasOwn(j, 'drop_memos') && (Array.isArray(j.drop_memos) || typeof j.drop_memos === 'string');
  const dropMemos = hasExplicitDropMemos ? supersedesIdsOf(j.drop_memos) : [];
  const hasExplicitDropWatches = Object.hasOwn(j, 'drop_watches') && (Array.isArray(j.drop_watches) || typeof j.drop_watches === 'string');
  const dropWatches = hasExplicitDropWatches ? supersedesIdsOf(j.drop_watches) : [];
  const hasExplicitPausedWork = Array.isArray(j.paused_work);
  const pausedWork = hasExplicitPausedWork
    ? j.paused_work
      .filter((op) => isObj(op) && ['pause', 'resume', 'drop'].includes(str(op.do).toLowerCase()))
      .map((op) => {
        const act = str(op.do).toLowerCase();
        const rawId = str(op.id).toLowerCase();
        const id = /^p[1-9]\d*$/.test(rawId) ? rawId : '';
        if (act === 'resume' || act === 'drop') return id ? { do: act, id } : null;
        const title = cut(str(op.title), 120);
        if (!title && !id) return null;
        const basedOn = supersedesIdsOf(op.based_on);
        return {
          do: 'pause',
          ...(id ? { id } : {}),
          ...(title ? { title } : {}),
          ...(op.progress !== undefined ? { progress: cut(str(op.progress), 120) } : {}),
          ...(op.why !== undefined ? { why: cut(str(op.why), 120) } : {}),
          ...(op.next !== undefined ? { next: cut(str(op.next), 120) } : {}),
          ...(op.based_on !== undefined ? { based_on: basedOn } : {}),
        };
      })
      .filter(Boolean)
    : [];
  const gear = Array.isArray(j.gear)
    ? j.gear.filter((g) => isObj(g) && /^g\d+$/.test(str(g.id)) && GEAR_DOS.has(str(g.do)))
      .map((g) => ({ id: str(g.id), do: str(g.do), ...(str(g.why) ? { why: str(g.why).slice(0, 80) } : {}) }))
    : [];
  const gearStock = isObj(j.gear_stock)
    ? Object.entries(j.gear_stock).filter(([id, n]) => /^g\d+$/.test(id) && Number.isInteger(n) && n >= 0).map(([id, n]) => ({ id, n }))
    : [];
  // { v } the angle or null; { bad } what was written when it is neither
  const angle = j.explore_angle;
  const exploreAngle = !('explore_angle' in j) ? null : (angle === null || isAngle(angle)) ? { v: angle } : { bad: JSON.stringify(angle).slice(0, 80) };
  const hubRequest = isObj(j.hub_request) && str(j.hub_request.why)
    ? { why: str(j.hub_request.why).slice(0, 240), hostDirected: j.hub_request.host_directed === true }
    : null;
  let hasExplicitRetreat = false;
  let retreatClear = false;
  let retreatPatch = null;
  const retreatDrops = [];
  if ('retreat' in j && j.retreat !== undefined) {
    const nr = normalizeRetreat(j.retreat, { onDrop: (msg) => retreatDrops.push(msg) });
    if (nr.clear) {
      hasExplicitRetreat = true;
      retreatClear = true;
    } else if (nr.ok && nr.patch) {
      hasExplicitRetreat = true;
      retreatPatch = nr.patch;
    }
  }
  const rawLookupList = Array.isArray(j.lookup) ? j.lookup : (isObj(j.lookup) ? [j.lookup] : []);
  const lookup = rawLookupList.map(normalizeLookupItem).filter(Boolean);

  // Guard against accidental null/"" wiping shared direction; explicit reset uses "기본값" or DEFAULT_DIRECTION.
  const rawDirection = typeof j.direction === 'string' ? j.direction.trim() : '';
  const hasExplicitDirection = rawDirection.length > 0;
  const direction = hasExplicitDirection ? rawDirection : '';

  // Guard against malformed non-empty standing arrays (e.g. `[null]`) wiping existing roles while preserving `[]` as explicit clear.
  let hasExplicitStanding = false;
  let standing = [];
  if (Array.isArray(j.standing)) {
    if (j.standing.length === 0) {
      hasExplicitStanding = true;
      standing = [];
    } else {
      const extracted = j.standing.map((x) => (isObj(x) ? (str(x.text) || str(x.role)) : str(x))).filter(Boolean);
      if (extracted.length > 0) {
        hasExplicitStanding = true;
        standing = extracted;
      }
    }
  }

  const hasExplicitGoal = typeof j.goal === 'string';
  const hasExplicitWhy = typeof j.why === 'string';
  const hasExplicitDoneWhen = typeof j.done_when === 'string';
  const hasExplicitRoadmap = Array.isArray(j.roadmap);
  const hasExplicitCautions = Array.isArray(j.cautions);
  const hasExplicitActionRules = Array.isArray(j.action_rules);
  const actionRules = hasExplicitActionRules ? normActionRules(j.action_rules) : [];
  const hasExplicitFree = typeof j.free === 'string';
  const hasExplicitKeepGoal = typeof j.keep_goal === 'boolean';
  const hasExplicitMemos = Array.isArray(j.memos);
  const hasExplicitGear = Array.isArray(j.gear);
  const hasExplicitGearStock = gearStock.length > 0;
  const hasExplicitGearSets = j.gear_sets != null;
  const hasStrategyFields = hasExplicitGoal || hasExplicitRoadmap || hasExplicitKeepGoal || hasExplicitCautions || hasExplicitWhy || hasExplicitDoneWhen || hasExplicitFree;
  const hasAuxFinalFields = hasExplicitMemos || keepMemos.length > 0 || dropMemos.length > 0 || dropWatches.length > 0 || pausedWork.length > 0 || hasExplicitGear || hasExplicitGearStock || hasExplicitGearSets || Boolean(exploreAngle) || Boolean(hubRequest) || hasExplicitRetreat;
  if (!hasStrategyFields && !hasExplicitDirection && !hasExplicitStanding && !hasAuxFinalFields && !hasExplicitKeepMemos && !hasExplicitDropMemos && !hasExplicitDropWatches && !hasExplicitPausedWork && lookup.length === 0) return null;
  return {
    keepGoal: j.keep_goal === true,
    hasExplicitKeepGoal,
    hasExplicitGoal,
    hasExplicitWhy,
    hasExplicitDoneWhen,
    hasExplicitRoadmap,
    hasExplicitCautions,
    hasExplicitActionRules,
    hasExplicitFree,
    hasExplicitMemos,
    hasExplicitKeepMemos,
    hasExplicitDropMemos,
    hasExplicitDropWatches,
    hasExplicitPausedWork,
    hasExplicitGear,
    hasExplicitGearStock,
    hasExplicitGearSets,
    hasExplicitDirection,
    direction,
    hasExplicitStanding,
    standing,
    lookupOnly: lookup.length > 0 && !hasStrategyFields && !hasExplicitDirection && !hasExplicitStanding,
    invalidFinal: !hasStrategyFields && !hasExplicitDirection && !hasExplicitStanding && !hasAuxFinalFields,
    hasCoreGoalFields: hasStrategyFields,
    roadmap: arrStr(j.roadmap),
    goal: hasExplicitGoal ? j.goal.trim() : '',
    why: str(j.why),
    done_when: str(j.done_when),
    cautions: arrStr(j.cautions),
    action_rules: actionRules,
    free: str(j.free),
    memos,
    keepMemos,
    dropMemos,
    dropWatches,
    pausedWork,
    gear,
    gearStock,
    gearSets: j.gear_sets,
    exploreAngle,
    hubRequest,
    hasExplicitRetreat,
    retreatClear,
    retreatPatch,
    retreatDrops,
    lookup,
  };
}

// Renders the constant-hash tail appended to the Surface LLM's system prompt (no relative timestamps, no peer roles).
export function renderSurfaceSystemTail(worldLasting, member) {
  const dir = isObj(worldLasting?.direction) && str(worldLasting.direction.text)
    ? str(worldLasting.direction.text)
    : DEFAULT_DIRECTION;
  const mine = Array.isArray(worldLasting?.members?.[member]?.standing)
    ? worldLasting.members[member].standing.map((it) => str(it?.text)).filter(Boolean)
    : [];
  return [
    '## 공동 방향과 맡은 역할·약속',
    '',
    '아래 공동 방향과 맡은 역할·약속은 심층 생각이 호스트와의 대화를 바탕으로 관리하며, 목표가 바뀌거나 재접속해도 계속 유지된다.',
    `- 공동 방향: ${dir}`,
    `- 맡은 역할·약속: ${mine.length ? mine.join(' / ') : '따로 맡은 지속 역할·약속 없음'}`,
  ].join('\n');
}

// Atomically persists Opus/Sol edits to `direction` and this member's `standing` inside AIPlayers/<world>/lasting.json.
export function applyStrategyLasting({
  root, world, member, hostName = '', reportId = null, frozenAtSec = 0, nowSec = Math.round(Date.now() / 1000),
  expectedDirRev = null, expectedDirText = null,
  hasExplicitDirection = false, direction = '',
  hasExplicitStanding = false, standing = [],
  latestHostText = '', latestHostAtSec = 0,
} = {}) {
  if (!hasExplicitDirection && !hasExplicitStanding) return { changed: false, applied: [] };
  if (!root || !WORLD_RE.test(String(world || ''))) return { changed: false, applied: [] };
  const f = lastingFileOf(root, world);
  if (!fs.existsSync(path.dirname(f))) return { changed: false, applied: [], skipped: 'no_world_dir' };
  const r = readLastingState(root, world);
  if (!r.ok) return { changed: false, applied: [], error: r.error };

  const state = r.state || { v: 1, world, seq: 0, members: {} };
  if (!isObj(state.members)) state.members = {};
  if (!isObj(state.members[member])) state.members[member] = {};
  const me = state.members[member];
  if (!Array.isArray(me.standing)) me.standing = [];
  if (!Array.isArray(me.closed)) me.closed = [];

  const applied = [];
  let changed = false;
  let yieldedDirection = null;

  if (hasExplicitDirection) {
    const dText = str(direction);
    const curDir = isObj(state.direction) ? state.direction : null;
    const curDirText = curDir ? str(curDir.text) : '';
    const curDirRev = Number.isInteger(state.direction_rev) ? state.direction_rev : 0;
    const curDirBy = str(state.direction_by || curDir?.by);
    const curDirHostAt = Number(state.direction_host_at || curDir?.host_at || 0);
    const hasBaseline = expectedDirRev !== null || expectedDirText !== null;
    const changedSinceStart = (expectedDirRev !== null && curDirRev !== expectedDirRev)
      || (expectedDirText !== null && sameWords(curDirText) !== sameWords(expectedDirText));
    const peerCommittedNewer = hasBaseline
      ? Boolean(changedSinceStart && curDirBy && curDirBy !== member)
      : Boolean(curDir && curDir.by && curDir.by !== member && Number(curDir.at) >= frozenAtSec && frozenAtSec > 0);
    if (peerCommittedNewer) {
      applied.push('direction_already');
      const wantText = (!dText || dText === DEFAULT_DIRECTION || dText === '기본값') ? DEFAULT_DIRECTION : dText;
      const effCurText = curDirText || DEFAULT_DIRECTION;
      if (sameWords(wantText) !== sameWords(effCurText)) {
        yieldedDirection = {
          proposed: wantText,
          peerBy: curDirBy,
          peerText: effCurText,
          peerHostAt: curDirHostAt,
          ownHostAt: latestHostAtSec || 0,
        };
      }
    } else if (!dText || dText === DEFAULT_DIRECTION || dText === '기본값') {
      if (curDir) {
        delete state.direction;
        state.direction_rev = curDirRev + 1;
        state.direction_by = member;
        state.direction_at = nowSec;
        state.direction_host_at = latestHostAtSec || 0;
        changed = true;
        applied.push('direction_reset');
      } else {
        applied.push('direction_same');
      }
    } else if (!curDir || sameWords(curDir.text) !== sameWords(dText)) {
      state.direction = {
        text: dText,
        by: member,
        at: nowSec,
        host: latestHostText ? (hostName || '') : '',
        host_text: latestHostText || '',
        ...(latestHostAtSec > 0 ? { host_at: latestHostAtSec } : {}),
        report: reportId,
      };
      state.direction_rev = curDirRev + 1;
      state.direction_by = member;
      state.direction_at = nowSec;
      state.direction_host_at = latestHostAtSec || 0;
      changed = true;
      applied.push('direction_set');
    } else {
      applied.push('direction_same');
    }
  }

  if (hasExplicitStanding) {
    const dedupNew = [];
    const seen = new Set();
    for (const raw of standing) {
      const t = str(raw);
      if (!t) continue;
      const w = sameWords(t);
      if (!w || seen.has(w)) continue;
      seen.add(w);
      dedupNew.push(t);
    }

    const oldOpen = me.standing.filter(isObj);
    const newWanted = new Set(dedupNew.map(sameWords));
    const keptByWord = new Map();
    for (const it of oldOpen) {
      const w = sameWords(it.text);
      if (w && newWanted.has(w) && !keptByWord.has(w)) {
        keptByWord.set(w, it);
      } else {
        me.closed.push({ ...it, state: 'done', close_host_text: latestHostText || '', closed_at: nowSec });
        changed = true;
        applied.push('standing_done');
      }
    }

    const nextOpen = [];
    for (const t of dedupNew) {
      const w = sameWords(t);
      const existing = keptByWord.get(w);
      if (existing) {
        if (existing.text !== t) {
          existing.text = t;
          existing.changed = nowSec;
          delete existing.check;
          changed = true;
          applied.push('standing_text');
        }
        nextOpen.push(existing);
      } else {
        state.seq = (Number.isInteger(state.seq) ? state.seq : 0) + 1;
        nextOpen.push({
          id: `s${state.seq}`,
          kind: 'role',
          text: t,
          host: latestHostText ? (hostName || '') : '',
          host_text: latestHostText || '',
          at: nowSec,
          changed: nowSec,
          report: reportId,
        });
        changed = true;
        applied.push('standing_add');
      }
    }
    const orderChanged = nextOpen.length !== oldOpen.length || nextOpen.some((it, i) => it.id !== oldOpen[i]?.id);
    if (orderChanged) changed = true;
    me.standing = nextOpen;
  }

  if (me.project !== undefined) {
    delete me.project;
    changed = true;
    applied.push('project_clear');
  }

  if (changed) {
    const tmp = `${f}.${process.pid}.${crypto.randomUUID()}.tmp`;
    try {
      fs.writeFileSync(tmp, `${JSON.stringify(state, null, 1)}\n`, 'utf8');
      fs.renameSync(tmp, f);
    } catch (e) {
      try { fs.rmSync(tmp, { force: true }); } catch { /* ignore cleanup error */ }
      return { changed: false, applied: [], error: String(e?.message || e).slice(0, 120) };
    }
  }
  return { changed, applied, state, ...(yieldedDirection ? { yieldedDirection } : {}) };
}

// Renders the block injected at the head of Sonnet's Turn 1 (neutral descriptive style, fixed timestamp for prefix caching).
export function renderStrategyBlock(brief, { settledNotes = [] } = {}) {
  if (!isObj(brief)) return '';
  const actionRules = Array.isArray(brief.action_rules) ? brief.action_rules.map((x) => str(x)).filter(Boolean) : [];
  const hasActionRules = actionRules.length > 0;
  const hasGoal = Boolean(str(brief.goal));
  const hasRoadmap = Array.isArray(brief.roadmap) && brief.roadmap.length > 0;
  const hasCautions = Array.isArray(brief.cautions) && brief.cautions.length > 0;
  const hasFree = Boolean(str(brief.free));
  const hasWhy = Boolean(str(brief.why));
  if (!hasActionRules && !hasGoal && !hasRoadmap && !hasCautions && !hasFree && !hasWhy && !str(brief.id)) return '';
  const when = str(brief.at_text);
  const basedOn = Number.isInteger(brief.based_on_report) && brief.based_on_report > 0 ? brief.based_on_report : null;
  const meta = [brief.id || 's1', ...(basedOn ? [`보고 #${basedOn} 시점 상태 기준`] : []), ...(when ? [`${when} 정리`] : [])];
  const lines = [`심층 생각 (${meta.join(' · ')}):`];
  if (hasActionRules) {
    lines.push('- 지금 적용할 행동 조건:');
    for (const r of actionRules) lines.push(`  · ${r}`);
  }
  if (hasRoadmap) {
    lines.push(`- 큰 흐름: ${brief.roadmap.map((s, i) => `${i + 1}) ${s}`).join(' → ')}`);
  }
  if (hasGoal) lines.push(`- 지금 방향: ${brief.goal}${hasWhy ? ` (${brief.why})` : ''}`);
  else if (!hasRoadmap && (hasFree || hasWhy || str(brief.id))) {
    lines.push(`- 지금 방향: 뚜렷한 목표 없이 쉬어 가는 흐름${hasWhy ? ` (${brief.why})` : ''}`);
  }
  if (str(brief.done_when)) lines.push(`- 마무리 기준: ${brief.done_when}`);
  if (hasCautions) {
    lines.push('- 경험 유의점:');
    for (const c of brief.cautions) lines.push(`  · ${c}`);
  }
  if (hasFree) lines.push(`- 현장 여유: ${brief.free}`);
  if (settledNotes.length) lines.push(`- 이 방향 중 앞서 진행한 일: ${settledNotes.join(' → ')}`);
  lines.push('(호스트의 부탁과 시스템 프롬프트 끝단의 공동 방향·맡은 역할이 바탕이 되며, 당장의 몸 상태와 동료 협동에 맞춰 유연하게 움직인다. 이 정리 이후 이미 끝나거나 바뀐 단계·부탁은 현재 보고의 timeline·state 사실이 최신이다. 답 JSON 앞머리에 "strategy_align": "follow" | "detour" | "done" | "blocked"(선택 메모 "strategy_note")와 "why"를 먼저 정리한 뒤 그에 맞는 "decision"·"goal"/"plan"을 적는다.)');
  return lines.join('\n');
}

// Compact core block kept on incremental surface turns so action rules and direction stay in view.
export function renderStrategyCompactBlock(brief) {
  if (!isObj(brief)) return '';
  const actionRules = Array.isArray(brief.action_rules) ? brief.action_rules.map((x) => str(x)).filter(Boolean) : [];
  const hasContent = actionRules.length || str(brief.goal) || str(brief.done_when) || (Array.isArray(brief.cautions) && brief.cautions.length);
  if (!hasContent) return '';
  const ver = brief.id ? `${brief.id}${brief.rev ? `:r${brief.rev}` : ''}` : 's1';
  const lines = [`심층 생각 요약 (${ver}):`];
  if (actionRules.length) {
    lines.push('- 지금 적용할 행동 조건:');
    for (const r of actionRules) lines.push(`  · ${r}`);
  }
  if (str(brief.goal)) lines.push(`- 지금 방향: ${brief.goal}`);
  if (str(brief.done_when)) lines.push(`- 마무리 기준: ${brief.done_when}`);
  if (Array.isArray(brief.cautions) && brief.cautions.length) {
    lines.push('- 경험 유의점:');
    for (const c of brief.cautions.slice(0, 3)) lines.push(`  · ${cut(c, 110)}`);
  }
  lines.push('(답 JSON 앞머리에 "strategy_align": "follow" | "detour" | "done" | "blocked"(선택 "strategy_note")와 "why"를 먼저 정리한 뒤 그에 맞는 행동을 적는다.)');
  return lines.join('\n');
}

// Tracks open host orders by (id, cancelled/open, text) so self-answer transitions (받음 -> 따름/답함) and closed-order
// display aging do not spuriously re-wake Opus or mark a running refresh stale.
function orderSigOf(report, _worldLasting, _member, { answeredIds = null } = {}) {
  const orders = Array.isArray(report?.state?.work?.host_orders)
    ? report.state.work.host_orders
      .filter((o) => o && o.closed !== true && !['답함', '끝남', '밀려남'].includes(o.state) && !(answeredIds && answeredIds.has(o.id)))
      .map((o) => `${o.id}:${o.state === '멈춤' || o.state === '포기' ? o.state : 'open'}:${str(o.text)}`)
      .join('|')
    : '';
  return orders;
}

function isRejectedPlanRow(r) {
  if (!r || r.kind !== 'plan_result') return false;
  const res = str(r.result ?? r.d?.result);
  if (res === 'failed') return false;
  const dec = str(r.decision ?? r.d?.decision);
  const reason = str(r.reason ?? r.d?.reason);
  if (res === 'dropped' || res === 'rejected') return true;
  if (/refuse/i.test(dec)) return true;
  if (reason && /계획을\s*받지\s*않음|계획을\s*\d+단계까지만\s*받음|받지\s*않은\s*단계|부터\s*받지\s*않음|시작\s*못\s*함|거절|반려|불가|잘림|제외/.test(reason)) return true;
  return false;
}

function isGameRuleIndexQuery(q, text = '') {
  return Boolean(
    isObj(q)
    && str(q.q) === 'game'
    && str(q.op) === 'rule'
    && !str(q.target)
    && /게임 규칙|규칙\s*\d+개/.test(String(text || '')),
  );
}

const BLOCKED_SEARCH_RE = /열린 것 가운데 없음|열린 게임 지식에 없음|본 적 없는 제작대|열린 게임 지식·관측 기록에 없음|하나로 정하지 못함|모르는 낱말|질의를 처리하지 못함|본 적 없거나 기록에 없음/;

export function extractBlockedSurfaceRecalls(recallRounds = [], translate = (x) => x) {
  const out = [];
  if (!Array.isArray(recallRounds) || !recallRounds.length) return out;
  for (const rd of recallRounds) {
    for (const { q, hits, err, sent, lines } of rd?.items || []) {
      if (!q || !sent) continue;
      const bodyLines = lines.map((l) => l.text.trim()).filter(Boolean), bodyJoin = bodyLines.join(' / ');
      if (!err && isGameRuleIndexQuery(q, bodyJoin)) continue;
      if (!err && hits !== 0 && !BLOCKED_SEARCH_RE.test(bodyJoin)) continue;
      const reasonLine = bodyLines.find((l) => BLOCKED_SEARCH_RE.test(l) || /찾지 못함/.test(l)) || bodyLines[0] || (err ? `오류(${err})` : '일치하는 기록 0건');
      const line = `${translate(JSON.stringify(q))} → ${cut(translate(reasonLine), 180)}`;
      if (!out.includes(line)) out.push(line);
    }
  }
  return out;
}

const REJECTION_LABEL = /^(?:시작 전 반려|일부 단계 반려):\s*/;

function cleanPendingRejection(text) {
  const label = text.match(REJECTION_LABEL)?.[0] || '';
  const reason = cleanRejection(text.slice(label.length));
  return reason ? label + reason : '';
}

function extractTimelineRejections(report = {}, translate = (x) => x) {
  const tl = Array.isArray(report?.timeline) ? report.timeline : [];
  const lines = [];
  for (const ev of tl) {
    if (ev?.kind === 'answer_rejected' && str(ev.reason)) {
      const line = `시작 전 반려: ${cut(translate(str(ev.reason)), 200)}`;
      if (!lines.includes(line)) lines.push(line);
    } else if (ev?.kind === 'my_decision' && Array.isArray(ev.effects)) {
      for (const ef of ev.effects) {
        if (ef?.kind === 'answer_partial_rejected' && str(ef.detail)) {
          const line = `일부 단계 반려: ${cut(translate(str(ef.detail)), 200)}`;
          if (!lines.includes(line)) lines.push(line);
        }
      }
    }
  }
  return lines;
}

function cloneKnowledgeView(rawView) {
  if (!rawView) return null;
  const patterns = new Map();
  if (rawView.patterns instanceof Map) {
    for (const [k, s] of rawView.patterns) patterns.set(k, new Set(s || []));
  }
  const variants = new Map();
  if (rawView.variants instanceof Map) {
    for (const [k, m] of rawView.variants) variants.set(k, new Map(m || []));
  }
  return {
    ...rawView,
    open: new Set(rawView.open || []),
    seen: rawView.seen ? new Set(rawView.seen) : new Set(),
    fought: rawView.fought ? new Set(rawView.fought) : new Set(),
    patterns,
    variants,
    stations: rawView.stations ? new Set(rawView.stations) : new Set(),
    recipes: rawView.recipes ? new Set(rawView.recipes) : new Set(),
    drops: Array.isArray(rawView.drops) ? [...rawView.drops] : (rawView.drops ? [...rawView.drops] : []),
    players: rawView.players,
    hpSeen: rawView.hpSeen,
  };
}

function mergeKnowledgeViews(primary, extra) {
  if (!primary) return cloneKnowledgeView(extra);
  if (!extra) return primary;
  primary.players ??= extra.players;
  primary.hpSeen ??= extra.hpSeen;
  if (extra.open) {
    if (!primary.open) primary.open = new Set();
    for (const k of extra.open) primary.open.add(k);
  }
  if (extra.seen) {
    if (!primary.seen) primary.seen = new Set();
    for (const k of extra.seen) primary.seen.add(k);
  }
  if (extra.fought) {
    if (!primary.fought) primary.fought = new Set();
    for (const k of extra.fought) primary.fought.add(k);
  }
  if (extra.patterns instanceof Map) {
    if (!(primary.patterns instanceof Map)) primary.patterns = new Map();
    for (const [k, s] of extra.patterns) {
      let cur = primary.patterns.get(k);
      if (!cur) { cur = new Set(); primary.patterns.set(k, cur); }
      for (const p of s || []) cur.add(p);
    }
  }
  if (extra.variants instanceof Map) {
    if (!(primary.variants instanceof Map)) primary.variants = new Map();
    for (const [k, m] of extra.variants) {
      let cur = primary.variants.get(k);
      if (!cur) { cur = new Map(); primary.variants.set(k, cur); }
      for (const [vr, melee] of m || []) {
        cur.set(vr, Math.max(cur.get(vr) || 0, melee || 0));
      }
    }
  }
  if (extra.stations) {
    if (!primary.stations) primary.stations = new Set();
    for (const k of extra.stations) primary.stations.add(k);
  }
  if (extra.recipes) {
    if (!primary.recipes) primary.recipes = new Set();
    for (const k of extra.recipes) primary.recipes.add(k);
  }
  if (Array.isArray(extra.drops) && extra.drops.length) {
    const cur = Array.isArray(primary.drops) ? primary.drops : [];
    const seenSigs = new Set(cur.map((d) => JSON.stringify(d)));
    for (const d of extra.drops) {
      const sig = JSON.stringify(d);
      if (!seenSigs.has(sig)) {
        seenSigs.add(sig);
        cur.push(d);
      }
    }
    primary.drops = cur;
  }
  return primary;
}

function makeStubQueryCtx({ game, view, recvAt = Date.now(), tile = [0, 0], hostName = '', member = 'claude', world = '' }) {
  const safeView = cloneKnowledgeView(view) || { open: new Set(), seen: new Set(), fought: new Set(), patterns: new Map(), variants: new Map(), stations: new Set(), recipes: new Set(), drops: [] };
  const stubStore = {
    dir: '',
    rows: () => [],
    filtered: () => [],
    observationRows: () => ({ rows: [], excluded: [] }),
    keys: () => [],
    has: () => false,
    meta: () => ({ play: 0, hostName, lastCond: null }),
    known: () => ({ view: safeView, viewNote: '' }),
    heard: () => null,
    place: () => null,
    area: () => null,
    run: () => null,
    objKey: (id) => game?.byName?.get?.(id) || '',
  };
  return {
    dir: '', world, member, store: stubStore, game,
    view: safeView,
    viewNote: '', play: 0, cond: null, tile, recvAt, memTime: true, heard: null,
  };
}

function findUnopenedGameObjectHint(rawQuery, game, allowedObjects) {
  if (!game?.nodes || typeof rawQuery !== 'string' || !rawQuery.trim()) return null;
  const mentioned = extractMentionedObjectKeys([rawQuery], game);
  const unopened = [...mentioned].filter((k) => !allowedObjects?.has(k));
  return unopened.length ? unopened : null;
}

// a record's line with its time as a clock time; draw: rowLine (a meal as one line) or evLine (that record alone)
function clockLine(ctx, r, draw = rowLine) {
  const line = draw(ctx, r);
  return r.t > 0 ? line.replace(/^(\[e:[^\]]+\])\s+\S+(?:\s+전|\s+\d+:\d+)?/, `$1 ${clockAbs(r.t)}`) : line;
}

function mapRowsToLazyEvents(localCtx, rows, {
  game = null, hostName = '', allowedObjects = null, translate = (x) => x,
  minScanId = 0, onHostRaw = null,
} = {}) {
  return rows.map((r) => {
    const place = localCtx.store?.place?.(r) || null;
    const cell = Array.isArray(place?.cell) && place.cell.length >= 2
      ? `cell:${place.cell[0]},${place.cell[1]}`
      : (Array.isArray(place?.tile) && place.tile.length >= 2
        ? `cell:${Math.floor(place.tile[0] / 16)},${Math.floor(place.tile[1] / 16)}`
        : (place && Number.isFinite(place.cx) && Number.isFinite(place.cy)
          ? `cell:${place.cx},${place.cy}`
          : (place && Number.isFinite(place.x) && Number.isFinite(place.y) ? `cell:${Math.floor(place.x / 16)},${Math.floor(place.y / 16)}` : null)));
    const keys = [...new Set([...(r.keys || []), ...(r.ents || []), ...(r.about || []), ...(cell ? [cell] : []), ...(r.area ? [`area:${r.area}`] : [])])]
      .map((k) => (k.startsWith('enemy:') && game?.byName?.get(k.slice(6)) ? game.byName.get(k.slice(6)) : k));
    const namedKeys = [...new Set([...(r.named || []), ...(r.selfNamed || [])])]
      .filter((k) => typeof k === 'string' && (!k.startsWith('o:') || !allowedObjects || allowedObjects.has(k)));
    const isHostChat = (r.kind === 'chat' && (r.role === 'host' || (hostName && str(r.from).toLowerCase() === hostName.toLowerCase())));
    if (r.id > minScanId && (isHostChat || r.kind === 'order') && str(r.text ?? r.d?.text)) {
      // Only treat real host chat or initial order creation (`!r.was`) as a fresh host speech timestamp.
      const isInitialOrderOrChat = isHostChat || !str(r.was ?? r.d?.was);
      onHostRaw?.(str(r.text ?? r.d?.text), isInitialOrderOrChat ? (r.t || 0) : 0, r.id);
    }
    const isRejectedPlan = isRejectedPlanRow(r);
    let cachedLine = null;
    return {
      id: r.id,
      kind: r.kind,
      t: r.t || 0,
      play: r.play || 0,
      keys,
      isHostChat,
      isRejectedPlan,
      ...(namedKeys.length ? { namedKeys } : {}),
      get line() {
        if (cachedLine === null) cachedLine = translate(clockLine(localCtx, r));
        return cachedLine;
      },
    };
  });
}

function pickNewerHostHit(cur, unix, rawKeyOrToken = '', extraLine = '') {
  const u = Number.isFinite(unix) && unix > 0 ? Math.floor(unix) : 0;
  if (u <= 0) return cur;
  const tok = (rawKeyOrToken || extraLine) ? makeHostToken(u, rawKeyOrToken, extraLine) : '';
  if (!cur) return { unix: u, token: tok };
  if (tok && cur.token) {
    const pCur = parseHostToken(cur.token, cur.unix);
    const pNew = parseHostToken(tok, u);
    if (pCur && pNew && Math.abs(u - cur.unix) <= HOST_SPEECH_SKEW_SEC && pCur.keys.some((k) => pNew.keys.includes(k))) {
      const mergedUnix = Math.max(cur.unix, u);
      return { unix: mergedUnix, token: mergeHostTokens(mergedUnix, cur.token, tok) };
    }
  }
  if (u > cur.unix) return { unix: u, token: tok };
  if (u === cur.unix && tok && !cur.token) return { unix: u, token: tok };
  return cur;
}

function extractOpenOrdersSnapshot(side, report, answeredIds = null) {
  const out = [];
  if (side?.goal?.orders instanceof Map && (side.goal.known || side.goal.orders.size > 0)) {
    for (const o of side.goal.orders.values()) {
      if (!o || (answeredIds && answeredIds.has(o.id))) continue;
      const oState = str(o.state);
      const oText = str(o.text);
      if (!['받음', '따름', '미룸', '막힘'].includes(oState) || !oText) continue;
      const unix = Number.isFinite(o.unix) && o.unix > 0 ? Math.floor(o.unix) : 0;
      const line = o.line !== undefined && o.line !== null && str(String(o.line))
        ? str(String(o.line))
        : (unix > 0 ? `${unix}:${shortHostHash(oText)}` : '');
      out.push({ id: o.id, state: oState, text: oText, unix, ...(line ? { line } : {}) });
    }
    return out;
  }
  if (!side?.goal?.known && Array.isArray(report?.state?.work?.host_orders)) {
    for (const o of report.state.work.host_orders) {
      if (!o || o.closed === true || (answeredIds && answeredIds.has(o.id))) continue;
      const oState = str(o.state);
      const oText = str(o.text);
      if (!['받음', '따름', '미룸', '막힘'].includes(oState) || !oText) continue;
      const unix = Number.isFinite(o.unix) && o.unix > 0 ? Math.floor(o.unix) : 0;
      const line = o.line !== undefined && o.line !== null && str(String(o.line))
        ? str(String(o.line))
        : (unix > 0 ? `${unix}:${shortHostHash(oText)}` : '');
      out.push({ id: o.id, state: oState, text: oText, unix, ...(line ? { line } : {}) });
    }
  }
  return out;
}

// Freezes everything a strategy turn needs into plain immutable values so background execution never touches live ctx.
export function freezeStrategyInput({
  ctx, side = null, game, itemNames, root, world, member, memberName, names = DEFAULT_MEMBER_NAMES,
  report, reportId, reportUnix = null, recvAt = Date.now(), reasons = [], answeredIds = null, recentHostSpeech = null,
  turnHostRawTexts = null, latestHostText = '', latestHostAtSec = 0, turnHostHit = null,
  sigGoalId = null, sigKind = null, lastingEnabled = true, hubPolicy = '',
}) {
  const worldLasting = lastingEnabled ? readLastingState(root, world).state : null;
  const hostName = ctx?.store?.meta?.()?.hostName || report?.state?.world?.host?.name || '';
  const currSnap = extractSnapshot(report, { worldLasting, member, names, hostName, answeredIds, recentHostSpeech, hubPolicy });
  const orderSig = orderSigOf(report, worldLasting, member, { answeredIds });
  const lastingDir = isObj(worldLasting?.direction) ? str(worldLasting.direction.text) : '';
  const lastingDirRev = Number.isInteger(worldLasting?.direction_rev) ? worldLasting.direction_rev : 0;
  const lastingStanding = Array.isArray(worldLasting?.members?.[member]?.standing)
    ? worldLasting.members[member].standing.map((x) => `${x.id}:${x.text}`).join('|')
    : '';

  const rawView = ctx?.view || (!ctx?.store && game?.nodes && game?.edges ? viewForCall(game, null, report) : null);
  const view = cloneKnowledgeView(rawView);

  const storeKeys = ctx?.store?.keys ? [...ctx.store.keys()] : [];
  const allowedObjects = allowedObjectsOf(game, view, storeKeys);
  if (game && report?.state?.world?.can_do?.hunt) {
    for (const k of extractHuntObjectKeys(report.state.world.can_do.hunt, game)) {
      allowedObjects.add(k);
    }
  }
  const knownPeople = new Set([hostName, memberName].filter(Boolean));
  const knownBiomes = new Set();
  for (const k of storeKeys) {
    if (k.startsWith('p:')) knownPeople.add(k.slice(2));
    if (k.startsWith('area:')) knownBiomes.add(k);
  }
  if (Array.isArray(report?.state?.world?.visible_players)) {
    for (const p of report.state.world.visible_players) if (p?.name) knownPeople.add(p.name);
  }
  if (Array.isArray(report?.state?.world?.team?.members)) {
    for (const m of report.state.world.team.members) if (m?.name) knownPeople.add(m.name);
  }

  const protectedNames = new Set([...(itemNames?.protectedNames?.(report) || []), hostName, memberName].filter(Boolean));
  const translate = (text) => (itemNames?.enabled && text ? itemNames.translateText(text, { protectedNames }) : text);

  const rawTile = ctx?.tile || (() => {
    const t = String(report?.state?.body?.me?.tile || '');
    const m = /^\s*(-?\d+)\s*,\s*(-?\d+)\s*$/.exec(t);
    return m ? [Number(m[1]), Number(m[2])] : [0, 0];
  })();
  const frozenStock = side?.stock || ctx?.stock || null;
  const frozenBaseChests = side?.stock ? baseChestKeysOf(side.stock) : (ctx?.baseChests || null);
  const fallbackCtx = (ctx?.store && (!ctx.dir || !fs.existsSync(path.join(String(ctx.dir), 'events.jsonl'))))
    ? { ...ctx, game: ctx.game || game, memTime: true, view: view || ctx.view, tile: rawTile, recvAt }
    : null;

  // Strictly verbatim host chat and host orders only (never Deep-Thought authored direction/standing or Surface outputs).
  const hostSpeechPool = [
    ...(Array.isArray(turnHostRawTexts) ? turnHostRawTexts : []),
    ...(Array.isArray(report?.state?.work?.host_orders) ? report.state.work.host_orders.map((o) => str(o?.text)) : []),
    ...(Array.isArray(report?.timeline) ? report.timeline.filter((ev) => ev?.kind === 'chat' && ev.host).map((ev) => str(ev.text)) : []),
  ].filter(Boolean);
  const ensFreeze = (WORLD_RE.test(String(world || '')) && root && member)
    ? ensureDurableStateAt(root, world, member)
    : { ok: false, state: null };
  const prevStateForFreeze = ensFreeze.ok ? ensFreeze.state : null;
  const freezeAfterEventId = prevStateForFreeze?.last_event_id || 0;
  const persistedHostKeys = Array.isArray(prevStateForFreeze?.host_mentioned_keys) ? prevStateForFreeze.host_mentioned_keys : null;

  let events = [];
  let allEventIds = new Set();
  let maxEventId = 0;
  let deferDiskEvents = false;
  let playSec = 0;
  let condStr = '';
  let joinSess = '';
  let sessionEndId = null;
  let maxHostEventAtSec = latestHostAtSec || 0;
  let freshHostHit = turnHostHit && turnHostHit.unix > 0 ? { ...turnHostHit } : null;
  const diskEvFile = (root && WORLD_RE.test(String(world || '')) && member) ? path.join(root, world, member, 'events.jsonl') : '';
  const hasDiskEvents = Boolean(ctx?.dir && fs.existsSync(path.join(String(ctx.dir), 'events.jsonl')))
    || Boolean(diskEvFile && fs.existsSync(diskEvFile) && !fallbackCtx);
  if (ctx?.store?.rows) {
    const meta = ctx.store.meta?.() || {};
    playSec = meta?.play || ctx.play || 0;
    const c = meta?.lastCond || ctx.cond;
    if (c) condStr = `체력${c.hp ?? '?'}·무기Lv${c.w ?? c.wlv ?? '?'}·방어Lv${c.a ?? c.alv ?? '?'}·도구Lv${c.t ?? c.tlv ?? '?'}`;
    const jb = extractJoinBoundary(ctx.store);
    const allRows = jb.allRows;
    maxEventId = allRows.length ? (allRows.at(-1)?.id || 0) : 0;
    joinSess = jb.joinSess;
    sessionEndId = jb.sessionEndId;
    if (!fallbackCtx && hasDiskEvents) {
      // Defer full row mapping onto background `executeRefresh` (`openIsolatedQueryCtx`) so `/v1/plan` stays O(1) on large worlds.
      deferDiskEvents = true;
    } else if (typeof ctx.store.place === 'function') {
      allEventIds = new Set(allRows.map((r) => r.id).filter(Number.isInteger));
      const mealFiltered = typeof ctx.store.meals === 'function' ? oneMeal(ctx, allRows) : allRows;
      const localCtx = { ...ctx, memTime: false };
      events = mapRowsToLazyEvents(localCtx, mealFiltered, {
        game,
        hostName,
        allowedObjects,
        translate,
        minScanId: 0,
        onHostRaw: (txt, tSec, rid) => {
          if (!persistedHostKeys || rid > freezeAfterEventId) hostSpeechPool.push(txt);
          if (tSec > 0 && rid > freezeAfterEventId) {
            if (tSec > maxHostEventAtSec) maxHostEventAtSec = tSec;
            freshHostHit = pickNewerHostHit(freshHostHit, tSec, shortHostHash(txt));
          }
        },
      });
    }
  } else if (!fallbackCtx && diskEvFile && fs.existsSync(diskEvFile)) {
    const tail = readDiskJoinTail(diskEvFile);
    if (tail) {
      joinSess = tail.joinSess;
      sessionEndId = tail.sessionEndId;
      maxEventId = tail.maxEventId;
      deferDiskEvents = true;
    }
  }
  const baseMs = recvAt > 0 ? recvAt : Date.now();
  const reportAtMs = Math.round(asOfSec({ report_unix: reportUnix }, baseMs) * 1000);
  const reportNowSec = Math.round(reportAtMs / 1000);
  if (Array.isArray(report?.timeline)) {
    for (const ev of report.timeline) {
      if (ev?.kind === 'chat' && ev.host && str(ev.text)) {
        const agoSec = Number.isFinite(Number(ev.ago_s)) ? Math.max(0, Math.round(Number(ev.ago_s))) : 0;
        const cUnix = Math.max(1, reportNowSec - agoSec);
        if (cUnix > maxHostEventAtSec) maxHostEventAtSec = cUnix;
        freshHostHit = pickNewerHostHit(freshHostHit, cUnix, shortHostHash(ev.text));
      }
    }
  }

  const hostMentionedObjects = new Set([
    ...(persistedHostKeys || []),
    ...extractMentionedObjectKeys(hostSpeechPool, game),
  ]);

  return {
    world, member, memberName, names, hostName, report, side, reportId, reportAtMs, recvAt, reasons: [...reasons],
    sigGoalId, sigKind,
    tile: rawTile, view, stock: frozenStock, baseChests: frozenBaseChests, fallbackCtx,
    playSec, condStr, joinSess, sessionEndId, maxEventId, deferDiskEvents,
    orderSig, lastingDir, lastingDirRev, lastingStanding,
    latestHostText, latestHostAtSec: maxHostEventAtSec, freshHostHit, currSnap,
    game, allowedObjects, hostMentionedObjects,
    turnHostRawTexts: Array.isArray(turnHostRawTexts) ? [...turnHostRawTexts] : [],
    knownPeople, knownBiomes: ctx?.store ? knownBiomes : (knownBiomes.size ? knownBiomes : null),
    events, allEventIds, translate, answeredIds: answeredIds ? new Set(answeredIds) : null,
  };
}

const SKIP_DIGEST_KINDS = new Set(['session_start', 'goal_start', 'goal_continue']);
const isProtectedDigestEvent = (e) => Boolean(
  e && (e.kind === 'order' || e.isHostChat || e.isRejectedPlan || e.kind === 'down' || e.kind === 'boss_kill'),
);

export function formatEventDigest(events = [], afterId = 0, { initialTail = 0, maxEvents = 60, extraRejectedLines = [], extraBlockedRecalls = [] } = {}) {
  const eligible = events.filter((e) => {
    if (e.id <= afterId || SKIP_DIGEST_KINDS.has(e.kind)) return false;
    if (e.kind === 'plan_result') return Boolean(e.isRejectedPlan);
    return true;
  });
  let slice = eligible;
  let omitted = 0;
  let preservedEarly = [];
  const cap = initialTail > 0 ? initialTail : maxEvents;
  if (cap > 0 && eligible.length > cap) {
    const cutIdx = eligible.length - cap;
    const early = eligible.slice(0, cutIdx);
    // Never lose host conversations/orders, rejected plans, downs, or boss kills across a 6-minute check window.
    preservedEarly = afterId > 0 ? early.filter(isProtectedDigestEvent) : [];
    omitted = cutIdx - preservedEarly.length;
    slice = [...preservedEarly, ...eligible.slice(cutIdx)];
  }
  const folded = [];
  if (omitted > 0) folded.push(`(앞선 일반 사건 ${omitted}건은 생략됨 — 특정 대상·지역·사건은 lookup으로 조회 가능)`);
  let prevPattern = '', repeat = 0;
  for (const e of slice) {
    if (isProtectedDigestEvent(e)) {
      if (repeat > 0) { folded.push(`  (비슷한 사건 ${repeat}회 이어짐)`); repeat = 0; }
      folded.push(e.line);
      prevPattern = '';
      continue;
    }
    const pat = `${e.kind}:${e.line.replace(/^\[e:[^\]]+\]\s+\S+\s+\S+\s+/, '').replace(/\d+/g, '#')}`;
    if (pat === prevPattern) { repeat++; continue; }
    if (repeat > 0) { folded.push(`  (비슷한 사건 ${repeat}회 이어짐)`); repeat = 0; }
    folded.push(e.line);
    prevPattern = pat;
  }
  if (repeat > 0) folded.push(`  (비슷한 사건 ${repeat}회 이어짐)`);

  const joinedBody = folded.join('\n');
  const dedupRej = (extraRejectedLines || []).filter((line) => line && !joinedBody.includes(line.replace(REJECTION_LABEL, '')));
  if (dedupRej.length) {
    folded.push('[시작 전 반려·축소된 계획]', ...dedupRej.map((l) => `- ${l}`));
  }
  if (Array.isArray(extraBlockedRecalls) && extraBlockedRecalls.length) {
    folded.push('[현장 판단에서 막힌 검색]', ...extraBlockedRecalls.map((l) => `- ${l}`));
  }
  if (!folded.length) return '지난 점검 뒤 기록된 새 사건: 별다른 사건 없음';
  return folded.join('\n');
}

const MEMO_TAG_GROUPS = Object.freeze({
  전투: ['전투', '싸움', '교전', '보스', '위험', '쓰러짐', '사망', '피격', '후퇴', '도주', '철수'],
  보스: ['보스', '사냥'],
  채집: ['채집', '수확', '농사', '밭', '식량', '요리'],
  채굴: ['채굴', '광맥', '광석', '벽', '굴'],
  기지: ['기지', '정비', '제작', '제련', '시설', '상자', '장비', '세팅', '보관'],
  약속: ['약속', '호스트', '부탁', '동행', '협동', '동료', '역할'],
  탐험: ['탐험', '정찰', '이동', '길', '방향', '발견'],
  무덤: ['무덤', '쓰러짐', '사망', '회수'],
});

const VALID_MEMO_WATCH_FILTERS = new Set(['active', 'off', 'any', 'none']);

function summarizeSurfaceAction(answer) {
  if (!isObj(answer)) return '';
  const dec = str(answer.decision).toLowerCase();
  if (dec !== 'set') return dec;
  const st = (Array.isArray(answer.plan) && answer.plan.length ? answer.plan[0] : answer.goal);
  if (!isObj(st)) return 'set';
  const parts = [str(st.do), str(st.item), str(st.second), str(st.where)].filter(Boolean);
  return parts.join(' ') || 'set';
}

function buildWatchEventEntries(watchLog, answer, translate = (x) => x, reportNowSec = 0) {
  if (!isObj(watchLog)) return [];
  const out = [];
  const lastAction = cut(translate(summarizeSurfaceAction(answer)), 120);
  const lastWhy = cut(translate(str(answer?.why)), 200);
  const lastSay = cut(translate(str(answer?.say)), 200);
  const atSec = Number.isFinite(reportNowSec) && reportNowSec > 0 ? Math.floor(reportNowSec) : 0;

  if (watchLog.reasked && Array.isArray(watchLog.matched) && watchLog.matched.length) {
    const msVal = Number.isFinite(watchLog.reask_ms) && watchLog.reask_ms >= 0 ? Math.round(watchLog.reask_ms) : null;
    const okReask = watchLog.reask_ok === true;
    const isChanged = okReask && watchLog.changed === true;
    const isUnchanged = okReask && watchLog.changed !== true;
    const isFailed = !okReask;
    const errText = isFailed ? cut(str(watchLog.reask_error || 'failed'), 160) : '';
    for (const mid of watchLog.matched) {
      const cleanId = str(mid);
      if (!/^m\d+$/.test(cleanId)) continue;
      out.push({
        memoId: cleanId,
        changed: isChanged ? 1 : 0,
        unchanged: isUnchanged ? 1 : 0,
        failed: isFailed ? 1 : 0,
        cooldownSkipped: 0,
        minMs: msVal,
        maxMs: msVal,
        lastAction,
        lastWhy,
        lastSay,
        lastError: errText,
        lastAtSec: atSec,
      });
    }
  }

  if (Array.isArray(watchLog.cooldown_skipped) && watchLog.cooldown_skipped.length) {
    for (const mid of watchLog.cooldown_skipped) {
      const cleanId = str(mid);
      if (!/^m\d+$/.test(cleanId)) continue;
      out.push({
        memoId: cleanId,
        changed: 0,
        unchanged: 0,
        failed: 0,
        cooldownSkipped: 1,
        minMs: null,
        maxMs: null,
        lastAction,
        lastWhy,
        lastSay,
        lastError: '',
        lastAtSec: atSec,
      });
    }
  }

  return out;
}

function formatMemoDetailLine(m, game, { currentGoalId = null, playSec = null, activeIds = null } = {}) {
  const cond = m.gear_cond ? ` · 당시 ${m.gear_cond}` : '';
  const { isInactive, stateTag, wDropped, wActive } = memoStateInfo(m, { activeIds, currentGoalId, playSec });
  const supState = stateTag ? ` · ${stateTag}` : '';
  const staleState = (!isInactive && isObj(m.stale)) ? ' · 근거변경-재검토' : '';
  const watchStateLabel = stateTag || (wDropped ? '해제' : (wActive ? '활성' : '만료'));
  const watch = m.watch
    ? ` · 재확인-${watchStateLabel}(${formatWatchTag(m.watch, (x) => keyLabel(x, game), { active: wActive, dropped: wDropped, inactiveReason: stateTag, playSec, currentGoalId })})`
    : '';
  const based = Array.isArray(m.based_on) && m.based_on.length ? ` · 근거:${m.based_on.join(',')}` : '';
  const links = (m.links || []).map((x) => keyLabel(x, game)).join(', ');
  return `[메모 ${m.id} · ${MEMO_NOTE} · ${m.at_text || m.at_utc || ''} · 상황:${m.situation || '경험'}${cond}${based}${supState}${staleState}${watch}] ${m.text}${links ? ` (연결: ${links})` : ''}`;
}

function prepareNormalizedQueryObject(rawQ, itemNames, game = null, allowedObjects = null) {
  const q = { ...rawQ };
  for (const f of ['target', 'place', 'key']) {
    if (typeof q[f] === 'string') q[f] = normalizeAreaInQueryString(q[f]);
  }
  let normed = q;
  if (itemNames?.normalizeRecall) {
    const [n0] = itemNames.normalizeRecall([q]);
    if (n0) normed = n0;
  }
  // Support kg alias names (e.g. "거대 애벌레" -> BossLarva) when normalizeRecall did not resolve a unique allowed object.
  if (game?.nodes && (normed._nameError || /[가-힣]/.test(String(normed.target || '')))) {
    const canResolveAlias = normed.q === 'about' || (normed.q === 'game' && ['how', 'uses', 'station'].includes(str(normed.op)));
    if (canResolveAlias && typeof normed.target === 'string') {
      const parts = normed.q === 'game' ? normed.target.split(/[,，、]/) : [normed.target];
      let resolvedAny = false;
      const mapped = parts.map((p) => {
        const pt = p.trim();
        if (!/[가-힣]/.test(pt)) return pt;
        const hits = [...extractMentionedObjectKeys([pt], game)].filter((k) => !allowedObjects || allowedObjects.has(k));
        if (hits.length === 1 && game.nodes[hits[0]]?.name) {
          resolvedAny = true;
          return game.nodes[hits[0]].name;
        }
        return pt;
      });
      if (resolvedAny) {
        normed = { ...normed, target: mapped.join(', ') };
        delete normed._nameError;
      }
    }
  }
  return normed;
}

function classifyLookupBlock({ text = '', hits = 0, err = null, q = null }) {
  if (/열린 것 가운데 없음|열린 게임 지식에 없음|본 적 없는 제작대|열린 게임 지식·관측 기록에 없음/.test(text)) return 'unopened_game_knowledge';
  if (err) return `error:${err}`;
  if (isGameRuleIndexQuery(q, text)) return null;
  if (hits === 0) return 'zero_hits';
  return null;
}

function rawAboutTargetOf(q) {
  if (!isObj(q)) return str(q);
  return str(q.target ?? q.key ?? q.id ?? q.name ?? q.item ?? q.text ?? q.place);
}

function resolveTargetCreatureKeys(rawTarget, prepTarget, game) {
  if (!game?.nodes) return [];
  const keys = new Set();
  for (const rawCand of [str(rawTarget), str(prepTarget)]) {
    if (!rawCand) continue;
    // Never treat explicit biome (`area:Larva`), person (`p:`), goal (`g:`), tile/cell, or event/memo IDs as creature names.
    if (/^\s*(?:area|p|player|g|tile|cell|e|m|s|r):/i.test(rawCand)) continue;
    let cand = rawCand.replace(/^\s*n:\s*/i, '').trim();
    const oLead = /^(o:\d+)(?:\s+\S.*)?$/.exec(cand);
    if (oLead) cand = oLead[1];
    if (!cand) continue;
    if (/^o:\d+$/.test(cand) && game.nodes[cand]?.type === 'Creature') {
      keys.add(cand);
      continue;
    }
    if (resolveBiomeCode(cand)) continue;
    const byNameKey = game.byName?.get?.(cand);
    if (byNameKey && game.nodes[byNameKey]?.type === 'Creature') keys.add(byNameKey);
    for (const k of extractMentionedObjectKeys([cand], game)) {
      if (game.nodes[k]?.type === 'Creature') keys.add(k);
    }
  }
  return [...keys];
}

function isUnseenBlockedCreatureTarget(rawTarget, prepTarget, game, linkEnv, queryCtx) {
  const cKeys = resolveTargetCreatureKeys(rawTarget, prepTarget, game);
  if (!cKeys.length) return false;
  return cKeys.every((k) => (
    !queryCtx?.view?.seen?.has?.(k)
    && !linkEnv?.allowedObjects?.has?.(k)
    && !linkEnv?.hostMentionedObjects?.has?.(k)
  ));
}

// The gear lines the mod made for this member's deep thought (body.gear_facts.deep: its gear sets, the pieces to judge — `first`: they are the whole bag —,
// a line when the bag is nearly full, a line when the base's chests are to be judged), with the line of its empty slots (emptySlotLine). '' when there is none of them.
export function renderGearBlock(deep, emptyLine = '') {
  const news = gearItems(deep?.new), lines = [str(deep?.bag?.line), str(deep?.stock?.line)].filter(Boolean);
  const head = deep?.first === true ? '가방 장비 전부' : '새로 얻었거나 현장이 정한 장비';
  return [
    ...setLines(deep?.sets),
    ...(emptyLine ? [emptyLine] : []),
    ...(news.length ? [`${head} — 남길지 버릴지 정할 것이 있으면 답의 "gear"에 적는다:`, ...news.map((g) => `- ${g.text}`)] : []),
    ...lines,
  ].join('\n');
}
// The mod's list as this turn shows it. A list made before the mod heard which one this session saw last (`seen` older than gear_seen) still holds what was
// shown then: those pieces are left out, but for the ones the surface judged since, and it is no first list. Numbers for the base's chests the mod has not
// taken yet: the chests are not asked about again. A list of gear sets the mod has not taken yet goes along as `sets.sent`.
export function unseenGear(deep, session) {
  if (!deep) return null;
  const last = session?.gear_seen, applied = Number(deep.applied) || 0;
  const { first, stock, sets, ...out } = deep;
  const again = last && Number.isFinite(deep.seen) && last.at > deep.seen;
  if (again) out.new = gearItems(deep.new).filter((g) => Number(str(g.id).slice(1)) >= last.next || g.judged > last.at);
  const waiting = Array.isArray(session?.gear_out) ? session.gear_out.filter((b) => b.at > applied) : [];
  const sent = waiting.findLast((b) => b.sets);
  return {
    ...out, ...(first && !again ? { first } : {}), ...(stock && !waiting.some((b) => b.stock) ? { stock } : {}),
    ...(sets ? { sets: { ...sets, ...(sent ? { sent: JSON.parse(sent.sets).sets } : {}) } } : {}),
  };
}
const gearItems = (list) => (Array.isArray(list) ? list.filter((g) => isObj(g) && str(g.id) && str(g.text)) : []);

function resolveMemoSearchQuery(item, {
  memos = [], activeList = [], activeIds = new Set(),
  linkEnv = {}, game = null, queryCtx = null, currentGoalId = null, playSec = null,
}) {
  const toStrList = (v) => (Array.isArray(v)
    ? v.map((x) => str(String(x ?? ''))).filter(Boolean)
    : (typeof v === 'string' && str(v) ? [str(v)] : []));

  const rawWatch = item.watch !== undefined && item.watch !== null && str(String(item.watch))
    ? str(String(item.watch)).toLowerCase()
    : '';
  if (rawWatch && !VALID_MEMO_WATCH_FILTERS.has(rawWatch)) {
    const body = `[조회 ${JSON.stringify(item)}] watch 값 "${item.watch}"은 잘못됨 — 허용 값: active|off|any|none`;
    return { body, logEntry: { q: item, hits: 0, err: 'arg', blocked_why: 'error:arg', chars: body.length } };
  }

  const rawDoList = toStrList(item.do);
  const doList = [...new Set(rawDoList.map((raw) => {
    const v = verbOf(str(raw).toLowerCase());
    return v && VALID_WATCH_DO.has(v) ? v : null;
  }).filter(Boolean))];
  if (rawDoList.length > 0 && !doList.length) {
    const body = `[조회 ${JSON.stringify(item)}] do 값 "${rawDoList.join(', ')}"은 유효한 목표 행동이 아님 — 허용 동사: ${[...VALID_WATCH_DO].join('·')}`;
    return { body, logEntry: { q: item, hits: 0, err: 'arg', blocked_why: 'error:arg', chars: body.length } };
  }
  const doSet = new Set(doList);

  const tagTokens = [...new Set([...toStrList(item.tag), ...toStrList(item.situation)])];
  const rawTargets = toStrList(item.target);
  const textTerms = [...new Set([str(item.text), str(item.keyword)].filter(Boolean))];
  const includeAll = item.all === true;

  const searchAllowedObjects = new Set([
    ...(linkEnv?.allowedObjects || []),
    ...(linkEnv?.hostMentionedObjects || []),
  ]);
  const searchLinkEnv = {
    ...linkEnv,
    allowedObjects: searchAllowedObjects,
  };

  const targetKeys = new Set();
  let blockedCreatureCount = 0;
  let sawUnopenedObject = false;
  for (const rawT of rawTargets) {
    if (isUnseenBlockedCreatureTarget(rawT, rawT, game, linkEnv, queryCtx)) {
      blockedCreatureCount++;
      continue;
    }
    const normT = normalizeAreaInQueryString(rawT);
    let resolved = normalizeLinkToken(normT, searchLinkEnv);
    if (!resolved.length && game?.nodes && !/^\s*(?:area|p|player|g|tile|cell|e|m|s|r):/i.test(normT)) {
      resolved = [...extractMentionedObjectKeys([normT], game)].filter((k) => searchAllowedObjects.has(k));
    }
    if (resolved.length) {
      for (const k of resolved) targetKeys.add(k);
    } else if (findUnopenedGameObjectHint(rawT, game, searchAllowedObjects)) {
      sawUnopenedObject = true;
    }
  }

  if (rawTargets.length > 0 && targetKeys.size === 0) {
    if (blockedCreatureCount === rawTargets.length) {
      const body = `[조회 ${JSON.stringify(item)}] 아직 이 캐릭터의 열린 게임 지식·관측 기록에 없음(직접 목격하기 전)`;
      return { body, logEntry: { q: item, hits: 0, err: null, blocked_why: 'unopened_game_knowledge', chars: body.length } };
    }
    if (sawUnopenedObject || blockedCreatureCount > 0) {
      const body = `[조회 ${JSON.stringify(item)}] 아직 이 캐릭터의 열린 게임 지식·관측 기록에 없음(직접 보거나 관련 제작대가 열리기 전)`;
      return { body, logEntry: { q: item, hits: 0, err: null, blocked_why: 'unopened_game_knowledge', chars: body.length } };
    }
    const body = `[조회 ${JSON.stringify(item)}] 일치하는 대상을 찾지 못함`;
    return { body, logEntry: { q: item, hits: 0, err: null, blocked_why: 'zero_hits', chars: body.length } };
  }

  const matchesMemo = (m) => {
    if (!m?.id) return false;
    if (tagTokens.length) {
      const sitLow = str(m.situation).toLowerCase();
      const tagOk = tagTokens.some((tok) => {
        if (Object.hasOwn(MEMO_TAG_GROUPS, tok)) {
          return MEMO_TAG_GROUPS[tok].some((kw) => sitLow.includes(kw.toLowerCase()));
        }
        return sitLow.includes(tok.toLowerCase());
      });
      if (!tagOk) return false;
    }
    if (doSet.size > 0) {
      const watchDo = Array.isArray(m.watch?.do) ? m.watch.do : [];
      if (!watchDo.some((d) => doSet.has(d))) return false;
    }
    if (targetKeys.size > 0) {
      const hasHit = (m.links || []).some((k) => targetKeys.has(k))
        || (m.watch?.keys || []).some((k) => targetKeys.has(k));
      if (!hasHit) return false;
    }
    if (rawWatch) {
      const hasWatch = isObj(m.watch);
      const { wActive } = memoStateInfo(m, { activeIds, currentGoalId, playSec });
      if (rawWatch === 'active' && !wActive) return false;
      if (rawWatch === 'off' && (!hasWatch || wActive)) return false;
      if (rawWatch === 'any' && !hasWatch) return false;
      if (rawWatch === 'none' && hasWatch) return false;
    }
    if (textTerms.length) {
      const hay = `${m.text || ''}\n${m.situation || ''}\n${m.watch?.note || ''}`.toLowerCase();
      if (!textTerms.every((t) => hay.includes(t.toLowerCase()))) return false;
    }
    return true;
  };

  const pool = (includeAll ? [...memos] : [...activeList]).sort((a, b) => memoNum(b.id) - memoNum(a.id));
  const matched = pool.filter(matchesMemo);

  const condParts = [];
  if (tagTokens.length) condParts.push(`tag=${tagTokens.join(',')}`);
  if (doList.length) condParts.push(`do=${doList.join(',')}`);
  if (rawTargets.length) condParts.push(`target=${rawTargets.join(',')}`);
  if (rawWatch) condParts.push(`watch=${rawWatch}`);
  if (textTerms.length) condParts.push(`text=${textTerms.join(',')}`);
  const condSummary = condParts.join(' · ');

  const hasExplicitPage = item.page !== undefined && item.page !== null && item.page !== '';
  const parsedPageNum = hasExplicitPage
    ? (/^-?\d+$/.test(String(item.page).trim()) ? Number(String(item.page).trim()) : NaN)
    : 1;

  if (!matched.length) {
    if (hasExplicitPage && (!Number.isInteger(parsedPageNum) || parsedPageNum < 1 || parsedPageNum > 1)) {
      const body = `page ${item.page}은 없음: 이 질의의 결과는 모두 0쪽(일치하는 메모 없음)`;
      return { body, logEntry: { q: item, hits: 0, err: 'arg', blocked_why: 'error:arg', chars: body.length } };
    }
    const header = `메모 검색 결과 (일치 0건${condSummary ? ` · 조건: ${condSummary}` : ''}${includeAll ? ' · 과거 기록 포함' : ''}, 최신순, ${MEMO_NOTE}):`;
    if (!includeAll) {
      const inactiveHits = memos.filter((m) => m?.id && !activeIds.has(m.id) && matchesMemo(m)).length;
      if (inactiveHits > 0) {
        const baseQuery = { q: 'memos' };
        if (item.tag !== undefined) baseQuery.tag = item.tag;
        if (item.situation !== undefined) baseQuery.situation = item.situation;
        if (item.do !== undefined) baseQuery.do = item.do;
        if (item.target !== undefined) baseQuery.target = item.target;
        if (item.watch !== undefined) baseQuery.watch = item.watch;
        if (item.text !== undefined) baseQuery.text = item.text;
        if (item.keyword !== undefined) baseQuery.keyword = item.keyword;
        const body = `${header}\n과거 대체/정리된 기록 ${inactiveHits}건 있음 — ${JSON.stringify({ ...baseQuery, all: true })}로 조회 가능`;
        return { body, logEntry: { q: item, hits: 0, err: null, blocked_why: 'zero_hits', chars: body.length } };
      }
    }
    const body = `${header} 일치하는 메모 없음`;
    return { body, logEntry: { q: item, hits: 0, err: null, blocked_why: 'zero_hits', chars: body.length } };
  }

  const headerLine = `메모 검색 결과 (일치 ${matched.length}건${condSummary ? ` · 조건: ${condSummary}` : ''}${includeAll ? ' · 과거 기록 포함' : ''}, 최신순, ${MEMO_NOTE}):`;
  const allLines = matched.map((m) => renderMemoLine(m, game, { activeIds, currentGoalId, playSec }));

  const singlePageLen = headerLine.length + allLines.reduce((acc, l) => acc + l.length + 1, 0);
  let pages;
  if (singlePageLen <= PAGE_CHARS) {
    pages = [allLines];
  } else {
    const footerReserve = 120;
    const pageBudget = Math.max(500, PAGE_CHARS - headerLine.length - 1 - footerReserve);
    pages = [];
    let cur = [];
    let curChars = 0;
    for (const line of allLines) {
      const addLen = (cur.length ? 1 : 0) + line.length;
      if (cur.length && curChars + addLen > pageBudget) {
        pages.push(cur);
        cur = [line];
        curChars = line.length;
      } else {
        cur.push(line);
        curChars += addLen;
      }
    }
    if (cur.length) pages.push(cur);
  }

  if (!Number.isInteger(parsedPageNum) || parsedPageNum < 1 || parsedPageNum > pages.length) {
    const body = `page ${item.page}은 없음: 이 질의의 결과는 모두 ${pages.length}쪽(1부터)`;
    return { body, logEntry: { q: item, hits: 0, err: 'arg', blocked_why: 'error:arg', chars: body.length } };
  }

  const pageLines = pages[parsedPageNum - 1];
  let body;
  if (pages.length === 1) {
    body = [headerLine, ...pageLines].join('\n');
  } else {
    const nextNote = parsedPageNum < pages.length ? ` · 이어 보기는 같은 질의에 "page":${parsedPageNum + 1}` : ' · 마지막 쪽';
    const footerLine = `(모두 ${matched.length}건 · ${parsedPageNum}/${pages.length}쪽${nextNote})`;
    body = [headerLine, ...pageLines, footerLine].join('\n');
  }
  return {
    body,
    logEntry: {
      q: item,
      hits: matched.length,
      err: null,
      ...(pages.length > 1 || parsedPageNum > 1 ? { page: parsedPageNum, pages: pages.length } : {}),
      chars: body.length,
    },
  };
}

export function resolveLookupRound(lookupItems, {
  memos = [], history = [], events = [], linkEnv, game = null, itemNames = null, queryCtx = null, translate = (x) => x,
  currentGoalId = null, playSec = null, room = Infinity, gearDeep = null,
  gearAnswers = new Map(),   // each {"q":"gear"} query -> its answer (gear-calc.mjs), reckoned before the round
}) {
  const blocks = [];   // one block and one log line each, in the same order
  const log = [];
  const cuts = [];     // block number -> {parts, stop} (fitRoom): a list of records without pages, given as far as a page goes and it fits
  // items: what parts are made of; name(x): its number; last: the number the lookup ends at
  const cutList = (parts, items, name, last) => {
    if (parts.length > 1) cuts[blocks.length] = { parts, stop: (n) => `(모두 ${items.length}건 가운데 ${n}건, ${name(items[n - 1])}까지 실음. 이어 보기는 "${name(items[n])}~${last}")` };
  };
  // e:number: the records themselves, each bite of a meal too (events, where there is no store: one line a meal)
  const rows = queryCtx?.store?.rows?.() || [], lineCtx = { ...queryCtx, memTime: false };
  const eventsAt = (lo, hi) => (rows.length ? rows : events).filter((e) => e.id >= lo && e.id <= hi).map((e) => ({ id: e.id, line: rows.length ? translate(clockLine(lineCtx, e, evLine)) : e.line })).filter((e) => e.line);
  const memoById = new Map(memos.map((m) => [m.id, m]));
  const histById = new Map(history.map((h) => [h.id, h]));
  const activeList = activeMemos(memos);
  const activeIds = new Set(activeList.map((m) => m.id));
  const formatDetail = (m) => formatMemoDetailLine(m, game, { currentGoalId, playSec, activeIds });
  const formatLinkedMemos = (linked) => `\n[연결된 심층 메모]\n${linked.map((m) => `  ${formatDetail(m)}`).join('\n')}`;

  const matchingMemosForKeys = (keys) => {
    if (!keys?.length) return [];
    const keySet = new Set(keys);
    return activeList.filter((m) => (m.links || []).some((lk) => keySet.has(lk)) || (m.watch?.keys || []).some((wk) => keySet.has(wk)));
  };

  const from = [];     // where each lookup's blocks start
  for (const item of lookupItems) {
    from.push(blocks.length);
    if (isObj(item)) {
      if (item.q === 'gear') {
        const { text, ...found } = gearAnswers.get(item), body = translate(text);
        blocks.push(body);
        log.push({ q: item, ...found, chars: body.length });
        continue;
      }
      if (str(item.q).toLowerCase() === 'memos') {
        const { body, logEntry } = resolveMemoSearchQuery(item, {
          memos, activeList, activeIds, linkEnv, game, queryCtx, currentGoalId, playSec,
        });
        blocks.push(body);
        log.push(logEntry);
        continue;
      }
      const qWithTarget = (item.q === 'about' && !str(item.target) && rawAboutTargetOf(item))
        ? { ...item, target: rawAboutTargetOf(item) }
        : item;
      const qPrep = prepareNormalizedQueryObject(qWithTarget, itemNames, game, linkEnv?.allowedObjects);
      const rawAboutTgt = rawAboutTargetOf(item);
      const prepAboutTgt = rawAboutTargetOf(qPrep);
      if (qPrep.q === 'about' && isUnseenBlockedCreatureTarget(rawAboutTgt, prepAboutTgt, game, linkEnv, queryCtx)) {
        const label = rawAboutTgt || prepAboutTgt;
        const body = `[조회 "${label}"] 아직 이 캐릭터의 열린 게임 지식·관측 기록에 없음(직접 목격하기 전)`;
        blocks.push(body);
        log.push({ q: item, hits: 0, err: null, blocked_why: 'unopened_game_knowledge', chars: body.length });
        continue;
      }
      if (queryCtx?.store) {
        const rq = runQueries(queryCtx, [qPrep]);
        let body = translate(rq.text);
        let hits = rq.log?.[0]?.hits ?? 0;
        const err = rq.log?.[0]?.err || null;
        if (!err && isGameRuleIndexQuery(qPrep, body)) hits = Math.max(1, hits);
        if (qPrep.q === 'about' && (rawAboutTgt || prepAboutTgt)) {
          const linkKeys = normalizeLinkToken(normalizeAreaInQueryString(rawAboutTgt || prepAboutTgt), linkEnv);
          const relMemos = matchingMemosForKeys(linkKeys);
          if (relMemos.length) {
            body += formatLinkedMemos(relMemos);
            hits += relMemos.length;
          }
        }
        const blockedWhy = classifyLookupBlock({ text: body, hits, err, q: qPrep });
        blocks.push(body);
        log.push({ q: item, hits, err, ...(blockedWhy ? { blocked_why: blockedWhy } : {}), chars: body.length });
      } else {
        const msg = `[조회 ${JSON.stringify(item)}] 기억 저장소가 아직 열리지 않아 조회할 수 없음`;
        blocks.push(msg);
        log.push({ q: item, hits: 0, err: 'no_store', blocked_why: 'error:no_store', chars: msg.length });
      }
      continue;
    }

    const raw = str(item);
    if (!raw) continue;
    const qTrim = raw.toLowerCase();

    if (qTrim === 'gear:bag' || qTrim === 'gear:chest') {
      const chest = qTrim === 'gear:chest', items = gearItems((chest ? gearDeep?.stock : gearDeep?.bag)?.items);
      const body = items.length
        ? translate(`[${chest ? `상자 장비 ${gearDeep.stock.pieces}개 · 품목 ${items.length}가지` : `가방 장비 ${items.length}개`}]\n${items.map((g) => g.text).join('\n')}`)
        : `[조회 "${raw}"] 이번에는 ${chest ? '상자 장비 목록이 없음(기지 상자 장비를 정하라는 줄이 있을 때만 실림)' : '가방 장비 목록이 없음'}`;
      blocks.push(body);
      log.push({ q: raw, hits: items.length, err: null, ...(!items.length ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
      continue;
    }

    if (qTrim === 'gear:sets') {
      const sets = gearDeep?.sets, body = sets ? setsListing(sets, itemNames) : `[조회 "${raw}"] 이번에는 세팅 목록이 실려 오지 않음`;
      blocks.push(body);
      log.push({ q: raw, hits: sets ? 1 : 0, err: null, ...(!sets ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
      continue;
    }

    if (qTrim === 'memos' || qTrim === '*' || qTrim === '목차' || qTrim === '기억') {
      const sortedActive = [...activeList].sort((a, b) => memoNum(b.id) - memoNum(a.id));
      const body = renderMemoIndex(memos, game, { currentGoalId, playSec, sortedActive });
      const [head, first, ...rest] = body.split(/\n(?=- m\d+ )/);
      if (first && sortedActive.length > 1) {
        const parts = [`${head}\n${first}`, ...rest];
        if (parts.length > 1) {
          cuts[blocks.length] = {
            parts,
            stop: (n) => {
              const newestRemId = sortedActive[n]?.id;
              const oldestRemId = sortedActive.at(-1)?.id;
              return `(모두 ${sortedActive.length}건 가운데 ${n}건, ${sortedActive[n - 1].id}까지 실음. 이어 보기는 "${oldestRemId}~${newestRemId}")`;
            },
          };
        }
      }
      blocks.push(body);
      log.push({ q: raw, hits: sortedActive.length, err: null, chars: body.length });
      continue;
    }

    const rangeMatch = /^m:?(\d+)\s*~\s*m:?(\d+)$/i.exec(qTrim);
    if (rangeMatch) {
      const lo = Math.min(Number(rangeMatch[1]), Number(rangeMatch[2]));
      const hi = Math.max(Number(rangeMatch[1]), Number(rangeMatch[2]));
      const hitMemos = memos.filter((m) => {
        const n = Number(String(m?.id || '').replace(/\D+/g, ''));
        return n >= lo && n <= hi;
      });
      const memoLines = hitMemos.map(formatDetail);
      cutList(memoLines, hitMemos, (m) => m.id, `m${hi}`);
      const body = hitMemos.length
        ? memoLines.join('\n')
        : `[조회 "${raw}"] 일치하는 메모 기록을 찾지 못함`;
      blocks.push(body);
      log.push({ q: raw, hits: hitMemos.length, err: null, ...(!hitMemos.length ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
      continue;
    }

    if (/^m:?\d+$/i.test(qTrim)) {
      const id = `m${qTrim.replace(/^m:?/i, '')}`;
      if (memoById.has(id)) {
        const m = memoById.get(id);
        const lines = [formatDetail(m)];
        if (isObj(m.stale) && Array.isArray(m.stale.changes) && m.stale.changes.length) {
          const chDesc = m.stale.changes.map((c) => `${c.from} → ${c.by || '정리됨'}`).join(', ');
          lines.push(`  바뀐 근거: ${chDesc}`);
        }
        for (const lk of m.links || []) {
          if (lk.startsWith('e:')) {
            const eid = Number(lk.slice(2));
            for (const e of eventsAt(eid, eid)) lines.push(`  ${e.line}`);
          }
        }
        const body = lines.join('\n');
        blocks.push(body);
        log.push({ q: raw, hits: 1, err: null, chars: body.length });
      } else {
        const body = `[조회 "${raw}"] 해당 번호의 심층 메모가 없음`;
        blocks.push(body);
        log.push({ q: raw, hits: 0, err: null, blocked_why: 'zero_hits', chars: body.length });
      }
      continue;
    }

    if (/^s:?\d+$/i.test(qTrim)) {
      const id = `s${qTrim.replace(/^s:?/i, '')}`;
      if (histById.has(id)) {
        const h = histById.get(id);
        const road = Array.isArray(h.roadmap) && h.roadmap.length ? h.roadmap.map((s, i) => `${i + 1}) ${s}`).join(' → ') : '-';
        const rulesPart = Array.isArray(h.action_rules) && h.action_rules.length ? ` / 행동 조건: ${h.action_rules.join('; ')}` : '';
        const body = `[심층 생각 ${h.id} 원문 · ${h.at_text || h.at_utc}] 방향: ${h.goal || '(휴식)'} / 흐름: ${road} / 배경: ${h.why || '-'} / 마무리: ${h.done_when || '-'}${rulesPart} / 유의점: ${(h.cautions || []).join('; ') || '-'}${h.free ? ` / 여유: ${h.free}` : ''}`;
        blocks.push(body);
        log.push({ q: raw, hits: 1, err: null, chars: body.length });
      } else {
        const body = `[조회 "${raw}"] 해당 번호의 심층 생각 이력이 없음`;
        blocks.push(body);
        log.push({ q: raw, hits: 0, err: null, blocked_why: 'zero_hits', chars: body.length });
      }
      continue;
    }

    const evRange = /^e:(\d+)(?:~(\d+))?$/i.exec(qTrim);
    if (evRange) {
      const ends = [Number(evRange[1]), Number(evRange[2] ?? evRange[1])], lo = Math.min(...ends), hi = Math.max(...ends);
      const hitEvs = eventsAt(lo, hi);
      const evLines = hitEvs.map((e) => `[사건 e:${e.id}] ${e.line}`);
      cutList(evLines, hitEvs, (e) => `e:${e.id}`, hi);
      const body = hitEvs.length
        ? evLines.join('\n')
        : `[조회 "${raw}"] 해당 번호의 사건 기록을 찾지 못함`;
      blocks.push(body);
      log.push({ q: raw, hits: hitEvs.length, err: null, ...(!hitEvs.length ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
      continue;
    }

    // General target string (enemy, item, biome, person): use full `runQueries` `about` when a full MemIndex/DbStore is open (no 8-event cap!)
    // plus any linked Deep-Thought memos; fall back to full event scan when running against a lightweight store without `byKey`.
    const normRaw = normalizeAreaInQueryString(raw);
    const keys = normalizeLinkToken(normRaw, linkEnv);
    const relMemos = matchingMemosForKeys(keys);

    if (typeof queryCtx?.store?.byKey === 'function' && queryCtx.store.rows().length > 0) {
      const qPrep = prepareNormalizedQueryObject({ q: 'about', target: normRaw }, itemNames, game, linkEnv?.allowedObjects);
      if (isUnseenBlockedCreatureTarget(raw, qPrep.target, game, linkEnv, queryCtx)) {
        const body = `[조회 "${raw}"] 아직 이 캐릭터의 열린 게임 지식·관측 기록에 없음(직접 목격하기 전)`;
        blocks.push(body);
        log.push({ q: raw, hits: 0, err: null, blocked_why: 'unopened_game_knowledge', chars: body.length });
        continue;
      }
      const rq = runQueries(queryCtx, [qPrep]);
      let body = translate(rq.text);
      let hits = rq.log?.[0]?.hits ?? 0;
      const err = rq.log?.[0]?.err || null;
      if (relMemos.length) {
        body += formatLinkedMemos(relMemos);
        hits += relMemos.length;
      } else if (hits === 0 && findUnopenedGameObjectHint(raw, game, linkEnv?.allowedObjects)) {
        body = `[조회 "${raw}"] 아직 이 캐릭터의 열린 게임 지식·관측 기록에 없음(직접 보거나 관련 제작대가 열리기 전)`;
      }
      const blockedWhy = classifyLookupBlock({ text: body, hits, err, q: qPrep });
      blocks.push(body);
      log.push({ q: raw, hits, err, ...(blockedWhy ? { blocked_why: blockedWhy } : {}), chars: body.length });
      continue;
    }

    if (!keys.length) {
      const unopened = findUnopenedGameObjectHint(raw, game, linkEnv?.allowedObjects);
      const body = unopened
        ? `[조회 "${raw}"] 아직 이 캐릭터의 열린 게임 지식·관측 기록에 없음(직접 보거나 관련 제작대가 열리기 전)`
        : `[조회 "${raw}"] 일치하는 기록을 찾지 못함`;
      blocks.push(body);
      log.push({ q: raw, hits: 0, err: null, blocked_why: unopened ? 'unopened_game_knowledge' : 'zero_hits', chars: body.length });
      continue;
    }

    for (const k of keys) {
      const kMemos = matchingMemosForKeys([k]);
      const linkedEvIds = new Set();
      for (const m of kMemos) {
        for (const lk of m.links || []) {
          if (lk.startsWith('e:')) linkedEvIds.add(Number(lk.slice(2)));
        }
      }
      const relEvs = [];
      for (const eid of linkedEvIds) {
        relEvs.push(...eventsAt(eid, eid));
      }
      // All matching events without any `.slice(-8)` cutoff.
      const matchedEvs = events.filter((e) => !linkedEvIds.has(e.id) && ((e.keys || []).includes(k) || (e.namedKeys || []).includes(k)));
      const lines = [`[조회 ${keyLabel(k, game)} (${k})]`];
      for (const m of kMemos) lines.push(`  ${formatDetail(m)}`);
      for (const e of [...relEvs, ...matchedEvs]) lines.push(`  ${e.line}`);
      const hits = kMemos.length + relEvs.length + matchedEvs.length;
      if (lines.length === 1) lines.push('  연결된 메모나 사건 없음');
      const body = lines.join('\n');
      blocks.push(body);
      log.push({ q: raw, hits, err: null, ...(!hits ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
    }
  }

  const fits = fitRoom(blocks.map((text, i) => ({ name: JSON.stringify(log[i].q), text, ...cuts[i] })), room, 2);
  fits.forEach((x, i) => { if (!x.sent) log[i].sent = false; else log[i].chars = x.text.length; });
  // sent: the lookups whose every block went in
  return { text: fits.map((x) => x.text).join('\n\n'), log, sent: lookupItems.filter((_, i) => fits.slice(from[i], from[i + 1]).every((x) => x.sent)) };
}

export function createStrategy({
  root, logsDir = null, home, cfg = {}, table = null, names = DEFAULT_MEMBER_NAMES, game = null, itemNames = createItemNames(game),
  llmCall,   // async ({ tag, way, model, effort, system, turn, session, timeoutMs, signal }) -> llm result
  wayReady = null,
  wayRecheck = null,
  precisionTacticReady = null,
  lastingOn = null,
  hub = null,
  now = () => Date.now(),
}) {
  let hubRef = hub || null;
  const busy = new Set();               // `${world}/${member}` currently running Opus
  const inFlight = new Map();           // `${world}/${member}` -> { lastEventId, hasDown }
  const pending = new Map();            // `${world}/${member}` -> { reasons: Set, latestInput, signalGoalId, signalKind }
  const forceFreshNext = new Set();     // `${world}/${member}` forced to rebuild recovery session after stale CLI discard
  const latestOrderSigs = new Map();    // `${world}/${member}` -> latest orderSig seen by /v1/plan
  const latestJoinState = new Map();    // `${world}/${member}` -> { joinSess, sessionEndId } seen by /v1/plan
  const lastAutoWorkByPk = new Map();   // `${world}/${member}` -> latest confirmed autonomous work snapshot
  const backoffUntil = new Map();       // `${world}/${member}` -> timestamp ms
  const failStreaks = new Map();        // `${world}/${member}` -> count
  const stalledStreaks = new Map();     // `${world}/${member}` -> consecutive goal_stalled count
  const store = createStrategyStore({ root });
  // Dedicated isolated FileStore memory opener so background Deep-Thought queries never race with foreground /v1/plan MemIndex or SQLite state.
  const strategyOpenMemory = createMemoryOpener(viewForCall);

  const uCfg = () => (isObj(cfg?.upperStrategy) ? cfg.upperStrategy : {});
  const resolveContextLimits = () => {
    const rawCompact = Number(uCfg().compactTokens);
    const hasCustomCompact = Number.isFinite(rawCompact) && rawCompact > 0;
    return {
      compactLimit: hasCustomCompact ? rawCompact : DEFAULT_COMPACT_TOKENS,
      lookupLimit: hasCustomCompact ? rawCompact : DEFAULT_LOOKUP_CONTEXT_TOKENS,
    };
  };
  const isOn = (member) => {
    if (logsDir && fs.existsSync(path.join(logsDir, MARK_OFF))) return false;
    const markOn = !!(logsDir && fs.existsSync(path.join(logsDir, MARK_ON)));
    const u = cfg?.upperStrategy;
    if (!markOn && (u === false || u?.on === false)) return false;
    const members = Array.isArray(u?.members) ? u.members : DEFAULT_STRATEGY_MEMBERS;
    return members.includes(member);
  };

  const modelEntryFor = (member) => upperStrategyEntry(member, cfg, table);

  const entryStatusFor = (member) => {
    const entry = modelEntryFor(member);
    const prob = upperStrategyEntryProblem(entry);
    if (prob) return { ...entry, ready: false, error: 'config', detail: prob };
    if (typeof wayReady === 'function') {
      const ws = wayReady(entry.way);
      if (!ws?.ready) return { ...entry, ready: false, error: ws?.error || 'not_ready', detail: ws?.detail || 'not ready' };
    }
    return { ...entry, ready: true, error: null, detail: '' };
  };

  const isLastingOn = () => (typeof lastingOn === 'function'
    ? !!lastingOn()
    : (cfg?.lasting?.on !== false && !(logsDir && fs.existsSync(path.join(logsDir, 'lasting.off')))));
  const readWorldLasting = (world) => (isLastingOn() ? readLastingState(root, world).state : null);

  const isEntryReady = (member) => entryStatusFor(member).ready;
  const ensureEntryReady = async (member) => {
    const st = entryStatusFor(member);
    if (st.ready) return true;
    if (typeof wayRecheck === 'function' && st.way && st.error !== 'config' && st.error !== 'spawn') {
      await wayRecheck(st.way);
      return entryStatusFor(member).ready;
    }
    return false;
  };

  function isAutonomousWork(report, memberName = '') {
    const work = report?.state?.work;
    const gn = work?.goal_now;
    if (!isObj(gn)) return false;
    if (str(gn.by) !== 'me') return false;
    const text = str(gn.text);
    if (!text || text === '없음') return false;
    if (Number(gn.max_order) > 0) return false;
    if (Array.isArray(work?.host_orders) && work.host_orders.some((o) => o && o.closed !== true && str(o.state) === '따름')) {
      return false;
    }
    const coop = report?.state?.world?.team?.coop;
    if (Array.isArray(coop)) {
      const meLow = str(memberName).toLowerCase();
      const inPartnerCoop = coop.some((c) => {
        if (!isObj(c)) return false;
        const st = str(c.state).toLowerCase();
        if (['done', 'cancelled', 'canceled', 'closed', 'expired', '끝남', '취소', '만료'].includes(st)) return false;
        if (str(c.role).toLowerCase() === 'partner') return true;
        if (!c.role && meLow && Array.isArray(c.partners) && c.partners.some((p) => str(p).toLowerCase() === meLow)) return true;
        return false;
      });
      if (inPartnerCoop) return false;
    }
    return true;
  }

  function extractAutoWorkSnapshot(report, side = null, { reportId = null, joinSess = '', sessionEndId = null, translate = (x) => x } = {}) {
    const work = report?.state?.work || {};
    const gn = work.goal_now || {};
    const rawText = str(gn.text);
    const title = cut(translate(rawText), 100);
    const pl = isObj(work.plan) ? work.plan : null;
    const st = isObj(work.step) ? work.step : null;
    const tile = str(report?.state?.body?.me?.tile);
    const progParts = [];
    if (pl && Number.isInteger(pl.step) && Number.isInteger(pl.of) && pl.of > 1) {
      progParts.push(`${pl.step}/${pl.of}단계`);
    }
    const doneCount = Number.isInteger(st?.have) ? st.have : (Number.isInteger(st?.acquired) ? st.acquired : null);
    if (st && doneCount !== null && Number.isInteger(st.count) && st.count > 0) {
      progParts.push(`${doneCount}/${st.count}`);
    }
    if (tile) progParts.push(`위치 (${tile})`);
    const rawNextList = Array.isArray(pl?.next) && pl.next.length
      ? pl.next
      : (Array.isArray(pl?.stopped?.left) ? pl.stopped.left : []);
    const next = cut(rawNextList.map((s) => translate(str(s))).filter(Boolean).join(' → '), 120);
    const gNow = side?.goal?.known ? (side.goal.now || side.goal.plan_now || null) : null;
    let prevDo = str(gNow?.do).toLowerCase();
    let prevItem = str(gNow?.item);
    let prevMode = str(gNow?.mode).toLowerCase();
    let prevSecond = str(gNow?.second);
    if (!prevDo && pl?.now) {
      const toks = str(pl.now).split(/\s+/);
      if (/^[a-z_]+$/.test(toks[0] || '')) prevDo = toks[0];
      if (toks[1] && !toks[1].includes('=') && !toks[1].includes(':') && !/^\d+$/.test(toks[1])) prevItem = toks[1];
      if (!prevMode) {
        const mm = /\bmode=([a-z_]+)/i.exec(str(pl.now));
        if (mm) prevMode = mm[1].toLowerCase();
      }
    }
    if (!prevDo && str(gn.running)) {
      const m = /^([a-z_]+)(?::([A-Za-z0-9_]+))?/.exec(str(gn.running));
      if (m) { prevDo = m[1]; if (m[2] && !prevItem) prevItem = m[2]; }
    }
    const prevWhere = str(gn.where);
    const goalSig = `${prevDo}:${prevItem}:${prevMode}:${prevSecond}:${sameWords(rawText)}`;
    return {
      reportId: Number.isInteger(reportId) ? reportId : null,
      title,
      rawText,
      progress: cut(progParts.join(' · '), 120),
      next,
      prevDo,
      prevItem,
      prevMode,
      prevSecond,
      prevWhere,
      goalSig,
      joinSess,
      sessionEndId,
    };
  }

  function isDifferentTargetGoal(sourceSnap, answer, report, isHostGoalCmd = false) {
    if (!sourceSnap) return false;
    if (isHostGoalCmd && str(answer?.decision) !== 'set') {
      const curHostGoalText = str(report?.state?.work?.goal_now?.text);
      return Boolean(curHostGoalText && sameWords(curHostGoalText) !== sameWords(sourceSnap.rawText));
    }
    const dec = str(answer?.decision);
    if (dec === 'hold') return true;
    if (dec !== 'set') return false;
    const firstStep = (Array.isArray(answer?.plan) && answer.plan.length) ? answer.plan[0] : answer?.goal;
    if (!isObj(firstStep)) return false;
    const newDo = str(firstStep.do).toLowerCase();
    const newItem = str(firstStep.item);
    const newMode = str(firstStep.mode).toLowerCase();
    const newSecond = str(firstStep.second);
    const newWhere = str(firstStep.where);
    if (!sourceSnap.prevDo) return true;
    if (newDo !== sourceSnap.prevDo) return true;
    if ((newItem || sourceSnap.prevItem) && newItem.toLowerCase() !== sourceSnap.prevItem.toLowerCase()) return true;
    if ((newMode || sourceSnap.prevMode) && newMode !== (sourceSnap.prevMode || '')) return true;
    if ((newSecond || sourceSnap.prevSecond) && newSecond.toLowerCase() !== (sourceSnap.prevSecond || '').toLowerCase()) return true;
    if ((newWhere || sourceSnap.prevWhere) && newWhere !== sourceSnap.prevWhere) return true;
    return false;
  }

  const writeLog = (entry) => {
    if (!logsDir) return;
    try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify({ t: new Date(now()).toISOString(), ...entry }) + '\n'); }
    catch { /* log errors never stop bridge operation */ }
  };

  function openIsolatedQueryCtx(frozen, report) {
    if (frozen.fallbackCtx) return frozen.fallbackCtx;
    const evFile = root && frozen.world && frozen.member ? path.join(root, frozen.world, frozen.member, 'events.jsonl') : '';
    if (evFile && fs.existsSync(evFile)) {
      try {
        const c = strategyOpenMemory({
          root, world: frozen.world, member: frozen.member, game,
          tile: frozen.tile, report, side: frozen.side,
          recvAt: frozen.recvAt, joinEnd: true, includeReportView: true, reportId: frozen.reportId,
        });
        if (c && typeof c.then !== 'function') {
          c.memTime = true;
          if (frozen.stock) c.stock = frozen.stock;
          if (frozen.baseChests) c.baseChests = frozen.baseChests;
          if (frozen.view) c.view = mergeKnowledgeViews(c.view, frozen.view);
          return c;
        }
      } catch { /* fall back to stub */ }
    }
    if (game) {
      return makeStubQueryCtx({
        game, view: frozen.view, recvAt: frozen.recvAt, tile: frozen.tile,
        hostName: frozen.hostName, member: frozen.member, world: frozen.world,
      });
    }
    return null;
  }

  // Fast tail inspection of `events.jsonl` so `isRefreshStale()` detects a `session_end` or new `sess` written to disk
  // even before the next `/v1/plan` request arrives.
  function hasDiskJoinChanged(world, member, expectedJoinSess, expectedSessionEndId, frozenMaxEventId = 0) {
    const evFile = root && world && member ? path.join(root, world, member, 'events.jsonl') : '';
    const tail = readDiskJoinTail(evFile);
    if (!tail) return false;
    if (expectedJoinSess && tail.joinSess && tail.joinSess !== expectedJoinSess) return true;
    if (Number.isInteger(tail.sessionEndId) && tail.sessionEndId > 0) {
      if (Number.isInteger(expectedSessionEndId)) {
        if (tail.sessionEndId > expectedSessionEndId) return true;
      } else if (tail.sessionEndId > (frozenMaxEventId || 0)) {
        return true;
      }
    }
    return false;
  }

  // Executes one complete strategy refresh (with deterministic session recovery when needed and unlimited lookup rounds when allowLookup=true).
  async function executeRefresh(frozen, { sync = false, allowLookup = !sync, signal = null } = {}) {
    const ptReady = typeof precisionTacticReady === 'function' ? Boolean(await precisionTacticReady()) : false;
    if (!(await ensureEntryReady(frozen.member))) return { ok: false, error: 'not_ready', ms: 0 };
    const execReport = ptReady ? frozen.report : stripPrecisionTacticReport(frozen.report);
    const pk = `${frozen.world}/${frozen.member}`;
    const t0 = now();
    const { way, model, effort } = modelEntryFor(frozen.member);
    const loaded = store.loadForRefresh(frozen.world, frozen.member);
    if (!loaded.ok) {
      writeLog({
        world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons,
        ok: false, error: loaded.error || 'store_read', ...(loaded.detail ? { detail: loaded.detail } : {}), ms: now() - t0,
      });
      return { ok: false, error: loaded.error || 'store_read', ...(loaded.detail ? { detail: loaded.detail } : {}), ms: now() - t0 };
    }
    const prevState = loaded.state;
    const prevSession = loaded.session;
    const committedRev = loaded.committedRev;
    const memos = loaded.memos;
    const history = loaded.history;
    const hadUncommittedMemos = loaded.hadUncommittedMemos;
    const hadUncommittedHistory = loaded.hadUncommittedHistory;
    const hadCorruptMemos = loaded.hadCorruptMemos;
    const hadCorruptHistory = loaded.hadCorruptHistory;
    const snapshotPausedSeq = Number.isInteger(prevState?.paused_seq) ? prevState.paused_seq : 0;
    const afterEventId = prevState?.last_event_id || 0;
    const hasPersistedHostKeys = Array.isArray(prevState?.host_mentioned_keys);

    // Re-read live lasting.json and buffered inter-check observations at execution start so queued jobs never operate on stale roles/direction.
    const liveLasting = readWorldLasting(frozen.world);
    const expectedDirRev = Number.isInteger(liveLasting?.direction_rev) ? liveLasting.direction_rev : 0;
    const expectedDirText = isObj(liveLasting?.direction) ? str(liveLasting.direction.text) : '';
    const pendingSnap = store.takePendingSnapshot(frozen.world, frozen.member);
    if (!pendingSnap.ok) {
      backoffUntil.set(pk, now() + 30_000);
      writeLog({
        world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons,
        ok: false, error: pendingSnap.error || 'store_read', ...(pendingSnap.detail ? { detail: pendingSnap.detail } : {}), ms: now() - t0,
      });
      return { ok: false, error: pendingSnap.error || 'store_read', ...(pendingSnap.detail ? { detail: pendingSnap.detail } : {}), ms: now() - t0 };
    }
    const { obsNow, takenMaxSeq } = pendingSnap;
    const fmtEntry = (e, withCount = false, text = e.text) => (text && withCount && e.count > 1 ? `${text} (${e.count}회)` : text);
    const takenObs = {
      hostSpeech: obsNow.hostSpeech.map((e) => fmtEntry(e, false)),
      hostRawTexts: obsNow.hostRawTexts.map((e) => e.text),
      rejectedPlans: obsNow.rejectedPlans.map((e) => fmtEntry(e, true, ptReady ? e.text : cleanPendingRejection(e.text))).filter(Boolean),
      blockedRecalls: obsNow.blockedRecalls.map((e) => fmtEntry(e, true)),
      watchEvents: Array.isArray(obsNow.watchEvents) ? obsNow.watchEvents : [],
    };
    const mergedHostSpeech = [...new Set([...takenObs.hostSpeech, ...(frozen.currSnap?.recentHostSpeech || [])])];
    const liveHubPolicy = hubRef && typeof hubRef.summaryForMember === 'function'
      ? hubRef.summaryForMember(frozen.world, frozen.member)
      : (frozen.currSnap?.hubPolicy || '');
    const execSnap = execReport
      ? extractSnapshot(execReport, {
        precisionTacticReady: ptReady,
        worldLasting: liveLasting, member: frozen.member, names: frozen.names || names,
        hostName: frozen.hostName, answeredIds: frozen.answeredIds, recentHostSpeech: mergedHostSpeech,
        retreatOut: prevState?.retreat_out || null,
        retreatZeroCleared: prevState?.retreat_zero_cleared || null,
        hubPolicy: liveHubPolicy,
      })
      : {
        ...frozen.currSnap,
        hubPolicy: liveHubPolicy,
        ...(mergedHostSpeech.length ? { recentHostSpeech: mergedHostSpeech } : {}),
      };

    if (!execReport && !ptReady) {
      if (execSnap.canDo?.tactic !== undefined) {
        execSnap.canDo = { ...execSnap.canDo };
        delete execSnap.canDo.tactic;
      }
      if (execSnap.workNow?.tactic !== undefined) {
        execSnap.workNow = { ...execSnap.workNow };
        delete execSnap.workNow.tactic;
        if (!execSnap.workNow.goal_now && !execSnap.workNow.plan) execSnap.workNow = null;
      }
    }

    const queryCtx = openIsolatedQueryCtx(frozen, execReport);
    let execEvents = frozen.events;
    let execAllEventIds = frozen.allEventIds;
    let execHostAtSec = frozen.latestHostAtSec || 0;
    let execFreshHostHit = frozen.freshHostHit ? { ...frozen.freshHostHit } : null;
    for (const e of obsNow.hostSpeech || []) {
      if (Number.isSafeInteger(e?.atSec) && e.atSec > 0) {
        execFreshHostHit = pickNewerHostHit(execFreshHostHit, e.atSec, e.hostToken || shortHostHash(e.text));
      }
    }
    const refreshCutoffSec = Number.isFinite(prevState?.last_refresh_ms) && prevState.last_refresh_ms > 0
      ? Math.floor(prevState.last_refresh_ms / 1000) - 2
      : 0;
    if (frozen.side?.goal?.orders instanceof Map) {
      for (const o of frozen.side.goal.orders.values()) {
        if (o && str(o.state) === '받음' && Math.floor(Number(o.unix) || 0) > refreshCutoffSec) {
          const ou = Math.floor(Number(o.unix));
          execFreshHostHit = pickNewerHostHit(execFreshHostHit, ou, shortHostHash(o.text), o.line || '');
        }
      }
    } else if (!frozen.side?.goal?.known && Array.isArray(execReport?.state?.work?.host_orders)) {
      for (const o of execReport.state.work.host_orders) {
        if (o && o.closed !== true && str(o.state) === '받음' && Math.floor(Number(o.unix) || 0) > refreshCutoffSec) {
          const ou = Math.floor(Number(o.unix));
          execFreshHostHit = pickNewerHostHit(execFreshHostHit, ou, shortHostHash(o.text), o.line || '');
        }
      }
    }
    const extraDiskHostRaw = [];
    let effectiveExpectedEndId = frozen.sessionEndId;
    if (queryCtx?.store && queryCtx.dir && fs.existsSync(path.join(queryCtx.dir, 'events.jsonl'))) {
      const diskJb = extractJoinBoundary(queryCtx.store);
      if (diskJb.hasStore) {
        if (
          effectiveExpectedEndId === null
          && (!frozen.joinSess || diskJb.joinSess === frozen.joinSess)
          && diskJb.sessionEndId <= (frozen.maxEventId || 0)
        ) {
          effectiveExpectedEndId = diskJb.sessionEndId;
        }
        const curJ = latestJoinState.get(pk);
        if (!curJ || diskJb.sessionEndId > (curJ.sessionEndId ?? -1) || (diskJb.joinSess && diskJb.joinSess !== curJ.joinSess)) {
          latestJoinState.set(pk, { joinSess: diskJb.joinSess || curJ?.joinSess || '0', sessionEndId: diskJb.sessionEndId });
        }
      }
      const allRows = diskJb.allRows;
      if (frozen.deferDiskEvents || allRows.length > (frozen.allEventIds?.size || 0)) {
        execAllEventIds = new Set(allRows.map((r) => r.id).filter(Number.isInteger));
        const localCtx = { ...queryCtx, memTime: false };
        execEvents = mapRowsToLazyEvents(localCtx, oneMeal(queryCtx, allRows), {
          game,
          hostName: frozen.hostName,
          allowedObjects: frozen.allowedObjects,
          translate: frozen.translate,
          minScanId: hasPersistedHostKeys ? afterEventId : 0,
          onHostRaw: (txt, tSec, rid) => {
            if (!hasPersistedHostKeys || rid > afterEventId) extraDiskHostRaw.push(txt);
            if (tSec > 0 && rid > afterEventId) {
              if (tSec > execHostAtSec) execHostAtSec = tSec;
              execFreshHostHit = pickNewerHostHit(execFreshHostHit, tSec, shortHostHash(txt));
            }
          },
        });
      }
    }

    const strictHostPool = [
      ...takenObs.hostRawTexts,
      ...(frozen.turnHostRawTexts || []),
      ...extraDiskHostRaw,
    ].filter(Boolean);
    const execHostMentioned = new Set([
      ...(Array.isArray(prevState?.host_mentioned_keys) ? prevState.host_mentioned_keys : []),
      ...(frozen.hostMentionedObjects || []),
      ...extractMentionedObjectKeys(strictHostPool, game),
    ]);

    inFlight.set(pk, {
      lastEventId: execEvents.length ? execEvents.at(-1).id : (prevState?.last_event_id || 0),
      hasDown: frozen.reasons.includes('down'),
    });

    try {
      const system = strategyBriefFor(frozen.memberName, { precisionTacticReady: ptReady });
      const sysHash = crypto.createHash('sha256').update(system).digest('hex').slice(0, 8);
      const sysHashChanged = Boolean(prevSession?.sys_hash && prevSession.sys_hash !== sysHash)
        || Boolean(prevSession && !prevSession.sys_hash && isCliWay(way));
      const staleForced = forceFreshNext.has(pk) || Boolean(prevSession?.force_fresh_next);
      const { compactLimit, lookupLimit } = resolveContextLimits();
      const ttlLimitMs = (way === 'openai-api' || way === 'gemini-api') ? THIRTY_MIN_MS : ONE_HOUR_MS;
      const cacheExpired = prevSession?.last_call_ms && (t0 - prevSession.last_call_ms > ttlLimitMs);
      const overTokens = (prevSession?.last_context_tokens || 0) >= compactLimit;
      const wayChanged = (prevSession?.way && prevSession.way !== way) || (prevSession?.model && prevSession.model !== model);
      const missingHistory = (isCliWay(way) && !prevSession?.cli_session_id)
        || (isApiWay(way) && (!Array.isArray(prevSession?.turns) || !prevSession.turns.length));
      const needFreshSession = !prevSession || staleForced || sysHashChanged || overTokens || (cacheExpired && (prevSession.turn_count || 0) >= 1) || wayChanged || missingHistory;
      const hasPriorContext = Boolean(prevSession || prevState?.latest_brief || history.length > 0);
      const compacted = !!(needFreshSession && hasPriorContext && (!prevSession || staleForced || sysHashChanged || overTokens || (cacheExpired && (prevSession.turn_count || 0) >= 1) || wayChanged));
      const sceneMs = Number.isFinite(frozen.reportAtMs) && frozen.reportAtMs > 0 ? frozen.reportAtMs : (frozen.recvAt > 0 ? frozen.recvAt : t0);
      const timeText = clockAbs(Math.floor(sceneMs / 1000), true);
      const playMin = Math.round((frozen.playSec || 0) / 60);
      const headLine = `[시각·계기] ${timeText} (누적 플레이 ${playMin}분) · 계기: ${frozen.reasons.join(', ') || '점검'}${compacted ? ' · 새 세션 복원' : ''}`;
      const digestText = formatEventDigest(execEvents, afterEventId, {
        initialTail: afterEventId > 0 ? 0 : 40,
        maxEvents: 60,
        extraRejectedLines: takenObs.rejectedPlans,
        extraBlockedRecalls: takenObs.blockedRecalls,
      });
      const stateText = frozen.translate(formatStateDelta(execSnap, needFreshSession ? null : prevSession?.base_snapshot));

      const activeList = activeMemos(memos);
      const preTurnStaleIds = new Set(activeList.filter((m) => isObj(m?.stale)).map((m) => m.id));
      const staleReviewText = renderStaleMemosReviewBlock(activeList, memos, game);
      const pausedWorkText = renderPausedWorkBlock(prevState?.paused_work || [], memos);
      const watchFeedbackText = renderWatchFeedbackBlock(takenObs.watchEvents, memos, game, {
        currentGoalId: prevState?.latest_brief?.id || null,
        playSec: frozen.playSec,
      });
      const lastSavedNotice = Array.isArray(prevState?.last_saved_memos) && prevState.last_saved_memos.length
        ? `[직전 점검에서 저장된 내 메모 ID] ${prevState.last_saved_memos.map((s) => `${s.id}(${s.situation || '경험'}${s.watch ? '·재확인' : ''})`).join(', ')}`
        : '';

      // A fresh session can still replay raw [상태] blocks from the previous exchanges.
      const tacticDisabled = !ptReady && prevSession?.base_snapshot?.canDo?.tactic !== undefined;
      let prevTurns = prevSession?.turns || [];
      let prevExchanges = Array.isArray(prevSession?.completed_exchanges) ? prevSession.completed_exchanges : [];
      if (tacticDisabled) {
        prevTurns = prevTurns.map(turn => turn?.role === 'user'
          ? { ...turn, content: stripRecoveryTacticState(turn.content) } : turn);
        prevExchanges = prevExchanges.map(ex => ({ ...ex, user: stripRecoveryTacticState(ex?.user) }));
      }
      const recoveryPrefix = (needFreshSession && hasPriorContext)
        ? buildRecoveryPrefix({
          history, memos,
          latestBrief: prevState?.latest_brief || null,
          prevTurns, completedExchanges: prevExchanges,
          currLasting: execSnap?.lasting || null,
          game,
        })
        : '';

      const gearDeep = unseenGear(frozen.side?.gear?.deep, prevState);
      const gearText = renderGearBlock(gearDeep, gearDeep ? emptySlotLine(frozen.side.gear.emptySlots) : '');
      const gearParts = gearText ? [`[장비]\n${frozen.translate(gearText)}`] : [];
      const exploreText = renderDeepBlock({
        far: frozen.side?.obs?.farExplore ?? null, angle: angleOf(prevState), bad: str(prevState?.explore_angle_bad),
        names, nowMs: sceneMs, item: frozen.translate,
      });
      const exploreParts = exploreText ? [exploreText] : [];
      const buildTurn1Text = ({ head, recPrefix, stateStr }) => [
        head,
        ...(recPrefix ? [recPrefix] : []),
        ...(lastSavedNotice ? [lastSavedNotice] : []),
        `[지난 점검 이후 경과]\n${digestText}`,
        `[상태]\n${stateStr}`,
        ...gearParts,
        ...exploreParts,
        ...(staleReviewText ? [staleReviewText] : []),
        ...(pausedWorkText ? [pausedWorkText] : []),
        ...(watchFeedbackText ? [watchFeedbackText] : []),
      ].join('\n\n');
      const userTurn1 = buildTurn1Text({ head: headLine, recPrefix: recoveryPrefix, stateStr: stateText });
      const workDir = path.join(home, 'strategy-work', `${frozen.world}-${frozen.member}`);
      const tag = `strategy:${frozen.world}:${frozen.member}`;

      const addUsage = (acc, u) => {
        if (!u) return acc;
        if (!acc) return { ...u };
        const sumNullable = (a, b) => (typeof a === 'number' || typeof b === 'number' ? (Number(a) || 0) + (Number(b) || 0) : null);
        const apiMs = sumNullable(acc.api_ms, u.api_ms);
        // Claude reports the running session cost, not a per-call charge.
        const costUsd = typeof u.cost_usd === 'number' ? u.cost_usd : acc.cost_usd;
        return {
          input: (acc.input || 0) + (u.input || 0),
          cached: (acc.cached || 0) + (u.cached || 0),
          cache_write: sumNullable(acc.cache_write, u.cache_write),
          output: (acc.output || 0) + (u.output || 0),
          reasoning: sumNullable(acc.reasoning, u.reasoning),
          ...(apiMs !== null ? { api_ms: apiMs } : {}),
          ...(typeof costUsd === 'number' ? { cost_usd: costUsd } : {}),
        };
      };
      // Count every attempt, but only feed the successful response's usage to the context meter.
      let totalUsage = null;
      let lastCliCost = null;
      const callOnce = async (turnText, resumeId, priorMessages) => {
        const r = await llmCall({
          tag, way, model, effort, system, turn: turnText,
          ...(way === 'gemini-api' ? { responseMimeType: 'application/json' } : {}),
          ...(signal ? { signal } : {}),
          session: {
            dir: workDir,
            persist: true,
            resumeId: isCliWay(way) ? (resumeId || '') : '',
            cacheTtl: '1h',
            messages: isApiWay(way) ? priorMessages : null,
          },
        });
        totalUsage = addUsage(totalUsage, r.usage);
        if (typeof r.usage?.cost_usd === 'number') lastCliCost = r.usage.cost_usd;
        return r;
      };

      let resumeId = needFreshSession ? '' : (prevSession?.cli_session_id || '');
      let priorTurns = needFreshSession ? [] : [...(prevSession?.turns || [])];
      let sentTurn1 = userTurn1;
      let cliDirty = false;
      const persistForceFreshDetail = () => {
        if (!prevSession) return { ok: true };
        if (prevSession.force_fresh_next === true) return { ok: true };
        const res = store.writePreResumeGuard(frozen.world, frozen.member, prevSession);
        if (res.ok) prevSession.force_fresh_next = true;
        return res;
      };
      const persistForceFresh = () => persistForceFreshDetail().ok;
      // Only abort/discard in-flight work if strategy was turned off, request aborted, or character left/rejoined world.
      // Host chat during a long lookup does NOT discard the search; new chat events remain after `last_event_id` for the next check.
      const isRefreshStale = ({ checkDisk = false } = {}) => {
        if (!isOn(frozen.member) || Boolean(signal?.aborted)) return true;
        const curJoin = latestJoinState.get(pk);
        if (curJoin) {
          if (frozen.joinSess && curJoin.joinSess && curJoin.joinSess !== frozen.joinSess) return true;
          if (Number.isInteger(effectiveExpectedEndId) && Number.isInteger(curJoin.sessionEndId) && curJoin.sessionEndId !== effectiveExpectedEndId) return true;
          if (effectiveExpectedEndId === null && Number.isInteger(curJoin.sessionEndId) && curJoin.sessionEndId > (frozen.maxEventId || 0)) return true;
        }
        if (checkDisk && hasDiskJoinChanged(frozen.world, frozen.member, frozen.joinSess, effectiveExpectedEndId, frozen.maxEventId)) {
          return true;
        }
        return false;
      };
      const shouldAbortMidRefresh = () => isRefreshStale({ checkDisk: true });
      const markTouchedCliForRecovery = () => {
        if (isCliWay(way) && (resumeId || prevSession?.cli_session_id)) {
          forceFreshNext.add(pk);
          cliDirty = true;
          if (prevSession?.cli_session_id) persistForceFresh();
        }
      };
      const discardAsStale = (compactedFlag, lookupFlag, usageVal, costVal = null, lookupRoundsLog = []) => {
        if (isCliWay(way) && (cliDirty || prevSession?.cli_session_id)) {
          forceFreshNext.add(pk);
          if (prevSession?.cli_session_id) persistForceFresh();
        }
        const elapsedMs = now() - t0;
        writeLog({
          world: frozen.world, member: frozen.member, rev: committedRev + 1, sync, reasons: frozen.reasons,
          ok: true, ms: elapsedMs, way, model, compacted: compactedFlag, lookup_used: lookupFlag,
          ...(lookupRoundsLog.length ? { lookup_rounds: lookupRoundsLog } : {}),
          stale_dropped: true,
          context_tokens: prevSession?.last_context_tokens || 0, usage: usageVal || null, delta_cost_usd: costVal,
          recalled_memos: [], saved_memos: [],
          brief_id: prevState?.latest_brief?.id || null, brief_goal: prevState?.latest_brief?.goal || '',
        });
        return {
          ok: true, rev: committedRev + 1, ms: elapsedMs, compacted: compactedFlag,
          lookupUsed: lookupFlag, lookupRounds: lookupRoundsLog, stale: true, latestBrief: prevState?.latest_brief || null,
          savedMemos: [], recalledMemos: [], usage: usageVal || null, deltaCostUsd: costVal,
        };
      };

      if (shouldAbortMidRefresh()) {
        return discardAsStale(compacted, false, null);
      }

      // Mark `force_fresh_next: true` on disk BEFORE mutating an existing persisted CLI session so a mid-call crash or write
      // failure cannot leave a diverged CLI conversation paired with the old snapshot; skip without a paid LLM call if locked.
      let resumedExistingCli = false;
      if (resumeId && isCliWay(way) && prevSession?.cli_session_id === resumeId) {
        const guardRes = persistForceFreshDetail();
        if (!guardRes.ok) {
          const errCode = guardRes.error || 'session_write';
          writeLog({
            world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons,
            ok: false, error: errCode, ...(guardRes.detail ? { detail: guardRes.detail } : {}), ms: now() - t0,
          });
          return { ok: false, error: errCode, ...(guardRes.detail ? { detail: guardRes.detail } : {}), ms: now() - t0 };
        }
        resumedExistingCli = true;
      }

      if (shouldAbortMidRefresh()) {
        return discardAsStale(compacted, false, null);
      }

      let r1 = await callOnce(sentTurn1, resumeId, priorTurns);

      if (shouldAbortMidRefresh()) {
        if (resumedExistingCli || !needFreshSession || r1?.session_id) markTouchedCliForRecovery();
        return discardAsStale(compacted, false, totalUsage);
      }

      // If --resume failed on a stale/missing CLI session file, recover once with a fresh deterministic recovery turn.
      let recoveredFromResumeErr = false;
      if (!r1.ok && isCliWay(way) && resumeId && !['login', 'limit', 'aborted', 'timeout'].includes(r1.error) && !shouldAbortMidRefresh()) {
        const recPrefix = buildRecoveryPrefix({
          history, memos, latestBrief: prevState?.latest_brief || null,
          prevTurns, completedExchanges: prevExchanges,
          currLasting: execSnap?.lasting || null, game,
        });
        const freshState = frozen.translate(formatStateDelta(execSnap, null));
        const fallbackTurn = buildTurn1Text({ head: `${headLine} · 세션 복구`, recPrefix, stateStr: freshState });
        resumeId = '';
        priorTurns = [];
        sentTurn1 = fallbackTurn;
        r1 = await callOnce(fallbackTurn, '', []);
        recoveredFromResumeErr = true;
      }

      // Retry only the effective first turn, never a failed CLI --resume.
      if (!r1.ok && r1.error === 'empty' && (isApiWay(way) || !resumeId) && !shouldAbortMidRefresh()) {
        r1 = await callOnce(sentTurn1, resumeId, priorTurns);
      }

      if (shouldAbortMidRefresh()) {
        if (resumedExistingCli || !needFreshSession || recoveredFromResumeErr || r1?.session_id) markTouchedCliForRecovery();
        return discardAsStale(compacted || recoveredFromResumeErr, false, totalUsage);
      }

      if (!r1.ok) {
        if (resumedExistingCli || !needFreshSession || recoveredFromResumeErr) markTouchedCliForRecovery();
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        const waitMs = ['login', 'limit'].includes(r1.error) ? 10 * 60_000 : schedule[Math.min(schedule.length - 1, streak - 1)];
        backoffUntil.set(pk, now() + waitMs);
        writeLog({
          world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false,
          way, model, compacted: compacted || recoveredFromResumeErr,
          error: r1.error, detail: r1.detail, ...(r1.detail_raw ? { detail_raw: r1.detail_raw } : {}), ms: now() - t0, usage: totalUsage,
        });
        return { ok: false, error: r1.error, ms: now() - t0 };
      }

      let parsed1 = parseStrategyJson(r1.text);
      if (!parsed1) {
        markTouchedCliForRecovery();
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        backoffUntil.set(pk, now() + schedule[Math.min(schedule.length - 1, streak - 1)]);
        writeLog({
          world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false,
          way, model, compacted: compacted || recoveredFromResumeErr,
          error: 'parse', ms: now() - t0, usage: totalUsage,
        });
        return { ok: false, error: 'parse', ms: now() - t0 };
      }

      const assistantTurn = (r) => ({
        role: 'assistant',
        content: r.text.trim(),
        ...(Array.isArray(r.raw_parts) && r.raw_parts.length ? { parts: r.raw_parts } : {}),
      });
      let cliSessionId = r1.session_id || resumeId || null;
      let newTurns = [...priorTurns, { role: 'user', content: sentTurn1 }, assistantTurn(r1)];
      let curParsed = parsed1;
      let draftHasMemos = parsed1.hasExplicitMemos;
      let draftMemos = parsed1.hasExplicitMemos ? [...parsed1.memos] : [];
      let draftKeepMemos = parsed1.hasExplicitKeepMemos ? [...parsed1.keepMemos] : [];
      let draftDropMemos = parsed1.hasExplicitDropMemos ? [...parsed1.dropMemos] : [];
      let draftDropWatches = parsed1.hasExplicitDropWatches ? [...parsed1.dropWatches] : [];
      let draftPausedWork = parsed1.hasExplicitPausedWork ? [...parsed1.pausedWork] : [];
      let draftHasGear = parsed1.hasExplicitGear;
      let draftGear = parsed1.hasExplicitGear ? [...parsed1.gear] : [];
      let draftGearStock = [...parsed1.gearStock];
      let draftGearSets = { has: parsed1.hasExplicitGearSets, val: parsed1.gearSets };
      let draftAngle = parsed1.exploreAngle;
      let draftHubRequest = parsed1.hubRequest;
      let draftRetreat = parsed1.hasExplicitRetreat
        ? { has: true, clear: parsed1.retreatClear, patch: parsed1.retreatPatch }
        : { has: false, clear: false, patch: null };
      const draftRetreatDrops = [...(parsed1.retreatDrops || [])];
      let draftDirection = parsed1.hasExplicitDirection ? { has: true, val: parsed1.direction } : { has: false, val: '' };
      let draftStanding = parsed1.hasExplicitStanding ? { has: true, val: parsed1.standing } : { has: false, val: [] };
      const absorbDraftFields = (p) => {
        if (p.hasExplicitMemos) { draftHasMemos = true; draftMemos = [...p.memos]; }
        if (p.hasExplicitKeepMemos) {
          if (p.keepMemos.length) {
            draftDropMemos = draftDropMemos.filter((id) => !p.keepMemos.includes(id));
            draftKeepMemos = [...new Set([...draftKeepMemos, ...p.keepMemos])];
          } else {
            draftKeepMemos = [];
          }
        }
        if (p.hasExplicitDropMemos) {
          if (p.dropMemos.length) {
            draftKeepMemos = draftKeepMemos.filter((id) => !p.dropMemos.includes(id));
            draftDropMemos = [...new Set([...draftDropMemos, ...p.dropMemos])];
          } else {
            draftDropMemos = [];
          }
        }
        if (p.hasExplicitDropWatches) {
          if (p.dropWatches.length) {
            draftDropWatches = [...new Set([...draftDropWatches, ...p.dropWatches])];
          } else {
            draftDropWatches = [];
          }
        }
        if (p.hasExplicitPausedWork) draftPausedWork = [...p.pausedWork];
        if (p.hasExplicitGear) { draftHasGear = true; draftGear = [...p.gear]; }
        if (p.hasExplicitGearStock) draftGearStock = [...p.gearStock];
        if (p.hasExplicitGearSets) draftGearSets = { has: true, val: p.gearSets };
        if (p.exploreAngle) draftAngle = p.exploreAngle.bad ? { ...draftAngle, ...p.exploreAngle } : p.exploreAngle;   // a wrong one leaves the angle written before it
        if (p.hubRequest) draftHubRequest = p.hubRequest;
        if (p.hasExplicitRetreat) draftRetreat = { has: true, clear: p.retreatClear, patch: p.retreatPatch };
        if (Array.isArray(p.retreatDrops) && p.retreatDrops.length) draftRetreatDrops.push(...p.retreatDrops);
        if (p.hasExplicitDirection) draftDirection = { has: true, val: p.direction };
        if (p.hasExplicitStanding) draftStanding = { has: true, val: p.standing };
      };
      let lookupUsed = false;
      const lookupRoundsLog = [];

      const eventIds = execAllEventIds?.size ? execAllEventIds : new Set(execEvents.map((e) => e.id));
      const memoIds = new Set(memos.map((m) => m.id));
      const historyIds = new Set(history.map((h) => h.id));
      const linkEnv = {
        game, allowedObjects: frozen.allowedObjects, hostMentionedObjects: execHostMentioned,
        eventIds, memoIds, historyIds, knownPeople: frozen.knownPeople, knownBiomes: frozen.knownBiomes,
      };

      let abortedMidLookup = false;
      const guard = createRepeatGuard((q) => itemNames.normalizeRecall([q])[0]);
      const prevTokens = (needFreshSession || recoveredFromResumeErr) ? 0 : (prevSession?.last_context_tokens || 0);
      const meter = contextMeter({ tokens: prevTokens, chars: prevTokens > 0 ? 0 : system.length, limit: lookupLimit });
      meter.took(r1.usage, sentTurn1.length, r1.text.length);
      let lastContextTokens = meter.estimate();
      let lastTurnSent = false;
      let lastLookupFailErr = null;
      let lastLookupFailDetail = '';
      let roundNum = 0;

      // Unlimited lookup rounds: continues until Deep-Thought returns its final strategy JSON without `lookup`
      // (told to answer without one once context room is exhausted or after two consecutive repeated/unfitted rounds).
      while (allowLookup && curParsed.lookup.length > 0) {
        roundNum++;
        if (shouldAbortMidRefresh()) {
          abortedMidLookup = true;
          if (isCliWay(way) && cliSessionId) cliDirty = true;
          break;
        }
        const { fresh, seen } = guard.split(curParsed.lookup);
        const wrap = (text) => `[조회 결과]\n${text}${seen.length ? `\n\n${seenNote(seen)}` : ''}\n\n이어서 더 찾아볼 것이 있으면 "lookup"을, 정리가 끝났으면 이번 차례의 최종 전략 JSON을 답한다.`;
        const room = meter.room(wrap('').length);
        let lookupTurn;
        if (room <= 0) {
          const dropped = fresh.length ? fresh : curParsed.lookup;
          lookupRoundsLog.push({ round: roundNum, ms: 0, queries: dropped.map((q) => ({ q, sent: false, hits: 0, chars: 0, err: 'context_full' })) });
          lastTurnSent = true;
          lookupTurn = `[조회 안내]\n이번 세션 문맥 한도(${lookupLimit} 토큰)까지 남은 자리가 없어 추가 조회를 생략합니다. 싣지 못한 조회: ${listed(dropped)}. 지금까지 확인한 조회 결과와 상태를 바탕으로 lookup 없이 이번 차례의 최종 전략 JSON을 정리한다.`;
        } else if (!fresh.length) {
          lastTurnSent = guard.repeats >= STOP_AFTER;
          lookupTurn = lastTurnSent
            ? '[조회 안내]\n이미 조회한 동일한 질의가 반복되어 추가 조회를 생략합니다. 지금까지 확인한 조회 결과와 상태를 바탕으로 lookup 없이 이번 차례의 최종 전략 JSON을 정리한다.'
            : '[조회 안내]\n이미 조회한 동일한 질의가 반복되어 추가 조회를 생략합니다. 다른 질의가 필요하면 새 lookup을, 정리가 끝났으면 lookup 없이 최종 전략 JSON을 답한다.';
        } else {
          const tLookup0 = now();
          const gearAnswers = new Map();
          for (const q of fresh.filter((x) => x.q === 'gear')) {
            gearAnswers.set(q, await gearAnswer(q, { calc: frozen.side?.gear?.calc, stock: frozen.stock, bag: execSnap.bag, game, view: queryCtx?.view ?? frozen.view, itemNames }));
            if (shouldAbortMidRefresh()) break;
          }
          if (shouldAbortMidRefresh()) {
            abortedMidLookup = true;
            if (isCliWay(way) && cliSessionId) cliDirty = true;
            break;
          }
          const lookupRes = resolveLookupRound(fresh, {
            memos, history, events: execEvents, linkEnv, game, itemNames, queryCtx, translate: frozen.translate,
            currentGoalId: prevState?.latest_brief?.id || null, playSec: frozen.playSec, room, gearDeep, gearAnswers,
          });
          lookupRoundsLog.push({ round: roundNum, ms: now() - tLookup0, queries: lookupRes.log });
          const put = !lookupRes.log.length || lookupRes.log.some((l) => l.sent !== false);
          guard.sent(lookupRes.sent, put);
          if (put) {
            lookupUsed = true;
            lookupTurn = wrap(lookupRes.text);
          } else if (guard.misses < STOP_AFTER) {
            lookupTurn = `[조회 안내]\n${narrowNote(fresh)} 다시 물으려면 새 lookup을, 정리가 끝났으면 lookup 없이 이번 차례의 최종 전략 JSON을 답한다.`;
          } else {
            lastTurnSent = true;
            lookupTurn = `[조회 안내]\n이번 세션 문맥 한도(${lookupLimit} 토큰)까지 남은 자리에 조회 결과를 싣지 못해 추가 조회를 생략합니다. 싣지 못한 조회: ${listed(fresh)}. 지금까지 확인한 조회 결과와 상태를 바탕으로 lookup 없이 이번 차례의 최종 전략 JSON을 정리한다.`;
          }
        }

        if (shouldAbortMidRefresh()) {
          abortedMidLookup = true;
          if (isCliWay(way) && cliSessionId) cliDirty = true;
          break;
        }

        let rNext = await callOnce(lookupTurn, cliSessionId, newTurns);
        if (!rNext.ok && rNext.error === 'empty' && !shouldAbortMidRefresh()) {
          // The CLI may have recorded the empty turn in the resumed session.
          if (isCliWay(way)) cliDirty = true;
          rNext = await callOnce(lookupTurn, cliSessionId, newTurns);
        }

        if (shouldAbortMidRefresh()) {
          abortedMidLookup = true;
          if (isCliWay(way) && (rNext.session_id || cliSessionId)) cliDirty = true;
          break;
        }

        const parsedNext = rNext.ok ? parseStrategyJson(rNext.text) : null;
        if (!rNext.ok || !parsedNext) {
          lastLookupFailErr = !rNext.ok ? (rNext.error || 'cli') : 'parse';
          lastLookupFailDetail = rNext.detail || '';
          // If a mid-lookup call failed after at least 1 successful lookup, attempt one wrap-up request (preserving the latest
          // lookup results in `effectiveWrapTurn` when `rNext` did not commit them) so prior research is not lost.
          if (lookupUsed && !shouldAbortMidRefresh() && !['login', 'limit', 'aborted'].includes(rNext.error)) {
            const wrapNotice = '추가 조회 호출이 중단되었습니다. 지금까지 확인한 조회 결과와 상태를 바탕으로 lookup 없이 이번 차례의 최종 전략 JSON을 정리한다.';
            const needInlineLookup = lookupTurn.startsWith('[조회 결과]') && (isApiWay(way) || !rNext.ok);
            const effectiveWrapTurn = needInlineLookup ? `${lookupTurn}\n\n[마무리 안내]\n${wrapNotice}` : wrapNotice;
            if (isCliWay(way)) cliDirty = true;
            const rWrap = await callOnce(effectiveWrapTurn, cliSessionId, newTurns);
            if (shouldAbortMidRefresh()) {
              abortedMidLookup = true;
              if (isCliWay(way) && (rWrap.session_id || cliSessionId)) cliDirty = true;
              break;
            }
            const parsedWrap = rWrap.ok ? parseStrategyJson(rWrap.text) : null;
            if (parsedWrap && parsedWrap.lookup.length === 0 && !parsedWrap.lookupOnly && !parsedWrap.invalidFinal) {
              cliSessionId = rWrap.session_id || cliSessionId;
              newTurns.push({ role: 'user', content: effectiveWrapTurn }, assistantTurn(rWrap));
              absorbDraftFields(parsedWrap);
              meter.took(rWrap.usage, effectiveWrapTurn.length, rWrap.text.length);
              lastContextTokens = meter.estimate();
              curParsed = parsedWrap;
              lastLookupFailErr = null;
              break;
            }
            if (!rWrap.ok && rWrap.error) {
              lastLookupFailErr = rWrap.error;
              lastLookupFailDetail = rWrap.detail || lastLookupFailDetail;
            }
          }
          if (isCliWay(way) && (rNext.session_id || cliSessionId)) cliDirty = true;
          break;
        }

        cliSessionId = rNext.session_id || cliSessionId;
        newTurns.push({ role: 'user', content: lookupTurn }, assistantTurn(rNext));
        absorbDraftFields(parsedNext);
        meter.took(rNext.usage, lookupTurn.length, rNext.text.length);
        lastContextTokens = meter.estimate();
        curParsed = parsedNext;
        if (lastTurnSent && curParsed.lookup.length > 0) {
          break;
        }
      }

      const finalHasAuxAction = draftHasMemos
        || draftKeepMemos.length > 0
        || draftDropMemos.length > 0
        || draftDropWatches.length > 0
        || draftPausedWork.length > 0
        || draftHasGear
        || draftGearStock.length > 0
        || draftGearSets.has
        || Boolean(draftAngle)
        || Boolean(draftHubRequest)
        || draftRetreat.has;
      let finalParsed = {
        ...curParsed,
        hasExplicitDirection: draftDirection.has,
        direction: draftDirection.val,
        hasExplicitStanding: draftStanding.has,
        standing: draftStanding.val,
        memos: draftMemos,
        keepMemos: draftKeepMemos,
        dropMemos: draftDropMemos,
        dropWatches: draftDropWatches,
        pausedWork: draftPausedWork,
        gear: draftGear,
        gearStock: draftGearStock,
        hasExplicitGearSets: draftGearSets.has,
        gearSets: draftGearSets.val,
        exploreAngle: draftAngle,
        hubRequest: draftHubRequest,
        hasExplicitRetreat: draftRetreat.has,
        retreatClear: draftRetreat.clear,
        retreatPatch: draftRetreat.patch,
        retreatDrops: draftRetreatDrops,
        invalidFinal: !curParsed.hasCoreGoalFields && !draftDirection.has && !draftStanding.has && !finalHasAuxAction,
      };

      const staleBeforeSave = abortedMidLookup || shouldAbortMidRefresh();
      const officialCost = estimateStrategyCostUsd({ model, usage: totalUsage, cacheTtl: '1h' });
      const prevCliCost = (!needFreshSession && !recoveredFromResumeErr && prevSession?.cli_session_id === cliSessionId && typeof prevSession?.last_cli_cost_usd === 'number')
        ? prevSession.last_cli_cost_usd
        : 0;
      const deltaCostUsd = officialCost != null
        ? officialCost
        : (lastCliCost != null ? Math.max(0, Number((lastCliCost - prevCliCost).toFixed(6))) : null);

      if (staleBeforeSave) {
        return discardAsStale(compacted || recoveredFromResumeErr, lookupUsed, totalUsage, deltaCostUsd, lookupRoundsLog);
      }

      if (finalParsed.lookup.length > 0 || finalParsed.lookupOnly || finalParsed.invalidFinal || (!finalParsed.hasCoreGoalFields && !prevState?.latest_brief && !finalParsed.hasExplicitRetreat)) {
        markTouchedCliForRecovery();
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        const isQuotaOrAuth = ['login', 'limit'].includes(lastLookupFailErr);
        const waitMs = isQuotaOrAuth ? 10 * 60_000 : schedule[Math.min(schedule.length - 1, streak - 1)];
        backoffUntil.set(pk, now() + waitMs);
        const errCode = isQuotaOrAuth ? lastLookupFailErr : 'incomplete_lookup';
        writeLog({
          world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false, error: errCode,
          way, model, compacted: compacted || recoveredFromResumeErr,
          ...(lastLookupFailErr && errCode !== lastLookupFailErr ? { cause_error: lastLookupFailErr } : {}),
          ...(lastLookupFailDetail ? { detail: lastLookupFailDetail } : {}),
          ...(lookupRoundsLog.length ? { lookup_rounds: lookupRoundsLog } : {}),
          ms: now() - t0, usage: totalUsage, delta_cost_usd: deltaCostUsd,
        });
        return { ok: false, error: errCode, ms: now() - t0 };
      }

      finalParsed = {
        ...finalParsed,
        direction: finalParsed.hasExplicitDirection ? frozen.translate(finalParsed.direction) : '',
        standing: finalParsed.hasExplicitStanding ? finalParsed.standing.map((s) => frozen.translate(s)).filter(Boolean) : [],
      };
      const lastTurn = newTurns.at(-1);
      const finalAssistant = lastTurn?.role === 'assistant' ? lastTurn.content : '';

      const rev = committedRev + 1;
      const atMs = now();
      const atUtc = new Date(sceneMs).toISOString();
      const atText = clockAbs(Math.floor(sceneMs / 1000));

      if (shouldAbortMidRefresh()) {
        return discardAsStale(compacted || recoveredFromResumeErr, lookupUsed, totalUsage, deltaCostUsd, lookupRoundsLog);
      }

      const lastingEnabled = isLastingOn();
      const lastingFilePath = lastingEnabled ? lastingFileOf(root, frozen.world) : '';
      const prevLastingBuf = lastingEnabled && fs.existsSync(lastingFilePath) ? fs.readFileSync(lastingFilePath) : null;

      // Persist `direction` / `standing` BEFORE committing durable state so a lasting.json write error never silently drops host roles.
      const lastingRes = lastingEnabled
        ? applyStrategyLasting({
          root,
          world: frozen.world,
          member: frozen.member,
          hostName: frozen.hostName,
          reportId: frozen.reportId,
          frozenAtSec: Math.round((frozen.recvAt > 0 ? frozen.recvAt : t0) / 1000),
          nowSec: Math.round(sceneMs / 1000),
          expectedDirRev,
          expectedDirText,
          hasExplicitDirection: finalParsed.hasExplicitDirection,
          direction: finalParsed.direction,
          hasExplicitStanding: finalParsed.hasExplicitStanding,
          standing: finalParsed.standing,
          latestHostText: frozen.latestHostText || '',
          latestHostAtSec: execHostAtSec || 0,
        })
        : { applied: [], changed: false, error: null, state: null };
      if (lastingRes.error) {
        markTouchedCliForRecovery();
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        backoffUntil.set(pk, now() + schedule[Math.min(schedule.length - 1, streak - 1)]);
        writeLog({
          world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false,
          error: 'lasting_write', detail: lastingRes.error, ms: now() - t0, usage: totalUsage, delta_cost_usd: deltaCostUsd,
        });
        return { ok: false, error: 'lasting_write', detail: lastingRes.error, ms: now() - t0 };
      }

      const rollbackLastingNow = () => {
        if (!lastingRes.changed || !lastingFilePath) return;
        try {
          if (prevLastingBuf === null) { if (fs.existsSync(lastingFilePath)) fs.rmSync(lastingFilePath, { force: true }); }
          else fs.writeFileSync(lastingFilePath, prevLastingBuf);
        } catch { /* best-effort rollback */ }
      };

      let latestBrief = prevState?.latest_brief || null;
      let savedMemoIds = [];
      let savedWatchIds = [];
      let droppedMemoIds = [];
      let droppedWatchIds = [];
      let gearPieces = [];
      let stockKeep = [];
      let gearDropped = [];
      let newAngle = null;
      let badAngle = '';
      let retreatZeroRaceDropped = [];
      let nextHubOut = null;
      let commitRes;
      try {
        // Compute strategy history / brief id FIRST so goal-scoped watches bind to the new or kept goal id (`sN`).
        const prevBrief = prevState?.latest_brief;
        const explicitShiftToRest = Boolean(
          prevBrief
          && finalParsed.hasExplicitKeepGoal && !finalParsed.keepGoal
          && finalParsed.hasExplicitGoal && finalParsed.goal === ''
          && (str(prevBrief.goal) !== '' || (Array.isArray(prevBrief.roadmap) && prevBrief.roadmap.length > 0)),
        );
        const sameGoal = Boolean(prevBrief && !explicitShiftToRest && (
          finalParsed.keepGoal
          || !finalParsed.hasCoreGoalFields
          || (
            finalParsed.hasExplicitGoal
            && str(prevBrief.goal) === str(finalParsed.goal)
            && JSON.stringify(prevBrief.roadmap || []) === JSON.stringify(finalParsed.hasExplicitRoadmap ? finalParsed.roadmap : (prevBrief.roadmap || []))
          )
        ));
        let newHistLine = '';
        let rewriteHistory = false;
        const basedOnReport = Number.isInteger(frozen.reportId) && frozen.reportId > 0 ? frozen.reportId : null;
        if (sameGoal) {
          const nextGoal = (finalParsed.hasExplicitGoal && str(finalParsed.goal)) ? finalParsed.goal : prevBrief.goal;
          const nextRoadmap = finalParsed.hasExplicitRoadmap ? finalParsed.roadmap : prevBrief.roadmap;
          const nextWhy = finalParsed.hasExplicitWhy ? (finalParsed.why || prevBrief.why) : prevBrief.why;
          const nextDoneWhen = (finalParsed.hasExplicitDoneWhen && str(finalParsed.done_when)) ? finalParsed.done_when : prevBrief.done_when;
          const nextCautions = finalParsed.hasExplicitCautions ? finalParsed.cautions : prevBrief.cautions;
          const prevActionRules = Array.isArray(prevBrief.action_rules) ? prevBrief.action_rules : [];
          const nextActionRules = finalParsed.hasExplicitActionRules ? finalParsed.action_rules : prevActionRules;
          const nextFree = finalParsed.hasExplicitFree ? finalParsed.free : prevBrief.free;
          const surfaceFieldsChanged = (
            str(nextGoal) !== str(prevBrief.goal)
            || JSON.stringify(nextRoadmap || []) !== JSON.stringify(prevBrief.roadmap || [])
            || str(nextWhy) !== str(prevBrief.why)
            || str(nextDoneWhen) !== str(prevBrief.done_when)
            || JSON.stringify(nextCautions || []) !== JSON.stringify(prevBrief.cautions || [])
            || JSON.stringify(nextActionRules) !== JSON.stringify(prevActionRules)
            || str(nextFree) !== str(prevBrief.free)
          );
          const prevBriefRev = prevBrief.brief_rev ?? prevBrief.rev ?? 1;
          const nextBriefRev = surfaceFieldsChanged ? rev : prevBriefRev;
          latestBrief = {
            ...prevBrief,
            rev,
            brief_rev: nextBriefRev,
            ...(surfaceFieldsChanged ? { at_utc: atUtc, at_ms: sceneMs, at_text: atText, ...(basedOnReport !== null ? { based_on_report: basedOnReport } : {}) } : {}),
            turns_kept: (prevBrief.turns_kept || 1) + 1,
            goal: nextGoal,
            roadmap: nextRoadmap,
            why: nextWhy,
            done_when: nextDoneWhen,
            cautions: nextCautions,
            action_rules: nextActionRules,
            free: nextFree,
          };
          const hIdx = history.findLastIndex((h) => h?.id === latestBrief.id);
          if (hIdx >= 0) {
            const prevHistSnapshot = structuredClone(history[hIdx]);
            delete prevHistSnapshot.prev_entry;
            const origHistRev = Number.isInteger(history[hIdx].rev) ? history[hIdx].rev : rev;
            history[hIdx] = {
              ...prevHistSnapshot,
              rev: origHistRev,
              updated_rev: rev,
              prev_entry: prevHistSnapshot,
              ...(surfaceFieldsChanged && basedOnReport !== null ? { based_on_report: basedOnReport } : {}),
              turns_kept: latestBrief.turns_kept,
              last_at_utc: atUtc,
              goal: latestBrief.goal,
              roadmap: latestBrief.roadmap,
              why: latestBrief.why,
              done_when: latestBrief.done_when,
              cautions: latestBrief.cautions,
              action_rules: latestBrief.action_rules,
              free: latestBrief.free,
            };
            rewriteHistory = true;
          } else {
            const hRow = { id: latestBrief.id, rev, at_utc: atUtc, at_text: atText, ...(basedOnReport !== null ? { based_on_report: basedOnReport } : {}), play_sec: Math.round(frozen.playSec || 0), reasons: frozen.reasons, turns_kept: latestBrief.turns_kept, roadmap: latestBrief.roadmap, goal: latestBrief.goal, why: latestBrief.why, done_when: latestBrief.done_when, cautions: latestBrief.cautions, action_rules: latestBrief.action_rules, free: latestBrief.free };
            history.push(hRow);
            newHistLine = JSON.stringify(hRow);
          }
        } else {
          const prevNum = Number(String(prevBrief?.id || '').replace(/\D+/g, '')) || 0;
          const nextHistNum = history.reduce((mx, h) => Math.max(mx, Number(String(h?.id || '').replace(/\D+/g, '')) || 0), prevNum) + 1;
          const id = `s${nextHistNum}`;
          latestBrief = {
            id, rev, brief_rev: rev, at_utc: atUtc, at_ms: sceneMs, at_text: atText,
            ...(basedOnReport !== null ? { based_on_report: basedOnReport } : {}),
            turns_kept: 1,
            roadmap: finalParsed.roadmap, goal: finalParsed.goal, why: finalParsed.why,
            done_when: finalParsed.done_when, cautions: finalParsed.cautions, action_rules: finalParsed.action_rules, free: finalParsed.free,
          };
          const hRow = { id, rev, at_utc: atUtc, at_text: atText, ...(basedOnReport !== null ? { based_on_report: basedOnReport } : {}), play_sec: Math.round(frozen.playSec || 0), reasons: frozen.reasons, turns_kept: 1, roadmap: finalParsed.roadmap, goal: finalParsed.goal, why: finalParsed.why, done_when: finalParsed.done_when, cautions: finalParsed.cautions, action_rules: finalParsed.action_rules, free: finalParsed.free };
          history.push(hRow);
          newHistLine = JSON.stringify(hRow);
        }

        // 4-step memo transition: (1) create/merge new memos & based_on edges, (2) drop_memos,
        // (3) clear 1-time exposed preTurnStaleIds & keep_memos, (4) propagate 1-hop stale excluding newly created memos.
        const savedMemoSummaries = [];
        const memoById = new Map(memos.map((m) => [m.id, m]));
        const deactivated = new Map();
        let rewriteMemos = false;
        let nextMemoNum = memos.reduce((mx, m) => Math.max(mx, Number(String(m?.id || '').replace(/\D+/g, '')) || 0), 0);
        const newMemoLines = [];
        const batchSigs = new Set();
        const memoLinkEnv = {
          ...linkEnv,
          allowedObjects: new Set([...(frozen.allowedObjects || []), ...execHostMentioned]),
        };
        const effectiveBasedOnOf = (memo) => {
          const base = Array.isArray(memo?.based_on) ? [...memo.based_on] : [];
          if (Array.isArray(memo?.based_on_added)) {
            for (const add of memo.based_on_added) {
              const bid = str(add?.id);
              if (bid && !base.includes(bid)) base.push(bid);
            }
          }
          return base;
        };
        const markExistingMemoStaleCleared = (memo) => {
          if (!memo || !isObj(memo.stale)) return;
          if (memo.rev === rev) {
            delete memo.stale;
          } else {
            memo.stale_cleared_at_rev = rev;
          }
          rewriteMemos = true;
        };

        for (const m of finalParsed.memos) {
          if (!m.text) continue;
          const curValidMemoIds = new Set([...memoIds, ...savedMemoIds]);
          const curEnv = { ...memoLinkEnv, memoIds: curValidMemoIds };
          const normLinks = normalizeMemoLinks(m.links, curEnv);
          const supList = supersedesIdsOf(m.supersedes).filter((sid) => curValidMemoIds.has(sid));
          const basedOnList = supersedesIdsOf(m.based_on).filter((bid) => curValidMemoIds.has(bid) && !supList.includes(bid));
          const normWatch = m.watch
            ? normalizeMemoWatch(m.watch, normalizeMemoLinks, curEnv, {
              goalId: latestBrief?.id || null,
              playSec: frozen.playSec || 0,
            })
            : null;
          const normWatchDedup = watchDedupKey(normWatch, frozen.playSec || 0) ?? 'null';
          const contentWatchSig = `${m.text}\n${normWatchDedup}`;
          const sortedBased = [...basedOnList].sort();
          const batchSig = `${contentWatchSig}\n${supList.join(',')}\n${sortedBased.join(',')}`;
          if (batchSigs.has(batchSig)) continue;
          const activeNow = activeMemos(memos);
          const activeIdsNow = new Set(activeNow.map((am) => am.id));
          const liveSupHits = supList.filter((sid) => activeIdsNow.has(sid));
          if (!liveSupHits.length) {
            const sameActive = activeNow.find((am) => {
              const amWatchDedup = isWatchActive(am, { currentGoalId: latestBrief?.id || null, playSec: frozen.playSec })
                ? (watchDedupKey(am.watch, am.play_sec || 0) ?? 'null')
                : 'null';
              return `${am.text}\n${amWatchDedup}` === contentWatchSig;
            });
            if (sameActive) {
              const curBased = effectiveBasedOnOf(sameActive);
              const addedThisTurn = [];
              for (const bid of basedOnList) {
                if (bid !== sameActive.id && !curBased.includes(bid)) {
                  curBased.push(bid);
                  addedThisTurn.push(bid);
                }
              }
              if (addedThisTurn.length) {
                if (sameActive.rev === rev) {
                  sameActive.based_on = curBased;
                } else {
                  sameActive.based_on_added = [
                    ...(Array.isArray(sameActive.based_on_added) ? sameActive.based_on_added : []),
                    ...addedThisTurn.map((bid) => ({ id: bid, rev })),
                  ];
                }
                rewriteMemos = true;
              }
              batchSigs.add(batchSig);
              continue;
            }
          }
          batchSigs.add(batchSig);
          const id = `m${++nextMemoNum}`;
          for (const sid of liveSupHits) {
            deactivated.set(sid, { kind: 'superseded', by: id });
            markExistingMemoStaleCleared(memoById.get(sid));
          }
          const supField = supList.length === 1 ? supList[0] : (supList.length > 1 ? supList : undefined);
          if (normWatch) savedWatchIds.push(id);
          const row = {
            id, rev, at_utc: atUtc, at_text: atText, play_sec: Math.round(frozen.playSec || 0),
            ...(frozen.condStr ? { gear_cond: frozen.condStr } : {}),
            situation: m.situation, text: m.text, links: normLinks,
            ...(basedOnList.length ? { based_on: basedOnList } : {}),
            ...(supField ? { supersedes: supField } : {}),
            ...(normWatch ? { watch: normWatch } : {}),
          };
          memos.push(row);
          memoById.set(id, row);
          savedMemoIds.push(id);
          savedMemoSummaries.push({ id, situation: m.situation, watch: Boolean(normWatch) });
          newMemoLines.push(JSON.stringify(row));
        }

        if (finalParsed.dropMemos?.length) {
          const activeAfterCreate = new Set(activeMemos(memos).map((am) => am.id));
          for (const did of finalParsed.dropMemos) {
            if (!activeAfterCreate.has(did)) continue;
            const target = memoById.get(did);
            if (!target) continue;
            target.dropped_at_rev = rev;
            markExistingMemoStaleCleared(target);
            deactivated.set(did, { kind: 'dropped', by: null });
            activeAfterCreate.delete(did);
            droppedMemoIds.push(did);
            rewriteMemos = true;
          }
        }

        if (finalParsed.dropWatches?.length) {
          const activeAfterDropMemos = new Set(activeMemos(memos).map((am) => am.id));
          for (const wid of finalParsed.dropWatches) {
            if (!activeAfterDropMemos.has(wid)) continue;
            const target = memoById.get(wid);
            if (!target || !isObj(target.watch)) continue;
            if (!isWatchActive(target, { currentGoalId: latestBrief?.id || null, playSec: frozen.playSec })) continue;
            target.watch_dropped_at_rev = rev;
            droppedWatchIds.push(wid);
            rewriteMemos = true;
          }
        }

        const clearStaleIds = new Set([...preTurnStaleIds, ...(finalParsed.keepMemos || [])]);
        for (const cid of clearStaleIds) {
          markExistingMemoStaleCleared(memoById.get(cid));
        }

        if (deactivated.size > 0) {
          for (const mB of activeMemos(memos)) {
            if (mB.rev === rev || savedMemoIds.includes(mB.id)) continue;
            const effBased = effectiveBasedOnOf(mB);
            if (!effBased.length) continue;
            const hitParents = effBased.filter((pid) => deactivated.has(pid));
            if (!hitParents.length) continue;
            const wasClearedThisTurn = mB.stale_cleared_at_rev === rev;
            const prevCommittedStale = isObj(mB.stale) ? structuredClone(mB.stale) : null;
            const prevChanges = (!wasClearedThisTurn && Array.isArray(mB.stale?.changes)) ? mB.stale.changes : [];
            const byFrom = new Map(prevChanges.map((c) => [c.from, c]));
            for (const pid of hitParents) {
              const info = deactivated.get(pid);
              byFrom.set(pid, { from: pid, kind: info.kind, by: info.by || null });
            }
            if (wasClearedThisTurn) delete mB.stale_cleared_at_rev;
            mB.stale = {
              at_rev: rev,
              changes: [...byFrom.values()],
              ...(prevCommittedStale ? { prev_stale: prevCommittedStale } : {}),
            };
            rewriteMemos = true;
          }
        }

        // Only overwrite `snapToSave.lasting.direction` if THIS member's refresh actually applied/confirmed `direction`.
        // If a peer changed `direction` concurrently while we were running (or we yielded via `direction_already`), keep
        // `execSnap.lasting.direction` as our baseline so the next Deep-Thought turn explicitly reports the peer's change!
        let snapToSave = execSnap;
        if (lastingRes.state) {
          const ownDirApplied = (lastingRes.applied || []).some((op) => ['direction_set', 'direction_reset', 'direction_same'].includes(op));
          const postDir = ownDirApplied
            ? (isObj(lastingRes.state.direction) && str(lastingRes.state.direction.text) ? str(lastingRes.state.direction.text) : DEFAULT_DIRECTION)
            : (execSnap?.lasting?.direction || DEFAULT_DIRECTION);
          const postIsDefault = ownDirApplied
            ? !(isObj(lastingRes.state.direction) && str(lastingRes.state.direction.text))
            : (execSnap?.lasting?.isDefaultDirection !== false);
          const postStanding = Array.isArray(lastingRes.state.members?.[frozen.member]?.standing)
            ? lastingRes.state.members[frozen.member].standing.map((it) => str(it?.text)).filter(Boolean)
            : (execSnap?.lasting?.standing || []);
          snapToSave = {
            ...execSnap,
            lasting: {
              ...(execSnap?.lasting || {}),
              direction: postDir,
              isDefaultDirection: postIsDefault,
              standing: postStanding,
            },
          };
        }

        const cleanedUserTurn = stripEphemeralStrategyBlocks(sentTurn1);
        const completedExchanges = finalAssistant
          ? [...prevExchanges, { user: cleanedUserTurn, assistant: finalAssistant }].slice(-4)
          : prevExchanges.slice(-4);

        const itemOf = (...lists) => new Map(lists.flatMap(gearItems).map((g) => [g.id, str(g.item)]));
        const stockItemOf = itemOf(gearDeep?.stock?.items), gearItemOf = itemOf(gearDeep?.new, gearDeep?.bag?.items, gearDeep?.stock?.items);
        gearPieces = finalParsed.gear.filter((g) => gearItemOf.has(g.id)).map((g) => ({ id: g.id, item: gearItemOf.get(g.id), do: g.do, why: g.why || '' }));
        stockKeep = finalParsed.gearStock.filter((g) => stockItemOf.has(g.id)).map((g) => ({ id: g.id, item: stockItemOf.get(g.id), n: g.n }));
        gearDropped = [...finalParsed.gear.filter((g) => !gearItemOf.has(g.id)), ...finalParsed.gearStock.filter((g) => !stockItemOf.has(g.id))].map((g) => g.id);
        const prevGearOut = Array.isArray(prevState?.gear_out) ? prevState.gear_out : [];
        const gearOut = [
          ...prevGearOut.filter((b) => b.at > (Number(gearDeep?.applied) || 0)),
          ...(gearPieces.length || stockKeep.length || finalParsed.hasExplicitGearSets ? [{
            at: Math.max(atMs, (prevGearOut.at(-1)?.at || 0) + 1), pieces: gearPieces,
            ...(stockKeep.length ? { stock: { at: gearDeep.at, keep: stockKeep } } : {}),
            ...(finalParsed.hasExplicitGearSets ? { sets: setsForMod(finalParsed.gearSets, itemNames) } : {}),
          }] : []),
        ];
        const gearSeen = gearDeep ? { at: gearDeep.at, next: gearDeep.next } : (prevState?.gear_seen || null);

        newAngle = finalParsed.exploreAngle?.v !== undefined ? { v: finalParsed.exploreAngle.v, at: Math.round(sceneMs), at_text: atText } : null;
        badAngle = finalParsed.exploreAngle?.bad || '';
        const sessionAngle = newAngle || prevState?.explore_angle || null;

        const freshHostUnix = execFreshHostHit?.unix || 0;
        const freshHostToken = freshHostUnix > 0 ? (execFreshHostHit?.token || '') : '';
        const prevHubOutQueue = normalizeHubOutQueue(prevState?.hub_out);
        const nextHubOutQueue = finalParsed.hubRequest
          ? appendHubOutQueue(prevHubOutQueue, {
            at: Math.max(atMs, (prevHubOutQueue.at(-1)?.at || 0) + 1),
            why: finalParsed.hubRequest.why,
            host_directed: finalParsed.hubRequest.hostDirected === true,
            host_unix: freshHostUnix,
            ...(freshHostUnix > 0 && freshHostToken ? { host_token: freshHostToken } : {}),
          })
          : prevHubOutQueue;
        nextHubOut = nextHubOutQueue.length ? nextHubOutQueue : null;
        const openOrdersSnap = extractOpenOrdersSnapshot(frozen.side, execReport, frozen.answeredIds);

        // Re-read latest durable state right before commit to block async death zero-clear races.
        const latestEns = store.ensureDurableState(frozen.world, frozen.member);
        const latestState = latestEns.ok ? latestEns.state : prevState;
        const latestRetreatOut = normalizeRetreatOut(latestState?.retreat_out);
        const latestZeroCleared = normalizeRetreatZeroCleared(latestState?.retreat_zero_cleared);
        const lastZeroClearMs = latestZeroCleared?.at || 0;
        const seenZeroClearAt = normalizeRetreatZeroCleared(prevState?.retreat_zero_cleared)?.at || 0;
        let nextRetreatOut = latestRetreatOut;
        retreatZeroRaceDropped = [];
        if (finalParsed.hasExplicitRetreat) {
          const outSceneAt = Math.round(sceneMs);
          if (finalParsed.retreatClear) {
            nextRetreatOut = { at: Math.max(atMs, (latestRetreatOut?.at || 0) + 1), scene_at: outSceneAt, patch: null };
          } else {
            const candidatePatch = { ...(finalParsed.retreatPatch || {}) };
            if (lastZeroClearMs > 0 && sceneMs <= lastZeroClearMs) {
              for (const k of ['hp_pct', 'hits']) {
                if (candidatePatch[k] === 0) {
                  delete candidatePatch[k];
                  retreatZeroRaceDropped.push(k);
                }
              }
            }
            if (Object.keys(candidatePatch).length > 0) {
              nextRetreatOut = { at: Math.max(atMs, (latestRetreatOut?.at || 0) + 1), scene_at: outSceneAt, patch: candidatePatch };
            }
          }
        }
        let nextRetreatZeroCleared = latestZeroCleared;
        if (nextRetreatZeroCleared && seenZeroClearAt > 0 && nextRetreatZeroCleared.at <= seenZeroClearAt && !(nextRetreatZeroCleared.seen_rev > 0)) {
          nextRetreatZeroCleared = { ...nextRetreatZeroCleared, seen_rev: rev };
        }

        const lastEventId = execEvents.length ? execEvents.at(-1).id : Math.max(frozen.maxEventId || 0, prevState?.last_event_id || 0);
        const nextStateFields = {
          rev,
          last_refresh_ms: atMs,
          latest_brief: latestBrief,
          ...(gearSeen ? { gear_seen: gearSeen } : {}),
          ...(gearOut.length ? { gear_out: gearOut } : {}),
          ...(nextRetreatOut ? { retreat_out: nextRetreatOut } : {}),
          ...(nextRetreatZeroCleared ? { retreat_zero_cleared: nextRetreatZeroCleared } : {}),
          hub_out: nextHubOut || null,
          open_orders: openOrdersSnap,
          ...(sessionAngle ? { explore_angle: sessionAngle } : {}),
          ...(badAngle ? { explore_angle_bad: badAngle } : {}),
          host_mentioned_keys: [...execHostMentioned],
          last_event_id: lastEventId,
          join_sess: frozen.joinSess,
          ...(Number.isInteger(effectiveExpectedEndId) ? { session_end_id: effectiveExpectedEndId } : {}),
          order_sig: frozen.orderSig,
          ...(savedMemoSummaries.length ? { last_saved_memos: savedMemoSummaries } : {}),
        };
        const nextSession = {
          v: 1, rev, way, model, sys_hash: sysHash, cli_session_id: cliSessionId,
          last_call_ms: atMs, last_context_tokens: lastContextTokens,
          last_cli_cost_usd: lastCliCost,
          turn_count: Math.floor(newTurns.length / 2),
          base_snapshot: snapToSave,
          turns: isApiWay(way) ? newTurns : newTurns.slice(-16),
          completed_exchanges: completedExchanges,
          ...(cliDirty ? { force_fresh_next: true } : {}),
        };

        if (shouldAbortMidRefresh()) {
          rollbackLastingNow();
          return discardAsStale(compacted || recoveredFromResumeErr, lookupUsed, totalUsage, deltaCostUsd, lookupRoundsLog);
        }

        const allValidMemoIdsAfterTurn = new Set([...memoIds, ...savedMemoIds]);
        commitRes = store.commitTurn(frozen.world, frozen.member, {
          memos,
          newMemoLines,
          rewriteMemos,
          hadUncommittedMemos,
          hadCorruptMemos,
          history,
          newHistLine,
          rewriteHistory,
          hadUncommittedHistory,
          hadCorruptHistory,
          nextStateFields,
          pausedOps: finalParsed.pausedWork || [],
          snapshotPausedSeq,
          validMemoIds: allValidMemoIdsAfterTurn,
          atMs: sceneMs,
          atText,
          nextSession,
          cliDirty,
          takenMaxSeq,
          lastingChanged: lastingRes.changed,
          lastingFilePath,
          prevLastingBuf,
        });
      } catch (preCommitErr) {
        rollbackLastingNow();
        throw preCommitErr;
      }
      if (!commitRes.ok) {
        if (resumedExistingCli || cliDirty) forceFreshNext.add(pk);
        markTouchedCliForRecovery();
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        backoffUntil.set(pk, now() + schedule[Math.min(schedule.length - 1, streak - 1)]);
        const errCode = commitRes.error || 'session_write';
        writeLog({
          world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false,
          error: errCode, detail: commitRes.detail || '', ms: now() - t0, usage: totalUsage, delta_cost_usd: deltaCostUsd,
        });
        return { ok: false, error: errCode, detail: commitRes.detail || '', ms: now() - t0 };
      }

      failStreaks.delete(pk);
      backoffUntil.delete(pk);
      if (nextHubOut) drainHubOut(frozen.world, frozen.member, nextHubOut);

      // If our concurrent `direction` proposal yielded to a peer (`direction_already`), preserve all verbatim host utterances
      // from this window plus a 1-line conflict notice (without 180-char front truncation) so the latest host instruction is never lost.
      if (lastingRes.yieldedDirection) {
        const yd = lastingRes.yieldedDirection;
        const bufferedLines = mergedHostSpeech.filter((l) => l && !l.startsWith('[공동 방향 동시 변경 재확인]'));
        const rawHostLinesToKeep = bufferedLines.length
          ? bufferedLines
          : extraDiskHostRaw.map((t) => `호스트 발화: "${t}"`);
        if (rawHostLinesToKeep.length > 0 || yd.ownHostAt > yd.peerHostAt) {
          store.appendPendingObs(frozen.world, frozen.member, {
            hostSpeech: [
              ...rawHostLinesToKeep,
              `[공동 방향 동시 변경 재확인] 직전 점검 도중 동료(${yd.peerBy})가 공동 방향을 "${yd.peerText}"(으)로 먼저 저장해 내 변경안("${yd.proposed}")은 보류됨`,
            ],
            hostRawTexts: strictHostPool,
          });
        }
      }

      if (cliDirty) forceFreshNext.add(pk);
      else forceFreshNext.delete(pk);

      const elapsedMs = now() - t0;
      writeLog({
        world: frozen.world, member: frozen.member, rev, sync, reasons: frozen.reasons, ok: true, ms: elapsedMs,
        way, model, compacted: compacted || recoveredFromResumeErr, lookup_used: lookupUsed,
        ...(lookupRoundsLog.length ? { lookup_rounds: lookupRoundsLog } : {}),
        stale_dropped: false,
        context_tokens: lastContextTokens, usage: totalUsage, delta_cost_usd: deltaCostUsd,
        recalled_memos: [], saved_memos: savedMemoIds,
        ...(droppedMemoIds.length ? { dropped_memos: droppedMemoIds } : {}),
        ...(droppedWatchIds.length ? { dropped_watches: droppedWatchIds } : {}),
        ...(savedWatchIds.length ? { saved_watches: savedWatchIds } : {}),
        ...(gearPieces.length ? { gear_saved: gearPieces.length } : {}),
        ...(stockKeep.length ? { gear_stock_saved: stockKeep.length } : {}),
        ...(finalParsed.hasExplicitGearSets ? { gear_sets_saved: Array.isArray(finalParsed.gearSets) ? finalParsed.gearSets.length : -1 } : {}),
        ...(gearDropped.length ? { gear_dropped: gearDropped } : {}),
        ...(newAngle ? { explore_angle: newAngle.v } : {}),
        ...(badAngle ? { explore_angle_bad: badAngle } : {}),
        ...(retreatZeroRaceDropped.length ? { retreat_zero_race_dropped: retreatZeroRaceDropped } : {}),
        ...(finalParsed.retreatDrops?.length ? { retreat_dropped: finalParsed.retreatDrops } : {}),
        ...(lastingRes.applied?.length ? { lasting_applied: lastingRes.applied } : {}),
        brief_id: latestBrief?.id || null, brief_goal: latestBrief?.goal || '',
      });

      return {
        ok: true, rev, ms: elapsedMs, compacted: compacted || recoveredFromResumeErr,
        lookupUsed, lookupRounds: lookupRoundsLog, stale: false, latestBrief,
        savedMemos: savedMemoIds, droppedMemos: droppedMemoIds, droppedWatches: droppedWatchIds, savedWatches: savedWatchIds, recalledMemos: [], usage: totalUsage, deltaCostUsd,
      };
    } finally {
      store.releasePendingSnapshot(frozen.world, frozen.member);
      inFlight.delete(pk);
    }
  }

  function scheduleBackground(frozen, { signalGoalId = null, signalKind = null } = {}) {
    const pk = `${frozen.world}/${frozen.member}`;
    if (busy.has(pk)) {
      const cur = pending.get(pk) || { reasons: new Set(), latestInput: frozen, signalGoalId: null, signalKind: null };
      for (const r of frozen.reasons) cur.reasons.add(r);
      const prevSpeech = cur.latestInput?.currSnap?.recentHostSpeech || [];
      const nextSpeech = frozen.currSnap?.recentHostSpeech || [];
      const mergedSpeech = [...new Set([...prevSpeech, ...nextSpeech])];
      const mergedRawHost = [...new Set([...(cur.latestInput?.turnHostRawTexts || []), ...(frozen.turnHostRawTexts || [])])];
      cur.latestInput = {
        ...frozen,
        turnHostRawTexts: mergedRawHost,
        latestHostAtSec: Math.max(cur.latestInput?.latestHostAtSec || 0, frozen.latestHostAtSec || 0),
        freshHostHit: frozen.freshHostHit
          ? pickNewerHostHit(cur.latestInput?.freshHostHit || null, frozen.freshHostHit.unix, frozen.freshHostHit.token)
          : (cur.latestInput?.freshHostHit || null),
        currSnap: {
          ...frozen.currSnap,
          ...(mergedSpeech.length ? { recentHostSpeech: mergedSpeech } : {}),
        },
      };
      if (signalGoalId) {
        cur.signalGoalId = signalGoalId;
        cur.signalKind = signalKind;
      }
      pending.set(pk, cur);
      return;
    }
    busy.add(pk);
    setImmediate(async () => {
      let nextJob = frozen;
      let nextSigGoalId = signalGoalId;
      let nextSigKind = signalKind;
      let justHandledSig = null;
      const isJobJoinStale = (job) => {
        const curJoin = latestJoinState.get(pk);
        if (!curJoin) return false;
        if (job.joinSess && curJoin.joinSess && curJoin.joinSess !== job.joinSess) return true;
        if (Number.isInteger(job.sessionEndId) && Number.isInteger(curJoin.sessionEndId) && curJoin.sessionEndId !== job.sessionEndId) return true;
        return false;
      };
      try {
        while (nextJob) {
          if (!isOn(nextJob.member) || !(await ensureEntryReady(nextJob.member))) break;
          if ((backoffUntil.get(pk) || 0) > now()) break;
          if (isJobJoinStale(nextJob)) {
            const p = pending.get(pk);
            if (p) {
              pending.delete(pk);
              nextJob = { ...p.latestInput, reasons: [...p.reasons] };
              nextSigGoalId = p.signalGoalId;
              nextSigKind = p.signalKind;
              continue;
            }
            break;
          }
          if (nextSigGoalId) {
            const ensGoal = store.ensureDurableState(nextJob.world, nextJob.member);
            const curGoalId = ensGoal.ok ? (ensGoal.state?.latest_brief?.id || null) : null;
            // Expire `done`/`blocked` signals when the macro goal ID (`sN`) moved on, OR when the refresh that just completed
            // already handled the exact same `(goalId, signalKind)` while this duplicate signal was queued!
            const goalMovedOn = Boolean(curGoalId && curGoalId !== nextSigGoalId);
            const alreadyHandledSameSig = Boolean(
              justHandledSig
              && justHandledSig.goalId === nextSigGoalId
              && (!nextSigKind || justHandledSig.kind === nextSigKind),
            );
            if (goalMovedOn || alreadyHandledSameSig) {
              nextJob = { ...nextJob, reasons: nextJob.reasons.filter((r) => !r.startsWith('signal_')) };
              if (!nextJob.reasons.length) {
                if ((backoffUntil.get(pk) || 0) > now()) break;
                const p = pending.get(pk);
                if (p) {
                  pending.delete(pk);
                  nextJob = { ...p.latestInput, reasons: [...p.reasons] };
                  nextSigGoalId = p.signalGoalId;
                  nextSigKind = p.signalKind;
                  continue;
                }
                break;
              }
            }
          }
          const runGoalId = nextSigGoalId;
          const runSigKind = nextSigKind;
          const res = await executeRefresh(nextJob, { sync: false, allowLookup: true });
          if (res?.ok && !res.stale && runGoalId) {
            justHandledSig = { goalId: runGoalId, kind: runSigKind };
          }
          if ((backoffUntil.get(pk) || 0) > now()) {
            // Retry the failed trigger with the next report, preserving any newer queued input and signal.
            if (!res?.ok && !isJobJoinStale(nextJob)) {
              const retry = pending.get(pk) || { reasons: new Set(), latestInput: nextJob };
              for (const reason of nextJob.reasons) retry.reasons.add(reason);
              if (!retry.signalGoalId) {
                retry.signalGoalId = runGoalId;
                retry.signalKind = runSigKind;
              }
              pending.set(pk, retry);
            }
            break;
          }
          const p = pending.get(pk);
          if (p) {
            pending.delete(pk);
            nextJob = { ...p.latestInput, reasons: [...p.reasons] };
            nextSigGoalId = p.signalGoalId;
            nextSigKind = p.signalKind;
          } else {
            nextJob = null;
          }
        }
      } catch (e) {
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        backoffUntil.set(pk, now() + 30_000);
        writeLog({ world: frozen.world, member: frozen.member, sync: false, ok: false, error: 'internal', detail: String(e?.message || e).slice(0, 200) });
      } finally {
        busy.delete(pk);
      }
    });
  }

  function activeCliSessionIds() {
    const ids = new Set();
    if (!root || typeof root !== 'string') return [];
    const { compactLimit } = resolveContextLimits();
    const tNow = now();
    try {
      const stRoot = fs.lstatSync(root);
      if (stRoot.isSymbolicLink() || !stRoot.isDirectory()) return [];
      for (const wEnt of fs.readdirSync(root, { withFileTypes: true })) {
        if (wEnt.isSymbolicLink() || !wEnt.isDirectory() || !WORLD_RE.test(wEnt.name)) continue;
        const wDir = path.join(root, wEnt.name);
        let mEnts;
        try { mEnts = fs.readdirSync(wDir, { withFileTypes: true }); } catch { continue; }
        for (const mEnt of mEnts) {
          if (mEnt.isSymbolicLink() || !mEnt.isDirectory()) continue;
          const sFile = path.join(wDir, mEnt.name, SESSION_FILE);
          try {
            const st = fs.lstatSync(sFile);
            if (st.isSymbolicLink() || !st.isFile()) continue;
            const sess = readJsonOr(sFile, null);
            if (
              sess?.way === 'codex-cli'
              && !sess.force_fresh_next
              && typeof sess.cli_session_id === 'string' && sess.cli_session_id.trim()
              && sess.last_call_ms && (tNow - sess.last_call_ms <= ONE_HOUR_MS)
              && (sess.last_context_tokens || 0) < compactLimit
            ) {
              ids.add(sess.cli_session_id.trim());
            }
          } catch { /* ignore unreadable session file */ }
        }
      }
    } catch { /* root not created yet */ }
    return [...ids];
  }

  function drainHubOut(world, member, hubOutCandidate = null) {
    if (!hubRef || typeof hubRef.submitRequest !== 'function') return false;
    const ens = store.ensureDurableState(world, member);
    const diskQueue = ens.ok ? normalizeHubOutQueue(ens.state?.hub_out) : [];
    const candQueue = hubOutCandidate ? normalizeHubOutQueue(hubOutCandidate) : [];
    const byAt = new Map();
    for (const item of [...diskQueue, ...candQueue]) {
      if (!byAt.has(item.at)) byAt.set(item.at, item);
    }
    const queue = [...byAt.values()];
    if (!queue.length) return false;
    let drainedUpToAt = 0;
    let allOk = true;
    for (const item of queue) {
      try {
        const res = hubRef.submitRequest({ world, member, ...item });
        if (res?.ok) {
          if (item.at > drainedUpToAt) drainedUpToAt = item.at;
        } else {
          allOk = false;
          break;
        }
      } catch {
        allOk = false;
        break;
      }
    }
    if (drainedUpToAt > 0) {
      store.clearHubOut(world, member, drainedUpToAt);
    }
    return allOk && drainedUpToAt > 0;
  }

  function drainAllPendingHubOut() {
    if (!hubRef || !root || typeof root !== 'string') return 0;
    let drained = 0;
    try {
      const stRoot = fs.lstatSync(root);
      if (stRoot.isSymbolicLink() || !stRoot.isDirectory()) return 0;
      for (const wEnt of fs.readdirSync(root, { withFileTypes: true })) {
        if (wEnt.isSymbolicLink() || !wEnt.isDirectory() || !WORLD_RE.test(wEnt.name)) continue;
        for (const m of DEFAULT_STRATEGY_MEMBERS) {
          const ens = store.ensureDurableState(wEnt.name, m);
          const q = ens.ok ? normalizeHubOutQueue(ens.state?.hub_out) : [];
          if (q.length && drainHubOut(wEnt.name, m, q)) drained++;
        }
      }
    } catch { /* root not created yet */ }
    return drained;
  }

  function setHub(nextHub) {
    hubRef = nextHub || null;
    if (hubRef) drainAllPendingHubOut();
  }

  if (hubRef) drainAllPendingHubOut();

  return {
    on: isOn,
    settings: modelEntryFor,
    status: entryStatusFor,
    activeCliSessionIds,
    setHub,
    drainHubOut,
    drainAllPendingHubOut,
    isBusy: (world, member) => busy.has(`${world}/${member}`),
    runOnce: executeRefresh,
    activeMemosFor: (world, member) => {
      if (!WORLD_RE.test(String(world || ''))) return [];
      return activeMemos(store.readCommittedMemos(world, member));
    },
    memoBundleFor: (world, member) => {
      if (!WORLD_RE.test(String(world || ''))) return { active: [], all: [] };
      const all = store.readCommittedMemos(world, member);
      return { active: activeMemos(all), all };
    },
    keyLabel: (k) => keyLabel(k, game),

    // The reply's `deep` for the mod: the list this member's deep thought last saw and its gear judgments newer than `applied` (the last batch the mod took).
    // The explore angle goes with every reply as it stands now, also while the deep thought is on but could not be called.
    deepReply({ world, member, applied = 0, retreatApplied = 0 }) {
      if (!isOn(member) || !WORLD_RE.test(String(world || ''))) return { on: false };
      const ens = store.ensureDurableState(world, member);
      const state = ens.ok ? ens.state : null;
      const angle = angleOf(state);
      const explore = angle ? { explore_angle: angle } : {};
      if (!isEntryReady(member)) return { on: false, ...explore };
      const out = Array.isArray(state?.gear_out) ? state.gear_out.filter((b) => b.at > applied) : [];
      const retreatOut = normalizeRetreatOut(state?.retreat_out);
      const retreatReq = retreatOut && retreatOut.at > retreatApplied
        ? { retreat: { at: retreatOut.at, ...(retreatOut.scene_at ? { scene_at: retreatOut.scene_at } : {}), patch: retreatOut.patch } }
        : {};
      return { on: true, ...(state?.gear_seen ? { seen: state.gear_seen } : {}), gear: out, ...explore, ...retreatReq };
    },

    // What the question of which way to explore (explore-dir.mjs) takes from this member's deep thought: its angle and its present course.
    exploreHint({ world, member }) {
      if (!isOn(member) || !WORLD_RE.test(String(world || ''))) return { on: false };
      const ens = store.ensureDurableState(world, member);
      const state = ens.ok ? ens.state : null;
      return { on: true, angle: angleOf(state), goal: str(state?.latest_brief?.goal), why: str(state?.latest_brief?.why) };
    },

    // Called inside /v1/plan before assemble(): always returns immediately (0 ms) so Surface never stalls waiting for Deep-Thought.
    async beforePlan({ body, ctx, side = null, member, memberName }) {
      const world = body?.world;
      if (!isOn(member) || !WORLD_RE.test(String(world || '')) || !(await ensureEntryReady(member))) {
        return { active: false, block: '', pausedLine: '', systemTail: '', omitProject: false, omitLasting: false, syncMs: 0 };
      }
      const pk = `${world}/${member}`;
      const report = body?.report || {};
      const effMemberName = memberName || names?.[member] || DEFAULT_MEMBER_NAMES[member] || member;

      const worldLasting = readWorldLasting(world);
      const hasUntriagedOrder = Array.isArray(report?.state?.work?.host_orders)
        && report.state.work.host_orders.some((o) => o && o.closed !== true && o.state === '받음');
      if (!hasUntriagedOrder) {
        latestOrderSigs.set(pk, orderSigOf(report, worldLasting, member));
      }

      const jb = extractJoinBoundary(ctx?.store);
      let curJoinSess = '';
      let curSessionEndId = null;
      if (jb.hasStore) {
        curJoinSess = jb.joinSess || '0';
        curSessionEndId = jb.sessionEndId;
        latestJoinState.set(pk, { joinSess: curJoinSess, sessionEndId: curSessionEndId });
      } else {
        const tail = root ? readDiskJoinTail(path.join(root, world, member, 'events.jsonl')) : null;
        const prevJoin = latestJoinState.get(pk);
        if (tail) {
          curJoinSess = tail.joinSess || prevJoin?.joinSess || '0';
          curSessionEndId = Number.isInteger(tail.sessionEndId) ? tail.sessionEndId : (prevJoin?.sessionEndId ?? null);
          latestJoinState.set(pk, { joinSess: curJoinSess, sessionEndId: curSessionEndId });
        } else {
          curJoinSess = prevJoin?.joinSess || '';
          curSessionEndId = prevJoin?.sessionEndId ?? null;
        }
      }

      const retreatDeep = side?.goal?.retreat_deep;
      if (retreatDeep && retreatDeep.zero_cleared_at > 0) {
        store.syncRetreatDeathZeroClear(world, member, {
          applied: retreatDeep.applied || 0,
          zeroClearedAt: retreatDeep.zero_cleared_at,
          clearedKeys: retreatDeep.cleared_keys || [],
        });
      }

      let pendingPlanResult = null;
      const preSettleEns = store.ensureDurableState(world, member);
      const pendingRepId = preSettleEns.ok && Array.isArray(preSettleEns.state?.paused_work)
        ? preSettleEns.state.paused_work.find((it) => Number.isInteger(it?.pending_report))?.pending_report
        : null;
      if (Number.isInteger(pendingRepId) && Array.isArray(jb.allRows) && jb.allRows.length) {
        for (let i = jb.allRows.length - 1; i >= 0; i--) {
          const r = jb.allRows[i];
          if (r?.kind === 'plan_result' && (r.report ?? r.d?.report) === pendingRepId) {
            pendingPlanResult = r;
            break;
          }
        }
      }

      const settled = store.settleAutoBookmark(world, member, { report, curJoinSess, curSessionEndId, planResult: pendingPlanResult });
      const state = settled.state || null;

      const trig = str(report?.wake?.trigger);
      if (isAutonomousWork(report, effMemberName)) {
        const hostName = ctx?.store?.meta?.()?.hostName || report?.state?.world?.host?.name || '';
        const protectedNames = new Set([...(itemNames?.protectedNames?.(report) || []), hostName, effMemberName].filter(Boolean));
        const translate = (text) => (itemNames?.enabled && text ? itemNames.translateText(text, { protectedNames }) : text);
        lastAutoWorkByPk.set(pk, extractAutoWorkSnapshot(report, side, { reportId: body?.report_id, joinSess: curJoinSess, sessionEndId: curSessionEndId, translate }));
      } else if (trig === 'host_goal') {
        const prevAuto = lastAutoWorkByPk.get(pk);
        if (prevAuto) {
          const tl = Array.isArray(report?.timeline) ? report.timeline : [];
          const selfSwitchedInTl = tl.some((ev) => {
            if (ev?.kind !== 'my_decision') return false;
            if (Number.isInteger(prevAuto.reportId) && Number.isInteger(ev.report) && ev.report < prevAuto.reportId) return false;
            const dec = str(ev.decision).toLowerCase();
            const what = str(ev.what).toLowerCase();
            if (['keep', 'ask', 'talk-only', 'set-refused', 'hold-refuse'].includes(dec)) return false;
            if (!dec && /^(?:keep|ask)\b/.test(what)) return false;
            return true;
          });
          const selfSwitchedInStore = !selfSwitchedInTl && Array.isArray(jb.allRows) && jb.allRows.some((r) => {
            if (r?.kind !== 'plan_result') return false;
            const repNo = r.report ?? r.d?.report;
            if (Number.isInteger(prevAuto.reportId) && Number.isInteger(repNo) && repNo < prevAuto.reportId) return false;
            if (Number.isInteger(body?.report_id) && Number.isInteger(repNo) && repNo >= body.report_id) return false;
            const res = str(r.result ?? r.d?.result).toLowerCase();
            const dec = str(r.decision ?? r.d?.decision).toLowerCase();
            return res === 'accepted' && (dec === 'set' || dec === 'hold');
          });
          if (selfSwitchedInTl || selfSwitchedInStore) {
            lastAutoWorkByPk.delete(pk);
          }
        }
      } else if (trig !== 'retry') {
        lastAutoWorkByPk.delete(pk);
      }

      const brief = state?.latest_brief || null;
      const systemTail = renderSurfaceSystemTail(worldLasting, member);
      const block = renderStrategyBlock(brief);
      const compactBlock = renderStrategyCompactBlock(brief);
      const briefMeta = brief ? { id: brief.id || null, goal: str(brief.goal), roadmap: Array.isArray(brief.roadmap) ? [...brief.roadmap] : [] } : null;
      const pausedLine = renderPausedSurfaceLine(state?.paused_work);
      const briefRev = brief?.brief_rev ?? brief?.rev ?? state?.rev ?? null;
      const version = brief?.id ? `${brief.id}:${briefRev ?? 1}` : null;
      return { active: true, systemTail, block, pausedLine, compactBlock, brief: briefMeta, omitProject: true, omitLasting: true, syncMs: 0, briefId: brief?.id || null, briefRev, version };
    },

    // Called at the end of /v1/plan: buffers any host conversation, rejected plans, and blocked Surface searches for the
    // next Deep-Thought check, and schedules a non-blocking background refresh on initial no_brief, periodic, stalled_streak, down, or done/blocked signals.
    afterPlan({ body, rawReport = null, ctx, side = null, recallRounds = [], member, memberName, recvAt = now(), accepted, answer, strategySignal = null, stratId = null, watchLog = null }) {
      const world = body?.world;
      if (!isOn(member) || !WORLD_RE.test(String(world || '')) || !isEntryReady(member)) return;
      const pk = `${world}/${member}`;
      const report = body?.report || {};

      const preHubEns = store.ensureDurableState(world, member);
      if (hubRef && preHubEns.ok && preHubEns.state?.hub_out) {
        drainHubOut(world, member, preHubEns.state.hub_out);
      }

      const answeredIds = new Set();
      if (accepted) {
        const openOrders = Array.isArray(report?.state?.work?.host_orders) ? report.state.work.host_orders.filter((o) => o && o.closed !== true) : [];
        if (typeof answer?.order === 'string' && ['answered', 'done', 'drop'].includes(answer.order)) {
          const actOrd = openOrders.find((o) => o.active) || openOrders[openOrders.length - 1];
          if (actOrd && Number.isInteger(actOrd.id)) answeredIds.add(actOrd.id);
        }
        if (isObj(answer?.orders)) {
          for (const [oid, stVal] of Object.entries(answer.orders)) {
            const stStr = typeof stVal === 'string' ? stVal : stVal?.state;
            if (['answered', 'done', 'drop'].includes(stStr) && /^\d+$/.test(oid)) answeredIds.add(Number(oid));
          }
        }
      }

      const worldLasting = readWorldLasting(world);
      const curOrderSig = orderSigOf(report, worldLasting, member, { answeredIds });
      latestOrderSigs.set(pk, curOrderSig);

      const hostName = ctx?.store?.meta?.()?.hostName || report?.state?.world?.host?.name || '';
      const protectedNames = new Set([...(itemNames?.protectedNames?.(report) || []), hostName, memberName].filter(Boolean));
      const translate = (text) => (itemNames?.enabled && text ? itemNames.translateText(text, { protectedNames }) : text);

      const classifyHostChatRecipient = (ev) => {
        if (ev?.to_me === true) return { toOtherOnly: false, label: '' };
        const rawTo = ev?.to;
        const tokens = Array.isArray(rawTo)
          ? rawTo.map((x) => str(String(x || '')).replace(/^@/, '')).filter(Boolean)
          : (typeof rawTo === 'string' ? rawTo.split(/[,，、/·\s]+/).map((x) => str(x).replace(/^@/, '')).filter(Boolean) : []);
        const label = Array.isArray(rawTo) ? tokens.join(', ') : str(String(rawTo || ''));
        if (ev?.to_me === false) return { toOtherOnly: true, label };
        if (!tokens.length) return { toOtherOnly: false, label: '' };
        const meLow = str(member).toLowerCase();
        const nameLow = str(memberName).toLowerCase();
        const includesMe = tokens.some((t) => {
          const low = t.toLowerCase();
          return low === meLow || (nameLow && low === nameLow) || low === 'all' || low === '전체' || low === '모두';
        });
        return { toOtherOnly: !includesMe, label };
      };

      // Buffer timeline rejections & blocked Surface recalls even if this turn itself failed or we are in backoff,
      // so Deep-Thought never loses why a plan was rejected or why a search came up empty/unopened.
      const timelineRejections = extractTimelineRejections(report, translate);
      const blockedRecalls = extractBlockedSurfaceRecalls(recallRounds, translate);
      const turnHostSpeech = [];
      const turnHostSpeechEntries = [];
      const turnHostRawTexts = [];
      let answeredHostText = '';
      let latestHostAtSec = 0;
      let turnHostHit = null;
      const reportNowSec = Math.round(asOfSec(body, recvAt));
      const prevRefreshCutoffSec = Number.isFinite(preHubEns.state?.last_refresh_ms) && preHubEns.state.last_refresh_ms > 0
        ? Math.floor(preHubEns.state.last_refresh_ms / 1000) - 2
        : 0;
      const tl = Array.isArray(report.timeline) ? report.timeline : [];
      if (accepted) {
        const rawHostOrders = Array.isArray(report?.state?.work?.host_orders) ? report.state.work.host_orders : [];
        const answeredTexts = [];
        let hostChatsToMeCount = 0;
        for (const o of rawHostOrders) {
          if (!o || !str(o.text)) continue;
          const oText = str(o.text);
          turnHostRawTexts.push(oText);
          if (answeredIds.has(o.id)) {
            answeredTexts.push(oText);
            const line = `호스트 부탁 #${o.id}: "${oText}"`;
            turnHostSpeech.push(line);
            latestHostAtSec = Math.max(latestHostAtSec, reportNowSec);
            const sideOrd = side?.goal?.orders?.get?.(o.id);
            const ordUnix = sideOrd && Number.isFinite(sideOrd.unix) && sideOrd.unix > 0
              ? Math.floor(sideOrd.unix)
              : (!side?.goal?.known && Number.isFinite(Number(o.ago_s)) ? Math.max(1, reportNowSec - Math.max(0, Math.round(Number(o.ago_s)))) : 0);
            if (ordUnix > prevRefreshCutoffSec) {
              const tok = makeHostToken(ordUnix, shortHostHash(oText), sideOrd?.line || '');
              turnHostHit = pickNewerHostHit(turnHostHit, ordUnix, tok);
              turnHostSpeechEntries.push({ text: line, atSec: ordUnix, hostToken: tok });
            } else {
              turnHostSpeechEntries.push(line);
            }
          }
        }
        const hostChatsToMeTexts = [];
        for (const ev of tl) {
          if (ev?.kind === 'chat' && ev.host && str(ev.text)) {
            const cText = str(ev.text);
            turnHostRawTexts.push(cText);
            const agoSec = Number.isFinite(Number(ev.ago_s)) ? Math.max(0, Math.round(Number(ev.ago_s))) : 0;
            const cAtSec = Math.max(1, reportNowSec - agoSec);
            latestHostAtSec = Math.max(latestHostAtSec, cAtSec);
            const cTok = makeHostToken(cAtSec, shortHostHash(cText));
            turnHostHit = pickNewerHostHit(turnHostHit, cAtSec, cTok);
            const rec = classifyHostChatRecipient(ev);
            const line = rec.toOtherOnly
              ? `동료${rec.label ? `(${rec.label})` : ''}에게 한 호스트 채팅: "${cText}"`
              : `호스트 채팅: "${cText}"`;
            if (!rec.toOtherOnly) {
              hostChatsToMeCount++;
              hostChatsToMeTexts.push(cText);
            }
            if (!turnHostSpeech.includes(line)) {
              turnHostSpeech.push(line);
              turnHostSpeechEntries.push({ text: line, atSec: cAtSec, hostToken: cTok });
            }
          }
        }
        if (str(answer?.say) && (answeredTexts.length > 0 || hostChatsToMeCount > 0)) {
          const sayLine = `내 현장 답(예정): "${cut(answer.say, 80)}"`;
          turnHostSpeech.push(sayLine);
          turnHostSpeechEntries.push(sayLine);
        }
        if (answeredTexts.length === 1 && hostChatsToMeTexts.length === 0) {
          answeredHostText = answeredTexts[0];
        }
        if (strategySignal?.note) {
          const noteLine = `현장 전달 메모: "${cut(strategySignal.note, 100)}"`;
          turnHostSpeech.push(noteLine);
          turnHostSpeechEntries.push(noteLine);
        }
      }
      const watchEvents = buildWatchEventEntries(watchLog, answer, translate, reportNowSec);
      if (turnHostSpeechEntries.length || turnHostRawTexts.length || timelineRejections.length || blockedRecalls.length || watchEvents.length) {
        store.appendPendingObs(world, member, {
          hostSpeech: turnHostSpeechEntries,
          hostRawTexts: turnHostRawTexts,
          rejectedPlans: timelineRejections,
          blockedRecalls,
          watchEvents,
        });
      }

      if (!accepted) return;

      const jb = extractJoinBoundary(ctx?.store);
      const rows = jb.allRows;
      if (jb.hasStore) {
        latestJoinState.set(pk, { joinSess: jb.joinSess || '0', sessionEndId: jb.sessionEndId });
      }
      const curJoinObj = latestJoinState.get(pk);
      const curJoinSess = rows.length ? String(rows.at(-1)?.sess || '0') : (curJoinObj?.joinSess || '0');
      const curSessionEndId = jb.hasStore ? jb.sessionEndId : (curJoinObj?.sessionEndId ?? 0);

      const effMemberName = memberName || names?.[member] || DEFAULT_MEMBER_NAMES[member] || member;
      const trig = report?.wake?.trigger;
      const decision = str(answer?.decision);
      const coopList = Array.isArray(answer?.coop) ? answer.coop : (isObj(answer?.coop) ? [answer.coop] : []);
      const hasCoopAccept = decision === 'set' && coopList.some((c) => str(c?.op).toLowerCase() === 'accept');
      const ordersValues = isObj(answer?.orders)
        ? Object.values(answer.orders).map((v) => (typeof v === 'string' ? str(v).toLowerCase() : str(v?.state).toLowerCase()))
        : [];
      const hasOrderFollow = str(answer?.order).toLowerCase() === 'follow' || ordersValues.includes('follow');
      const hasHostFollowSwitch = (decision === 'set' || decision === 'hold') && hasOrderFollow;
      const prevAutoSnap = lastAutoWorkByPk.get(pk) || null;
      const sameAutoJoin = prevAutoSnap
        && (!prevAutoSnap.joinSess || !curJoinSess || prevAutoSnap.joinSess === curJoinSess)
        && (!Number.isInteger(prevAutoSnap.sessionEndId) || prevAutoSnap.sessionEndId === curSessionEndId);
      const hasHostGoalCmd = trig === 'host_goal' && Boolean(sameAutoJoin);

      if (hasCoopAccept || hasHostFollowSwitch || hasHostGoalCmd) {
        let sourceSnap = null;
        let pendingReport = null;
        let isHostGoalSource = false;
        if (hasHostGoalCmd && !hasCoopAccept) {
          sourceSnap = prevAutoSnap;
          isHostGoalSource = true;
        } else if (hasCoopAccept || hasHostFollowSwitch) {
          if (isAutonomousWork(report, effMemberName)) {
            sourceSnap = extractAutoWorkSnapshot(report, side, { reportId: body?.report_id, joinSess: curJoinSess, sessionEndId: curSessionEndId, translate });
            pendingReport = Number.isInteger(body?.report_id) ? body.report_id : null;
          }
        }
        if (sourceSnap && isDifferentTargetGoal(sourceSnap, answer, report, isHostGoalSource)) {
          const sceneSec = Math.floor(asOfSec(body, recvAt));
          store.recordAutoBookmark(world, member, {
            title: sourceSnap.title,
            progress: sourceSnap.progress,
            next: sourceSnap.next,
            why: hasCoopAccept ? '동료 협동 수락' : '호스트 부탁 우선 처리',
            goalSig: sourceSnap.goalSig,
            atMs: Math.round(sceneSec * 1000),
            atText: clockAbs(sceneSec),
            pendingReport,
            joinSess: curJoinSess,
            sessionEndId: curSessionEndId,
          });
          if (isHostGoalSource) lastAutoWorkByPk.delete(pk);
        }
      }

      const waitUntil = backoffUntil.get(pk) || 0;
      if (recvAt < waitUntil) return;

      const ens = store.ensureDurableState(world, member);
      if (!ens.ok) return;
      const state = ens.state;
      const sessRes = store.readSession(world, member);
      const session = sessRes.ok ? sessRes.session : null;
      const curBrief = state?.latest_brief || null;
      const goalMatches = Boolean(stratId && curBrief?.id && stratId === curBrief.id);

      const isBusyNow = busy.has(pk);

      // If a prior refresh entered backoff while signals/downs were queued in `pending`, resume them immediately on the FIRST
      // post-backoff `/v1/plan` turn using THIS turn's fresh `report` & `ctx` (dropping stale signals from old goals or joins).
      let carriedLeftover = null;
      if (!isBusyNow && pending.has(pk)) {
        const lo = pending.get(pk);
        pending.delete(pk);
        const loInput = lo?.latestInput;
        const sameLoJoin = (!loInput?.joinSess || !curJoinSess || loInput.joinSess === curJoinSess)
          && (!Number.isInteger(loInput?.sessionEndId) || loInput.sessionEndId === curSessionEndId);
        if (sameLoJoin && lo) {
          carriedLeftover = lo;
        }
      }

      const p = isBusyNow ? pending.get(pk) : null;
      const fly = isBusyNow ? inFlight.get(pk) : null;
      const baseEventId = isBusyNow
        ? (p ? (p.latestInput?.maxEventId ?? p.latestInput?.events?.at(-1)?.id ?? 0) : (fly?.lastEventId ?? 0))
        : (state?.last_event_id || 0);
      const downAlreadyQueued = isBusyNow && Boolean(p ? p.reasons.has('down') : fly?.hasDown);

      const reasons = [];
      if (!isBusyNow && !state?.latest_brief) reasons.push('no_brief');

      const refreshMs = ((Number(uCfg().refreshMin) > 0 ? Number(uCfg().refreshMin) : 6)) * 60_000;
      const lastRefreshMs = session?.last_call_ms ?? state?.last_refresh_ms ?? null;
      if (!isBusyNow && (lastRefreshMs != null ? (recvAt - lastRefreshMs >= refreshMs) : Boolean(state?.latest_brief))) {
        reasons.push('periodic');
      }
      const curGoalId = stratId || curBrief?.id || '';
      const prevStall = stalledStreaks.get(pk);
      const sameStallScope = prevStall
        && prevStall.goalId === curGoalId
        && prevStall.joinSess === curJoinSess
        && (prevStall.sessionEndId ?? 0) === curSessionEndId;
      if (trig === 'goal_stalled') {
        const streak = (sameStallScope ? prevStall.count : 0) + 1;
        if (streak >= 2) {
          reasons.push('stalled_streak');
          stalledStreaks.set(pk, { count: 0, goalId: curGoalId, joinSess: curJoinSess, sessionEndId: curSessionEndId });
        } else {
          stalledStreaks.set(pk, { count: streak, goalId: curGoalId, joinSess: curJoinSess, sessionEndId: curSessionEndId });
        }
      } else if (trig && trig !== 'retry') {
        stalledStreaks.delete(pk);
      }
      const hasNewDown = rows.some((r) => r.id > baseEventId && r.kind === 'down')
        || (!downAlreadyQueued && (trig === 'back_up' || tl.some((ev) => ev?.kind === 'down' || (ev?.kind === 'fight' && Number(ev?.downs) > 0))));
      if (hasNewDown) reasons.push('down');

      let sigGoalId = null;
      let sigKind = null;
      if (goalMatches) {
        if (strategySignal?.signal === 'done') {
          reasons.push('signal_done');
          sigGoalId = curBrief.id;
          sigKind = 'done';
        } else if (strategySignal?.signal === 'blocked') {
          reasons.push(`signal_blocked${strategySignal.note ? `(${cut(strategySignal.note, 40)})` : ''}`);
          sigGoalId = curBrief.id;
          sigKind = 'blocked';
        }
      }

      if (carriedLeftover) {
        if (carriedLeftover.reasons.has('down') && !reasons.includes('down')) reasons.push('down');
        if (!sigGoalId && carriedLeftover.signalGoalId && carriedLeftover.signalGoalId === curBrief?.id) {
          const reason = [...carriedLeftover.reasons].find((r) => r.startsWith(`signal_${carriedLeftover.signalKind}`));
          if (reason) {
            reasons.push(reason);
            sigGoalId = carriedLeftover.signalGoalId;
            sigKind = carriedLeftover.signalKind;
          }
        }
      }

      if (!reasons.length) return;

      const loIn = carriedLeftover?.latestInput;
      const mergedTurnSpeech = [...new Set([...(loIn?.currSnap?.recentHostSpeech || []), ...turnHostSpeech])];
      const mergedTurnRawHost = [...new Set([...(loIn?.turnHostRawTexts || []), ...turnHostRawTexts])];
      const mergedHostAtSec = Math.max(loIn?.latestHostAtSec || 0, latestHostAtSec);
      const mergedTurnHostHit = turnHostHit
        ? pickNewerHostHit(loIn?.freshHostHit || null, turnHostHit.unix, turnHostHit.token)
        : (loIn?.freshHostHit || null);

      const frozen = freezeStrategyInput({
        ctx, side, game, itemNames, root, world, member, memberName, names, report: rawReport || report, reportId: body.report_id, reportUnix: body.report_unix, recvAt,
        reasons, answeredIds, recentHostSpeech: mergedTurnSpeech,
        turnHostRawTexts: mergedTurnRawHost,
        latestHostText: answeredHostText, latestHostAtSec: mergedHostAtSec, turnHostHit: mergedTurnHostHit,
        sigGoalId, sigKind, lastingEnabled: isLastingOn(),
        hubPolicy: hubRef ? hubRef.summaryForMember(world, member) : '',
      });
      scheduleBackground(frozen, { signalGoalId: sigGoalId, signalKind: sigKind });
    },
  };
}
