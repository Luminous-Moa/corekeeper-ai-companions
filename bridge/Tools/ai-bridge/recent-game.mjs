// Only public, static game facts. Per createPlan and world/member, inside the same busy section as prefetch.
import { currentGameResult } from './memquery.mjs';

export const LIMIT = 6, LIFE = 3;
const keyOf = e => e.op + ':' + e.target;

function blockOf(shown) {
  if (!shown.length) return '';
  const lines = shown.map(e => `[${e.id}] ${e.op} ${e.target} (보고 ${e.report}, ${e.at.slice(0, 16).replace('T', ' ')} UTC, 이번 포함 ${e.left}회) ${e.summary}`.replace(/\s+/g, ' '));
  return ['최근 게임 조회 (이미 확인함, 이번 새 조회 우선)', ...lines].join('\n');
}

export class RecentGameStore {
  constructor() {
    this.members = new Map();
    this.nextId = 1;
  }

  begin(key, { report_id: report, goal_rev: rev }, ctx) {
    const restart = report < this.members.get(key)?.report;
    if (restart) this.members.delete(key);
    const state = this.members.get(key) || { entries: [] };
    const retry = state.report === report && state.rev === rev;

    // Keep the last displayed version for retries, even on its final appearance. Recheck visibility every time.
    const current = e => {
      try { return currentGameResult(ctx, e); } catch { return false; }
    };
    if (ctx) {
      state.entries = state.entries.filter(current);
      if (retry) state.shown = state.shown.filter(current);
    }
    const pending = [], delivered = [];
    let shown, sent = false;
    return {
      restart, retry,
      // Queries are staged until the next successful CLI call. The automatic front never uses these options.
      queryOptions: {
        ruleHistory: {},
        onGameResult: result => {
          if (!retry) pending.push({ ...result, report, at: new Date().toISOString(), left: LIFE });
        },
      },
      display() {
        if (!ctx) return '';
        const prefetched = new Set(pending.map(keyOf));
        shown = retry ? state.shown : state.entries.filter(e => !prefetched.has(keyOf(e)));
        return blockOf(shown);
      },
      delivered() {
        sent = true;
        delivered.push(...pending.splice(0));
      },
      finish: keep => {
        if (!sent || retry) return;
        // Even a no-search decision can reserve a search for later. It displayed no entries.
        if (!ctx) {
          this.members.set(key, { report, rev, shown: [], entries: state.entries });
          return;
        }
        // Replacements rank before renewals, which rank before unexpired older facts.
        const fresh = new Map();
        for (const result of delivered) {
          fresh.delete(keyOf(result));
          fresh.set(keyOf(result), { ...result, id: 'g' + this.nextId++ });
        }
        const ids = new Set(keep);
        const renewed = [], remaining = [];
        for (const e of shown) {
          if (fresh.has(keyOf(e))) continue;
          if (ids.has(e.id)) renewed.push({ ...e, left: LIFE });
          else if (e.left > 1) remaining.push({ ...e, left: e.left - 1 });
        }
        const entries = [...Array.from(fresh.values()).reverse(), ...renewed, ...remaining].slice(0, LIMIT);
        this.members.set(key, { report, rev, shown, entries });
      },
    };
  }
}
