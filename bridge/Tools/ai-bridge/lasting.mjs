// lasting.mjs — what lasts past a join, per world: the direction (one for the world), each member's standing roles and
// promises, and each member's project. The members write them in their answers (the fields standing / direction /
// project / project_why); the bridge takes those fields out of the answer (the mod never gets them), keeps them in
// AIPlayers/<world>/lasting.json and puts a block "오래 가는 것" at the end of every report turn.
//
// The file (v 1): { v, world, seq, direction: {text, by, at, host, host_text, report} | absent (= DEFAULT_DIRECTION),
//   members: { <id>: { standing: [{id, kind, text, host, host_text, at, changed, report}], closed: [...the same + state,
//   note, close_host_text, closed_at], project: {text, why, at} } } }. Keys this module does not know stay as they are
// (the parsed object is changed in place and written back), so a field can be added at the top or under a member.
// Every change reads the file again and writes it whole (a temp file, then a rename); nothing is cached. A file that
// cannot be read is never written over: that decision gets no block and its fields are not applied.
//
// The rules of an answer's fields:
//   standing   a list (one object alone is a list of one). {text, kind?, order_id?} adds an item: order_id is the id of a
//              host instruction in this report (state.work.host_orders / goal_facts.orders) — its words are copied as host_text;
//              without one the item is kept as written by the member itself. No new item only when one of the member's
//              open items has the same host words and the same text. {id, state: done|drop, note?, order_id?} closes one of
//              the member's own open items; {id, text, kind?} rewords it.
//   direction  {order_id, text}: taken when order_id is an open host instruction of this report (AIHostOrders.IsOpen);
//              the same host words change the direction once, for the member that answered first.
//   project    a string: the member's project ('' removes it); project_why its reason.
// What was not taken (a bad shape, an id that is not the member's, a direction without an open instruction, a file that
// could not be written) is told in the member's next turn, once: the notes are kept in memory and dropped after a turn
// that carried them went to the CLI.
import fs from 'node:fs';
import path from 'node:path';
import { clockRel } from './memrender.mjs';

export const DEFAULT_DIRECTION = '코어를 베이스로 발전시키기';
export const FIELDS = ['standing', 'direction', 'project', 'project_why'];
export const FILE = 'lasting.json';
export const LOG_FILE = 'lasting.jsonl';
const WORLD_RE = /^[0-9a-f]{32}$/;
const OPEN_STATES = new Set(['받음', '따름', '미룸', '막힘']);   // AIHostOrders.IsOpen
const KIND_KO = { role: '역할', promise: '약속' };

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const str = (v) => (typeof v === 'string' ? v.trim() : '');
// AIHostOrders.SameWords: spaces folded, case ignored (the same fold as lastjoin.mjs sameWords)
export const sameWords = (t) => String(t ?? '').trim().split(/\s+/).filter(Boolean).join(' ').toLowerCase();
const orderIdOf = (v) => (Number.isInteger(v) ? v : typeof v === 'string' && /^\d+$/.test(v.trim()) ? +v.trim() : null);

// The four fields of an answer, taken out of it (the answer object is changed). null when it has none.
export function takeFields(answer) {
  if (!isObj(answer)) return null;
  let w = null;
  for (const k of FIELDS) if (k in answer) { (w = w || {})[k] = answer[k]; delete answer[k]; }
  return w;
}

// The fields as read: the parts with a wrong shape are left out (drops: one line each), the rest is kept.
// -> { standing: [{add: {text, kind, orderId}} | {id, state, note, text, kind, orderId}], direction: {orderId, text} | null,
//      project: string | undefined, projectWhy: string | undefined, drops: [text] }
export function shapeFields(w) {
  const out = { standing: [], direction: null, project: undefined, projectWhy: undefined, drops: [] };
  if (!isObj(w)) return out;
  if (w.standing != null) {
    const list = Array.isArray(w.standing) ? w.standing : [w.standing];
    list.forEach((e, i) => {
      if (!isObj(e)) { out.drops.push(`standing[${i}] — 객체가 아님`); return; }
      const kind = str(e.kind), orderId = orderIdOf(e.order_id), text = str(e.text);
      if (e.id != null) {
        const id = str(e.id);
        if (!id) { out.drops.push(`standing[${i}] — id가 글이 아님`); return; }
        if (e.state != null && e.state !== 'done' && e.state !== 'drop') { out.drops.push(`standing ${id} — state는 done 또는 drop`); return; }
        if (e.state == null && !text) { out.drops.push(`standing ${id} — state나 text가 없음`); return; }
        out.standing.push({ id, state: e.state || '', note: str(e.note), text, kind, orderId });
        return;
      }
      if (!text) { out.drops.push(`standing[${i}] — text가 없음`); return; }
      out.standing.push({ add: { text, kind: kind || 'role', orderId } });
    });
  }
  if (w.direction != null) {
    const d = w.direction;
    if (!isObj(d) || !str(d.text)) out.drops.push('direction — {"order_id", "text"} 꼴이 아님');
    else out.direction = { orderId: orderIdOf(d.order_id), text: str(d.text) };
  }
  if (w.project != null) {
    if (typeof w.project !== 'string') out.drops.push('project — 글이 아님');
    else out.project = w.project.trim();
  }
  if (w.project_why != null) {
    if (typeof w.project_why !== 'string') out.drops.push('project_why — 글이 아님');
    else out.projectWhy = w.project_why.trim();
  }
  return out;
}

