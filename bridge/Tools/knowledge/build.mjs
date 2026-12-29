// build.mjs — builds the game knowledge graph (graph.json) from the game's own data only.
// Design: work/2026-11/2026-11-04-게임-지식그래프/2-설계.md (session 코어키퍼-AI-캐릭터).
//
// Sources:
//   - Conf JSON in the install (names/IDs, loot tables, spawns) — readable without the game.
//   - dump.json from the mod's test command "/ai kgdump" (recipes, stations, stats, effects, tiles, Korean names).
//     Without a dump the graph has only the Conf part and says so in "unresolved".
//   - rules.json next to this file (in git): hand-written game rules with their level and sources.
//   - resources.assets in the install (assets.mjs, read only): tooltip texts and units, set bonuses, descriptions,
//     when the dump does not have them (equipment, 2026-11-09 장비지식-보강).
//   - the game-fact extraction bundles (facts-source.mjs, 2026-11-10 정보추출): monster attacks, special attacks,
//     behaviour, tiles, farming, item use, base objects, damage rules. Given with --facts, cached per build.
// Data: Tools/knowledge/data/<steam buildid>/{conf/, dump.json, graph.json}, data/current.txt. Not in git.
//
// Usage: node build.mjs [--dump <knowledge-dump.json>] [--gear <gear.json>] [--facts <folder>[;<folder>…]]
//                      [--facts-source <게임원본-상호작용 folder>] [--game <install dir>] [--data <data root>] [--assets]
//   --dump copies the file into data/<buildid>/dump.json first (refused if older than the installed build).
//   --facts: folders holding the extraction bundles (2026-11-10-정보추출 and 2026-11-10-몬스터공격값; several with
//     ';' or by repeating the flag). Copied into data/<buildid>/facts/ and reused by later builds.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { readAssets } from './assets.mjs';
import { readFacts, cacheFacts, loadFacts, verifyFacts, attachFacts } from './facts-source.mjs';
import { isMiningToolNode } from './mining-tools.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const args = parseArgs(process.argv.slice(2));
const GAME = args.game || 'C:/Program Files (x86)/Steam/steamapps/common/Core Keeper';
const MANIFEST = path.join(GAME, '..', '..', 'appmanifest_1621690.acf');
const CONF = path.join(GAME, 'CoreKeeper_Data/StreamingAssets/Conf');
const DATA = args.data || path.join(HERE, 'data');

const TT_WALL = 35, TT_ORE = 129;
const PLAYER = 6000;               // ObjectID.Player: its recipe list is the hand-craft list
const COND_MINING = 9;             // ConditionID.MiningIncrease (equipped pick bonus) — to confirm after the real dump
const BASE_MINING = 20;            // Constants.playerBaseMiningDamage (same estimate as the mod's AIWallData)

function parseArgs(a) {
  const o = {};
  for (let i = 0; i < a.length; i++) if (a[i].startsWith('--')) {
    const k = a[i].slice(2), v = a[i + 1] && !a[i + 1].startsWith('--') ? a[++i] : true;
    o[k] = k === 'facts' && typeof o[k] === 'string' && typeof v === 'string' ? `${o[k]};${v}` : v;   // --facts may repeat
  }
  return o;
}
const readText = (f) => fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '');
// The dump wrote float.PositiveInfinity as bare Infinity (e.g. a condition with no time limit) before the writer
// emitted null; read such dumps too: bare Infinity / -Infinity / NaN outside strings become null.
const readJson = (f) => JSON.parse(readText(f).replace(/(?<=[\[,:]\s*)-?(?:Infinity|NaN)(?=\s*[\],}])/g, 'null'));
// Conf/ID/*.json are not standard JSON (no commas): one "Name": number per line.
function readIdFile(f) {
  const byName = {}, byId = {};
  for (const line of readText(f).split(/\r?\n/)) {
    const m = line.match(/^\s*"([^"]+)"\s*:\s*(-?\d+)/);
    if (m) { byName[m[1]] = +m[2]; if (!(m[2] in byId)) byId[m[2]] = m[1]; }
  }
  return { byName, byId };
}
function manifest() {
  if (args.build) {
    const b = String(args.build);
    const cachedAssets = path.join(DATA, b, 'assets.json');
    const cachedDump = path.join(DATA, b, 'dump.json');
    const lastUpdated = fs.existsSync(cachedAssets) ? (readJson(cachedAssets).lastUpdated || 0)
      : fs.existsSync(cachedDump) ? (readJson(cachedDump).time || 0) : 0;
    return { buildid: b, lastUpdated };
  }
  const t = readText(MANIFEST);
  const get = (k) => (t.match(new RegExp(`"${k}"\\s+"([^"]*)"`)) || [])[1];
  return { buildid: get('buildid'), lastUpdated: +get('LastUpdated') };
}
function copyDir(from, to) {
  fs.mkdirSync(to, { recursive: true });
  for (const e of fs.readdirSync(from, { withFileTypes: true })) {
    const a = path.join(from, e.name), b = path.join(to, e.name);
    if (e.isDirectory()) copyDir(a, b); else fs.copyFileSync(a, b);
  }
}
function listJson(dir) {
  const out = [];
  if (!fs.existsSync(dir)) return out;
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) out.push(...listJson(p)); else if (e.name.endsWith('.json')) out.push(p);
  }
  return out;
}

