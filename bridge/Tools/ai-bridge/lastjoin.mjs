// lastjoin.mjs — the hint "지난 접속에서 못 끝낸 호스트 지시" for the first calls after a join (접속 끝 지시 처리, 2026-11-15;
// session 코어키퍼-AI-캐릭터 work/2026-11/2026-11-15-접속끝-지시/design.md 2판 3절).
//
// The mod closes every open host instruction as 접속끝 when a join ends (an order event each, d.trigger session_end) and
// then writes session_end (the join's boundary). The instructions are not brought back; this module only reads those
// events from the memory index and words a block the bridge puts after the prefetched / front blocks of the turn. The
// character decides (set it again, ask the host, or do something else) — nothing here is forced.
//
// Pure: lastJoinHint() reads the index's events and the report, nothing else (no state, no files). plan.mjs imports it
// only while the switch lastJoinOrders is on (off: not imported, not called, no log field; the index does not even take
// the join-end events in, memgraph.mjs MemIndex joinEnd).
//
// The rules (design 3.2), in order — no block when:
//   1. there is no session_end (E = the last one by id);
//   2. two or more session_start after E (another join of a new process came between: "바로 전 접속만", counted in this
//      world's record);
//   2a. three or more plan_result after E, whatever their result (검수 R1: no loop of a hint that keeps being refused);
//   3. an accepted plan_result after E (the hint was taken up; dropped and failed do not use it up, nor a call that left
//      no plan_result). HEAD 결정 4 (구현 검수 권고 3): an accepted one whose decision is set-refused (the mod refused the
//      goal the answer set) does not use it up either, like failed; talk-only and hold-refuse do;
//   4. more than maxGapHours (real time) since E;
//   5. no order closed at E: the items are the order events with trigger session_end of E's sess, after the last
//      session_end / session_start before E (E.d.orders' ids repeat across processes: only a cross-check);
//   6. every item is in the report's state.work.host_orders already (the same words, AIHostOrders.SameWords);
//   7. every item left is in skipWords: the host words the turn's lasting block carries (lasting.mjs skipWordsOf — the
//      member's open standing items and the world's direction). Those are told there; this block keeps the one-time ones.

export const DEFAULT_MAX_GAP_HOURS = 72;
const TEXT_MAX = 160;   // the mod's order text field (AIJoinEnd.OrderD; 160 letters)
const NOT_TAKEN = new Set(['set-refused']);   // accepted plan_result decisions that do not use the hint up (HEAD 결정 4)

// at most n code points (HEAD 결정 5: an emoji's surrogate pair is never split), "…" after a cut
export function cutText(s, n = TEXT_MAX) {
  const cps = Array.from(String(s ?? ''));
  return cps.length > n ? `${cps.slice(0, n).join('')}…` : cps.join('');
}

// AIHostOrders.SameWords: spaces folded, case ignored
export function sameWords(t) {
  return String(t ?? '').trim().split(/\s+/).filter(Boolean).join(' ').toLowerCase();
}

const STATE_KO = { 따름: '하던 중', 미룸: '미뤄 둠', 막힘: '막혀 있었음' };

function gapText(sec) {
  if (sec < 600) return `방금 다시 들어왔다(지난 접속이 ${Math.max(1, Math.round(sec / 60))}분 전에 끝남). 그때 닫혔고 지금 지시 목록에는 없다`;
  if (sec < 5400) return `지난 접속이 약 ${Math.round(sec / 60)}분 전에 끝나며 닫혔다. 지금 지시 목록에는 없다`;
  if (sec < 48 * 3600) return `지난 접속이 약 ${Math.round(sec / 3600)}시간 전에 끝나며 닫혔다. 지금 지시 목록에는 없다`;
  return `지난 접속이 약 ${Math.round(sec / 86400)}일 전에 끝나며 닫혔다. 지금 지시 목록에는 없다`;
}

function itemLine(o, hostName) {
  const raw = String(o.text || '');
  const text = cutText(raw);
  const note = String(o.note || '').trim();
  // 검수 권고 5 (HEAD 결정 2026-11-16): the note is the reason written down then (by the character or by the mod: the record does not say which), not a fact of the game — said as such, its source not named
  // (memgraph F2 says "<member>의 해석 … (관찰 아님)" the same way). Without a note: the state's own words (the game's)
  const wrote = note ? `그때 적힌 까닭: "${note}"` : '';
  const then = o.was === '받음' ? `그때 답하기 전${wrote ? `(${wrote})` : ''}` : `그때 ${o.was || '상태 모름'}(${wrote || STATE_KO[o.was] || '상태 모름'})`;
  if (/^\/ai goal\b/.test(raw)) return `- "${text}" — ${then}`;
  const h = o.host || hostName || '호스트';
  return `- ${h}의 말 "${text}" — ${then}`;
}