// The host instructions of a report: state.work.host_orders plus goal_facts.orders (which retains the latest closed order).
function ordersOf(report, goalFacts = null) {
  const out = [];
  const seen = new Set();
  const add = (o) => {
    if (!isObj(o)) return;
    if (o.id != null) {
      if (seen.has(o.id)) return;
      seen.add(o.id);
    }
    out.push(o);
  };
  if (Array.isArray(report?.state?.work?.host_orders)) {
    for (const o of report.state.work.host_orders) add(o);
  }
  if (goalFacts && goalFacts.known !== false) {
    const gfOrders = goalFacts.orders instanceof Map
      ? [...goalFacts.orders.values()]
      : Array.isArray(goalFacts.orders) ? goalFacts.orders : [];
    for (const o of gfOrders) add(o);
  }
  return out;
}
const orderById = (report, id, goalFacts = null) => (id == null ? null : ordersOf(report, goalFacts).find((o) => o.id === id) || null);

const emptyState = (world) => ({ v: 1, world, seq: 0, members: {} });
const memberOf = (state, id) => {
  if (!isObj(state.members)) state.members = {};
  if (!isObj(state.members[id])) state.members[id] = {};
  const me = state.members[id];
  if (!Array.isArray(me.standing)) me.standing = [];
  if (!Array.isArray(me.closed)) me.closed = [];
  return me;
};
const openOf = (state, id) => (Array.isArray(state?.members?.[id]?.standing) ? state.members[id].standing.filter(isObj) : []);

