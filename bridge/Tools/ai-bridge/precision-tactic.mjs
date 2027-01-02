import { DECISION_WAYS } from './llm/table.mjs';
import { firstJson } from './recall-loop.mjs';

export const ALWAYS_PRECISION_CODES = ['move_spot', 'hold_spot', 'slip_past', 'spread_ally'];
export const PRECISION_CODES = [...ALWAYS_PRECISION_CODES, 'hoe_hazard', 'poke_lure', 'engage_melee', 'engage_ranged', 'mark_apart', 'focus_summon'];
export const DONE_CODE = 'done';
const PRECISION_TACTIC_FORMAT = `set·keep·hold 답 최상위의 선택 칸 "tactic"에 {"intent": "<120자 이내 의도>", "anchor": "tile:x,y"(선택)} 형식으로 의도를 적으면 정밀행동이 켜지며, 시야에 적·투사체·위험 바닥이 있을 때 현재 보유 장비와 현장 상황(전투/비전투)에 맞는 동작들이 자동 개방되어 전용 결정모델이 의도에 맞게 선택한다(탄막·공격 전조·위험 바닥의 기본 회피는 정밀행동과 무관하게 평상시 자동 동작한다; 연속 plan에 함께 적으면 앞 단계를 거쳐 이어지고 위협 정리·계획 종료·기지 복귀·쓰러짐 시 해제되며 교전 진입 자체로는 새 보고가 열리지 않는다; keep에서 생략하면 기존 값이 유지되고 null 또는 {}로 해제할 수 있다).`;
const PRECISION_TACTIC_PARTS_LINES = `- 기동(자동 개방): move_spot(anchor로 이동), hold_spot(자리 사수·추격 멈춤), slip_past(교전 무시 돌파·이탈), spread_ally(전투 중 동료와 산개)
- 장비(보유 시 자동 개방): hoe_hazard(위험 바닥 괭이질), poke_lure(원거리 1발 유인), engage_melee(전투 중 근접 타격), engage_ranged(전투 중 원거리 사격), mark_apart(전투 중 동료 미전담 적 분산 마크), focus_summon(전투 중 소환물·알 우선 파괴)`;

export const PRECISION_TACTIC_BRIEF_TAIL = `정밀행동은 state.world.can_do.tactic에 표시된 동작들을 바탕으로 ${PRECISION_TACTIC_FORMAT}
${PRECISION_TACTIC_PARTS_LINES}`;
export const STRATEGY_PRECISION_TACTIC_BRIEF_TAIL = `현장 판단(표층)은 가능한 일(can_do.tactic)에 표시된 동작들을 바탕으로 ${PRECISION_TACTIC_FORMAT} 현재 적용 중인 정밀행동은 진행 중인 작업의 tactic에 표시된다. 심층에는 별도의 tactic 출력 칸이 없으며, roadmap·action_rules·cautions에 정밀행동의 활용 기준을 서술할 수 있다.
${PRECISION_TACTIC_PARTS_LINES}`;

export const appendPrecisionTacticBrief = (brief, ready) => ready ? `${brief}\n\n${PRECISION_TACTIC_BRIEF_TAIL}\n` : brief;

export function cleanRejection(text) {
  if (typeof text !== 'string' || !text.includes('tactic')) return text;
  const prefix = '브리지가 답의 꼴이 틀린 부분을 뺌: ';
  const kept = [];
  let carry = '';
  for (const part of text.split(' / ')) {
    const body = part.startsWith(prefix) ? part.slice(prefix.length) : part;
    if (/^tactic(?:\.[^:]+)?(?::|$)/.test(body)) {
      if (body !== part) carry = prefix;
      continue;
    }
    kept.push(carry + part);
    carry = '';
  }
  return kept.join(' / ');
}

function cleanTimelineEntry(entry) {
  if (entry?.kind === 'answer_rejected') {
    const reason = cleanRejection(entry.reason);
    if (reason !== entry.reason) return reason ? { ...entry, reason } : null;
  }
  if (!Array.isArray(entry?.effects)) return entry;
  const effects = [];
  let changed = false;
  for (const effect of entry.effects) {
    if (effect?.kind === 'answer_partial_rejected') {
      const detail = cleanRejection(effect.detail);
      if (detail !== effect.detail) {
        changed = true;
        if (detail) effects.push({ ...effect, detail });
        continue;
      }
    }
    effects.push(effect);
  }
  if (!changed) return entry;
  const clean = { ...entry, effects };
  if (!effects.length) delete clean.effects;
  return clean;
}

