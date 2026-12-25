// strategy.mjs — upper multi-turn deep-thought session (Opus, 1h prompt cache) + game-ID-linked memory graph
// + deterministic no-summary session recovery.
//
// Switch off (the default): zero files read/written, zero logs, zero prompt bytes changed.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { clockAbs, oneMeal, evLine } from './memrender.mjs';
import { BIOME_KO, talkNames } from './memderive.mjs';
import { createMemoryOpener, runQueries } from './memory.mjs';
import { createItemNames, displayKo, normKey } from './item-names.mjs';
import { firstJson } from './recall-loop.mjs';
import { readState as readLastingState, fileOf as lastingFileOf, sameWords, DEFAULT_DIRECTION } from './lasting.mjs';
import { parseTeamBase } from './surface-multiturn.mjs';
import { viewForCall } from './select-retrieve.mjs';
import { baseChestKeysOf } from './stock.mjs';
import { parseRawWatch, normalizeMemoWatch, isWatchActive, formatWatchTag, renderRelatedWatches } from './strategy-watch.mjs';
import { entryProblem } from './llm/table.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
let cachedBriefTpl = null;
function loadBriefTpl() {
  if (cachedBriefTpl === null) {
    const f = path.join(HERE, 'strategy-brief.md');
    cachedBriefTpl = fs.existsSync(f) ? fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').trim() : '';
  }
  return cachedBriefTpl;
}
export const BRIEF_TPL = loadBriefTpl();
export const MARK_ON = 'upper-strategy.on';
export const MARK_OFF = 'upper-strategy.off';
export const SESSION_FILE = 'strategy-session.json';
export const HISTORY_FILE = 'strategy-history.jsonl';
export const MEMOS_FILE = 'strategy-memos.jsonl';
export const PENDING_FILE = 'strategy-pending.json';
export const LOG_FILE = 'strategy.jsonl';

const WORLD_RE = /^[0-9a-f]{32}$/;
const ONE_HOUR_MS = 58 * 60 * 1000;   // refresh session cleanly before 1h cache TTL expires
const THIRTY_MIN_MS = 28 * 60 * 1000; // refresh OpenAI/Gemini API session cleanly before 30m cache TTL expires
const DEFAULT_CALL_TIMEOUT_SEC = 300; // single-call inactivity hang guard (no total elapsed or lookup round cap)
const DEFAULT_STRATEGY_MEMBERS = ['claude', 'gpt', 'gemini', 'grok'];
const DEFAULT_MEMBER_NAMES = { claude: 'Claude', gpt: 'ChatGPT', gemini: 'Gemini', grok: 'Grok' };
const isCliWay = (w) => w === 'claude-cli' || w === 'codex-cli';
const isApiWay = (w) => w === 'anthropic-api' || w === 'openai-api' || w === 'gemini-api';
const isOpenAiWay = (w) => w === 'codex-cli' || w === 'openai-api';
const isGeminiWay = (w) => w === 'gemini-api';

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
const cut = (s, n) => { const t = String(s || '').replace(/\s+/g, ' ').trim(); return t.length > n ? `${t.slice(0, n - 1)}…` : t; };

function atomicWrite(file, content) {
  const dir = path.dirname(file);
  fs.mkdirSync(dir, { recursive: true });
  const tmp = `${file}.${process.pid}.${Date.now()}.${crypto.randomUUID().slice(0, 8)}.tmp`;
  try {
    fs.writeFileSync(tmp, content, 'utf8');
    fs.renameSync(tmp, file);
    return true;
  } catch (e) {
    try { fs.rmSync(tmp, { force: true }); } catch { /* */ }
    throw e;
  }
}

function readJsonOr(file, fallback = null) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  } catch { return fallback; }
}

function readJsonl(file) {
  try {
    if (!fs.existsSync(file)) return [];
    return fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '').split('\n')
      .map((l) => l.trim()).filter(Boolean)
      .map((l) => { try { return JSON.parse(l); } catch { return null; } })
      .filter(Boolean);
  } catch { return []; }
}

