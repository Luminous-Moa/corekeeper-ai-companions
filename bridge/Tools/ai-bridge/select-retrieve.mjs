// select-retrieve.mjs — condition search and host knowledge lookup for prompt selection (no model call).
// 1. what is wanted: from structured body.goal_facts (running goal, remaining plan steps, open host orders; chat orders
//    parsed by orderVerb). A name used as a place/means or anything unclear gives nothing.
// 2. conditions: the wanted object's recipe (materials, amounts, where) from the game knowledge graph, as far as open
//    to this character (kg.mjs recipeOf with the character's view). Materials are checked against the bag and known
//    chests; only still-lacking items expand further. Stops: met / chest / unknown / depth.
// 3. situations: select-bridge.json maps triggers and structured states to goal kinds.
// 4. open host orders: what an order led to is read from the character's memory graph (orderInGraph), not report text.
// Out: goal kinds (-> brief sections), list lines to keep when a list is cut, and short fact lines.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import * as kg from '../knowledge/kg.mjs';
import { displayKo, LEGENDARY } from './item-names.mjs';
import { listItems } from './select-report.mjs';
import { withMemoryStore, orderLinker, runLine, atTime } from './memory.mjs';
import { makeSideBundle, isSideBundle } from './sidefacts.mjs';
import { readStock, inKnow, knowText, judge, stationsOf, placedOf } from './stock.mjs';
import { readGoalFacts } from './goalfacts.mjs';
import { readEventsFacts } from './eventsfacts.mjs';
import { readGearFacts } from './gearfacts.mjs';
import { readVitalsFacts, hpRatio, downsNearFromVitals } from './vitalsfacts.mjs';
import { readWorldFacts, smeltOf } from './worldfacts.mjs';
import { readObsFacts } from './obsfacts.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const loadTable = (f = path.join(HERE, 'select-bridge.json')) => {
  const t = JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, ''));
  t.templateRe = t.templates.map(([re, g]) => [new RegExp(re), g]);
  return t;
};

export const MAX_DEPTH = 6, FACT_LINES = 6, SHOW_STATIONS = 2, SHOW_RECORDS = 4, DOWN_RADIUS = 6, DOWN_RECENT_H = 24;
const CAP = { chests: 6, places: 8, 'exp.recent': 8, exp_field: 6, 'exp.by_goal': 4, recent_downs: 6 };
const OPEN_STATES = new Set(['받음', '따름', '미룸', '막힘']);
const EMPTY_KNOWN = { seenId: [], heldId: [], tiles: [], dropSrc: [], dropItem: [] };
const J = (v) => (v == null ? '' : typeof v === 'string' ? v : JSON.stringify(v));
const filled = (v) => !(v === undefined || v === null || v === '' || (Array.isArray(v) && !v.length) || (typeof v === 'object' && !Array.isArray(v) && !Object.keys(v).length));
const esc = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

// ---------------------------------------------------------------- names
const NI = new WeakMap();
export function nameIndex(game) {
  if (NI.has(game)) return NI.get(game);
  const en = new Map(), ko = [];
  for (const [k, n] of Object.entries(game.nodes)) {
    if (!k.startsWith('o:') || !n.name || !(n.id > 0)) continue;   // (o:0 is the value None — "farm.hoe": "None" —, not a thing)
    if (!en.has(n.name)) en.set(n.name, k);
    if (n.ko && n.ko.length >= 2) ko.push([n.ko, k]);
    for (const a of n.alias || []) if (a.length >= 2) ko.push([a, k]);   // rules.json aliases ("수리대", "고철")
  }
  ko.sort((a, b) => b[0].length - a[0].length);
  // a Korean name or alias that more than one object answers to names none of them (hostMentions)
  const cnt = new Map();
  for (const [w, k] of ko) cnt.set(w, (cnt.get(w) || new Set()).add(k));
  const x = { en, ko, one: (w) => cnt.get(w)?.size === 1 };
  NI.set(game, x);
  return x;
}
const label = (game, k) => { const n = game.nodes[k]; return n ? (n.ko ? `${n.ko}(${n.name})` : n.name) : k; };
const idsIn = (game, txt) => (String(txt).match(/[A-Z][A-Za-z0-9]{2,}/g) || []).map((m) => nameIndex(game).en.get(m)).filter(Boolean);

// Object names in a text with where they stand: ObjectID spelling, then Korean names (the longest first; a shorter
// name inside a found one is not taken; a name glued to letters before it is not a name). {k, w, at, end}
export function findMentions(game, text) {
  const ni = nameIndex(game), out = [];
  const t = String(text);
  for (const m of t.matchAll(/[A-Z][A-Za-z0-9]{2,}/g)) { const k = ni.en.get(m[0]); if (k) out.push({ k, w: m[0], at: m.index, end: m.index + m[0].length }); }
  if (/[가-힣]/.test(t)) {
    let rest = t;
    for (const [name, k] of ni.ko) {
      for (let i = rest.indexOf(name); i >= 0; i = rest.indexOf(name, i + 1)) {
        if (i > 0 && /[가-힣A-Za-z0-9]/.test(rest[i - 1])) continue;
        out.push({ k, w: name, at: i, end: i + name.length });
        rest = rest.slice(0, i) + ' '.repeat(name.length) + rest.slice(i + name.length);
      }
    }
  }
  return out.sort((a, b) => a.at - b.at);
}

function sideOrdersFromValidated(F) {
  if (!F?.known) return { F: F || { known: false, orders: new Map(), plan: [] }, latest: null, earlierOpen: [], all: [] };
  const latest = F.latest_order_id > 0 ? F.orders.get(F.latest_order_id) || null : null;
  const earlierOpen = [...F.orders.values()].filter((o) => o.id !== F.latest_order_id && OPEN_STATES.has(o.state)).reverse();
  const all = [latest, ...earlierOpen].filter((o) => o && (o.text || o.goal));
  return { F, latest, earlierOpen, all };
}

// ---------------------------------------------------------------- what the host said
// The host's words of this report from body.goal_facts.orders and body.events_facts.chat:
// the latest order (fresh on host_said), earlier open orders, and on host_said the newest host chat line.
// Order entries carry source: 'order' with C#'s is_cmd flag; chat-only lines carry source: 'chat'.
function hostWordsFromValidated(r, gf, ef) {
  const out = [], said = r?.wake?.trigger === 'host_said';
  const add = (t, fresh, { source, isCmd = false }) => {
    t = String(t || '').trim();
    if (!t) return;
    const o = out.find((x) => x.text === t);
    if (o) {
      o.fresh ||= fresh;
      o.isCmd ||= isCmd;
      if (source === 'order') o.source = 'order';
    } else {
      out.push({ text: t, fresh, source, isCmd });
    }
  };
  const { latest, earlierOpen } = sideOrdersFromValidated(gf);
  if (latest?.text) add(latest.text, said, { source: 'order', isCmd: !!latest.is_cmd });
  for (const o of earlierOpen) if (o?.text && OPEN_STATES.has(o.state)) add(o.text, false, { source: 'order', isCmd: !!o.is_cmd });
  if (said && ef?.known) {
    const c = [...ef.chat].reverse().find((x) => x.host === true && x.text);
    if (c) add(c.text, true, { source: 'chat', isCmd: false });
  }
  return out;
}
export function hostWords(r, goalFacts = null, eventsFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  return hostWordsFromValidated(r, S0 ? S0.goal : readGoalFacts(goalFacts), S0 ? S0.events : readEventsFacts(eventsFacts, r));
}
export const hostTexts = (r, goalFacts = null, eventsFacts = null, validatedSide = null) => hostWords(r, goalFacts, eventsFacts, validatedSide).map((x) => x.text);
// What must follow a Korean name in the host's sentence for it to be taken as that thing: a particle and then a
// non-letter ("수리대는", "고철이 나와", "상자들을"), the end or a punctuation mark, an amount or a bracket ("상자 15개",
// "용광로(39,-13)"), or a verb said of a thing ("수리대 놓아 줘", "고철 있어?"; a verb of obtaining only as an order to
// obtain it — orderVerb — so "구리 곡괭이 만들지 마" names nothing). Anything else is part of another word or of a
// longer name the game does not have ("나무꾼", "고치고", "버섯 야수": the host's word for a monster).
const NAME_END = /^(?:(?:들)?(?:은|는|이|가|을|를|에|에서|에다|에는|에도|으로|로|도|만|의|와|과|랑|이랑|하고|부터|까지|처럼|보다|마다|요|이요)(?![가-힣A-Za-z0-9])|\s*$|\s*[.,!?~…)\]"'(]|\s*\d|\s+(?:(?:좀|먼저|하나|지금)\s+)*(?:놓|설치|써|쓰|사용|있|없|필요|어디|몇|얼마|수리|분해|고쳐))/;
// Game names that are everyday words of another meaning ("전선에서 물러나", "그림을 그려"): taken as the thing only when
// the sentence handles a thing — an amount right after the name, or a verb of making, getting, storing, repairing, using.
const EVERYDAY = new Set(['그림', '표지', '곡물', '도도', '고치', '랩', '수건', '하프', '촉수', '자석', '등불', '전선', '폭탄', '보트', '레버', '드릴', '수프', '치즈', '케이크', '커리', '샐러드', '푸딩']);
const HANDLES = /만들|제작|제련|가공|캐(?=[\s서줘와고러]|$)|모아|모으|구해|가져|놓아|놓고|놓을|설치|보관|넣|꺼내|챙겨|수리|분해|고쳐|장착|착용|사용|먹어|먹고|심어|버려|버리/;
const AMOUNT = /^\s*\d+\s*(?:개|자루|벌|장)/;
// A name that is also (a word of) a monster's name ("슬라임", "폭탄" of 폭탄 딱정벌레) in a sentence about fighting or
// danger is the monster, and a monster is never taken (nor opened) by its name.
const FIGHTS = /잡|죽|처치|싸우|싸워|공격|때려|때리|사냥|조심|피해|도망|몰려|나타|쫓|막아|물리|물러|터지|덤벼|위험/;
const MW = new WeakMap();
const monsterWords = (game) => {
  if (MW.has(game)) return MW.get(game);
  const s = new Set();
  for (const [k, n] of Object.entries(game.nodes)) if (k.startsWith('o:') && isMonster(n) && n.ko) { s.add(n.ko); for (const t of n.ko.split(' ')) if (t.length >= 2) s.add(t); }
  MW.set(game, s);
  return s;
};
const isMonster = (n) => n?.type === 'Creature' || (n?.role || []).includes('creature');
// The name stands for a place or a means, not for the thing wanted or asked about: "상자에 넣어", "용광로에서 꺼내",
// "포털로 와", "수리대 옆에 서", "상자에 든 광석".
const AS_PLACE = /^(?:들)?(?:에|에서|에다|에는|에도|으로|로)(?![가-힣A-Za-z0-9])|^\s*(?:옆|근처|앞|뒤|안|위|밑|쪽|주변)/;
// The sentence forbids, refuses or only asks back about it: "수리대는 만들지 마", "수리대 필요 없어", "수리대로 가지 말고",
// and a question with a verb of obtaining that orderVerb does not take as an order ("만들었어?", "제련했어?").
// A statement about the thing is not denied ("수리대를 만들면 수리돼").
const DENIED = /지\s*(?:마|말|않|못)|안\s*해도|필요\s*없|그만|금지|하지\s*마/;
// The game things the host's words name, each resolved to one object: ObjectID spelling (of a thing that has a game
// name: not None, Player, Water, Lava and other bare values), the game's Korean name, an alias — as a whole word. A name
// several objects share, an everyday or monster word used otherwise, and a monster give nothing. In the order they
// are said, each object once: {k, w, fresh (said in this call's new words), place, denied}.
export function hostMentions(game, r, goalFacts = null, eventsFacts = null, validatedSide = null) {
  const ni = nameIndex(game), mw = monsterWords(game), out = new Map();
  for (const { text, fresh, source, isCmd } of hostWords(r, goalFacts, eventsFacts, validatedSide)) {
    const cmd = source === 'order' ? !!isCmd : text.startsWith('/ai ');
    for (const m of findMentions(game, text)) {
      const n = game.nodes[m.k];
      if (!n || !(n.id > 0) || m.k === 'o:6000' || !n.ko || isMonster(n)) continue;
      const from = Math.max(text.lastIndexOf('.', m.at), text.lastIndexOf('!', m.at), text.lastIndexOf('?', m.at), text.lastIndexOf('\n', m.at)) + 1;
      const rest = text.slice(m.end), stop = rest.search(/[.!?\n]/), tail = stop < 0 ? rest : rest.slice(0, stop), sent = text.slice(from, m.at) + m.w + tail;
      const ko = /[가-힣]/.test(m.w), asked = orderVerb(text, m);
      if (ko) {
        if (!ni.one(m.w) || !(NAME_END.test(rest) || asked)) continue;
        if (mw.has(m.w) && FIGHTS.test(sent)) continue;
        if (EVERYDAY.has(m.w) && !(AMOUNT.test(rest) || HANDLES.test(tail))) continue;
      }
      const o = { k: m.k, w: m.w, around: `${text.slice(from, m.at)} ${tail}`, fresh, cmd, place: AS_PLACE.test(rest), denied: DENIED.test(tail) || (!asked && AFTER.test(rest) && stop >= 0 && rest[stop] === '?') };
      const had = out.get(m.k);
      // said twice: the fresh saying counts, and among equals the one that is not a ban
      if (!had || (o.fresh && !had.fresh) || (o.fresh === had.fresh && had.denied && !o.denied)) out.set(m.k, o);
    }
  }
  return [...out.values()];
}

