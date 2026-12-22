// AISmeltRules — auto processing (smelting) at ProcessResources stations: Furnace, SmelterKiln, GlassSmelter and the like
// (2026-11-08 목표계층 작업 7, work/2026-11/2026-11-08-목표계층-선택지정리/smelting.md, session 코어키퍼-AI-캐릭터;
// 2026-11-09 공용 자원 반영, same file). Unity-free (core-tests SM); the game reads and moves are in AISmelt.cs.
//
// Game rules (decompile, craft-diagnosis.md): a ProcessResources station is a process auto crafter. Nobody presses a
// craft button: the automation timer looks at the station's own inventory (slot 0 = the input, CraftingCD.outputSlotIndex
// = the output) and, while a recipe's material is there and the output is empty or holds the same stackable result under
// 9999, crafts one result per ObjectInfo.craftingTime, taking the material when the piece is done.
//
// Putting (2026-11-09 사용자 결정 "상자에서 꺼내다 쓰게 해… 용광로에 해당 버튼이 있어"): the AI presses the game's own
// recipe button, CraftAction.ActivateRecipeSlot (ProcessResourcesCraftingUI.ActivateRecipeSlot -> server
// InventoryUtility.ActivateRecipeSlot :3063). For a one-material recipe, when the presser's inventory plus the chests near
// the station hold one result's worth, it moves one result's worth (x10 with mod1) into slot 0 from the presser's inventory
// first, then from up to 20 chests (any InventoryAutoTransferEnabledCD entity) within 10 tiles of the station, nearest first
// (InventoryUpdateSystem.ProcessCraftingJob :425-431 -> GetNearbyChestsForCraftingByDistance -> GetNearbyChestsByDistance
// (10f, 20); FindAndMoveTo :2766). Before that it moves a different input material and a different output result out with
// MoveAllToOrDrop(…, playerEntity, 0, -1, …) (:3088, :3094); with end index -1 the two "into the player" loops (:3218, :3229)
// never run, so read as decompiled the thing is dropped on the floor at the presser (DropItem :3242) whatever room the bag has (추정 —
// 실게임 확인 필요). So the AI never presses while the input holds another material or the output another result: it takes
// such an output (or an input leftover that makes nothing) into its bag first with a normal move, and waits out another
// material that is still processing.
//
// Base resources are shared (2026-11-09 사용자 결정 "기지 자원은 공용으로 쓸거야"): the AI tops up the same material
// whoever put it, and takes results out whoever put the material. The only record kept per station is what this
// character put last (SmeltLoad), for the smelt_ready call and the report words; it limits nothing.
//
// Goal form (the upper LLM): {"do":"smelt","mode":"put","item":<result>,"count":N,"where":"station:<ID>@x,y"} puts the
// material of N results; {"do":"smelt","mode":"take","item":<result>,"count":N,"where":...} takes results out (item and
// count optional). where may be left out: the nearest known station with that recipe (put) / with that result out or
// coming (take). put is measured by the material confirmed in the input slot, take by the bag's increase, or (no count) by
// nothing of that result left in the output and nothing more coming from the input.
using System;
using System.Collections.Generic;
using System.Globalization;

public sealed class SmeltRecipe
{
    public string Output = "", Input = "";
    public int PerOutput = 1;     // material units per result
    public float Seconds;         // seconds per result (ObjectInfo.craftingTime / the recipe's override)
    public SmeltRecipe() { }
    public SmeltRecipe(string output, string input, int per, float seconds) { Output = output; Input = input; PerOutput = Math.Max(1, per); Seconds = seconds; }
}

public enum SmeltUnsupportedKind { Tag, Yield }

// Why a station's recipe is not smelted here: a tag recipe (the material tag, and the material the button shows), or one that
// yields more than one result per piece (the recipe amount and the item's initial amount).
public sealed class SmeltUnsupported
{
    public SmeltUnsupportedKind Kind;
    public string Tag = "", Material = "";
    public int Amount, InitialAmount;

    public string Text => Kind == SmeltUnsupportedKind.Tag
        ? $"태그 레시피(재료 태그 {Tag}) — 게임 표시·레시피 버튼은 {Material}을(를) 쓰지만 자동 가공은 그 태그의 물건 1개×레시피 수량을 소비하므로 재료·양을 맞게 말할 수 없어 지원하지 않음"
        : $"한 번에 {Math.Max(1, InitialAmount) * Math.Max(1, Amount)}개가 나오는 레시피(레시피 수량 {Amount}, 기본 수량 {InitialAmount}) — 개당 시간·개수 계산이 맞지 않아 지원하지 않음";

    public SmeltUnsupported Copy() => new SmeltUnsupported { Kind = Kind, Tag = Tag, Material = Material, Amount = Amount, InitialAmount = InitialAmount };
}

// One station as observed now (Visible) or last observed.
public sealed class SmeltView
{
    public string Key = "";        // station:Furnace@3,0
    public string Station = "";    // Furnace
    public string InputItem = ""; public int InputN;
    public string OutputItem = ""; public int OutputN;
    public float TimerLeft = -1f;  // seconds left on the piece being made, -1 none / unknown
    public long SeenUnix; public bool Visible;
    public long SeenMs;            // 공용 게시 틈 (fix.md 제안 2): the same look in ms — the board keeps the newer of two looks within one second
    public SmeltView Copy() => (SmeltView)MemberwiseClone();
}

// 공용생활 실기 1판 D6 (seg-k-sp-l2c t=802.9 / 803.5): the last piece's material left the input about 0.6 s before the piece
// showed in the output — in between the input made nothing and the output had nothing, so the take judged 'nothing more comes'
// (Done, 1 short) and C5 put the same take back at once. One per member and running take: what left the input since the last
// consistent look and is neither in the output nor received yet is a piece still in process — counted as coming for GraceMs.
public sealed class SmeltComingGrace
{
    public const long GraceMs = 2000;   // 추정: the live gap was about 0.6 s
    // 공용 게시 틈 (2026-11-14, D6 몫): K1 실기 결함 3's hold for the piece's own time (4d57f512 HoldFor: seconds × 1.25 + GraceMs, copper
    // 10.75 s) is taken back to GraceMs. Its premise — the last ore leaves the input when its piece STARTS — is not what the logs show: the
    // last wait of each of its own runs said the ore still in the input with its timer (k1-putback t=728.6 'CopperOre … 남은 약 2초', the end
    // 730.4; k1d 954.4 '4초' → 957.8; k1e 2178.4 '6초' → 2183.8; base14 k1a 1950.7 '5초' → 1955.8; sl-k1 2930.1 '3초' → 2932.6 — the wait's
    // seconds are AISmeltRules.Remaining, 0 unless the input holds the material), and each end fell on the piece's end: the bar came out
    // between two publishes (꺼내기 이른 끝 fix.md, SmeltTakeFresh). The long hold only kept a piece another took out unseen 'coming' for
    // 10.75 s. A piece's material leaves the input when it is done (the decompile, this file's head); the D6 gap (0.6 s) is what GraceMs holds.
    private string _key; private int _n, _out, _got, _mine, _last; private long _at = long.MinValue, _hold = GraceMs;
    private int Raw(string key, int coming, int outN, int got, long nowMs, long holdMs, out long hold, out long at)
    {
        hold = Math.Max(GraceMs, holdMs);
        at = _at;
        if (key != _key) return 0;
        int transit = Math.Max(0, Math.Max(0, _n - coming) - Math.Max(0, outN + got - _out - _got));   // what left the input less what reached the output or the bag
        if (transit > 0)
        {
            if (at == long.MinValue) at = nowMs;
            if (nowMs - at <= hold) return transit;
        }
        return 0;
    }

