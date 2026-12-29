// hub-store.mjs — atomic per-world persistence for base hub state (hub-state.json),
// multi-turn session metadata (hub-session.json), inbox minFoldSeq protection, and host speech watermarks.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { atomicWrite, readJsonDetailed, readSessionFile } from './strategy-store.mjs';

export const HUB_STATE_FILE = 'hub-state.json';
export const HUB_SESSION_FILE = 'hub-session.json';
export const HUB_LOG_FILE = 'hub.jsonl';
export const MAX_HUB_INBOX = 32;
export const HOST_SPEECH_SKEW_SEC = 3;

const WORLD_RE = /^[0-9a-f]{32}$/;
const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');

export function shortHostHash(text) {
  const norm = String(text || '').replace(/\s+/g, ' ').trim();
  if (!norm) return '';
  return crypto.createHash('sha256').update(norm).digest('hex').slice(0, 8);
}

function collectHostTokenKeys(outSet, raw) {
  const s = str(String(raw ?? ''));
  if (!s) return;
  const body = /^\d+:.+$/.test(s) ? s.slice(s.indexOf(':') + 1) : s;
  for (const part of body.split('|')) {
    const p = part.trim();
    if (!p) continue;
    if (p.startsWith('text:')) {
      const rest = p.slice(5).trim();
      if (rest) outSet.add(rest);
    } else if (!p.startsWith('line:') && !/^[0-9a-f]{8}$/.test(p)) {
      outSet.add(`line:${p}`);
    } else {
      outSet.add(p);
    }
  }
}

export function makeHostToken(unix, keyOrHash, line = '') {
  const u = Number(unix) || 0;
  if (!Number.isSafeInteger(u) || u <= 0) return '';
  const keys = new Set();
  collectHostTokenKeys(keys, keyOrHash);
  collectHostTokenKeys(keys, line);
  if (!keys.size) return '';
  return `${u}:${[...keys].join('|')}`;
}

export function parseHostToken(rawTok, fallbackUnix = 0) {
  const s = str(String(rawTok ?? ''));
  if (!s) return null;
  let u = 0;
  let body = '';
  const m = /^(\d+):(.+)$/.exec(s);
  if (m) {
    u = Number(m[1]) || 0;
    body = m[2];
  } else if (Number.isSafeInteger(fallbackUnix) && fallbackUnix > 0) {
    u = fallbackUnix;
    body = s;
  }
  if (!Number.isSafeInteger(u) || u <= 0) return null;
  const keys = new Set();
  collectHostTokenKeys(keys, body);
  if (!keys.size) return null;
  const keyList = [...keys];
  return { unix: u, keys: keyList, raw: `${u}:${keyList.join('|')}` };
}

export function mergeHostTokens(unix, ...tokens) {
  const u = Number(unix) || 0;
  if (!Number.isSafeInteger(u) || u <= 0) return '';
  const keys = new Set();
  for (const t of tokens) collectHostTokenKeys(keys, t);
  if (!keys.size) return '';
  return `${u}:${[...keys].join('|')}`;
}

function filterWindowHostTokens(rawList, refUnix) {
  if (!(Number.isSafeInteger(refUnix) && refUnix > 0) || !Array.isArray(rawList)) return [];
  const byRaw = new Set();
  for (const x of rawList) {
    const parsed = parseHostToken(x, refUnix);
    if (parsed && Math.abs(parsed.unix - refUnix) <= HOST_SPEECH_SKEW_SEC) {
      byRaw.add(parsed.raw);
    }
  }
  return [...byRaw];
}

export function normalizeHubFarmOut(raw) {
  if (!isObj(raw)) return null;
  if (!Number.isSafeInteger(raw.at) || raw.at <= 0) return null;
  const why = str(raw.why).slice(0, 300);
  if (!why) return null;
  return { at: raw.at, why };
}

export function normalizeHubSkipRules(raw) {
  if (!Array.isArray(raw)) return [];
  const byItem = new Map();
  for (const r of raw) {
    if (!isObj(r)) continue;
    const item = str(r.item);
    const resumeBelow = r.resume_below;
    if (!item || !Number.isInteger(resumeBelow) || resumeBelow < 1) continue;
    const why = str(r.why).slice(0, 160);
    if (byItem.has(item)) byItem.delete(item);
    byItem.set(item, {
      item,
      resume_below: resumeBelow,
      ...(why ? { why } : {}),
    });
  }
  return [...byItem.values()];
}

