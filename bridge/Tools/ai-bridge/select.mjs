// select.mjs — prompt selection for one upper-LLM call (called by assemble.mjs before reportTurn).
// Three switches, each on by default, each with a config key and a mark file in the logs folder (no restart):
//   cut   (selectCut,   logs/select-cut.off)   : list fields over 2,500 chars are cut, with a mark (select-report.mjs)
//   facts (selectFacts, logs/select-facts.off) : condition search (wanted item -> open recipe -> checked against bag,
//                                                chests, and stations) + short knowledge lines for host mentions
//                                                and maintenance shortages (select-retrieve.mjs)
//   brief (selectBrief, logs/select-brief.off) : splits brief into a fixed system prompt and a per-call varying front
//                                                block (select-brief.mjs). Off: whole brief.md plus brief-select.md
// All three off, or master off (promptSelect: false or logs/prompt-select.off): sends the full brief and report.
// While any switch is on, host.name is added when the bridge knows the host's real name.
// Any exception in select(): assemble.mjs falls back to the full brief and report and logs the error.
import fs from 'node:fs';
import path from 'node:path';
import { cutReport } from './select-report.mjs';
import { formatBaseChests } from './select-base-chests.mjs';
import { formatCook } from './select-cook.mjs';
import { retrieve, viewForCall, loadTable } from './select-retrieve.mjs';
import { makeSideBundle, isSideBundle, sideMeta } from './sidefacts.mjs';
import { readStock } from './stock.mjs';
import { readGoalFacts } from './goalfacts.mjs';
import { readEventsFacts, sliceEventsFacts } from './eventsfacts.mjs';
import { readGearFacts } from './gearfacts.mjs';
import { readVitalsFacts } from './vitalsfacts.mjs';
import { readWorldFacts } from './worldfacts.mjs';
import { readObsFacts } from './obsfacts.mjs';
import { splitBrief, composeBrief, isSlim, slimBrief } from './select-brief.mjs';

// Validates all seven raw side-fact payloads from a POST body once per call boundary.
// Never trusts a wire `.known` field and never caches across reports.
export function readSideBundle(body, report = null) {
  const b = body && typeof body === 'object' ? body : {};
  const r = report ?? b.report ?? null;
  return makeSideBundle({
    stock: readStock(b.stock),
    goal: readGoalFacts(b.goal_facts),
    events: readEventsFacts(b.events_facts, r),
    gear: readGearFacts(b.gear_facts),
    vitals: readVitalsFacts(b.vitals_facts),
    world: readWorldFacts(b.world_facts),
    obs: readObsFacts(b.obs_facts),
  });
}

// The bridge's reference clock for one report: body.report_unix (unix seconds when the mod built the report),
// else recvAt / 1000 so ago_s values stay aligned even when the mod holds a report briefly before sending.
export const asOfSec = (body, recvAt) => (Number.isFinite(body?.report_unix) && body.report_unix > 0 ? body.report_unix : recvAt / 1000);
export const FACTS_HEAD = '프로그램이 찾아 넣은 사실(열린 게임 지식과 이번 보고로 계산한 것, 지시가 아님):';
export const SWITCHES = { cut: ['selectCut', 'select-cut.off'], facts: ['selectFacts', 'select-facts.off'], brief: ['selectBrief', 'select-brief.off'] };
const KEEP_CALLS = 2;   // an answer's goal kinds bring their usage sections for this many next calls
const DO_KIND = { unequip: 'equip', hold: 'equip', drop: 'equip', give: 'equip' };