// One answer's fields applied to the state (the object is changed). fields: shapeFields(). report: this call's report as
// the mod sent it. -> { applied: [{op, ...}], notApplied: [{what, why, text}], changed }
export function applyFields(state, { member, fields, report = {}, goalFacts = null, side = null, hostName = '', nowSec, reportId = null }) {
  const gf = side?.goal ?? goalFacts;
  const applied = [], notApplied = fields.drops.map((t) => ({ what: t.split(' — ')[0], why: 'shape', text: t }));
  const at = Math.round(+nowSec || Date.now() / 1000);
  const me = memberOf(state, member);
  for (const s of fields.standing) {
    if (s.add) {
      const o = orderById(report, s.add.orderId, gf), hostText = o ? String(o.text || '') : '';
      const same = hostText && me.standing.find((x) => isObj(x) && sameWords(x.host_text) === sameWords(hostText) && sameWords(x.text) === sameWords(s.add.text));
      if (same) { applied.push({ op: 'standing_same', id: same.id }); continue; }
      state.seq = (Number.isInteger(state.seq) ? state.seq : 0) + 1;
      const item = { id: `s${state.seq}`, kind: s.add.kind, text: s.add.text, host: hostText ? hostName || '' : '', host_text: hostText, at, changed: at, report: reportId };
      me.standing.push(item);
      applied.push({ op: 'standing_add', id: item.id, kind: item.kind, text: item.text, host_text: hostText });
      continue;
    }
    const i = me.standing.findIndex((x) => isObj(x) && x.id === s.id);
    if (i < 0) { notApplied.push({ what: `standing ${s.id}`, why: 'no_id', text: `standing ${s.id} — 네 열린 항목에 그런 id가 없음` }); continue; }
    const item = me.standing[i];
    if (s.text && !s.state) {
      item.text = s.text; if (s.kind) item.kind = s.kind; item.changed = at; delete item.check;   // a check was of the old words
      applied.push({ op: 'standing_text', id: item.id });
      continue;
    }
    const o = orderById(report, s.orderId, gf);
    me.standing.splice(i, 1);
    me.closed.push({ ...item, state: s.state, note: s.note, close_host_text: o ? String(o.text || '') : '', closed_at: at });
    applied.push({ op: `standing_${s.state}`, id: item.id });
  }
  if (fields.direction) {
    const d = fields.direction, o = orderById(report, d.orderId, gf), cur = isObj(state.direction) ? state.direction : null;
    if (!o || !OPEN_STATES.has(o.state)) notApplied.push({ what: 'direction', why: 'no_open_order', text: 'direction — order_id가 이 보고의 열린 호스트 지시의 id가 아니어서 그대로 둠' });
    else if (cur && cur.by !== member && sameWords(cur.host_text) === sameWords(o.text)) applied.push({ op: 'direction_already', by: cur.by });
    else if (cur && sameWords(cur.text) === sameWords(d.text) && sameWords(cur.host_text) === sameWords(o.text)) applied.push({ op: 'direction_same' });
    else {
      state.direction = { text: d.text, by: member, at, host: hostName || '', host_text: String(o.text || ''), report: reportId };
      applied.push({ op: 'direction_set', host_text: state.direction.host_text });
    }
  }
  if (fields.project !== undefined) {
    const cur = isObj(me.project) ? me.project : null;
    if (!fields.project) { if (cur) { delete me.project; applied.push({ op: 'project_clear' }); } }
    else if (cur && cur.text === fields.project) { if (fields.projectWhy !== undefined && fields.projectWhy !== (cur.why || '')) { cur.why = fields.projectWhy; applied.push({ op: 'project_why' }); } }
    else { me.project = { text: fields.project, why: fields.projectWhy || '', at }; applied.push({ op: 'project_set' }); }
  } else if (fields.projectWhy !== undefined) {
    if (isObj(me.project)) { if (fields.projectWhy !== (me.project.why || '')) { me.project.why = fields.projectWhy; applied.push({ op: 'project_why' }); } }
    else notApplied.push({ what: 'project_why', why: 'no_project', text: 'project_why — 적어 둔 project가 없어 그대로 둠' });
  }
  const changed = applied.some((a) => !['standing_same', 'direction_already', 'direction_same'].includes(a.op));
  return { applied, notApplied, changed };
}

const relAt = (unix, nowMs, word) => { const r = clockRel(unix, nowMs); return !r ? '' : r === '방금' ? `방금 ${word}` : `${r}에 ${word}`; };
const fromHost = (it, hostName) => (/^\/ai goal\b/.test(String(it.host_text || '')) ? `"${it.host_text}"` : `${it.host || hostName || '호스트'}의 말 "${it.host_text}"`);
const kindTag = (k) => `[${KIND_KO[k] || k || '역할'}]`;

// The standing items an answer would add (nothing is changed): the new ones of its standing field with the host words
// of their order_id, without those the member already keeps open with the same host words and text.
export function freshStanding(state, { member, answer, report = {}, goalFacts = null, side = null }) {
  if (!isObj(answer) || answer.standing == null) return [];
  const gf = side?.goal ?? goalFacts;
  const open = openOf(state, member);
  return shapeFields({ standing: answer.standing }).standing.filter((s) => s.add).map((s) => {
    const o = orderById(report, s.add.orderId, gf);
    return { text: s.add.text, kind: s.add.kind, host_text: o ? String(o.text || '') : '' };
  }).filter((f) => !(f.host_text && open.some((x) => sameWords(x.host_text) === sameWords(f.host_text) && sameWords(x.text) === sameWords(f.text))));
}

// The role check's words on a kept item (role-check.mjs: verdict 일부 / 불가능), for the end of its line in the block.
const checkTag = (c) => (!isObj(c) || !str(c.verdict) ? '' : ` (역할 검수: ${c.verdict} — ${c.verdict === '일부' && str(c.can) ? `할 수 있는 부분: ${str(c.can)}` : str(c.why)})`);

