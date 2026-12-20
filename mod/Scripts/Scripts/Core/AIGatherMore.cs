// AIGatherMore — 채집 이어 캐기 (2026-11-15, work/2026-11/2026-11-15-채집이어캐기/design.md, impl.md). Unity-free (core-tests GM).
//
// A gather step that reaches its count is not completed at once. While targets of the step's item or of a secondary goal
// (extra) are in view, or remembered at most NearCost tiles of way off, and the bag, health and food allow it, the gather
// script goes on mining them; the step is completed (AIGoals.EndGoal, as before) as soon as one stop condition holds:
//   bag     empty slots <= BagKeep, or no room left for the step's item and every extra item
//   heal    no healing food and health below HpLow;  hunger  hunger below HungerLow and no hunger food;  down  a down
//   slow    nothing gained for SlowSeconds;  fight  a fight that calls fight_end (end health below half or a down)
//   onehit  an enemy that downs in one hit near;  retreat  the script retreated (the end waits for the retreat)
//   none    no target left (a target only left out for a while is waited for up to NoTargetWait); hits: what is left needs
//           more than MaxHits hits (사용자 결정: 곡괭이 기준 8번) or more than the pick's durability
//   upper   the upper LLM gave step.count <= the progress (or step.stop);  maxs  a K3 step's max_s
// A measured gather step is eligible when there is no count ceiling or hand-rule end, including a host's /ai goal gather.
using System;
using System.Collections.Generic;
using System.Text;

public static class AIGatherMore
{
    public const int BagKeep = 1;                  // HEAD 결정 1: one empty slot is kept (= 손 규칙 Q2Bag)
    public const float HpLow = 0.5f;               // 사용자 결정 2: no healing food and health below 50 % stops it (= R1 FleeHpEnd, fight_end)
    public const int HungerLow = 25;               // below 25 the game lowers max health and damage (= R4 HungerEatStart)
    public const int MaxHits = 8;                  // 사용자 결정 1: a target needing more than 8 hits with its tool is left out
    public const float SlowSeconds = 30f;          // HEAD 결정 11: nothing gained this long stops it (= StallSeconds)
    public const float NearCost = 40f;             // HEAD 결정 5: a remembered target at most this way off (= Q1NearCost)
    public const float NoTargetWait = 10f;         // no target, but some left out for a while: wait this long for them
    public const float YieldTiles = 4f;            // a target this near another member still short of the same item is left to it
    public const float MarkSeconds = 10f;          // a member's mark (item, short, place) is read this long after it was written
    public const int MinOverCap = 20;
    public const int MaxOverCap = 100;

    public const string Bag = "bag", Heal = "heal", Hunger = "hunger", Down = "down", Slow = "slow", Fight = "fight", OneHit = "onehit",
        Retreat = "retreat", None = "none", Hits = "hits", Upper = "upper", MaxS = "maxs", Met = "met",   // met: reached with nothing gathered in the step (not gone on)
        WallBlock = "wall_block", OverCap = "over_cap", Offline = "offline";

    public static long OverCapFor(int count) => Math.Min(MaxOverCap, Math.Max(MinOverCap, count));

    // The report uses the reason when a measured gather step has a ceiling, a hand-rule end, or a wall block item.
    public static string OffWhy(bool gather, bool measured, int maxCount, int limits, string endWhy, bool wallBlock = false)
    {
        if (!gather || !measured) return "kind";
        if (maxCount >= 0 || limits > 0) return "max_count";
        if (!string.IsNullOrEmpty(endWhy)) return "hand_end";
        if (wallBlock) return WallBlock;
        return null;
    }
    // the report's step.more: on (going on past the count), ready (armed, the count not reached), off:<why>
    public static string Word(string offWhy, bool on) => offWhy != null ? "off:" + offWhy : on ? "on" : "ready";

