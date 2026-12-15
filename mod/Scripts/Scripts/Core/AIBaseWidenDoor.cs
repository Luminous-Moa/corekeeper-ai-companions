// AIBaseWidenDoor — 기지 넓히기 1차 X4 (plan-6 3.5 · 3.6 · 3.7 · 3.8; 4.2 X4): the pure rules of the door step, door_wait and the edge step.
// Unity-free: core-tests BASEWIDENDOOR.
//   DoorsDone      the door step's end: every exit hung · kept · shared · open and every partition door picked · used · gone · left
//   NextDoor       the exit the door step deals with now (the first pending one with a spot; a spot-less pending one is open at once)
//   Hung           a door hung on the item's spot (its holder cleared; a partition door used for it: used, used_at; the items sharing it end)
//   Open           the item left open: its spot to door_wait (the holder's door with it — stored later)
//   Picked         the fallen exit door / a partition door picked by a member (its holder); none found: the exit's ① empty / the partition door gone
//   DoorMember     who should carry the item's door now (① ② ③: the member that has it; ④ ⑤ ⑥: anyone)
//   WaitDrop       a door_wait item dropped (blocked · a door there · widened · cut · hung three times failed): its holder's door to door_store
//   WaitHung       a door_wait item hung (dropped, said)
//   StoreDone      a door_store item put in (or gone from the bag): taken off
//   EdgeStart · EdgeDone · Reseal   the edge step's table of members still to repick (in memory) and the new gaps once
using System;
using System.Collections.Generic;

public static partial class AIBaseWiden
{
    public const int DoorPlaceMax = 3;   // 3.5 '달기': three failures at a spot → open (no next spot in 1차 — HEAD note)
    public const int PickMax = 3;        // 3.6: a partition door's pickup failing three times (a full bag) → left
    public const string SrcFellNone = "fell_none";

    /// <summary>plan-6 3.5 'door 단계 끝 조건': every exit item ended and every partition door ended.</summary>
    public static bool DoorsDone(BasePlanDig d) => d != null && d.LostDoors.TrueForAll(e => e.Ended) && d.PartDoors.TrueForAll(p => p.Ended);

    /// <summary>3.5: the exit item the door step deals with now — the first pending one; one with no spot is left open at once (returned null then).</summary>
    public static WidenLostDoor NextDoor(BasePlanDig d, BasePlanRecord rec, long unix)
    {
        if (d == null) return null;
        foreach (var e in d.LostDoors)
        {
            if (e.Ended || e.Kind == WidenLostDoor.Side) continue;   // side: kept or open by the seal
            if (!e.HasSpot) { Open(d, e, rec, unix); continue; }
            return e;
        }
        return null;
    }

    /// <summary>3.5 '달기': the door hung on e's spot — hung, its holder cleared; part ≥ 0: that partition door used for it (Q6: used, used_at).</summary>
    public static void Hung(BasePlanDig d, WidenLostDoor e, int part)
    {
        if (d == null || e == null) return;
        e.State = WidenLostDoor.Hung; e.Holder = ""; e.Fails = 0;
        if (part >= 0 && part < d.PartDoors.Count) { var p = d.PartDoors[part]; p.State = WidenPartDoor.Used; p.Holder = ""; p.HasUsedAt = true; p.UX = e.SX; p.UY = e.SY; }
    }

    /// <summary>3.5 '⑦' / '3번 실패': e left open — its spot to the record's door_wait (the holder's door with it, the first full look in 1 min).</summary>
    public static void Open(BasePlanDig d, WidenLostDoor e, BasePlanRecord rec, long unix)
    {
        if (d == null || e == null) return;
        e.State = WidenLostDoor.Open;
        if (rec != null && e.HasSpot && !rec.DoorWait.Exists(w => w.X == e.SX && w.Y == e.SY))
            rec.DoorWait.Add(new WidenDoorWait { X = e.SX, Y = e.SY, EW = e.SpotEW, AX = e.AX, AY = e.AY, OX = e.OX, OY = e.OY, Item = ExitItem(d, e.EX, e.EY), Dig = d.Id, Unix = unix, NextUnix = unix + DoorWaitGaps[0], Holder = e.Holder });
        e.Holder = "";
    }

