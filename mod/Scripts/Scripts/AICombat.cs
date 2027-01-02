// Combat observations, eating, retreat, motion boundaries and the test arena.
//
// - AIVitals: always on while the AI is present (goal or not). Samples health/hunger/position/nearby enemies every
//   0.5 s, logs every down (health 0) and stand-up with position, health history, nearby enemies, the last choices
//   and the observable cause; appends to AIPlayers/<world>/<member>/deaths.log (per character). Reads historical damage per hit of
//   the held weapon and records damage taken per enemy kind (health drops while one kind is the
//   only enemy within 2.5 tiles). These are facts for the candidates, marked as observed estimates.
// - AIItems: which items heal, from the game data (GivesConditionsWhenConsumedBuffer: HealthAddition,
//   HealthAdditionPercentage, HealOverTime).
// - EatSkill: uses a specified food and observes the result.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

// How an attacked target ended (HEAD review item 6): a kill only when the death is seen.
public static class AITargetEnd
{
    public static SkillEnd How(EntityManager em, Entity t, int hpLast, out string why)
    {
        if (em.Exists(t))
        {
            bool hasHp = em.HasComponent<HealthCD>(t);
            int hp = hasHp ? em.GetComponentData<HealthCD>(t).health : -1;
            bool destroyed = em.HasComponent<EntityDestroyedCD>(t) && em.IsComponentEnabled<EntityDestroyedCD>(t);
            // review: the health must be read (hp -1 was "no health component", counted as a kill when being destroyed)
            if (AIRunGate.KilledSeen(true, hasHp, hp)) { why = "처치"; return SkillEnd.Killed; }
            if (em.HasComponent<Disabled>(t)) { why = "대상이 비활성(멀어져 게임이 멈춤, 죽음 아님)"; return SkillEnd.None; }
            if (destroyed) { why = $"대상이 없어지는 중({(hasHp ? $"체력 {hp}" : "체력 못 읽음")}, 죽음 확인 못 함)"; return SkillEnd.None; }
            if (!hasHp) { why = "대상의 체력을 읽을 수 없음(죽음 확인 못 함)"; return SkillEnd.None; }
            why = $"대상 체력 {hp}"; return SkillEnd.None;
        }
        why = $"대상이 사라짐(죽음 확인 못 함, 마지막으로 본 체력 {hpLast})";
        return SkillEnd.None;
    }
}