    // key: the station and result of the take; coming: what the input still makes now (Coming); outN: the result in the output
    // now; got: what the step received; holdMs: how long a piece may be in process (GraceMs at least; the game passes none).
    // Returns the pieces in process (0 when the look agrees with the last one).
    public int Transit(string key, int coming, int outN, int got, long nowMs, long holdMs = GraceMs)
    {
        key = key ?? ""; coming = Math.Max(0, coming); outN = Math.Max(0, outN);
        int transit = Raw(key, coming, outN, got, nowMs, holdMs, out long hold, out long at);
        _hold = hold;
        if (key != _key) { _key = key; _n = coming; _out = outN; _got = got; _mine = 0; _at = long.MinValue; return 0; }
        if (transit > 0) { _at = at; _last = transit; return transit; }
        _n = coming; _out = outN; _got = got; _at = long.MinValue; _last = 0;
        return 0;
    }
    // Non-mutating transit peek matching Transit without updating baseline or hold timer fields.
    public int PeekTransit(string key, int coming, int outN, int got, long nowMs, long holdMs = GraceMs)
        => Raw(key ?? "", Math.Max(0, coming), Math.Max(0, outN), got, nowMs, holdMs, out _, out _);
    // what of the pieces in process is mine: no more than what was coming for me at the last consistent look
    public void NoteMine(int comingMine, int transit) { if (transit <= 0) _mine = Math.Max(0, comingMine); }
    public int MineInTransit(int transit) => Math.Min(Math.Max(0, transit), _mine);
    // a piece of this take is in process now (the wait beside the station still stands)
    public bool Holding(string key, long nowMs) => key == _key && _at != long.MinValue && nowMs - _at <= _hold;
    // 공용 게시 틈 (검수 1 R1): the pieces in process at the last Transit while they are held (0 otherwise) — the put share a publish
    // makes counts them as still to come, so a publish in the D6 gap (the last ore gone, the bar not shown yet) keeps the share
    public int InProcess(string key, long nowMs) => Holding(key, nowMs) ? _last : 0;
}

// 꺼내기 이른 끝 (base14 실기 k1a t=1955.8 11/12, sl-k1 t=2932.6 3/4; the same form as k1-putback t=730.4, 2026-11-14
// work/2026-11/2026-11-14-꺼내기이른끝/fix.md): a take reads the station now (InView, every check) but the shares at it by the last
// publish (AIShare.Tick: on a plan change or every RepublishSeconds) — my backed share there (Count, Now) and the board's output. The
// last ore stays in the input until its piece is done (the last wait said 'CopperOre 1, 5 s left'); when that piece came out between
// two publishes the look had it in the output and nothing in the input while the published share still had it coming (Now 0): left out
// of the pool as a backed share, not mine now (MyNow 0) and not coming (input 0) — takeable 0, coming 0, and the step ended one short
// at the very moment the bar came out. The shares at this station are brought to the look now before they are used.
public struct SmeltTakeMine { public int Takeable, ComingMine, MyNow, MyComing, OthersNow, OthersComing, UsableNow; public bool Moved; }
public static class SmeltTakeFresh
{
    // The backed shares at the station re-split by the look now: each member's still to come no more than comes there now (comingAll: the
    // input's pieces and the piece in process), and only what no longer fits in it moves to now — each published Now stays as it was, no
    // more than the output holds. 검수 review-2: each side is cut by comingAll alone — the others' coming does not take the input's room
    // first (1+2 at phases 0.0/1.2: Claude's stale 'coming 1' took the only input piece, Grok's own coming went to 0 → Done 1/2); what
    // moves to now is then the sure lower bound (more than the whole input), so mine now is never larger than before. A bar of no
    // known owner is nobody's now (the pool's bound only) until the next publish. 검수 R1 (review.md): the first form gave the output to the others first
    // and cut my published Now to what was left — two members backing one station (each publishes Now = min(left, out), so both often
    // hold the same bar) lost my share (A: my bar out, Grok's 2 in → takeable 0, coming 0, Empty; B: 4+4 → Done 2/4). An other's Now is
    // never counted mine (TakeableMine leaves it out of the free part); totals never grow.
    public static void Resplit(int outN, int comingAll, ref int myNow, ref int myComing, ref int othersNow, ref int othersComing)
    {
        outN = Math.Max(0, outN); comingAll = Math.Max(0, comingAll);
        int oc = Math.Min(Math.Max(0, othersComing), comingAll);
        othersNow = Math.Min(outN, Math.Max(0, othersNow) + Math.Max(0, othersComing) - oc);
        othersComing = oc;
        int mc = Math.Min(Math.Max(0, myComing), comingAll);
        myNow = Math.Min(outN, Math.Max(0, myNow) + Math.Max(0, myComing) - mc);
        myComing = mc;
    }
    // The pool now with the board's output of this station brought to the look now (outBoard: the board's, -1 when the board does not
    // hold it): what came out since joins the pool now unless it is a backed share (backedNowShift: the backed now after Resplit less
    // before); never above the pool with what is coming.
    public static int UsableNow(int usableNow, int usableWithComing, int outNow, int outBoard, int backedNowShift)
        => outBoard < 0 ? Math.Max(0, usableNow) : Math.Max(0, Math.Min(Math.Max(0, usableWithComing), usableNow + (Math.Max(0, outNow) - outBoard) - backedNowShift));
    // What this member may take now / will be able to take at the station (AIShareClaims.TakeableMine / ComingMine) on the shares
    // brought to the look now. comingInput: the input's pieces now; transit: the piece in process (SmeltComingGrace, added by the
    // caller as MineInTransit — here it only keeps a backed share coming).
    // myNowPublished (공용 게시 틈 검수 1 G2): my Now as my last publish has it — what the pool (usableNow) already left out; -1: myNow is that
    // one. AIShare.BackedAt hands myNow as my record and my look say it now (AIShareClaims.MineFresh), so the pool's shift is taken from the
    // published one.
    // othersNowPublished (공용 용광로 순서 4-5, SORD-FRESH): the others' Now there as their last publishes have it — the pool left those out;
    // -1: othersNow is that one (smeltorder.off). With the order book the others' shares are read now (Allocate), not published.
    public static SmeltTakeMine Of(int outN, int comingInput, int transit, int myNow, int myComing, int othersNow, int othersComing, int usableNow, int usableWithComing, int outBoard, int myNowPublished = -1, int othersNowPublished = -1)
    {
        int myPub = myNowPublished >= 0 ? myNowPublished : myNow;
        int othPub = othersNowPublished >= 0 ? othersNowPublished : othersNow;
        int before = outBoard < 0 ? Math.Max(0, myPub) + Math.Max(0, othPub) : Math.Min(Math.Max(0, myPub), outBoard) + Math.Min(Math.Max(0, othPub), outBoard);
        int mn = myNow, mc = myComing, on = othersNow, oc = othersComing;
        Resplit(outN, Math.Max(0, comingInput) + Math.Max(0, transit), ref mn, ref mc, ref on, ref oc);
        int un = UsableNow(usableNow, usableWithComing, outN, outBoard, mn + on - before);
        return new SmeltTakeMine
        {
            MyNow = mn, MyComing = mc, OthersNow = on, OthersComing = oc, UsableNow = un,
            Takeable = AIShareClaims.TakeableMine(outN, on, un, mn),
            ComingMine = AIShareClaims.ComingMine(Math.Max(0, comingInput), un, usableWithComing, mc, oc),
            Moved = mn != Math.Max(0, myNow) || mc != Math.Max(0, myComing) || on != Math.Max(0, othersNow) || oc != Math.Max(0, othersComing) || un != Math.Max(0, usableNow),
        };
    }
}

// What this character put into one station (shared base: it limits nothing): the smelt_ready call and the report words.
public sealed class SmeltLoad
{
    public string Key = "", Output = "", Input = "";
    public int PerOutput = 1; public float Seconds;
    public int Expected;      // results' worth this character put since the record began
    public long PutUnix, ReadyUnix;   // last put; when the input is expected empty of that material
    public bool Alerted;      // smelt_ready was called for this put (kept in memory.json, 검수 작은 것 6)
    // 공용생활 1-3-3 ① (커밋 6): results this character took out of this station since the record began — its backed share is
    // min(Expected − Taken, out + still to come). Not saved (after a reload the bound by what the station holds is enough).
    public int Taken;
}

