// names-extra.mjs — the game's own names for objects the dump left without one (2026-11-12 기억정비).
// The mod's dump takes item names from the game at runtime; bosses, the Core and a few others came back empty
// ("ko":"" for SlimeBoss, TheCore …). The game still has their names as I2 localization terms keyed by the same
// ObjectID name: Names/<ObjectName> (bosses), Items/<ObjectName>, MapMarkers/<ObjectName> (the Core). This reads
// those terms from the install's resources.assets (read only) for every object of the graph without a Korean name
// and writes names-extra.json (locally built by setup.cmd kg-build in user deployments). kg.mjs applies matching
// ObjectID names on load (warning if the file's build differs); a name the graph already has is never replaced.
// Terms with other prefixes are left out on purpose: WeaponSecondary/<name> is a description, not a name.
//
// Usage: node names-extra.mjs [--data <Tools/knowledge/data>] [--game <Core Keeper install>] [--out <file>]
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { loadGraph } from './kg.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const arg = (k, d) => { const i = process.argv.indexOf(`--${k}`); return i > 0 ? process.argv[i + 1] : d; };
const DATA = arg('data', path.join(HERE, 'data'));
const GAME = arg('game', 'C:/Program Files (x86)/Steam/steamapps/common/Core Keeper');
const OUT = arg('out', path.join(HERE, 'names-extra.json'));
export const NAME_PREFIXES = ['Names/', 'Items/', 'MapMarkers/'];

const g = loadGraph(DATA, { extraNames: false });
const res = path.join(GAME, 'CoreKeeper_Data', 'resources.assets');
const b = fs.readFileSync(res);

// one I2 term at offset s (its string), length L: the language columns, or null
function langsAt(s, L) {
  let p = (s + L + 3) & ~3;
  p += 4;   // term type
  const n = b.readInt32LE(p); p += 4;
  if (n < 2 || n > 40) return null;
  const langs = [];
  for (let k = 0; k < n; k++) {
    const m = b.readInt32LE(p); p += 4;
    if (m < 0 || m > 20000 || p + m > b.length) return null;
    langs.push(b.toString('utf8', p, p + m)); p = (p + m + 3) & ~3;
  }
  return langs;
}
const clean = (s) => String(s || '').replace(/<[^>]*>/g, '').replace(/\s+/g, ' ').trim();

const out = [];
for (const [k, n] of Object.entries(g.nodes)) {
  if (!k.startsWith('o:') || n.ko || !n.name || n.name === 'None') continue;
  for (const pre of NAME_PREFIXES) {
    const term = `${pre}${n.name}`, tb = Buffer.from(term);
    let hit = null;
    for (let i = b.indexOf(tb); i >= 0 && !hit; i = b.indexOf(tb, i + 1)) {
      if (i < 4 || b.readInt32LE(i - 4) !== tb.length) continue;   // the whole term string, not a longer one's part
      let langs; try { langs = langsAt(i, tb.length); } catch { continue; }
      if (!langs) continue;
      const ko = clean(langs.find((x) => /[가-힣]/.test(x)));
      if (ko) hit = { k, name: n.name, ko, en: clean(langs[0]) || undefined, term };
    }
    if (hit) { out.push(hit); break; }
  }
}
const doc = {
  build: g.game.steamBuildId, from: res, sha256: crypto.createHash('sha256').update(b).digest('hex'),
  made: new Date().toISOString(), prefixes: NAME_PREFIXES, names: out,
};
fs.mkdirSync(path.dirname(OUT), { recursive: true });
const tmpOut = `${OUT}.tmp.${process.pid}`;
try {
  fs.writeFileSync(tmpOut, `${JSON.stringify(doc, null, 1)}\n`);
  fs.renameSync(tmpOut, OUT);
} finally {
  fs.rmSync(tmpOut, { force: true });
}
console.log(`names-extra: ${out.length} names for build ${doc.build} -> ${OUT}`);
for (const x of out) console.log(`  ${x.k} ${x.name} = ${x.ko} (${x.term})`);
