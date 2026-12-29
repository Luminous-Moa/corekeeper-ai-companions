// farm-cook.mjs — single-source game-data helpers for deep farm planning:
// open-world knowledge union (4 members' known.json + live base stations), 15 seed specs with
// tileset-derived allowed grounds, Core Keeper 3-item cooking formula ([dish, primary, secondary]),
// chest cooked-food buff grouping, chest item classification, and cooking-buff reverse search.
import fs from 'node:fs';
import path from 'node:path';
import * as kg from '../knowledge/kg.mjs';
import { displayKo } from './item-names.mjs';
import { roundEven } from './memderive.mjs';

const WORLD_RE = /^[0-9a-f]{32}$/;
const MEMBER_RE = /^[a-z0-9_-]+$/;
const DEFAULT_MEMBERS = ['claude', 'gpt', 'gemini', 'grok'];
const ALCHEMY_STATIONS = new Set(['AlchemyTable', 'LaboratoryWorkbench', 'DistilleryTable']);
const EXPLOSIVE_RE = /(?:Bomb|Grenade|DynamitePack)$/;

const byNameCache = new WeakMap();
const seedIndexCache = new WeakMap();

function getByName(g) {
  if (!g?.nodes) return new Map();
  if (g.byName instanceof Map) return g.byName;
  let m = byNameCache.get(g);
  if (m) return m;
  m = new Map();
  for (const [k, n] of Object.entries(g.nodes)) {
    if (k.startsWith('o:') && n?.name) m.set(n.name, k);
  }
  byNameCache.set(g, m);
  return m;
}

function getByNameLc(g) {
  const m = getByName(g);
  if (m._lc) return m._lc;
  const lc = new Map();
  for (const [name, k] of m.entries()) lc.set(name.toLowerCase(), k);
  m._lc = lc;
  return lc;
}

export function resolveObjectKey(g, idOrKey) {
  if (!g?.nodes || idOrKey == null) return null;
  if (typeof idOrKey === 'number' && Number.isInteger(idOrKey) && idOrKey > 0) {
    const k = `o:${idOrKey}`;
    return g.nodes[k] ? k : null;
  }
  const s = String(idOrKey).trim();
  if (!s) return null;
  if (/^o:\d+$/.test(s)) return g.nodes[s] ? s : null;
  if (/^\d+$/.test(s)) {
    const k = `o:${s}`;
    return g.nodes[k] ? k : null;
  }
  const byName = getByName(g);
  return byName.get(s) || getByNameLc(g).get(s.toLowerCase()) || null;
}

function numericIdOfKey(k) {
  if (typeof k !== 'string' || !k.startsWith('o:')) return 0;
  const n = Number(k.slice(2));
  return Number.isInteger(n) && n > 0 ? n : 0;
}

function readJsonSafe(file) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  } catch {
    return null;
  }
}