    // ---- the stop conditions (one place; the brain fills the facts in AIGoals.CheckDone, the script's verdict in Done)
    public sealed class Facts
    {
        public int BagEmpty = -1;          // empty slots 0 .. MainEnd (-1 not read)
        public bool RoomNone;              // the step's item and every extra item: no room left (RootPull.RoomUnits 0)
        public int HealFood = -1, Hp, MaxHp, Hunger = -1, HungerFood = -1;   // -1 not read
        public bool Down, Fight, OneHit, Retreated, MaxS, Upper, UpperDown;
        public long Over, OverCap;
        public float SinceGain;            // seconds since the step's item or an extra item rose in the bag (a fight's time not counted)
        public string Done = "";           // the script's own verdict (none / hits / bag / slow)
    }
    public static string StopWhy(Facts f)
    {
        if (f == null) return null;
        if (f.Upper) return Upper;
        if (f.UpperDown) return Offline;
        if (f.Down) return Down;
        if (f.Fight) return Fight;
        if (f.Retreated) return Retreat;
        if (f.OneHit) return OneHit;
        if (f.HealFood == 0 && f.MaxHp > 0 && f.Hp < HpLow * f.MaxHp) return Heal;
        if (f.Hunger >= 0 && f.Hunger < HungerLow && f.HungerFood == 0) return Hunger;
        if (f.BagEmpty >= 0 && f.BagEmpty <= BagKeep || f.RoomNone) return Bag;
        if (f.OverCap > 0 && f.Over >= f.OverCap) return OverCap;
        if (f.MaxS) return MaxS;
        if (f.SinceGain >= SlowSeconds) return Slow;
        if (!string.IsNullOrEmpty(f.Done)) return f.Done;
        return null;
    }
    public static string StopWords(string code, Facts f)
    {
        f = f ?? new Facts();
        switch (code)
        {
            case Bag: return f.RoomNone ? "단계 품목·보조 목표 품목이 더 들어갈 가방 자리가 없음" : $"가방 빈 칸 {f.BagEmpty}(남길 칸 {BagKeep})";
            case Heal: return $"회복 음식이 없고 체력 {f.Hp}/{f.MaxHp}(절반 아래)";
            case Hunger: return $"배고픔 {f.Hunger}(25 아래)이고 먹을 음식이 없음";
            case Down: return "쓰러짐";
            case Slow: return $"{SlowSeconds:F0}초 동안 더 얻은 것이 없음";
            case Fight: return "힘든 싸움이 있었음(끝 체력 절반 아래 또는 쓰러짐)";
            case OneHit: return "한 대에 쓰러뜨리는 적이 가까이 있음";
            case Retreat: return "위험해 물러남";
            case None: return $"캘 대상이 없음(보이는 것·가는 비용 {NearCost:F0}칸 안 기억한 것)";
            case Hits: return $"남은 대상이 타격 {MaxHits}번을 넘거나 캐는 도구 내구가 모자라 뺌";
            case Upper: return "위쪽이 수량을 진행 이하로 줌";
            case MaxS: return "제작이 기다리는 단계의 시간 상한(max_s)";
            case OverCap: return $"목표 초과 상한({f.OverCap}개)에 닿음";
            case Offline: return "위쪽 LLM(브리지) 연결이 끊겨 이어 캐기를 멈춤";
        }
        return code ?? "";
    }

    // 끊지 않음: a stop waits through a fight (CheckDone does) and while the script's retreat or eating runs (StepScriptState.CatRetreat / CatEat)
    public static bool HoldEnd(bool inCombat, string commitCat, bool running)
        => inCombat || running && (commitCat == "retreat" || commitCat == "eat");

    // One target left out of the keep-going (null: taken): no room for its item, inside a shared base / this member's base,
    // left to another member still short of it, more than MaxHits hits with its tool (hits -1: not read — not left out), or
    // a pick with no remaining durability (pickDur == 0) or swung more times than its durability (usesPick: mine · dig · root; pickDur -1: not read)
    public static string TargetOut(int hits, int pickDur, bool usesPick, bool inBase, bool yields, bool noRoom)
    {
        if (noRoom) return "room";
        if (inBase) return "base";
        if (yields) return "yield";
        if (hits > MaxHits) return "hits";
        if (usesPick && pickDur >= 0 && (pickDur == 0 || hits > pickDur)) return "pick";
        return null;
    }