export function strategyBriefFor(name) {
  return loadBriefTpl().split('{{name}}').join(name || 'Claude');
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

// Masks any unverified/unseen game object names mentioned from pretraining knowledge before saving or injecting into Sonnet.
export function sanitizeUnseenText(text, game, allowedObjects) {
  const s = str(text);
  if (!s || !game?.nodes || !allowedObjects) return s;

  const allowedSq = new Set();
  for (const k of allowedObjects) {
    const n = game.nodes[k];
    if (!n) continue;
    for (const cand of [n.name, n.ko, displayKo(n), n.en, ...(Array.isArray(n.alias) ? n.alias : [])]) {
      if (typeof cand === 'string' && cand.trim()) allowedSq.add(squashName(cand));
    }
  }

  const { list, vocab } = getSanitizeMatcher(game);
  const st = squashName(s);
  const taken = [];
  const unseenSpans = [];

  for (const e of list) {
    if (!st.includes(e.sq)) continue;
    for (const m of s.matchAll(e.re)) {
      const a = m.index, b = a + m[1].length;
      if (taken.some(([x, y]) => a < y && b > x)) continue;
      if (e.isFirst) {
        const nx = /^\s+([가-힣]+)/.exec(s.slice(b));
        if (nx && vocab.has(nx[1]) && !SANITIZE_NEAR_OK.has(nx[1])) continue;
      }
      if (e.isLast) {
        const pv = /([가-힣]+)\s+$/.exec(s.slice(0, a));
        if (pv && !SANITIZE_NEAR_OK.has(pv[1]) && !SANITIZE_JOSA_END_RE.test(pv[1])) continue;
      }
      taken.push([a, b]);
      if (!allowedObjects.has(e.k) && !allowedSq.has(e.sq)) {
        unseenSpans.push([a, b]);
      }
    }
  }

  if (!unseenSpans.length) return s;
  unseenSpans.sort((x, y) => y[0] - x[0]);
  let out = s;
  for (const [a, b] of unseenSpans) {
    out = `${out.slice(0, a)}미확인 대상${out.slice(b)}`;
  }
  return out;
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

export function supersedesIdsOf(val) {
  const raw = Array.isArray(val) ? val : (typeof val === 'string' ? val.split(/[\s,]+/) : []);
  const out = [];
  for (const tok of raw) {
    const t = str(tok);
    if (!/^m:?\d+$/i.test(t)) continue;
    const id = `m${t.replace(/^m:?/i, '')}`;
    if (!out.includes(id)) out.push(id);
  }
  return out;
}

// Active memos excluding any superseded by a later memo.
export function activeMemos(memos = []) {
  const replaced = new Set();
  for (const m of memos) {
    for (const sid of supersedesIdsOf(m?.supersedes)) replaced.add(sid);
  }
  return memos.filter((m) => m && m.id && !replaced.has(m.id));
}

export function keyLabel(k, game) {
  if (!k) return '';
  if (k.startsWith('o:') && game?.nodes?.[k]) return displayKo(game.nodes[k]) || game.nodes[k].name || k;
  if (k.startsWith('area:')) { const a = k.slice(5); return BIOME_KO[a] ? `${BIOME_KO[a]}(${a})` : k; }
  return k;
}

// Extracts a compact, JSON-comparable strategic state snapshot from a 4-zone report.
export function extractSnapshot(report = {}, { worldLasting = null, member = 'claude', names = DEFAULT_MEMBER_NAMES, hostName = '', answeredIds = null, recentHostSpeech = null } = {}) {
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
  const graves = Array.isArray(body.lost_on_down) ? body.lost_on_down : [];

  // Base stock & facilities summary: preserve mod notices without arbitrary slicing.
  const stockLines = Array.isArray(world?.team?.base) ? [...world.team.base] : [];
  const facilities = {
    base: world.base ?? null,
    memory: world.memory ?? null,
    smelt: world.smelt_stations ?? null,
    cook: world.cook ? { pots: world.cook.pots, ready: world.cook.ready, cooking: world.cook.cooking } : null,
    farm: world.farm ? { plots: world.farm.plots, ripe: world.farm.ripe, growing: world.farm.growing, empty: world.farm.empty, water_can: world.farm.water_can, next_ripe_s: world.farm.next_ripe_s } : null,
  };
  const canDo = {
    hunt: world?.can_do?.hunt ?? null,
    smelt: world?.can_do?.smelt ?? null,
    gather: world?.can_do?.gather ?? null,
    craft: world?.can_do?.craft ?? null,
  };
  const places = Array.isArray(world.places) ? [...world.places] : [];
  const mates = isObj(world?.team?.members) || Array.isArray(world?.team?.members)
    ? world.team.members
    : null;
  const coop = world?.team?.coop ?? null;
  const workNow = (work.goal_now || work.plan) ? { goal_now: work.goal_now ?? null, plan: work.plan ?? null } : null;
  const hostOrders = Array.isArray(work.host_orders)
    ? work.host_orders.filter((o) => o && o.closed !== true && !['답함', '끝남', '밀려남'].includes(o.state) && !(answeredIds && answeredIds.has(o.id)))
    : [];
  const avoid = Array.isArray(work.avoid) ? work.avoid : [];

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
    vitals, worn, gear, bag, graves, stockLines, facilities, canDo, places, mates, coop, workNow,
    host: world.host ?? (hostName ? { name: hostName } : null),
    hostOrders, avoid,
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
  if (!prev) {
    const lines = [
      `내 몸: ${vitalsLine}`,
      `착용 장비: ${curr.worn ? JSON.stringify(curr.worn) : '확인된 착용 정보 없음'}`,
      `도구·무기: ${curr.gear ? JSON.stringify(curr.gear) : '없음'}`,
      `가방: ${Object.keys(curr.bag || {}).length ? JSON.stringify(curr.bag) : '비어 있음'}`,
    ];
    if (curr.graves?.length) lines.push(`회수할 무덤: ${JSON.stringify(curr.graves)}`);
    lines.push(`기지·시설·밭: ${JSON.stringify(curr.facilities)}`);
    if (curr.stockLines?.length) lines.push(`기지 상자·재고 요약:\n${curr.stockLines.map((l) => `  ${l}`).join('\n')}`);
    lines.push(`가능한 일(열린 범위): ${JSON.stringify(curr.canDo)}`);
    if (curr.places?.length) lines.push(`알려진 주요 위치: ${curr.places.join(' / ')}`);
    if (curr.workNow) lines.push(`지금 진행 중인 작업: ${JSON.stringify(curr.workNow)}`);
    if (curr.mates) lines.push(`동료 상태: ${JSON.stringify(curr.mates)}`);
    if (curr.coop) lines.push(`진행 중인 협동: ${JSON.stringify(curr.coop)}`);
    if (curr.host) lines.push(`호스트: ${JSON.stringify(curr.host)}`);
    if (curr.hostOrders?.length) lines.push(`열린 호스트 부탁: ${JSON.stringify(curr.hostOrders)}`);
    if (curr.recentHostSpeech?.length) lines.push(`이번 점검 구간 호스트 대화·현장 메모: ${curr.recentHostSpeech.join(' / ')}`);
    if (curr.avoid?.length) lines.push(`피할 곳: ${JSON.stringify(curr.avoid)}`);
    lines.push(currentTailBlock);
    if (curr.lasting?.peerStanding?.length) lines.push(`동료가 맡은 역할·약속(참고): ${curr.lasting.peerStanding.join(' / ')}`);
    return lines.join('\n');
  }

  const changes = [];
  if (JSON.stringify(curr.worn) !== JSON.stringify(prev.worn)) changes.push(`착용 장비 변경: ${JSON.stringify(curr.worn)}`);
  if (JSON.stringify(curr.gear) !== JSON.stringify(prev.gear)) changes.push(`도구·무기 변경: ${JSON.stringify(curr.gear)}`);
  const bagDiff = diffMap(curr.bag, prev.bag);
  if (bagDiff.length) changes.push(`가방 현재값(변경분): ${bagDiff.join(', ')}`);
  if (JSON.stringify(curr.graves) !== JSON.stringify(prev.graves)) changes.push(`무덤 상태 변경: ${curr.graves?.length ? JSON.stringify(curr.graves) : '모두 회수됨/없음'}`);
  if (JSON.stringify(curr.facilities) !== JSON.stringify(prev.facilities)) changes.push(`기지·시설·밭 변경: ${JSON.stringify(curr.facilities)}`);
  const stockAdded = diffStockLines(curr.stockLines, prev.stockLines);
  if (stockAdded.length) changes.push(`기지 상자·재고 갱신 줄:\n${stockAdded.map((l) => `  ${l}`).join('\n')}`);
  for (const sub of ['hunt', 'smelt', 'craft', 'gather']) {
    if (JSON.stringify(curr.canDo?.[sub]) !== JSON.stringify(prev.canDo?.[sub])) {
      changes.push(`가능한 일(${sub}) 변경: ${JSON.stringify(curr.canDo?.[sub])}`);
    }
  }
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
  return [`내 몸: ${vitalsLine}`, currentTailBlock, ...(changes.length ? ['직전 점검 대비 달라진 상태:', ...changes.map((c) => `- ${c}`)] : ['직전 점검 대비 달라진 상태: 큰 변화 없음'])].join('\n');
}

// Renders memo table-of-contents (1 line per active memo) for on-demand lookup("memos").
export function renderMemoIndex(memos, game, maxLines = Infinity, { currentGoalId = null, playSec = null } = {}) {
  const active = activeMemos(memos);
  if (!active.length) return '남겨 둔 기억 메모: 아직 없음';
  const shown = Number.isFinite(maxLines) && active.length > maxLines ? active.slice(-maxLines) : active;
  const omitted = active.length - shown.length;
  const lines = [`남겨 둔 기억 목차 (유효 ${active.length}개${omitted > 0 ? `, 최근 ${shown.length}개 표시 — 이전 메모는 lookup으로 조회` : ''}):`];
  for (const m of shown) {
    const wActive = m.watch ? isWatchActive(m, { currentGoalId, playSec }) : null;
    const watchTag = m.watch
      ? `watch(${formatWatchTag(m.watch, (k) => keyLabel(k, game), { active: wActive, playSec })})`
      : '';
    const tags = [m.situation, ...(m.links || []).map((k) => keyLabel(k, game)), watchTag].filter(Boolean).join(' · ');
    lines.push(`- ${m.id}${tags ? ` [${tags}]` : ''} (${m.at_text || m.at_utc || ''}): ${cut(m.text, 160)}`);
  }
  return lines.join('\n');
}

// 1-hop associative recall across active memos and frozen event lines for current place, recent events, orders, and roadmap targets.
export function recallMemosAndEvents({ memos = [], events = [], seedKeys = new Set(), game = null }) {
  const active = activeMemos(memos);
  if (!seedKeys.size) return { recalledMemos: [], recalledEvents: [], text: '' };
  const matchedMemos = active.filter((m) => (m.links || []).some((k) => seedKeys.has(k)));
  const linkedEventIds = new Set();
  for (const m of matchedMemos) {
    for (const k of m.links || []) {
      if (k.startsWith('e:')) linkedEventIds.add(Number(k.slice(2)));
    }
  }
  const evById = new Map(events.map((e) => [e.id, e]));
  const matchedEvents = [];
  for (const id of linkedEventIds) {
    if (evById.has(id)) matchedEvents.push(evById.get(id));
  }
  for (let i = events.length - 1; i >= 0 && matchedEvents.length < 12; i--) {
    const e = events[i];
    if (linkedEventIds.has(e.id)) continue;
    if (!['down', 'fight', 'act', 'boss_seen', 'boss_kill'].includes(e.kind)) continue;
    if ((e.keys || []).some((k) => seedKeys.has(k))) matchedEvents.push(e);
  }
  if (!matchedMemos.length && !matchedEvents.length) return { recalledMemos: [], recalledEvents: [], text: '' };
  const lines = ['이번 상황·목적지와 연결된 과거 기록:'];
  for (const m of matchedMemos) {
    const tags = (m.links || []).map((k) => keyLabel(k, game)).join(', ');
    lines.push(`- [내 메모 ${m.id} · ${m.at_text || m.at_utc || ''}${m.situation ? ` · ${m.situation}` : ''}${m.gear_cond ? ` · 당시 ${m.gear_cond}` : ''} · 당시 내 기록, 관찰 사실 아님] ${m.text}${tags ? ` (연결: ${tags})` : ''}`);
  }
  for (const e of matchedEvents) {
    lines.push(`- ${e.line}`);
  }
  return { recalledMemos: matchedMemos.map((m) => m.id), recalledEvents: matchedEvents.map((e) => e.id), text: lines.join('\n') };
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

export function buildRecoveryPrefix({ history = [], memos = [], prevTurns = [], completedExchanges = null, currLasting = null, game = null, budgetChars = 14000 } = {}) {
  const pairs = [];
  if (Array.isArray(completedExchanges) && completedExchanges.length) {
    for (const ex of completedExchanges) {
      if (str(ex?.user) && str(ex?.assistant)) pairs.push({ user: ex.user, assistant: ex.assistant });
    }
  } else {
    for (let i = 0; i + 1 < prevTurns.length; i += 2) {
      if (prevTurns[i]?.role === 'user' && prevTurns[i + 1]?.role === 'assistant') {
        pairs.push({ user: prevTurns[i].content, assistant: prevTurns[i + 1].content });
      }
    }
  }
  const firstOpen = history[0];
  const latest = history.at(-1);
  const anchorLines = ['[세션 복원 기준점]'];
  if (firstOpen) anchorLines.push(`- 출발 기록(${firstOpen.id}): ${cut(firstOpen.goal || '자율 생활 시작', 120)}`);
  if (latest) anchorLines.push(`- 직전 방향(${latest.id}): ${cut(latest.goal || '쉬어 가는 흐름', 140)}${latest.done_when ? ` (마무리 기준: ${cut(latest.done_when, 90)})` : ''}`);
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

function normalizeLookupItem(x) {
  if (typeof x === 'string') {
    const s = str(x);
    return s || null;
  }
  if (!isObj(x)) return null;
  const c = { ...x };
  if (!str(c.q)) {
    if (str(c.op)) c.q = 'game';
    else if (str(c.key)) c.q = 'goal';
    else if (c.place != null && c.place !== '') c.q = 'near';
    else if (c.id != null && c.id !== '') c.q = 'follow';
    else if (str(c.text)) c.q = 'find';
    else if (c.ago_min != null || c.t != null) c.q = 'when';
    else if (str(c.target)) c.q = 'about';
  }
  return str(c.q) ? c : null;
}

export function parseStrategyJson(text) {
  const j = firstJson(text);
  if (!isObj(j)) return null;
  const hasKnownKey = ['goal', 'roadmap', 'lookup', 'memos', 'direction', 'standing', 'keep_goal', 'cautions', 'why', 'done_when', 'free'].some((k) => k in j);
  if (!hasKnownKey) return null;
  const arrStr = (v) => (Array.isArray(v) ? v.map((x) => str(x)).filter(Boolean) : []);
  const memos = Array.isArray(j.memos)
    ? j.memos.filter((m) => isObj(m) && str(m.text)).map((m) => {
      const parsedWatch = parseRawWatch(m.watch);
      const supIds = supersedesIdsOf(m.supersedes);
      return {
        situation: str(m.situation) || '경험',
        text: str(m.text),
        links: Array.isArray(m.links) ? m.links.map((x) => str(x)).filter(Boolean) : [],
        ...(supIds.length === 1 ? { supersedes: supIds[0] } : (supIds.length > 1 ? { supersedes: supIds } : {})),
        ...(parsedWatch ? { watch: parsedWatch } : {}),
      };
    })
    : [];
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
  const hasExplicitFree = typeof j.free === 'string';
  const hasExplicitKeepGoal = typeof j.keep_goal === 'boolean';
  const hasExplicitMemos = Array.isArray(j.memos);
  const hasStrategyFields = hasExplicitGoal || hasExplicitRoadmap || hasExplicitKeepGoal || hasExplicitCautions || hasExplicitWhy || hasExplicitDoneWhen || hasExplicitFree;
  if (!hasStrategyFields && !hasExplicitDirection && !hasExplicitStanding && !hasExplicitMemos && lookup.length === 0) return null;
  return {
    keepGoal: j.keep_goal === true,
    hasExplicitKeepGoal,
    hasExplicitGoal,
    hasExplicitWhy,
    hasExplicitDoneWhen,
    hasExplicitRoadmap,
    hasExplicitCautions,
    hasExplicitFree,
    hasExplicitMemos,
    hasExplicitDirection,
    direction,
    hasExplicitStanding,
    standing,
    lookupOnly: lookup.length > 0 && !hasStrategyFields && !hasExplicitDirection && !hasExplicitStanding,
    invalidFinal: !hasStrategyFields && !hasExplicitDirection && !hasExplicitStanding && !hasExplicitMemos,
    hasCoreGoalFields: hasStrategyFields,
    roadmap: arrStr(j.roadmap),
    goal: hasExplicitGoal ? j.goal.trim() : '',
    why: str(j.why),
    done_when: str(j.done_when),
    cautions: arrStr(j.cautions),
    free: str(j.free),
    memos,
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
  const hasGoal = Boolean(str(brief.goal));
  const hasRoadmap = Array.isArray(brief.roadmap) && brief.roadmap.length > 0;
  const hasCautions = Array.isArray(brief.cautions) && brief.cautions.length > 0;
  const hasFree = Boolean(str(brief.free));
  const hasWhy = Boolean(str(brief.why));
  if (!hasGoal && !hasRoadmap && !hasCautions && !hasFree && !hasWhy && !str(brief.id)) return '';
  const when = str(brief.at_text);
  const lines = [`심층 생각 (${brief.id || 's1'}${when ? ` · ${when} 정리` : ''}):`];
  if (hasRoadmap) {
    lines.push(`- 큰 흐름: ${brief.roadmap.map((s, i) => `${i + 1}) ${s}`).join(' → ')}`);
  }
  if (hasGoal) lines.push(`- 지금 방향: ${brief.goal}${hasWhy ? ` (${brief.why})` : ''}`);
  else if (!hasRoadmap && (hasFree || hasWhy || str(brief.id))) {
    lines.push(`- 지금 방향: 뚜렷한 목표 없이 쉬어 가는 흐름${hasWhy ? ` (${brief.why})` : ''}`);
  }
  if (str(brief.done_when)) lines.push(`- 마무리 기준: ${brief.done_when}`);
  if (hasCautions) {
    lines.push(`- 경험 유의점: ${brief.cautions.join(' / ')}`);
  }
  if (hasFree) lines.push(`- 현장 여유: ${brief.free}`);
  if (settledNotes.length) lines.push(`- 이 방향 중 앞서 진행한 일: ${settledNotes.join(' → ')}`);
  lines.push('(호스트의 부탁과 시스템 프롬프트 끝단의 공동 방향·맡은 역할이 바탕이 되며, 당장의 몸 상태와 동료 협동에 맞춰 유연하게 움직인다. 현재 방향과의 관계나 마무리·막힘을 답 JSON에 "strategy_align": "follow" | "detour" | "done" | "blocked"(선택 메모 "strategy_note")로 함께 적을 수 있다.)');
  return lines.join('\n');
}

// Compact ~450-550 char core block kept at the tail of every incremental surface turn so direction stays in view.
export function renderStrategyCompactBlock(brief) {
  if (!isObj(brief)) return '';
  const hasContent = str(brief.goal) || str(brief.done_when) || (Array.isArray(brief.cautions) && brief.cautions.length);
  if (!hasContent) return '';
  const ver = brief.id ? `${brief.id}${brief.rev ? `:r${brief.rev}` : ''}` : 's1';
  const lines = [`심층 생각 요약 (${ver}):`];
  if (str(brief.goal)) lines.push(`- 지금 방향: ${brief.goal}`);
  if (str(brief.done_when)) lines.push(`- 마무리 기준: ${brief.done_when}`);
  if (Array.isArray(brief.cautions) && brief.cautions.length) {
    lines.push(`- 경험 유의점: ${brief.cautions.slice(0, 3).map((c) => cut(c, 110)).join(' / ')}`);
  }
  lines.push('(현재 방향과의 관계를 답 JSON에 "strategy_align": "follow" | "detour" | "done" | "blocked"(선택 "strategy_note")로 함께 적을 수 있다.)');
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

// Strips Surface-authored PlanStep quotes from C# AIPlanRules.RefusedNote so only C#'s own refusal diagnosis is scanned,
// and restricts mod-reason spoiler exemptions strictly to crafting/maintenance station facilities (e.g. UpgradeForge).
function stripQuotedStepsFromModReason(raw) {
  let s = str(raw);
  if (!s) return '';
  s = s.replace(/\.\s*받지\s*않은\s*단계:[\s\S]*$/, '');
  s = s.replace(/^계획을[^—]*?\d+단계\s*'[^']*'(?:부터\s*받지\s*않음)?\s*—\s*/, '');
  return s.trim();
}

function isFacilityStationNode(game, k) {
  const n = game?.nodes?.[k];
  if (!n || n.type === 'Creature') return false;
  if (n.facts?.base?.crafting) return true;
  if (Array.isArray(n.role) && n.role.some((r) => /station|bench|table|forge|furnace|anvil|kiln|pot/i.test(String(r)))) return true;
  if (/WorkBench|Workbench|Table|Forge|Furnace|Kiln|Anvil|CookingPot|SalvageAndRepairStation|Distillery|Loom|Sawmill|HydraAltar/i.test(String(n.name || ''))) return true;
  return false;
}

function extractModAllowedStations(modReasons = [], game = null) {
  if (!game?.nodes || !Array.isArray(modReasons) || !modReasons.length) return [];
  const cleaned = modReasons.map(stripQuotedStepsFromModReason).filter(Boolean);
  if (!cleaned.length) return [];
  return [...extractMentionedObjectKeys(cleaned, game)].filter((k) => isFacilityStationNode(game, k));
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
    const reqs = Array.isArray(rd?.request) ? rd.request : [];
    const logs = Array.isArray(rd?.log) ? rd.log : [];
    const text = String(rd?.result || '');
    const sections = text.split(/\n(?=\(\d+\)\s*\{)/);
    for (let i = 0; i < Math.max(reqs.length, logs.length); i++) {
      const q = reqs[i] || (logs[i] ? { q: logs[i].q, target: logs[i].target, ...(logs[i].op ? { op: logs[i].op } : {}) } : null);
      const lg = logs[i] || null;
      const sec = sections.find((s) => s.startsWith(`(${i + 1}) `)) || '';
      const bodyLines = sec.split('\n').slice(1).map((l) => l.trim()).filter(Boolean);
      const bodyJoin = bodyLines.join(' / ');
      if (!lg?.err && isGameRuleIndexQuery(q, bodyJoin)) continue;
      const blockedByText = BLOCKED_SEARCH_RE.test(bodyJoin);
      const isBlocked = Boolean(lg?.err) || lg?.hits === 0 || blockedByText;
      if (!isBlocked || !q) continue;
      const reasonLine = bodyLines.find((l) => BLOCKED_SEARCH_RE.test(l) || /찾지 못함/.test(l)) || bodyLines[0] || (lg?.err ? `오류(${lg.err})` : '일치하는 기록 0건');
      const line = `${translate(JSON.stringify(q))} → ${cut(translate(reasonLine), 180)}`;
      if (!out.includes(line)) out.push(line);
    }
  }
  return out;
}

function extractTimelineRejections(report = {}, translate = (x) => x) {
  const tl = Array.isArray(report?.timeline) ? report.timeline : [];
  const lines = [];
  const modReasons = [];
  for (const ev of tl) {
    if (ev?.kind === 'answer_rejected' && str(ev.reason)) {
      const rawReason = str(ev.reason);
      modReasons.push(rawReason);
      const line = `시작 전 반려: ${cut(translate(rawReason), 200)}`;
      if (!lines.includes(line)) lines.push(line);
    } else if (ev?.kind === 'my_decision' && Array.isArray(ev.effects)) {
      for (const ef of ev.effects) {
        if (ef?.kind === 'answer_partial_rejected' && str(ef.detail)) {
          const rawDetail = str(ef.detail);
          modReasons.push(rawDetail);
          const line = `일부 단계 반려: ${cut(translate(rawDetail), 200)}`;
          if (!lines.includes(line)) lines.push(line);
        }
      }
    }
  }
  return { lines, modReasons };
}

function cloneKnowledgeView(rawView) {
  if (!rawView) return null;
  return {
    ...rawView,
    open: new Set(rawView.open || []),
    seen: rawView.seen ? new Set(rawView.seen) : new Set(),
    stations: rawView.stations ? new Set(rawView.stations) : new Set(),
    recipes: rawView.recipes ? new Set(rawView.recipes) : new Set(),
    drops: Array.isArray(rawView.drops) ? [...rawView.drops] : (rawView.drops ? [...rawView.drops] : []),
  };
}

function mergeKnowledgeViews(primary, extra) {
  if (!primary) return cloneKnowledgeView(extra);
  if (!extra) return primary;
  if (extra.open) {
    if (!primary.open) primary.open = new Set();
    for (const k of extra.open) primary.open.add(k);
  }
  if (extra.seen) {
    if (!primary.seen) primary.seen = new Set();
    for (const k of extra.seen) primary.seen.add(k);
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

const JOIN_BOUNDARY_CACHE = new WeakMap();

function extractJoinBoundary(store) {
  if (typeof store?.rows !== 'function') return { hasStore: false, joinSess: '', sessionEndId: null, allRows: [] };
  const allRows = store.rows() || [];
  const excludedRows = store.observationRows?.()?.excluded || (typeof store.filtered === 'function' ? store.filtered() : []);
  const lastRowId = allRows.length ? (allRows.at(-1)?.id ?? allRows.length) : 0;
  const lastExclId = Array.isArray(excludedRows) && excludedRows.length ? (excludedRows.at(-1)?.id ?? excludedRows.length) : 0;
  const lastSess = allRows.length ? String(allRows.at(-1)?.sess || '') : '';
  const cached = JOIN_BOUNDARY_CACHE.get(store);
  if (cached && cached.rowsLen === allRows.length && cached.lastRowId === lastRowId
    && cached.exclLen === (Array.isArray(excludedRows) ? excludedRows.length : 0)
    && cached.lastExclId === lastExclId && cached.joinSess === lastSess) {
    return { hasStore: true, joinSess: cached.joinSess, sessionEndId: cached.sessionEndId, allRows };
  }
  let sessionEndId = 0;
  for (let i = allRows.length - 1; i >= 0; i--) {
    const row = allRows[i];
    if (row?.kind === 'session_end' && Number.isInteger(row.id)) {
      if (row.id > sessionEndId) sessionEndId = row.id;
      break;
    }
  }
  if (Array.isArray(excludedRows)) {
    for (let i = excludedRows.length - 1; i >= 0; i--) {
      const row = excludedRows[i];
      if (row?.kind === 'session_end' && Number.isInteger(row.id)) {
        if (row.id > sessionEndId) sessionEndId = row.id;
        break;
      }
    }
  }
  JOIN_BOUNDARY_CACHE.set(store, {
    rowsLen: allRows.length,
    lastRowId,
    exclLen: Array.isArray(excludedRows) ? excludedRows.length : 0,
    lastExclId,
    joinSess: lastSess,
    sessionEndId,
  });
  return { hasStore: true, joinSess: lastSess, sessionEndId, allRows };
}

function makeStubQueryCtx({ game, view, recvAt = Date.now(), tile = [0, 0], hostName = '', member = 'claude', world = '' }) {
  const safeView = cloneKnowledgeView(view) || { open: new Set(), seen: new Set(), stations: new Set(), recipes: new Set(), drops: [] };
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

function mapRowsToLazyEvents(localCtx, rows, {
  game = null, hostName = '', allowedObjects = null, translate = (x) => x,
  minScanId = 0, onHostRaw = null, onModReason = null,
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
    if (isRejectedPlan && r.id > minScanId) {
      const modReason = str(r.reason ?? r.d?.reason);
      if (modReason) onModReason?.(modReason, r.id);
    }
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
        if (cachedLine === null) {
          let rawLine = evLine(localCtx, r);
          if (r.t > 0) rawLine = rawLine.replace(/^(\[e:[^\]]+\])\s+\S+(?:\s+전|\s+\d+:\d+)?/, `$1 ${clockAbs(r.t)}`);
          cachedLine = translate(rawLine);
        }
        return cachedLine;
      },
    };
  });
}

// Freezes everything a strategy turn needs into plain immutable values so background execution never touches live ctx.
export function freezeStrategyInput({
  ctx, side = null, game, itemNames, root, world, member, memberName, names = DEFAULT_MEMBER_NAMES,
  report, reportId, recvAt = Date.now(), reasons = [], answeredIds = null, recentHostSpeech = null,
  turnHostRawTexts = null, turnModReasonTexts = null, latestHostText = '', latestHostAtSec = 0,
  sigGoalId = null, sigKind = null,
}) {
  const worldLasting = readLastingState(root, world).state;
  const hostName = ctx?.store?.meta?.()?.hostName || report?.state?.world?.host?.name || '';
  const currSnap = extractSnapshot(report, { worldLasting, member, names, hostName, answeredIds, recentHostSpeech });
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

  // Strictly verbatim host words and already-saved lasting entries only (NEVER Surface's `answer.say`, `strategy_note`, `blockedRecalls`, or `plan_result` `why`/`goal`).
  const hostSpeechPool = [
    ...(Array.isArray(turnHostRawTexts) ? turnHostRawTexts : []),
    lastingDir,
    ...(Array.isArray(worldLasting?.members?.[member]?.standing) ? worldLasting.members[member].standing.map((x) => str(x?.text)) : []),
    ...(Array.isArray(report?.state?.work?.host_orders) ? report.state.work.host_orders.map((o) => str(o?.text)) : []),
    ...(Array.isArray(report?.timeline) ? report.timeline.filter((ev) => ev?.kind === 'chat' && ev.host).map((ev) => str(ev.text)) : []),
  ].filter(Boolean);
  const prevSessForFreeze = (WORLD_RE.test(String(world || '')) && root && member)
    ? readJsonOr(path.join(root, world, member, SESSION_FILE), null)
    : null;
  const freezeAfterEventId = prevSessForFreeze?.last_event_id || 0;
  const persistedHostKeys = Array.isArray(prevSessForFreeze?.host_mentioned_keys) ? prevSessForFreeze.host_mentioned_keys : null;
  const modReasonTexts = [
    ...(Array.isArray(turnModReasonTexts) ? turnModReasonTexts : []),
    ...extractTimelineRejections(report, (x) => x).modReasons,
  ].filter(Boolean);

  let events = [];
  let allEventIds = new Set();
  let maxEventId = 0;
  let deferDiskEvents = false;
  let playSec = 0;
  let condStr = '';
  let joinSess = '';
  let sessionEndId = null;
  let maxHostEventAtSec = latestHostAtSec || 0;
  const hasDiskEvents = Boolean(ctx?.dir && fs.existsSync(path.join(String(ctx.dir), 'events.jsonl')))
    || Boolean(root && world && member && fs.existsSync(path.join(root, world, member, 'events.jsonl')) && !fallbackCtx);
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
          if (tSec > maxHostEventAtSec && rid > freezeAfterEventId) maxHostEventAtSec = tSec;
        },
        onModReason: (rsn, rid) => {
          if (rid > freezeAfterEventId) modReasonTexts.push(rsn);
        },
      });
    }
  }
  if (!maxHostEventAtSec && (Array.isArray(report?.timeline) && report.timeline.some((ev) => ev?.kind === 'chat' && ev.host))) {
    maxHostEventAtSec = Math.round((recvAt > 0 ? recvAt : Date.now()) / 1000);
  }

  const hostMentionedObjects = new Set([
    ...(persistedHostKeys || []),
    ...extractMentionedObjectKeys(hostSpeechPool, game),
  ]);

  return {
    world, member, memberName, names, hostName, report, side, reportId, recvAt, reasons: [...reasons],
    sigGoalId, sigKind,
    tile: rawTile, view, stock: frozenStock, baseChests: frozenBaseChests, fallbackCtx,
    playSec, condStr, joinSess, sessionEndId, maxEventId, deferDiskEvents,
    orderSig, lastingDir, lastingDirRev, lastingStanding,
    latestHostText, latestHostAtSec: maxHostEventAtSec, currSnap,
    game, allowedObjects, hostMentionedObjects,
    turnHostRawTexts: Array.isArray(turnHostRawTexts) ? [...turnHostRawTexts] : [],
    modReasonTexts,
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
  const dedupRej = (extraRejectedLines || []).filter((line) => line && !joinedBody.includes(line.replace(/^(?:시작 전 반려|일부 단계 반려):\s*/, '')));
  if (dedupRej.length) {
    folded.push('[시작 전 반려·축소된 계획]', ...dedupRej.map((l) => `- ${l}`));
  }
  if (Array.isArray(extraBlockedRecalls) && extraBlockedRecalls.length) {
    folded.push('[현장 판단에서 막힌 검색]', ...extraBlockedRecalls.map((l) => `- ${l}`));
  }
  if (!folded.length) return '지난 점검 뒤 기록된 새 사건: 별다른 사건 없음';
  return folded.join('\n');
}