// Unions all 4 members' <world>/<member>/known.json with live main-base stations and owned seeds/crops into one kg.openView.
export function buildOpenWorldView(g, { aiPlayers = '', world = '', members = DEFAULT_MEMBERS, liveStations = [], ownedSeeds = [] } = {}) {
  if (!g?.nodes) return null;
  const seenSet = new Set();
  const heldSet = new Set();
  const tileSet = new Set();
  const dropSrc = [];
  const dropItem = [];
  const dropSeen = new Set();

  const memberList = [...new Set([...DEFAULT_MEMBERS, ...(Array.isArray(members) ? members : [])])];
  if (aiPlayers && WORLD_RE.test(String(world || ''))) {
    for (const m of memberList) {
      if (typeof m !== 'string' || !MEMBER_RE.test(m)) continue;
      const doc = readJsonSafe(path.join(aiPlayers, world, m, 'known.json'));
      if (!doc || typeof doc !== 'object') continue;
      for (const id of Array.isArray(doc.seenId) ? doc.seenId : []) if (Number.isInteger(id) && id > 0) seenSet.add(id);
      for (const id of Array.isArray(doc.heldId) ? doc.heldId : []) if (Number.isInteger(id) && id > 0) heldSet.add(id);
      for (const t of Array.isArray(doc.tiles) ? doc.tiles : []) if (typeof t === 'string' && t) tileSet.add(t);
      const srcArr = Array.isArray(doc.dropSrc) ? doc.dropSrc : [];
      const itemArr = Array.isArray(doc.dropItem) ? doc.dropItem : [];
      const len = Math.min(srcArr.length, itemArr.length);
      for (let i = 0; i < len; i++) {
        const s = srcArr[i], it = itemArr[i];
        if (!Number.isInteger(s) || !Number.isInteger(it) || s <= 0 || it <= 0) continue;
        const pair = `${s}:${it}`;
        if (dropSeen.has(pair)) continue;
        dropSeen.add(pair);
        dropSrc.push(s);
        dropItem.push(it);
      }
    }
  }

  for (const st of Array.isArray(liveStations) ? liveStations : []) {
    const k = resolveObjectKey(g, st);
    const id = numericIdOfKey(k);
    if (id > 0) seenSet.add(id);
  }

  for (const s of Array.isArray(ownedSeeds) ? ownedSeeds : []) {
    if (s && typeof s === 'object') {
      const hasCounts = [s.bag, s.chest, s.planted].some((v) => typeof v === 'number');
      if (hasCounts && ((Number(s.bag) || 0) + (Number(s.chest) || 0) + (Number(s.planted) || 0)) <= 0) continue;
    }
    const seedRef = typeof s === 'string' ? s : s?.seed;
    const sk = resolveObjectKey(g, seedRef);
    const sid = numericIdOfKey(sk);
    if (sid > 0) {
      seenSet.add(sid);
      heldSet.add(sid);
    }
    const cropRef = typeof s === 'object' ? s?.crop : null;
    const ck = (cropRef ? resolveObjectKey(g, cropRef) : null)
      || (sk && g.nodes[sk]?.facts?.farm?.resultHarvestObject?.id > 0 ? `o:${g.nodes[sk].facts.farm.resultHarvestObject.id}` : null);
    const cid = numericIdOfKey(ck);
    if (cid > 0) {
      seenSet.add(cid);
      heldSet.add(cid);
    }
  }

  return kg.openView(g, {
    seenId: [...seenSet],
    heldId: [...heldSet],
    tiles: [...tileSet],
    dropSrc,
    dropItem,
  });
}

// Derives allowed hoeable tileset names directly from each seed's onlyOnObjects -> facts.tile.tile.tileset.name.
export function allowedGroundsOfSeed(g, seedNode) {
  const onlyOn = seedNode?.facts?.base?.placement?.onlyOnObjects;
  if (!Array.isArray(onlyOn) || !onlyOn.length) return [];
  const out = [];
  const seen = new Set();
  for (const entry of onlyOn) {
    const id = entry?.id;
    if (!(id > 0)) continue;
    const tileNode = g?.nodes?.[`o:${id}`];
    const ts = tileNode?.facts?.tile?.tile?.tileset?.name;
    if (typeof ts === 'string' && ts && !seen.has(ts)) {
      seen.add(ts);
      out.push(ts);
    }
  }
  return out;
}

export function isRootSpreadSeed(g, seedNode) {
  const plantId = seedNode?.facts?.farm?.turnsIntoPlant?.id;
  if (!(plantId > 0)) return false;
  const plant = g?.nodes?.[`o:${plantId}`]?.facts?.farm;
  return Boolean(plant?.rootTileset || (Number(plant?.spreadSecondsMin) > 0));
}

function getSeedIndex(g) {
  if (!g?.nodes) return { list: [], bySeedId: new Map(), byCropId: new Map(), cropKeys: new Set(), goldenCropKeys: new Set() };
  let idx = seedIndexCache.get(g);
  if (idx) return idx;
  const list = [];
  const bySeedId = new Map();
  const byCropId = new Map();
  const cropKeys = new Set();
  const goldenCropKeys = new Set();
  for (const [k, n] of Object.entries(g.nodes)) {
    if (!k.startsWith('o:') || !n?.name || !/Seed$/.test(n.name)) continue;
    const farm = n.facts?.farm;
    if (!(farm?.totalSecondsToHarvest > 0)) continue;
    const cropIdNum = farm.resultHarvestObject?.id;
    const cropKey = cropIdNum > 0 ? `o:${cropIdNum}` : null;
    const cropNode = cropKey ? g.nodes[cropKey] : null;
    const entry = {
      key: k,
      seedId: n.name,
      seedKo: displayKo(n) || n.ko || n.name,
      cropKey,
      cropId: cropNode?.name || farm.resultHarvestObject?.name || '',
      cropKo: cropNode ? (displayKo(cropNode) || cropNode.ko || cropNode.name) : (farm.resultHarvestObject?.ko || ''),
      growSec: farm.totalSecondsToHarvest,
      rootSpreads: isRootSpreadSeed(g, n),
      grounds: allowedGroundsOfSeed(g, n),
    };
    list.push(entry);
    bySeedId.set(entry.seedId, entry);
    if (entry.cropId && !byCropId.has(entry.cropId)) byCropId.set(entry.cropId, entry);
    if (cropKey) cropKeys.add(cropKey);
  }
  for (const [k, n] of Object.entries(g.nodes)) {
    if (!k.startsWith('o:') || !n?.name) continue;
    if (n.facts?.item?.ingredientType?.name === 'Plant' && shouldBePrimary(g, k)) {
      goldenCropKeys.add(k);
    }
  }
  list.sort((a, b) => numericIdOfKey(a.key) - numericIdOfKey(b.key));
  idx = { list, bySeedId, byCropId, cropKeys, goldenCropKeys };
  seedIndexCache.set(g, idx);
  return idx;
}