    /// <summary>3.5 ① / 3.6: the fallen exit door picked by member (src fell_pick, holder); member "" — none found near it (fell_none: ① stays empty).</summary>
    public static void PickedExit(WidenLostDoor e, string member)
    {
        if (e == null) return;
        if (string.IsNullOrEmpty(member)) { e.Src = SrcFellNone; return; }
        e.Src = SrcFellPick; e.Holder = member;
    }
    /// <summary>3.6: a partition door picked by member (picked, holder); member "" with gone — not found near it; failed — one more failure (three: left). Returns the state.</summary>
    public static string PickedPart(WidenPartDoor p, string member, bool gone, int fails)
    {
        if (p == null) return "";
        if (!string.IsNullOrEmpty(member)) { p.State = WidenPartDoor.Picked; p.Holder = member; }
        else if (gone) p.State = WidenPartDoor.Gone;
        else if (fails >= PickMax) p.State = WidenPartDoor.Left;
        return p.State;
    }
    /// <summary>The exits whose fallen door still has to be looked for (fell, pending, ① not tried) and the partition doors pending.</summary>
    public static bool PicksLeft(BasePlanDig d) => d != null && (d.LostDoors.Exists(e => e.Kind == WidenLostDoor.Fell && !e.Ended && e.Src == "") || d.PartDoors.Exists(p => p.State == WidenPartDoor.Pending));

    /// <summary>3.5 '맡는 멤버': the member that must carry e's door now — ① the fallen door's holder ② a picked partition door's holder ③ a bag's
    /// owner; "" anyone (④ ⑤ ⑥ — the nearest free member). src: DoorSource's.</summary>
    public static string DoorMember(string src, string member) => src == SrcFellPick || src == SrcPart || src == SrcBag ? member ?? "" : "";

    /// <summary>3.7 깨짐 / 3번 실패: the door_wait item w dropped — its holder's door to door_store (stored later by that member). Returns whether it was there.</summary>
    public static bool WaitDrop(BasePlanRecord rec, WidenDoorWait w, long unix)
    {
        if (rec == null || w == null || !rec.DoorWait.Remove(w)) return false;
        if (w.Holder != "" && w.Item != "")
        {
            var had = rec.DoorStore.Find(x => x.Member == w.Holder && x.Item == w.Item && x.Dig == w.Dig);
            if (had != null) had.N++; else rec.DoorStore.Add(new WidenDoorStore { Member = w.Holder, Item = w.Item, N = 1, Dig = w.Dig, Unix = unix });
        }
        return true;
    }
    /// <summary>3.9 하1: a door_store item done — n put in a chest (or the item gone from the member's bag: n = all): taken off when none left.</summary>
    public static void StoreDone(BasePlanRecord rec, WidenDoorStore s, int n)
    {
        if (rec == null || s == null) return;
        s.N -= Math.Max(1, n);
        if (s.N <= 0) rec.DoorStore.Remove(s);
    }
    /// <summary>3.7: the base moved — the old record's door_wait items forgotten (told once). Returns how many.</summary>
    public static int WaitMoved(BasePlanRecord rec) { if (rec == null) return 0; int n = rec.DoorWait.Count; rec.DoorWait.Clear(); return n; }

    // ------------------------------------------------------------------ 3.8 the edge step

