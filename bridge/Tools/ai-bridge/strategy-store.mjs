// strategy-store.mjs — disk persistence for upper strategy durable state (strategy-state.json),
// short-lived conversation session (strategy-session.json), memos/history JSONL ledgers, and pending observations.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { sameWords } from './lasting.mjs';
import { settlePendingDecision } from './surface-multiturn.mjs';
import { normalizeRetreat } from './protocol.mjs';

export const STATE_FILE = 'strategy-state.json';
export const SESSION_FILE = 'strategy-session.json';
export const MEMOS_FILE = 'strategy-memos.jsonl';
export const HISTORY_FILE = 'strategy-history.jsonl';
export const PENDING_FILE = 'strategy-pending.json';

export const MAX_PAUSED_WORK = 4;
export const MAX_HUB_OUT_QUEUE = 8;

const WORLD_RE = /^[0-9a-f]{32}$/;
const LEGACY_DURABLE_KEYS = [
  'rev', 'latest_brief', 'gear_seen', 'gear_out', 'explore_angle', 'explore_angle_bad',
  'host_mentioned_keys', 'last_event_id', 'join_sess', 'session_end_id', 'order_sig',
  'last_saved_memos', 'last_call_ms', 'last_refresh_ms', 'paused_seq', 'paused_work',
];
const NON_SWITCHING_DECISIONS = new Set(['talk-only', 'set-refused', 'hold-refuse', 'keep', 'ask']);

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
const OPEN_ORDER_STATES = new Set(['받음', '따름', '미룸', '막힘']);

export function normalizeHubOut(raw) {
  if (!isObj(raw)) return null;
  if (!Number.isSafeInteger(raw.at) || raw.at <= 0) return null;
  const why = str(raw.why).slice(0, 240);
  if (!why) return null;
  const host_directed = raw.host_directed === true;
  const host_unix = Number.isSafeInteger(raw.host_unix) && raw.host_unix > 0 ? raw.host_unix : 0;
  const host_token = host_unix > 0 && typeof raw.host_token === 'string' && raw.host_token.trim() ? raw.host_token.trim() : '';
  return {
    at: raw.at,
    why,
    host_directed,
    host_unix,
    ...(host_token ? { host_token } : {}),
  };
}

export function normalizeHubOutQueue(raw) {
  const list = Array.isArray(raw) ? raw : (isObj(raw) ? [raw] : []);
  const byAt = new Map();
  for (const r of list) {
    const item = normalizeHubOut(r);
    if (!item) continue;
    if (byAt.has(item.at)) byAt.delete(item.at);
    byAt.set(item.at, item);
  }
  const out = [...byAt.values()];
  while (out.length > MAX_HUB_OUT_QUEUE) {
    const nonHostIdx = out.findIndex((x) => !x.host_directed);
    if (nonHostIdx >= 0) out.splice(nonHostIdx, 1);
    else out.shift();
  }
  return out;
}

export function appendHubOutQueue(prevRaw, nextRaw) {
  const q = normalizeHubOutQueue(prevRaw);
  const item = normalizeHubOut(nextRaw);
  if (!item) return q;
  return normalizeHubOutQueue([...q, item]);
}

function serializeHubOutField(raw) {
  const q = normalizeHubOutQueue(raw);
  return q.length ? q : null;
}

export function normalizeOpenOrders(raw) {
  if (!Array.isArray(raw)) return [];
  const out = [];
  for (const o of raw) {
    if (!isObj(o) || !Number.isInteger(o.id)) continue;
    const state = str(o.state);
    const text = str(o.text);
    if (!OPEN_ORDER_STATES.has(state) || !text) continue;
    const unix = Number.isFinite(o.unix) && o.unix > 0 ? Math.floor(o.unix) : 0;
    const line = o.line !== undefined && o.line !== null && str(String(o.line)) ? str(String(o.line)) : '';
    out.push({ id: o.id, state, text, unix, ...(line ? { line } : {}) });
  }
  return out;
}

export function normalizeRetreatOut(raw) {
  if (!isObj(raw)) return null;
  if (!Number.isSafeInteger(raw.at) || raw.at <= 0) return null;
  const scene = Number.isSafeInteger(raw.scene_at) && raw.scene_at > 0 ? { scene_at: raw.scene_at } : {};
  if (raw.patch === null) return { at: raw.at, ...scene, patch: null };
  if (!isObj(raw.patch)) return null;
  const r = normalizeRetreat(raw.patch);
  if (r.clear) return { at: raw.at, ...scene, patch: null };
  if (r.ok && r.patch) return { at: raw.at, ...scene, patch: r.patch };
  return null;
}

export function normalizeRetreatZeroCleared(raw) {
  if (!isObj(raw)) return null;
  if (!Number.isSafeInteger(raw.at) || raw.at <= 0) return null;
  const keys = Array.isArray(raw.keys)
    ? [...new Set(raw.keys.filter((k) => k === 'hp_pct' || k === 'hits'))]
    : [];
  if (!keys.length) return null;
  const seen_rev = Number.isInteger(raw.seen_rev) && raw.seen_rev >= 0 ? raw.seen_rev : 0;
  return { at: raw.at, keys, seen_rev };
}

export function normalizeConsumedWatchPending(raw) {
  if (!isObj(raw)) return null;
  if (typeof raw.epoch !== 'string') return null;
  if (!Number.isInteger(raw.seq) || raw.seq <= 0) return null;
  return { epoch: raw.epoch, seq: raw.seq };
}

function normalizeWatchEventBucket(raw, nextSeqFn = null) {
  if (!isObj(raw)) return null;
  const memoId = str(raw.memoId);
  if (!/^m\d+$/.test(memoId)) return null;
  const toCount = (v) => (Number.isFinite(Number(v)) && Number(v) > 0 ? Math.floor(Number(v)) : 0);
  const changed = toCount(raw.changed);
  const unchanged = toCount(raw.unchanged);
  const failed = toCount(raw.failed);
  const cooldownSkipped = toCount(raw.cooldownSkipped);
  if (changed + unchanged + failed + cooldownSkipped <= 0) return null;
  const rawMin = raw.minMs !== null && raw.minMs !== undefined && Number.isFinite(Number(raw.minMs)) && Number(raw.minMs) >= 0
    ? Math.round(Number(raw.minMs))
    : null;
  const rawMax = raw.maxMs !== null && raw.maxMs !== undefined && Number.isFinite(Number(raw.maxMs)) && Number(raw.maxMs) >= 0
    ? Math.round(Number(raw.maxMs))
    : null;
  let minMs = rawMin;
  let maxMs = rawMax;
  if (minMs !== null && maxMs === null) maxMs = minMs;
  else if (maxMs !== null && minMs === null) minMs = maxMs;
  else if (minMs !== null && maxMs !== null && minMs > maxMs) [minMs, maxMs] = [maxMs, minMs];
  const seq = Number.isInteger(raw.seq) && raw.seq > 0
    ? raw.seq
    : (typeof nextSeqFn === 'function' ? nextSeqFn() : 0);
  return {
    seq,
    memoId,
    changed,
    unchanged,
    failed,
    cooldownSkipped,
    minMs,
    maxMs,
    lastAction: str(raw.lastAction).slice(0, 120),
    lastWhy: str(raw.lastWhy).slice(0, 200),
    lastSay: str(raw.lastSay).slice(0, 200),
    lastError: str(raw.lastError).slice(0, 160),
    lastAtSec: Number.isFinite(Number(raw.lastAtSec)) && Number(raw.lastAtSec) > 0 ? Math.floor(Number(raw.lastAtSec)) : 0,
  };
}

export function mergeWatchEventBucket(target, incoming) {
  const inc = normalizeWatchEventBucket(incoming, null);
  if (!inc) return target;
  target.changed = (target.changed || 0) + inc.changed;
  target.unchanged = (target.unchanged || 0) + inc.unchanged;
  target.failed = (target.failed || 0) + inc.failed;
  target.cooldownSkipped = (target.cooldownSkipped || 0) + inc.cooldownSkipped;
  if (inc.minMs !== null) target.minMs = target.minMs === null || target.minMs === undefined ? inc.minMs : Math.min(target.minMs, inc.minMs);
  if (inc.maxMs !== null) target.maxMs = target.maxMs === null || target.maxMs === undefined ? inc.maxMs : Math.max(target.maxMs, inc.maxMs);
  const targetAt = Number(target.lastAtSec) || 0;
  const incHasReask = (inc.changed + inc.unchanged + inc.failed) > 0;
  const incHasResponse = Boolean(inc.lastAction || inc.lastWhy || inc.lastSay);
  const targetHasResponse = Boolean(target.lastAction || target.lastWhy || target.lastSay || target.lastError);
  if (inc.lastAtSec >= targetAt) {
    target.lastAtSec = Math.max(targetAt, inc.lastAtSec);
    if (incHasReask) {
      target.lastAction = inc.lastAction;
      target.lastWhy = inc.lastWhy;
      target.lastSay = inc.lastSay;
      target.lastError = inc.lastError;
    } else if (incHasResponse) {
      target.lastAction = inc.lastAction;
      target.lastWhy = inc.lastWhy;
      target.lastSay = inc.lastSay;
      target.lastError = '';
    }
  } else if (!targetHasResponse && (incHasReask || incHasResponse)) {
    target.lastAction = inc.lastAction;
    target.lastWhy = inc.lastWhy;
    target.lastSay = inc.lastSay;
    target.lastError = incHasReask ? inc.lastError : '';
  }
  if (inc.seq > (target.seq || 0)) target.seq = inc.seq;
  return target;
}

