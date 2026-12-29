// kg.mjs — query the game knowledge graph (library + developer command line).
// Design: work/2026-11/2026-11-04-게임-지식그래프/2-설계.md (session 코어키퍼-AI-캐릭터).
//
// Without --as: the whole graph (developer view). With --as <member>: only what is open to that character:
//   - objects it has seen or held (known.json; wall/ore tiles resolve through tile_is)
//   - hand recipes, and the recipes of every station it has seen, with their materials (as on the game's crafting
//     screen); those results and materials are open too
//   - drops it has experienced (known.json drops); loot tables, spawn biomes stay developer-only
//   - a relation shows only when both ends are open (recipes: when the recipe is visible)
//
// Rules (rules.json, r:<id> nodes) are open to every character; how/uses of an object add the rules about it.
// Equipment (2026-11-09 장비지식-보강): what the item tooltip shows of an open item is open — effects in tooltip
// units and texts, item level, slot, its set (pieces' names and bonuses), upgrade values, bag slots, pet type.
// find (search) lists by name, slot word ('반지', '근접 무기', '가방'), effect word ('반지 치명') or '세트', with
// each item's effects on its line, so a few queries compare a whole slot.
//
// Usage:
//   node kg.mjs uses|how|station|find <name|id|text> [--as <member> [--world <id>] | --known <known.json>] [--json]
//   node kg.mjs rule [words|rule id]
//   node kg.mjs prefill --as <member> [--world <id>] [--out <file>]   memory.json -> known.json (same rule as the mod)
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import * as FL from './facts-lines.mjs';
import { hasFought, hasPattern, runtimeRangeMatches, shooterExperiencedProj } from './pattern-keys.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const AIPLAYERS = path.join(os.homedir(), 'AppData/LocalLow/Pugstorm/Core Keeper/AIPlayers');
const BROKEN_KEY_OFFSET = 1 << 24;   // AIVitals.BrokenKeyOffset
const readJson = (f) => JSON.parse(fs.readFileSync(f, 'utf8').replace(/^﻿/, ''));

// ---------------------------------------------------------------- load

export function loadGraph(dataRoot = path.join(HERE, 'data'), { extraNames = true } = {}) {
  const build = fs.readFileSync(path.join(dataRoot, 'current.txt'), 'utf8').trim();
  const g = readJson(path.join(dataRoot, build, 'graph.json'));
  indexGraph(g);
  if (extraNames) {
    const buildExtra = path.join(dataRoot, build, 'names-extra.json');
    const rootExtra = path.join(dataRoot, 'names-extra.json');
    const chosen = fs.existsSync(buildExtra) ? buildExtra : (fs.existsSync(rootExtra) ? rootExtra : undefined);
    applyNames(g, chosen);
  }
  return g;
}

// Names the dump left empty (2026-11-12 기억정비). Two sources, both the game's own data; a name the graph already
// has is never replaced:
//   - names-extra.json (names-extra.mjs): the game's localization term keyed by the same ObjectID name
//     (Names/SlimeBoss = 혐오스러운 덩어리 글러치, MapMarkers/TheCore = 코어).
//   - a cooked dish's rare/epic version (cookedFoodVersions on the plain dish): the plain dish's name with its tier,
//     "푸딩(희귀)", and the forms people say ("희귀 푸딩") as extra lookup names. The game gives these no name of their
//     own, so the tier in brackets marks it as the plain dish's name, not a separate game name.
export function applyNames(g, file = path.join(HERE, 'names-extra.json')) {
  let added = 0;
  if (fs.existsSync(file)) {
    try {
      const doc = readJson(file);
      if (doc && typeof doc === 'object') {
        const build = g.game?.steamBuildId;
        if (doc.build != null && build != null && String(doc.build) !== String(build)) {
          console.warn("names-extra: build mismatch (" + doc.build + " vs " + build + ")");
        }
        const entries = Array.isArray(doc.names) ? doc.names : [];
        if (doc.names !== undefined && !Array.isArray(doc.names)) {
          console.warn(`names-extra: invalid names field in ${file}`);
        }
        for (const x of entries) {
          if (!x || typeof x !== 'object') continue;
          const n = g.nodes[x.k];
          if (!n || n.ko || n.name !== x.name) continue;
          n.ko = x.ko; if (!n.en && x.en) n.en = x.en; n.koFrom = x.term; added++;
        }
      }
    } catch (err) {
      console.warn(`names-extra: failed to read ${file} (${err?.message || err})`);
    }
  }
  const TIER = { rare: '희귀', epic: '에픽' };
  for (const [, n] of Object.entries(g.nodes)) {
    const v = n.facts?.item?.cookedFoodVersions;
    if (!v || !n.ko) continue;
    for (const [t, ko] of Object.entries(TIER)) {
      const m = v[t] && g.nodes[`o:${v[t].id}`];
      if (!m || m.ko || m === n) continue;
      m.ko = `${n.ko}(${ko})`; m.koForms = [`${ko} ${n.ko}`]; m.koFrom = `cookedFoodVersions.${t} of ${n.name}`; added++;
    }
  }
  return added;
}

export function indexGraph(g) {
  g.out = {}; g.in = {};
  for (const e of g.edges) {
    ((g.out[e[1]] ||= {})[e[0]] ||= []).push(e);
    ((g.in[e[2]] ||= {})[e[0]] ||= []).push(e);
  }
  return g;
}
const outE = (g, k, t) => g.out[k]?.[t] || [];
const inE = (g, k, t) => g.in[k]?.[t] || [];

// ---------------------------------------------------------------- known / open

export function knownPath(member, world) {
  if (!world) {
    const ws = fs.existsSync(AIPLAYERS) ? fs.readdirSync(AIPLAYERS).filter((w) => fs.existsSync(path.join(AIPLAYERS, w, member))) : [];
    if (ws.length !== 1) throw new Error(`--world needed (${member} found in ${ws.length} worlds: ${ws.join(', ')})`);
    world = ws[0];
  }
  return { world, file: path.join(AIPLAYERS, world, member, 'known.json'), memory: path.join(AIPLAYERS, world, member, 'memory.json') };
}

// Same rule as AIKnowledge.Prefill in the mod.
export function prefillFromMemory(mem) {
  const now = Math.floor(Date.now() / 1000);
  const seen = new Map(), held = new Map(), drops = [];
  const S = (id, t = now) => { if (id > 0 && !seen.has(id)) seen.set(id, t); };
  const H = (id, t = now) => { if (id > 0 && !held.has(id)) held.set(id, t); };
  (mem.oreId || []).forEach((id, i) => S(id, mem.oreSeen?.[i] ?? now));
  (mem.stationId || []).forEach((id, i) => S(id, mem.stationSeen?.[i] ?? now));
  (mem.toolId || []).forEach((id) => H(id));
  (mem.noDmgId || []).forEach((id) => S(id));
  const c = mem.combatLearned || [];
  for (let i = 0; i + 4 < c.length; i += 5) { const id = c[i + 1]; if (c[i] === 1) H(id >= BROKEN_KEY_OFFSET ? id - BROKEN_KEY_OFFSET : id); else S(id); }
  const d = mem.drops || [];
  for (let i = 0; i + 4 < d.length; i += 5) { S(d[i]); if (d[i + 1] > 0) { H(d[i + 1]); drops.push([d[i], d[i + 1]]); } }
  return {
    version: 1, seenId: [...seen.keys()], seenAt: [...seen.values()], heldId: [...held.keys()], heldAt: [...held.values()],
    tiles: [], tilesAt: [], dropSrc: drops.map((x) => x[0]), dropItem: drops.map((x) => x[1]),
    foughtId: [], foughtAt: [], patterns: [], patternsAt: [], variants: [], variantsAt: [],
    prefilled: 'memory.json', updated: now,
  };
}

const CORE_BOSS_STATUES = new Set(['o:4101', 'o:4102', 'o:4103']);

// Returns true for early core boss statues that only open recipes after activation.
const isBossStatue = (g, k) => {
  const base = g.nodes[k]?.facts?.base;
  if (base) return !!(base.bossStatue || base.crafting?.type?.name === 'BossStatue');
  return CORE_BOSS_STATUES.has(k);
};

// The part of the graph open to one character.
export function openView(g, known) {
  const open = new Set(['o:6000']), stations = new Set(), recipes = new Set();   // the player itself (hand recipes) is always open
  const seen = new Set((known.seenId || []).map((id) => `o:${id}`));
  const fought = new Set((known.foughtId || []).map((id) => `o:${id}`));
  const patterns = new Map();
  for (const s of known.patterns || []) {
    const str = String(s || '');
    const sep = str.indexOf(':');
    if (sep <= 0) continue;
    const id = Number(str.slice(0, sep)), pat = str.slice(sep + 1);
    if (!(id > 0) || !pat) continue;
    const k = `o:${id}`;
    if (!patterns.has(k)) patterns.set(k, new Set());
    patterns.get(k).add(pat);
  }
  const variants = new Map();
  for (const s of known.variants || []) {
    const parts = String(s || '').split(':');
    if (parts.length < 2) continue;
    const id = Number(parts[0]), vr = Number(parts[1]), melee = parts.length >= 3 ? Number(parts[2]) : 0;
    if (!(id > 0) || !Number.isInteger(vr) || vr < 0) continue;
    const k = `o:${id}`;
    if (!variants.has(k)) variants.set(k, new Map());
    const vm = variants.get(k);
    const val = Number.isFinite(melee) && melee > 0 ? melee : 0;
    vm.set(vr, Math.max(vm.get(vr) || 0, val));
  }
  for (const id of [...(known.seenId || []), ...(known.heldId || [])]) open.add(`o:${id}`);
  for (const t of known.tiles || []) for (const e of outE(g, `t:${t}`, 'tile_is')) open.add(e[2]);
  for (const k of open) if (inE(g, k, 'crafted_at').length && !isBossStatue(g, k)) stations.add(k);
  for (const e of inE(g, 'o:6000', 'hand_craft')) recipes.add(e[1]);
  for (const s of stations) for (const e of inE(g, s, 'crafted_at')) recipes.add(e[1]);
  for (const r of recipes) { open.add(r); for (const e of inE(g, r, 'ingredient')) open.add(e[1]); }
  for (const k of [...open]) for (const e of outE(g, k, 'uses_item')) open.add(e[2]);   // what an open facility works with (rules.json links)
  const drops = [];
  for (let i = 0; i < (known.dropSrc || []).length; i++) drops.push([`o:${known.dropSrc[i]}`, `o:${known.dropItem[i]}`]);
  return { open, stations, recipes, drops, seen, fought, patterns, variants };
}

