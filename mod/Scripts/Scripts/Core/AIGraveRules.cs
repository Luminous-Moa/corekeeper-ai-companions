// AIGraveRules — opening this member's own grave (실기 D9 (가)(나), 2026-11-09 user decision: both a plan step and a field
// choice). Unity-free (Tools/core-tests, group GR); AIGrave.cs reads the game.
//
// Game rule (decompiled, see Core/AIDownLoss.cs): a down leaves a PlayerGrave claimed by the player's guid
// (ClaimedByPlayerGuidCD) holding the bag from slot 10 on; a swing of its owner that hits it calls
// EntityUtility.PickupGrave (PlayerController's attack path, IsClaimedByPlayer compares the grave's guid with the swinging
// player's PlayerGhost.playerGuid): everything moves into the bag from slot 10 and the grave's health is set to 0.
//
// Plan step: {"do":"recover_grave","where":"tile:x,y"}; where optional (left out: the latest grave of lost_on_down still
// there). The step walks to the grave (the goto walk, digging through when needed), swings at an own grave in view, and
// is complete when that grave is gone and lost items came back since right before the hit (Done, 2026-11-23). No grave there, or someone else's
// grave there, is said as a fact (StallNote / the refusal).
using System;
using System.Collections.Generic;

public static class AIGraveRules
{
    public const float SameGraveTiles = 3f;   // a grave within this of the step's tile is the step's grave (a down's grave lies where it fell)

    // A grave the vitals tracked since a down (lost_on_down): its tile, whether it was seen gone, when the down was.
    public struct Known { public int X, Y; public bool Gone; public float At; }

    // The form of a step's where: left out, or a place with a tile.
    public static string WhereForm(string where)
    {
        string w = AILifeGoalForm.Text(where);
        if (w == null) return null;
        if (!AIPlaces.Parse(w, out var r, out string err)) return err;
        if (!r.HasTile || r.Kind == "warp") return $"recover_grave의 where는 무덤 칸(tile:x,y — lost_on_down의 grave.at)이어야 함: '{w}'";
        return null;
    }

    // The step's grave among the known ones: with a where, the nearest not gone within SameGraveTiles of it; without, the
    // latest down's grave not gone. -1 when none.
    public static int Pick(IList<Known> known, bool hasWhere, int wx, int wy)
    {
        int best = -1; double bestD = double.MaxValue; float bestAt = float.MinValue;
        for (int i = 0; known != null && i < known.Count; i++)
        {
            var k = known[i];
            if (k.Gone) continue;
            if (hasWhere)
            {
                double d = Math.Sqrt((double)(k.X - wx) * (k.X - wx) + (double)(k.Y - wy) * (k.Y - wy));
                if (d <= SameGraveTiles && d < bestD) { bestD = d; best = i; }
            }
            else if (k.At > bestAt) { bestAt = k.At; best = i; }
        }
        return best;
    }

    // A known grave at the where that was seen gone (for the refusal), -1 when none.
    public static int GoneAt(IList<Known> known, int wx, int wy)
    {
        for (int i = 0; known != null && i < known.Count; i++)
        {
            var k = known[i];
            if (k.Gone && Math.Sqrt((double)(k.X - wx) * (k.X - wx) + (double)(k.Y - wy) * (k.Y - wy)) <= SameGraveTiles) return i;
        }
        return -1;
    }

    // What the bag gained: "CopperOre +16, Slime +2" ("" none), names sorted. A PlayerGrave item (the grave object itself
    // picked up, live 2026-11-10: 4 of 19 "recovered" were only this) is no recovered belonging and never counts.
    public const string GraveItem = "PlayerGrave";
    public static string Gained(IDictionary<string, int> before, IDictionary<string, int> after)
    {
        var parts = new List<string>();
        if (after == null) return "";
        var keys = new List<string>(after.Keys); keys.Sort(StringComparer.Ordinal);
        foreach (var k in keys)
        {
            if (k == GraveItem) continue;
            int was = before != null && before.TryGetValue(k, out int b) ? b : 0;
            if (after[k] > was) parts.Add($"{k} +{after[k] - was}");
        }
        return string.Join(", ", parts);
    }

    // The step is complete when its grave was found and is gone, and the bag gained since the step started.
    public static bool Done(bool found, bool gone, IDictionary<string, int> before, IDictionary<string, int> after, out string note)
        => Done(found, gone, null, before, after, out note);