function openCraftUsesOf(g, cropKey, openView) {
  if (!g?.out || !cropKey) return [];
  const edges = g.out[cropKey]?.ingredient || [];
  const priority = [];
  const other = [];
  const seen = new Set();
  for (const e of edges) {
    const prodKey = e[2];
    if (seen.has(prodKey)) continue;
    if (openView && (!openView.recipes.has(prodKey) || !openView.open.has(prodKey))) continue;
    const prod = g.nodes[prodKey];
    if (!prod || prod.type === 'NonObtainable' || prod.type === 'NonUsable') continue;
    const craftedAt = (g.out[prodKey]?.crafted_at || [])
      .filter((ce) => !openView || openView.stations.has(ce[2]))
      .map((ce) => g.nodes[ce[2]]);
    const hand = (g.out[prodKey]?.hand_craft || []).length > 0;
    if (!craftedAt.length && !hand) continue;
    seen.add(prodKey);
    const prodKo = displayKo(prod) || prod.ko || prod.name;
    const isAlchemy = craftedAt.some((s) => ALCHEMY_STATIONS.has(s?.name)) || Boolean(prod.facts?.item?.isPotion) || EXPLOSIVE_RE.test(prod.name || '');
    const stNames = craftedAt.map((s) => displayKo(s) || s?.ko || s?.name).filter(Boolean);
    const label = stNames.length ? `${prodKo}(${stNames[0]})` : prodKo;
    if (isAlchemy) priority.push(label);
    else other.push(label);
  }
  return [...priority, ...other.slice(0, Math.max(0, 4 - priority.length))].slice(0, 6);
}

export function seedFactOf(g, seedIdOrKey, openView = null) {
  const idx = getSeedIndex(g);
  const k = resolveObjectKey(g, seedIdOrKey);
  const base = k ? idx.list.find((x) => x.key === k) : idx.bySeedId.get(String(seedIdOrKey || ''));
  if (!base) return null;
  if (openView && !openView.open.has(base.key)) return null;
  const cropOpen = Boolean(base.cropKey && (!openView || openView.open.has(base.cropKey)));
  const cropNode = cropOpen ? g.nodes[base.cropKey] : null;
  const soloCook = cropNode?.facts?.item?.turnsIntoFood
    ? kg.cookedEffectsOf(g, base.cropKey)
    : null;
  return {
    ...base,
    soloCook,
    soloCookTexts: soloCook?.texts || [],
    craftUses: cropOpen ? openCraftUsesOf(g, base.cropKey, openView) : [],
  };
}

export function seedFacts(g, openView = null) {
  const idx = getSeedIndex(g);
  const out = [];
  for (const base of idx.list) {
    const fact = seedFactOf(g, base.key, openView);
    if (fact) out.push(fact);
  }
  return out;
}

export function seedForCropId(g, cropId) {
  return getSeedIndex(g).byCropId.get(cropId)?.seedId || null;
}

// Mirrors CookedFoodCD.IngredientShouldBePrimary: ingredients whose turnsIntoFood dish has rarity multiplier > 1.
export function shouldBePrimary(g, ingKey) {
  const tif = g?.nodes?.[ingKey]?.facts?.item?.turnsIntoFood;
  if (!tif?.id) return false;
  const dishNode = g.nodes[`o:${tif.id}`];
  return Number(dishNode?.facts?.item?.cookedFoodRarityMultiplier) > 1;
}

