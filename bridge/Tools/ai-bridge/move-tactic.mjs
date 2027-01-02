// move-tactic.mjs — movement boundary/stall arbiter (POST /v1/move-tactic).
// Selects one of 8 fixed code blocks and a hold duration (4..8s) from pure numeric facts without generating coordinates.
import { firstJson } from './recall-loop.mjs';
import { DECISION_WAYS } from './llm/table.mjs';

export const MOVE_BLOCKS = ['detour_dry', 'breach_floor', 'dig_through', 'skip_exit', 'replan_upper', 'hoe_floor', 'fled_push', 'fled_wait'];

export const MOVE_TRIGGERS = {
  hazard_exit_bounce: '같은 출구 방향에서 위험 바닥 비킴이 반복됨',
  hazard_path_blocked: '목적지 경로가 위험 바닥 비킴으로 반복 차단됨',
  wall_cap_vs_detour: '기본 벽 파기 한도와 우회·돌파 선택 경계에 도달함',
  move_oscillation: '이동 방향 반복 또는 헤드 소실 직전 교착에 도달함',
  fled_zone_blocked: '도주 구역에 막혀 짧은 우회로 진행할 수 없음',
  block_failed_retry: '직전 적용한 이동 블록이 실패해 재판단이 필요함',
};

const BLOCK_DESC = {
  detour_dry: 'detour_dry: 피해 바닥을 피하는 마른 우회로 이동(전역 마른 직통은 도착까지 유지, 옆 출구 탐험 우회는 마른 길 개통·출구 소진·맴돌기·최대 25초까지 유지)',
  breach_floor: 'breach_floor: 생존 안전선을 유지한 채 정적 피해 바닥 비킴을 잠시 유예하고 최단 구간을 신속 돌파',
  dig_through: 'dig_through: 파기 허용 벽 한도를 임시 확장(최대 12벽)해 마른 옆길로 벽을 뚫고 통과',
  skip_exit: 'skip_exit: 튕긴 출구를 20초 보류하고 같은 방의 다른 마른 출구로 전환',
  hoe_floor: 'hoe_floor: 인접 안전 칸에서 괭이로 자연 바닥 제거(hoe_dmg=0, 최대 25초)',
  fled_push: 'fled_push: 안전선 안에서 1차 체력 도주 자리 한 곳만 지나감(통과·도착까지 최대 20초)',
  fled_wait: 'fled_wait: 안전한 곳에서 회복 또는 해제까지 최대 15초 대기',
  replan_upper: 'replan_upper: 현재 이동 교착을 상위 목표/접근 판정으로 인계',
};

export const RULE = '이동 경계·교착 상황에서 주어진 수치 사실을 보고 허용된 코드 블록 중 가장 적절한 하나를 고른다. 이동 좌표나 자유 행동은 만들지 않는다. 마른 우회 경로가 열려 있으면 detour_dry, 피해 바닥 칸수가 짧고 체력과 회복 수단이 충분하면 breach_floor, 벽을 뚫는 마른 경로가 유리하면 dig_through, 같은 방의 다른 마른 출구가 열려 있으면 skip_exit를 고려한다. hoe_floor가 허용되고 est_presses가 적당하면 인접 안전 칸에서 피해 없이 제거(hoe_dmg=0)하므로 밟을 때 피해(breach_dmg)가 있는 돌파나 추가 걸음(extra_steps)이 큰 우회보다 우선 고려한다. 도주 구역에서는 detour_dry, dig_through, fled_push가 가능하면 불필요하게 기다리지 않는다. fled_wait는 defer_left_sec <= 20이거나 회복 직전일 때만 고른다. defer_left_sec > 30이고 대안이 없거나 진행 수단이 반복 실패하면 replan_upper를 고른다.';
export const SYSTEM = `코어키퍼 이동 경계 판정기다. ${RULE} 답은 {"block":"<allowed_blocks 중 하나>","hold_sec":6,"why":"한 줄 근거"} JSON 하나만 출력한다(hold_sec는 4~8 정수).`;

const WORLD_RE = /^[0-9a-f]{32}$/;
const REPLY_ERRORS = ['timeout', 'parse', 'aborted', 'login', 'limit', 'server', 'empty', 'spawn'];
const LOG_RAW_MAX = 300;
const MIN_HOLD = 4;
const MAX_HOLD = 8;
const DEFAULT_HOLD = 6;

const isObj = (v) => !!v && typeof v === 'object' && !Array.isArray(v);
const isInt = Number.isInteger;
const isFin = Number.isFinite;
const isBool = (v) => typeof v === 'boolean';
const cut = (s, n) => {
  const t = String(s ?? '').replace(/\s+/g, ' ').trim();
  return t.length > n ? `${t.slice(0, n - 1)}…` : t;
};

