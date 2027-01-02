// AIOutcomes — what a skill end, a goal end and a rejected upper-LLM answer MEAN, as values next to the sentences
// that say it (refactor plan 2-계획.md S2). Unity-free (Tools/core-tests). Until now the program re-read the sentences
// ("길 없음…", "AI가 쓰러짐…", "…처치…", "오래된 답…", "긴급…") to decide; a reworded sentence changed behaviour.
// S2 (transition): every place still decides by the sentence, exactly as before, and also computes the value; when the
// two disagree it logs OUTCOME-MISMATCH / REJECT-MISMATCH (callers: AIBrain, AIPlanner, AIExplore, ExpRecorder).
// S2b (after L1 showed no mismatch): the values decide; the sentence comparisons stay, logged only with the test switch
// (testcmds.on, review F7). The skill no-path rule still decides by the sentence until L2 (no path failure in L1).
// (If Scripts/Core is ever flattened, this file becomes Scripts/AICoreOutcomes.cs: a rename only.)

// How a skill ended, where the brain cares (AIBrain.OnSkillEnded, TunnelSkill). None = nothing special.
public enum ErrandFailKind { None, WalkBlocked, ChestFull, MissingItem, Other, BagNoRoom, ShareShort, NoItem }

public enum SkillEnd { None, NoPath, Stuck, Timeout, Down, Killed, TargetGone }

// A rejected upper-LLM answer: Stale (asked again later, AIPlanner.Apply) or Other (asked again at once).
public enum RejectKind { None, Stale, Other }

// A goal that ends: Why is the sentence logs and experience records keep.
// Outcome: completed | blocked | exhausted | cancelled | system | unknown.
// Cls: explicit block class (e.g. tool_weak, no_source, no_place, cannot_craft, only_wait), or empty when not blocked.
// Result: the step result the end came from (AIStepResult.Decide), null for an end that does not go through it.
// By: who ended a goal that does not go through a result (the report's result word reads it: AIStepResult.OutcomeWord).
// Said: the reason the report shows for such an end when Why is kept for the record only (a hold: "", its reason is the answer's why); null: Why.
// Orders: the host orders the goal followed, read by the ending place before it closed them (/ai stop: before AIPlanner.Disable);
// null: none read there (the end reads the ones followed then itself).
// ByAnswer: the answer being applied made this end (a hold, a new plan whose first step cannot start): the end points to its why, which
// last_decision carries (AIPlanner.NoteCleared, StepResult.Answer).
public struct GoalEnd
{
    public string Why, Outcome, Cls, Said;
    public StepResult Result;
    public EndBy By;
    public int[] Orders;
    public bool ByAnswer;
    public bool KeepCauseOnComplete;
    public long CauseSeq;
    public long EndSeq;
    public long TimelineSeq;
    public GoalEnd(string why, string outcome, string cls = null) { Why = why; Outcome = outcome; Cls = cls; Result = null; By = EndBy.None; Said = null; Orders = null; ByAnswer = false; KeepCauseOnComplete = false; CauseSeq = 0; EndSeq = 0; TimelineSeq = 0; }
}

// Who ended a goal outside a step result: Host (/ai stop, /ai goal 없음), Hold (the upper LLM's hold), Code (the code set the
// step again: a step put back, a step moved first, a preparation or deposit step put before it), Upper (a new plan whose first
// step cannot start ended the goal), Replace (a new goal set over it). None: not said (a result's end, the K3 side gather).
public enum EndBy { None, Host, Hold, Code, Upper, Replace }

// Canonical halt outcome and short wording constants shared across travel, experience records, and movement rules.
public static class WalkHaltWords
{
    public const string DeadEndOutcome = "막다른 길(통로 끝 또는 막힘)";
    public const string LoopOutcome = "이미 지나온 통로로 되돌아오는 순환";
    public const string ForkOutcome = "갈래에서 멈춤";
    public const string DarkOutcome = "앞이 보이지 않아 멈춤";
    public const string LostOutcome = "통로를 확인하지 못해 멈춤";
    public const string RelostOutcome = "지도가 바뀌어 고른 출구를 다시 못 찾음";
    public const string GoneOutcome = "고른 출구가 사라짐";
    public const string NavFailOutcome = "이동 실패로 멈춤";
    public const string SideNoneOutcome = "고른 쪽 끝에 이어지는 통로 없음";
    public const string SideManyOutcome = "고른 쪽 끝에서 통로가 여럿";

    public const string GoneShort = "고른 출구가 사라짐";
    public const string NavFailShort = "이동 실패";
    public const string RelostShort = RelostOutcome;
    public const string DarkEdgeShort = "못 본 쪽 끝에서 더 안 보임";
    public const string SideNoneShort = "고른 쪽이 다 보였고 이어지는 통로 없음";
    public const string SideManyShort = "고른 쪽이 다 보였고 통로가 여럿";
    public const string ArrivedNothingShort = "도착했는데 이어지는 곳이 안 보임";
    public const string LostShort = "자리를 확인 못 함";
    public const string DarkWayShort = "통로 앞이 안 보임";
    public const string ForkShort = "통로 갈림길";
    public const string LoopShort = "고리(순환)";
    public const string DeadEndShort = "막다른 길";
}

public static class AIOutcomes
{
    // ---- the sentence rules as they were (AIDecisions.cs:453, :466, :473; AIExplore.cs:1053; AIPlanner.cs:417)
    public static bool DownText(string reason) => reason != null && reason.StartsWith("AI가 쓰러짐");
    public static bool StaleRejectText(string reject) => reject != null && reject.StartsWith("오래된 답");
    public static bool EmergencyText(string trigger) => trigger != null && (trigger.StartsWith("긴급") || trigger.StartsWith("체력 감소"));
    public static bool ToolShortText(string note) => note != null && note.Contains("도구 부족");

    // ---- the same questions from the values
    public static bool NoPath(SkillEnd e) => e == SkillEnd.NoPath || e == SkillEnd.Stuck || e == SkillEnd.Timeout;

    // "rule text=… code=…" when the sentence and the value disagree, else null (the caller logs it).
    public static string Mismatch(string rule, bool byText, bool byValue, string detail)
        => byText == byValue ? null : $"{rule} text={(byText ? 1 : 0)} code={(byValue ? 1 : 0)} {detail}";

    // 실측결함수정3 N8: what hurt the AI when no enemy was in view — the damage-over-time conditions on it and the
    // projectiles near it at that moment (the game side reads them, AIVitals). "" when neither.
    // dots = condition names with their value; shots = projectile object ids within reach of the AI
    public static string HurtWithoutEnemy(System.Collections.Generic.IList<string> dots, System.Collections.Generic.IList<string> shots)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (dots != null && dots.Count > 0) parts.Add($"지속 피해 상태 {string.Join(", ", dots)}");
        if (shots != null && shots.Count > 0) parts.Add($"가까운 투사체 {string.Join(", ", shots)}(보이지 않는 곳에서 쏜 것일 수 있음)");
        return string.Join("; ", parts);
    }
}

