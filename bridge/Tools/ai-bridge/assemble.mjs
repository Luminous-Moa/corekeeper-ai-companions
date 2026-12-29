// assemble.mjs — the one place a decision's first input is put together from values already read: prompt selection
// (select.mjs, when the selector is on), the prefetched blocks in their order, the brief, and the turn (recall-loop.mjs
// reportTurn). plan.mjs calls it for every decision; Tools/prompt-compare/rebuild.mjs calls the same function of the tree it
// rebuilds, so the order of the parts lives here only. Nothing here reads files, the memory or the clock beyond what select
// reads from the values it is given; nothing here logs.
//
//   assemble({ selector, body, brief, blocks, searchNote, lasting, resultChain, itemNames }, select)
//     selector    select.mjs createSelector(...) or null (no selection)
//     body        the body the turn is built from when the selection is off or failed ({report_id, goal_rev, report, …})
//     brief       the whole brief (the slim one for a slim report) — kept when the selection is off or failed
//     blocks      {pf, front, recentGame, lastjoin, failCarried}: the prefetched blocks, in that order in the turn ('' / undefined: none)
//     searchNote, lasting: reportTurn's parts as they are
//     select      select()'s inputs but the prefetched flag: {pk, report, view, name, hostName, recall, mem, nowSec, stock, …};
//                 nowSec is also the time on the turn's first line
//   -> { brief, turn, prefetched, sel, selErr, error, turnBody, facts }
// The selection's prefetched flag is what the prefetch and the memory front gave (blocks.pf, blocks.front): the join-end
// block and the carried failures come after it. With the brief split (select brief.split) the varying part leads the turn
// and the report-number line goes to its end. Any exception of the selection: everything as with the selection off, sel
// null, selErr the stack's head (the log's), error the exception itself.
import { reportTurn } from './recall-loop.mjs';
import { clockAbs } from './memory.mjs';
import { supplyFacts } from './departure.mjs';
import { stripSoloCoop, stripSurfaceLastingAuthoring } from './select-brief.mjs';

export const BLOCK_ORDER = ['pf', 'front', 'recentGame', 'lastjoin', 'failCarried'];

const nonEmptyStr = (v) => typeof v === 'string' && v.trim().length > 0;

function reportFailRefsOf(side) {
  if (!side || typeof side !== 'object' || !side.goal?.known) return [];
  const raw = side.goal.shown_fail_refs;
  if (!Array.isArray(raw) || !raw.length) return [];
  const out = [], seen = new Set();
  for (const ref of raw) {
    if (!ref || !Number.isSafeInteger(ref.id) || ref.id <= 0 || seen.has(ref.id)) continue;
    seen.add(ref.id);
    out.push({ id: ref.id });
  }
  return out;
}

function reportNoWayChestsOf(side, report, sel, facts) {
  const out = new Set();
  const r = report && typeof report === 'object' && !Array.isArray(report) ? report : null;
  const shown = side?.stock?.has ? side.stock.nowayShown : null;
  if (r && shown) {
    const world = r.state?.world;
    const teamBase = world?.team?.base;
    const chests = world?.chests;
    const hasTeamBase = Array.isArray(teamBase) && teamBase.length > 0;
    if (hasTeamBase) {
      for (const [x, y] of shown.base || []) out.add(`chest:${x},${y}`);
    }
    if (Array.isArray(chests) && chests.length > 0 && (!(shown.base?.length) || hasTeamBase)) {
      const chestCut = Array.isArray(sel?.cuts) ? sel.cuts.find((c) => c.id === 'chests') : null;
      const keptIdx = chestCut && Array.isArray(chestCut.idx) ? new Set(chestCut.idx) : null;
      for (const [x, y, line] of shown.chests || []) {
        if (keptIdx ? keptIdx.has(line) : line < chests.length) out.add(`chest:${x},${y}`);
      }
    }
  }
  if (nonEmptyStr(facts) && Array.isArray(sel?.noWayChests)) {
    for (const w of sel.noWayChests) if (nonEmptyStr(w)) out.add(w);
  }
  return [...out];
}

export function assemble({ selector = null, body, brief, blocks = {}, searchNote = '', strategy = '', lasting = '', resultChain = '', itemNames = null }, select = {}) {
  let sel = null, selErr = '', error = null, turnBody = body, facts = '', lead = '', numberLast = false, out = brief;
  if (selector?.on()) {
    try {
      sel = selector.select({ ...select, prefetched: !!(blocks.pf || blocks.front) });
      turnBody = { ...body, report: sel.report }; facts = sel.facts;
      if (sel.brief) out = sel.brief;
      if (sel.split) { lead = sel.varying || ''; numberLast = true; }
    } catch (e) { sel = null; turnBody = body; facts = ''; lead = ''; numberLast = false; out = brief; selErr = String(e?.stack || e).slice(0, 300); error = e; }
  }
  if (!sel) out = stripSoloCoop(out, turnBody?.report, { multiMember: !!select?.multiMember });
  const activeSide = sel ? sel.side : (select?.side || null);
  const failRefs = reportFailRefsOf(activeSide);
  const noWayChests = reportNoWayChestsOf(activeSide, turnBody?.report, sel, facts);
  const prefetched = BLOCK_ORDER.map((k) => blocks[k]).filter(Boolean).join('\n\n');
  const outFacts = [facts, supplyFacts(activeSide, select), resultChain].filter(Boolean).join('\n\n');
  // Only the copies sent to the model use display names. Observation reads the originals.
  let displayTurnBody = turnBody;
  const parts = { time: select.nowSec > 0 ? clockAbs(select.nowSec, true) : '', bearing: blocks?.bearing || '', prefetched, searchNote, facts: outFacts, lead, numberLast, strategy, lasting };
  if (itemNames?.enabled) {
    const protectedNames = new Set([...itemNames.protectedNames(body.report), select.hostName, select.name].filter(Boolean));
    out = itemNames.translateText(out, { protectedNames: [], protectQuotes: false });
    const baseLines = itemNames.baseGradeLines({}, itemNames.baseGrades(activeSide?.stock) || {});
    displayTurnBody = { ...turnBody, report: itemNames.translateReport(turnBody.report, { protectedNames, baseLines }) };
    for (const key of ['bearing', 'prefetched', 'searchNote', 'facts', 'lead', 'strategy']) {
      parts[key] = itemNames.translateText(parts[key], { protectedNames, protectQuotes: key !== 'lead' });
    }
  }
  const turn = reportTurn(displayTurnBody, parts);
  return { brief: out, turn, prefetched, sel, selErr, error, turnBody, facts: outFacts, failRefs, noWayChests };
}

// Applies active Deep-Thought system tail and head strategy block onto a one-shot assembled brief + turn.
export function applyOneShotStrategy({ brief, turn, strategy = '', systemTail = '', itemNames = null, protectedNames = [] }) {
  const stripped = stripSurfaceLastingAuthoring(brief).trimEnd();
  const nextBrief = systemTail ? `${stripped}\n\n${String(systemTail).trim()}\n` : `${stripped}\n`;
  const sBlock = strategy
    ? (itemNames?.enabled ? itemNames.translateText(strategy, { protectedNames }) : strategy)
    : '';
  const nextTurn = sBlock ? `${sBlock}\n\n${turn}` : turn;
  return { brief: nextBrief, turn: nextTurn };
}