function clampHold(v) {
  if (v === undefined || v === null || v === '') return DEFAULT_HOLD;
  const n = Number(v);
  if (!Number.isFinite(n)) return DEFAULT_HOLD;
  return Math.max(MIN_HOLD, Math.min(MAX_HOLD, Math.round(n)));
}

export function bodyProblem(b, names) {
  if (!isObj(b)) return 'no body';
  if (b.v !== 1) return `v ${b.v} (reads v 1)`;
  if (!Object.hasOwn(names, String(b.member))) return `member must be one of ${Object.keys(names).join(', ')}`;
  if (!WORLD_RE.test(String(b.world || ''))) return 'world must be the 32-hex world guid';
  if (!isInt(b.ask_id) || b.ask_id < 0) return 'ask_id must be a non-negative integer';
  if (!isInt(b.goal_rev) || b.goal_rev < 0) return 'goal_rev must be a non-negative integer';
  if (!isInt(b.limit_ms) || b.limit_ms < 1000 || b.limit_ms > 30000) return 'limit_ms must be an integer in 1000..30000';
  if (!Object.hasOwn(MOVE_TRIGGERS, String(b.trigger))) return `trigger must be one of ${Object.keys(MOVE_TRIGGERS).join(', ')}`;

  if (!isObj(b.goal)
    || typeof b.goal.kind !== 'string' || !b.goal.kind.trim()
    || typeof b.goal.label !== 'string'
    || !isFin(b.goal.dist) || b.goal.dist < 0
    || !isBool(b.goal.walk_only)) {
    return 'bad goal';
  }

  if (!isObj(b.me)
    || !isInt(b.me.hp) || b.me.hp < 0
    || !isInt(b.me.max_hp) || b.me.max_hp < 1
    || !isFin(b.me.hp_pct) || b.me.hp_pct < 0
    || !isInt(b.me.potions) || b.me.potions < 0
    || !isInt(b.me.heal_foods) || b.me.heal_foods < 0
    || !isInt(b.me.pick_dmg) || b.me.pick_dmg < 0
    || !isFin(b.me.pick_dur_pct) || b.me.pick_dur_pct < 0
    || (b.me.has_hoe !== undefined && !isBool(b.me.has_hoe))
    || (b.me.hoe_size !== undefined && (!isInt(b.me.hoe_size) || b.me.hoe_size < 0))
    || (b.me.hoe_dur_pct !== undefined && (!isFin(b.me.hoe_dur_pct) || b.me.hoe_dur_pct < 0 || b.me.hoe_dur_pct > 100))
    || !isBool(b.me.can_mine)) {
    return 'bad me';
  }

  if (!isObj(b.options)) return 'bad options';
  const { floor, detour, dig, other_dry_exits: otherDryExits } = b.options;
  if (!isObj(floor)
    || !isBool(floor.present)
    || typeof floor.kind !== 'string'
    || !isInt(floor.tiles) || floor.tiles < 0
    || !isInt(floor.tick_dmg) || floor.tick_dmg < 0
    || (floor.breach_dmg !== undefined && (!isInt(floor.breach_dmg) || floor.breach_dmg < 0))
    || !isInt(floor.route_steps) || floor.route_steps < 0) {
    return 'bad options.floor';
  }
  const { hoe, fled } = b.options;
  if (hoe !== undefined && (!isObj(hoe) || !isBool(hoe.present)
    || !isInt(hoe.tiles) || hoe.tiles < 0 || !isInt(hoe.est_presses) || hoe.est_presses < 0
    || hoe.hoe_dmg !== 0)) return 'bad options.hoe';
  if (fled !== undefined && (!isObj(fled) || !isBool(fled.present)
    || !isInt(fled.flights) || fled.flights < 0
    || !['', 'health', 'early_health', 'boss', 'unwinnable', 'down', 'other'].includes(fled.cause)
    || !isFin(fled.defer_left_sec) || fled.defer_left_sec < 0 || !isBool(fled.gate_open)
    || !isFin(fled.dist_to_base) || fled.dist_to_base < 0)) return 'bad options.fled';
  if (!isObj(detour)
    || !isBool(detour.present)
    || !isInt(detour.steps) || detour.steps < 0
    || !isInt(detour.extra_steps)
    || !isInt(detour.floor_tiles) || detour.floor_tiles < 0) {
    return 'bad options.detour';
  }
  if (!isObj(dig)
    || !isBool(dig.present)
    || !isInt(dig.steps) || dig.steps < 0
    || !isInt(dig.walls) || dig.walls < 0
    || !isInt(dig.wall_cap) || dig.wall_cap < 0
    || !isInt(dig.est_hits) || dig.est_hits < 0
    || !isInt(dig.floor_tiles) || dig.floor_tiles < 0
    || !isBool(dig.explosive)) {
    return 'bad options.dig';
  }
  if (!isInt(otherDryExits) || otherDryExits < 0) return 'bad options.other_dry_exits';

  if (!isObj(b.recent)
    || !isInt(b.recent.bounces) || b.recent.bounces < 0
    || !isFin(b.recent.window_sec) || b.recent.window_sec < 0
    || !(b.recent.prev_block === null || (typeof b.recent.prev_block === 'string' && MOVE_BLOCKS.includes(b.recent.prev_block)))
    || !(b.recent.prev_failed_why === null || typeof b.recent.prev_failed_why === 'string')) {
    return 'bad recent';
  }

  if (!Array.isArray(b.allowed_blocks) || b.allowed_blocks.length === 0) return 'allowed_blocks must be a non-empty array';
  const seen = new Set();
  for (const blk of b.allowed_blocks) {
    if (typeof blk !== 'string' || !MOVE_BLOCKS.includes(blk)) return `unknown block in allowed_blocks: ${JSON.stringify(blk)}`;
    if (seen.has(blk)) return `duplicate block in allowed_blocks: ${blk}`;
    seen.add(blk);
  }
  return null;
}