// Whether the facts on a node are open. Developer: all. Creatures open at seen for staged
// experience-based rendering; projectiles open only when a shooter has experienced firing them.
export function factsOpen(g, k, view) {
  if (!view) return true;
  const n = g.nodes[k];
  if (!n) return false;
  if (n.type === 'Creature') return !!view.seen?.has?.(k);
  if (n.shotBy?.length) return view.open.has(k) && n.shotBy.some((s) => s !== k && shooterExperiencedProj(g, s, k, view));
  return view.open.has(k);
}

export function potionFlag(g, k, view) {
  if (!view?.open?.has(k) || !factsOpen(g, k, view)) return null;
  const node = g.nodes[k], item = node.facts?.item;
  if (node.type !== 'Eatable' || !item || typeof item !== 'object' || Array.isArray(item)) return null;
  // Game dump 26332184 omits the flag on non-potions.
  return item.isPotion === undefined ? false : typeof item.isPotion === 'boolean' ? item.isPotion : null;
}

// The fact lines of a node in Korean (facts-lines.mjs): attacks, special attacks, behaviour, tile, farming, item use,
// base object. Inside an open node a character still does not read drop tables, chests or spawning.
export function factLines(g, k, view) {
  return factsOpen(g, k, view) ? FL.factLines(g, k, view, { condText: (c, v, d) => condText(g, c, v, d) }) : [];
}

function visible(view, e) {
  if (!view) return true;
  const [t, a, b] = e;
  switch (t) {
    case 'ingredient': return view.recipes.has(b);
    case 'crafted_at': return view.stations.has(b);
    case 'hand_craft': return true;
    case 'tile_is': return view.open.has(b);
    case 'gives': return view.open.has(a);
    case 'mineable_by': return view.open.has(a) && view.open.has(b);
    case 'uses_item': return view.open.has(a);   // an open facility's working material (rules.json links): opens with it
    case 'rule_about': return true;   // rules are general game knowledge: open to every character (user decision 2026-11-05)
    // equipment: what the item tooltip shows of an open item (slot, its set with the pieces' names and the bonuses)
    case 'in_slot': case 'set_piece': return view.open.has(a);
    case 'hatches_into': return view.open.has(a) && view.open.has(b);
    default: return false;   // uses_loot, loot_item, spawns_in: developer view only
  }
}

// ---------------------------------------------------------------- recipes for the bridge's prompt selection
// (ai-bridge/select-retrieve.mjs, 2026-11-10 프롬프트선별-구현). One object's recipe as this view shows it:
//   exists: the game data has a way to make it at all (false: mined, picked up or dropped only)
//   at: where — hand, a button workbench ('craft'), an automatic processing station ('process': Furnace etc.,
//       crafting type ProcessResources) or another kind ('other': cattle, cooking pot, statues …); one is enough
//   mats: the materials, all needed, with the amount for one craft; closed: relations this view may not follow
export function recipeOf(g, k, view) {
  const at = [], mats = []; let closed = 0;
  const hand = outE(g, k, 'hand_craft'), made = outE(g, k, 'crafted_at');
  for (const e of hand) at.push({ k: 'o:6000', kind: 'hand', out: e[3]?.n || 1 });
  for (const e of made) {
    if (!visible(view, e) || (view && !view.recipes.has(k))) { closed++; continue; }
    const t = g.nodes[e[2]]?.facts?.base?.crafting?.type?.name;
    at.push({ k: e[2], kind: t === 'ProcessResources' ? 'process' : !t || t === 'Simple' ? 'craft' : 'other', out: e[3]?.n || 1 });
  }
  for (const e of inE(g, k, 'ingredient')) { if (!visible(view, e)) { closed++; continue; } mats.push({ k: e[1], n: e[3]?.n || 1 }); }
  return { exists: hand.length + made.length > 0, at, mats, closed, secs: g.nodes[k]?.craftTime ?? null };
}

// A view plus objects one report shows the character has right now (held: bag, hand, worn; seen: the stations and
// chests it lists). Same opening rule as openView: an added station opens its recipes and their materials.
// named: objects the report only names (the mod's own wording of a cost or a result, the host's words): the object
// itself opens — its name, description, uses — but a station among them is not a seen station (its recipe list stays
// closed until it is seen). Either way an opened facility opens what it works with (uses_item).
export function widenView(g, view, keys, named = []) {
  const v = {
    open: new Set(view.open),
    stations: new Set(view.stations),
    recipes: new Set(view.recipes),
    drops: view.drops || [],
    seen: view.seen ? new Set(view.seen) : new Set(),
    fought: view.fought ? new Set(view.fought) : new Set(),
    patterns: new Map([...(view.patterns || [])].map(([k, s]) => [k, new Set(s)])),
    variants: new Map([...(view.variants || [])].map(([k, m]) => [k, new Map(m)])),
  };
  const link = (k) => { for (const e of outE(g, k, 'uses_item')) v.open.add(e[2]); };
  for (const k of keys) {
    if (!g.nodes[k]) continue;
    v.open.add(k); link(k);
    if (!inE(g, k, 'crafted_at').length || v.stations.has(k)) continue;
    v.stations.add(k);
    for (const e of inE(g, k, 'crafted_at')) { v.recipes.add(e[1]); v.open.add(e[1]); link(e[1]); for (const m of inE(g, e[1], 'ingredient')) v.open.add(m[1]); }
  }
  for (const k of named) if (g.nodes[k]) { v.open.add(k); link(k); }
  return v;
}

// A placed thing one works at or puts things into (crafting or inventory facts on a placeable), whether or not
// recipes are made at it. The repair station, the upgrade station, chests and extractors have no recipe list.
export function isFacility(g, k) {
  const n = g.nodes[k];
  return !!n && (n.role || []).includes('placeable') && !!(n.facts?.base?.crafting || n.facts?.base?.inventory);
}
// Every name an object answers to: ObjectID name, the game's Korean and English names, and the aliases of rules.json
// (words people use that are not the game's name: "수리대", "고철").
export const namesOf = (n) => [n.name, n.ko, n.en, ...(n.koForms || []), ...(n.alias || [])].filter(Boolean);
// Spacing people drop or add ("구리검" for 구리 검): names compared without any space, as a fallback after the usual
// comparison (2026-11-12 기억정비; a general rule, not a word list).
export const squash = (s) => String(s || '').toLowerCase().replace(/\s+/g, '');
// a name has the squashed query as a run of whole words ('구리 검' for '구리검'; not '피 해골' for '피해', '고대 상자' for '대상')
export const wordsRun = (x, sq) => {
  const ws = String(x || '').toLowerCase().split(/\s+/).filter(Boolean);
  for (let i = 0; i < ws.length; i++) { let acc = ''; for (let j = i; j < ws.length && acc.length < sq.length; j++) { acc += ws[j]; if (acc === sq) return true; } }
  return false;
};

// ---------------------------------------------------------------- queries

export function nameOf(g, k) {
  const n = g.nodes[k];
  if (!n) return k;
  return n.ko ? `${n.ko}(${n.name})` : n.name || k;
}

export function resolve(g, q, view) {
  if (/^[olbct]:/.test(q) && g.nodes[q]) return q;
  if (/^\d+$/.test(q) && g.nodes[`o:${q}`]) return `o:${q}`;
  const ql = q.toLowerCase();
  const all = Object.entries(g.nodes).filter(([k]) => k.startsWith('o:') && (!view || view.open.has(k)));
  // (the game's own names first: an alias never takes a name away from the object that really has it)
  const exact = all.find(([, n]) => [n.name, n.ko, n.en].some((x) => x && x.toLowerCase() === ql)) || all.find(([, n]) => (n.alias || []).some((x) => x.toLowerCase() === ql));
  if (exact) return exact[0];
  const part = all.filter(([, n]) => namesOf(n).some((x) => x.toLowerCase().includes(ql)));
  if (part.length) return part.length === 1 ? part[0][0] : null;
  // spacing ("구리검" for 구리 검): the same two steps with spaces ignored, only when nothing matched as written
  const sq = squash(q);
  if (sq.length < 2) return null;
  const exact2 = all.filter(([, n]) => namesOf(n).some((x) => squash(x) === sq));
  if (exact2.length) return exact2.length === 1 ? exact2[0][0] : null;
  const part2 = all.filter(([, n]) => namesOf(n).some((x) => wordsRun(x, sq)));
  return part2.length === 1 ? part2[0][0] : null;
}

export function find(g, text, view) {
  const t = text.toLowerCase();
  const objs = Object.entries(g.nodes).filter(([k]) => k.startsWith('o:') && (!view || view.open.has(k)));
  const hit = objs.filter(([, n]) => namesOf(n).some((x) => x.toLowerCase().includes(t)));
  if (hit.length) return hit.map(([k]) => k);
  const sq = squash(text);   // spacing differs ("구리검"): only when nothing matched as written
  return sq.length < 2 ? [] : objs.filter(([, n]) => namesOf(n).some((x) => wordsRun(x, sq))).map(([k]) => k);
}

const where = (g, r, view) => {
  const at = outE(g, r, 'crafted_at').filter((e) => visible(view, e)).map((e) => nameOf(g, e[2]));
  if (outE(g, r, 'hand_craft').length) at.unshift('손');
  return at;
};
const mats = (g, r, view) => inE(g, r, 'ingredient').filter((e) => visible(view, e)).map((e) => `${nameOf(g, e[1])} ×${e[3].n}`);

// The game's damage range around a base damage (EntityUtility.GetDamageMinMax: ±10%, at least 1).
const dmgRange = (d) => { const y = Math.max(1, Math.trunc(0.1 * Math.abs(d))); return [Math.max(1, d - y), d + y]; };