// The mod's own wording in a report — only the fields the mod writes from what it observed or the game returned
// (read in Assets/AIPlayerSpike/Scripts, 2026-11-11): what it can do now (can_do: open names, recipes and their
// materials, stations), the maintenance text (AIMaintenance.Report: "…실제 비용 ScrapPart 1(main 0)"), the gear and smelt
// alerts, the gear line, craft_needed (checked against a known recipe), and the state of cooking, farming, food and
// storable things. A thing named there by its ObjectID spelling is a thing the game told this character about.
// Left out on purpose, because they carry words the model or the host chose (a goal's item is only parsed, never
// checked against what the character knows — AIGoals.TryItem; reasons are quoted whole):
//   events (goal texts, plan steps, the model's why/say in "미룸(…)", dropped extra goals, avoid reasons),
//   why_ended, execution_observation, goal_observation (they quote the goal text), life_observation
//   (the life list's place and the last life run name what the goal and the chosen options named), plan.stopped.why and plan.paused (raw step texts, "hold: <why>"), the goal texts,
//   expedition_observation (the host's request and the model's why), last_decision, plan steps, extra, and the chat.
// Only ObjectID spellings are read here: the mod names things that way, and its fixed guidance sentences ("시설 근처
// 상자", "물뿌리개는 …") are Korean prose that would open the same things in every call.
const tlTexts = (r, kinds) => (Array.isArray(r?.timeline) ? r.timeline.filter((x) => x && kinds.includes(x.kind)).map((x) => x.text).filter(Boolean) : []);
const modTexts = (r) => [
  r?.state?.world?.can_do,
  r?.state?.work?.maintenance,
  ...tlTexts(r, ['maintenance_result', 'gear_alert', 'smelt_alert']),
  r?.state?.body?.me?.gear,
  r?.state?.work?.craft_needed,
  r?.state?.world?.cook,
  r?.state?.world?.farm,
  r?.state?.world?.food,
  r?.state?.world?.food_sources,
  r?.state?.world?.bag_storable,
];

// What this report adds to the character's view (one rule for the fact lines and for recall's game queries):
//   seen: what it holds (bag, hand, worn) and has in sight or memory (stations, chests and their contents, the grave,
//         the stations whose recipes state.world.can_do.craft lists, the stations of body.stock — the base board's too, which the
//         report shows under state.world.team.base instead of places) — opened as known.json's seen/held are
//   named: what the mod's wording names, structured craft_needed shortages omitted via obs_facts, and what the host said — the object itself only (kg.widenView named)
export function reportKeys(game, r, goalFacts = null, eventsFacts = null, obsFacts = null, validatedSide = null) {
  const body = r?.state?.body || {}, world = r?.state?.world || {};
  const craft = [
    ...(world.can_do?.craft && typeof world.can_do.craft === 'object' && !Array.isArray(world.can_do.craft) ? Object.keys(world.can_do.craft) : []),
    ...(world.can_do?.craft_short && typeof world.can_do.craft_short === 'object' && !Array.isArray(world.can_do.craft_short) ? Object.keys(world.can_do.craft_short) : []),
  ];
  const seen = [...idsIn(game, J([body.me?.bag, body.me?.hand, body.inventory_actions])), ...idsIn(game, J([world.places, world.smelt_stations, world.chests, world.can_do?.stations_in_view, world.can_do?.smelt, body.lost_on_down, craft]))];
  // (a monster is never opened by its name: what the character saw of it is in known.json)
  const notMonster = (k) => game.nodes[k]?.type !== 'Creature' && !(game.nodes[k]?.role || []).includes('creature');
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  if (S0?.stock?.has) for (const s of S0.stock.stations) { const k = game.byName?.get(s.id); if (k) seen.push(k); }
  const of = S0 ? S0.obs : readObsFacts(obsFacts);
  const suppressed = of.known
    ? of.suppressedCraftItems.map((nm) => game.byName?.get(nm) || nameIndex(game).en.get(nm)).filter((k) => k && notMonster(k))
    : [];
  const named = [...idsIn(game, modTexts(r).filter(filled).map(J).join('\n')).filter(notMonster), ...suppressed, ...hostMentions(game, r, goalFacts, eventsFacts, S0).map((m) => m.k)];
  return { seen, named };
}
// The character's view for this call: known.json's view plus what this report shows (reportKeys). plan.mjs gives the
// same view to recall (memgraph ctx.view) and to the fact lines; applying it twice changes nothing.
export function viewForCall(game, view, r, goalFacts = null, eventsFacts = null, obsFacts = null, validatedSide = null) {
  const { seen, named } = reportKeys(game, r, goalFacts, eventsFacts, obsFacts, validatedSide);
  return kg.widenView(game, view || kg.openView(game, EMPTY_KNOWN), seen, named);
}

// ---------------------------------------------------------------- this report's state
// The chests' counts come from the mod's chest stock beside the report (body.stock, stock.mjs): the know scope (아는 상자 합(남의 몫
// 포함), the chests a take with no where takes from; a chest with no way left out and said by place, a chest no one read inside said
// by place). No report text is read for them; no stock: nothing counted, the words say the contents were not asked.
// Maps directly targeted take items to their structured chest counts or unopened status from body.stock.
function directTakeChestMap(st) {
  const byItem = new Map();
  if (!st?.has || !Array.isArray(st.targetedTakes) || !st.targetedTakes.length) return byItem;
  const chestByXY = new Map();
  for (const c of st.chests) {
    chestByXY.set(`${c.x},${c.y}`, c);
  }
  const seen = new Set();
  for (const { item, x, y } of st.targetedTakes) {
    const xy = `${x},${y}`;
    const key = `${item}@${xy}`;
    if (seen.has(key)) continue;
    const c = chestByXY.get(xy);
    if (!c) continue;
    seen.add(key);
    const entry = c.opened === true && c.items !== null
      ? { x, y, n: Math.max(0, +c.items[item] || 0), opened: true }
      : { x, y, n: null, opened: false };
    if (!byItem.has(item)) byItem.set(item, []);
    byItem.get(item).push(entry);
  }
  return byItem;
}

export function stateOf(r, game, stock = null, gearFacts = null, worldFacts = null, validatedSide = null) {
  const ni = nameIndex(game);
  const bodyBag = r?.state?.body?.me?.bag;
  const bag = { ...(bodyBag && typeof bodyBag === 'object' ? bodyBag : {}) };
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const gf = S0 ? S0.gear : readGearFacts(gearFacts), wornOnly = new Set();
  if (gf.known) {
    for (const m of [gf.hand.item, ...gf.worn]) if (m && !(m in bag) && ni.en.has(m)) { bag[m] = 1; wornOnly.add(m); }
  }
  const st = S0 ? S0.stock : readStock(stock);
  const wf = S0 ? S0.world : readWorldFacts(worldFacts);
  const targetedTakes = directTakeChestMap(st);
  const S = { bag, stock: st.has, placesShort: filled(r?.state?.world?.places_more) };
  S.have = (nm) => +bag[nm] || 0;
  S.smelt = (nm) => smeltOf(wf, nm);
  S.wornOnly = (nm) => wornOnly.has(nm);   // not in the bag's counts: read from the hand or the worn gear
  // the know scope's count of it (the mod's, as it is), its chests with no way that hold it, the scope's unseen chests
  S.inChests = (nm) => inKnow(st, nm);
  // the report.chests lines of the chests outside the bases that hold the item (kept when the chests list is cut)
  S.chestLines = (nm) => st.outsideLines.filter((x) => +x.items[nm] > 0).map((x) => x.line);
  S.stations = (nm) => stationsOf(st, nm);
  S.placed = (nm) => placedOf(st, nm);
  S.targetedChests = (nm) => targetedTakes.get(nm) || [];
  return S;
}
// "아는 상자 합(남의 몫 포함)에 22" / "…에 없음; 가는 길 없는 상자 (31,16)에 5" / no stock: the contents not asked
const chestText = (c) => knowText(c);
const targetedText = (S, nm) => {
  const list = S?.targetedChests ? S.targetedChests(nm) : [];
  return list.length
    ? `, 지목 상자 ${list.map((t) => (t.opened ? `chest:${t.x},${t.y}: ${t.n}개` : `chest:${t.x},${t.y}: 안 열어 봄`)).join(', ')}`
    : '';
};

