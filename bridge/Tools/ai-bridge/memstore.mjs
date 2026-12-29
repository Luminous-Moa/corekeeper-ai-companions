import path from 'node:path';
import { fileURLToPath } from 'node:url';
import os from 'node:os';
import fs from 'node:fs';
import * as kg from '../knowledge/kg.mjs';
import { bridgeHome } from './llm/home.mjs';
import {
  BIOME_KO, EXTRA_KINDS, HEARD_ROLES, OMIT_KINDS, TALK_KINDS, areaOf, cellOf, heardRow, hostName, lossesOf, mealsOf, observedCount, oldBossFight, placeOf, planGoalKeys, roundEven, talkNames
} from './memderive.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const AIPLAYERS = path.join(os.homedir(), 'AppData/LocalLow/Pugstorm/Core Keeper/AIPlayers');
const readJson = (f) => JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, ''));

// The graph built in this checkout (node Tools/knowledge/build.mjs --dump <knowledge-dump.json>; git-ignored).
export const DEFAULT_KG = path.resolve(HERE, '..', 'knowledge', 'data');
export function kgCandidates(extra) {
  return [...new Set([extra, process.env.KG_DATA, path.join(bridgeHome(), 'knowledge'), DEFAULT_KG].filter(Boolean))];
}
// The first candidate with a graph: {game, dir} (game null when none, dir = the places looked at).
export function findGame(extra) {
  const c = kgCandidates(extra);
  for (const d of c) { const g = fs.existsSync(path.join(d, 'current.txt')) ? loadGame(d) : null; if (g) return { game: g, dir: d, looked: c }; }
  return { game: null, dir: null, looked: c };
}

export function loadGame(kgData) {
  try {
    const g = kg.loadGraph(kgData);
    g.byName = new Map();
    for (const [k, n] of Object.entries(g.nodes)) if (k.startsWith('o:') && n.name && !g.byName.has(n.name)) g.byName.set(n.name, k);
    g.biome = new Map();
    for (const [k, n] of Object.entries(g.nodes)) if (k.startsWith('b:') && n.name && n.name !== 'None' && !n.name.startsWith('__')) g.biome.set(n.name, k);
    return g;
  } catch { return null; }
}

// ---------------------------------------------------------------- the index

// One character in one world: events*.jsonl under dir. refresh() reads only what was appended to events.jsonl since
// the last call; a rotation (the list of events-*.jsonl changed), a shorter file or a missing one rebuilds everything.
// 접속 끝 지시 처리 (2026-11-15; work/2026-11/2026-11-15-접속끝-지시/design.md 3.4, 검수 K1): opts.joinEnd (default false) —
// false: the join-end records (kind session_end, and an order closed by the join's end: d.trigger session_end) are not
// taken in at all, as if they were not in the file (the mod always writes them). The bridge's switch lastJoinOrders on:
// true. Every other maker of a MemIndex (the measuring harnesses, tools, context() without an index) keeps the default.
// 검수 M2 (HEAD 결정 2): what the switch left out is kept aside, as the events were read (file order, once per id), and
// read only through filtered() — for the observation side (nonspeech-observe), never by any LLM path. With the switch
// on nothing is left out (filtered() is empty).
export const END_STATE = '접속끝';
export const isJoinEnd = (e) => !!e && (e.kind === 'session_end' || (e.kind === 'order' && e.d != null && (e.d.trigger === 'session_end' || e.d.now === END_STATE)));
export class MemIndex {
  constructor(dir, game, opts = {}) { this.dir = dir; this.game = game; this.joinEnd = !!(opts && opts.joinEnd); this.reset(); }

  // the join-end events the switch left out (raw events, in the order read; a copy). Not for the LLM's input.
  filtered() { return this.held.slice(); }

  reset() {
    this.ev = []; this.ids = new Set(); this.byEnt = new Map(); this.byRun = new Map(); this.runs = new Map();
    this.byNamed = new Map();   // I4 (2026-11-12): game names in the host's words / instructions -> events (not byEnt: see talkNames)
    this.bySelfNamed = new Map();   // B1b L10 (2026-11-15): game names in the character's own words, decisions, problem reports -> events
    this.byPlanKey = new Map();   // B1b L11: goal keys (gather:Wood) of a decision's plan text -> its plan_result events
    this.byKey = new Map(); this.lastCond = null; this.lastCondPlay = -1; this.offset = 0; this.rotSig = ''; this.partial = Buffer.alloc(0);
    this.maxPlay = 0; this.rebuilds = (this.rebuilds || 0) + 1;
    this.hostSeen = new Map();   // the host's character name -> how often a record named it (fights' "(호스트)", chat, order)
    this.held = []; this.heldIds = new Set();   // 검수 M2: the join-end events left out while the switch is off (filtered())
  }

  // The host's character name: the one the records named most often as the host ('' while none did). Old logs only
  // know it from fights ("Luminous(호스트)"); newer ones also from chat, order, base_set and goal events.
  hostName() { return hostName(this.hostSeen); }
  seeHost(name) { name = String(name || '').trim(); if (name && name !== '호스트' && name !== '이름 모름') this.hostSeen.set(name, (this.hostSeen.get(name) || 0) + 1); }

  objKey(name) {
    if (!name) return null;
    return this.game?.byName.get(name) || `n:${name}`;
  }

  // One "about" key as an index key: o:<number> as it is, n:<name> as the object's key (objKey: the game's o: key when
  // the name is a game object), area:<name> as area:<biome> (a Korean biome name becomes the game's), p:<name>. null
  // for anything else.
  aboutKey(x) {
    const k = typeof x === 'string' ? x.trim() : '';
    if (/^o:\d+$/.test(k)) return k;
    if (/^n:\s*\S/.test(k)) return this.objKey(k.slice(2).trim());
    if (/^p:\s*\S/.test(k)) return `p:${k.slice(2).trim()}`;
    if (/^area:\s*\S/.test(k)) {
      const a = k.slice(5).trim();
      if (BIOME_KO[a]) return `area:${a}`;
      const hit = Object.entries(BIOME_KO).find(([en, ko]) => en.toLowerCase() === a.toLowerCase() || ko === a || ko.split(/[()·]/).some((p) => p && p === a));
      return `area:${hit ? hit[0] : a}`;
    }
    return null;
  }

  refresh() {
    let rot = [];
    try { rot = fs.readdirSync(this.dir).filter((f) => /^events-.*\.jsonl$/.test(f)).sort(); } catch { return this; }
    const sig = rot.join('|');
    const main = path.join(this.dir, 'events.jsonl');
    let size = -1;
    try { size = fs.statSync(main).size; } catch { size = -1; }
    if (size < 0 && rot.length && sig !== this.rotSig) { /* rotating right now: the next call sees the new file */ }
    if (sig !== this.rotSig || (size >= 0 && size < this.offset)) {
      this.reset();
      this.rotSig = sig;
      for (const f of rot) this.addText(fs.readFileSync(path.join(this.dir, f), 'utf8'), true);
    }
    if (size > this.offset) {
      const fd = fs.openSync(main, 'r');
      try {
        const buf = Buffer.alloc(size - this.offset);
        fs.readSync(fd, buf, 0, buf.length, this.offset);
        this.offset = size;
        const all = Buffer.concat([this.partial, buf]);
        const nl = all.lastIndexOf(0x0a);
        this.partial = nl < 0 ? all : all.subarray(nl + 1);
        if (nl >= 0) this.addText(all.subarray(0, nl + 1).toString('utf8'), false);
      } finally { fs.closeSync(fd); }
    }
    return this;
  }

  addText(text, whole) {
    const lines = text.split('\n');
    const last = lines.pop();   // after the final \n: "" or a line not fully written yet
    if (whole && last.trim()) lines.push(last);   // appended text always ends at a \n (the rest waits as bytes)
    for (const l of lines) {
      if (!l.trim()) continue;
      let e; try { e = JSON.parse(l); } catch { continue; }
      this.add(e);
    }
  }