// One line of combat numbers. Weapons: what the item tooltip shows, so open to a character that sees the item
// (e.g. on a seen station's recipe list). Creatures: open once the character has seen the creature (user decision
// 2026-11-10: what was seen at least once is open to the upper LLM); one never seen stays developer view only.
// The health a character reads (view.players: people in the world now, view.hpSeen: k -> {max, t} it saw itself). The game's
// rule (ScaleHealthByPlayerCountSystem, build 26332184): a thing with healthPerPlayerScaling has its health raised by the
// number of players; the graph has the health of one player on normal difficulty. '' when its facts are not open.
export function healthText(g, k, view) {
  const n = g.nodes[k];
  if (!n?.hp || !factsOpen(g, k, view)) return '';
  if (view && n.type === 'Creature' && !hasFought(view, k)) return '';
  const seen = view?.hpSeen?.get(k), at = seen?.t > 0 ? new Date(seen.t * 1000) : null, two = (x) => String(x).padStart(2, '0');
  const own = seen ? `직접 본 최대 ${seen.max}${at ? `, ${at.getMonth() + 1}/${at.getDate()} ${two(at.getHours())}:${two(at.getMinutes())}` : ''}` : '';
  const share = [n.facts?.behaviour, ...(n.variants || []).map((v) => v.facts)].map((f) => f?.healthPerPlayerScaling).find(Number.isFinite);
  if (!share) return `체력 ${n.hp}${own ? ` · ${own}` : ''}`;
  const now = view?.players > 0 ? `지금 ${view.players}명이면 ${scaledHealth(n.hp, share, view.players)}` : `기본 ${n.hp}(혼자일 때)`;
  return `체력 ${now} · ${own || '직접 본 값 없음'} · 보통 난이도 기준`;
}
export const scaledHealth = (hp, share, players) => Math.round((hp * (players > 1 ? players ** 0.6 : 1) - hp) * share + hp);

export function stats(g, k, view) {
  const n = g.nodes[k];
  if (!n) return null;
  if (n.wdmg > 0 || n.wRange !== undefined) {
    if (view && !view.open.has(k)) return null;
    const p = [];
    if (n.wdmg > 0) { const [a, b] = dmgRange(n.wdmg); p.push(`피해 ${a}~${b}(기본 ${n.wdmg}, ±10%${n.lv >= 0 ? `, 레벨 ${n.lv}` : ''})`); } else p.push('피해 모름');
    p.push(`${n.wRange ? '원거리' : '근접'}/${n.wMagic ? '마법' : '물리'}`);
    const cd = n.cd ?? (n.rangeWeapon ? 0.6 : 0.4);
    p.push(`공속 ${cd}초${n.cd == null ? '(게임 기본값)' : ''}`);
    const ef = effects(g, k, view);
    return `무기: ${p.join(', ')}${n.slot ? ` [${slotName(g, n.slot)}]` : ''}${ef.length ? ` · 효과: ${ef.join(', ')}` : ''}`;
  }
  if (n.slot) {
    if (view && !view.open.has(k)) return null;
    const ef = effects(g, k, view);
    return `장비: ${slotName(g, n.slot)}${n.lv >= 0 ? `, 아이템 레벨 ${n.lv}` : ''}${ef.length ? ` · 효과: ${ef.join(', ')}` : ''}`;
  }
  if ((n.role || []).includes('creature') && (n.hp || n.atk || n.speed)) {
    if (view && !view.seen?.has?.(k)) return null;
    const isCreature = n.type === 'Creature';
    const combat = FL.canHurt(n);
    const fought = !view || !isCreature || hasFought(view, k);
    const p = [], a = n.atk || {}, at = [], iv = [];
    const hp = healthText(g, k, view);
    if (hp) p.push(hp);
    if (n.red && fought) p.push(`방어 ${n.red}`);
    const allowPat = (pat) => !view || !isCreature || hasPattern(view, k, pat);
    if (a.melee && allowPat('melee')) at.push(`근접 ${a.melee}`);
    if (a.touch && allowPat('touch')) at.push(`접촉 ${a.touch}`);
    if (a.jump && allowPat('jump')) at.push(`점프 ${a.jump}`);
    const off = new Set((n.facts?.attacks?.attacks || []).filter((x) => x.disabled).map((x) => x.kind));
    const staticRangeOk = !off.has('range') && (!view || !isCreature || (a.rangeProj ? hasPattern(view, k, `range:${a.rangeProj}`) : hasPattern(view, k, 'range')));
    const rtRangeIds = !off.has('range') && view && isCreature && !staticRangeOk ? runtimeRangeMatches(view, k, n) : [];
    const rangeOk = staticRangeOk || rtRangeIds.length > 0;
    if (staticRangeOk) {
      if (a.rangeProj) at.push(a.range ? `원거리 ${a.range}(탄 ${nameOf(g, `o:${a.rangeProj}`)})` : `원거리 탄 ${nameOf(g, `o:${a.rangeProj}`)}`);
      else if (a.range) at.push(`원거리 ${a.range}`);
    } else if (rtRangeIds.length > 0) {
      const rtNames = rtRangeIds.map((id) => nameOf(g, `o:${id}`)).join('·');
      at.push(a.range ? `원거리 ${a.range}(탄 ${rtNames})` : `원거리 탄 ${rtNames}`);
    }
    if (a.charge && allowPat('charge')) at.push(`돌진 ${a.charge}`);
    const factAttacks = (n.facts?.attacks?.attacks || []).some((x) => x.kind !== 'boss' && !x.disabled);
    const hasAnyRawAtk = Boolean(a.melee || a.touch || a.jump || (!off.has('range') && (a.range || a.rangeProj)) || a.charge);
    if (at.length) p.push(`공격력 ${at.join('·')}`);
    else if (!view && !factAttacks) p.push('공격력 모름');
    else if (view && fought && !hasAnyRawAtk && !factAttacks && combat) p.push('공격력 모름');
    if (a.touchCd && allowPat('touch')) iv.push(`접촉 ${a.touchCd}초`);
    if (a.rangeCdMin != null && rangeOk) iv.push(`원거리 ${a.rangeCdMin}~${a.rangeCdMax}초`);
    if (iv.length) p.push(`공격 간격 ${iv.join('·')}`);
    if (n.speed && n.facts?.behaviour?.speedTilesPerSec == null) p.push(g.sources?.facts ? `이동 속도(게임 내부 값) ${n.speed}` : `이동 속도 ${n.speed}`);
    if (view && isCreature && !fought) {
      if (!combat) return p.length ? `생물: ${p.join(', ')}` : null;
      if (!p.length) {
        return (view.patterns?.get?.(k)?.size || 0) > 0
          ? '몬스터: 아직 직접 싸워 보지 않아 체력·방어력은 모름'
          : '몬스터: 아직 직접 싸워 보지 않아 체력·방어력·공격 정보는 모름';
      }
      p.push('체력·방어력 미확인(미교전)');
    }
    return p.length ? `몬스터: ${p.join(', ')}` : null;
  }
  return null;
}

// ---------------------------------------------------------------- equipment (2026-11-09 장비지식-보강)
// Effects as the item tooltip writes them (ConditionUI.GetConditionValueString + the "Conditions/<id>" text): a
// showDecimal condition is value/10 (e.g. AttackSpeed 95 -> "+9.5%"), others as is; conditions that share a
// description are summed into one line (SlotUIBase.MergeConditionsWithSameDescriptions); hidden ones are left out.

export function condValue(g, c, v) {
  const n = g.nodes[c] || {};
  if (n.dev) { const [a, b] = dmgRange(v); return `${a}-${b}`; }   // showAsDamageDeviation: the tooltip's damage range
  let x = n.noSign ? Math.abs(v) : v;
  const s = n.dec ? (x / 10).toFixed(1) : String(x);
  return !n.noSign && x >= 0 ? `+${s}` : s;
}
// The number a person compares (tooltip value, unit as shown), for ranking.
const condNumber = (g, c, v) => (g.nodes[c]?.dec ? v / 10 : v);

// own: the condition's own text (a set bonus line, UIMouse) instead of the shared description (the item's effects)
export function condText(g, c, v, d, own = false) {
  const n = g.nodes[c] || {};
  const val = condValue(g, c, v);
  const tpl = own && n.koOwn ? n.koOwn : n.ko;
  const t = tpl ? (tpl.includes('{0}') ? tpl.replace('{0}', val) : tpl) : `${n.name || c} ${val}`;
  return d > 0 ? `${t} (${d}초)` : t;
}

// Cooked food effects of one ingredient node (facts.item.cookedEffects), formatted via condText with hunger first.
export function cookedEffectsOf(g, k, { requireKo = true } = {}) {
  const list = g?.nodes?.[k]?.facts?.item?.cookedEffects;
  if (!Array.isArray(list) || !list.length) return null;
  let hunger = 0;
  let posBuffCount = 0;
  const hungerTexts = [];
  const otherTexts = [];
  for (const e of list) {
    if (!e || typeof e !== 'object') continue;
    const id = e.conditionId ?? e.condition?.id;
    const v = e.scaled?.nominal ?? e.value ?? e.rawValue;
    if (!(id > 0) || v == null) continue;
    const cKey = `c:${id}`;
    const cNode = g.nodes[cKey];
    if (cNode?.hide) continue;
    if (requireKo && !cNode?.ko) continue;
    const isHunger = id === 8 || cNode?.name === 'HungerAddition';
    const dur = e.durationSec > 0 ? e.durationSec : 0;
    const text = condText(g, cKey, v, dur);
    if (isHunger) {
      if (v > hunger) hunger = v;
      hungerTexts.push(text);
    } else {
      if (v > 0 && !cNode?.neg) posBuffCount++;
      otherTexts.push(text);
    }
  }
  const texts = [...hungerTexts, ...otherTexts];
  if (!texts.length) return null;
  return { hunger, posBuffCount, texts };
}

// Effect texts of an object's gives edges (equip by default, or eat). level: an upgrade level index from eqLv.
export function effects(g, k, view, when = 'equip', level = null) {
  let list;
  const n = g.nodes[k];
  if (when === 'equip' && level != null && n?.eqLv?.[level]) list = n.eqLv[level].filter(([c]) => c > 0).map(([c, v]) => [`c:${c}`, v, 0]);
  else list = outE(g, k, 'gives').filter((e) => e[3].when === when && visible(view, e)).map((e) => [e[2], e[3].v, e[3].d || 0]);
  const merged = [];
  for (const [c, v, d] of list) {
    if (g.nodes[c]?.hide) continue;
    const key = when === 'eat' ? `${c}|${d}` : `c:${g.nodes[c]?.same || c.slice(2)}`;
    const m = merged.find((x) => x.key === key);
    if (m) m.v += v; else merged.push({ key, c, v, d });
  }
  return merged.map((x) => condText(g, x.c, x.v, x.d));
}