// State predicates the bridge table names (select-bridge.json situations.when.state).
export const STATES = {
  lost_items: (r, gf, vf) => (vf?.known ? vf.losses.length > 0 : false),
  low_hp: (r, gf, vf) => { const ratio = hpRatio(vf); return ratio != null && ratio < 0.6; },
  tools_scarce: (r, gf) => (gf?.known ? gf.usablePicks <= 1 : false),
  gear_alert: (r, gf) => (gf?.known ? gf.alert.has : false),
  smelt_alert: (r, gf, vf, wf) => (wf?.known ? wf.smelt.hasAlert : false),
  smelt_overlap: (r, gf, vf, wf) => (wf?.known ? wf.smelt.hasOverlap : false),
  smelt_deferred: (r, gf, vf, wf) => (wf?.known ? wf.smelt.hasDeferred : false),
  downs_repeat: (r, gf, vf) => ['back_up', 'fight_end'].includes(r?.wake?.trigger) && downsNearFromVitals(vf, { radius: DOWN_RADIUS, hours: DOWN_RECENT_H, trigger: r?.wake?.trigger }).recent >= 2,
};

// The goal kinds (-> brief sections) of this report: what the goal, the plan, the last decision, the reject reason and
// the last answers name, and the situations of the bridge table. No game graph needed.
export function situationsOf(r, table, lastKinds = [], gearFacts = null, vitalsFacts = null, worldFacts = null, validatedSide = null) {
  const goals = new Map(), situations = [];
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const gf = S0 ? S0.gear : readGearFacts(gearFacts);
  const vf = S0 ? S0.vitals : readVitalsFacts(vitalsFacts);
  const wf = S0 ? S0.world : readWorldFacts(worldFacts);
  const goal = (g, why) => { if (table.goals[g] && !goals.has(g)) goals.set(g, why); };
  const work = r?.state?.work || {};
  const tl = Array.isArray(r?.timeline) ? r.timeline.filter((x) => x && (x.kind === 'step_end' || x.kind === 'my_decision' || x.kind === 'answer_rejected')) : [];
  const said = J([work.goal_now?.text, work.goal_now?.running, work.plan, ...tl]);
  for (const [re, g] of table.templateRe) if (re.test(said)) goal(g, '목표·계획·지난 답의 문구');
  for (const g of lastKinds) goal(g, '지난 답의 goal.do');
  const trig = r?.wake?.trigger;
  for (const [id, s] of Object.entries(table.situations)) {
    const on = s.when?.trigger ? s.when.trigger.includes(trig) : s.when?.state ? !!STATES[s.when.state]?.(r, gf, vf, wf) : false;
    if (!on) continue;
    situations.push(id);
    for (const g of s.to || []) goal(g, `상황: ${s.ko}`);
  }
  return { goals, situations };
}

// ---------------------------------------------------------------- what is wanted, and how many
const UNIT = '(?:개|자루|벌|장)';
// after a name in an order: an optional amount, a particle, a few adverbs, then the verb of obtaining — nothing else
const AFTER = new RegExp(`^(?:\\([A-Za-z0-9]+\\))?\\s*(?:(\\d+)\\s*${UNIT})?\\s*(?:을|를|도|만|이나|씩)?\\s*((?:(?:좀|더|새로|다시|얼른|빨리|먼저)\\s*)*)(만들|제작|제련|가공|캐(?=[\\s서줘와고러]|$)|모아|모으|구해|가져)`);
const VERB_KIND = { 만들: 'make', 제작: 'make', 제련: 'process', 가공: 'process', 캐: 'gather', 모아: 'gather', 모으: 'gather', 구해: 'gather', 가져: 'gather' };
// What may follow the verb stem for the sentence to ask this character to do it now. Everything else gives nothing:
// a ban ("만들지 마"), the past or a question ("만들었어?", "만들 수 있어?"), a condition or a permission ("만들면",
// "가져가도 돼"), a verb that only describes another noun ("상자 만들 나무") — except "… 제련할 재료", which is about
// the thing itself — and a sentence whose doer is someone else ("내가 … 만들 테니").
const HA = /^\s*(?:좀\s*)?(?:해(?!도)|하고|하자|하기|부탁|할\s*재료|$|,)/;
const FORM = { 만들: /^(?:어(?!도)|자|고|기|래|라)|^\s+재료/, 제작: HA, 제련: HA, 가공: HA, 캐: /^/, 모아: /^(?!도)/, 모으: /^(?:고|자|기|러)/, 구해: /^(?!도|야)/, 가져: /^(?:와|오|다)/ };
const NOT_ASKED = /지\s*(?:마|말|않|못)|안\s*해도|필요\s*없|그만|^(?:하)?고\s*있/, REQUEST = /^\s*(?:어|해|와|다|오)?\s*(?:서\s*)?(?:줄|주|줘)/, OTHER_DOER = /(?:^|\s)(?:내가|제가|나는|난|저는|우리가)(?=\s)/;
// The verb of obtaining that an order says of the name m: {n, vk, more ("N개 더": N more, whatever is held)} or null.
export function orderVerb(text, m) {
  const a = text.slice(m.end).match(AFTER);
  if (!a) return null;
  const from = Math.max(text.lastIndexOf('.', m.at), text.lastIndexOf('!', m.at), text.lastIndexOf('?', m.at), text.lastIndexOf('\n', m.at)) + 1;
  const rest = text.slice(m.end + a[0].length), end = rest.search(/[.!?\n]/), tail = end < 0 ? rest : rest.slice(0, end);
  if (!FORM[a[3]].test(tail) || NOT_ASKED.test(tail) || OTHER_DOER.test(text.slice(from, m.at))) return null;
  if (end >= 0 && rest[end] === '?' && !REQUEST.test(tail)) return null;
  return { n: a[1] ? +a[1] : null, vk: VERB_KIND[a[3]], more: /더/.test(a[2]) };
}
const amountAfter = (text, m) => { const x = text.slice(m.end, m.end + 24).match(new RegExp(`^(?:\\([A-Za-z0-9]+\\))?\\s*(\\d+)\\s*${UNIT}`)); return x ? +x[1] : null; };
// The words of a chat order (a host order that set no goal): the object of a verb of obtaining (orderVerb, W rules). A /ai command
// says nothing here.
function orderWords(game, o, text, from, put, isProcess) {
  if (o.is_cmd) return;
  for (const m of findMentions(game, text)) {
    const v = orderVerb(text, m);
    if (!v) continue;
    if (v.vk === 'process' && !isProcess(m.k)) continue;   // "광석을 … 제련": the material, not what is wanted
    put(m.k, { n: v.n, kind: v.vk === 'gather' ? 'gather' : 'make', from, more: v.more, order: o });
  }
}
// What is wanted, and how many: running goal, remaining plan steps, and open host orders read solely from body.goal_facts v6.
const MAKES = new Set(['craft', 'smelt', 'gather']);
export function wants(r, game, view, goalFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const { F, all: orders } = sideOrdersFromValidated(S0 ? S0.goal : readGoalFacts(goalFacts));
  const ni = nameIndex(game), out = new Map();
  let closed = 0;
  const put = (k, o) => { if (!k || out.has(k)) return; if (view && !view.open.has(k)) { closed++; return; } out.set(k, { k, ...o }); };
  const isProcess = (k) => kg.recipeOf(game, k, view).at.some((a) => a.kind === 'process');
  const made = (d) => (d === 'gather' ? 'gather' : 'make');
  const work = r?.state?.work || {}, body = r?.state?.body || {};
  if (F.known) {
    const g = F.now;
    if (g && MAKES.has(g.do) && g.item && !(g.do === 'smelt' && g.mode !== 'put')) {
      const left = work.step && typeof work.step.left === 'number' ? work.step.left : g.count > 0 ? g.count : null;
      if (left !== 0) put(ni.en.get(g.item), { n: left, kind: made(g.do), from: '지금 목표', goal: true });
    }
    const bagNow = body.me?.bag && typeof body.me.bag === 'object' ? body.me.bag : {};
    for (const at of ['next', 'left']) {
      for (const s of F.plan) {
        if (s.at !== at || !MAKES.has(s.do) || !s.item || s.mode === 'take') continue;
        let n = s.count > 0 ? s.count : null;
        if (s.do !== 'smelt' && n != null && s.count_is !== 'more') { n = Math.max(0, n - (+bagNow[s.item] || 0)); if (n === 0) continue; }
        put(ni.en.get(s.item), { n, kind: made(s.do), from: at === 'next' ? '계획 단계' : '멈춘 계획의 남은 단계', goal: true });
      }
    }
    for (const o of orders) {
      if (!OPEN_STATES.has(o.state)) continue;
      const from = `지시 ${o.id}`, og = o.goal;
      if (og) { if ((og.do === 'craft' || og.do === 'gather') && og.item) put(ni.en.get(og.item), { n: og.count > 0 ? og.count : null, kind: made(og.do), from, order: o }); continue; }
      orderWords(game, o, String(o.text), from, put, isProcess);
    }
  }
  return { list: [...out.values()], orders, closed };
}