export function stripPrecisionTacticReport(report) {
  const work = report?.state?.work, world = report?.state?.world;
  let result = report;
  if (Array.isArray(report?.timeline)) {
    const timeline = report.timeline.map(cleanTimelineEntry);
    if (timeline.some((entry, i) => entry !== report.timeline[i]))
      result = { ...report, timeline: timeline.filter(entry => entry !== null) };
  }
  if (work?.tactic === undefined && world?.can_do?.tactic === undefined) return result;
  const state = { ...report.state };
  if (work?.tactic !== undefined) {
    state.work = { ...work };
    delete state.work.tactic;
  }
  if (world?.can_do?.tactic !== undefined) {
    state.world = { ...world, can_do: { ...world.can_do } };
    delete state.world.can_do.tactic;
  }
  return { ...result, state };
}

const SYSTEM = '현재 상황과 직전 행동을 보고 의도에 가장 맞는 정밀행동 하나를 고른다. 동료 전담 대상은 가급적 피하고 생존을 우선한다.';
const validText = (s, max) => typeof s === 'string' && s.trim() && s.length <= max;

export function bodyProblem(b, names) {
  if (b?.v !== 1) return 'expected v 1';
  if (typeof b.member !== 'string' || !Object.hasOwn(names, b.member)) return 'unknown member';
  if (typeof b.world !== 'string' || !/^[0-9a-f]{32}$/.test(b.world)) return 'expected 32-hex world';
  for (const field of ['ask_id', 'goal_rev', 'tactic_seq']) {
    if (!Number.isInteger(b[field]) || b[field] < (field === 'ask_id' ? 1 : 0)) return `bad ${field}`;
  }
  if (!Number.isInteger(b.limit_ms) || b.limit_ms < 200 || b.limit_ms > 10000) return 'expected limit_ms 200..10000';
  if (!validText(b.tactic?.intent, 120)) return 'bad tactic.intent';
  if (!validText(b.situation, 1200)) return 'bad situation';
  if (!Array.isArray(b.choices) || b.choices.length < 2 || b.choices.length > 8) return 'expected 2..8 choices';
  const seen = new Set();
  for (const c of b.choices) {
    if (typeof c?.id !== 'string' || !/^c[1-8]$/.test(c.id) || seen.has(c.id)) return 'bad or duplicate choice id';
    if (!PRECISION_CODES.includes(c.code) && c.code !== DONE_CODE) return 'bad choice code';
    if (!validText(c.text, 240)) return 'bad choice text';
    seen.add(c.id);
  }
  return null;
}

export function createPrecisionTactic({ llm, table, names, log = () => {} }) {
  const inFlight = new Set();
  return async function precisionTactic(b, { signal } = {}) {
    const problem = bodyProblem(b, names);
    if (problem) return { status: 400, out: { ok: false, error: 'bad request', detail: problem } };
    const { world, member, ask_id, goal_rev, tactic_seq } = b;
    const ids = { ask_id, goal_rev, tactic_seq };
    const key = `${world}:${member}`;
    if (inFlight.has(key)) return { status: 409, out: { ok: false, ...ids, error: 'busy', detail: 'precision-tactic already in flight for member' } };
    inFlight.add(key);
    try {
      await llm?.refreshSecretsIfChanged?.();
      const entry = table.roles.precisionTactic;
      if (!DECISION_WAYS.includes(entry?.way) || !llm?.status('role:precisionTactic')?.ready) {
        return { status: 200, out: { ok: false, ...ids, error: 'not_ready', detail: 'precisionTactic decision model key not ready', ms: 0 } };
      }
      const { intent, anchor = null } = b.tactic;
      const turn = `${names[member]} | 의도: ${intent} | 기준: ${anchor || '없음'}\n${b.situation}`;
      const choices = b.choices.map((c) => ({ code: c.id, text: `[${c.code}] ${c.text}` }));
      const r = await llm.call({ tag: 'role:precisionTactic', ...entry, system: SYSTEM, turn, choices, timeoutMs: b.limit_ms, signal });
      const result = r.ok ? firstJson(r.text) : null;
      const pick = b.choices.find((c) => c.id === result?.pick);
      const why = result?.why || '';
      const error = pick ? null : (!r.error || r.error === 'empty' ? 'parse' : r.error);
      const { way, model } = entry, ms = r.ms;
      log({ world, member, ...ids, intent, anchor, choices: b.choices, pick: pick?.id ?? null, pick_code: pick?.code ?? null,
        why, way, model, ms, gone: !!signal?.aborted, error });
      return { status: 200, out: pick
        ? { ok: true, ...ids, id: pick.id, code: pick.code, why, way, model, ms }
        : { ok: false, ...ids, error, detail: r.detail || 'invalid choice', ms } };
    } finally {
      inFlight.delete(key);
    }
  };
}
