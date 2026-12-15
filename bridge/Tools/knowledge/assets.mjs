// assets.mjs — reads game tables straight from the install's CoreKeeper_Data/resources.assets (read only), for the
// knowledge graph when no runtime dump has them yet (and as the source of the localized texts). Three things:
//   - I2 localization terms (Conditions/*, ItemCategory/*, Items/*Desc, PetTalents/*, a few tooltip strings):
//     the effect and category texts the item tooltip shows, Korean and English.
//   - ConditionsTable (the tooltip's display flags per condition: showDecimal = value/10, sign, merged descriptions).
//   - SetBonusesTable (set pieces, required pieces, condition, value, duration), as serialized in the asset.
// No type tree: each table is found by a known anchor and checked field by field; anything that does not check out
// is left out and reported in `errors` (build.mjs puts it in the graph's unresolved). The runtime dump (/ai kgdump)
// writes the same tables from the running game; build.mjs prefers those.
//
// Layouts (game 1.3.0.7, Unity 6 serialization, every field 4-byte aligned):
//   I2 TermData: string Term, int TermType, string[] Languages (one per language), ...
//   ConditionInfo (64 bytes): Id, effect, 5 bools (4 bytes each), icon PPtr (fileID int + pathID long),
//     useSameDescAsId, isUnique, skipShowingSignInfrontOfValue, showDecimal, skipShowingStatText, showAsDamageDeviation
//   ConditionCategory: string category, int count, ConditionInfo[count]; the first category is "Appearance".
//   SetBonusInfo: setBonusID, areaLevel, rarity, int[] availablePieces, SetBonusData[] (conditionID, float duration,
//     value, float valueMultiplier, requiredPieces)
import fs from 'node:fs';
import crypto from 'node:crypto';

const TERM_PREFIXES = ['Conditions/', 'ItemCategory/', 'PetTalents/', 'WeaponSecondary/', 'Items/', 'additionalSlots', 'ItemLevel'];

export function readAssets(file, { objectIds = null } = {}) {
  const b = fs.readFileSync(file);
  const errors = [];
  const terms = readTerms(b, errors);
  const conds = readConditions(b, errors);
  const sets = readSets(b, errors, objectIds);
  const petTalents = readPetTalents(b, errors, objectIds);
  return { from: file, sha256: crypto.createHash('sha256').update(b).digest('hex'), terms, conds, sets, petTalents, errors };
}

// PetInfosTable.PetTalentInfo: enum, condition, value, buffValue, three Sprite PPtrs,
// then the list of (ObjectID, float multiplier) overrides. See the installed Pug.Base.dll.
export function readPetTalents(b, errors = [], objectIds = null) {
  const key = Buffer.from('PetInfosTable');
  const candidates = [];
  for (let i = b.indexOf(key); i >= 0; i = b.indexOf(key, i + 1)) {
    if (i < 4 || b.readInt32LE(i - 4) !== key.length) continue;
    let p = (i + key.length + 3) & ~3;
    if (p + 4 > b.length) continue;
    const count = b.readInt32LE(p); p += 4;
    if (count < 20 || count > 200) continue;
    const out = [], used = new Set();
    for (let j = 0; j < count && p + 56 <= b.length; j++) {
      const id = b.readInt32LE(p), c = b.readInt32LE(p + 4), v = b.readInt32LE(p + 8), buff = b.readInt32LE(p + 12);
      const n = b.readInt32LE(p + 52); p += 56;
      if (id < 0 || id > 200 || used.has(id) || c <= 0 || c > 1000 || Math.abs(v) > 100000 || Math.abs(buff) > 100000 || n < 0 || n > 100 || p + n * 8 > b.length) break;
      used.add(id);
      const overrides = [];
      let valid = true;
      for (let k = 0; k < n; k++, p += 8) {
        const pet = b.readInt32LE(p), mult = b.readFloatLE(p + 4);
        if (pet <= 0 || objectIds && !objectIds.has(pet) || !Number.isFinite(mult) || mult < 0 || mult > 100) valid = false;
        overrides.push([pet, mult]);
      }
      if (!valid) break;
      out.push({ id, c, v, buff, overrides });
    }
    if (out.length === count) candidates.push(out);
  }
  if (candidates.length !== 1) { errors.push(`PetInfosTable: expected one complete table, found ${candidates.length}`); return []; }
  return candidates[0];
}