    // ---- words for the upper LLM and the log
    // no number but the count in it: RefreshCompletion tells every change of it (ObserveExecution), so it changes only with the state
    public static string Observation(string what, int count)
        => $"{what} 목표 수 {count}에 닿았고 프로그램이 이어 캐는 중(얼마나 더 캤는지는 step.over): 보이거나 가까이 기억한 대상이 있고 가방·체력·회복 음식이 넉넉함. 멈출 조건(가방·생존·적·느림·대상 없음)이 생기면 프로그램이 이 단계를 완료함.";
    public static string EndDetail(string what, long progress, int count, string code, Facts f)
    {
        long over = Math.Max(0L, progress - count);
        string words = StopWords(code, f);
        return over > 0 ? $"{what} ({progress}/{count}). 목표 수 {count}에 닿은 뒤 {over}개 더 캠 — 멈춘 까닭: {words}. 프로그램이 이 단계를 완료함"
                        : $"{what} ({progress}/{count}). 목표 수 {count}에 닿음, 더 캐지 않음 — 까닭: {words}. 프로그램이 이 단계를 완료함";
    }
    public static string OnLine(string item, int count, long progress) => $"GOAL more on: item={item} count={count} have={progress}";
    public static string StopLine(string item, int count, long progress, string code, string words) => $"GOAL more stop: item={item} count={count} have={progress} over={Math.Max(0L, progress - count)} stop={code} why='{words}'";
    public static string MetLine(string item, int count, long progress) => $"GOAL more skip: item={item} count={count} have={progress} (met with nothing gathered in this step: completed as before)";
    public static string ReadyLine(string item, int count, long progress) => $"GOAL more ready: item={item} count={count} have={progress} (the upper LLM raised the count over the progress)";

    // ---- 4.3 another member still short of the same item: its mark (written by each member's gather wiring)
    public struct Mark { public string Item; public bool Short; public float X, Y, At; }
    static readonly Dictionary<string, Mark> _marks = new Dictionary<string, Mark>(StringComparer.Ordinal);
    public static void SetMark(string member, string item, bool shortOfCount, float x, float y, float at) => _marks[member ?? ""] = new Mark { Item = item ?? "", Short = shortOfCount, X = x, Y = y, At = at };
    public static void ClearMarks() => _marks.Clear();
    public static bool Yields(string me, ICollection<string> items, float tx, float ty, float now)
    {
        if (items == null || items.Count == 0) return false;
        foreach (var kv in _marks)
        {
            if (kv.Key == (me ?? "")) continue;
            var m = kv.Value;
            if (!m.Short || now - m.At > MarkSeconds || now < m.At || !items.Contains(m.Item)) continue;
            if (Math.Max(Math.Abs(m.X - tx), Math.Abs(m.Y - ty)) <= YieldTiles) return true;
        }
        return false;
    }
}

// One member's keep-going of one step (the brain keeps one per member, made again when the goal revision changes)
public sealed class GatherMoreRun
{
    public int Rev = -1;
    public bool On, Upper, Fight, OneHit, Retreated;
    public float At = -1f, LastGainAt = -1f, LastCheckAt = -1f;
    public int CountAt, DownsAt;
    public long Gain = -1;                 // the most of the step's item + the extra items seen (a rise is a gain)
    public string Done = "", StopCode;     // the script's verdict; the code the step stopped with (null: not stopped)
    public long Over;                      // progress − count when it stopped (recent_ended.over)

    // the gain clock (a stretch with no check, a fight, does not count on it)
    public void Tick(long gainNow, float now, float gapMax = 2f)
    {
        if (LastCheckAt >= 0f && now - LastCheckAt > gapMax && LastGainAt >= 0f) LastGainAt += now - LastCheckAt;
        LastCheckAt = now;
        if (gainNow > Gain) { Gain = gainNow; LastGainAt = now; }
    }
}