// ---------------------------------------------------------------------------------------------------------------
// 쓰러진 원인 (2026-11-11): what a down record names as its cause is what took the health, not what stood near.
// Live play 2026-11-11 (world ece09945, Gemini): three downs by an exploding WallNaturalExplosiveBlock — two were
// written "보이는 적 없음, 원인 모름" and one "적 근처(…)" for slimes 10 tiles away that had not noticed the AI; asked
// "뭐한테 죽었어?" the character could only say it did not know (down-cause-investigation.md).
// Every health drop becomes one HurtHit (AIVitals reads the game at that frame and fills a HurtEvidence; Classify
// names the kind); a down sums the hits of the last seconds (By) and says them (Sentence). Unity-free (core-tests).

// What was around the AI at the frame its health dropped (the game side fills it, AIVitals.Evidence).
public sealed class HurtEvidence
{
    // an explosive wall this AI broke a moment ago ("" none): its object name, seconds since, tiles from the AI
    public string MinedName = ""; public float MinedAgo, MinedDist;
    // an explosive wall near the AI that is no longer there ("" none)
    public string GoneName = ""; public float GoneAgo, GoneDist;
    // an explosion entity near the AI at this frame ("" none)
    public string BlastName = ""; public float BlastDist;
    // 폭발 벽 2차 (사용자 결정 2026-11-13, 원인 말하기): who lit the wall of the gone mark / the explosion (null: not a wall seen
    // lit, "" lit by someone not known, "나" this AI itself)
    public string GoneBy, MinedBy, BlastBy;
    public bool GoneBySure, MinedBySure, BlastBySure;   // 검수 반영 3: the name is the AI that hit it (else only the one next to it)
    // the nearest enemy within reach that targets this AI ("" none), and a ranged enemy in view that targets it
    public string FoeName = ""; public float FoeDist;
    // 검수 1-1: what one hit of that enemy kind usually takes (AIVitals' taken-damage average; N = 0: not learned yet)
    public float FoeUsual; public int FoeUsualN;
    public float DotValue;    // the largest value among the damage-over-time conditions on the AI (0 none)
    public string RangedName = ""; public float RangedDist;
    public int DamageFloorConditionId;   // 0 none, 17 AcidDamage, 29 Burning
    public int DamageFloorTickDmg;       // 12 acid, 18 lava (0 unknown)
    public string DamageFloorName = "";  // "산성 바닥" / "화염 바닥" / "위험 바닥"
    public bool DamageFloorHere;         // true: 현재 칸, false: 인접 3x3
    public System.Collections.Generic.List<string> Dots = new System.Collections.Generic.List<string>();    // "Poisoned(값 5)"
    public System.Collections.Generic.List<string> Shots = new System.Collections.Generic.List<string>();   // "9201 1.2칸"
    public int Hunger = -1;
    public bool ReadFailed;   // a read threw: what is missing is not "nothing was there"
    // 아군 화살 오인 (2026-11-12): the game's own record of the hit at this frame — LastDamageTakenTimeCD's tick (-1: not
    // read or invalid), the same tick as read at this character's drop before (-1: none yet; AIVitals keeps it), the
    // server tick now (-1: not read), and every slot of PlayerRecentAttackersBuffer (AIDownCause.GameAttacker)
    public long DamageTick = -1, PrevDamageTick = -1, ServerTick = -1;
    public System.Collections.Generic.List<RecentAttacker> Attackers = new System.Collections.Generic.List<RecentAttacker>();
    // how many of Shots are a player's (kept because PvP is on or not read, AIShots): they explain no ranged enemy's hit
    public int PlayerShots;
}

// 아군 화살 오인 (2026-11-12): one slot of the game's record of who hit the AI (PlayerRecentAttackersBuffer, a ring of 8:
// the server tick of a hit and the attacker), as the game side read it at the drop. Kind: what the attacker is at this
// frame — enemy | player | explosion | self | gone | none | other. A projectile in the slot is read as its owner.
public sealed class RecentAttacker
{
    public long Tick = -1;          // -1: an invalid tick (an empty slot)
    public string Kind = "none", Name = "";
    public float Dist = -1f;        // tiles from the AI (-1: not read)
}

// 아군 화살 오인 (2026-11-12): one projectile within 4 tiles of the AI as the game side read it. OwnerPlayer: 1 its owner
// (OwnerReferenceCD) is a player — this AI or another —, 0 another entity, -1 not read (no owner, the owner gone, a
// failed read). Side: 1 its faction (FactionCD) is Player or PlayerMinion, 0 another, -1 not read (none, FactionID.None).
public sealed class ShotSeen
{
    public string Name = ""; public float Dist;   // 검수 1 F2: Name "" = no ObjectDataCD (never a cause; the learning still counts it)
    public int OwnerPlayer = -1, Side = -1;
    public bool OwnerMe;   // 검수 1 F3: its owner is this AI itself
}

// Which projectiles near the AI may have hit it (AIVitals: the cause of a drop, the taken-damage learning, the hurt
// with no enemy in view). Live play 2026-11-12 (SlimeBoss fight, investigation.md): the allies' arrows flying at the
// boss next to the AI were written as the cause of 16 drops the boss had dealt. The game lets a player's shot hit a
// player only with PvP on (FactionCD.IsFriendlyFire / CanAttack take WorldInfoCD, whose pvpEnabled is the switch).
public static class AIShots
{
    public const int Max = 3;   // the shots one reading keeps (as before)
    public static bool PlayerSide(ShotSeen s) => s != null && (s.OwnerPlayer == 1 || s.Side == 1);
    public static bool Unread(ShotSeen s) => s != null && s.OwnerPlayer < 0 && s.Side < 0;
    // pvp: 1 on, 0 off, -1 not read. A player's shot (by its owner or its faction) is left out only while PvP is known to
    // be off. PvP on or unread, or a shot whose owner and faction are both unread: kept, as before this change.
    // 검수 1 F3: this AI's own shot is always left out — it does not hit the one who shot it, PvP or not.
    public static bool Drop(ShotSeen s, int pvp) => s != null && (s.OwnerMe || pvp == 0 && PlayerSide(s));
    // 검수 1 F2: a shot that may be named as a cause (Evidence, HurtWhy): not left out and with a name (ObjectDataCD), as
    // the readings required before this change
    public static bool Candidate(ShotSeen s, int pvp) => s != null && !Drop(s, pvp) && !string.IsNullOrEmpty(s.Name);
    // "WoodArrowProjectile 1.2칸", "…(주인 모름)" when neither owner nor faction was read, "…(플레이어 편)" for a player's
    // shot that is kept (PvP on or unread)
    public static string Label(ShotSeen s)
        => $"{s.Name} {s.Dist.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}칸{(Unread(s) ? "(주인 모름)" : PlayerSide(s) ? "(플레이어 편)" : "")}";
    // Puts the shot in the evidence unless it is no candidate or Max are there; false when it is no candidate.
    public static bool Add(HurtEvidence e, ShotSeen s, int pvp)
    {
        if (!Candidate(s, pvp)) return false;
        if (e.Shots.Count >= Max) return true;
        e.Shots.Add(Label(s));
        if (PlayerSide(s)) e.PlayerShots++;
        return true;
    }
}