function normalizeRarity(r) {
  if (r == null || r === '') return null;
  if (typeof r === 'number' && Number.isInteger(r)) return r;
  const s = String(r).trim().toLowerCase();
  if (s === 'rare' || s === '희귀' || s === '2') return 2;
  if (s === 'epic' || s === '에픽' || s === '영웅' || s === '3') return 3;
  if (s === 'uncommon' || s === 'common' || s === '일반' || s === '1' || s === '0') return 1;
  return null;
}

// Implements Core Keeper's 3-item cooking formula ([dish, primary, secondary], matching AICook.cs:291-315).
export function simulateCook(g, aId, bId, { view = null, dishId = null, rarity = null, goldenPair = undefined } = {}) {
  if (!g?.nodes) return { ok: false, error: 'nodata', detail: '게임 데이터 없음' };
  const aKey = resolveObjectKey(g, aId);
  const bKey = resolveObjectKey(g, bId);
  if (!aKey) return { ok: false, error: 'unknown', detail: `알 수 없는 재료: ${aId}` };
  if (!bKey) return { ok: false, error: 'unknown', detail: `알 수 없는 재료: ${bId}` };
  const aNode = g.nodes[aKey];
  const bNode = g.nodes[bKey];
  if (view) {
    if (!view.open.has(aKey)) return { ok: false, error: 'closed', detail: `열리지 않은 재료: ${displayKo(aNode) || aNode?.ko || aNode?.name || aId}` };
    if (!view.open.has(bKey)) return { ok: false, error: 'closed', detail: `열리지 않은 재료: ${displayKo(bNode) || bNode?.ko || bNode?.name || bId}` };
  }
  if (!aNode?.facts?.item?.turnsIntoFood?.id) {
    return { ok: false, error: 'not_ingredient', detail: `요리 재료가 아님: ${displayKo(aNode) || aNode.name}` };
  }
  if (!bNode?.facts?.item?.turnsIntoFood?.id) {
    return { ok: false, error: 'not_ingredient', detail: `요리 재료가 아님: ${displayKo(bNode) || bNode.name}` };
  }

  const aPrim = shouldBePrimary(g, aKey);
  const bPrim = shouldBePrimary(g, bKey);
  const forcedDishKey = dishId ? resolveObjectKey(g, dishId) : null;
  let primaryKey = aKey;
  let secondaryKey = bKey;
  if (!forcedDishKey && !aPrim && bPrim) {
    primaryKey = bKey;
    secondaryKey = aKey;
  }

  const reqRarity = normalizeRarity(rarity);
  let dishKey = forcedDishKey;
  if (!dishKey) {
    const baseDishId = g.nodes[primaryKey].facts.item.turnsIntoFood.id;
    dishKey = `o:${baseDishId}`;
    const baseDishNode = g.nodes[dishKey];
    const vers = baseDishNode?.facts?.item?.cookedFoodVersions;
    if (reqRarity === 3 && vers?.epic?.id) dishKey = `o:${vers.epic.id}`;
    else if (reqRarity === 2 && vers?.rare?.id) dishKey = `o:${vers.rare.id}`;
  }
  const dishNode = g.nodes[dishKey];
  if (!dishNode) return { ok: false, error: 'unknown_dish', detail: `완성 음식 노드를 찾지 못함: ${dishKey}` };

  const effRarity = reqRarity !== null ? reqRarity : (dishNode.rarity ?? 1);
  let mult = effRarity === 3 ? 1.5 : effRarity === 2 ? 1.25 : 1;
  const isGoldenPair = typeof goldenPair === 'boolean' ? goldenPair : (aPrim && bPrim);
  if (isGoldenPair) mult *= 1.15;

  const condMap = new Map();
  for (const k of [dishKey, primaryKey, secondaryKey]) {
    const list = g.nodes[k]?.facts?.item?.cookedEffects;
    if (!Array.isArray(list)) continue;
    for (const e of list) {
      if (!e || typeof e !== 'object') continue;
      const cid = e.conditionId ?? e.condition?.id;
      const rawVal = e.scaled?.nominal ?? e.value ?? e.rawValue;
      if (!(cid > 0) || rawVal == null) continue;
      const cKey = `c:${cid}`;
      const cNode = g.nodes[cKey];
      if (cNode?.hide) continue;
      const isPerm = cNode?.name === 'IncreasedMaxHealthPermanent';
      const isHunger = cid === 8 || cNode?.name === 'HungerAddition';
      const val = isPerm ? rawVal : roundEven(rawVal * mult);
      const dur = e.durationSec > 0 ? e.durationSec : 0;
      const prev = condMap.get(cid);
      if (!prev) {
        condMap.set(cid, { condId: cid, cKey, name: cNode?.name || '', value: val, durationSec: dur, isHunger, isPerm });
      } else if (isPerm) {
        prev.value += val;
        prev.durationSec = Math.max(prev.durationSec, dur);
      } else if (val > prev.value) {
        prev.value = val;
        prev.durationSec = dur;
      } else if (val === prev.value && dur > prev.durationSec) {
        prev.durationSec = dur;
      }
    }
  }

  const ordered = [...condMap.values()].sort((x, y) => {
    if (x.isHunger !== y.isHunger) return x.isHunger ? -1 : 1;
    return x.condId - y.condId;
  });

  let hunger = 0;
  const effects = [];
  const buffTexts = [];
  const allTexts = [];
  for (const eff of ordered) {
    const text = kg.condText(g, eff.cKey, eff.value, eff.durationSec);
    effects.push({ condId: eff.condId, name: eff.name, value: eff.value, durationSec: eff.durationSec, text });
    allTexts.push(text);
    if (eff.isHunger) hunger = eff.value;
    else buffTexts.push(text);
  }

  const dishKo = displayKo(dishNode) || dishNode.ko || dishNode.name;
  const pNode = g.nodes[primaryKey];
  const sNode = g.nodes[secondaryKey];
  const pKo = displayKo(pNode) || pNode.ko || pNode.name;
  const sKo = displayKo(sNode) || sNode.ko || sNode.name;
  const multNote = isGoldenPair ? ` · 쌍황금 ×${Number(mult.toFixed(4))}` : (mult > 1 ? ` · ×${mult}` : '');
  const summary = `${pKo} + ${sKo} → ${dishKo}${multNote}: ${allTexts.length ? allTexts.join(', ') : '효과 없음'}`;

  return {
    ok: true,
    dishKey,
    dishId: dishNode.name,
    dishKo,
    primaryId: pNode.name,
    secondaryId: sNode.name,
    primaryKo: pKo,
    secondaryKo: sKo,
    rarity: effRarity,
    goldenPair: isGoldenPair,
    mult,
    hunger,
    effects,
    buffTexts,
    allTexts,
    summary,
  };
}