  add(e) {
    // K1: before ids, maxPlay, lastCond, hostSeen, byNamed — an event left out changes nothing the LLM path reads; it goes
    // to the side list only (M2)
    if (!this.joinEnd && isJoinEnd(e)) { if (typeof e.id === 'number' && !this.heldIds.has(e.id)) { this.heldIds.add(e.id); this.held.push(e); } return; }
    if (e == null || typeof e.id !== 'number' || this.ids.has(e.id)) return;
    this.ids.add(e.id);
    const d = e.d || {};
    // an event settled later than it was seen (a fight's end, a boss lost or fallen, an area entered) says when: d.at is its time
    const at = d.at && typeof d.at === 'object' && +d.at.t > 0 && +d.at.play >= 0 ? d.at : null;
    const r = { id: e.id, kind: e.kind, t: at ? +at.t : +e.t || 0, play: at ? +at.play : +e.play || 0, run: e.run || null, src: e.src || 'game', sess: e.sess || '', report: d.report ?? null, keys: [], cell: null, tile: null, area: '', c: null, est: false };
    for (const x of e.ents || []) {
      const i = x.indexOf(':'); const t = x.slice(0, i), v = x.slice(i + 1);
      if (t === 'enemy' || t === 'item') r.keys.push(this.objKey(v));
      else if (t === 'area') { r.area = v; if (!TALK_KINDS.includes(e.kind)) r.keys.push(`area:${v}`); }   // talk: where it was said is its place only, not a search key (about area: = what it is about)
      else if (t === 'cell') { const [a, b] = v.split(',').map(Number); if (Number.isFinite(a) && Number.isFinite(b)) r.cell = [a, b]; }
      else if (t === 'player') r.keys.push(`p:${v}`);
    }
    // who was there ("Gemini(AI)"; [] nobody, no field: not known): d.with, or the names the database's rows give (e.with)
    const near = Array.isArray(e.with) ? e.with : Array.isArray(d.with) ? d.with : null;
    if (near) r.with = near;
    // What the answer said it is about (d.about of a chat / order / plan_result, the upper LLM's "about" keys; 2026-11-11
    // 기억 연결): kept apart in r.about and found through byEnt like a key. An area named there is what the words are
    // about, never where the event happened (r.area / r.cell stay as the ents gave them); a player named there was
    // talked about, not talked with (r.keys, which the 나눈 말 / 함께 싸움 counts read, stays as the ents gave it).
    r.about = [];
    if (Array.isArray(d.about)) for (const x of d.about) { const k = this.aboutKey(x); if (k && !r.keys.includes(k) && !r.about.includes(k)) r.about.push(k); }
    const c = e.kind === 'goal_end' ? (d.c1 && (d.c1.tlv >= 0 || d.c1.hp > 0) ? d.c1 : d.c0) : d.c;
    if (c && typeof c === 'object') r.c = { hp: c.hp, t: c.tlv, w: c.wlv, a: c.alv, wpn: c.wpn || '', tool: c.tool || '' };
    if (c?.cell && !r.cell) { const [a, b] = String(c.cell).split(',').map(Number); if (Number.isFinite(a)) r.cell = [a, b]; }
    if (c?.area && !r.area) r.area = c.area;
    // exact tile: a down's cause "(x,z)" or a base's tile
    const m = typeof d.cause === 'string' && d.cause.match(/\((-?[\d.]+),(-?[\d.]+)\)/);
    if (e.kind === 'down' && m) r.tile = [roundEven(+m[1]), roundEven(+m[2])];
    if (Array.isArray(d.tile)) r.tile = [d.tile[0], d.tile[1]];
    if (r.tile && !r.cell) r.cell = cellOf(r.tile[0], r.tile[1]);
    // what it was, kept small (the whole d is not kept: 100 h of four characters)
    switch (e.kind) {
      case 'down': r.enemies = (d.enemies || []).map((n) => this.objKey(n)); r.cause = String(d.cause || '');
        // I5 (2026-11-12): what it was doing as it fell (the mod's record R1: d.goal = the goal then, '' = none; d.doing =
        // the running skill / last choice). Older records have neither.
        // fields of the C# fix (memrec-20261112 7f69b2ef): d.goal (the goal text, '없음' when none), d.doing (the running
        // skill, else the last choice, else '없음'), d.last (the last choice)
        { const v = (x) => (typeof x === 'string' && x.trim() && x.trim() !== '없음' ? x.trim() : '');
          if (typeof d.goal === 'string') r.goalThen = v(d.goal);
          if (v(d.doing)) r.doing = v(d.doing);
          if (v(d.last) && v(d.last) !== v(d.doing)) r.lastChoice = v(d.last); }
        // 쓰러진 원인 (2026-11-11): what took the health (d.by, the mod's AIDownCause: the last hit's cause first). r.enemies
        // stays 'the enemies seen at the down'; with r.by a down counts for the enemies among its causes only.
        // 검수 1-7: an empty d.by, a non-object in it or an enemy without a name is not read at all (the down then reads as an
        // older one: the enemies seen). The mod never writes such a value.
        if (Array.isArray(d.by) && d.by.length && d.by.every((b) => b && typeof b === 'object' && !Array.isArray(b) && (String(b.kind || 'unknown') !== 'enemy' || String(b.name || '')))) {
          r.by = d.by.map((b) => { const kind = String(b.kind || 'unknown'), name = String(b.name || ''); return { kind, name, key: (kind === 'enemy' || kind === 'explosion') && name ? this.objKey(name) : null, dmg: +b.dmg || 0, n: +b.n || 0, src: String(b.src || '') }; });
          // 검수 1-2: d.near = the one enemy kind within reach at a down nothing explained. Not a cause; the down is counted
          // for it. Read only when every cause is unknown.
          if (typeof d.near === 'string' && d.near && r.by.every((b) => b.kind === 'unknown')) r.near = this.objKey(d.near);
        }
        break;
      case 'fight': r.enemies = Object.entries(d.enemies || {}).map(([n, k]) => [this.objKey(n), k]); r.with = near || []; r.start = tileOf(d.start); r.bossTile = tileOf(d.boss_tile); r.downs = d.downs | 0; r.secs = +d.secs || 0; r.boss = d.boss || ''; r.damage = d.damage; r.endHp = d.end_hp; r.maxHp = d.max_hp; r.fell = d.fell || null;
        if (r.c && +d.c_at?.t > r.t) r.c.late = Math.round(+d.c_at.t - r.t);   // the conditions were read this long after it was last engaged
        for (const w of r.with) if (/\(호스트\)$/.test(w)) this.seeHost(w.replace(/\(호스트\)$/, ''));
        break;
      case 'problem': r.text = String(d.text || ''); break;   // the upper LLM's problem report (자연어 명령)
      case 'order': r.text = String(d.text || ''); r.was = d.was || ''; r.now = d.now || ''; r.why = String(d.why || ''); r.host = d.host || ''; this.seeHost(r.host);   // the host instruction changed (검수 작은 지적 4)
        // 접속 끝 지시 처리: closed because the join ended (the game's fact, not the character's reading); only while joinEnd
        if (Object.hasOwn(d, 'id')) r.oid = orderId(d.id) ? d.id : null;
        if (d.trigger === 'session_end' || d.now === END_STATE) { r.atEnd = true; r.oid ??= null; r.note = String(d.note || ''); r.agoS = +d.ago_s || 0; }
        break;
      case 'session_end': r.reason = String(d.reason || ''); r.closed = d.closed | 0; r.orders = Array.isArray(d.orders) ? d.orders : []; r.lastReport = d.last_report ?? null; break;   // 접속 끝 (only while joinEnd)
      case 'chat': r.from = String(d.from || ''); r.role = d.role || ''; r.text = String(d.text || ''); r.to = d.to || []; r.all = !!d.all; r.trigger = d.trigger || ''; r.host = d.host || ''; if (r.role === 'host') this.seeHost(r.from); this.seeHost(r.host); break;   // a line of talk (호스트-기억)
      // (tile: the boss's own; a kill's is the place it died. foe: the boss's mark, the same in every character's records)
      case 'boss_seen': case 'boss_kill': case 'boss_left': case 'boss_absent': r.boss = this.objKey(d.boss); r.with = near || []; r.hp = d.hp; r.max = d.max; r.first = !!d.first;
        r.me = tileOf(d.me); r.lastTile = tileOf(d.last_tile); r.seen = d.seen ?? null; r.foe = str(d.foe); r.meAt = +d.me_at?.t || 0; break;   // meAt: my place and the people are of this time, not of the kill's
      case 'area_enter': r.first = !!d.first; r.with = near || []; r.from = String(d.from || ''); break;
      case 'item_first': r.item = this.objKey(d.item); r.count = d.count; break;
      // an item that came from a confirmed source (the mod's AIItemSource). src: k enemy · boss · break · chest · make · grave, key its thing (null:
      // made by hand, a grave), who the grave's owner, via 'chest' = out of the boss's chest; tile (above) the source's place, null when not known
      case 'item_from': { const x = d.src && typeof d.src === 'object' ? d.src : {}, name = str(x.name), grave = x.k === 'grave';
        r.item = this.objKey(d.item); r.count = d.count; r.from = { k: str(x.k), key: name && name !== 'hand' && !grave ? this.objKey(name) : null, who: grave ? name : '', via: str(x.via) }; r.me = tileOf(d.me); r.foe = str(d.foe); break; }
      case 'back_up': r.hp = d.hp; break;
      // what a down's grave held at the stand-up (lost: null = not known), and what came back out of it: at its opening (had · back ·
      // fell) or picked up from the ground. down · open: the keys ("<session>.<event>") of the down and of the opening
      case 'down_loss': r.down = str(d.down); r.grave = d.grave === true; r.lost = countsOf(d.lost); r.me = tileOf(d.me); break;
      case 'down_back': r.down = str(d.down); r.open = str(d.open); r.how = str(d.how); r.had = countsOf(d.had); r.back = countsOf(d.back) || {}; r.fell = countsOf(d.fell); r.me = tileOf(d.me); break;
      case 'session_start': break;
      // 먹은음식-기억 (2026-11-12): one eat, written at once (the mod's AIMealLog: d.item, n, add, hunger, var, tile).
      // Meals (eats within MEAL_GAP) are made when read (mealsOf). The first version of the mod (1ddfaee4) wrote one event
      // per closed meal (d.foods, d.play0): still read — its time is d.play0, and r.late marks that its t is later.
      // r.what lets find '먹' reach it.
      case 'eat': {
        const one = (f) => ({ key: this.objKey(String(f.item)), n: +f.n || 1, add: +f.add || 0, var: +f.var || 0 });
        r.foods = Array.isArray(d.foods) ? d.foods.filter((f) => f && typeof f === 'object' && f.item).map(one) : d.item ? [one(d)] : [];
        r.n = r.foods.reduce((a, f) => a + f.n, 0); r.hunger = typeof d.hunger === 'number' ? d.hunger : -1; r.secs = +d.secs || 0; r.what = '먹음 먹기 먹었';
        if (Number.isFinite(+d.play0) && +d.play0 > 0 && +d.play0 <= r.play) { r.play = +d.play0; r.late = true; }
        break;
      }
      case 'base_set': r.by = d.by || ''; r.with = near || []; r.host = d.host || ''; r.which = d.which || ''; this.seeHost(r.host); break;   // which (제작쪽 실기결함 2): main · main_core · outpost · outpost_removed; '' before
      // M2 L8 (2026-11-15, review-M2 M-1): the upper LLM's answer changed the avoid list (AIPlanner.ApplyAvoid): one zone
      // set (avoid_set; was = the zone before when it changed) or cleared (avoid_clear; held_s = how long it was on). d.tile
      // (above) is its place when the zone has one (core has none).
      case 'avoid_set': case 'avoid_clear': r.at = String(d.at || ''); r.r = Number.isFinite(+d.r) ? +d.r : null; r.why = String(d.why || ''); r.set = +d.set || 0; r.held = Number.isFinite(+d.held_s) ? +d.held_s : null;
        r.was = d.was && typeof d.was === 'object' ? { r: Number.isFinite(+d.was.r) ? +d.was.r : null, why: String(d.was.why || '') } : null; r.zones = Number.isFinite(+d.zones) ? +d.zones : null; r.what = '피할 곳'; break;
      case 'plan_result': r.result = d.result; r.decision = d.decision; r.goal = d.goal; r.why = d.why || ''; r.say = d.say || ''; r.reason = d.reason || ''; break;
      // the interaction record (the mod's AIActLog): a farm goal's mode and where on its goal lines — read only when written
      case 'goal_start': case 'goal_continue': r.key = d.key; r.count = d.count; r.source = d.source; r.to = d.to || ''; if (typeof d.mode === 'string') r.mode = d.mode; if (typeof d.where === 'string') r.where = d.where; break;
      // one act of the interaction record: what (act, item, the step's item), the result, the target (its where; rect shown only), the
      // target's state (its ground; a range's tiles left out for their ground), the mode's words and their kind
      case 'act': Object.assign(r, actOf(d)); break;
      case 'goal_end': {
        r.key = d.key;
        this.runs.set(d.run, { run: d.run, key: d.key, item: d.item, outcome: d.outcome, by: typeof d.by === 'string' ? d.by : undefined, cls: d.cls || '', cause: String(d.cause || ''), got: d.got, count: d.count, secs: +d.secs || 0, downs: d.downs | 0,
          downBy: (d.down_by || []).map((n) => this.objKey(n)), area: d.area || '', source: d.source || '', srcRaw: d.source_raw || '', to: d.to || '', sess: d.sess || String(d.run || '').split('.')[0] || e.sess || '',   // the run's own session: a run whose end the next session's load writes carries that later session on its event (review4 B1)
          c: r.c, c0: d.c0 ? { t: d.c0.tlv, w: d.c0.wlv, a: d.c0.alv, hp: d.c0.hp } : null, doneN: d.done_n ?? -1, doneM: d.done_m ?? -1, play0: +d.play0 || 0, play1: +d.play1 || r.play, t0: +d.t0 || 0, t1: +d.t1 || +e.t || 0, ev: e.id,
          start: d.start, resets: d.resets, took: d.took, moved: d.moved,
          ...((d.done_n !== undefined || d.done_m !== undefined) && (!observedCount(d.done_n) || !observedCount(d.done_m) || d.done_n > d.done_m) ? { invalidRange: true } : {}),
          ordersSet: orderIds(d.orders_set), ordersEnd: orderIds(d.orders_end), ...runActsOf(d) });
        if (!this.byKey.has(d.key)) this.byKey.set(d.key, []);
        this.byKey.get(d.key).push(d.run);
        break;
      }
      default: r.d = d;   // a kind this file does not know: shown as written
    }
    // an old boss fight: where, with whom and how long are kept apart, never on the row itself
    if (oldBossFight(e)) {
      r.unsure = { cell: r.cell, area: r.area, with: r.with, secs: r.secs };
      r.cell = r.tile = null; r.area = ''; r.with = []; r.secs = 0;
      r.keys = r.keys.filter((k) => !/^(area|p):/.test(k));
    }
    const wrote = at ? +e.play || 0 : r.play;   // (the conditions and the play clock are of the writing)
    if (r.c && wrote >= this.lastCondPlay) { this.lastCond = r.c; this.lastCondPlay = wrote; }
    if (wrote > this.maxPlay) this.maxPlay = wrote;
    const idx = this.ev.length;
    this.ev.push(r);
    for (const k of new Set([...r.keys, ...r.about])) { if (!this.byEnt.has(k)) this.byEnt.set(k, []); this.byEnt.get(k).push(idx); }
    if (r.run) { if (!this.byRun.has(r.run)) this.byRun.set(r.run, []); this.byRun.get(r.run).push(idx); }
    // I4 (2026-11-12): the game names in the host's words and in an instruction ("철광석 찾았어") — kept apart from byEnt,
    // so an object only named never counts as one this character has met (allowed() reads byEnt); a query shows these
    // lines only for an object the character may see (qAbout).
    if ((e.kind === 'chat' && r.role === 'host') || e.kind === 'order') {
      r.named = talkNames(this.game, r.text).filter((k) => !r.keys.includes(k) && !r.about.includes(k));
      for (const k of r.named) { if (!this.byNamed.has(k)) this.byNamed.set(k, []); this.byNamed.get(k).push(idx); }
    }
    // B1b L10 (2026-11-15): the same name finding on the character's own words (chat role me), a decision's why / say and a
    // problem report's text / say — apart from the host's (bySelfNamed): what it said is not what it met, and not an
    // observation (qAbout shows them as its own words)
    // (memall: built whatever LINKS.text — the switch follows the front per decision, the index is kept between them; the
    // queries read these only with LINKS.text on)
    if ((e.kind === 'chat' && r.role === 'me') || e.kind === 'plan_result' || e.kind === 'problem') {
      // each text alone (the word just before a name is read by talkNames: the end of the why is not part of the say)
      const said = e.kind === 'chat' ? [r.text] : e.kind === 'plan_result' ? [r.why, r.say] : [r.text, typeof d.say === 'string' ? d.say : ''];
      r.selfNamed = [...new Set(said.flatMap((x) => talkNames(this.game, x)))].filter((k) => !r.keys.includes(k) && !r.about.includes(k));
      for (const k of r.selfNamed) { if (!this.bySelfNamed.has(k)) this.bySelfNamed.set(k, []); this.bySelfNamed.get(k).push(idx); }
    }
    // B1b L11: a decision's plan text ("gather Wood 4 → craft WoodMiningPick 1 → …") as the goal keys of its steps
    if (e.kind === 'plan_result') {
      r.planKeys = planGoalKeys(r.goal);
      for (const k of r.planKeys) { if (!this.byPlanKey.has(k)) this.byPlanKey.set(k, []); this.byPlanKey.get(k).push(idx); }
    }
  }

