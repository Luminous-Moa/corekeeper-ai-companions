// preflight.mjs — per-member readiness from the LLM layer (binary / SDK, login, subscription) and GET /v1/health.
// Checks run once via llm.check() (at bridge start or before the first decision); usage quota is not polled or skipped.

export function createPreflight({ MEMBERS, llm = null, busy = new Set(), fake = false, versions = null, testedVersions = null, sideWarnings = null, retryMs = 15000 }) {
  let checkedOnce = false;
  let firstCheck = null;
  const retryAt = new Map();
  const rechecking = new Map();

  function memberHealth(id) {
    const cli = MEMBERS[id]?.cli || null;
    if (fake || !llm) {
      return { cli, way: MEMBERS[id]?.way || null, model: null, effort: null, found: true, login: true, subscriptionOk: true, error: null, detail: '', authNote: '', ok: true };
    }
    const s = llm.status(id);
    const found = !!s.ready || s.error === 'login' || s.error === 'auth';
    const login = !!s.ready || s.error === 'auth';
    const subscriptionOk = !!s.ready;
    return {
      cli, way: s.way, model: s.model, effort: s.effort,
      found, login, subscriptionOk,
      error: s.error, detail: s.detail, authNote: s.detail,
      ok: !!s.ready,
    };
  }

  function health() {
    const members = Object.fromEntries(Object.keys(MEMBERS).map((id) => [id, memberHealth(id)]));
    const out = { ok: Object.values(members).some((m) => m.ok), members, busy: [...busy] };
    if (versions) {
      out.cli_versions = { 'claude-cli': versions['claude-cli'] ?? null, 'codex-cli': versions['codex-cli'] ?? null };
      if (testedVersions) {
        const diff = ['claude-cli', 'codex-cli'].filter((w) => versions[w] && testedVersions[w] && versions[w] !== testedVersions[w]);
        if (diff.length) out.version_warning = `순정 확인 안 된 판(${diff.map((w) => `${w} ${versions[w]} ≠ ${testedVersions[w]}`).join(', ')})`;
      }
    }
    if (sideWarnings && sideWarnings.size > 0) out.side_warnings = [...sideWarnings.values()];
    return out;
  }

  // Before each decision: runs llm.check() once unless already run at start; retries a single way after transient timeout.
  async function check(member) {
    if (!fake && llm) {
      if (!checkedOnce) {
        if (!firstCheck) firstCheck = Promise.resolve(llm.check()).then(() => { checkedOnce = true; }).finally(() => { firstCheck = null; });
        await firstCheck;
      } else {
        const cur = memberHealth(member);
        if (!cur.ok && cur.error === 'timeout' && cur.way) {
          let p = rechecking.get(cur.way);
          const now = Date.now();
          if (!p && now - (retryAt.get(cur.way) || 0) >= retryMs) {
            p = Promise.resolve(llm.check([cur.way])).finally(() => { retryAt.set(cur.way, Date.now()); rechecking.delete(cur.way); });
            rechecking.set(cur.way, p);
          }
          if (p) await p;
        }
      }
    }
    return memberHealth(member);
  }

  function markChecked() { checkedOnce = true; }

  return { memberHealth, health, check, markChecked };
}
