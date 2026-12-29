// select-brief.mjs — composes the system prompt brief and per-call varying brief sections.
// Section selection on (brief is split into two parts):
//   brief   (the system prompt; identical bytes across calls of a member for CLI prompt caching):
//           every `always` chunk of brief.md and every `fixed` one (brief-sections.json) in order with brief.md's blank
//           lines, then brief-select.md (report rules and one-line list of every goal.do)
//   varying (this call; plan.mjs puts it at the front of the turn, before the report): descriptions of report fields
//           that have a value, and conditional sections not dropped by dropRules and not requested by select-bridge.json
//           or recent answers, under "## 이번 보고에 맞춰 붙인 부분".
// codex, grok and agy join brief and turn into one text; claude receives the varying part in the user message.
// Section selection off (the brief switch, or brief.md does not match the split): the whole brief.md as it is, then
// brief-select.md — again identical bytes across calls, with no varying part.
// The split of brief.md is driven by brief-sections.json line starts; a missing start turns section selection off, and
// a chunk whose line count changed is carried always.
// brief-select.md has switch blocks: [[cut]]…[[/cut]], [[facts]]…[[/facts]], [[brief]]…[[/brief]] / [[nobrief]]…[[/nobrief]].
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { isSideBundle, sideMeta } from './sidefacts.mjs';
import { readGearFacts } from './gearfacts.mjs';
import { readGoalFacts } from './goalfacts.mjs';
import { readEventsFacts } from './eventsfacts.mjs';
import { readVitalsFacts, hpRatio } from './vitalsfacts.mjs';
import { readWorldFacts } from './worldfacts.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const readJson = (f) => JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, ''));
const part = (t, tag, on) => t.replace(new RegExp(`\\[\\[${tag}\\]\\]([\\s\\S]*?)\\[\\[/${tag}\\]\\]\\n?`, 'g'), on ? '$1' : '');

// The text added after the brief for these switches ({{name}} still in it).
export function addonText(extra, { cut = true, facts = true, brief = true } = {}) {
  let t = String(extra).replace(/^\uFEFF/, '').replace(/\r\n/g, '\n');
  t = part(t, 'cut', cut); t = part(t, 'facts', facts); t = part(t, 'brief', brief); t = part(t, 'nobrief', !brief);
  return `${t.trim()}\n`;
}

// tpl: brief.md with its query guide in (memquery.mjs withQueryGuide), {{name}} still in it.
export function splitBrief(tpl, map = readJson(path.join(HERE, 'brief-sections.json')), extra = fs.readFileSync(path.join(HERE, 'brief-select.md'), 'utf8')) {
  const whole = String(tpl).replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').trimEnd();
  const lines = whole.split('\n');
  const notes = [], starts = [];
  const base = { whole, extra, groups: map.groups || {}, notes };
  let from = 0;
  for (const c of map.chunks) {
    let at = -1;
    for (let i = from; i < lines.length; i++) if (lines[i].startsWith(c.start)) { at = i; break; }
    if (at < 0) return { ...base, ok: false, why: `brief.md: no line starts with "${c.start}" (${c.id})`, chunks: [], selIds: [], fixedIds: [] };
    starts.push(at); from = at + 1;
  }
  if (starts[0] !== 0) return { ...base, ok: false, why: 'brief.md: text before the first chunk', chunks: [], selIds: [], fixedIds: [] };
  const chunks = map.chunks.map((c, i) => {
    const body = lines.slice(starts[i], i + 1 < starts.length ? starts[i + 1] : lines.length);
    let kind = c.kind;
    if (c.lines && body.length !== c.lines && kind !== 'always') { kind = 'always'; notes.push(`${c.id}: ${body.length} lines, expected ${c.lines} — carried always`); }
    const raw = body.join('\n');   // with its blank lines, for the fixed part (brief.md's own spacing)
    while (body.length && !body[body.length - 1].trim()) body.pop();   // the blank lines between blocks of the varying part are set when composing
    return { id: c.id, kind, fixed: kind !== 'always' && !!c.fixed, whenTeam: !!c.whenTeam, group: c.group || '', lead: c.lead || '', follows: c.follows || [], with: c.with || [], text: body.join('\n'), raw };
  });
  // the fixed part: the always and the fixed chunks in brief.md's order, spaced as brief.md is
  const always = chunks.filter((c) => c.kind === 'always' || c.fixed).map((c) => c.raw).join('\n').trimEnd();
  const alwaysSolo = chunks.filter((c) => (c.kind === 'always' || c.fixed) && !c.whenTeam).map((c) => c.raw).join('\n').trimEnd();
  const wholeSolo = chunks.filter((c) => !c.whenTeam).map((c) => c.raw).join('\n').trimEnd();
  return { ...base, ok: true, chunks, always, alwaysSolo, wholeSolo, selIds: chunks.filter((c) => c.kind === 'sel').map((c) => c.id), fixedIds: chunks.filter((c) => c.fixed).map((c) => c.id) };
}