    /// <summary>3.8: the edge step begins — every member with an edge plan is to pick its edge again (the table, in memory).</summary>
    public static void EdgeStart(WidenState s, BasePlanDig d, IEnumerable<string> withPlans)
    {
        if (s == null || d == null) return;
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (withPlans != null) foreach (var m in withPlans) if (!string.IsNullOrEmpty(m)) set.Add(m);
        s.EdgeTable[d.Id] = set;
    }
    /// <summary>3.8: a member's repick ended (repicked, or read with no option: off the table; a window not read: stays). Returns whether any member is left.</summary>
    public static bool EdgeDone(WidenState s, BasePlanDig d, string member, bool stays)
    {
        if (s == null || d == null || !s.EdgeTable.TryGetValue(d.Id, out var set)) return false;
        if (!stays) set.Remove(member ?? "");
        return set.Count > 0;
    }
    /// <summary>3.8: whether member is still to repick for the job.</summary>
    public static bool EdgeWants(WidenState s, BasePlanDig d, string member) => s != null && d != null && s.EdgeTable.TryGetValue(d.Id, out var set) && set.Contains(member ?? "");
    /// <summary>3.8 reseal: the open gap tiles of the new edge plan that were no gap tiles of the old one — written once (resealed false), else none.</summary>
    public static void Reseal(BasePlanDig d, IEnumerable<(int x, int y)> oldGaps, IEnumerable<(int x, int y)> newGaps, Func<(int x, int y), bool> open)
    {
        if (d == null || d.Resealed || newGaps == null) return;
        var old = oldGaps == null ? new HashSet<(int x, int y)>() : new HashSet<(int x, int y)>(oldGaps);
        var l = new List<(int x, int y)>(Tiles(d.Reseal));
        foreach (var t in newGaps) if (!old.Contains(t) && (open == null || open(t)) && !l.Contains(t)) l.Add(t);
        d.Reseal.Clear(); d.Reseal.AddRange(AIBasePlanRules.ToRuns(l));
    }
    /// <summary>
    /// review-impl1 꼭1 (plan-6 3.8 · 3.14): the door places the widening leaves on the edge — every exit item's spot that is not pending (hung ·
    /// shared · open), a kept exit's door tile (a host's door too), the record's door_wait spots. The edge repick holds them as widen places
    /// (never filled, no breach) and never as its own doors (no 'own door off the plan' to move, no host door taken for an AI one).
    /// </summary>
    public static HashSet<(int x, int y)> EdgeKeeps(BasePlanDig d, IEnumerable<(int x, int y)> doorWait)
    {
        var keep = new HashSet<(int x, int y)>();
        if (d != null) foreach (var e in d.LostDoors) { if (e.HasSpot && e.State != WidenLostDoor.Pending) keep.Add((e.SX, e.SY)); if (e.State == WidenLostDoor.Kept) keep.Add((e.EX, e.EY)); }
        if (doorWait != null) foreach (var w in doorWait) keep.Add(w);
        return keep;
    }
    /// <summary>
    /// review-impl1 꼭1: the edge repick's split of the new gap tiles — held: the widen places on them (kept as widen places only, never written as
    /// the AI's edge doors); door: the plan's door when the old one went inside — the first held tile that is an own edge door now (ownDoor: a
    /// door the AI placed, adopted by the pick), else none (a host's door or an empty spot is never the plan's door).
    /// </summary>
    public static (List<(int x, int y)> held, (int x, int y)? door) RepickKeeps(IEnumerable<(int x, int y)> newGaps, ICollection<(int x, int y)> keep, Func<(int x, int y), bool> ownDoor)
    {
        var held = new List<(int x, int y)>(); (int x, int y)? door = null;
        if (newGaps == null || keep == null) return (held, null);
        foreach (var t in newGaps)
        {
            if (!keep.Contains(t) || held.Contains(t)) continue;
            held.Add(t);
            if (!door.HasValue && ownDoor != null && ownDoor(t)) door = t;
        }
        return (held, door);
    }
    /// <summary>
    /// review-impl2 꼭1′: the widen places of the whole record — EdgeKeeps of every job (open or ended: a job before this one keeps its hung door, its
    /// kept host door and its open spot) and every door_wait spot. Any edge pick (a later widen's repick, the host's '/ai edge') holds those on its
    /// new gaps, so an earlier job's door never becomes an 'own door off the plan' to move and a kept host door is never a tile to fill.
    /// </summary>
    public static HashSet<(int x, int y)> WidenPlaces(BasePlanRecord rec)
    {
        var keep = new HashSet<(int x, int y)>();
        if (rec == null) return keep;
        foreach (var d in rec.Digs) keep.UnionWith(EdgeKeeps(d, null));
        foreach (var w in rec.DoorWait) keep.Add((w.X, w.Y));
        return keep;
    }
    /// <summary>review-impl2 하A: the record's door_wait spots with their inside and outside tiles (a made spot's wall never stands there).</summary>
    public static List<(int x, int y)> WaitTiles(BasePlanRecord rec)
    {
        var l = new List<(int x, int y)>();
        if (rec != null) foreach (var w in rec.DoorWait) { l.Add((w.X, w.Y)); l.Add((w.AX, w.AY)); l.Add((w.OX, w.OY)); }
        return l;
    }
    /// <summary>
    /// review-impl2 하H: the widen places a build before X8 (X1 ~ X7) wrote as the AI's edge doors (memory.json edgeDoors) — returns the tiles to hold
    /// as widen places (every widen place in doors) and those to take out of doors: a kept exit's door (the host's), an open spot or a door_wait spot
    /// (no door hung by the widening) — unless the AI remembers placing a door there (myDoors). A hung or shared spot's door stays an edge door.
    /// </summary>
    public static (List<(int x, int y)> widen, List<(int x, int y)> drop) WidenMigrate(BasePlanRecord rec, ICollection<(int x, int y)> doors, ICollection<(int x, int y)> myDoors)
    {
        var widen = new List<(int x, int y)>(); var drop = new List<(int x, int y)>();
        if (rec == null || doors == null || doors.Count == 0) return (widen, drop);
        var notAi = new HashSet<(int x, int y)>();
        foreach (var d in rec.Digs) foreach (var e in d.LostDoors)
        {
            if (e.State == WidenLostDoor.Kept) notAi.Add((e.EX, e.EY));
            if (e.HasSpot && e.State == WidenLostDoor.Open) notAi.Add((e.SX, e.SY));
        }
        foreach (var w in rec.DoorWait) notAi.Add((w.X, w.Y));
        foreach (var d in rec.Digs) foreach (var e in d.LostDoors) if (e.HasSpot && (e.State == WidenLostDoor.Hung || e.State == WidenLostDoor.Shared)) notAi.Remove((e.SX, e.SY));
        var places = WidenPlaces(rec);
        foreach (var t in doors)
        {
            if (!places.Contains(t)) continue;
            widen.Add(t);
            if (notAi.Contains(t) && (myDoors == null || !myDoors.Contains(t))) drop.Add(t);
        }
        return (widen, drop);
    }
    // ------------------------------------------------------------------ X15 (HEAD 2026-11-19 사용자 결정 door_wait): one full look, then a craft goal