// One health drop. Kind: explosion | enemy | dot | projectile | hunger | unknown. Src says how it is known.
public sealed class HurtHit
{
    public float T; public int Dmg, HpBefore, HpAfter;
    public string Kind = "unknown", Name = "", Src = "none";
    public float Dist = -1f;
    public bool Followed;     // 검수 1-3: its cause is the one of the drop before it (Follow), not read at its own frame
    public string By = "";    // 폭발 벽 2차: Src "detonated" — who lit the wall ("" not known, "나" this AI)
    public bool BySure;       // 검수 반영 3: By hit it (sure), or was only next to it when it was lit
    public int SameTickAttackers; // Number of enemy attacker entries in the drop's damage-tick window.
}

// An explosive wall that is gone: broken by this AI (Mined) or seen to vanish near it. Used once a drop was put on it.
public sealed class BlastMark { public int X, Y; public string Name = ""; public float At; public bool Mined, Used; public string By; public bool BySure; }   // By: who lit it (폭발 벽 2차; null: not seen lit)

// One cause of a down: the hits of one kind and name summed (the record's d.by).
public sealed class DownBy
{
    public string Kind = "unknown", Name = "", Src = "none";
    public int Dmg, N;
    public string By = "";    // 폭발 벽 2차: who lit the wall (Src "detonated")
    public bool BySure;
}

public static class AIDownCause
{
    public const float Window = 12f;        // the hits a down sums: AIVitals keeps its health samples that long
    // An explosion follows the wall's break: measured 0.4 s and 0.5 s (2026-11-11 t=1604.8→1605.2, t=1682.3→1682.8).
    // 2.5 s leaves room for the game's delay and for the 0.5 s step in which a vanished wall is noticed.
    public const float BlastWindow = 2.5f;
    // The hurt AI stood 0.7, 0.8 and 1.8 tiles from the wall (same three downs); the radius is not read from the game.
    public const float BlastReach = 4f;
    public const float FoeReach = 2.5f;     // the reach AIVitals credits taken damage within (AITakenFacts)

    public const string Unknown = "원인 모름";

    // 검수 1-1 (2026-11-12): a wall that is gone explains a drop only when nothing at the AI explains it. The first
    // review found that a hit from an enemy (or a condition's tick) in the 0.4 s between the break and the blast took
    // the wall's mark, and the blast itself then went to that enemy. So with an enemy that targets the AI within reach,
    // or a damage-over-time condition on it, the drop is theirs and the mark is kept for the blast still to come —
    // unless the drop is too large for them:
    //  - an enemy: only when its usual hit is known (the taken-damage average, >= 1 hit): more than twice it and at
    //    least 15 over it. The live blasts took 91 and 128+; a MushroomEnemy fight there took ~25 in all.
    //  - a condition: more than max(15, 3 x its value). A tick is small; the blast is not.
    public const float FoeBigFactor = 2f, FoeBigOver = 15f, DotBigFloor = 15f, DotBigFactor = 3f;
    public static bool TooBigForFoe(int dmg, float usual, int n) => n >= 1 && usual > 0f && dmg > usual * FoeBigFactor && dmg - usual >= FoeBigOver;
    public static bool TooBigForDot(int dmg, float value) => dmg > System.Math.Max(DotBigFloor, DotBigFactor * value);

    // Checks whether a health drop matches 1–2 ticks of an active damage-over-time condition (±1 rounding tolerance).
    public static bool MatchesDotTick(int drop, float dotValue)
    {
        if (dotValue <= 0f || drop <= 0) return false;
        int tick = (int)System.Math.Round(dotValue);
        if (tick <= 0) return false;
        return drop >= tick - 1 && drop <= 2 * tick + 1 && System.Math.Min(drop % tick, tick - drop % tick) <= 1;
    }

    // Checks whether a health drop is attributable to an active DoT condition before falling back to nearby-enemy heuristics.
    public static bool IsDotDrop(HurtEvidence e, int dmg)
    {
        if (e == null || e.Dots == null || e.Dots.Count == 0 || dmg <= 0) return false;
        if (MatchesDotTick(dmg, e.DotValue)) return true;
        bool hasNearFoe = !string.IsNullOrEmpty(e.FoeName) && e.FoeDist <= FoeReach;
        return !hasNearFoe && e.DamageTick >= 0 && !DamageTickNew(e) && !TooBigForDot(dmg, e.DotValue);
    }

    private const int AcidDamageConditionId = 17;
    private const int BurningConditionId = 29;

    public static string FloorDisplayName(HurtEvidence e)
    {
        if (e == null) return "";
        if (!string.IsNullOrEmpty(e.DamageFloorName)) return e.DamageFloorName;
        if (e.DamageFloorConditionId == AcidDamageConditionId) return "산성 바닥";
        if (e.DamageFloorConditionId == BurningConditionId) return "화염 바닥";
        return "";
    }

    public static bool MatchesFloorCondition(HurtEvidence e, string dotEntry)
    {
        if (e == null || string.IsNullOrEmpty(dotEntry)) return false;
        string bare = Bare(dotEntry);
        if (e.DamageFloorConditionId == AcidDamageConditionId) return bare == "AcidDamage";
        if (e.DamageFloorConditionId == BurningConditionId) return bare == "Burning" || bare == "AuraBurning";
        return false;
    }

