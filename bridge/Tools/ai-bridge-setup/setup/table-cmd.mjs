// table-cmd.mjs — writes the user's config.json: set (one character's or role's way / model / effort, checked with the
// same rules as the bridge).
import fs from 'node:fs';
import path from 'node:path';
import { makeTable, defaults, configPath, readConfig, wayDefault, modelWarning } from '../../ai-bridge/llm/table.mjs';

export function writeConfig(f, cfg) {
  fs.mkdirSync(path.dirname(f), { recursive: true });
  const tmp = `${f}.${process.pid}.tmp`;
  try {
    fs.writeFileSync(tmp, JSON.stringify(cfg, null, 2) + '\n');
    fs.renameSync(tmp, f);
  } finally {
    fs.rmSync(tmp, { force: true });
  }
}
export const formatTableRow = (label, e) => `  ${label.padEnd(15)} ${String(e.way ?? '').padEnd(14)} ${e.model} ${e.effort}`;
export const tableLines = (t) => [
  ...Object.entries(t.characters).map(([id, e]) => formatTableRow(id, e)),
  ...Object.entries(t.roles).map(([id, e]) => formatTableRow(`role:${id}`, e)),
];

// Lines for the entries whose model does not look like their way's company (empty when none).
export const warningLines = (t) => [...Object.entries(t.characters), ...Object.entries(t.roles).map(([id, e]) => [`role:${id}`, e])]
  .map(([id, e]) => [id, modelWarning(e)]).filter(([, w]) => w).map(([id, w]) => `경고: ${id} — ${w}`);

// set <member> <way> [model] [effort] / set role:<front|roleCheck|exploreDir|bossTactic|moveTactic|precisionTactic> <way> [model] [effort]. Without a model the entry
// takes the way's default model and effort (wayDefault), so a way change never keeps the other company's model. A way change
// with a model and no effort takes the new way's default effort.
export async function set(ctx, [who, way, model, effort]) {
  if (!who || !way) { ctx.out('쓰는 법: setup.cmd set <claude|gpt|gemini|grok|role:front|role:roleCheck|role:exploreDir|role:bossTactic|role:moveTactic|role:precisionTactic> <방식> [모델] [강도]'); return 1; }
  const f = configPath(ctx.env);
  let cfg;
  try { cfg = readConfig(ctx.env); } catch (e) { ctx.out(e.message); return 1; }
  const group = who.startsWith('role:') ? 'roles' : 'characters', id = group === 'roles' ? who.slice(5) : who;
  const old = { ...defaults()[group][id], ...cfg[group]?.[id] }, byWay = wayDefault(group, id, way);
  const entry = model ? { ...(cfg[group]?.[id] || {}), way, model, ...(way !== old.way && byWay.effort ? { effort: byWay.effort } : {}) } : { way, ...byWay };
  if (effort) entry.effort = effort;
  const next = { ...cfg, [group]: { ...(cfg[group] || {}), [id]: entry } };
  let table;
  try { table = makeTable(next, defaults(), f); } catch (e) { ctx.out(e.message); return 1; }
  writeConfig(f, next);
  ctx.out(`저장함: ${f}`);
  for (const l of [...tableLines(table), ...warningLines(table)]) ctx.out(l);
  return 0;
}