    public const int DoorLookMax = 6;   // 하4 · plan-6 3.5 ⑤: a full look opens at most 6 chests
    /// <summary>
    /// X15: the one full look of a door spot left open ended without a door — no more full looks (no hourly chest opening): next_unix never, the
    /// craft judged next ("judge"); the cheap check (a bag, a known chest, a craft with what is there) goes on each minute.
    /// </summary>
    public static void DoorWaitAfterLook(WidenDoorWait w, long unix)
    {
        if (w == null) return;
        w.Step++; w.LookStart = 0; w.NextUnix = long.MaxValue;
        if (w.Craft == "") w.Craft = "judge";
    }
    /// <summary>
    /// X15: can a member make the door at all (the existing preparation path of a craft goal gathers and smelts what is short)? station: a base
    /// station makes a door (no bench: never — the bench is not built, 결정); shorts: the materials short, each smelt-only or not and whether a
    /// station that smelts it is known (no furnace for the copper bar: never). Returns ("want", "") or ("never", what is missing).
    /// </summary>
    public static (string craft, string why) DoorCraftJudge(bool station, IEnumerable<(string item, bool smeltOnly, bool smelter)> shorts)
    {
        if (!station) return ("never", "작업대");
        if (shorts != null) foreach (var s in shorts) if (s.smeltOnly && !s.smelter) return ("never", "화로:" + s.item);   // 하D: the words made by CraftText
        return ("want", "");
    }
    // ------------------------------------------------------------------ review-impl2 꼭C (HEAD 2026-11-19 사용자 답): the craft goal given again a few times