    public static bool IsDamageFloorDrop(HurtEvidence e, int dmg, int hpAfter)
    {
        if (e == null || !e.DamageFloorHere || dmg <= 0) return false;
        string fname = FloorDisplayName(e);
        if (string.IsNullOrEmpty(fname)) return false;
        int cap = System.Math.Max((int)DotBigFloor, e.DamageFloorTickDmg > 0 ? e.DamageFloorTickDmg + 2 : (int)DotBigFloor);
        if (dmg > cap) return false;
        if (hpAfter <= 0 && e.DamageFloorTickDmg > 0 && dmg <= e.DamageFloorTickDmg + 2) return true;
        bool matchesTick = e.DamageFloorTickDmg > 0 && System.Math.Abs(dmg - e.DamageFloorTickDmg) <= 2;
        // 원거리 투사체 증거가 있고 피해가 바닥 틱과 맞지 않으면 투사체/원거리 적에 양보
        if (e.RangedName != "" && e.Shots.Count > e.PlayerShots && !matchesTick) return false;
        bool hasNearFoe = !string.IsNullOrEmpty(e.FoeName) && e.FoeDist <= FoeReach;
        if (!hasNearFoe) return true;
        if (e.DamageTick >= 0 && !DamageTickNew(e)) return true;
        if (matchesTick && (e.FoeUsualN == 0 || dmg < e.FoeUsual * 0.65f)) return true;
        if (e.FoeUsualN >= 1 && e.FoeUsual > 0f && dmg < e.FoeUsual * 0.5f && dmg <= DotBigFloor) return true;
        return false;
    }

    // Does something at the AI explain this drop, so that a wall's mark is left for a later one?
    public static bool ExplainedAtTheAI(HurtEvidence e, int dmg)
    {
        if (e.FoeName != "" && e.FoeDist <= FoeReach) return !TooBigForFoe(dmg, e.FoeUsual, e.FoeUsualN);
        if (e.Dots.Count > 0 && !TooBigForDot(dmg, e.DotValue)) return true;
        int floorCap = System.Math.Max((int)DotBigFloor, e.DamageFloorTickDmg > 0 ? e.DamageFloorTickDmg + 2 : (int)DotBigFloor);
        return e.DamageFloorHere && (e.DamageFloorConditionId > 0 || !string.IsNullOrEmpty(e.DamageFloorName)) && dmg <= floorCap;
    }

    // 아군 화살 오인 (2026-11-12): the game's own record names who hit the AI. Live play 2026-11-12 (investigation.md):
    // the tick LastDamageTakenTimeCD moved to was the tick of one PlayerRecentAttackersBuffer slot at every drop whose
    // slot was in the log, and that slot's attacker was SlimeBoss at all 9 drops written "투사체". The slot counts only
    // when the damage tick is new — later than the one read at the drop before (a condition's tick and hunger do not
    // move it, so the last enemy's slot would match again), or, with no drop before, within TickNear of the server tick
    // — and, when the server tick is read, within TickNear of it. Several slots of that tick: the nearest. Only a living
    // enemy is taken; a player (PvP), an explosion, the AI itself, a gone or unnamed attacker leave the drop to the
    // reading below (the DMGPROBE line shows them).
    public const long TickNear = 40;   // ~2 s at the game's ~20 ticks a second (investigation.md: 53763 at t=2809.6, 57575 at t=3001.2)
    public static bool DamageTickNew(HurtEvidence e)
    {
        if (e == null || e.DamageTick < 0) return false;
        bool near = e.ServerTick >= 0 && System.Math.Abs(e.ServerTick - e.DamageTick) <= TickNear;
        if (e.ServerTick >= 0 && !near) return false;
        return e.PrevDamageTick >= 0 ? e.DamageTick > e.PrevDamageTick : near;
    }
    public static RecentAttacker GameAttacker(HurtEvidence e)
    {
        if (!DamageTickNew(e)) return null;
        RecentAttacker best = null;
        foreach (var a in e.Attackers)
        {
            if (a == null || a.Tick != e.DamageTick || a.Kind != "enemy" || string.IsNullOrEmpty(a.Name)) continue;
            if (best == null || a.Dist >= 0f && (best.Dist < 0f || a.Dist < best.Dist)) best = a;
        }
        return best;
    }

    // Counts enemy attacker slots landing within the same 2-tick window as this drop (catches multi-hit lethal frames).
    public static int SameTickEnemyAttackerCount(HurtEvidence e)
    {
        if (!DamageTickNew(e) || e.Attackers == null) return 0;
        int count = 0;
        foreach (var a in e.Attackers)
        {
            if (a == null || a.Kind != "enemy" || string.IsNullOrEmpty(a.Name)) continue;
            if (a.Tick > e.DamageTick || e.DamageTick - a.Tick > 2) continue;
            if (e.PrevDamageTick >= 0 && a.Tick <= e.PrevDamageTick) continue;
            count++;
        }
        return count;
    }

    // The first that fits: the enemy the game's record names (GameAttacker), an explosion (a wall this AI just broke or
    // a wall near that is gone — when nothing at the AI explains the drop — or an explosion entity), an enemy that
    // targets the AI within reach (a ranged one with a shot near that is not a player's), a damage-over-time condition,
    // a projectile (AIShots: not a player's while PvP is off), hunger 0; else unknown.
    public static HurtHit Classify(HurtEvidence e, float t, int dmg, int hpBefore, int hpAfter)
    {
        var h = new HurtHit { T = t, Dmg = dmg, HpBefore = hpBefore, HpAfter = hpAfter };
        e = e ?? new HurtEvidence();
        h.SameTickAttackers = SameTickEnemyAttackerCount(e);
        bool wallFree = !ExplainedAtTheAI(e, dmg);
        var ga = GameAttacker(e);
        if (ga != null) { h.Kind = "enemy"; h.Name = ga.Name; h.Src = "game_attacker"; h.Dist = ga.Dist; }
        else if (wallFree && e.MinedName != "" && e.MinedAgo <= BlastWindow && e.MinedDist <= BlastReach) { h.Kind = "explosion"; h.Name = e.MinedName; h.Src = "mined"; h.Dist = e.MinedDist; }
        else if (wallFree && e.GoneName != "" && e.GoneAgo <= BlastWindow && e.GoneDist <= BlastReach) { h.Kind = "explosion"; h.Name = e.GoneName; h.Src = e.GoneBy != null ? "detonated" : "wall_gone"; h.By = e.GoneBy ?? ""; h.BySure = e.GoneBySure; h.Dist = e.GoneDist; }
        else if (e.BlastName != "") { h.Kind = "explosion"; h.Name = e.BlastName; h.Src = e.BlastBy != null ? "detonated" : "explosion_near"; h.By = e.BlastBy ?? ""; h.BySure = e.BlastBySure; h.Dist = e.BlastDist; }
        else if (IsDotDrop(e, dmg)) SetConditionCause(h, e);
        else if (IsDamageFloorDrop(e, dmg, hpAfter)) SetFloorCause(h, e);
        else if (e.FoeName != "" && e.FoeDist <= FoeReach) { h.Kind = "enemy"; h.Name = e.FoeName; h.Src = "targets_me"; h.Dist = e.FoeDist; }
        else if (e.RangedName != "" && e.Shots.Count > e.PlayerShots) { h.Kind = "enemy"; h.Name = e.RangedName; h.Src = "ranged_shot"; h.Dist = e.RangedDist; }
        else if (e.Dots.Count > 0) SetConditionCause(h, e);
        else if (!string.IsNullOrEmpty(FloorDisplayName(e))) SetFloorCause(h, e);
        else if (e.Shots.Count > 0) { h.Kind = "projectile"; h.Name = Bare(e.Shots[0]); h.Src = "projectile_near"; }
        else if (e.Hunger == 0) { h.Kind = "hunger"; h.Name = "배고픔"; h.Src = "hunger_0"; }
        else if (e.ReadFailed) h.Src = "read_failed";
        return h;
    }