// briefRaw: brief.md with its query guide in (memquery.mjs withQueryGuide) and {{name}} still in it. logsDir: where the mark files are.
export function createSelector({ game = null, briefRaw, cfg = {}, logsDir = null, table = loadTable(), split = null, multiMember: defaultMultiMember = false }) {
  const S = split || splitBrief(briefRaw);
  const last = new Map();   // world/member -> {kinds, left}
  const marked = (file) => !!logsDir && fs.existsSync(path.join(logsDir, file));
  const switches = () => {
    const master = cfg.promptSelect !== false && !marked('prompt-select.off');
    return Object.fromEntries(Object.entries(SWITCHES).map(([k, [key, file]]) => [k, master && cfg[key] !== false && !marked(file)]));
  };
  return {
    brief: { ok: S.ok, why: S.why || '', notes: S.notes || [] },
    switches,
    on: () => Object.values(switches()).some(Boolean),
    // the goal kinds of an answer (goal.do, plan[].do), remembered for the next calls of that character
    note(pk, answer) {
      const kinds = [answer?.goal, ...(Array.isArray(answer?.plan) ? answer.plan : [])].map((g) => g && typeof g.do === 'string' && (DO_KIND[g.do] || g.do)).filter((k) => k && table.goals[k]);
      if (kinds.length) last.set(pk, { kinds: [...new Set(kinds)], left: KEEP_CALLS });
    },
    // Raw side inputs (stock, goalFacts, ...) are validated once per call unless a validated `side` bundle is supplied.
    // Missing or invalid side values produce warnings and unknown state (never falling back to report text).
    select({ pk = '', report, view = null, name, hostName = '', prefetched = false, recall = true, canRecall = recall, mem = null, nowSec = null, stock = null, goalFacts = null, eventsFacts = null, gearFacts = null, vitalsFacts = null, worldFacts = null, obsFacts = null, side = null, hints = null, multiMember = defaultMultiMember }) {
      const t0 = performance.now();
      if (!report || typeof report !== 'object' || Array.isArray(report)) throw new Error('the report is not an object');   // plan.mjs then sends it as it is
      const sw = switches();
      const lk = last.get(pk);
      const lastKinds = lk ? lk.kinds : [], lastLeft = lk ? lk.left : 0;
      if (lk && --lk.left <= 0) last.delete(pk);
      const S0 = isSideBundle(side) ? side : makeSideBundle({
        stock: readStock(stock),
        goal: readGoalFacts(goalFacts),
        events: readEventsFacts(eventsFacts, report),
        gear: readGearFacts(gearFacts),
        vitals: readVitalsFacts(vitalsFacts),
        world: readWorldFacts(worldFacts),
        obs: readObsFacts(obsFacts),
      });
      const ef = S0.events;
      const R = retrieve(report, { game, view: game && sw.facts ? viewForCall(game, view, report, null, null, null, S0) : null, table, lastKinds, conditions: sw.facts, mem, nowSec, side: S0 });
      const host = hostName || (ef.known ? [...ef.chat].reverse().find((c) => c.host && c.from_real && c.from)?.from : '') || '';
      // Secondary list safety cap applies to slim reports as well when selectCut is enabled.
      const slim = isSlim(report);
      const cut = sw.cut ? cutReport(report, { forced: R.forced, skipNames: [host, name] }) : { report: { ...report }, cuts: [] };
      const cutEvents = cut.cuts.some((c) => c.id === 'chat') ? sliceEventsFacts(ef, cut.report) : ef;
      const sideForBrief = cutEvents === ef ? S0 : makeSideBundle({ ...S0, events: cutEvents });
      const baseChests = formatBaseChests(cut.report, { side: sideForBrief, game, search: R, sw, canRecall });
      const cookFmt = formatCook(baseChests.report, { side: sideForBrief, game, search: R, canRecall });
      const out = cookFmt.report;
      let hostAdded = false;
      const hostObj = out.state?.world?.host;
      if (host && hostObj && typeof hostObj === 'object' && !Array.isArray(hostObj) && !('name' in hostObj)) {
        out.state = {
          ...out.state,
          world: {
            ...out.state.world,
            host: { ...hostObj, name: host },
          },
        };
        hostAdded = true;
      }
      const ask = [...R.goals.keys()].flatMap((g) => table.goals[g]?.brief || []);
      const B = composeBrief(S, { report: out, name, ask, prefetched, recall, sw, side: sideForBrief, hints, multiMember });
      const brief = slim ? slimBrief(B.brief) : B.brief;
      const facts = R.facts.length ? `${FACTS_HEAD}\n${R.facts.map((l) => `- ${l}`).join('\n')}` : '';
      const reportChars = JSON.stringify(report).length, sentChars = JSON.stringify(out).length;
      return {
        report: out, brief, varying: B.varying, split: B.split, facts, cuts: cut.cuts, search: R, side: sideForBrief,
        noWayChests: R.noWayChests || [],
        log: {
          on: true, switches: sw, slim: slim || undefined, report_chars: reportChars, sent_chars: sentChars, cuts: cut.cuts.map((c) => ({ list: c.id, n: c.n, m: c.m })),
          base_chest_lod: baseChests.applied ? baseChests.lod : undefined,
          base_chest_changed: baseChests.changed || undefined,
          base_chest_warn: baseChests.warns.length ? baseChests.warns : undefined,
          cook_lod: cookFmt.applied ? cookFmt.lod : undefined,
          cook_shown: cookFmt.applied ? cookFmt.shown : undefined,
          cook_more: cookFmt.applied ? cookFmt.more : undefined,
          sections: B.sections, dropped: B.dropped, field_lines: B.fields ? B.fields.length : null, varying_ids: B.varyingIds || undefined,
          // brief_chars: fixed system prompt + varying turn header; fixed_chars / varying_chars record each part.
          brief_chars: brief.length + B.varying.length, brief_head_chars: brief.length, fixed_chars: brief.length, varying_chars: B.varying.length, brief_note: S.ok ? undefined : S.why,
          facts: R.facts.length, fact_chars: facts.length, seeds: R.seeds.map((s) => `${s.name}${s.n == null ? '' : `×${s.n}`}`), goals: [...R.goals.keys()], situations: R.situations,
          stops: R.stops, closed: R.closed, last_kinds: lastKinds.length ? lastKinds : undefined, last_left: lastKinds.length ? lastLeft : undefined, stock_scopes: sideMeta(S0.stock)?.scopesCount ?? 0, stock_warning: S0.stock.warning || undefined, goal_facts_warning: S0.goal.warning || undefined, events_facts_warning: ef.warning || undefined, gear_facts_warning: S0.gear.warning || undefined, vitals_facts_warning: S0.vitals.warning || undefined, world_facts_warning: S0.world.warning || undefined, obs_facts_warning: S0.obs.warning || undefined, lack: R.lack?.length ? R.lack : undefined, order_graph: R.orderGraph, host_name: hostAdded, ms: Math.round((performance.now() - t0) * 10) / 10,
        },
      };
    },
  };
}
