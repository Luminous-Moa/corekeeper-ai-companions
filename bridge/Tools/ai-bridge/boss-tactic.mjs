// boss-tactic.mjs — boss combat boundary/stall arbiter (POST /v1/boss-tactic).
// Selects one of 6 fixed code blocks and a hold duration (4..8s) without generating coordinates.
import { firstJson } from './recall-loop.mjs';
import { DECISION_WAYS } from './llm/table.mjs';

export const BOSS_BLOCKS = ['global_approach', 'breach_floor', 'melee_path', 'ranged_lock', 'priority_clear', 'retreat'];

export const BOSS_TRIGGERS = {
  outer_stall: '아레나 외곽/사거리 밖에서 공격하지 못하고 정체됨',
  combat_stall: '아레나 안 교전 중 일정 시간 공격하지 못하고 교착됨',
  mode_flap: '공격 없이 무기 전환 또는 피해 바닥 회피가 반복됨',
};

const BLOCK_DESC = {
  global_approach: 'global_approach: 전투 모드를 잠시 해제하고 전역 A* 길찾기로 아레나 안까지 접근 후 재진입',
  breach_floor: 'breach_floor: 피해 바닥을 최소 칸수로 짧게 돌파해 사거리/타격 위치 확보',
  melee_path: 'melee_path: 15x15 가중치 경로를 따라 근접 무기 접근·타격 유지',
  ranged_lock: 'ranged_lock: 마른 바닥만 밟으며 원거리 무기 사선 확보·사격 고정',
  priority_clear: 'priority_clear: 아레나 안 쫄·폭발물·알·고치 등 우선 표적 정리 집중',
  retreat: 'retreat: 전투 지속 불가 판단 시 보스전 즉시 철수',
};

export const RULE = '보스전 경계·교착 상황에서 현재 상태를 보고 주어진 코드 블록 중 가장 적절한 하나를 고른다. 이동 좌표나 자유 행동은 만들지 않는다. 외곽에서 사거리 밖이고 보스가 나를 직접 겨누지 않으면 global_approach, 피해 바닥 너머로 짧게 돌파해야 하면 breach_floor, 마른 우회 근접 경로가 유리하면 melee_path, 피해 바닥이 넓고 원거리 사선이 열려 있으면 ranged_lock, 쫄·폭발물·알 정리가 급하면 priority_clear, 체력·물약·쓰러진 동료로 생존이 위태로우면 retreat를 고른다.';
export const SYSTEM = `코어키퍼 보스전 경계 판정기다. ${RULE} 답은 {"block":"<allowed_blocks 중 하나>","hold_sec":6,"why":"한 줄 근거"} JSON 하나만 출력한다(hold_sec는 4~8 정수).`;