// The block of one member's turn. state: the file as read (null: an empty world). names: member id -> in-game name.
// notes: the lines of what the member's last answer did not get applied. checks: the role check's verdicts on what the
// member's last answer added, which the member has not seen yet.
export function blockText(state, { member, names = {}, nowMs = Date.now(), hostName = '', notes = [], checks = [], omitProject = false } = {}) {
  const lines = ['오래 가는 것 (접속이 끝나도 남는다):'];
  const d = isObj(state?.direction) && str(state.direction.text) ? state.direction : null;
  if (!d) lines.push(`direction: ${DEFAULT_DIRECTION} (기본값)`);
  else { const when = clockRel(d.at, nowMs); lines.push(`direction: ${d.text} — ${fromHost(d, hostName)}${when ? `, ${when}` : ''}`); }
  const mine = openOf(state, member);
  if (!mine.length) lines.push('standing: 없음');
  else {
    lines.push('standing:');
    for (const it of mine) {
      const src = it.host_text ? fromHost(it, hostName) : '호스트 말 없이 스스로 적음';
      const when = relAt(it.at, nowMs, it.host_text ? '받음' : '적음');
      lines.push(`- ${it.id} ${kindTag(it.kind)} ${it.text} — ${src}${when ? `, ${when}` : ''}${checkTag(it.check)}`);
    }
  }
  const mates = Object.keys(isObj(state?.members) ? state.members : {}).filter((id) => id !== member)
    .map((id) => ({ id, open: openOf(state, id) })).filter((m) => m.open.length)
    .map((m) => `${names[m.id] || m.id} — ${m.open.map((it) => `${kindTag(it.kind)} ${it.text}`).join(', ')}`);
  if (mates.length) lines.push(`동료가 맡은 것: ${mates.join(' / ')}`);
  const p = isObj(state?.members?.[member]?.project) && str(state.members[member].project.text) ? state.members[member].project : null;
  if (!omitProject) {
    if (!p) lines.push('project: 없음');
    else { const when = relAt(p.at, nowMs, '적음'); lines.push(`project: ${p.text}${when ? ` (${when})` : ''}`); }
  }
  if (notes.length) lines.push(`지난 답에서 반영하지 않은 것: ${notes.join(' / ')}`);
  if (checks.length) lines.push(`지난 답에 적은 standing의 역할 검수 결과(적은 대로 남아 있다): ${checks.join(' / ')}`);
  return lines.join('\n');
}

// The host words the member's block already carries (its open standing items and the world's direction), folded as
// AIHostOrders.SameWords: lastjoin.mjs leaves the instructions with these words out of its list.
export function skipWordsOf(state, member) {
  const s = new Set();
  for (const it of openOf(state, member)) if (it.host_text) s.add(sameWords(it.host_text));
  if (isObj(state?.direction) && state.direction.host_text) s.add(sameWords(state.direction.host_text));
  s.delete('');
  return s;
}

export const fileOf = (root, world) => path.join(root, world, FILE);

// The file of a world. A missing file is an empty world; anything else that cannot be read as the object is an error.
export function readState(root, world) {
  const f = fileOf(root, world);
  let text;
  try { text = fs.readFileSync(f, 'utf8'); } catch (e) { if (e.code === 'ENOENT') return { ok: true, state: null, exists: false }; return { ok: false, error: `read: ${String(e.message || e).slice(0, 120)}` }; }
  try {
    const st = JSON.parse(text.replace(/^﻿/, ''));
    if (!isObj(st) || (st.members != null && !isObj(st.members))) return { ok: false, error: 'not the lasting object' };
    return { ok: true, state: st, exists: true };
  } catch (e) { return { ok: false, error: `parse: ${String(e.message || e).slice(0, 120)}` }; }
}

// Written whole: a temp file beside it, then a rename. The world's folder is the mod's: it is never made here.
export function writeState(root, world, state) {
  const f = fileOf(root, world), tmp = `${f}.${process.pid}.tmp`;
  if (!fs.existsSync(path.dirname(f))) throw new Error('no world folder');
  try { fs.writeFileSync(tmp, `${JSON.stringify(state, null, 1)}\n`); fs.renameSync(tmp, f); }
  catch (e) { try { fs.rmSync(tmp, { force: true }); } catch { /* nothing left to do */ } throw e; }
}