// What the material now in a station's input makes there, read as the game's CanCraft does (InventoryUtility.cs:1640-1700)
// over every recipe of the station, also those smelt does not handle (검수 고칠 것 1: "smelt가 지원하지 않음" is not "이
// 시설이 가공하지 않음"). Null when no recipe of the station takes the material.
public sealed class SmeltInputUse
{
    public string Output = "";    // the result it makes
    public bool Enough;           // CanCraft's material check holds: one piece's worth (a tag recipe: one item with the tag)
    public string Unsupported;    // null: a smelt recipe; else why smelt does not handle that recipe (the station still processes it)
}

// Whether a station in view is getting on (검수 고칠 것 2): the input / output it holds and its timer, and when they last
// moved. Watched only while in view; a station that comes back into view starts a new watch.
public sealed class SmeltWatch
{
    public string Sig = ""; public float Timer = -1f;
    public long LastSeenUnix, LastProgressUnix;
}

// 공용생활 (design.md 2-5): how a take step ends — not yet, done, or empty-handed (nothing here for me, nothing received).
public enum TakeEnd { NotYet, Done, Empty }

public static class AISmeltRules
{
    public const string Trigger = "smelt_ready";
    public const int OutputCap = 9999;
    public const int WaitMax = 10;    // seconds one "wait beside the station" choice stands
    public const int Mod1 = 10;       // the recipe button with mod1 moves ten results' worth
    public const int PressResultsMax = 100;   // results one put choice presses for (at most 10 x10 presses + 9 x1)
    public const float ChestRange = 10f;      // the server's nearby chests for the button (GetNearbyChestsByDistance 10f, 20)

    // ---- goal form
    public static string Check(PlanStep s)
    {
        string mode = AILifeGoalForm.Text(s.Mode), item = AILifeGoalForm.Text(s.Item), where = AILifeGoalForm.Text(s.Where);
        if (mode == AILifeGoalForm.InvalidSelector || AILifeGoalForm.Text(s.Second) == AILifeGoalForm.InvalidSelector) return "mode는 문자열이어야 함";
        if (mode != "put" && mode != "take") return "smelt mode는 put(넣기) 또는 take(꺼내기)";
        if (AILifeGoalForm.Text(s.Second) != null) return "smelt는 second를 받지 않음";
        if (s.Keep >= 0 || s.Slot >= 0) return "smelt는 keep/slot을 받지 않음";
        if (s.Count == -2 || s.Count == 0 || s.Count < -1) return "smelt count는 지정하면 양의 정수";
        if (mode == "put" && item == null) return "smelt put에는 item(만들 결과물, 예 CopperBar) 필요";
        if (mode == "put" && s.Count < 1) return "smelt put에는 count(결과물 몇 개분의 재료를 넣을지) 필요";
        if (where != null && !AILifeGoalForm.Facility(where, "station")) return "smelt where는 station:<ID>@x,y(생략하면 가까운 알맞은 시설)";
        return null;
    }

    // The answer to a craft goal for an auto processed result, with the form to use instead.
    public static string CraftRejected(string item, string station, string stationKey)
    {
        string where = string.IsNullOrEmpty(stationKey) ? "" : $",\"where\":\"{stationKey}\"";
        return $"{item}은(는) {(string.IsNullOrEmpty(station) ? "자동 가공 시설" : station + "(자동 가공 시설)")}에서 재료를 넣어 두면 시간이 지나 나오는 품목이라 craft로 만들지 않음. "
            + $"대신 {{\"do\":\"smelt\",\"mode\":\"put\",\"item\":\"{item}\",\"count\":N{where}}}로 넣고, 다른 단계를 하거나 곁에서 기다린 뒤 {{\"do\":\"smelt\",\"mode\":\"take\",\"item\":\"{item}\"{where}}}로 꺼낸다";
    }