// Groups raw chest cooked-food slots by their evaluated buff combination using the exact 3-item formula.
export function groupChestCooked(g, cookedSlots, openView = null) {
  const byKey = new Map();
  let totalCount = 0;
  for (const slot of Array.isArray(cookedSlots) ? cookedSlots : []) {
    if (!slot || typeof slot !== 'object') continue;
    const count = Number(slot.count);
    if (!Number.isFinite(count) || count <= 0) continue;
    const sim = simulateCook(g, slot.primary, slot.secondary, {
      view: openView,
      dishId: slot.food,
      rarity: slot.rarity,
      goldenPair: typeof slot.golden_pair === 'boolean' ? slot.golden_pair : undefined,
    });
    if (!sim.ok) continue;
    totalCount += count;
    const buffLabel = sim.buffTexts.length ? sim.buffTexts.join(' + ') : '버프 없음(배고픔만)';
    let grp = byKey.get(buffLabel);
    if (!grp) {
      grp = { key: buffLabel, buffLabel, count: 0, hungerMin: sim.hunger, hungerMax: sim.hunger, dishes: new Map() };
      byKey.set(buffLabel, grp);
    }
    grp.count += count;
    if (sim.hunger < grp.hungerMin) grp.hungerMin = sim.hunger;
    if (sim.hunger > grp.hungerMax) grp.hungerMax = sim.hunger;
    grp.dishes.set(sim.dishKo, (grp.dishes.get(sim.dishKo) || 0) + count);
  }
  const groups = [...byKey.values()]
    .map((grp) => ({
      key: grp.key,
      buffLabel: grp.buffLabel,
      count: grp.count,
      hungerMin: grp.hungerMin,
      hungerMax: grp.hungerMax,
      dishes: [...grp.dishes.entries()].sort((a, b) => b[1] - a[1]).map(([ko, n]) => ({ ko, count: n })),
    }))
    .sort((a, b) => (b.count - a.count) || a.key.localeCompare(b.key, 'ko'));

  const lines = groups.map((grp) => {
    const hungerTxt = grp.hungerMin === grp.hungerMax ? `음식 +${grp.hungerMin}` : `음식 +${grp.hungerMin}~${grp.hungerMax}`;
    const dishTxt = grp.dishes.slice(0, 3).map((d) => `${d.ko} ×${d.count}`).join(', ');
    return `${grp.buffLabel} (${hungerTxt}): 총 ${grp.count}개 [${dishTxt}]`;
  });

  return { groups, totalCount, lines };
}