public static partial class AIVitals
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    private sealed class State
    {
        public readonly List<Sample> _hist = new List<Sample>();
        public float _lastSample = -999f;
        public bool _down;
        public int _prevHp = -1, _maxNow = -1;   // 합치기 전 수정 6: the max with conditions now (AIBaseGuard.HurtAmount)
        public float _downAt;
        public int Downs;
        public readonly List<string> _choices = new List<string>();
        public readonly Dictionary<ObjectID, (int sum, int n, int gapMs, int gapN, float lastT)> _hit = new Dictionary<ObjectID, (int, int, int, int, float)>();
        public readonly Dictionary<ObjectID, (int sum, int n)> _taken = new Dictionary<ObjectID, (int, int)>();
        public readonly Dictionary<ObjectID, (int ok, int n)> _away = new Dictionary<ObjectID, (int, int)>();
        public readonly Dictionary<ObjectID, float> _ate = new Dictionary<ObjectID, float>();
        public float _lastInstantPotionAteAt = -999f; public readonly List<DeferredEatHealth> _pendingEatHealth = new List<DeferredEatHealth>(4);
        public readonly Dictionary<ObjectID, (int before, int after, float t)> _ateHp = new Dictionary<ObjectID, (int, int, float)>();   // 사실 수정 2026-11-09 (검수 고칠 것-2: when)
        public readonly Dictionary<ObjectID, (int gapMs, int gapN, float lastT)> _takenGap = new Dictionary<ObjectID, (int, int, float)>();
        public long _downsLen = -1; public readonly Dictionary<ObjectID, int> _downsNear = new Dictionary<ObjectID, int>();
        // goals.check 대기 5.1 (2026-11-15): deaths.log in memory (Core/AIDownLog), read once per world (LoadDowns); _downsLen is its Bytes
        public AIDownLog _downLog; public string _downLogWorld;
        public float _downRetryAt;   // review M1: the next read again of a deaths.log whose first read failed
        // largest health taken to 0 in one hit, per kind; 전투-근접결함 re-review 3: the defense (-1 unknown: an old record) and max
        // health (0 unknown) at that hit — the record outlives the armor
        public readonly Dictionary<ObjectID, (int hp, int def, int max)> _lethal = new Dictionary<ObjectID, (int, int, int)>();
        public float _hurtLogAt = -999f;   // 실측결함수정3 N8
        // 쓰러진 원인 (2026-11-11): every health drop of the last seconds with what did it (AIDownCause), the explosive
        // walls this AI broke or that vanished near it, the explosive walls near at the last sample, and the last down
        public readonly List<HurtHit> _hits = new List<HurtHit>();
        public readonly List<BlastMark> _blasts = new List<BlastMark>();
        public Dictionary<int2, string> _expNear = new Dictionary<int2, string>();
        public DownInfo _lastDown;
        public float _probeLogAt = -999f; public bool _probeOff, _evidenceErr;
        // 아군 화살 오인 (2026-11-12): LastDamageTakenTimeCD's tick as read at the last drop (-1: none yet), and the once-only
        // log of a failed read of the game's damage record
        public AIObservation _combatObservation;
        public HurtEvidence _combatEvidence;
        public int _combatEvidenceFrame = -1;
        public long _lastDmgTick = -1; public bool _recordErr;
        // 실기 D9: the bag at the last sample alive, the down waiting for its stand-up, and the losses not got back
        public Dictionary<ObjectID, int> _bagAlive;
        public HashSet<long> _gravesAlive;   // 무덤 짝짓기 (결함 4, 2026-11-23): the own graves at the last sample alive (GraveId), null: not read yet
        public DownLoss _downLoss;
        public readonly List<DownLoss> Losses = new List<DownLoss>();
        public readonly Dictionary<DownLoss, Entity> Graves = new Dictionary<DownLoss, Entity>();
        public readonly List<GraveHelpSaid> HelpSaid = new List<GraveHelpSaid>();   // 무덤도움판정 (2026-11-23): says near a help grave whose yes/no answer is on the way
        public int HelpSeq;   // one question key per say
        public readonly List<GraveAsk> Asks = new List<GraveAsk>();   // 무덤 도움 요청 ((라) 2026-11-16, Core/AIGraveAsk): this connection's
        public int _hpSeen = -1, BurnDotNow;
        public float _hpSince;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Vitals);
    private static State S => StateOf(AIAgent.Cur);

    private struct Sample { public float t; public int hp, maxHp, hunger; public float3 pos; public string enemies; }
    // The last down as values (AIExperience.OnDown takes them; nothing reads the sentence back).
    public sealed class DownInfo
    {
        public string Cause = "";                       // "날짜 시각 (x,z) 원인" — the record's d.cause
        public List<DownBy> By = new List<DownBy>();
        public int TileX, TileZ;
        public List<string> Seen = new List<string>();  // the enemy kinds of the last sample, nearest first
        public string Near = "";                        // 검수 1-2 (AIDownCause.NearFoe): the one kind within reach at a down nothing explains
        // 기억 정비 R1 (2026-11-12): what it was doing at the down — the goal ("없음" without one), the running skill
        // ("없음" without one) and the last choice made (the VITALS DOWN line had them; the record did not)
        public string Goal = "없음", Skill = "없음", Last = "";
        // 기억 정비 R3: the conditions and the enemies in view at the down itself (the record took them when AIExperience
        // saw the down — 40.8 s later in a held test, at the core it stood up at). null: not read (the record reads its own)
        public ExpCond Cond;
        public List<string> SeenNow;
    }
    public static DownInfo LastDown => S._lastDown;
    private static List<Sample> _hist => S._hist;
    private static float _lastSample { get => S._lastSample; set => S._lastSample = value; }
    private static bool _down { get => S._down; set => S._down = value; }
    private static int _prevHp { get => S._prevHp; set => S._prevHp = value; }
    private static float _downAt { get => S._downAt; set => S._downAt = value; }
    public static int Downs { get => S.Downs; set => S.Downs = value; }                      // this join
    public static int LastHp => _prevHp;
    // 검수 중-A (2026-11-16): when the last health drop this tick records was (its newest HurtHit; -999 none since the last
    // down) — read after a brain block that lets the body be hit (AICombatMode.AfterBlock)
    public static float LastHurtAt => S._hits.Count > 0 ? S._hits[S._hits.Count - 1].T : -999f;
    // 합치기 전 수정 6: health lost to a hit from hp0 (an earlier reading) to now — AIBaseGuard.HurtAmount with the max now
    public static int LostSince(int hp0, int hpNow) => AIBaseGuard.HurtAmount(hp0, hpNow, S._maxNow > 0 ? S._maxNow : int.MaxValue);
    private static List<string> _choices => S._choices;   // last decisions (for the down log)

    // learned (observed) numbers
    // per weapon: damage sum/count, and gaps between consecutive hits shorter than 2 s (sum in ms, count)
    private static Dictionary<ObjectID, (int sum, int n, int gapMs, int gapN, float lastT)> _hit => S._hit;
    private static Dictionary<ObjectID, (int sum, int n)> _taken => S._taken;

    // Weapon base damage and cooldown. The damage is on the weapon's level entity (AIGameData, the item tooltip's rule;
    // the base prefab has no WeaponDamageCD), the cooldown on the prefab (CooldownCD.cooldown). variation = the held
    // item's level when known, 0 = the item's default level.
    private static readonly Dictionary<(ObjectID, int), (int dmg, float cd)> _weaponData = new Dictionary<(ObjectID, int), (int, float)>();
    public static bool WeaponData(World server, ObjectID weapon, out int dmg, out float cooldown, int variation = 0)
    {
        dmg = 0; cooldown = 0f;
        if (weapon == ObjectID.None) return false;
        if (_weaponData.TryGetValue((weapon, variation), out var w)) { dmg = w.dmg; cooldown = w.cd; return dmg > 0; }
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                    Entity prefab = PugDatabase.GetPrimaryPrefabEntity(weapon, bank, 0);
                    AIGameData.WeaponDamage(em, prefab, variation, out dmg, out _);
                    if (prefab != Entity.Null && em.HasComponent<CooldownCD>(prefab)) cooldown = em.GetComponentData<CooldownCD>(prefab).cooldown;
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"weapon data for {weapon} failed", e); }
        _weaponData[(weapon, variation)] = (dmg, cooldown);
        return dmg > 0;
    }

    // keep-distance outcomes per enemy kind (did it reach the distance?)
    private static Dictionary<ObjectID, (int ok, int n)> _away => S._away;
    public static void NoteAway(ObjectID enemy, bool reached) { _away.TryGetValue(enemy, out var a); a.n++; if (reached) a.ok++; _away[enemy] = a; AIMemory.MarkDirty(); }
    // Last time a healing item was eaten (kind -> time), for "an effect is still running" facts.
    private static Dictionary<ObjectID, float> _ate => S._ate;
    public static void NoteAte(ObjectID id, float now, bool isInstantPotion = false) { _ate[id] = now; if (isInstantPotion) S._lastInstantPotionAteAt = now; }
    // 검수 낮-9 (2026-11-16): seconds since any food was last eaten (-1: none) — the combat script waits for the buff of an eat
    // just done (AICombatDecide.EatJustAte)
    public static float LastAteAgo(float now) { float best = -1f; foreach (var t in _ate.Values) if (now >= t && (best < 0f || now - t < best)) best = now - t; return best; }
    // 사실 수정 2026-11-09 (재실기 t832 "BombPepper 먹음 · 체력 28→20"; the eat option said nothing of it): the health 1 s after
    // the last eating of each food, said on its eat option when it went down
    private static Dictionary<ObjectID, (int before, int after, float t)> _ateHp => S._ateHp;
    // 검수 고칠 것-2 (AIFoodEffectText.HarmKept / HarmText): kept only without an enemy near while eating (or a food whose own
    // data lowers health); a record not kept removes the older one; said for HarmMaxAgeSeconds
    public static void NoteAteHealth(ObjectID id, int before, int after, bool enemyNear, bool foodHurts, float now)
    { if (AIFoodEffectText.HarmKept(before, after, enemyNear, foodHurts)) _ateHp[id] = (before, after, now); else _ateHp.Remove(id); }
    public static string AteHarmText(ObjectID id, float now) => _ateHp.TryGetValue(id, out var h) ? AIFoodEffectText.HarmText(id.ToString(), h.before, h.after, now - h.t) : "";   // 사실 수정 2026-11-09: foods this AI ate (their running effect is named even when none is left in the bag)

    // Persist the learned numbers with the per-world memory (AIMemory): flat int records [kind, id, a, b, c].
    public static int[] ExportLearned()
    {
        var l = new List<int>();
        foreach (var kv in _hit)
        {
            int ms = kv.Value.gapN > 0 ? kv.Value.gapMs / kv.Value.gapN : 0;
            l.Add(1); l.Add((int)kv.Key); l.Add(kv.Value.sum); l.Add(kv.Value.n); l.Add(ms);
        }
        foreach (var kv in _taken) { l.Add(AITakenFacts.LearnedCode); l.Add((int)kv.Key); l.Add(kv.Value.sum); l.Add(kv.Value.n); l.Add(S._takenGap.TryGetValue(kv.Key, out var g) && g.gapN > 0 ? g.gapMs / g.gapN : 0); }
        foreach (var kv in _away) { l.Add(3); l.Add((int)kv.Key); l.Add(kv.Value.ok); l.Add(kv.Value.n); l.Add(0); }
        foreach (var kv in S._lethal) { l.Add(4); l.Add((int)kv.Key); l.Add(kv.Value.hp); l.Add(kv.Value.def + 1); l.Add(kv.Value.max); }   // re-review 3: def + 1 (0 = unknown, the old records)
        return l.ToArray();
    }

    public static void ImportLearned(int[] a)
    {
        if (a == null) return;
        int dropped = 0;
        for (int i = 0; i + 4 < a.Length; i += 5)
        {
            var id = (ObjectID)a[i + 1];
            if (a[i] == 1 && !_hit.ContainsKey(id) && a[i + 3] > 1) _hit[id] = (a[i + 2], a[i + 3], a[i + 4], a[i + 4] > 0 ? 1 : 0, -999f);
            // 전투-동료보호 review G1: taken damage under the new attribution only (code 2 records were credited without it)
            else if (a[i] == AITakenFacts.LearnedCode && !_taken.ContainsKey(id)) { _taken[id] = (a[i + 2], a[i + 3]); if (a[i + 4] > 0) S._takenGap[id] = (a[i + 4], 1, -999f); }
            else if (!AITakenFacts.KeepOnLoad(a[i])) dropped++;
            else if (a[i] == 3 && !_away.ContainsKey(id)) _away[id] = (a[i + 2], a[i + 3]);
            else if (a[i] == 4 && !S._lethal.ContainsKey(id)) S._lethal[id] = (a[i + 2], a[i + 3] - 1, a[i + 4]);
        }
        if (dropped > 0) AIPlayerSpikeMod.Log($"VITALS: dropped {dropped} taken-damage records of the old attribution (전투-동료보호 G1); the other learned numbers kept");
    }

    public static void Reset()
    {
        _hist.Clear(); _down = false; _prevHp = -1; Downs = 0; _choices.Clear(); S.BurnDotNow = 0;
        S._hits.Clear(); S._blasts.Clear(); S._expNear.Clear(); S._lastDown = null; S._evidenceErr = false;
        S._combatObservation = null; S._combatEvidence = null; S._combatEvidenceFrame = -1;
        S._lastDmgTick = -1; S._recordErr = false;
        S._bagAlive = null; S._gravesAlive = null; S._downLoss = null; S.Losses.Clear(); S.Graves.Clear();
        int askEnded = AIGraveAsk.Close(S.Asks, AIGraveAsk.StSessionEnd);   // 무덤 도움 요청: the connection ends, its open requests close
        if (askEnded > 0) AIPlayerSpikeMod.Log($"GRAVE: help request closed session_end ({askEnded})");
        S.Asks.Clear();
        if (S.HelpSaid.Count > 0) AIPlayerSpikeMod.Log($"GRAVE: {S.HelpSaid.Count} say(s) near a help grave still being judged are dropped (the connection ends; not counted)");
        S.HelpSaid.Clear();
        S._hpSeen = -1;
        S._hpSince = 0f; S._lastInstantPotionAteAt = -999f; S._pendingEatHealth.Clear();
    }

    // 잃은 광석 검수 1-2 (impl-1-review.md 고치면 좋음 2): a down whose loss is not counted yet (from the down to the stand-up
    // sample, LossAtStandUp → AIExpedition.DownLoss) — the brain's goal check runs before AIVitals in the stand-up frame
    public static bool DownLossPending => S._downLoss != null;

    // 무덤 회수 되풀이 (2026-11-16): the recovery downs of a grave (Core/AIDownLoss), for AIGrave
    public static DownLoss RecoverDown(int x, int z, string by) => AIDownLossRules.CountRecoverDown(S.Losses, x, z, by);
    public static int RecoverLift(int x, int z) => AIDownLossRules.Lift(S.Losses, x, z);
    public static string RecoverBlockedWhere() => AIDownLossRules.LatestBlockedWhere(S.Losses);
    public static int RecoverSum(int x, int z) => AIDownLossRules.RecoverSum(S.Losses, x, z);

    // 무덤 도움 요청 ((라) 2026-11-16 user decision via dev-1b; Core/AIGraveAsk, the shape of 기지범위 24b5f845's AreaAsk):
    // 무덤도움판정 (2026-11-23 user decision): a say while a grave's place has RecoverHelp recovery downs is always said at
    // once (the planner says it before this); beside it the fast decision model is asked whether the say asks the host for
    // help with that grave (AIGraveAsk.Text, V1). Its answer comes a frame or more later (GraveHelpPump, from Tick in the
    // member's own scope) and a "yes" is counted with the values of the moment it was said (AIGraveAsk.Judged): one open
    // request, counted again on every judged say without a reply (no gap, no cap, nothing held). A failed, timed-out or
    // switched-off (yesno.off) question counts nothing (logged). The answer's "help": "grave" mark and decision set + follow
    // no longer decide; the mark is logged.
    static long UnixNow => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static bool HasHelpGrave() => AIDownLossRules.LatestHelpGrave(S.Losses) != null;
    public static void GraveHelpSaid(string decision, string say, bool marked)
    {
        if (string.IsNullOrWhiteSpace(say)) return;
        var g = AIDownLossRules.LatestHelpGrave(S.Losses);
        if (g == null) { if (marked) AIPlayerSpikeMod.Log("GRAVE: say marked help grave said as an ordinary say (no grave with 3 recovery downs; not asked)"); return; }
        var by = new List<string>();
        int n = AIDownLossRules.RecoverSum(S.Losses, g.GraveX, g.GraveZ, by);
        var me = AIAgent.Cur;
        string host = AIBody.HostName();
        var others = new List<string>();
        foreach (var o in AIAgent.All) if (o != me && AIPlayerSpikeMod.IsJoined(o)) others.Add(o.Name);
        var s = new GraveHelpSaid { By = me.Name, X = g.GraveX, Z = g.GraveZ, Downs = n, Say = say, Unix = UnixNow, Marked = marked, Decision = decision ?? "" };
        s.Key = $"grave.help:{g.GraveX},{g.GraveZ}#{++S.HelpSeq}";
        var text = AIGraveAsk.Text(me.Name, host != "" ? host : "이름 모름", others, s.X, s.Z, n, AIDownLossRules.CausesText(by), say);
        s.Handle = AIYesNo.Ask(me, s.Key, text, false, AIGraveAsk.Options());
        S.HelpSaid.Add(s);
        AIPlayerSpikeMod.Log($"GRAVE: say near help grave ({s.X},{s.Z}) said; asked whether it asks the host for help (key {s.Key}, place downs {n}, decision {s.Decision}, help mark {(marked ? "grave" : "none")}{(host == "" ? ", host name unknown" : "")})");
        GraveHelpPump();   // an answer decided at once (yesno.off, a limit) is counted now
    }
    // the answers of the says asked about, in the order they were said (a later say waits for the earlier one's answer, so
    // the open request's last say stays the latest); runs in the member's own scope, its state only
    static void GraveHelpPump()
    {
        var q = S.HelpSaid;
        while (q.Count > 0)
        {
            var s = q[0];
            if (!AIYesNo.TryGet(s.Handle, out var r)) return;
            q.RemoveAt(0);
            var v = AIGraveAsk.Judge(r, out string pw);
            var a = AIGraveAsk.Judged(S.Asks, s, v, out string why);
            string mark = s.Marked ? "grave" : "none";
            if (v == AIGraveAsk.Verdict.Failed) AIPlayerSpikeMod.Log($"GRAVE: help judgement failed for the say near grave ({s.X},{s.Z}) (key {s.Key}: {pw}); not counted (help mark {mark})");
            else if (v == AIGraveAsk.Verdict.NotHelp) AIPlayerSpikeMod.Log($"GRAVE: say near grave ({s.X},{s.Z}) judged not a help request ({pw}, threshold {AIGraveAsk.HelpThreshold:0.00}; help mark {mark})");
            else if (a == null) AIPlayerSpikeMod.Log($"GRAVE: say near grave ({s.X},{s.Z}) judged a help request ({pw}), not a new help request (no recovery down since the last one closed, place downs {s.Downs}; help mark {mark})");
            else AIPlayerSpikeMod.Log($"GRAVE: help request about grave ({a.X},{a.Z}) counted ({why}, {pw}, times {a.Times}, place downs {s.Downs}, said {UnixNow - s.Unix}s ago; help mark {mark})");
            AIYesNo.Note(AIAgent.Cur, s.Key, $"{{\"verdict\":\"{(v == AIGraveAsk.Verdict.Help ? "help" : v == AIGraveAsk.Verdict.NotHelp ? "not_help" : "failed")}\",\"counted\":\"{(a == null ? "none" : why)}\",\"times\":{(a == null ? 0 : a.Times)},\"downs\":{s.Downs},\"marked\":{(s.Marked ? "true" : "false")}}}");
        }
    }
    // the host's line to this member (direct: it names the member, not only @모두) is the reply to its open help requests
    public static void GraveHelpHeard(string text, bool direct)
    {
        int n = AIGraveAsk.Heard(S.Asks, AIAgent.Cur.Name, text, UnixNow, direct);
        if (n > 0) AIPlayerSpikeMod.Log($"GRAVE: the host replied to {n} open help request(s)");
        int w = AIGraveAsk.HeardSaid(S.HelpSaid, AIAgent.Cur.Name, text, UnixNow, direct);   // 검수 1-1: a say still being judged keeps it
        if (w > 0) AIPlayerSpikeMod.Log($"GRAVE: the host's line kept with {w} say(s) still being judged (a request they open carries it as the reply)");
    }
    // the report on the way was answered and taken, or lost: a reply it carried closes the request (answered) or shows again
    public static void GraveHelpAnswered(bool taken)
    {
        foreach (var c in AIGraveAsk.Answered(S.Asks, taken, S.Losses)) AIPlayerSpikeMod.Log($"GRAVE: help request about grave ({c.X},{c.Z}) closed {c.State} (the answer to the report that carried the reply was taken)");
    }

    // 실기 D9 (가)(나): the graves found since downs, for AIGrave: the down's loss and its grave entity (as found at the
    // stand-up; it may be gone since).
    public static List<(DownLoss loss, Entity grave)> TrackedGraves()
    {
        var list = new List<(DownLoss, Entity)>();
        foreach (var l in S.Losses) if (l.GraveFound) list.Add((l, S.Graves.TryGetValue(l, out var e) ? e : Entity.Null));
        return list;
    }

    private static Dictionary<string, int> Named(Dictionary<ObjectID, int> bag)
    {
        var d = new Dictionary<string, int>();
        if (bag != null) foreach (var kv in bag) d[kv.Key.ToString()] = kv.Value;
        return d;
    }

    // 무덤 짝짓기 (결함 4): this member's graves (PlayerGrave claimed by its player guid) into `into`, and their ids
    // (AIDownLossRules.GraveId). The sample alive (every 0.5 s) reuses one list and the member's own set.
    private static readonly List<Entity> _graveBuf = new List<Entity>();
    private static long GraveId(Entity e) => AIDownLossRules.GraveId(e.Index, e.Version);
    private static List<Entity> OwnGraves(EntityManager em, Entity player, List<Entity> into)
    {
        into.Clear();
        if (!em.HasComponent<PlayerGhost>(player)) return into;
        var guid = em.GetComponentData<PlayerGhost>(player).playerGuid;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerGraveCD>(), ComponentType.ReadOnly<ClaimedByPlayerGuidCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents) if (em.GetComponentData<ClaimedByPlayerGuidCD>(e).playerGuid == guid) into.Add(e);
        return into;
    }
    private static void ReadGravesAlive(EntityManager em, Entity player)
    {
        if (S._gravesAlive == null) S._gravesAlive = new HashSet<long>(); else S._gravesAlive.Clear();
        foreach (var e in OwnGraves(em, player, _graveBuf)) S._gravesAlive.Add(GraveId(e));
    }

    // At the stand-up after a down: the bag lost (the bag at the last sample alive minus the bag now; no sample: BagUnknown)
    // and this member's grave of that down (AIDownLossRules.DownGrave: the nearest own grave to where it fell that was not
    // there at the last sample alive and is not tracked already — 무덤 짝짓기 결함 4: was the nearest not tracked, an
    // earlier grave on the tile).
    private static void LossAtStandUp(World server, Entity player, float now, float3 pos)
    {
        var l = S._downLoss; S._downLoss = null; int gid = -1, earlier = 0;
        if (l == null) return;
        try
        {
            var em = server.EntityManager;
            l.BagUnknown = S._bagAlive == null;   // gravegone2: what it lost is not known (HoldsSomething keeps it)
            l.Items = AIDownLossRules.Lost(Named(S._bagAlive), Named(AIBody.InventoryCounts(server, player)));
            if (em.HasComponent<PlayerGhost>(player))
            {
                var own = OwnGraves(em, player, new List<Entity>()); var cand = new List<(long id, float dist)>(); var tracked = new HashSet<long>(); HashSet<long> testEarlier = null;
                foreach (var g in S.Graves.Values) tracked.Add(GraveId(g));
                foreach (var e in own)
                {
                    cand.Add((GraveId(e), math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, new float2(l.X, l.Z))));
                    if (AITestControl.EarlierGrave(e)) (testEarlier ??= new HashSet<long>()).Add(GraveId(e));   // TEST ONLY /ai arena return (재검수 R3): a grave from before this down; false without the test
                }
                int bi = AIDownLossRules.DownGrave(cand, S._gravesAlive, tracked, testEarlier, out earlier);
                if (bi >= 0)
                {
                    var best = own[bi]; float3 bp = em.GetComponentData<LocalTransform>(best).Position;
                    var t = AIBody.TileOf(bp);
                    l.GraveFound = true; l.GraveX = t.x; l.GraveZ = t.y;
                    if (AIVision.CanSee(pos, bp.xz)) l.GraveSeen = now;
                    S.Graves[l] = best; gid = best.Index;
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: down loss failed", e); }
        var items = new List<string>(); foreach (var kv in l.Items) items.Add($"{kv.Key} {kv.Value}");
        AIPlayerSpikeMod.Log($"VITALS: down #{l.Down} lost from the bag: [{string.Join(", ", items)}]; grave {(l.GraveFound ? $"at ({l.GraveX},{l.GraveZ}) entity {gid}" : "not found")}{(earlier > 0 ? $" ({earlier} earlier own grave(s) there skipped)" : "")}");
        AIExperience.DownLost(server, player, l, S.Graves.TryGetValue(l, out var grave) ? grave : Entity.Null);
        AIDownLossRules.Add(S.Losses, l);
        // 잃은 광석 (2026-11-13): the running gather step's secured count loses what the down took of it, until it comes back
        try { AIExpedition.DownLoss(l.Items); } catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: goal count after the down failed", e); }
        if (!S.Losses.Contains(l)) S.Graves.Remove(l);
        foreach (var k in new List<DownLoss>(S.Graves.Keys)) if (!S.Losses.Contains(k)) S.Graves.Remove(k);
    }

    // Every sample: a grave in view is seen now; its spot in view with the grave gone (picked up, or removed) is gone.
    private static void WatchGraves(World server, float now, float3 pos)
    {
        if (S.Graves.Count == 0) return;
        var em = server.EntityManager;
        foreach (var kv in S.Graves)
        {
            var l = kv.Key;
            if (l.Gone || !AIVision.CanSee(pos, new float2(l.GraveX, l.GraveZ))) continue;
            bool there = em.Exists(kv.Value) && em.HasComponent<PlayerGraveCD>(kv.Value) && (!em.HasComponent<HealthCD>(kv.Value) || em.GetComponentData<HealthCD>(kv.Value).health > 0);
            if (there) { l.GraveSeen = now; continue; }
            l.Gone = true; l.GoneAt = now;
            AIPlayerSpikeMod.Log($"VITALS: the grave of down #{l.Down} at ({l.GraveX},{l.GraveZ}) is no longer there");
            if (AIAgent.Cur != null) AIPlanner.OnCoopGraveOpened(AIAgent.Cur.Id, l.GraveX, l.GraveZ, now, AIDownLossRules.GraveId(kv.Value.Index, kv.Value.Version).ToString(), confirmedOpened: AIBody.Current is BreakSkill bk && bk.Status == SkillStatus.Running && bk.IsGrave);
        }
    }

    // The last downs of this world (deaths.log tail): "where, cause" lines for the upper LLM's report.
    // goals.check 대기 5.1 (2026-11-15, K5 t=3006.8: rp.me 502 ms waited on this file's read while the disk was stuck): the
    // lines in memory (DownLogFor), no file access — the list File.ReadAllLines gave (AIDownCause.ReportLine of each: the
    // whole cause; it was cut at the first ';' and at 90 characters)
    public static List<string> RecentDowns(int n)
    {
        try
        {
            var log = DownLogFor(AIPlayerSpikeMod.WorldId);   // this character's own downs
            if (log != null) return log.Recent(n);
        }
        catch { }
        return new List<string>();
    }

    // goals.check 대기 5.1: this character's deaths.log of the world, read at the world's memory load (AIMemory.Ensure: after
    // the legacy copy, after a wait for the record writer); the lines its downs add go in at once (Down).
    public static void LoadDowns(string w)
    {
        if (string.IsNullOrEmpty(w)) return;
        var s = S;
        string p = null;
        AIDownLog log = null; Exception err = null;
        double ms = 0;
        try
        {
            p = Path.Combine(AIMemory.CharDir(w), AIDownLog.FileName);
            AIRecords.WaitPath(p, "deaths.log load");   // an append of this world still queued (left and joined again)
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            log = AIDownLog.LoadOrEmpty(p, AIDownLog.ReadFile, out err);
            ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
        catch (Exception e) { err = e; }
        s._downLog = log ?? new AIDownLog(p);
        // review M1: a failed read is not a read — the log stays not Loaded (the reports and decisions read what it has: this
        // join's downs) and AIVitals.Tick reads the file again every 30 s outside them (RetryDowns)
        if (s._downLog.Loaded) AIPlayerSpikeMod.Log($"VITALS: deaths.log read for world {w}: {s._downLog.Count} lines, {s._downLog.Bytes} bytes kept in memory ({ms:F1} ms)");
        else AIPlayerSpikeMod.LogError($"VITALS: reading {p} failed; read again in {DownFirstRetrySecs:F0} s, then every {DownRetrySecs:F0} s, outside the reports and decisions (until then only this join's downs)", err);
        s._downLogWorld = w; s._downsLen = -1; s._downRetryAt = UnityEngine.Time.realtimeSinceStartup + DownFirstRetrySecs;   // 재검수 R-L1: the first try soon (the first plan report comes within seconds of the entry)
    }
    public const float DownRetrySecs = 30f, DownFirstRetrySecs = 2f;
    // review M1: the read again of a deaths.log whose first read failed (AIVitals.Tick, not a report or a decision build); on
    // success the lines become the file's (with any down of this join it misses) and DownsNear counts again
    private static void RetryDowns(float now)
    {
        var s = S;
        var log = s._downLog;
        if (log == null || log.Loaded || now < s._downRetryAt || s._downLogWorld != AIPlayerSpikeMod.WorldId) return;
        s._downRetryAt = now + DownRetrySecs;
        try
        {
            if (log.TryReload(AIDownLog.ReadFile, out Exception err)) { s._downsLen = -1; AIPlayerSpikeMod.Log($"VITALS: deaths.log read again for world {s._downLogWorld}: {log.Count} lines, {log.Bytes} bytes kept in memory"); }
            else if (err != null) AIPlayerSpikeMod.Log($"VITALS: deaths.log read again failed ({err.GetType().Name}: {err.Message}); next try in {DownRetrySecs:F0} s");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("VITALS: deaths.log read again failed", e); }
    }
    // null without a world; loaded here when the memory load did not (it runs first in play: AIMemory.Ensure)
    private static AIDownLog DownLogFor(string w)
    {
        if (string.IsNullOrEmpty(w)) return null;
        var s = S;
        if (s._downLog == null || s._downLogWorld != w) LoadDowns(w);
        return s._downLog;
    }

    public static void NoteChoice(string s)
    {
        _choices.Add(s);
        while (_choices.Count > 5) _choices.RemoveAt(0);
    }

    // Hit stats are kept apart for a broken weapon (durability 0: the game cuts its damage). Claude's WoodSword was at 0
    // and hit for ~11 while Gemini's working one hit for ~33 (ai2 stab3-7); one average mixed the two and gave a kill
    // time three times too long or too short. Broken = weapon id + offset (ObjectIDs are far below it; persisted as is).
    public const int BrokenKeyOffset = 1 << 24;
    public static ObjectID HitKey(ObjectID weapon, bool broken) => broken && weapon != ObjectID.None ? (ObjectID)((int)weapon + BrokenKeyOffset) : weapon;

    // Observed average damage per hit with this weapon and seconds per hit (null when not observed yet).
    public static bool HitStats(ObjectID weapon, out float perHit, out float secPerHit)
    {
        perHit = 0f; secPerHit = 0f;
        if (!_hit.TryGetValue(weapon, out var h) || h.n < 2 || h.gapN < 1) return false;
        perHit = h.sum / (float)h.n;
        secPerHit = math.max(0.2f, h.gapMs / 1000f / h.gapN);
        return true;
    }

    // Largest health this kind took to 0 in one hit (0 = never seen).
    public static int LethalHit(ObjectID enemy) => S._lethal.TryGetValue(enemy, out var v) ? v.hp : 0;
    // re-review 3: the defense / max health at the one-hit down (-1 / 0: not recorded)
    public static void LethalContext(ObjectID enemy, out int def, out int max) { def = -1; max = 0; if (S._lethal.TryGetValue(enemy, out var v)) { def = v.def; max = v.max; } }
    // the AI's defense now (the game's summarized Armor effect; -1 when it cannot be read)
    public static int Defense(World server, Entity player) { try { return EntityUtility.GetConditionEffectValue(ConditionEffect.Armor, player, server); } catch (Exception) { return -1; } }

    // How many of this character's downs (its own deaths.log) this kind is counted for: a down written with its causes
    // ("by: […]", 2026-11-11 on) counts for the enemies among them — none when an explosion did it; an older line for
    // the first enemy last seen (AIDownCause.LineEnemies).
    public static int DownsNear(ObjectID enemy)
    {
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            if (string.IsNullOrEmpty(w)) return 0;
            // goals.check 대기 5.1 (2026-11-15): the lines in memory (DownLogFor), no file access (this runs for every enemy note
            // of a decision build); counted again after a change of the length (Bytes = the file's length; it was the poll
            // thread's length, ≤~0.5 s old, so a down written just now counted from the next round — now at once)
            var log = DownLogFor(w);
            long len = log != null ? log.Bytes : 0;
            if (len != S._downsLen)
            {
                S._downsLen = len; S._downsNear.Clear();
                if (len > 0)
                    foreach (var kv in log.Counts())
                        if (Enum.TryParse(kv.Key, out ObjectID id)) { S._downsNear.TryGetValue(id, out int c); S._downsNear[id] = c + kv.Value; }
            }
            return S._downsNear.TryGetValue(enemy, out int n) ? n : 0;
        }
        catch { return 0; }
    }

    public static bool TakenStats(ObjectID enemy, out float perHit, out int n)
    {
        perHit = 0f; n = 0;
        if (!_taken.TryGetValue(enemy, out var t) || t.n == 0) return false;
        perHit = t.sum / (float)t.n; n = t.n;
        return true;
    }

    // Health change over the last `seconds` (negative = lost).
    // 재실기 5 후속: the look itself is AIBaseGuard.HpChangeWithin / HurtWithin (core-tests CMT 18)
    public static int HpChange(float seconds, float now) => AIBaseGuard.HpChangeWithin(_hist.Count, i => _hist[i].t, i => _hist[i].hp, seconds, now);

    // TEST ONLY (재실기 5 후속, live-2d1a-5): a health set by a test command (hp N / hp full / hp onehit, wait onehit's
    // lowering) is no hit here either — the history reads the set health (AITestRules.TestHpRebase), so self-defence's
    // '체력이 줄어듦' and the combat checks' hurt find no loss at the hold off; the next tick finds no drop (no hurt record,
    // no DMGPROBE line). A down (health 0 or less) is left as it is.
    public static void TestHpBaseline(int hp)
    {
        AITestRules.TestHpRebase(_hist.Count, (i, v) => { var s = _hist[i]; s.hp = v; _hist[i] = s; }, hp);
        if (_prevHp > 0) _prevHp = hp;
    }

    // 코어-안전지대 단계 3 recheck R1: health lost within `seconds` that a lower max health does not explain (hunger
    // lowers the max; AIBaseGuard.HurtBy)
    public static bool HurtRecently(float seconds, float now) => AIBaseGuard.HurtWithin(_hist.Count, i => _hist[i].t, i => _hist[i].hp, i => _hist[i].maxHp, seconds, now);

    public static void Tick(World server, Entity player, float now)
    {
        if (S.HelpSaid.Count > 0) GraveHelpPump();   // 무덤도움판정: the yes/no answers of the says near a help grave (this member's own)
        RetryDowns(now);   // review M1: only while the first deaths.log read failed (one compare otherwise)
        var em = server.EntityManager;
        if (!em.Exists(player) || !em.HasComponent<HealthCD>(player)) return;
        var h = em.GetComponentData<HealthCD>(player);
        TrackHp(h.health, now); PumpDeferredEatHealth(server, player, h.health, now);
        int hunger = em.HasComponent<HungerCD>(player) ? em.GetComponentData<HungerCD>(player).hunger : -1;
        float3 pos = em.GetComponentData<LocalTransform>(player).Position;
        // live-run fix 6 (사실 6): the max health with conditions (hunger below 25 lowers it by StarvingHealthDecrease ->
        // MaxHealthPercentage, HungerAndRunningSystem; the health above it goes with it, measured 100 -> 75 at hunger 0) — so a
        // starving drop is a lower max, not a hit (AIBaseGuard.HurtBy). 합치기 전 수정 6: read every tick, for every drop check
        int prevMax = S._maxNow;
        int maxC = em.HasBuffer<SummarizedConditionEffectsBuffer>(player) ? h.GetMaxHealthWithConditions(em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true)) : h.maxHealth;
        S._maxNow = maxC;
        int lost = _prevHp > 0 ? AIBaseGuard.HurtAmount(_prevHp, h.health, maxC) : 0;
        if (lost > 0 && prevMax > maxC && maxC > 0 && h.health > 0
            && AIBaseGuard.IsMaxHealthScaleDrop(_prevHp, prevMax, h.health, maxC, IsDamageTickNewNow(em, player)))
        {
            lost = 0;
            AIBaseGuard.RebaseMaxHealthScale(_hist.Count, i => _hist[i].hp, i => _hist[i].maxHp, (i, nh, nm) => { var s = _hist[i]; s.hp = nh; s.maxHp = nm; _hist[i] = s; }, _prevHp, prevMax, h.health, maxC);
        }

        // damage attribution: a drop while exactly one enemy kind is within 2.5 tiles
        HurtHit hit = null;   // 쓰러진 원인: this frame's drop with what did it (null: no drop)
        if (lost > 0)
        {
            var o = S._combatEvidenceFrame == Time.frameCount && S._combatObservation != null
                ? S._combatObservation : AIObservation.Take(server, player, false);
            // 쓰러진 원인 (2026-11-11): every drop is put on what did it — an explosion, an enemy that targets the AI
            // within reach, a condition, a projectile — whether or not an enemy is in view (the down sums them)
            hit = NoteHit(server, player, pos, now, o, lost, _prevHp, h.health, hunger, prevMax, maxC);
            // 실측결함수정3 N8: a drop with no enemy in view: what was on the AI and around it then (a damage-over-time
            // condition, a projectile from out of view) — the down record names it (run2 t=154.4 had only "원인 모름")
            if (o.enemies.Count == 0)
            {
                string why = HurtWhy(server, player, pos);
                if (now - S._hurtLogAt >= 1f) { S._hurtLogAt = now; AIPlayerSpikeMod.Log($"VITALS: hurt with no enemy in view: health {_prevHp} -> {h.health}; {(why != "" ? why : "no damage-over-time condition, no projectile within 4 tiles")}{(hit.Kind == "explosion" ? $"; explosion {hit.Name} ({hit.Src})" : "")}"); }
            }
        }
        // 쓰러진 원인: an explosion's drop is not this enemy kind's hit (the taken-damage average)
        if (lost > 0 && h.health > 0 && AIDownCause.TakenMayCredit(hit))
        {
            var o = AIObservation.Take(server, player, false);
            var near = o.enemies.FindAll(e => e.dist <= 2.5f);
            // 전투-동료보호 (AITakenFacts.Credit): only an enemy of one kind that targets this AI gets the drop, and only when
            // nothing else explains it (live run 3: two drops of 1 near a Caveling became "약 1/번"; review G2: a shot)
            // 아군 화살 오인 (2026-11-12): not when the game's record put the drop on another enemy kind
            bool confirmedAttacker = AIDownCause.ConfirmedAttacker(hit);
            if (near.Count > 0 && near.TrueForAll(e => e.id == near[0].id)
                && (confirmedAttacker || AITakenFacts.Credit(1, near.Exists(e => TargetsMeSafe(server, e.entity, player)), HitFromElsewhere(server, player, pos, o, near[0])))
                && AIDownCause.TakenMayCredit(hit, near[0].id.ToString()))
            {
                _taken.TryGetValue(near[0].id, out var t);
                t.sum += lost; t.n++;
                _taken[near[0].id] = t;
                // interval between consecutive hits from this kind (shorter than 4 s: the same fight)
                S._takenGap.TryGetValue(near[0].id, out var g);
                if (now - g.lastT < 4f && now > g.lastT) { g.gapMs += (int)((now - g.lastT) * 1000f); g.gapN++; }
                g.lastT = now; S._takenGap[near[0].id] = g;
                AIMemory.MarkDirty();
            }
        }
        // a hit that took the AI from health X straight to 0 (the drop above only counts hits it survived, so a
        // one-hit down by a MushroomBrute left "damage unknown", ai2 2026-11-04): remember "at least X in one hit"
        // 쓰러진 원인: not when an explosion, a condition or hunger took it (2026-11-11 down 3: slimes in view, a wall blew)
        if (_prevHp > 0 && h.health <= 0 && AIDownCause.EnemyMayOwn(hit))
        {
            var o = AIObservation.Take(server, player, false);
            var near = o.enemies.FindAll(e => e.dist <= 2.5f);
            // 아군 화살 오인 (2026-11-12): the enemy the game's record named first, else the one kind within reach
            string lk = AIDownCause.LethalKind(hit, near.ConvertAll(e => e.id.ToString()));
            if (lk != "" && Enum.TryParse(lk, out ObjectID who))
            {
                if (!AIDownCause.LethalMayRecord(hit, near.Count))
                    AIPlayerSpikeMod.Log($"VITALS: skipped lethal one-hit memory for {who} (multi-hit: sameTick={hit?.SameTickAttackers ?? 0} near={near.Count} hp={_prevHp}->0)");
                else
                {
                    S._lethal.TryGetValue(who, out var was);
                    if (_prevHp > was.hp) S._lethal[who] = (_prevHp, Defense(server, player), h.maxHealth);
                    AIPlayerSpikeMod.Log($"VITALS: one hit from {who}{(hit != null && hit.Src == "game_attacker" ? " (game damage record)" : "")} took health {_prevHp} -> 0 (remembered: this kind can do at least {_prevHp} in one hit; defense {Defense(server, player)}, max health {h.maxHealth})");
                    AIMemory.MarkDirty();
                }
            }
        }

        if (!_down && h.health <= 0 && _prevHp > 0) Down(server, player, now, pos, hunger);
        else if (_down && h.health > 0)
        {
            _down = false;
            AIPlayerSpikeMod.Log($"VITALS: stood up again after {now - _downAt:F1}s at ({pos.x:F1},{pos.z:F1}) health {h.health}/{h.maxHealth} hunger {hunger}");
            LossAtStandUp(server, player, now, pos);   // 실기 D9: before the back_up report, which carries it
            AIPlanner.UnusedMatch(server, player);   // the gear left in the grave: its records end
            AIPlanner.OnBackUp(server, player);
        }
        _prevHp = h.health;
        S._combatObservation = null; S._combatEvidence = null;

        if (now - _lastSample < 0.5f) return;
        _lastSample = now;
        // 실기 D9: the bag alive (the down's loss is counted against the last one), and the graves in view
        if (h.health > 0 && !_down)
        {
            try { S._bagAlive = AIBody.InventoryCounts(server, player); ReadGravesAlive(server.EntityManager, player); WatchGraves(server, now, pos); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: bag sample failed", e); }
        }
        string en = "";
        try { en = AIObservation.NearestEnemiesText(server, player, pos); }
        catch { }
        _hist.Add(new Sample { t = now, hp = h.health, maxHp = maxC, hunger = hunger, pos = pos, enemies = en });
        while (_hist.Count > 0 && now - _hist[0].t > 12f) _hist.RemoveAt(0);
        if (h.health > 0) WatchExplosives(server, pos, now);   // 쓰러진 원인: every sample (0.5 s), and at a drop
    }
    // ------------------------------------------------------------------------------------------- 쓰러진 원인 (2026-11-11)

    private const int ExplosiveScan = 3;   // tiles around the AI whose explosive walls are watched (7x7)
    // wall tileset -> object name ("" not explosive), and until when that answer holds
    private static readonly Dictionary<int, (string name, float until)> _explosiveTileset = new Dictionary<int, (string, float)>();
    private const float ExplosiveRetry = 30f;   // 검수 1-5: a failed wall-data read is asked again after this many seconds

    // The explosive wall's object name for a wall tileset, "" when it is not explosive (the game's IsExplosiveCD on the
    // wall's prefab, AIWallData.IsExplosive). A read that gave the wall's data is kept for good; one that did not (the
    // game data not there yet while a world loads, or a tileset with no wall object) only for ExplosiveRetry seconds —
    // kept for good it would turn the vanished-wall watch off for that wall kind until the game restarts.
    internal static string ExplosiveWall(World server, int tileset, float now)
    {
        if (_explosiveTileset.TryGetValue(tileset, out var c) && now <= c.until) return c.name;
        bool read = AIWallData.TryGet(server, tileset, out _, out _, out ObjectID obj);
        string n = read && AIWallData.IsExplosive(server, obj) ? obj.ToString() : "";
        _explosiveTileset[tileset] = (n, read ? float.MaxValue : now + ExplosiveRetry);
        return n;
    }

    // A wall this AI's own swings broke (MineSkill in its swing phase, the tunnel's walls too): remembered when it is an
    // explosive one. A wall that went while the AI was still walking to it is not this (검수 1-6): the watch below sees
    // it vanish.
    public static void NoteMined(World server, int2 tile, ObjectID wallObj, float now)
    {
        try
        {
            if (wallObj == ObjectID.None || !AIWallData.IsExplosive(server, wallObj)) return;
            AIDownCause.Mark(S._blasts, tile.x, tile.y, wallObj.ToString(), now, true);
            S._expNear.Remove(tile);
            AIPlayerSpikeMod.Log($"VITALS: this AI broke an explosive wall {wallObj} at ({tile.x},{tile.y}) — a health drop within {AIDownCause.BlastWindow:F1}s and {AIDownCause.BlastReach:F0} tiles is put on its explosion");
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: note mined wall failed", e); }
    }

    // The explosive walls within ExplosiveScan tiles now, against those of the last look: one that is gone is marked
    // (it may be exploding). Called every sample and at every health drop.
    private static void WatchExplosives(World server, float3 pos, float now)
    {
        try
        {
            var tr = new AITileReader(server);
            if (!tr.Ok) return;
            int2 c = AIBody.TileOf(pos);
            var cur = new Dictionary<int2, string>();
            for (int dx = -ExplosiveScan; dx <= ExplosiveScan; dx++)
                for (int dy = -ExplosiveScan; dy <= ExplosiveScan; dy++)
                {
                    var p = new int2(c.x + dx, c.y + dy);
                    if (!tr.HasWall(p, out var w, out _, out _)) continue;
                    string n = ExplosiveWall(server, w.tileset, now);
                    if (n != "") cur[p] = n;
                }
            foreach (var kv in S._expNear)
            {
                if (cur.ContainsKey(kv.Key)) continue;
                if (math.abs(kv.Key.x - c.x) > ExplosiveScan || math.abs(kv.Key.y - c.y) > ExplosiveScan) continue;   // walked out of the scan, not gone
                if (AIDownCause.Marked(S._blasts, kv.Key.x, kv.Key.y, now)) continue;                                // this AI's own break is marked already
                var bm = AIDownCause.Mark(S._blasts, kv.Key.x, kv.Key.y, kv.Value, now, false);
                bm.By = AIBlastWatch.LitByFor((kv.Key.x, kv.Key.y), AIAgent.Cur.Name, out bm.BySure);   // 폭발 벽 2차: who lit it (null: not seen lit)
            }
            S._expNear = cur;
            S._blasts.RemoveAll(x => now - x.At > AIDownCause.MarkKeep);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: explosive wall watch failed", e); }
    }

    // Combat sense runs before the vitals tick. Share the evidence so both see the same damage record.
    internal static bool EnvironmentalDrop(World server, Entity player, float3 pos, float now, int hp, int drop)
    {
        if (drop <= 0) return false;
        var st = S; var em = server.EntityManager;
        int hunger = em.HasComponent<HungerCD>(player) ? em.GetComponentData<HungerCD>(player).hunger : -1;
        var obs = AIObservation.Take(server, player, false); var ev = Evidence(server, player, pos, now, obs, hunger);
        st._combatObservation = obs; st._combatEvidence = ev; st._combatEvidenceFrame = Time.frameCount;
        return AIDownCause.EnvironmentalDrop(AIDownCause.Preview(st._hits, st._blasts, ev, pos.x, pos.z, now, drop, hp + drop, hp), ev.DamageFloorHere);
    }

    // What was around the AI at this frame's health drop (read only at a drop).
    private static HurtEvidence Evidence(World server, Entity player, float3 pos, float now, AIObservation o, int hunger)
    {
        if (S._combatEvidenceFrame == Time.frameCount && S._combatEvidence != null) return S._combatEvidence;
        var ev = new HurtEvidence { Hunger = hunger };
        try
        {
            var em = server.EntityManager;
            WatchExplosives(server, pos, now);   // a wall that vanished since the last sample is marked before it is looked for
            // (which mark the drop may be put on, and whether it is used, is AIDownCause.Note's — 검수 1-1)
            // an explosion entity near (a bomb, another player's or an enemy's blast): within its radius + 1, at least 4 tiles
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ExplosionCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                float best = float.MaxValue;
                foreach (var e in ents)
                {
                    float d = math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, pos.xz);
                    var x = em.GetComponentData<ExplosionCD>(e);
                    if (d > math.max(AIDownCause.BlastReach, x.radius + 1f) || d >= best) continue;
                    best = d; ev.BlastDist = d;
                    ev.BlastName = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : x.cameFromBomb ? "Bomb" : "Explosion";
                    var xp = em.GetComponentData<LocalTransform>(e).Position;
                    ev.BlastBy = null; ev.BlastBySure = false;
                    // 폭발 벽 2차: the blast of a wall seen lit. fix13 (13판 L8 by=?): a wall's own blast (ExplodeStateSystem ->
                    // ExplosiveWallExplosion) does not set cameFromExplosive (only ExplosiveSystem does), so only a bomb is left out
                    if (!x.cameFromBomb) ev.BlastBy = AIBlastWatch.LitByNear(xp.x, xp.z, AIAgent.Cur.Name, out ev.BlastBySure);
                }
            }
            // the nearest enemy within reach that targets this AI; the nearest ranged one in view that targets it
            foreach (var e in o.enemies)   // nearest first
            {
                bool reach = e.dist <= AIDownCause.FoeReach, ranged = false;
                if (!reach) { if (ev.RangedName != "") continue; try { ranged = AIEnemyTell.IsRanged(em, e.entity, e.id); } catch (Exception) { ranged = false; } if (!ranged) continue; }
                else if (ev.FoeName != "") continue;
                if (!TargetsMeSafe(server, e.entity, player)) continue;
                if (reach)
                {
                    ev.FoeName = e.id.ToString(); ev.FoeDist = e.dist;
                    // 검수 1-1: what one hit of this kind usually takes, when learned (a drop far above it is not its hit)
                    if (_taken.TryGetValue(e.id, out var tk) && tk.n > 0) { ev.FoeUsual = tk.sum / (float)tk.n; ev.FoeUsualN = tk.n; }
                }
                else { ev.RangedName = e.id.ToString(); ev.RangedDist = e.dist; }
            }
            if (em.HasBuffer<ConditionsBuffer>(player))
            {
                var cb = em.GetBuffer<ConditionsBuffer>(player, true);
                for (int i = 0; i < cb.Length; i++)
                {
                    var cd = cb[i].condition.conditionData; string n = cd.conditionID.ToString();
                    if (!IsDot(n)) continue;
                    if (!ev.Dots.Exists(x => x.StartsWith(n + "("))) ev.Dots.Add($"{n}(값 {cd.value})");
                    if (cd.value > ev.DotValue) ev.DotValue = cd.value;
                }
            }
            ev.DamageFloorName = DamageFloorNear(server, pos, out ev.DamageFloorHere, out ev.DamageFloorConditionId, out ev.DamageFloorTickDmg);
            // 아군 화살 오인 (2026-11-12): a player's shot is left out while PvP is off (AIShots; unread owner/faction/PvP: kept)
            int pvp = PvpOn(em);
            foreach (var s in ShotsNear(em, pos, player, 16)) AIShots.Add(ev, s.shot, pvp);
        }
        catch (Exception e)
        {
            ev.ReadFailed = true;
            // 검수 1-8: once per character (it ran at every health drop)
            if (!S._evidenceErr) { S._evidenceErr = true; AIPlayerSpikeMod.LogError("vitals: hurt evidence failed (logged once for this character; such drops are recorded as unknown, read_failed)", e); }
        }
        ReadDamageRecord(server, player, pos, ev);
        return ev;
    }

    // 아군 화살 오인 (2026-11-12): the game's own record of the hit — LastDamageTakenTimeCD's tick, the tick read at the drop
    // before, the server tick, and every slot of PlayerRecentAttackersBuffer (AIDownCause.GameAttacker decides). A failed
    // read leaves the record empty (the drop is read as before) and is logged once per character.
    private static void ReadDamageRecord(World server, Entity player, float3 pos, HurtEvidence ev)
    {
        ev.PrevDamageTick = S._lastDmgTick;
        try
        {
            var em = server.EntityManager;
            ev.ServerTick = ServerTickNow(em);
            if (em.HasComponent<LastDamageTakenTimeCD>(player))
            {
                var t = em.GetComponentData<LastDamageTakenTimeCD>(player).lastDamageTick;
                if (t.IsValid) ev.DamageTick = t.TickIndexForValidTick;
            }
            if (em.HasBuffer<PlayerRecentAttackersBuffer>(player))
            {
                var b = em.GetBuffer<PlayerRecentAttackersBuffer>(player, true);
                for (int i = 0; i < b.Length; i++)
                    ev.Attackers.Add(AttackerOf(em, b[i].attacker, player, pos, b[i].Tick.IsValid ? b[i].Tick.TickIndexForValidTick : -1L, true));
            }
        }
        catch (Exception e)
        {
            ev.DamageTick = -1; ev.Attackers.Clear();
            if (!S._recordErr) { S._recordErr = true; AIPlayerSpikeMod.LogError("vitals: the game's damage record (LastDamageTakenTimeCD, PlayerRecentAttackersBuffer) could not be read (logged once for this character; drops are read without it)", e); }
        }
    }
    private static long ServerTickNow(EntityManager em)
    {
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
        {
            if (q.CalculateEntityCount() != 1) return -1;
            var t = q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
            return t.IsValid ? t.TickIndexForValidTick : -1L;
        }
    }
    // What one attacker slot holds at this frame (RecentAttacker.Kind). A projectile is read as its owner when that can
    // be read (once: viaShot).
    private static RecentAttacker AttackerOf(EntityManager em, Entity a, Entity player, float3 pos, long tick, bool viaShot)
    {
        var r = new RecentAttacker { Tick = tick };
        if (a == Entity.Null) { r.Kind = "none"; return r; }
        if (a == player) { r.Kind = "self"; r.Name = "나"; return r; }
        if (!em.Exists(a)) { r.Kind = "gone"; r.Name = "사라짐"; return r; }
        if (viaShot && em.HasComponent<OwnerReferenceCD>(a) && (em.HasComponent<ProjectileCD>(a) || (!em.HasComponent<EnemyCD>(a) && (em.HasComponent<MortarProjectileCD>(a) || em.HasComponent<ExplosionCD>(a) || em.HasComponent<AttackContinuouslyCD>(a)))))
        {
            var o = em.GetComponentData<OwnerReferenceCD>(a).owner;
            if (o != Entity.Null && o != a && em.Exists(o)) return AttackerOf(em, o, player, pos, tick, false);
        }
        if (em.HasComponent<LocalTransform>(a)) r.Dist = math.distance(em.GetComponentData<LocalTransform>(a).Position.xz, pos.xz);
        string id = em.HasComponent<ObjectDataCD>(a) ? em.GetComponentData<ObjectDataCD>(a).objectID.ToString() : "";
        if (em.HasComponent<PlayerGhost>(a)) { r.Kind = "player"; r.Name = "플레이어"; }
        else if (em.HasComponent<ExplosionCD>(a)) { r.Kind = "explosion"; r.Name = id != "" ? id : "Explosion"; }
        else if (id != "" && (em.HasComponent<EnemyCD>(a) ? AIEnemyFilter.IsHostileEnemy(em, a, player) : !AIEnemyFilter.IsPlayerOwnedOrFriendly(em, a, player) && HostileFaction(em, a))) { r.Kind = "enemy"; r.Name = id; }
        else { r.Kind = "other"; r.Name = id != "" ? id : "이름없음"; }
        return r;
    }
    private static bool HostileFaction(EntityManager em, Entity a)
    {
        if (!em.HasComponent<FactionCD>(a)) return false;
        var f = em.GetComponentData<FactionCD>(a).faction;
        return f != FactionID.None && f != FactionID.Player && f != FactionID.PlayerMinion && f != FactionID.Neutral && f != FactionID.Merchant;
    }

    // 아군 화살 오인 (2026-11-12): the world's PvP switch (WorldInfoCD.pvpEnabled): 1 on, 0 off, -1 not read
    private static int PvpOn(EntityManager em)
    {
        try
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<WorldInfoCD>()))
                return q.CalculateEntityCount() == 1 ? (q.GetSingleton<WorldInfoCD>().pvpEnabled ? 1 : 0) : -1;
        }
        catch (Exception) { return -1; }
    }
    // The projectiles within 4 tiles of the AI, nearest first (at most max), each with its owner and faction as read
    // (AIShots: ShotSeen) and the names the probe line gives them.
    private static List<(ShotSeen shot, string owner, string side)> ShotsNear(EntityManager em, float3 pos, Entity player, int max)
    {
        var l = new List<(ShotSeen shot, string owner, string side)>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ProjectileCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                float d = math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, pos.xz);
                if (d > 4f) continue;
                var s = new ShotSeen { Name = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : "", Dist = d };   // 검수 1 F2: "" = no ObjectDataCD (AIShots.Candidate: never a cause)
                string owner = "모름", side = "모름";
                try
                {
                    if (em.HasComponent<OwnerReferenceCD>(e))
                    {
                        var o = em.GetComponentData<OwnerReferenceCD>(e).owner;
                        owner = ProbeName(em, o, player);
                        if (o != Entity.Null && em.Exists(o)) s.OwnerPlayer = o == player || em.HasComponent<PlayerGhost>(o) ? 1 : 0;
                        s.OwnerMe = o == player;   // 검수 1 F3: always left out (AIShots.Drop)
                    }
                    if (em.HasComponent<FactionCD>(e))
                    {
                        var f = em.GetComponentData<FactionCD>(e);
                        side = $"{f.faction} 팀 {f.pvpTeam}";
                        if (f.faction != FactionID.None) s.Side = f.faction == FactionID.Player || f.faction == FactionID.PlayerMinion ? 1 : 0;
                    }
                }
                catch (Exception) { s.OwnerPlayer = -1; s.Side = -1; owner = side = "읽기 오류"; }
                l.Add((s, owner, side));
            }
        l.Sort((a, b) => a.shot.Dist.CompareTo(b.shot.Dist));
        if (l.Count > max) l.RemoveRange(max, l.Count - max);
        return l;
    }

    private static bool IsDamageTickNewNow(EntityManager em, Entity player)
    {
        try
        {
            long serverTick = ServerTickNow(em);
            if (serverTick < 0) return true;
            long dmgTick = -1;
            if (em.HasComponent<LastDamageTakenTimeCD>(player)) { var t = em.GetComponentData<LastDamageTakenTimeCD>(player).lastDamageTick; if (t.IsValid) dmgTick = t.TickIndexForValidTick; }
            return dmgTick >= 0 && AIDownCause.DamageTickNew(new HurtEvidence { DamageTick = dmgTick, PrevDamageTick = S._lastDmgTick, ServerTick = serverTick });
        }
        catch (Exception e) { if (!S._recordErr) { S._recordErr = true; AIPlayerSpikeMod.LogError("vitals: damage tick read failed", e); } return true; }
    }

    private static bool ReadDamageFloorAt(AITileReader tr, int2 t, out int condId, out int tickDmg, out string label)
    {
        condId = 0; tickDmg = 0; label = "";
        if (!AIContinuousHazard.TryReadTileDamageFloorKind(tr, t.x, t.y, out string kind, out tickDmg)) return false;
        condId = kind == "acid" ? AIHazardStep.AcidDamageConditionId : kind == "lava" ? AIHazardStep.BurningConditionId : 0;
        label = kind == "acid" ? "산성 바닥" : kind == "lava" ? "화염 바닥" : "위험 바닥"; return true;
    }
    private static string DamageFloorNear(World server, float3 pos, out bool here, out int condId, out int tickDmg)
    {
        here = false; condId = 0; tickDmg = 0;
        try {
            var tr = new AITileReader(server); if (!tr.Ok) return "";
            int2 c = AIBody.TileOf(pos);
            if (ReadDamageFloorAt(tr, c, out condId, out tickDmg, out string h)) { here = true; return h; }
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                if ((dx != 0 || dy != 0) && ReadDamageFloorAt(tr, new int2(c.x + dx, c.y + dy), out condId, out tickDmg, out string adj)) return adj;
            return "";
        } catch { return ""; }
    }
    private static string DamageFloorNear(World server, float3 pos)
    { string f = DamageFloorNear(server, pos, out bool here, out _, out _); return f == "" ? "" : (here ? f : f + "(인접)"); }

    // One health drop on record, with the probe line of what the game itself kept of it. Which gone wall it may be put
    // on, whether that mark is used, and whether it follows the drop before it: AIDownCause.Note (Unity-free, tested).
    private static HurtHit NoteHit(World server, Entity player, float3 pos, float now, AIObservation o, int lost, int hp0, int hp1, int hunger, int prevMax, int maxC)
    {
        var ev = Evidence(server, player, pos, now, o, hunger);
        var hit = AIDownCause.Note(S._hits, S._blasts, ev, pos.x, pos.z, now, lost, hp0, hp1);
        if (hit.Kind == "explosion") AIPlayerSpikeMod.Log($"VITALS: health {hp0} -> {hp1} put on an explosion: {hit.Name} ({hit.Src}, {hit.Dist:F1} tiles)");
        DamageProbe(server, player, pos, now, hp0, hp1, hit, ev, prevMax, maxC);
        if (ev.DamageTick >= 0) S._lastDmgTick = ev.DamageTick;   // 아군 화살 오인: the next drop's 'tick before'
        return hit;
    }

    // ---- B probe (기록만, 2026-11-11): what the game's own damage records hold at the frame the mod sees the drop. Nothing
    // decides by it; the next live run tells whether they can be read from here (they may be emptied inside the game's
    // system group before this frame). One line per drop (two a second at most, a down always); a failed read logs
    // once and turns the probe off (for that character).
    private static string ProbeName(EntityManager em, Entity e, Entity player)
    {
        if (e == Entity.Null) return "없음";
        if (e == player) return "나";
        if (!em.Exists(e)) return "사라짐";
        if (em.HasComponent<ObjectDataCD>(e)) return em.GetComponentData<ObjectDataCD>(e).objectID.ToString();
        return em.HasComponent<PlayerGhost>(e) ? "플레이어" : "이름없음";
    }
    private static string ProbeChange(EntityManager em, HealthChange c, Entity player)
        => $"{{대상 {ProbeName(em, c.entity, player)} 가해 {ProbeName(em, c.causedByEntity, player)} 양 {c.amount} 폭발 {(c.damagedByExplosion ? 1 : 0)} 사망 {(c.wasKilled ? 1 : 0)}}}";
    private static void DamageProbe(World server, Entity player, float3 pos, float now, int hp0, int hp1, HurtHit hit, HurtEvidence ev, int prevMax, int maxC)
    {
        if (S._probeOff) return;
        if (hp1 > 0 && now - S._probeLogAt < 0.5f) return;
        S._probeLogAt = now;
        try
        {
            var em = server.EntityManager;
            var sb = new StringBuilder($"DMGPROBE health {hp0} -> {hp1} mod={hit.Kind}:{hit.Name}({hit.Src})");
            if (prevMax > 0 || maxC > 0) sb.Append($" maxHp {prevMax}->{maxC}");
            // 1. HealthChangeBuffer on the player itself
            if (em.HasBuffer<HealthChangeBuffer>(player))
            {
                var b = em.GetBuffer<HealthChangeBuffer>(player, true);
                sb.Append($" | HealthChangeBuffer(나) {b.Length}건");
                for (int i = 0; i < b.Length && i < 4; i++) sb.Append(' ').Append(ProbeChange(em, b[i].healthChange, player));
            }
            else sb.Append(" | HealthChangeBuffer(나) 없음");
            // 2. every entity with a HealthChangeBuffer: how many, and the changes whose target is this player
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<HealthChangeBuffer>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                int total = 0, mine = 0; var shown = new List<string>();
                for (int k = 0; k < ents.Length && k < 256; k++)
                {
                    var b = em.GetBuffer<HealthChangeBuffer>(ents[k], true);
                    total += b.Length;
                    for (int i = 0; i < b.Length; i++)
                    {
                        if (b[i].healthChange.entity != player) continue;
                        mine++;
                        if (shown.Count < 4) shown.Add($"{ProbeChange(em, b[i].healthChange, player)}@{(ents[k] == player ? "나" : ProbeName(em, ents[k], player))}");
                    }
                }
                sb.Append($" | HealthChangeBuffer(전체) 엔티티 {ents.Length} 항목 {total} 그중 대상=나 {mine}건{(shown.Count > 0 ? " " + string.Join(" ", shown) : "")}");
            }
            // 3. the player's recent attackers (a tick ring buffer). 아군 화살 오인 (2026-11-12): every slot (it showed the last 4
            // of 8, and the newest was often among the others), the write pointer and the slot before it (the newest if the
            // pointer is the next slot to write — not confirmed), each slot as AIDownCause.GameAttacker saw it
            if (em.HasBuffer<PlayerRecentAttackersBuffer>(player))
            {
                var b = em.GetBuffer<PlayerRecentAttackersBuffer>(player, true);
                sb.Append($" | PlayerRecentAttackersBuffer {b.Length}건");
                if (em.HasComponent<PlayerRecentAttackersBufferPointerCD>(player))
                {
                    int next = em.GetComponentData<PlayerRecentAttackersBufferPointerCD>(player).NextIndex;
                    sb.Append($" NextIndex {next}{(b.Length > 0 ? $" 최신칸(추정) {(next + b.Length - 1) % b.Length}" : "")}");
                }
                else sb.Append(" NextIndex 없음");
                for (int i = 0; i < b.Length; i++)
                {
                    var a = i < ev.Attackers.Count ? ev.Attackers[i] : null;
                    sb.Append($" [{i}]{{틱 {(b[i].Tick.IsValid ? b[i].Tick.TickIndexForValidTick.ToString() : "무효")} 가해 {ProbeName(em, b[i].attacker, player)}{(a != null ? $" {a.Kind}{(a.Dist >= 0f ? $" {a.Dist:F1}칸" : "")}" : "")}}}");
                }
            }
            else sb.Append(" | PlayerRecentAttackersBuffer 없음");
            // 4. the last damage tick; 아군 화살 오인: the one read at the drop before, the server tick now, the attacker taken
            if (em.HasComponent<LastDamageTakenTimeCD>(player))
            {
                var t = em.GetComponentData<LastDamageTakenTimeCD>(player).lastDamageTick;
                sb.Append($" | LastDamageTakenTimeCD 틱 {(t.IsValid ? t.TickIndexForValidTick.ToString() : "무효")}");
            }
            else sb.Append(" | LastDamageTakenTimeCD 없음");
            var ga = AIDownCause.GameAttacker(ev);
            sb.Append($" 직전피해틱 {(ev.PrevDamageTick >= 0 ? ev.PrevDamageTick.ToString() : "없음")} 서버틱 {(ev.ServerTick >= 0 ? ev.ServerTick.ToString() : "모름")} 새틱 {(AIDownCause.DamageTickNew(ev) ? 1 : 0)} 게임가해자 {(ga != null ? ga.Name : "없음")}");
            // 6. 아군 화살 오인: the world's PvP switch and the projectiles within 4 tiles with their owner and faction, and
            // whether the cause reading kept them (AIShots)
            int pvp = PvpOn(em);
            var shots = ShotsNear(em, pos, player, 6);
            sb.Append($" | PvP {(pvp == 1 ? "켜짐" : pvp == 0 ? "꺼짐" : "모름")} | 투사체 4칸 안 {shots.Count}건");
            foreach (var s in shots) sb.Append($" {{{(s.shot.Name != "" ? s.shot.Name : "이름없음")} {s.shot.Dist:F1}칸 주인 {s.owner} 편 {s.side} {(AIShots.Candidate(s.shot, pvp) ? "넣음" : AIShots.Drop(s.shot, pvp) ? "뺌" : "이름없어 원인 아님")}}}");
            // 5. explosion entities within 8 tiles (do they still exist at this frame?)
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ExplosionCD>(), ComponentType.ReadOnly<LocalTransform>()))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                var near = new List<string>();
                foreach (var e in ents)
                {
                    float d = math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, pos.xz);
                    if (d > 8f || near.Count >= 4) continue;
                    var x = em.GetComponentData<ExplosionCD>(e);
                    near.Add($"{{{ProbeName(em, e, player)} {d:F1}칸 피해 {x.damage} 반경 {x.radius:F1} 줬음 {(x.hasDealtDamage ? 1 : 0)} 폭발물 {(x.cameFromExplosive ? 1 : 0)} 폭탄 {(x.cameFromBomb ? 1 : 0)}}}");
                }
                sb.Append($" | ExplosionCD 전체 {ents.Length} 8칸 안 {near.Count}건{(near.Count > 0 ? " " + string.Join(" ", near) : "")}");
            }
            string floor = DamageFloorNear(server, pos);
            if (floor != "") sb.Append($" | 위험바닥 {floor}");
            if (hit.Kind == "unknown" && em.HasBuffer<ConditionsBuffer>(player))
            {
                var cb = em.GetBuffer<ConditionsBuffer>(player, true); var conds = new List<string>();
                for (int i = 0; i < cb.Length && conds.Count < 8; i++) { var cd = cb[i].condition.conditionData; if (cd.conditionID != ConditionID.None) conds.Add($"{cd.conditionID}({cd.value})"); }
                if (conds.Count > 0) sb.Append($" | 상태({cb.Length}) {string.Join(", ", conds)}");
            }
            AIPlayerSpikeMod.Log(sb.ToString());
        }
        catch (Exception e) { S._probeOff = true; AIPlayerSpikeMod.LogError("DMGPROBE read failed; the probe is off for this run", e); }
    }

    // 실측결함수정3 N8: the damage-over-time conditions on the AI (poison, burning, damage-over-time auras) and the
    // projectiles within 4 tiles, as one fact ("" when none)
    // 전투-동료보호: the attribution reads (a failed read gives no credit)
    private static bool TargetsMeSafe(World server, Entity e, Entity player)
    {
        try { return AIEdge.TargetsMe(server, e, player); } catch (Exception) { return false; }
    }
    // The drop may come from something other than the near kind: a damage-over-time condition on the AI, another kind's
    // ranged attacker in view, or a projectile within 4 tiles while the near kind is not a ranged one (review G2).
    // A failed read counts as explained (no credit).
    private static bool HitFromElsewhere(World server, Entity player, float3 pos, AIObservation o, SeenEnemy nearOne)
    {
        if (DamageOverTimeOn(server, player)) return true;
        if (DamageFloorNear(server, pos, out bool onFloor, out _, out _) != "" && onFloor) return true;
        try
        {
            var em = server.EntityManager;
            if (o.enemies.Exists(x => x.id != nearOne.id && AIEnemyTell.IsRanged(em, x.entity, x.id))) return true;
            if (AIEnemyTell.IsRanged(em, nearOne.entity, nearOne.id)) return false;   // its own shots are its hits
            // 아군 화살 오인 (2026-11-12): not a player's shot while PvP is off (AIShots; this AI's own arrows starved the
            // learning while it used a bow)
            int pvp = PvpOn(em);
            foreach (var s in ShotsNear(em, pos, player, 16)) if (!AIShots.Drop(s.shot, pvp)) return true;
            return false;
        }
        catch (Exception) { return true; }
    }

    private static bool DamageOverTimeOn(World server, Entity player)
    {
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ConditionsBuffer>(player)) return false;
            var cb = em.GetBuffer<ConditionsBuffer>(player, true);
            for (int i = 0; i < cb.Length; i++) if (IsDot(cb[i].condition.conditionData.conditionID.ToString())) return true;
            return false;
        }
        catch (Exception) { return true; }
    }
    internal static bool IsDot(string n) => n == "AcidDamage" || n == "Poisoned" || n == "Burning" || n == "AuraBurning" || n.EndsWith("DamageOverTime") && !n.Contains("Immune") && !n.Contains("Apply");

    private static string HurtWhy(World server, Entity player, float3 pos)
    {
        var dots = new List<string>(); var shots = new List<string>();
        string floor = "";
        try
        {
            var em = server.EntityManager;
            if (em.HasBuffer<ConditionsBuffer>(player))
            {
                var cb = em.GetBuffer<ConditionsBuffer>(player, true);
                for (int i = 0; i < cb.Length; i++)
                {
                    var cd = cb[i].condition.conditionData; string n = cd.conditionID.ToString();
                    bool dot = IsDot(n);
                    if (dot && !dots.Exists(x => x.StartsWith(n + "("))) dots.Add($"{n}(값 {cd.value})");
                }
            }
            // 아군 화살 오인 (2026-11-12): not a player's shot while PvP is off (AIShots)
            int pvp = PvpOn(em);
            foreach (var s in ShotsNear(em, pos, player, 16))
            {
                if (!AIShots.Candidate(s.shot, pvp)) continue;
                shots.Add(AIShots.Label(s.shot));
                if (shots.Count >= AIShots.Max) break;
            }
            floor = DamageFloorNear(server, pos);
        }
        catch (Exception ex) { return "확인 오류 " + ex.GetType().Name; }
        string baseWhy = AIOutcomes.HurtWithoutEnemy(dots, shots);
        return floor == "" ? baseWhy : (baseWhy == "" ? $"위험 바닥({floor})" : $"{baseWhy}; 위험 바닥({floor})");
    }

    private static void Down(World server, Entity player, float now, float3 pos, int hunger)
    {
        _down = true; _downAt = now; Downs++;
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        long nowUnix = nowUtc.ToUnixTimeSeconds();
        var dt = AIBody.TileOf(pos);
        S._downLoss = new DownLoss { Down = Downs, At = now, Unix = nowUnix, X = dt.x, Z = dt.y };
        try { AIBaseTidyWatch.CarrierDown(AIAgent.Cur?.Name, dt); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: carrier down failed", e); }
        var hp = new List<string>();
        int step = math.max(1, _hist.Count / 8);
        for (int i = 0; i < _hist.Count; i += step) hp.Add($"{now - _hist[i].t:F0}s ago {_hist[i].hp}");
        string lastEnemies = _hist.Count > 0 ? _hist[_hist.Count - 1].enemies : "";
        var by = AIDownCause.By(S._hits, now);
        string near = "";
        List<string> seenNow = null;
        try
        {
            var o = AIObservation.Take(server, player, false);
            var kinds = new List<string>(); string nearText = "";
            foreach (var e in o.enemies) if (e.dist <= AIDownCause.FoeReach) { kinds.Add(e.id.ToString()); if (nearText == "") nearText = $"{e.id} {e.dist:F1}칸"; }
            near = AIDownCause.NearFoe(by, kinds);
            if (near != "") near = nearText;
            seenNow = AIDownCause.SeenNearestFirst(o.enemies.ConvertAll(e => (e.id.ToString(), e.dist)));
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: near enemy at the down failed", e); }
        ExpCond condNow = null;
        try { condNow = AIExperience.Cond(server, player); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: conditions at the down failed", e); }
        string nearKind = near == "" ? "" : near.Substring(0, near.IndexOf(' '));
        string cause = AIDownCause.Sentence(S._hits, now, lastEnemies, hunger, near, by);
        string cur = AIBody.Current != null ? $"{AIBody.Current.Name} {AIBody.Current.Key}" : "없음";
        string downGoal = AIBrain.Goal != null && AIBrain.Goal.IsReal ? (AIBrain.Goal.Text ?? "") : "";
        var built = AIDownLog.BuildDown(Downs, nowUtc, pos.x, pos.z, hunger, hp, by, nearKind, cause, lastEnemies, cur, AIBrain.Goal?.Text, _choices);
        var info = new DownInfo { Cause = built.InfoCause, By = by, TileX = dt.x, TileZ = dt.y, Near = nearKind, Goal = AIDownCause.GoalAtDown(AIBrain.Goal != null && AIBrain.Goal.IsReal, AIBrain.Goal?.Text), Skill = cur, Last = _choices.Count > 0 ? _choices[_choices.Count - 1] : "", Cond = condNow, SeenNow = seenNow };
        info.Seen.AddRange(built.Seen);
        S._lastDown = info;
        try { AIGrave.OnDown(AIDownCause.FirstName(by)); } catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: grave recovery down count failed", e); }
        S._hits.Clear();
        AIPlayerSpikeMod.Log(built.VitalsLogLine);
        try { AIBrain.CombatScriptDownOutside(by, nearKind, pos); } catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: the line of a down outside a round failed", e); }
        AIPlayerSpikeMod.Reply(built.ChatLine, ChatKind.Status);
        long downSeq = AITimelineSeq.Next();
        long downId = 0;
        try
        {
            string w = AIPlayerSpikeMod.WorldId;
            if (!string.IsNullOrEmpty(w)) DownLogFor(w)?.Add(built.Entry, built.DiskLine, AIRecords.Writer, out downId, m => AIPlayerSpikeMod.Log(m), timelineSeq: downSeq, goalText: downGoal);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("vitals: deaths.log write failed", e); }
        long eventUnix = built.Entry != null ? built.Entry.Unix : nowUnix;
        AIPlanner.AddEventRecord(EventRecord.CombatPlayerDown(built.CauseFact, unix: eventUnix, downId: downId, timelineSeq: downSeq, goalText: downGoal), force: false);
    }
}

public static class AIItems
{
    private static readonly Dictionary<long, (string text, bool overTime)> _cache = new Dictionary<long, (string, bool)>();

    // "" when the item does not heal; otherwise a short description such as "즉시 체력 +30" or "12초 동안 체력 회복 5/…".
    public static string HealInfo(World server, ObjectID id, int variation) => Heal(server, id, variation).text;

    // true when the item gives the HealOverTime condition (read with HealInfo, one cache entry)
    public static bool HealOverTime(World server, ObjectID id, int variation) => Heal(server, id, variation).overTime;

    private static (string text, bool overTime) Heal(World server, ObjectID id, int variation)
    {
        long key = ((long)id << 16) | (uint)variation;
        if (_cache.TryGetValue(key, out var c)) return c;
        string res = ""; bool overTime = false;
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                    Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
                    if (prefab != Entity.Null && em.HasBuffer<GivesConditionsWhenConsumedBuffer>(prefab))
                    {
                        var b = em.GetBuffer<GivesConditionsWhenConsumedBuffer>(prefab, true);
                        var parts = new List<string>();
                        for (int i = 0; i < b.Length; i++)
                        {
                            var cd = b[i].conditionDataContainer.conditionData;
                            if (cd.conditionID == ConditionID.HealthAddition) parts.Add($"즉시 체력 +{cd.value}");
                            else if (cd.conditionID == ConditionID.HealthAdditionPercentage) parts.Add($"즉시 체력 +{cd.value}%");
                            else if (cd.conditionID == ConditionID.HealOverTime) { parts.Add($"{cd.duration:F0}초 동안 체력 회복(값 {cd.value})"); overTime = true; }
                        }
                        res = string.Join(", ", parts);
                    }
                }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"heal info for {id} failed", e); }
        _cache[key] = (res, overTime);
        return (res, overTime);
    }

    // 사실 수정 2026-11-09: the timed conditions running on the player now (ConditionsBuffer: removeTick against the server
    // tick), and the consumed conditions of a food (GivesConditionsWhenConsumedBuffer) — together: which food's effect runs.
    public static List<(ConditionID id, int value, float left)> RunningConditions(World server, Entity player)
    {
        var res = new List<(ConditionID, int, float)>();
        try
        {
            var em = server.EntityManager;
            if (!em.HasBuffer<ConditionsBuffer>(player)) return res;
            Unity.NetCode.NetworkTick tick = Unity.NetCode.NetworkTick.Invalid;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                if (q.CalculateEntityCount() == 1) tick = q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick;
            if (!tick.IsValid) return res;
            Unity.NetCode.ClientServerTickRate rate = default;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.ClientServerTickRate>()))
            { if (q.CalculateEntityCount() == 1) rate = q.GetSingleton<Unity.NetCode.ClientServerTickRate>(); else rate.ResolveDefaults(); }
            float perSec = Math.Max(1, rate.SimulationTickRate);
            var b = em.GetBuffer<ConditionsBuffer>(player, true);
            for (int i = 0; i < b.Length; i++)
            {
                var c = b[i].condition;
                if (c.toBeRemoved || !c.removeTick.IsValid) continue;
                int left = c.removeTick.TicksSince(tick);
                if (left <= 0) continue;
                res.Add((c.conditionData.conditionID, c.conditionData.value, left / perSec));
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("food: running conditions failed", e); }
        return res;
    }
    public static List<(ConditionID id, int value, float duration)> ConsumedConditions(World server, ObjectID id, int variation)
    {
        var res = new List<(ConditionID, int, float)>();
        try
        {
            var em = server.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            {
                if (q.CalculateEntityCount() != 1) return res;
                var bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
                Entity prefab = PugDatabase.GetPrimaryPrefabEntity(id, bank, variation);
                if (prefab == Entity.Null || !em.HasBuffer<GivesConditionsWhenConsumedBuffer>(prefab)) return res;
                var b = em.GetBuffer<GivesConditionsWhenConsumedBuffer>(prefab, true);
                for (int i = 0; i < b.Length; i++) { var cd = b[i].conditionDataContainer.conditionData; if (cd.conditionID != ConditionID.None) res.Add((cd.conditionID, cd.value, cd.duration)); }
            }
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"food: consumed conditions of {id} failed", e); }
        return res;
    }
    // 사실 수정 2026-11-09: the consumed conditions of a food other than hunger and healing (those are said already), as
    // the game data has them ("" when none)
    public static string OtherEffects(World server, ObjectID id, int variation)
    {
        var parts = new List<string>();
        foreach (var cc in ConsumedConditions(server, id, variation))
        {
            if (cc.id == ConditionID.HungerAddition || cc.id == ConditionID.HealOverTime || cc.id == ConditionID.HealthAdditionPercentage || cc.id == ConditionID.HealthAddition && cc.value > 0) continue;
            parts.Add(AIFoodEffectText.Name(cc.id.ToString(), cc.value) + (cc.duration > 0f ? $" {cc.duration:F0}초" : ""));
        }
        return parts.Count == 0 ? "" : $" 다른 효과(게임 자료): {string.Join(", ", parts)}.";
    }

    // Healing items in the inventory: (id, variation, count, info), one entry per kind.
    public static List<(ObjectID id, int variation, int count, string info)> HealingInInventory(World server, Entity player)
    {
        var res = new List<(ObjectID, int, int, string)>();
        var em = server.EntityManager;
        if (!em.HasBuffer<ContainedObjectsBuffer>(player)) return res;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player, true);
        var seen = new Dictionary<long, int>();
        for (int i = 0; i < buf.Length; i++)
        {
            var id = buf[i].objectID;
            if (id == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(id, buf[i].variation);
            if (info == null || info.objectType != ObjectType.Eatable) continue;
            string h = HealInfo(server, id, buf[i].variation);
            if (string.IsNullOrEmpty(h)) continue;
            long key = ((long)id << 16) | (uint)buf[i].variation;
            int n = info.isStackable ? buf[i].amount : 1;
            if (seen.TryGetValue(key, out int idx)) { var e = res[idx]; res[idx] = (e.Item1, e.Item2, e.Item3 + n, e.Item4); }
            else { seen[key] = res.Count; res.Add((id, buf[i].variation, n, h)); }
        }
        return res;
    }

    // Puts the first slot holding this item into the hotbar (swap like a player dragging it), returns the hotbar slot.
    public static int ToHotbar(World server, Entity player, ObjectID id, int variation, out string swap)
    {
        swap = "";
        var em = server.EntityManager;
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int at = -1;
        for (int i = 0; i < buf.Length; i++) if (buf[i].objectID == id && buf[i].variation == variation && AIInventory.Can(server, player, i, SlotAct.Whole)) { at = i; break; }
        if (at < 0) return -1;
        if (at < 10) return at;
        int hot = AIHotbarPinGame.WorkSlot(server, player, buf);
        if (hot < 0 && AIHotbarPinGame.TryBorrowHotbarSlot(server, player, buf, at, -1, -1,
            AIBody.HeldHotbarSlot(em, player), true, "items-to-hotbar", out int borrowed))
        {
            swap = $"borrowed hotbar slot {borrowed} for bag slot {at}";
            return borrowed;
        }
        if (hot < 0) return -1;
        var a = buf[hot]; var b = buf[at];
        AIQuickStack.SwapSlots(em, player, buf, hot, at);
        AIMaintenance.NoteSwap(hot, a, at, b);
        swap = $"moved {id} from bag slot {at} into hotbar slot {hot}";
        return hot;
    }
}

