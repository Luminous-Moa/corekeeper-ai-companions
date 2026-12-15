// memcatalog.mjs — the game-knowledge catalog package for the world memory database (기억 통합 SQLite 단계 C, 2026-11-15;
// design work/2026-11/2026-11-15-기억통합설계/design.md 5.1, 8.3; report impl-c.md).
// The package is the knowledge graph exactly as the bridge loads it (kg.loadGraph: graph.json of data/current.txt with
// the extra names of names-extra.json) in one JSON file the mod's single writer imports (Core/AIMemDb.cs, record
// AIMemCatalogImport): nothing here writes a database. The graph's own version and source information is kept as it is
// (game build, sources with their hashes and checks, unresolved).
//   catalog_id  kg-<steam build>-<12 hex of the SHA-256 of the canonical nodes + edges>: the same graph = the same id
//   data_hash   that SHA-256 whole; counts {nodes, edges} (the writer checks them against the file)
//   current.txt "<catalog id> <SHA-256 of the package file's bytes>" — what the mod reads to post the import
// The bytes are deterministic for one graph (no time in the file), so exporting again gives the same id and bytes.
// Usage:
//   node Tools/knowledge/memcatalog.mjs [--data <KG data dir, default KG_DATA or Tools/knowledge/data>] --out <dir>
//   (for the game: --out "<persistentDataPath>/AIPlayers/memsql-catalog"; used while the memory database is on: by default, unless AIPlayers/memsql.off)
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import * as kg from './kg.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const FORMAT = 'ck-memcatalog/1';
const sha256 = (s) => crypto.createHash('sha256').update(s).digest('hex');

// a graph object (nodes, edges, sources, unresolved, game) -> { id, text (the file), fileSha, dataHash }
export function packageOf(g) {
  const nodes = {};
  for (const k of Object.keys(g.nodes).sort()) nodes[k] = g.nodes[k];
  const edges = g.edges.map((e) => (e.length > 3 && e[3] != null ? [e[0], e[1], e[2], e[3]] : [e[0], e[1], e[2]]));
  const dataHash = sha256(JSON.stringify({ nodes, edges }));
  const build = g.game?.steamBuildId ?? 'unknown';
  const id = `kg-${build}-${dataHash.slice(0, 12)}`;
  const doc = {
    format: FORMAT, catalog_id: id, data_hash: dataHash, game: g.game ?? null, graph_version: g.version ?? null, built: g.built ?? null,
    counts: { nodes: Object.keys(nodes).length, edges: edges.length },
    sources: g.sources ?? null, unresolved: g.unresolved ?? [], nodes, edges,
  };
  const text = JSON.stringify(doc);
  return { id, text, fileSha: sha256(Buffer.from(text, 'utf8')), dataHash, counts: doc.counts };
}

// write <out>/<id>.json and <out>/current.txt (the package file first, so current.txt never names a missing file).
// When <out>/<id>.json already holds a valid package with the same data_hash and counts, keep its bytes and SHA so
// rebuilding an unchanged graph with a newer timestamp never changes file_sha256 for the same catalog_id.
export function writePackage(g, out) {
  const p = packageOf(g);
  fs.mkdirSync(out, { recursive: true });
  const file = path.join(out, `${p.id}.json`);
  let text = p.text, fileSha = p.fileSha, reused = false;
  if (fs.existsSync(file)) {
    try {
      const existingBuf = fs.readFileSync(file);
      const existingText = existingBuf.toString('utf8');
      const existing = JSON.parse(existingText);
      if (existing && existing.format === FORMAT && existing.catalog_id === p.id
        && existing.data_hash === p.dataHash
        && existing.counts?.nodes === p.counts.nodes && existing.counts?.edges === p.counts.edges) {
        text = existingText;
        fileSha = sha256(existingBuf);
        reused = true;
      }
    } catch { /* damaged file will be rewritten */ }
  }
  if (!reused) {
    const tmp = `${file}.tmp-${process.pid}`;
    fs.writeFileSync(tmp, text); fs.renameSync(tmp, file);
  }
  const cur = path.join(out, 'current.txt'), ctmp = `${cur}.tmp-${process.pid}`;
  fs.writeFileSync(ctmp, `${p.id} ${fileSha}\n`); fs.renameSync(ctmp, cur);
  return { ...p, text, fileSha, file };
}

if (import.meta.url === pathToFileURL(process.argv[1] || '').href) {
  const args = {};
  for (let i = 2; i < process.argv.length; i++) if (process.argv[i].startsWith('--')) args[process.argv[i].slice(2)] = process.argv[i + 1] && !process.argv[i + 1].startsWith('--') ? process.argv[++i] : true;
  const data = args.data || process.env.KG_DATA || path.join(HERE, 'data');
  if (!args.out) { console.error('usage: node memcatalog.mjs [--data <kg data>] --out <dir>'); process.exit(2); }
  const g = kg.loadGraph(data);
  const r = writePackage(g, args.out);
  console.log(`catalog ${r.id}: ${r.counts.nodes} nodes, ${r.counts.edges} edges, ${r.text.length} bytes -> ${r.file} (sha256 ${r.fileSha.slice(0, 12)}…)`);
}
