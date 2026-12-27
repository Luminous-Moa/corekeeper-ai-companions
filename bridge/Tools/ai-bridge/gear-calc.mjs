// gear-calc.mjs — the deep thought's lookup {"q":"gear"}: the outfits, out of what this character has, its main base's chests hold and
// it can make, that raise the values asked for, each set against what it wears now (strategy.mjs asks; gear-reckon.mjs reckons).
// What the mod knows of the character comes in body.gear_facts.calc (Core/AIGearCalc.cs); nothing is asked of the mod here.
//
// The same answer with no deep thought: node gear-calc.mjs <scene.json> <known.json> '<query JSON>'   (KG_DATA or ../knowledge/data)
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import * as kg from '../knowledge/kg.mjs';
import { createReckoner, ticksOf, valuesOf, VALUES, WORSE_WHEN_HIGHER } from './gear-reckon.mjs';
import { createItemNames } from './item-names.mjs';
import { findGame } from './memstore.mjs';
import { viewForCall } from './select-retrieve.mjs';
import { readSideBundle } from './select.mjs';
import { inKnow, judge } from './stock.mjs';

const ASKED = ['melee', 'mine', 'tough', 'hp', 'speed'];   // the values a query may name
const MAIN = [...ASKED, 'dodge'];                           // the values outfits are compared by
const VALUE_KO = { melee: '근접 초당 피해', mine: '캐기 한 번 피해', tough: '버티는 대 수', hp: '최대 체력', speed: '이동 속도', dodge: '회피' };
const PART_KO = { head: '머리', chest: '상의', legs: '하의', necklace: '목걸이', ring: '반지', offhand: '보조손', weapon: '무기' };
const FROM_KO = { worn: '', mine: '', chest: '(상자)', unused: '([안 씀] 상자)', make: '(만들기)' };   // where a piece is, the nearest first
const SEARCHED = ['ring', 'chest', 'head', 'legs', 'necklace', 'offhand'];   // the order the search fills the parts in (ring: the pair)
const ARMOUR = new Set(['head', 'chest', 'legs']);
const NEAR = 0.05, CLEAR = 0.1, ROWS = 4;   // an outfit shown is at most NEAR below the best, and better than each one shown by CLEAR in some value
const TURN_MS = 20;       // how long the search holds the bridge before the others get their turn
const EPS = 1e-9;

const isObj = (x) => !!x && typeof x === 'object' && !Array.isArray(x);
const uniq = (list) => [...new Set(list)];
const listOf = (x) => (x == null || x === '' ? [] : [x].flat());
const one = (n) => String(+n.toFixed(1));
const signed = (n) => `${n > 0 ? '+' : ''}${one(n)}`;

// A question that has no outfits for an answer: its message is the answer.
class NoAnswer extends Error {}

// ---------------------------------------------------------------- the question

