// role-check.mjs — the role check. When a member's answer adds standing items (roles / promises, lasting.mjs), a separate
// small model is asked, inside the same decision, whether the character's upper LLM can carry each of them out through
// its own goals: 가능 / 일부 / 불가능, with the part it can do and a one-sentence reason. The checker reads the task below
// and role-check-list.md (the goal kinds and the list of jobs with their verdicts; a text file a person edits, read at
// every check) — the member's brief has none of it.
//
// One decision:
//   1. the answer adds no standing item (lasting.fresh): nothing here runs.
//   2. the checker is called once for all the new items, with a short time limit.
//   3. every verdict 가능: the answer goes on as it is.
//   4. a verdict 일부 or 불가능: the member is asked once more — its first answer, the verdicts, "write the answer
//      again" — and the answer that comes back is the decision's answer (loop.answer / loop.last / loop.prefetch are
//      replaced, the call is added to loop.calls). Its standing is taken as written: no second check, nothing is refused.
//   5. no time for that call (recall-loop.mjs lastCallSec, and at least the member's p90), or the call failed, came
//      back as a recall or did not pass the answer's shape check (protocol.mjs shape): the first answer stays, and the
//      verdicts go into the member's next turn (lasting.checked).
//   6. the checker failed, timed out or could not be read: the first answer stays; the log says why.
// After lasting.mjs applied the answer (done): an item that was kept with the words a 일부 / 불가능 verdict was about gets
// that verdict stored on it (lasting.mark: the block shows it at the end of its line).
// Nothing here stops a decision: every failure is a field of the log line (logs/role-check.jsonl, one per check).
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { answerFields, composeTurn, firstJson, lastCallSec } from './recall-loop.mjs';
import { sameWords, takeFields } from './lasting.mjs';
import { shape } from './protocol.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const LIST_FILE = path.join(HERE, 'role-check-list.md');
export const LOG_FILE = 'role-check.jsonl';
export const DEFAULTS = { timeoutSec: 12 };
const CFG_KEYS = ['model', 'effort', 'timeoutSec'];
export const MIN_CHECK_SEC = 3;     // under this much time for the checker: no check
const MARGIN_SEC = 3;               // kept before the deadline (the loop's marginSec)
const VERDICTS = ['가능', '일부', '불가능'];

const TASK = [
  '너는 Core Keeper 게임 모드의 역할 검수자다.',
  '이 모드에서는 게임 속 AI 캐릭터마다 위쪽 LLM("캐릭터 LLM")이 보고를 받고 목표(goal.do)와 계획을 골라 움직인다. 걷기·캐기·싸우기 같은 순간 행동은 프로그램이 실행한다. 캐릭터 LLM과 따로 도는 것도 있다: 프로그램이 스스로 하는 일, 별도 LLM 호출이 정하는 일.',
  '호스트(사람)가 캐릭터에게 오래 맡기려는 일을 말했고, 캐릭터는 그것을 역할·약속으로 적어 두려 한다. 그 일이 캐릭터 LLM이 목표를 골라 해 나갈 수 있는 일인지 판정한다. 가능한 범위 안에서 자연스럽게 표현한 약속·역할(예: "보스를 만나면 상황을 살펴 잡는다")은 세부 예외나 미지원 대상을 따로 덧붙이지 않았더라도 가능에 해당하며, 실제로 할 수 없는 일(기능이 없는 일이나 별도 시스템이 맡는 일)을 맡겠다고 적은 경우에 일부·불가능으로 판정한다.',
].join('\n');
const DEF = {
  가능: '캐릭터 LLM이 자기 목표(goal.do)나 답의 칸으로 그 일의 결과에 이를 수 있다. 세부(칸·상자·순서)나 그 자리에서의 동작(싸우기 등)을 프로그램이 맡는 것과, 가능한 범위 안에서 세부 예외를 생략하고 자연스럽게 적은 역할·약속은 가능에 든다.',
  일부: '맡긴 일 가운데 실제로 할 수 없는 일(기능이 없는 일이나 별도 시스템이 맡는 일)이 함께 적혀 있어 한 부분만 캐릭터 LLM이 목표로 할 수 있다.',
  불가능: '캐릭터 LLM이 목표로 고를 길이 없다. 프로그램이 스스로 하는 일, 별도 LLM 호출이 정하는 일, 기능이 없는 일이 여기에 든다.',
};
const OTHERS = 'others(일부·불가능일 때 캐릭터 LLM이 못 하는 부분): 프로그램·별도 LLM 호출·다른 멤버가 어차피 해서 결과가 생기면 "다른 쪽", 그 부분을 아무도 하지 않으면(기능 없음, 규칙이 막음) "아무도". 둘이 섞이면 "아무도". 가능이면 빈 문자열. 목록 줄 끝의 {다른 쪽이 함}·{아무도 안 함}을 따른다.';
const ANSWER = '답은 JSON 하나만 쓴다: {"verdict": "가능" | "일부" | "불가능", "can": "<일부일 때 캐릭터가 할 수 있는 부분, 아니면 빈 문자열>", "others": "다른 쪽" | "아무도" | "", "why": "<까닭 한 문장>"}';