// Eats one healing item: hold it, hold "second interact" (EatableSlot eats on secondInteractHeld). Done when the
// item count drops by one; reports the health change 1 s later. If the request is not confirmed after 3 s, release
// the input and keep watching the count so a delayed response cannot cause another eat.
public class EatSkill : AISkill
{
    private readonly ObjectID _id;
    private readonly int _variation;
    private int _slot, _countBefore, _hpBefore;
    private float _ateAt, _pressAt = -1f;
    private bool _enemyNear;   // 검수 고칠 것-2
    public bool CombatOwned; public bool FailedByCooldown { get; private set; } public bool Consumed => _ateAt > 0f;
    public EatSkill(ObjectID id, int variation) { Name = "먹기"; _id = id; _variation = variation; Key = $"eat:{id}"; }

    private static int Count(World server, Entity player, ObjectID id)
    {
        AIBody.InventoryCounts(server, player).TryGetValue(id, out int c);
        return c;
    }

    public override bool Start(World server, Entity player, float now)
    {
        FailedByCooldown = false; if (AIVitals.IsInstantHealingPotionOnCooldown(server, player, _id, _variation, out float cd)) { FailedByCooldown = true; Status = SkillStatus.Failed; Reason = $"{_id} 재사용 대기 중({cd:F1}초 남음)"; return false; }
        _slot = AIItems.ToHotbar(server, player, _id, _variation, out string swap);
        if (_slot < 0) { Status = SkillStatus.Failed; Reason = $"{_id}이(가) 가방에 없거나 손 칸에 놓을 수 없음"; return false; }
        if (!string.IsNullOrEmpty(swap)) Facts.Add(swap);
        _countBefore = Count(server, player, _id);
        var em = server.EntityManager;
        _hpBefore = em.GetComponentData<HealthCD>(player).health;
        _enemyNear = AIVitals.EnemyNearForEat(server, player);
        Facts.Add($"item={_id} slot={_slot} count={_countBefore} hp={_hpBefore}");
        return true;
    }
    // the food's own consumed effects lower health (game data)
    private static bool FoodHurts(World server, ObjectID id, int variation)
    {
        foreach (var cc in AIItems.ConsumedConditions(server, id, variation))
            if (cc.value < 0 && (cc.id == ConditionID.HealthAddition || cc.id == ConditionID.HealthAdditionPercentage || cc.id == ConditionID.HealOverTime)) return true;
        return false;
    }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        var em = server.EntityManager;
        int hp = em.GetComponentData<HealthCD>(player).health;
        if (Count(server, player, _id) < _countBefore)
        {
            _ateAt = now; bool isInstantPot = StepHealRule.IsMedicine(_id.ToString()) && !AIItems.HealOverTime(server, _id, _variation);
            AIVitals.NoteAte(_id, now, isInstantPot); AIExperience.Ate(server, player, _id, _variation);
            AIVitals.ScheduleEatHealthCheck(_id, _hpBefore, _enemyNear, FoodHurts(server, _id, _variation), now);
            return Finish(SkillStatus.Done, $"{_id} 먹음 · 체력 {_hpBefore}→{hp}");
        }
        if (now - StartTime > 3f)
        {
            ObserveOnce("eat-unconfirmed", $"3초 동안 {_id} 소비를 확인하지 못함. 먹기 입력을 놓고 실제 수량을 확인하는 중");
            return new BodyInput { slot = _slot };
        }
        // CombatOwned eats press secondary as soon as the food slot is in hand; non-combat waits 0.4 s for slot settle.
        bool hold = (CombatOwned && AIBody.HeldHotbarSlot(em, player) == _slot) || now - StartTime > 0.4f;
        if (hold && _pressAt < 0f) _pressAt = now;
        return new BodyInput { slot = _slot, secondary = hold };
    }

    // Seconds the secondary has been held with the food in hand (-1: not yet, or already eaten).
    internal float HeldFor(float now) => _ateAt > 0f || _pressAt < 0f ? -1f : now - _pressAt;
}