export function mergeWatchEventBuckets(list) {
  if (!Array.isArray(list) || !list.length) return [];
  const byMemo = new Map();
  for (const raw of list) {
    const norm = normalizeWatchEventBucket(raw, null);
    if (!norm) continue;
    const existing = byMemo.get(norm.memoId);
    if (existing) mergeWatchEventBucket(existing, norm);
    else byMemo.set(norm.memoId, norm);
  }
  return [...byMemo.values()];
}

export function atomicWrite(file, content) {
  const dir = path.dirname(file);
  fs.mkdirSync(dir, { recursive: true });
  const tmp = `${file}.${process.pid}.${Date.now()}.${crypto.randomUUID().slice(0, 8)}.tmp`;
  try {
    fs.writeFileSync(tmp, content, 'utf8');
    fs.renameSync(tmp, file);
    return true;
  } catch (e) {
    try { fs.rmSync(tmp, { force: true }); } catch { /* ignore cleanup error */ }
    throw e;
  }
}

export function readJsonDetailed(file) {
  let raw;
  try {
    raw = fs.readFileSync(file, 'utf8');
  } catch (e) {
    if (e?.code === 'ENOENT') return { kind: 'enoent', value: null };
    return { kind: 'io_error', code: e?.code || 'IO', detail: String(e?.message || e).slice(0, 160) };
  }
  try {
    const parsed = JSON.parse(raw.replace(/^\uFEFF/, ''));
    if (!isObj(parsed)) return { kind: 'corrupt', detail: 'not_object' };
    return { kind: 'ok', value: parsed };
  } catch (e) {
    return { kind: 'corrupt', detail: String(e?.message || e).slice(0, 160) };
  }
}

function readJsonlSafe(file) {
  let raw;
  try {
    raw = fs.readFileSync(file, 'utf8');
  } catch (e) {
    if (e?.code === 'ENOENT') return { ok: true, rows: [], hadCorruptLine: false };
    return { ok: false, error: 'store_read', detail: `${path.basename(file)}: ${e?.code || 'IO'}` };
  }
  const rows = [];
  let hadCorruptLine = false;
  for (const rawLine of raw.replace(/^\uFEFF/, '').split('\n')) {
    const line = rawLine.trim();
    if (!line) continue;
    try {
      const obj = JSON.parse(line);
      if (isObj(obj)) rows.push(obj);
      else hadCorruptLine = true;
    } catch {
      hadCorruptLine = true;
    }
  }
  if (hadCorruptLine) {
    const backup = `${file}.corrupt`;
    try {
      if (!fs.existsSync(backup)) fs.copyFileSync(file, backup);
    } catch { /* best-effort backup */ }
  }
  return { ok: true, rows, hadCorruptLine };
}

export function recoverCorruptFile(file) {
  try {
    fs.copyFileSync(file, `${file}.corrupt`);
    fs.rmSync(file, { force: true });
  } catch { /* best-effort backup */ }
}

export function readSessionFile(file) {
  const res = readJsonDetailed(file);
  if (res.kind === 'ok') return { ok: true, session: res.value, sessionCorruptRecovered: false };
  if (res.kind === 'enoent') return { ok: true, session: null, sessionCorruptRecovered: false };
  if (res.kind === 'io_error') return { ok: false, error: 'store_read', detail: `${path.basename(file)}: ${res.code}` };
  recoverCorruptFile(file);
  return { ok: true, session: null, sessionCorruptRecovered: true };
}

function extractDurableStateFromLegacy(sess) {
  const lastRefreshMs = Number.isFinite(sess.last_refresh_ms)
    ? sess.last_refresh_ms
    : (Number.isFinite(sess.last_call_ms) ? sess.last_call_ms : null);
  return {
    v: 1,
    rev: Number.isInteger(sess.rev) ? sess.rev : 0,
    ...(lastRefreshMs !== null ? { last_refresh_ms: lastRefreshMs } : {}),
    latest_brief: isObj(sess.latest_brief) ? sess.latest_brief : null,
    ...(isObj(sess.gear_seen) ? { gear_seen: sess.gear_seen } : {}),
    ...(Array.isArray(sess.gear_out) && sess.gear_out.length ? { gear_out: sess.gear_out } : {}),
    ...(isObj(sess.explore_angle) ? { explore_angle: sess.explore_angle } : {}),
    ...(typeof sess.explore_angle_bad === 'string' && sess.explore_angle_bad ? { explore_angle_bad: sess.explore_angle_bad } : {}),
    host_mentioned_keys: Array.isArray(sess.host_mentioned_keys) ? sess.host_mentioned_keys : [],
    last_event_id: Number.isInteger(sess.last_event_id) ? sess.last_event_id : 0,
    join_sess: typeof sess.join_sess === 'string' ? sess.join_sess : '',
    ...(Number.isInteger(sess.session_end_id) ? { session_end_id: sess.session_end_id } : {}),
    order_sig: typeof sess.order_sig === 'string' ? sess.order_sig : '',
    ...(Array.isArray(sess.last_saved_memos) && sess.last_saved_memos.length ? { last_saved_memos: sess.last_saved_memos } : {}),
    paused_seq: Number.isInteger(sess.paused_seq) && sess.paused_seq >= 0 ? sess.paused_seq : 0,
    paused_work: Array.isArray(sess.paused_work) ? sess.paused_work : [],
  };
}

export function ensureDurableStateAt(root, world, member) {
  if (!root || !WORLD_RE.test(String(world || '')) || !str(member)) {
    return { ok: true, state: null, migrated: false, sessionCorruptRecovered: false, allowDiskMaxRev: false };
  }
  const dir = path.join(root, world, member);
  const stFile = path.join(dir, STATE_FILE);
  const stRes = readJsonDetailed(stFile);
  if (stRes.kind === 'ok') {
    const val = stRes.value;
    if ('farm_out' in val) delete val.farm_out;
    if ('hub_out' in val) val.hub_out = serializeHubOutField(val.hub_out);
    if ('open_orders' in val) val.open_orders = normalizeOpenOrders(val.open_orders);
    if ('retreat_out' in val) {
      const norm = normalizeRetreatOut(val.retreat_out);
      if (norm) val.retreat_out = norm;
      else delete val.retreat_out;
    }
    if ('retreat_zero_cleared' in val) {
      const norm = normalizeRetreatZeroCleared(val.retreat_zero_cleared);
      if (norm) val.retreat_zero_cleared = norm;
      else delete val.retreat_zero_cleared;
    }
    if ('consumed_watch_pending' in val) {
      const norm = normalizeConsumedWatchPending(val.consumed_watch_pending);
      if (norm) val.consumed_watch_pending = norm;
      else delete val.consumed_watch_pending;
    }
    return { ok: true, state: val, migrated: false, sessionCorruptRecovered: false, allowDiskMaxRev: false };
  }
  if (stRes.kind === 'io_error') {
    return { ok: false, error: 'store_read', detail: `${STATE_FILE}: ${stRes.code}` };
  }
  if (stRes.kind === 'corrupt') {
    return { ok: false, error: 'store_read', detail: `${STATE_FILE}: corrupt (${stRes.detail})` };
  }

  const sFile = path.join(dir, SESSION_FILE);
  const sRes = readJsonDetailed(sFile);
  if (sRes.kind === 'enoent') {
    return { ok: true, state: null, migrated: false, sessionCorruptRecovered: false, allowDiskMaxRev: true };
  }
  if (sRes.kind === 'io_error') {
    return { ok: false, error: 'store_read', detail: `${SESSION_FILE}: ${sRes.code}` };
  }
  if (sRes.kind === 'corrupt') {
    recoverCorruptFile(sFile);
    return { ok: true, state: null, migrated: false, sessionCorruptRecovered: true, allowDiskMaxRev: false };
  }
  if (LEGACY_DURABLE_KEYS.some((k) => sRes.value[k] !== undefined)) {
    const hasLegacyRev = Number.isInteger(sRes.value.rev);
    if (!hasLegacyRev) {
      return { ok: true, state: null, migrated: false, sessionCorruptRecovered: false, allowDiskMaxRev: true };
    }
    const migrated = extractDurableStateFromLegacy(sRes.value);
    try {
      atomicWrite(stFile, `${JSON.stringify(migrated, null, 1)}\n`);
    } catch (e) {
      return { ok: false, error: 'store_read', detail: `${STATE_FILE}: ${e?.code || String(e?.message || e).slice(0, 120)}` };
    }
    return { ok: true, state: migrated, migrated: true, sessionCorruptRecovered: false, allowDiskMaxRev: false };
  }
  return { ok: true, state: null, migrated: false, sessionCorruptRecovered: false, allowDiskMaxRev: true };
}

