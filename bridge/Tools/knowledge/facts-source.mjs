// facts-source.mjs — reads the game-fact extraction bundles (session 코어키퍼-AI-캐릭터, work/2026-11/2026-11-10-정보추출
// and 2026-11-10-몬스터공격값) and puts them into the graph that build.mjs is making.
// Design: work/2026-11/2026-11-10-정보추출/연결-설계.md 3.1.
//
// The extraction JSON is the source of the values: nothing is typed over by hand here. An object's facts go on its
// o:<ObjectID> node per bundle; entries of another variation, and entries whose (id, variation) has several sources
// (duplicateKey), go under "variants" and are never merged into one.
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { OPEN_RULES, bannedNames, ruleForCharacter } from './facts-rules.mjs';
import { summonPatternKey, mortarFloorPatternKey } from './pattern-keys.mjs';

// bundle name (as in the extraction) -> the short key used on graph nodes
export const BUNDLE_KEYS = {
  'monster-attacks': 'attacks', '몬스터-특수공격': 'special', '몬스터-행동': 'behaviour', '환경-타일': 'tile',
  '농사-생물': 'farm', '아이템-사용': 'item', '설치물-기지': 'base', '피해-계산': 'damage',
};
export const BUNDLE_KO = { attacks: '몬스터 공격', special: '특수 공격', behaviour: '행동', tile: '환경·타일', farm: '농사·생물', item: '아이템 사용', base: '설치물·기지', damage: '피해 계산' };

const sha = (f) => crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex');
const readJson = (f) => JSON.parse(fs.readFileSync(f, 'utf8').replace(/^﻿/, ''));

// Bundle files under the given folders: <folder>/monster-attacks.json, <folder>/<bundle>/<bundle>.json, or the folder
// itself being one bundle's folder. Other JSON files there (hand checks, notes) are not looked at.
export function findBundles(folders) {
  const found = new Map();
  const add = (name, file) => {
    if (!fs.existsSync(file)) return;
    if (found.has(name) && path.resolve(found.get(name)) !== path.resolve(file)) throw new Error(`facts bundle ${name} found twice: ${found.get(name)} and ${file}`);
    found.set(name, file);
  };
  for (const f of folders) {
    if (!fs.existsSync(f) || !fs.statSync(f).isDirectory()) throw new Error(`--facts folder not found: ${f}`);
    const dirs = [f, ...fs.readdirSync(f, { withFileTypes: true }).filter((e) => e.isDirectory()).map((e) => path.join(f, e.name))];
    for (const d of dirs) {
      add('monster-attacks', path.join(d, 'monster-attacks.json'));
      const b = path.basename(d);
      if (BUNDLE_KEYS[b]) add(b, path.join(d, `${b}.json`));
    }
  }
  return [...found].map(([name, file]) => ({ name, key: BUNDLE_KEYS[name], file }));
}

function readBundle(b) {
  const json = readJson(b.file);
  if (json.version !== 1 || !json.inputs || !Array.isArray(json.objects)) throw new Error(`not a facts bundle (version 1, inputs, objects): ${b.file}`);
  return { ...b, sha256: sha(b.file), json };
}

// Copies the bundles into <dir>/facts/ (the build's data folder) with a manifest, like the gear extraction's cache.
export function cacheFacts(bundles, dir, buildid) {
  const out = path.join(dir, 'facts');
  fs.rmSync(out, { recursive: true, force: true });
  fs.mkdirSync(out, { recursive: true });
  const list = [];
  for (const b of bundles) {
    fs.copyFileSync(b.file, path.join(out, `${b.name}.json`));
    list.push({ name: b.name, key: b.key, from: b.file, sha256: sha(b.file) });
  }
  fs.writeFileSync(path.join(out, 'manifest.json'), JSON.stringify({ version: 1, build: +buildid, cached: new Date().toISOString(), bundles: list }, null, 1));
}

// The cached bundles of this build, or null when none were ever given.
export function loadFacts(dir, buildid) {
  const mf = path.join(dir, 'facts', 'manifest.json');
  if (!fs.existsSync(mf)) return null;
  const m = readJson(mf);
  if (m.build !== +buildid) throw new Error('cached facts extraction belongs to another build');
  return m.bundles.map((b) => {
    const r = readBundle({ name: b.name, key: b.key, file: path.join(dir, 'facts', `${b.name}.json`), from: b.from });
    if (r.sha256 !== b.sha256) throw new Error(`cached facts bundle changed on disk: ${r.file}`);
    return r;
  });
}