    // station:<ID>@x,y -> x, y
    public static bool TryStationTile(string key, out int x, out int y)
    {
        x = y = 0;
        if (!AILifeGoalForm.Facility(key, "station")) return false;
        var p = key.Substring(key.IndexOf('@') + 1).Split(',');
        return int.TryParse(p[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out x) && int.TryParse(p[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out y);
    }

    // ---- time
    public static int Pending(int inputN, int per) => per <= 0 ? 0 : Math.Max(0, inputN) / per;
    // Seconds until the input's whole results are out: the piece on the timer, then one craftingTime per further result
    // (the material of a piece leaves the input when the piece is done).
    public static float Remaining(SmeltView v, SmeltRecipe r)
    {
        if (v == null || r == null || v.InputItem != r.Input) return 0f;
        int pending = Pending(v.InputN, r.PerOutput);
        if (pending <= 0) return 0f;
        return v.TimerLeft >= 0f ? v.TimerLeft + (pending - 1) * r.Seconds : pending * r.Seconds;
    }
    // A station out of view: what its last observation says now (the timer is assumed to have kept going).
    public static float RemainingNow(SmeltView v, SmeltRecipe r, long nowUnix)
    {
        float left = Remaining(v, r);
        if (v == null || v.Visible) return left;
        return Math.Max(0f, left - Math.Max(0L, nowUnix - v.SeenUnix));
    }
    // Results expected in the output now for a station out of view (last output + pieces finished since, clamped to OutputCap;
    // output-blocked stations do not advance past the observed output count).
    public static int OutputNow(SmeltView v, SmeltRecipe r, long nowUnix)
    {
        if (v == null) return 0;
        if (v.Visible || r == null || v.InputItem != r.Input || OutputBlockedWhy(v, r) != null) return v.OutputN;
        int pending = Pending(v.InputN, r.PerOutput);
        float left = RemainingNow(v, r, nowUnix);
        int notYet = r.Seconds <= 0f ? 0 : (int)Math.Ceiling(left / r.Seconds);
        int rawFinished = Math.Max(0, pending - Math.Min(pending, notYet));
        int finished = Math.Min(rawFinished, Math.Max(0, OutputCap - v.OutputN));
        return v.OutputN + finished;
    }
    // Results of r still to come out of the input (whoever put the material).
    public static int Coming(SmeltView v, SmeltRecipe r) => v != null && r != null && v.InputItem == r.Input ? Pending(v.InputN, r.PerOutput) : 0;

    // ---- what the input makes (CanCraft)
    // The use of a smelt recipe's material (null when the input holds something else).
    public static SmeltInputUse InputUse(SmeltView v, SmeltRecipe r)
        => v == null || r == null || v.InputN <= 0 || v.InputItem != r.Input ? null : new SmeltInputUse { Output = r.Output, Enough = Pending(v.InputN, r.PerOutput) > 0 };
    // The material makes nothing here: no recipe of the station takes it, or less than one piece's worth.
    public static bool Stuck(SmeltInputUse use) => use == null || !use.Enough;
    // The material would be processed but the output stops it (CanCraft :1648-1651): another result there, or the output full.
    public static bool OutputStops(SmeltView v, SmeltInputUse use)
        => v != null && use != null && use.Enough && v.OutputN > 0 && (v.OutputItem != use.Output || v.OutputN >= OutputCap);

    // ---- put (the game's recipe button)
    // What has to be taken out before the button may be pressed: "output" — another result (it also blocks the processing);
    // "input" — another material that makes nothing here (under one piece's worth, or no recipe of this station takes it,
    // read by CanCraft over all its recipes); null — nothing, or another material that is processing or would be once its
    // output is taken (then wait / take that output). use: what the material now in the input makes, null when nothing.
    public static string ClearFirst(SmeltView v, SmeltRecipe r, SmeltInputUse use)
    {
        if (v == null || r == null) return null;
        if (v.InputN > 0 && v.InputItem != r.Input) return Stuck(use) ? "input" : null;
        if (v.OutputN > 0 && v.OutputItem != r.Output) return "output";
        return null;
    }
    // Why the button may not be pressed for r now, null when it may.
    public static string PutBlock(SmeltView v, SmeltRecipe r, SmeltInputUse use)
    {
        if (v == null) return "시설 상태를 모름(가서 확인)";
        if (v.InputN > 0 && v.InputItem != r.Input)
            return Stuck(use)
                ? $"입력 칸에 가공되지 않는 다른 재료 {v.InputItem} {v.InputN}개 — 레시피 버튼은 그것을 빼내 바닥에 떨어뜨리므로 누르지 않고, 먼저 가방으로 꺼냄"
                : OutputStops(v, use)
                ? $"입력 칸의 다른 재료 {v.InputItem} {v.InputN}개는 출력이 막혀 멈춤 — 출력을 꺼내면 이어짐(출력 칸 {v.OutputItem} {v.OutputN}개{(v.OutputItem == use.Output ? $", 한도 {OutputCap}" : $"라 {use.Output}이(가) 나올 자리 없음")}; smelt take로 꺼낸 뒤 그 재료가 다 가공돼 입력 칸이 비면 넣음). 레시피 버튼은 입력 칸의 그 재료를 바닥에 떨어뜨리므로 누르지 않음"
                : $"입력 칸에 다른 재료 {v.InputItem} {v.InputN}개가 가공 중{(use.Unsupported != null ? $"({use.Output} 레시피 — smelt가 다루지 않는 레시피지만 시설은 가공함)" : "")} — 레시피 버튼은 그것을 빼내 바닥에 떨어뜨리므로 누르지 않음(끝나 입력 칸이 빈 뒤 넣거나 다른 시설을 씀)";
        if (v.OutputN > 0 && v.OutputItem != r.Output)
            return $"출력 칸에 다른 결과물 {v.OutputItem} {v.OutputN}개 — 가공이 막혀 있고 레시피 버튼은 그것을 바닥에 떨어뜨리므로, 먼저 가방으로 꺼냄(기지 공용 자원)";
        if (OutputRoom(v, r) <= 0) return $"출력 칸이 가득 참({v.OutputItem} {v.OutputN}개, 한도 {OutputCap}) — 더 넣어도 나오지 못함(먼저 smelt take)";
        return null;
    }
    // Results the output can still take beyond what the input already holds.
    public static int OutputRoom(SmeltView v, SmeltRecipe r)
        => Math.Max(0, OutputCap - (v.OutputItem == r.Output ? v.OutputN : 0) - (v.InputItem == r.Input ? Pending(v.InputN, r.PerOutput) : 0));
    // The input slot's room for r's material at a station out of view, by its last observation (검수 작은 것 9): another
    // material there takes no more (the button would drop it), the same one leaves the rest of the stack.
    public static int RememberedInputRoom(SmeltView v, SmeltRecipe r)
        => v == null || v.InputN <= 0 ? OutputCap : v.InputItem != r.Input ? 0 : Math.Max(0, OutputCap - v.InputN);
    public static int BoardInputRoom(BoardStation s, SmeltRecipe r)
        => s == null || !s.StateKnown || r == null ? -1 : s.InputN <= 0 ? OutputCap : s.InputItem != r.Input ? 0 : Math.Max(0, OutputCap - s.InputN);
    // Results to press for now: what the step still needs (rounded up to a whole result), what the bag and the nearby
    // chests hold, what the input slot takes and what the output can still hold; at most PressResultsMax per choice.
    public static int PutResults(long stepUnitsLeft, long available, int inputRoom, int outputRoomResults, int per)
    {
        per = Math.Max(1, per);
        if (stepUnitsLeft <= 0) return 0;
        long n = (stepUnitsLeft + per - 1) / per;
        n = Math.Min(n, available / per);
        n = Math.Min(n, Math.Max(0, inputRoom) / per);
        n = Math.Min(n, outputRoomResults);
        return (int)Math.Max(0, Math.Min(n, PressResultsMax));
    }
    // The presses for n results: x10 (mod1) presses first, then x1 presses (each one result's worth).
    public static int[] Presses(int results)
    {
        var l = new List<int>();
        for (int i = 0; i < results / Mod1; i++) l.Add(Mod1);
        for (int i = 0; i < results % Mod1; i++) l.Add(1);
        return l.ToArray();
    }
    // Material units one press moved in (검수 작은 것 2: the expected amount against what is observed): the input's increase
    // (pieces finished since counted back from the output's growth), or the decrease of the material in the presser's bag and
    // the chests near the station (where the button takes it from) when the output was emptied meanwhile; never more than
    // the press moves (want), whoever else adds the same ore.
    public static int PutObserved(int want, int per, int inBefore, int outBefore, int sourceBefore, int inNow, int outNow, int sourceNow)
    {
        int byInput = inNow - inBefore + Math.Max(0, outNow - outBefore) * Math.Max(1, per);
        int bySource = sourceBefore - sourceNow;
        return Math.Max(0, Math.Min(want, Math.Max(byInput, bySource)));
    }
    // Seconds a sent press / move not yet seen keeps further presses / moves at that station off (more than the skill's
    // own 6 s confirm wait): a skill cut before its check, or a check that missed, does not make a second press.
    public const int SentWindow = 10;

    // The record after a confirmed put of units (material in the input slot).
    public static void NotePut(SmeltLoad load, int units, long nowUnix, float remainingAfter)
    {
        load.Expected += Math.Max(0, units) / Math.Max(1, load.PerOutput);
        load.PutUnix = nowUnix;
        load.ReadyUnix = nowUnix + (long)Math.Ceiling(Math.Max(0f, remainingAfter));
        load.Alerted = false;
    }
    // The record is over when the station is seen with none of that material in the input and none of that result in the
    // output (all out and taken, by anyone).
    public static bool LoadOver(SmeltView v, SmeltLoad l)
        => v != null && v.Visible && l != null && !(v.InputItem == l.Input && Pending(v.InputN, l.PerOutput) > 0) && !(v.OutputItem == l.Output && v.OutputN > 0);
    // C5 상자 기억 결함 2 (base14b: the 5 lines of 'the record of … ended — seen with none of it' were all 'expected out already' — 4 with
    // taken ≥ expected, 1 an old record taken 0): the record ended while some of it should still come out — not all of mine taken yet
    // and its expected end still ahead. Only this is the suspicious 'empty station' look the diagnostic line is for.
    public static bool EndedEarly(SmeltLoad l, long nowUnix) => l != null && l.Taken < l.Expected && l.ReadyUnix > nowUnix;

    // ---- take (shared: whoever put the material)
    public static int TakeAmount(SmeltView v, string output, int stepLeft, int bagRoom)
    {
        if (v == null || string.IsNullOrEmpty(output) || v.OutputItem != output || v.OutputN <= 0) return 0;
        int n = v.OutputN;
        if (stepLeft > 0) n = Math.Min(n, stepLeft);
        return Math.Max(0, Math.Min(n, bagRoom));
    }

    // ---- a station that stopped (검수 고칠 것 2): material in the input, nothing moving
    public const float StallGraceMin = 5f;
    // Seconds without progress before a station with material is said to have stopped: one piece's time plus a margin (half a
    // piece, at least 5 s; a timer empty for a tick between pieces is well inside it).
    public static float StallAfter(float perPiece) => Math.Max(0f, perPiece) + Math.Max(StallGraceMin, Math.Max(0f, perPiece) * 0.5f);
    // One observation in view: the input / output changed or the timer moved is progress; a station back in view after more
    // than a few seconds starts afresh (out of view nothing was watched, and an unloaded station may not have run).
    public static void Watch(SmeltWatch w, SmeltView v, long nowUnix)
    {
        if (w == null || v == null) return;
        string sig = $"{v.InputItem}:{v.InputN}|{v.OutputItem}:{v.OutputN}";
        bool fresh = w.LastSeenUnix == 0 || nowUnix - w.LastSeenUnix > 3;
        bool timerMoves = v.TimerLeft >= 0f && (w.Timer < 0f || v.TimerLeft != w.Timer);
        if (fresh || sig != w.Sig || timerMoves) w.LastProgressUnix = nowUnix;
        w.Sig = sig; w.Timer = v.TimerLeft; w.LastSeenUnix = nowUnix;
    }
    // Seconds the station in view has shown no progress while r's material is in it (0 when nothing is coming).
    public static long StillFor(SmeltWatch w, SmeltView v, SmeltRecipe r, long nowUnix)
        => w == null || v == null || !v.Visible || Coming(v, r) <= 0 ? 0 : Math.Max(0, nowUnix - w.LastProgressUnix);
    public static bool Stalled(SmeltWatch w, SmeltView v, SmeltRecipe r, long nowUnix) => r != null && StillFor(w, v, r, nowUnix) > StallAfter(r.Seconds);
    public static string StallText(SmeltStallFact f)
    {
        if (f == null) return "";
        return $"{f.StationKey}이(가) 멈췄을 수 있음 — 전기·자동화 조건 확인(입력 {f.InputItem} {f.InputCount}개({f.OutputItem} {f.ComingCount}개분)가 {f.StillSeconds}초째 그대로, 1개 약 {Sec(f.PerPieceSeconds)}초; "
            + (f.TimerLeft < 0f ? "가공 타이머가 보이지 않음" : $"가공 타이머가 {Sec(f.TimerLeft)}초에서 멈춤") + "). 곁에서 기다려도 나오지 않을 수 있음 — 다른 단계로 바꾸거나 시설 상태를 확인";
    }
    public static string StallText(SmeltView v, SmeltRecipe r, long still)
        => StallText(SmeltStallFact.From(v, r, still));

    // ---- completion
    // put: the confirmed material reached count results' worth.
    public static bool PutDone(int confirmedUnits, int count, int per) => count > 0 && confirmedUnits >= (long)count * Math.Max(1, per);
    // take: count results received, or (seen now) none of that result left in the output and none more coming from the
    // input. Nothing there from the start ends the step too, with that said.
    // The old meaning (share.empty off): nothing there at all ends the step too. Kept as a wrapper of TakeOutcome with every
    // output and everything coming counted as takeable (no shares) and no walk need; an Empty outcome is Done here, with
    // the old words.
    public static bool TakeDone(int received, int count, SmeltView v, string output, SmeltRecipe r, out string text)
    {
        text = "";
        int inOutput = v != null && !string.IsNullOrEmpty(output) && v.OutputItem == output ? v.OutputN : 0;
        string what = string.IsNullOrEmpty(output) ? "결과물" : output;
        var end = TakeOutcome(received, count, -1, v != null && v.Visible, inOutput, Coming(v, r), "", out string t, v?.Key, what);
        if (end == TakeEnd.NotYet) return false;
        if (count > 0 && received >= count) { text = t; return true; }
        text = received > 0
            ? $"출력의 {what}을(를) 다 꺼냄, 더 나올 재료도 없음(이번 단계 가방 확보 {received}개)"
            : $"{v.Key} 출력에 꺼낼 {what}이(가) 없고 더 나올 재료도 없음(누가 먼저 꺼냈을 수 있음); 이번 단계 가방 확보 0개";
        return true;
    }

    // 공용생활 (design.md 2-5, §11 N-1; M2 · R6): how a take step ends for this member.
    // received: what this step put in the bag; count: the step's count (0 none); needLeft: what this step still needs by
    // the plan walk (the step's take with the plan's own put + my later draws in scope, less what was received), -1 when
    // not known (then the numbers below are not capped); takeableMine / comingMine: what this member may take now / will
    // be able to take from this station (others' shares left out). Done / NotYet / Empty (nothing here for me and nothing
    // received: not a completion, 빈손 꺼내기). key / what name the station and the result in the words.
    // §11 N-1 (B9) · K3 실기 결함 3 (k1w2 t=2120.2, 12 put and a take with no count ended '필요한 수를 가방에 확보함(3개)', 9 left in the
    // furnace): the need left of a take by the plan walk (AIShare.WalkNeed: walkHere — the walk took it at this station; walkTake — its
    // take of this step; later — my later draws in scope). stepLeft: the step's count left (counted) or the output now (no count); a
    // walk that counted some here stands for a take with no count. A take with no count is 'all that comes out for me': a walk that
    // counted nothing here never ends it — made when the station was out of view (its output and what is still coming unknown: 0), it
    // said 0 and the old rule trusted that 0 once something was received (got > 0), so the take ended after the first pieces. Then the
    // need is not known (-1): the take goes on while something here is mine or coming for me (TakeOutcome). -1 also with no walk record.
    public static int WalkTakeNeed(bool counted, bool walkKnown, bool walkHere, int walkTake, int later, ref int stepLeft)
    {
        if (!walkKnown) return counted ? stepLeft : -1;
        bool useWalk = walkHere && walkTake > 0;
        if (!counted && useWalk) stepLeft = walkTake;
        return counted || useWalk ? stepLeft + Math.Max(0, later) : -1;
    }

    public static TakeEnd TakeOutcome(int received, int count, int needLeft, bool visible, int takeableMine, int comingMine, string emptyNote, out string text, string key = null, string what = null)
    {
        text = "";
        what = string.IsNullOrEmpty(what) ? "결과물" : what;
        if (count > 0 && received >= count) { text = $"꺼내기 {received}/{count}개 가방 확보 확인"; return TakeEnd.Done; }
        if (count <= 0 && needLeft == 0) { text = $"꺼내기: 이번 단계에 필요한 수를 가방에 확보함(이번 단계 가방 확보 {received}개)"; return TakeEnd.Done; }
        if (!visible) return TakeEnd.NotYet;
        int take = needLeft < 0 ? takeableMine : Math.Min(takeableMine, needLeft), come = needLeft < 0 ? comingMine : Math.Min(comingMine, needLeft);
        if (take > 0 || come > 0) return TakeEnd.NotYet;
        if (received > 0)
        {
            string shortBy = count > 0 && received < count ? $", {count - received}개 모자람" : "";
            text = $"꺼내기: {key ?? "이 시설"}에서 내가 꺼낼 {what}·나올 것이 더 없음(이번 단계 가방 확보 {received}개{shortBy})";
            return TakeEnd.Done;
        }
        text = $"{key ?? "이 시설"}에서 내가 꺼낼 {what}이(가) 없음 — 이번 단계 가방 확보 0개라 완료가 아님(빈손 꺼내기).{(string.IsNullOrEmpty(emptyNote) ? "" : " " + emptyNote)}";
        return TakeEnd.Empty;
    }
    // Prefix token for empty-take entries in Player.log (SMELT-TAKE-EMPTY).
    public const string TakeEmptyHead = "smelt_take_empty";

    // ---- after a take: keep it in the bag or store it in a base chest
    // The first later plan step that uses output: a craft of it or of something whose materials (up to 3 deep) include it;
    // a give / drop / hold / place / store / equip of it; any maintain step (repair / upgrade costs may be bars). Null when
    // none. rest: (do, item, mode, text, slot) of the steps after the running one; materials: an item's craft materials.
    public static string UsedBy(string output, IList<(string Do, string Item, string Mode, string Text, int Slot)> rest, Func<string, IList<string>> materials)
    {
        if (string.IsNullOrEmpty(output) || rest == null) return null;
        foreach (var s in rest)
        {
            string item = AILifeGoalForm.Text(s.Item);
            if (s.Do == "maintain") return s.Text;
            if (s.Do == "store" && item == null && s.Slot < 0) return s.Text;
            if (item == null) continue;
            if (item == output && (s.Do == "craft" || s.Do == "give" || s.Do == "drop" || s.Do == "hold" || s.Do == "place" || s.Do == "store" || s.Do == "equip")) return s.Text;
            if (s.Do == "craft" && materials != null && Needs(item, output, materials, 3, new HashSet<string>(StringComparer.Ordinal))) return s.Text;
        }
        return null;
    }
    private static bool Needs(string item, string output, Func<string, IList<string>> materials, int depth, HashSet<string> seen)
    {
        if (depth <= 0 || !seen.Add(item)) return false;
        var m = materials(item);
        if (m == null) return false;
        foreach (var x in m) if (x == output || Needs(x, output, materials, depth - 1, seen)) return true;
        return false;
    }
    // The words after a take (step completion, the next report's events): which later step uses it, or that none does.
    // 재실기 N7 (user decision 가, 2026-11-09): with no later use the words are the facts only; whether to keep, store or give
    // it is the upper LLM's (AIPlanRules.PauseAfterStep).
    // S6 (독립 검수 2026-11-09): the store step form after the fact read as advice; the brief already has the form. With no
    // later use the words are the item and count taken, that it is in the bag, and that no later step uses it — nothing more.
    public static string AfterTakeNote(string output, string usedBy, bool storeStepPlanned, int count = 0)
        => usedBy != null && storeStepPlanned ? $"꺼낸 {output}은(는) 남은 계획의 '{usedBy}'가 기지 상자에 보관함"
        : usedBy != null ? $"꺼낸 {output}은(는) 남은 계획 단계 '{usedBy}'에 쓰여 가방에 둠"
        : $"꺼낸 {output}{(count > 0 ? $" {count}개는" : "은(는)")} 가방에 있음 — 남은 계획에 {output}을(를) 쓰는 단계가 없음";

    // 재실기 N7: what a finished smelt step took into the bag (its result and what it took out first) that no later plan
    // step uses, summed per item in order: "CopperBar 16개, TinBar 3개"; null when every one is used or nothing was taken.
    public static string UnusedTaken(IList<(string item, int n)> taken, IList<(string Do, string Item, string Mode, string Text, int Slot)> rest, Func<string, IList<string>> materials)
    {
        if (taken == null) return null;
        var order = new List<string>(); var sum = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in taken)
        {
            if (string.IsNullOrEmpty(t.item) || t.n <= 0) continue;
            if (!sum.ContainsKey(t.item)) { sum[t.item] = 0; order.Add(t.item); }
            sum[t.item] += t.n;
        }
        var parts = new List<string>();
        foreach (var item in order) if (UsedBy(item, rest, materials) == null) parts.Add($"{item} {sum[item]}개");
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    // 재실기 N7: the plan's words while it waits for the upper LLM after such a step (the report's plan.paused).
    public static string PauseNote(string unused, IList<string> rest)
        => $"방금 끝난 단계가 꺼낸 {unused}은(는) 가방에 있고 남은 계획 단계({string.Join(" → ", rest)})에 쓰이지 않음. 다음 단계는 이 보고의 답을 받은 뒤 시작함(keep: 그대로 다음 단계, set: 새 계획; 답이 없거나 버려지면 그대로 다음 단계)";

    // ---- ready call (smelt_ready): once per put when its estimated end passed and no step is busy with that station.
    public static List<SmeltLoad> ReadyNow(IEnumerable<SmeltLoad> loads, long nowUnix, string busyKey)
    {
        var res = new List<SmeltLoad>();
        foreach (var l in loads)
            if (l.Expected > 0 && l.Taken < l.Expected && !l.Alerted && l.ReadyUnix > 0 && nowUnix >= l.ReadyUnix && l.Key != busyKey) res.Add(l);
        return res;
    }
    // 제련 겹침 (design 4-2): the same, a load's time put later by readyAt (S2: a deferred batch — the wait's end by WaitModel; the
    // later of the two) and loads passed over by skip without being marked (S1: my plan still takes it — looked at again in 2 s)
    public static List<SmeltLoad> ReadyNow(IEnumerable<SmeltLoad> loads, long nowUnix, string busyKey, Func<SmeltLoad, long> readyAt, Func<SmeltLoad, bool> skip = null)
    {
        var res = new List<SmeltLoad>();
        foreach (var l in loads)
        {
            if (l.Expected <= 0 || l.Taken >= l.Expected || l.Alerted || l.ReadyUnix <= 0 || l.Key == busyKey) continue;
            long at = readyAt != null ? Math.Max(l.ReadyUnix, readyAt(l)) : l.ReadyUnix;
            if (nowUnix < at || skip != null && skip(l)) continue;
            res.Add(l);
        }
        return res;
    }

    // Returns true when this character currently owns a smelt load (order-book hold when SmeltOrderOn; plan/defer fallback when off).
    public static bool IsOwnedLoad(bool smeltOrderOn, bool planTakes, bool hasOpenOrderHold, int orderLeft, bool smeltDeferOn, bool batchDeferred)
    {
        if (smeltOrderOn)
            return (planTakes || hasOpenOrderHold) && orderLeft > 0;
        return planTakes || (smeltDeferOn && batchDeferred);
    }

    // Returns owned loads ready to wake the upper LLM once all owned loads for the same output have finished.
    public static List<SmeltLoad> ReadyNowOwned(
        IEnumerable<SmeltLoad> loads,
        long nowUnix,
        string busyKey,
        Func<SmeltLoad, long> readyAt,
        Func<SmeltLoad, bool> isOwned,
        Func<SmeltLoad, bool> skip = null)
        => ReadyNowOwned(loads, nowUnix, busyKey, readyAt, isOwned, skip, out _);

    // Also outputs markAlerted: every completed owned load in an output group that actually woke (so a skipped/busy sibling
    // in the same completed batch does not trigger a second wake on a later tick; if the whole group is skipped, nothing is marked).
    public static List<SmeltLoad> ReadyNowOwned(
        IEnumerable<SmeltLoad> loads,
        long nowUnix,
        string busyKey,
        Func<SmeltLoad, long> readyAt,
        Func<SmeltLoad, bool> isOwned,
        Func<SmeltLoad, bool> skip,
        out List<SmeltLoad> markAlerted)
    {
        var res = new List<SmeltLoad>();
        markAlerted = new List<SmeltLoad>();
        if (loads == null) return res;
        var all = new List<SmeltLoad>();
        var incompleteOutputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in loads)
        {
            if (l == null || l.Expected <= 0 || l.Taken >= l.Expected || l.Alerted || l.ReadyUnix <= 0) continue;
            if (isOwned != null && !isOwned(l)) continue;
            all.Add(l);
            long at = readyAt != null ? Math.Max(l.ReadyUnix, readyAt(l)) : l.ReadyUnix;
            if (nowUnix < at && !string.IsNullOrEmpty(l.Output)) incompleteOutputs.Add(l.Output);
        }
        var wokenOutputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in all)
        {
            if (l.Key == busyKey) continue;
            if (!string.IsNullOrEmpty(l.Output) && incompleteOutputs.Contains(l.Output)) continue;
            long at = readyAt != null ? Math.Max(l.ReadyUnix, readyAt(l)) : l.ReadyUnix;
            if (nowUnix < at || skip != null && skip(l)) continue;
            res.Add(l);
            if (!string.IsNullOrEmpty(l.Output)) wokenOutputs.Add(l.Output);
        }
        if (res.Count == 0) return res;
        foreach (var l in all)
        {
            long at = readyAt != null ? Math.Max(l.ReadyUnix, readyAt(l)) : l.ReadyUnix;
            if (nowUnix < at) continue;
            if (res.Contains(l) || (!string.IsNullOrEmpty(l.Output) && wokenOutputs.Contains(l.Output)))
                markAlerted.Add(l);
        }
        return res;
    }
    public static string ReadyText(string key, string output, int expected, long putUnix, long nowUnix)
        => $"{key}: 내가 넣어 둔 {output} {expected}개분 가공이 예상상 다 됐음(넣은 지 {Ago(nowUnix - putUnix)}; 출력은 기지 공용)";
    public static string ReadyText(SmeltLoad l, long nowUnix)
        => ReadyText(l.Key, l.Output, l.Expected, l.PutUnix, nowUnix);
    public static string OrderReadyText(int left, int moved)
        => left + moved <= 0 ? "" : $" — 넣은 순서 장부: 시설에 남은 내 몫 {left}개{(moved > 0 ? $", 남이 공용 상자로 옮겨 둔 내 몫 {moved}개(예약)" : "")}";