    private static void SetFloorCause(HurtHit h, HurtEvidence e)
    {
        h.Kind = "floor";
        h.Name = FloorDisplayName(e);
        h.Src = e.DamageFloorHere ? "damage_floor_here" : "damage_floor_near";
    }

    private static void SetConditionCause(HurtHit h, HurtEvidence e)
    {
        if (e.DamageFloorHere && MatchesFloorCondition(e, e.Dots[0])) SetFloorCause(h, e);
        else { h.Kind = "dot"; h.Name = Bare(e.Dots[0]); h.Src = "condition"; }
    }

    // A drop nothing explains that comes within a second of an explained one is the same thing still landing: live
    // down 1 went 93 -> 2 at the blast and 2 -> 0 on the next frame (the down would have read "원인 모름" for the 2).
    // 검수 1-3: the second is counted from the last drop read at its own frame (LastRead), not from a drop that itself
    // followed — else unexplained drops less than a second apart (an acid floor after one blast) all became the blast.
    public const float FollowWindow = 1f;
    public static HurtHit Follow(HurtHit prev, HurtHit h)
    {
        // prev is the caller's LastRead(hits): the one place that keeps a followed drop from being followed in turn
        if (h == null || prev == null || h.Kind != "unknown" || prev.Kind == "unknown" || h.T < prev.T || h.T - prev.T > FollowWindow) return h;
        h.Kind = prev.Kind; h.Name = prev.Name; h.Src = prev.Src; h.Dist = prev.Dist; h.By = prev.By; h.BySure = prev.BySure; h.Followed = true;
        return h;
    }
    // The last drop whose cause was read at its own frame (null none).
    public static HurtHit LastRead(System.Collections.Generic.IList<HurtHit> hits)
    {
        if (hits != null) for (int i = hits.Count - 1; i >= 0; i--) if (hits[i] != null && !hits[i].Followed) return hits[i];
        return null;
    }

    // ---- the marks of explosive walls that are gone (AIVitals keeps one list per character)
    public const float MarkKeep = 15f, MarkSame = 5f;
    // 폭발 벽 2차 (S5), 검수 반영 3: a wall seen lit (By set) keeps the 1차 window (BlastWindow from its going) but is not
    // used up by its first drop: a later drop in the window is put on it only when it is blast-sized (DotBigFloor or more)
    // and no shot or ranged enemy explains it — a hunger tick or an arrow is never the blast
    public static bool BlastSized(HurtEvidence e, int dmg) => dmg >= DotBigFloor && e.Shots.Count == 0 && e.RangedName == "";
    // A wall gone at (x,y): a new mark, or the one already there (within MarkSame seconds) — mined once it was mined.
    public static BlastMark Mark(System.Collections.Generic.IList<BlastMark> marks, int x, int y, string name, float now, bool mined)
    {
        BlastMark m = null;
        foreach (var k in marks) if (k.X == x && k.Y == y && now - k.At <= MarkSame) { m = k; break; }
        if (m == null) marks.Add(m = new BlastMark { X = x, Y = y, Name = name ?? "", At = now });
        if (mined) m.Mined = true;
        return m;
    }
    public static bool Marked(System.Collections.Generic.IList<BlastMark> marks, int x, int y, float now)
    {
        foreach (var k in marks) if (k.X == x && k.Y == y && now - k.At <= MarkSame) return true;
        return false;
    }
    // The mark a drop at (px,pz) may be put on: not used yet, within BlastWindow and BlastReach; a mined one before a
    // vanished one, then the nearest.
    public static BlastMark Pick(System.Collections.Generic.IList<BlastMark> marks, float px, float pz, float now)
    {
        BlastMark best = null; float bd = 0f;
        foreach (var m in marks)
        {
            if (m.Used && m.By == null || now - m.At > BlastWindow || now < m.At) continue;
            float d = (float)System.Math.Sqrt((px - m.X) * (px - m.X) + (pz - m.Y) * (pz - m.Y));
            if (d > BlastReach) continue;
            if (best == null || m.Mined && !best.Mined || m.Mined == best.Mined && d < bd) { best = m; bd = d; }
        }
        return best;
    }
    public static bool ConfirmedAttacker(HurtHit hit)
        => hit != null && !hit.Followed && hit.Src == "game_attacker" && hit.SameTickAttackers == 1;

    public static bool EnvironmentalDrop(HurtHit hit, bool onFloor)
        => hit != null && (hit.Kind == "floor" || hit.Kind == "dot" || hit.Kind == "explosion"
            || (onFloor && (hit.Followed || hit.Src != "game_attacker")));

    // Preview the same attribution as Note without consuming a blast mark or recording the drop.
    public static HurtHit Preview(System.Collections.Generic.IList<HurtHit> hits, System.Collections.Generic.IList<BlastMark> marks,
        HurtEvidence e, float px, float pz, float now, int dmg, int hpBefore, int hpAfter)
        => Follow(LastRead(hits), ClassifyWithMarks(marks, e, px, pz, now, dmg, hpBefore, hpAfter, out _));

    private static HurtHit ClassifyWithMarks(System.Collections.Generic.IList<BlastMark> marks,
        HurtEvidence e, float px, float pz, float now, int dmg, int hpBefore, int hpAfter, out BlastMark m)
    {
        m = Pick(marks, px, pz, now);
        if (m != null && m.Used && !BlastSized(e, dmg)) m = null;
        if (m != null)
        {
            float d = (float)System.Math.Sqrt((px - m.X) * (px - m.X) + (pz - m.Y) * (pz - m.Y));
            if (m.Mined) { e.MinedName = m.Name; e.MinedAgo = now - m.At; e.MinedDist = d; e.MinedBy = m.By; e.MinedBySure = m.BySure; }
            else { e.GoneName = m.Name; e.GoneAgo = now - m.At; e.GoneDist = d; e.GoneBy = m.By; e.GoneBySure = m.BySure; }
        }
        return Classify(e, now, dmg, hpBefore, hpAfter);
    }