// ---------------------------------------------------------------- open host orders <-> goal records
// The record kinds that carry out what an order says of a name: making -> craft, or smelt for what an automatic
// station makes; gathering -> gather.
const actsOf = (game, view, k, vk) => (vk === 'gather' ? ['gather'] : vk === 'process' || kg.recipeOf(game, k, view).at.some((a) => a.kind === 'process') ? ['smelt'] : ['craft']);
// Links host orders to report.recent.experience.recent indices solely from body.world_facts v5 (no report-text fallback).
export function linkOrderRecords(r, game, orders, worldFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const wf = S0 ? S0.world : readWorldFacts(worldFacts);
  const rec = wf.known ? wf.experience.recent : [];
  if (!rec.length) return [];
  const ni = nameIndex(game), out = [];
  for (const o of orders) {
    const text = String(o.text), ent = findMentions(game, text).map((m) => ({ k: m.k, n: amountAfter(text, m) }));
    if (!ent.length) continue;
    const sinceSec = typeof o.ago_s === 'number' ? o.ago_s + 90 : Infinity;
    for (const e of rec) {
      const k = ni.en.get(e.item);
      if (!k) continue;
      if (e.agoS >= 0 && e.agoS > sinceSec) continue;   // ended before the order was given
      const es = ent.filter((x) => x.k === k);
      if (!es.length) continue;
      const key = e.count > 0 ? `${e.kind}:${e.item}×${e.count}` : `${e.kind}:${e.item}`;
      out.push({ order: o.id, open: OPEN_STATES.has(o.state), i: e.i, key, numHit: !!(e.count > 0 && es.some((x) => x.n === e.count)), done: e.done });
    }
  }
  return out;
}

// ---------------------------------------------------------------- a host order in the memory graph
// What a host order led to is not guessed from the report's text (item names and "N분 전"): it is read from the
// character's memory graph (memgraph.mjs MemIndex over the mod's events.jsonl), where the mod wrote it:
//   order event {text, was -> now, report}  ->  the answer that made it 따름 (sess#report)
//   -> the goal runs that answer set (goal_end source_raw "llm:<member>#<report>"), each with its result.
// The link itself is memgraph's (orderLinker: the rule of the about-player query "부탁받은 일").
// Which order events are this report's order: the events carry no order id (AIExperience.Order writes text, was, now,
// report), so they are matched by
//   - the same words (the mod writes the text whole),
//   - the time: an order's first event is the answer that changes it, never before the order was given. Given =
//     nowSec - ago_s (the bridge's clock when the report came in; the event's t is the same machine's clock), with
//     GIVEN_SLACK seconds for rounding. So the events of an earlier order with the same words are not taken;
//   - the shape: the first event leaves 받음 (a /ai goal order starts as 따름) and the last one's state is the state the
//     report gives — else the file is behind the report or these are another order's (an order that took over 따름 from
//     the same words said before has no such first event: unknown).
// null = the graph cannot say (no memory, no time, no events yet, a mismatch): the caller then states nothing about
// the order's goals and gives the recipe line as it would without a graph.
// The mod posts every event when it happens, before the report that follows is built (AIExpCore.Event; a goal's end is
// posted in AIGoals.ClearGoal before AIPlanner.OnGoalEnded asks for the report). Since 2026-11-13 (기록쓰기분리) the
// file is written by the mod's record writer thread (Core/AIRecordWriter.cs, one FIFO), and AIPlanner.Report holds the
// built report unsent until that writer has written everything posted before it (AIRecordGate; after 5 s it goes
// anyway with a RECWRITE line in Player.log). The bridge reads the file again for every call (memgraph context ->
// refresh), so the goal that just ended is in the graph: nothing of the report's goal / why_ended / last_decision is
// used to fill in.
export const GIVEN_SLACK = 3;
const linkers = new WeakMap();
function linkerOf(store) {
  const rows = store.rows(), cached = linkers.get(rows);
  if (cached?.count === rows.length) return cached.linker;
  const linker = orderLinker(store);
  linkers.set(rows, { count: rows.length, linker });
  return linker;
}
export function orderInGraph(o, ctx, nowSec) {
  const mem = withMemoryStore(ctx);
  if (!mem?.store || !o?.text) return null;
  const hasUnix = Number.isFinite(o.unix) && o.unix > 0;
  const hasAgo = typeof o.ago_s === 'number' && Number.isFinite(nowSec);
  if (!hasUnix && !hasAgo) return null;
  const store = mem.store, text = String(o.text), given = hasUnix ? o.unix : nowSec - o.ago_s, cmd = o.is_cmd === true;
  const all = store.rows({ kinds: ['order'], utcFrom: given - GIVEN_SLACK }).filter((e) => e.text === text);
  if (!all.length) return null;
  const sess = all[all.length - 1].sess, same = all.filter((e) => e.sess === sess);
  // one order's events are a chain: each one leaves the state the one before it made. Read from the last event back,
  // the chain ends where that does not hold — there another order of the same words begins (review4 F3: a /ai goal
  // set again seconds after the same one ended; the earlier one's closing event is not this order's)
  let from = same.length - 1;
  while (from > 0 && same[from - 1].now === same[from].was) from--;
  const E = same.slice(from);
  if (E[0].was !== (cmd ? '따름' : '받음') || E[E.length - 1].now !== o.state) return null;
  const L = linkerOf(store), of = L.of({ text, orders: E, cmd });
  // a goal of this order started after the order was given (a run whose start is not written is kept)
  const rs = of.rs.filter((u) => !u.t0 || u.t0 >= given - GIVEN_SLACK);
  // a plan of which no step was taken is in the record too (AIPlanner.cs: result accepted, decision set-refused): it
  // set no goal
  const plans = of.plans.filter((p) => p.decision !== 'set-refused');
  return { sess, events: E, reports: [...of.took].map((k) => +k.split('#')[1]), plans, rs, runs: L.runs };
}
// The runs by which the goals the order's answers set made the item for the whole amount asked (the newest that reach
// it), or null:
// - craft: completed craft runs of the item; their counted amount ("완료 a/b": a) reaches need;
// - what an automatic station makes: every smelt step of the item in the plans (put and take) has a completed run, one
//   of them is a take, and the take steps' amounts reach need (a put alone is not the thing in the bag).
// Anything else (no run, a run that ended another way, a hand-over only) is not "made".
export function madeInGraph(G, nm, acts, need) {
  const done = G.rs.filter((u) => u.outcome === 'completed' && acts.some((a) => u.key === `${a}:${nm}`));
  if (!done.length) return null;
  if (acts.includes('smelt')) {
    const steps = G.plans.flatMap((p) => String(p.goal).split(' → ')).filter((s) => new RegExp(`^smelt ${esc(nm)}(?: |$)`).test(s));
    const takes = steps.filter((s) => /mode=take/.test(s)).map((s) => +(s.match(/^smelt \S+ (\d+)(?: |$)/) || [])[1] || 0);
    return takes.length > 0 && done.length >= steps.length && takes.reduce((a, n) => a + n, 0) >= need ? done.slice(-Math.max(1, steps.length)) : null;
  }
  // the newest completed runs that reach the amount (the line names these, not every run of a long history)
  const amt = (u) => (u.got >= 0 ? u.got : u.count || 0), pick = [];
  let sum = 0;
  for (const u of [...done].reverse()) { if (sum >= need) break; if (amt(u) > 0) { pick.unshift(u); sum += amt(u); } }
  return sum >= need ? pick : null;
}
// Whether the report shows the item was lost at a down after it was made (lost_on_down: items that left the bag, ago_s
// on the mod's real-time clock; a run's end t1 and nowSec are wall-clock seconds). A loss whose time cannot be set
// against the making counts as after it: the recipe line is then given (the unsure side).
export function lostAfterMade(r, nm, made, nowSec) {
  const madeAgo = Math.min(...made.map((u) => (u.t1 ? nowSec - u.t1 : Infinity)));   // the latest of the makes
  return (Array.isArray(r?.state?.body?.lost_on_down) ? r.state.body.lost_on_down : []).some((d) => d && typeof d === 'object' && d.items && +d.items[nm] > 0 && !(typeof d.ago_s === 'number' && Number.isFinite(madeAgo) && d.ago_s > madeAgo + GIVEN_SLACK));
}
// The words of a fact line for what the graph holds of an order: the answer(s), their plan, then goals with their
// results, in the form the memory queries use (memgraph runLine; "N분 전" is play time, as in experience.recent — while memTime
// is on the real time, as the memory results).
// must: the runs a statement of the line rests on (the makes, when the recipe is left out) — always written, first.
// The other runs of the order follow, the newest first, SHOW_RECORDS in all at most (never fewer than must).
// later: goals of the same item that ended after the order's, set by other answers — stated apart, not as this order's.
// One line is at most WORDS_CAP characters (about the length of a recipe line with two materials; the live r14 line is
// 470): past it the other runs go first, then the later ones, then the earlier of two plans, then the plan's text is
// cut. Whatever is left out is marked "이번 입력에서 생략됨"; must is never left out.
export const WORDS_CAP = 600, SHOW_PLANS = 2;
const TIMELINE_END_SLACK_SEC = 5;
function timelineStepEnds(r, nowSec) {
  const list = Array.isArray(r?.timeline) ? r.timeline : [];
  const out = [];
  for (const e of list) {
    if (!e || e.kind !== 'step_end' || (!e.what && !e.basis)) continue;
    const endUnix = Number.isFinite(nowSec) && typeof e.ago_s === 'number' ? nowSec - e.ago_s : null;
    out.push({
      source: typeof e.source === 'string' ? e.source : '',
      outcome: typeof e.outcome === 'string' ? e.outcome : '',
      step: typeof e.step === 'string' ? e.step : '',
      goal: typeof e.goal === 'string' ? e.goal : '',
      endUnix,
    });
  }
  return out;
}
function sameReportStepEnd(u, ends) {
  if (!u || !ends?.length || !u.srcRaw) return false;
  return ends.some((e) => e.source === u.srcRaw
    && e.outcome === u.outcome
    && e.endUnix != null && u.t1 > 0 && Math.abs(e.endUnix - u.t1) <= TIMELINE_END_SLACK_SEC
    && (!u.item || e.step.includes(u.item) || e.goal.includes(u.item)));
}
function graphWords(mem, G, nm, must = [], reportEnds = null) {
  const runOpts = reportEnds?.length ? { suppressDropCause: (u) => sameReportStepEnd(u, reportEnds) } : null;
  const run = (u) => `${atTime(mem, u.t1, u.play1)} ${runLine(mem, u, true, null, runOpts)}`;   // 기억고침묶음 1: memTime on — the end's real time once (off: the play time, as before)
  const others = G.rs.filter((u) => !must.includes(u)).sort((a, b) => b.play1 - a.play1);
  const lastEnd = G.rs.length ? G.rs[G.rs.length - 1].play1 : Infinity;
  const later = nm ? G.runs.filter((u) => u.sess === G.sess && u.item === nm && u.play1 > lastEnd && !G.rs.includes(u)).sort((a, b) => b.play1 - a.play1) : [];
  const goals = [...new Set(G.plans.map((p) => String(p.goal)))];   // the same plan given again is written once
  const by = G.reports.length ? `이 지시를 따름으로 바꾼 답(보고 #${G.reports.join(', #')})이 세운 목표` : '이 지시로 건 목표';
  const build = (nOther, nLater, nPlan, planCut) => {
    const shown = goals.slice(-nPlan).map((g) => (planCut && g.length > planCut ? `${g.slice(0, planCut)}…(줄임)` : g));
    const plan = shown.length ? ` "${shown.join(' / ')}"${goals.length > nPlan ? `(앞의 계획 ${goals.length - nPlan}개는 이번 입력에서 생략됨)` : ''}` : '';
    const rs = [...must, ...others.slice(0, nOther)], left = others.length - nOther;
    const list = rs.length ? `${rs.map(run).join('; ')}${left > 0 ? ` 외 ${left}건(이번 입력에서 생략됨)` : ''}` : '끝난 목표 기록 없음';
    const lat = later.length ? ` · 그 뒤에 끝난 이 품목의 다른 목표 — ${nLater ? later.slice(0, nLater).map(run).join('; ') : ''}${later.length > nLater ? `${nLater ? ' 외 ' : ''}${later.length - nLater}건${nLater ? '' : ' 있음'}(이번 입력에서 생략됨)` : ''}` : '';
    return `기억 기록: ${by}${plan}의 결과 — ${list}${lat}`;
  };
  let nOther = Math.min(others.length, Math.max(0, SHOW_RECORDS - must.length)), nLater = Math.min(later.length, 2), nPlan = Math.min(goals.length, SHOW_PLANS), planCut = 0;
  let s = build(nOther, nLater, nPlan, planCut);
  while (s.length > WORDS_CAP) {
    if (nOther > 0) nOther--; else if (nLater > 0) nLater--; else if (nPlan > 1) nPlan--; else if (planCut !== 60 && goals.length) planCut = planCut === 0 ? 160 : 60; else break;
    s = build(nOther, nLater, nPlan, planCut);
  }
  return s;
}