const WORLD_RE = /^[0-9a-f]{32}$/;
const REPLY_ERRORS = ['timeout', 'login', 'limit', 'server', 'spawn', 'parse', 'aborted'];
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
  if (!isInt(b.ask_id)) return 'ask_id must be an integer';
  if (!isInt(b.fight_n) || b.fight_n < 0) return 'fight_n must be a non-negative integer';
  if (!isInt(b.limit_ms) || b.limit_ms < 1 || b.limit_ms > 30000) return 'limit_ms must be an integer in 1..30000';
  if (!Object.hasOwn(BOSS_TRIGGERS, String(b.trigger))) return `trigger must be one of ${Object.keys(BOSS_TRIGGERS).join(', ')}`;

  if (!isObj(b.boss)
    || typeof b.boss.name !== 'string' || !b.boss.name.trim()
    || !['dist', 'arena_dist', 'safe_r', 'hp_pct'].every((k) => isFin(b.boss[k]))
    || !['line_open', 'targets_me', 'hit_me_recent', 'enraged'].every((k) => isBool(b.boss[k]))) {
    return 'bad boss';
  }

  if (!isObj(b.me)
    || !['hp_pct', 'melee_dps', 'ranged_dps', 'shoot_max'].every((k) => isFin(b.me[k]))
    || !isInt(b.me.potions) || b.me.potions < 0
    || !['has_melee', 'has_ranged', 'using_ranged', 'in_dmg_floor', 'melee_fallback'].every((k) => isBool(b.me[k]))) {
    return 'bad me';
  }

  if (!isObj(b.path)
    || !isBool(b.path.found) || !isBool(b.path.goal_in_grid)
    || !isInt(b.path.best_steps) || b.path.best_steps < 0
    || !isInt(b.path.best_cost) || b.path.best_cost < 0
    || !isInt(b.path.min_dmg_tiles) || b.path.min_dmg_tiles < 0) {
    return 'bad path';
  }

  if (!isObj(b.arena)
    || !isInt(b.arena.allies) || b.arena.allies < 0
    || !(b.arena.downed_allies === null || (isInt(b.arena.downed_allies) && b.arena.downed_allies >= 0))
    || !isInt(b.arena.adds) || b.arena.adds < 0
    || typeof b.arena.prio_kind !== 'string'
    || !isFin(b.arena.prio_dist)) {
    return 'bad arena';
  }

  if (!isObj(b.recent)
    || !isFin(b.recent.no_attack_sec) || b.recent.no_attack_sec < 0
    || !isInt(b.recent.weapon_flips_3s) || b.recent.weapon_flips_3s < 0
    || !isInt(b.recent.dmg_evades_3s) || b.recent.dmg_evades_3s < 0) {
    return 'bad recent';
  }

  if (!Array.isArray(b.allowed_blocks) || b.allowed_blocks.length === 0) return 'allowed_blocks must be a non-empty array';
  const seen = new Set();
  for (const blk of b.allowed_blocks) {
    if (typeof blk !== 'string' || !BOSS_BLOCKS.includes(blk)) return `unknown block in allowed_blocks: ${JSON.stringify(blk)}`;
    if (seen.has(blk)) return `duplicate block in allowed_blocks: ${blk}`;
    seen.add(blk);
  }
  return null;
}

export function situationText(body, names = {}) {
  const { boss, me, path: p, arena, recent } = body;
  const memberLabel = names[body.member] || body.member;
  const downedText = arena.downed_allies === null ? '미관측' : `${arena.downed_allies}명`;
  const prioText = arena.prio_kind && arena.prio_kind !== 'None'
    ? `${arena.prio_kind} (거리 ${Number(arena.prio_dist).toFixed(1)}칸)`
    : '없음';
  return [
    '[호출 사유]',
    `캐릭터: ${memberLabel} · 전투 #${body.fight_n} · 신호: ${body.trigger} (${BOSS_TRIGGERS[body.trigger]})`,
    '',
    '[보스]',
    `이름: ${boss.name} · 거리 ${Number(boss.dist).toFixed(1)}칸 · 아레나 중심 거리 ${Number(boss.arena_dist).toFixed(1)}/${Number(boss.safe_r).toFixed(1)}칸 · 체력 ${Math.round(boss.hp_pct)}%`,
    `사선 열림: ${boss.line_open ? '예' : '아니오'} · 나를 직접 겨눔: ${boss.targets_me ? '예' : '아니오'} · 최근 피격: ${boss.hit_me_recent ? '예' : '아니오'} · 광폭화: ${boss.enraged ? '예' : '아니오'}`,
    '',
    '[내 상태]',
    `체력 ${Math.round(me.hp_pct)}% · 즉시 치유 물약 ${me.potions}개 · 피해 바닥 위: ${me.in_dmg_floor ? '예' : '아니오'} · 근접 피격 폴백: ${me.melee_fallback ? '예' : '아니오'}`,
    `무기: 근접 ${me.has_melee ? `있음(DPS ${Math.round(me.melee_dps)})` : '없음'} / 원거리 ${me.has_ranged ? `있음(DPS ${Math.round(me.ranged_dps)}, 사거리 ${Number(me.shoot_max).toFixed(1)}칸)` : '없음'} · 현재 모드: ${me.using_ranged ? '원거리' : '근접'}`,
    '',
    '[15x15 가중치 경로 요약]',
    `경로 발견: ${p.found ? '예' : '아니오'} · 최소 걸음 ${p.best_steps} · 비용 ${p.best_cost} · 최소 피해 바닥 칸수 ${p.min_dmg_tiles} · 목표가 시야 안: ${p.goal_in_grid ? '예' : '아니오'}`,
    '',
    '[아레나·최근 교착]',
    `동료 ${arena.allies}명 · 쓰러진 동료: ${downedText} · 아레나 쫄/소환물 ${arena.adds}마리 · 우선 표적: ${prioText}`,
    `본인 무공격 ${Number(recent.no_attack_sec).toFixed(1)}초 · 최근 3초 비긴급 무기 전환 ${recent.weapon_flips_3s}회 · 최근 3초 피해 바닥 회피 ${recent.dmg_evades_3s}회`,
  ].join('\n');
}