const { buildid, lastUpdated } = manifest();
const dir = path.join(DATA, buildid);
fs.mkdirSync(dir, { recursive: true });
const confDir = path.join(dir, 'conf');
if (!fs.existsSync(confDir)) { for (const d of ['ID', 'Loot', 'Spawn']) copyDir(path.join(CONF, d), path.join(confDir, d)); console.log(`conf copied for build ${buildid}`); }
const prev = fs.existsSync(path.join(DATA, 'current.txt')) ? readText(path.join(DATA, 'current.txt')).trim() : null;
if (prev && prev !== buildid) console.log(`game build changed ${prev} -> ${buildid}: new folder, old one kept`);

const dumpFile = path.join(dir, 'dump.json');
const gearFile = path.join(dir, 'gear.json');
if (args.gear) {
  const extra = readJson(args.gear);
  if (extra.build !== +buildid) throw new Error(`gear extraction build ${extra.build} differs from install ${buildid}`);
  fs.copyFileSync(args.gear, gearFile);
}
const gear = fs.existsSync(gearFile) ? readJson(gearFile) : null;
if (gear && gear.build !== +buildid) throw new Error('cached gear extraction belongs to another build');
if (args.dump) {
  const d = readJson(args.dump);
  if (!(d.time >= lastUpdated)) { console.error(`dump ${args.dump} is older than the installed build (dump ${d.time} < build ${lastUpdated}): run /ai kgdump again`); process.exit(2); }
  fs.copyFileSync(args.dump, dumpFile);
  console.log(`dump copied: ${args.dump} -> ${dumpFile}`);
}
// game-fact extraction bundles (2026-11-10 정보추출): checked against this build, then cached like gear.json
const factsSource = typeof args['facts-source'] === 'string' ? args['facts-source'] : gear?.sources?.root;
let factsCheck = null;
if (typeof args.facts === 'string') {
  const given = readFacts(args.facts.split(/[;,]/).map((x) => x.trim()).filter(Boolean));
  if (!given.length) throw new Error(`no facts bundle found under ${args.facts}`);
  factsCheck = verifyFacts(given, { buildid, dumpFile, sourceRoot: factsSource });
  cacheFacts(given, dir, buildid);
  console.log(`facts cached: ${given.map((b) => b.name).join(', ')} -> ${path.join(dir, 'facts')}`);
}
const facts = loadFacts(dir, buildid);
if (facts && !factsCheck) factsCheck = verifyFacts(facts, { buildid, dumpFile, sourceRoot: factsSource });

// ---------------------------------------------------------------- graph
const ids = Object.fromEntries(['ObjectID', 'LootTableID', 'Biome', 'ConditionID', 'PugTilemap.Tileset', 'PugTilemap.TileType']
  .map((n) => [n, readIdFile(path.join(confDir, 'ID', `${n}.json`))]));
const nodes = {}, edges = [], unresolved = [];
const node = (k, v) => (nodes[k] = Object.assign(nodes[k] || {}, v));
const edge = (t, a, b, attrs) => edges.push(attrs ? [t, a, b, attrs] : [t, a, b]);

for (const [name, id] of Object.entries(ids.ObjectID.byName)) if (id > 0 && ids.ObjectID.byId[id] === name) node(`o:${id}`, { id, name });
for (const [name, id] of Object.entries(ids.LootTableID.byName)) node(`l:${id}`, { id, name });
for (const [name, id] of Object.entries(ids.Biome.byName)) node(`b:${id}`, { id, name });
for (const [name, id] of Object.entries(ids.ConditionID.byName)) if (id > 0) node(`c:${id}`, { id, name });