  // A place for events without one (old fights, boss_seen, item_first): the nearest event of the same run that has a
  // cell. Marked as estimated.
  placeOf(r) { return placeOf(new FileStore(this), r); }
  areaOf(r) { return areaOf(new FileStore(this), r); }

  objectsInMemory() {
    const s = new Set();
    for (const k of this.byEnt.keys()) if (k.startsWith('o:') || k.startsWith('n:')) s.add(k);
    return s;
  }
}

// ---------------------------------------------------------------- one character's context

// Everything one request needs: the index, the open view, the play time and tile now, memory.json (base, ores,
// stations). viewCache keeps the last good view per character (never null).

const viewCache = new Map();
const EMPTY_KNOWN = { seenId: [], heldId: [], tiles: [], dropSrc: [], dropItem: [], foughtId: [], patterns: [], variants: [] };

const knownCache = new Map();
function knownAt(kj) {
  const atNum = (ids, ts) => { const m = new Map(); (ids || []).forEach((id, i) => { if (Number.isFinite(+id)) m.set(+id, Number.isFinite(+(ts || [])[i]) ? +ts[i] : 0); }); return m; };
  const atStr = (keys, ts) => { const m = new Map(); (keys || []).forEach((k, i) => { const s = String(k || ''); if (s) m.set(s, Number.isFinite(+(ts || [])[i]) ? +ts[i] : 0); }); return m; };
  return {
    seen: atNum(kj.seenId, kj.seenAt),
    held: atNum(kj.heldId, kj.heldAt),
    fought: atNum(kj.foughtId, kj.foughtAt),
    patterns: atStr(kj.patterns, kj.patternsAt),
    variants: atStr(kj.variants, kj.variantsAt),
  };
}