// Maps pre-split vitals_facts.downs indices onto post-split report.recent.downs indices (timeline downs are never cut).
function vitalsDownRecentMap(vf, r) {
  const map = new Map();
  const recent = Array.isArray(r?.recent?.downs) ? r.recent.downs : [];
  if (!vf?.known || !Array.isArray(vf.downs) || !vf.downs.length || !recent.length) return map;
  const matches = (d, entry) => {
    const text = typeof entry === 'string' ? entry : String(entry?.text || '');
    if (!text) return false;
    if (typeof d?.wall === 'string' && d.wall && !text.includes(d.wall)) return false;
    if (Array.isArray(d?.spot) && d.spot.length === 2 && Number.isFinite(d.spot[0]) && Number.isFinite(d.spot[1])) {
      const sx = Math.round(d.spot[0]), sy = Math.round(d.spot[1]);
      const coordRe = new RegExp(`(?<!\\d)${sx},${sy}(?!\\d)`);
      if (!coordRe.test(text) && !text.includes(`${d.spot[0]},${d.spot[1]}`)) return false;
    }
    return true;
  };
  let ri = 0;
  for (let vi = 0; vi < vf.downs.length && ri < recent.length; vi++) {
    if (matches(vf.downs[vi], recent[ri])) {
      map.set(vi, ri);
      ri++;
    }
  }
  if (ri === recent.length) return map;
  map.clear();
  if (recent.length <= vf.downs.length) {
    for (let j = 0; j < recent.length; j++) map.set(j, j);
  }
  return map;
}

// ---------------------------------------------------------------- the search
// view: the character's view (null = the developer's whole graph; the bridge never passes null). lastKinds: goal
// kinds of this member's last answers (select.mjs keeps them), so their usage sections come with the next report.
// conditions false: only the goal kinds and situations (the facts switch is off).
// mem: this character's memory context (memgraph context(): store, play, cond — null when the memory cannot be read);
// nowSec: the clock when the report came in (epoch seconds). With both, what a host order led to is read from the
// memory graph (orderInGraph); without, nothing is said about it.
// goalFacts: body.goal_facts v6 (none: unknown, no report-text fallback). side: optional pre-validated bundle.
export function retrieve(r, { game, view, table, lastKinds = [], conditions = true, mem = null, nowSec = null, stock = null, goalFacts = null, eventsFacts = null, gearFacts = null, vitalsFacts = null, worldFacts = null, side = null }) {
  const S0 = isSideBundle(side) ? side : makeSideBundle({
    stock: conditions && game ? readStock(stock) : null,
    goal: conditions && game ? readGoalFacts(goalFacts) : null,
    events: conditions && game ? readEventsFacts(eventsFacts, r) : null,
    gear: readGearFacts(gearFacts),
    vitals: readVitalsFacts(vitalsFacts),
    world: readWorldFacts(worldFacts),
    obs: null,
  });
  const { goals, situations } = situationsOf(r, table, lastKinds, null, null, null, S0);
  const vf = S0.vitals;
  const R = { seeds: [], trees: [], holds: [], names: new Set(), goals, situations, closed: 0, stops: { met: 0, chest: 0, unknown: 0, depth: 0 }, facts: [], forced: new Map(), orderRecords: [], orderGraph: { asked: 0, found: 0 }, orderNotes: [] };
  if (!conditions) return R;
  const goal = (g, why) => { if (table.goals[g] && !R.goals.has(g)) R.goals.set(g, why); };
  const force = (id, idx) => { if (idx.length) R.forced.set(id, new Set([...(R.forced.get(id) || []), ...idx])); };
  const dn = situations.includes('downs_repeat') ? downsNearFromVitals(vf, { radius: DOWN_RADIUS, hours: DOWN_RECENT_H, trigger: r?.wake?.trigger }) : null;
  if (dn) {
    const recentMap = vitalsDownRecentMap(vf, r);
    const mapped = dn.idx.map((i) => recentMap.get(i)).filter((j) => Number.isInteger(j));
    force('recent_downs', mapped.slice(-CAP.recent_downs));
  }
  if (!game) { R.facts = factLines(null, R, null, dn); return R; }   // no game graph: the table and the report's own state only
  const S = stateOf(r, game, null, null, null, S0);
  const W = wants(r, game, view, null, S0); R.closed += W.closed;
  const chestIdx = new Set();
  // one material (or the wanted thing itself): need q, the bag, every chest; what is still lacking is opened
  const expand = (k, q, d, top = null) => {
    const nm = game.nodes[k].name, have = S.have(nm), c = S.inChests(nm);
    const node = { k, q, have, chest: c, d, top };
    R.names.add(nm);
    // a goal counts what is made from now on, so nothing held counts; an order and a material count what is held
    // the wanted thing of an order that is not covered: the recipe is for the whole amount asked (what is held is stated)
    // "N개 더" in an order: N more are to be made whatever is held, as with a goal
    const fresh = !!(top?.goal || top?.more);
    const held = fresh ? 0 : have + c.total, lack = top && held < q ? q : Math.max(0, q - held);
    node.lack = lack;
    if (!fresh && have >= q) { node.state = 'met'; R.stops.met++; return node; }
    if (!fresh && c.total > 0) { for (const i of S.chestLines(nm)) chestIdx.add(i); goal('take', `${label(game, k)}: 상자에 ${c.total}`); }
    if (lack === 0) { node.state = 'chest'; R.stops.chest++; return node; }
    if (d >= MAX_DEPTH) { node.state = 'depth'; R.stops.depth++; return node; }
    const rc = kg.recipeOf(game, k, view); R.closed += rc.closed;
    const at = rc.at.filter((a) => a.kind !== 'other');
    if (!at.length) { node.state = 'unknown'; R.stops.unknown++; return node; }
    const kind = at.some((a) => a.kind === 'process') ? 'process' : 'craft';
    goal(kind === 'process' ? 'smelt' : 'craft', `${label(game, k)}은(는) ${kind === 'process' ? '자동 가공 시설' : '제작대·손'}에서 나옴`);
    node.state = 'make';
    const times = Math.max(1, Math.ceil(lack / (at[0].out || 1)));
    node.make = { kind, all: [], any: at.map((a) => { const sn = game.nodes[a.k]?.name; if (a.kind !== 'hand' && sn) R.names.add(sn); return { k: a.k, hand: a.kind === 'hand', places: a.kind === 'hand' ? ['손'] : S.stations(sn), inBag: a.kind === 'hand' ? 0 : S.have(sn) }; }) };
    for (const m of rc.mats) node.make.all.push(expand(m.k, m.n * times, d + 1));
    return node;
  };
  const reportEnds = timelineStepEnds(r, nowSec);
  const graphs = new Map(), told = new Set(), musts = new Map();   // order id -> what the memory graph holds of it (null: it cannot say)
  const graphOf = (o) => { if (!graphs.has(o.id)) { const G = orderInGraph(o, mem, nowSec); graphs.set(o.id, G); R.orderGraph.asked++; if (G) R.orderGraph.found++; } return graphs.get(o.id); };
  for (const w of W.list) {
    const n = game.nodes[w.k];
    if (w.order) graphOf(w.order);
    R.seeds.push({ k: w.k, name: n.name, n: w.n, kind: w.kind, from: w.from });
    R.names.add(n.name);
    if (w.kind === 'gather') { const c = S.inChests(n.name); if (c.total > 0) { for (const i of S.chestLines(n.name)) chestIdx.add(i); R.holds.push({ ...w, have: S.have(n.name), chest: c }); } continue; }
    const tree = expand(w.k, w.n ?? 1, 0, { from: w.from, goal: !!w.goal, n: w.n, more: !!w.more });
    // the goals this order's answers set made the item, by the memory graph: the fact line says what the graph holds
    // and carries no recipe (the search above still ran, so the goal kinds and the kept list lines are as before)
    const G = w.order ? graphOf(w.order) : null;
    const made = tree.state === 'make' && G ? madeInGraph(G, n.name, actsOf(game, view, w.k, 'make'), w.n ?? 1) : null;
    // made, and the report does not show it lost at a down since: no recipe. Lost: the recipe line stays, and the line of
    // the order's goals below names the makes
    if (made && !lostAfterMade(r, n.name, made, nowSec)) { tree.carried = graphWords(mem, G, n.name, made, reportEnds); told.add(w.order.id); }
    else if (made) musts.set(w.order.id, [...(musts.get(w.order.id) || []), ...made]);
    R.trees.push(tree);
  }
  // an order with a wanted thing whose answers' goals have ended in the graph, and no line above says them: one line of them
  for (const [id, G] of graphs) if (G && !told.has(id) && G.rs.length) R.orderNotes.push(`지시 ${id} — ${graphWords(mem, G, null, musts.get(id) || [], reportEnds)}`);
  R.orderRecords = linkOrderRecords(r, game, W.orders, null, S0);
  // list lines to keep when the list is cut
  const names = [...R.names];
  force('chests', [...chestIdx].slice(0, CAP.chests));
  force('exp.recent', [...R.orderRecords].sort((a, b) => (b.numHit - a.numHit) || (a.i - b.i)).slice(0, CAP['exp.recent']).map((x) => x.i));
  if (names.length) for (const id of Object.keys(CAP)) {
    if (id === 'recent_downs' || id === 'chests') continue;
    let hit = listItems(r, id).map((t, i) => ({ t, i })).filter((x) => names.some((nm) => x.t.includes(nm)));
    if (id === 'places') { const dist = (t) => { const m = t.match(/, (\d+)칸/); return m ? +m[1] : 1e9; }; const st = (t) => (/^(station|pot):/.test(t) ? 0 : 1); hit = hit.sort((a, b) => st(a.t) - st(b.t) || dist(a.t) - dist(b.t)); }   // the stations of the conditions first, then the nearest
    force(id, hit.slice(0, Math.max(0, CAP[id] - (R.forced.get(id)?.size || 0))).map((x) => x.i));
  }
  R._noWaySet = new Set();
  R.hostKnow = view ? hostKnowledge(r, game, view, S, R, null, null, null, S0) : [];
  if (R.lack?.length) goal('maintain', '모드가 정비 재료가 모자란다고 보고함');   // the maintain section (repair, salvage) goes with those lines
  R.facts = factLines(game, R, S, dn);
  R.noWayChests = [...R._noWaySet];
  delete R._noWaySet;
  return R;
}