    // One health drop at (px,pz): the mark it may be put on is offered to Classify; the mark is used only when the drop
    // was put on it (one mark explains one drop — the next drop is someone else's or the next wall's); an unexplained
    // drop follows the last one read; the hit joins the list (kept Keep seconds).
    public const float Keep = 15f;
    public static HurtHit Note(System.Collections.Generic.IList<HurtHit> hits, System.Collections.Generic.IList<BlastMark> marks, HurtEvidence e, float px, float pz, float now, int dmg, int hpBefore, int hpAfter)
    {
        e = e ?? new HurtEvidence();
        var h = ClassifyWithMarks(marks, e, px, pz, now, dmg, hpBefore, hpAfter, out var m);
        if (m != null && (h.Src == "mined" || h.Src == "wall_gone" || h.Src == "detonated")) m.Used = true;   // a lit one stays open for a blast-sized drop (S5, 검수 반영 3)
        h = Follow(LastRead(hits), h);
        hits.Add(h);
        for (int i = hits.Count - 1; i >= 0; i--) if (now - hits[i].T > Keep) hits.RemoveAt(i);
        for (int i = marks.Count - 1; i >= 0; i--) if (now - marks[i].At > MarkKeep) marks.RemoveAt(i);
        return h;
    }
    // Is this drop one this enemy kind's taken-damage average may count (AIVitals._taken)? Not an explosion's.
    public static bool TakenMayCredit(HurtHit h) => h == null || (h.Kind != "explosion" && h.Kind != "floor" && h.Kind != "dot" && h.Kind != "hunger");
    // 아군 화살 오인 (2026-11-12): ... and not when the game's record put the drop on another enemy kind than the one
    // within reach (live 2026-11-12: SlimeBoss's hits while an AggressiveSlimeBlob that targeted the AI stood next to it).
    public static bool TakenMayCredit(HurtHit h, string nearKind) => TakenMayCredit(h) && (h == null || h.Src != "game_attacker" || h.Name == nearKind);

    // 검수 1-2: a down nothing explains with enemies of one kind only within reach (the condition of the one-hit
    // memory): that kind stood next to the AI. It is not a cause (d.by stays unknown) but the down is counted for it
    // ("쓰러질 때 근처") — an enemy that did strike is otherwise lost whenever the strike was not read (a reach beyond 2.5
    // tiles, a shot already gone, a target dropped the moment the AI fell). nearKinds: the kind of every enemy within
    // FoeReach at the down. "" when the causes are not all unknown, or none or several kinds were near.
    public static string NearFoe(System.Collections.Generic.IList<DownBy> by, System.Collections.Generic.IList<string> nearKinds)
    {
        if (by == null || nearKinds == null || nearKinds.Count == 0) return "";
        foreach (var b in by) if (b.Kind != "unknown") return "";
        foreach (var k in nearKinds) if (k != nearKinds[0]) return "";
        return nearKinds[0] ?? "";
    }
    // "Poisoned(값 5)" -> "Poisoned", "9201 1.2칸" -> "9201"
    private static string Bare(string s) { int i = s.IndexOfAny(new[] { '(', ' ' }); return i > 0 ? s.Substring(0, i) : s; }

    // The hits within Window before `now` (the down), oldest first.
    public static System.Collections.Generic.List<HurtHit> Recent(System.Collections.Generic.IList<HurtHit> hits, float now)
    {
        var l = new System.Collections.Generic.List<HurtHit>();
        if (hits != null) foreach (var h in hits) if (h != null && now - h.T <= Window && h.Dmg > 0) l.Add(h);
        return l;
    }

    // The causes of a down: the last hit's cause first, then the others by damage. Never empty: a down with no hit on
    // record is one unknown cause (so a reader of d.by never falls back to "the nearest enemy").
    public static System.Collections.Generic.List<DownBy> By(System.Collections.Generic.IList<HurtHit> hits, float now)
    {
        var l = Recent(hits, now);
        var res = new System.Collections.Generic.List<DownBy>();
        for (int i = l.Count - 1; i >= 0; i--)
        {
            var h = l[i];
            var b = res.Find(x => x.Kind == h.Kind && x.Name == h.Name);
            if (b == null) res.Add(b = new DownBy { Kind = h.Kind, Name = h.Name, Src = h.Src, By = h.By ?? "", BySure = h.BySure });
            b.Dmg += h.Dmg; b.N++;
        }
        if (res.Count == 0) { res.Add(new DownBy { Name = Unknown }); return res; }
        var first = res[0]; res.RemoveAt(0);
        res.Sort((a, b) => b.Dmg != a.Dmg ? b.Dmg.CompareTo(a.Dmg) : string.CompareOrdinal(a.Kind + a.Name, b.Kind + b.Name));
        res.Insert(0, first);
        foreach (var b in res) if (b.Name == "") b.Name = b.Kind == "unknown" ? Unknown : KindKo(b.Kind);
        return res;
    }
    // 기억 정비 R1 (2026-11-12): the down record's d.goal — the goal's text, "없음" without a goal (the record said nothing,
    // and the character filled the gap with a goal that had ended 3 minutes earlier, 실기 4판).
    public const string NoGoal = "없음";
    public static string GoalAtDown(bool real, string text) => real && !string.IsNullOrEmpty(text) ? text : NoGoal;
    // ... d.doing: the running skill, else the last choice made, else "없음" (실기 4판: no skill, the last choice was
    // '캐기'(mine:-32,32) — the wall it was hitting).
    public static string DoingAtDown(string skill, string last) =>
        !string.IsNullOrEmpty(skill) && skill != NoGoal ? skill : !string.IsNullOrEmpty(last) ? last : NoGoal;
    // 기억 정비 R3: the enemy kinds in view at the down, nearest first, each once.
    public static System.Collections.Generic.List<string> SeenNearestFirst(System.Collections.Generic.IList<(string id, float dist)> seen)
    {
        var l = new System.Collections.Generic.List<(string id, float dist)>(seen ?? new (string, float)[0]);
        l.Sort((a, b) => a.dist.CompareTo(b.dist));
        var res = new System.Collections.Generic.List<string>();
        foreach (var e in l) if (!string.IsNullOrEmpty(e.id) && !res.Contains(e.id)) res.Add(e.id);
        return res;
    }
    // The name a goal's down_by gets: the first cause.
    public static string FirstName(System.Collections.Generic.IList<DownBy> by) => by != null && by.Count > 0 && !string.IsNullOrEmpty(by[0].Name) ? by[0].Name : Unknown;
    // 전투 스크립트 2c-p (design-2c.md 11.3): the combat round line's downBy= — what downed the character, one word: the last
    // hit's enemy kind (By lists it first; the game's damage record names it when it can), else the one kind that stood within
    // reach (near), else the last hit's kind ("dot:Poisoned", "explosion:…", "hunger"), else "unknown". No spaces.
    public static string DownByWord(System.Collections.Generic.IList<DownBy> by, string near)
    {
        string W(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"[\s,;\]\[=']+", "_");
        if (by != null && by.Count > 0 && by[0] != null)
        {
            var b = by[0];
            if (b.Kind == "enemy" && !string.IsNullOrEmpty(b.Name)) return W(b.Name);
            if (b.Kind == "floor" && !string.IsNullOrEmpty(b.Name)) return "floor:" + W(b.Name);
            if (b.Kind != "unknown" && b.Kind != "") return W(b.Kind) + (string.IsNullOrEmpty(b.Name) || b.Name == KindKo(b.Kind) ? "" : ":" + W(Bare(b.Name)));
        }
        return !string.IsNullOrEmpty(near) ? W(near) : "unknown";
    }
    // The enemies among the causes (what the fight facts count a down for).
    public static System.Collections.Generic.List<string> Enemies(System.Collections.Generic.IList<DownBy> by)
    {
        var l = new System.Collections.Generic.List<string>();
        if (by != null) foreach (var b in by) if (b.Kind == "enemy" && b.Name != "" && !l.Contains(b.Name)) l.Add(b.Name);
        return l;
    }
    // Does one hit to 0 from this hit count as "this enemy kind can do that much in one hit" (AIVitals._lethal)?
    // Not an explosion, a condition or hunger: the enemy next to the AI did not do it.
    public static bool EnemyMayOwn(HurtHit h) => h == null || h.Kind == "enemy" || h.Kind == "unknown" || h.Kind == "projectile";
    // Guards against attributing a multi-hit simultaneous fatal drop to a single enemy's one-hit lethal memory.
    public static bool LethalMayRecord(HurtHit h, int nearCount)
        => (h == null || h.SameTickAttackers < 2) && nearCount < 2;