    // 무덤 회수 착각 (2026-11-22 analysis, 사용자 결정 2026-11-23 ②): before = the bag right before the hit (the grave skill's
    // last look while the grave stood; the step's start only when no such look was had), and only what overlaps the down's
    // lost items counts as recovered (things picked up on the way are not). lost null (no down record) or empty: every gain
    // counts, as before. Complete once something came back; the note says what came back and what did not.
    public static bool Done(bool found, bool gone, IDictionary<string, int> lost, IDictionary<string, int> before, IDictionary<string, int> after, out string note)
    {
        note = "";
        if (!found || !gone) return false;
        return DoneFrom(lost, Recovered(lost, before, after), out note);
    }

    // 검수2 중요A: the completion from a recovered set already settled (the grave skill's final result), not from the bag now.
    public static bool DoneFrom(IDictionary<string, int> lost, IDictionary<string, int> rec, out string note)
    {
        note = "";
        // 실기 c4787e5b 결함 3: a down that lost nothing (items {}, or only a PlayerGrave item) — the grave's going is the end
        if (LostNothing(lost)) { note = "내 무덤 회수 — 무덤이 사라짐(쓰러질 때 잃은 물건 없음)"; return true; }
        if (rec == null || rec.Count == 0) return false;
        if (!LostKnown(lost))
        {
            var ks = new List<string>(rec.Keys); ks.Sort(StringComparer.Ordinal);
            note = $"내 무덤 회수 — 무덤이 사라지고 가방이 늘어남({string.Join(", ", ks.ConvertAll(k => $"{k} +{rec[k]}"))})"; return true;
        }
        var miss = Missing(lost, rec);
        note = miss.Count == 0 ? $"내 무덤 회수 — 무덤이 사라지고 잃은 물건이 다 돌아옴({CountText(rec)})"
            : $"내 무덤 회수 — 무덤이 사라지고 잃은 물건 일부만 돌아옴, 다 회수 아님(안 돌아옴: {CountText(miss)} / 돌아옴: {CountText(rec)})";   // 실기 c972ecc8 결함 2
        return true;
    }

    // The step's grave gone but nothing recovered (GoalDone / StallNote).
    public static string GoneNothingText(int x, int y, IDictionary<string, int> lost)
        => LostKnown(lost) ? $"({x},{y})의 내 무덤이 사라졌으나 잃은 물건({CountText(Missing(lost, null))})이 가방에 돌아오지 않음" : $"({x},{y})의 내 무덤이 사라졌으나 가방이 늘지 않음";

    // 검수1 중요2: the full-bag reason and the grave tile the missing items lie near, on the step's note whether something came
    // or nothing did ("" when the opening did not end full) — the same fact as lost_on_down's missing_why / missing_on_ground_near.
    public static string FullSuffix(string near) => string.IsNullOrEmpty(near) ? "" : $" — {BagFullWhy}, 못 들어온 것은 {near} 근처 바닥";

    // 검수1 중요2: the stall report once the step's grave is gone (not "열 방법이 없음": it was opened). waiting: the pickup
    // wait still runs (the grave skill was cut, the step waits on).
    public static string OpenedStallText(bool waiting, string why)
        => waiting ? "내 무덤이 열림 — 물건이 가방에 들어오기를 기다림" : $"내 무덤은 열렸으나 회수가 끝나지 않음 — {(string.IsNullOrEmpty(why) ? "진행할 후보 없음" : why)}";

    // 실기 c4787e5b 결함 2: a PlayerGrave item in the lost list (one picked up from the ground before the down) is no belonging
    // to recover — never counted, never missing, never what keeps "다 돌아옴" from holding.
    public static bool LostKnown(IDictionary<string, int> lost)
    {
        if (lost == null) return false;
        foreach (var kv in lost) if (kv.Key != GraveItem && kv.Value > 0) return true;
        return false;
    }
    // a down record that lost nothing to recover (null: no record, not this)
    public static bool LostNothing(IDictionary<string, int> lost) => lost != null && !LostKnown(lost);