function computeDiskMaxRev(rawMemos, rawHistory) {
  let diskMaxRev = 0;
  for (const r of rawMemos) {
    if (Number.isInteger(r?.rev) && r.rev > diskMaxRev) diskMaxRev = r.rev;
    if (Number.isInteger(r?.dropped_at_rev) && r.dropped_at_rev > diskMaxRev) diskMaxRev = r.dropped_at_rev;
    if (Number.isInteger(r?.watch_dropped_at_rev) && r.watch_dropped_at_rev > diskMaxRev) diskMaxRev = r.watch_dropped_at_rev;
    if (Number.isInteger(r?.stale?.at_rev) && r.stale.at_rev > diskMaxRev) diskMaxRev = r.stale.at_rev;
    if (Number.isInteger(r?.stale_cleared_at_rev) && r.stale_cleared_at_rev > diskMaxRev) diskMaxRev = r.stale_cleared_at_rev;
    if (Array.isArray(r?.based_on_added)) {
      for (const add of r.based_on_added) {
        if (Number.isInteger(add?.rev) && add.rev > diskMaxRev) diskMaxRev = add.rev;
      }
    }
  }
  for (const h of rawHistory) {
    if (Number.isInteger(h?.rev) && h.rev > diskMaxRev) diskMaxRev = h.rev;
    if (Number.isInteger(h?.updated_rev) && h.updated_rev > diskMaxRev) diskMaxRev = h.updated_rev;
  }
  return diskMaxRev;
}

function resolveCommittedLedgers(prevState, rawMemos, rawHistory, { allowDiskMaxRev = false } = {}) {
  const hasStateRev = Number.isInteger(prevState?.rev);
  const committedRev = hasStateRev
    ? prevState.rev
    : (allowDiskMaxRev ? computeDiskMaxRev(rawMemos, rawHistory) : 0);

  const memos = [];
  const history = [];
  let hadUncommittedMemos = false;
  let hadUncommittedHistory = false;

  for (const r of rawMemos) {
    if (Number.isInteger(r?.rev) && r.rev > committedRev) {
      hadUncommittedMemos = true;
      continue;
    }
    let row = r;
    const ensureClone = () => { if (row === r) row = structuredClone(r); };

    if (Number.isInteger(row?.dropped_at_rev) && row.dropped_at_rev > committedRev) {
      ensureClone();
      delete row.dropped_at_rev;
      hadUncommittedMemos = true;
    }
    if (Number.isInteger(row?.watch_dropped_at_rev) && row.watch_dropped_at_rev > committedRev) {
      ensureClone();
      delete row.watch_dropped_at_rev;
      hadUncommittedMemos = true;
    }
    if (isObj(row?.stale)) {
      if (Number.isInteger(row.stale.at_rev) && row.stale.at_rev > committedRev) {
        ensureClone();
        if (isObj(row.stale.prev_stale)) row.stale = row.stale.prev_stale;
        else delete row.stale;
        hadUncommittedMemos = true;
      } else if ('prev_stale' in row.stale) {
        ensureClone();
        delete row.stale.prev_stale;
        hadUncommittedMemos = true;
      }
    }
    if (Number.isInteger(row?.stale_cleared_at_rev)) {
      ensureClone();
      if (row.stale_cleared_at_rev <= committedRev) {
        delete row.stale;
      }
      delete row.stale_cleared_at_rev;
      hadUncommittedMemos = true;
    }
    if (Array.isArray(row?.based_on_added)) {
      ensureClone();
      const baseArr = Array.isArray(row.based_on) ? [...row.based_on] : [];
      for (const add of row.based_on_added) {
        const bid = str(add?.id);
        if (bid && bid !== row.id && Number.isInteger(add?.rev) && add.rev <= committedRev && !baseArr.includes(bid)) {
          baseArr.push(bid);
        }
      }
      if (baseArr.length) row.based_on = baseArr;
      else delete row.based_on;
      delete row.based_on_added;
      hadUncommittedMemos = true;
    }
    memos.push(row);
  }

  for (const h of rawHistory) {
    if (Number.isInteger(h?.rev) && h.rev > committedRev) {
      hadUncommittedHistory = true;
      continue;
    }
    let row = h;
    if (Number.isInteger(row?.updated_rev)) {
      if (row.updated_rev > committedRev) {
        row = isObj(row.prev_entry) ? structuredClone(row.prev_entry) : structuredClone(row);
        delete row.prev_entry;
        if (Number.isInteger(row.updated_rev) && row.updated_rev > committedRev) delete row.updated_rev;
        hadUncommittedHistory = true;
      } else if ('prev_entry' in row) {
        row = structuredClone(row);
        delete row.prev_entry;
        hadUncommittedHistory = true;
      }
    }
    history.push(row);
  }

  return { committedRev, memos, history, hadUncommittedMemos, hadUncommittedHistory };
}

function nextFreePausedId(list) {
  const used = new Set((list || []).map((it) => str(it?.id)));
  for (const cand of ['p1', 'p2', 'p3', 'p4']) {
    if (!used.has(cand)) return cand;
  }
  let n = 5;
  while (used.has(`p${n}`)) n++;
  return `p${n}`;
}

function sanitizePausedWorkList(list, { keepPendingSnapshot = false } = {}) {
  if (!Array.isArray(list)) return [];
  return list.map((it) => {
    const c = structuredClone(it);
    if (keepPendingSnapshot && Number.isInteger(c?.pending_report) && Array.isArray(c?.prev_snapshot)) {
      c.prev_snapshot = sanitizePausedWorkList(c.prev_snapshot, { keepPendingSnapshot: false });
    } else {
      delete c.prev_snapshot;
    }
    return c;
  });
}

export function applyPausedWorkOps({
  baseList = [],
  baseSeq = 0,
  snapshotPausedSeq = 0,
  ops = [],
  validMemoIds = null,
  atMs = Date.now(),
  atText = '',
  keepPendingSnapshot = true,
} = {}) {
  let seq = Math.max(Number.isInteger(baseSeq) ? baseSeq : 0, Number.isInteger(snapshotPausedSeq) ? snapshotPausedSeq : 0);
  const list = sanitizePausedWorkList(baseList, { keepPendingSnapshot });
  const opList = Array.isArray(ops) ? ops : [];

  for (const op of opList) {
    if (!isObj(op)) continue;
    const act = str(op.do).toLowerCase();
    const id = str(op.id).toLowerCase();
    if (act === 'resume' || act === 'drop') {
      if (!id) continue;
      const idx = list.findIndex((it) => it?.id === id);
      if (idx < 0) continue;
      if (Number.isInteger(list[idx]?.updated_seq) && list[idx].updated_seq > snapshotPausedSeq) {
        continue;
      }
      list.splice(idx, 1);
      continue;
    }
    if (act === 'pause') {
      const basedOn = Array.isArray(op.based_on)
        ? op.based_on.filter((mid) => !validMemoIds || validMemoIds.has(mid))
        : [];
      let idx = id ? list.findIndex((it) => it?.id === id) : -1;
      if (idx >= 0 && Number.isInteger(list[idx]?.updated_seq) && list[idx].updated_seq > snapshotPausedSeq) {
        if (str(op.title) && sameWords(list[idx].title) !== sameWords(op.title)) {
          idx = -1;
        } else {
          continue;
        }
      }
      if (idx >= 0) {
        const prev = list[idx];
        const title = str(op.title) || str(prev.title);
        if (!title) continue;
        const progress = op.progress !== undefined ? str(op.progress) : str(prev.progress);
        const why = op.why !== undefined ? str(op.why) : str(prev.why);
        const next = op.next !== undefined ? str(op.next) : str(prev.next);
        const effBased = op.based_on !== undefined ? basedOn : (Array.isArray(prev.based_on) ? prev.based_on : []);
        list[idx] = {
          id: prev.id,
          title,
          ...(progress ? { progress } : {}),
          ...(why ? { why } : {}),
          ...(next ? { next } : {}),
          ...(effBased.length ? { based_on: effBased } : {}),
          auto: false,
          at_ms: atMs,
          at_text: atText || prev.at_text || '',
          updated_seq: ++seq,
        };
      } else {
        const title = str(op.title);
        if (!title) continue;
        if (list.length >= MAX_PAUSED_WORK) {
          let evictIdx = -1;
          let minAutoSeq = Infinity;
          for (let i = 0; i < list.length; i++) {
            const itemSeq = Number.isInteger(list[i]?.updated_seq) ? list[i].updated_seq : 0;
            if (list[i]?.auto && itemSeq <= snapshotPausedSeq && itemSeq < minAutoSeq) {
              minAutoSeq = itemSeq;
              evictIdx = i;
            }
          }
          if (evictIdx < 0) continue;
          list.splice(evictIdx, 1);
        }
        const newId = (id && /^p[1-9]\d*$/.test(id) && !list.some((it) => it?.id === id)) ? id : nextFreePausedId(list);
        const progress = str(op.progress);
        const why = str(op.why);
        const next = str(op.next);
        list.push({
          id: newId,
          title,
          ...(progress ? { progress } : {}),
          ...(why ? { why } : {}),
          ...(next ? { next } : {}),
          ...(basedOn.length ? { based_on: basedOn } : {}),
          auto: false,
          at_ms: atMs,
          at_text: atText,
          updated_seq: ++seq,
        });
      }
    }
  }

  if (keepPendingSnapshot && opList.length) {
    for (const it of list) {
      if (Number.isInteger(it?.pending_report) && Array.isArray(it?.prev_snapshot)) {
        const snapRes = applyPausedWorkOps({
          baseList: it.prev_snapshot,
          baseSeq: seq,
          snapshotPausedSeq,
          ops: opList,
          validMemoIds,
          atMs,
          atText,
          keepPendingSnapshot: false,
        });
        it.prev_snapshot = snapRes.pausedWork;
        if (snapRes.pausedSeq > seq) seq = snapRes.pausedSeq;
      }
    }
  }

  return { pausedSeq: seq, pausedWork: list.slice(0, MAX_PAUSED_WORK) };
}