// ---------------------------------------------------------------- what this character heard (B4, 2026-11-15)
// The world talk file AIPlayers/<world>/chat.jsonl (the mod's M2, Core/AIChatLog.cs AIChatFile; impl-M2.md): one line per
// line of the world talk — every member's say (the whole text) and every host line with a mention, whoever it named; the
// M2 addition (user decision): every host line, with or without @ (to [], to_all false), and the notices the game or the
// mod shows in the chat window (role "notice": nobody's words, shown apart as 채팅창 알림). A line of any other role is
// not read.
// Line v1: {v, id "<sess>.<seq>", sess, seq, t (unix s), clock (local ISO), play, play_of, plays {member: play s}, world,
// from_id "host"|member, from, role "host"|"member"|"notice", to [member ids], to_names, to_all, text, tile [x,y]|null}.
// Read for one character (heardOf), a line is one of:
// - its own say (from_id = this member): left out — the same words are its own chat event (role me) in events.jsonl;
// - a host line that named it (to has it): the same words are its chat event role host (an instruction to it) — left out
//   when that event is there (same text, t within HEARD_MATCH_S; the event keeps the whole text — sameLine); kept, marked, when not
//   (the mod could not give it: the member was not in the world yet);
// - anything else — another member's say, a host line to other members or to nobody — is what it heard (들은 말);
//   a notice is kept too, as a notice.
// Heard lines are never events of this character: not in byEnt, not counted as 나눈 말 / 부탁받은 일 / 만나 본 것; they are
// shown in their own sections ("들은 말"), each with its time on this character's play clock ("N분 전") and the real clock.
// The time on its clock: plays[this member] (its play then), else play when play_of is this member — kept only when it
// agrees with its own time line (heardRow). Q4 (user decision 2026-11-23): a line said while it was not in the world or
// before its record began (play -1, no plays) is not what it heard and is not shown.
// v2 notices kept out of the default results: the mod's answers to /ai commands (command) always; the game's own notices
// (game: item gained, durability …, on the host's screen — not this character's) unless a word asks for them (find) or the
// notices of a window are asked for ({"q":"when","kind":"notice"}: every kind)

