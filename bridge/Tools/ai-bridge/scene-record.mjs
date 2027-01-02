// scene-record.mjs — the scene record: every input one decision's first prompt is built from, and that prompt, as one
// JSON file in logs/scenes/<time>-<member>-r<report>.json. Tools/prompt-compare builds the same prompt again from it (the
// bridge's own code of a chosen commit) and compares an old and a new form of the report on the same game moment.
// On while logs/scene-record.on exists (read on every call, no restart) or config sceneRecord is true / {on: true}; off by
// default. Off: on() is one existsSync and nothing else runs. Turned on: git is asked once for the commit, the git trees of
// Tools/ai-bridge and Tools/knowledge (gitTree) and whether their tracked files changed (dirty: a warning on the console,
// dirty:true in every record); treeHash, a hash of the bridge's and Tools/knowledge's files, is kept too (all a scene has without git: a shared
// folder on another PC). A rebuild compares gitTree, else treeHash, never the commit. The file is written after the
// decision went on (asynchronously); a failed write is logged, never thrown.
// config sceneRecord.travel: true — travel-memory.json goes in too (0.3~0.5 MB; null otherwise).
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { LINKS } from './memderive.mjs';

export const MARK = 'scene-record.on';
export const SET_TAG = '$set';
export const MAP_TAG = '$map';

function encodeVal(x) {
  if (x instanceof Set) return { [SET_TAG]: [...x].map(encodeVal) };
  if (x instanceof Map) return { [MAP_TAG]: [...x.entries()].map(([k, v]) => [k, encodeVal(v)]) };
  if (Array.isArray(x)) return x.map(encodeVal);
  if (x && typeof x === 'object') return Object.fromEntries(Object.entries(x).map(([k, v]) => [k, encodeVal(v)]));
  return x;
}

function decodeVal(x) {
  if (!x || typeof x !== 'object') return x;
  if (Array.isArray(x)) return x.map(decodeVal);
  if (Array.isArray(x[SET_TAG]) && Object.keys(x).length === 1) return new Set(x[SET_TAG].map(decodeVal));
  if (Array.isArray(x[MAP_TAG]) && Object.keys(x).length === 1) return new Map(x[MAP_TAG].map(([k, v]) => [k, decodeVal(v)]));
  return Object.fromEntries(Object.entries(x).map(([k, v]) => [k, decodeVal(v)]));
}

// A view (kg.mjs openView / widenView: Sets, Maps, and arrays) as JSON and back.
export function viewToJson(v) {
  if (!v || typeof v !== 'object') return null;
  return encodeVal(v);
}
export function viewFromJson(o) {
  if (!o || typeof o !== 'object') return null;
  return decodeVal(o);
}

// The bridge's files as one hash: the list in tracked.txt (one path per line, as git ls-files gives them) when the folder
// has it, else every .mjs / .json / .md under it but config.json and the logs, data and node_modules folders. Line ends
// are read as \n, so a checkout with CRLF hashes as the commit's files.
const SKIP_DIRS = new Set(['logs', 'data', 'node_modules', 'logs-fake']);
function listFiles(dir) {
  const tracked = path.join(dir, 'tracked.txt');
  if (fs.existsSync(tracked)) return fs.readFileSync(tracked, 'utf8').split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
  const out = [];
  const walk = (rel) => {
    for (const e of fs.readdirSync(path.join(dir, rel), { withFileTypes: true })) {
      const r = rel ? `${rel}/${e.name}` : e.name;
      if (e.isDirectory()) { if (!SKIP_DIRS.has(e.name)) walk(r); } else if (/\.(mjs|json|md)$/.test(e.name) && r !== 'config.json') out.push(r);
    }
  };
  walk('');
  return out;
}
export function treeHashOf(dir, files = null) {
  const h = crypto.createHash('sha256');
  for (const rel of (files || listFiles(dir)).slice().sort()) {
    let text = '';
    try { text = fs.readFileSync(path.join(dir, rel), 'utf8').replace(/\r\n/g, '\n'); } catch { text = '\u0000missing'; }
    h.update(`${rel}\t${crypto.createHash('sha256').update(text).digest('hex')}\n`);
  }
  return h.digest('hex').slice(0, 16);
}
// The code a rebuild reads as one hash: the bridge folder and the ../knowledge folder beside it (when it is there)
export function codeHashOf(bridgeDir) {
  const kn = path.join(bridgeDir, '..', 'knowledge'), b = treeHashOf(bridgeDir);
  return fs.existsSync(kn) ? crypto.createHash('sha256').update(`${b}
${treeHashOf(kn)}`).digest('hex').slice(0, 16) : b;
}