// ---------------------------------------------------------------- what the host named: short knowledge lines
// The host says "수리대는 주괴 5개" or "분해하면 고철이 나와": the things named (hostMentions: one object each, whole
// words, no monsters, everyday and monster words only when the sentence is about the thing) get a line of what the
// open game knowledge holds of them, whether or not the sentence asks to make anything — what the character has of it
// (the bag, or where a placed one is known; first, so a cut line keeps it), what it is (the game's description), how
// it is made (where and from what, with what the bag holds now), what is done there (a station: how many recipes and
// the first few; a facility without recipes: said so), and the hand-written rules about it.
// Facts only, never worded as something to do. When a line is given:
//   - once: for the words that are new in this call (host_said: the order the report carries, the newest host line).
//     An order that stays open is in every later report; its things are not said again unless that order asks to
//     obtain them (then the making line is there too). They stay open, so recall still answers about them.
//   - not for a /ai command (the mod's own goal wording, not a sentence about the thing).
//   - not for a sentence that forbids or refuses it, or only asks back ("수리대는 만들지 마", "수리대 필요 없어",
//     "만들었어?": hostMentions denied — the same judgement as for what an order wants, review 2).
//   - not for a thing with no rule that the character already has (in the bag; a placed facility it knows — for a
//     chest, any chest it knows), that a line above is about, or that the host named as a place or a means ("상자에
//     넣어", "포털로 와"): the report and that line show it.
// What a line leaves out: how it is made, when the character has one or the host named it as a place or a means
// (review 2026-11-10 c051: "상자에 든 … 용광로에 넣어" must not read as a reason to craft a chest); for a thing it has
// not seen itself, whether a recipe exists at all (one wording, as the making lines: "아직 모름").
// Caps (each a number of this file):
//   HOST_THINGS 2 — the things given a line per call. In the 103 recorded calls the host's words name 0 to 4 game
//     things, nearly all of them things the character has or a line above is about. Those with a rule come first,
//     then facilities, then the rest in the order said.
//   HOST_LINE 360 — one thing's line (a recipe fact line with two materials is about 300).
//   HOST_RULES 2 / HOST_RULE 420 — the rule lines per call, each rule once (the two repair rules are 300–390
//     characters). A cut rule says how to read it whole.
//   LACK_THINGS 2 / one salvage candidate line (below) — the lines of what the mod reports lacking, each HOST_LINE at most,
//     and the bag's salvage candidates once a call (none when the report carries the mod's own maintain_options).
// So at most 2×360 (host things) + 2×360 (lacking things) + 360 (salvage candidates) + 2×420 (rules) + the one line of
// rules left out (about 100) = about 2,740 characters a call (lackfix 2026-11-15, review L2: the 1,560 said before left out
// the lacking lines); 1,560 when nothing is lacking. Under 12% of the average report turn (23,400) at the worst.
export const HOST_THINGS = 2, HOST_LINE = 360, HOST_RULES = 2, HOST_RULE = 420;
const clip = (s, max, tail = '…') => (s.length > max ? `${s.slice(0, max - tail.length)}${tail}` : s);
// Maintenance repair/reinforce/upgrade goal and active shortages read from body.goal_facts (v6) and body.gear_facts (v2).
export function maintainGoal(r, goalFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const F = S0 ? S0.goal : readGoalFacts(goalFacts);
  if (!F.known) return null;
  const isMaint = (x) => !!x && x.do === 'maintain' && ['repair', 'reinforce', 'upgrade'].includes(x.mode);
  const g = isMaint(F.now) ? F.now
    : isMaint(F.last) ? F.last
    : F.plan.find((s) => s.at === 'held' && isMaint(s));
  return g ? {
    mode: g.mode,
    item: g.item,
    slot: g.slot >= 0 ? String(g.slot) : '',
    slots: Array.isArray(g.slots) ? [...g.slots] : null,
    all: g.all === true,
    repair_slots: Array.isArray(g.repair_slots) ? [...g.repair_slots] : null,
  } : null;
}
export function currentShortages(game, r, goalFacts = null, gearFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const goal = maintainGoal(r, goalFacts, S0);
  const gf = S0 ? S0.gear : readGearFacts(gearFacts);
  if (!goal || !gf.known || !gf.shortages?.list?.length) return { goal, list: [] };
  if (goal.mode && gf.shortages.mode && goal.mode !== gf.shortages.mode) return { goal, list: [] };
  if (goal.slot && gf.shortages.slot >= 0 && String(gf.shortages.slot) !== goal.slot) return { goal, list: [] };
  if (goal.item && gf.shortages.item && goal.item !== gf.shortages.item) return { goal, list: [] };
  const ni = nameIndex(game);
  const bodyBag = r?.state?.body?.me?.bag;
  const bag = bodyBag && typeof bodyBag === 'object' ? bodyBag : {};
  const list = [];
  const seen = new Set();
  for (const s of gf.shortages.list) {
    const k = ni.en.get(s.item);
    if (!k || seen.has(k)) continue;
    seen.add(k);
    const bagNow = +bag[s.item] || 0;
    // met when what came into the bag since the mod judged it fills the lack; have leaves out what the bag keeps for others
    if (s.have + bagNow - s.bag < s.need) list.push({ k, name: s.item, lack: s.lack, have: s.have, need: s.need, bagNow });
  }
  return { goal, list };
}
// The bag's things that the salvage rule's conditions seem to cover (r:salvage-scrap: not stacking, with an item level,
// not legendary), from inventory_actions.bag_slots — broken ones first, then kinds held more than once, then the rest.
// Not the slot the running repair / reinforce / upgrade goal is about.
export function salvageable(game, r, goalFacts = null, gearFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : null;
  const ni = nameIndex(game), slots = Array.isArray(r?.state?.body?.inventory_actions?.bag_slots) ? r.state.body.inventory_actions.bag_slots : [];
  const mg = maintainGoal(r, goalFacts, S0);
  const excluded = new Set();
  if (mg?.repair_slots?.length) for (const s of mg.repair_slots) excluded.add(String(s));
  else if (mg?.slots?.length) for (const s of mg.slots) excluded.add(String(s));
  else if (mg?.slot) excluded.add(mg.slot);
  const gf = S0 ? S0.gear : readGearFacts(gearFacts);
  const list = slots.filter((s) => { const n = game.nodes[ni.en.get(s?.item)]; return n && n.stack === false && n.lv >= 0 && !(n.rarity >= LEGENDARY) && !excluded.has(String(s.slot)); });
  const count = (it) => list.filter((s) => s.item === it).length;
  const broken = (s) => (gf.known ? gf.brokenSlots.has(s.slot) : false);
  return list.map((s, i) => ({ s, i })).sort((a, b) => broken(b.s) - broken(a.s) || (count(b.s.item) > 1) - (count(a.s.item) > 1) || a.i - b.i).map((x) => x.s);
}
export const LACK_THINGS = 2, SALVAGE_SHOW = 4;

// The bag's salvage candidates as one line of at most HOST_LINE characters, keeping SALVAGE_TAIL intact at the end.
export const SALVAGE_TAIL = ' · 모드가 분해를 거절하는 것: 착용 중인 장비, 손에 든 물건, 지금 주 도구로 쓰는 곡괭이·무기, 하나뿐인 쓸 수 있는 곡괭이·무기 · 분해한 물건은 사라짐(되돌릴 수 없음)';
export function salvageLine(can, max = HOST_LINE) {
  if (!can.length) return '';
  const st = (s) => { const t = String(s.state || ''), i = t.indexOf(')'); return i > 0 ? t.slice(0, i + 1) : t; };
  const head = (k) => `가방의 장비·도구 칸(쌓이지 않고 아이템 레벨이 있어 분해 규칙의 대상 조건에 맞아 보이는 것) ${can.length}개${can.length > k ? ` 중 ${k}개` : ''}: `;
  const items = can.slice(0, SALVAGE_SHOW).map((s) => `slot ${s.slot} ${s.item} ${st(s)}`);
  for (let k = items.length; k >= 1; k--) { const l = `${head(k)}${items.slice(0, k).join(', ')}${SALVAGE_TAIL}`; if (l.length <= max) return l; }
  return `${clip(`${head(1)}${items[0]}`, Math.max(1, max - SALVAGE_TAIL.length))}${SALVAGE_TAIL}`;   // one candidate alone too long: it is cut, the tail is not
}

const recordNoWay = (set, c) => {
  if (!set || !c || c.none || !Array.isArray(c.noway)) return;
  for (const x of c.noway) {
    if (Array.isArray(x?.at) && x.at.length >= 2 && Number.isInteger(x.at[0]) && Number.isInteger(x.at[1])) {
      set.add(`chest:${x.at[0]},${x.at[1]}`);
    }
  }
};