function readQuestion(q, { calc, game, itemNames }) {
  const idOf = (name) => { const r = itemNames.resolveOne(String(name)); return r.ok ? String(r.id).replace(/#v\d+$/, '') : ''; };
  const itemOf = (name) => {
    const id = idOf(name);
    if (!game.byName.has(id)) throw new NoAnswer(`모르는 품목 '${name}'`);
    return id;
  };
  const up = uniq(listOf(q.up)), keep = q.keep ?? {}, sets = calc.sets.map((s) => s.name);
  if (up.length < 1 || up.length > 3 || !up.every((v) => ASKED.includes(v))) throw new NoAnswer(`up에는 ${ASKED.join(', ')} 가운데 1~3개`);
  if (!isObj(keep) || !Object.values(keep).every((v) => v === 'now' || Number.isFinite(v))) throw new NoAnswer('keep의 값은 "now"나 수');
  if (!Object.keys(keep).every((v) => ASKED.includes(v))) throw new NoAnswer(`keep에는 ${ASKED.join(', ')}만`);
  if (q.set && !sets.includes(q.set)) throw new NoAnswer(`'${q.set}' 세팅 없음. 지금 세팅: ${sets.join(', ') || '없음'}`);
  const foe = q.foe ? idOf(q.foe) : '';
  if (q.foe && !Object.hasOwn(calc.foes, foe)) throw new NoAnswer(`foe '${q.foe}'을(를) 찾지 못함. 쓸 수 있는 적: ${Object.keys(calc.foes).join(', ') || '없음'}`);
  return { up, keep, set: q.set || '', foe, with: listOf(q.with).map(itemOf), not: new Set(listOf(q.not).map(itemOf)), used: listOf(q.used).map(itemOf) };
}

// The foe asked for (none: the hardest hitter fought lately) and up to two more fought lately, the hardest hitters first.
function foesOf(calc, asked) {
  const foe = (name) => ({ name, hit: calc.foes[name][0], boss: Boolean(calc.foes[name][1]) });
  const recent = calc.recent.filter((name) => Object.hasOwn(calc.foes, name)).map(foe).sort((a, b) => b.hit - a.hit);
  const first = asked ? foe(asked) : recent[0];
  return first ? [first, ...recent.filter((f) => f.name !== first.name).slice(0, 2)] : [];
}

// ---------------------------------------------------------------- what it wears now

const piecesAt = (calc, reckon, place) => calc.mine.filter((x) => x[3] === place).map(([item, variation, state]) => reckon.piece(item, variation, state)).filter(Boolean);
const alwaysOf = (byCondition) => Object.entries(byCondition).map(([c, v]) => [Number(c), v]);

// The outfit it wears and the melee weapon it fights with: that of the set it wears when the bag has it, else the bag's best one.
function wornNow(calc, reckon, me) {
  const pieces = piecesAt(calc, reckon, 'worn').filter((p) => p.part);
  const look = (weapon) => ({ pieces, weapon, ...reckon.outfit(pieces.map(reckon.brokenNow), reckon.brokenNow(weapon), me) });
  const weapons = piecesAt(calc, reckon, 'bag').filter((p) => p.part === 'weapon').sort(betterPiece);
  const chosen = weapons.find((p) => p.item === calc.sets.find((s) => s.worn)?.weapon);
  return chosen ? look(chosen) : weapons.map(look).reduce((best, x) => (best && best.melee >= x.melee ? best : x), null) || look(null);
}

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

function ownCopies(calc, stock, reckon) {
  const copies = [];
  const add = (n, item, variation, state, more) => {
    if (reckon.partOf(item)) for (let i = 0; i < n; i++) copies.push({ piece: reckon.piece(item, variation, state), ...more });
  };
  for (const [item, variation, state, place] of calc.mine) add(1, item, variation, state, { from: place === 'worn' ? 'worn' : 'mine', place });
  for (const chest of (stock?.chests || []).filter((c) => calc.base && c.base === calc.base && c.items)) {
    const from = chest.role?.kind === 'unused' ? 'unused' : 'chest', plain = { ...chest.items };
    for (const [key, item, variation, state] of calc.odd) if (key === chest.key && plain[item] > 0) { plain[item]--; add(1, item, variation, state, { from }); }
    for (const [item, n] of Object.entries(plain)) add(n, item, 0, 0, { from });
  }
  return copies.sort(betterCopy);
}

// The copies left for this question: without what is meant for elsewhere, and with what can be made where too few are left.
function copiesFor(ask, { calc, stock, game, view }, reckon) {
  const copies = ownCopies(calc, stock, reckon);
  const take = (item, may = () => true) => { const i = copies.findIndex((c) => c.piece.item === item && may(c)); if (i >= 0) copies.splice(i, 1); return i >= 0; };
  // weapons stay: a set names its weapon, two sets may hold the same one
  for (const s of calc.sets.filter((x) => x.name !== ask.set)) {
    const place = s.worn ? 'worn' : `set:${s.name}`;
    for (const item of Object.values(s.want)) if (!take(item, (c) => c.place === place)) take(item);
  }
  for (const item of ask.used) if (reckon.partOf(item) !== 'weapon') take(item);
  for (const item of calc.others) take(item, (c) => !c.place);
  for (const key of view?.recipes || []) {
    const item = game.nodes[key]?.name, part = reckon.partOf(item), recipe = part && kg.recipeOf(game, key, view);
    if (!recipe?.at.length) continue;
    for (let n = copies.filter((c) => c.piece.item === item).length; n < (part === 'ring' ? 2 : 1); n++) copies.push({ piece: reckon.piece(item), from: 'make', recipe });
  }
  return copies.filter((c) => !ask.not.has(c.piece.item));
}

function checkWith(ask, copies, reckon, { calc, stock, view, game }) {
  for (const item of ask.with) {
    if (copies.some((c) => c.piece.item === item)) continue;
    const known = view?.recipes?.has(game.byName.get(item)) || ownCopies(calc, stock, reckon).some((c) => c.piece.item === item);
    throw new NoAnswer(known ? `'${item}'은(는) not에 적었거나 다른 세팅·다른 멤버의 몫이라 넣을 수 없음` : `'${item}'은(는) 가진 것도, 열린 제작법도 아님`);
  }
}

const keyOf = (pieces) => pieces.map((p) => p.id).sort().join();
const choice = (copies) => ({ copies, key: keyOf(copies.map((c) => c.piece)) });
// each of `items` is in `among`, as many times as it is named
function holdsAll(among, items) {
  const rest = [...among];
  return items.every((item) => { const i = rest.indexOf(item); if (i >= 0) rest.splice(i, 1); return i >= 0; });
}
// The choices of each part: { ring: [choice of 0~2 copies], head: …, weapon: … }. A worn item stands once, by its best copy (the body
// fills a set by the item's name); a weapon once for each level and state.
function choicesOf(copies, ask, reckon) {
  const groups = (part, by) => [...Map.groupBy(copies.filter((c) => c.piece.part === part), (c) => by(c.piece)).values()];
  const choices = {};
  for (const part of [...SEARCHED, 'weapon']) {
    const kinds = groups(part, part === 'weapon' ? (p) => p.id : (p) => p.item);
    const list = kinds.map(([best]) => [best]);
    if (part === 'ring') kinds.forEach(([a, second], i) => { if (second) list.push([a, second]); for (const [b] of kinds.slice(i + 1)) list.push([a, b]); });
    if (!list.length || (part !== 'weapon' && !ARMOUR.has(part))) list.push([]);
    const wanted = ask.with.filter((item) => reckon.partOf(item) === part);
    choices[part] = list.filter((l) => holdsAll(l.map((c) => c.piece.item), wanted)).map(choice);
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

// The outfits no other one matches or beats in all of `axes`, among those that keep the floors and are near: [{ m: [a value an axis],
// picks: [a choice for each of SEARCHED], weapon: a choice }]. It fills one part after another and leaves a branch when even the best
// the parts still open could add, effect by effect and set by set, is not worth more than what was found.
async function search(choices, me, reckon, clock, { axes, floors = {}, near = () => true }) {
  const values = uniq([...axes, ...Object.keys(floors)]), reads = new Set(values.flatMap((v) => VALUES[v].reads));
  const pieces = (c) => c.copies.map((x) => x.piece), tool = reckon.inHand(me.tool);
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
    sets: [...new Map(list.map((p) => [p.item, setAt.get(p.set)])).values()].filter((i) => i !== undefined),
  });
  const matches = (a, b) => covers(a.vec, b.vec) && holdsAll(a.sets, b.sets);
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
  const weapons = await sift(choices.weapon.map((c) => ({ ...seen(c, reckon.inHand(pieces(c)[0])), piece: pieces(c)[0] || null })),
    (a, b) => !b.piece || (a.piece.damage >= b.piece.damage && a.piece.cooldown <= b.piece.cooldown && matches(a, b)));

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
  const at = { effects: { ...base }, tooled: { ...toolBase }, weapon: null, foe: me.foes[0] };
  const found = [];

  // the outfit being put together: the choice of each part so far, and the effects of the parts before d (total[d]; the sets in count)
  const picks = [], total = Array.from({ length: depth + 1 }, () => new Float64Array(names.length));
  function pick(d, o) {
    picks[d] = o.choice;
    for (let k = 0; k < names.length; k++) total[d + 1][k] = total[d][k] + o.vec[k];
    for (const s of o.sets) count[s]++;
  }
  const unpick = (o) => { for (const s of o.sets) count[s]--; };

  // the axes' values with the parts before d as picked and the rest at their best; null: a floor is not kept, it is not near, or an
  // outfit found matches it
  function reach(d, weapon) {
    for (let k = 0; k < names.length; k++) {
      const v = total[d][k] + best[d][k];
      at.effects[names[k]] = base[names[k]] + sign[k] * (v + weapon.vec[k]);
      if (mines[k]) at.tooled[names[k]] = toolBase[names[k]] + sign[k] * v;
    }
    for (let s = 0; s < sets.length; s++) {
      const n = count[s] + room[d][s], fight = n + (weapon.sets.includes(s) ? 1 : 0), mining = n + (toolSets.includes(s) ? 1 : 0);
      for (const b of bonuses[s]) {
        if (d < depth && !b.better) continue;
        if (fight >= b.n) at.effects[b.name] += b.v;
        if (mining >= b.n && b.mines) at.tooled[b.name] += b.v;
      }
    }
    at.weapon = weapon.piece;
    for (const v in floors) if (VALUES[v].of(at) < floors[v] - EPS) return null;
    const m = axes.map((v) => VALUES[v].of(at));
    return near(m) && !found.some((f) => covers(f.m, m)) ? m : null;
  }
  // the choices of part d; in the first three parts the most promising first
  function ways(d, weapon, m) {
    if (d >= 3) return parts[d];
    const hope = new Map();
    for (const o of parts[d]) {
      pick(d, o);
      hope.set(o, (reach(d + 1, weapon) || []).reduce((n, v, i) => n + v / Math.max(1, Math.abs(m[i])), 0));
      unpick(o);
    }
    return [...parts[d]].sort((a, b) => hope.get(b) - hope.get(a));
  }
  function keepOutfit(m, weapon) {
    for (let i = found.length - 1; i >= 0; i--) if (covers(m, found[i].m)) found.splice(i, 1);
    found.push({ m, picks: [...picks], weapon: weapon.choice });
  }
  // the last parts are short work: no turn is given inside them
  function dive(d, weapon) {
    const m = reach(d, weapon);
    if (m && d === depth) keepOutfit(m, weapon);
    else if (m) for (const o of parts[d]) { pick(d, o); dive(d + 1, weapon); unpick(o); }
  }
  const DIVE_FROM = SEARCHED.indexOf('legs') + 1;
  async function walk(d, weapon) {
    const m = reach(d, weapon);
    if (!m) return;
    for (const o of ways(d, weapon, m)) {
      if (clock.due()) await clock.rest();
      pick(d, o);
      if (d + 1 < DIVE_FROM) await walk(d + 1, weapon); else dive(d + 1, weapon);
      unpick(o);
    }
  }
  if (parts.every((p) => p.length)) for (const weapon of weapons) await walk(0, weapon);
  return found;
}

// ---------------------------------------------------------------- the rows shown

const inPoints = (v) => v === 'speed' || v === 'dodge';   // values in %: apart by points, the others by their share
const floorOf = (v, top) => (inPoints(v) ? top - 100 * NEAR : top * (1 - NEAR));
const gainOf = (v, x, than) => (inPoints(v) ? (x - than) / 100 : (x - than) / Math.max(EPS, than));
// not more than NEAR below one of the front's outfits in any value asked for (`up`: the first axes)
function nearTo(front, up) {
  const lows = front.map((f) => up.map((v, i) => floorOf(v, f.m[i])));
  return (m) => lows.some((low) => covers(m, low));
}

// The best by `up`, then each time the outfit most unlike those shown that is clearly better than each of them in some value, one row
// in this and another in that; first of all one that is so by the values asked for alone.
export function pickRows(found, axes, up, now) {
  const span = axes.map((_, i) => { let lo = Infinity, hi = -Infinity; for (const { m } of found) { lo = Math.min(lo, m[i]); hi = Math.max(hi, m[i]); } return hi - lo || 1; });
  const loss = (x) => Math.max(...axes.map((v, i) => (now[v] - x.m[i]) / span[i]));
  const byAxes = (a, b, from, to) => { for (let i = from; i < to; i++) if (Math.abs(b.m[i] - a.m[i]) > EPS) return b.m[i] - a.m[i]; return 0; };
  const order = (a, b) => {
    const asked = byAxes(a, b, 0, up.length), lost = asked ? 0 : loss(a) - loss(b);
    return asked || (Math.abs(lost) > EPS ? lost : byAxes(a, b, up.length, axes.length));
  };
  const rows = found.length ? [found.reduce((a, b) => (order(a, b) <= 0 ? a : b))] : [];
  // how unlike the shown row nearest to it, among the values i from..to it is clearly better in (0: not clearly better than each)
  const unlike = (x, from, to) => Math.min(...rows.map((r) => {
    let most = 0;
    for (let i = from; i < to; i++) if (gainOf(axes[i], x.m[i], r.m[i]) >= CLEAR - EPS) most = Math.max(most, (x.m[i] - r.m[i]) / span[i]);
    return most;
  }));
  const next = (from, to) => {
    let best = null, most = EPS;
    for (const x of found) {
      const u = unlike(x, from, to);
      if (u > most + EPS || (best && Math.abs(u - most) <= EPS && order(x, best) < 0)) { best = x; most = u; }
    }
    return best;
  };
  while (rows.length && rows.length < ROWS) {
    const row = next(0, up.length) || next(0, axes.length);
    if (!row) break;
    rows.push(row);
  }
  return rows;
}

const wornOf = (row) => row.picks.flatMap((c) => c.copies.map((x) => x.piece));
const weaponOf = (row) => row.weapon.copies[0]?.piece || null;

// The row with each part put back to what is worn now where no value gets lower by it and the part's choices have it.
function putBack(row, choices, { me, reckon, axes, now }) {
  const look = (r) => reckon.outfit(wornOf(r), weaponOf(r), me);
  // how many slots of the part are as they are worn now (an empty one too)
  function asWorn(part, c) {
    const slots = part === 'ring' ? 2 : 1, worn = now.pieces.filter((p) => p.part === part).length;
    return c.copies.filter((x) => x.from === 'worn').length + Math.min(slots - c.copies.length, slots - worn);
  }
  // nearer to now in one part: more of its slots as worn, the rest as in the row
  function nearer(r) {
    const list = SEARCHED.flatMap((part, i) => {
      const is = r.picks[i];
      return choices[part].filter((c) => asWorn(part, c) > asWorn(part, is) && c.copies.every((x) => x.from === 'worn' || is.copies.includes(x)))
        .sort((a, b) => asWorn(part, b) - asWorn(part, a)).map((c) => ({ ...r, picks: r.picks.with(i, c) }));
    });
    const weapon = now.weapon && now.weapon.id !== r.weapon.key && choices.weapon.find((c) => c.key === now.weapon.id);
    return weapon ? [...list, { ...r, weapon }] : list;
  }
  let is = look(row);
  for (;;) {
    const to = nearer(row).map((r) => ({ r, is: look(r) })).find((x) => axes.every((v) => x.is[v] >= is[v] - EPS));
    if (!to) return { ...row, is };
    row = to.r; is = to.is;
  }
}

// ---------------------------------------------------------------- the words (items by their internal names: the caller translates)

const nameOf = (p) => {
  const marks = [p.variation > 0 && `레벨 ${p.variation}`, p.state === 1 && '강화됨'].filter(Boolean).join(', ');
  return `${p.item}${marks && `(${marks})`}${p.state === -1 ? '(부서짐)' : ''}`;
};
const withUnit = (v, n) => (v === 'speed' ? `${signed(n)}%` : one(v === 'melee' ? Math.round(n) : n));

// What is shown of an outfit, in its order: { head, n, tail, unit }; hits: the foes' hits, said together.
function statsOf(is, foes) {
  const stat = (head, n, more = {}) => ({ head, n: +n.toFixed(1), unit: '', tail: '', ...more });
  const swing = `: 한 대 ${is.swing}, ${(is.ticks / 20).toFixed(2)}초마다${is.crit ? `, 치명타 ${Math.round(is.crit * 100)}%` : ''}`;
  return [
    ...(is.ticks ? [stat('근접 초당 ', Math.round(is.melee), { tail: swing })] : []),
    ...(foes.length ? [stat('버티는 대 수 ', is.tough)] : []),
    stat('최대 체력 ', is.hp), stat('마법 보호막 ', is.barrier), stat('방어력 ', is.armor), stat('회피 ', is.dodge, { unit: '%' }),
    ...foes.map((f, i) => stat(`${f.word} `, is.taken[i], { hit: true })),
    stat('캐기 한 번 ', is.mine), stat('이동 속도 ', is.speed, { unit: '%', sign: true }),
  ];
}
// now: what differs from it alone, each with its difference
function statLine(is, foes, now = null) {
  const was = now && statsOf(now, foes), words = [];
  let hits = null;
  for (const s of statsOf(is, foes)) {
    const old = was?.find((x) => x.head === s.head), diff = old ? s.n - old.n : 0;
    if (old && one(diff) === '0' && old.tail === s.tail) continue;
    const text = `${s.head}${s.sign ? signed(s.n) : one(s.n)}${s.unit}${old && one(diff) !== '0' ? `(${signed(diff)})` : ''}${s.tail}`;
    if (!s.hit) words.push(text);
    else if (hits) hits.push(text);
    else words.push(hits = [text]);
  }
  return words.map((w) => (Array.isArray(w) ? `한 대 맞으면 ${w.join(', ')}` : w)).join(' · ');
}

// The lines under an outfit's values: its lit sets, the effects the values do not show, an attack speed that does nothing, the shield.
// pieces, weapon: as reckoned (a broken one worn now gives nothing).
function notesOf(is, pieces, weapon, { me, reckon, game }) {
  const inHand = reckon.inHand(weapon), shown = (x) => JSON.stringify(statsOf(x, me.foes)), looks = shown(is), quiet = new Map();
  const given = (list, on, name) => reckon.addConds({}, [...list.flatMap((p) => p.conds), ...on.map((b) => [b.c, b.v])])[name] || 0;
  // whether an effect is in none of the values shown: none reads it, or they look the same without what this outfit gives of it (an
  // attack speed with a weapon has its own line below)
  function onlyWords(c) {
    const name = reckon.effectName(c);
    if (!name) return true;
    if (weapon && (name === 'meleeSpd' || name === 'atkSpd')) return false;
    if (!quiet.has(name)) {
      const effects = { ...is.effects, [name]: is.effects[name] - given([...pieces, ...inHand], is.on, name) };
      const tooled = { ...is.tooled, [name]: is.tooled[name] - given(pieces, is.miningOn, name) };
      quiet.set(name, shown(valuesOf({ effects, tooled, weapon, foes: me.foes })) === looks);
    }
    return quiet.get(name);
  }
  const lines = [];
  const stages = [...Map.groupBy(is.on, (b) => `${b.set} ${b.n}`).values()];
  if (stages.length) lines.push(`세트: ${stages.map((l) => `${kg.setName(game, l[0].set)} ${l[0].n}개 → ${l.map((b) => `${kg.condText(game, `c:${b.c}`, b.v, 0, true)}${onlyWords(b.c) ? '(글로만)' : ''}`).join(', ')}`).join(' / ')}`);
  const words = [...pieces, ...inHand].flatMap((p) => p.conds.filter(([c]) => !game.nodes[`c:${c}`]?.hide && onlyWords(c)).map(([c, v]) => `${kg.condText(game, `c:${c}`, v)}[${nameOf(p)}]`));
  if (words.length) lines.push(`글로만: ${words.join(', ')}`);
  const speed = is.effects.meleeSpd + is.effects.atkSpd;
  const ticksAt = (atkSpd) => ticksOf({ meleeSpd: 0, atkSpd }, weapon.cooldown);
  if (weapon && speed && ticksAt(speed) === ticksAt(0)) {
    let from = 0;
    while (ticksAt(from) === ticksAt(0)) from++;
    lines.push(`공격 속도 ${signed(speed / 10)}%는 효과 없음(${nameOf(weapon)}: ${one(from / 10)}%부터 빨라짐)`);
  }
  if (pieces.some((p) => p.part === 'offhand' && p.node.facts?.item?.offHandMechanic?.name === 'Shield')) lines.push('방패의 막기는 넣지 않음(몸이 방패를 들지 않음)');
  return lines;
}

// the parts that are not the very pieces worn now (the same item from elsewhere is said: the worn one is another set's)
function changesOf(row, now) {
  const words = [];
  for (const part of Object.keys(PART_KO)) {
    const is = part === 'weapon' ? row.weapon : row.picks[SEARCHED.indexOf(part)];
    const was = part === 'weapon' ? [now.weapon].filter(Boolean) : now.pieces.filter((p) => p.part === part);
    if (is.key === keyOf(was) && (part === 'weapon' || is.copies.every((c) => c.from === 'worn'))) continue;
    // two alike: from the farther of the two
    const names = [...Map.groupBy(is.copies, (c) => c.piece.id).values()].map((l) => `${nameOf(l[0].piece)}${l.length > 1 ? `×${l.length}` : ''}${FROM_KO[l.at(-1).from]}`);
    words.push(`${PART_KO[part]} ${names.join('+') || '비움'}`);
  }
  return words.join(', ') || '지금 옷 그대로';
}
// better and worse than the first row, in the main values
function againstFirst(is, first, axes) {
  const better = [], worse = [];
  for (const v of axes) {
    const n = Math.round(100 * (inPoints(v) ? (is[v] - first[v]) / 100 : gainOf(v, is[v], first[v])));
    if (n) (n > 0 ? better : worse).push(`${VALUE_KO[v]} ${signed(n)}%${inPoints(v) ? 'p' : ''}`);
  }
  return `가보다 나은 것: ${better.join(', ') || '없음'} · 못한 것: ${worse.join(', ') || '없음'}`;
}

const copiesOf = (row) => [...row.picks, row.weapon].flatMap((c) => c.copies);
// the broken ones of a row, what it keeps on too: its values are reckoned with them repaired
function repairLine(row) {
  const broken = copiesOf(row).map((c) => c.piece).filter((p) => p.state === -1);
  return broken.length ? `고칠 것: ${broken.map((p) => nameOf({ ...p, state: 0 })).join(', ')}` : '';
}
const toMake = (row) => copiesOf(row).filter((c) => c.recipe);
// the materials of what a row has to make: [{ name, need, lack }] (the chests not known: no lack)
function materialsOf(row, { game, stock, bag }) {
  const need = new Map();
  for (const { recipe } of toMake(row)) for (const { k, n } of recipe.mats) { const { name } = game.nodes[k]; need.set(name, (need.get(name) || 0) + n); }
  return [...need].map(([name, n]) => ({ name, need: n, lack: stock?.has ? judge(n, bag?.[name], inKnow(stock, name).total).lack : 0 }));
}
function makingLine(row, ctx) {
  const at = ({ recipe }) => (recipe.at[0].kind === 'hand' ? '손' : ctx.game.nodes[recipe.at[0].k].name);
  const things = [...Map.groupBy(toMake(row), (c) => c.piece.item).values()].map((l) => `${l[0].piece.item}${l.length > 1 ? ` ${l.length}개` : ''}(${at(l[0])})`);
  const mats = materialsOf(row, ctx), short = mats.filter((x) => x.lack);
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
  const { ask, me, now, axes, floors, rows, tops } = await findOutfits(q, ctx, reckon, clock);
  const words = { me, reckon, game }, lines = [...headLines(ask, floors, me, calc), ...nowLines(now, words)];
  log.hits = rows.length;
  if (!rows.length) lines.push(`지킬 것을 모두 지키는 조합이 없음. 따로 가장 높일 수 있는 값: ${Object.entries(tops).map(([v, n]) => `${VALUE_KO[v]} ${withUnit(v, n)}`).join(', ')}`);
  rows.forEach((r, i) => {
    const notes = [
      statLine(r.is, me.foes, now), ...(i ? [againstFirst(r.is, rows[0].is, axes)] : []),
      ...notesOf(r.is, wornOf(r), weaponOf(r), words), repairLine(r), ...(toMake(r).length ? [makingLine(r, ctx)] : []),
    ];
    lines.push(`${'가나다라'[i]}. ${changesOf(r, now)}`, ...notes.filter(Boolean).map((l) => `  ${l}`));
  });
  return lines.join('\n');
}

// The question's outfits: { ask, me, now, axes (the values compared, those asked for first), floors, choices, rows: [{ m: the axes'
// values found, picks, weapon, is: what it gives (outfit) once put back }], tops: the highest of each kept value alone, when no outfit
// keeps them all }.
export async function findOutfits(q, ctx, reckon, clock = createClock()) {
  const { calc, itemNames } = ctx, ask = readQuestion(q, ctx), { up, keep } = ask, asked = [...up, ...Object.keys(keep)];
  const me = {
    always: alwaysOf(calc.last).filter(([c]) => !reckon.fromAura(c)), pack: piecesAt(calc, reckon, 'pack'), tool: calc.tool ? reckon.piece(...calc.tool) : null,
    foes: foesOf(calc, ask.foe).map((f) => ({ ...f, word: itemNames.displayOf(f.name) })),
  };
  if (!me.foes.length && asked.includes('tough')) throw new NoAnswer('최근 싸운 적이 없어 tough를 셈하지 못함. foe에 본 적을 적으면 셈함');
  const copies = copiesFor(ask, ctx, reckon);
  checkWith(ask, copies, reckon, ctx);
  const choices = choicesOf(copies, ask, reckon), full = Object.keys(choices).filter((part) => !choices[part].length);
  if (full.length) throw new NoAnswer(`with에 적은 것을 한 벌에 함께 넣을 수 없음: ${full.map((part) => PART_KO[part]).join(', ')}`);
  const armed = (from) => from.weapon.some((c) => c.copies.length);
  if (!armed(choices) && asked.includes('melee')) throw new NoAnswer('근접 무기가 없어 melee를 셈하지 못함');

  const now = wornNow(calc, reckon, me);
  const axesOf = (from) => uniq([...up, ...MAIN.filter((v) => (v !== 'tough' || me.foes.length) && (v !== 'melee' || armed(from)))]);
  const floors = Object.fromEntries(Object.entries(keep).map(([v, n]) => [v, n === 'now' ? now[v] : n]));
  // the rows of these choices: the front by `up`, then all that is near it by every main value
  async function rowsOf(from) {
    if (!armed(from) && asked.includes('melee')) return [];
    const axes = axesOf(from), front = await search(from, me, reckon, clock, { axes: up, floors });
    if (!front.length) return [];
    const found = await search(from, me, reckon, clock, { axes, floors, near: nearTo(front, up) });
    return pickRows(found, axes, up, now).map((r) => putBack(r, from, { me, reckon, axes, now }));
  }
  let rows = await rowsOf(choices);
  const tops = {};
  if (!rows.length) for (const v of Object.keys(keep)) [{ m: [tops[v]] }] = await search(choices, me, reckon, clock, { axes: [v] });
  if (rows.length && rows.every((r) => materialsOf(r, ctx).some((x) => x.lack))) {   // none can be put together now: the best that can
    const [own] = await rowsOf(choicesOf(copies.filter((c) => c.from !== 'make'), ask, reckon));
    if (own) rows = [...rows.slice(0, ROWS - 1), own];
  }
  return { ask, me, now, axes: axesOf(choices), floors, choices, rows, tops };
}

function headLines(ask, floors, me, calc) {
  const kept = Object.entries(floors).map(([v, n]) => `${VALUE_KO[v]} ${withUnit(v, n)} 이상`), [foe] = me.foes;
  const others = calc.sets.filter((s) => s.name !== ask.set && Object.keys(s.want).length).map((s) => s.name);
  return [
    `[장비 조합 · ${ask.set ? `${ask.set} · ` : ''}올릴 것: ${ask.up.map((v) => VALUE_KO[v]).join(', ')}${kept.length ? ` · 지킬 것: ${kept.join(', ')}` : ''}]`,
    ['기술은 넣고 음식·잠깐 켜진 효과는 뺀 값. 근접 피해는 적의 피해 감소를 빼기 전 값. 괄호는 지금 옷과의 차이이고, 같은 값은 적지 않음.',
      foe && `버티는 대 수는 ${foe.word}(한 대 ${foe.hit})에게 맞을 때(보통 난이도 기준).`,
      `캐기 도구: ${me.tool ? nameOf(me.tool) : '없음(맨손)'}.`,
      others.length && `${others.join(', ')}의 장비는 뺐음(무기는 같이 쓸 수 있음).`].filter(Boolean).join(' '),
  ];
}
function nowLines(now, words) {
  const names = Object.keys(PART_KO).flatMap((part) => now.pieces.filter((p) => p.part === part)).map(nameOf);
  return [
    `지금 옷: ${names.join(', ') || '없음'} · 무기 ${now.weapon ? nameOf(now.weapon) : '없음'}`,
    ...[statLine(now, words.me.foes), ...notesOf(now, now.pieces.map(words.reckon.brokenNow), words.reckon.brokenNow(now.weapon), words)].map((l) => `  ${l}`),
  ];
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