function isOpenAlchemyCrafted(g, k, openView) {
  const n = g.nodes[k];
  if (!n) return false;
  if (EXPLOSIVE_RE.test(n.name || '')) return true;
  const edges = g.out?.[k]?.crafted_at || [];
  for (const e of edges) {
    const stKey = e[2];
    const stName = g.nodes[stKey]?.name;
    if (!ALCHEMY_STATIONS.has(stName)) continue;
    if (!openView || openView.stations.has(stKey)) return true;
  }
  return false;
}

// Classifies open chest items into crops, golden crops, potions, open crafted consumables (including bombs), and non-crop cook ingredients.
export function classifyChestItems(g, items, openView = null) {
  const out = {
    crops: [],
    goldenCrops: [],
    potions: [],
    craftedConsumables: [],
    nonCropCookIngredients: [],
  };
  if (!g?.nodes || !items || typeof items !== 'object') return out;
  const idx = getSeedIndex(g);

  for (const [rawId, rawCount] of Object.entries(items)) {
    const count = Number(rawCount);
    if (!Number.isFinite(count) || count <= 0) continue;
    const k = resolveObjectKey(g, rawId);
    if (!k) continue;
    if (openView && !openView.open.has(k)) continue;
    const n = g.nodes[k];
    if (!n) continue;
    const entry = { id: n.name, key: k, ko: displayKo(n) || n.ko || n.name, count };
    if (idx.goldenCropKeys.has(k)) {
      out.goldenCrops.push(entry);
    } else if (idx.cropKeys.has(k)) {
      out.crops.push(entry);
    } else if (n.facts?.item?.isPotion === true) {
      out.potions.push(entry);
    } else if (isOpenAlchemyCrafted(g, k, openView)) {
      out.craftedConsumables.push(entry);
    } else if (n.facts?.item?.turnsIntoFood?.id > 0) {
      out.nonCropCookIngredients.push(entry);
    }
  }

  const byCount = (a, b) => (b.count - a.count) || a.ko.localeCompare(b.ko, 'ko');
  for (const arr of Object.values(out)) arr.sort(byCount);
  return out;
}

const normSearch = (s) => String(s || '').toLowerCase().replace(/\s+/g, '');

// Reverse-searches open cookable ingredients (turnsIntoFood) by Korean/English buff keyword.
export function findCookIngredientsByBuff(g, keyword, openView = null) {
  const q = String(keyword || '').trim();
  if (!g?.nodes || !q) return { hits: 0, items: [], lines: [] };
  const tokens = q.toLowerCase().split(/\s+/).filter(Boolean);
  const qSquash = normSearch(q);
  const items = [];

  for (const [k, n] of Object.entries(g.nodes)) {
    if (!k.startsWith('o:') || !n?.facts?.item?.turnsIntoFood?.id) continue;
    if (openView && !openView.open.has(k)) continue;
    const eff = kg.cookedEffectsOf(g, k);
    if (!eff?.texts?.length) continue;
    const rawCondTexts = [];
    for (const e of n.facts.item.cookedEffects || []) {
      const cid = e?.conditionId ?? e?.condition?.id;
      const cn = cid > 0 ? g.nodes[`c:${cid}`] : null;
      if (cn?.hide) continue;
      if (cn?.ko) rawCondTexts.push(cn.ko);
      if (cn?.meaning) rawCondTexts.push(cn.meaning);
      if (cn?.name) rawCondTexts.push(cn.name);
    }
    const hay = [...eff.texts, ...rawCondTexts].join(' ').toLowerCase();
    const haySquash = normSearch(hay);
    const matched = tokens.every((t) => hay.includes(t) || haySquash.includes(normSearch(t))) || haySquash.includes(qSquash);
    if (!matched) continue;
    const ko = displayKo(n) || n.ko || n.name;
    items.push({ key: k, id: n.name, ko, hunger: eff.hunger, texts: eff.texts });
  }

  items.sort((a, b) => (b.hunger - a.hunger) || a.ko.localeCompare(b.ko, 'ko'));
  const lines = items.map((it) => `  ${it.key} ${it.ko}: ${it.texts.join(', ')}`);
  return { hits: items.length, items, lines };
}
