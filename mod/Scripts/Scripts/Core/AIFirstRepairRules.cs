// AIFirstRepairRules — 수리대 챙기기 (2026-11-20, 설계 work/2026-11/2026-11-20-수리대-설계.md 0장·2장·3장, 검수 6절): the rules of the first
// repair station, Unity-free (core-tests FIRSTREPAIR). The game side (AIFirstRepair.cs) gathers the facts and keeps the per-world state here.
//   first_repair_station   the plan report's field (after base) while no repair station was ever placed in a world base's reach (128 tiles,
//                          the placed-object ledger's firsts) — one of three forms: Fb (the station in this member's bag) > Fc (a shared chest
//                          holds one this member may take) > F (Wood 5 · CopperBar 5 in bag + shared). Carried only when ① the ledger is
//                          known and has no first, ③ no 받음 / 따름 host order and the goal is not the host's, ④ no other member waits on an
//                          answer to a report that carried it, plans or holds it as a goal, or carries one in its bag, ⑤ the member is near the
//                          main base (InMain; a world base set), ⑥ the report is plan_done / goal_done or one with no goal and no plan.
//   repair_station_note    once one was placed: every member's report while no repair station of the board stands in a world base's reach and
//                          this member's bag holds none (facts only; no lock, ⑤ or ⑥).
//   the place fails        a place SalvageAndRepairStation goal that ends blocked / exhausted counts (cancelled · system do not); 2 → Fb · Fc
//                          rest 30 min for that member.
//   the first notice       an AI placing it in a base's reach (not a person's moved here) when the ledger had no first: one host chat line.
// firstrepair.off (AIPlayers/): nothing of it — no field, no note, no notice, no ToPlace, no slot order, no first written (the bytes as before).
using System;
using System.Collections.Generic;

public struct FirstRepairMat { public string Item; public int Need, Bag, Shared; }

public sealed class FirstRepairFacts
{
    public bool On = true;
    public bool LedgerKnown;          // ① the world's placed-object ledger read and not broken
    public bool LineOpen;             // a repair station that stood in a base is gone and not settled: the report has its line
    public bool EverPlaced;           // ① its firsts has SalvageAndRepairStation
    public bool HostBusy;             // ③ a 받음 / 따름 host order, or the goal is the host's
    public string Trigger = "";       // ⑥
    public bool GoalReal, PlanActive; // ⑥ idle: neither
    public bool BaseSet, Near;        // ⑤ a world base set; the member in the main base (InMain)
    public bool OtherWaiting;         // ④ (a) another member's report carried the field and waits on its answer
    public bool OtherPlans;           // ④ (b) another member's plan (the steps left) or goal crafts / places it
    public bool StationInOtherBag;    // ④ (c) another member carries one
    public bool StationInMyBag;       // Fb
    public string ChestKey = "";      // Fc: a shared chest holding one this member may take ("" none)
    public int ChestN;                // how many there it may take
    public bool StationInChestAny;    // a board chest holds one (another's share too): F to no one
    public bool Resting;              // the place-fail rest of this member (Fb · Fc)
    public List<FirstRepairMat> Mats = new List<FirstRepairMat>();   // ② the recipe with bag / shared
    public bool BoardStationInBase;   // the note: a repair station of the board stands in a world base's reach
    public bool MemoryStationInBase;  // 고침 중-1: one this member remembers standing in a world base's reach (AIMemory: a placing goes in at once)
    public bool JustPlaced;           // 고침 중-1: a first was recorded or a placing confirmed less than NoteQuietSeconds ago (the board follows later)
}

public sealed class FirstRepairPick
{
    public string Field = "", Text = "", Why = "";
    public char Form;                 // 'F' · 'b' (Fb) · 'c' (Fc) · 'N' (the note) · '\0' none
    public bool Carry => Form == 'F' || Form == 'b' || Form == 'c';
}

/// <summary>The per-world state: the reports that carried the field and wait on an answer, the place fails, the last log reason.</summary>
public sealed class FirstRepairState
{
    public string World;
    readonly Dictionary<string, (int report, float at)> _waiting = new Dictionary<string, (int, float)>(StringComparer.Ordinal);
    readonly Dictionary<string, int> _fails = new Dictionary<string, int>(StringComparer.Ordinal);
    readonly Dictionary<string, float> _rest = new Dictionary<string, float>(StringComparer.Ordinal);
    readonly Dictionary<string, string> _why = new Dictionary<string, string>(StringComparer.Ordinal);
    float _placedAt = float.NegativeInfinity;   // 고침 중-1: the last first recorded / placing confirmed (any member)
    public int WaitingCount => _waiting.Count;
    public int FailsOf(string me) => _fails.TryGetValue(me ?? "", out int n) ? n : 0;