// loot tables (file name is not the ID; the lootTableID field is)
let lootFiles = 0;
for (const f of listJson(path.join(confDir, 'Loot'))) {
  const t = readJson(f); lootFiles++;
  const l = `l:${t.lootTableID}`;
  node(l, { uniqueDrops: t.uniqueDrops, file: path.basename(f) });
  for (const x of t.loots || []) {
    const a = { w: +x.weight.toFixed(4), min: x.amount?.min, max: x.amount?.max };
    if (x.isOneOfGuaranteedToDrop) a.guaranteed = true;
    if (x.onlyDropsInBiome) a.biome = x.onlyDropsInBiome;
    edge('loot_item', l, `o:${x.objectID}`, a);
  }
}
// spawns (initial per biome folder, respawn)
let spawnFiles = 0;
for (const kind of ['Initial', 'Respawn']) {
  for (const f of listJson(path.join(confDir, 'Spawn', kind))) {
    const s = readJson(f); spawnFiles++;
    const c = s.spawnCheck || {};
    for (const x of s.spawns || []) {
      if (!x.objectID) continue;
      edge('spawns_in', `o:${x.objectID}`, `b:${c.biome ?? 0}`, { kind: kind.toLowerCase(), chance: +(c.spawnChance ?? 0).toPrecision(3), tilesets: c.tilesets || [] });
    }
  }
}

// dump part
let dump = null;
if (fs.existsSync(dumpFile)) {
  dump = readJson(dumpFile);
  if (!(dump.time >= lastUpdated)) { console.warn(`dump.json is older than the installed build; using Conf only (run /ai kgdump again)`); dump = null; }
}
const roleOf = (o) => {
  const r = new Set(), t = o.type || '';
  if (/^(MeleeWeapon|RangeWeapon|SummoningWeapon|ThrowingWeapon|BeamWeapon)$/.test(t)) r.add('weapon');
  if (/^(Shovel|Hoe|MiningPick|FishingRod|BugNet|Sledge|RoofingTool|DrillTool|WaterCan|Bucket|Seeder|PaintTool)$/.test(t)) r.add('tool');
  if (/^(Helm|BreastArmor|PantsArmor|Necklace|Ring|Offhand|Bag|Lantern|Pouch)$/.test(t)) r.add('armor');
  if (t === 'Eatable') r.add('food');
  if (t === 'PlaceablePrefab') r.add('placeable');
  if (/^(Creature|Critter|Pet)$/.test(t)) r.add('creature');
  if (t === 'NonUsable' || t === 'UniqueCraftingComponent') r.add('material');
  if (o.id !== PLAYER && o.canCraft?.length) r.add('station');
  if (o.tt === TT_WALL) r.add('wall');
  if (o.tt === TT_ORE) r.add('ore');
  return [...r];
};
// Equipment slot of an object, named by the game's item category (ItemCategory/<slot>: the crafting filter's text).
// Weapons by the tooltip's damage kind: magic, ranged, else melee; summoning and throwing by type.
const SLOT_OF_TYPE = { Helm: 'Equipment_Helm', BreastArmor: 'Equipment_BreastArmor', PantsArmor: 'Equipment_PantsArmor', Necklace: 'Equipment_Necklace',
  Ring: 'Equipment_Ring', Offhand: 'Equipment_Offhand', Bag: 'Equipment_Bag', Lantern: 'Equipment_Lantern', Pouch: 'Equipment_Pouch',
  SummoningWeapon: 'Weapon_Summoning', ThrowingWeapon: 'Weapon_Explosives', Pet: 'Creature_Pet' };