// A slim report ("wake": {"slim": true}) adds brief-slim.md to the memory section right before "set/keep/hold/ask 답에"
// (or at the end when that anchor is absent), keeping the system prompt stable across slim calls.
export const SLIM_TEXT = fs.readFileSync(path.join(HERE, 'brief-slim.md'), 'utf8').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').trim();
export const SLIM_AT = 'set/keep/hold/ask 답에';
export const isSlim = (report) => !!report && typeof report === 'object' && !Array.isArray(report) && report.wake?.slim === true;
export function slimBrief(brief, text = SLIM_TEXT) {
  const t = String(brief), eol = t.includes('\r\n') ? '\r\n' : '\n', para = text.split('\n').join(eol);
  const m = t.match(new RegExp(`(^|\\n)${SLIM_AT}`));
  if (!m) return `${t.replace(/\s+$/, '')}${eol}${eol}${para}${eol}`;
  const at = m.index + m[1].length;
  return `${t.slice(0, at)}${para}${eol}${t.slice(at)}`;
}

const at = (o, p) => {
  if (p.startsWith('timeline:')) {
    const kind = p.slice(9);
    const items = Array.isArray(o?.timeline) ? o.timeline.filter((x) => x?.kind === kind) : [];
    return items.length > 0 ? items : undefined;
  }
  return p.split('.').reduce((v, k) => (v == null ? v : v[k]), o);
};
const filled = (v) => !(v === undefined || v === null || v === '' || (Array.isArray(v) && !v.length) || (typeof v === 'object' && !Array.isArray(v) && !Object.keys(v).length));
const J = (v) => (v == null ? '' : typeof v === 'string' ? v : JSON.stringify(v));
const STALL = ['goal_stalled', 'plan_step_failed', 'retry'];

// Conditional sections whose subject is clearly absent from this report (farm and cook stay while work exists).
// recall: when the decision may recall, the recall section stays.
const isMaintStep = (x) => !!x && (x.do === 'maintain' || x.item === 'SalvageAndRepairStation' || x.item === 'ScrapPart');
function hostSpeechWords(r) {
  const parts = [];
  if (Array.isArray(r?.state?.work?.host_orders)) {
    for (const o of r.state.work.host_orders) if (o?.text) parts.push(String(o.text));
  }
  return parts.join(' ');
}