export function choicesOf(allowedBlocks) {
  return allowedBlocks.map((block, i) => ({
    code: `c${i + 1}`,
    block,
    text: BLOCK_DESC[block] || block,
  }));
}

export function createBossTactic({ llm, table, names, log = () => {}, now = Date.now }) {
  const inFlight = new Set();

  return async function bossTactic(body, { signal } = {}) {
    const bad = (detail) => ({
      status: 400,
      out: {
        ok: false,
        ...(isInt(body?.ask_id) ? { ask_id: body.ask_id } : {}),
        ...(isInt(body?.fight_n) ? { fight_n: body.fight_n } : {}),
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
          ask_id: body.ask_id,
          fight_n: body.fight_n,
          error: 'busy',
          detail: 'boss-tactic already in flight for member',
        },
      };
    }

    inFlight.add(key);
    try {
      const entry = table.roles.bossTactic;
      const t0 = now();
      const situation = situationText(body, names);
      const decision = DECISION_WAYS.includes(entry.way);
      const choices = choicesOf(body.allowed_blocks);
      const system = decision ? RULE : SYSTEM;
      const turn = decision
        ? situation
        : `${situation}\n\n[선택 가능한 코드 블록]\n${body.allowed_blocks.map((b) => `- ${BLOCK_DESC[b] || b}`).join('\n')}`;

      const r = await llm.call({
        tag: 'role:bossTactic',
        ...entry,
        system,
        turn,
        ...(decision ? { choices: choices.map(({ code, text }) => ({ code, text })) } : {}),
        timeoutMs: body.limit_ms,
        ...(signal ? { signal } : {}),
      });
      const ms = now() - t0;
      const answer = r.ok ? firstJson(r.text) : null;

      let pickedBlock = null;
      let holdSec = DEFAULT_HOLD;
      if (r.ok && answer && typeof answer === 'object') {
        if (decision) {
          const hit = choices.find((c) => c.code === answer.pick);
          if (hit) {
            pickedBlock = hit.block;
            holdSec = DEFAULT_HOLD;
          }
        } else if (typeof answer.block === 'string' && body.allowed_blocks.includes(answer.block)) {
          pickedBlock = answer.block;
          holdSec = clampHold(answer.hold_sec);
        }
      }

      const error = !r.ok
        ? (REPLY_ERRORS.includes(r.error) ? r.error : 'parse')
        : (pickedBlock ? null : 'parse');
      const detail = !r.ok
        ? (r.detail || '')
        : (pickedBlock ? '' : `허용된 코드 블록을 고른 답이 아님: ${cut(r.text, 80)}`);
      const whyText = pickedBlock && typeof answer.why === 'string' ? cut(answer.why, 200) : '';

      log({
        member: body.member,
        world: body.world,
        ask_id: body.ask_id,
        fight_n: body.fight_n,
        trigger: body.trigger,
        ...entry,
        allowed_blocks: body.allowed_blocks,
        block: pickedBlock,
        hold_sec: pickedBlock ? holdSec : null,
        why: whyText,
        ms,
        usage: r.usage ?? null,
        error,
        ...(detail ? { detail } : {}),
        ...(r.detail_raw ? { detail_raw: r.detail_raw } : {}),
        raw: String(r.text || '').slice(0, LOG_RAW_MAX),
        gone: !!signal?.aborted,
      });

      return {
        status: 200,
        out: error
          ? { ok: false, ask_id: body.ask_id, fight_n: body.fight_n, error, detail }
          : { ok: true, ask_id: body.ask_id, fight_n: body.fight_n, block: pickedBlock, hold_sec: holdSec, why: whyText, ms, way: entry.way, model: entry.model, decision },
      };
    } finally {
      inFlight.delete(key);
    }
  };
}