function slotOf(o) {
  if (SLOT_OF_TYPE[o.type]) return SLOT_OF_TYPE[o.type];
  // a beam is not swung: a non-magic BeamWeapon (소멸 광선, 스톰브링어) is a ranged weapon even when its damage counts as melee
  if (o.type === 'BeamWeapon') return o.wMagic ? 'Weapon_Magic' : 'Weapon_Ranged';
  if (/^(MeleeWeapon|RangeWeapon)$/.test(o.type)) return o.wMagic ? 'Weapon_Magic' : o.wRange ? 'Weapon_Ranged' : 'Weapon_Melee';
  return null;
}
let levelMax = null;
if (dump) {
  for (const o of dump.objects || []) {
    const k = `o:${o.id}`;
    if (o.var && o.var !== 0) { const n = node(k, {}); (n.variations ||= []).push(o.var); continue; }   // v1: variation 0 is the node
    node(k, {
      id: o.id, name: nodes[k]?.name || ids.ObjectID.byId[o.id] || String(o.id), type: o.type, role: roleOf(o),
      ko: o.ko || undefined, en: o.en || undefined, rarity: o.rarity, sell: o.sell, stack: o.stack,
      hp: o.hp, red: o.red, wdmg: o.wdmg, dur: o.dur, craftTime: o.craftTime,
      // weapon (damage from the level entity, like the item tooltip): default-level damage, level index, damage per
      // level, ranged/magic, cooldown (null = the tooltip default: 0.6 s for a ranged weapon, else 0.4 s)
      lv: o.lv, wdmgLv: o.wdmgLv, wRange: o.wRange, wMagic: o.wMagic, rangeWeapon: o.rangeWeapon, cd: o.cd,
      // creature attacks and movement speed
      atk: o.atk, speed: o.speed,
    });
    if ((o.wRange !== undefined || o.wMagic !== undefined) && !(o.wdmg > 0)) unresolved.push([k, 'weapon without damage']);
    if (!o.ko) unresolved.push([k, 'no Korean name']);
    if (o.noPrefab) unresolved.push([k, 'prefab not found']);
    for (const [m, n] of o.req || []) edge('ingredient', `o:${m}`, k, { n });
    for (const [r, n] of o.canCraft || []) {
      if (o.id === PLAYER) edge('hand_craft', `o:${r}`, 'o:6000', { n });
      else edge('crafted_at', `o:${r}`, k, { n });
    }
    const loot = o.dropLoot || o.loot;
    if (loot) edge('uses_loot', k, `l:${loot}`);
    if (o.tt) { const t = `t:${o.ts}:${o.tt}`; node(t, { ts: o.ts, tt: o.tt, name: `${ids['PugTilemap.Tileset'].byId[o.ts] || o.ts}:${ids['PugTilemap.TileType'].byId[o.tt] || o.tt}` }); edge('tile_is', t, k); }
    for (const [c, v, d] of o.eat || []) if (c > 0) edge('gives', k, `c:${c}`, { when: 'eat', v, d });
    for (const [c, v] of o.equip || []) if (c > 0) edge('gives', k, `c:${c}`, { when: 'equip', v });
    // equipment (tooltip data): slot, per-level equip conditions (upgrade), bag/pouch slots, pet type, description
    const n = nodes[k];
    const slot = slotOf(o);
    if (slot) { n.slot = slot; edge('in_slot', k, `s:${slot}`); }
    if (o.eqLv?.some((l) => l.length)) n.eqLv = o.eqLv;
    if (o.inv) n.inv = { size: o.inv[0], next: o.inv[1], pouch: !!o.inv[2], tags: o.invTags || undefined };
    if (o.invLv?.some((x) => x > 0)) n.invLv = o.invLv;
    if (o.pet != null) { n.pet = String(o.pet); if (o.petTal?.length) n.petTal = o.petTal; }
    if (o.cast != null) n.cast = o.cast;
    if (o.comps) n.comps = o.comps;
    if (o.descKo) n.desc = o.descKo;
  }
  if (dump.levelMax) levelMax = dump.levelMax;
  // derived: which mining tool can mine which wall (estimate, like the mod's tunnel planner); worn gear with a mining bonus is no tool
  const tools = edges.filter((e) => e[0] === 'gives' && e[3].when === 'equip' && e[2] === `c:${COND_MINING}` && e[3].v > 0 && isMiningToolNode(nodes[e[1]])).map((e) => [e[1], e[3].v]);
  for (const [wk, w] of Object.entries(nodes)) {
    if (!wk.startsWith('o:') || !(w.role || []).includes('wall') || !w.hp) continue;
    for (const [tk, bonus] of tools) {
      const dmg = BASE_MINING + bonus - (w.red || 0);
      if (dmg > 0) edge('mineable_by', wk, tk, { hits: Math.ceil(w.hp / dmg), derived: 'hp/(20+MiningIncrease-red)' });
    }
  }
  for (const e of dump.errors || []) unresolved.push(['dump', e]);
} else {
  unresolved.push(['dump', 'not dumped yet: recipes, stations, stats, effects, tiles and Korean names are missing (/ai kgdump after the in-game tests)']);
}