// Short combat move: get to at least `minDist` tiles from every enemy in view, for at most `maxSeconds`, along open
// known tiles in view (objects block). Ends: far enough from the nearest one, time up, no enemy left, or arrived.
// One option for the whole fight (key "away:near"), not one per enemy: with several enemies close, "away from A" and
// "away from B" were two options for the same move, and a different nearest enemy on the next call made a new option
// (away:66032 -> away:65863 -> away:66032 within 3 s, ai2 stab5).
public class KeepAwaySkill : AISkill
{
    public const string NearKey = "away:near";
    public const string FarKey = "away:far";   // the far keep-away (low health, no open way to the retreat point): FarDist from every enemy, FarSeconds at most
    public const float FarDist = 12f, FarSeconds = 6f;
    private readonly float _minDist, _maxSeconds;
    private AIWalkStep _walk = new AIWalkStep();
    private int2 _to;
    public int2 To => _to;   // the tile it is going to now (for "same way as the running move" in the options)
    private ObjectID _id;
    public KeepAwaySkill(float minDist, float maxSeconds) { Name = "거리 벌리기"; _minDist = minDist; _maxSeconds = maxSeconds; Key = NearKey; }

    // Nearest living enemy in view (light query: enemies only).
    public static bool Nearest(World server, Entity player, out float dist, out ObjectID id, out float3 pos)
    {
        dist = float.MaxValue; id = ObjectID.None; pos = default;
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                float d = math.distance(p.xz, me.xz);
                if (d >= dist || d > 20f || !AIVision.CanSee(me, p.xz) || !AIEnemyFilter.IsHostileEnemy(em, e, player)) continue;
                dist = d; pos = p; id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
            }
        return dist < float.MaxValue;
    }

    // The open tile within 7 steps farthest from every enemy in view (short walk preferred). gain = how much farther
    // the nearest enemy would be than it is now.
    // 전투-근접결함 F1 (2026-11-10): the pick is AIKeepAwayPick — the walk there never enters an enemy's attack zone (melee
    // live run t1695.3: at the start the AI at (-33.0,26.1) with a Caveling 1.8 tiles east picked (-26,26) on the Caveling's
    // far side and walked into it; the option had said (-34,25)). `offered`: the option's tile, kept while still valid.
    public static bool PickTile(World server, Entity player, float minDist, out int2 to, out float gain, int2? offered = null)
        => PickTile(server, player, minDist, out to, out gain, out _, offered);
    // review fix 4: ... with the zone-free BFS walk the body follows (start first)
    public static bool PickTile(World server, Entity player, float minDist, out int2 to, out float gain, out List<(int x, int y)> way, int2? offered = null)
    {
        using var section = AIFrameProf.S("keepaway.pick");   // 모드성능2 R0: the keep-away tile search (the combat option's and the skill's)
        to = default; gain = 0f; way = null;
        var tr = new AITileReader(server);
        float3 me = AIBody.Pos(server, player);
        var blocked = AIObjects.BlockedInView(server, player, out _);
        var foes = Foes(server, player);
        if (foes.Count == 0) return false;
        int2 c = AIEdge.StandTile(server, me);   // 재실측 결함 2: the spacing BFS from the stand tile
        bool ok = AIKeepAwayPick.Pick((c.x, c.y), me.x, me.z, (x, y) => { var n = new int2(x, y); return tr.Walkable(n) && !blocked.Contains(n) && AIVision.CanSee(me, n); },
            foes, minDist, out var t2, out gain, out way, offered.HasValue ? ((int, int)?)(offered.Value.x, offered.Value.y) : null);
        to = new int2(t2.x, t2.y);
        return ok;
    }

    // review fix 8: the enemies the zones are made from — the living enemies in view within 20 tiles (the set Nearest reads),
    // each zone from its kind and reach only (AIEnemyTell.ZoneRadius, cached per kind)
    private static readonly Dictionary<ObjectID, float> _zoneOfKind = new Dictionary<ObjectID, float>();
    private static List<KeepAwayFoe> Foes(World server, Entity player)
    {
        var l = new List<KeepAwayFoe>();
        var em = server.EntityManager;
        float3 me = AIBody.Pos(server, player);
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<HealthCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                if (em.GetComponentData<HealthCD>(e).health <= 0) continue;
                float3 p = em.GetComponentData<LocalTransform>(e).Position;
                if (math.distance(p.xz, me.xz) > 20f || !AIVision.CanSee(me, p.xz) || !AIEnemyFilter.IsHostileEnemy(em, e, player)) continue;
                var id = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID : ObjectID.None;
                if (!_zoneOfKind.TryGetValue(id, out float r)) { r = AIEnemyTell.ZoneRadius(em, e, id); if (id != ObjectID.None) _zoneOfKind[id] = r; }
                l.Add(new KeepAwayFoe(p.x, p.z, r));
            }
        return l;
    }

    private readonly int2? _offered;   // 전투-근접결함 F1: the tile the chosen option named
    public KeepAwaySkill(float minDist, float maxSeconds, int2 offered) : this(minDist, maxSeconds) { _offered = offered; }
    // review fix 4: the body walks the BFS way in short hops (the navigator's own plan could cut through a zone)
    private List<(int x, int y)> _way;
    public IReadOnlyList<(int x, int y)> Way => _way;   // review fix 2: the running text reads the way it walks
    public int WayIndex => _wayIdx;
    private int _wayIdx, _hop = -1;
    private float _zoneCheck;

    public override bool Start(World server, Entity player, float now)
    {
        if (!Nearest(server, player, out float d0, out _id, out float3 ep)) { Status = SkillStatus.Failed; Reason = "보이는 적이 없음"; return false; }
        if (d0 >= _minDist) { Status = SkillStatus.Failed; SetFailure(FailureReasonFact.Fixed($"가장 가까운 적과 이미 {d0:F1}칸 떨어져 있음", "가장 가까운 적과 이미 #칸 떨어져 있음")); return false; }
        if (!PickTile(server, player, _minDist, out _to, out float gain, out _way, _offered)) { Status = SkillStatus.Failed; Reason = AIKeepAwayPick.NoTileReason; return false; }
        Facts.Add($"nearest enemy={_id} at ({ep.x:F1},{ep.z:F1}) d={d0:F1} to=({_to.x},{_to.y}) gain≈{gain:F1} way {(_way?.Count ?? 0)} tiles{(_offered.HasValue ? (_offered.Value.Equals(_to) ? " (the option's tile)" : $" (the option's ({_offered.Value.x},{_offered.Value.y}) no longer valid)") : "")}");
        _wayIdx = 0; _hop = -1;
        return true;
    }

    public override string Progress(World server, Entity player)
    {
        if (!Nearest(server, player, out float d, out ObjectID id, out _)) return "보이는 적이 없어짐";
        return $"가장 가까운 적 {id}와 {d:F1}칸{(d >= _minDist ? "(벌림)" : "")}, 지금 가는 칸 ({_to.x},{_to.y}){(_repicks > 0 ? $", 적이 다가와 칸을 {_repicks}번 다시 고름" : "")}, {_maxSeconds - (Time.realtimeSinceStartup - StartTime):F1}초 남음";
    }

    // Keeps the distance for the whole duration (2026-11-04): it used to end as soon as the nearest enemy was 5 tiles
    // away (~1 s); in a chase the enemies came back at once, the next call picked an explore walk toward them and the
    // call after that keep-away again (away -> walk -> away ... 9 of 10 switches in Claude's 20.9 s fight, ai2 swarm1).
    // While the skill runs, when an enemy comes within the distance again it
    // picks a new tile; it ends at the time cap, when no enemy is within combat range, or when no tile gets farther.
    // review fix 4: also when an enemy comes onto the rest of the way (a zone over its next tiles) it picks again or ends.
    private bool _reached;
    private int _repicks;
    private float _lastPick;
    public override BodyInput Tick(World server, Entity player, float now)
    {
        if (!Nearest(server, player, out float d, out ObjectID nid, out _) || d > Math.Max(AIBrain.Settings().combatRange, _minDist))
        { if (!_reached) AIVitals.NoteAway(_id, d >= _minDist); return Finish(SkillStatus.Done, d < float.MaxValue ? $"가장 가까운 적 {nid}이(가) {d:F1}칸(싸움 거리 밖)" : "보이는 적이 없어짐"); }
        if (d >= _minDist && !_reached) { _reached = true; AIVitals.NoteAway(_id, true); }
        if (now - StartTime > _maxSeconds) { if (!_reached) AIVitals.NoteAway(_id, false); return Finish(SkillStatus.Done, $"{_maxSeconds:F0}초 끝, 가장 가까운 적 {nid}와 {d:F1}칸"); }
        float2 meXZ = AIBody.Pos(server, player).xz;
        bool inDoor = _walk.Active && _walk.InDoorStep;
        if (!inDoor)
            while (_way != null && _wayIdx < _way.Count - 1 && math.distance(meXZ, new float2(_way[_wayIdx + 1].x, _way[_wayIdx + 1].y)) < 0.6f) _wayIdx++;
        bool crossed = false;
        if (now - _zoneCheck >= 0.25f) { _zoneCheck = now; crossed = AIKeepAwayPick.PathCrossesZone(_way, _wayIdx + 1, Foes(server, player)); }
        WalkStatus st = WalkStatus.Moving; BodyInput walkIn = BodyInput.Idle;
        bool final = !inDoor && (_way == null || _wayIdx >= _way.Count - 1);
        if (!crossed && !final)
        {
            if (!inDoor)
            {
                int hop = AIKeepAwayPick.HopFor(_way.Count, _wayIdx, _hop);
                if (hop != _hop) { _hop = hop; _walk.Stop(); _walk = new AIWalkStep(); _walk.Start(server, player, new int2(_way[hop].x, _way[hop].y), hop == _way.Count - 1 ? 0.5f : 0.35f, now); }
            }
            st = _walk.Step(server, player, now, out walkIn, holdSlot: -1);
            if (st == WalkStatus.Moving && (inDoor || _walk.InDoorStep)) return walkIn;
            if (st == WalkStatus.Arrived && _way != null && _hop >= 0 && _hop < _way.Count - 1) { _wayIdx = _hop; return walkIn; }
        }
        else if (final) st = WalkStatus.Arrived;
        if (!crossed && (st == WalkStatus.Arrived || st == WalkStatus.Failed) && d >= _minDist) return BodyInput.Idle;
        if (crossed || st == WalkStatus.Arrived || st == WalkStatus.Failed || (d < _minDist - 1f && now - _lastPick >= 0.5f && math.distance(meXZ, (float2)_to) < 1.5f))
        {
            if (now - _lastPick < 0.3f) return BodyInput.Idle;
            _lastPick = now;
            if (!PickTile(server, player, _minDist, out int2 to, out _, out var way)) { if (!_reached) AIVitals.NoteAway(_id, false); return st == WalkStatus.Failed ? FinishWalkFail(_walk, "이동 실패: ") : Finish(SkillStatus.Done, $"{AIKeepAwayPick.NoTileReason}, 가장 가까운 적 {nid}와 {d:F1}칸{(crossed ? "(적이 가는 길에 들어옴)" : "")}"); }
            _repicks++;
            _walk.Stop();
            _to = to; _way = way; _wayIdx = 0; _hop = -1;
            if (crossed) AIPlayerSpikeMod.Log($"AWAY: an enemy came onto the way; new tile ({to.x},{to.y}), way {way?.Count ?? 0} tiles");
            return BodyInput.Idle;
        }
        return walkIn;
    }

    public override void Cleanup(World server) { _walk.Stop(); }
}