// ---------------------------------------------------------------- I2 terms

function readTerms(b, errors) {
  const raw = {};
  for (const pre of TERM_PREFIXES) {
    const pb = Buffer.from(pre);
    for (let i = b.indexOf(pb); i >= 0; i = b.indexOf(pb, i + 1)) {
      if (i < 4) continue;
      const L = b.readInt32LE(i - 4);
      if (L < pb.length || L > 200 || i + L > b.length) continue;
      const term = b.toString('latin1', i, i + L);
      if (!/^[\x21-\x7e]+$/.test(term) || raw[term]) continue;
      let p = (i + L + 3) & ~3;
      if (p + 8 > b.length) continue;
      const type = b.readInt32LE(p); p += 4;
      const n = b.readInt32LE(p); p += 4;
      if (type < 0 || type > 20 || n < 2 || n > 40) continue;
      const langs = [];
      for (let k = 0; k < n; k++) {
        if (p + 4 > b.length) break;
        const m = b.readInt32LE(p); p += 4;
        if (m < 0 || m > 20000 || p + m > b.length) break;
        langs.push(b.toString('utf8', p, p + m)); p = (p + m + 3) & ~3;
      }
      if (langs.length === n) raw[term] = langs;
    }
  }
  // which language column is Korean: the one where most condition texts have Hangul; English is the first column
  const sample = Object.keys(raw).filter((k) => k.startsWith('Conditions/')).slice(0, 200).map((k) => raw[k]);
  let ko = -1, best = 0;
  const width = Math.max(0, ...sample.map((l) => l.length));
  for (let c = 0; c < width; c++) {
    const hits = sample.filter((l) => /[가-힣]/.test(l[c] || '')).length;
    if (hits > best) { best = hits; ko = c; }
  }
  if (ko < 0 || best < sample.length / 2) { errors.push('localization: Korean column not found'); return {}; }
  const out = {};
  for (const [k, l] of Object.entries(raw)) {
    if (k.startsWith('Items/') && !k.endsWith('Desc')) continue;   // item names come from the dump
    const v = [clean(l[0]), clean(l[ko])];
    if (v[0] || v[1]) out[k] = v;
  }
  if (!Object.keys(out).some((k) => k.startsWith('Conditions/'))) errors.push('localization: no Conditions/* terms');
  return out;
}
const clean = (s) => String(s || '').replace(/<[^>]*>/g, '').replace(/\s+/g, ' ').trim();

// ---------------------------------------------------------------- ConditionsTable