    // ---- report words
    public static string Ago(long s) => s < 60 ? $"{Math.Max(0, s)}초" : s < 3600 ? $"{s / 60}분 {s % 60}초" : $"{s / 3600}시간 {s % 3600 / 60}분";
    // chestWord: the scope's name (AIStockScope.NearSmeltLabel: the chests within 10 tiles the button draws from); unseen: the chests
    // of it no one read inside, said by place after the count ("": none).
    // 실행층 정비 ① 커밋 8 (설계 5-7 1): leftNow ≥ 0 — the seconds until the most that can be put now is
    // all out, the station's time left (out of view: its last observation) included
    public static string RecipeText(SmeltRecipe r, int bag, int chests, string chestWord, int inputRoom, float leftNow = -1f, string unseen = "")
    {
        string head = $"{r.Output}: {r.Input} {r.PerOutput}→1({Sec(r.Seconds)}초)";
        bool noMat = bag <= 0 && chests <= 0 && string.IsNullOrEmpty(unseen);
        if (noMat)
        {
            string room = inputRoom < 0 ? "(칸 미확인)" : inputRoom == 0 ? "(한도 0)" : "";
            string left = inputRoom >= 0 && leftNow > 0f ? $", 완료 약 {Sec(leftNow)}초" : "";
            return $"{head} · 재료 0{room}{left}";
        }
        string unseenPart = string.IsNullOrEmpty(unseen) ? "" : $"({unseen})";
        if (inputRoom < 0)
            return $"{head} · 가방 {bag}·{chestWord} {chests}{unseenPart} · 칸 미확인";
        int max = (int)Math.Min((long)bag + chests, inputRoom) / Math.Max(1, r.PerOutput);
        return $"{head} · 가방 {bag}·{chestWord} {chests}{unseenPart} → 최대 {max}(한도 {inputRoom})"
            + (leftNow >= 0f ? $", 완료 약 {Sec(Math.Max(0f, leftNow) + Math.Max(0, max) * Math.Max(0f, r.Seconds))}초" : "");
    }
    public static string BaseStateText(BoardStation s, SmeltRecipe r, SmeltLoad load, long nowUnix, bool freshRead = false)
    {
        if (s == null || !s.StateKnown) return "";
        int pendingObs = r != null && s.InputItem == r.Input ? Pending(s.InputN, r.PerOutput) : Math.Max(0, s.Coming);
        string comingOut = r != null && s.InputItem == r.Input ? (r.Output ?? "") : (s.ComingItem ?? "");
        bool hasComing = pendingObs > 0 && !string.IsNullOrEmpty(comingOut);
        string input = s.InputN > 0 ? $"{s.InputItem} {s.InputN}개{(hasComing ? $"({comingOut} {pendingObs}개분)" : "")}" : "빈 칸";
        string output = s.OutputN > 0 ? $"{s.OutputItem} {s.OutputN}개" : "빈 칸";
        string blockedWhy = s.Blocked ? (string.IsNullOrEmpty(s.BlockedWhy) ? OutputBlockedWhy(s, r) : s.BlockedWhy) : OutputBlockedWhy(s, r);
        string state = !hasComing ? "가공 중 아님"
            : !string.IsNullOrEmpty(blockedWhy) ? $"출력이 막혀 멈춤 — 출력을 꺼내면 이어짐({blockedWhy})"
            : s.TimerHidden ? TimerHiddenText
            : s.Stalled || s.Left < 0f ? "멈췄을 수 있음"
            : $"남은 약 {Sec(s.Left)}초";
        string mine = load == null || load.Expected <= 0 ? "" : $", 내가 넣은 기록 {load.Output} {load.Expected}개분({Ago(nowUnix - load.PutUnix)} 전)";
        string seen = freshRead ? "방금 읽음" : (s.StateMs > 0 ? $"마지막 판독 {Ago(Math.Max(0L, nowUnix - s.StateMs / 1000L))} 전" : "판독 시각 미상");
        return $"{s.Key}: 입력 {input}, 출력 {output}(기지 공용), {state}{mine}, {seen}";
    }
    public static string StateText(SmeltView v, SmeltRecipe r, SmeltLoad load, long nowUnix)
    {
        int pendingObs = r != null && v.InputItem == r.Input ? Pending(v.InputN, r.PerOutput) : 0;
        string input = v.InputN > 0 ? $"{v.InputItem} {v.InputN}개{(r != null && v.InputItem == r.Input ? $"({r.Output} {pendingObs}개분)" : "")}" : "빈 칸";
        int outN = OutputNow(v, r, nowUnix);
        int finishedSince = Math.Max(0, outN - v.OutputN);
        int pendingLeft = Math.Max(0, pendingObs - finishedSince);
        string output = outN > 0 ? $"{(v.OutputN > 0 ? v.OutputItem : r?.Output)} {outN}개{(!v.Visible && outN != v.OutputN ? $"(본 때 {v.OutputN}개, 그 뒤 나왔을 것으로 추정)" : "")}" : "빈 칸";
        float left = RemainingNow(v, r, nowUnix);
        string blockedWhy = OutputBlockedWhy(v, r);
        if (blockedWhy == null && r != null && v.InputItem == r.Input && !v.Visible && outN >= OutputCap && pendingLeft > 0)
            blockedWhy = $"출력 한도 {OutputCap}";
        string state = r == null || v.InputItem != r.Input || pendingObs == 0 ? "가공 중 아님"
            : blockedWhy != null ? $"출력이 막혀 멈춤 — 출력을 꺼내면 이어짐({blockedWhy})"
            : v.Visible && v.TimerLeft < 0f ? TimerHiddenText
            : left <= 0f ? "예상상 다 됨" : $"예상 남은 약 {Sec(left)}초";
        string mine = load == null || load.Expected <= 0 ? "" : $", 내가 넣은 기록 {load.Output} {load.Expected}개분({Ago(nowUnix - load.PutUnix)} 전)";
        string seen = v.Visible ? "지금 보임" : $"화면 밖 — {Ago(nowUnix - v.SeenUnix)} 전 마지막 관측 기준 추정";
        return $"{v.Key}: 입력 {input}, 출력 {output}(기지 공용), {state}{mine}, {seen}";
    }
    public static string Sec(float s) => Math.Max(0f, s).ToString("0", CultureInfo.InvariantCulture);
    // 공용생활 (검수 impl-1 A2): the words StateText uses, for team.base too — why the output stops r (null: it does not), the
    // timer not seen
    public static string OutputBlockedWhy(SmeltView v, SmeltRecipe r)
        => v == null || r == null || v.InputItem != r.Input || Pending(v.InputN, r.PerOutput) == 0 || v.OutputN <= 0 || v.OutputItem == r.Output && v.OutputN < OutputCap ? null
           : v.OutputItem != r.Output ? $"출력 칸의 {v.OutputItem} 때문에 {r.Output}이(가) 나올 자리 없음" : $"출력 한도 {OutputCap}";
    public static string OutputBlockedWhy(BoardStation s, SmeltRecipe r)
        => s == null || !s.StateKnown || r == null || s.InputItem != r.Input || Pending(s.InputN, r.PerOutput) == 0 || s.OutputN <= 0 || s.OutputItem == r.Output && s.OutputN < OutputCap ? null
           : s.OutputItem != r.Output ? $"출력 칸의 {s.OutputItem} 때문에 {r.Output}이(가) 나올 자리 없음" : $"출력 한도 {OutputCap}";
    public const string TimerHiddenText = "재료는 있으나 가공 타이머가 보이지 않음(멈췄을 수 있음)";