// ---------------------------------------------------------------- equipment knowledge (2026-11-09 장비지식-보강)
// What the item tooltip shows about equipment: effect texts and units (ConditionsTable + Conditions/* texts), the slot
// (ItemCategory/* text), set bonuses (SetBonusesTable), item descriptions. From the runtime dump when it has them,
// else from the install's resources.assets (assets.mjs, cached as data/<build>/assets.json).
let assets = null;
const assetsFile = path.join(dir, 'assets.json');
if (fs.existsSync(assetsFile) && !args.assets) assets = readJson(assetsFile);
if (!assets || !assets.petTalents) {
  const res = path.join(GAME, 'CoreKeeper_Data', 'resources.assets');
  if (fs.existsSync(res)) {
    assets = readAssets(res, { objectIds: new Set(Object.values(ids.ObjectID.byName)) });
    assets.lastUpdated = lastUpdated;
    fs.writeFileSync(assetsFile, JSON.stringify(assets));
    console.log(`assets read from ${res}: terms ${Object.keys(assets.terms).length}, conditions ${Object.keys(assets.conds).length}, sets ${assets.sets.length}${assets.errors.length ? `, errors ${assets.errors.join('; ')}` : ''}`);
  } else unresolved.push(['assets', `resources.assets not found (${res}): effect texts, units and set bonuses only from a dump`]);
}
for (const e of assets?.errors || []) unresolved.push(['assets', e]);
const term = (k) => assets?.terms?.[k] || null;   // [en, ko]

// conditions: tooltip flags and text ("Conditions/<description id>", {0} = the value)
const condById = {};
// (ko: the item tooltip's text, by the shared description; koOwn: the condition's own text, which set bonus lines show)
if (dump?.conds?.length) for (const [id, effect, neg, dec, noSign, hide, same, uniq, dev, ko, en, koOwn] of dump.conds) condById[id] = { effect, neg, dec, noSign, hide, same, uniq, dev, ko, en, koOwn, src: 'dump' };
else for (const [id, f] of Object.entries(assets?.conds || {})) {
  const descName = ids.ConditionID.byId[f.same || id];
  const t = descName ? term(`Conditions/${descName}`) : null;
  const own = f.same && ids.ConditionID.byId[id] ? term(`Conditions/${ids.ConditionID.byId[id]}`) : null;
  condById[id] = { effect: f.effect, neg: f.neg, dec: f.dec, noSign: f.noSign, hide: f.hide, same: f.same, uniq: f.uniq, dev: f.dev, ko: t?.[1], en: t?.[0], koOwn: own?.[1], src: 'assets' };
}
for (const [id, c] of Object.entries(condById)) {
  if (!nodes[`c:${id}`]) continue;
  const n = node(`c:${id}`, { ko: c.ko || undefined, en: c.en || undefined, koOwn: c.koOwn && c.koOwn !== c.ko ? c.koOwn : undefined, dec: c.dec ? 1 : undefined, dev: c.dev ? 1 : undefined,
    noSign: c.noSign ? 1 : undefined, hide: c.hide ? 1 : undefined, same: c.same || undefined, neg: c.neg ? 1 : undefined, uniq: c.uniq ? 1 : undefined, effect: c.effect });
  if (!n.ko) unresolved.push([`c:${id}`, 'no effect text']);
}
const usedConds = new Set(edges.filter((e) => e[0] === 'gives').map((e) => e[2]));
const noFlags = [...usedConds].filter((c) => !condById[c.slice(2)]);
for (const c of noFlags) unresolved.push([c, 'no tooltip flags (unit unknown)']);
if (noFlags.length) console.warn(`effects on items without tooltip flags (unit unknown): ${noFlags.length} (${noFlags.slice(0, 10).join(', ')})`);

// slots
const slotsUsed = new Set(Object.values(nodes).map((n) => n.slot).filter(Boolean));
for (const s of slotsUsed) { const t = term(`ItemCategory/${s}`); node(`s:${s}`, { name: s, ko: t?.[1] || undefined, en: t?.[0] || undefined }); }

// item descriptions (tooltip text) when the dump has none
for (const [k, n] of Object.entries(nodes)) {
  if (!k.startsWith('o:') || n.desc || !n.slot && !/Egg/.test(n.name || '')) continue;
  const t = term(`Items/${n.name}Desc`);
  if (t?.[1]) n.desc = t[1];
}

// set bonuses: set:<id> node, set_piece item -> set, set_bonus set -> condition {n: pieces needed, v, d}
const setList = dump?.sets?.length
  ? dump.sets.map(([id, name, area, rarity, pieces, bonus]) => ({ id, name, area, rarity, pieces, bonus, src: 'dump' }))
  : (assets?.sets || []).map((s) => ({ ...s, src: 'assets' }));