export function normalizeHubReviewAt(raw) {
  if (!Array.isArray(raw)) return [];
  const byItem = new Map();
  for (const r of raw) {
    if (!isObj(r)) continue;
    const item = str(r.item);
    const at = r.at;
    if (!item || !Number.isInteger(at) || at < 1) continue;
    if (byItem.has(item)) byItem.delete(item);
    byItem.set(item, { item, at });
  }
  return [...byItem.values()];
}

function normalizeInbox(raw, seqSeed = 0) {
  if (!Array.isArray(raw)) return { inbox: [], maxSeq: seqSeed };
  let maxSeq = Number.isInteger(seqSeed) && seqSeed >= 0 ? seqSeed : 0;
  const out = [];
  for (const it of raw) {
    if (!isObj(it)) continue;
    const member = str(it.member);
    const why = str(it.why).slice(0, 300);
    if (!member || !why) continue;
    const seq = Number.isInteger(it.seq) && it.seq > 0 ? it.seq : ++maxSeq;
    if (seq > maxSeq) maxSeq = seq;
    const hostUnix = Number.isSafeInteger(it.host_unix) && it.host_unix > 0 ? it.host_unix : 0;
    const hostToken = str(it.host_token);
    const reqAt = Number.isSafeInteger(it.req_at) && it.req_at > 0 ? it.req_at : 0;
    const atMs = Number.isSafeInteger(it.at_ms) && it.at_ms > 0 ? it.at_ms : 0;
    out.push({
      seq,
      member,
      why,
      host_directed: it.host_directed === true,
      host_verified: it.host_verified === true,
      host_unix: hostUnix,
      ...(hostToken ? { host_token: hostToken } : {}),
      ...(reqAt > 0 ? { req_at: reqAt } : {}),
      at_ms: atMs,
    });
  }
  return { inbox: out.slice(-MAX_HUB_INBOX), maxSeq };
}

export function defaultHubState() {
  return {
    v: 1,
    rev: 0,
    keep_skip: false,
    summary: '',
    skip: [],
    released: [],
    review_at: [],
    review_fired: {},
    farm_out: null,
    inbox_seq: 0,
    inbox: [],
    drained_req_at: {},
    last_host_unix: 0,
    last_host_tokens: [],
    last_call_ms: 0,
    last_ok_ms: 0,
    last_snapshot: null,
  };
}

function normalizeHubStateDoc(raw) {
  const base = defaultHubState();
  if (!isObj(raw)) return base;
  const rev = Number.isInteger(raw.rev) && raw.rev >= 0 ? raw.rev : 0;
  const skip = normalizeHubSkipRules(raw.skip);
  const skipSet = new Set(skip.map((s) => s.item));
  const released = Array.isArray(raw.released)
    ? [...new Set(raw.released.map((x) => str(x)).filter((x) => x && (skipSet.size === 0 || skipSet.has(x))))]
    : [];
  const reviewAt = normalizeHubReviewAt(raw.review_at);
  const reviewFired = {};
  if (isObj(raw.review_fired)) {
    for (const [k, v] of Object.entries(raw.review_fired)) {
      if (k && k !== '__proto__' && Number.isInteger(v) && v >= 1) reviewFired[k] = v;
    }
  }
  const drainedReqAt = {};
  if (isObj(raw.drained_req_at)) {
    for (const [k, v] of Object.entries(raw.drained_req_at)) {
      if (k && k !== '__proto__' && Number.isSafeInteger(v) && v > 0) drainedReqAt[k] = v;
    }
  }
  const { inbox, maxSeq } = normalizeInbox(raw.inbox, Number.isInteger(raw.inbox_seq) ? raw.inbox_seq : 0);
  const lastHostUnix = Number.isSafeInteger(raw.last_host_unix) && raw.last_host_unix > 0 ? raw.last_host_unix : 0;
  const lastHostTokens = filterWindowHostTokens(raw.last_host_tokens, lastHostUnix);

  return {
    v: 1,
    rev,
    keep_skip: raw.keep_skip === true,
    summary: str(raw.summary).slice(0, 240),
    skip,
    released,
    review_at: reviewAt,
    review_fired: reviewFired,
    farm_out: normalizeHubFarmOut(raw.farm_out),
    inbox_seq: maxSeq,
    inbox,
    drained_req_at: drainedReqAt,
    last_host_unix: lastHostUnix,
    last_host_tokens: lastHostTokens,
    last_call_ms: Number.isSafeInteger(raw.last_call_ms) && raw.last_call_ms >= 0 ? raw.last_call_ms : 0,
    last_ok_ms: Number.isSafeInteger(raw.last_ok_ms) && raw.last_ok_ms >= 0 ? raw.last_ok_ms : 0,
    last_snapshot: isObj(raw.last_snapshot) ? raw.last_snapshot : null,
  };
}