    // smelttake (검수 중-1, 2026-11-16): why a take made no take row — the bag's room only when something here is mine (Takeable is
    // counted by the shares, not the bag: with nothing mine a bag emptied takes nothing), else the share note of an empty take
    // (empty: R5 says it, not the ① block words); null none. share off: the bag's words as before.
    public static string TakeNoRowWhy(string output, bool outputHere, int bagRoom, bool shareOn, int shareOut, int takeableMine, string shareNote, out bool empty)
    {
        empty = false;
        if (outputHere && bagRoom <= 0 && !(shareOn && takeableMine <= 0)) return $"가방에 {output}을(를) 받을 자리 없음";
        if (shareOn && shareOut > 0 && takeableMine <= 0) { empty = true; return shareNote; }
        return null;
    }

    // ---- the field model's words
    public static string PutLabel(SmeltRecipe r, int units, float secondsAfter, string key, int bag, int chests)
        => $"넣기 — {r.Input} {units}개 → {r.Output} {units / Math.Max(1, r.PerOutput)}개, 약 {Sec(secondsAfter)}초({key} 입력 칸에 게임 레시피 버튼으로 넣음: 가방 먼저, 모자라면 시설 10칸 안 상자 — 지금 가방 {bag}개·상자 {chests}개; 가공은 시설이 저절로 함, 결과물 확보 아님)";
    public static string TakeLabel(string output, int n, string key)
        => $"꺼내기 — 출력 {output} {n}개({key}, 기지 공용 결과물; 가방 증가로 확인)";
    public static string ClearLabel(string item, int n, string slotWord, string key, string why)
        => $"먼저 꺼내기 — {key} {slotWord}의 {item} {n}개를 가방으로({why}; 기지 공용 자원)";
    public static string WaitLabel(string output, int coming, float left, string key)
        => $"시설 곁에서 기다리기(남은 약 {Sec(left)}초) — {key}에서 {output} {coming}개가 더 나오는 중; 이 단계는 꺼내기라 기다리는 것이 목표에 맞음";
    // The wait beside a station that seems stopped (검수 고칠 것 2): still offered, not counted as the step's progress.
    public static string StalledWaitLabel(string stallText) => $"시설 곁에서 기다리기 — {stallText}; 기다려도 나오지 않을 수 있어 목표 진척으로 세지 않음";
    public static string ConfirmWaitLabel(string what, string key, long ago) => $"시설 곁에서 기다리기 — {key}에 보낸 {what}이(가) 아직 관측으로 확인되지 않음({ago}초 전); 확인 전에는 다시 보내지 않음(두 번 넣거나 더 꺼내지 않도록)";
    public static int WaitSeconds(float left, float perPiece) => Math.Max(1, Math.Min(WaitMax, (int)Math.Ceiling(Math.Min(left, perPiece > 0f ? perPiece + 1f : left))));