function collectSeedKeys(frozen, prevBrief) {
  const seeds = new Set();
  const c = tileToCellKey(frozen.currSnap?.vitals?.tile);
  if (c) {
    seeds.add(c);
    const [cx, cy] = c.slice(5).split(',').map(Number);
    for (const dx of [-1, 0, 1]) for (const dy of [-1, 0, 1]) seeds.add(`cell:${cx + dx},${cy + dy}`);
  }
  for (const g of frozen.currSnap?.graves || []) {
    for (const rawAt of [g?.grave?.at, g?.fell_at, g?.missing_on_ground_near, g?.tile, g?.at]) {
      const gc = tileToCellKey(rawAt);
      if (gc) seeds.add(gc);
    }
  }
  const recentEv = frozen.events.slice(-15);
  for (const e of recentEv) for (const k of e.keys || []) seeds.add(k);

  const textPool = [
    prevBrief?.goal, ...(prevBrief?.roadmap || []),
    ...(frozen.currSnap?.hostOrders || []).map((o) => o?.text),
    JSON.stringify(frozen.currSnap?.canDo?.hunt || ''),
  ].filter(Boolean).join(' ');
  if (frozen.game && textPool) {
    for (const k of extractMentionedObjectKeys([textPool], frozen.game)) {
      if (frozen.allowedObjects.has(k)) seeds.add(k);
    }
  }
  for (const [en, ko] of Object.entries(BIOME_KO)) {
    const enWord = new RegExp(`(?<![A-Za-z])${en}(?![A-Za-z])`, 'i');
    if (enWord.test(textPool) || textPool.includes(ko.split('(')[0])) seeds.add(`area:${en}`);
  }
  for (const tm of textPool.matchAll(/(?:tile:|\()\s*(-?\d+)\s*,\s*(-?\d+)/g)) {
    const tc = tileToCellKey(`${tm[1]},${tm[2]}`);
    if (tc) seeds.add(tc);
  }
  for (const p of frozen.knownPeople || []) {
    if (p && textPool.includes(p)) seeds.add(`p:${p}`);
  }
  return seeds;
}

function formatMemoDetailLine(m, game, { currentGoalId = null, playSec = null, replacedSet = null } = {}) {
  const cond = m.gear_cond ? ` · 당시 ${m.gear_cond}` : '';
  const supState = replacedSet?.has(m.id) ? ' · 대체됨' : '';
  const wActive = m.watch ? (!replacedSet?.has(m.id) && isWatchActive(m, { currentGoalId, playSec })) : null;
  const watch = m.watch
    ? ` · 재확인-${wActive ? '활성' : '만료'}(${formatWatchTag(m.watch, (x) => keyLabel(x, game), { active: wActive, playSec })})`
    : '';
  const links = (m.links || []).map((x) => keyLabel(x, game)).join(', ');
  return `[메모 ${m.id} · ${m.at_text || m.at_utc || ''} · 상황:${m.situation || '경험'}${cond}${supState}${watch}] ${m.text}${links ? ` (연결: ${links})` : ''}`;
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

function redactUnseenCreatureHp(text, game, seenSet) {
  if (!text || !game?.nodes || !/\(체력\s*\d+\)/.test(text)) return text;
  return text.replace(/\b(o:\d+)\b([^\n:]*?)\(체력\s*\d+\)/g, (full, key, mid) => {
    const n = game.nodes[key];
    if (n?.type === 'Creature' && (!seenSet || !seenSet.has(key))) {
      return `${key}${mid}`;
    }
    return full;
  });
}

export function resolveLookupRound(lookupItems, {
  memos = [], history = [], events = [], linkEnv, game = null, itemNames = null, queryCtx = null, translate = (x) => x,
  currentGoalId = null, playSec = null,
}) {
  const blocks = [];
  const log = [];
  const evById = new Map(events.map((e) => [e.id, e]));
  const memoById = new Map(memos.map((m) => [m.id, m]));
  const histById = new Map(history.map((h) => [h.id, h]));
  const activeList = activeMemos(memos);
  const activeIds = new Set(activeList.map((m) => m.id));
  const replacedSet = new Set(memos.filter((m) => m?.id && !activeIds.has(m.id)).map((m) => m.id));

  const matchingMemosForKeys = (keys) => {
    if (!keys?.length) return [];
    const keySet = new Set(keys);
    return activeList.filter((m) => (m.links || []).some((lk) => keySet.has(lk)) || (m.watch?.keys || []).some((wk) => keySet.has(wk)));
  };

  for (const item of lookupItems) {
    if (isObj(item)) {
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
        const rq = runQueries(queryCtx, [qPrep], { maxQ: 1 });
        let body = redactUnseenCreatureHp(translate(rq.text), game, queryCtx?.view?.seen);
        let hits = rq.log?.[0]?.hits ?? 0;
        const err = rq.log?.[0]?.err || null;
        if (!err && isGameRuleIndexQuery(qPrep, body)) hits = Math.max(1, hits);
        if (qPrep.q === 'about' && (rawAboutTgt || prepAboutTgt)) {
          const linkKeys = normalizeLinkToken(normalizeAreaInQueryString(rawAboutTgt || prepAboutTgt), linkEnv);
          const relMemos = matchingMemosForKeys(linkKeys);
          if (relMemos.length) {
            body += `\n[연결된 심층 메모]\n${relMemos.map((m) => `  ${formatMemoDetailLine(m, game, { currentGoalId, playSec, replacedSet })}`).join('\n')}`;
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

    if (qTrim === 'memos' || qTrim === '*' || qTrim === '목차' || qTrim === '기억') {
      const body = renderMemoIndex(memos, game, Infinity, { currentGoalId, playSec });
      blocks.push(body);
      log.push({ q: raw, hits: activeList.length, err: null, chars: body.length });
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
      const body = hitMemos.length
        ? hitMemos.map((m) => formatMemoDetailLine(m, game, { currentGoalId, playSec, replacedSet })).join('\n')
        : `[조회 "${raw}"] 일치하는 메모 기록을 찾지 못함`;
      blocks.push(body);
      log.push({ q: raw, hits: hitMemos.length, err: null, ...(!hitMemos.length ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
      continue;
    }

    if (/^m:?\d+$/i.test(qTrim)) {
      const id = `m${qTrim.replace(/^m:?/i, '')}`;
      if (memoById.has(id)) {
        const m = memoById.get(id);
        const lines = [formatMemoDetailLine(m, game, { currentGoalId, playSec, replacedSet })];
        for (const lk of m.links || []) {
          if (lk.startsWith('e:')) {
            const eid = Number(lk.slice(2));
            if (evById.has(eid)) lines.push(`  ${evById.get(eid).line}`);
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
        const body = `[심층 생각 ${h.id} 원문 · ${h.at_text || h.at_utc}] 방향: ${h.goal || '(휴식)'} / 흐름: ${road} / 배경: ${h.why || '-'} / 마무리: ${h.done_when || '-'} / 유의점: ${(h.cautions || []).join('; ') || '-'}${h.free ? ` / 여유: ${h.free}` : ''}`;
        blocks.push(body);
        log.push({ q: raw, hits: 1, err: null, chars: body.length });
      } else {
        const body = `[조회 "${raw}"] 해당 번호의 심층 생각 이력이 없음`;
        blocks.push(body);
        log.push({ q: raw, hits: 0, err: null, blocked_why: 'zero_hits', chars: body.length });
      }
      continue;
    }

    if (/^e:\d+(?:~\d+)?$/i.test(qTrim)) {
      const keys = normalizeLinkToken(raw, linkEnv);
      const hitLines = keys.map((k) => evById.get(Number(k.slice(2)))?.line).filter(Boolean);
      const body = hitLines.length
        ? hitLines.map((l, idx) => `[사건 ${keys[idx]}] ${l}`).join('\n')
        : `[조회 "${raw}"] 해당 번호의 사건 기록을 찾지 못함`;
      blocks.push(body);
      log.push({ q: raw, hits: hitLines.length, err: null, ...(!hitLines.length ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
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
      const rq = runQueries(queryCtx, [qPrep], { maxQ: 1 });
      let body = redactUnseenCreatureHp(translate(rq.text), game, queryCtx?.view?.seen);
      let hits = rq.log?.[0]?.hits ?? 0;
      const err = rq.log?.[0]?.err || null;
      if (relMemos.length) {
        body += `\n[연결된 심층 메모]\n${relMemos.map((m) => `  ${formatMemoDetailLine(m, game, { currentGoalId, playSec, replacedSet })}`).join('\n')}`;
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
        if (evById.has(eid)) relEvs.push(evById.get(eid));
      }
      // All matching events without any `.slice(-8)` cutoff.
      const matchedEvs = events.filter((e) => !linkedEvIds.has(e.id) && ((e.keys || []).includes(k) || (e.namedKeys || []).includes(k)));
      const lines = [`[조회 ${keyLabel(k, game)} (${k})]`];
      for (const m of kMemos) lines.push(`  ${formatMemoDetailLine(m, game, { currentGoalId, playSec, replacedSet })}`);
      for (const e of [...relEvs, ...matchedEvs]) lines.push(`  ${e.line}`);
      const hits = kMemos.length + relEvs.length + matchedEvs.length;
      if (lines.length === 1) lines.push('  연결된 메모나 사건 없음');
      const body = lines.join('\n');
      blocks.push(body);
      log.push({ q: raw, hits, err: null, ...(!hits ? { blocked_why: 'zero_hits' } : {}), chars: body.length });
    }
  }

  return { text: blocks.join('\n\n'), log };
}

export function createStrategy({
  root, logsDir = null, home, cfg = {}, table = null, names = DEFAULT_MEMBER_NAMES, game = null, itemNames = createItemNames(game),
  llmCall,   // async ({ tag, way, model, effort, system, turn, session, timeoutMs, signal }) -> llm result
  wayReady = null,
  now = () => Date.now(),
}) {
  const busy = new Set();               // `${world}/${member}` currently running Opus
  const inFlight = new Map();           // `${world}/${member}` -> { lastEventId, hasDown }
  const pending = new Map();            // `${world}/${member}` -> { reasons: Set, latestInput, signalGoalId, signalKind }
  const pendingObs = new Map();         // `${world}/${member}` -> { nextSeq, hostSpeech, hostRawTexts, rejectedPlans, modReasonTexts, blockedRecalls }
  const activeTakenSeq = new Map();     // `${world}/${member}` -> takenMaxSeq while executeRefresh is running
  const forceFreshNext = new Set();     // `${world}/${member}` forced to rebuild recovery session after stale CLI discard
  const latestOrderSigs = new Map();    // `${world}/${member}` -> latest orderSig seen by /v1/plan
  const latestJoinState = new Map();    // `${world}/${member}` -> { joinSess, sessionEndId } seen by /v1/plan
  const backoffUntil = new Map();       // `${world}/${member}` -> timestamp ms
  const failStreaks = new Map();        // `${world}/${member}` -> count
  const stalledStreaks = new Map();     // `${world}/${member}` -> consecutive goal_stalled count
  // Dedicated isolated FileStore memory opener so background Deep-Thought queries never race with foreground /v1/plan MemIndex or SQLite state.
  const strategyOpenMemory = createMemoryOpener(viewForCall);

  const uCfg = () => (isObj(cfg?.upperStrategy) ? cfg.upperStrategy : {});
  const isOn = (member) => {
    if (logsDir && fs.existsSync(path.join(logsDir, MARK_OFF))) return false;
    const markOn = !!(logsDir && fs.existsSync(path.join(logsDir, MARK_ON)));
    const u = cfg?.upperStrategy;
    if (!markOn && (u === false || u?.on === false)) return false;
    const enabled = markOn || u === true || u?.on === true;
    if (!enabled) return false;
    const members = Array.isArray(u?.members) ? u.members : DEFAULT_STRATEGY_MEMBERS;
    return members.includes(member);
  };

  const modelEntryFor = (member) => {
    const u = uCfg();
    const mOvr = isObj(u.byMember?.[member]) ? u.byMember[member] : {};
    const charWay = table?.characters?.[member]?.way;
    const pickExplicit = (...vals) => {
      for (const v of vals) {
        if (v !== undefined && v !== null) return typeof v === 'string' ? v.trim() : v;
      }
      return undefined;
    };
    const explicitWay = pickExplicit(mOvr.way, u.way);
    const way = explicitWay !== undefined ? explicitWay : (str(charWay) || 'claude-cli');
    const openAi = isOpenAiWay(way);
    const gemini = isGeminiWay(way);
    const sharedWay = str(u.way);
    const sharedModel = pickExplicit(u.model);
    const modelMatchesWay = typeof sharedModel === 'string' && sharedModel
      ? (sharedWay
        ? sharedWay === way
        : (gemini ? /^gemini-/i.test(sharedModel) : openAi ? !/^(?:claude|gemini)-/i.test(sharedModel) : /^claude-/i.test(sharedModel)))
      : (sharedModel !== undefined);
    const providerModel = gemini ? u.geminiModel : (openAi ? u.codexModel : u.claudeModel);
    const defaultModel = gemini ? 'gemini-4-neon' : (openAi ? 'gpt-6.2-sol' : 'claude-opus-5-6');
    const explicitModel = pickExplicit(mOvr.model, providerModel, modelMatchesWay ? u.model : undefined);
    const model = explicitModel !== undefined ? explicitModel : defaultModel;
    const providerEffort = gemini ? u.geminiEffort : (openAi ? u.codexEffort : u.claudeEffort);
    const explicitEffort = pickExplicit(mOvr.effort, providerEffort, u.effort);
    const effort = explicitEffort !== undefined ? explicitEffort : 'medium';
    return { way, model, effort };
  };

  const isEntryReady = (member) => {
    if (typeof wayReady !== 'function') return true;
    const entry = modelEntryFor(member);
    return Boolean(wayReady(entry.way)?.ready) && !entryProblem(entry);
  };

  const memberDir = (world, member) => path.join(root, world, member);
  const sessionPath = (world, member) => path.join(memberDir(world, member), SESSION_FILE);
  const historyPath = (world, member) => path.join(memberDir(world, member), HISTORY_FILE);
  const memosPath = (world, member) => path.join(memberDir(world, member), MEMOS_FILE);
  const pendingPath = (world, member) => path.join(memberDir(world, member), PENDING_FILE);

  function readCommittedRows(file, session) {
    const rows = readJsonl(file);
    if (!session || !Number.isInteger(session.rev)) return rows;
    return rows.filter((r) => !Number.isInteger(r?.rev) || r.rev <= session.rev);
  }

  function loadPendingObs(world, member) {
    const pk = `${world}/${member}`;
    if (pendingObs.has(pk)) return pendingObs.get(pk);
    const disk = readJsonOr(pendingPath(world, member), null);
    let nextSeq = Number.isInteger(disk?.nextSeq) && disk.nextSeq > 0 ? disk.nextSeq : 0;
    const normList = (arr) => {
      if (!Array.isArray(arr)) return [];
      const out = [];
      for (const it of arr) {
        if (typeof it === 'string') {
          const t = str(it);
          if (t) out.push({ seq: ++nextSeq, text: t, count: 1 });
        } else if (isObj(it) && str(it.text)) {
          const seq = Number.isInteger(it.seq) && it.seq > 0 ? it.seq : ++nextSeq;
          if (seq > nextSeq) nextSeq = seq;
          out.push({ seq, text: str(it.text), count: Math.max(1, Number(it.count) || 1) });
        }
      }
      return out;
    };
    const hostSpeech = normList(disk?.hostSpeech);
    const hostRawTexts = normList(disk?.hostRawTexts);
    const rejectedPlans = normList(disk?.rejectedPlans);
    const modReasonTexts = normList(disk?.modReasonTexts);
    const blockedRecalls = normList(disk?.blockedRecalls);
    const obs = {
      nextSeq,
      hostSpeech,
      hostRawTexts,
      rejectedPlans,
      modReasonTexts,
      blockedRecalls,
    };
    pendingObs.set(pk, obs);
    return obs;
  }

  function savePendingObs(world, member) {
    const pk = `${world}/${member}`;
    const obs = pendingObs.get(pk);
    const f = pendingPath(world, member);
    const hasAny = obs && (
      obs.hostSpeech.length || obs.hostRawTexts.length || obs.rejectedPlans.length
      || obs.modReasonTexts.length || obs.blockedRecalls.length
    );
    if (!hasAny) {
      try { if (fs.existsSync(f)) fs.rmSync(f, { force: true }); } catch { /* ignore */ }
      return;
    }
    try { atomicWrite(f, `${JSON.stringify(obs, null, 1)}\n`); } catch { /* ignore non-fatal pending write error */ }
  }

  function appendPendingObs(world, member, {
    hostSpeech = [], hostRawTexts = [], rejectedPlans = [], modReasonTexts = [], blockedRecalls = [],
  } = {}) {
    const pk = `${world}/${member}`;
    const obs = loadPendingObs(world, member);
    const minFoldSeq = activeTakenSeq.get(pk) || 0;
    let dirty = false;
    const pushSeq = (arr, items, cap = 120) => {
      for (const raw of items) {
        const s = str(raw);
        if (!s) continue;
        // Only fold into an unconsumed post-snapshot entry (`seq > minFoldSeq`), moving it to the tail so `shift()`
        // always evicts the oldest entry. If an in-flight refresh already snapshotted an older occurrence, push a new entry.
        const idx = arr.findIndex((e) => e.text === s && e.seq > minFoldSeq);
        if (idx >= 0) {
          const [existing] = arr.splice(idx, 1);
          existing.count = (existing.count || 1) + 1;
          existing.seq = ++obs.nextSeq;
          arr.push(existing);
          dirty = true;
          continue;
        }
        arr.push({ seq: ++obs.nextSeq, text: s, count: 1 });
        if (arr.length > cap) arr.shift();
        dirty = true;
      }
    };
    pushSeq(obs.hostSpeech, hostSpeech, 120);
    pushSeq(obs.hostRawTexts, hostRawTexts, 120);
    pushSeq(obs.rejectedPlans, rejectedPlans, 120);
    pushSeq(obs.modReasonTexts, modReasonTexts, 120);
    pushSeq(obs.blockedRecalls, blockedRecalls, 120);
    if (dirty) savePendingObs(world, member);
  }

  function consumePendingObs(world, member, takenMaxSeq) {
    if (!Number.isInteger(takenMaxSeq) || takenMaxSeq <= 0) return;
    const obs = loadPendingObs(world, member);
    const keepAfter = (arr) => arr.filter((e) => e.seq > takenMaxSeq);
    obs.hostSpeech = keepAfter(obs.hostSpeech);
    obs.hostRawTexts = keepAfter(obs.hostRawTexts);
    obs.rejectedPlans = keepAfter(obs.rejectedPlans);
    obs.modReasonTexts = keepAfter(obs.modReasonTexts);
    obs.blockedRecalls = keepAfter(obs.blockedRecalls);
    savePendingObs(world, member);
  }

  const writeLog = (entry) => {
    if (!logsDir) return;
    try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify({ t: new Date(now()).toISOString(), ...entry }) + '\n'); }
    catch { /* log errors never stop bridge operation */ }
  };

  function openIsolatedQueryCtx(frozen) {
    if (frozen.fallbackCtx) return frozen.fallbackCtx;
    const evFile = root && frozen.world && frozen.member ? path.join(root, frozen.world, frozen.member, 'events.jsonl') : '';
    if (evFile && fs.existsSync(evFile)) {
      try {
        const c = strategyOpenMemory({
          root, world: frozen.world, member: frozen.member, game,
          tile: frozen.tile, report: frozen.report, side: frozen.side,
          recvAt: frozen.recvAt, joinEnd: true, includeReportView: true, reportId: frozen.reportId,
        });
        if (c && typeof c.then !== 'function') {
          c.memTime = true;
          c.baseChestRecallMode = 'full';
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
  function hasDiskJoinChanged(world, member, expectedJoinSess, expectedSessionEndId) {
    if (!expectedJoinSess && !Number.isInteger(expectedSessionEndId)) return false;
    const evFile = root && world && member ? path.join(root, world, member, 'events.jsonl') : '';
    if (!evFile || !fs.existsSync(evFile)) return false;
    try {
      const st = fs.statSync(evFile);
      if (st.size <= 0) return false;
      const readLen = Math.min(st.size, 16384);
      const buf = Buffer.alloc(readLen);
      const fd = fs.openSync(evFile, 'r');
      try { fs.readSync(fd, buf, 0, readLen, st.size - readLen); }
      finally { fs.closeSync(fd); }
      const lines = buf.toString('utf8').split('\n').map((l) => l.trim()).filter(Boolean);
      const slice = readLen < st.size ? lines.slice(1) : lines;
      let latestSess = '';
      let maxEndId = Number.isInteger(expectedSessionEndId) ? expectedSessionEndId : 0;
      for (const line of slice) {
        try {
          const obj = JSON.parse(line.replace(/^\uFEFF/, ''));
          if (obj?.sess) latestSess = String(obj.sess);
          if (obj?.kind === 'session_end' && Number.isInteger(obj.id) && obj.id > maxEndId) maxEndId = obj.id;
        } catch { /* ignore partial line */ }
      }
      if (expectedJoinSess && latestSess && latestSess !== expectedJoinSess) return true;
      if (Number.isInteger(expectedSessionEndId) && maxEndId > expectedSessionEndId) return true;
    } catch { /* ignore transient read error */ }
    return false;
  }

  // Executes one complete strategy refresh (with deterministic session recovery when needed and unlimited lookup rounds when allowLookup=true).
  async function executeRefresh(frozen, { sync = false, allowLookup = !sync, timeoutSec = null, signal = null } = {}) {
    if (!isEntryReady(frozen.member)) return { ok: false, error: 'not_ready', ms: 0 };
    const pk = `${frozen.world}/${frozen.member}`;
    const t0 = now();
    const callTimeoutSec = Number(timeoutSec) > 0
      ? Number(timeoutSec)
      : (Number(uCfg().callTimeoutSec) > 0 ? Number(uCfg().callTimeoutSec) : DEFAULT_CALL_TIMEOUT_SEC);
    const { way, model, effort } = modelEntryFor(frozen.member);
    const dir = memberDir(frozen.world, frozen.member);
    const prevSession = readJsonOr(sessionPath(frozen.world, frozen.member), null);
    const rawMemosOnDisk = readJsonl(memosPath(frozen.world, frozen.member));
    const memos = (!prevSession || !Number.isInteger(prevSession.rev))
      ? rawMemosOnDisk
      : rawMemosOnDisk.filter((r) => !Number.isInteger(r?.rev) || r.rev <= prevSession.rev);
    const hadUncommittedMemos = memos.length !== rawMemosOnDisk.length;
    const rawHistoryOnDisk = readJsonl(historyPath(frozen.world, frozen.member));
    const history = (!prevSession || !Number.isInteger(prevSession.rev))
      ? rawHistoryOnDisk
      : rawHistoryOnDisk.filter((r) => !Number.isInteger(r?.rev) || r.rev <= prevSession.rev);
    const hadUncommittedHistory = history.length !== rawHistoryOnDisk.length;
    const afterEventId = prevSession?.last_event_id || 0;
    const hasPersistedHostKeys = Array.isArray(prevSession?.host_mentioned_keys);

    // Re-read live lasting.json and buffered inter-check observations at execution start so queued jobs never operate on stale roles/direction.
    const liveLasting = readLastingState(root, frozen.world).state;
    const expectedDirRev = Number.isInteger(liveLasting?.direction_rev) ? liveLasting.direction_rev : 0;
    const expectedDirText = isObj(liveLasting?.direction) ? str(liveLasting.direction.text) : '';
    const obsNow = loadPendingObs(frozen.world, frozen.member);
    const takenMaxSeq = obsNow.nextSeq;
    activeTakenSeq.set(pk, takenMaxSeq);
    const fmtEntry = (e, withCount = false) => (withCount && e.count > 1 ? `${e.text} (${e.count}회)` : e.text);
    const takenObs = {
      hostSpeech: obsNow.hostSpeech.map((e) => fmtEntry(e, false)),
      hostRawTexts: obsNow.hostRawTexts.map((e) => e.text),
      rejectedPlans: obsNow.rejectedPlans.map((e) => fmtEntry(e, true)),
      modReasonTexts: obsNow.modReasonTexts.map((e) => e.text),
      blockedRecalls: obsNow.blockedRecalls.map((e) => fmtEntry(e, true)),
    };
    const mergedHostSpeech = [...new Set([...takenObs.hostSpeech, ...(frozen.currSnap?.recentHostSpeech || [])])];
    const execSnap = frozen.report
      ? extractSnapshot(frozen.report, {
        worldLasting: liveLasting, member: frozen.member, names: frozen.names || names,
        hostName: frozen.hostName, answeredIds: frozen.answeredIds, recentHostSpeech: mergedHostSpeech,
      })
      : {
        ...frozen.currSnap,
        ...(mergedHostSpeech.length ? { recentHostSpeech: mergedHostSpeech } : {}),
      };

    const queryCtx = openIsolatedQueryCtx(frozen);
    let execEvents = frozen.events;
    let execAllEventIds = frozen.allEventIds;
    let execHostAtSec = frozen.latestHostAtSec || 0;
    const extraDiskHostRaw = [];
    const extraDiskModReasons = [];
    if (queryCtx?.store && queryCtx.dir && fs.existsSync(path.join(queryCtx.dir, 'events.jsonl'))) {
      const diskJb = extractJoinBoundary(queryCtx.store);
      if (diskJb.hasStore) {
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
            if (tSec > execHostAtSec && rid > afterEventId) execHostAtSec = tSec;
          },
          onModReason: (rsn, rid) => {
            if (rid > afterEventId) extraDiskModReasons.push(rsn);
          },
        });
      }
    }

    const strictHostPool = [
      ...takenObs.hostRawTexts,
      ...(frozen.turnHostRawTexts || []),
      ...extraDiskHostRaw,
      execSnap?.lasting?.direction,
      ...(execSnap?.lasting?.standing || []),
    ].filter(Boolean);
    const execHostMentioned = new Set([
      ...(Array.isArray(prevSession?.host_mentioned_keys) ? prevSession.host_mentioned_keys : []),
      ...(frozen.hostMentionedObjects || []),
      ...extractMentionedObjectKeys(strictHostPool, game),
    ]);

    inFlight.set(pk, {
      lastEventId: execEvents.length ? execEvents.at(-1).id : (prevSession?.last_event_id || 0),
      hasDown: frozen.reasons.includes('down'),
    });

    try {
      const system = strategyBriefFor(frozen.memberName);
      const sysHash = crypto.createHash('sha256').update(system).digest('hex').slice(0, 8);
      const sysHashChanged = Boolean(prevSession?.sys_hash && prevSession.sys_hash !== sysHash)
        || Boolean(prevSession && !prevSession.sys_hash && isCliWay(way));
      const staleForced = forceFreshNext.has(pk) || Boolean(prevSession?.force_fresh_next);
      const compactLimit = Number(uCfg().compactTokens) > 0 ? Number(uCfg().compactTokens) : 180000;
      const ttlLimitMs = (way === 'openai-api' || way === 'gemini-api') ? THIRTY_MIN_MS : ONE_HOUR_MS;
      const cacheExpired = prevSession?.last_call_ms && (t0 - prevSession.last_call_ms > ttlLimitMs);
      const overTokens = (prevSession?.last_context_tokens || 0) >= compactLimit;
      const wayChanged = (prevSession?.way && prevSession.way !== way) || (prevSession?.model && prevSession.model !== model);
      const missingHistory = (isCliWay(way) && !prevSession?.cli_session_id)
        || (isApiWay(way) && (!Array.isArray(prevSession?.turns) || !prevSession.turns.length));
      const needFreshSession = !prevSession || staleForced || sysHashChanged || overTokens || (cacheExpired && (prevSession.turn_count || 0) >= 1) || wayChanged || missingHistory;
      const compacted = !!(prevSession && (staleForced || sysHashChanged || overTokens || (cacheExpired && (prevSession.turn_count || 0) >= 1) || wayChanged));
      const timeText = clockAbs(Math.floor(frozen.recvAt / 1000), true);
      const playMin = Math.round((frozen.playSec || 0) / 60);
      const headLine = `[시각·계기] ${timeText} (누적 플레이 ${playMin}분) · 계기: ${frozen.reasons.join(', ') || '점검'}${compacted ? ' · 새 세션 복원' : ''}`;
      const digestText = formatEventDigest(execEvents, afterEventId, {
        initialTail: afterEventId > 0 ? 0 : 40,
        maxEvents: 60,
        extraRejectedLines: takenObs.rejectedPlans,
        extraBlockedRecalls: takenObs.blockedRecalls,
      });
      const stateText = frozen.translate(formatStateDelta(execSnap, needFreshSession ? null : prevSession?.base_snapshot));

      const seedKeys = collectSeedKeys({ ...frozen, currSnap: execSnap, events: execEvents }, prevSession?.latest_brief);
      const activeList = activeMemos(memos);
      const relatedWatchesText = renderRelatedWatches(activeList, seedKeys, {
        currentGoalId: prevSession?.latest_brief?.id || null,
        playSec: frozen.playSec,
        keyLabelFn: (k) => keyLabel(k, game),
      });
      const lastSavedNotice = Array.isArray(prevSession?.last_saved_memos) && prevSession.last_saved_memos.length
        ? `[직전 점검에서 저장된 내 메모 ID] ${prevSession.last_saved_memos.map((s) => `${s.id}(${s.situation || '경험'}${s.watch ? '·재확인' : ''})`).join(', ')}`
        : '';

      const recoveryPrefix = (needFreshSession && prevSession)
        ? buildRecoveryPrefix({
          history, memos,
          prevTurns: prevSession.turns || [],
          completedExchanges: prevSession.completed_exchanges || null,
          currLasting: execSnap?.lasting || null,
          game,
        })
        : '';

      const turnParts = [
        headLine,
        ...(recoveryPrefix ? [recoveryPrefix] : []),
        ...(lastSavedNotice ? [lastSavedNotice] : []),
        `[지난 점검 이후 경과]\n${digestText}`,
        `[상태]\n${stateText}`,
        ...(relatedWatchesText ? [`[걸려 있는 재확인 조건]\n${relatedWatchesText}`] : []),
      ];
      const userTurn1 = turnParts.join('\n\n');
      const workDir = path.join(home, 'strategy-work', `${frozen.world}-${frozen.member}`);
      const tag = `strategy:${frozen.world}:${frozen.member}`;

      const callOnce = async (turnText, resumeId, priorMessages, secLimit = callTimeoutSec) => llmCall({
        tag, way, model, effort, system, turn: turnText,
        ...(signal ? { signal } : {}),
        session: {
          dir: workDir,
          persist: true,
          resumeId: isCliWay(way) ? (resumeId || '') : '',
          cacheTtl: '1h',
          messages: isApiWay(way) ? priorMessages : null,
        },
        timeoutMs: Math.max(5000, Math.round(secLimit * 1000)),
      });

      let resumeId = needFreshSession ? '' : (prevSession?.cli_session_id || '');
      let priorTurns = needFreshSession ? [] : [...(prevSession?.turns || [])];
      let sentTurn1 = userTurn1;
      let cliDirty = false;
      const persistForceFresh = () => {
        if (!prevSession) return true;
        if (prevSession.force_fresh_next === true) return true;
        try {
          const okWrite = atomicWrite(sessionPath(frozen.world, frozen.member), `${JSON.stringify({ ...prevSession, force_fresh_next: true }, null, 1)}\n`);
          if (okWrite) prevSession.force_fresh_next = true;
          return okWrite;
        } catch {
          return false;
        }
      };
      // Only abort/discard in-flight work if strategy was turned off, request aborted, or character left/rejoined world.
      // Host chat during a long lookup does NOT discard the search; new chat events remain after `last_event_id` for the next check.
      const isRefreshStale = ({ checkDisk = false } = {}) => {
        if (!isOn(frozen.member) || Boolean(signal?.aborted)) return true;
        const curJoin = latestJoinState.get(pk);
        if (curJoin) {
          if (frozen.joinSess && curJoin.joinSess && curJoin.joinSess !== frozen.joinSess) return true;
          if (Number.isInteger(frozen.sessionEndId) && Number.isInteger(curJoin.sessionEndId) && curJoin.sessionEndId !== frozen.sessionEndId) return true;
        }
        if (checkDisk && !frozen.fallbackCtx && hasDiskJoinChanged(frozen.world, frozen.member, frozen.joinSess, frozen.sessionEndId)) {
          return true;
        }
        return false;
      };
      const shouldAbortMidRefresh = () => isRefreshStale();
      const markTouchedCliForRecovery = () => {
        if (isCliWay(way) && (resumeId || prevSession?.cli_session_id)) {
          forceFreshNext.add(pk);
          cliDirty = true;
          if (prevSession?.cli_session_id) persistForceFresh();
        }
      };
      const discardAsStale = (compactedFlag, lookupFlag, usageVal, costVal = null, lookupRoundsLog = []) => {
        if (isCliWay(way) && prevSession?.cli_session_id) {
          forceFreshNext.add(pk);
          persistForceFresh();
        }
        const elapsedMs = now() - t0;
        writeLog({
          world: frozen.world, member: frozen.member, rev: (prevSession?.rev || 0) + 1, sync, reasons: frozen.reasons,
          ok: true, ms: elapsedMs, way, model, compacted: compactedFlag, lookup_used: lookupFlag,
          ...(lookupRoundsLog.length ? { lookup_rounds: lookupRoundsLog } : {}),
          stale_dropped: true,
          context_tokens: prevSession?.last_context_tokens || 0, usage: usageVal || null, delta_cost_usd: costVal,
          recalled_memos: [], saved_memos: [],
          brief_id: prevSession?.latest_brief?.id || null, brief_goal: prevSession?.latest_brief?.goal || '',
        });
        return {
          ok: true, rev: (prevSession?.rev || 0) + 1, ms: elapsedMs, compacted: compactedFlag,
          lookupUsed: lookupFlag, lookupRounds: lookupRoundsLog, stale: true, latestBrief: prevSession?.latest_brief || null,
          savedMemos: [], recalledMemos: [], usage: usageVal || null, deltaCostUsd: costVal,
        };
      };

      if (isRefreshStale({ checkDisk: true })) {
        return discardAsStale(compacted, false, null);
      }

      // Mark `force_fresh_next: true` on disk BEFORE mutating an existing persisted CLI session so a mid-call crash or write
      // failure cannot leave a diverged CLI conversation paired with the old snapshot; cleared atomically when nextSession saves.
      let resumedExistingCli = false;
      if (resumeId && isCliWay(way) && prevSession?.cli_session_id === resumeId) {
        if (persistForceFresh()) {
          resumedExistingCli = true;
        } else {
          forceFreshNext.add(pk);
          const recPrefix = buildRecoveryPrefix({
            history, memos, prevTurns: prevSession?.turns || [], completedExchanges: prevSession?.completed_exchanges || null,
            currLasting: execSnap?.lasting || null, game,
          });
          const freshState = frozen.translate(formatStateDelta(execSnap, null));
          resumeId = '';
          priorTurns = [];
          sentTurn1 = [headLine + ' · 새 세션 복원', recPrefix, lastSavedNotice, `[지난 점검 이후 경과]\n${digestText}`, `[상태]\n${freshState}`, ...(relatedWatchesText ? [`[걸려 있는 재확인 조건]\n${relatedWatchesText}`] : [])].filter(Boolean).join('\n\n');
        }
      }

      let r1 = await callOnce(sentTurn1, resumeId, priorTurns, callTimeoutSec);

      // If --resume failed on a stale/missing CLI session file, recover once with a fresh deterministic recovery turn.
      let recoveredFromResumeErr = false;
      if (!r1.ok && resumeId && !['login', 'limit', 'aborted', 'timeout'].includes(r1.error) && !shouldAbortMidRefresh()) {
        const recPrefix = buildRecoveryPrefix({
          history, memos, prevTurns: prevSession?.turns || [], completedExchanges: prevSession?.completed_exchanges || null,
          currLasting: execSnap?.lasting || null, game,
        });
        const freshState = frozen.translate(formatStateDelta(execSnap, null));
        const fallbackTurn = [headLine + ' · 세션 복구', recPrefix, lastSavedNotice, `[지난 점검 이후 경과]\n${digestText}`, `[상태]\n${freshState}`, ...(relatedWatchesText ? [`[걸려 있는 재확인 조건]\n${relatedWatchesText}`] : [])].filter(Boolean).join('\n\n');
        resumeId = '';
        priorTurns = [];
        sentTurn1 = fallbackTurn;
        r1 = await callOnce(fallbackTurn, '', [], callTimeoutSec);
        recoveredFromResumeErr = true;
      }

      if (!r1.ok) {
        if (resumedExistingCli || !needFreshSession || recoveredFromResumeErr) markTouchedCliForRecovery();
        if (isRefreshStale()) return discardAsStale(compacted || recoveredFromResumeErr, false, r1.usage || null);
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        const waitMs = ['login', 'limit'].includes(r1.error) ? 10 * 60_000 : schedule[Math.min(schedule.length - 1, streak - 1)];
        backoffUntil.set(pk, now() + waitMs);
        writeLog({ world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false, error: r1.error, detail: r1.detail, ...(r1.detail_raw ? { detail_raw: r1.detail_raw } : {}), ms: now() - t0, usage: r1.usage || null });
        return { ok: false, error: r1.error, ms: now() - t0 };
      }

      let parsed1 = parseStrategyJson(r1.text);
      if (!parsed1) {
        markTouchedCliForRecovery();
        if (isRefreshStale()) return discardAsStale(compacted || recoveredFromResumeErr, false, r1.usage || null);
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        backoffUntil.set(pk, now() + schedule[Math.min(schedule.length - 1, streak - 1)]);
        writeLog({ world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false, error: 'parse', ms: now() - t0, usage: r1.usage || null });
        return { ok: false, error: 'parse', ms: now() - t0 };
      }

      const addUsage = (acc, u) => {
        if (!u) return acc;
        if (!acc) return { ...u };
        const sumNullable = (a, b) => (typeof a === 'number' || typeof b === 'number' ? (Number(a) || 0) + (Number(b) || 0) : null);
        return {
          input: (acc.input || 0) + (u.input || 0),
          cached: (acc.cached || 0) + (u.cached || 0),
          cache_write: sumNullable(acc.cache_write, u.cache_write),
          output: (acc.output || 0) + (u.output || 0),
          reasoning: sumNullable(acc.reasoning, u.reasoning),
        };
      };

      const assistantTurn = (r) => ({
        role: 'assistant',
        content: r.text.trim(),
        ...(Array.isArray(r.raw_parts) && r.raw_parts.length ? { parts: r.raw_parts } : {}),
      });
      let cliSessionId = r1.session_id || resumeId || null;
      let newTurns = [...priorTurns, { role: 'user', content: sentTurn1 }, assistantTurn(r1)];
      let curParsed = parsed1;
      let draftMemos = parsed1.hasExplicitMemos ? [...parsed1.memos] : [];
      let draftDirection = parsed1.hasExplicitDirection ? { has: true, val: parsed1.direction } : { has: false, val: '' };
      let draftStanding = parsed1.hasExplicitStanding ? { has: true, val: parsed1.standing } : { has: false, val: [] };
      const absorbDraftFields = (p) => {
        if (p.hasExplicitMemos) draftMemos = [...p.memos];
        if (p.hasExplicitDirection) draftDirection = { has: true, val: p.direction };
        if (p.hasExplicitStanding) draftStanding = { has: true, val: p.standing };
      };
      let totalUsage = r1.usage ? { ...r1.usage } : null;
      let lastContextTokens = r1.usage
        ? ((r1.usage.input || 0) + (r1.usage.output || 0))
        : (needFreshSession || recoveredFromResumeErr ? 0 : (prevSession?.last_context_tokens || 0));
      let lastCliCost = typeof r1.usage?.cost_usd === 'number' ? r1.usage.cost_usd : null;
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
      const seenLookupSigs = new Set();
      let consecutiveDupNotice = 0;
      let contextCapNoticeSent = false;
      let lastLookupFailErr = null;
      let lastLookupFailDetail = '';
      let roundNum = 0;

      // Unlimited lookup rounds: continues until Deep-Thought returns its final strategy JSON without `lookup`
      // (wrapping up cleanly if mid-lookup context reaches `compactLimit` or if identical seen queries loop).
      while (allowLookup && curParsed.lookup.length > 0) {
        roundNum++;
        if (shouldAbortMidRefresh()) {
          abortedMidLookup = true;
          if (isCliWay(way) && cliSessionId) cliDirty = true;
          break;
        }
        const lookupSig = JSON.stringify(curParsed.lookup);
        let lookupTurn;
        if (lastContextTokens >= compactLimit) {
          if (contextCapNoticeSent) {
            break;
          }
          contextCapNoticeSent = true;
          lookupTurn = `[조회 안내]\n이번 세션 문맥 한도(${compactLimit} 토큰)에 도달해 추가 조회를 생략합니다. 지금까지 확인한 조회 결과와 상태를 바탕으로 lookup 없이 이번 차례의 최종 전략 JSON을 정리한다.`;
        } else if (seenLookupSigs.has(lookupSig)) {
          if (consecutiveDupNotice >= 1) {
            break;
          }
          consecutiveDupNotice++;
          lookupTurn = '[조회 안내]\n이미 조회한 동일한 질의가 반복되어 추가 조회를 생략합니다. 다른 질의가 필요하면 새 lookup을, 정리가 끝났으면 lookup 없이 최종 전략 JSON을 답한다.';
        } else {
          seenLookupSigs.add(lookupSig);
          consecutiveDupNotice = 0;
          const tLookup0 = now();
          const lookupRes = resolveLookupRound(curParsed.lookup, {
            memos, history, events: execEvents, linkEnv, game, itemNames, queryCtx, translate: frozen.translate,
            currentGoalId: prevSession?.latest_brief?.id || null, playSec: frozen.playSec,
          });
          lookupUsed = true;
          lookupRoundsLog.push({ round: roundNum, ms: now() - tLookup0, queries: lookupRes.log });
          lookupTurn = `[조회 결과]\n${lookupRes.text}\n\n이어서 더 찾아볼 것이 있으면 "lookup"을, 정리가 끝났으면 이번 차례의 최종 전략 JSON을 답한다.`;
        }

        const rNext = await callOnce(lookupTurn, cliSessionId, newTurns, callTimeoutSec);
        totalUsage = addUsage(totalUsage, rNext.usage);
        if (typeof rNext.usage?.cost_usd === 'number') lastCliCost = rNext.usage.cost_usd;

        const parsedNext = rNext.ok ? parseStrategyJson(rNext.text) : null;
        if (!rNext.ok || !parsedNext) {
          lastLookupFailErr = !rNext.ok ? (rNext.error || 'cli') : 'parse';
          lastLookupFailDetail = rNext.detail || '';
          // If a mid-lookup call failed after at least 1 successful lookup, attempt one wrap-up request (preserving the latest
          // lookup results in `effectiveWrapTurn` when `rNext` did not commit them, capped if oversized) so prior research is not lost.
          if (lookupUsed && !shouldAbortMidRefresh() && !['login', 'limit', 'aborted'].includes(rNext.error)) {
            const wrapNotice = '추가 조회 호출이 중단되었습니다. 지금까지 확인한 조회 결과와 상태를 바탕으로 lookup 없이 이번 차례의 최종 전략 JSON을 정리한다.';
            const needInlineLookup = lookupTurn.startsWith('[조회 결과]') && (isApiWay(way) || !rNext.ok);
            const inlineLookup = (!rNext.ok && lookupTurn.length > 24_000)
              ? `${lookupTurn.slice(0, 24_000)}\n…(문맥 한도로 뒷부분 생략)`
              : lookupTurn;
            const effectiveWrapTurn = needInlineLookup ? `${inlineLookup}\n\n[마무리 안내]\n${wrapNotice}` : wrapNotice;
            if (isCliWay(way)) cliDirty = true;
            const rWrap = await callOnce(effectiveWrapTurn, cliSessionId, newTurns, callTimeoutSec);
            totalUsage = addUsage(totalUsage, rWrap.usage);
            if (typeof rWrap.usage?.cost_usd === 'number') lastCliCost = rWrap.usage.cost_usd;
            const parsedWrap = rWrap.ok ? parseStrategyJson(rWrap.text) : null;
            if (parsedWrap && parsedWrap.lookup.length === 0 && !parsedWrap.lookupOnly && !parsedWrap.invalidFinal) {
              cliSessionId = rWrap.session_id || cliSessionId;
              newTurns.push({ role: 'user', content: effectiveWrapTurn }, assistantTurn(rWrap));
              absorbDraftFields(parsedWrap);
              if (rWrap.usage) lastContextTokens = (rWrap.usage.input || 0) + (rWrap.usage.output || 0);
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
        if (rNext.usage) lastContextTokens = (rNext.usage.input || 0) + (rNext.usage.output || 0);
        curParsed = parsedNext;
        if (contextCapNoticeSent && curParsed.lookup.length > 0) {
          break;
        }
      }

      let finalParsed = {
        ...curParsed,
        hasExplicitDirection: draftDirection.has,
        direction: draftDirection.val,
        hasExplicitStanding: draftStanding.has,
        standing: draftStanding.val,
        memos: draftMemos,
      };

      const staleBeforeSave = abortedMidLookup || isRefreshStale({ checkDisk: true });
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

      if (finalParsed.lookup.length > 0 || finalParsed.lookupOnly || finalParsed.invalidFinal || (!finalParsed.hasCoreGoalFields && !prevSession?.latest_brief)) {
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
          ...(lastLookupFailErr && errCode !== lastLookupFailErr ? { cause_error: lastLookupFailErr } : {}),
          ...(lastLookupFailDetail ? { detail: lastLookupFailDetail } : {}),
          ...(lookupRoundsLog.length ? { lookup_rounds: lookupRoundsLog } : {}),
          ms: now() - t0, usage: totalUsage, delta_cost_usd: deltaCostUsd,
        });
        return { ok: false, error: errCode, ms: now() - t0 };
      }

      // Allow names explicitly spoken by the host, already persisted in `direction`/`standing`, or crafting/maintenance station
      // facilities explicitly diagnosed by C# mod rejection reasons (e.g. `UpgradeForge` / `업그레이드 작업대`), while NEVER exempting
      // items/creatures authored by Surface itself (`answer.say`, `strategy_note`, `blockedRecalls`, or quoted `PlanStep.Text` steps).
      const modAllowedStations = extractModAllowedStations([
        ...(frozen.modReasonTexts || []),
        ...takenObs.modReasonTexts,
        ...extraDiskModReasons,
      ], game);
      const outputAllowedObjects = new Set([
        ...(frozen.allowedObjects || []),
        ...execHostMentioned,
        ...modAllowedStations,
      ]);

      const cleanStr = (s) => sanitizeUnseenText(s, game, outputAllowedObjects);
      const cleanLastingText = (s) => frozen.translate(cleanStr(s));
      finalParsed = {
        ...finalParsed,
        goal: cleanStr(finalParsed.goal),
        roadmap: finalParsed.roadmap.map(cleanStr).filter(Boolean),
        why: cleanStr(finalParsed.why),
        done_when: cleanStr(finalParsed.done_when),
        cautions: finalParsed.cautions.map(cleanStr).filter(Boolean),
        free: cleanStr(finalParsed.free),
        direction: finalParsed.hasExplicitDirection ? cleanLastingText(finalParsed.direction) : '',
        standing: finalParsed.hasExplicitStanding ? finalParsed.standing.map(cleanLastingText).filter(Boolean) : [],
        memos: finalParsed.memos.map((m) => ({ ...m, situation: cleanStr(m.situation) || '경험', text: cleanStr(m.text) })).filter((m) => m.text),
      };
      newTurns = newTurns.map((t) => {
        if (t?.role !== 'assistant') return t;
        const cleanedContent = cleanStr(t.content);
        const contentDirty = cleanedContent !== str(t.content);
        const partDirty = Array.isArray(t.parts)
          && t.parts.some((p) => typeof p?.text === 'string' && cleanStr(p.text) !== str(p.text));
        return (contentDirty || partDirty)
          ? { role: 'assistant', content: cleanedContent }
          : t;
      });
      const lastTurn = newTurns.at(-1);
      const cleanedFinalAssistant = lastTurn?.role === 'assistant' ? lastTurn.content : '';

      const rev = (prevSession?.rev || 0) + 1;
      const atMs = now();
      const sceneMs = frozen.recvAt > 0 ? frozen.recvAt : atMs;
      const atUtc = new Date(sceneMs).toISOString();
      const atText = clockAbs(Math.floor(sceneMs / 1000));

      if (isRefreshStale({ checkDisk: true })) {
        return discardAsStale(compacted || recoveredFromResumeErr, lookupUsed, totalUsage, deltaCostUsd, lookupRoundsLog);
      }

      const lastingFilePath = lastingFileOf(root, frozen.world);
      const prevLastingBuf = fs.existsSync(lastingFilePath) ? fs.readFileSync(lastingFilePath) : null;

      // Persist `direction` / `standing` BEFORE committing `nextSession` so a lasting.json write error never silently drops host roles.
      const lastingRes = applyStrategyLasting({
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
      });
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

      // Compute strategy history / brief id FIRST so goal-scoped watches bind to the new or kept goal id (`sN`).
      let latestBrief = prevSession?.latest_brief || null;
      const prevBrief = prevSession?.latest_brief;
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
      if (sameGoal) {
        const nextGoal = (finalParsed.hasExplicitGoal && str(finalParsed.goal)) ? finalParsed.goal : prevBrief.goal;
        const nextRoadmap = finalParsed.hasExplicitRoadmap ? finalParsed.roadmap : prevBrief.roadmap;
        const nextWhy = finalParsed.hasExplicitWhy ? (finalParsed.why || prevBrief.why) : prevBrief.why;
        const nextDoneWhen = (finalParsed.hasExplicitDoneWhen && str(finalParsed.done_when)) ? finalParsed.done_when : prevBrief.done_when;
        const nextCautions = finalParsed.hasExplicitCautions ? finalParsed.cautions : prevBrief.cautions;
        const nextFree = finalParsed.hasExplicitFree ? finalParsed.free : prevBrief.free;
        const surfaceFieldsChanged = (
          str(nextGoal) !== str(prevBrief.goal)
          || JSON.stringify(nextRoadmap || []) !== JSON.stringify(prevBrief.roadmap || [])
          || str(nextWhy) !== str(prevBrief.why)
          || str(nextDoneWhen) !== str(prevBrief.done_when)
          || JSON.stringify(nextCautions || []) !== JSON.stringify(prevBrief.cautions || [])
          || str(nextFree) !== str(prevBrief.free)
        );
        const prevBriefRev = prevBrief.brief_rev ?? prevBrief.rev ?? 1;
        const nextBriefRev = surfaceFieldsChanged ? rev : prevBriefRev;
        latestBrief = {
          ...prevBrief,
          rev,
          brief_rev: nextBriefRev,
          ...(surfaceFieldsChanged ? { at_utc: atUtc, at_ms: sceneMs, at_text: atText } : {}),
          turns_kept: (prevBrief.turns_kept || 1) + 1,
          goal: nextGoal,
          roadmap: nextRoadmap,
          why: nextWhy,
          done_when: nextDoneWhen,
          cautions: nextCautions,
          free: nextFree,
        };
        const hIdx = history.findLastIndex((h) => h?.id === latestBrief.id);
        if (hIdx >= 0) {
          history[hIdx] = {
            ...history[hIdx],
            rev,
            turns_kept: latestBrief.turns_kept,
            last_at_utc: atUtc,
            goal: latestBrief.goal,
            roadmap: latestBrief.roadmap,
            why: latestBrief.why,
            done_when: latestBrief.done_when,
            cautions: latestBrief.cautions,
            free: latestBrief.free,
          };
          rewriteHistory = true;
        } else {
          const hRow = { id: latestBrief.id, rev, at_utc: atUtc, at_text: atText, play_sec: Math.round(frozen.playSec || 0), reasons: frozen.reasons, turns_kept: latestBrief.turns_kept, roadmap: latestBrief.roadmap, goal: latestBrief.goal, why: latestBrief.why, done_when: latestBrief.done_when, cautions: latestBrief.cautions, free: latestBrief.free };
          history.push(hRow);
          newHistLine = JSON.stringify(hRow);
        }
      } else {
        const prevNum = Number(String(prevBrief?.id || '').replace(/\D+/g, '')) || 0;
        const nextHistNum = history.reduce((mx, h) => Math.max(mx, Number(String(h?.id || '').replace(/\D+/g, '')) || 0), prevNum) + 1;
        const id = `s${nextHistNum}`;
        latestBrief = {
          id, rev, brief_rev: rev, at_utc: atUtc, at_ms: sceneMs, at_text: atText, turns_kept: 1,
          roadmap: finalParsed.roadmap, goal: finalParsed.goal, why: finalParsed.why,
          done_when: finalParsed.done_when, cautions: finalParsed.cautions, free: finalParsed.free,
        };
        const hRow = { id, rev, at_utc: atUtc, at_text: atText, play_sec: Math.round(frozen.playSec || 0), reasons: frozen.reasons, turns_kept: 1, roadmap: finalParsed.roadmap, goal: finalParsed.goal, why: finalParsed.why, done_when: finalParsed.done_when, cautions: finalParsed.cautions, free: finalParsed.free };
        history.push(hRow);
        newHistLine = JSON.stringify(hRow);
      }

      // Save deduplicated memos with normalized verified game links and optional recall-watch conditions.
      const savedMemoIds = [];
      const savedWatchIds = [];
      const savedMemoSummaries = [];
      let nextMemoNum = memos.reduce((mx, m) => Math.max(mx, Number(String(m?.id || '').replace(/\D+/g, '')) || 0), 0);
      const newMemoLines = [];
      const batchSigs = new Set();
      const memoLinkEnv = { ...linkEnv, allowedObjects: outputAllowedObjects };
      for (const m of finalParsed.memos) {
        if (!m.text) continue;
        const curValidMemoIds = new Set([...memoIds, ...savedMemoIds]);
        const curEnv = { ...memoLinkEnv, memoIds: curValidMemoIds };
        const normLinks = normalizeMemoLinks(m.links, curEnv);
        const supList = supersedesIdsOf(m.supersedes).filter((sid) => curValidMemoIds.has(sid));
        const normWatch = m.watch
          ? normalizeMemoWatch(m.watch, normLinks, normalizeMemoLinks, curEnv, {
            goalId: latestBrief?.id || null,
            playSec: frozen.playSec || 0,
            sanitizeFn: cleanStr,
          })
          : null;
        const contentWatchSig = `${m.text}\n${JSON.stringify(normWatch || null)}`;
        const batchSig = `${contentWatchSig}\n${supList.join(',')}`;
        if (batchSigs.has(batchSig)) continue;
        const activeNow = activeMemos(memos);
        const activeIdsNow = new Set(activeNow.map((am) => am.id));
        const liveSupHits = supList.filter((sid) => activeIdsNow.has(sid));
        if (!liveSupHits.length && activeNow.some((am) => `${am.text}\n${JSON.stringify(am.watch || null)}` === contentWatchSig)) continue;
        batchSigs.add(batchSig);
        const id = `m${++nextMemoNum}`;
        const supField = supList.length === 1 ? supList[0] : (supList.length > 1 ? supList : undefined);
        if (normWatch) savedWatchIds.push(id);
        const row = {
          id, rev, at_utc: atUtc, at_text: atText, play_sec: Math.round(frozen.playSec || 0),
          ...(frozen.condStr ? { gear_cond: frozen.condStr } : {}),
          situation: m.situation, text: m.text, links: normLinks,
          ...(supField ? { supersedes: supField } : {}),
          ...(normWatch ? { watch: normWatch } : {}),
        };
        memos.push(row);
        savedMemoIds.push(id);
        savedMemoSummaries.push({ id, situation: m.situation, watch: Boolean(normWatch) });
        newMemoLines.push(JSON.stringify(row));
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

      const prevExchanges = Array.isArray(prevSession?.completed_exchanges) ? prevSession.completed_exchanges : [];
      const completedExchanges = cleanedFinalAssistant
        ? [...prevExchanges, { user: sentTurn1, assistant: cleanedFinalAssistant }].slice(-4)
        : prevExchanges.slice(-4);

      const lastEventId = execEvents.length ? execEvents.at(-1).id : Math.max(frozen.maxEventId || 0, prevSession?.last_event_id || 0);
      const nextSession = {
        v: 1, rev, way, model, sys_hash: sysHash, cli_session_id: cliSessionId,
        last_call_ms: atMs, last_context_tokens: lastContextTokens,
        last_cli_cost_usd: lastCliCost,
        turn_count: Math.floor(newTurns.length / 2),
        last_event_id: lastEventId,
        join_sess: frozen.joinSess,
        ...(Number.isInteger(frozen.sessionEndId) ? { session_end_id: frozen.sessionEndId } : {}),
        order_sig: frozen.orderSig,
        host_mentioned_keys: [...execHostMentioned],
        base_snapshot: snapToSave,
        turns: isApiWay(way) ? newTurns : newTurns.slice(-16),
        completed_exchanges: completedExchanges,
        latest_brief: latestBrief,
        ...(savedMemoSummaries.length ? { last_saved_memos: savedMemoSummaries } : {}),
        ...(cliDirty ? { force_fresh_next: true } : {}),
      };
      // Write memos and history BEFORE committing nextSession, rolling back memos/history/lasting if nextSession fails so
      // uncommitted generations never activate watches or orphan IDs, and consume pending observations LAST.
      const mFilePath = memosPath(frozen.world, frozen.member);
      const hFilePath = historyPath(frozen.world, frozen.member);
      const prevMemosBuf = fs.existsSync(mFilePath) ? fs.readFileSync(mFilePath) : null;
      const prevHistBuf = fs.existsSync(hFilePath) ? fs.readFileSync(hFilePath) : null;
      try {
        fs.mkdirSync(dir, { recursive: true });
        if (hadUncommittedMemos) {
          const mBody = memos.length ? `${memos.map((row) => JSON.stringify(row)).join('\n')}\n` : '';
          if (mBody) atomicWrite(mFilePath, mBody);
          else if (fs.existsSync(mFilePath)) fs.rmSync(mFilePath, { force: true });
        } else if (newMemoLines.length) {
          fs.appendFileSync(mFilePath, newMemoLines.join('\n') + '\n', 'utf8');
        }
        if (rewriteHistory || hadUncommittedHistory) {
          const hBody = history.length ? `${history.map((h) => JSON.stringify(h)).join('\n')}\n` : '';
          if (hBody && !atomicWrite(hFilePath, hBody)) {
            throw new Error('history_write_failed');
          } else if (!hBody && fs.existsSync(hFilePath)) {
            fs.rmSync(hFilePath, { force: true });
          }
        } else if (newHistLine) {
          fs.appendFileSync(hFilePath, newHistLine + '\n', 'utf8');
        }
        if (!atomicWrite(sessionPath(frozen.world, frozen.member), `${JSON.stringify(nextSession, null, 1)}\n`)) {
          throw new Error('session_write_failed');
        }
      } catch (e) {
        try {
          if (prevMemosBuf === null) { if (fs.existsSync(mFilePath)) fs.rmSync(mFilePath, { force: true }); }
          else atomicWrite(mFilePath, prevMemosBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
        try {
          if (prevHistBuf === null) { if (fs.existsSync(hFilePath)) fs.rmSync(hFilePath, { force: true }); }
          else atomicWrite(hFilePath, prevHistBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
        if (lastingRes.changed) {
          try {
            if (prevLastingBuf === null) { if (fs.existsSync(lastingFilePath)) fs.rmSync(lastingFilePath, { force: true }); }
            else atomicWrite(lastingFilePath, prevLastingBuf.toString('utf8'));
          } catch { /* best-effort rollback */ }
        }
        if (resumedExistingCli || cliDirty) forceFreshNext.add(pk);
        markTouchedCliForRecovery();
        const streak = (failStreaks.get(pk) || 0) + 1;
        failStreaks.set(pk, streak);
        const schedule = [30_000, 120_000, 300_000];
        backoffUntil.set(pk, now() + schedule[Math.min(schedule.length - 1, streak - 1)]);
        writeLog({
          world: frozen.world, member: frozen.member, sync, reasons: frozen.reasons, ok: false,
          error: 'session_write', detail: String(e?.message || e).slice(0, 200), ms: now() - t0, usage: totalUsage, delta_cost_usd: deltaCostUsd,
        });
        return { ok: false, error: 'session_write', detail: String(e?.message || e).slice(0, 200), ms: now() - t0 };
      }

      failStreaks.delete(pk);
      backoffUntil.delete(pk);
      consumePendingObs(frozen.world, frozen.member, takenMaxSeq);

      // If our concurrent `direction` proposal yielded to a peer (`direction_already`), preserve all verbatim host utterances
      // from this window plus a 1-line conflict notice (without 180-char front truncation) so the latest host instruction is never lost.
      if (lastingRes.yieldedDirection) {
        const yd = lastingRes.yieldedDirection;
        const bufferedLines = mergedHostSpeech.filter((l) => l && !l.startsWith('[공동 방향 동시 변경 재확인]'));
        const rawHostLinesToKeep = bufferedLines.length
          ? bufferedLines
          : extraDiskHostRaw.map((t) => `호스트 발화: "${t}"`);
        if (rawHostLinesToKeep.length > 0 || yd.ownHostAt > yd.peerHostAt) {
          appendPendingObs(frozen.world, frozen.member, {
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
        ...(savedWatchIds.length ? { saved_watches: savedWatchIds } : {}),
        ...(lastingRes.applied?.length ? { lasting_applied: lastingRes.applied } : {}),
        brief_id: latestBrief?.id || null, brief_goal: latestBrief?.goal || '',
      });

      return {
        ok: true, rev, ms: elapsedMs, compacted: compacted || recoveredFromResumeErr,
        lookupUsed, lookupRounds: lookupRoundsLog, stale: false, latestBrief,
        savedMemos: savedMemoIds, savedWatches: savedWatchIds, recalledMemos: [], usage: totalUsage, deltaCostUsd,
      };
    } finally {
      activeTakenSeq.delete(pk);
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
      const mergedModReasons = [...new Set([...(cur.latestInput?.modReasonTexts || []), ...(frozen.modReasonTexts || [])])];
      cur.latestInput = {
        ...frozen,
        turnHostRawTexts: mergedRawHost,
        modReasonTexts: mergedModReasons,
        latestHostAtSec: Math.max(cur.latestInput?.latestHostAtSec || 0, frozen.latestHostAtSec || 0),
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
          if (!isOn(nextJob.member) || !isEntryReady(nextJob.member)) break;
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
            const s = readJsonOr(sessionPath(nextJob.world, nextJob.member), null);
            const curGoalId = s?.latest_brief?.id || null;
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
          // If executeRefresh failed and entered backoff, keep `pending` intact so queued signals are evaluated after backoff expires.
          if ((backoffUntil.get(pk) || 0) > now()) break;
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
    const compactLimit = Number(uCfg().compactTokens) > 0 ? Number(uCfg().compactTokens) : 180000;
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

  return {
    on: isOn,
    settings: modelEntryFor,
    activeCliSessionIds,
    isBusy: (world, member) => busy.has(`${world}/${member}`),
    runOnce: executeRefresh,
    activeMemosFor: (world, member) => {
      if (!WORLD_RE.test(String(world || ''))) return [];
      const sess = readJsonOr(sessionPath(world, member), null);
      return activeMemos(readCommittedRows(memosPath(world, member), sess));
    },
    keyLabel: (k) => keyLabel(k, game),

    // Called inside /v1/plan before assemble(): always returns immediately (0 ms) so Surface never stalls waiting for Deep-Thought.
    async beforePlan({ body, ctx, member }) {
      const world = body?.world;
      if (!isOn(member) || !WORLD_RE.test(String(world || '')) || !isEntryReady(member)) {
        return { active: false, block: '', systemTail: '', omitProject: false, omitLasting: false, syncMs: 0 };
      }
      const pk = `${world}/${member}`;
      const report = body?.report || {};

      const worldLasting = readLastingState(root, world).state;
      const hasUntriagedOrder = Array.isArray(report?.state?.work?.host_orders)
        && report.state.work.host_orders.some((o) => o && o.closed !== true && o.state === '받음');
      if (!hasUntriagedOrder) {
        latestOrderSigs.set(pk, orderSigOf(report, worldLasting, member));
      }

      const session = readJsonOr(sessionPath(world, member), null);
      const jb = extractJoinBoundary(ctx?.store);
      if (jb.hasStore) {
        latestJoinState.set(pk, { joinSess: jb.joinSess || '0', sessionEndId: jb.sessionEndId });
      }

      const brief = session?.latest_brief || null;
      const systemTail = renderSurfaceSystemTail(worldLasting, member);
      const block = renderStrategyBlock(brief);
      const briefRev = brief?.brief_rev ?? brief?.rev ?? session?.rev ?? null;
      const version = brief?.id ? `${brief.id}:${briefRev ?? 1}` : null;
      return { active: true, systemTail, block, compactBlock: '', omitProject: true, omitLasting: true, syncMs: 0, briefId: brief?.id || null, briefRev, version };
    },

    // Called at the end of /v1/plan: buffers any host conversation, rejected plans, and blocked Surface searches for the
    // next Deep-Thought check, and schedules a non-blocking background refresh on initial no_brief, periodic, stalled_streak, down, or done/blocked signals.
    afterPlan({ body, ctx, side = null, recallRounds = [], member, memberName, recvAt = now(), accepted, answer, strategySignal = null, stratId = null }) {
      const world = body?.world;
      if (!isOn(member) || !WORLD_RE.test(String(world || '')) || !isEntryReady(member)) return;
      const pk = `${world}/${member}`;
      const report = body?.report || {};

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

      const worldLasting = readLastingState(root, world).state;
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
      const { lines: timelineRejections, modReasons: turnModReasonTexts } = extractTimelineRejections(report, translate);
      const blockedRecalls = extractBlockedSurfaceRecalls(recallRounds, translate);
      const turnHostSpeech = [];
      const turnHostRawTexts = [];
      let answeredHostText = '';
      let latestHostAtSec = 0;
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
            turnHostSpeech.push(`호스트 부탁 #${o.id}: "${oText}"`);
            latestHostAtSec = Math.max(latestHostAtSec, Math.round(recvAt / 1000));
          }
        }
        const hostChatsToMeTexts = [];
        for (const ev of tl) {
          if (ev?.kind === 'chat' && ev.host && str(ev.text)) {
            const cText = str(ev.text);
            turnHostRawTexts.push(cText);
            const agoSec = Number.isFinite(Number(ev.ago_s)) ? Math.max(0, Number(ev.ago_s)) : 0;
            latestHostAtSec = Math.max(latestHostAtSec, Math.max(1, Math.round(recvAt / 1000) - agoSec));
            const rec = classifyHostChatRecipient(ev);
            const line = rec.toOtherOnly
              ? `동료${rec.label ? `(${rec.label})` : ''}에게 한 호스트 채팅: "${cText}"`
              : `호스트 채팅: "${cText}"`;
            if (!rec.toOtherOnly) {
              hostChatsToMeCount++;
              hostChatsToMeTexts.push(cText);
            }
            if (!turnHostSpeech.includes(line)) turnHostSpeech.push(line);
          }
        }
        if (str(answer?.say) && (answeredTexts.length > 0 || hostChatsToMeCount > 0)) {
          turnHostSpeech.push(`내 현장 답(예정): "${cut(answer.say, 80)}"`);
        }
        if (answeredTexts.length === 1 && hostChatsToMeTexts.length === 0) {
          answeredHostText = answeredTexts[0];
        }
        if (strategySignal?.note) {
          turnHostSpeech.push(`현장 전달 메모: "${cut(strategySignal.note, 100)}"`);
        }
      }
      if (turnHostSpeech.length || turnHostRawTexts.length || timelineRejections.length || turnModReasonTexts.length || blockedRecalls.length) {
        appendPendingObs(world, member, {
          hostSpeech: turnHostSpeech,
          hostRawTexts: turnHostRawTexts,
          rejectedPlans: timelineRejections,
          modReasonTexts: turnModReasonTexts,
          blockedRecalls,
        });
      }

      if (!accepted) return;

      const waitUntil = backoffUntil.get(pk) || 0;
      if (recvAt < waitUntil) return;

      const session = readJsonOr(sessionPath(world, member), null);
      const curBrief = session?.latest_brief || null;
      const goalMatches = Boolean(stratId && curBrief?.id && stratId === curBrief.id);

      const jb = extractJoinBoundary(ctx?.store);
      const rows = jb.allRows;
      if (jb.hasStore) {
        latestJoinState.set(pk, { joinSess: jb.joinSess || '0', sessionEndId: jb.sessionEndId });
      }

      const isBusyNow = busy.has(pk);
      const curJoinObj = latestJoinState.get(pk);
      const curJoinSess = rows.length ? String(rows.at(-1)?.sess || '0') : (curJoinObj?.joinSess || '0');
      const curSessionEndId = jb.hasStore ? jb.sessionEndId : (curJoinObj?.sessionEndId ?? 0);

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
        : (session?.last_event_id || 0);
      const downAlreadyQueued = isBusyNow && Boolean(p ? p.reasons.has('down') : fly?.hasDown);

      const reasons = [];
      if (!isBusyNow && !session?.latest_brief) reasons.push('no_brief');

      const refreshMs = ((Number(uCfg().refreshMin) > 0 ? Number(uCfg().refreshMin) : 6)) * 60_000;
      if (!isBusyNow && session?.last_call_ms && recvAt - session.last_call_ms >= refreshMs) reasons.push('periodic');

      const trig = report?.wake?.trigger;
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
        if (carriedLeftover.signalGoalId && curBrief?.id && carriedLeftover.signalGoalId === curBrief.id) {
          for (const r of carriedLeftover.reasons) {
            if (r.startsWith('signal_') && !reasons.some((x) => x.startsWith('signal_'))) {
              reasons.push(r);
              if (!sigGoalId) {
                sigGoalId = carriedLeftover.signalGoalId;
                sigKind = carriedLeftover.signalKind || null;
              }
            }
          }
        }
      }

      if (!reasons.length) return;

      const loIn = carriedLeftover?.latestInput;
      const mergedTurnSpeech = [...new Set([...(loIn?.currSnap?.recentHostSpeech || []), ...turnHostSpeech])];
      const mergedTurnRawHost = [...new Set([...(loIn?.turnHostRawTexts || []), ...turnHostRawTexts])];
      const mergedTurnModReasons = [...new Set([...(loIn?.modReasonTexts || []), ...turnModReasonTexts])];
      const mergedHostAtSec = Math.max(loIn?.latestHostAtSec || 0, latestHostAtSec);

      const frozen = freezeStrategyInput({
        ctx, side, game, itemNames, root, world, member, memberName, names, report, reportId: body.report_id, recvAt,
        reasons, answeredIds, recentHostSpeech: mergedTurnSpeech,
        turnHostRawTexts: mergedTurnRawHost, turnModReasonTexts: mergedTurnModReasons,
        latestHostText: answeredHostText, latestHostAtSec: mergedHostAtSec,
        sigGoalId, sigKind,
      });
      scheduleBackground(frozen, { signalGoalId: sigGoalId, signalKind: sigKind });
    },
  };
}