export function defaultHubSummary(state, itemDisplay = (x) => x) {
  const skipList = Array.isArray(state?.skip) ? state.skip : [];
  const relList = Array.isArray(state?.released) ? state.released.filter(Boolean) : [];
  const relSet = new Set(relList);
  const active = skipList.filter((s) => !relSet.has(s.item));
  const parts = [];
  if (active.length) {
    const head = active.slice(0, 6).map((s) => `${itemDisplay(s.item)}(<${s.resume_below})`).join('·');
    parts.push(active.length > 6
      ? `원정 제외 ${active.length}종: ${head} 외 ${active.length - 6}종`
      : `원정 제외: ${head}`);
  } else {
    parts.push('원정 제외: 없음');
  }
  if (relList.length) {
    parts.push(`현재 자동 해제됨: ${relList.map((id) => itemDisplay(id)).join('·')}`);
  }
  if (state?.farm_out?.why) {
    parts.push(`밭 요청: ${str(state.farm_out.why).slice(0, 60)}`);
  }
  return parts.join(' | ').slice(0, 240);
}

function isHostUtteranceNew(hostUnix, hostToken, watermarkUnix, consumedTokens = []) {
  if (!(Number.isSafeInteger(hostUnix) && hostUnix > 0)) return false;
  if (watermarkUnix <= 0) return true;
  if (hostUnix < watermarkUnix - HOST_SPEECH_SKEW_SEC) return false;
  if (hostUnix > watermarkUnix + HOST_SPEECH_SKEW_SEC) return true;
  const parsed = parseHostToken(hostToken, hostUnix);
  if (!parsed || !parsed.keys.length) return false;
  const reqKeys = new Set(parsed.keys);
  for (const rawTok of consumedTokens) {
    const ct = parseHostToken(rawTok);
    if (!ct) continue;
    if (Math.abs(hostUnix - ct.unix) <= HOST_SPEECH_SKEW_SEC && ct.keys.some((k) => reqKeys.has(k))) {
      return false;
    }
  }
  return hostUnix >= watermarkUnix;
}