    public const int CraftTries = 3;                 // 답1: the craft goal given at most 3 times (the first included)
    public const long CraftAgainSeconds = 1800;      // 답1: 30 min after the goal was seen gone (changed, failed, ended without a door, its member left)
    public const long CraftJudgeSeconds = 300;       // 답2: a never judged again every 5 min (a bench or a furnace built later: made again)
    public const string CraftGoal = "goal:", CraftAgain = "again", CraftGaveUp = "gaveup";
    /// <summary>
    /// 꼭C: the craft state's watch, each look (Craft: judge · want · never · goal:&lt;member&gt; · again · gaveup). goal: — the member still on its door
    /// goal (holderOn: in the world with a basewiden goal) stays; else again (from now) — an older file's goal: with no craft_at is taken up at once. again —
    /// 30 min on: want, or gaveup once 3 goals were given. never — every 5 min "rejudge" (the caller judges again: CraftJudged). Returns what happened:
    /// "" nothing · "gone" · "want" · "gaveup" · "rejudge".
    /// </summary>
    public static string CraftWatch(WidenDoorWait w, long unix, Func<string, bool> holderOn)
    {
        if (w == null || w.Craft == null) return "";
        if (w.Craft.StartsWith(CraftGoal, StringComparison.Ordinal))
        {
            string m = w.Craft.Substring(CraftGoal.Length);
            if (w.CraftAt != 0 && holderOn != null && holderOn(m)) return "";
            if (w.CraftN < 1) w.CraftN = 1;
            if (w.CraftAt == 0) return CraftNext(w, unix);
            w.Craft = CraftAgain; w.CraftAt = unix;
            return "gone";
        }
        if (w.Craft == CraftAgain && unix - w.CraftAt >= CraftAgainSeconds) return CraftNext(w, unix);
        if (w.Craft == "never" && unix - w.CraftAt >= CraftJudgeSeconds) { w.CraftAt = unix; return "rejudge"; }
        return "";
    }
    static string CraftNext(WidenDoorWait w, long unix)
    {
        CraftBagsAgain(w);   // review-impl3 꼭E: the 30 min count ended — the bags' refusals cleared (the cheap check tries them: hung, or 3 failures drop the spot)
        if (w.CraftN >= CraftTries) { w.Craft = CraftGaveUp; w.CraftAt = unix; return "gaveup"; }
        w.Craft = "want"; w.CraftAt = unix;
        return "want";
    }
    /// <summary>꼭C: a craft goal given to member now (one more of the 3).</summary>
    public static void CraftGiven(WidenDoorWait w, string member, long unix)
    {
        if (w == null) return;
        w.Craft = CraftGoal + (member ?? ""); w.CraftAt = unix; w.CraftN++;
    }
    /// <summary>
    /// 꼭C 답2: the craft judged (DoorCraftJudge's craft) — first (judge) or again (never every 5 min). A never that can be made now starts over: want,
    /// the goals counted from 0. Returns whether to tell: "never" (the first never), "again" (a never made again), "" nothing (a never still never: quiet).
    /// </summary>
    public static string CraftJudged(WidenDoorWait w, string craft, long unix)
    {
        if (w == null) return "";
        bool first = w.Craft == "judge" || w.Craft == "";
        w.CraftAt = unix;
        if (craft == "never") { w.Craft = "never"; return first ? "never" : ""; }
        w.Craft = "want"; CraftBagsAgain(w);   // review-impl3 꼭E: the bag doors tried again by the cheap check
        if (first) return "";
        w.CraftN = 0;
        return "again";
    }
    /// <summary>하C: whether any member knows a station of one of kinds (each member's own memory and view: WidenMember.Stations).</summary>
    public static bool StationKnown(IEnumerable<string> kinds, IEnumerable<WidenMember> members)
    {
        if (kinds == null || members == null) return false;
        foreach (var m in members) if (m?.Stations != null) foreach (var k in kinds) if (m.Stations.Contains(k)) return true;
        return false;
    }
    /// <summary>꼭C 답3: the craft goal's source — what the upper LLM sees as goal_now.by (neither host nor llm: a word that says what it is for, no code word).</summary>
    public const string CraftSourceHead = "기지 넓히기: ";
    public static string CraftSourceOf(int x, int y) => $"{CraftSourceHead}출구 ({x},{y})에 달 문 만들기(다른 일이 급하면 바꿔도 됨)";
    public static bool IsCraftSource(string source) => source != null && source.StartsWith(CraftSourceHead, StringComparison.Ordinal);
    /// <summary>꼭C 답3: what the upper LLM sees of the craft goal (goal_now.note) — what it is for in words, no code word.</summary>
    public static string CraftNote(int x, int y) => $"기지 출구 ({x},{y})에 달 문 만들기 — 기지 넓히기가 맡긴 일(다른 일이 급하면 바꿔도 됨)";
    /// <summary>하D: the words of the craft goal, the items by their Korean names (name: ObjectID name → the game's Korean name).</summary>
    public static string CraftText(string kind, int x, int y, string why, string member, string item, Func<string, string> name)
    {
        string N(string s) => name != null ? name(s) ?? s : s;
        string at = $"[기지 설계] ({x},{y}) 출구";
        switch (kind)
        {
            case "never":
                if (why != null && why.StartsWith("화로:", StringComparison.Ordinal))
                    return $"{at}에 달 문의 재료인 {AIBasePlanAsk.With(N(why.Substring(3)), "를")} 만들 화로를 아무도 몰라서 열어 둘게. 화로가 생기면 다시 만들고, 문이나 재료를 AI에게 주거나 기지 상자에 넣어 주면 찾아서 달게.";
                return $"{at}에 달 문을 만들 작업대가 기지에 없어서 열어 둘게. 작업대가 생기면 다시 만들고, 문이나 재료를 AI에게 주거나 기지 상자에 넣어 주면 찾아서 달게.";
            case "give": return $"{at}에 달 문이 없어서 {AIBasePlanAsk.With(member, "가")} {AIBasePlanAsk.With(N(item), "를")} 만들게 — 모자란 재료는 구해 오고, 만들면 그 자리에 달게.";
            case "again": return $"{at}에 달 문을 만들 시설이 이제 있어서 다시 만들어 볼게.";
            case "gaveup": return $"{at}에 달 문을 {CraftTries}번 만들려 했지만 못 만들어서 열어 둘게. 문을 AI에게 주거나 기지 상자에 넣어 주면 찾아서 달게.";
            default: return "";
        }
    }
    /// <summary>review-impl2 꼭B: the door craft goal counts what it makes from now (more) — a total would end at once on a door already in the bag.</summary>
    public const string CraftCountIs = AIGoalCount.More;
    /// <summary>review-impl2 꼭B: give the craft goal only when no door is there to hang — a bag (this member's or a free member's) or a known chest
    /// (the cheap check hangs that one); a chest a source refused this round (in skip: the host's share) counts as none, a door in a bag always counts
    /// (꼭C 위험 2: a door made by the goal before and not hung yet is never made again) — a refused one holds it too, counted as a try (review-impl3 꼭E).</summary>
    public static bool CraftGive(WidenDoorWait w, DoorFacts f) => CraftHeld(w, f) == "";   // review-impl3 꼭E: a refused bag door is counted as a try (CraftHeld)
    /// <summary>X15: the member to give the craft goal — the nearest to the spot that can take work now and has no goal (null: none now, asked again later).</summary>
    public static string CraftMember(IList<WidenMember> members, WidenState s, long unix, int x, int y)
    {
        WidenMember best = null; float bd = float.MaxValue;
        if (members != null) foreach (var m in members) if (m.Idle && FreeNow(m, s, unix)) { float d = (m.X - x) * (m.X - x) + (m.Y - y) * (m.Y - y); if (d < bd) { bd = d; best = m; } }
        return best?.Name;
    }