// Whether the bundles are of this game build. The extraction records only the hashes of its inputs, so:
//   1. every bundle must name the same objects.json / components.jsonl / dump.json;
//   2. when the pinned game-source folder is at hand (게임원본-상호작용: code-manifest.json has the Steam build,
//      raw-hash-after.json the hash of raw/objects.json), that build must be the installed one and objects.json the
//      one the bundles read — the same level as the gear extraction's build check;
//   3. else the bundles must have read the very dump.json this build's data folder holds.
// Neither possible: refused (as a gear extraction of another build is).
export function verifyFacts(bundles, { buildid, dumpFile, sourceRoot }) {
  const check = { inputs: null, source: null, dump: null };
  const first = bundles[0].json.inputs;
  for (const b of bundles) for (const f of ['objects.json', 'components.jsonl', 'dump.json'])
    if (b.json.inputs[f] !== first[f]) throw new Error(`facts bundles read different inputs (${f}): ${bundles[0].name} vs ${b.name}`);
  check.inputs = { 'objects.json': first['objects.json'], 'components.jsonl': first['components.jsonl'], 'dump.json': first['dump.json'] };
  if (dumpFile && fs.existsSync(dumpFile)) check.dump = sha(dumpFile) === first['dump.json'] ? 'same' : 'differs';
  const cm = sourceRoot && path.join(sourceRoot, 'code-manifest.json'), rh = sourceRoot && path.join(sourceRoot, 'raw-hash-after.json');
  if (cm && fs.existsSync(cm) && fs.existsSync(rh)) {
    const build = readJson(cm).steam_buildid;
    if (String(build) !== String(buildid)) throw new Error(`facts source snapshot is of build ${build}, install is ${buildid}`);
    const objects = readJson(rh).find((x) => /objects\.json$/i.test(x.Path || ''));
    if (!objects || objects.Hash.toLowerCase() !== first['objects.json']) throw new Error('facts bundles did not read the pinned raw/objects.json of the source snapshot');
    check.source = `build ${build}, raw/objects.json same (${sourceRoot})`;
  }
  if (!check.source && check.dump !== 'same') throw new Error(`cannot confirm the facts extraction is of build ${buildid}: give --facts-source <게임원본-상호작용 folder> (code-manifest.json, raw-hash-after.json), or build with the dump.json the extraction read`);
  return check;
}

export function readFacts(folders) { return findBundles(folders).map(readBundle); }

// ---------------------------------------------------------------- into the graph

const UNIT_KO = { permille: '천분율(값 10 = 1%)', percent: '퍼센트', flat: '그대로 더하는 수', flag: '있고 없음(값은 뜻 없음)', tenth_per_sec: '값/10 = 초당 수치',
  as_shown: '게임 문구에 보이는 그대로', game_text_shows_value_div_10: '게임 문구는 값/10으로 보임', unknown: '모름' };
const topicsOf = (title) => [...new Set(String(title || '').replace(/\[[^\]]*\]/g, ' ').split(/[\s,·/()→:=×+~-]+/).map((w) => w.trim()).filter((w) => w.length >= 2))];

// The monster-attack bundle has its own shape (추출지침 6절): the values sit on the entry, attacks carry summary + raw.
function attackFacts(o) {
  const { id, var: _v, sourceKey, ko, en, type, attacks, ...rest } = o;
  // (raw.disabled: the attack is switched off in the source and never fires — kept so that it is not told as an attack)
  return { ...rest, attacks: (attacks || []).map((a) => ({ kind: a.kind, class: a.class, damage: a.damage, damageRule: a.damageRule, ...(a.summary || {}), noSummary: a.summary ? undefined : true, disabled: a.raw?.disabled ? true : undefined,
    projectile: a.raw?.projectileID > 0 ? { id: a.raw.projectileID, variation: a.raw.projectileVariation || 0 } : undefined })) };
}