export const slotName = (g, s) => g.nodes[`s:${s}`]?.ko || s;
// a set without a common name: its first piece's name ("드루이드라의 반지 등")
export const setName = (g, s) => g.nodes[s]?.ko || `${(() => { const p = inE(g, s, 'set_piece')[0]; return p ? (g.nodes[p[1]]?.ko || g.nodes[p[1]]?.name) : '#' + (g.nodes[s]?.id ?? s); })()} 등`;
const setOpen = (g, s, view) => !view || inE(g, s, 'set_piece').some((e) => view.open.has(e[1]));
export function namedSet(g, text, view) {
  const t = norm(text);
  // Common prefixes of sets can also be exact object names (고대 보석, 요리 솥).
  // Keep those object addresses stable; only an otherwise non-exact name becomes a bare set target.
  const object = resolve(g, text, view);
  if (object && [g.nodes[object]?.name, g.nodes[object]?.ko, g.nodes[object]?.en].some((s) => s && norm(s) === t)) return null;
  return Object.keys(g.nodes).find((k) => k.startsWith('set:') && setOpen(g, k, view) && [g.nodes[k].ko, g.nodes[k].name].some((s) => s && norm(s) === t)) || null;
}
// "2벌: …, … / 3벌: …" (pieces worn -> bonus texts, own condition texts as the tooltip's set lines)
function setBonusText(g, s) {
  const by = new Map();
  for (const e of outE(g, s, 'set_bonus')) { if (!by.has(e[3].n)) by.set(e[3].n, []); by.get(e[3].n).push(condText(g, e[2], e[3].v, e[3].d, true)); }
  return [...by.keys()].sort((a, b) => a - b).map((n) => `${n}벌: ${by.get(n).join(', ')}`).join(' / ') || '(효과 모름)';
}

// One set: its pieces (names, as the tooltip lists them) and bonuses by pieces worn. short: without the pieces.
export function setLine(g, s, view, { short = false } = {}) {
  if (!setOpen(g, s, view)) return null;
  // pieces with their keys (trial: a model could not look up a piece it only saw by name)
  const pieces = inE(g, s, 'set_piece').map((e) => `${e[1]} ${g.nodes[e[1]]?.ko || g.nodes[e[1]]?.name}`);
  return `세트 ${setName(g, s)}${short ? '' : `(${pieces.join('·')})`}: ${setBonusText(g, s)}`;
}

const shortDesc = (s, max) => (s && s.length > max ? `${s.slice(0, max - 1)}…` : s || '');
const PET_TYPE = { Melee: '근접 공격 펫', Range: '원거리 공격 펫', Buff: '주인 강화 펫' };

// Detail lines for uses/how of an equipment item or pet: set, upgrade, slots, pet, hatching, description.
export function gearDetail(g, k, view) {
  const n = g.nodes[k];
  if (!n || (view && !view.open.has(k))) return [];
  const lines = [];
  for (const e of outE(g, k, 'set_piece').filter((e) => visible(view, e))) { const l = setLine(g, e[2], view); if (l) lines.push(l); }
  if (n.eqLv && n.lv >= 0) {
    const top = Math.min(n.eqLv.length - 1, g.game?.levelMax ?? n.eqLv.length - 1);
    if (top > n.lv && n.eqLv[top]?.length) lines.push(`업그레이드하면 레벨마다 오름: ${top > n.lv + 1 ? `레벨 ${n.lv + 1}: ${effects(g, k, view, 'equip', n.lv + 1).join(', ')} … ` : ''}최대 레벨 ${top}: ${effects(g, k, view, 'equip', top).join(', ')}`);
  }
  if (n.inv) {
    const tpl = n.inv.pouch ? '주머니 칸' : '소지품 칸';
    const up = n.invLv && n.lv >= 0 && n.invLv[Math.min(n.invLv.length - 1, g.game?.levelMax ?? 99)] > n.inv.size ? ` (업그레이드하면 최대 ${n.invLv[Math.min(n.invLv.length - 1, g.game?.levelMax ?? 99)]})` : '';
    lines.push(`${tpl} +${n.inv.size}${up}${n.inv.pouch && n.inv.tags ? ` · 넣을 수 있는 것: ${n.inv.tags.map((t) => n.inv.tagNames?.[t] || t).join(', ')}` : ''}`);
  }
  if (n.pet) {
    lines.push(`펫: ${PET_TYPE[n.pet] || n.pet}`);
    if (n.petDamage) lines.push(`펫 기본 피해(재능·추가 버프 전${n.petAttackHits ? `, ${n.petAttackHits}연타의 한 타당` : ''}): ${n.petDamage.map((v, i) => `Lv${i + 1} ${dmgRange(v).join('-')}`).join(', ')}`);
    if (n.petTal && !view) {
      const talents = n.petTal.map((t) => {
        const pt = g.nodes[`pt:${t}`];
        if (!pt?.condition) return pt?.ko || t;
        const mult = pt.overrides?.find(([id]) => id === n.id)?.[1] ?? 1;
        const v = Math.round((n.pet === 'Buff' ? pt.buffValue : pt.value) * mult);
        return `${pt.titles?.[n.pet] || pt.ko || t}: ${condText(g, pt.condition, v)}`;
      });
      lines.push(`재능 후보(부화 때 정해짐, 개발자 시점, 추가 버프 전): ${talents.join(' / ')}`);
    }
  }
  if (n.secondary?.text && ['WindUp', 'SpawnMinionWithWindup'].includes(n.secondary.mechanicName)) lines.push(`보조 기능: ${n.secondary.text}`);
  if (!view && n.weaponFeatures?.length) {
    const s = n.secondary;
    if (s && ['WindUp', 'SpawnMinionWithWindup'].includes(s.mechanicName)) lines.push(`충전 설정(개발자 시점, 정적 원본): ${+s.windupTime.toFixed(3)}초, ${s.windupTiers}단계, 이동 속도 ×${+s.movementSpeedMultiplier.toFixed(3)}, 추가 피해 계수 ${+s.extraDamageMultiplier.toFixed(3)} (최종 피해 배율 아님)`);
    const trail = n.weaponFeatures.find((c) => c.type === 'LeaveTrailAuthoring')?.data;
    if (trail?.leaveTrail) lines.push(`흔적 설정(개발자 시점, 정적 원본): ${trail.trails}개, ${g.nodes[`o:${trail.trailObjectID}`]?.name || trail.trailObjectID} (충전 단계에 따라 개수 변함)`);
    const warm = n.weaponFeatures.find((c) => c.type === 'WarmupAuthoring')?.data;
    if (warm?.warmup > 0) lines.push(`발사 예열(개발자 시점, 정적 원본): ${warm.warmup}초, 공격 버튼을 떼면 초기화`);
  }
  const from = inE(g, k, 'hatches_into').filter((e) => visible(view, e)).map((e) => nameOf(g, e[1]));
  if (from.length) lines.push(`부화: ${from.join(', ')}을(를) 쓰면 나옴`);
  const to = outE(g, k, 'hatches_into').filter((e) => visible(view, e)).map((e) => nameOf(g, e[2]));
  if (to.length) lines.push(`부화하면: ${to.join(', ')}`);
  if (n.desc && (!outE(g, k, 'gives').length || n.pet || n.inv)) lines.push(`설명: ${n.desc}`);
  return lines;
}

// One compact line per item for lists: key, name, level, slot (when mixed), effects or weapon numbers, set name.
export function gearLine(g, k, view, { slot = true } = {}) {
  const n = g.nodes[k];
  const p = [`${k} ${n.ko || n.name}`];
  if (n.lv >= 0) p.push(`Lv${n.lv}`);
  if (slot && n.slot) p.push(`[${slotName(g, n.slot)}]`);
  const bits = [];
  if (n.wdmg > 0) { const [a, b] = dmgRange(n.wdmg); bits.push(`피해 ${a}~${b}`); }
  if (n.wdmg > 0 || n.wRange !== undefined) bits.push(`공속 ${n.cd ?? (n.rangeWeapon ? 0.6 : 0.4)}초`);
  // a beam listed with ranged weapons whose damage counts as melee (스톰브링어): say so (trial 2c: a model paired it with ranged rings)
  if (n.slot === 'Weapon_Ranged' && n.wRange === false) bits.push('피해는 근접·물리로 셈');   // as stats() (trial: models picked weapons without it)
  bits.push(...effects(g, k, view));
  if (n.inv) bits.push(`${n.inv.pouch ? '주머니' : '소지품'} 칸 +${n.inv.size}`);
  if (n.pet) bits.push(PET_TYPE[n.pet] || n.pet);
  if (n.petDamage) bits.push(`기본 피해 Lv1 ${dmgRange(n.petDamage[0]).join('-')} → Lv${n.petDamage.length} ${dmgRange(n.petDamage.at(-1)).join('-')}(${n.petAttackHits ? `${n.petAttackHits}연타의 한 타당, ` : ''}재능·버프 전)`);
  if (n.secondary?.text && ['WindUp', 'SpawnMinionWithWindup'].includes(n.secondary.mechanicName)) bits.push(`보조: ${n.secondary.text}`);
  const egg = inE(g, k, 'hatches_into').filter((e) => visible(view, e)).map((e) => g.nodes[e[1]]?.ko || g.nodes[e[1]]?.name);
  // not "알: X" (models read "<pet> 알" as the name, trial 2026-11-09); its own part after the pet type
  if (!bits.length && n.desc) bits.push(shortDesc(n.desc, 50));
  const sets = outE(g, k, 'set_piece').filter((e) => visible(view, e)).map((e) => setName(g, e[2]));
  return `${p.join(' ')}${bits.length ? ` ${bits.join(', ')}` : ''}${egg.length ? ` · ${egg.join(', ')}에서 부화` : ''}${sets.length ? ` · 세트 ${sets.join(', ')}` : ''}`;
}