    // 아군 화살 오인 (2026-11-12): the kind a one-hit down is remembered for — the enemy the game's record named, else the
    // one kind within reach (as before; several kinds or none: ""). nearKinds: every enemy within FoeReach.
    public static string LethalKind(HurtHit h, System.Collections.Generic.IList<string> nearKinds)
    {
        if (h != null && h.Src == "game_attacker" && h.Kind == "enemy" && !string.IsNullOrEmpty(h.Name)) return h.Name;
        if (nearKinds == null || nearKinds.Count == 0) return "";
        foreach (var k in nearKinds) if (k != nearKinds[0]) return "";
        return nearKinds[0] ?? "";
    }

    // 폭발 벽 2차: "Grok이(가)", "내가", "누군가가"
    public static string LitBy(string by) => by == "나" ? "내가" : string.IsNullOrEmpty(by) ? "누군가가" : by + "이(가)";
    // 검수 반영 3: said as fact only when sure (the AI's own swing); a name only next to the wall is said as that
    public static string DetonatedText(string by, bool sure, string name, string dist)
        => sure || string.IsNullOrEmpty(by) ? $"폭발: {LitBy(by)} 터뜨린 폭발성 벽 {name}{dist}에 휘말림"
            : $"폭발: 누가 쳤는지 확실치 않은 폭발성 벽 {name}{dist}에 휘말림(불붙을 때 곁에 {LitBy(by)} 있었음)";
    public static string DetonatedShort(string by, bool sure) => sure || string.IsNullOrEmpty(by) ? $"{LitBy(by)} 터뜨림" : $"곁에 {LitBy(by)} 있었음";

    private static string KindKo(string kind) => kind == "explosion" ? "폭발" : kind == "enemy" ? "적" : kind == "floor" ? "위험 바닥" : kind == "dot" ? "지속 피해 상태" : kind == "projectile" ? "투사체" : kind == "hunger" ? "배고픔" : Unknown;

    private static string What(HurtHit h)
    {
        string dist = h.Dist >= 0f ? $" {h.Dist.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}칸" : "";
        switch (h.Kind)
        {
            case "explosion":
                return h.Src == "detonated" ? DetonatedText(h.By, h.BySure, h.Name, dist)
                    : h.Src == "mined" ? $"폭발: 방금 내가 캔 폭발성 벽 {h.Name}{dist}"
                    : h.Src == "wall_gone" ? $"폭발: 가까이 있던 폭발성 벽 {h.Name}{dist}이(가) 터짐"
                    : $"폭발: 가까운 폭발 {h.Name}{dist}";
            case "enemy": return h.Src == "game_attacker" ? $"적 {h.Name}의 공격(게임 피해 기록{(dist != "" ? "," + dist : "")})" : h.Src == "ranged_shot" ? $"적 {h.Name}의 원거리 공격(나를 노림{(dist != "" ? "," + dist : "")}, 가까운 투사체로 추정)" : $"적 {h.Name}의 공격(나를 노림{(dist != "" ? "," + dist : "")})";
            case "floor": return h.Src == "damage_floor_near" ? $"위험 바닥 {h.Name}(인접)" : $"위험 바닥 {h.Name}";
            case "dot": return $"지속 피해 상태 {h.Name}";
            case "projectile": return $"투사체 {h.Name}(보이지 않는 곳에서 쏜 것일 수 있음)";
            case "hunger": return "배고픔 0(최대 체력·공격력 약 25% 감소 상태)";
            default: return h.Src == "read_failed" ? $"{Unknown}(체력이 줄 때 주변을 읽지 못함)" : $"{Unknown}(체력이 줄 때 폭발 흔적·나를 노리는 가까운 적·지속 피해 상태·가까운 투사체 모두 없었음)";
        }
    }

    // The cause on a down record. seenEnemies = the enemies of the last sample ("이름 거리 hp체력, …", "" none): they
    // are what was in view, said after the cause and never as the cause. No ';' in it (the deaths.log line splits on it).
    // nearFoe (NearFoe): said between the two, apart from both.
    public static string Sentence(System.Collections.Generic.IList<HurtHit> hits, float now, string seenEnemies, int hunger, string nearFoe = "")
        => Sentence(hits, now, seenEnemies, hunger, nearFoe, null);