// Retreat toward the retreat point (AIBaseInside.RetreatPoint: inside the main base's range, else the ring off its base point) along an open known route (no digging). Ends: arrived within
// 2 tiles, or no enemy within 10 tiles in view for 2 s after moving at least 4 tiles. Reports long execution.
public class RetreatSkill : AISkill
{
    private readonly int2 _point;
    private readonly string _label;
    private AISkill _child;
    private float _clearSince = -1f;
    private readonly bool _inside;   // the point is a walkable inside tile of the base (arrived = inside too; the walk passes doors, whoever hung them)
    public int2 Point => _point;
    private (int2 from, IReadOnlyList<int2> path) _offeredRoute;
    private bool _offeredWalk;
    public RetreatSkill(int2 point, string label, bool inside = false, (int2 from, IReadOnlyList<int2> path) offeredRoute = default)
    {
        Name = "물러나기"; _point = point; _label = label; _inside = inside; _offeredRoute = offeredRoute;
        SetWorkKey($"retreat:{point.x},{point.y}", FailureWorkKeyFact.AtTile("retreat:#,#", point.x, point.y));
    }

    internal static bool NeedsKnownFirstLeg(float3 pos, int2 point) => !AIVision.CanSee(pos, point) && !AITravel.KnownWalkable(point);