// Search vocabulary (not game facts): words a player uses for a slot, besides the game's own category text.
const SLOT_WORDS = {
  Equipment_Helm: ['투구', '모자', '머리', '헬멧', 'helm', 'helmet', 'hat', 'head'],
  Equipment_BreastArmor: ['갑옷', '흉갑', '상의', '몸통', '가슴', 'breast armor', 'breastplate', 'chest', 'body armor'],
  Equipment_PantsArmor: ['바지', '하의', '다리', '레깅스', '정강이', 'pants', 'legs', 'leggings'],
  Equipment_Necklace: ['목걸이', 'necklace', 'amulet'],
  Equipment_Ring: ['반지', 'ring', 'rings'],
  Equipment_Offhand: ['보조손', '보조', '방패', 'offhand', 'off-hand', 'shield'],
  Equipment_Bag: ['가방', 'bag', 'backpack'],
  Equipment_Lantern: ['랜턴', 'lantern'],
  Equipment_Pouch: ['주머니', '파우치', 'pouch'],
  Weapon_Melee: ['근접 무기', '근접무기', '검', '칼', '도끼', '곤봉', '망치', 'melee weapon', 'sword'],
  Weapon_Ranged: ['원거리 무기', '원거리무기', '활', '총', 'bow', 'gun', 'ranged weapon'],
  Weapon_Magic: ['마법 무기', '마법무기', '지팡이', 'staff', 'wand', 'magic weapon'],
  Weapon_Summoning: ['소환 무기', '소환무기', '소환서', 'summoning weapon', 'tome'],
  Weapon_Explosives: ['폭발물', '수류탄', 'explosives', 'grenade'],
  Creature_Pet: ['펫', '애완동물', 'pet', 'pets'],
};
const SLOT_GROUPS = {
  무기: ['Weapon_Melee', 'Weapon_Ranged', 'Weapon_Magic', 'Weapon_Summoning', 'Weapon_Explosives'], weapon: null,
  방어구: ['Equipment_Helm', 'Equipment_BreastArmor', 'Equipment_PantsArmor'], armor: null,
  장신구: ['Equipment_Necklace', 'Equipment_Ring'], 액세서리: null, accessory: null,
};
SLOT_GROUPS.weapon = SLOT_GROUPS.무기; SLOT_GROUPS.armor = SLOT_GROUPS.방어구; SLOT_GROUPS.액세서리 = SLOT_GROUPS.accessory = SLOT_GROUPS.장신구;
// effect words people use for the tooltip texts
const EFFECT_WORDS = { 공속: ['공격 속도'], 이속: ['이동 속도'], 크리: ['치명타'], 치명: ['치명타'], 크리티컬: ['치명타'], 방어: ['방어력'], 흡혈: ['공격 시 체력'],
  빛: ['불빛'], 조명: ['불빛'], 소환: ['소환수'], 미니언: ['소환수'], 속도: ['속도'] };
// Healing (2026-11-12 기억정비): '회복'·'치유'·'재생' ask for what fills health — healing over time, health on hit,
// health added at once — not for more maximum health ('최대 체력 +8' answered "체력 회복하는 거" before: the word
// matched the text '체력'). Decided by the effect kind (the condition's own name in the game), not by its text.
const HEAL_WORDS = new Set(['회복', '치유', '재생', '힐', 'heal', 'regen']);
// '마나 회복', '마나 재생': not health. With '마나' in the query the healing words keep their old text comparison
// (review 1), so those answers are what they were.
const OLD_HEAL_TEXT = { 회복: ['체력', '치유'], 재생: ['체력'] };
let manaQuery = false;
export const isHealCond = (g, c) => {
  const nm = g.nodes[c]?.name || '';
  // (review 1: 'Heal' must not catch 'Health' — GainArmorAtLowHealth, WellFedHealthIncrease … are no healing)
  return /Heal(?!th)|Regen|LifeOn|HealthAddition|RestoreHealth/.test(nm) && !/Max|ChanceToApply|Reduction|Poison|Mana|MagicBarrier|Kill/.test(nm);
};
// "체력 회복", "체력회복 아이템", "회복템", "치유": a request for healing things (foods and equipment)
const HEAL_PHRASE = /^(체력\s*)?(회복|치유|재생|힐)(\s*(템|아이템|음식|물약|수단|하는\s*(거|것)|되는\s*(거|것)))?$/;
const isHealPhrase = (t) => HEAL_PHRASE.test(norm(t));

// A full set (2026-11-12 기억정비): "구리 풀세트", "구리 한 벌", "구리 세트" = the armor pieces of one material, one per
// armor slot (head, chest, legs) — what people mean by it, which is not the game's set (a set bonus group: 팬더리움 …).
// Defined by the equipment slots, so it holds for every material. '세트' alone stays the set-bonus search, and
// "<X> 세트" stays it too when X names a set-bonus group.
const ARMOR_SLOTS = ['Equipment_Helm', 'Equipment_BreastArmor', 'Equipment_PantsArmor'];
const FULLSET_RE = /^(.+?)(?:\s+(풀\s*세트|풀셋|한\s*벌|한벌|전신|세트|셋|full\s*set|set)|(풀세트|풀셋|한벌))$/;   // ('카세트', '선셋' are no sets)
function fullSetWords(g, text) {
  const m = FULLSET_RE.exec(norm(text));
  if (!m) return null;
  // (review 1: slot words and set words are no material — '방어구 세트', '갑옷 세트' stay the set search)
  const words = m[1].split(' ').filter((w) => w && !STOP_WORDS.has(w) && !SET_WORDS.has(w) && !slotsFor(g, w) && !['나', '내', '너', '줄', '의'].includes(w));
  const kind = (m[2] || m[3]).replace(/\s+/g, '');
  return words.length ? { words, strong: !/^(세트|셋|set)$/.test(kind) } : null;
}
// a set-bonus group named by the material words, word for word ('철' is not '철제')
const bonusSetNamed = (g, words, view) => Object.keys(g.nodes).some((s) => s.startsWith('set:') && setOpen(g, s, view)
  && words.every((w) => norm(g.nodes[s].ko).split(' ').includes(w)));
// the armor pieces among ks whose names have every material word (spacing ignored as a fallback)
// (a material word starts a word of the name: '철' in 철제 투구, '구리' in 구리 투구; not inside a word)
const piecesOf = (g, ks, words) => ks.filter((k) => ARMOR_SLOTS.includes(g.nodes[k].slot)
  && words.every((w) => namesOf(g.nodes[k]).some((x) => norm(x).split(' ').some((t) => t.startsWith(w)))));
function fullSet(g, text, view) {
  const fw = fullSetWords(g, text);
  if (!fw) return null;
  // "<X> 세트": a set-bonus group named X (word for word, open to the view) keeps the set search
  if (!fw.strong && bonusSetNamed(g, fw.words, view)) return null;
  const open = Object.keys(g.nodes).filter((k) => k.startsWith('o:') && (!view || view.open.has(k)));
  const pieces = piecesOf(g, open, fw.words);
  // none open (review 1: an unseen material must not show up as "0개"): the old answer, as before this rule
  if (!pieces.length) return null;
  const lines = [`'${text}' = 같은 재료의 방어구 칸 전부(투구·갑옷·다리 방어구, 장착 칸으로 정함; 세트 효과 묶음과는 다름): ${pieces.length}개(열린 것)`];
  for (const s of ARMOR_SLOTS) {
    const inSlot = pieces.filter((k) => g.nodes[k].slot === s).sort((a, b) => (g.nodes[b].lv ?? -1) - (g.nodes[a].lv ?? -1));
    if (!inSlot.length) { lines.push(`  ${slotName(g, s)}: 열린 것 가운데 없음`); continue; }
    for (const k of inSlot) {
      lines.push(`  ${gearLine(g, k, view, { slot: true })}`);
      // its recipe in the form of a station list line ("  구리 투구(CopperHelm): …"), so it reads as one
      const at = where(g, k, view);
      if (at.length) lines.push(`    ${nameOf(g, k)}: 만드는 곳 ${at.join(', ')} / 재료 ${mats(g, k, view).join(', ') || '(없음)'}`);
      else if (outE(g, k, 'crafted_at').length || outE(g, k, 'hand_craft').length) lines.push(`    ${nameOf(g, k)}: 만드는 곳 (아직 본 적 없는 제작대)`);
    }
  }
  const sets = [...new Set(pieces.flatMap((k) => outE(g, k, 'set_piece').filter((e) => visible(view, e)).map((e) => e[2])))];
  if (sets.length) lines.push(`  세트 효과(같은 세트 조각을 함께 입으면): ${sets.map((s) => setLine(g, s, view, { short: true })?.replace(/^세트 /, '')).filter(Boolean).join(' | ')}`);
  return { lines, hits: pieces.length };
}

// Healing things open to the view: foods whose eating heals (most first), then equipment with a healing effect.
function healList(g, objs, view, part) {
  const healOf = (k, when) => outE(g, k, 'gives').filter((e) => e[3].when === when && visible(view, e) && isHealCond(g, e[2]) && e[3].v > 0);
  const foods = objs.filter((k) => healOf(k, 'eat').length)
    .sort((a, b) => Math.max(...healOf(b, 'eat').map((e) => e[3].v)) - Math.max(...healOf(a, 'eat').map((e) => e[3].v)));
  const gear = objs.filter((k) => g.nodes[k].slot && healOf(k, 'equip').length);
  const lines = [`'${part}' = 체력을 채우는 것(최대 체력이 아님. 최대 체력은 '최대 체력'으로 찾음)`];
  lines.push(`  먹으면 체력이 차는 것: ${foods.length}개(열린 것)${foods.length ? ', 회복 많은 순' : ''}`);
  for (const k of foods) lines.push(`    ${k} ${nameOf(g, k)} — 먹으면: ${effects(g, k, view, 'eat').join(', ')}`);
  lines.push(`  장비 효과로 체력이 차는 것: ${gear.length}개(열린 것)`);
  for (const k of gear) lines.push(`    ${gearLine(g, k, view, { slot: true })}`);
  return { lines, hits: foods.length + gear.length };
}
// words that ask for nothing in particular (ignored rather than searched as names)
const STOP_WORDS = new Set(['효과', '전투', '성능', '및', '종결', '최고', '최종', '좋은', '강한', '장비', '아이템', '템', '목록', '비교', '전부', '모든', '추천', 'best', 'endgame', 'item', 'items', 'list']);
const WEAPON_KIND = { 근접: 'Weapon_Melee', 원거리: 'Weapon_Ranged', 마법: 'Weapon_Magic', 소환: 'Weapon_Summoning', 폭발: 'Weapon_Explosives', melee: 'Weapon_Melee', ranged: 'Weapon_Ranged', magic: 'Weapon_Magic', summoning: 'Weapon_Summoning' };
const SET_WORDS = new Set(['세트', '세트효과', '세트 효과', '세트보너스', '세트 보너스', 'set', 'set bonus']);