function bridgeInfo(here, gameDir, game, gitCmd, cliVersions = null) {
  const git = (args) => execFileSync(gitCmd, args, { cwd: here, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true, timeout: 15000 }).trim();
  let commit = null, dirty = null, gitTree = null;
  try {
    commit = git(['rev-parse', 'HEAD']);
    // the git trees of this folder and ../knowledge (what a rebuild reads), tracked files only for dirty: config.json, data/,
    // logs/ are never tracked
    const kn = fs.existsSync(path.join(here, '..', 'knowledge')) ? ['../knowledge'] : [];
    gitTree = { bridge: git(['rev-parse', 'HEAD:./']), knowledge: kn.length ? git(['rev-parse', 'HEAD:../knowledge']) : null };
    dirty = git(['status', '--porcelain', '--untracked-files=no', '--', '.', ...kn]) !== '';
  } catch { commit = null; dirty = null; gitTree = null; }
  const treeHash = codeHashOf(here);
  let kgCurrent = null;
  try { kgCurrent = gameDir ? fs.readFileSync(path.join(gameDir, 'current.txt'), 'utf8').trim() : null; } catch { kgCurrent = null; }
  const cv = typeof cliVersions === 'function' ? cliVersions() : cliVersions;
  return { commit, dirty, gitTree, treeHash, gameDir: gameDir || null, steamBuildId: game?.game?.steamBuildId ?? null, kgCurrent, cliVersions: cv || null };
}

const readJsonOr = (f, d) => { try { return JSON.parse(fs.readFileSync(f, 'utf8').replace(/^﻿/, '')); } catch { return d; } };

// What the memory context of the decision gives the prompt: its state (mem_state), where its records were cut (mem_cut).
// The database path (memSqlRead on) opens the files' state without known.json: it is read here once; its mem_cut is the
// database's, and mem_cut.file the files' index of the same decision (memory.mjs fileCut), which a rebuild cuts by.
function memOf(ctx, recvAt, travel) {
  if (!ctx) return { mem_state: null, mem_cut: null };
  const st = ctx.store.state || {}, dir = ctx.store.dir;
  const meta = ctx.store.meta();
  return {
    mem_state: { play: ctx.play, tile: ctx.tile ?? null, known_input: st.known?.input ?? readJsonOr(path.join(dir, 'known.json'), null),
      memory_json: st.mem ?? null, bases_json: st.bases ?? null, travel: travel ? readJsonOr(path.join(dir, 'travel-memory.json'), null) : null },
    mem_cut: { world: ctx.world, member: ctx.member, lastId: meta.lastId ?? null, count: meta.count, utcTo: recvAt / 1000, ...(ctx.fileCut && ctx.memSrc === 'db' ? { file: ctx.fileCut } : {}) },
  };
}