// G: { nodes, node(k, v), unresolved, objectName(id) }. Returns the counts for graph.sources.facts.
export function attachFacts(G, bundles, bossSummons = null) {
  const count = { objects: 0, variants: 0, duplicateSources: 0, rules: 0, openRules: 0, devRules: 0, closedByText: [], effectRules: 0, conditions: 0, unresolved: 0, summons: 0, byBundle: {} };
  const withFacts = new Set();
  const place = (key, e) => {
    const k = `o:${e.id}`;
    const n = G.node(k, {});
    if (n.id == null) { n.id = e.id; n.name ||= G.objectName(e.id) || String(e.id); }
    withFacts.add(k);
    if ((e.var || 0) === 0 && !e.dup && !(n.facts && key in n.facts)) { (n.facts ||= {})[key] = e.facts; if (e.sourceKey) (n.factSrc ||= {})[key] = e.sourceKey; }
    else { (n.variants ||= []).push({ b: key, var: e.var || 0, src: e.sourceKey || null, dup: e.dup ? 1 : undefined, facts: e.facts }); count.variants++; if (e.dup) count.duplicateSources++; }
  };
  const shooter = (proj, by) => { if (!(proj > 0)) return; const n = G.node(`o:${proj}`, {}); if (!(n.shotBy ||= []).includes(by)) n.shotBy.push(by); };
  for (const b of bundles) {
    const j = b.json, key = b.key;
    const c = (count.byBundle[b.name] = { entries: 0, unresolved: 0, rules: 0 });
    if (key === 'attacks') {
      for (const o of j.objects) { place(key, { id: o.id, var: o.var, sourceKey: o.sourceKey, facts: attackFacts(o) }); c.entries++; }
      for (const o of j.creaturesWithoutAttack || []) { place(key, { id: o.id, var: o.var, facts: { noAttack: true, classes: o.classes } }); c.entries++; }
      for (const p of j.projectiles || []) {
        const n = G.node(`o:${p.id}`, {});
        if (n.id == null) { n.id = p.id; n.name ||= G.objectName(p.id) || String(p.id); }
        const f = { usedBy: p.usedBy, speedRaw: p.speed, lifetimeSec: p.lifetime, damageRadius: p.raw?.damageRadius, raw: p.raw };
        withFacts.add(`o:${p.id}`);
        if ((p.var || 0) === 0) ((n.facts ||= {}).attacks ||= {}).projectile = f;
        else { (n.variants ||= []).push({ b: key, var: p.var, src: null, facts: { projectile: f } }); count.variants++; }
        for (const u of p.usedBy || []) shooter(p.id, `o:${String(u).split(':')[0]}`);
        c.entries++;
      }
    } else {
      for (const o of j.objects) {
        const facts = o.ref && Object.keys(o.ref).length ? { ...o.facts, _ref: o.ref } : o.facts;
        place(key, { id: o.id, var: o.var, sourceKey: o.sourceKey, dup: !!o.duplicateKey, facts });
        if (o.facts?.mortarShot?.projectile?.id) shooter(o.facts.mortarShot.projectile.id, `o:${o.id}`);
        c.entries++;
      }
    }
    for (const u of j.unresolved || []) {
      G.unresolved.push([`o:${u.id}`, `facts/${b.name}${u.var ? ` var ${u.var}` : ''}: ${u.reason}${u.class ? ` (${u.class})` : ''}: ${u.detail}`]);
      const n = G.node(`o:${u.id}`, {});
      if (!(n.gaps ||= []).some((x) => x[0] === key && x[1] === (u.var || 0) && x[2] === u.reason && x[3] === (u.class || ''))) n.gaps.push([key, u.var || 0, u.reason, u.class || '']);
      c.unresolved++; count.unresolved++;
    }
    for (const u of j.globalUnresolved || []) { G.unresolved.push(['facts', `${b.name}: ${u.reason}${u.class ? ` (${u.class})` : ''}: ${u.detail}`]); c.unresolved++; count.unresolved++; }
    // rules: r:f-<bundle key>-<id>. An extracted rule is developer-only unless facts-rules.mjs opens it; then the
    // node carries its character text (pub) and what was cut from the extraction's text to make it (pubCut).
    const banned = bannedNames(G);
    const put = (k, node, allowed, id, body, notes) => {
      const r = allowed ? ruleForCharacter(key, id, node.title, body, notes, banned) : { why: 'not listed' };
      G.node(k, { ...node, open: r.pub ? 1 : undefined, pub: r.pub || undefined, pubCut: r.pub && r.cut.length ? r.cut : undefined });
      count.rules++;
      if (r.pub) count.openRules++; else { count.devRules++; if (allowed) count.closedByText.push(`${k} (${r.why})`); }
    };
    for (const r of j.rules || []) {
      const body = r.formula ?? r.text ?? '';
      put(`r:f-${key}-${r.id}`, { id: `f-${key}-${r.id}`, title: r.title, topics: topicsOf(r.title), text: `${r.title} — ${body}${r.notes ? ` (참고: ${r.notes})` : ''}`,
        level: 'game', src: r.evidence || [], facts: key, verified: r.verified || undefined }, r.verified !== 'unverified' && (OPEN_RULES[key] || []).includes(r.id), r.id, body, r.notes);
      c.rules++;
    }
    // effect kinds (피해-계산 effects): the unit and meaning of a ConditionEffect, one rule each when read from code
    let noUnit = 0;
    for (const e of j.effects || []) {
      if (!e.unit && !e.meaning) { noUnit++; continue; }
      const body = `값의 단위: ${UNIT_KO[e.unit] || e.unit || '모름'}.${e.meaning ? ` ${e.meaning}` : ''}`;
      put(`r:f-effect-${e.name}`, { id: `f-effect-${e.name}`, title: `효과 종류 ${e.name}(번호 ${e.index})`, topics: ['효과', '단위', e.name], text: `효과 종류 ${e.name}(번호 ${e.index}) — ${body}`,
        level: 'game', src: e.evidence || [], facts: key, verified: e.verified }, e.verified === 'code', `effect-${e.name}`, body, null);
      count.effectRules++;
    }
    if (noUnit) { G.unresolved.push(['facts', `${b.name}: effect kinds without a unit read from code: ${noUnit}`]); count.unresolved++; }
    // conditions (피해-계산 conditions): the unit of each ConditionID on its c: node
    for (const cd of j.conditions || []) {
      if (!G.nodes[`c:${cd.id}`]) continue;
      G.node(`c:${cd.id}`, { unit: cd.unit || undefined, meaning: cd.meaning || undefined, unitBy: cd.verified || undefined });
      count.conditions++;
    }
  }
  count.summons = attachSummons(G, bossSummons, shooter);
  count.objects = withFacts.size;
  return count;
}