// Knowledge lines after the making lines: active maintenance shortages (currentShortages), then host-named items.
// LACK_THINGS lacking things a call; lines and rule lines keep the caps above.
export function hostKnowledge(r, game, view, S, R, goalFacts = null, gearFacts = null, eventsFacts = null, validatedSide = null) {
  const S0 = isSideBundle(validatedSide) ? validatedSide : makeSideBundle({
    stock: null,
    goal: readGoalFacts(goalFacts),
    events: readEventsFacts(eventsFacts, r),
    gear: readGearFacts(gearFacts),
    vitals: null,
    world: null,
    obs: null,
  });
  const L = [], rules = [];
  R.lack = [];
  const lacking = currentShortages(game, r, null, null, S0).list.filter((x) => view.open.has(x.k)).slice(0, LACK_THINGS);
  const gf = S0.gear;
  const modList = gf.known ? gf.maintainOptions.shown : false;
  let salvageSaid = false;
  for (const x of lacking) {
    const n = game.nodes[x.k], c = S.inChests(n.name);
    const works = (game.in[x.k]?.uses_item || []).length > 0 || n.name === 'ScrapPart';   // what a facility works with
    R.lack.push(n.name);
    const lackPrefix = `모드가 모자란다고 본 재료 ${label(game, x.k)} [${x.k}]: ${x.lack}개 부족(모드가 정비 판단 때 센 본 가방+파우치+시설 10칸 안 상자 ${x.have}/필요 ${x.need}) · 이번 보고의 본 가방에 ${x.bagNow}개 · ${chestText(c)}`;
    if (lackPrefix.length <= HOST_LINE) recordNoWay(R._noWaySet, c);
    L.push(clip(`${lackPrefix}${works && modList ? ' · 분해해서 채우는 후보는 보고의 maintain_options ②(모드가 거절할 칸은 뺀 목록)' : ''}${n.desc ? ` · 게임 설명 "${clip(n.desc, 90)}"` : ''}`, HOST_LINE));
    for (const q of (game.in[x.k]?.rule_about || []).map((e) => e[1])) if (!game.nodes[q]?.facts && (game.nodes[q]?.topics || []).includes('얻는 법') && !rules.includes(q)) rules.push(q);
    if (works && !modList && !salvageSaid) {
      salvageSaid = true;
      const l = salvageLine(salvageable(game, r, null, null, S0));
      if (l) L.push(l);
    }
  }
  const lineOf = new Set([...(R.trees || []), ...(R.holds || [])].map((t) => t.k));   // a line above is already about it (its recipe, or what is held)
  const ordered = new Set((R.seeds || []).filter((s) => /^지시 /.test(s.from || '')).map((s) => s.k));   // what an open order asks to obtain
  const rulesOf = (k) => (game.in[k]?.rule_about || []).map((e) => e[1]).filter((x) => !game.nodes[x]?.facts);   // the hand-written rules (open to everyone)
  const isFac = (k) => (game.in[k]?.crafted_at || []).length > 0 || kg.isFacility(game, k);
  // the things with a rule first, then facilities, then the rest; in each the order they were said
  const rank = (k) => (rulesOf(k).length ? 0 : isFac(k) ? 1 : 2);
  const said = hostMentions(game, r, null, null, S0).filter((m) => !m.denied && !m.cmd && (m.fresh || ordered.has(m.k))).map((m, i) => ({ ...m, i })).sort((a, b) => rank(a.k) - rank(b.k) || a.i - b.i);
  // where it knows a placed one: read directly from body.stock.stations / body.stock.chests (no report text regex).
  let things = 0;
  for (const m of said) {
    const k = m.k, n = game.nodes[k];
    if (!view.open.has(k)) continue;
    const rs = rulesOf(k);
    if (lacking.some((x) => x.k === k)) { for (const x of rs) if (!rules.includes(x)) rules.push(x); continue; }   // said above, as the lacking thing
    const station =(game.in[k]?.crafted_at || []).length > 0, facility = station || kg.isFacility(game, k), have = S.have(n.name);
    const at = facility ? S.placed(n.name) : [];
    const got = have > 0 || at.length > 0;   // it has one (in the bag, or a placed one it knows)
    if ((got || m.place || lineOf.has(k)) && !rs.length) continue;
    if (things >= HOST_THINGS) break;
    things++;
    const p = [];
    if (facility) p.push(at.length ? `아는 곳 ${at.slice(0, 2).join(', ')}` : have > 0 ? `가방에 ${have}개(놓아야 쓸 수 있음)` : '아는 곳 없음(아직 모름)');
    // the host speaks of repairing at it: what the character holds now of the thing the facility works with (the
    // repair cost material; how many a repair takes is the mod's to say — it reads the real cost at the station)
    const repairNoWays = [];
    if (facility && /수리|고쳐|고치/.test(m.around || '')) for (const e of game.out[k]?.uses_item || []) {
      if (!view.open.has(e[2]) || lacking.some((x) => x.k === e[2])) continue;
      const mn = game.nodes[e[2]], c = S.inChests(mn.name);
      if (c.total > 0 && c.noway?.length) repairNoWays.push(c);
      p.push(`수리 비용 재료 ${label(game, e[2])}: 가방에 지금 ${S.have(mn.name)}개${c.total > 0 ? `, ${chestText(c)}` : ''}`);
    }
    if (!facility) p.push(`가방에 지금 ${have}개`);
    if (n.desc) p.push(`게임 설명 "${clip(n.desc, 90)}"`);
    const rc = kg.recipeOf(game, k, view);
    if (got || m.place) { /* it has one, or it was named as a place or a means: how it is made is not said */ }
    else if ((R.trees || []).some((t) => t.k === k && (t.state === 'make' || t.carried))) p.push('만드는 법은 위의 만들기 줄');
    else if (rc.at.length) p.push(`만드는 곳(하나면 됨) ${rc.at.slice(0, 2).map((a) => (a.kind === 'hand' ? '손' : label(game, a.k))).join(' 또는 ')}${rc.at.length > 2 ? ` 등 ${rc.at.length}곳` : ''}, 재료(모두 필요) ${rc.mats.map((x) => `${label(game, x.k)} ×${x.n}(가방 ${S.have(game.nodes[x.k].name)})`).join(', ') || '없음'}`);
    // (a thing it saw itself: the game data's "no recipe" may be said; a thing only named: one wording for both)
    else p.push(!rc.exists && view.seen?.has(k) ? '만드는 레시피 없음(게임 자료)' : '만드는 법은 아직 모름');
    if (station) {
      const rec = view.stations.has(k) ? (game.in[k].crafted_at || []).map((e) => e[1]) : null;
      p.push(rec ? `여기서 만드는 것 ${rec.length}가지(${rec.slice(0, 3).map((x) => displayKo(game.nodes[x]) || game.nodes[x]?.name).join(', ')}${rec.length > 3 ? ' 등' : ''})` : '제작대(레시피 목록은 아직 못 봄)');
    } else if (facility) p.push('여기서 만드는 레시피 목록은 없는 시설');
    const hostFull = `호스트 말의 "${m.w}" = ${label(game, k)} [${k}]: ${p.join(' · ')}`;
    if (hostFull.length <= HOST_LINE) for (const c of repairNoWays) recordNoWay(R._noWaySet, c);
    L.push(clip(hostFull, HOST_LINE));
    for (const x of rs) if (!rules.includes(x)) rules.push(x);
  }
  for (const x of rules.slice(0, HOST_RULES)) L.push(clip(`게임 규칙 ${x}: ${kg.ruleLine(game, x, view)}`, HOST_RULE, `… (전체: recall {"q":"game","op":"rule","target":"${x.slice(2)}"})`));
  if (rules.length > HOST_RULES) L.push(`(위 물건의 게임 규칙 ${rules.length - HOST_RULES}개 더: ${rules.slice(HOST_RULES).join(', ')} — recall game rule로 봄, 이번 입력에서 생략됨)`);
  return L;
}