    internal static bool TryKnownWaypoint(World server, AITileReader tr, float3 pos, HashSet<int2> blocked, int2 me,
        (int2 from, IReadOnlyList<int2> path) route, out int2 wp)
    {
        wp = default;
        return route.path != null && AIRetreatWaypoint.TryPick(route.from, me, pos.xz, route.path,
            t => AIHomeCost.Live(server, tr, t, pos, blocked) >= 0, AITravel.KnownWalkable, out wp);
    }

    private bool TryWalk(World server, Entity player, float now, float3 pos, int2 wp, bool segment, out AISkill failedWalk)
    {
        float tolerance = AIFarDest.SegmentTolerance(segment);
        if (math.distancesq(pos.xz, (float2)wp) <= tolerance * tolerance) tolerance = AIFarDest.OldTolerance;
        var walk = TunnelSkill.FastWalk(wp, _label, tolerance);
        walk.StartTime = now;
        walk.StartPos = pos;
        if (!walk.Start(server, player, now)) { failedWalk = walk; return false; }
        _child = walk; _offeredWalk = false; failedWalk = null;
        return true;
    }

    private bool StartWalk(World server, Entity player, float now, float3 pos, int2 wp, bool segment = false)
    { if (TryWalk(server, player, now, pos, wp, segment, out var failedWalk)) return true; Finish(SkillStatus.Failed, Carry(failedWalk, "걷기 시작 실패: ")); return false; }

    private void DropOldPlans()
    { AIBodyPlans.Cancel(_oldDig); AIBodyPlans.Cancel(_oldOpen); _oldDig = null; _oldOpen = null; _oldWaiting = false; _straightFailed = false; _straightWalk = null; _straightEnd = SkillEnd.None; _straightStop = WalkStop.None; _straightStopFacts = null; }

    // Prefer a ready home-map leg. While it is being prepared, walk to the known point or along the offered route.
    private bool _provisional; private int _homeTryFrame = -1000;
    private bool NextLeg(World server, Entity player, float now, bool exactOnly = false)
    {
        float3 pos = AIBody.Pos(server, player);
        int2 me = AIEdge.StandTile(server, pos);
        HashSet<int2> blocked;
        try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = new HashSet<int2>(); }
        int legTiles = AIRetreatWaypoint.LegTiles;
        var home = AIHomePath.Ask(server, me, _point, legTiles + 1, pos, blocked);
        _homeTryFrame = Time.frameCount;
        var offered = _offeredRoute;
        _offeredRoute = default;
        if (home.Kind == AIHomePath.Kind.Ready && (home.Reached || home.Way.Count > 0))
        {
            DropOldPlans();
            if (_child != null) { try { _child.Cleanup(server); } catch { } _child = null; }
            int2 wp = _point;
            if (!home.Reached || home.Way.Count > legTiles)
            {
                var t = home.Way[math.min(home.Way.Count, legTiles) - 1];
                wp = TunnelSkill.RangeEnd(this, $"SKILL {Name}: {Key}", server, player, new int2(t.x, t.y), blocked, out _);
            }
            bool last = home.Reached && math.all(wp == _point);
            _provisional = false;
            return StartWalk(server, player, now, pos, wp, !last);
        }
        if (exactOnly) return true;   // keep the current provisional walk while the map is repaired