const chatCache = new Map();   // file -> {offset, partial, lines, extra, ids}: read once, then only what was appended
function readChat(file) {
  let size = -1;
  try { size = fs.statSync(file).size; } catch { chatCache.delete(file); return null; }
  let c = chatCache.get(file);
  if (!c || size < c.offset) chatCache.set(file, c = { offset: 0, partial: Buffer.alloc(0), lines: [], extra: [], ids: new Set() });
  // review-B4 M-4: read in chunks of CHAT_CHUNK (a file of hundreds of MB never becomes one string: 560 MB threw "Cannot
  // create a string longer than …" and, the offset moved first, left the heard lines empty with no sign). Each chunk's whole
  // lines are decoded, then the offset moves — a failure keeps the offset, logs once and the next context reads on from
  // there. A line longer than CHAT_LINE_MAX (no line break: a broken file) is skipped to its end.
  if (size > c.offset) {
    let fd = null;
    try {
      fd = fs.openSync(file, 'r');
      while (c.offset < size) {
        const buf = Buffer.alloc(Math.min(CHAT_CHUNK, size - c.offset));
        const got = fs.readSync(fd, buf, 0, buf.length, c.offset);
        if (got <= 0) break;
        const all = c.partial.length ? Buffer.concat([c.partial, buf.subarray(0, got)]) : buf.subarray(0, got), nl = all.lastIndexOf(0x0a);
        if (nl < 0) {
          if (all.length > CHAT_LINE_MAX) { c.partial = Buffer.alloc(0); c.skip = true; } else c.partial = Buffer.from(all);
          c.offset += got; continue;
        }
        let text = all.subarray(0, nl + 1).toString('utf8');
        if (!c.bomDone) { text = text.replace(/^﻿/, ''); c.bomDone = true; }   // the file's first line
        const ls = text.split('\n');
        if (c.skip) { ls.shift(); c.skip = false; }   // the rest of a line too long to read
        for (const l of ls) chatTake(c, l);
        c.partial = Buffer.from(all.subarray(nl + 1));
        c.offset += got;
      }
    } catch (e) {
      const why = String(e?.message || e).slice(0, 200);
      if (c.warned !== why) { c.warned = why; console.error(`[memgraph] chat.jsonl: reading stopped at byte ${c.offset} of ${size} (${why}); the heard lines read so far are kept, the next query reads on`); }
    } finally { if (fd != null) try { fs.closeSync(fd); } catch { /* closed */ } }
  }
  return c;
}
let CHAT_CHUNK = 8 << 20, CHAT_LINE_MAX = 4 << 20;
// tests only: small chunks and a small line cap (memgraph.test 12-2)
export function _chatReadSizes(chunk = 8 << 20, lineMax = 4 << 20) { CHAT_CHUNK = chunk; CHAT_LINE_MAX = lineMax; chatCache.clear(); }
export function chatTake(c, l) {
  if (!l.trim()) return;
  // the game's notices and the answers to /ai commands (v2; maybe one per item picked up, the file is never rotated):
  // kept as text, read only when asked for (extraOf). The C# writes the key compact, and a
  // quote inside a text value is escaped, so the token is the field itself.
  if (l.includes('"notice_kind":"memsql"')) return;   // B10: the memory database's own notes (OMIT_KINDS)
  if (l.includes('"notice_kind":"game"') || l.includes('"notice_kind":"command"')) { c.extra.push(l); return; }
  const h = chatLine(l, c.ids);
  if (!h) return;
  if (OMIT_KINDS.includes(h.noticeKind)) { c.ids.delete(h.id); return; }   // (written another way)
  if (EXTRA_KINDS.includes(h.noticeKind)) { c.extra.push(l); c.ids.delete(h.id); return; }   // (written another way)
  c.lines.push(h);
}
// 기억DB 빠르게 (2026-11-26): chatTake split in two for the database's heard lines (memstore-db.mjs readHeard), which put the
// same lines in again in another order after a talk part — what one line is, read once (chatClass: no ids, so the same for
// every order), and what it does to a chat state (chatApply). chatApply(c, chatClass(l)) = chatTake(c, l) for every c and l:
// a line whose id c already has is dropped as chatLine drops it (memdb-fast.test checks the two on every kind of line).
// kind: 0 nothing, 1 a heard line (pay: the line as read), 2 a notice kept as text (pay: the text), 3 a line of a kind left
// out (pay: its id), 4 a notice of a kind kept as text (pay: [id, text])
export function chatClass(l) {
  if (!l.trim() || l.includes('"notice_kind":"memsql"')) return [0, null];
  if (l.includes('"notice_kind":"game"') || l.includes('"notice_kind":"command"')) return [2, l];
  const h = chatLine(l, new Set());
  if (!h) return [0, null];
  if (OMIT_KINDS.includes(h.noticeKind)) return [3, h.id];
  if (EXTRA_KINDS.includes(h.noticeKind)) return [4, [h.id, l]];
  return [1, h];
}
export function chatApply(c, kind, pay) {
  if (kind === 1) { if (!c.ids.has(pay.id)) { c.ids.add(pay.id); c.lines.push(pay); } return; }
  if (kind === 2 || (kind === 4 && !c.ids.has(pay[0]))) c.extra.push(kind === 2 ? pay : pay[1]);
}
// one line of the file -> the line as read, or null (broken, a repeated id, an unknown role). v1 (5e601a3d, no v): in_talk,
// and a host line had a mention.
export function chatLine(l, ids) {
  let o; try { o = JSON.parse(l); } catch { return null; }
  if (!o || typeof o !== 'object' || typeof o.id !== 'string' || !o.id || ids.has(o.id) || typeof o.text !== 'string') return null;
  // role: host (the host's words, with or without @), member (a member's say), notice (what the game or the mod showed in
  // the chat window: nobody's words); none (not written): by from_id; any other role: not read
  const role = o.role == null ? (o.from_id === 'host' ? 'host' : 'member') : String(o.role);
  if (!HEARD_ROLES.includes(role)) return null;
  ids.add(o.id);
  const arr = (x) => (Array.isArray(x) ? x.map(String) : []), v1 = o.v == null || +o.v < 2;
  return { id: o.id, t: +o.t || 0, clock: typeof o.clock === 'string' ? o.clock : '', play: Number.isFinite(+o.play) ? +o.play : -1, playOf: String(o.play_of || ''),
    plays: o.plays && typeof o.plays === 'object' ? o.plays : {}, fromId: String(o.from_id || ''), from: String(o.from || ''), host: role === 'host', notice: role === 'notice',
    mention: role === 'host' ? (v1 ? true : !!o.mention) : false, inTalk: v1 ? true : !!o.in_talk,
    noticeKind: role === 'notice' ? String(o.notice_kind || '') : '', source: String(o.source || ''), gameType: o.game && typeof o.game === 'object' ? String(o.game.type || '') : '',
    to: arr(o.to), toNames: arr(o.to_names), toAll: !!o.to_all, text: o.text, tile: Array.isArray(o.tile) && o.tile.length === 2 && o.tile.every(Number.isFinite) ? [o.tile[0], o.tile[1]] : null };
}
// the game / command notices as read lines, once per file length
export function extraOf(c) {
  if (c._extra && c._extra.n === c.extra.length && c._extra.first === c.extra[0]) return c._extra.lines;
  const ids = new Set(), lines = [];
  for (const l of c.extra) { const h = chatLine(l, ids); if (h && h.notice) lines.push(h); }
  c._extra = { n: c.extra.length, first: c.extra[0], lines };
  return lines;
}

const travelCache = new Map();   // file -> {mt, size, exits, seen}
function readTravelData(file) {
  let st; try { st = fs.statSync(file); } catch { travelCache.delete(file); return { mt: 0, exits: [], seen: new Set() }; }
  const c = travelCache.get(file);
  if (c && c.mt === st.mtimeMs && c.size === st.size) return c;
  let exits = [];
  const seen = new Set();
  try {
    const d = readJson(file), keys = d.exitKeys || [];
    for (let i = 0; i < keys.length; i++) {
      const m = /^g:(-?\d+),(-?\d+):([EWNS])$/.exec(String(keys[i]));
      if (!m) continue;
      exits.push({ key: String(keys[i]), x: +m[1], y: +m[2], dir: m[3], outcome: String((d.exitOutcomes || [])[i] || ''), steps: +(d.exitSteps || [])[i] || 0, visits: +(d.exitVisits || [])[i] || 0, seq: +(d.exitSeq || [])[i] || 0 });
    }
    const xy = d.xy, walk = d.walk;
    if (Array.isArray(xy) && Array.isArray(walk)) {
      for (let i = 0; i < walk.length && i * 2 + 1 < xy.length; i++) seen.add(`${xy[i * 2]},${xy[i * 2 + 1]}`);
    }
  } catch { exits = []; seen.clear(); }
  const entry = { mt: st.mtimeMs, size: st.size, exits, seen };
  travelCache.set(file, entry);
  return entry;
}
function readTravel(file) { return readTravelData(file).exits; }

// known.json as the view of the game knowledge it opens and the times (the last good view kept per character)
function readKnownState(ck, game) {
  let view = viewCache.get(ck) || null, viewNote = '', known = knownCache.get(ck) || null;
  if (game) {
    try { const kj = readJson(path.join(ck, 'known.json')); view = kg.openView(game, kj); viewCache.set(ck, view); known = { ...knownAt(kj), input: kj }; knownCache.set(ck, known); }
    catch { if (!view) { view = kg.openView(game, EMPTY_KNOWN); viewNote = 'known.json 없음: 열린 게임 지식 없음'; } else viewNote = 'known.json을 못 읽어 직전 것을 씀'; }
  }
  return { view, viewNote, known };
}

function readState({ root, world, member, game, index }, withKnown = true) {
  const dir = path.join(root, world, member);
  index.game = game;
  index.refresh();
  let play = index.maxPlay, statePlay = null;
  try { const st = readJson(path.join(dir, 'exp_state.json')); if (typeof st.play === 'number') { statePlay = st.play; play = Math.max(play, st.play); } } catch { /* keep the log's */ }
  // 기억DB 빠르게 (2026-11-26): withKnown false — the read switch on, where the database answers — leaves known.json for later
  // (readKnownState, FileStore.completeKnown: only when the files answer the decision); its keys stay in their place
  const { view, viewNote, known } = withKnown ? readKnownState(dir, game) : { view: undefined, viewNote: undefined, known: undefined };
  let mem = null, memSaved = 0;
  // (B13 재실기 R2, HEAD: the shadow comparison's "the database knows first" reads when the file was last saved — its mtime
  // taken BEFORE the read, so a save between the two makes the file look older, never newer, than what was read)
  try { memSaved = fs.statSync(path.join(dir, 'memory.json')).mtimeMs / 1000; } catch { memSaved = 0; }
  try { mem = readJson(path.join(dir, 'memory.json')); } catch { mem = null; }
  // 제작쪽 실기결함 2 (2026-11-13): the world's bases (one set per world, AIPlayers/<world>/bases.json, Core/AIWorldBases.cs)
  let bases = null;
  try { bases = readJson(path.join(root, world, 'bases.json')); } catch { bases = null; }

  // statePlay: exp_state.json's play alone (기억 SQLite B7: a DbStore's play is the database's latest play and this one)
  return { dir, world, member, chatFile: path.join(root, world, 'chat.jsonl'), play, statePlay, view, viewNote, known, mem, bases, memSaved };
}