// ev: the memory index's events (memgraph MemIndex.ev: id, kind, t (unix s), sess, and for an order text / was / now /
// host / atEnd / note; for a plan_result result). report: this call's report as the mod sent it (before selection).
// trigger: report.wake.trigger. nowSec: this call's time (unix s). hostName: the index's host name (an order without one).
// skipWords: a Set of folded host words (rule 7), or null. Returns { block: '' | the text, log: { e, items, given,
// skipped_why } } (log is plan.mjs's last_join field).
export function lastJoinHint({ ev, report = {}, goalFacts = null, side = null, nowSec, maxGapHours = DEFAULT_MAX_GAP_HOURS, hostName = '', skipWords = null } = {}) {
  const none = (why, e = null, items = 0) => ({ block: '', log: { e, items, given: false, skipped_why: why } });
  const list = Array.isArray(ev) ? ev : [];
  // 1. E: the last session_end by id
  let E = null;
  for (const r of list) if (r && r.kind === 'session_end' && (!E || r.id > E.id)) E = r;
  if (!E) return none('no_session_end');
  // 2 / 2a / 3: what came after E
  let starts = 0, plans = 0, accepted = false;
  for (const r of list) {
    if (!r || !(r.id > E.id)) continue;
    if (r.kind === 'session_start') starts++;
    else if (r.kind === 'plan_result') { plans++; if (r.result === 'accepted' && !NOT_TAKEN.has(r.decision)) accepted = true; }
  }
  if (starts >= 2) return none('joins_between', E.id);
  if (plans >= 3) return none('plan_results_3', E.id);
  if (accepted) return none('accepted', E.id);
  // 4. real time since E
  const gap = Number.isFinite(+nowSec) && E.t > 0 ? +nowSec - E.t : NaN;
  if (!Number.isFinite(gap)) return none('no_time', E.id);
  const max = Number.isFinite(+maxGapHours) && +maxGapHours > 0 ? +maxGapHours : DEFAULT_MAX_GAP_HOURS;
  if (gap > max * 3600) return none('too_old', E.id);
  // 5. the instructions closed at E: E's sess, after the boundary before E
  let prev = -Infinity;
  for (const r of list) if (r && (r.kind === 'session_end' || r.kind === 'session_start') && r.id < E.id && r.id > prev) prev = r.id;
  const closed = list.filter((r) => r && r.kind === 'order' && r.atEnd && r.sess === E.sess && r.id > prev && r.id < E.id).sort((a, b) => a.id - b.id);
  if (!closed.length) return none('none_closed', E.id);
  // 6. not the ones the host has given again (in state.work.host_orders or goal_facts.orders)
  const hostOrders = Array.isArray(report?.state?.work?.host_orders) ? report.state.work.host_orders : [];
  const gf = side?.goal ?? goalFacts;
  const gfOrders = gf && gf.known !== false
    ? (gf.orders instanceof Map ? [...gf.orders.values()] : Array.isArray(gf.orders) ? gf.orders : [])
    : [];
  const now = new Set([...hostOrders, ...gfOrders].filter((o) => o && typeof o === 'object').map((o) => sameWords(o.text)).filter(Boolean));
  const again = closed.filter((o) => !now.has(sameWords(o.text)));
  if (!again.length) return none('all_given_again', E.id, 0);
  // 7. not the ones the lasting block carries
  const items = skipWords?.size ? again.filter((o) => !skipWords.has(sameWords(o.text))) : again;
  if (!items.length) return none('all_lasting', E.id, 0);
  const lines = [
    `지난 접속에서 못 끝낸 호스트 지시 (${gapText(Math.max(0, gap))}):`,
    ...items.map((o) => itemLine(o, hostName)),
    '이어서 할지는 네가 정한다. 지금 상황에 맞으면 목표로 다시 걸고, 애매하면 호스트에게 이어서 할지 물어라. 이 지시들은 답의 order/orders 칸으로 바꿀 수 없다.',
  ];
  if (report?.wake?.trigger === 'host_goal') lines.push('지금 호스트가 /ai goal로 준 목표가 먼저다.');
  // HEAD 결정 2 (검수 M2·권고 6): which instructions went (the words normalized as SameWords, the state then), for the
  // observation side; the plan log's last_join.list
  return { block: lines.join('\n'), log: { e: E.id, items: items.length, given: true, skipped_why: undefined, list: items.map((o) => ({ text: sameWords(o.text), was: o.was || '' })) } };
}