export function createHubStore({ root, now = () => Date.now() }) {
  const activeRun = new Map(); // world -> { maxTakenSeq, snapHostUnix, snapHostTokens }

  const validWorld = (world) => Boolean(root && WORLD_RE.test(String(world || '')));
  const worldDir = (world) => path.join(root, world);
  const statePath = (world) => path.join(worldDir(world), HUB_STATE_FILE);
  const sessionPath = (world) => path.join(worldDir(world), HUB_SESSION_FILE);
  const logPath = (world) => path.join(worldDir(world), HUB_LOG_FILE);

  function readState(world) {
    if (!validWorld(world)) return { ok: true, state: defaultHubState(), exists: false };
    const f = statePath(world);
    const res = readJsonDetailed(f);
    if (res.kind === 'enoent') return { ok: true, state: defaultHubState(), exists: false };
    if (res.kind === 'ok') return { ok: true, state: normalizeHubStateDoc(res.value), exists: true };
    if (res.kind === 'io_error') return { ok: false, error: 'store_read', detail: `${HUB_STATE_FILE}: ${res.code}` };
    return { ok: false, error: 'store_read', detail: `${HUB_STATE_FILE}: corrupt (${res.detail})` };
  }

  function writeState(world, state) {
    const doc = normalizeHubStateDoc(state);
    atomicWrite(statePath(world), `${JSON.stringify(doc, null, 1)}\n`);
    return doc;
  }

  function readSession(world) {
    if (!validWorld(world)) return { ok: true, session: null, sessionCorruptRecovered: false };
    return readSessionFile(sessionPath(world));
  }

  function writePreResumeGuard(world, fallbackSession = null) {
    if (!validWorld(world)) return { ok: false, error: 'bad_world', detail: 'invalid world' };
    const sessRes = readSession(world);
    if (!sessRes.ok) return { ok: false, error: sessRes.error || 'store_read', detail: sessRes.detail };
    const baseSess = sessRes.session || fallbackSession;
    if (!baseSess) return { ok: true };
    if (sessRes.session?.force_fresh_next === true) return { ok: true };
    try {
      atomicWrite(sessionPath(world), `${JSON.stringify({ ...baseSess, force_fresh_next: true }, null, 1)}\n`);
      return { ok: true };
    } catch (e) {
      return { ok: false, error: 'session_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  function beginActiveRun(world, { maxTakenSeq = 0, snapHostUnix = 0, snapHostTokens = [] } = {}) {
    const u = Number.isSafeInteger(snapHostUnix) && snapHostUnix > 0 ? snapHostUnix : 0;
    const toks = filterWindowHostTokens(snapHostTokens, u);
    const entry = {
      maxTakenSeq: Number.isInteger(maxTakenSeq) && maxTakenSeq > 0 ? maxTakenSeq : 0,
      snapHostUnix: u,
      snapHostTokens: toks,
    };
    activeRun.set(world, entry);
    return entry;
  }

  function endActiveRun(world) {
    activeRun.delete(world);
  }

  function trimInboxCap(inbox, minFoldSeq = 0) {
    while (inbox.length > MAX_HUB_INBOX) {
      const dropIdx = inbox.findIndex((x) => x.seq > minFoldSeq && !x.host_verified);
      if (dropIdx >= 0) inbox.splice(dropIdx, 1);
      else {
        const anyAfterSnap = inbox.findIndex((x) => x.seq > minFoldSeq);
        if (anyAfterSnap >= 0) inbox.splice(anyAfterSnap, 1);
        else inbox.shift();
      }
    }
  }

  function enqueueRequest(world, req = {}) {
    if (!validWorld(world)) return { ok: false, error: 'bad_world', detail: 'invalid world' };
    const member = str(req.member);
    const cleanWhy = str(req.why).slice(0, 240);
    if (!member || !cleanWhy) return { ok: false, error: 'bad_request', detail: 'missing member or why' };

    const stRes = readState(world);
    if (!stRes.ok) return stRes;
    const state = stRes.state;

    const reqAt = Number.isSafeInteger(req.at) && req.at > 0 ? req.at : 0;
    if (reqAt > 0 && (state.drained_req_at[member] || 0) >= reqAt) {
      return { ok: true, duplicate: true, hostVerified: false, state };
    }

    const activeSnap = activeRun.get(world) || null;
    const stateHostUnix = state.last_host_unix || 0;
    const snapHostUnix = activeSnap?.snapHostUnix || 0;
    const watermarkUnix = Math.max(stateHostUnix, snapHostUnix);
    const reqHostUnix = Number.isSafeInteger(req.host_unix) && req.host_unix > 0 ? req.host_unix : 0;
    const reqHostToken = reqHostUnix > 0 && str(req.host_token) ? makeHostToken(reqHostUnix, str(req.host_token)) : '';

    const hostDirected = req.host_directed === true;
    const consumedTokens = [
      ...(Array.isArray(state.last_host_tokens) ? state.last_host_tokens : []),
      ...(Array.isArray(activeSnap?.snapHostTokens) ? activeSnap.snapHostTokens : []),
    ];
    const hostVerified = hostDirected && isHostUtteranceNew(
      reqHostUnix,
      reqHostToken,
      watermarkUnix,
      consumedTokens,
    );

    const minFoldSeq = activeSnap?.maxTakenSeq || 0;
    const nowMs = Number.isSafeInteger(req.at_ms) && req.at_ms > 0 ? req.at_ms : now();
    const foldIdx = state.inbox.findIndex((x) => x.member === member && x.seq > minFoldSeq);

    if (foldIdx >= 0) {
      const existing = state.inbox[foldIdx];
      const wasVerified = existing.host_verified === true;
      if (existing.why === cleanWhy || existing.why.includes(cleanWhy)) {
        // keep existing.why
      } else if (cleanWhy.includes(existing.why)) {
        existing.why = cleanWhy;
      } else {
        existing.why = `${existing.why}; ${cleanWhy}`.slice(0, 300);
      }
      existing.host_directed = existing.host_directed || hostDirected;
      existing.host_verified = wasVerified || hostVerified;
      if (!wasVerified && hostVerified) existing.at_ms = nowMs;
      if (!existing.at_ms) existing.at_ms = nowMs;
      if (hostVerified && reqHostUnix >= (existing.host_unix || 0)) {
        existing.host_unix = reqHostUnix;
        if (reqHostToken) existing.host_token = reqHostToken;
        else delete existing.host_token;
      } else if (!wasVerified && reqHostUnix > (existing.host_unix || 0)) {
        existing.host_unix = reqHostUnix;
        if (reqHostToken) existing.host_token = reqHostToken;
        else delete existing.host_token;
      } else if (reqHostUnix > 0 && reqHostUnix === existing.host_unix && reqHostToken) {
        existing.host_token = existing.host_token
          ? mergeHostTokens(existing.host_unix, existing.host_token, reqHostToken)
          : reqHostToken;
      }
      if (reqAt > 0) existing.req_at = reqAt;
    } else {
      const entry = {
        seq: ++state.inbox_seq,
        member,
        why: cleanWhy,
        host_directed: hostDirected,
        host_verified: hostVerified,
        host_unix: reqHostUnix,
        ...(reqHostToken ? { host_token: reqHostToken } : {}),
        ...(reqAt > 0 ? { req_at: reqAt } : {}),
        at_ms: nowMs,
      };
      state.inbox.push(entry);
      trimInboxCap(state.inbox, minFoldSeq);
    }

    if (reqAt > 0) state.drained_req_at[member] = reqAt;

    try {
      const saved = writeState(world, state);
      return { ok: true, duplicate: false, hostVerified, state: saved };
    } catch (e) {
      return { ok: false, error: 'store_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  function applyModFeedbackInPlace(state, worldHub) {
    if (!isObj(worldHub)) return false;
    if (!(state.rev > 0 && worldHub.appliedRev === state.rev)) return false;
    const incoming = Array.isArray(worldHub.released) ? worldHub.released.map((x) => str(x)).filter(Boolean) : [];
    if (!incoming.length) return false;
    const skipSet = new Set(state.skip.map((s) => s.item));
    const curSet = new Set(state.released);
    let dirty = false;
    for (const id of incoming) {
      if (skipSet.has(id) && !curSet.has(id)) {
        curSet.add(id);
        dirty = true;
      }
    }
    if (dirty) state.released = [...curSet];
    return dirty;
  }

  function applyAckFarmOutInPlace(state, farmApplied) {
    if (!state.farm_out) return false;
    if (Number.isSafeInteger(farmApplied) && farmApplied >= state.farm_out.at) {
      state.farm_out = null;
      return true;
    }
    return false;
  }

  function applyReviewAtInPlace(state, { stockReady = false, sharedStock = null, itemDisplay = (x) => x, nowMs = now() } = {}) {
    if (!stockReady || !isObj(sharedStock) || !state.review_at.length) return false;
    let dirty = false;
    const relSet = new Set(state.released);
    const activeSkipSet = new Set(state.skip.filter((s) => !relSet.has(s.item)).map((s) => s.item));
    const reachedLabels = [];

    for (const rule of state.review_at) {
      const curCount = Number(sharedStock[rule.item]) || 0;
      const firedAt = Number(state.review_fired[rule.item]) || 0;
      if (curCount < rule.at) {
        if (firedAt > 0) {
          delete state.review_fired[rule.item];
          dirty = true;
        }
        continue;
      }
      if (activeSkipSet.has(rule.item)) continue;
      if (firedAt < rule.at) {
        state.review_fired[rule.item] = rule.at;
        reachedLabels.push(`${itemDisplay(rule.item)} ${curCount}개(기준 ${rule.at}개)`);
        dirty = true;
      }
    }

    return { dirty, reachedLabels };
  }

  function syncObservation(world, {
    worldHub = null,
    farmApplied = 0,
    stockReady = false,
    sharedStock = null,
    itemDisplay = (x) => x,
    nowMs = now(),
  } = {}) {
    if (!validWorld(world)) return { ok: true, changed: false, state: defaultHubState() };
    const stRes = readState(world);
    if (!stRes.ok) return stRes;
    if (!stRes.exists && !worldHub && !(farmApplied > 0)) {
      return { ok: true, changed: false, state: stRes.state };
    }
    const state = stRes.state;
    let dirty = false;

    if (applyModFeedbackInPlace(state, worldHub)) dirty = true;
    if (applyAckFarmOutInPlace(state, farmApplied)) dirty = true;

    if (stockReady && isObj(sharedStock) && state.review_at.length) {
      const revRes = applyReviewAtInPlace(state, { stockReady, sharedStock, itemDisplay, nowMs });
      if (revRes && typeof revRes === 'object') {
        if (revRes.dirty) dirty = true;
        if (revRes.reachedLabels.length) {
          const minFoldSeq = activeRun.get(world)?.maxTakenSeq || 0;
          const idx = state.inbox.findIndex((x) => x.member === 'stock' && x.seq > minFoldSeq);
          const newNotice = `재고 기준 도달: ${revRes.reachedLabels.join(', ')}`;
          if (idx >= 0) {
            const existing = state.inbox[idx];
            const prevBody = existing.why.replace(/^재고 기준 도달:\s*/, '');
            const mergedParts = [...new Set([...prevBody.split(/,\s*/).filter(Boolean), ...revRes.reachedLabels])];
            existing.why = `재고 기준 도달: ${mergedParts.join(', ')}`.slice(0, 300);
          } else {
            state.inbox.push({
              seq: ++state.inbox_seq,
              member: 'stock',
              why: newNotice.slice(0, 300),
              host_directed: false,
              host_verified: false,
              host_unix: 0,
              at_ms: nowMs,
            });
            trimInboxCap(state.inbox, minFoldSeq);
          }
          dirty = true;
        }
      }
    }

    if (!dirty) return { ok: true, changed: false, state };
    try {
      const saved = writeState(world, state);
      return { ok: true, changed: true, state: saved };
    } catch (e) {
      return { ok: false, error: 'store_write', detail: String(e?.message || e).slice(0, 160) };
    }
  }

  function appendLog(world, entry) {
    if (!validWorld(world) || !isObj(entry)) return;
    try {
      const f = logPath(world);
      fs.mkdirSync(path.dirname(f), { recursive: true });
      fs.appendFileSync(f, `${JSON.stringify({ t: new Date(now()).toISOString(), ...entry })}\n`, 'utf8');
    } catch { /* logging never stops bridge operation */ }
  }

  function commitTurn(world, {
    maxTakenSeq = 0,
    takenInboxSeqs = [],
    snapHostUnix = 0,
    snapHostTokens = [],
    keepSkip = false,
    skip = [],
    hasReviewAt = false,
    reviewAt = [],
    farmRequestWhy = '',
    lastFarmApplied = 0,
    summary = '',
    lastSnapshot = null,
    atMs = now(),
    nextSession = null,
    cliDirty = false,
    itemDisplay = (x) => x,
    logEntry = null,
  } = {}) {
    if (!validWorld(world)) return { ok: false, error: 'bad_world', detail: 'invalid world' };
    const stFile = statePath(world);
    const sFile = sessionPath(world);

    const prevRes = readState(world);
    if (!prevRes.ok) return prevRes;
    const prev = prevRes.state;

    let prevStateBuf = null;
    let prevSessBuf = null;
    let wroteState = false;
    let wroteSess = false;

    try {
      prevStateBuf = fs.existsSync(stFile) ? fs.readFileSync(stFile) : null;
      prevSessBuf = fs.existsSync(sFile) ? fs.readFileSync(sFile) : null;
    } catch (e) {
      return { ok: false, error: 'store_read', detail: String(e?.message || e).slice(0, 160) };
    }

    const rev = (prev.rev || 0) + 1;
    let nextSkip;
    let nextKeepSkip;
    let nextReleased;

    if (keepSkip === true) {
      nextSkip = prev.skip;
      nextKeepSkip = true;
      const skipSet = new Set(nextSkip.map((s) => s.item));
      nextReleased = prev.released.filter((id) => skipSet.has(id));
    } else {
      nextSkip = normalizeHubSkipRules(skip);
      nextKeepSkip = false;
      nextReleased = [];
    }

    const nextReviewAt = hasReviewAt ? normalizeHubReviewAt(reviewAt) : prev.review_at;
    const nextReviewFired = {};
    if (hasReviewAt) {
      const ruleByItem = new Map(nextReviewAt.map((r) => [r.item, r]));
      for (const [item, firedAt] of Object.entries(prev.review_fired || {})) {
        const rule = ruleByItem.get(item);
        if (rule && firedAt >= rule.at) nextReviewFired[item] = rule.at;
      }
    } else {
      Object.assign(nextReviewFired, prev.review_fired || {});
    }

    const effFarmApplied = Number.isSafeInteger(lastFarmApplied) && lastFarmApplied > 0 ? lastFarmApplied : 0;
    const prevUnackedFarm = prev.farm_out && !(effFarmApplied >= prev.farm_out.at) ? prev.farm_out : null;
    const cleanFarmWhy = str(farmRequestWhy).slice(0, 300);
    const nextFarmOut = cleanFarmWhy
      ? {
        at: Math.max(atMs, (prev.farm_out?.at || 0) + 1, effFarmApplied + 1),
        why: cleanFarmWhy,
      }
      : prevUnackedFarm;

    const takenSet = new Set(Array.isArray(takenInboxSeqs) ? takenInboxSeqs : []);
    const remainingInbox = prev.inbox
      .filter((x) => x.seq > maxTakenSeq && !takenSet.has(x.seq))
      .map((x) => ({ ...x }));

    const prevHostUnix = prev.last_host_unix || 0;
    const cleanSnapUnix = Number.isSafeInteger(snapHostUnix) && snapHostUnix > 0 ? snapHostUnix : 0;
    const nextHostUnix = Math.max(prevHostUnix, cleanSnapUnix);
    const nextHostTokens = nextHostUnix > 0
      ? filterWindowHostTokens([
        ...(Array.isArray(prev.last_host_tokens) ? prev.last_host_tokens : []),
        ...(Array.isArray(snapHostTokens) ? snapHostTokens.map((t) => parseHostToken(t, cleanSnapUnix)?.raw).filter(Boolean) : []),
      ], nextHostUnix)
      : [];

    // Re-evaluate remaining inbox items against the newly committed host speech watermark so staggered peer requests for the same speech are downgraded.
    for (const item of remainingInbox) {
      if (item.host_verified === true) {
        const stillNew = isHostUtteranceNew(
          item.host_unix || 0,
          item.host_token || '',
          nextHostUnix,
          nextHostTokens,
        );
        if (!stillNew) item.host_verified = false;
      }
    }

    const draftState = {
      v: 1,
      rev,
      keep_skip: nextKeepSkip,
      summary: '',
      skip: nextSkip,
      released: nextReleased,
      review_at: nextReviewAt,
      review_fired: nextReviewFired,
      farm_out: nextFarmOut,
      inbox_seq: prev.inbox_seq,
      inbox: remainingInbox,
      drained_req_at: prev.drained_req_at,
      last_host_unix: nextHostUnix,
      last_host_tokens: nextHostTokens,
      last_call_ms: atMs,
      last_ok_ms: atMs,
      last_snapshot: isObj(lastSnapshot) ? lastSnapshot : prev.last_snapshot,
    };
    draftState.summary = str(summary).slice(0, 240) || defaultHubSummary(draftState, itemDisplay);

    try {
      const savedState = writeState(world, draftState);
      wroteState = true;

      let savedSession = null;
      if (isObj(nextSession)) {
        const sessDoc = {
          ...nextSession,
          v: 1,
          rev,
          ...(cliDirty ? { force_fresh_next: true } : {}),
        };
        if (!cliDirty && 'force_fresh_next' in sessDoc) delete sessDoc.force_fresh_next;
        atomicWrite(sFile, `${JSON.stringify(sessDoc, null, 1)}\n`);
        wroteSess = true;
        savedSession = sessDoc;
      }

      if (logEntry) appendLog(world, { rev, ...logEntry });
      return { ok: true, state: savedState, session: savedSession };
    } catch (e) {
      if (wroteSess) {
        try {
          if (prevSessBuf === null) { if (fs.existsSync(sFile)) fs.rmSync(sFile, { force: true }); }
          else atomicWrite(sFile, prevSessBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      if (wroteState) {
        try {
          if (prevStateBuf === null) { if (fs.existsSync(stFile)) fs.rmSync(stFile, { force: true }); }
          else atomicWrite(stFile, prevStateBuf.toString('utf8'));
        } catch { /* best-effort rollback */ }
      }
      return { ok: false, error: 'session_write', detail: String(e?.message || e).slice(0, 200) };
    }
  }

  return {
    worldDir,
    statePath,
    sessionPath,
    logPath,
    readState,
    readSession,
    writePreResumeGuard,
    beginActiveRun,
    endActiveRun,
    enqueueRequest,
    syncObservation,
    appendLog,
    commitTurn,
  };
}