// ---------------------------------------------------------------- B7a: the spatial memory and the heard lines as store data
// (기억 SQLite B7a, design-v3 3.1). What the LINKS sections read, normalised so that another store (DbStore, B11) can give
// the same lists without rebuilding the files' own shapes. The query code keeps what both stores share: the unnamed-thing
// filter (it needs the game graph), the bodies of water, the blocked / dead-end split, the base dead ends, ctx._sp.

// ---------------------------------------------------------------- the interaction record (the mod's AIActLog, Core/AIActFact.cs)
const str = (v) => (v == null ? '' : String(v));
// {thing: how many}; null when it was not written
const countsOf = (c) => (c && typeof c === 'object' && !Array.isArray(c) ? Object.fromEntries(Object.entries(c).filter(([, n]) => n > 0)) : null);
const tileOf = (t) => (Array.isArray(t) && t.length >= 2 && Number.isFinite(+t[0]) && Number.isFinite(+t[1]) ? [+t[0], +t[1]] : null);
// an act event's d -> the row's fields
export function actOf(d) {
  const tg = d.target && typeof d.target === 'object' ? d.target : {}, s = d.state && typeof d.state === 'object' ? d.state : {};
  const cut = s.cut && typeof s.cut === 'object' && !Array.isArray(s.cut) ? Object.fromEntries(Object.entries(s.cut).map(([k, v]) => [k, +v || 0])) : null;
  return {
    act: str(d.act), key: str(d.key), item: str(d.item), stepItem: str(d.step_item), res: str(d.res),
    ...(d.act === 'cook.put' && typeof d.second === 'string' ? { second: d.second } : {}),
    target: { type: str(tg.type), name: str(tg.name), where: str(tg.where), rect: Array.isArray(tg.rect) && tg.rect.length === 4 ? tg.rect.map(Number) : null },
    state: {
      ...(tileAxis(s.way_id) && s.way_id > 0 && Array.isArray(s.way_at) && s.way_at.length === 2 && s.way_at.every(tileAxis)
        ? { wayId: s.way_id, wayAt: s.way_at } : {}),
      tileset: typeof s.tileset === 'string' ? s.tileset : null, was: typeof s.was === 'string' ? s.was : null, crop: typeof s.crop === 'string' ? s.crop : null,
      cut, cutTiles: Array.isArray(s.cut_tiles) ? s.cut_tiles.filter((t) => tileOf(t)).map((t) => [+t[0], +t[1], str(t[2])]) : [], cutMore: +s.cut_more || 0,
      seedGrounds: Array.isArray(s.seed_grounds) ? s.seed_grounds.map(String) : null,
    },
    why: str(d.why), whyCode: str(d.why_code), detail: str(d.detail),
  };
}
const orderId = (n) => observedCount(n) && n > 0;
// undefined: older record, null: malformed, []: the goal was known to carry no order.
const orderIds = (ids) => ids === undefined ? undefined
  : Array.isArray(ids) && ids.every(orderId) ? [...new Set(ids)].sort((a, b) => a - b) : null;
const tileAxis = (n) => Number.isInteger(n) && n >= -0x80000000 && n <= 0x7fffffff;

function actSumOf(a) {
  const sum = { act: str(a.act), item: str(a.item), where: str(a.where), ok: +a.ok || 0, fail: +a.fail || 0,
    tiles: [], tilesMore: +a.tiles_more || 0, tilesets: a.tilesets && typeof a.tilesets === 'object' ? { ...a.tilesets } : {} };
  if (!observedCount(a.ok)) sum.okUnknown = true;
  if (!observedCount(a.fail)) sum.failUnknown = true;
  if (a.tiles === undefined) sum.tilesMissing = true;
  if (a.tiles_more !== undefined && !observedCount(a.tiles_more)) sum.moreUnknown = true;
  // Keep fail-recheck's normalised array. Recall must not turn null, a string or a fraction into a successful tile.
  if (Array.isArray(a.tiles)) for (const t of a.tiles) {
    const valid = Array.isArray(t) && tileAxis(t[0]) && tileAxis(t[1]);
    const pair = tileOf(t);
    if (!pair) { sum.skippedTiles = (sum.skippedTiles || 0) + 1; continue; }
    if (!valid) (sum.invalidTiles ??= []).push(sum.tiles.length);
    if (t.length > 2) pair.push(str(t[2]));
    sum.tiles.push(pair);
  }
  return sum;
}

// a goal_end's d -> the run's mode, where, acts (each only when written: an older run reads as before)
export function runActsOf(d) {
  const o = {};
  if (typeof d.mode === 'string') o.mode = d.mode;
  if (typeof d.where === 'string') o.where = d.where;
  if (Array.isArray(d.acts)) o.acts = d.acts.filter((a) => a && typeof a === 'object' && a.act).map(actSumOf);
  if (Number.isFinite(+d.acts_fail_more) && +d.acts_fail_more > 0) o.actsFailMore = +d.acts_fail_more;
  if (o.actsFailMore && !observedCount(d.acts_fail_more)) o.failMoreUnknown = true;
  return o;
}

const num = (a, i) => (Array.isArray(a) && Number.isFinite(+a[i]) ? +a[i] : 0);
// the world's shared field (AIPlayers/<world>/farm-plots.json, the mod's AIFarmPlotBook) beside a member's folder -> [{x, y, t}] by (x, y);
// no file or a broken one: []
export function readFarmPlots(dir) {
  let d = null;
  try { d = readJson(path.join(dir, '..', 'farm-plots.json')); } catch { d = null; }
  const l = [];
  for (const r of (d && Array.isArray(d.plots) ? d.plots : [])) if (Array.isArray(r) && r.length >= 3 && Number.isFinite(+r[0]) && Number.isFinite(+r[1])) l.push({ x: +r[0], y: +r[1], t: +r[2] || 0 });
  return l.sort((a, b) => a.x - b.x || a.y - b.y);
}
// memory.json -> {stations, ores, chests, farm, water, finds, findsKept, noDamage} (the arrays as the mod writes them, AIMemory.cs)
function memSpatial(m) {
  const pts = (ids, xy, seen, placed, kind) => (ids || []).map((id, i) => ({ kind, id: +id, key: `o:${id}`, x: num(xy, 2 * i), y: num(xy, 2 * i + 1), seen: num(seen, i), placed: num(placed, i) !== 0, i })).filter((p) => Array.isArray(xy) && Number.isFinite(+xy[2 * p.i + 1]));
  // 검수 중-1: a seen cooking pot is in both lists (AICook's known pots and AIMemory's stations) — one thing per id and tile,
  // placed when either says so, seen at the later time
  const stations = [];
  for (const p of [...pts(m.stationId, m.stationXY, m.stationSeen, m.stationPlaced, 'station'), ...pts(m.potId, m.potXY, m.potSeen, null, 'station')]) {
    const o = stations.find((x) => x.id === p.id && x.x === p.x && x.y === p.y);
    if (o) { o.placed = o.placed || p.placed; o.seen = Math.max(o.seen, p.seen); } else stations.push(p);
  }
  const ores = pts(m.oreId, m.oreXY, m.oreSeen, null, 'ore');
  const chests = pts(m.chestId, m.chestXY, m.chestSeen, m.chestPlaced, 'chest').map((c) => ({ ...c, opened: num(m.chestOpened, c.i), slots: num(m.chestSlots, 2 * c.i), free: num(m.chestSlots, 2 * c.i + 1), items: [] }));
  const ci = m.chestItems || [];
  for (let i = 0; i + 2 < ci.length; i += 3) { const c = chests.find((x) => x.i === +ci[i]); if (c && +ci[i + 2] > 0) c.items.push({ key: `o:${ci[i + 1]}`, n: +ci[i + 2] }); }
  for (const c of chests) c.items.sort((a, b) => b.n - a.n || +a.key.slice(2) - +b.key.slice(2));
  const tiles = (xy, t) => { const o = []; for (let i = 0; Array.isArray(xy) && 2 * i + 1 < xy.length; i++) o.push({ x: +xy[2 * i], y: +xy[2 * i + 1], t: num(t, i) }); return o; };
  // 희귀 자연 채집물 (AIRareFinds): {kind 'find', id, key, x, y (base tile), w, h, first, seen}; findsKept: the file has the
  // arrays (this mod keeps where they were seen — an older file does not); noDamage: objects hit without damage {id, x, y, t}
  const finds = (Array.isArray(m.findId) ? m.findId : []).map((id, i) => ({ kind: 'find', id: +id, key: `o:${id}`, x: num(m.findXY, 2 * i), y: num(m.findXY, 2 * i + 1),
    w: Math.max(1, num(m.findWH, 2 * i)), h: Math.max(1, num(m.findWH, 2 * i + 1)), first: num(m.findFirst, i), seen: num(m.findSeen, i), placed: false, i }))
    .filter((p) => Array.isArray(m.findXY) && Number.isFinite(+m.findXY[2 * p.i + 1]));
  const noDamage = (Array.isArray(m.noDmgId) ? m.noDmgId : []).map((id, i) => ({ id: +id, x: num(m.noDmgXY, 2 * i), y: num(m.noDmgXY, 2 * i + 1), t: num(m.noDmgSeen, i) }));
  return { stations, ores, chests, farm: [], water: tiles(m.waterXY, m.waterSeen), finds, findsKept: Array.isArray(m.findId), noDamage };
}