    /// <summary>Another world: everything starts again (하-2). True when it changed.</summary>
    public bool Sync(string world)
    {
        if (string.Equals(World, world, StringComparison.Ordinal)) return false;
        Clear(); World = world; return true;
    }
    public void Clear() { _waiting.Clear(); _fails.Clear(); _rest.Clear(); _why.Clear(); _placedAt = float.NegativeInfinity; World = null; }
    /// <summary>고침 중-1: a first was recorded, or a member's placing of the station confirmed, now.</summary>
    public void NotePlaced(float now) => _placedAt = now;
    /// <summary>고침 중-1: within NoteQuietSeconds of the last NotePlaced — the note is not carried (the board catches up by then).</summary>
    public bool JustPlaced(float now) => now >= _placedAt && now - _placedAt < AIFirstRepairRules.NoteQuietSeconds;

    /// <summary>A report of me went: the one before it no longer waits; this one waits when it carried the field.</summary>
    public void Sent(string me, int report, float now, bool carried)
    {
        if (string.IsNullOrEmpty(me)) return;
        _waiting.Remove(me);
        if (carried) _waiting[me] = (report, now);
    }
    /// <summary>An answer to me came (applied or not).</summary>
    public void Answered(string me) { if (me != null) _waiting.Remove(me); }
    /// <summary>A report of me was lost before acceptance: release its wait only when it matches report.</summary>
    public void Lost(string me, int report)
    {
        if (string.IsNullOrEmpty(me) || report <= 0) return;
        if (_waiting.TryGetValue(me, out var w) && w.report == report) _waiting.Remove(me);
    }
    /// <summary>④ (a): another member in the world waits on an answer to a report that carried the field, younger than 180 s.</summary>
    public bool OtherWaiting(string me, float now, Func<string, bool> inWorld)
    {
        foreach (var kv in _waiting)
        {
            if (kv.Key == me || now - kv.Value.at >= AIFirstRepairRules.WaitSeconds || now < kv.Value.at) continue;
            if (inWorld != null && !inWorld(kv.Key)) continue;
            return true;
        }
        return false;
    }
    public bool Resting(string me, float now) => _rest.TryGetValue(me ?? "", out float until) && now < until;
    /// <summary>A goal of me ended: a place SalvageAndRepairStation that ended blocked / exhausted counts (하-A); the second starts 30 min of
    /// rest (the count starts again). The log line, or null when nothing counted.</summary>
    public string Ended(string me, bool placeStation, string outcome, float now)
    {
        if (string.IsNullOrEmpty(me) || !placeStation || !AIFirstRepairRules.CountsAsFail(outcome)) return null;
        if (_rest.TryGetValue(me, out float until) && now >= until) _rest.Remove(me);
        int n = FailsOf(me) + 1;
        if (n >= AIFirstRepairRules.FailsToRest)
        {
            _fails.Remove(me); _rest[me] = now + AIFirstRepairRules.RestSeconds;
            return $"place failed {n}/{AIFirstRepairRules.FailsToRest} ({outcome}) — Fb · Fc rest {AIFirstRepairRules.RestSeconds / 60} min";
        }
        _fails[me] = n;
        return $"place failed {n}/{AIFirstRepairRules.FailsToRest} ({outcome})";
    }
    /// <summary>The log reason changed for me (a line only then).</summary>
    public bool WhyChanged(string me, string why)
    {
        me = me ?? "";
        if (_why.TryGetValue(me, out string was) && was == why) return false;
        _why[me] = why; return true;
    }
}

public static class AIFirstRepairRules
{
    public const string Item = "SalvageAndRepairStation";
    public const string OffFile = "firstrepair.off";
    public const string Field = "first_repair_station", NoteField = "repair_station_note";
    public static string FieldOf(char form)
    {
        switch (form)
        {
            case 'F':
            case 'b':
            case 'c': return Field;
            case 'N': return NoteField;
            default: return "";
        }
    }
    public const float WaitSeconds = 180f;      // ④ (a): the planner's answer age limit
    public const int FailsToRest = 2;           // 중-5
    public const float RestSeconds = 30 * 60f;  // 중-5
    public const float NoteQuietSeconds = 10f;  // 고침 중-1 (HEAD): no note this long after a first / a placing (the board's 2 s upload follows)
    public static readonly FirstRepairMat[] DefaultRecipe = { new FirstRepairMat { Item = "Wood", Need = 5 }, new FirstRepairMat { Item = "CopperBar", Need = 5 } };

    const string Head = "월드에 수리대(분해 및 수리 작업대, SalvageAndRepairStation)를 아직 놓은 적 없음. ";