const commonPrefix = (names) => {
  if (!names.length) return '';
  let p = names[0];
  for (const x of names) while (p && !x.startsWith(p)) p = p.slice(0, -1);
  return p.replace(/[\s(]+$/, '').trim();
};
for (const s of setList) {
  const pieceKeys = s.pieces.map((p) => `o:${p}`).filter((k) => nodes[k]);
  const ko = commonPrefix(pieceKeys.map((k) => nodes[k].ko || '').filter(Boolean));
  node(`set:${s.id}`, { id: s.id, name: s.name || null, ko: ko.length >= 2 ? ko : undefined, area: s.area, rarity: s.rarity, src: s.src });
  for (const k of pieceKeys) edge('set_piece', k, `set:${s.id}`);
  if (pieceKeys.length < s.pieces.length) unresolved.push([`set:${s.id}`, `pieces not in the graph: ${s.pieces.filter((p) => !nodes[`o:${p}`]).join(',')}`]);
  for (const [req, c, v, d] of s.bonus) edge('set_bonus', `set:${s.id}`, `c:${c}`, d ? { n: req, v, d } : { n: req, v });
}

// pet talents (dump: names of the PetTalent enum) -> pt:<name> with the game's text (PetTalents/<name>)
for (const n of Object.values(nodes)) for (const t of n.petTal || []) if (!nodes[`pt:${t}`]) node(`pt:${t}`, { name: t, ko: term(`PetTalents/${t}`)?.[1] || undefined });

// PetInfosTable values are the baseline talent effect; actual pet buffs can multiply them at runtime.
if (gear) {
  for (const t of assets?.petTalents || []) {
    const name = gear.talents[t.id];
    if (!name) { unresolved.push(['petTalents', `unknown enum ${t.id}`]); continue; }
    node(`pt:${name}`, { id: t.id, name, condition: `c:${t.c}`, value: t.v, buffValue: t.buff, overrides: t.overrides, src: 'PetInfosTable' });
  }
  for (const [k, n] of Object.entries(nodes)) {
    if (!k.startsWith('o:')) continue;
    const extra = gear.objects[n.id];
    if (n.pet && gear.petDamage[n.pet]) {
      n.petDamage = gear.petDamage[n.pet];
      if (extra?.petHits?.hits > 1) {
        n.petAttackHits = extra.petHits.hits;
        n.petDamage = n.petDamage.map((d) => Math.ceil(d / n.petAttackHits));
      }
    }
    if (n.petTal) for (const t of n.petTal) {
      const pt = nodes[`pt:${t}`];
      if (pt) (pt.titles ||= {})[n.pet] = term(`PetTalents/${t}${n.pet}`)?.[1] || t;
      edge('pet_talent_candidate', k, `pt:${t}`);
    }
    if (n.inv?.tags) n.inv.tagNames = Object.fromEntries(n.inv.tags.map((tag) => [tag, term(`ItemCategory/${({ Potion: 'Consumable_Potion', Fish: 'Consumable_Fish', Seed: 'Other_Seed', CookingIngredient: 'Consumable_Ingredient', TileBlock: 'Environment_Block', Valuable: 'Valuable', Critter: 'Creature_Critter' })[tag]}`)?.[1] || ({ Ore: '광석', Plant: '식물' })[tag] || tag]));
    if (!extra) continue;
    const secondary = extra.components.find((c) => c.type === 'SecondaryUseAuthoring');
    if (secondary && [1, 2].includes(secondary.data.mechanic)) {
      const s = secondary.data, name = s.mechanic === 2 ? ids.ObjectID.byId[s.minionToSpawn] : gear.secondaryTerms[s.useTerm];
      n.secondary = { ...s, mechanicName: gear.mechanics[s.mechanic], term: name,
        text: term(`WeaponSecondary/${name}`)?.[1], src: secondary.key };
    }
    // The raw numeric settings are never treated as tooltip-visible facts.
    if (n.slot?.startsWith('Weapon_') || n.secondary) n.weaponFeatures = extra.components;
  }
  node('r:gear-damage-sum', { id: 'gear-damage-sum', topics: ['장비', '피해', '계산', '합산'], text: gear.damageRule, level: '게임 데이터', src: ['Pug.Other/EntityUtility.cs:GetAttackerDamageIncrease/GetDamageInfo (installed DLL, pinned extraction)'] });
  for (const [k, n] of Object.entries(nodes)) if (n.slot?.startsWith('Weapon_')) edge('rule_about', 'r:gear-damage-sum', k);
  for (const e of gear.unresolved || []) unresolved.push(['gear', ...e]);
} else unresolved.push(['gear', 'supplementary gear extraction not loaded: use extract-gear.mjs and build --gear <gear.json> for pet damage, talent values, weapon features and exact hatching links']);

// pets: a cracked egg hatches into the pet of the same ObjectID name (PetDogEggCracked -> PetDog); the game's link
// is not in the dump yet (cast item comps list it), so the edge says it is derived from the names.
for (const [k, n] of Object.entries(nodes)) {
  const exact = gear?.objects[n.id]?.hatches;
  if (exact && nodes[`o:${exact.pet}`]?.type === 'Pet') {
    edge('hatches_into', k, `o:${exact.pet}`, { src: exact.key, link: 'DropLootAuthoring.onUseLootDrops', static: true });
    continue;
  }
  const m = k.startsWith('o:') && /^(.*)EggCracked$/.exec(n.name || '');
  if (!m) continue;
  const pet = ids.ObjectID.byName[m[1]];
  if (pet > 0 && nodes[`o:${pet}`]?.type === 'Pet') edge('hatches_into', k, `o:${pet}`, { derived: 'ObjectID name' });
}

// The static reading (assets.mjs) against the running game's (dump), when both are there: how far the file layout
// reading can be trusted for the next build without a dump.
let assetsCheck = null;
if (assets && (dump?.conds?.length || dump?.sets?.length)) {
  const flagDiff = [], setDiff = [];
  for (const [id, effect, neg, dec, noSign, hide, same, , dev] of dump.conds || []) {
    const a = assets.conds?.[id];
    if (a && (a.dec !== dec || a.noSign !== noSign || a.hide !== hide || (a.same || 0) !== (same || 0) || a.effect !== effect || a.neg !== neg || (a.dev || 0) !== (dev || 0))) flagDiff.push(id);
  }
  const key = (pieces, bonus) => JSON.stringify([[...pieces].sort((x, y) => x - y), bonus.map(([r, c, v]) => [r, c, v])]);
  const statics = new Map((assets.sets || []).map((s) => [s.id, key(s.pieces, s.bonus)]));
  for (const [id, , , , pieces, bonus] of dump.sets || []) if (statics.get(id) !== key(pieces, bonus)) setDiff.push(id);
  assetsCheck = { conds: dump.conds?.length || 0, condFlagDiff: flagDiff, sets: dump.sets?.length || 0, setDiff };
  for (const id of flagDiff) unresolved.push([`c:${id}`, 'assets.mjs tooltip flags differ from the dump']);
  for (const id of setDiff) unresolved.push([`set:${id}`, 'assets.mjs set differs from the dump (the game recomputes set values at start: UpdateSetBonusDatas)']);
  console.log(`assets vs dump: condition flags differ ${flagDiff.length}/${dump.conds?.length || 0}${flagDiff.length ? ` (${flagDiff.slice(0, 10).join(',')})` : ''}, sets differ ${setDiff.length}/${dump.sets?.length || 0}${setDiff.length ? ` (${setDiff.slice(0, 10).join(',')})` : ''}`);
}

// hand-written rules (rules.json, in git): base safety, spawning, enemy paths, wall breaking. Not item data, so each
// rule carries its own level (how it is known) and sources. Node r:<id>; rule_about r -> the objects it names.
const RULES = path.join(HERE, 'rules.json');
let rules = null;
if (fs.existsSync(RULES)) {
  rules = readJson(RULES);
  const checkedBuild = /\(Steam build (\d+)\)/.exec(rules.checkedFor)?.[1];
  if (checkedBuild && checkedBuild !== String(buildid)) {
    unresolved.push(['rules.checkedFor', checkedBuild, buildid]);
    console.warn('rules.checkedFor: build mismatch (' + checkedBuild + ' vs ' + buildid + ')');
  }
  for (const r of rules.rules || []) {
    node(`r:${r.id}`, { id: r.id, topics: r.topics || [], text: r.text, level: r.level, src: r.src || [] });
    for (const n of r.objects || []) {
      const id = ids.ObjectID.byName[n];
      if (id > 0) edge('rule_about', `r:${r.id}`, `o:${id}`); else unresolved.push([`r:${r.id}`, `rule object not found: ${n}`]);
    }
  }
  // links: a relation the game data has no table for, stated by the rules above (uses_item: a facility -> what it
  // works with — a character that has the facility open has that item open too; kg.mjs openView)
  for (const l of rules.links || []) {
    const a = ids.ObjectID.byName[l.from], b = ids.ObjectID.byName[l.to];
    if (l.kind === 'uses_item' && a > 0 && b > 0) edge('uses_item', `o:${a}`, `o:${b}`, { why: l.why || '' }); else unresolved.push(['rules.links', `link not usable: ${JSON.stringify(l)}`]);
  }
  // aliases: words people use for an object that are not the game's name ("수리대", "고철"); name lookup and find
  // take them (kg.mjs namesOf). An alias that is some object's own game name is refused: it would hide that object.
  const own = new Set(Object.entries(nodes).filter(([k]) => k.startsWith('o:')).flatMap(([, n]) => [n.name, n.ko, n.en].filter(Boolean).map((x) => x.toLowerCase())));
  for (const [n, list] of Object.entries(rules.aliases || {})) {
    const id = ids.ObjectID.byName[n];
    if (!(id > 0)) { unresolved.push(['rules.aliases', `alias object not found: ${n}`]); continue; }
    const ok = list.filter((a) => { if (!own.has(String(a).toLowerCase())) return true; unresolved.push(['rules.aliases', `alias '${a}' of ${n} is a game name of an object: left out`]); return false; });
    if (ok.length) node(`o:${id}`, { alias: ok });
  }
}

// game facts (2026-11-10 정보추출): per-object facts on the o: nodes (variants kept apart), rules as r:f-… nodes,
// effect units on the c: nodes, the extraction's unresolved list into the graph's.
const BOSS_SUMMONS_FILE = path.join(HERE, 'boss-summons.json');
let bossSummons = null;
if (facts && fs.existsSync(BOSS_SUMMONS_FILE)) {
  bossSummons = readJson(BOSS_SUMMONS_FILE);
  if (bossSummons.build != null && String(bossSummons.build) !== String(buildid)) {
    throw new Error(`boss-summons.json build ${bossSummons.build} differs from install ${buildid}`);
  }
}
let factsCount = null;
if (facts) factsCount = attachFacts({ nodes, node, unresolved, objectName: (id) => ids.ObjectID.byId[id] }, facts, bossSummons);
else unresolved.push(['facts', 'game-fact extraction not loaded: build --facts <2026-11-10-정보추출 folder>;<2026-11-10-몬스터공격값 folder> for monster attacks, behaviour, tiles, farming, item use, base objects and damage rules']);

const graph = {
  version: 1,
  game: { steamBuildId: +buildid, steamLastUpdated: lastUpdated, appVersion: dump?.appVersion || null, levelMax },
  built: new Date().toISOString(),
  sources: { conf: { dir: confDir, lootFiles, spawnFiles }, dump: dump ? { time: dump.time, objects: dump.objects?.length, fake: !!dump.fake } : null,
    assets: assets ? { terms: Object.keys(assets.terms || {}).length, conditions: Object.keys(assets.conds || {}).length, sets: (assets.sets || []).length, sha256: assets.sha256 } : null,
    gear: { conds: dump?.conds?.length ? 'dump' : assets ? 'assets' : null, sets: setList.length ? setList[0].src : null, levels: dump?.objects?.some((o) => o.eqLv) ? 'dump' : null, assetsCheck,
      extra: gear ? { build: gear.build, sources: gear.sources, petTalents: assets?.petTalents?.length || 0, petDamageMaxLevel: gear.petDamage.maxLevel } : null },
    rules: rules ? { count: rules.rules?.length || 0, checkedFor: rules.checkedFor, levels: rules.levels } : null,
    facts: facts ? { bundles: Object.fromEntries(facts.map((b) => [b.name, { key: b.key, sha256: b.sha256, from: b.from || b.file }])), check: factsCheck, count: factsCount, summons: factsCount?.summons || 0 } : null },
  nodes, edges, unresolved,
};
fs.writeFileSync(path.join(dir, 'graph.json'), JSON.stringify(graph));
fs.writeFileSync(path.join(DATA, 'current.txt'), buildid);
const count = {}; for (const e of edges) count[e[0]] = (count[e[0]] || 0) + 1;
if (factsCount) console.log(`facts: objects ${factsCount.objects}, variants ${factsCount.variants} (duplicate sources ${factsCount.duplicateSources}), rules ${factsCount.rules} (open to characters ${factsCount.openRules}, developer-only ${factsCount.devRules}${factsCount.closedByText.length ? `, of them closed by their text: ${factsCount.closedByText.join(' ')}` : ''}), unresolved ${factsCount.unresolved}; check ${JSON.stringify({ source: factsCheck.source, dump: factsCheck.dump })}`);
console.log(`graph built for build ${buildid}: nodes ${Object.keys(nodes).length}, edges ${edges.length} ${JSON.stringify(count)}, unresolved ${unresolved.length}${dump ? '' : ' (no dump yet)'} -> ${path.join(dir, 'graph.json')}`);