const RELEVANT_TL = new Set(['my_decision', 'answer_rejected', 'step_end', 'gear_alert', 'smelt_alert']);
export function dropRules(r, { prefetched = false, recall = true, gearFacts = null, goalFacts = null, eventsFacts = null, vitalsFacts = null, worldFacts = null, side = null, hints = null } = {}) {
  const work = r?.state?.work || {}, world = r?.state?.world || {};
  const tl = Array.isArray(r?.timeline) ? r.timeline.filter((x) => x && RELEVANT_TL.has(x.kind)) : [];
  const t = J([work.host_orders, work.goal_now, work.plan, tl]);
  const trig = String(r?.wake?.trigger || '');
  const S0 = isSideBundle(side) ? side : null;
  const vf = S0 ? S0.vitals : readVitalsFacts(vitalsFacts);
  const wf = S0 ? S0.world : readWorldFacts(worldFacts);
  const hp = hpRatio(vf);
  const drop = new Set();
  const keepFarm = !wf.known || wf.farm.hasWork || /farm|밭|씨앗|Seed|물뿌리개|(?<!곡)괭이|작물|농사/i.test(t);
  if (!keepFarm) drop.add('b.do.farm');
  const keepCook = !wf.known || wf.cook.hasOutput || (wf.food.hunger >= 0 && wf.food.hunger < 40) || /cook|요리|솥/i.test(t);
  if (!keepCook) drop.add('b.do.cook');
  const gf = S0 ? S0.gear : readGearFacts(gearFacts);
  const goals = S0 ? S0.goal : readGoalFacts(goalFacts);
  const goalProvided = S0 ? !!sideMeta(goals)?.provided : goalFacts != null;
  const gearProvided = S0 ? !!sideMeta(gf)?.provided : gearFacts != null;
  const hasMaintainGoal = goals.known ? isMaintStep(goals.now) || isMaintStep(goals.last) || goals.plan.some(isMaintStep) : goalProvided;
  const hostSpeech = hostSpeechWords(r);
  const keepMaintain = trig.startsWith('gear')
    || (gearProvided && !gf.known)
    || (gf.known && (gf.alert.has || gf.hand.worn || gf.hand.broken || gf.hasDamagedGear !== false || gf.maintenance.hasPending || gf.maintenance.hasSalvage || gf.maintenance.hasRepair || gf.maintainOptions.shown || !!gf.shortages || gf.firstRepair.shown))
    || hasMaintainGoal
    || /maintain|수리|업그레이드|repair|upgrade|부서|닳|분해|salvage|폐품|ScrapPart/i.test(hostSpeech);
  if (!keepMaintain) drop.add('b.do.maintain');
  const keepGrave = trig === 'back_up' || !vf.known || vf.losses.length > 0 || vf.canRecoverGrave || /무덤|grave/i.test(t);
  if (!keepGrave) drop.add('b.do.grave');
  if (trig !== 'periodic') drop.add('b.r.periodic');
  if (![...STALL, 'action_replan'].includes(trig)) drop.add('b.r.stalled');
  const first = goals.plan[0];
  const smeltApproach = trig === 'goal_stalled' && goals.known && first?.at === 'held'
    && first.do === 'smelt' && first.mode === 'put' && goals.stopped?.move_blocked;
  if (!smeltApproach) drop.add('b.r.smelt-approach');
  if (!recall && !prefetched && !/recall|만들 방법 없음|제작법/.test(t)) drop.add('b.recall');
  if (!/값진|valuable|알려/i.test(t)) drop.add('b.valuable');
  const ef = S0 ? S0.events : readEventsFacts(eventsFacts);
  if (!ef.known || !ef.chat.some((c) => !c.host && !c.is_me)) drop.add('b.r.mates');
  if (!filled(world.team?.members)) drop.add('b.r.share');   // shared base rule accompanies state.world.team.members
  const canDropSafety = vf.known && !['back_up', 'fight_end'].includes(trig) && vf.losses.length === 0 && hp != null && hp >= 0.6 && !filled(work.avoid);
  if (canDropSafety) drop.add('b.avoid');
  const hasHostOrders = Array.isArray(work.host_orders) && work.host_orders.some((o) => o?.text);
  if (!hasHostOrders && !trig.startsWith('host')) drop.add('b.r.host');
  const hasOpenHostOrders = Array.isArray(work.host_orders) && work.host_orders.some((o) => o?.text && o.closed !== true);
  if (!hasOpenHostOrders && !trig.startsWith('host')) drop.add('b.plan_pref');
  // Base actions apply to host base instructions or an active state.world.base.area_notice.
  if (!/기지|전초|거점|본진|범위|인식|base|outpost/i.test(J(work.host_orders)) && !filled(world.base?.area_notice)) drop.add('b.base');
  if (hints && typeof hints === 'object') {
    for (const id of Array.isArray(hints.keep) ? hints.keep : []) drop.delete(id);
    for (const id of Array.isArray(hints.drop) ? hints.drop : []) drop.add(id);
  }
  return drop;
}