        bool wait = home.Kind == AIHomePath.Kind.Wait;
        bool needsWaypoint = NeedsKnownFirstLeg(pos, _point);
        if (needsWaypoint && TryKnownWaypoint(server, new AITileReader(server), pos, blocked, me, offered, out int2 first)
            && TryWalk(server, player, now, pos, first, true, out _))
        {
            DropOldPlans();
            _provisional = wait;
            _offeredWalk = true;
            Facts.Add($"offered retreat path: walking known first leg to ({first.x},{first.y})");
            return true;
        }
        _provisional = wait && !needsWaypoint;
        if (!_provisional) return OldLeg(server, player, now);
        DropOldPlans();
        Facts.Add($"home map not ready ({home.Why}): walking straight to the point until it is");
        return StartWalk(server, player, now, pos, _point);
    }

    // 모드성능 S5 (설계 5-1): the old way's two plans (the dig plan, then walk-only when it has a wall) on the path worker's combat lane,
    // not in this frame; while they run the walk goes straight to a known point, or waits for the worker.
    private AIBodyPlans.Ticket _oldDig, _oldOpen; private bool _oldWaiting;
    // crossfill2 F1 (실기 3 P1:2416): the straight walk while the old way's plans run found no way (the point past water / unseen
    // ground): it waits for the plans (their leg is walked) instead of ending the retreat at 0.0 s
    private bool _straightFailed;
    // crossfill2 검수5 M6: that wait has a cap — a body plan waits at most 48 frames in the live runs 1~3 (PATH lines' body waitF max, 462 lines),
    // 2.4 s even at 20 fps; past StraightWaitSeconds (plans begun again and again: the table changed) the retreat ends with the facts
    internal const float StraightWaitSeconds = 3f;
    private float _straightFailedAt; private string _straightWhy = "", _straightWhyShape = ""; private WalkFailWords _straightWalk; private SkillEnd _straightEnd; private WalkStop _straightStop; private WalkStopFacts _straightStopFacts;
    private bool OldLeg(World server, Entity player, float now)
    {
        float3 opos = AIBody.Pos(server, player); int2 ome = AIEdge.StandTile(server, opos);
        if (_oldDig != null && _oldDig.Changed) _oldDig = null;
        if (_oldOpen != null && _oldOpen.Changed) _oldOpen = null;
        if (_oldDig == null) _oldDig = AIBodyPlans.Begin("retreat.old", AITunnel.BeginBodyPlan(server, player, opos, _point), ome, _point, true);
        if (_oldDig.Done && TunnelPlan.RetreatWantsWalk(_oldDig.Result) && _oldOpen == null)   // 검수 I1: a way that fills is no open way; crossfill2 검수5 I1: an open pocket's leg whose old edge leg does not walk open
            _oldOpen = AIBodyPlans.Begin("retreat.old", AITunnel.BeginBodyPlan(server, player, opos, _point, walkOnly: true), ome, _point, true);
        if (!_oldDig.Done || _oldOpen != null && !_oldOpen.Done)
        {
            _oldWaiting = true;
            if (_child != null || _straightFailed) return true;
            if (NeedsKnownFirstLeg(opos, _point))
            {
                WaitForOldLeg(now, "목표 칸을 걸을 수 있는지 아직 확인하지 못함");
                return true;
            }
            Facts.Add("the old leg's plans on the path worker: walking straight to the point until they are there");
            return StartWalk(server, player, now, opos, _point);
        }
        _oldWaiting = false; _straightFailed = false; _straightWalk = null; _straightEnd = SkillEnd.None; _straightStop = WalkStop.None; _straightStopFacts = null;
        if (_child != null) { try { _child.Cleanup(server); } catch { } _child = null; }
        // 검수 F1: walk only — the open known route, even when the dig plan would break a jar or a root object (or mine a
        // wall) as a shortcut; the dig plan is read only to say what blocks when no open route exists
        var plan = _oldDig.Result; string why = _oldDig.Reason, whyShape = _oldDig.ReasonShape;
        if (plan != null && !plan.Open && _oldOpen?.Result != null) plan = _oldOpen.Result;
        // crossfill2 검수5 I1 (HEAD 결정 2026-11-25): a pocket's leg goes back to the old edge leg, the option's rule
        // (TunnelPlan.RetreatWalk); none: the pocket's leg (no open way, below)
        var walkPlan = _oldOpen?.Result;
        plan = TunnelPlan.RetreatWalk(plan, () => walkPlan);
        int2 planFrom = walkPlan != null && (ReferenceEquals(plan, walkPlan) || ReferenceEquals(plan, walkPlan.edgeLeg)) ? _oldOpen.Start : _oldDig.Start;
        _oldDig = null; _oldOpen = null;
        // into the base past a door: the tile plan sees the closed door as blocked; the walk (AIWalkStep)
        // opens and passes doors (whoever hung them), so walk to the point directly
        bool needsWaypoint = NeedsKnownFirstLeg(opos, _point);
        if ((plan == null || !plan.Open || plan.ShutLeg) && !needsWaypoint && _inside && !AIBaseInside.InShapeNow(server, player))
        {
            Facts.Add("no open tile route (a door on the way): walking to the point through doors (whoever hung them)");
            return StartWalk(server, player, now, opos, _point);
        }
        PrepareFailure(plan == null ? (string.IsNullOrEmpty(whyShape) ? why : whyShape) : $"열린 길 없음({plan.BlockCountFillShape()})");
        if (plan == null || !plan.Open) { Finish(SkillStatus.Failed, plan == null ? why : $"열린 길 없음({plan.BlockCountFill()})"); return false; }
        PrepareFailure($"열린 길 없음(아는 땅 끝 (#,#)에서 막힘: {(string.IsNullOrEmpty(plan.frontWordsShape) ? plan.frontWords : plan.frontWordsShape)})", $"({plan.gate.x},{plan.gate.y})");
        if (plan.ShutLeg) { Finish(SkillStatus.Failed, $"열린 길 없음(아는 땅 끝 ({plan.gate.x},{plan.gate.y})에서 막힘: {plan.frontWords})"); return false; }
        PrepareFailure(null);
        if (plan.partial || needsWaypoint)
        {
            HashSet<int2> blocked;
            try { blocked = AIObjects.BlockedInView(server, player, out _); } catch { blocked = null; }
            if (!TryKnownWaypoint(server, new AITileReader(server), opos, blocked, ome, (planFrom, plan.path), out int2 leg))
            {
                Finish(SkillStatus.Failed, "걷기 시작 실패: 지금 걸음을 시작할 아는 구간 없음");
                return false;
            }
            return StartWalk(server, player, now, opos, leg, true);
        }
        bool segment = plan.path.Count > AIRetreatWaypoint.LegTiles;
        int2 wp = segment ? TunnelSkill.RangeEnd(this, $"SKILL {Name}: {Key}", server, player,
            plan.path[AIRetreatWaypoint.LegTiles - 1], null, out _) : _point;
        bool last = math.all(wp == _point);
        return StartWalk(server, player, now, opos, wp, !last && segment);
    }

    private void WaitForOldLeg(float now, string reason, AISkill ended = null)
    {
        _straightFailed = true; _straightFailedAt = now; _straightWhy = reason;
        _straightWhyShape = ended != null ? ended.ResolveFailure().Shape : reason;
        _straightWalk = ended?.Walk; _straightEnd = ended?.End ?? SkillEnd.None;
        _straightStop = ended?.Stop ?? WalkStop.None; _straightStopFacts = ended?.StopFacts;
        Facts.Add($"the straight walk cannot start or continue ({reason}): waiting for the old leg's plans");
    }

    private BodyInput FinishStraightWait()
    {
        Stop = _straightStop; StopFacts = _straightStopFacts;
        string tail = $"; 곧장 걷기가 길을 못 찾은 뒤 물러날 길 계획을 {StraightWaitSeconds:F0}초 기다렸으나 오지 않음";
        string tailShape = "; 곧장 걷기가 길을 못 찾은 뒤 물러날 길 계획을 #초 기다렸으나 오지 않음";
        if (_straightWalk != null)
        {
            string why = NoteWalk(WalkFailWords.Carry(_straightWalk, _straightWhy, "걷기 실패: ", tail, "걷기 실패: ", tailShape, null, null, _straightWhyShape));
            return Finish(SkillStatus.Failed, why, _straightEnd);
        }
        return Finish(SkillStatus.Failed, FailureReasonFact.Fixed("걷기 실패: " + _straightWhy + tail, "걷기 실패: " + (_straightWhyShape ?? _straightWhy) + tailShape), _straightEnd);
    }

    public override bool Start(World server, Entity player, float now) { Facts.Add($"to {_label} ({_point.x},{_point.y})"); return NextLeg(server, player, now); }

    public override BodyInput Tick(World server, Entity player, float now)
    {
        float3 me = AIBody.Pos(server, player);
        if (math.distance(me.xz, (float2)_point) <= 2f && (!_inside || AIBaseInside.InShape(AIEdge.StandTile(server, me)))) return Finish(SkillStatus.Done, $"{_label} 도착");
        if (now - StartTime > 60f) ObserveOnce("retreat-duration", "물러나기 60초 경과");
        var o = AIObservation.Take(server, player, false);
        bool clear = !o.enemies.Exists(e => e.dist <= 10f);
        if (clear && (!_inside || AIBaseInside.InShape(AIEdge.StandTile(server, me))) && math.distance(me.xz, StartPos.xz) >= 4f) { if (_clearSince < 0f) _clearSince = now; if (now - _clearSince >= 2f) return Finish(SkillStatus.Done, "10칸 안에 보이는 적이 없어 멈춤"); }
        else _clearSince = -1f;
        // Replace a provisional walk with the home-map leg once it answers for my tile (checked every 6 frames).
        if (_provisional && _child != null && Time.frameCount - _homeTryFrame >= 6 && AIHomePath.ReadyFor(AIEdge.StandTile(server, me), _point) && !NextLeg(server, player, now, true)) return BodyInput.Idle;
        if (_oldWaiting && (_child != null || _straightFailed) && (_oldDig == null || _oldDig.Done) && (_oldOpen == null || _oldOpen.Done) && !OldLeg(server, player, now)) return BodyInput.Idle;   // 모드성능 S5
        if (_child == null && _straightFailed)   // crossfill2 F1: standing while the old way's plans run (검수5 M6: at most StraightWaitSeconds)
            return now - _straightFailedAt <= StraightWaitSeconds ? BodyInput.Idle : FinishStraightWait();
        if (_child == null && (!NextLeg(server, player, now) || _child == null)) return BodyInput.Idle;
        var bi = _child.Tick(server, player, now);
        if (_child.Status != SkillStatus.Running)
        {
            bool done = _child.Status == SkillStatus.Done;
            string r = _child.Reason; var ended = _child;
            try { _child.Cleanup(server); } catch { }
            _child = null;
            if (!done && _offeredWalk)
            {
                _offeredWalk = false;
                Facts.Add($"offered retreat leg closed during the walk ({r}): finding a new leg");
                return BodyInput.Idle;
            }
            if (!done && _oldWaiting)   // crossfill2 F1: the plans' leg decides
            {
                WaitForOldLeg(now, r, ended);
                return BodyInput.Idle;
            }
            if (!done) return Finish(SkillStatus.Failed, Carry(ended, "걷기 실패: "));
        }
        return bi;
    }

    public override void Cleanup(World server) { if (_child != null) { try { _child.Cleanup(server); } catch { } _child = null; } AIBodyPlans.Cancel(_oldDig); AIBodyPlans.Cancel(_oldOpen); _oldDig = _oldOpen = null; }
}

// Except in emergencies the script changes skills at a motion boundary.
// The swing timing is the game's own effective value for this player right now, read every frame:
// - EquipmentSlot.AttackWithItem (Pug.Other/EquipmentSlot.cs:248-253): cooldownTime = 0.4 s / max(1 + stat[40]/1000 +
//   stat[65]/1000, 0.1) (SummarizedConditionEffectsBuffer: melee attack speed from gear, buffs, food, set bonuses), then
//   StartCooldownForItem(..., isRegularHit: true) (EquipmentSlot.cs:296-297) starts
//   SyncedPlayerSharedCooldownTimersCD[MeleeWeaponSlot] with that time and PlayerAttackCooldownCD with min(time, 0.5 s).
// - So the remaining ticks of those two TickTimers (targetTicks - GetElapsedTicks) say how much of the current swing is
//   left; a swing is "in progress" while more than one server tick remains. Weapons, gear, buffs and food are covered
//   because the game already applied them to the timer.
// - Fallback / check: the observed interval between this character's own swing starts (startTick changes), recent
//   median per held item, logged as "MOTION swing ..." next to the game's timer length.
// Walking: one tile step is the motion unit (a boundary whenever the AI enters a new tile, ~0.18 s at 5.7 tiles/s);
// eating is one motion until the item is eaten (EatSkill ends). Standing / waiting is always a boundary.
public static class AIMotion
{
    private sealed class State
    {
        public int2 lastTile; public bool hasTile; public float3 lastPos; public float lastT = -1f;
        public readonly List<(float t, float3 p)> trail = new List<(float, float3)>();   // positions of the last 0.3 s (the server moves the player 20 times a second, not every frame)
        public uint lastStart; public bool hadStart; public float lastSwingAt = -1f;
        public readonly Dictionary<ObjectID, List<float>> intervals = new Dictionary<ObjectID, List<float>>();
        public readonly Dictionary<ObjectID, int> swings = new Dictionary<ObjectID, int>();
        public readonly Dictionary<ObjectID, float> cooldown = new Dictionary<ObjectID, float>();
        public bool boundary = true; public string mid = ""; public float swingLeft, swingLen;
        public int swingSeq;   // swing starts seen so far
        public int frame = -1;
    }
    private static State StateOf(AIAgent a) => a.Get<State>(AISlot.Motion);
    private static State S => StateOf(AIAgent.Cur);

    public static bool AtBoundary => S.boundary;
    public static string Mid => S.mid;            // what is in progress when not at a boundary ("" at a boundary)
    public static float SwingLeft => S.swingLeft; // seconds left of the current swing (0 = none)
    public static int SwingSeq => S.swingSeq;     // number of swing starts seen (a new swing increments it)

    private static uint _tickRate;
    private static int _tickFrame = -1; private static bool _tickOk; private static Unity.NetCode.NetworkTick _tick;

    public static uint TickRate(World server)
    {
        if (_tickRate != 0) return _tickRate;
        try
        {
            using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.ClientServerTickRate>()))
                if (q.CalculateEntityCount() == 1) { int r = q.GetSingleton<Unity.NetCode.ClientServerTickRate>().SimulationTickRate; if (r > 0) _tickRate = (uint)r; }
        }
        catch { }
        if (_tickRate == 0) _tickRate = 60;   // Netcode default when the singleton is not there
        AIPlayerSpikeMod.Log($"MOTION: server simulation tick rate {_tickRate}/s");
        return _tickRate;
    }

    internal static bool TryServerTick(World server, out Unity.NetCode.NetworkTick tick)
    {
        if (_tickFrame != Time.frameCount)
        {
            _tickFrame = Time.frameCount; _tickOk = false;
            try
            {
                using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<Unity.NetCode.NetworkTime>()))
                    if (q.CalculateEntityCount() == 1) { _tick = q.GetSingleton<Unity.NetCode.NetworkTime>().ServerTick; _tickOk = _tick.IsValid; }
            }
            catch { }
        }
        tick = _tick;
        return _tickOk;
    }

    // Remaining seconds of the player's current swing (max of the two game timers), its full length, and the start tick
    // of the melee shared timer (a new swing starts it again).
    public static bool Swing(World server, Entity player, out float left, out float length, out uint startTick)
    {
        left = 0f; length = 0f; startTick = 0;
        if (!TryServerTick(server, out var tick)) return false;
        uint rate = TickRate(server);
        var em = server.EntityManager;
        bool any = false;
        if (em.HasBuffer<SyncedPlayerSharedCooldownTimersCD>(player))
        {
            var b = em.GetBuffer<SyncedPlayerSharedCooldownTimersCD>(player, true);
            int idx = (int)SyncedSharedCooldownType.MeleeWeaponSlot;
            if (idx >= 0 && idx < b.Length)
            {
                var t = b[idx].cooldown;
                if (t.isRunning)
                {
                    int rem = (int)t.targetTicks - t.GetElapsedTicks(tick);
                    if (rem > 0) { left = math.max(left, rem / (float)rate); any = true; }
                    length = math.max(length, t.targetTicks / (float)rate);
                    startTick = t.startTick.SerializedData;
                }
            }
        }
        if (em.HasComponent<PlayerAttackCooldownCD>(player))
        {
            var t = em.GetComponentData<PlayerAttackCooldownCD>(player).cooldown;
            if (t.isRunning)
            {
                int rem = (int)t.targetTicks - t.GetElapsedTicks(tick);
                if (rem > 0) { left = math.max(left, rem / (float)rate); any = true; }
                length = math.max(length, t.targetTicks / (float)rate);
            }
        }
        return any;
    }

    // Called once per frame per character (AIBrain.Tick) with the running skill.
    public static void Frame(World server, Entity player, AISkill cur, float now)
    {
        var s = S;
        if (s.frame == Time.frameCount) return;
        s.frame = Time.frameCount;
        var em = server.EntityManager;
        if (!em.Exists(player)) return;
        float3 pos = em.GetComponentData<LocalTransform>(player).Position;
        int2 tile = AIBody.TileOf(pos);
        s.trail.Add((now, pos));
        while (s.trail.Count > 1 && now - s.trail[0].t > 0.3f) s.trail.RemoveAt(0);
        float dt = now - s.trail[0].t;
        float speed = dt >= 0.1f ? math.distance(pos.xz, s.trail[0].p.xz) / dt : 0f;
        bool newTile = s.hasTile && !math.all(tile == s.lastTile);
        s.lastTile = tile; s.hasTile = true; s.lastPos = pos; s.lastT = now;

        bool swinging = false;
        float left = 0f, len = 0f; uint start = 0;
        try { swinging = Swing(server, player, out left, out len, out start); } catch (Exception e) { AIPlayerSpikeMod.LogError("motion: swing timer read failed", e); }
        s.swingLeft = swinging ? left : 0f; s.swingLen = len;
        if (start != 0 && (!s.hadStart || start != s.lastStart))
        {
            // a new swing started: observed interval since the previous one (per held item)
            ObjectID item = em.HasComponent<EquippedObjectCD>(player) ? em.GetComponentData<EquippedObjectCD>(player).containedObject.objectID : ObjectID.None;
            if (s.hadStart && s.lastSwingAt > 0f && now - s.lastSwingAt < 2f)
            {
                if (!s.intervals.TryGetValue(item, out var l)) s.intervals[item] = l = new List<float>();
                l.Add(now - s.lastSwingAt); while (l.Count > 15) l.RemoveAt(0);
            }
            s.swings.TryGetValue(item, out int n); s.swings[item] = ++n;
            bool changed = !s.cooldown.TryGetValue(item, out float oldLen) || math.abs(oldLen - len) > 0.001f;
            s.cooldown[item] = len;
            if (changed || n % 20 == 0) AIPlayerSpikeMod.Log($"MOTION swing #{n} item={item}: game cooldown timer {len:F3}s ({len * TickRate(server):F0} ticks){(changed ? " (new value)" : "")}; observed interval {IntervalNote(item)}; attack-speed stats {SpeedStats(server, player)}");
            s.lastStart = start; s.hadStart = true; s.lastSwingAt = now; s.swingSeq++;
        }

        string mid = "";
        if (cur != null && cur.Status == SkillStatus.Running)
        {
            if (cur is EatSkill) mid = "먹는 중(먹을 때까지 한 동작)";
            else if (swinging && left > 1f / TickRate(server) + 1e-4f) mid = $"휘두르는 중(게임 쿨다운 {len:F2}초 중 {left:F2}초 남음)";
            else if (!newTile && speed > 1f) mid = "한 칸 걷는 중";
        }
        s.mid = mid;
        s.boundary = mid == "";
    }

    // "median 0.40 s (n 12)" of the observed swing intervals with this item, or "none yet".
    public static string IntervalNote(ObjectID item)
    {
        if (!S.intervals.TryGetValue(item, out var l) || l.Count == 0) return "none yet";
        var c = new List<float>(l); c.Sort();
        return $"median {c[c.Count / 2]:F3}s (n {c.Count}, min {c[0]:F3}, max {c[c.Count - 1]:F3})";
    }

    // Game cooldown length last seen for this item (0 = not seen).
    public static float CooldownOf(ObjectID item) => S.cooldown.TryGetValue(item, out float v) ? v : 0f;

    // The two attack-speed condition sums AttackWithItem divides by (EquipmentSlot.cs:247-252), for the log.
    public static string SpeedStats(World server, Entity player)
    {
        var em = server.EntityManager;
        if (!em.HasBuffer<SummarizedConditionEffectsBuffer>(player)) return "?";
        var b = em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true);
        if (b.Length <= 65) return "?";
        return $"[40]={b[40].value} [65]={b[65].value} -> 0.4/{math.max(1f + b[40].value / 1000f + b[65].value / 1000f, 0.1f):F3}";
    }
}