    /// <summary>A world base's reach: the placed-object ledger's (AIPlacedObjects.NearBase, 128 tiles of any world base).</summary>
    public static bool NearBase(int x, int y, IEnumerable<(int x, int y)> bases) => AIPlacedWalls.NearAny(x, y, bases);
    /// <summary>⑥: plan_done · goal_done, or a report with no goal and no plan (idle).</summary>
    public static bool CarryTrigger(string trigger, bool goalReal, bool planActive) => trigger == "plan_done" || trigger == "goal_done" || !goalReal && !planActive;
    /// <summary>③: a 받음 or 따름 host order (no source match, no 180 s limit; 미룸 · 막힘 do not count), or the goal is the host's.</summary>
    public static bool HostBusy(IEnumerable<string> orderStates, bool hostGoal)
    {
        if (hostGoal) return true;
        if (orderStates != null) foreach (var s in orderStates) if (s == "받음" || s == "따름") return true;
        return false;
    }
    /// <summary>하-A: only blocked and exhausted are a failed place (cancelled · system · completed · unknown are not).</summary>
    public static bool CountsAsFail(string outcome) => outcome == "blocked" || outcome == "exhausted";
    /// <summary>④ (b): the goal, or the plan's steps from the running one on, craft or place the station.</summary>
    public static bool PlansStation(string goalDo, string goalItem, IList<PlanStep> steps, int index)
    {
        if (IsStationStep(goalDo, goalItem)) return true;
        if (steps == null) return false;
        for (int i = Math.Max(0, index); i < steps.Count; i++) if (steps[i] != null && IsStationStep(steps[i].Do, steps[i].Item)) return true;
        return false;
    }
    static bool IsStationStep(string d, string item) => (d == "craft" || d == "place") && string.Equals(item, Item, StringComparison.Ordinal);
    /// <summary>②: every material of the recipe in bag + shared (CopperBar only; ore is no bar).</summary>
    public static bool MatsReady(IList<FirstRepairMat> mats)
    {
        if (mats == null || mats.Count == 0) return false;
        foreach (var m in mats) if (Math.Max(0, m.Bag) + Math.Max(0, m.Shared) < m.Need) return false;
        return true;
    }

    // ---- the words (재생 시뮬 6-1, 메모 2.1 · 3.1)
    public static string TextF(IList<FirstRepairMat> mats) => Head + "재료가 모였음: " + MatWords(mats, "공용 상자");
    public const string TextFb = Head + "수리대가 가방에 있음";
    public static string TextFc(string chest, int n) => Head + $"공용 상자 {chest}에 수리대 {Math.Max(1, n)}";
    public static string TextN(IList<FirstRepairMat> mats) => "기지에 분해 및 수리 작업대(SalvageAndRepairStation)가 없음(전에 놓은 것이 보이지 않음). 있으면 닳은 장비를 폐품 조각으로 수리·분해할 수 있음. 기본 작업대에서 " + MatWords(mats, "공용");
    static string MatWords(IList<FirstRepairMat> mats, string shared)
    {
        var l = new List<string>();
        foreach (var m in mats ?? (IList<FirstRepairMat>)DefaultRecipe) l.Add($"{m.Item} {m.Need}(가방 {Math.Max(0, m.Bag)}·{shared} {Math.Max(0, m.Shared)})");
        return string.Join("·", l);
    }
    /// <summary>The first notice (HEAD 결정 1: a direction word, no tiles).</summary>
    public static string Notice(string dir) => (string.IsNullOrEmpty(dir) || dir == "가운데" ? "기지 가운데에" : $"기지 {dir}쪽에") + " 분해 및 수리 작업대를 놓았어요. 닳은 장비는 여기서 고칠 수 있어요.";