// ---------------------------------------------------------------- fact lines
const UNKNOWN = '만드는 법은 아직 모름 · 얻는 곳은 조회하지 않음';
export function factLines(game, R, S, dn) {
  const L = [], seen = new Set();
  let n = 0, over = false;
  const L_ = (k) => label(game, k);
  const topMade = new Map((R.trees || []).filter((t) => t.state === 'make' && !t.carried).map((t) => [t.k, t]));
  const cond = (nd) => {
    const nm = game?.nodes?.[nd.k]?.name || '';
    const base = `${L_(nd.k)} ×${nd.q} [가방 ${nd.have}/${nd.q}`;
    // the one judgement (the mod's AIStockJudge, the shared table): the bag, then the know scope's count, the unseen chests said
    const v = judge(nd.q, nd.have, nd.chest.total, nd.chest.unseen);
    if (v.verdict === 'met') return `${base} ${v.words}]`;
    recordNoWay(R._noWaySet, nd.chest);
    const ch = `, ${chestText(nd.chest)}${targetedText(S, nm)}`;
    const open = nd.state === 'unknown' ? ` · ${UNKNOWN}` : nd.state !== 'make' ? '' : !seen.has(nd.k) ? ' · 만드는 법은 아래 줄' : ` · 만드는 법은 위의 ${L_(nd.k)} 줄과 같음`;
    if (nd.chest.none) return `${base}${ch}${open}]`;   // no body.stock: no shortage judged from the chests
    if (v.verdict === 'take') return `${base}${ch} ${v.words}]`;
    // stated as facts, not as something to do: where the way to make it is written, and whether a line above already
    // makes this very thing (then that line's amount may be this material)
    const above = topMade.get(nd.k);
    const tail = nd.state === 'unknown' ? ` · ${UNKNOWN}` : nd.state !== 'make' ? ' · 더 펼치지 않음(조회하지 않음)'
      : !seen.has(nd.k) ? ' · 만드는 법은 아래 줄'
        : above ? ` · 위의 ${L_(nd.k)} ×${above.lack} 만들기 줄이 같은 물건을 만듦(그 줄 몫은 이 "가방" 수량에 아직 없음)`
          : ` · 만드는 법은 위의 ${L_(nd.k)} 줄과 같음(그 줄의 수량과는 따로 셈)`;
    return `${base}${ch} ${v.words}${tail}]`;
  };
  const stationText = (st) => {
    const known = st.filter((s) => s.places.length), inBag = st.filter((s) => !s.places.length && s.inBag > 0);
    if (known.length) {
      let left = SHOW_STATIONS, more = 0;
      const parts = [];
      for (const s of known) {
        if (s.hand) { if (left > 0) { parts.push('손'); left--; } else more++; continue; }
        const show = s.places.slice(0, left); left -= show.length; more += s.places.length - show.length;
        if (show.length) parts.push(`${L_(s.k)} — 아는 곳 ${show.join(', ')}`);
      }
      return `${parts.join(' 또는 ')}${more ? ` 외 ${more}곳` : ''}`;
    }
    if (inBag.length) return inBag.slice(0, 2).map((s) => `${L_(s.k)} — 가방에 ${s.inBag}개 있음(놓아야 쓸 수 있음)`).join(' 또는 ');
    return `${st.slice(0, 3).map((s) => L_(s.k)).join(' 또는 ')}${st.length > 3 ? ` 등 ${st.length}곳 중 하나` : ''} — ${S.placesShort ? 'state.world.places에 없음(state.world.places가 줄어서 옴 — 이번 입력에서 생략됐을 수 있음)' : '아는 곳 없음(아직 모름: 못 봤을 뿐 없다는 뜻이 아님)'}`;
  };
  const walk = (nd) => {
    if (!nd.make || seen.has(nd.k)) return;
    seen.add(nd.k);
    if (n >= FACT_LINES) { over = true; return; }
    n++;
    const t = nd.top;
    const nm = game?.nodes?.[nd.k]?.name || '';
    const head = !t ? `${L_(nd.k)} ×${nd.lack} 만들기(위 재료의 모자란 양)`
      : t.goal ? `${L_(nd.k)} ×${nd.lack} 만들기(${t.from}; 가방에 지금 ${nd.have}개${targetedText(S, nm)})`
        : t.n == null ? `${L_(nd.k)}${t.more ? ' 더' : ''} 만들기(${t.from}; 수량 없음: 1개분${t.more ? `; 가방에 지금 ${nd.have}개` : ''}${targetedText(S, nm)})`
          : `${L_(nd.k)} ×${nd.lack}${t.more ? ' 더' : ''} 만들기(${t.from}; 가방에 지금 ${nd.have}개${nd.chest.total ? `, ${(recordNoWay(R._noWaySet, nd.chest), chestText(nd.chest))}` : ''}${targetedText(S, nm)})`;
    L.push(`${head} — ${nd.make.kind === 'process' ? '자동 가공(smelt)' : '제작(craft)'}: 시설(하나면 됨) ${stationText(nd.make.any)} / 재료(모두 필요) ${nd.make.all.map(cond).join(', ') || '없음'}`);
    for (const c of nd.make.all) walk(c);
  };
  const line = (s, c = null) => { if (n >= FACT_LINES) { over = true; return; } n++; recordNoWay(R._noWaySet, c); L.push(s); };
  for (const t of R.trees) {
    if (seen.has(t.k)) continue;
    const amt = `${t.top.n == null ? '' : ` ×${t.top.n}`}${t.top.more ? ' 더' : ''}`;
    if (t.carried) { line(`${t.top.from}의 ${L_(t.k)}${amt} — ${t.carried} · 가방에 지금 ${t.have}개 · 만드는 법은 이번 입력에 싣지 않음`); continue; }
    const nm = game?.nodes?.[t.k]?.name || '';
    if (t.state === 'met') { seen.add(t.k); line(`${t.top.from}의 ${L_(t.k)}${amt} — ${S.wornOnly(nm) ? '손에 들었거나 착용 중(가방 수량에는 없음)' : `가방에 이미 ${t.have}개 있음`}${t.top.n == null ? '(지시에 수량 없음)' : ''}`); }
    else if (t.state === 'chest') { seen.add(t.k); line(`${t.top.from}의 ${L_(t.k)}${amt} — 가방에 ${t.have}개, ${chestText(t.chest)}${targetedText(S, nm)}`, t.chest); }
    else if (t.state === 'unknown') { seen.add(t.k); line(`${t.top.from}의 ${L_(t.k)}${amt} — 가방에 ${t.have}개, ${chestText(t.chest)}${targetedText(S, nm)} · ${UNKNOWN}`, t.chest); }
    else walk(t);
  }
  for (const h of R.holds) line(`모으는 것(${h.from}) ${L_(h.k)} — ${h.n == null ? '수량 없음' : `${h.from === '지금 목표' ? '남은 양' : '수량'} ${h.n}${h.more ? ' 더' : ''}`}, 가방에 ${h.have}개, ${chestText(h.chest)}${targetedText(S, game?.nodes?.[h.k]?.name || '')}`, h.chest);
  // one material in several lines: each line counted it against the same bag and chests on its own
  const uses = new Map();
  // (not below a material that a line above makes as a wanted thing: that line's amount may be this very material)
  const collect = (nd) => { if (!uses.has(nd.k)) uses.set(nd.k, []); uses.get(nd.k).push(nd); if (nd.top || !topMade.has(nd.k)) for (const c of nd.make?.all || []) collect(c); };
  for (const t of R.trees) if (!t.carried) collect(t);
  for (const [k, all] of uses) {
    // a line above that makes this very thing as a wanted thing (topMade): what it makes is where the other lines' amounts
    // may come from — supply, not one more use (user play 2 r#16: 27 bars to smelt were added to the 26 the four pieces
    // need, "×53"). It is not in the sum; what it makes counts against the combined shortage like the bag and the chests,
  // and the shortage stated is after it ("위 줄에서 만드는 N개를 뺀 값").
    const ns = all.filter((x) => !x.top), made = all.filter((x) => topMade.get(x.k) === x).reduce((a, x) => a + x.lack, 0);
    if (ns.length < 2) continue;
    const need = ns.reduce((a, x) => a + x.q, 0), said = ns.reduce((a, x) => a + x.lack, 0), have = ns[0].have, inCh = ns[0].chest.total;
    const short = need - have - inCh - said - made, bagShort = need - have;
    const sm = S?.smelt
      ? S.smelt(game.nodes[k].name)
      : { known: true, pending: 0, out: 0, outNow: 0, usableNow: 0, usablePending: 0, usableKnown: true, secs: null, doneEst: false, stalled: false, unknownCount: 0 };
    const outNow = sm.outNow ?? sm.out ?? 0;
    const inSt = sm.pending + outNow;
    const unk = sm.unknownCount || 0;
    const usableKnown = sm.known !== false && sm.usableKnown !== false;
    const usableNow = usableKnown ? (sm.usableNow ?? 0) : 0;
    const usablePending = usableKnown ? (sm.usablePending ?? 0) : 0;
    const usableSt = usableNow + usablePending;
    const chestPart = ns[0].chest.none
      ? ''
      : inSt > 0
        ? `, 상자 합 ${inCh}(남의 몫 포함)`
        : (inCh ? `, 상자 합 ${inCh}` : '');
    let smText = '';
    if (inSt > 0) {
      const parts = [];
      if (outNow > 0) parts.push(usableKnown ? `시설 출력 ${outNow} 중 너 ${usableNow}` : `시설 출력 ${outNow}`);
      if (sm.pending > 0) parts.push(usableKnown ? `제련 예정 ${sm.pending} 중 너 ${usablePending}` : `제련 예정 ${sm.pending}`);
      if (unk > 0 && parts.length > 0) parts[0] = `확인한 ${parts[0]}`;
      smText = `, ${parts.join(', ')}`;
    }
    const sum = `같은 재료가 여러 줄에 있음(줄마다 같은 가방·상자로 따로 셈): ${L_(k)} — 합치면 ×${need} 필요, 가방 ${have}${chestPart}${smText}`;
    if (ns[0].chest.none) {
      if (need > have) {
        if (!usableKnown && inSt > 0) L.push(unk > 0 ? `${sum}, 제련 시설 몫 모름, 상자 수 모름, 화로 ${unk}곳 칸 미확인 → 총부족 확정 못 함` : `${sum}, 제련 시설 몫 모름, 상자 수 모름`);
        else L.push(unk > 0 ? `${sum}, 상자 수 모름, 화로 ${unk}곳 칸 미확인 → 총부족 확정 못 함` : `${sum}, 상자 수 모름`);
      }
      continue;
    }   // no body.stock: no combined shortage
    const gap = need - have - inCh - made;
    if (sm.known === false) {
      if (short > 0) L.push(`${sum}, 제련 시설 몫 모름`);
      else if (!said && bagShort > 0 && ns.every((x) => x.state === 'met')) L.push(`${sum} → 합치면 가방만으로는 ${bagShort}개 모자람`);
      continue;
    }
    if (!usableKnown) {
      if (inSt > 0 && gap > 0) L.push(`${sum}, 제련 시설 몫 모름${unk > 0 ? `, 화로 ${unk}곳 칸 미확인` : ''} → 총부족 확정 못 함${made ? `(위 줄에서 만드는 ${made}개를 뺀 값)` : ''}`);
      else if (unk > 0 && gap > 0) L.push(`${sum}, 화로 ${unk}곳 칸 미확인 → 총부족 확정 못 함${made ? `(위 줄에서 만드는 ${made}개를 뺀 값)` : ''}`);
      else if (short > 0) L.push(`${sum}, 제련 시설 몫 모름`);
      else if (!said && bagShort > 0 && ns.every((x) => x.state === 'met')) L.push(`${sum} → 합치면 가방만으로는 ${bagShort}개 모자람`);
      continue;
    }
    if (unk > 0 && gap > 0) L.push(`${sum}, 화로 ${unk}곳 칸 미확인 → 총부족 확정 못 함${made ? `(위 줄에서 만드는 ${made}개를 뺀 값)` : ''}`);
    else if (inSt > 0 && gap > 0) L.push(`${sum} → 모자람 ${Math.max(0, gap - usableSt)}(가방에 들어온 양은 아님)${made ? `(위 줄에서 만드는 ${made}개를 뺀 값)` : ''}`);
    else if (short > 0) L.push(`${sum} → 합쳐서는 ${need - have - inCh - made}개 모자람${made ? `(위 줄에서 만드는 ${made}개를 뺀 값)` : ''}${said ? `(줄마다 적힌 모자람의 합은 ${said}개)` : ''}`);
    else if (!said && bagShort > 0 && ns.every((x) => x.state === 'met')) L.push(`${sum} → 합치면 가방만으로는 ${bagShort}개 모자람`);
  }
  if (over) L.push('(그 밖의 물건은 줄임 — 이번 입력에서 생략됨)');
  for (const s of R.orderNotes || []) L.push(s);
  for (const s of R.hostKnow || []) L.push(s);
  if (dn && dn.recent >= 2 && dn.tied) L.push(`가장 최근에 쓰러진 곳 (${dn.at}; ${dn.last}에 쓰러짐) 둘레 ${dn.radius}칸 안의 쓰러짐: 마지막 쓰러짐 앞 ${DOWN_RECENT_H}시간에 ${dn.recent}번, 기록된 쓰러짐 전체(${dn.first} ~ ${dn.last})로는 ${dn.n}번`);
  return L;
}