    public static string Sentence(System.Collections.Generic.IList<HurtHit> hits, float now, string seenEnemies, int hunger, string nearFoe, System.Collections.Generic.IList<DownBy> precomputedBy)
    {
        var l = Recent(hits, now);
        string seen = string.IsNullOrEmpty(seenEnemies) ? "보이는 적 없음" : $"쓰러질 때 보이던 적(원인이라는 뜻 아님): {seenEnemies}";
        if (!string.IsNullOrEmpty(nearFoe)) seen = $"가까이 있던 적(때렸는지는 모름): {nearFoe} / {seen}";
        if (l.Count == 0)
            return $"{(hunger == 0 ? "배고픔 0(최대 체력·공격력 약 25% 감소 상태)" : $"{Unknown}(체력이 준 순간을 보지 못함)")} / {seen}".Replace(';', ',');
        var last = l[l.Count - 1];
        var sb = new System.Text.StringBuilder(What(last));
        sb.Append(l.Count == 1 ? $" — 한 번에 피해 {last.Dmg}(체력 {last.HpBefore} → 0)" : $" — 마지막 피해 {last.Dmg}(체력 {last.HpBefore} → 0)");
        if (l.Count > 1)
        {
            var by = precomputedBy != null && precomputedBy.Count > 0 ? precomputedBy : By(l, now);
            var parts = new System.Collections.Generic.List<string>();
            foreach (var b in by) parts.Add($"{(b.Kind == "unknown" ? Unknown : b.Kind == "enemy" || b.Kind == "explosion" || b.Kind == "floor" ? b.Name : KindKo(b.Kind) + " " + b.Name)}{(b.Src == "detonated" ? $"({DetonatedShort(b.By, b.BySure)})" : "")} {b.Dmg}({b.N}번)");
            sb.Append($", 최근 {System.Math.Max(1, (int)System.Math.Ceiling(now - l[0].T))}초 동안 받은 피해: {string.Join(", ", parts)}");
        }
        sb.Append(" / ").Append(seen);
        return sb.ToString().Replace(';', ',');
    }

    // d.by of the down event
    public static string ByJson(System.Collections.Generic.IList<DownBy> by, System.Func<string, string> s)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (by != null) foreach (var b in by) parts.Add($"{{\"kind\":{s(b.Kind)},\"name\":{s(b.Name)},\"dmg\":{b.Dmg},\"n\":{b.N},\"src\":{s(b.Src)}{(b.Src == "detonated" ? ",\"lit_by\":" + s(string.IsNullOrEmpty(b.By) ? "누군가" : b.By) + ",\"lit_how\":" + s(string.IsNullOrEmpty(b.By) ? "unknown" : b.BySure ? "hit" : "near") : "")}}}");
        return "[" + string.Join(",", parts) + "]";
    }

    // ---- the deaths.log line (AIVitals writes it; RecentDowns / DownsNear read it back)
    // "by: [explosion:WallNaturalExplosiveBlock 91x1, enemy:Caveling 30x2]" — names have no space, ',' or ']'
    // near (NearFoe): "by: […]; near: Caveling"
    public static string ByLog(System.Collections.Generic.IList<DownBy> by, string near = "")
    {
        var parts = new System.Collections.Generic.List<string>();
        if (by != null) foreach (var b in by) parts.Add($"{b.Kind}:{b.Name.Replace(' ', '_').Replace(',', '_').Replace(']', '_').Replace(';', '_')} {b.Dmg}x{b.N}");
        return "by: [" + string.Join(", ", parts) + "]" + (string.IsNullOrEmpty(near) ? "" : "; near: " + near.Replace(' ', '_').Replace(';', '_'));
    }
    // No combat round is open: the round line will not tell a down now (openFight: the fight whose round is owed, -1 none).
    public static bool OutsideRound(int openFight, bool roundSaid) => openFight < 0 || roundSaid;
    // the log line of such a down: the fields of the round line, what took the health, where
    public static string OutsideLine(System.Collections.Generic.IList<DownBy> by, string downBy, int downBoss, float x, float z)
        => $"COMBAT-SCRIPT down-outside downByBoss={downBoss} downBy={downBy} by={ByLog(by).Substring(4)} at=({x.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)},{z.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)})";
    private static readonly System.Text.RegularExpressions.Regex LineRx = new System.Text.RegularExpressions.Regex(@"^(\S+ \S+) DOWN #\d+ at \(([-\d.]+),([-\d.]+)\).*?cause: (.*?)(?:; running skill: |$)");
    public const int CauseMax = 240;

    public static bool TryParseRawLine(string line, out string wall, out string spotX, out string spotZ, out string cause)
    {
        var m = LineRx.Match(line ?? "");
        if (!m.Success) { wall = ""; spotX = ""; spotZ = ""; cause = ""; return false; }
        wall = m.Groups[1].Value;
        spotX = m.Groups[2].Value;
        spotZ = m.Groups[3].Value;
        cause = m.Groups[4].Value;
        return true;
    }

    public static string ReportLine(string line)
    {
        if (!TryParseRawLine(line, out string wall, out string sx, out string sz, out string c)) return null;
        if (c.Length > CauseMax) c = c.Substring(0, CauseMax) + "…";
        return $"{wall} ({sx},{sz}) {c}";
    }
    // The enemy kinds one deaths.log line counts a down for (AIVitals.DownsNear). A line with "by: […]" (from
    // 2026-11-11 on): the enemies among its causes, none when an explosion or a condition did it; with none among them
    // and a "near: X" (검수 1-2: nothing explained the down, X alone stood within reach), X. An older line: the first
    // enemy last seen, as before.
    public static System.Collections.Generic.List<string> LineEnemies(string line)
    {
        var res = new System.Collections.Generic.List<string>();
        var by = System.Text.RegularExpressions.Regex.Match(line ?? "", @"; by: \[(.*?)\];(?: near: (\w+);)? cause: ");
        if (by.Success)
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(by.Groups[1].Value, @"(?:^|, )enemy:(\w+) "))
                if (!res.Contains(m.Groups[1].Value)) res.Add(m.Groups[1].Value);
            if (res.Count == 0 && by.Groups[2].Success) res.Add(by.Groups[2].Value);
            return res;
        }
        var old = System.Text.RegularExpressions.Regex.Match(line ?? "", @"마지막으로 본 적: (\w+)");
        if (old.Success) res.Add(old.Groups[1].Value);
        return res;
    }
}

// Confirmed target-side tool-short wall seal produced by path verification.
public readonly struct ToolShortSealInfo
{
    public readonly bool Confirmed;
    public readonly int NeedDamage;
    public readonly int TestedDamage;
    public readonly (int x, int y)[] BlockTiles;

    public ToolShortSealInfo(bool confirmed, int needDamage, int testedDamage, (int x, int y)[] blockTiles)
    {
        Confirmed = confirmed && needDamage > 0;
        NeedDamage = Confirmed ? needDamage : 0;
        TestedDamage = testedDamage;
        BlockTiles = Confirmed ? blockTiles : null;
    }
}