    /// <summary>What the report carries for this member (Form '\0': nothing; Why: the reason, for the log line).</summary>
    public static FirstRepairPick Decide(FirstRepairFacts f)
    {
        FirstRepairPick None(string why) => new FirstRepairPick { Why = why };
        if (f == null || !f.On) return None("firstrepair.off");
        if (!f.LedgerKnown) return None("장부 모름(못 읽음·깨짐)");
        if (f.LineOpen) return None("사라진 수리대의 줄이 있음(state.world.base_gone)");
        if (f.EverPlaced)
        {
            if (f.BoardStationInBase) return None("놓은 적 있음, 기지에 수리대 있음");
            if (f.MemoryStationInBase) return None("놓은 적 있음, 기억에 기지 수리대 있음");
            if (f.JustPlaced) return None("놓은 적 있음, 방금 놓음(게시판 따라오는 중)");
            if (f.StationInMyBag) return None("놓은 적 있음, 가방에 수리대 있음");
            return new FirstRepairPick { Form = 'N', Field = NoteField, Text = TextN(f.Mats), Why = "놓은 적 있음, 기지에 수리대 없음 — 권유 줄" };
        }
        if (f.BoardStationInBase) return None("기지에 수리대 있음(게시판 동기화)");
        if (f.HostBusy) return None("호스트 지시(받음·따름) 또는 호스트 목표");
        if (!CarryTrigger(f.Trigger, f.GoalReal, f.PlanActive)) return None($"보고 종류 {f.Trigger}(계획·목표 도중)");
        if (!f.BaseSet) return None("월드 기지 없음");
        if (!f.Near) return None("멀리 있음(기지 근처 아님)");
        if (f.OtherWaiting) return None("잠금: 다른 멤버의 칸 실은 보고가 답을 기다림");
        if (f.OtherPlans) return None("잠금: 다른 멤버의 계획·목표에 수리대");
        if (f.StationInMyBag) return f.Resting ? None("놓기 실패 쉼(가방 수리대)") : new FirstRepairPick { Form = 'b', Field = Field, Text = TextFb, Why = "가방에 수리대(Fb)" };
        if (f.StationInOtherBag) return None("잠금: 다른 멤버 가방에 수리대");
        if (!string.IsNullOrEmpty(f.ChestKey)) return f.Resting ? None("놓기 실패 쉼(상자 수리대)") : new FirstRepairPick { Form = 'c', Field = Field, Text = TextFc(f.ChestKey, f.ChestN), Why = "공용 상자에 수리대(Fc)" };
        if (f.StationInChestAny) return None("공용 상자에 수리대(남의 몫)");
        if (!MatsReady(f.Mats)) return None("재료 모자람");
        return new FirstRepairPick { Form = 'F', Field = Field, Text = TextF(f.Mats), Why = "재료 모임(F)" };
    }

    /// <summary>The report's field: ,"field":"text", ("" none).</summary>
    public static string Json(FirstRepairPick p, Func<string, string> esc) => p == null || p.Form == '\0' ? "" : $"\"{p.Field}\":\"{(esc == null ? p.Text : esc(p.Text))}\",";

    /// <summary>
    /// 2.4: what a placing does — record: put the first into the ledger (a base's reach only: 중-4); tell: the host notice (an AI's own
    /// placing, not a person's moved here, and only when the first is new). The ledger not known (broken / not read): neither (하-3).
    /// </summary>
    public static (bool record, bool tell) Placed(bool ledgerKnown, bool nearBase, bool movedPerson, bool hadFirst)
    {
        if (!ledgerKnown || !nearBase) return (false, false);
        return (!hadFirst, !hadFirst && !movedPerson);
    }

    /// <summary>
    /// 고침 하-3: Fc's chest — of the chests holding the station (key, how many seen there, what this member may take there: the share cap),
    /// the first whose station is not another's share; n: what it may take there. any: some chest holds one (another's share too).
    /// </summary>
    public static (string key, int n, bool any) PickChest(IList<(string key, int seen, int may)> chests)
    {
        string key = ""; int n = 0; bool any = false;
        if (chests != null)
            foreach (var c in chests)
            {
                if (c.seen <= 0) continue;
                any = true;
                if (key == "" && c.may > 0) { key = c.key; n = Math.Min(c.may, c.seen); }
            }
        return (key, n, any);
    }

    /// <summary>
    /// S2 (고침 하-4: Core, so the off bytes are tested through it): the main base's design input gets the station to place while none was
    /// ever placed and the ledger is known; off, another base, placed once, the ledger not known or already there: the list untouched. True:
    /// put in.
    /// </summary>
    public static bool PlanInput(List<(string item, int w, int h)> toPlace, string baseId, string mainId, bool on, bool ledgerKnown, bool everPlaced, int w, int h)
    {
        if (!on || toPlace == null || baseId != mainId || !ledgerKnown || everPlaced || toPlace.Exists(p => p.item == Item)) return false;
        toPlace.Add((Item, Math.Max(1, w), Math.Max(1, h)));
        return true;
    }

    /// <summary>S1 (중-3): the slots near which a repair station goes first — the seen / placed workbench and anvil slots of the design.</summary>
    public static List<(int x, int y)> NearSlots(IEnumerable<BasePlanSlot> slots)
    {
        var l = new List<(int x, int y)>();
        if (slots == null) return l;
        foreach (var s in slots)
            if (s != null && (s.State == BasePlanSlot.Placed || s.By == "seen") && (s.Item.EndsWith("WorkBench", StringComparison.OrdinalIgnoreCase) || s.Item.EndsWith("Workbench", StringComparison.OrdinalIgnoreCase) || s.Item.EndsWith("Anvil", StringComparison.OrdinalIgnoreCase)))
                l.Add((s.X, s.Y));
        return l;
    }
}