export function hasCoopTeam(report, { multiMember = false } = {}) {
  if (multiMember) return true;
  if (!report || typeof report !== 'object' || Array.isArray(report)) return true;
  return filled(report?.state?.world?.team?.members)
    || filled(report?.state?.world?.team?.coop)
    || filled(at(report, 'timeline:coop_event'));
}

// Removes the team-only coop block from an unselected or fallback brief when the report has no teammates or coop state.
export function stripSoloCoop(brief, report, opts = {}) {
  if (typeof brief !== 'string' || !brief || hasCoopTeam(report, opts)) return brief;
  return brief.replace(/(^|\r?\n)- state\.world\.team\.coop [^\r\n]*(?:\r?\n  - [^\r\n]*){0,3}(?=\r?\n|$)/, '');
}

// Strips legacy surface authoring rules for `direction` / `standing` / `project` when Deep-Thought manages them.
export function stripSurfaceLastingAuthoring(text) {
  return String(text || '')
    .replace(/\r?\n\r?\n## 오래 가는 것 \(direction·standing·project\)\r?\n[\s\S]*?(?=\r?\n\r?\n## 기억 찾아보기|$)/, '')
    .replace(/큰 방향이면 direction,\s*/g, '');
}

// report: the report as it will be sent (after the lists are cut). ask: section ids the search and the last answers
// asked for. sw: the switches {cut, facts, brief}. Returns brief (system prompt), varying (front of the turn; '' when
// absent or whole), split, sections, fields, varyingIds, and dropped.
export function composeBrief(S, { report, name, ask = [], prefetched = false, recall = true, sw = {}, gearFacts = null, goalFacts = null, eventsFacts = null, vitalsFacts = null, worldFacts = null, side = null, hints = null, multiMember = false }) {
  const sub = (t) => t.split('{{name}}').join(name);
  const whole = !S.ok || sw.brief === false;
  const extra = addonText(S.extra, { ...sw, brief: !whole });
  const hasTeam = hasCoopTeam(report, { multiMember });
  if (whole) {   // the whole brief, then the new text
    const baseText = hasTeam ? S.whole : (S.ok ? S.wholeSolo : stripSoloCoop(S.whole, report, { multiMember }));
    const brief = sub(`${baseText}\n\n${extra}`);
    return { brief, varying: '', split: false, headChars: brief.length, sections: null, dropped: null, fields: null, varyingIds: null };
  }
  const drop = dropRules(report, { prefetched, recall, gearFacts, goalFacts, eventsFacts, vitalsFacts, worldFacts, side, hints });
  for (const id of ask) drop.delete(id);
  const carried = new Set(S.chunks.filter((c) => c.kind === 'sel' && ((c.fixed && (!c.whenTeam || hasTeam)) || (!c.with.length && !drop.has(c.id)))).map((c) => c.id));
  for (const c of S.chunks) if (c.kind === 'sel' && c.with.length && c.with.some((id) => carried.has(id))) carried.add(c.id);   // a rule shared by several sections goes with any of them
  const out = [], sections = [], fields = [], varyingIds = [], seenLead = new Set();
  let group = null;
  for (const c of S.chunks) {
    if (c.kind === 'always') continue;
    if (c.whenTeam && !hasTeam) continue;
    if (!c.fixed && (c.kind === 'field' ? !c.follows.some((p) => filled(at(report, p))) : !carried.has(c.id))) continue;
    (c.kind === 'field' ? fields : sections).push(c.id);
    if (c.fixed) continue;   // already in the fixed part
    varyingIds.push(c.id);
    if (c.group !== group) { group = c.group; out.push(''); if (S.groups[group]) out.push(S.groups[group]); }
    if (c.lead && !seenLead.has(c.lead)) { seenLead.add(c.lead); out.push(c.lead); }
    out.push(c.text);
  }
  const brief = sub(`${hasTeam ? S.always : S.alwaysSolo}\n\n${extra}`);
  const varying = out.length ? sub(`## 이번 보고에 맞춰 붙인 부분\n${out.join('\n')}`) : '';
  return { brief, varying, split: true, headChars: brief.length, sections, dropped: S.selIds.filter((id) => !sections.includes(id)), fields, varyingIds };
}