    // What came back: per lost item the gain, at most what was lost (PlayerGrave never). lost null or empty: every gain.
    public static Dictionary<string, int> Recovered(IDictionary<string, int> lost, IDictionary<string, int> before, IDictionary<string, int> after)
    {
        var d = new Dictionary<string, int>();
        if (after == null) return d;
        foreach (var kv in after)
        {
            if (kv.Key == GraveItem) continue;
            int was = before != null && before.TryGetValue(kv.Key, out int b) ? b : 0;
            int gain = kv.Value - was;
            if (gain <= 0) continue;
            if (LostKnown(lost)) { if (!lost.TryGetValue(kv.Key, out int l) || l <= 0) continue; gain = Math.Min(gain, l); }
            d[kv.Key] = gain;
        }
        return d;
    }

    // What did not come back: lost minus recovered (empty when lost is unknown).
    public static Dictionary<string, int> Missing(IDictionary<string, int> lost, IDictionary<string, int> recovered)
    {
        var d = new Dictionary<string, int>();
        if (lost == null) return d;
        foreach (var kv in lost)
        {
            if (kv.Key == GraveItem) continue;   // 결함 2
            int r = recovered != null && recovered.TryGetValue(kv.Key, out int x) ? x : 0;
            if (kv.Value > r) d[kv.Key] = kv.Value - r;
        }
        return d;
    }

    public static int Units(IDictionary<string, int> d) { int n = 0; if (d != null) foreach (var kv in d) n += kv.Value; return n; }

    // "TinOre 11, Fiber 2" (names sorted; "없음" when empty).
    public static string CountText(IDictionary<string, int> d)
    {
        if (d == null || d.Count == 0) return "없음";
        var keys = new List<string>(d.Keys); keys.Sort(StringComparer.Ordinal);
        return string.Join(", ", keys.ConvertAll(k => $"{k} {d[k]}"));
    }

    // ① the grave skill's wait after the grave went (사용자 결정 2026-11-23): its items reach the bag a few seconds late (they
    // drop and are picked up), so the skill — and with it the step's end, its report and the next call — waits until every
    // lost item came back, or the recovered count has not risen for PickupQuietSeconds after something came, or
    // PickupMaxSeconds since the grave went. sinceRise: seconds since the recovered count last rose (from the grave's going
    // while nothing came yet).
    public const float PickupQuietSeconds = 2f;
    public const float PickupMaxSeconds = 10f;
    public static bool PickupWaitOver(IDictionary<string, int> lost, IDictionary<string, int> recovered, float sinceGone, float sinceRise, out string why)
    {
        why = "";
        if (LostKnown(lost) && Missing(lost, recovered).Count == 0) { why = "잃은 물건이 다 돌아옴"; return true; }
        if (sinceGone >= PickupMaxSeconds) { why = $"무덤이 사라진 지 {PickupMaxSeconds:F0}초"; return true; }
        if (Units(recovered) > 0 && sinceRise >= PickupQuietSeconds) { why = $"{PickupQuietSeconds:F0}초 동안 더 들어오지 않음"; return true; }
        return false;
    }

    // 가방 꽉 참 (사용자 결정 2026-11-23, game fact: the grave's items drop and are auto-picked up, so what a full bag cannot
    // take stays on the ground near the grave): while lost items are still missing and the bag has room for none of them, the
    // wait does not run to the cap — the bag is sorted once (the existing BagTidySkill: a sort can free a slot), then the
    // wait runs again as ① from the sort's end (sinceWait). Still no room after that one sort: over (BagFullWhy), the
    // report says it with the grave's tile. room: the bag has room for at least one missing item (true when none missing).
    // 실기 c4787e5b 결함 1 (live: with room the items are back in their slots in the hit's tick, the grave entity still standing
    // that tick, and gone the tick after): the bag before the hit is looked at on every tick while the grave stands only until
    // the first swing input; the look of that tick is the base and stays (no look after). True: look this tick.
    public static bool BeforeLook(bool frozen) => !frozen;
    public static bool FreezeBefore(bool frozen, bool swingInput) => frozen || swingInput;

    // 합본실기 18147729 결함 3: the opening's wait is over and nothing came back (a full bag after the sort) — the step ends with it
    public static string NoneBackText(IDictionary<string, int> lost)
        => $"내 무덤 회수 — 무덤이 사라졌으나 잃은 물건이 하나도 못 들어옴(안 돌아옴: {CountText(Missing(lost, null))})";