// the heard lines of one member (memory.mjs heardOf reads them): per member and chat file state, kept while neither the
// file nor the member's rows changed. Whether it heard a line is the time line rule (heardRow, Q4 / D2): a line it was not
// there for (away, before its record) is not in the list.
const heardCache = new WeakMap();
function fileHeard(store, file) {
  const c = readChat(file);
  if (!c) return null;
  const rows = store.rows(), member = store.member, hit = heardCache.get(rows);
  if (hit && hit.member === member && hit.lines === c.lines && hit.n === c.lines.length && hit.x === c.extra.length && hit.x0 === c.extra[0] && hit.ev === rows.length) return hit.v;
  const who = { member, store };
  const lines = [];
  let lastT = 0;
  for (const [n, h] of c.lines.entries()) {
    if (h.t > lastT) lastT = h.t;
    const x = heardRow(who, h, false, n);
    if (!x.away) lines.push({ h, n, play: x.play });
  }
  let ex = null;
  const v = {
    lines, lastT, extraCount: c.extra.length,
    // the game / command notices it was there for, in the file's order
    extra: () => ex || (ex = extraOf(c).map((h, n) => ({ h, n, x: heardRow(who, h, false, n) })).filter(({ x }) => !x.away).map(({ h, n, x }) => ({ h, n, play: x.play }))),
    // every game / command notice, whoever was there (B11 재검수: the hold / on / off windows of H6)
    notices: () => extraOf(c),
  };
  heardCache.set(rows, { member, lines: c.lines, n: c.lines.length, x: c.extra.length, x0: c.extra[0], ev: rows.length, v });
  return v;
}

// D4 (the order of every spatial list, B7a) as one function both stores use (기억 SQLite B11: DbStore.spatial gives its lists
// through it too, so the two orders are the same by construction): stations, ores, chests, finds by (kind, ObjectID number,
// x, y); farm, water by (x, y); exits by (x, y, dir); avoid by (x, y, r, set, why). In place; returns sp.
const strCmp = (a, b) => (a < b ? -1 : a > b ? 1 : 0), byXY = (a, b) => a.x - b.x || a.y - b.y;
export function sortSpatial(sp) {
  const byThing = (a, b) => strCmp(a.kind, b.kind) || a.id - b.id || byXY(a, b);
  for (const k of ['stations', 'ores', 'chests', 'finds']) sp[k].sort(byThing);
  sp.farm.sort(byXY); sp.water.sort(byXY);
  sp.avoid.sort((a, b) => byXY(a, b) || a.r - b.r || a.set - b.set || strCmp(a.why, b.why));
  sp.exits.sort((a, b) => byXY(a, b) || strCmp(a.dir, b.dir));
  return sp;
}

function filePoints(memory) {
  if (!memory) return [];
  const points = [];
  function add(ids = [], xy, kind, fromPotMemory = false) {
    if (!ids || !xy) return;
    for (let i = 0; i < ids.length; i++) {
      const x = xy[2 * i], y = xy[2 * i + 1];
      if (Number.isFinite(+x) && Number.isFinite(+y)) points.push({ kind, id: ids[i], x, y, fromPotMemory });
    }
  }
  add(memory.chestId, memory.chestXY, 'chest');
  add(memory.oreId, memory.oreXY, 'ore');
  add(memory.stationId, memory.stationXY, 'station');
  add(memory.potId, memory.potXY, 'station', true);
  return points.sort((a, b) => (a.kind < b.kind ? -1 : a.kind > b.kind ? 1 : 0)
    || a.id - b.id || a.x - b.x || a.y - b.y);
}

/**
 * MemStore reads one member's records. rows({ kinds, playFrom, playTo,
 * utcFrom, utcTo }), row(id), byKey(key), named(key) and byRun(id) return the
 * same event objects. runs(), run(id) and runsByKey(key) address attempts.
 * meta(), known(), mem(), bases() and memPoints() use that member's files.
 * place(row), area(row) and meals() derive values from those rows.
 *
 * Per-decision file implementation. Event rows retain file order
 * and identity across key/run lookups. Time range endpoints are inclusive.
 * Member state and view are captured at open; travel and avoid files are lazy.
 * The append-only index is shared between decisions of one world/member.
 */
const rowMaps = new WeakMap();   // index -> {ev (the rows array read), n (rows read), map id -> first row} (FileStore.row)
export class FileStore {
  constructor(index, state = {}) {
    this.index = index;
    this.state = state;
    // A replay can inject an event index from a separate directory. Travel
    // and avoid files always belong to the requested character's context.
    this.dir = state.dir ?? index.dir;
    // (a replay context built by hand may have no member: the folder's name is the member id)
    this.member = state.member ?? path.basename(this.dir || '');
    this.knowledge = {
      seen: state.known?.seen,
      held: state.known?.held,
      fought: state.known?.fought,
      patterns: state.known?.patterns,
      variants: state.known?.variants,
      input: state.known?.input ?? EMPTY_KNOWN,
      view: state.view ?? null,
      viewNote: state.viewNote ?? '',
    };
  }

  static open({ root = AIPLAYERS, world, member, game, index }, { known = true } = {}) {
    index ??= new MemIndex(path.join(root, world, member), game);
    return new FileStore(index, readState({ root, world, member, game, index }, known));
  }
  // 기억DB 빠르게: a state opened without known.json (open's known false) given it now, in place (memory.mjs openMemory)
  static completeKnown(state, game) { Object.assign(state, readKnownState(state.dir, game)); return state; }

  meta() {
    const { ev, maxPlay, lastCond } = this.index;
    return { count: ev.length, maxPlay, lastCond, firstId: ev[0]?.id, lastId: ev.at(-1)?.id,
      play: this.state.play ?? maxPlay, hostName: this.index.hostName() };
  }

  rows({ kinds, playFrom, playTo, utcFrom, utcTo } = {}) {
    const rows = this.index.ev;
    if (!kinds && playFrom == null && playTo == null && utcFrom == null && utcTo == null) return rows;
    return rows.filter(r => (!kinds || kinds.includes(r.kind)) && (playFrom == null || r.play >= playFrom)
      && (playTo == null || r.play <= playTo) && (utcFrom == null || r.t >= utcFrom) && (utcTo == null || r.t <= utcTo));
  }