const norm = (s) => String(s || '').toLowerCase().replace(/\s+/g, ' ').trim();
function slotsFor(g, w) {
  w = norm(w);
  if (SLOT_GROUPS[w]) return SLOT_GROUPS[w];
  const out = [];
  for (const [s, words] of Object.entries(SLOT_WORDS)) {
    const label = [g.nodes[`s:${s}`]?.ko, g.nodes[`s:${s}`]?.en].filter(Boolean).map(norm);
    if (words.includes(w) || label.includes(w)) out.push(s);
  }
  return out.length ? out : null;
}
const condWords = (g, c) => { const n = g.nodes[c] || {}; return [n.ko, n.koOwn, n.en, n.name].filter(Boolean).map((x) => norm(x.replace('{0}', ''))); };
function effectMatch(g, c, w) {
  if (HEAL_WORDS.has(w) && !manaQuery) return isHealCond(g, c);
  if (HEAL_WORDS.has(w)) { const ws = [w, ...(OLD_HEAL_TEXT[w] || [])]; return condWords(g, c).some((t) => ws.some((x) => t.includes(x))); }
  const ws = [w, ...(EFFECT_WORDS[w] || [])];
  return condWords(g, c).some((t) => ws.some((x) => t.includes(x)));
}
const isEffectWord = (g, w) => !!EFFECT_WORDS[w] || HEAL_WORDS.has(w) || Object.keys(g.nodes).some((c) => c.startsWith('c:') && g.nodes[c].ko && effectMatch(g, c, w));

// A target that asks for a list (a slot, set or effect word, possibly with stop words), not one thing's name.
export function isListWord(g, text) {
  const t = norm(text);
  if (!t || slotsFor(g, t) || SET_WORDS.has(t)) return !!t;
  if (isHealPhrase(t)) return true;   // '체력 회복': foods and equipment that heal
  const fw = fullSetWords(g, t);   // '구리 풀세트': armor of one material in every armor slot (when the game has such armor)
  if (fw && (fw.strong || !bonusSetNamed(g, fw.words, null))
    && piecesOf(g, Object.keys(g.nodes).filter((k) => k.startsWith('o:')), fw.words).length) return true;
  const toks = t.split(' ');
  return toks.every((w, i) => slotsFor(g, w) || SET_WORDS.has(w) || STOP_WORDS.has(w) || isEffectWord(g, w) || (i + 1 < toks.length && slotsFor(g, `${w} ${toks[i + 1]}`)) || (i > 0 && slotsFor(g, `${toks[i - 1]} ${w}`)))
    && toks.some((w) => slotsFor(g, w) || SET_WORDS.has(w) || toks.length > 1);
}

// Search for comparing equipment. text: names, slot words, effect words and "세트", parts separated by commas.
//   '반지' -> open rings, highest item level first, each with its effects; '반지 치명' -> rings with a crit effect,
//   strongest first; '근접 무기', '무기', '방어구'; '세트' or '그림자 세트' -> set bonuses; '공허 곤봉, 태양석 검' -> both.
// A part that is no slot word and is part of open names is a name search (as before). Returns {lines, hits}.
export function search(g, text, view) {
  const parts = String(text || '').split(/[,，、]/).map(norm).filter(Boolean);
  const lines = [];
  let hits = 0;
  for (const part of parts) {
    const r = searchPart(g, part, view);
    hits += r.hits;
    if (parts.length > 1) lines.push(`[${part}]`);
    lines.push(...r.lines);
  }
  return { lines, hits };
}

function searchPart(g, part, view) {
  const open = (k) => k.startsWith('o:') && (!view || view.open.has(k));
  const objs = Object.keys(g.nodes).filter(open);
  let slots = slotsFor(g, part), names = [], effs = [], ignored = [], setMode = false;
  const named = (k) => namesOf(g.nodes[k]).some((x) => norm(x).includes(part));
  if (!slots && !objs.some(named)) {   // a name still comes first (an open thing called so is what is meant)
    const fs = fullSet(g, part, view);   // '구리 풀세트', '구리 한 벌'
    if (fs) return fs;
    if (isHealPhrase(part)) return healList(g, objs, view, part);   // '체력 회복', '회복템'
  }
  if (!slots && SET_WORDS.has(part)) setMode = true;
  else if (!slots) {
    // a name first (review: '광석', '물고기' must stay a name search); '효과 X' asks for the effect explicitly
    let byName = part.startsWith('효과 ') ? [] : objs.filter(named);
    // spacing ("구리검"): names compared without spaces, only when nothing matched as written
    // (review 1: never for an effect, slot or set word — '피해' is no '피 해골' — and only whole words)
    if (!byName.length && !part.startsWith('효과 ') && squash(part).length >= 2 && !part.includes(' ') && !isEffectWord(g, part) && !SET_WORDS.has(part))
      byName = objs.filter((k) => namesOf(g.nodes[k]).some((x) => wordsRun(x, squash(part))));
    if (byName.length) {
      const r = nameList(g, byName, view, part);
      // the word is also an effect: say how to ask for that (only then, so names of other things stay as before)
      if (!part.includes(' ') && !NON_COMBAT.test(part) && isEffectWord(g, part) && objs.some((k) => outE(g, k, 'gives').some((e) => e[3].when === 'equip' && goodMatch(g, e[2], e[3].v, part))))
        r.lines.push(`(이름으로 찾음. 장비 효과로 찾으려면 '효과 ${part}' 또는 '반지 ${part}'처럼 칸과 함께)`);
      return r;
    }
    // one effect word with no name hit ('치명'): the items with that effect
    const w = part.replace(/^효과 /, '');
    if (!w.includes(' ') && isEffectWord(g, w) && objs.some((k) => outE(g, k, 'gives').some((e) => e[3].when === 'equip' && effectMatch(g, e[2], w)))) return effectList(g, objs, view, null, [w], '장비 전체');
    // words: slots (two-word phrases first), set, effects, else names
    const toks = part.split(' ');
    for (let i = 0; i < toks.length; i++) {
      const two = i + 1 < toks.length ? `${toks[i]} ${toks[i + 1]}` : null;
      if (two && slotsFor(g, two)) { slots = [...(slots || []), ...slotsFor(g, two)]; i++; continue; }
      if (two && SET_WORDS.has(two)) { setMode = true; i++; continue; }
      if (SET_WORDS.has(toks[i])) { setMode = true; continue; }
      const s = slotsFor(g, toks[i]);
      if (s) { slots = [...(slots || []), ...s]; continue; }
      if (toks[i] === '효과') continue;
      if (STOP_WORDS.has(toks[i])) { ignored.push(toks[i]); continue; }
      if (isEffectWord(g, toks[i])) effs.push(toks[i]);
      else if (objs.some((k) => namesOf(g.nodes[k]).some((x) => norm(x).includes(toks[i])))) names.push(toks[i]);
      else ignored.push(toks[i]);
    }
  }
  // '무기 근접 원거리': kind words next to weapon slots pick those weapon slots rather than filter by effect
  if (slots && slots.every((s) => s.startsWith('Weapon_')) && effs.some((w) => WEAPON_KIND[w])) {
    const kinds = effs.filter((w) => WEAPON_KIND[w]).map((w) => WEAPON_KIND[w]);
    slots = slots.filter((s) => kinds.includes(s));
    effs = effs.filter((w) => !WEAPON_KIND[w]);
  }
  const withNote = (r) => { if (ignored.length) r.lines[0] += ` (모르는 낱말이라 뺌: ${ignored.join(' ')})`; return r; };
  manaQuery = effs.some((w) => HEAL_WORDS.has(w)) && part.split(' ').includes('마나');   // ('마나 회복': see OLD_HEAL_TEXT)
  try {
  if (setMode) return withNote(listSets(g, view, { names, effs, slots }));
  let ks = objs.filter((k) => {
    const n = g.nodes[k];
    if (slots && !slots.includes(n.slot)) return false;
    if (names.some((w) => !namesOf(n).some((x) => norm(x).includes(w)))) return false;
    return true;
  });
  const title = [slots ? [...new Set(slots)].map((s) => slotName(g, s)).join('·') : null, names.length ? `이름 '${names.join(' ')}'` : null].filter(Boolean).join(', ') || '전체';
  if (effs.length) return withNote(effectList(g, ks, view, slots, effs, title));
  if (!slots && !names.length) return { lines: [`'${part}': 열린 것 가운데 없음${ignored.length ? `(모르는 낱말: ${ignored.join(' ')})` : ''} (장비는 칸·효과로도 찾음: 반지, 근접 무기, 반지 치명, 세트)`], hits: 0 };
  return withNote(listItems(g, ks, view, { title, slotCol: !slots || slots.length > 1 }));
  } finally { manaQuery = false; }
}

// An effect that answers the word: a benefit (not a penalty like "받는 피해 +30%", not a negative value) and not mining,
// digging or fishing unless the word asks for it ('피해' should not rank "채굴 피해 +188" first, review 2026-11-10).
const NON_COMBAT = /채굴|굴착|낚시|물고기|수확|광석/;
function goodMatch(g, c, v, w) {
  if (!effectMatch(g, c, w) || g.nodes[c]?.neg || v <= 0) return false;
  return !NON_COMBAT.test(g.nodes[c]?.ko || '') || NON_COMBAT.test(w);
}

// Items among ks with every effect word (an answering effect each), highest item level first (values of different
// units are not summed into one score); then the sets whose bonus has them.
function effectList(g, ks, view, slots, effs, title) {
  const hasAll = (k, all) => {
    let got = 0;
    for (const w of effs) {
      if (outE(g, k, 'gives').some((e) => e[3].when === 'equip' && visible(view, e) && goodMatch(g, e[2], e[3].v, w))) got++;
      else if (all) return null;
    }
    return got || null;
  };
  let scored = ks.map((k) => [k, hasAll(k, true)]).filter(([, s]) => s != null);
  let anyOf = false;
  if (!scored.length && effs.length > 1) { scored = ks.map((k) => [k, hasAll(k, false)]).filter(([, s]) => s != null); anyOf = scored.length > 0; }
  // sets whose bonus matches too (set bonuses are not on the item)
  const setHits = Object.keys(g.nodes).filter((s) => s.startsWith('set:') && setOpen(g, s, view)
    && effs.every((w) => outE(g, s, 'set_bonus').some((e) => goodMatch(g, e[2], e[3].v, w)))
    && (!slots || inE(g, s, 'set_piece').some((e) => slots.includes(g.nodes[e[1]]?.slot))));
  const r = listItems(g, scored.sort((a, b) => b[1] - a[1] || (g.nodes[b[0]].lv ?? -1) - (g.nodes[a[0]].lv ?? -1) || (g.nodes[b[0]].rarity ?? 0) - (g.nodes[a[0]].rarity ?? 0)).map(([k]) => k), view,
    { title: `${title} 가운데 효과 '${effs.join(anyOf ? '·' : ' ')}'${anyOf ? '(모두 가진 것은 없어 하나라도 가진 것, 많이 가진 것 먼저)' : ''}, 아이템 레벨 높은 순`, slotCol: !slots || slots.length > 1, sorted: true });
  if (setHits.length) r.lines.push(`효과 '${effs.join(' ')}'를 주는 세트 ${setHits.length}개:`, ...setHits.map((s) => `  ${setLine(g, s, view)}`));
  r.hits += setHits.length;
  return r;
}