    // ------------------------------------------------------------------ review-impl3 꼭D · 꼭E

    /// <summary>
    /// review-impl3 꼭D: a door_wait item hung — off the list, and the exit item left open on that spot (any job) becomes hung: the door is the
    /// widening's own (WidenMigrate never takes it out of the edge doors, EdgeKeeps · OpenLeft read it as hung). Returns whether it was there.
    /// </summary>
    public static bool WaitHung(BasePlanRecord rec, WidenDoorWait w)
    {
        if (rec == null || w == null || !rec.DoorWait.Remove(w)) return false;
        foreach (var d in rec.Digs) foreach (var e in d.LostDoors)
            if (e.HasSpot && e.SX == w.X && e.SY == w.Y && e.State == WidenLostDoor.Open) { e.State = WidenLostDoor.Hung; e.Holder = ""; e.Fails = 0; }
        return true;
    }
    /// <summary>
    /// review-impl3 꼭D: the X1 ~ X7 move (WidenMigrate) is done once per memory.json — a file marked moved, or one holding widen places (written by X8
    /// on, which never wrote widen places as edge doors), is never moved again; only an unmarked file with no widen places (X1 ~ X7) is.
    /// </summary>
    public static bool WidenMovedAlready(bool mark, int widenCount) => mark || widenCount > 0;

    public const string HeldDoor = "door", HeldRefused = "refused";
    /// <summary>
    /// review-impl3 꼭E: why no craft goal now — "" give it; "door": a door to hang that no source refused (a bag, a known chest: the cheap check
    /// takes it); "refused": only bag doors whose source was refused (the cheap check failed on them since the count began) — the caller counts it
    /// as one try (CraftRefused), so the count ends by its rule (3, then told once) and no second door is made.
    /// </summary>
    public static string CraftHeld(WidenDoorWait w, DoorFacts f)
    {
        if (w == null || f == null) return HeldDoor;
        var bags = new List<string>(); var chests = new List<string>();
        foreach (var b in f.Bags) if (b.n > 0) bags.Add(SourceBag(b.member));
        foreach (var c in f.KnownChests) if (c.n > 0) chests.Add(SourceChest(c.x, c.y));
        if (DoorWaitFresh(w, bags).Count > 0 || DoorWaitFresh(w, chests).Count > 0) return HeldDoor;
        return bags.Count > 0 ? HeldRefused : "";
    }
    /// <summary>review-impl3 꼭E: a refused bag door held the goal — counted as one of the 3 (again, 30 min from now; its refusal cleared then).</summary>
    public static void CraftRefused(WidenDoorWait w, long unix)
    {
        if (w == null) return;
        w.Craft = CraftAgain; w.CraftAt = unix; w.CraftN++;
    }
    /// <summary>review-impl3 꼭E: the bags' refusals cleared (the 30 min count ended, the craft judged 'can make') — the cheap check tries those doors again.</summary>
    public static void CraftBagsAgain(WidenDoorWait w) { if (w != null) w.Skip.RemoveAll(s => s != null && s.StartsWith("bag:", StringComparison.Ordinal)); }