function movementFacts({ floor, hoe, fled, detour }) {
  return {
    breach_dmg: floor.breach_dmg ?? floor.tiles * floor.tick_dmg,
    hoe: hoe ?? { present: false, tiles: 0, est_presses: 0, hoe_dmg: 0 },
    extra_steps: detour.extra_steps,
    fled: fled ?? { present: false, flights: 0, cause: '', defer_left_sec: 0, gate_open: true, dist_to_base: 0 },
  };
}

function inputSummary(options) {
  const { breach_dmg, hoe, extra_steps, fled } = movementFacts(options);
  const { present, flights, cause, defer_left_sec, gate_open } = fled;
  return { breach_dmg, hoe_dmg: hoe.hoe_dmg, hoe_tiles: hoe.tiles, extra_steps,
    fled: { present, flights, cause, defer_left_sec, gate_open } };
}

export function situationText(body, names = {}) {
  const { goal, me, options, recent } = body;
  const memberLabel = names[body.member] || body.member;
  const { breach_dmg, hoe, fled } = movementFacts(options);
  const fl = options.floor;
  const dt = options.detour;
  const dg = options.dig;
  return [
    '[호출]',
    `member=${memberLabel} goal_rev=${body.goal_rev} trigger=${body.trigger}`,
    '',
    '[목표]',
    `kind=${goal.kind} label=${goal.label || '-'} dist=${Number(goal.dist).toFixed(1)} walk_only=${goal.walk_only}`,
    '',
    '[상태]',
    `hp=${me.hp}/${me.max_hp} (${Math.round(me.hp_pct)}%) potions=${me.potions} heal_foods=${me.heal_foods} pick_dmg=${me.pick_dmg} pick_dur_pct=${Math.round(me.pick_dur_pct)}% can_mine=${me.can_mine}`,
    `has_hoe=${me.has_hoe ?? false} hoe_size=${me.hoe_size ?? 0} hoe_dur_pct=${me.hoe_dur_pct ?? 0}%`,
    '',
    '[선택지 수치]',
    `floor(밟고 돌파): breach_dmg=${breach_dmg} present=${fl.present} kind=${fl.kind || '-'} tiles=${fl.tiles} tick_dmg=${fl.tick_dmg} route_steps=${fl.route_steps}`,
    `hoe(안전 칸 괭이 제거): hoe_dmg=${hoe.hoe_dmg} present=${hoe.present} tiles=${hoe.tiles} est_presses=${hoe.est_presses}`,
    `fled: present=${fled.present} flights=${fled.flights} cause=${fled.cause || '-'} defer_left_sec=${fled.defer_left_sec} gate_open=${fled.gate_open} dist_to_base=${fled.dist_to_base}`,
    `detour: extra_steps=${dt.extra_steps >= 0 ? '+' : ''}${dt.extra_steps} present=${dt.present} steps=${dt.steps} floor_tiles=${dt.floor_tiles}`,
    `dig: present=${dg.present} steps=${dg.steps} walls=${dg.walls} wall_cap=${dg.wall_cap} est_hits=${dg.est_hits} floor_tiles=${dg.floor_tiles} explosive=${dg.explosive}`,
    `other_dry_exits=${options.other_dry_exits}`,
    '',
    '[최근]',
    `bounces=${recent.bounces} window_sec=${Number(recent.window_sec).toFixed(1)} prev_block=${recent.prev_block ?? 'none'} prev_failed_why=${recent.prev_failed_why ? cut(recent.prev_failed_why, 80) : 'none'}`,
  ].join('\n');
}

