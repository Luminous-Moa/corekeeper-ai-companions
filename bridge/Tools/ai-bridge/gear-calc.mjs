// gear-calc.mjs — the deep thought's lookup {"q":"gear"}: the outfits, out of what this character has, its main base's chests hold and
// it can make, that raise the values asked for, each set against what it wears now (strategy.mjs asks; gear-reckon.mjs reckons,
// gear-attacks.mjs knows what it is hit by).
// What the mod knows of the character comes in body.gear_facts.calc (Core/AIGearCalc.cs); nothing is asked of the mod here.
//
// The same answer with no deep thought: node gear-calc.mjs <scene.json> <known.json> '<query JSON>'   (KG_DATA or ../knowledge/data)
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import * as kg from '../knowledge/kg.mjs';
import { attacksMet } from './gear-attacks.mjs';
import { BARE, createReckoner, ticksOf, valuesOf, VALUES, WORSE_WHEN_HIGHER } from './gear-reckon.mjs';
import { createItemNames } from './item-names.mjs';
import { findGame } from './memstore.mjs';
import { viewForCall } from './select-retrieve.mjs';
import { readSideBundle } from './select.mjs';
import { inKnow, judge } from './stock.mjs';

const ASKED = ['melee', 'ranged', 'tough', 'mine', 'hp', 'speed'];   // the values a query may name
const FIGHT = ['melee', 'ranged', 'tough'];                          // the values of a fight, told of every outfit
const FOR_FIGHT = [...FIGHT, 'hp'];                                  // a question for one of these is for a fight: what an outfit loses of FIGHT counts too
const FIELDS = ['q', 'up', 'keep', 'set', 'with', 'not', 'used'];    // what a query may hold
const VALUE_KO = { melee: '근접 초당 피해', ranged: '원거리 초당 피해', tough: '버티기', mine: '캐기 한 번 피해', hp: '최대 체력', speed: '이동 속도' };
const PART_KO = { head: '머리', chest: '상의', legs: '하의', necklace: '목걸이', ring: '반지', offhand: '보조손', weapon: '근접 무기', bow: '원거리 무기' };
const FROM_KO = { now: '', mine: '', chest: '(상자)', unused: '([안 씀] 상자)', make: '(만들기)' };   // where a piece is, the nearest first (now: on what is compared with)
const SEARCHED = ['ring', 'chest', 'head', 'legs', 'necklace', 'offhand'];   // the order the search fills the parts in (ring: the pair)
const ARMOUR = ['head', 'chest', 'legs'], HANDS = ['weapon', 'bow'];
const WORTH = 1.02;                         // an outfit that scores less is no better: a gain this small may be rounding
const NEAR = 0.1, CLEAR = 0.1, ROWS = 4;    // an outfit shown scores at most NEAR below the best, and is better than each one shown by CLEAR in some value
const HITS = 6;                             // the kinds of hit told one by one, the hardest first
const TURN_MS = 20;       // how long the search holds the bridge before the others get their turn
const EPS = 1e-9;

const isObj = (x) => !!x && typeof x === 'object' && !Array.isArray(x);
const uniq = (list) => [...new Set(list)];
const listOf = (x) => (x == null || x === '' ? [] : [x].flat());
const one = (n) => String(+n.toFixed(1));
const signed = (n) => `${n > 0 ? '+' : ''}${one(n)}`;
const inPoints = (v) => v === 'speed';   // a value in %: apart by points, the others by their share

// A question that has no outfits for an answer: its message is the answer.
class NoAnswer extends Error {}

// ---------------------------------------------------------------- the question