export function createStrategyStore({ root }) {
  const pendingObs = new Map();
  const dirtyPending = new Set();
  const unverifiedWatchFilter = new Set();
  const unflushedPending = new Map();
  const activeTakenSeq = new Map();
  const pendingSettleFlush = new Map();

  const memberDir = (world, member) => path.join(root, world, member);
  const statePath = (world, member) => path.join(memberDir(world, member), STATE_FILE);
  const sessionPath = (world, member) => path.join(memberDir(world, member), SESSION_FILE);
  const memosPath = (world, member) => path.join(memberDir(world, member), MEMOS_FILE);
  const historyPath = (world, member) => path.join(memberDir(world, member), HISTORY_FILE);
  const pendingPath = (world, member) => path.join(memberDir(world, member), PENDING_FILE);

  function ensureDurableState(world, member) {
    const res = ensureDurableStateAt(root, world, member);
    if (!res.ok || !res.state) return res;
    const pk = `${world}/${member}`;
    const deferred = pendingSettleFlush.get(pk);
    if (!deferred) return res;
    const hasMatchingPending = Array.isArray(res.state.paused_work)
      && res.state.paused_work.some((it) => it?.pending_report === deferred.pendingReport);
    if (!hasMatchingPending) {
      pendingSettleFlush.delete(pk);
      return res;
    }
    const flushedState = {
      ...res.state,
      v: 1,
      rev: Number.isInteger(res.state.rev) ? res.state.rev : 0,
      paused_seq: Math.max(Number.isInteger(res.state.paused_seq) ? res.state.paused_seq : 0, deferred.pausedSeq),
      paused_work: sanitizePausedWorkList(deferred.pausedWork, { keepPendingSnapshot: true }),
    };
    try {
      atomicWrite(statePath(world, member), `${JSON.stringify(flushedState, null, 1)}\n`);
      pendingSettleFlush.delete(pk);
    } catch { /* keep deferred settlement in memory until state file is writable */ }
    return { ...res, state: flushedState };
  }

  function readSession(world, member) {
    if (!root || !WORLD_RE.test(String(world || '')) || !str(member)) {
      return { ok: true, session: null, sessionCorruptRecovered: false };
    }
    return readSessionFile(sessionPath(world, member));
  }

  function pushIntoObs(obs, itemsObj, minFoldSeq = 0) {
    let dirty = false;
    const pushSeq = (arr, items, cap = 120) => {
      for (const raw of items || []) {
        const isEntryObj = isObj(raw);
        const s = str(isEntryObj ? raw.text : raw);
        if (!s) continue;
        const atSec = isEntryObj && Number.isSafeInteger(raw.atSec) && raw.atSec > 0 ? raw.atSec : 0;
        const hostToken = isEntryObj && atSec > 0 && typeof raw.hostToken === 'string' && str(raw.hostToken) ? str(raw.hostToken) : '';
        const idx = arr.findIndex((e) => e.text === s && e.seq > minFoldSeq);
        if (idx >= 0) {
          const [existing] = arr.splice(idx, 1);
          existing.count = (existing.count || 1) + 1;
          existing.seq = ++obs.nextSeq;
          if (atSec > 0 && atSec >= (existing.atSec || 0)) {
            existing.atSec = atSec;
            if (hostToken) existing.hostToken = hostToken;
          }
          arr.push(existing);
          dirty = true;
          continue;
        }
        arr.push({
          seq: ++obs.nextSeq,
          text: s,
          count: 1,
          ...(atSec > 0 ? { atSec } : {}),
          ...(hostToken ? { hostToken } : {}),
        });
        if (arr.length > cap) arr.shift();
        dirty = true;
      }
    };
    const pushWatchEvents = (arr, items) => {
      for (const raw of items || []) {
        const ev = normalizeWatchEventBucket(raw, null);
        if (!ev) continue;
        const idx = arr.findIndex((e) => e.memoId === ev.memoId && e.seq > minFoldSeq);
        if (idx >= 0) {
          const [existing] = arr.splice(idx, 1);
          mergeWatchEventBucket(existing, ev);
          existing.seq = ++obs.nextSeq;
          arr.push(existing);
          dirty = true;
          continue;
        }
        arr.push({
          ...ev,
          seq: ++obs.nextSeq,
        });
        dirty = true;
      }
    };
    if (!Array.isArray(obs.watchEvents)) obs.watchEvents = [];
    pushSeq(obs.hostSpeech, itemsObj.hostSpeech, 120);
    pushSeq(obs.hostRawTexts, itemsObj.hostRawTexts, 120);
    pushSeq(obs.rejectedPlans, itemsObj.rejectedPlans, 120);
    pushSeq(obs.blockedRecalls, itemsObj.blockedRecalls, 120);
    pushWatchEvents(obs.watchEvents, itemsObj.watchEvents);
    return dirty;
  }

  function writeObsToDisk(file, obs) {
    const hasAny = obs && (
      obs.hostSpeech.length || obs.hostRawTexts.length || obs.rejectedPlans.length
      || obs.blockedRecalls.length || (Array.isArray(obs.watchEvents) && obs.watchEvents.length)
    );
    if (!hasAny) {
      if (fs.existsSync(file)) fs.rmSync(file);
      return;
    }
    atomicWrite(file, `${JSON.stringify(obs, null, 1)}\n`);
  }

  function filterConsumedWatchEvents(world, member, obs) {
    if (!obs || !Array.isArray(obs.watchEvents)) return { obs, verified: true };
    const ens = ensureDurableState(world, member);
    // An empty snapshot is safe to deliver, but its nextSeq must be checked again before reuse.
    if (!ens.ok) return { obs, verified: obs.watchEvents.length === 0, seqUnverified: true };
    const cwp = normalizeConsumedWatchPending(ens.state?.consumed_watch_pending);
    if (!cwp || cwp.epoch !== (typeof obs.epoch === 'string' ? obs.epoch : '')) {
      return { obs, verified: true };
    }
    // A crash can leave STATE_FILE ahead of PENDING_FILE, even when no watch buckets remain.
    const nextSeq = Math.max(obs.nextSeq, cwp.seq);
    const watchEvents = obs.watchEvents.filter((e) => e.seq > cwp.seq);
    if (nextSeq === obs.nextSeq && watchEvents.length === obs.watchEvents.length) return { obs, verified: true };
    return { obs: { ...obs, nextSeq, watchEvents }, verified: true };
  }

  function bufferUnflushed(pk, {
    hostSpeech = [], hostRawTexts = [], rejectedPlans = [], blockedRecalls = [], watchEvents = [],
  } = {}) {
    if (!hostSpeech.length && !hostRawTexts.length && !rejectedPlans.length && !blockedRecalls.length && !watchEvents.length) return;
    const batches = unflushedPending.get(pk) || [];
    batches.push({
      hostSpeech: [...hostSpeech],
      hostRawTexts: [...hostRawTexts],
      rejectedPlans: [...rejectedPlans],
      blockedRecalls: [...blockedRecalls],
      watchEvents: [...watchEvents],
    });
    unflushedPending.set(pk, batches);
  }

  function loadPendingObsDetailed(world, member, { flushDirty = true } = {}) {
    const pk = `${world}/${member}`;
    const pFile = pendingPath(world, member);
    if (pendingObs.has(pk)) {
      let cached = pendingObs.get(pk);
      let verified = !unverifiedWatchFilter.has(pk);
      if (!verified) {
        const fRes = filterConsumedWatchEvents(world, member, cached);
        if (fRes.verified && !fRes.seqUnverified) {
          verified = true;
          unverifiedWatchFilter.delete(pk);
          if (fRes.obs !== cached) {
            cached = fRes.obs;
            pendingObs.set(pk, cached);
            dirtyPending.add(pk);
          }
        }
      }
      const coldBatches = unflushedPending.get(pk);
      if (coldBatches?.length) {
        const merged = structuredClone(cached);
        const minFold = verified ? (activeTakenSeq.get(pk) || 0) : Math.max(activeTakenSeq.get(pk) || 0, merged.nextSeq);
        let dirty = false;
        for (const batch of coldBatches) {
          dirty = pushIntoObs(merged, batch, minFold) || dirty;
        }
        unflushedPending.delete(pk);
        if (dirty) {
          cached = merged;
          pendingObs.set(pk, cached);
          dirtyPending.add(pk);
          if (!verified) unverifiedWatchFilter.add(pk);
        }
      }
      if (dirtyPending.has(pk)) {
        if (!flushDirty) {
          return { ok: true, obs: cached, writeDeferred: true, watchFilterVerified: verified };
        }
        try {
          writeObsToDisk(pFile, cached);
          dirtyPending.delete(pk);
          if (!verified) {
            pendingObs.delete(pk);
            unverifiedWatchFilter.delete(pk);
          }
          return { ok: true, obs: cached, watchFilterVerified: verified };
        } catch {
          return { ok: true, obs: cached, writeDeferred: true, watchFilterVerified: verified };
        }
      }
      return { ok: true, obs: cached, watchFilterVerified: verified };
    }
    const pRes = readJsonDetailed(pFile);
    if (pRes.kind === 'io_error') {
      return { ok: false, error: 'store_read', detail: `${PENDING_FILE}: ${pRes.code}` };
    }
    if (pRes.kind === 'corrupt') {
      return { ok: false, error: 'store_read', detail: `${PENDING_FILE}: corrupt (${pRes.detail})` };
    }
    const disk = pRes.kind === 'ok' ? pRes.value : null;
    const epoch = disk ? (typeof disk.epoch === 'string' ? disk.epoch : '') : crypto.randomUUID();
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
          const atSec = Number.isSafeInteger(it.atSec) && it.atSec > 0 ? it.atSec : 0;
          const hostToken = atSec > 0 && typeof it.hostToken === 'string' && str(it.hostToken) ? str(it.hostToken) : '';
          out.push({
            seq,
            text: str(it.text),
            count: Math.max(1, Number(it.count) || 1),
            ...(atSec > 0 ? { atSec } : {}),
            ...(hostToken ? { hostToken } : {}),
          });
        }
      }
      return out;
    };
    const normWatchEvents = (arr) => {
      if (!Array.isArray(arr)) return [];
      const out = [];
      for (const it of arr) {
        const norm = normalizeWatchEventBucket(it, () => ++nextSeq);
        if (!norm) continue;
        if (norm.seq > nextSeq) nextSeq = norm.seq;
        out.push(norm);
      }
      return out;
    };
    const rawObs = {
      epoch,
      nextSeq,
      hostSpeech: normList(disk?.hostSpeech),
      hostRawTexts: normList(disk?.hostRawTexts),
      rejectedPlans: normList(disk?.rejectedPlans),
      blockedRecalls: normList(disk?.blockedRecalls),
      watchEvents: normWatchEvents(disk?.watchEvents),
    };
    rawObs.nextSeq = nextSeq;
    const fRes = filterConsumedWatchEvents(world, member, rawObs);
    const baseObs = fRes.obs;
    const verified = fRes.verified && !fRes.seqUnverified;
    const bufferedBatches = unflushedPending.get(pk);
    if (bufferedBatches?.length) {
      const merged = structuredClone(baseObs);
      const minFold = verified ? (activeTakenSeq.get(pk) || 0) : Math.max(activeTakenSeq.get(pk) || 0, merged.nextSeq);
      let dirty = false;
      for (const batch of bufferedBatches) {
        dirty = pushIntoObs(merged, batch, minFold) || dirty;
      }
      unflushedPending.delete(pk);
      if (dirty) {
        if (!flushDirty) {
          pendingObs.set(pk, merged);
          dirtyPending.add(pk);
          if (!verified) unverifiedWatchFilter.add(pk);
          return { ok: true, obs: merged, writeDeferred: true, watchFilterVerified: verified };
        }
        try {
          writeObsToDisk(pFile, merged);
          dirtyPending.delete(pk);
          if (verified) {
            pendingObs.set(pk, merged);
            unverifiedWatchFilter.delete(pk);
          }
          return { ok: true, obs: merged, watchFilterVerified: verified };
        } catch {
          pendingObs.set(pk, merged);
          dirtyPending.add(pk);
          if (!verified) unverifiedWatchFilter.add(pk);
          return { ok: true, obs: merged, writeDeferred: true, watchFilterVerified: verified };
        }
      }
    }
    if (verified) {
      pendingObs.set(pk, baseObs);
      unverifiedWatchFilter.delete(pk);
    }
    return { ok: true, obs: baseObs, watchFilterVerified: verified };
  }

  function loadPendingObs(world, member) {
    const res = loadPendingObsDetailed(world, member);
    return res.ok ? res.obs : { epoch: '', nextSeq: 0, hostSpeech: [], hostRawTexts: [], rejectedPlans: [], blockedRecalls: [], watchEvents: [] };
  }

  function loadForRefresh(world, member) {
    const ens = ensureDurableState(world, member);
    if (!ens.ok) return ens;
    const sessRes = readSession(world, member);
    if (!sessRes.ok) return sessRes;
    const memosRes = readJsonlSafe(memosPath(world, member));
    if (!memosRes.ok) return memosRes;
    const histRes = readJsonlSafe(historyPath(world, member));
    if (!histRes.ok) return histRes;
    const pendRes = loadPendingObsDetailed(world, member);
    if (!pendRes.ok) return pendRes;

    const allowDiskMaxRev = Boolean(ens.allowDiskMaxRev && !ens.sessionCorruptRecovered && !sessRes.sessionCorruptRecovered);
    const resolved = resolveCommittedLedgers(ens.state, memosRes.rows, histRes.rows, { allowDiskMaxRev });
    return {
      ok: true,
      state: ens.state,
      session: sessRes.session,
      sessionCorruptRecovered: Boolean(ens.sessionCorruptRecovered || sessRes.sessionCorruptRecovered),
      committedRev: resolved.committedRev,
      memos: resolved.memos,
      history: resolved.history,
      hadUncommittedMemos: resolved.hadUncommittedMemos,
      hadUncommittedHistory: resolved.hadUncommittedHistory,
      hadCorruptMemos: memosRes.hadCorruptLine,
      hadCorruptHistory: histRes.hadCorruptLine,
    };
  }

  function readCommittedMemos(world, member) {
    if (!WORLD_RE.test(String(world || ''))) return [];
    const ens = ensureDurableState(world, member);
    if (!ens.ok) return [];
    const memosRes = readJsonlSafe(memosPath(world, member));
    if (!memosRes.ok) return [];
    if (Number.isInteger(ens.state?.rev)) {
      return resolveCommittedLedgers(ens.state, memosRes.rows, [], { allowDiskMaxRev: false }).memos;
    }
    if (!ens.allowDiskMaxRev) {
      return resolveCommittedLedgers(ens.state, memosRes.rows, [], { allowDiskMaxRev: false }).memos;
    }
    const histRes = readJsonlSafe(historyPath(world, member));
    return resolveCommittedLedgers(ens.state, memosRes.rows, histRes.ok ? histRes.rows : [], { allowDiskMaxRev: true }).memos;
  }

  // Persists force_fresh_next on SESSION_FILE without dropping existing session fields, after ensuring STATE_FILE.
  function writePreResumeGuard(world, member, fallbackSession = null) {
    const ens = ensureDurableState(world, member);
    if (!ens.ok) return { ok: false, error: ens.error || 'store_read', detail: ens.detail };
    const sessRes = readSession(world, member);
    if (!sessRes.ok) return { ok: false, error: sessRes.error || 'store_read', detail: sessRes.detail };
    const baseSess = sessRes.session || fallbackSession;
    if (!baseSess) return { ok: true };
    if (baseSess.force_fresh_next === true && sessRes.session?.force_fresh_next === true) return { ok: true };
    try {
      atomicWrite(sessionPath(world, member), `${JSON.stringify({ ...baseSess, force_fresh_next: true }, null, 1)}\n`);
      return { ok: true };
    } catch (e) {
      return { ok: false, error: 'session_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  // Appends pending observations with fixed monotonic seq values; separates new entries from unverified pre-crash watch buckets.
  function appendPendingObs(world, member, {
    hostSpeech = [], hostRawTexts = [], rejectedPlans = [], blockedRecalls = [], watchEvents = [],
  } = {}) {
    const pk = `${world}/${member}`;
    const incoming = { hostSpeech, hostRawTexts, rejectedPlans, blockedRecalls, watchEvents };
    const loaded = loadPendingObsDetailed(world, member, { flushDirty: false });
    if (!loaded.ok) {
      bufferUnflushed(pk, incoming);
      return false;
    }
    const obs = loaded.obs;
    const verified = loaded.watchFilterVerified !== false;
    const baseTaken = activeTakenSeq.get(pk) || 0;
    const minFoldSeq = verified ? baseTaken : Math.max(baseTaken, obs.nextSeq);
    const nextObs = structuredClone(obs);
    const dirty = pushIntoObs(nextObs, incoming, minFoldSeq);
    if (!dirty && !dirtyPending.has(pk)) return true;
    try {
      writeObsToDisk(pendingPath(world, member), nextObs);
      dirtyPending.delete(pk);
      if (verified) {
        pendingObs.set(pk, nextObs);
        unverifiedWatchFilter.delete(pk);
      } else {
        pendingObs.delete(pk);
        unverifiedWatchFilter.delete(pk);
      }
      return true;
    } catch {
      pendingObs.set(pk, nextObs);
      dirtyPending.add(pk);
      if (!verified) unverifiedWatchFilter.add(pk);
      return false;
    }
  }

  function buildConsumedPendingObs(obs, takenMaxSeq) {
    if (!obs || !Number.isInteger(takenMaxSeq) || takenMaxSeq <= 0) return null;
    const keepAfter = (arr) => (Array.isArray(arr) ? arr.filter((e) => e.seq > takenMaxSeq) : []);
    return {
      epoch: typeof obs.epoch === 'string' ? obs.epoch : '',
      nextSeq: obs.nextSeq,
      hostSpeech: keepAfter(obs.hostSpeech),
      hostRawTexts: keepAfter(obs.hostRawTexts),
      rejectedPlans: keepAfter(obs.rejectedPlans),
      blockedRecalls: keepAfter(obs.blockedRecalls),
      watchEvents: keepAfter(obs.watchEvents),
    };
  }

  function consumePendingObs(world, member, takenMaxSeq) {
    if (!Number.isInteger(takenMaxSeq) || takenMaxSeq <= 0) return { ok: true };
    const pk = `${world}/${member}`;
    const loaded = loadPendingObsDetailed(world, member, { flushDirty: false });
    if (!loaded.ok) return loaded;
    const nextObs = buildConsumedPendingObs(loaded.obs, takenMaxSeq);
    try {
      writeObsToDisk(pendingPath(world, member), nextObs);
      dirtyPending.delete(pk);
      if (loaded.watchFilterVerified !== false || !nextObs.watchEvents.length) {
        pendingObs.set(pk, nextObs);
        unverifiedWatchFilter.delete(pk);
      } else {
        pendingObs.delete(pk);
        unverifiedWatchFilter.delete(pk);
      }
      return { ok: true };
    } catch (e) {
      return { ok: false, error: 'session_write', detail: `${PENDING_FILE}: ${String(e?.message || e).slice(0, 140)}` };
    }
  }

  function takePendingSnapshot(world, member) {
    const pk = `${world}/${member}`;
    const res = loadPendingObsDetailed(world, member);
    if (!res.ok) return { ok: false, error: res.error, detail: res.detail, obsNow: loadPendingObs(world, member), takenMaxSeq: 0 };
    const filtered = filterConsumedWatchEvents(world, member, res.obs);
    if (!filtered.verified) {
      return {
        ok: false, error: 'store_read', detail: `${STATE_FILE}: watch_filter_unverified`,
        obsNow: filtered.obs, takenMaxSeq: 0,
      };
    }
    const obsNow = filtered.obs;
    const takenMaxSeq = obsNow.nextSeq;
    activeTakenSeq.set(pk, takenMaxSeq);
    return { ok: true, obsNow, takenMaxSeq };
  }

  function releasePendingSnapshot(world, member) {
    activeTakenSeq.delete(`${world}/${member}`);
  }

  // Commits memos -> history -> STATE_FILE -> SESSION_FILE -> PENDING_FILE with reverse byte rollback across all modified files.
  function commitTurn(world, member, {
    memos = [],
    newMemoLines = [],
    rewriteMemos = false,
    hadUncommittedMemos = false,
    hadCorruptMemos = false,
    history = [],
    newHistLine = '',
    rewriteHistory = false,
    hadUncommittedHistory = false,
    hadCorruptHistory = false,
    nextStateFields = {},
    pausedOps = [],
    snapshotPausedSeq = 0,
    validMemoIds = null,
    atMs = Date.now(),
    atText = '',
    nextSession = {},
    cliDirty = false,
    takenMaxSeq = 0,
    lastingChanged = false,
    lastingFilePath = '',
    prevLastingBuf = null,
  } = {}) {
    const pk = `${world}/${member}`;
    const dir = memberDir(world, member);
    const mFilePath = memosPath(world, member);
    const hFilePath = historyPath(world, member);
    const stFilePath = statePath(world, member);
    const sFilePath = sessionPath(world, member);
    const pFilePath = pendingPath(world, member);

    let prevMemosBuf = null;
    let prevHistBuf = null;
    let prevStateBuf = null;
    let prevSessBuf = null;
    let prevPendingBuf = null;
    let wroteMemos = false;
    let wroteHist = false;
    let wroteState = false;
    let wroteSess = false;
    let wrotePending = false;
    let errKind = 'session_write';

    const rollbackLasting = () => {
      if (!lastingChanged || !lastingFilePath) return;
      try {
        if (prevLastingBuf === null) { if (fs.existsSync(lastingFilePath)) fs.rmSync(lastingFilePath, { force: true }); }
        else atomicWrite(lastingFilePath, prevLastingBuf.toString('utf8'));
      } catch { /* best-effort rollback */ }
    };

    try {
      const ens = ensureDurableState(world, member);
      if (!ens.ok) {
        errKind = ens.error || 'store_read';
        throw new Error(ens.detail || errKind);
      }

      const needPendingUpdate = Number.isInteger(takenMaxSeq) && takenMaxSeq > 0;
      let nextPendingObs = null;
      let pendObsSnapshot = null;
      if (needPendingUpdate) {
        const pendLoaded = loadPendingObsDetailed(world, member, { flushDirty: false });
        if (!pendLoaded.ok) {
          errKind = pendLoaded.error || 'store_read';
          throw new Error(pendLoaded.detail || errKind);
        }
        pendObsSnapshot = pendLoaded.obs;
        nextPendingObs = buildConsumedPendingObs(pendLoaded.obs, takenMaxSeq);
      }

      try {
        prevMemosBuf = fs.existsSync(mFilePath) ? fs.readFileSync(mFilePath) : null;
        prevHistBuf = fs.existsSync(hFilePath) ? fs.readFileSync(hFilePath) : null;
        prevStateBuf = fs.existsSync(stFilePath) ? fs.readFileSync(stFilePath) : null;
        prevSessBuf = fs.existsSync(sFilePath) ? fs.readFileSync(sFilePath) : null;
        if (needPendingUpdate) prevPendingBuf = fs.existsSync(pFilePath) ? fs.readFileSync(pFilePath) : null;
      } catch (readErr) {
        errKind = 'store_read';
        throw readErr;
      }

      const diskState = ens.state;
      const mergedPaused = applyPausedWorkOps({
        baseList: Array.isArray(diskState?.paused_work) ? diskState.paused_work : [],
        baseSeq: Number.isInteger(diskState?.paused_seq) ? diskState.paused_seq : 0,
        snapshotPausedSeq,
        ops: pausedOps,
        validMemoIds,
        atMs,
        atText,
        keepPendingSnapshot: true,
      });

      const prevConsumedWatch = normalizeConsumedWatchPending(diskState?.consumed_watch_pending);
      const nextConsumedWatch = (needPendingUpdate && pendObsSnapshot)
        ? { epoch: typeof pendObsSnapshot.epoch === 'string' ? pendObsSnapshot.epoch : '', seq: takenMaxSeq }
        : prevConsumedWatch;

      const stateDoc = {
        v: 1,
        ...nextStateFields,
        ...(nextConsumedWatch ? { consumed_watch_pending: nextConsumedWatch } : {}),
        paused_seq: mergedPaused.pausedSeq,
        paused_work: mergedPaused.pausedWork,
      };
      if ('farm_out' in stateDoc) delete stateDoc.farm_out;
      if ('hub_out' in stateDoc) stateDoc.hub_out = serializeHubOutField(stateDoc.hub_out);
      if ('open_orders' in stateDoc) stateDoc.open_orders = normalizeOpenOrders(stateDoc.open_orders);
      if ('retreat_out' in stateDoc) {
        const normRetreat = normalizeRetreatOut(stateDoc.retreat_out);
        if (normRetreat) stateDoc.retreat_out = normRetreat;
        else delete stateDoc.retreat_out;
      }
      if ('retreat_zero_cleared' in stateDoc) {
        const normZc = normalizeRetreatZeroCleared(stateDoc.retreat_zero_cleared);
        if (normZc) stateDoc.retreat_zero_cleared = normZc;
        else delete stateDoc.retreat_zero_cleared;
      }

      const sessionDoc = {
        ...nextSession,
        v: 1,
        rev: stateDoc.rev,
        ...(cliDirty ? { force_fresh_next: true } : {}),
      };
      if (!cliDirty && 'force_fresh_next' in sessionDoc) {
        delete sessionDoc.force_fresh_next;
      }

      fs.mkdirSync(dir, { recursive: true });
      if (rewriteMemos || hadUncommittedMemos || hadCorruptMemos) {
        wroteMemos = true;
        const mBody = memos.length ? `${memos.map((row) => JSON.stringify(row)).join('\n')}\n` : '';
        if (mBody) {
          if (!atomicWrite(mFilePath, mBody)) throw new Error('memos_write_failed');
        } else if (fs.existsSync(mFilePath)) {
          fs.rmSync(mFilePath, { force: true });
        }
      } else if (newMemoLines.length) {
        wroteMemos = true;
        fs.appendFileSync(mFilePath, `${newMemoLines.join('\n')}\n`, 'utf8');
      }

      if (rewriteHistory || hadUncommittedHistory || hadCorruptHistory) {
        wroteHist = true;
        const hBody = history.length ? `${history.map((h) => JSON.stringify(h)).join('\n')}\n` : '';
        if (hBody) {
          if (!atomicWrite(hFilePath, hBody)) throw new Error('history_write_failed');
        } else if (fs.existsSync(hFilePath)) {
          fs.rmSync(hFilePath, { force: true });
        }
      } else if (newHistLine) {
        wroteHist = true;
        fs.appendFileSync(hFilePath, `${newHistLine}\n`, 'utf8');
      }

      wroteState = true;
      if (!atomicWrite(stFilePath, `${JSON.stringify(stateDoc, null, 1)}\n`)) {
        throw new Error('state_write_failed');
      }
      wroteSess = true;
      if (!atomicWrite(sFilePath, `${JSON.stringify(sessionDoc, null, 1)}\n`)) {
        throw new Error('session_write_failed');
      }

      if (needPendingUpdate && nextPendingObs) {
        wrotePending = true;
        writeObsToDisk(pFilePath, nextPendingObs);
        dirtyPending.delete(pk);
        unverifiedWatchFilter.delete(pk);
        pendingObs.set(pk, nextPendingObs);
      }

      return { ok: true, state: stateDoc, session: sessionDoc };
    } catch (e) {
      if (wrotePending) {
        try {
          if (prevPendingBuf === null) { if (fs.existsSync(pFilePath)) fs.rmSync(pFilePath, { force: true }); }
          else atomicWrite(pFilePath, prevPendingBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      if (wroteSess) {
        try {
          if (prevSessBuf === null) { if (fs.existsSync(sFilePath)) fs.rmSync(sFilePath, { force: true }); }
          else atomicWrite(sFilePath, prevSessBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      if (wroteState) {
        try {
          if (prevStateBuf === null) { if (fs.existsSync(stFilePath)) fs.rmSync(stFilePath, { force: true }); }
          else atomicWrite(stFilePath, prevStateBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      if (wroteHist) {
        try {
          if (prevHistBuf === null) { if (fs.existsSync(hFilePath)) fs.rmSync(hFilePath, { force: true }); }
          else atomicWrite(hFilePath, prevHistBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      if (wroteMemos) {
        try {
          if (prevMemosBuf === null) { if (fs.existsSync(mFilePath)) fs.rmSync(mFilePath, { force: true }); }
          else atomicWrite(mFilePath, prevMemosBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      rollbackLasting();
      return { ok: false, error: errKind, detail: String(e?.message || e).slice(0, 200) };
    }
  }

  // Settles any pending_report auto-bookmark against C# timeline and plan_result outcomes on the next /v1/plan call.
  function settleAutoBookmark(world, member, { report = null, curJoinSess = '', curSessionEndId = null, planResult = null } = {}) {
    const ens = ensureDurableState(world, member);
    if (!ens.ok || !ens.state) return ens;
    const pk = `${world}/${member}`;
    const curList = Array.isArray(ens.state.paused_work) ? ens.state.paused_work : [];
    const pendingIdx = curList.findIndex((it) => Number.isInteger(it?.pending_report));
    if (pendingIdx < 0) return ens;

    const bm = curList[pendingIdx];
    const joinBoundaryCrossed = Boolean(
      (bm.join_sess && curJoinSess && bm.join_sess !== curJoinSess)
      || (Number.isInteger(bm.session_end_id) && Number.isInteger(curSessionEndId) && curSessionEndId > bm.session_end_id),
    );

    let nextList;
    if (joinBoundaryCrossed) {
      nextList = curList.map((it) => {
        if (!Number.isInteger(it?.pending_report)) return it;
        const clean = { ...it };
        delete clean.pending_report;
        delete clean.prev_snapshot;
        delete clean.join_sess;
        delete clean.session_end_id;
        return clean;
      });
    } else {
      const stl = settlePendingDecision({ reportId: bm.pending_report }, report);
      const noStepsTaken = stl.status === 'partial_rejected' && String(stl.detail || '').includes('계획을 받지 않음');
      const tl = Array.isArray(report?.timeline) ? report.timeline : [];
      const myDec = tl.find((ev) => ev?.kind === 'my_decision' && ev.report === bm.pending_report);
      const tlDec = str(myDec?.decision).toLowerCase();
      const prRes = planResult ? str(planResult.result ?? planResult.d?.result).toLowerCase() : '';
      const prDec = planResult ? str(planResult.decision ?? planResult.d?.decision).toLowerCase() : '';
      const downgradedOrUnchanged = Boolean(
        (tlDec && NON_SWITCHING_DECISIONS.has(tlDec))
        || (planResult && (prRes !== 'accepted' || NON_SWITCHING_DECISIONS.has(prDec))),
      );
      const applied = !downgradedOrUnchanged
        && (stl.status === 'applied' || stl.status === 'plan_dropped' || (stl.status === 'partial_rejected' && !noStepsTaken));
      if (applied) {
        nextList = curList.map((it) => {
          if (it?.pending_report !== bm.pending_report) return it;
          const clean = { ...it };
          delete clean.pending_report;
          delete clean.prev_snapshot;
          delete clean.join_sess;
          delete clean.session_end_id;
          return clean;
        });
      } else {
        nextList = Array.isArray(bm.prev_snapshot)
          ? sanitizePausedWorkList(bm.prev_snapshot, { keepPendingSnapshot: false })
          : curList.filter((_, idx) => idx !== pendingIdx);
      }
    }

    const pausedSeq = Number.isInteger(ens.state.paused_seq) ? ens.state.paused_seq : 0;
    const pausedWork = nextList.slice(0, MAX_PAUSED_WORK);
    const nextState = {
      ...ens.state,
      v: 1,
      rev: Number.isInteger(ens.state.rev) ? ens.state.rev : 0,
      paused_seq: pausedSeq,
      paused_work: pausedWork,
    };
    try {
      atomicWrite(statePath(world, member), `${JSON.stringify(nextState, null, 1)}\n`);
      pendingSettleFlush.delete(pk);
      return { ok: true, state: nextState };
    } catch (e) {
      pendingSettleFlush.set(pk, { pendingReport: bm.pending_report, pausedSeq, pausedWork });
      return { ok: false, error: 'store_write', detail: String(e?.message || e).slice(0, 160), state: nextState };
    }
  }

  // Records an automatic bookmark on Surface autonomous -> host/coop switch, respecting the 4-slot manual cap.
  function recordAutoBookmark(world, member, {
    title = '',
    progress = '',
    next = '',
    why = '',
    goalSig = '',
    atMs = Date.now(),
    atText = '',
    pendingReport = null,
    joinSess = '',
    sessionEndId = null,
  } = {}) {
    const cleanTitle = str(title);
    if (!cleanTitle) return { ok: true, saved: false, reason: 'empty_title' };
    const ens = ensureDurableState(world, member);
    if (!ens.ok) return ens;

    const baseState = ens.state || { v: 1, rev: 0 };
    const curList = Array.isArray(baseState.paused_work) ? sanitizePausedWorkList(baseState.paused_work, { keepPendingSnapshot: false }) : [];
    if (curList.length >= MAX_PAUSED_WORK && curList.every((it) => !it?.auto)) {
      return { ok: true, saved: false, reason: 'manual_full', state: ens.state };
    }

    let pausedSeq = Number.isInteger(baseState.paused_seq) && baseState.paused_seq >= 0 ? baseState.paused_seq : 0;
    const prevSnapshot = sanitizePausedWorkList(curList, { keepPendingSnapshot: false });
    const nextList = sanitizePausedWorkList(curList, { keepPendingSnapshot: false });

    const matchIdx = nextList.findIndex((it) => (
      (goalSig && it?.goal_sig && it.goal_sig === goalSig)
      || (sameWords(it?.title) && sameWords(it?.title) === sameWords(cleanTitle))
    ));

    let targetId;
    let targetIdx = matchIdx;
    if (targetIdx >= 0) {
      targetId = nextList[targetIdx].id;
    } else if (nextList.length < MAX_PAUSED_WORK) {
      targetId = nextFreePausedId(nextList);
    } else {
      let oldestAutoIdx = -1;
      let minSeq = Infinity;
      for (let i = 0; i < nextList.length; i++) {
        if (nextList[i]?.auto) {
          const s = Number.isInteger(nextList[i].updated_seq) ? nextList[i].updated_seq : 0;
          if (s < minSeq) { minSeq = s; oldestAutoIdx = i; }
        }
      }
      if (oldestAutoIdx < 0) return { ok: true, saved: false, reason: 'manual_full', state: ens.state };
      targetIdx = oldestAutoIdx;
      targetId = nextList[oldestAutoIdx].id || nextFreePausedId(nextList);
    }

    const existingBasedOn = targetIdx >= 0 && matchIdx >= 0 && Array.isArray(nextList[targetIdx]?.based_on)
      ? nextList[targetIdx].based_on
      : [];

    const entry = {
      id: targetId,
      title: cleanTitle,
      ...(str(progress) ? { progress: str(progress) } : {}),
      ...(str(why) ? { why: str(why) } : {}),
      ...(str(next) ? { next: str(next) } : {}),
      ...(existingBasedOn.length ? { based_on: existingBasedOn } : {}),
      ...(goalSig ? { goal_sig: goalSig } : {}),
      auto: true,
      at_ms: atMs,
      at_text: atText,
      updated_seq: ++pausedSeq,
      ...(Number.isInteger(pendingReport) ? {
        pending_report: pendingReport,
        prev_snapshot: prevSnapshot,
        ...(joinSess ? { join_sess: joinSess } : {}),
        ...(Number.isInteger(sessionEndId) ? { session_end_id: sessionEndId } : {}),
      } : {}),
    };

    if (targetIdx >= 0) nextList[targetIdx] = entry;
    else nextList.push(entry);

    const nextState = {
      ...baseState,
      v: 1,
      rev: Number.isInteger(baseState.rev) ? baseState.rev : 0,
      paused_seq: pausedSeq,
      paused_work: nextList.slice(0, MAX_PAUSED_WORK),
    };
    try {
      atomicWrite(statePath(world, member), `${JSON.stringify(nextState, null, 1)}\n`);
      return { ok: true, saved: true, entry, state: nextState };
    } catch (e) {
      return { ok: false, error: 'store_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  // Synchronizes mod-side death zero-clear into strategy-state.json idempotently.
  function syncRetreatDeathZeroClear(world, member, { applied = 0, zeroClearedAt = 0, clearedKeys = [] } = {}) {
    if (!WORLD_RE.test(String(world || '')) || !str(member)) return { ok: true, changed: false, state: null };
    if (!Number.isSafeInteger(zeroClearedAt) || zeroClearedAt <= 0) return { ok: true, changed: false, state: null };
    const ens = ensureDurableState(world, member);
    if (!ens.ok) return ens;
    const baseState = ens.state || { v: 1, rev: 0 };
    const curOut = normalizeRetreatOut(baseState.retreat_out);
    const curZc = normalizeRetreatZeroCleared(baseState.retreat_zero_cleared);

    let keys = Array.isArray(clearedKeys)
      ? [...new Set(clearedKeys.filter((k) => k === 'hp_pct' || k === 'hits'))]
      : [];
    if (!keys.length && curOut?.patch) {
      keys = ['hp_pct', 'hits'].filter((k) => curOut.patch[k] === 0);
    }
    if (!keys.length) keys = ['hp_pct', 'hits'];

    let changed = false;
    let nextZc = curZc;
    if (!curZc || zeroClearedAt > curZc.at) {
      nextZc = { at: zeroClearedAt, keys, seen_rev: 0 };
      changed = true;
    }

    let nextOut = curOut;
    const staleZeroOut = curOut && curOut.patch && (curOut.patch.hp_pct === 0 || curOut.patch.hits === 0)
      && ((Number.isSafeInteger(applied) && applied > 0 && curOut.at <= applied)
        || (Number.isSafeInteger(curOut.scene_at) && curOut.scene_at > 0 && curOut.scene_at <= zeroClearedAt)
        || (!curOut.scene_at && curOut.at <= zeroClearedAt));
    if (staleZeroOut) {
      const nextPatch = { ...curOut.patch };
      if (nextPatch.hp_pct === 0) delete nextPatch.hp_pct;
      if (nextPatch.hits === 0) delete nextPatch.hits;
      nextOut = {
        at: curOut.at,
        ...(curOut.scene_at ? { scene_at: curOut.scene_at } : {}),
        patch: Object.keys(nextPatch).length ? nextPatch : null,
      };
      changed = true;
    }

    if (!changed) return { ok: true, changed: false, state: ens.state };
    const nextState = {
      ...baseState,
      v: 1,
      rev: Number.isInteger(baseState.rev) ? baseState.rev : 0,
      ...(nextOut ? { retreat_out: nextOut } : {}),
      ...(nextZc ? { retreat_zero_cleared: nextZc } : {}),
    };
    try {
      atomicWrite(statePath(world, member), `${JSON.stringify(nextState, null, 1)}\n`);
      return { ok: true, changed: true, state: nextState };
    } catch (e) {
      return { ok: false, error: 'store_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  function clearHubOut(world, member, upToAt = 0) {
    const ens = ensureDurableState(world, member);
    if (!ens.ok || !ens.state) return ens;
    const curQueue = normalizeHubOutQueue(ens.state.hub_out);
    if (!curQueue.length) {
      if (ens.state.hub_out === null || !('hub_out' in ens.state)) {
        return { ok: true, cleared: false, state: ens.state };
      }
    }
    const remaining = Number.isSafeInteger(upToAt) && upToAt > 0
      ? curQueue.filter((it) => it.at > upToAt)
      : [];
    if (curQueue.length > 0 && remaining.length === curQueue.length) {
      return { ok: true, cleared: false, state: ens.state };
    }
    const nextState = {
      ...ens.state,
      v: 1,
      rev: Number.isInteger(ens.state.rev) ? ens.state.rev : 0,
      hub_out: remaining.length ? remaining : null,
    };
    delete nextState.farm_out;
    try {
      atomicWrite(statePath(world, member), `${JSON.stringify(nextState, null, 1)}\n`);
      return { ok: true, cleared: true, state: nextState };
    } catch (e) {
      return { ok: false, error: 'store_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  return {
    memberDir,
    statePath,
    sessionPath,
    memosPath,
    historyPath,
    pendingPath,
    ensureDurableState,
    readSession,
    loadForRefresh,
    readCommittedMemos,
    writePreResumeGuard,
    loadPendingObs,
    appendPendingObs,
    consumePendingObs,
    takePendingSnapshot,
    releasePendingSnapshot,
    commitTurn,
    clearHubOut,
    settleAutoBookmark,
    recordAutoBookmark,
    syncRetreatDeathZeroClear,
  };
}