// o (plan.mjs): {body, recvAt, member, name, ctx, joinEnd, memTime, select: {on, error, switches, recall, hostName,
// log}, blocks: {pf, front, recentGame, lastjoin, lastjoinIn, failCarried, searchNote, lasting, resultChain}, out: {brief, turn, sys_hash}}
// Preserves raw body fields intact.
export function sceneOf(o, bridge, { travel = false } = {}) {
  const { body, recvAt, ctx, blocks: b, select: s } = o;
  const { mem_state, mem_cut } = memOf(ctx, recvAt, travel);
  const widened = !!ctx?.widened;
  const frozen = [b.front && 'front', widened && b.pf && 'pf', widened && b.recentGame && 'recentGame'].filter(Boolean);
  return {
    v: 2, at: new Date(recvAt).toISOString(), recvAt, member: o.member, name: o.name, world: body.world, report_id: body.report_id,
    goal_rev: body.goal_rev, trigger: body.report?.wake?.trigger,
    bridge,
    body,
    select_in: { on: s.on, error: s.error, switches: s.switches, memTime: o.memTime, joinEnd: o.joinEnd, links: { ...LINKS },
      view0: ctx ? viewToJson(ctx.view0 === undefined ? ctx.view : ctx.view0) : null, widened_at_memory: widened, hostName: s.hostName,
      memSrc: ctx?.memSrc ?? null, dbSince: ctx?.dbSince ?? null, lastKinds: s.log?.last_kinds || [], lastLeft: s.log?.last_left ?? 0,
      prefetchedFlag: !!(b.pf || b.front), recall: s.recall, canRecall: typeof s.canRecall === 'boolean' ? s.canRecall : !!s.recall, ...(typeof s.multiMember === 'boolean' ? { multiMember: s.multiMember } : {}), nowSec: recvAt / 1000, reportUnix: Number.isFinite(body.report_unix) ? body.report_unix : null },
    mem_state,
    blocks: { pf: b.pf || '', front: b.front || '', recentGame: b.recentGame || '', lastjoin: b.lastjoin || '', failCarried: b.failCarried || '', searchNote: b.searchNote || '', ...(b.bearing ? { bearing: b.bearing } : {}), ...(b.strategy ? { strategy: b.strategy } : {}), ...(b.precision_system_tail ? { precision_system_tail: b.precision_system_tail } : {}), ...(b.strategy_system_tail ? { strategy_system_tail: b.strategy_system_tail } : {}), lasting: b.lasting || '', resultChain: b.resultChain || '' },
    lastjoin_in: b.lastjoinIn || null,
    out: { brief: o.out.brief, turn: o.out.turn, sys_hash: o.out.sys_hash, select_log: s.log, ...(o.surface ? { surface: o.surface } : {}) },
    mem_cut,
    flags: { frozen_report_dependent: frozen },
  };
}

export function createSceneRecord({ logsDir, cfg = {}, here, gameDir = null, game = null, gitCmd = 'git', warn = (m) => console.log(m), cliVersions = null }) {
  const dir = path.join(logsDir, 'scenes');
  let bridge = null;
  const conf = () => (cfg.sceneRecord === true || cfg.sceneRecord?.on === true);
  return {
    dir,
    on() {
      const on = conf() || fs.existsSync(path.join(logsDir, MARK));
      if (!on) { bridge = null; return false; }
      if (!bridge) {
        bridge = bridgeInfo(here, gameDir, game, gitCmd, cliVersions);
        warn(`ai-bridge: scene record ON (${dir}), bridge ${bridge.commit ? bridge.commit.slice(0, 9) : `tree ${bridge.treeHash} (no git)`}${bridge.dirty ? ' — WARNING: the bridge has uncommitted changes (dirty:true in every scene)' : ''}`);
      }
      return true;
    },
    write(o) {
      const sc = sceneOf(o, bridge || bridgeInfo(here, gameDir, game, gitCmd, cliVersions), { travel: cfg.sceneRecord?.travel === true });
      const name = `${sc.at}-${sc.member}-r${sc.report_id}.json`.replace(/[^A-Za-z0-9.-]+/g, '_');
      const text = JSON.stringify(sc);
      return fs.promises.mkdir(dir, { recursive: true }).then(() => fs.promises.writeFile(path.join(dir, name), text))
        .then(() => path.join(dir, name), (e) => { console.error(`scene-record: not written ${name}: ${String(e?.message || e).slice(0, 200)}`); return null; });
    },
  };
}