    // 합본실기 결함 5: one swing broke several of this member's graves (records at one place): the bag's gain is shared out by
    // their lost items, in the order given (the step's record first), each taking at most what it lost; a record of unknown
    // loss (null) takes nothing. Returns one recovered set per record.
    public static List<Dictionary<string, int>> SplitRecovered(IList<IDictionary<string, int>> losts, IDictionary<string, int> gain)
    {
        var left = new Dictionary<string, int>();
        if (gain != null) foreach (var kv in gain) if (kv.Key != GraveItem && kv.Value > 0) left[kv.Key] = kv.Value;
        var res = new List<Dictionary<string, int>>();
        for (int i = 0; losts != null && i < losts.Count; i++)
        {
            var r = new Dictionary<string, int>();
            var lost = losts[i];
            if (lost != null)
                foreach (var kv in lost)
                {
                    if (kv.Key == GraveItem || kv.Value <= 0 || !left.TryGetValue(kv.Key, out int g) || g <= 0) continue;
                    int m = Math.Min(g, kv.Value); r[kv.Key] = m; left[kv.Key] = g - m;
                }
            res.Add(r);
        }
        return res;
    }

    // ---------------------------------------------- 여러 번 회수 (사용자 결정 2026-11-23 A안): the ground-left items
    // recover_grave takes the tile of a record whose missing items lie on the ground (missing_on_ground_near) though its grave
    // is gone: the step walks there (the auto pickup reaches about a tile: live 18147729 A6, 2 tiles took nothing in 7 s),
    // stands and waits by the same rule (PickupNext, no second sort: the opening sorted once already — a full bag ends at once
    // with the reason; making room is the upper LLM's), the record's recovered / missing move (AIGrave.GroundTick), and the
    // step ends saying what came. The code never goes back by itself.
    public const float GroundArriveTiles = 1f;     // at the ground items when this near the grave tile (the wait starts)
    public const float GroundStandTiles = 0.4f;    // the wait walks on to the tile's middle, then stands
    public static string GroundDoneText(int x, int y, IDictionary<string, int> visit, IDictionary<string, int> missingNow, string why, IDictionary<string, int> groundLeftNow = null)
    {
        string at = AIPlaces.TileId(x, y);
        if (missingNow == null || missingNow.Count == 0) return $"바닥에 남은 내 물건 회수 — 다 돌아옴(이번에 주운 것: {CountText(visit)})";
        bool hasGround = groundLeftNow == null || groundLeftNow.Count > 0;
        string rest = hasGround
            ? $"아직 {at} 근처 바닥: {CountText(groundLeftNow ?? missingNow)}"
            : $"바닥에 남은 것 없음, 아직 미회수: {CountText(missingNow)}";
        if (Units(visit) > 0) return $"바닥에 남은 내 물건 회수 — 일부만 돌아옴, 다 회수 아님(이번에 주운 것: {CountText(visit)} / {rest}) — {why}";
        return $"바닥에 남은 내 물건 회수 — 하나도 못 들어옴({rest}) — {why}";
    }
    public const string GroundFullWhy = "가방 꽉 참(자리 없음) — 가방을 비우고 다시 recover_grave하면 주울 수 있음";

    public enum PickupStep { Wait, Tidy, Over }
    // 검수2 중요A: a down cuts the wait for good — the result up to the down (the bag at the skill's last look) is final; the
    // bag after it lost things again and is never counted against this grave. Another cut of the step's grave waits on.
    public const string DownCutWhy = "쓰러져 끊김(그때까지의 결과로 끝냄)";
    public static bool CutFinal(bool down, bool stepGrave) => down || !stepGrave;
    public const string BagFullWhy = "가방 꽉 참(정리 한 번 뒤에도 자리 없음)";
    // 실기 c972ecc8 결함 3: the wait cut by a down while the bag had no room for a missing item (the items stay on the ground)
    public static string DownFullWhy(bool tidied) => tidied ? "가방 꽉 참(정리 뒤에도 자리 없음) 중 쓰러져 끊김" : "가방 꽉 참(정리 전) 중 쓰러져 끊김";
    // 실기 c972ecc8 결함 1: a missing item counts as picked up from the ground only while this member is within this of the
    // grave's tile. The pickup range is not known; the drops lay within 0.3 tile of the grave (live c4787e5b look:
    // (-17.0,0.0)..(-17.3,0.2)), so 3 tiles (= SameGraveTiles) holds a pickup range of up to ~2 tiles plus a quarter second
    // of walking between looks, and leaves out the same kind gathered elsewhere.
    public const float GroundPickupTiles = 3f;
    public static PickupStep PickupNext(IDictionary<string, int> lost, IDictionary<string, int> recovered, bool room, bool tidied, float sinceWait, float sinceRise, out string why)
    {
        why = "";
        // 실기 c4787e5b 결함 3: nothing lost (no down record, items {}, or only a PlayerGrave item) — nothing to wait for
        if (!LostKnown(lost)) { why = lost == null ? "쓰러짐 기록 없음 — 기다리지 않음" : "잃은 물건 없음 — 기다리지 않음"; return PickupStep.Over; }
        if (Missing(lost, recovered).Count == 0) { why = "잃은 물건이 다 돌아옴"; return PickupStep.Over; }
        if (LostKnown(lost) && !room)
        {
            if (!tidied) { why = "가방에 자리 없음 — 가방 정리 한 번"; return PickupStep.Tidy; }
            why = BagFullWhy; return PickupStep.Over;
        }
        return PickupWaitOver(lost, recovered, sinceWait, sinceRise, out why) ? PickupStep.Over : PickupStep.Wait;
    }