  // Join-end rows omitted from recall are available to the observation log.
  observationRows() {
    return { rows: this.rows(), excluded: this.index.filtered?.() || [], rebuilds: this.index.rebuilds || 0 };
  }
  // 기억DB 빠르게 (조사 2.4-C: about / find / runLine call it for every hit — a scan of every row each time): the first row of each
  // id through a Map kept per index, read on as the append-only rows grow and made again when they are another array (reset) or
  // shorter; the same answer as rows.find(r => r.id === id) — any id not a number (or NaN) still goes through find
  row(id) {
    const ev = this.index.ev;
    if (typeof id !== 'number' || id !== id) return ev.find(r => r.id === id) ?? null;
    let m = rowMaps.get(this.index);
    if (!m || m.ev !== ev || m.n > ev.length) rowMaps.set(this.index, m = { ev, n: 0, map: new Map() });
    for (; m.n < ev.length; m.n++) { const r = ev[m.n]; if (!m.map.has(r.id)) m.map.set(r.id, r); }
    return m.map.get(id) ?? null;
  }
  // the event's own fields (d) as written in events*.jsonl: read from the files each time, null when not there
  raw(id) {
    if (!this.row(id)) return null;
    let names = [];
    try { names = fs.readdirSync(this.index.dir).filter((f) => /^events(-.*)?\.jsonl$/.test(f)); } catch { return null; }
    const at = Buffer.from(`"id":${id}`);
    for (const f of names) {
      const b = fs.readFileSync(path.join(this.index.dir, f));
      for (let i = b.indexOf(at); i >= 0; i = b.indexOf(at, i + 1)) {
        if (b[i + at.length] >= 0x30 && b[i + at.length] <= 0x39) continue;   // a longer number
        const end = b.indexOf(0x0a, i);
        try { const e = JSON.parse(b.subarray(b.lastIndexOf(0x0a, i) + 1, end < 0 ? b.length : end).toString('utf8').replace(/^\uFEFF/, '')); if (e.id === id) return e.d || {}; } catch { /* not a whole line */ }
      }
    }
    return null;
  }
  #indexed(map, key) { return (map.get(key) || []).map(i => this.index.ev[i]); }
  byKey(k) { return this.#indexed(this.index.byEnt, k); }
  keys(prefix = '') { return [...this.index.byEnt.keys()].filter(k => k.startsWith(prefix)); }
  has(k) { return this.index.byEnt.has(k); }
  count(k) { return this.index.byEnt.get(k)?.length ?? 0; }
  named(k) { return this.#indexed(this.index.byNamed, k); }
  selfNamed(k) { return this.#indexed(this.index.bySelfNamed, k); }
  plans(k) { return this.#indexed(this.index.byPlanKey, k); }
  planKeys() { return this.index.byPlanKey.keys(); }
  byRun(run) { return this.#indexed(this.index.byRun, run); }
  runs() { return this.index.runs.values(); }
  run(id) { return this.index.runs?.get(id) ?? null; }
  runsByKey(k) { return (this.index.byKey.get(k) || []).map(id => this.run(id)).filter(Boolean); }
  runKeys() { return this.index.byKey.keys(); }
  place(r) { return placeOf(this, r); }
  area(r) { return areaOf(this, r); }
  objKey(name) { return this.index.objKey(name); }
  known() { return this.knowledge; }
  mem() { return this.state.mem; }
  bases() { return this.state.bases; }
  memPoints() { return this.points ??= filePoints(this.mem()); }
  meals() { return mealsOf(this); }
  losses() { return lossesOf(this); }
  exits() { return readTravel(path.join(this.dir, 'travel-memory.json')); }
  // (B13 R2: when the files read were saved — unix s, 0 none; travel-memory.json's from readTravel's stat before its read)
  savedAt(name) { if (name === 'memory.json') return this.state.memSaved || 0; if (name === 'travel-memory.json') return readTravelData(path.join(this.dir, name)).mt / 1000; return 0; }
  avoidZones() {
    try { return readJson(path.join(this.dir, 'avoid-zones.json')).zones || []; }
    catch { return []; }
  }
  // B7a (design-v3 3.1-1): the spatial memory as lists — {stations (pots merged in), ores, chests (+items, opened, slots,
  // free), farm, water ({x, y, t}), seen, visited (Sets of "cx,cy", 4x4-tile cells), exits ({key, x, y, dir, outcome,
  // steps, visits, seq}), avoid ({x, y, r, why, set}), finds (rare natural finds {id, key, x, y, w, h, first, seen}, ordered as
  // stations), findsKept (the memory keeps the finds' places), noDamage ({id, x, y, t}: hit without damage there)}. Every thing remembered, named or not (the query drops the
  // unnamed). Read when asked; the query keeps the result per decision (ctx._sp).
  // Order (D4, the second ordering exception after memPoints 847a3b7c, approved 2026-11-23): stations, ores, chests by
  // (kind, ObjectID number, x, y); farm, water by (x, y); exits by (x, y, dir); avoid by (x, y, r, set, why) — never the
  // files' array order, which a database cannot give back (C# Dictionary order: the ore kinds line, ties of equal
  // distance, find's latest-first exits when seq is the same).
  spatial() {
    const sp = memSpatial(this.mem() || {});
    const farm = readFarmPlots(this.dir);   // the field is the world's, not a member's memory
    let avoid = [];
    try { avoid = this.avoidZones().filter((z) => z && Number.isFinite(+z.x) && Number.isFinite(+z.y)).map((z) => ({ x: +z.x, y: +z.y, r: +z.r || 0, why: String(z.why || ''), set: +z.set || 0 })); } catch { avoid = []; }
    const tr = readTravelData(path.join(this.dir, 'travel-memory.json'));
    return sortSpatial({ stations: sp.stations, ores: sp.ores, chests: sp.chests, farm, water: sp.water, seen: tr.seen, exits: tr.exits.map((e) => ({ ...e })), avoid, finds: sp.finds, findsKept: sp.findsKept, noDamage: sp.noDamage });
  }
  // B7a (design-v3 3.1-3): the world talk lines this member was there for — null without the world talk file, else
  // {lines [{h, n, play}] (h the line as read, n its place in the file, play this member's play then; file order),
  // lastT (the latest line's t, whoever heard it), extraCount (game / command notices), extra() (those it was there
  // for, as lines)}. Its own words and the
  // host lines to it are in the list: heardOf leaves them out.
  heard() { return fileHeard(this, this.state.chatFile ?? path.join(path.dirname(this.dir), 'chat.jsonl')); }
  // B7a (design-v3 3.1-4): the base points (files for every store) — {world: bases.json {main, outposts} as written, or
  // null without a version 1 file; own: this member's memory.json base [x, y] when set, else null}
  base() {
    const B = this.bases(), m = this.mem();
    return { world: B && B.version === 1 ? { main: B.main, outposts: B.outposts } : null,
      own: m?.baseSet && Array.isArray(m.baseXY) ? [m.baseXY[0], m.baseXY[1]] : null };
  }
}

export const asStore = value => typeof value.rows === 'function' ? value : new FileStore(value);

// Replay clients may supply an existing index and its per-decision file state.
const legacyContexts = new WeakMap();
export function withMemoryStore(ctx) {
  if (!ctx || ctx.store || !ctx.idx) return ctx;
  let adapter = legacyContexts.get(ctx);
  if (!adapter) {
    // Inherit the caller's live decision fields (including play and view).
    // The two lazy results belong to the original context, just as they do
    // for a context returned by openMemory.
    adapter = Object.create(ctx, {
      store: { value: new FileStore(ctx.idx, ctx) },
      _sp: { get: () => ctx._sp, set: value => { ctx._sp = value; } },
      _memPts: { get: () => ctx._memPts, set: value => { ctx._memPts = value; } },
    });
    legacyContexts.set(ctx, adapter);
  }
  return adapter;
}