export function choicesOf(allowedBlocks) {
  return allowedBlocks.map((block, i) => ({
    code: `c${i + 1}`,
    block,
    text: BLOCK_DESC[block] || block,
  }));
}

export function parseTextReply(text, allowedBlocks) {
  const answer = firstJson(text);
  if (!answer || typeof answer !== 'object') return null;
  if (typeof answer.block !== 'string' || !allowedBlocks.includes(answer.block)) return null;
  return {
    block: answer.block,
    hold_sec: clampHold(answer.hold_sec),
    why: typeof answer.why === 'string' ? cut(answer.why, 200) : '',
  };
}

export function createMoveTactic({ llm, table, names, log = () => {}, now = Date.now }) {
  const inFlight = new Set();

  return async function moveTactic(body, { signal } = {}) {
    const bad = (detail) => ({
      status: 400,
      out: {
        ok: false,
        ...(isInt(body?.ask_id) ? { ask_id: body.ask_id } : {}),
        ...(isInt(body?.goal_rev) ? { goal_rev: body.goal_rev } : {}),
        error: 'bad request',
        detail,
      },
    });

    const why = bodyProblem(body, names);
    if (why) return bad(why);

    const key = `${body.world}:${body.member}`;
    if (inFlight.has(key)) {
      return {
        status: 409,
        out: {
          ok: false,
          error: 'busy',
          detail: 'already in flight',
          ask_id: body.ask_id,
          goal_rev: body.goal_rev,
        },
      };
    }

    inFlight.add(key);
    try {
      const entry = table.roles.moveTactic;
      const t0 = now();
      const situation = situationText(body, names);
      const decision = DECISION_WAYS.includes(entry.way);
      const choices = choicesOf(body.allowed_blocks);
      const system = decision ? RULE : SYSTEM;
      const turn = decision
        ? situation
        : `${situation}\n\n[선택 가능한 코드 블록]\n${body.allowed_blocks.map((b) => `- ${BLOCK_DESC[b] || b}`).join('\n')}`;

      const r = await llm.call({
        tag: 'role:moveTactic',
        ...entry,
        system,
        turn,
        ...(decision ? { choices: choices.map(({ code, text }) => ({ code, text })) } : {}),
        timeoutMs: body.limit_ms,
        ...(signal ? { signal } : {}),
      });
      const ms = now() - t0;

      let pickedBlock = null;
      let holdSec = DEFAULT_HOLD;
      let whyText = '';
      if (r.ok) {
        if (decision) {
          const answer = firstJson(r.text);
          if (answer && typeof answer === 'object') {
            const hit = choices.find((c) => c.code === answer.pick);
            if (hit) {
              pickedBlock = hit.block;
              holdSec = DEFAULT_HOLD;
              whyText = typeof answer.why === 'string' ? cut(answer.why, 200) : '';
            }
          }
        } else {
          const parsed = parseTextReply(r.text, body.allowed_blocks);
          if (parsed) {
            pickedBlock = parsed.block;
            holdSec = parsed.hold_sec;
            whyText = parsed.why;
          }
        }
      }

      const error = !r.ok
        ? (REPLY_ERRORS.includes(r.error) ? r.error : 'parse')
        : (pickedBlock ? null : 'parse');
      const detail = !r.ok
        ? (r.detail || '')
        : (pickedBlock ? '' : `허용된 코드 블록을 고른 답이 아님: ${cut(r.text, 80)}`);

      log({
        member: body.member,
        world: body.world,
        ask_id: body.ask_id,
        goal_rev: body.goal_rev,
        trigger: body.trigger,
        allowed_blocks: body.allowed_blocks,
        input_summary: inputSummary(body.options),
        way: entry.way,
        model: entry.model,
        effort: entry.effort,
        ok: !error,
        block: pickedBlock,
        hold_sec: pickedBlock ? holdSec : null,
        why: whyText,
        error,
        detail,
        ...(r.detail_raw ? { detail_raw: r.detail_raw } : {}),
        ms,
        usage: r.usage ?? null,
        raw: String(r.text || '').slice(0, LOG_RAW_MAX),
        gone: !!signal?.aborted,
      });

      return {
        status: 200,
        out: error
          ? { ok: false, error, detail, ask_id: body.ask_id, goal_rev: body.goal_rev, ms, way: entry.way, model: entry.model }
          : { ok: true, block: pickedBlock, hold_sec: holdSec, why: whyText, ask_id: body.ask_id, goal_rev: body.goal_rev, ms, way: entry.way, model: entry.model },
      };
    } finally {
      inFlight.delete(key);
    }
  };
}