function readConditions(b, errors) {
  const key = Buffer.from('Appearance');
  let best = {}, bestBroke = null;
  for (let i = b.indexOf(key); i >= 0; i = b.indexOf(key, i + 1)) {
    if (i < 4 || b.readInt32LE(i - 4) !== key.length) continue;
    const out = {};
    let p = i - 4, broke = null;
    for (;;) {
      if (p + 8 > b.length) break;
      const L = b.readInt32LE(p);
      if (L <= 0 || L > 64) break;
      const cat = b.toString('latin1', p + 4, p + 4 + L);
      if (!/^[A-Za-z][A-Za-z0-9 _]*$/.test(cat)) break;
      let q = (p + 4 + L + 3) & ~3;
      const n = b.readInt32LE(q); q += 4;
      if (n < 0 || n > 400 || q + n * 64 > b.length) break;
      const tmp = {};
      let ok = true;
      for (let k = 0; k < n; k++, q += 64) {
        const w = (j) => b.readInt32LE(q + j * 4);
        const id = w(0);
        if (id < 0 || id >= 1000 || [2, 3, 4, 5, 6, 11, 12, 13, 14, 15].some((j) => w(j) !== 0 && w(j) !== 1)) { ok = false; broke = `${cat} #${k}`; break; }
        tmp[id] = { effect: w(1), neg: w(4), same: w(10), uniq: w(11), noSign: w(12), dec: w(13), hide: w(14), dev: w(15) };
      }
      if (!ok) break;
      Object.assign(out, tmp);
      p = q;
    }
    if (Object.keys(out).length > Object.keys(best).length) { best = out; bestBroke = broke; }
  }
  if (Object.keys(best).length < 100) { errors.push(`ConditionsTable: not found (${Object.keys(best).length} conditions)`); return {}; }
  // a category that did not read stops the walk: the conditions after it are missing (build.mjs names the used ones)
  if (bestBroke) errors.push(`ConditionsTable: reading stopped inside ${bestBroke}; later categories are missing`);
  return best;
}

// ---------------------------------------------------------------- SetBonusesTable

function parseSetList(b, s, objectIds) {
  const n = b.readInt32LE(s);
  if (n < 5 || n > 400) return null;
  let p = s + 4;
  const sets = [];
  for (let k = 0; k < n; k++) {
    if (p + 20 > b.length) return null;
    const id = b.readInt32LE(p), area = b.readInt32LE(p + 4), rarity = b.readInt32LE(p + 8), np = b.readInt32LE(p + 12);
    if (id <= 0 || id > 10000 || rarity < -1 || rarity > 4 || np < 1 || np > 8) return null;
    const pieces = [];
    for (let j = 0; j < np; j++) pieces.push(b.readInt32LE(p + 16 + j * 4));
    if (pieces.some((x) => x <= 0 || (objectIds && !objectIds.has(x)))) return null;
    p += 16 + np * 4;
    const nd = b.readInt32LE(p); p += 4;
    if (nd < 1 || nd > 8) return null;
    const bonus = [];
    for (let j = 0; j < nd; j++, p += 20) {
      const c = b.readInt32LE(p), dur = b.readFloatLE(p + 4), v = b.readInt32LE(p + 8), mult = b.readFloatLE(p + 12), req = b.readInt32LE(p + 16);
      if (c <= 0 || c > 1000 || req < 1 || req > 8 || !Number.isFinite(dur) || dur < 0 || !Number.isFinite(mult) || mult < 0 || mult > 1000) return null;
      bonus.push([req, c, v, +dur.toFixed(3)]);
    }
    sets.push({ id, area, rarity, pieces, bonus });
  }
  return { sets, end: p };
}

// The table has no text to anchor on: find runs that parse as a whole set list, keep the longest.
function readSets(b, errors, objectIds) {
  let best = null;
  // a set entry starts with: id, areaLevel, rarity (-1..4), piece count (1..8), then piece ids
  for (let p = 0; p + 32 < b.length; p += 4) {
    const np = b.readInt32LE(p + 16);
    if (np < 2 || np > 8) continue;
    const r = b.readInt32LE(p + 12);
    if (r < -1 || r > 4) continue;
    const n = b.readInt32LE(p);
    if (n < 5 || n > 400) continue;
    const id = b.readInt32LE(p + 4);
    if (id <= 0 || id > 10000) continue;
    const got = parseSetList(b, p, objectIds);
    if (got && (!best || got.sets.length > best.sets.length)) best = got;
  }
  if (!best) { errors.push('SetBonusesTable: not found'); return []; }
  // the table must read to its end: a list found inside another one would be shorter than the whole
  if (best.sets.length < 30) errors.push(`SetBonusesTable: only ${best.sets.length} sets read (expected about 70 in 1.3.0.7); check against a dump`);
  return best.sets;
}