const isNonCombatDeathSpawn = (targetNode, name) => (
  targetNode?.type === 'Critter'
  || Boolean(targetNode?.facts?.base?.soulOrb)
  || Boolean(targetNode?.facts?.base?.merchant)
  || /SoulOrb$/.test(name || '')
  || name === 'SlimeMerchant'
);

export function attachSummons(G, bossSummons, shooterFn = null) {
  const shooter = shooterFn || ((proj, by) => {
    if (!(proj > 0)) return;
    const n = G.node(`o:${proj}`, {});
    if (!(n.shotBy ||= []).includes(by)) n.shotBy.push(by);
  });
  let total = 0;
  const addSummon = (node, rec) => {
    const list = (((node.facts ||= {}).special ||= {}).summons ||= []);
    const tileSig = rec.tile ? `${rec.tile.tileset?.v ?? ''}:${rec.tile.tileType?.v ?? ''}` : '';
    const sig = `${rec.via}|${rec.kind}|${rec.id ?? ''}|${rec.var ?? 0}|${rec.projId ?? ''}|${tileSig}|${rec.guaranteed ? 1 : 0}|${rec.patternKey}`;
    if (list.some((x) => {
      const xt = x.tile ? `${x.tile.tileset?.v ?? ''}:${x.tile.tileType?.v ?? ''}` : '';
      return `${x.via}|${x.kind}|${x.id ?? ''}|${x.var ?? 0}|${x.projId ?? ''}|${xt}|${x.guaranteed ? 1 : 0}|${x.patternKey}` === sig;
    })) return;
    list.push(rec);
    total++;
  };
  const attachMortarProducts = (shooterKey, shooterNode, projId, source) => {
    if (!(projId > 0)) return;
    shooter(projId, shooterKey);
    const projNode = G.nodes[`o:${projId}`];
    if (!projNode) return;
    const mp = projNode.facts?.special?.mortarProjectile;
    if (mp?.spawnTilesOnLand?.tileType && mp.spawnTilesOnLand.tileType.name !== 'none') {
      addSummon(shooterNode, {
        kind: 'floor',
        via: 'mortar',
        projId,
        tile: mp.spawnTilesOnLand,
        source,
        patternKey: mortarFloorPatternKey(projId),
      });
    }
    if (mp?.spawnTilesOnGoingDown?.tileType && mp.spawnTilesOnGoingDown.tileType.name !== 'none') {
      addSummon(shooterNode, {
        kind: 'floor',
        via: 'mortar',
        projId,
        tile: mp.spawnTilesOnGoingDown,
        source,
        patternKey: mortarFloorPatternKey(projId),
      });
    }
    if (mp?.napalmOnLand?.id > 0) {
      const nid = mp.napalmOnLand.id;
      const nName = mp.napalmOnLand.name || G.nodes[`o:${nid}`]?.name || String(nid);
      addSummon(shooterNode, {
        kind: 'floor',
        via: 'mortar',
        id: nid,
        name: nName,
        var: mp.napalmOnLand.variation || 0,
        projId,
        source,
        patternKey: mortarFloorPatternKey(projId),
      });
    }
    const ds = projNode.facts?.behaviour?.deathSpawn;
    if (ds?.object?.id > 0) {
      const tid = ds.object.id;
      const tNode = G.nodes[`o:${tid}`];
      const tName = ds.object.name || tNode?.name || String(tid);
      if (!isNonCombatDeathSpawn(tNode, tName)) {
        const tvar = ds.variation || 0;
        addSummon(shooterNode, {
          kind: tNode?.type === 'Creature' ? 'creature' : 'hazard',
          via: 'mortar',
          id: tid,
          name: tName,
          var: tvar,
          projId,
          ...(ds.chance != null && ds.chance < 1 ? { chance: ds.chance } : {}),
          ...(ds.amount ? { amount: ds.amount } : {}),
          source,
          patternKey: summonPatternKey(tid, tvar, tName),
        });
      }
    }
  };

  // Group A: static prefab links (mortarShot -> mortarProjectile products, hatch, direct combat deathSpawn)
  for (const [k, n] of Object.entries(G.nodes)) {
    if (!k.startsWith('o:')) continue;
    const mortarProjId = n.facts?.special?.mortarShot?.projectile?.id;
    if (mortarProjId > 0) attachMortarProducts(k, n, mortarProjId, 'prefab');
    const h = n.facts?.special?.hatch;
    if (h?.spawns?.id > 0) {
      const tid = h.spawns.id, tvar = h.spawns.variation || 0;
      const tName = h.spawns.name || G.nodes[`o:${tid}`]?.name || String(tid);
      addSummon(n, {
        kind: 'creature',
        via: 'hatch',
        id: tid,
        name: tName,
        var: tvar,
        ...(h.spawnCount ? { amount: h.spawnCount } : {}),
        source: 'prefab',
        patternKey: summonPatternKey(tid, tvar, tName),
      });
    }
    const ds = n.facts?.behaviour?.deathSpawn;
    if ((n.type === 'Creature' || k === 'o:3195') && ds?.object?.id > 0) {
      const tid = ds.object.id;
      const tNode = G.nodes[`o:${tid}`];
      const tName = ds.object.name || tNode?.name || String(tid);
      if (!isNonCombatDeathSpawn(tNode, tName)) {
        const tvar = ds.variation || 0;
        addSummon(n, {
          kind: tNode?.type === 'Creature' ? 'creature' : 'hazard',
          via: 'deathSpawn',
          id: tid,
          name: tName,
          var: tvar,
          ...(ds.chance != null && ds.chance < 1 ? { chance: ds.chance } : {}),
          ...(ds.amount ? { amount: ds.amount } : {}),
          source: 'prefab',
          patternKey: summonPatternKey(tid, tvar, tName),
        });
      }
    }
  }

  // Group B/C: verified decompiled boss summons & runtime mortar/projectile swaps
  if (bossSummons?.entries) {
    const verifyNode = (id, expectedName, ctx) => {
      const k = `o:${id}`;
      const n = G.nodes[k];
      if (!n) throw new Error(`boss-summons ${ctx}: node ${k} (${expectedName}) not found in graph`);
      if (n.name !== expectedName) throw new Error(`boss-summons ${ctx}: node ${k} name mismatch (got ${n.name}, want ${expectedName})`);
      return n;
    };
    for (const [k, entry] of Object.entries(bossSummons.entries)) {
      const bossNode = verifyNode(entry.id, entry.name, k);
      for (const s of entry.summons || []) {
        verifyNode(s.id, s.name, `${k} summon`);
        addSummon(bossNode, { ...s });
      }
      for (const rm of entry.runtimeMortars || []) {
        verifyNode(rm.id, rm.name, `${k} runtimeMortar`);
        const list = (((bossNode.facts ||= {}).special ||= {}).runtimeMortars ||= []);
        if (!list.some((x) => x.id === rm.id)) list.push({ id: rm.id, name: rm.name });
        attachMortarProducts(k, bossNode, rm.id, 'decomp');
      }
      for (const rp of entry.runtimeProjectiles || []) {
        verifyNode(rp.id, rp.name, `${k} runtimeProjectile`);
        shooter(rp.id, k);
        const list = (((bossNode.facts ||= {}).attacks ||= {}).runtimeProjectiles ||= []);
        if (!list.some((x) => x.id === rp.id)) list.push({ id: rp.id, name: rp.name });
      }
    }
  }
  return total;
}