// The part plan.mjs uses. root: the AIPlayers folder. on(): the switch, read on every call. names: member id -> name.
//   usable(world)                     the switch is on and the world id can go into a path
//   read({world, member, nowMs, hostName})   -> { block, skipWords, log: {shown, chars, open, project, error?} } (no file is written)
//   take(answer)                      the four fields out of the answer (also while the switch is off)
//   shown(key)                        a turn with the member's notes went to the CLI: the notes are dropped
//   fresh / checked / mark            for role-check.mjs: what an answer would add, verdict lines for the next turn, the
//                                     check kept on an item (the file's standing items may carry check: {verdict, can, why, model, at})
//   apply({world, member, key, fields, report, reportId, trigger, hostName, nowSec, say}) -> the log part {wrote, applied, not_applied,
//                                     added?, error?}; added: the standing items this answer added, [{id, kind, text, host_text}]
export function createLasting({ root, on = () => true, names = {}, logsDir = null, now = () => Date.now() }) {
  const notes = new Map();   // world/member -> the lines for the member's next turn
  const checks = new Map();  // world/member -> the role check's verdict lines for the member's next turn
  const write = (o) => { if (!logsDir) return; try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify({ t: new Date(now()).toISOString(), ...o }) + '\n'); } catch { /* the log never stops a decision */ } };
  return {
    on: () => !!on(),
    usable: (world) => !!on() && WORLD_RE.test(String(world || '')),
    take: takeFields,
    read({ world, member, nowMs = now(), hostName = '', omitProject = false }) {
      const r = readState(root, world);
      if (!r.ok) return { block: '', skipWords: null, log: { shown: false, error: r.error } };
      const mine = notes.get(`${world}/${member}`) || [], told = checks.get(`${world}/${member}`) || [];
      const block = blockText(r.state, { member, names, nowMs, hostName, notes: mine, checks: told, omitProject });
      const me = r.state?.members?.[member];
      return { block, skipWords: skipWordsOf(r.state, member), log: { shown: true, chars: block.length, open: openOf(r.state, member).length, project: !!(isObj(me?.project) && me.project.text), ...(mine.length ? { notes: mine.length } : {}), ...(told.length ? { checks: told.length } : {}) } };
    },
    shown(key) { notes.delete(key); checks.delete(key); },
    // role-check.mjs: the standing items this answer would add ([] when the file cannot be read: nothing would be kept)
    fresh({ world, member, answer, report = {}, goalFacts = null, side = null }) {
      const r = readState(root, world);
      return r.ok ? freshStanding(r.state, { member, answer, report, goalFacts, side }) : [];
    },
    // role-check.mjs: verdict lines for the member's next turn, shown once like the notes
    checked(key, lines) { if (lines?.length) checks.set(key, [...(checks.get(key) || []), ...lines]); },
    // role-check.mjs: the check kept on the member's open items, marks [{id, check: {verdict, can, why, model, at}}]. -> how many were marked
    mark({ world, member, marks = [] }) {
      const r = readState(root, world);
      if (!r.ok || !r.state) return 0;
      let n = 0;
      for (const m of marks) { const it = openOf(r.state, member).find((x) => x.id === m.id); if (it) { it.check = m.check; n++; } }
      if (n) writeState(root, world, r.state);
      return n;
    },
    apply({ world, member, key = `${world}/${member}`, fields, report = {}, goalFacts = null, side = null, reportId = null, trigger = '', hostName = '', nowSec = now() / 1000, say = false }) {
      const wrote = Object.keys(fields || {});
      const shaped = shapeFields(fields);
      const line = { member, world, report_id: reportId, trigger: trigger || report?.wake?.trigger || '', say: !!say, wrote: fields };
      const tell = (list) => { if (list.length) notes.set(key, [...(notes.get(key) || []), ...list]); };
      const r = readState(root, world);
      if (!r.ok) {
        tell(['오래 가는 것 파일을 읽지 못해 지난 답의 standing·direction·project를 저장하지 못함']);
        write({ ...line, error: r.error });
        return { wrote, applied: [], not_applied: [], error: r.error };
      }
      const state = r.state || emptyState(world);
      const res = applyFields(state, { member, fields: shaped, report, goalFacts, side, hostName, nowSec, reportId });
      let error;
      if (res.changed) {
        try { writeState(root, world, state); }
        catch (e) { error = `write: ${String(e.message || e).slice(0, 120)}`; tell(['오래 가는 것 파일에 쓰지 못해 지난 답의 standing·direction·project를 저장하지 못함']); }
      }
      if (!error) tell(res.notApplied.map((n) => n.text));
      const kept = error ? readState(root, world).state : state;   // what the file holds after this answer
      const me = kept?.members?.[member];
      write({ ...line, applied: error ? [] : res.applied, not_applied: res.notApplied.map(({ what, why }) => ({ what, why })), ...(error ? { error } : {}),
        after: { direction: isObj(kept?.direction) && str(kept.direction.text) ? kept.direction.text : '기본값', open: openOf(kept, member).length, project: !!(isObj(me?.project) && me.project.text) } });
      const added = error ? [] : res.applied.filter((a) => a.op === 'standing_add').map(({ id, kind, text, host_text }) => ({ id, kind, text, host_text }));
      return { wrote, applied: error ? [] : res.applied.map((a) => a.op), not_applied: res.notApplied.map((n) => n.why), ...(added.length ? { added } : {}), ...(error ? { error } : {}) };
    },
  };
}