// What cannot be reckoned goes into `said`, with why, and is left out; the rest is answered.
function readQuestion(q, { game, itemNames }) {
  const said = [], drop = (why) => { said.push(why); return false; };
  const idOf = (name) => { const r = itemNames.resolveOne(String(name)); return r.ok ? String(r.id).replace(/#v\d+$/, '') : ''; };
  const itemsOf = (names) => listOf(names).map((name) => [name, idOf(name)]).filter(([name, id]) => game.byName.has(id) || drop(`모르는 품목 '${name}'`)).map(([, id]) => id);
  const keepable = ([v, n]) => (ASKED.includes(v) && (n === 'now' || (v !== 'tough' && Number.isFinite(n)))) || drop(`keep의 ${v}: ${JSON.stringify(n)}(${v === 'tough' ? 'tough는 "now"만' : `${ASKED.join(', ')}에 "now"나 수만`})`);
  const unread = Object.keys(q).filter((field) => !FIELDS.includes(field));
  if (unread.length) drop(`읽지 않은 칸: ${unread.join(', ')}`);
  if (!listOf(q.up).length) drop('올릴 것(up)을 적지 않아 조합은 찾지 않음');
  return {
    up: uniq(listOf(q.up)).filter((v) => ASKED.includes(v) || drop(`up의 '${v}'(${ASKED.join(', ')}만)`)),
    keep: Object.fromEntries(Object.entries(isObj(q.keep) ? q.keep : {}).filter(keepable)),
    with: itemsOf(q.with), not: new Set(itemsOf(q.not)), used: itemsOf(q.used), said,
  };
}

// ---------------------------------------------------------------- what outfits are compared with

const piecesAt = (calc, reckon, place) => calc.mine.filter((x) => x[3] === place).map(([item, variation, state]) => reckon.piece(item, variation, state)).filter(Boolean);
const alwaysOf = (byCondition) => Object.entries(byCondition).map(([c, v]) => [Number(c), v]);

// What outfits are compared with: what the set named has now, else what it wears (no name, or a set to be made: `fresh`, its name).
// armed: the melee weapon the set there names
function comparedWith(calc, name) {
  const worn = calc.sets.find((s) => s.worn), set = name ? calc.sets.find((s) => s.name === name) : worn;
  if (set && !set.worn) return { set, fresh: '', place: `set:${set.name}`, label: `세팅 '${set.name}'에 지금 든 것`, armed: set.weapon };
  return { set, fresh: set ? '' : String(name || ''), place: 'worn', label: '지금 옷', armed: worn?.weapon };
}

// The outfit there with the ranged weapon the body takes and the melee weapon it fights with (the set's when the bag has it, else the bag's
// best): { ...what comparedWith gives, pieces, weapon, bow, is: as it is now, full: all of it reinforced, as outfits are compared }.
function nowOf(calc, from, reckon, me) {
  const pieces = piecesAt(calc, reckon, from.place).filter((p) => p.part), bow = calc.bow && reckon.piece(...calc.bow);
  const as = (state, weapon) => reckon.outfit({ worn: pieces.map(state), weapon: state(weapon), bow: state(bow), tool: state(me.tool) }, me);
  const weapons = piecesAt(calc, reckon, 'bag').filter((p) => p.part === 'weapon').sort(betterPiece);
  const best = () => weapons.map((weapon) => ({ weapon, melee: as(reckon.brokenNow, weapon).melee })).reduce((a, b) => (b.melee > a.melee ? b : a), { weapon: null, melee: -1 }).weapon;
  const weapon = weapons.find((p) => p.item === from.armed) || best();
  return { ...from, pieces, weapon, bow, is: as(reckon.brokenNow, weapon), full: as(reckon.full, weapon) };
}

// How many times better for the question an outfit is than `than`: the values asked for multiplied (damage a second times how long one
// stands is the damage dealt in a life). A question for a fight (`fights`) counts what is lost of the `fight` values not asked for too, not
// what they gain; in any other the loss only orders outfits that score the same.
// { reads: the values it is made of, of: (valueOf) -> the score, spares: (valueOf) -> what is left of those values, for equal scores }
function scoreFor(up, fight, than, fights) {
  const times = (v, x) => (inPoints(v) ? (100 + x) / (100 + than[v]) : x / (than[v] || 1));
  const others = fight.filter((v) => !up.includes(v) && than[v] > 0);
  const gain = (valueOf) => up.reduce((n, v) => n * times(v, valueOf(v)), 1), left = (valueOf) => others.reduce((n, v) => n * Math.min(1, times(v, valueOf(v))), 1);
  return fights ? { reads: [...up, ...others], of: (valueOf) => gain(valueOf) * left(valueOf), spares: () => 1 } : { reads: up, of: gain, spares: left };
}
// the higher score, of equal ones the one that spares more, first
const byScore = (a, b) => (Math.abs(b.score - a.score) > EPS ? b.score - a.score : b.spares - a.spares);

// What the game's own sums hold beyond what is reckoned of the character as it stands, by condition (null: nothing): how the game adds
// effects has changed, or a pet gives some.
function gapOf(calc, reckon) {
  const left = new Map(alwaysOf(calc.sum)), take = (conds) => { for (const [c, v] of conds) left.set(c, (left.get(c) || 0) - v); };
  const held = calc.held ? reckon.inHand(reckon.piece(...calc.held)) : [];
  const on = [...piecesAt(calc, reckon, 'worn'), ...piecesAt(calc, reckon, 'pack'), ...held].map(reckon.brokenNow);
  take([...alwaysOf(calc.last), ...alwaysOf(calc.timed), ...on.flatMap((p) => p.conds), ...reckon.setsOn(on).map((b) => [b.c, b.v])]);
  const gap = [...left].filter(([, v]) => v !== 0);
  return gap.length ? Object.fromEntries(gap) : null;
}

// ---------------------------------------------------------------- the pieces an outfit may be made of
// A copy: { piece, from (FROM_KO; mine: its bag, another preset), place (one it has: where the mod said), recipe (one to make) }.

// of one item: not broken, the higher level, reinforced — the order the body fills a set in (Core/AIGearSetBook.cs Before)
const betterPiece = (a, b) => (a.state === -1) - (b.state === -1) || b.variation - a.variation || b.state - a.state;
const FROM = Object.keys(FROM_KO);
const betterCopy = (a, b) => betterPiece(a.piece, b.piece) || FROM.indexOf(a.from) - FROM.indexOf(b.from);

// whether an item may be in an outfit: a ranged weapon only when the body shoots it
const usable = (calc, reckon, item) => { const part = reckon.partOf(item); return part && (part !== 'bow' || calc.shoots.includes(item) || calc.bow?.[0] === item); };

function ownCopies(calc, stock, place, reckon) {
  const copies = [];
  const add = (n, item, variation, state, more) => {
    if (usable(calc, reckon, item)) for (let i = 0; i < n; i++) copies.push({ piece: reckon.piece(item, variation, state), ...more });
  };
  for (const [item, variation, state, at] of calc.mine) add(1, item, variation, state, { from: at === place ? 'now' : 'mine', place: at });
  for (const chest of (stock?.chests || []).filter((c) => calc.base && c.base === calc.base && c.items)) {
    const from = chest.role?.kind === 'unused' ? 'unused' : 'chest', plain = { ...chest.items };
    for (const [key, item, variation, state] of calc.odd) if (key === chest.key && plain[item] > 0) { plain[item]--; add(1, item, variation, state, { from }); }
    for (const [item, n] of Object.entries(plain)) add(n, item, 0, 0, { from });
  }
  return copies.sort(betterCopy);
}

// The copies left for this question: without what is meant for elsewhere, and with what can be made where too few are left.
function copiesFor(ask, { set, place }, { calc, stock, game, view }, reckon) {
  const copies = ownCopies(calc, stock, place, reckon);
  const take = (item, may = () => true) => { const i = copies.findIndex((c) => c.piece.item === item && may(c)); if (i >= 0) copies.splice(i, 1); return i >= 0; };
  // weapons stay: a set names its weapon, two sets may hold the same one
  for (const s of calc.sets.filter((x) => x !== set)) {
    const its = s.worn ? 'worn' : `set:${s.name}`;
    for (const item of Object.values(s.want)) if (!take(item, (c) => c.place === its)) take(item);
  }
  for (const item of ask.used) if (!HANDS.includes(reckon.partOf(item))) take(item);
  for (const item of calc.others) take(item, (c) => !c.place);
  for (const key of view?.recipes || []) {
    const item = game.nodes[key]?.name, found = usable(calc, reckon, item) && kg.recipeOf(game, key, view);
    if (!found?.at?.length) continue;
    const recipe = { at: found.at, mats: found.mats.map(({ k, n }) => ({ name: game.nodes[k].name, n })) };
    for (let n = copies.filter((c) => c.piece.item === item).length; n < (reckon.partOf(item) === 'ring' ? 2 : 1); n++) copies.push({ piece: reckon.piece(item), from: 'make', recipe });
  }
  return copies.filter((c) => !ask.not.has(c.piece.item));
}

// The items to be in the outfit that can be: those no copy is left of are said and left out.
function wantedOf(ask, copies, reckon, { calc, stock, view, game }) {
  return ask.with.filter((item) => {
    if (copies.some((c) => c.piece.item === item)) return true;
    const known = view?.recipes?.has(game.byName.get(item)) || ownCopies(calc, stock, '', reckon).some((c) => c.piece.item === item);
    const why = !usable(calc, reckon, item) ? '한 벌에 넣을 수 있는 장비가 아님' : known ? 'not에 적었거나 다른 세팅·다른 멤버의 몫' : '가진 것도, 열린 제작법도 아님';
    ask.said.push(`with의 '${item}'(${why})`);
    return false;
  });
}

// what the copies to make need together: material -> how many
function needOf(copies) {
  const need = new Map();
  for (const { recipe } of copies) for (const { name, n } of recipe?.mats || []) need.set(name, (need.get(name) || 0) + n);
  return need;
}

const keyOf = (pieces) => pieces.map((p) => p.id).sort().join();
// each of `items` is in `among`, as many times as it is named
function holdsAll(among, items) {
  const rest = [...among];
  return items.every((item) => { const i = rest.indexOf(item); if (i >= 0) rest.splice(i, 1); return i >= 0; });
}
// The choices of each part: { ring: [choice of 0~2 copies], head: …, weapon: … }. A worn item stands once, by its best copy (the body
// fills a set by the item's name); a weapon once for each level.
function choicesOf(copies, wanted, reckon) {
  const groups = (part, by) => [...Map.groupBy(copies.filter((c) => c.piece.part === part), (c) => by(c.piece)).values()];
  const choices = {};
  for (const part of [...SEARCHED, ...HANDS]) {
    const hand = HANDS.includes(part), kinds = groups(part, (p) => (hand ? reckon.full(p).id : p.item));
    const list = kinds.map(([best]) => [best]);
    if (part === 'ring') kinds.forEach(([a, second], i) => { if (second) list.push([a, second]); for (const [b] of kinds.slice(i + 1)) list.push([a, b]); });
    if (!list.length || (!hand && !ARMOUR.includes(part))) list.push([]);
    const its = wanted.filter((item) => reckon.partOf(item) === part);
    choices[part] = list.filter((l) => holdsAll(l.map((c) => c.piece.item), its)).map((l) => ({ copies: l, key: keyOf(l.map((c) => reckon.full(c.piece))) }));
  }
  return choices;
}

// ---------------------------------------------------------------- the search

// Lets the bridge's other work run every TURN_MS; held(): the longest it was kept waiting.
function createClock() {
  let last = performance.now(), longest = 0;
  const since = () => performance.now() - last;
  return {
    due: () => since() >= TURN_MS,
    async rest() { longest = Math.max(longest, since()); await new Promise(setImmediate); last = performance.now(); },
    held: () => Math.max(longest, since()),
  };
}

// a is as good as b in each of b's values
const covers = (a, b) => { for (let i = 0; i < b.length; i++) if (a[i] < b[i] - EPS) return false; return true; };

// The outfits no other one matches or beats in all of `axes` (each { reads, of } as in VALUES), among those that keep the floors and are
// near, all reinforced: [{ m: [a value an axis], picks: [a choice for each of SEARCHED], weapon, bow: a choice }]. It fills one part after
// another and leaves a branch when even the best the parts still open could add, effect by effect and set by set, is not worth more than
// what was found. within: only outfits whose pieces to make can all be made of these materials (budgetOf).
async function search(choices, me, reckon, clock, { axes, floors = {}, near = () => true, within = [] }) {
  const reads = new Set([...axes, ...Object.keys(floors).map((v) => VALUES[v])].flatMap((v) => v.reads));
  const pieces = (c) => c.copies.map((x) => reckon.full(x.piece)), tool = reckon.inHand(reckon.full(me.tool));
  const all = uniq([...Object.values(choices).flat().flatMap(pieces), ...me.pack, ...tool]);
  const sets = uniq(all.map((p) => p.set).filter(Boolean))
    .map((set) => ({ set, bonuses: reckon.bonusesOf(set).map((b) => ({ ...b, name: reckon.effectName(b.c) })).filter((b) => reads.has(b.name)) })).filter((s) => s.bonuses.length);
  // the effects read that differ from outfit to outfit, each as a number that is better when higher
  const names = [...reads].filter((name) => all.some((p) => name in p.effects) || sets.some((s) => s.bonuses.some((b) => b.name === name)));
  const sign = names.map((name) => (name === WORSE_WHEN_HIGHER ? -1 : 1)), mines = names.map((name) => VALUES.mine.reads.includes(name));
  const setAt = new Map(sets.map((s, i) => [s.set, i]));
  const bonuses = sets.map((s) => s.bonuses.map((b) => ({ ...b, better: b.v * sign[names.indexOf(b.name)] > 0, mines: mines[names.indexOf(b.name)] })));

  // a choice as the search sees it: its effects added up, the counted sets its different items are of
  const seen = (c, list = pieces(c)) => ({
    choice: c, vec: Float64Array.from(names, (name, k) => sign[k] * list.reduce((n, p) => n + (p.effects[name] || 0), 0)),
    sets: [...new Map(list.map((p) => [p.item, setAt.get(p.set)])).values()].filter((i) => i !== undefined), cost: c ? costOf(c) : [],
  });
  const costOf = (c) => within.map(({ name }) => needOf(c.copies).get(name) || 0);
  const matches = (a, b) => covers(a.vec, b.vec) && holdsAll(a.sets, b.sets) && covers(b.cost, a.cost);
  // without the choices another one matches; of two alike the first stays
  async function sift(list, asGood) {
    const kept = [];
    for (const [i, a] of list.entries()) {
      if (!list.some((b, j) => j !== i && asGood(b, a) && (j < i || !asGood(a, b)))) kept.push(a);
      if (clock.due()) await clock.rest();
    }
    return kept;
  }
  const parts = [];
  for (const part of SEARCHED) parts.push(await sift(choices[part].map((c) => seen(c)), matches));
  // no piece: nothing of the kind to choose from
  const held = (part, none) => sift(choices[part].map((c) => ({ ...seen(c, reckon.inHand(pieces(c)[0])), piece: pieces(c)[0] || none })),
    (a, b) => a.piece.damage >= b.piece.damage && a.piece.cooldown <= b.piece.cooldown && matches(a, b));
  const weapons = await held('weapon', BARE), bows = await held('bow', null);

  // the best the parts from d on could still add: to each effect, to the count of each set
  const depth = parts.length, best = [], room = [];
  for (let d = depth; d >= 0; d--) {
    best[d] = names.map((_, k) => (d === depth ? 0 : best[d + 1][k] + parts[d].reduce((n, o) => Math.max(n, o.vec[k]), -Infinity)));
    room[d] = sets.map((_, s) => (d === depth ? 0 : room[d + 1][s] + parts[d].reduce((n, o) => Math.max(n, o.sets.filter((x) => x === s).length), 0)));
  }

  const always = [...me.always, ...me.pack.flatMap((p) => p.conds)];
  const base = reckon.sum([], always).effects, toolBase = reckon.sum([], [...always, ...tool.flatMap((p) => p.conds)]).effects;
  const packSets = seen(null, me.pack).sets, toolSets = seen(null, tool).sets;
  const count = sets.map((_, s) => packSets.filter((x) => x === s).length);
  const at = { effects: { ...base }, tooled: { ...toolBase }, aimed: { ...base }, weapon: null, bow: null, attacks: me.attacks };
  const found = [];

  // the outfit being put together: the choice of each part so far, and the effects of the parts before d (total[d]; the sets in count)
  const picks = [], spent = within.map(() => 0), total = Array.from({ length: depth + 1 }, () => new Float64Array(names.length));
  function pick(d, o) {
    picks[d] = o.choice;
    for (let k = 0; k < names.length; k++) total[d + 1][k] = total[d][k] + o.vec[k];
    for (const s of o.sets) count[s]++;
    spend(o, 1);
  }
  const unpick = (o) => { for (const s of o.sets) count[s]--; spend(o, -1); };
  function spend(o, by) { for (let i = 0; i < spent.length; i++) spent[i] += by * o.cost[i]; }
  const affords = (o) => { for (let i = 0; i < spent.length; i++) if (spent[i] + o.cost[i] > within[i].have) return false; return true; };

  // the axes' values with the parts before d as picked and the rest at their best; null: a floor is not kept, it is not near, or an
  // outfit found matches it
  function reach(d, { weapon, bow }) {
    for (let k = 0; k < names.length; k++) {
      const v = total[d][k] + best[d][k];
      at.effects[names[k]] = base[names[k]] + sign[k] * (v + weapon.vec[k]);
      at.aimed[names[k]] = base[names[k]] + sign[k] * (v + bow.vec[k]);
      if (mines[k]) at.tooled[names[k]] = toolBase[names[k]] + sign[k] * v;
    }
    for (let s = 0; s < sets.length; s++) {
      const n = count[s] + room[d][s], fight = n + (weapon.sets.includes(s) ? 1 : 0), aiming = n + (bow.sets.includes(s) ? 1 : 0), mining = n + (toolSets.includes(s) ? 1 : 0);
      for (const b of bonuses[s]) {
        if (d < depth && !b.better) continue;
        if (fight >= b.n) at.effects[b.name] += b.v;
        if (aiming >= b.n) at.aimed[b.name] += b.v;
        if (mining >= b.n && b.mines) at.tooled[b.name] += b.v;
      }
    }
    at.weapon = weapon.piece; at.bow = bow.piece;
    for (const v in floors) if (VALUES[v].of(at) < floors[v] - EPS) return null;
    const m = axes.map((v) => v.of(at));
    return near(m) && !found.some((f) => covers(f.m, m)) ? m : null;
  }
  // the choices of part d; in the first three parts the most promising first
  function ways(d, hands, m) {
    if (d >= 3) return parts[d];
    const hope = new Map();
    for (const o of parts[d]) {
      pick(d, o);
      hope.set(o, (reach(d + 1, hands) || []).reduce((n, v, i) => n + v / Math.max(1, Math.abs(m[i])), 0));
      unpick(o);
    }
    return [...parts[d]].sort((a, b) => hope.get(b) - hope.get(a));
  }
  function keepOutfit(m, hands) {
    for (let i = found.length - 1; i >= 0; i--) if (covers(m, found[i].m)) found.splice(i, 1);
    found.push({ m, picks: [...picks], weapon: hands.weapon.choice, bow: hands.bow.choice });
  }
  // the last parts are short work: no turn is given inside them
  function dive(d, hands) {
    const m = reach(d, hands);
    if (m && d === depth) keepOutfit(m, hands);
    else if (m) for (const o of parts[d]) if (affords(o)) { pick(d, o); dive(d + 1, hands); unpick(o); }
  }
  const DIVE_FROM = SEARCHED.indexOf('legs') + 1;
  async function walk(d, hands) {
    const m = reach(d, hands);
    if (!m) return;
    for (const o of ways(d, hands, m)) {
      if (clock.due()) await clock.rest();
      if (!affords(o)) continue;
      pick(d, o);
      if (d + 1 < DIVE_FROM) await walk(d + 1, hands); else dive(d + 1, hands);
      unpick(o);
    }
  }
  if (!parts.every((p) => p.length)) return found;
  // the most promising hands first: what they find rules the others out early
  const hands = weapons.flatMap((weapon) => bows.map((bow) => ({ weapon, bow }))).map((h) => ({ ...h, m: reach(0, h) })).filter((h) => h.m);
  const hope = ({ m }) => m.reduce((n, v, i) => n * Math.max(EPS, v / Math.max(EPS, hands[0].m[i])), 1);
  for (const h of hands.map((x) => ({ ...x, hope: hope(x) })).sort((x, y) => y.hope - x.hope)) {
    spend(h.weapon, 1);
    if (affords(h.bow)) { spend(h.bow, 1); await walk(0, h); spend(h.bow, -1); }
    spend(h.weapon, -1);
  }
  return found;
}

// ---------------------------------------------------------------- the rows shown

const gainOf = (v, x, than) => (inPoints(v) ? (x - than) / 100 : (x - than) / Math.max(EPS, than));

// The best score first, then each time the next best that is clearly better than every one shown in some value.
export function pickRows(found, axes) {
  const rows = [];
  for (const x of [...found].sort(byScore)) {
    if (rows.length < ROWS && rows.every((r) => axes.some((v) => gainOf(v, x.full[v], r.full[v]) >= CLEAR - EPS))) rows.push(x);
  }
  return rows;
}

const pieceIn = (c) => c.copies[0]?.piece || null;
const copiesOf = (row) => [...row.picks, row.weapon, row.bow].flatMap((c) => c.copies);

// The outfit found with each part put back to what it is compared with where it is better without the change (byScore), or as good with no
// value lower: what one change loses does not hide behind what another gains. -> { picks, weapon, bow, full, is (not reinforced), score,
// spares, key }
function putBack(found, choices, { me, reckon, now, score, floors }) {
  const as = (r, state) => reckon.outfit({ worn: r.picks.flatMap((c) => c.copies.map((x) => state(x.piece))), weapon: state(pieceIn(r.weapon)), bow: state(pieceIn(r.bow)), tool: state(me.tool) }, me);
  const look = (r) => { const full = as(r, reckon.full); return { ...r, full, score: score.of((v) => full[v]), spares: score.spares((v) => full[v]) }; };
  // how many slots of the part are as they are now (an empty one too)
  function asNow(part, c) {
    const slots = part === 'ring' ? 2 : 1, filled = now.pieces.filter((p) => p.part === part).length;
    return c.copies.filter((x) => x.from === 'now').length + Math.min(slots - c.copies.length, slots - filled);
  }
  // nearer to now in one part: more of its slots as now, the rest as in the row
  function nearer(r) {
    const list = SEARCHED.flatMap((part, i) => {
      const is = r.picks[i];
      return choices[part].filter((c) => asNow(part, c) > asNow(part, is) && c.copies.every((x) => x.from === 'now' || is.copies.includes(x)))
        .sort((a, b) => asNow(part, b) - asNow(part, a)).map((c) => ({ ...r, picks: r.picks.with(i, c) }));
    });
    for (const part of HANDS) {
      const c = now[part] && choices[part].find((x) => x.key === reckon.full(now[part]).id);
      if (c && c.key !== r[part].key) list.push({ ...r, [part]: c });
    }
    return list.map(look);
  }
  let row = look(found);
  const noWorse = (x) => { const than = byScore(row, x); return than > EPS || (than >= -EPS && ASKED.every((v) => x.full[v] >= row.full[v] - EPS)); };
  for (;;) {
    const [to] = nearer(row).filter((x) => noWorse(x) && Object.entries(floors).every(([v, n]) => x.full[v] >= n - EPS)).sort(byScore);
    if (!to) return { ...row, is: as(row, (p) => p), key: [...row.picks, row.weapon, row.bow].map((c) => c.key).join('|') };
    row = to;
  }
}

// ---------------------------------------------------------------- the words (items by their internal names: the caller translates)

const nameOf = (p) => {
  const marks = [p.variation > 0 && `레벨 ${p.variation}`, p.state === 1 && '강화됨'].filter(Boolean).join(', ');
  return `${p.item}${marks && `(${marks})`}${p.state === -1 ? '(부서짐)' : ''}`;
};
const withUnit = (v, n) => (v === 'speed' ? `${signed(n)}%` : one(Math.round(n)));
const changeOf = (x, than) => `${signed(Math.round(100 * (x / than - 1)))}%`;

const share = (x) => Math.round(x * 100);
const critsApart = (is) => Boolean(is.bow) && share(is.crit) !== share(is.aimedCrit);   // one for each weapon

// What is shown of an outfit, in its order: { head, n, tail, unit }. How tough it is has no number of its own: only the change of it is said.
// aims: with the ranged damage, 0 with no ranged weapon; apart: the critical hits beside each weapon's damage
function statsOf(is, aims, apart) {
  const stat = (head, n, more = {}) => ({ head, n: +n.toFixed(1), unit: '', tail: '', ...more });
  const each = (hit, ticks, crit) => `(한 대 ${hit}, ${(ticks / 20).toFixed(2)}초마다${apart ? `, 치명타 ${share(crit)}%` : ''})`;
  return [
    stat('근접 초당 ', Math.round(is.melee), { tail: each(is.swing, is.ticks, is.crit) }), ...(aims ? [stat('원거리 초당 ', Math.round(is.ranged), { tail: is.bow ? each(is.shot, is.shotTicks, is.aimedCrit) : '' })] : []),
    ...(apart ? [] : [stat('치명타 ', share(is.crit), { unit: '%' })]), stat('방어력 ', is.armor), stat('최대 체력 ', is.hp), stat('마법 보호막 ', is.barrier), stat('회피 ', is.dodge, { unit: '%' }),
    stat('캐기 한 번 ', is.mine), stat('이동 속도 ', is.speed, { unit: '%', sign: true }),
  ];
}
// than: what differs from it alone, each with its difference (`diffs`)
function statLine(is, than = null, diffs = true) {
  const both = [is, than].filter(Boolean), aims = both.some((x) => x.bow), apart = both.some(critsApart);
  const old = new Map(than ? statsOf(than, aims, apart).map((s) => [s.head, s]) : []), words = [];
  for (const s of statsOf(is, aims, apart)) {
    const was = old.get(s.head), diff = was ? one(s.n - was.n) : '0';
    if (was ? diff === '0' && was.tail === s.tail : !s.n) continue;
    words.push(`${s.head}${s.sign ? signed(s.n) : one(s.n)}${s.unit}${diffs && diff !== '0' ? `(${signed(s.n - was.n)})` : ''}${s.tail}`);
  }
  return words.join(' · ');
}

// the attacks said together, each foe by its name once
const attackNames = (attacks) => [...Map.groupBy(attacks, (a) => a.foeName)].map(([foe, l]) => `${foe} ${l.map((a) => `${a.word}${a.strong ? '(강한 변종)' : ''}`).join('·')}`).join(', ');
// what one hit of each attack takes, `from`→`to` (lists beside me.attacks), those alike together: [{ hit, at: [the attacks' places] }]
const hitsBy = (from, to) => [...Map.groupBy(from.keys(), (i) => `${from[i]}→${to[i]}`)].map(([hit, at]) => ({ hit, at }));
const hitText = (groups, attacks) => groups.map(({ hit, at }) => `${hit} ${attackNames(at.map((i) => attacks[i]))}`).join(' / ');
const hardest = (attacks, now) => hitsBy(attacks.map((a) => a.hit), now.full.taken).slice(0, HITS);
function hitsNow(attacks, now) {
  const told = hardest(attacks, now), rest = now.full.taken.slice(told.flatMap((g) => g.at).length);
  return `${hitText(told, attacks)}${rest.length ? ` / 그 밖 ${rest.length}가지는 ${Math.max(...rest)} 이하` : ''}`;
}
// of the hits told of now, those that change
function hitsChanged(attacks, now, is) {
  const at = hardest(attacks, now).flatMap((g) => g.at).filter((i) => is.taken[i] !== now.full.taken[i]);
  return hitText(hitsBy(at.map((i) => now.full.taken[i]), at.map((i) => is.taken[i])).map((g) => ({ ...g, at: g.at.map((i) => at[i]) })), attacks);
}

// What the values of an outfit do not say: { sets: the bonuses lit, words: the effects in none of them, speed: an attack speed that does nothing }.
function notesOf(is, { me, reckon, game }) {
  const { worn, weapon, bow } = is, shown = (x) => JSON.stringify([statsOf(x, true, true), x.taken]), looks = shown(is), quiet = new Map();
  const hands = { effects: reckon.inHand(weapon), tooled: [], aimed: reckon.inHand(bow) }, lit = { effects: is.on, tooled: is.miningOn, aimed: is.aimingOn };
  // whether an effect is in none of the values shown: none reads it, or they look the same without what this outfit gives of it (an
  // attack speed with a weapon has its own line)
  function onlyWords(c) {
    const name = reckon.effectName(c);
    if (!name) return true;
    if ((weapon.item && ['meleeSpd', 'atkSpd'].includes(name)) || (bow && ['rangeSpd', 'atkSpd'].includes(name))) return false;
    if (!quiet.has(name)) {
      const without = (sums) => ({ ...is[sums], [name]: is[sums][name] - (reckon.addConds({}, [...[...worn, ...hands[sums]].flatMap((p) => p.conds), ...lit[sums].map((b) => [b.c, b.v])])[name] || 0) });
      quiet.set(name, shown(valuesOf({ effects: without('effects'), tooled: without('tooled'), aimed: without('aimed'), weapon, bow, attacks: me.attacks })) === looks);
    }
    return quiet.get(name);
  }
  const speed = [[weapon.item && weapon, is.effects.meleeSpd + is.effects.atkSpd], [bow, is.aimed.rangeSpd + is.aimed.atkSpd]].flatMap(([w, faster]) => {
    const ticksAt = (x) => ticksOf({ atkSpd: 0 }, w.cooldown, x);
    if (!w || faster <= 0 || ticksAt(faster) !== ticksAt(0)) return [];
    let from = 0;
    while (ticksAt(from) === ticksAt(0)) from++;
    return [`공격 속도 ${signed(faster / 10)}%는 효과 없음(${w.item}: ${one(from / 10)}%부터 빨라짐)`];
  });
  return {
    sets: [...Map.groupBy(is.on, (b) => `${b.set} ${b.n}`).values()].map((l) => `${kg.setName(game, l[0].set)} ${l[0].n}개 → ${l.map((b) => `${kg.condText(game, `c:${b.c}`, b.v, 0, true)}${onlyWords(b.c) ? '(글로만)' : ''}`).join(', ')}`),
    words: [...worn, ...hands.effects, ...hands.aimed].flatMap((p) => p.conds.filter(([c]) => !game.nodes[`c:${c}`]?.hide && onlyWords(c)).map(([c, v]) => `${kg.condText(game, `c:${c}`, v)}[${p.item}]`)),
    speed,
  };
}
const listed = (head, list) => (list.length ? `${head}: ${list.join(' / ')}` : '');
// what is in `list` and not in `other`, as many times as it is
function beyond(list, other) {
  const rest = [...other];
  return list.filter((x) => { const i = rest.indexOf(x); if (i >= 0) rest.splice(i, 1); return i < 0; });
}
const noteLines = (notes) => [listed('세트', notes.sets), listed('글로만', notes.words), ...notes.speed];
// what a row's notes say otherwise than those of now
const noteChanges = (notes, was) => [
  listed('새로 켜지는 세트', beyond(notes.sets, was.sets)), listed('꺼지는 세트', beyond(was.sets, notes.sets)),
  listed('새로 생기는 글로만', beyond(notes.words, was.words)), listed('없어지는 글로만', beyond(was.words, notes.words)), ...beyond(notes.speed, was.speed),
];

// the parts that are not the very pieces of now (the same item from elsewhere is said)
function changesOf(row, now, reckon) {
  const words = [];
  for (const part of Object.keys(PART_KO)) {
    const hand = HANDS.includes(part), is = hand ? row[part] : row.picks[SEARCHED.indexOf(part)];
    const was = hand ? [now[part]].filter(Boolean) : now.pieces.filter((p) => p.part === part);
    if (is.key === keyOf(was.map(reckon.full)) && (hand || is.copies.every((c) => c.from === 'now'))) continue;
    // two alike: from the farther of the two
    const names = [...Map.groupBy(is.copies, (c) => c.piece.id).values()].map((l) => `${nameOf(l[0].piece)}${l.length > 1 ? `×${l.length}` : ''}${FROM_KO[l.at(-1).from]}`);
    words.push(`${PART_KO[part]} ${names.join('+') || '비움'}`);
  }
  return words.join(', ');
}

// the broken ones of a row, what it keeps on too: its values are reckoned with them repaired
function repairLine(row) {
  const broken = copiesOf(row).map((c) => c.piece).filter((p) => p.state === -1);
  return broken.length ? `고칠 것: ${broken.map((p) => nameOf({ ...p, state: 0 })).join(', ')}` : '';
}
const toMake = (row) => copiesOf(row).filter((c) => c.recipe);
// the materials of these copies to make: [{ name, need, lack }] (the chests not known: no lack)
function materialsOf(copies, { stock, bag }) {
  return [...needOf(copies)].map(([name, n]) => ({ name, need: n, lack: stock?.has ? judge(n, bag?.[name], inKnow(stock, name).total).lack : 0 }));
}
const isShort = (copies, ctx) => materialsOf(copies, ctx).some((x) => x.lack);
// What there is of each material that could run out with these copies, for search: [{ name, have }]
const budgetOf = (copies, ctx) => materialsOf(copies, ctx).filter((x) => x.lack).map(({ name, need, lack }) => ({ name, have: need - lack }));
function makingLine(row, ctx) {
  if (!toMake(row).length) return '';
  const at = ({ recipe }) => (recipe.at[0].kind === 'hand' ? '손' : ctx.game.nodes[recipe.at[0].k].name);
  const things = [...Map.groupBy(toMake(row), (c) => c.piece.item).values()].map((l) => `${l[0].piece.item}${l.length > 1 ? ` ${l.length}개` : ''}(${at(l[0])})`);
  const mats = materialsOf(toMake(row), ctx), short = mats.filter((x) => x.lack);
  const list = short.length ? `재료 모자람: ${short.map((x) => `${x.name} ${x.lack}`).join(', ')}` : `재료 있음: ${mats.map((x) => `${x.name} ${x.need}`).join(', ')}`;
  return `만들 것: ${things.join(', ')} · ${ctx.stock?.has ? list : '재료 수 모름'}`;
}

// ---------------------------------------------------------------- the answer

// ctx: { calc (body.gear_facts.calc), stock (stock.mjs readStock), bag {item: n}, game, view, itemNames }
// -> { text, hits (outfits shown), err (why there is none), ms, hold (the longest the bridge was held, ms), gap (gapOf) }.
// It never throws: a fault here is this query's alone.
export async function gearAnswer(q, ctx) {
  const clock = createClock(), t0 = performance.now(), log = { hits: 0, err: null, gap: null };
  let text;
  try {
    text = await answer(q, ctx, clock, log);
  } catch (e) {
    log.err = String(e?.message || e).slice(0, 200);
    text = `[장비 조합] ${e instanceof NoAnswer ? e.message : '셈하다가 오류가 나 답하지 못함'}`;
  }
  return { text, ...log, ms: Math.round(performance.now() - t0), hold: Math.round(clock.held()) };
}

async function answer(q, ctx, clock, log) {
  const { calc, game } = ctx;
  if (!calc) throw new NoAnswer('이번 점검에는 장비 값이 실려 오지 않음(다음 점검부터)');
  if (!game) throw new NoAnswer('게임 자료가 없어 셈하지 못함');
  const reckon = createReckoner(game);
  if (reckon.missing) throw new NoAnswer(`게임 자료에 ${reckon.missing} 효과가 없어 셈하지 못함`);
  log.gap = gapOf(calc, reckon);
  const found = await findOutfits(q, ctx, reckon, clock), { me, now, rows } = found;
  const words = { me, reckon, game }, notes = notesOf(now.full, words), tough = (x, than) => me.attacks.length > 0 && changeOf(x.tough, than.tough);
  log.hits = rows.length;
  const blocks = rows.map((r, i) => {
    const change = tough(r.full, now.full), bare = statLine(r.is, r.full, false);
    const lines = [
      [change && change !== '0%' && `버티기 ${change}`, statLine(r.full, now.full)].filter(Boolean).join(' · '),
      listed(`한 대에 받는 피해(${now.label}→이 옷)`, [hitsChanged(me.attacks, now, r.full)].filter(Boolean)),
      bare && `강화 전에는: ${me.attacks.length ? `버티기 지금 상태의 옷보다 ${tough(r.is, now.is)} · ` : ''}${bare}`,
      ...noteChanges(notesOf(r.full, words), notes), repairLine(r), makingLine(r, ctx),
    ];
    return [`${'가나다라'[i]}. ${changesOf(r, now, reckon)}`, ...lines.filter(Boolean).map((l) => `  ${l}`)];
  });
  return [...headLines(found, calc), ...nowLines(now, notes, me, tough), ...foundLines(found), ...blocks.flat()].join('\n');
}

// The question's outfits: { ask, fights (for a fight: scoreFor), me, now (nowOf), score (scoreFor), axes (the values compared), floors, kept
// (the values of `keep`), choices, rows: [as putBack gives them], bare: the armour parts nothing is left for, so that there is no row,
// noneOwned: every row lacks materials and nothing that can be had now is better, tops: with no row, the highest of each kept value alone
// when no outfit keeps them all, fits: with no row, whether what is compared with is itself such an outfit }.
export async function findOutfits(q, ctx, reckon, clock = createClock()) {
  const { calc, game, itemNames } = ctx, ask = readQuestion(q, ctx), from = comparedWith(calc, q.set);
  const met = attacksMet(ctx.view, game).map((a) => ({ ...a, foeName: itemNames.displayOf(a.foe) }));
  const me = {
    always: alwaysOf(calc.last).filter(([c]) => !reckon.fromAura(c)), pack: piecesAt(calc, reckon, 'pack'), tool: calc.tool ? reckon.piece(...calc.tool) : null,
    attacks: met.filter((a) => a.hit != null).sort((a, b) => b.hit - a.hit), unknown: met.filter((a) => a.hit == null),
  };
  const copies = copiesFor(ask, from, ctx, reckon);
  let wanted = wantedOf(ask, copies, reckon, ctx), choices = choicesOf(copies, wanted, reckon);
  const clash = Object.keys(choices).filter((part) => !choices[part].length);
  if (clash.length) {
    const its = (item) => clash.includes(reckon.partOf(item));
    ask.said.push(`with의 ${wanted.filter(its).map((item) => `'${item}'`).join(', ')}(한 벌에 함께 넣을 수 없음)`);
    wanted = wanted.filter((item) => !its(item)); choices = choicesOf(copies, wanted, reckon);
  }
  const now = nowOf(calc, from, reckon, me);

  // a value is out only when neither what it has now nor any choice gives it: a weapon given up counts as lost
  const has = (part) => choices[part].some((c) => c.copies.length), gives = (part) => Boolean(now[part]) || has(part);
  const why = { melee: !gives('weapon') && '근접 무기가 없음', ranged: !gives('bow') && '몸이 쏘는 원거리 무기가 없음', tough: !me.attacks.length && '싸웠거나 공격을 본 적 가운데 피해를 아는 것이 없음' };
  for (const v of FIGHT) if (why[v] && (ask.up.includes(v) || v in ask.keep)) ask.said.push(`${VALUE_KO[v]}(${why[v]})`);
  const can = (v) => !why[v], up = ask.up.filter(can), fight = FIGHT.filter(can), axes = uniq([...up, ...fight]);
  const floors = Object.fromEntries(Object.entries(ask.keep).filter(([v]) => can(v)).map(([v, n]) => [v, n === 'now' ? now.full[v] : n])), kept = Object.keys(floors);
  const fights = ask.up.some((v) => FOR_FIGHT.includes(v));
  if (fights && !can('tough')) Object.assign(floors, { armor: now.full.armor, hp: Math.max(floors.hp || 0, now.full.hp) });   // nothing to weigh them by: neither gets lower
  const score = scoreFor(up, fight, now.full, fights), whole = { reads: score.reads.flatMap((v) => VALUES[v].reads), of: (s) => score.of((v) => VALUES[v].of(s)) };

  // The rows of these choices: the best score, then all that is at most `below` under it by every value compared. A set holds a piece on each armour part
  // (Core/AIGearSetBook.cs): none is taken off, and a set to be made has them all.
  const emptied = (list) => ARMOUR.filter((part) => !list[part].some((c) => c.copies.length) && (now.fresh || now.pieces.some((p) => p.part === part)));
  async function rowsOf(list, { below = NEAR, within } = {}) {
    if (!up.length || emptied(list).length) return [];
    const [top] = await search(list, me, reckon, clock, { axes: [whole], floors, near: ([n]) => n >= WORTH, within });
    if (!top) return [];
    const least = Math.max(WORTH, top.m[0] * (1 - below) - EPS), near = (m) => score.of((v) => m[axes.indexOf(v)]) >= least;
    const rows = new Map();   // two found may be the same once put back
    for (const x of await search(list, me, reckon, clock, { axes: axes.map((v) => VALUES[v]), floors, near, within })) {
      if (clock.due()) await clock.rest();
      const row = putBack(x, list, { me, reckon, now, score, floors });
      rows.set(row.key, row);
    }
    return pickRows(rows.values(), axes);
  }
  const out = { ask: { ...ask, up }, fights, me, now, score, axes, floors, kept, choices, bare: emptied(choices), rows: await rowsOf(choices), noneOwned: false, tops: {}, fits: false };
  const short = (row) => isShort(copiesOf(row), ctx);
  if (out.rows.length && short(out.rows[0])) {   // the best cannot be had now: the best that can is a row too
    const ready = copies.filter((c) => !isShort([c], ctx)), [own] = await rowsOf(choicesOf(ready, wanted, reckon), { below: 0, within: budgetOf(ready, ctx) });
    const at = out.rows.findIndex((r) => !short(r));
    if (!own) out.noneOwned = true;
    else if (at >= 0) out.rows[at] = own;
    else out.rows = [...out.rows.slice(0, ROWS - 1), own];
  }
  if (up.length && !out.rows.length && !out.bare.length) {
    if (kept.length && !(await search(choices, me, reckon, clock, { axes: [VALUES[kept[0]]], floors })).length) {
      for (const v of kept) [{ m: [out.tops[v]] }] = await search(choices, me, reckon, clock, { axes: [VALUES[v]] });
    }
    const itemsIn = (pieces) => pieces.map((p) => p.item).sort().join();
    const stays = (part, pieces) => choices[part].some((c) => itemsIn(c.copies.map((x) => x.piece)) === itemsIn(pieces));
    out.fits = SEARCHED.every((part) => stays(part, now.pieces.filter((p) => p.part === part))) && HANDS.every((part) => stays(part, now[part] ? [now[part]] : []))
      && Object.entries(floors).every(([v, n]) => now.full[v] >= n - EPS);
  }
  return out;
}

function headLines({ ask, fights, me, now, floors, kept }, calc) {
  const least = kept.map((v) => `${VALUE_KO[v]} ${v === 'tough' ? '지금' : withUnit(v, floors[v])} 이상`);
  const others = calc.sets.filter((s) => s !== now.set && Object.keys(s.want).length).map((s) => s.name);
  return [
    `[장비 조합 · ${now.fresh ? `새 세팅 '${now.fresh}' · ` : now.set ? `${now.set.name} · ` : ''}올릴 것: ${ask.up.map((v) => VALUE_KO[v]).join(', ') || '없음'}${least.length ? ` · 지킬 것: ${least.join(', ')}` : ''}]`,
    listed('물음에서 빠진 것', ask.said),
    [`기술은 넣고 음식·잠깐 켜진 효과는 뺀 값. 조합은 모두 강화한 값이고, ${now.label}도 모두 강화했을 때와 견줌(괄호는 차이, 같은 값은 적지 않음). ${fights ? '얻는 것보다 잃는 것이 큰 조합은 뺌.' : '올릴 것을 앞세우고, 줄어드는 싸움 값은 빼지 않고 적음.'}`,
      '초당 피해는 적의 피해 감소를 빼기 전이고, 원거리는 모으지 않고 쏠 때. 방패의 막기는 넣지 않음(몸이 방패를 들지 않음).',
      me.attacks.length ? '버티기는 싸웠거나 공격을 본 적의 공격에 맞을 때 잃는 체력이 적을수록 높음(최대 체력·보호막·회피 포함). 보통 난이도 기준이고, 산성 바닥·화상처럼 방어력을 거치지 않는 피해는 없음.'
        : `피해를 아는 공격을 겪거나 본 기록이 없어 버티기는 셈하지 못함.${fights ? ' 대신 방어력이나 최대 체력이 지금보다 낮은 조합은 뺌.' : ''}`,
      `캐기 도구: ${me.tool ? nameOf(me.tool) : '없음(맨손)'}.`,
      others.length && `${others.join(', ')}의 장비는 뺌(무기는 같이 쓸 수 있음).`].filter(Boolean).join(' '),
    listed('피해를 모르는 공격(셈에서 뺌)', me.unknown.length ? [attackNames(me.unknown)] : []),
  ].filter(Boolean);
}
function nowLines(now, notes, me, tough) {
  const names = Object.keys(PART_KO).flatMap((part) => now.pieces.filter((p) => p.part === part)).map(nameOf), more = statLine(now.full, now.is);
  const lines = [
    statLine(now.is), more && `모두 강화하면: ${me.attacks.length ? `버티기 ${tough(now.full, now.is)} · ` : ''}${more}`,
    listed(`한 대에 받는 피해(방어 전→모두 강화한 ${now.label})`, me.attacks.length ? [hitsNow(me.attacks, now)] : []), ...noteLines(notes),
  ];
  return [
    `${now.label}: ${names.join(', ') || '없음'} · 근접 무기 ${now.weapon ? nameOf(now.weapon) : '없음(맨손)'} · 원거리 무기 ${now.bow ? nameOf(now.bow) : '없음'}`,
    ...lines.filter(Boolean).map((l) => `  ${l}`),
  ];
}
// what there is to say before the rows, or in their place
function foundLines({ ask, now, rows, bare, noneOwned, tops, fits }) {
  if (noneOwned) return ['아래는 모두 재료가 모자람. 지금 가진 것과 재료로 나은 조합은 없음.'];
  if (rows.length || !ask.up.length) return [];
  if (bare.length) return [`${now.fresh ? `새 세팅 '${now.fresh}'을(를) 짤 수 없음` : '조합을 짤 수 없음'}: ${bare.map((part) => PART_KO[part]).join('·')}에 넣을 것이 없음.`];
  const highest = Object.entries(tops).map(([v, n]) => `${VALUE_KO[v]} ${v === 'tough' ? changeOf(n, now.full.tough) : withUnit(v, n)}`);
  if (highest.length) return [`지킬 것을 모두 지키는 조합이 없음. 따로 가장 높일 수 있는 값: ${highest.join(', ')}`];
  return [fits ? `나은 조합 없음: ${now.label}이 가장 나음.` : `물음에 맞는 조합 가운데 ${now.label}보다 나은 것은 없음.`];
}

// ---------------------------------------------------------------- by hand

async function main([scenePath, knownPath, query]) {
  const { game } = findGame(), readJson = (f) => JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, ''));
  const { body } = readJson(scenePath), side = readSideBundle(body), itemNames = createItemNames(game);
  const view = viewForCall(game, kg.openView(game, readJson(knownPath)), body.report);
  const { text, ...log } = await gearAnswer(JSON.parse(query), { calc: side.gear.calc, stock: side.stock, bag: body.report.state.body.me.bag, game, view, itemNames });
  console.log(`${itemNames.translateText(text)}\n${JSON.stringify(log)}`);
}
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).catch((e) => { console.error(e.stack); process.exit(1); });
}