// A name search: things that are not equipment as before (every open one, "key name"); equipment with its line.
function nameList(g, ks, view, part) {
  const gear = ks.filter((k) => g.nodes[k].slot), other = ks.filter((k) => !g.nodes[k].slot);
  const lines = [];
  if (other.length) lines.push(`찾음(열린 것만): ${other.map((k) => `${k} ${nameOf(g, k)}`).join(', ')}`);
  if (gear.length) lines.push(...listItems(g, gear, view, { title: `그 가운데 장비${other.length ? '' : `(이름에 '${part}')`}`, slotCol: true }).lines);
  return { lines, hits: ks.length };
}

function listItems(g, ks, view, { title, slotCol, sorted = false }) {
  if (!ks.length) return { lines: [`${title}: 열린 것 가운데 없음`], hits: 0 };
  const lvOf = (k) => g.nodes[k].lv ?? -1;
  const list = sorted ? ks : [...ks].sort((a, b) => lvOf(b) - lvOf(a) || (g.nodes[b].rarity ?? 0) - (g.nodes[a].rarity ?? 0) || (g.nodes[b].wdmg ?? 0) - (g.nodes[a].wdmg ?? 0));
  const gear = list.some((k) => g.nodes[k].lv >= 0);
  const lines = [`${title}: ${list.length}개(열린 것)${gear ? (sorted ? '' : ', 아이템 레벨 높은 순') : ''}`];
  lines.push(...list.map((k) => `  ${g.nodes[k].slot || stats(g, k, view) ? gearLine(g, k, view, { slot: slotCol }) : `${k} ${nameOf(g, k)}`}`));
  // the sets of the listed items, once each
  const sets = [...new Set(list.flatMap((k) => outE(g, k, 'set_piece').filter((e) => visible(view, e)).map((e) => e[2])))];
  if (sets.length) lines.push(`  세트 효과(같은 세트 조각을 함께 입으면): ${sets.map((s) => setLine(g, s, view, { short: true })?.replace(/^세트 /, '')).filter(Boolean).join(' | ')}`);
  // two ring slots: whether the same ring twice counts (game rule, open to everyone)
  if (list.some((k) => g.nodes[k].slot === 'Equipment_Ring') && g.nodes['r:gear-stack']) lines.push(`  규칙 r:gear-stack: ${g.nodes['r:gear-stack'].text}`);
  return { lines, hits: list.length };
}

function listSets(g, view, { names, effs, slots }) {
  const ss = Object.keys(g.nodes).filter((s) => s.startsWith('set:') && setOpen(g, s, view)).filter((s) => {
    const pieces = inE(g, s, 'set_piece').map((e) => g.nodes[e[1]]);
    if (names.length && !names.every((w) => norm(g.nodes[s].ko).includes(w) || pieces.some((p) => [p.ko, p.name, p.en].some((x) => x && norm(x).includes(w))))) return false;
    if (effs.length && !effs.every((w) => outE(g, s, 'set_bonus').some((e) => effectMatch(g, e[2], w)))) return false;
    if (slots && !pieces.some((p) => slots.includes(p.slot))) return false;
    return true;
  });
  const lvOf = (s) => Math.max(-1, ...inE(g, s, 'set_piece').map((e) => g.nodes[e[1]]?.lv ?? -1));
  ss.sort((a, b) => lvOf(b) - lvOf(a));
  const lines = [`세트${names.length ? ` '${names.join(' ')}'` : ''}${effs.length ? ` 효과 '${effs.join(' ')}'` : ''}: ${ss.length}개(조각을 하나라도 본 것, 조각 레벨 높은 순)`];
  lines.push(...ss.map((s) => `  Lv${lvOf(s)} ${setLine(g, s, view)}`));
  return { lines, hits: ss.length };
}

// ---------------------------------------------------------------- rules (rules.json: r:<id> nodes)
// Hand-written game rules (spawning, base safety, enemy paths, wall breaking). Open to every character: they are
// general game knowledge the user asked the upper LLMs to be able to look up. Each line carries how it is known.

export function ruleLevel(g, level) {
  const names = g.sources?.rules?.levels || {};
  return String(level || 'estimate').split('+').map((x) => names[x] || x).join('+');
}
// view: a character reads an extracted rule in its character text (pub: no notes, file paths or extraction memos)
export const ruleLine = (g, k, view) => { const r = g.nodes[k]; return `[${ruleLevel(g, r.level)}] ${view && r.facts ? r.pub : r.text}`; };
// Rules read from the game code (2026-11-10 정보추출, r:f-… nodes) are developer-only unless the build opened them
// (facts-source.mjs OPEN_RULES: general rules that name no monster, spawn, chest or drop). The hand-written rules
// (rules.json) stay open to every character as before.
export const ruleKeys = (g, view) => Object.keys(g.nodes).filter((k) => k.startsWith('r:') && !(view && g.nodes[k].facts && !g.nodes[k].open));
const RULE_BUNDLE_KO = { damage: '피해 계산', tile: '환경·타일', farm: '농사·생물', item: '아이템 사용', base: '설치물·기지' };

const rulesOf = (g, k) => inE(g, k, 'rule_about').map((e) => `규칙 ${e[1]}: ${ruleLine(g, e[1])}`);

// Rules matching the words of text (any word, in topics, text or id), most matched words first. No text or no hit:
// the list of rules (id and first topics) so the asker can pick.
// Rules whose topics include the word exactly ('강화' -> gear-reinforce): for a how/uses target that is a rule word.
// '장비 강화': each word but the generic ones ('장비', '효과' …) counts.
// (the hand-written rules only: the extracted ones have their title's words as topics and are found by the rule query)
export function rulesForWord(g, text, view) {
  const ws = norm(text).split(' ').filter((w) => w && !STOP_WORDS.has(w));
  if (!ws.length) return [];
  return ruleKeys(g, view).filter((k) => !g.nodes[k].facts && (g.nodes[k].topics || []).some((t) => ws.includes(t.toLowerCase())));
}

export function rule(g, text, view, { compactMiss = false } = {}) {
  const ks = ruleKeys(g, view);
  if (!ks.length) return ['(규칙 자료 없음 — rules.json으로 그래프를 다시 만들어야 함)'];
  const index = () => {
    const hand = ks.filter((k) => !g.nodes[k].facts), ext = ks.filter((k) => g.nodes[k].facts);
    const out = [`규칙 ${ks.length}개(낱말로 찾기, 예: 스폰·기지·벽·문·코어): ${hand.map((k) => `${k.slice(2)}(${(g.nodes[k].topics || []).slice(0, 3).join('·')})`).join(', ')}`];
    if (ext.length) {
      out.push(`게임 코드에서 읽은 규칙 ${ext.length}개(제목의 낱말로 찾기, 예: 방어력·회피·배고픔·밟고·제작 시간·자라는 시간):`);
      for (const [b, ko] of Object.entries(RULE_BUNDLE_KO)) {
        const l = ext.filter((k) => g.nodes[k].facts === b && !k.startsWith('r:f-effect-'));
        if (l.length) out.push(`${ko} ${l.length}개: ${l.map((k) => g.nodes[k].title).join(' · ')}`);
      }
      const fx = ext.filter((k) => k.startsWith('r:f-effect-'));
      if (fx.length) out.push(`효과 값의 단위 ${fx.length}개: f-effect-<효과 종류 이름> (${fx.slice(0, 8).map((k) => k.slice('r:f-effect-'.length)).join('·')} …)`);
    }
    return out;
  };
  const r = g.nodes[`r:${String(text || '').trim()}`] && ks.includes(`r:${String(text).trim()}`) ? [`r:${String(text).trim()}`] : null;
  if (r) return [`${r[0]} ${ruleLine(g, r[0], view)}`];
  const words = String(text || '').toLowerCase().split(/[\s,·/]+/).filter((w) => w.length >= 1);
  if (!words.length) return index();
  const scored = ks.map((k) => {
    const n = g.nodes[k], topics = (n.topics || []).map((t) => t.toLowerCase()), body = `${n.id} ${view && n.facts ? n.pub : n.text}`.toLowerCase();
    let s = 0;
    for (const w of words) { if (topics.some((t) => t === w)) s += 3; else if (topics.some((t) => t.includes(w) || w.includes(t))) s += 2; else if (body.includes(w)) s += 1; }
    return [k, s];
  }).filter(([, s]) => s > 0).sort((a, b) => b[1] - a[1]);
  if (!scored.length) return compactMiss ? [] : [`'${text}': 맞는 규칙 없음`, ...index()];
  return scored.map(([k]) => `${k} ${ruleLine(g, k, view)}`);
}

// Cooked dishes (2026-11-12 기억정비). The game data has no ingredient list for a dish: what comes out of a cooking
// station depends on the two ingredients put in, and the station's recipe list only shows the plain soup. What the
// data does say: a cooked dish (name Cooked…, food) is made at a station of crafting type Cooking, and a rare/epic
// dish is the higher tier of its plain dish (cookedFoodVersions). A station not open to the view is not named.
function cookedDish(g, k) {
  const n = g.nodes[k];
  return !!n && /^Cooked/.test(n.name || '') && (n.role || []).includes('food');
}
function cookingLines(g, k, view) {
  const pots = Object.keys(g.nodes).filter((s) => s.startsWith('o:') && g.nodes[s].facts?.base?.crafting?.type?.name === 'Cooking');
  const seen = pots.filter((s) => !view || view.open.has(s));
  const lines = [`요리: ${seen.length ? seen.map((s) => nameOf(g, s)).join(', ') : '요리 제작대(아직 본 적 없음)'}에 재료 둘을 넣어 만듦. 어떤 재료로 이 요리가 나오는지는 게임 자료에 없음(넣은 재료에 따라 정해짐)`];
  const base = Object.entries(g.nodes).find(([, m]) => { const v = m.facts?.item?.cookedFoodVersions; return v && Object.values(v).some((x) => `o:${x?.id}` === k); });
  if (base && base[0] !== k) {
    const tier = Object.entries(base[1].facts.item.cookedFoodVersions).find(([, x]) => `o:${x?.id}` === k)?.[0];
    lines.push(`${nameOf(g, base[0])}의 ${tier === 'epic' ? '에픽' : '희귀'} 등급(같은 요리의 높은 등급: 효과 값이 더 큼)`);
  }
  return lines;
}