    // ---- memory (memory.json): one record = [key, output, input] strings and [per, seconds*10, expected, put, ready,
    // alerted] (검수 작은 것 6: smelt_ready once per put across a reload). The 30c0093c layout had 5 numbers (no alerted:
    // read as not alerted) and the 2026-11-08 layout 7 ([.., expected, carry, taken, put, ready]; read as expected - taken);
    // both are still read, and written in the new layout. The layouts differ in numbers per record (5 / 6 / 7).
    public static string[] Strings(SmeltLoad l) => new[] { l.Key, l.Output, l.Input };
    public static long[] Numbers(SmeltLoad l) => new long[] { l.PerOutput, (long)Math.Round(l.Seconds * 10f), l.Expected, l.PutUnix, l.ReadyUnix, l.Alerted ? 1 : 0 };
    public const int StringsPer = 3, NumbersPer = 6, PrevNumbersPer = 5, OldNumbersPer = 7;
    public static List<SmeltLoad> FromSaved(string[] s, long[] n)
    {
        var res = new List<SmeltLoad>();
        if (s == null || n == null) return res;
        int count = s.Length / StringsPer;
        if (count == 0) return res;
        int per = n.Length == count * OldNumbersPer ? OldNumbersPer : n.Length == count * PrevNumbersPer ? PrevNumbersPer : NumbersPer;
        bool old = per == OldNumbersPer;
        for (int i = 0; i < count; i++)
        {
            int si = i * StringsPer, ni = i * per;
            if (ni + per > n.Length || string.IsNullOrEmpty(s[si])) break;
            var l = new SmeltLoad { Key = s[si], Output = s[si + 1], Input = s[si + 2], PerOutput = (int)Math.Max(1, n[ni]), Seconds = n[ni + 1] / 10f };
            if (old) { l.Expected = (int)Math.Max(0, n[ni + 2] - n[ni + 4]); l.PutUnix = n[ni + 5]; l.ReadyUnix = n[ni + 6]; }
            else { l.Expected = (int)n[ni + 2]; l.PutUnix = n[ni + 3]; l.ReadyUnix = n[ni + 4]; l.Alerted = per == NumbersPer && n[ni + 5] != 0; }
            res.Add(l);
        }
        return res;
    }