// TEST ONLY (behind AIPlayers/testcmds.on): a repeatable fight for comparing builds (2026-11-04, combat polish).
//   /ai <member> arena go [x z] [keep] - keep = the weapons are left as they are (치트모드-전투보완 5). Teleport the AI to the arena spot (the game's own teleport state, as the map waypoint
//                                  teleport does: TriggerUIActionsSystem UIInputAction.Teleport), full health, and a fresh
//                                  WoodSword in the bag (slot 10+) after every melee weapon is removed, so each round starts
//                                  the same and the attack skill takes the working weapon out of the bag.
//   /ai arena spawn [n] [ObjectID] [radius] - remove the live enemies within 25 tiles of the spot, then spawn n enemies
//                                  (default 4 MushroomEnemy) on a ring around the spot (nearest walkable tile).
//                                  End word "add" (치트모드-전투보완 3): nothing is removed first.
//   /ai arena keep on [radius] | off - while on, every enemy within the radius (default 25) of the spot that the test did
//                                  not make (spawn, arena spawn) is removed every 0.75 s; bosses (BossCD) are left.
//                                  Off by itself when testcmds.on is gone or the world is left.
//   /ai arena clear [radius]     - remove every enemy within the radius once (the test-made ones too).
//   /ai arena drop               - remove the LAST living enemy the test made (전투 스크립트 2c-p cs-retake: the extra enemy
//                                  of a 1:1 goes, the first one stays).
//   /ai <member> arena return on|off - after a down the member comes back to the spot (AITestControl.ReturnCommand).
public static class AIArena
{
    public static int2 Spot = new int2(-32, 32);   // ai2: open mushroom cave where swarm fights happened (host stood there)

    // 치트모드-전투보완 3: the enemies the test made (spawn, arena spawn) — arena keep leaves them
    private static readonly HashSet<Entity> _made = new HashSet<Entity>();
    public static bool Keep { get; private set; }
    public static float KeepRadius { get; private set; } = AITestRules.KeepDefaultRadius;
    private static float _keepAt = -10f;

    public static void Command(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 3 ? parts[2] : "";
        // 폭발 벽 F3: no teleport while the detonation lock holds (the game moves the body ~6 s later; it would stay in the reach)
        if ((sub == "go" || sub == "return") && AIDetonate.Locked) { AIPlayerSpikeMod.Log($"DETONATE refused arena {sub} (lock)"); AIPlayerSpikeMod.Reply("[시험용] 시한 잠금 중(폭발 벽에서 물러나는 중) — 물러난 뒤 다시"); return; }
        if (sub == "go") Go(server, player, parts);
        else if (sub == "spawn") Spawn(server, player, parts);
        else if (sub == "keep") KeepCommand(server, parts);
        else if (sub == "return") AITestControl.ReturnCommand(server, player, parts);
        else if (sub == "clear") ClearCommand(server, parts);
        else if (sub == "drop") DropCommand(server);
        else if (sub == "foehp") FoeHpCommand(server, parts);
        else AIPlayerSpikeMod.Reply("사용법: /ai <멤버> arena go [x z] [keep] · /ai arena spawn [수] [ObjectID] [반지름] [explore|kill] [add] · /ai arena keep on [반경]|off · /ai arena clear [반경] · /ai arena drop · /ai arena foehp <체력> · /ai <멤버> arena return on|off");
    }

    // 2d-1a 재실기 3 (cs-brute-narrow, live-2d1a-3: the brute died on the wood sword's second window, before the corridor's
    // second forced step could lead to the relocation): every living enemy the test made gets this health, its max raised to
    // it when lower. Only the test's own enemies (spawn, arena spawn) — never one of the world's.
    private static void FoeHpCommand(World server, string[] parts)
    {
        if (parts.Length < 4 || !AITestRules.FoeHp(parts[3], out int hp)) { AIPlayerSpikeMod.Reply($"[시험용] 사용법: /ai arena foehp <체력 1~{AITestRules.FoeHpMax}>"); return; }
        var em = server.EntityManager; var said = new List<string>();
        _made.RemoveWhere(e => !em.Exists(e));
        foreach (var e in _made)
        {
            if (!em.HasComponent<EnemyCD>(e) || !em.HasComponent<HealthCD>(e)) continue;
            var h = em.GetComponentData<HealthCD>(e);
            if (h.health <= 0) continue;
            int before = h.health, maxBefore = h.maxHealth;
            h.maxHealth = Math.Max(h.maxHealth, hp); h.health = hp;
            em.SetComponentData(e, h);
            string kind = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : "?";
            said.Add($"{kind} e={e.Index} {before}/{maxBefore}->{h.health}/{h.maxHealth}");
        }
        AIPlayerSpikeMod.Log($"TEST-ONLY arena foehp {hp}: set={said.Count} [{string.Join(", ", said)}]");
        AIPlayerSpikeMod.Reply(said.Count > 0 ? $"[시험용] 시험 적 {said.Count}마리 체력 {hp}" : "[시험용] 체력을 바꿀 살아 있는 시험 적이 없음");
    }

    // An entity a test command created (AITestWorldEdit.Spawn, Spawn below): arena keep does not remove it. The ones
    // gone since are dropped at each new one (검수 반영 11: with keep off nothing else pruned the list).
    public static void Register(EntityManager em, Entity e)
    {
        if (e == Entity.Null) return;
        _made.RemoveWhere(x => !em.Exists(x));
        _made.Add(e);
        _madeOrder.RemoveAll(x => !em.Exists(x)); _madeOrder.Add(e);   // 2c-p: arena drop takes the last one
    }
    private static readonly List<Entity> _madeOrder = new List<Entity>();

    // 2c-p (cs-retake): the last living enemy the test made goes (the one that joined a 1:1)
    private static void DropCommand(World server)
    {
        var em = server.EntityManager;
        _madeOrder.RemoveAll(x => !em.Exists(x));
        for (int k = _madeOrder.Count - 1; k >= 0; k--)
        {
            var e = _madeOrder[k];
            if (!em.HasComponent<EnemyCD>(e) || em.HasComponent<HealthCD>(e) && em.GetComponentData<HealthCD>(e).health <= 0) continue;
            string kind = em.HasComponent<ObjectDataCD>(e) ? em.GetComponentData<ObjectDataCD>(e).objectID.ToString() : "?";
            em.DestroyEntity(e); _madeOrder.RemoveAt(k); _made.Remove(e);
            AIPlayerSpikeMod.Log($"TEST-ONLY arena drop removed=1 kind={kind} e={e.Index} left={LiveMade(server)}");
            AIPlayerSpikeMod.Reply($"[시험용] 경기장: 시험이 마지막에 만든 {kind} 하나를 치움");
            return;
        }
        AIPlayerSpikeMod.Log("TEST-ONLY arena drop removed=0 (no living enemy made by the test)");
        AIPlayerSpikeMod.Reply("[시험용] 경기장: 치울 시험 적이 없음");
    }

    // The test-made enemies still alive (the command script's "wait enemies>=N").
    public static int LiveMade(World server)
    {
        var em = server.EntityManager; int n = 0;
        _made.RemoveWhere(e => !em.Exists(e));
        foreach (var e in _made) if (em.HasComponent<EnemyCD>(e) && (!em.HasComponent<HealthCD>(e) || em.GetComponentData<HealthCD>(e).health > 0)) n++;
        return n;
    }

    private static void KeepCommand(World server, string[] parts)
    {
        var w = new List<string>(); for (int i = 3; i < parts.Length; i++) w.Add(parts[i]);
        if (!AITestRules.ParseKeep(w, out bool on, out float radius)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai arena keep on [반경 1~200, 기본 25] · /ai arena keep off"); return; }
        if (!on) { KeepOff("/ai arena keep off"); AIPlayerSpikeMod.Reply("[시험용] 시험장 유지 끔"); return; }
        Keep = true; KeepRadius = radius; _keepAt = -10f;
        AIPlayerSpikeMod.Log($"TEST-ONLY arena keep state=on spot=({Spot.x},{Spot.y}) radius={radius:F1} made={LiveMade(server)}");
        AIPlayerSpikeMod.Reply($"[시험용] 시험장 유지 켬: 기준점 ({Spot.x},{Spot.y}) 반경 {radius:F0}칸 안에서 시험이 만든 적 외에는 계속 지움(보스 제외). 끄기: /ai arena keep off");
    }

    // Also called when testcmds.on is gone or the world is left (AITestControl).
    public static void KeepOff(string why, bool worldGone = false)
    {
        if (worldGone) { _made.Clear(); _madeOrder.Clear(); }
        if (!Keep) return;
        Keep = false;
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY arena keep state=off why='{why}'");
    }

    // Once per mod frame (AITestControl.Frame): every 0.75 s remove the strangers inside the radius.
    public static void KeepTick(World server, float now)
    {
        if (!Keep || now - _keepAt < AITestRules.KeepInterval) return;
        _keepAt = now;
        var em = server.EntityManager;
        _made.RemoveWhere(e => !em.Exists(e));
        int removed = 0, bosses = 0; var kinds = new List<string>();
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
            {
                // 검수 반영 4: removing one enemy can take others of the same array with it (linked entities)
                if (!em.Exists(e)) continue;
                float d = math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, (float2)Spot);
                bool boss = em.HasComponent<BossCD>(e);
                if (boss && d <= KeepRadius && !_made.Contains(e)) bosses++;
                if (!AITestRules.KeepRemoves(_made.Contains(e), boss, d, KeepRadius)) continue;
                if (kinds.Count < 6 && em.HasComponent<ObjectDataCD>(e)) kinds.Add(em.GetComponentData<ObjectDataCD>(e).objectID.ToString());
                em.DestroyEntity(e); removed++;
            }
        if (removed > 0) using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY arena keep removed={removed} radius={KeepRadius:F1} bosses_left={bosses} kinds=[{string.Join(",", kinds)}]");
    }

    private static void ClearCommand(World server, string[] parts)
    {
        if (parts.Length > 4 || !AITestRules.Radius(parts.Length == 4 ? parts[3] : null, out float radius)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai arena clear [반경 1~200, 기본 25]"); return; }
        int cleared = Clear(server.EntityManager, radius);
        AIPlayerSpikeMod.Log($"TEST-ONLY arena clear removed={cleared} spot=({Spot.x},{Spot.y}) radius={radius:F1}");
        AIPlayerSpikeMod.Reply($"[시험용] 경기장 ({Spot.x},{Spot.y}) 반경 {radius:F0}칸: 적 {cleared} 치움(시험이 만든 적 포함)");
    }

    private static void Go(World server, Entity player, string[] parts)
    {
        var em = server.EntityManager;
        // 치트모드-전투보완 5: the end word "keep" leaves the weapons alone (the scene brings its own gear)
        bool keep = parts.Length >= 4 && parts[parts.Length - 1].Equals("keep", StringComparison.OrdinalIgnoreCase);
        if (parts.Length >= 5 && int.TryParse(parts[3], out int x) && int.TryParse(parts[4], out int z)) Spot = new int2(x, z);
        var tr = new AITileReader(server);
        int2 to = Nearest(tr, Spot, 3);
        int cleared = Clear(em);   // the AI arrives in an empty arena; "spawn" then sets the fight
        // teleport the way the game does it for a player (state machine moves the ghost and plays the effect, ~6 s)
        if (em.HasComponent<PlayerState.PlayerStateCD>(player) && em.HasComponent<PlayerState.TeleportingStateCD>(player))
        {
            var ps = em.GetComponentData<PlayerState.PlayerStateCD>(player);
            ps.SetNextState(PlayerState.PlayerStateEnum.Teleporting, true);
            em.SetComponentData(player, ps);
            var ts = em.GetComponentData<PlayerState.TeleportingStateCD>(player);
            ts.targetPosition = new Vector3(to.x, 0f, to.y);
            em.SetComponentData(player, ts);
            AITestControl.NoteTeleport(to);   // 치트모드-전투보완 6: the script's "wait tp <member>" reads the target
        }
        var h = em.GetComponentData<HealthCD>(player);
        // 합치기 전 수정 6: full = the max with conditions (the well-fed bonus); h.maxHealth set 105 -> 100 and read as a hit (t=461.2)
        h.health = em.HasBuffer<SummarizedConditionEffectsBuffer>(player) ? h.GetMaxHealthWithConditions(em.GetBuffer<SummarizedConditionEffectsBuffer>(player, true)) : h.maxHealth;
        em.SetComponentData(player, h);
        if (keep)
        {
            AIPlayerSpikeMod.Log($"TEST-ONLY arena go: cleared {cleared} enemies; teleport to ({to.x},{to.y}) (spot {Spot.x},{Spot.y}); health {h.health}; weapons kept (keep)");
            AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 경기장 ({to.x},{to.y})로 순간이동, 체력 가득, 무기 그대로(keep)");
            return;
        }
        // weapon: remove every melee weapon, then one fresh WoodSword into the first empty bag slot (10+)
        var buf = em.GetBuffer<ContainedObjectsBuffer>(player);
        int removed = 0, put = -1;
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i].objectID == ObjectID.None) continue;
            ObjectInfo info = PugDatabase.GetObjectInfo(buf[i].objectID, buf[i].variation);
            if (info == null || info.objectType != ObjectType.MeleeWeapon) continue;
            var s = buf[i]; s.objectData = new ObjectDataCD(); s.auxDataIndex = 0; buf[i] = s; removed++;
        }
        ObjectInfo wi = PugDatabase.GetObjectInfo(ObjectID.WoodSword);
        for (int pass = 0; pass < 2 && put < 0; pass++)
            for (int i = pass == 0 ? 10 : 0; i < buf.Length && put < 0; i++)
                if (buf[i].objectID == ObjectID.None) { var s = buf[i]; s.objectData = new ObjectDataCD { objectID = ObjectID.WoodSword, amount = wi != null ? wi.initialAmount : 1 }; s.auxDataIndex = 0; buf[i] = s; put = i; }
        AIPlayerSpikeMod.Log($"TEST-ONLY arena go: cleared {cleared} enemies; teleport to ({to.x},{to.y}) (spot {Spot.x},{Spot.y}); health {h.health}; removed {removed} melee weapon(s), fresh WoodSword (durability {(wi != null ? wi.initialAmount : 1)}) into slot {put}");
        AIPlayerSpikeMod.Reply($"[시험용] {AIAgent.Cur.Name} 경기장 ({to.x},{to.y})로 순간이동, 체력 가득, 새 WoodSword {put}번 칸");
    }

    private static void Spawn(World server, Entity player, string[] parts)
    {
        var em = server.EntityManager;
        // 치트모드-전투보완 3: the end word "add" spawns without removing first (a second kind into the same scene)
        bool add = parts.Length >= 4 && parts[parts.Length - 1].Equals("add", StringComparison.OrdinalIgnoreCase);
        if (add) { var p2 = new string[parts.Length - 1]; Array.Copy(parts, p2, p2.Length); parts = p2; }
        int n = parts.Length >= 4 && int.TryParse(parts[3], out int nn) ? nn : 4;
        ObjectID kind = parts.Length >= 5 && Enum.TryParse(parts[4], out ObjectID k) ? k : ObjectID.MushroomEnemy;
        float r = parts.Length >= 6 && float.TryParse(parts[5], out float rr) ? rr : 5f;
        // Apply the explore goal in the same frame as the test spawn.
        if (parts.Length >= 7 && (parts[6] == "explore" || parts[6] == "탐험")) AIBrain.SetGoal(server, player, GoalKind.Explore, ObjectID.None, "", 0, "host");
        int cleared = add ? 0 : Clear(em);
        BlobAssetReference<PugDatabase.PugDatabaseBank> bank;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<PugDatabase.DatabaseBankCD>()))
            bank = q.GetSingleton<PugDatabase.DatabaseBankCD>().databaseBankBlob;
        var tr = new AITileReader(server);
        var at = new List<string>();
        for (int i = 0; i < n; i++)
        {
            float a = 2f * math.PI * i / n;
            int2 t = Nearest(tr, Spot + new int2((int)math.round(r * math.cos(a)), (int)math.round(r * math.sin(a))), 2);
            var e = EntityUtility.CreateEntity(server, new Vector3(t.x, 0f, t.y), kind, 1, bank);
            if (e != Entity.Null) { at.Add($"({t.x},{t.y})"); Register(em, e); }
        }
        if (add)
        {
            AIPlayerSpikeMod.Log($"TEST-ONLY arena spawn: add (nothing cleared) at ({Spot.x},{Spot.y}); spawned {at.Count} {kind} at {string.Join(" ", at)}");
            AIPlayerSpikeMod.Reply($"[시험용] 경기장: 지우지 않고 {kind} {at.Count}마리 더함");
            return;
        }
        AIPlayerSpikeMod.Log($"TEST-ONLY arena spawn: cleared {cleared} enemies within 25 tiles of ({Spot.x},{Spot.y}); spawned {at.Count} {kind} at {string.Join(" ", at)}");
        AIPlayerSpikeMod.Reply($"[시험용] 경기장: 적 {cleared} 치움, {kind} {at.Count}마리");
    }

    private static int Clear(EntityManager em, float radius = 25f)
    {
        int cleared = 0;
        using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<EnemyCD>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
            foreach (var e in ents)
                if (em.Exists(e) && math.distance(em.GetComponentData<LocalTransform>(e).Position.xz, (float2)Spot) <= radius) { em.DestroyEntity(e); cleared++; }   // Exists: 검수 반영 4
        return cleared;
    }

    private static int2 Nearest(AITileReader tr, int2 p, int rad)
    {
        for (int d = 0; d <= rad; d++)
            for (int dx = -d; dx <= d; dx++)
                for (int dz = -d; dz <= d; dz++)
                    if (math.max(math.abs(dx), math.abs(dz)) == d && tr.Walkable(p + new int2(dx, dz))) return p + new int2(dx, dz);
        return p;
    }
}