// The checker's system text: the task, the three verdicts, the answer's shape, then the list file as it is.
export function systemText(list) {
  return [TASK, ...VERDICTS.map((v) => `- ${v}: ${DEF[v]}`), `- ${OTHERS}`, ANSWER, '', String(list || '').replace(/^﻿/, '').replace(/\r\n/g, '\n').trim()].join('\n');
}

const KIND_KO = { role: '역할', promise: '약속' };
const hostLine = (it) => (it.host_text ? `호스트의 말: "${it.host_text}"` : '호스트의 말: (없음 — 캐릭터가 스스로 적음)');
const wroteLine = (it) => `캐릭터가 적은 ${KIND_KO[it.kind] || '역할'}: "${it.text}"`;

// The checker's turn. One item: the three lines; several: numbered, and the answer is {"items": [...]} in that order.
export function turnText(name, items) {
  if (items.length === 1) return [`캐릭터: ${name}`, hostLine(items[0]), wroteLine(items[0])].join('\n');
  return [`캐릭터: ${name}`, `캐릭터가 적은 것이 ${items.length}개다. 하나씩 판정한다.`,
    ...items.map((it, i) => `${i + 1}. ${hostLine(it)} / ${wroteLine(it)}`),
    `답은 {"items": [<위 답 꼴의 객체를 1번부터 차례로 ${items.length}개>]} 하나로 쓴다.`].join('\n');
}

export const normVerdict = (v) => { const t = String(v || '').replace(/\s/g, ''); return t.startsWith('불가') ? '불가능' : t.startsWith('일부') ? '일부' : t.startsWith('가능') ? '가능' : null; };
// others: 'others' (the part the character cannot do happens anyway), 'none' (nobody does it), null (not said)
export const normOthers = (v) => { const t = String(v || '').replace(/\s/g, ''); return t.startsWith('아무') ? 'none' : t.startsWith('다른') ? 'others' : null; };
const one = (o) => { const v = normVerdict(o?.verdict); return v ? { verdict: v, can: typeof o.can === 'string' ? o.can.trim() : '', others: v === '가능' ? null : normOthers(o.others), why: typeof o.why === 'string' ? o.why.trim() : '' } : null; };

// The checker's answer as n verdicts [{verdict, can, why}], or null when it is not that.
export function parseVerdicts(text, n) {
  const a = firstJson(text);
  if (!a) return null;
  const list = Array.isArray(a.items) ? a.items.map(one) : n === 1 ? [one(a)] : null;
  return list && list.length === n && list.every(Boolean) ? list : null;
}

// One item's verdict in words (the re-ask, the next turn's line). Not 가능: when the part the member cannot do happens
// anyway (others), the line says so and the role keeps only its own part; when nobody does it (or the checker did not say)
// and the host gave the item, the line ends with telling the host, in say, what will not be done. An item the member
// wrote on its own tells nobody.
export function verdictLine(it, hostName = '', display = s => s) {
  const host = hostName || '호스트';
  const from = it.host_text ? `(${host}의 말 "${it.host_text}")` : '(스스로 적음)';
  const tail = it.verdict === '가능' ? '' : `${it.verdict === '일부' && it.can ? ` 할 수 있는 부분: ${it.can}.` : ''}${it.why ? ` 까닭: ${it.why}` : ''}`;
  const tell = it.verdict === '가능' ? ''
    : it.others === 'others' ? ` → ${it.verdict === '일부' ? '못 하는 부분은' : '이 일은'} 모드의 다른 기능이 맡으니 역할에는 네가 할 수 있는 부분만 적는다.`
    : it.host_text ? ` → ${it.verdict === '일부' ? '못 맡는 부분을' : '이 일은 맡지 못한다는 것을'} say로 ${host}에게 알린다.` : '';
  return `"${it.text}"${from}: ${it.verdict}.${display(tail)}${tell}`;
}