    // ⑤ (사용자 결정 2026-11-23): the PlayerGrave item a grave gives back is left out of the report's bag_storable and
    // can_do.place lists (live 2026-11-22: "store PlayerGrave" planned); the bag sort and the store skill are unchanged.
    public static bool ReportListed(string item) => item != GraveItem;

    // The lost items as said in the choice ("CopperOre 16, Slime 2"; "모름" when no down record belongs to the grave). ①: a
    // down whose bag lost nothing is "없음", not "모름" (trim (49,-2): an empty list read as unknown).
    public const string NothingLost = "없음(쓰러질 때 가방에서 줄어든 것 없음)";
    public static string LostText(IDictionary<string, int> items)
    {
        if (items == null) return "모름";
        if (items.Count == 0) return NothingLost;
        var keys = new List<string>(items.Keys); keys.Sort(StringComparer.Ordinal);
        var parts = new List<string>(); foreach (var k in keys) parts.Add($"{k} {items[k]}");
        return string.Join(", ", parts);
    }

    // N9 (재실기 2026-11-09): old own graves whose loss is unknown filled the choices (226 decisions, 4.2 on average, up to
    // 11; five of them opened during other goals). The field choice is made only for an own grave of this session's
    // lost_on_down (a tracked down's grave, not gone), the nearest MaxChoices of them; the recover_grave step's grave
    // always. The others are one fact line (their count); the plan step can still name any of them with where.
    public const int MaxChoices = 3;
    public static bool Offer(bool inLostOnDown, bool forStep, int offeredSoFar) => forStep || inLostOnDown && offeredSoFar < MaxChoices;
    public static string OldGravesLine(int notOffered, int farKnown = 0)
        => notOffered <= 0 && farKnown <= 0 ? ""
         : (notOffered > 0 ? $"화면 안의 내 옛 무덤 {notOffered}개: 잃은 물건을 모름(이번 접속의 lost_on_down에 없음) — 선택지로 내지 않음." : "")
         + (farKnown > 0 ? $"{(notOffered > 0 ? " " : "")}lost_on_down의 내 무덤 중 가까운 {MaxChoices}개 밖의 {farKnown}개는 선택지로 내지 않음." : "");

    // The field choice (나): the own grave in view.
    public static string ChoiceText(int x, int y, float dist, string lost, bool forStep)
        => $"내 무덤 열기(잃은 물건: {lost}) — ({x},{y}) {dist:F1}칸. 다가가 휘둘러 맞히면 안의 물건이 가방 10번 칸부터 돌아오고 무덤은 사라짐(게임 규칙).{(forStep ? " 지금 단계 recover_grave의 무덤." : "")}";

    // Facts when the step's grave is not there (StallNote / refusal). mine: own graves in view near the tile; others:
    // other players' graves in view near it; seen: the tile is in view now.
    public static string NotThere(int x, int y, bool seen, int others, bool goneKnown)
    {
        if (goneKnown) return $"({x},{y})의 내 무덤은 이미 없어짐(lost_on_down의 state)";
        if (!seen) return "";
        if (others > 0) return $"({x},{y}) 둘레 {SameGraveTiles:F0}칸의 무덤 {others}개는 내 것이 아님(다른 플레이어 것) — 남의 무덤은 열리지 않음";
        return $"({x},{y}) 둘레 {SameGraveTiles:F0}칸에 무덤이 보이지 않음";
    }
}