    // ------------------------------------------------------------------ X13 (review-impl1 하): the smaller fixes

    /// <summary>하1 (plan-6 3.5 ③ · '맡는 멤버'): a member that can take the work now — in the world and the base, no fight, down, danger, other skill,
    /// wall-limit goal, host work (고침2), not resting (failed starts). The same test DoorWant uses.</summary>
    public static bool FreeNow(WidenMember m, WidenState s, long unix) =>
        m != null && m.InWorld && m.InBase && !m.Combat && !m.Down && !m.Danger && !m.Busy && !m.Host && !m.Limit && (s == null || !s.Resting(m.Name, unix));   // 고침2: not while it works what the host asked
    /// <summary>하1: ③'s bags — the worker's own (it runs the door skill: busy) and the members that can take the work now, nearest to (x, y) first.
    /// A resting / far / busy member's door is never ③ (no turn that ends 'that member hangs it' every 2 min): ④ ~ ⑥ go on.</summary>
    public static List<(string member, int n)> DoorBags(IList<WidenMember> members, string me, WidenState s, long unix, float x, float y)
    {
        var l = new List<(string member, int n, float d)>();
        if (members != null) foreach (var m in members) if (m.Doors > 0 && (m.Name == me || FreeNow(m, s, unix))) l.Add((m.Name, m.Doors, (m.X - x) * (m.X - x) + (m.Y - y) * (m.Y - y)));
        l.Sort((a, b) => a.d.CompareTo(b.d));
        return l.ConvertAll(b => (b.member, b.n));
    }

    public const long EdgeFarSeconds = 30, EdgeTableWaitSeconds = 5;
    /// <summary>하3: a member's edge repick for the job is due (a far one tries again only every 30 s).</summary>
    public static bool EdgeDue(WidenState s, BasePlanDig d, string member, long unix) => s == null || d == null || !s.EdgeNext.TryGetValue(d.Id + "|" + member, out long at) || unix >= at;
    /// <summary>하3: the member was far (the window not read) — stays in the table, tried again in 30 s; true the first time (logged once, never saved).</summary>
    public static bool EdgeFar(WidenState s, BasePlanDig d, string member, long unix)
    {
        if (s == null || d == null) return false;
        string k = d.Id + "|" + member; bool first = !s.EdgeNext.ContainsKey(k);
        s.EdgeNext[k] = unix + EdgeFarSeconds;
        return first;
    }
    /// <summary>하12: the edge table lost by a restart is made again only 5 s after the step's first look (every member's own look has come).</summary>
    public static bool EdgeTableDue(WidenState s, BasePlanDig d, long unix)
    {
        if (s == null || d == null) return true;
        if (!s.EdgeTableWait.TryGetValue(d.Id, out long at)) s.EdgeTableWait[d.Id] = at = unix;
        return unix - at >= EdgeTableWaitSeconds;
    }

    /// <summary>하13 (plan-6 3.11): the line of an exit left open for no door — why as the door skill says it (재료(…) · 작업대가 없어 · other).</summary>
    public static string NoDoorText(int sx, int sy, string why)
    {
        why = why ?? "";
        string what = why == "" ? "만들 재료도 없어서" : why.StartsWith("재료(", StringComparison.Ordinal) ? $"만들 {why}도 모자라서" : why == "작업대가 없어" ? "만들 작업대도 없어서" : $"만들지도 못해서({why})";
        return $"[기지 설계] ({sx},{sy})에 달 문이 없고 {what} 열어 뒀어. 문이나 재료를 AI에게 주거나 기지 상자에 넣어 주면 찾아서 달게(상자는 늦어도 한 시간 안에 열어 봐).";
    }