    public static string FormatOwedBatch(OwedBatchSnap batch)
    {
        if (batch == null || string.IsNullOrEmpty(batch.Item) || batch.Total <= 0) return "";
        var parts = new string[batch.Parts.Count];
        for (int i = 0; i < batch.Parts.Count; i++)
        {
            var p = batch.Parts[i];
            parts[i] = p.Surplus ? $"남는 것 {p.Count}" : p.Moved ? $"{p.Who} {p.Count}(옮김)" : $"{p.Who} {p.Count}";
        }
        return $"{batch.Item} {batch.Total}({string.Join("·", parts)})";
    }

    public static string FormatOwedBatches(IReadOnlyList<OwedBatchSnap> batches)
    {
        if (batches == null || batches.Count == 0) return "";
        var parts = new List<string>(batches.Count);
        for (int i = 0; i < batches.Count; i++)
        {
            string t = FormatOwedBatch(batches[i]);
            if (t.Length > 0) parts.Add(t);
        }
        return string.Join(", ", parts);
    }
}

// Immutable snapshot of a stalled processing station observed during a smelt take step.
public sealed class SmeltStallFact
{
    public string StationKey { get; }
    public string InputItem { get; }
    public int InputCount { get; }
    public string OutputItem { get; }
    public int ComingCount { get; }
    public long StillSeconds { get; }
    public float PerPieceSeconds { get; }
    public float TimerLeft { get; }

    public SmeltStallFact(string stationKey, string inputItem, int inputCount, string outputItem, int comingCount, long stillSeconds, float perPieceSeconds, float timerLeft)
    {
        StationKey = stationKey ?? "";
        InputItem = inputItem ?? "";
        InputCount = inputCount;
        OutputItem = outputItem ?? "";
        ComingCount = comingCount;
        StillSeconds = stillSeconds;
        PerPieceSeconds = perPieceSeconds;
        TimerLeft = timerLeft;
    }

    public static SmeltStallFact From(SmeltView v, SmeltRecipe r, long still)
    {
        if (v == null || r == null) return new SmeltStallFact("", "", 0, "", 0, still, 0f, -1f);
        return new SmeltStallFact(v.Key, v.InputItem, v.InputN, r.Output, AISmeltRules.Coming(v, r), still, r.Seconds, v.TimerLeft);
    }
}

// Immutable owner share inside one owed deposit batch taken from a station.
public sealed class OwedPartSnap
{
    public string Who { get; }
    public int Count { get; }
    public bool Moved { get; }
    public bool Surplus { get; }

    public OwedPartSnap(string who, int count, bool moved, bool surplus)
    {
        Who = who ?? "";
        Count = count;
        Moved = moved;
        Surplus = surplus;
    }
}

// Immutable snapshot of one owed batch recorded when taking or clearing non-owned station output.
public sealed class OwedBatchSnap
{
    private static readonly IReadOnlyList<OwedPartSnap> EmptyParts = Array.AsReadOnly(new OwedPartSnap[0]);

    public string Item { get; }
    public int Total { get; }
    public IReadOnlyList<OwedPartSnap> Parts { get; }

    public OwedBatchSnap(string item, int total, IReadOnlyList<OwedPartSnap> parts)
    {
        Item = item ?? "";
        Total = total;
        if (parts == null || parts.Count == 0)
        {
            Parts = EmptyParts;
        }
        else
        {
            var copy = new OwedPartSnap[parts.Count];
            for (int i = 0; i < parts.Count; i++)
                copy[i] = parts[i] ?? new OwedPartSnap("", 0, false, true);
            Parts = Array.AsReadOnly(copy);
        }
    }
}