// What is added to the member's last turn when it is asked once more. answer: its first answer (with its standing).
export function reaskText(answer, items, hostName = '', display) {
  return ['', `너의 앞선 답: ${JSON.stringify(answer)}`,
    '역할 검수 결과 — 앞선 답의 standing에 새로 적은 것이 네가 목표를 골라 해 나갈 수 있는 일인지 따로 확인했다:',
    ...items.map((it) => `- ${verdictLine(it, hostName, display)}`),
    '게임 채팅(say)은 호스트와 나누는 동료의 말이라 "지원 보스·미지원 보스·goal.do·규칙" 같은 시스템·모드 용어 대신 게임 속 자연스러운 표현으로 적는다.',
    '앞선 답은 아직 게임에 전해지지 않았고, 다시 쓴 답만 전해진다. 이 결과를 보고 답을 다시 쓴다(JSON 하나, say·order·standing을 포함해 답 전체). recall은 쓰지 않는다.'].join('\n');
}

// What the answer that was kept did with each checked item. added: the standing items lasting.mjs added for the kept
// answer (null: the answer was not applied). second: the member was asked again and that answer was kept.
export function outcomes(items, added, second) {
  if (!added) return items.map(() => 'not_applied');
  const left = added.map((a) => sameWords(a.text));
  const kept = items.map((it) => { const i = left.indexOf(sameWords(it.text)); if (i < 0) return false; left.splice(i, 1); return true; });
  return items.map((it, i) => (it.verdict === '가능' ? (kept[i] ? 'ok' : 'removed') : kept[i] ? (second ? 'kept' : 'as_first') : left.length ? (left.shift(), 'reworded') : 'removed'));
}