    /// <summary>
    /// 하8 (plan-6 3.9 길 규칙 7, a local stand-in): a chest on c keeps its walkable 4-neighbours joined to each other through the ring of 8 round c
    /// (walk: a tile one can walk now) — never a chest that cuts a corridor 1 wide or a room in two.
    /// </summary>
    public static bool ChestSpotLocalOk((int x, int y) c, Func<(int x, int y), bool> walk)
    {
        if (walk == null) return true;
        var ring = new HashSet<(int x, int y)>();
        for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++) if ((dx != 0 || dy != 0) && walk((c.x + dx, c.y + dy))) ring.Add((c.x + dx, c.y + dy));
        var four = new List<(int x, int y)>();
        foreach (var q in new[] { (c.x + 1, c.y), (c.x - 1, c.y), (c.x, c.y + 1), (c.x, c.y - 1) }) if (ring.Contains(q)) four.Add(q);
        if (four.Count <= 1) return true;
        var seen = new HashSet<(int x, int y)> { four[0] }; var q0 = new Queue<(int x, int y)>(); q0.Enqueue(four[0]);
        while (q0.Count > 0) { var t = q0.Dequeue(); foreach (var n in new[] { (t.x + 1, t.y), (t.x - 1, t.y), (t.x, t.y + 1), (t.x, t.y - 1) }) if (ring.Contains(n) && seen.Add(n)) q0.Enqueue(n); }
        return four.TrueForAll(seen.Contains);
    }

    /// <summary>3.8 reseal: the tiles a seal after the edge walls — the reseal tiles still open (and no wall nor door now): ResealPlan's walls.</summary>
    public static List<(int x, int y)> ResealTargets(BasePlanDig d, Func<int, int, SealCell> cell, IEnumerable<(int x, int y)> doorWait = null, IEnumerable<(int x, int y)> baseNow = null)
    {
        var p = new SealPlan(); ResealPlan(d, p, cell, doorWait, baseNow); return p.Walls;
    }
    /// <summary>
    /// 3.8 reseal (X9, review-impl1 꼭2 · 하11): the seal after the edge into p — each reseal tile still open that is no place left open on purpose
    /// (the job's door spots, keeps and exit tiles, left_open, the record's door_wait spots) nor the original way in (rim0 beside an open B0 tile,
    /// as SealTiles' WayIn): three failures there → left open (told once by SealNote, like the seal's), a pull kind (floor, tilled ground, a
    /// person's object, lava) → left open with its why (never a silent hole), a natural object → broken first, else a wall. A tile not read waits.
    /// So the reseal always ends: every tile is walled or left open.
    /// </summary>
    public static void ResealPlan(BasePlanDig d, SealPlan p, Func<int, int, SealCell> cell, IEnumerable<(int x, int y)> doorWait, IEnumerable<(int x, int y)> baseNow)
    {
        if (d == null || p == null || cell == null) return;
        var l = new List<(int x, int y)>();
        // X7 (review 하9): never a tile the seal leaves open on purpose — the job's door spots and keeps, left_open, the record's door_wait spots
        var x0 = StillLeftOpen(d, p, cell);
        foreach (var e in d.LostDoors) { if (e.HasSpot) x0.Add((e.SX, e.SY)); if (e.HasKeep) x0.Add((e.KX, e.KY)); x0.Add((e.EX, e.EY)); }
        if (doorWait != null) foreach (var w in doorWait) x0.Add(w);
        var rim = new HashSet<(int x, int y)>(Tiles(d.Rim0)); var b0 = d.Snap ? Base0Of(d, baseNow) : new HashSet<(int x, int y)>();
        bool WayIn((int x, int y) n)
        {
            if (!d.Snap || !rim.Contains(n)) return false;
            for (int k = 0; k < 4; k++) { var b = (n.x + Qx[k], n.y + Qy[k]); if (!b0.Contains(b)) continue; var c = cell(b.Item1, b.Item2); if (c.Code != 'D' && OpenCell(c)) return true; }
            return false;
        }
        foreach (var t in new HashSet<(int x, int y)>(Tiles(d.Reseal))) if (!x0.Contains(t) && !WayIn(t)) l.Add(t);
        l.Sort((a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
        foreach (var t in l)
        {
            var c = cell(t.x, t.y);
            if (c.Code == '\0' || c.Code == '?') { p.Unknown.Add(t); continue; }
            if (c.Code == 'D' || !OpenCell(c)) continue;
            p.R.Add(t);
            if (FailsAt(d, t) >= SealFailMax) { p.LeftOpen.Add((t, "세 번 막지 못함")); continue; }
            var kind = SealKind(c);
            if (kind == SealKindOf.Pull) { p.LeftOpen.Add((t, PullWhy(c))); continue; }
            p.Walls.Add(t); if (kind == SealKindOf.Break) p.Breaks.Add(t);
        }
    }
}
