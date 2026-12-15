// 전투 모드 (전투-선택지정비, user decisions 2026-11-09; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-09-전투선택지정비/agreement.md). Unity-free (Tools/core-tests CombatModeTests).
//  - Entry: the existing combat entry rule (AIBaseGuard.IsCombatThreat through AIEdge.ObserveThreat), no escape condition.
//  - End: no combat threat and no hit for QuietSeconds (3 s), with or without a goal (the self-defence episode's rule,
//    AIBaseGuard.DefenceStep, now for every combat).
using System;
using System.Collections.Generic;

public enum CombatModeEvent { None, Entered, Running, Exited, ExitedAllKilled }

public static class AICombatMode
{
    public const float QuietSeconds = 3f;

    // The mode's state step: the self-defence episode rule (threat or hit starts / keeps it; QuietSeconds without both ends).
    public static CombatModeEvent Step(ref bool on, ref float lastThreat, bool threat, bool hurt, float now, float quiet = QuietSeconds)
    {
        var ev = AIBaseGuard.DefenceStep(ref on, ref lastThreat, threat, hurt, now, quiet);
        switch (ev)
        {
            case AIBaseGuard.DefenceEvent.Started: return CombatModeEvent.Entered;
            case AIBaseGuard.DefenceEvent.Ended: return CombatModeEvent.Exited;
            case AIBaseGuard.DefenceEvent.Running: return CombatModeEvent.Running;
            default: return CombatModeEvent.None;
        }
    }

    // agreement 4 (user decision 2026-11-09 "위협이 확실하게 사라졌다면 3초대기가 필요없지 않나?" → "그렇게 해"): when every enemy
    // that was a combat threat in this mode is seen dead (game state: AITargetEnd.How == Killed — not a vanish out of view),
    // no other threat is there and no hit, the mode ends at once (ExitedAllKilled). Moving off, out of view, losing interest
    // or going behind a wall keep the 3 s rule.
    // 검수 고칠 것 3 (agreement 1): only the entry rule (IsCombatThreat — it already counts "hurt and this enemy could be the
    // one hitting") enters the mode; a hit with no such enemy (poison, fire, an explosion, an enemy behind a wall) does not.
    // A hit keeps a mode that is on ("맞지 않음 3초").
    public static CombatModeEvent Step(ref bool on, ref float lastThreat, bool threat, bool hurt, float now, bool foesAllKilled, float quiet = QuietSeconds)
    {
        if (!on && !threat) return CombatModeEvent.None;
        if (on && !threat && !hurt && foesAllKilled) { on = false; return CombatModeEvent.ExitedAllKilled; }
        return Step(ref on, ref lastThreat, threat, hurt, now, quiet);
    }
    // every foe of the mode (the enemies that were combat threats in it) seen killed; none recorded: not "all killed"
    public static bool AllKilled(int foes, int killed) => foes > 0 && killed >= foes;
    // the threat words now (N11, AIEdge.ThreatWhyNow — the mode's entry words, the mode line of the decision input): the readings of the
    // last `within` seconds whose enemy is still one to name (live: not dead or gone since, not a 'cannot come' one), nearest-in-time
    // first, at most three; "" when none
    public static string ThreatWords(IEnumerable<(string why, float at, bool live)> readings, float now, float within)
    {
        var l = new List<(string why, float at)>();
        if (readings != null) foreach (var r in readings) if (r.live && now - r.at <= within) l.Add((r.why, r.at));
        l.Sort((a, b) => b.at.CompareTo(a.at));
        if (l.Count > 3) l.RemoveRange(3, l.Count - 3);
        return string.Join("; ", l.ConvertAll(x => x.why));
    }

    // 결함 4 (2026-11-16, work/2026-11/2026-11-16-base14g-전투결함조사.md): the mode ends only when a reading of it runs
    // (Step inside AIBrain.Tick). While the brain tick does not run — /ai hold, a /ai tp on its way, an arena return
    // (AITestControl.BlocksBrain), the detonation lock (AIDetonate.Locked), down — nobody reads the 3 s quiet, so the fight
    // stayed open and the next enemy after the block inherited it (its number, and the combat script's 'not taken' of the
    // first enemy: CombatScriptState.Released is per fight). At the first frame the brain runs again the fight that is on
    // closes when the last threat or hit the mode saw is QuietSeconds or more ago — the quiet the block hid; a shorter block
    // (a dodge lock of a second) keeps it, as the unblocked rule would. A threat after that opens a new fight (a new number,
    // classified again).
    public static bool CloseAfterBlock(bool on, float lastThreat, float now, float quiet = QuietSeconds) => on && now - lastThreat >= quiet;

    // 검수 중-A (2026-11-16, work/2026-11/2026-11-16-전투2bfix-검수.md): the mode's last threat or hit stands still while the
    // brain does not run, but the body does — during the detonation lock (a dodge from a lit wall, AIDetonate.Lock) the body
    // backs off while the enemy follows and hits it (AIVitals.Tick records the drop). That is the fight going on: a hit during
    // such a block counts as the mode's own hit would. A test block (hold, tp, arena-return) does not count its hits: the
    // scene places the next enemy next to the held body (live #13: a Caveling 1.8 tiles away 4 s before the hold ended) and
    // its fight is a new one (결함 4). down: no hit while down, and the stand-up is more than 3 s after the last one anyway.
    public static readonly string[] TestBlockKinds = { "hold", "tp", "arena-return" };
    public static bool BlockSeesHits(string kinds)
    {
        if (string.IsNullOrEmpty(kinds)) return false;
        bool lockSeen = false;
        foreach (var k in kinds.Split('+'))
        {
            if (Array.IndexOf(TestBlockKinds, k) >= 0) return false;
            if (k == "detonate-lock") lockSeen = true;
        }
        return lockSeen;
    }
    public enum BlockClose { None, Kept, Closed }
    // The first frame the brain runs again after a block (AIBrain.CombatAfterBlock): nothing on → None. last = the mode's
    // last threat or hit (the self-defence episode's when only it is on), or the last hit the body took (lastHurt,
    // AIVitals.LastHurtAt) when the block sees hits and it is later. QuietSeconds or more ago → Closed (the caller ends the
    // episode and the mode). Else Kept: the mode's and the episode's last threat move to `last`, so their next reading
    // counts the quiet from that hit (with the old last threat the next reading would end the fight the block kept).
    public static BlockClose AfterBlock(bool cmOn, ref float cmLast, bool sdOn, ref float sdLast, string kinds, float lastHurt, float now, out float last, float quiet = QuietSeconds)
    {
        last = -999f;
        if (!cmOn && !sdOn) return BlockClose.None;
        last = cmOn ? cmLast : sdLast;
        if (BlockSeesHits(kinds) && lastHurt > last) last = lastHurt;
        if (CloseAfterBlock(true, last, now, quiet)) return BlockClose.Closed;
        if (cmOn && last > cmLast) cmLast = last;
        if (sdOn && last > sdLast) sdLast = last;
        return BlockClose.Kept;
    }
    // what blocked the brain since the block began ("hold", "tp", "arena-return", "detonate-lock", "down"), joined by '+' once each
    public static string BlockKinds(string kinds, string kind)
    {
        if (string.IsNullOrEmpty(kind)) return kinds ?? "";
        if (string.IsNullOrEmpty(kinds)) return kind;
        foreach (var k in kinds.Split('+')) if (k == kind) return kinds;
        return kinds + "+" + kind;
    }
    public const string FillRetreatName = "물러나기(싸움을 떠남, 물·구덩이를 메우며)";
}