export function how(g, k, view) {
  const lines = [], n = g.nodes[k];
  if (view && !view.open.has(k)) return ['(이 캐릭터에게 열리지 않음)'];
  const st = stats(g, k, view);
  if (st) lines.push(st);
  lines.push(...gearDetail(g, k, view).filter((l) => l.startsWith('부화') || l.startsWith('세트')));
  if (n?.type === 'Creature') lines.push(...factLines(g, k, view));   // a monster's numbers with either question
  const at = where(g, k, view);
  if (at.length) lines.push(`만드는 곳: ${at.join(', ')} / 재료: ${mats(g, k, view).join(', ') || '(없음)'}`);
  else if (outE(g, k, 'crafted_at').length || outE(g, k, 'hand_craft').length) lines.push('만드는 곳: (아직 본 적 없는 제작대)');
  const mine = outE(g, k, 'mineable_by').filter((e) => visible(view, e)).map((e) => `${nameOf(g, e[2])} 약 ${e[3].hits}타`);
  if (mine.length) lines.push(`캐는 도구(계산): ${mine.join(', ')}`);
  for (const e of inE(g, k, 'tile_is').filter((e) => visible(view, e))) lines.push(`타일: ${g.nodes[e[1]]?.name || e[1]}`);
  if (!view) {
    const srcs = inE(g, k, 'loot_item').map((e) => {
      const users = inE(g, e[1], 'uses_loot').map((u) => nameOf(g, u[1]));
      return `${g.nodes[e[1]]?.name || e[1]}${users.length ? `(${users.slice(0, 4).join(', ')}${users.length > 4 ? ' …' : ''})` : ''} w${e[3].w} ×${e[3].min}~${e[3].max}`;
    });
    if (srcs.length) lines.push(`드롭 표: ${srcs.slice(0, 12).join(' / ')}${srcs.length > 12 ? ` … 외 ${srcs.length - 12}` : ''}`);
    const sp = outE(g, k, 'spawns_in').map((e) => `${g.nodes[e[2]]?.name}(${e[3].kind})`);
    if (sp.length) lines.push(`나오는 곳: ${[...new Set(sp)].join(', ')}`);
  } else {
    const got = view.drops.filter(([, i]) => i === k).map(([s]) => (s === 'o:-1' ? '큰 뿌리' : nameOf(g, s)));
    if (got.length) lines.push(`겪은 드롭: ${got.join(', ')}에서 나옴`);
  }
  if (!lines.length && n && cookedDish(g, k)) lines.push(...cookingLines(g, k, view));
  if (!lines.length) {
    lines.push(n ? '(아는 얻는 법 없음)' : '(그래프에 없음)');
    // nothing known of how to get it: the game's own description (as uses gives it) often says where it comes from
    if (view && n?.desc) lines.push(`설명: ${n.desc}`);
  }
  lines.push(...rulesOf(g, k));
  return lines;
}

export function uses(g, k, view) {
  const lines = [];
  if (view && !view.open.has(k)) return ['(이 캐릭터에게 열리지 않음)'];
  const st = stats(g, k, view);
  if (st) lines.push(st);
  const as = outE(g, k, 'ingredient').filter((e) => visible(view, e))
    .map((e) => `${nameOf(g, e[2])} ×${e[3].n} 필요 @${where(g, e[2], view).join('/') || '?'}`);
  if (as.length) lines.push(`재료로 쓰임(${as.length}): ${as.join(' / ')}`);
  lines.push(...gearDetail(g, k, view));
  const eat = effects(g, k, view, 'eat');
  if (eat.length) lines.push(`먹으면: ${eat.join(', ')}`);
  lines.push(...factLines(g, k, view));   // game facts of this object (2026-11-10 정보추출)
  const mines = inE(g, k, 'mineable_by').filter((e) => visible(view, e)).map((e) => `${nameOf(g, e[1])} 약 ${e[3].hits}타`);
  if (mines.length) lines.push(`캘 수 있는 벽(계산): ${mines.join(', ')}`);
  const rec = inE(g, k, 'crafted_at');
  if (rec.length) lines.push(`제작대: 레시피 ${rec.filter((e) => visible(view, e)).length}개 (station 명령으로 목록)`);
  if (!view) {
    for (const e of outE(g, k, 'uses_loot')) {
      const items = outE(g, e[2], 'loot_item').map((x) => `${nameOf(g, x[2])} w${x[3]?.w ?? '?'}`);
      lines.push(`떨구는 드롭 표 ${g.nodes[e[2]]?.name || e[2]}: ${items.slice(0, 10).join(', ') || '(비어 있음)'}${items.length > 10 ? ' …' : ''}`);
    }
  } else {
    const gave = view.drops.filter(([s]) => s === k).map(([, i]) => nameOf(g, i));
    if (gave.length) lines.push(`겪은 드롭: ${gave.join(', ')}`);
    else if (outE(g, k, 'uses_loot').length) lines.push('무언가를 떨굼(겪은 것 없음)');
  }
  if (!lines.length) lines.push(g.nodes[k] ? '(아는 쓰임 없음)' : '(그래프에 없음)');
  lines.push(...rulesOf(g, k));
  return lines;
}

export function station(g, k, view) {
  const hand = k === 'o:6000';   // the player itself: hand recipes (always shown, like the inventory crafting screen)
  if (view && !hand && !view.stations.has(k)) {
    if (!view.open.has(k)) return ['(이 캐릭터에게 열리지 않음)'];
    if (inE(g, k, 'crafted_at').length) return ['(본 적 없는 제작대라 목록을 모름)'];   // it has a recipe list, not seen yet
    // nothing is made here at all (game data), which is not "not seen yet". A facility (repair station, upgrade
    // station, chest, extractor …): say so, with what it is for (uses) and how it is made (how). Anything else is
    // no station.
    if (!isFacility(g, k)) return ['(제작대가 아님: 여기서 만드는 레시피 목록이 없음 — 쓰임은 uses, 얻는 법은 how로 봄)'];
    const empty = /^\((아는 쓰임 없음|아는 얻는 법 없음)\)$/, isRule = (l) => l.startsWith('규칙 ');
    const u = uses(g, k, view).filter((l) => !empty.test(l)), h = how(g, k, view).filter((l) => !empty.test(l) && !u.includes(l));
    return ['(여기서 만드는 레시피 목록이 없는 시설 — 제작대가 아님. 아래는 이 시설의 설명·쓰임과 만드는 법)', ...u.filter((l) => !isRule(l)), ...h.filter((l) => !isRule(l)), ...u.filter(isRule)];
  }
  const rec = inE(g, k, hand ? 'hand_craft' : 'crafted_at').filter((e) => visible(view, e));
  if (!rec.length) return ['(레시피 없음 — 뽑기 전이면 레시피 데이터가 아직 없음)'];
  return rec.map((e) => `${nameOf(g, e[1])}${e[3].n > 1 ? ` ×${e[3].n}` : ''}: ${mats(g, e[1], view).join(', ') || '(재료 없음)'}`)
    .concat(factLines(g, k, view).filter((l) => l.startsWith('제작이 열리는 조건')));   // recipes open only on a condition (seen station)
}

// ---------------------------------------------------------------- command line

function parseArgs(a) {
  const o = { _: [] };
  for (let i = 0; i < a.length; i++) if (a[i].startsWith('--')) o[a[i].slice(2)] = a[i + 1] && !a[i + 1].startsWith('--') ? a[++i] : true; else o._.push(a[i]);
  return o;
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const [cmd, ...rest] = args._;
  const q = rest.join(' ');
  if (cmd === 'prefill') {
    if (!args.as) throw new Error('prefill needs --as <member>');
    const p = knownPath(args.as, args.world);
    const known = prefillFromMemory(readJson(p.memory));
    const out = args.out || path.join(HERE, 'data', 'known', p.world, args.as, 'known.json');   // never into the game folder
    fs.mkdirSync(path.dirname(out), { recursive: true });
    fs.writeFileSync(out, JSON.stringify(known));
    console.log(`prefill ${args.as} (${p.world}) from ${p.memory}: seen ${known.seenId.length}, held ${known.heldId.length}, drops ${known.dropSrc.length} -> ${out}`);
    return;
  }
  if (!['uses', 'how', 'station', 'find', 'rule'].includes(cmd) || (!q && cmd !== 'rule')) {
    console.log('usage: node kg.mjs uses|how|station|find <name|id|text> [--as <member> [--world <id>] | --known <file>] [--json]\n       node kg.mjs rule [words|rule id]   (game rules; open to every character)\n       node kg.mjs prefill --as <member> [--world <id>] [--out <file>]');
    process.exit(1);
  }
  const g = loadGraph(args.data);
  let view = null, who = '전체(개발자)';
  if (args.known || args.as) {
    let file = args.known;
    if (!file) {
      const p = knownPath(args.as, args.world);
      file = fs.existsSync(p.file) ? p.file : path.join(HERE, 'data', 'known', p.world, args.as, 'known.json');
    }
    if (!fs.existsSync(file)) throw new Error(`no known.json for ${args.as}: ${file} (run prefill first, or play with the mod)`);
    view = openView(g, readJson(file));
    who = `${args.as || 'known'} 시점 (열린 물체 ${view.open.size}, 본 제작대 ${view.stations.size}, 보이는 레시피 ${view.recipes.size}; ${file})`;
  }
  let out;
  if (cmd === 'rule') out = rule(g, q, view);   // rules are open to every character, except the unverified extracted ones
  else if (cmd === 'find') out = search(g, q, view).lines;
  else if (cmd !== 'station' && namedSet(g, q, view)) out = [setLine(g, namedSet(g, q, view), view)];
  else {
    const k = resolve(g, q, view);
    if (!k) { const c = find(g, q, view).slice(0, 10); out = [`'${q}'를 하나로 정하지 못함${c.length ? `: ${c.map((x) => nameOf(g, x)).join(', ')}` : ' (없거나 열리지 않음)'}`]; }
    else out = [`${nameOf(g, k)} [${k}]`, ...({ uses, how, station }[cmd])(g, k, view).map((l) => `  ${l}`)];
  }
  if (args.json) console.log(JSON.stringify({ who, cmd, q, lines: out }));
  else { console.log(`# ${who} · 게임 빌드 ${g.game.steamBuildId}${g.sources.dump ? (g.sources.dump.fake ? ' · 가짜 뽑기 데이터' : '') : ' · 뽑기 전(Conf만)'}`); for (const l of out) console.log(l); }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) main().catch((e) => { console.error(e.message); process.exit(1); });