// on(): the switch (read on every call). call(system, turn, ms, {model, effort}) -> {ok, text, ms, err}: the checker
// (provided by the bridge from the LLM layer; null/absent: off). lasting: lasting.mjs's part.
export function createRoleCheck({ on = () => true, call = null, lasting, logsDir = null, cfg = {}, listFile = LIST_FILE, now = () => Date.now() }) {
  const set = { ...DEFAULTS, ...Object.fromEntries(Object.entries(cfg || {}).filter(([k, v]) => CFG_KEYS.includes(k) && v != null)) };
  const write = (o) => { if (!logsDir) return; try { fs.appendFileSync(path.join(logsDir, LOG_FILE), JSON.stringify({ t: new Date(now()).toISOString(), ...o }) + '\n'); } catch { /* the log never stops a decision */ } };
  const brief = (L) => ({ items: L.items.length, verdicts: L.items.map((i) => i.verdict || null), check_ms: L.check_ms, check_error: L.check_error, reasked: !!L.reasked, reask_ms: L.reask_ms, reask_ok: L.reask_ok, not_asked: L.not_asked, outcome: L.outcome, next_turn: L.next_turn || undefined });

  return {
    on: () => typeof call === 'function' && !!lasting && !!on() && !!set.model,
    settings: () => ({ ...set }),
    // loop: recallLoop's result (changed in place when the member's second answer is kept). chat(turn, sec): the member's
    // CLI as the loop called it. -> null (nothing to check) or { done(applied) }.
    async run({ loop, chat, itemNames, protectedNames, stripStrategy = false, baseTurn, budget = 0, recvAt, deadlineMs, p90Sec = 10, aborted = () => false, signal = null, member, name = member, world, key = `${world}/${member}`, report = {}, goalFacts = null, side = null, reportId = null, hostName = '' }) {
      const first = loop?.answer;
      if (!first || loop.error || loop.nameError) return null;
      let items;
      try { items = lasting.fresh({ world, member, answer: first, report, goalFacts, side }); } catch { items = []; }
      if (!items.length) return null;
      const L = { member, world, report_id: reportId, trigger: report?.wake?.trigger, model: set.model, items, reasked: false };
      const gone = () => { if (!aborted() && !signal?.aborted) return false; loop.error = 'aborted'; loop.detail = '모드가 연결을 끊음'; delete loop.answer; L.not_asked = 'aborted'; return true; };
      const handle = {
        log: L,
        // applied: lasting.apply's result for the answer that was kept (null: it had no lasting field, or it did not go to
        // the mod — went says which)
        done(applied, went = true) {
          const checked = items.some((i) => i.verdict);
          const added = applied ? (applied.error ? null : applied.added || []) : went ? [] : null;
          try {
            if (checked) {
              const second = !!(L.reasked && L.reask_ok);
              L.outcome = outcomes(items, added, second);
              const open = items.filter((i) => i.verdict && i.verdict !== '가능');
              if (added && open.length) {
                const left = added.slice(), at = Math.round(now() / 1000);
                const marks = [];
                for (const it of open) { const k = left.findIndex((a) => sameWords(a.text) === sameWords(it.text)); if (k >= 0) marks.push({ id: left.splice(k, 1)[0].id, check: { verdict: it.verdict, can: it.can, others: it.others, why: it.why, model: set.model, at } }); }
                if (marks.length) { L.marked = lasting.mark({ world, member, marks }); if (!second) { lasting.checked(key, open.map((it) => verdictLine(it, hostName))); L.next_turn = true; } }
              }
            }
          } catch (e) { L.done_error = String(e?.message || e).slice(0, 200); }
          write(L);
          return brief(L);
        },
      };
      try {
        const deadline = recvAt + deadlineMs;
        const limit = Math.min(set.timeoutSec, (deadline - now()) / 1000 - MARGIN_SEC);
        if (limit < MIN_CHECK_SEC) { L.not_asked = 'no_time_check'; return handle; }
        let list;
        try { list = fs.readFileSync(listFile, 'utf8'); } catch (e) { L.check_error = `list: ${String(e.message || e).slice(0, 120)}`; return handle; }
        if (typeof call !== 'function') { L.check_error = '호출 없음'; return handle; }
        if (gone()) return handle;
        const t0 = now();
        const r = await call(systemText(list), turnText(name, items), Math.floor(limit * 1000), { model: set.model, effort: set.effort, ...(signal ? { signal } : {}) });
        L.check_ms = typeof r?.ms === 'number' ? r.ms : now() - t0;
        if (gone()) return handle;
        if (!r?.ok) { L.check_error = String(r?.err || 'failed').slice(0, 200); return handle; }
        const vs = parseVerdicts(r.text, items.length);
        if (!vs) { L.check_error = 'parse'; L.check_raw = String(r.text || '').slice(0, 300); return handle; }
        items.forEach((it, i) => Object.assign(it, vs[i]));
        if (items.every((it) => it.verdict === '가능')) { L.not_asked = 'all_ok'; return handle; }
        // ---- the member once more, when one more call fits before the deadline
        const sec = lastCallSec((deadline - now()) / 1000);
        if (!sec || sec < p90Sec) { L.not_asked = 'no_time'; L.left_s = Math.round((deadline - now()) / 1000); return handle; }
        const display = s => itemNames ? itemNames.translateText(s, { protectedNames }) : s;
        const followUp = reaskText(loop.raw ?? first, items, hostName, display).trimStart();
        const turn = composeTurn(baseTurn, loop.rounds || [], { searchesLeft: 0, budget, forceFinal: false }) + `\n${reaskText(loop.raw ?? first, items, hostName, display)}`;
        L.say_first = typeof first.say === 'string' ? first.say : undefined;
        const r2 = await chat(turn, sec, { followUp });
        loop.calls.push({ ms: r2?.ms, ok: !!r2?.ok, timeoutSec: sec, chars: turn.length, usage: r2?.usage || null, role_reask: true });
        L.reasked = true; L.reask_ms = r2?.ms;
        if (gone()) return handle;
        const a2 = r2?.ok ? firstJson(r2.text) : null;
        // the second answer must pass the same shape check as any answer to the mod (on a copy, without the lasting fields);
        // if it does not, the first answer stays and the verdicts go into the next turn
        const next = a2 && a2.decision !== 'recall' ? answerFields(a2, r2, loop.calls, itemNames, 3, { stripStrategy }) : null;
        const probe = next && !next.nameError ? structuredClone(next.answer) : null;
        if (probe) takeFields(probe);
        const bad2 = probe ? shape(probe, [], []) : next?.nameError;
        if (!a2 || a2.decision === 'recall' || bad2) { L.reask_ok = false; L.reask_error = !r2?.ok ? String(r2?.detail || 'failed').slice(0, 200) : !a2 ? 'parse' : bad2 ? `shape: ${bad2}` : 'recall'; return handle; }
        L.reask_ok = true;
        handle.followUp = followUp;
        Object.assign(loop, next);
        L.say_final = typeof a2.say === 'string' ? a2.say : undefined;
        return handle;
      } catch (e) { L.error = String(e?.message || e).slice(0, 200); return handle; }
    },
  };
}
