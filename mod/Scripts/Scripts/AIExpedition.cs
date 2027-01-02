using System;
using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

// Runtime glue for choices and observed expedition facts. No autonomous task/quantity policy.
public static class AIExpedition
{
    private sealed class WorkRecord
    {
        public AIGoal Goal;
        public long Start, Acquired;
        public int HaveTotal;   // 목표 수 규칙: the completion total when last observed (a total step counts it)
        public string Location, Selection;
        // 목표 수 규칙 5-2 (F7): the same count and shortfall as the report's step (AIGoalCount.WorkText)
        public string Text => Goal.Text + "; 출처 " + Goal.source + "; " + AIGoalCount.WorkText(Goal.countIs, Goal.count, HaveTotal, Acquired)
            + "; 작업 장소 " + Location
            + "; 선택 대상 " + Selection + ". 재개 여부·남은 목표는 상위 판단, 현재 상태 재확인 필요";
    }
    private sealed class ObservedRaw
    {
        public string Item = "";
        public string SourceKind = "";
        public int X;
        public int Y;
        public double Dist;
        public IReadOnlyList<string> Yields;
    }
    private sealed class State
    {
        public string World = "";
        public AIGoal Goal;
        public readonly ExpeditionLedger Ledger = new ExpeditionLedger();
        public readonly List<string> Opportunities = new List<string>();
        public readonly Dictionary<AIGoal, long> GoalStarts = new Dictionary<AIGoal, long>();
        public readonly Dictionary<AIGoal, StepLoss> GoalLoss = new Dictionary<AIGoal, StepLoss>();   // 잃은 광석: a down's loss of the step's gain, until it comes back
        public AICandidate Current, Suspended;
        public float SuspendedAt;                                               // 검수 고칠 것-1: when Suspended's description was chosen (realtimeSinceStartup)
        public float CurrentAt;                                                 // 검수 고칠 것-1: when Current was chosen (kept on a resume)
        public AISkill Skill;
        public World Server; public Entity Player;
        public float SideStarted = -1, SideSeconds;
        public string LastResult = "", ReturnContext = "", LastLocation = "", UpperGuidance = "", LimitFacts = "";
        // 선택지 사실 결함 ② (2026-11-10): when the upper reason was given and for which step (it stays while the step changes)
        public float UpperGuidanceAt = -1f; public int UpperGuidanceRev = -1; public string UpperGuidanceStep = "";
        public readonly Dictionary<AIGoal, WorkRecord> Work = new Dictionary<AIGoal, WorkRecord>();
        public readonly Queue<AIGoal> WorkOrder = new Queue<AIGoal>();
        public readonly Dictionary<string, ExpeditionLimit> Limits = new Dictionary<string, ExpeditionLimit>();
        public readonly Dictionary<string, long> OrderAcquired = new Dictionary<string, long>();
        public readonly HashSet<int> BodyOwners = new HashSet<int>();
        public string LimitOwnerError = "";
        public LimitOwnerErrorKind LimitOwnerErrorKind;
        public int LimitOwnerOrderId;
        public readonly HashSet<string> HiddenVisible = new HashSet<string>(StringComparer.Ordinal);   // review 고칠 것-1
        public readonly TravelResourcePacer Pacer = new TravelResourcePacer();
        // N13 (2026-11-09 재실기 #1, #588 "None 1곳"): a gather choice built without its item (a break target outside the
        // gather grouping's sight check) is named in the field facts by the object it targets; candidate key -> item
        public readonly Dictionary<string, string> ObservedItems = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly List<ObservedRaw> ObservedEntries = new List<ObservedRaw>();
        public long LastObservedUnix;
        // The upper LLM's valuable-kind changes (user decision 2026-11-08): item -> valuable or not; kept until changed.
        public readonly Dictionary<string, bool> Valuable = new Dictionary<string, bool>(StringComparer.Ordinal);
        // 3차 실기 t1415-1479 (A) + 검수 고칠 것 1·3·4: the planned ways of list targets (candidate key -> result: the target's cell,
        // its label, the tool-short reduction). A found way is not planned again for FoundSeconds while the body is within the
        // plan's distance rule (max(6, distance/8) tiles) and the planned mining damage has not risen. A dead end is the member's
        // failure memory's (a way not found, PlanNone; a far walk's stop, TripStop): its target is left out of the list while
        // that record holds (AIWayLayer.Memory) — the memo keeps its label and reduction for the "갈 수 없는 대상" fact
        public readonly Dictionary<string, RouteMemo> Routes = new Dictionary<string, RouteMemo>(StringComparer.Ordinal);
        // this build's leave-out: the cells the memory left out when it began (one answer in the build), the keys found dead in it
        public HashSet<(int x, int y)> OutTiles = new HashSet<(int x, int y)>(); public readonly HashSet<string> NotedThisBuild = new HashSet<string>(StringComparer.Ordinal);
        public float LastX, LastY;   // the body when last observed (Observe), tiles
        public float BuildStart;   // 재확인 R4: when this build began (ways planned in it are said by the route planning)
        public Dictionary<ObjectID, int> ObsCounts = new Dictionary<ObjectID, int>();
        public Dictionary<ObjectID, int> LastObsCounts = new Dictionary<ObjectID, int>();
        public readonly Dictionary<string, int> ObsInv = new Dictionary<string, int>(StringComparer.Ordinal);
        public readonly Dictionary<string, long> ObsBefore = new Dictionary<string, long>(StringComparer.Ordinal);
        public bool HasLastObs;
    }
    private const int ItemNameCacheCap = 4096;
    private const int MaxWorkRecords = 16;
    private static readonly Dictionary<ObjectID, string> _itemNames = new Dictionary<ObjectID, string>();
    internal static string ItemName(ObjectID id)
    {
        if (_itemNames.TryGetValue(id, out string name)) return name;
        name = id.ToString();
        if (_itemNames.Count < ItemNameCacheCap) _itemNames[id] = name;
        return name;
    }
    private static bool SameCounts(Dictionary<ObjectID, int> a, Dictionary<ObjectID, int> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out int v) || v != kv.Value) return false;
        return true;
    }
    public sealed class RouteMemo { public float At; public bool Found; public string Why = "", Label = ""; public float FromX, FromY, TargetX, TargetY; public int Damage, Red; }
    static float Dist(float ax, float ay, float bx, float by) => (float)Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    static double DistDouble(float ax, float ay, int bx, int by)
    {
        double dx = ax - (double)bx, dy = ay - (double)by;
        return Math.Sqrt(dx * dx + dy * dy);
    }
    internal static string SourceKindOf(string kind)
        => kind == "root" ? "root" : (kind == "pickup" || kind == "edgepickup") ? "pickup" : kind == "hoe_tile" ? "hoe_tile" : "";
    internal static IReadOnlyList<string> YieldNamesOf(List<ObjectID> gives)
    {
        if (gives == null || gives.Count == 0) return null;
        var list = new List<string>(gives.Count);
        for (int i = 0; i < gives.Count; i++)
            if (gives[i] != ObjectID.None) list.Add(gives[i].ToString());
        return list.Count > 0 ? list : null;
    }
    public const float FoundSeconds = 10f;
    public static float PlanDistanceRule(float fx, float fy, float tx, float ty) => Math.Max(6f, Dist(fx, fy, tx, ty) / 8f);
    private static bool Holds(State s, RouteMemo m, float now, float span)
        => now - m.At < span && Dist(s.LastX, s.LastY, m.FromX, m.FromY) <= PlanDistanceRule(m.FromX, m.FromY, m.TargetX, m.TargetY) && AIBrain.PlanDamageNow <= m.Damage;
    static Unity.Mathematics.int2 TileOf(RouteMemo m) => new Unity.Mathematics.int2((int)Math.Round(m.TargetX), (int)Math.Round(m.TargetY));
    // (A) the result of planning a deferred list target's way (AIBrain.Candidates PreparePublishedRoutes)
    // the body now (the route planning runs before this build's Observe; a memo's place must be where it was planned)
    private static void RefreshPos(State s)
    {
        if (s.Server == null) return;
        try { var bp = AIBody.Pos(s.Server, s.Player); s.LastX = bp.x; s.LastY = bp.z; } catch (Exception) { }
    }
    // says: what the plan said of the way (a whole way or a first leg is a way found for the memo; only a whole way lets the target's
    // way not found go)
    public static void RouteResult(string key, WayPlanSays says, string why, int tx, int ty, string label, int red)
    {
        if (string.IsNullOrEmpty(key)) return;
        var s = Sync(); RefreshPos(s);
        s.Routes[key] = new RouteMemo { At = Time.realtimeSinceStartup, Found = says != WayPlanSays.None, Why = why ?? "", Label = label ?? "", FromX = s.LastX, FromY = s.LastY, TargetX = tx, TargetY = ty, Damage = AIBrain.PlanDamageNow, Red = red };
        AIWayLayer.Memory.Planned(new Unity.Mathematics.int2(tx, ty), says, why, key);
        if (says == WayPlanSays.None) s.NotedThisBuild.Add(key);   // found dead in this build: out of this build's list at once
    }
    private static bool IsUnreachable(State s, string key)
        => key != null && s.Routes.TryGetValue(key, out var m) && !m.Found && AIWayLayer.Memory.PlanNoneOut(TileOf(m), alsoTrip: true);
    // 검수 고칠 것 3: a way planned a moment ago (found or not) is not planned again before the next build needs it — a dead end
    // while its record holds, unless a better tool is held than the one it was planned with
    public static bool PlanCached(string key)
    {
        var s = Sync(); float now = Time.realtimeSinceStartup;
        if (key == null || !s.Routes.TryGetValue(key, out var m)) return false;
        if (m.Found && Holds(s, m, now, FoundSeconds)) return true;
        return IsUnreachable(s, key) && !AIWayLayer.Memory.PlanNoneToolRecheck(TileOf(m));
    }
    // 검수 작은 것 a: memos that no longer hold are dropped (a dead end's while its target's record lives)
    private static void PruneRoutes(State s, float now)
    {
        var gone = new List<string>();
        foreach (var kv in s.Routes) if (kv.Value.Found ? !Holds(s, kv.Value, now, FoundSeconds) : AIWayLayer.Memory.PlanNoneFact(TileOf(kv.Value), alsoTrip: true) == null) gone.Add(kv.Key);
        foreach (var k in gone) s.Routes.Remove(k);
    }
    // the goal targets this build leaves out as dead ends noted before it began (one noted in this build says it in its own blocked line: 재확인 R4)
    private static bool LeftOutBefore(State s, ExpeditionTarget t, out WayFail rec)
    {
        rec = null;
        if (!s.OutTiles.Contains((t.X, t.Y))) return false;
        rec = AIWayLayer.Memory.PlanNoneFact(new Unity.Mathematics.int2(t.X, t.Y), alsoTrip: true);
        return rec != null && rec.At < s.BuildStart;
    }
    // 검수 고칠 것 4: the goal ways left out as dead ends, as one "갈 수 없는 대상" line ("" none), and the easiest tool-short
    // reduction among the main goal item's ones (0 none) for the tool-short block (R5t)
    public static string ExcludedGoalNote(ExpeditionQuery q)
    {
        var s = Sync(); var parts = new List<(ExpeditionTarget Target, string Part)>();
        foreach (var (t, rec) in LeftOutGoals(q))
            parts.Add((t, (s.Routes.TryGetValue(t.Key, out var m) && m.Label != "" ? m.Label : t.Description) + ": " + rec.Ev.Blocks + UntilSep + WayNotes.UntilSay(rec.Reason, float.PositiveInfinity)));
        string text = LeftOutLine(parts);
        if (q != null) { q.LeftOut = parts; q.LeftOutNote = text; }
        return text;
    }
    // a part's 'what lets it go' follows its last UntilSep (WayNotes.UntilSay has none in it)
    const string UntilSep = " — ";
    // the line of left-out goal ways: their count, the first three parts, how many more ("" none). Never cut: the parts that share the same
    // 'what lets it go' are said together and it once after them, ' · ' inside a group and '; ' between groups
    // ("A: … · B: … — 풂 말; C: … — 다른 풂 말 외 2곳")
    static string LeftOutLine(List<(ExpeditionTarget Target, string Part)> parts)
    {
        int n = parts.Count; if (n == 0) return "";
        var untils = new List<string>(); var heads = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (int i = 0; i < n && i < 3; i++)
        {
            string p = parts[i].Part; int at = p.LastIndexOf(UntilSep, StringComparison.Ordinal);
            string head = at > 0 ? p.Substring(0, at) : p, until = at > 0 ? p.Substring(at + UntilSep.Length) : "";
            if (!heads.TryGetValue(until, out var l)) { heads[until] = l = new List<string>(); untils.Add(until); }
            l.Add(head);
        }
        var said = new List<string>(); int shown = 0;
        foreach (var u in untils) { said.Add(string.Join(" · ", heads[u]) + (u == "" ? "" : UntilSep + u)); shown += heads[u].Count; }
        return $"제외한 목표 길 {n}곳(길 없음 확인): " + string.Join("; ", said) + (n > shown ? $" 외 {n - shown}곳" : "");
    }
    // the goal targets this build leaves out as dead ends noted before it began, with their records
    static List<(ExpeditionTarget t, WayFail rec)> LeftOutGoals(ExpeditionQuery q)
    {
        var s = Sync(); var l = new List<(ExpeditionTarget, WayFail)>();
        if (q == null) return l;
        foreach (var t in q.Targets) if (q.GoalItemOf(t) != null && LeftOutBefore(s, t, out var rec)) l.Add((t, rec));
        return l;
    }
    // the targets of the line this build said, as their key and cell (the gather script says them in '잠시 뺀 것':
    // GatherFacts.LeftTargets); none when the build said no line
    public static List<(string key, int x, int y)> LeftOutGoalCells(ExpeditionQuery q)
    {
        var l = new List<(string, int, int)>();
        if (q?.LeftOut != null) foreach (var (t, _) in q.LeftOut) l.Add((t.Key, t.X, t.Y));
        return l;
    }
    // a block note ("갈 수 없는 대상") whose left-out goal ways' line — the one this build said (q.LeftOutNote) — keeps only the targets a
    // request does not say elsewhere (said: their keys): made again from the build's parts of the others, or gone with its join when
    // none is left. A note without that line is returned as it is
    public static string BlockNoteWithout(string blockNote, ExpeditionQuery q, ICollection<string> said)
    {
        blockNote = blockNote ?? "";
        if (q?.LeftOut == null || string.IsNullOrEmpty(q.LeftOutNote) || said == null || said.Count == 0) return blockNote;
        int at = blockNote.IndexOf(q.LeftOutNote, StringComparison.Ordinal); if (at < 0) return blockNote;
        string rest = LeftOutLine(q.LeftOut.FindAll(p => !said.Contains(p.Target.Key)));
        if (rest != "") return blockNote.Remove(at, q.LeftOutNote.Length).Insert(at, rest);
        const string join = " / ";   // the parts' join of the block note (AIBrain.Candidates, SetBlockNote)
        int end = at + q.LeftOutNote.Length;
        if (end + join.Length <= blockNote.Length && string.CompareOrdinal(blockNote, end, join, 0, join.Length) == 0) return blockNote.Remove(at, q.LeftOutNote.Length + join.Length);
        if (at >= join.Length && string.CompareOrdinal(blockNote, at - join.Length, join, 0, join.Length) == 0) return blockNote.Remove(at - join.Length, join.Length + q.LeftOutNote.Length);
        return blockNote.Remove(at, q.LeftOutNote.Length);
    }
    public static int ExcludedToolRed(ExpeditionQuery q)
    {
        var s = Sync(); int red = 0;
        foreach (var t in q.Targets)
            if (q.GoalItemOf(t) == AIGoals.Goal.item.ToString() && s.Routes.TryGetValue(t.Key, out var m) && !m.Found && m.Red > 0 && m.Red >= AIBrain.PlanDamageNow && s.OutTiles.Contains((t.X, t.Y)) && AIWayLayer.Memory.PlanNoneFact(new Unity.Mathematics.int2(t.X, t.Y), alsoTrip: false) != null)
                red = red == 0 ? m.Red : Math.Min(red, m.Red);
        return red;
    }
    private static State Sync()
    {
        var s = AIAgent.Cur.Get<State>(AISlot.Expedition);
        if (s.World != AIPlayerSpikeMod.WorldId)
        { s = new State { World = AIPlayerSpikeMod.WorldId }; AIAgent.Cur.Slots[AISlot.Expedition] = s; LoadValuable(s); }
        if (!ReferenceEquals(s.Goal, AIGoals.Goal))
        {
            if (s.Goal != null && s.Work.TryGetValue(s.Goal, out var previous))
            {
                previous.Acquired = Math.Max(previous.Acquired, SecuredOf(s, s.Goal));   // 잃은 광석: what a down took and did not come back is not secured
            }
            s.Goal = AIGoals.Goal; s.Suspended = null;
            ExpeditionPruning.KeepOnlyGoal(s.GoalStarts, s.Goal);
            ExpeditionPruning.KeepOnlyGoal(s.GoalLoss, s.Goal);
            ExpeditionPruning.PruneOldWork(s.Work, s.WorkOrder, s.Goal, MaxWorkRecords);
            ExpeditionPruning.PruneMissingOrders(s.Limits, id => AIPlanner.Cur.Orders.Find(id) != null);
            ExpeditionPruning.PruneMissingOrders(s.OrderAcquired, id => AIPlanner.Cur.Orders.Find(id) != null);
            if (!s.GoalStarts.ContainsKey(s.Goal)) s.GoalStarts[s.Goal] = s.Ledger.Acquired(s.Goal.item.ToString());
            if (s.Goal.kind == GoalKind.Gather && !s.Work.ContainsKey(s.Goal))
            {
                s.Work[s.Goal] = new WorkRecord { Goal = s.Goal, Start = s.GoalStarts[s.Goal], Location = s.Goal.where, Selection = "아직 선택하지 않음" };
                s.WorkOrder.Enqueue(s.Goal);
                ExpeditionPruning.PruneOldWork(s.Work, s.WorkOrder, s.Goal, MaxWorkRecords);
            }
            s.LimitOwnerError = "";
            s.LimitOwnerErrorKind = LimitOwnerErrorKind.None;
            s.LimitOwnerOrderId = 0;
            if (s.Goal.maxCount >= 0)
            {
                var owners = AIPlanner.Cur.Orders.Carried(s.Goal.source);
                var owner = owners.Find(o => o.Id == s.Goal.maxOrder);
                if (s.Goal.maxOrder < 0 && owners.Count == 1) owner = owners[0];
                if (owner == null)
                {
                    s.LimitOwnerErrorKind = LimitOwnerErrorKind.AmbiguousOrder;
                    s.LimitOwnerOrderId = s.Goal.maxOrder;
                    s.LimitOwnerError = AIReportEventsReplan.FormatLimitOwnerError(s.LimitOwnerErrorKind);
                }
                else
                {
                    string key = owner.Id + "|" + s.Goal.item;
                    if (s.Limits.TryGetValue(key, out var old) && old.Maximum != s.Goal.maxCount)
                    {
                        s.LimitOwnerErrorKind = LimitOwnerErrorKind.CannotChangeExplicit;
                        s.LimitOwnerOrderId = owner.Id;
                        s.LimitOwnerError = AIReportEventsReplan.FormatLimitOwnerError(s.LimitOwnerErrorKind);
                    }
                    else if (old == null) s.Limits[key] = new ExpeditionLimit {OrderId=owner.Id, Item=s.Goal.item.ToString(), Maximum=s.Goal.maxCount};
                }
            }
        }
        return s;
    }
    private static bool Gather(AICandidate c) => c != null && (c.kind == "gather_group" || c.kind == "mine" || c.kind == "root" || c.kind == "break" || c.kind == "pickup" || c.kind == "edgepickup" || c.kind == "hoe_tile" || c.kind == "farm" && c.actionMode == "harvest");
    private static bool Receives(AICandidate c) => Gather(c) || c != null && (c.kind == "dig" || c.kind == "edgemat");
    private static bool Travel(AICandidate c) => c != null && (c.kind == "explore" || c.kind == "travel" || c.kind == "travel_turn" || c.kind == "dig" || c.kind == "retreat");
    private static bool MainWork(AICandidate c) => c != null && (c.progress || AIGoals.Goal.kind == GoalKind.Explore && Travel(c));
    public static ExpeditionQuery BeginBuild()
    {
        var s = Sync(); float now = Time.realtimeSinceStartup;
        var q = new ExpeditionQuery(AIAgent.Cur.Id, AIPlayerSpikeMod.WorldId, AIGoals.GoalRevision);
        RefreshPos(s); PruneRoutes(s, now); s.BuildStart = now;
        // (A) known dead ends are left out: the memory's cells as this build began, and the keys found dead in it
        s.OutTiles = AIWayLayer.Memory.PlanNoneTiles(alsoTrip: true); s.NotedThisBuild.Clear();
        q.Excluded = key => s.NotedThisBuild.Contains(key) || q.Find(key) is ExpeditionTarget t && s.OutTiles.Contains((t.X, t.Y));
        return q;
    }
    public static void Observe(World server, Entity player)
    {
        var s = Sync(); s.Server = server; s.Player = player; { var bp = AIBody.Pos(server, player); s.LastX = bp.x; s.LastY = bp.z; }
        AIBody.FillInventoryCounts(server, player, s.ObsCounts);
        bool receiving = s.Skill != null && Receives(s.Current);
        if (!s.HasLastObs || !SameCounts(s.ObsCounts, s.LastObsCounts))
        {
            s.ObsInv.Clear();
            foreach (var kv in s.ObsCounts) s.ObsInv[ItemName(kv.Key)] = kv.Value;
            s.ObsBefore.Clear();
            foreach (var kv in s.ObsInv) s.ObsBefore[kv.Key] = s.Ledger.Acquired(kv.Key);
            s.Ledger.ObserveInventory(s.ObsInv, receiving);
            foreach (var kv in s.ObsBefore)
            {
                long delta = s.Ledger.Acquired(kv.Key) - kv.Value;
                if (delta <= 0) continue;
                foreach (int owner in s.BodyOwners)
                { string key = owner + "|" + kv.Key; s.OrderAcquired.TryGetValue(key, out long prior); s.OrderAcquired[key] = prior + delta; }
            }
            var tmp = s.LastObsCounts; s.LastObsCounts = s.ObsCounts; s.ObsCounts = tmp;
            s.HasLastObs = true;
        }
        if (s.Work.TryGetValue(s.Goal, out var work) && ReferenceEquals(s.Goal, AIGoals.Goal) && AIGoals.StepProgress(server, player, out var gcHave, out long gcGot, out _, out _)) { work.Acquired = gcGot; work.HaveTotal = gcHave.Total; }
    }
    public static long Gathered(AIGoal goal, int net)
    {
        var s = Sync();
        return Math.Max(Math.Max(0, net), SecuredOf(s, goal));
    }
    // 잃은 광석 (2026-11-13, Core/AIExpeditionRules.cs StepLoss): gathered since the step started, less what a down took of it
    // that has not come back into the bag
    private static long SecuredOf(State s, AIGoal goal)
    {
        string item = ItemName(goal.item);
        long gained = s.Ledger.Acquired(item) - (s.GoalStarts.TryGetValue(goal, out long begin) ? begin : 0);
        s.GoalLoss.TryGetValue(goal, out var loss);
        return StepLoss.Secured(gained, loss, s.Ledger.Returned(item));
    }
    // 잃은 광석: at the stand-up after a down (AIVitals.LossAtStandUp) — what the down took from the bag. The running gather
    // step's secured count loses its share of it until it comes back into the bag (the own grave opened).
    public static void DownLoss(IDictionary<string, int> lost)
    {
        var s = Sync(); var g = s.Goal;
        if (g == null || g.kind != GoalKind.Gather || lost == null || !lost.TryGetValue(g.item.ToString(), out int n) || n <= 0) return;
        string item = g.item.ToString();
        if (!s.GoalLoss.TryGetValue(g, out var loss)) s.GoalLoss[g] = loss = new StepLoss();
        long before = SecuredOf(s, g);
        loss.Down(n, before, s.Ledger.Returned(item));
        AIPlayerSpikeMod.Log($"GOAL count: the down took {item} {n} from the bag; secured since the step started {before} -> {SecuredOf(s, g)} (counted again when it comes back into the bag)");
    }
    public static void EnforceExplicitLimit(World server, Entity player, float now)
    {
        var s = Sync();
        if (ActiveLimits().Count == 0 || !Receives(s.Current)
            || s.Skill == null || s.Skill != AIBody.Current || s.Skill.Status != SkillStatus.Running) return;
        string why = AIGathering.LimitReason(server, player, s.Current);
        if (why == null) return;
        AIBody.Stop(server, player, now, "사용자 명시 확보 조건: " + why);
        string fact = "명시 확보 조건으로 추가 몸 입력 보류: " + why;
        AIBrain.ObserveExecution(fact, notifyUpper: true);
    }
    // 실기 D13: the host said an open request again and the repeat took its place (AIHostOrders.Add): the explicit limits
    // the earlier one owned, what they counted, and the running body's owners move to the repeat's id.
    public static void OrderRenamed(int oldId, int newId)
    {
        var s = Sync();
        AIHostOrders.RenameKeys(s.Limits, oldId, newId);
        foreach (var l in s.Limits.Values) if (l.OrderId == oldId) l.OrderId = newId;
        AIHostOrders.RenameKeys(s.OrderAcquired, oldId, newId);
        if (s.BodyOwners.Remove(oldId)) s.BodyOwners.Add(newId);
    }
    public static PlanLimitRejection BindPlanLimits(List<PlanStep> steps, List<HostOrder> carry)
    {
        var s = Sync();
        var additions = new Dictionary<string,ExpeditionLimit>();
        for (int i=0; i<steps.Count; i++)
        {
            var step=steps[i]; if (step.MaxCount < 0) continue;
            HostOrder owner = step.MaxOrder > 0 ? carry.Find(o=>o.Id==step.MaxOrder && o.Open) : carry.Count==1 ? carry[0] : null;
            if (owner == null) return PlanLimitRejection.AmbiguousOwner(step.Item);
            if (!AIGoals.TryItemPublic(step.Item ?? "",out ObjectID item,out _)) return PlanLimitRejection.UnknownItem(step.Item);
            string key=owner.Id+"|"+item;
            s.Limits.TryGetValue(key,out var old); if (old==null) additions.TryGetValue(key,out old);
            if (old!=null && old.Maximum!=step.MaxCount)
                return PlanLimitRejection.MaxChanged(owner.Id, old.Maximum, item.ToString());
            if (old==null) additions[key]=new ExpeditionLimit {OrderId=owner.Id,Item=item.ToString(),Maximum=step.MaxCount};
            step.MaxOrder=owner.Id;   // Mutated in place so CountIs and other step fields remain intact.
        }
        foreach (var addition in additions) s.Limits[addition.Key]=addition.Value;
        return null;
    }
    internal static bool HasActiveLimits()
    {
        var s = Sync();
        if (s.Limits.Count == 0 && s.Goal.maxCount < 0) return false;
        return Limits(s, out _).Count > 0;
    }
    public static IReadOnlyList<ExpeditionLimit> ActiveLimits()
    {
        var s=Sync(); var active=Limits(s, out var keys);
        for (int i=0; i<keys.Count; i++) if (keys[i]!=null) { s.OrderAcquired.TryGetValue(keys[i],out long acquired); active[i].Acquired=acquired; }
        return active;
    }
    // the limits in force with their keys (null: the one of an unresolved owner); the acquired counts as last set (ActiveLimits
    // sets them; the report reads the ones PrepareReport set)
    private static List<ExpeditionLimit> Limits(State s, out List<string> keys)
    {
        var active=new List<ExpeditionLimit>(); keys=new List<string>();
        var owners=AIPlanner.Cur.Orders.Carried(s.Goal.source);
        foreach (var pair in s.Limits)
        {
            var limit=pair.Value; var owner=AIPlanner.Cur.Orders.Find(limit.OrderId);
            if (owner==null || !owner.Open) continue;
            if (!owners.Exists(o=>o.Id==limit.OrderId) && !(s.Skill!=null && s.Skill.Status==SkillStatus.Running && s.BodyOwners.Contains(limit.OrderId))) continue;
            active.Add(limit); keys.Add(pair.Key);
        }
        // A direct caller with unresolved ownership never silently gets an unlimited execution.
        if (s.LimitOwnerError!="" && s.Goal.maxCount>=0)
        { active.Add(new ExpeditionLimit {OrderId=-1,Item=s.Goal.item.ToString(),Maximum=s.Goal.maxCount,Acquired=Gathered(s.Goal,0)}); keys.Add(null); }
        return active;
    }
    // Hand off repeated execution failures in a single upper request.
    public static void ChoicesSent()
    {
        var s = Sync();
        var failures = AILife.TakeExecutionFailures();
        if (failures.Count == 0 || s.Server == null || !AIGoals.Goal.IsReal || !AIPlanner.IsWatching) return;
        for (int i = 0; i < failures.Count; i++)
        {
            var failure = failures[i];
            var ev = EventRecord.ExecLifeRepeat(failure);
            AIPlayerSpikeMod.Log($"EXPEDITION: life execution failure goalRev={failure.GoalRev} run={failure.Run} {AILifeWords.RepeatFailureText(failure)}");
            if (i < failures.Count - 1) AIPlanner.AddEventRecord(ev, force: true, preserveGoalRev: true);
            else AIPlanner.RequestReplan(s.Server, s.Player, ev, aboutGoal: true);
        }
    }
    public static void UpperAnswered(int reportId)
    {
        Sync();
        AIBaseWidenRun.UpperAnswered();   // 기지 넓히기 고침3 (HEAD): an answer ends this member's received (받음) instructions as the host's work to widening
        AIFirstRepair.Answered();   // 수리대 챙기기 (설계 2.3 잠금 (a)): an answer ends this member's wait on a report that carried first_repair_station
    }
    // KeepGoalDirect (채집 스크립트 2026-11-11): every choice that moves the goal stays a direct choice (the script picks among
    // the built choices and does not walk the list). Set by the brain right before its Compose call and cleared right
    // after it (the same preparation step: no other character's build runs in between); false: the list as before.
    public static bool KeepGoalDirect;
    // The direct rows of a build: registered world rows that are not kept direct are taken out of `list` and returned.
    // Kept direct: the nearest goal and secondary-goal targets, the idle work's nearest ore walls, the gather script's
    // off-goal ores, groups, continue, entity / life rows, progress rows the script keeps, path blockers and progress walks
    // of goto / home / grave.
    private static List<AICandidate> LeaveDirect(World server, AIObservation o, List<AICandidate> list, ExpeditionQuery query, State s)
    {
        // Only registered world leaves leave the direct surface. Explicit destinations, current work,
        // urgent reactions and visible collection groups keep their direct entries.
        // the nearest visible targets of a gather / craft step's own items stay direct choices;
        // the items of farther ones are observed (HiddenVisibleItems -> AIFieldChoices: the goal counts as in view)
        var goalDirect = new HashSet<AICandidate>();
        float px = o.pos.x, pz = o.pos.z;
        float D2(AICandidate c) { float dx = c.tile.x - px, dz = c.tile.y - pz; return dx * dx + dz * dz; }
        bool TargetKind(AICandidate c) => c.kind == "mine" || c.kind == "break" || c.kind == "root" || c.kind == "pickup" || c.kind == "hoe_tile";
        if (AIFieldChoices.StepGathers(s.Goal.kind))   // D6: a smelt put short of ore keeps its nearest ore targets direct
        {
            var near = list.FindAll(c => c.progress && query.Contains(c.key) && TargetKind(c));
            near.Sort((a, b) => D2(a).CompareTo(D2(b)));
            for (int i = 0; i < near.Count && i < DirectGoalTargets; i++) goalDirect.Add(near[i]);
        }
        // Keep nearest visible targets of unfilled secondary goals direct (bounded: 3 main + 3 secondary).
        if (s.Goal.kind != GoalKind.None && ExtraGoalItems.Count > 0)
        {
            var nearX = list.FindAll(c => !goalDirect.Contains(c) && query.Contains(c.key) && TargetKind(c) && MatchesExtra(c, ExtraGoalItems));
            nearX.Sort((a, b) => D2(a).CompareTo(D2(b)));
            for (int i = 0; i < nearX.Count && i < DirectExtraTargets; i++) goalDirect.Add(nearX[i]);
        }
        // While idle work picks with no goal, keep the nearest single ore-wall mines direct.
        if (s.Goal.kind == GoalKind.None && AIBrain.IdleInCharge)
        {
            var tr = new AITileReader(server);
            var ores = new List<(string key, float d2)>();
            foreach (var c in list)
                if (c.kind == "mine" && !goalDirect.Contains(c) && query.Contains(c.key) && c.entity == Entity.Null)
                    try { if (tr.HasWall(c.tile, out _, out bool ore, out _) && ore) ores.Add((c.key, D2(c))); } catch { }
            var keep = IdleWorkParams.NearestOreKeys(ores, IdleWorkParams.Default.DirectOres);
            foreach (var c in list) if (keep.Contains(c.key)) goalDirect.Add(c);
            if (keep.Count > 0) AIPlaceGoal.LogChanged("idleores", $"EXPEDITION {AIAgent.Cur.Name}: idle work — the nearest {keep.Count} of {ores.Count} single ore walls stay direct choices ({string.Join(", ", keep)})");
        }
        // 채집 손 규칙 Q2 (handrule-design 1-2, H4): while the gather script keeps the goal's choices direct, the nearest few standing
        // mines of ore walls outside the goal stay direct too (the script reads only this build)
        if (KeepGoalDirect)
        {
            var offKeep = AIBrain.GatherHandOffOres(server, list, c => !goalDirect.Contains(c) && query.Contains(c.key) && c.entity == Entity.Null, px, pz);
            foreach (var c in list) if (offKeep.Contains(c.key)) goalDirect.Add(c);
        }
        var browseable = list.FindAll(c => query.Contains(c.key) && c.kind != "gather_group" && c.kind != "continue"
            && c.entity == Entity.Null && c.life == null && !goalDirect.Contains(c) && !(KeepGoalDirect && c.progress) && !c.pathBlocker   // D16: a cell blocking the goal's way stays direct
            && !(c.progress && (s.Goal.kind == GoalKind.Goto || s.Goal.kind == GoalKind.Home || s.Goal.kind == GoalKind.Grave || s.Goal.kind == GoalKind.Hunt)));   // destination walks stay direct
        if (browseable.Count > 0)
        {
            var browseSet = new HashSet<AICandidate>(browseable);
            list.RemoveAll(c => browseSet.Contains(c));
        }
        return browseable;
    }

    // The label a choice is registered with: its own label, else its item (or its kind's word) and cell.
    internal static string TargetLabelOf(AICandidate c) =>
        !string.IsNullOrEmpty(c.targetLabel) ? c.targetLabel
        : ExpeditionQuery.StructLabel(c.itemId != ObjectID.None ? c.itemId.ToString() : AIChoiceHead.Verb(c.kind, ""), c.tile.x, c.tile.y, c.toolShort);

    public static List<AICandidate> Compose(World server, Entity player, AIObservation o, List<AICandidate> list, ExpeditionQuery query = null, bool travelMoving = false)
    {
        Observe(server, player); var s = Sync();
        {
            s.Opportunities.Clear(); s.HiddenVisible.Clear();
            s.ObservedItems.Clear();   // N13
            foreach (var c in list)
                if (Gather(c) && c.itemId == ObjectID.None && (c.resources == null || c.resources.Length == 0) && c.key != null)
                {
                    var id = AIGathering.ObservedItem(server, c);
                    if (id != ObjectID.None) s.ObservedItems[c.key] = id.ToString();
                }
        }
        // 항목6: while a corridor run moves, a common resource kind is offered only when its interval is due.
        s.Pacer.Sync(AIGoals.GoalRevision);
        foreach (var c in list) if (Gather(c)) s.Pacer.Learn(c.itemId.ToString());
        if (travelMoving)
        {
            // User decision (2026-11-08, F2): before its interval a common kind is not a choice in any call while moving.
            // A choice without a known item or whose item/yield is relevant is never held back.
            AIMiningData.EnsureOreToolTierCatalog(server);
            int ownedMiningLevel = AIMiningData.BestOwnedMiningToolLevel(server, player);
            var planItems = PlanItems(s); float now = Time.realtimeSinceStartup;
            list.RemoveAll(c => Gather(c) && c.itemId != ObjectID.None && !IsRelevantCandidate(c, planItems, s.Valuable, ownedMiningLevel, ExtraGoalItems) && !s.Pacer.Offerable(c.itemId.ToString(), now));
        }
        if (query == null)
        {
            // Compatibility callers already have concrete candidates. The normal build passes its cheap catalog.
            query = BeginBuild();
            foreach (var candidate in list)
                if (Gather(candidate) || Travel(candidate) && candidate.kind != "retreat" && candidate.kind != "travel_turn" && candidate.entity == Entity.Null && candidate.life == null)
                {
                    bool isGather = Gather(candidate);
                    query.Add(candidate.key, isGather ? "gather" : "travel", isGather ? candidate.itemId.ToString() : candidate.kind,
                        candidate.tile.x, candidate.tile.y, TargetLabelOf(candidate), null,
                        isGather ? SourceKindOf(candidate.kind) : "",
                        isGather ? YieldNamesOf(candidate.gives) : null, candidate.toolShort);
                }
        }
        if (query.Owner != AIAgent.Cur.Id || query.World != s.World || query.GoalRevision != AIGoals.GoalRevision)
            throw new InvalidOperationException("Expedition context changed during candidate preparation");
        {
            s.LimitFacts = AIGathering.LimitNote(server, player);
            if (s.LimitOwnerError!="" && s.Ledger.ShouldReport("limit-owner:"+s.Goal.source+":"+s.LimitOwnerError))
                AIPlanner.RequestReplan(server, player, EventRecord.ReplanLimitOwnerError(s.LimitOwnerErrorKind));
            var location = AIBody.TileOf(o.pos); s.LastLocation = location.x + "," + location.y;
            s.ObservedEntries.Clear();
            s.LastObservedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var observedByKey = new Dictionary<string, ObservedRaw>(StringComparer.Ordinal);
            void RecordObserved(string item, string sourceKind, int x, int y, IReadOnlyList<string> yields)
            {
                if (string.IsNullOrEmpty(item) || item == "None") return;
                string key = item + "@" + x + "," + y;
                if (observedByKey.TryGetValue(key, out var existing))
                {
                    if (existing.SourceKind == "" && !string.IsNullOrEmpty(sourceKind)) existing.SourceKind = sourceKind;
                    if ((existing.Yields == null || existing.Yields.Count == 0) && yields != null && yields.Count > 0) existing.Yields = yields;
                    return;
                }
                var raw = new ObservedRaw
                {
                    Item = item,
                    SourceKind = sourceKind ?? "",
                    X = x,
                    Y = y,
                    Dist = DistDouble(o.pos.x, o.pos.z, x, y),
                    Yields = yields,
                };
                observedByKey[key] = raw;
                s.ObservedEntries.Add(raw);
            }
            // 검수 F4: one fact per resource ("<item>@x,y"), so a group and its members, a regrouped vein or a changed pile
            // count are the same facts.
            var opportunityFacts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in list) if (Gather(c))
            {
                foreach (var fact in ResourceIds(c)) if (opportunityFacts.Add(fact)) s.Opportunities.Add(fact);
                var yields = YieldNamesOf(c.gives);
                if (c.kind == "gather_group" && c.gather != null)
                {
                    var targets = c.gather.Targets;
                    for (int i = 0; i < targets.Length; i++)
                    {
                        var t = targets[i];
                        string tItem = t.Item != ObjectID.None ? t.Item.ToString() : "";
                        RecordObserved(tItem, SourceKindOf(t.Kind), t.Tile.x, t.Tile.y, yields);
                    }
                }
                else
                {
                    string cItem = c.itemId != ObjectID.None ? c.itemId.ToString() : (c.key != null && s.ObservedItems.TryGetValue(c.key, out var seen) ? seen : "");
                    RecordObserved(cItem, SourceKindOf(c.kind), c.tile.x, c.tile.y, yields);
                }
            }
            // Navigation defers route evaluation, never the fact that the character observed a resource.
            // Keep these identities in the existing report/acknowledgement ledger when their leaf is not prepared.
            var concreteKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in list) if (Gather(candidate)) concreteKeys.Add(candidate.key);
            foreach (var target in query.Targets)
                if (target.Branch == "gather" && !concreteKeys.Contains(target.Key))
                {
                    string fact = target.Item + "@" + target.X + "," + target.Y;
                    if (opportunityFacts.Add(fact)) s.Opportunities.Add(fact);
                    RecordObserved(target.Item, target.SourceKind, target.X, target.Y, target.Yields);
                }
            s.Opportunities.Sort(StringComparer.Ordinal);
        }
        list.RemoveAll(c => AIGathering.LimitReason(server, player, c) != null);
        // 사실 수정 2026-11-09: a walk whose stand tile is reached is over (the live options there say the state now)
        if (s.Suspended != null && ExpeditionResumeText.WalkArrived(s.Suspended.kind, s.Suspended.digWall, s.Suspended.tile.x, s.Suspended.tile.y, o.pos.x, o.pos.z))
        { AIPlayerSpikeMod.Log($"EXPEDITION: suspended walk to ({s.Suspended.tile.x},{s.Suspended.tile.y}) already reached; no resume choice"); s.Suspended = null; AIWayLayer.Facts.ClearResume(); }
        if (s.Suspended != null && AIActions.Stale(server, player, s.Suspended) == null && !list.Exists(c => c.key == "expedition_resume"))
        {
            float now = Time.realtimeSinceStartup;
            var target = TargetOf(s.Suspended, s.SuspendedAt);
            var way = AIWayLayer.Facts.WayTo(server, player, s.Suspended, now);
            AIWayLayer.Facts.StoreResume(server, player, target, way, now);
            list.Add(new AICandidate { kind = "expedition_resume", key = "expedition_resume", resume = s.Suspended, progress = true });
        }
        var browseable = LeaveDirect(server, o, list, query, s);
        // items of visible targets left off the direct surface (visible gather leaves and the deferred
        // walks / digs to a visible target, "보이는 채집 대상 X"), for the goal refinement
        s.HiddenVisible.Clear();
        var directKeys = new HashSet<string>(StringComparer.Ordinal); foreach (var c in list) directKeys.Add(c.key);
        // 재실기 고칠 것 1 (#32-#47) + 확인 G1: a catalog target that cannot be a leaf of the list now — a direct choice (the nearest
        // goal targets, a visible group, …) or a concrete choice no longer among the candidates (common-kind spacing while moving,
        // an explicit cap, repeated failures, a dig the body cannot do) — is not counted or offered at any level either (no row
        // that opens to an empty step). A deferred walk not planned yet stays (it becomes a leaf when its step is shown).
        var leafKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in browseable)
        {
            if (s.Goal.kind == GoalKind.Craft && c.kind == "dig" && string.IsNullOrEmpty(c.craftWalk)) continue;
            leafKeys.Add(c.key);
        }
        query.SettleEvaluated(leafKeys, key =>
        {
            if (!directKeys.Contains(key) && s.Routes.TryGetValue(key, out var rm) && rm.Found)
                s.Routes.Remove(key);
        });
        query.NotLeaf = key =>
        {
            if (directKeys.Contains(key)) return true;
            var t = query.Find(key);
            return t != null && t.Source is AICandidate && !leafKeys.Contains(key);   // a target registered with its candidate
        };
        foreach (var t in query.Targets)
        {
            if (directKeys.Contains(t.Key) || query.IsHidden(t.Key)) continue;   // (A) a known dead end (or a target that is no leaf) is no visible goal way
            if (t.Branch == "gather" && !string.IsNullOrEmpty(t.Item)) s.HiddenVisible.Add(t.Item);
            else if (t.Branch == "travel" && t.Item == "dig" && (t.Description ?? "").StartsWith(VisibleTargetLabel))
            {
                string what = t.Description.Substring(VisibleTargetLabel.Length); int sp = what.IndexOf(' ');
                if (sp > 0) what = what.Substring(0, sp);
                if (what != "") s.HiddenVisible.Add(what);
            }
        }
        return list;
    }
    public static string Stale(AICandidate c)
    {
        var s = Sync();
        return c.kind == "expedition_resume" && c.resume != s.Suspended ? "재개할 원작업이 바뀜" : null;
    }
    public static AICandidate Resolve(AICandidate c) => c.kind == "expedition_resume" ? c.resume : c;
    public static void Starting(World server, Entity player, AICandidate c, AISkill skill, float now)
    {
        Observe(server, player); var s = Sync();
        // 검수 고칠 것-1: the resumed choice keeps the time its description was made (its text is that old)
        float chosenAt = s.Suspended != null && ReferenceEquals(c, s.Suspended) ? s.SuspendedAt : Time.realtimeSinceStartup;
        if (Receives(c) && MainWork(c) && s.Work.TryGetValue(s.Goal, out var work))
        { work.Selection = AIFieldText.Choice(c.kind, c.itemId.ToString(), c.tile.x, c.tile.y, c.resources?.Length ?? 1); work.Location = string.IsNullOrEmpty(s.Goal.where) ? "tile:" + c.tile.x + "," + c.tile.y : s.Goal.where; }
        if (!MainWork(c) && MainWork(s.Current) && s.Skill != null && s.Skill.Status == SkillStatus.Running && s.Suspended == null) { s.Suspended = s.Current; s.SuspendedAt = s.CurrentAt; }
        if (MainWork(c))
        { if (s.SideStarted >= 0) s.SideSeconds += now - s.SideStarted; s.SideStarted = -1; s.Suspended = null; AIWayLayer.Facts.ClearResume(); }
        else if (s.Goal.IsReal && s.SideStarted < 0) s.SideStarted = now;
        if (s.Goal.kind == GoalKind.Home || s.Goal.kind == GoalKind.Goto)
            s.ReturnContext = "목적 " + s.Goal.Text + "; 후속 " + PlanText() + "; 출발 " + s.LastLocation;
        s.Current = c; s.CurrentAt = chosenAt; s.Skill = skill;
        s.BodyOwners.Clear(); foreach (var owner in AIPlanner.Cur.Orders.Carried(s.Goal.source)) s.BodyOwners.Add(owner.Id);
    }
    private static IEnumerable<string> ResourceIds(AICandidate c)
    {
        if (c.resources != null && c.resources.Length > 0) return c.resources;
        string item = c.itemId == ObjectID.None && c.key != null && Sync().ObservedItems.TryGetValue(c.key, out string seen) ? seen : c.itemId.ToString();   // N13
        return new[] { item + "@" + c.tile.x + "," + c.tile.y };
    }
    private static HashSet<string> PlanItems(State s)
    {
        var roots = new List<string>();
        void Add(string item) { if (!string.IsNullOrEmpty(item) && AIGoals.TryItemPublic(item, out ObjectID id, out _)) roots.Add(id.ToString()); }
        if (s.Goal != null && s.Goal.IsReal) { if (s.Goal.item != ObjectID.None) roots.Add(s.Goal.item.ToString()); Add(s.Goal.second); }
        var plan = AIPlanner.Cur.Plan;
        if (plan.Active)
        {
            if (plan.Current != null) { Add(plan.Current.Item); Add(plan.Current.Second); }
            foreach (var step in plan.Rest()) { Add(step.Item); Add(step.Second); }
        }
        return AIReportRelevance.PlanItems(roots);
    }
    public static void Ended(AISkill skill)
    {
        var s = Sync();
        RefreshPos(s);
        if (s.Skill != skill) return;
        if (s.Server != null) Observe(s.Server, s.Player);
        s.LastResult = AIFieldText.Result(skill.Name, skill.Reason, skill.ExecutionObservations);
        s.Skill = null;
    }
    // Where this character's valuable-kind changes are kept (installed by the runtime; null: not kept on disk).
    public static Func<string> ValuablePath = () => null;
    private static void LoadValuable(State s)
    {
        s.Valuable.Clear();
        try
        {
            string path = ValuablePath();
            if (!string.IsNullOrEmpty(path)) AIRecords.Writer.WaitPath(path, 5000);   // mainfile B3: a save of this file still queued is on disk first (no wait when none)
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
            if (ValuableStore.TryRead(System.IO.File.ReadAllText(path), out var kinds)) foreach (var kv in kinds) s.Valuable[kv.Key] = kv.Value;
            else AIPlayerSpikeMod.Log("EXPEDITION: valuable-kind file unreadable, default kinds used: " + path);
        }
        catch (Exception e) { s.Valuable.Clear(); AIPlayerSpikeMod.Log("EXPEDITION: valuable-kind file not read (" + e.GetType().Name + "), default kinds used"); }
    }
    private static void SaveValuable(State s)
    {
        try
        {
            // mainfile (2026-11-16, 주스레드-파일작업 sweep.md B3): written on the record writer thread (path.tmp, then File.Replace;
            // moved in when there is none; the folder made there), as SaveAvoid: the main thread only builds the text. A write
            // that still fails after its retries is the writer's RECWRITE line (at Pump); the kinds in memory stay as they are.
            string path = ValuablePath(); if (string.IsNullOrEmpty(path)) return;
            AIRecords.Writer.Replace(path, ValuableStore.Write(s.Valuable), AIRecordWriter.Utf8);
        }
        catch (Exception e) { AIPlayerSpikeMod.Log("EXPEDITION: valuable-kind file not saved (" + e.GetType().Name + ")"); }
    }
    // The plan answer's "valuable": {"<ObjectID>": true|false}. Unknown names are ignored; the last state is kept
    // (also on disk: ValuablePath).
    public static string SetValuable(Dictionary<string, bool> changes)
    {
        if (changes == null || changes.Count == 0) return "";
        var s = Sync(); var applied = new List<string>();
        foreach (var kv in changes)
        {
            if (!AIGoals.TryItemPublic(kv.Key ?? "", out ObjectID id, out _)) continue;
            s.Valuable[id.ToString()] = kv.Value; applied.Add(id + (kv.Value ? "+" : "-"));
        }
        if (applied.Count > 0) SaveValuable(s);
        return string.Join(" ", applied);
    }
    public static List<string> TravelSightings(float now, IEnumerable<(string item, int x, int y)> visible,
        int ownedMiningToolLevel = 0, ISet<string> unfilledExtra = null)
    {
        var s = Sync(); s.Pacer.Sync(AIGoals.GoalRevision); var planItems = PlanItems(s);
        return s.Pacer.Observe(now, visible, item => AIReportRelevance.Why(item, planItems, s.Valuable, ownedMiningToolLevel)
            ?? (unfilledExtra != null && unfilledExtra.Contains(item) ? "보조 목표" : null));
    }
    public static void LowerSent(List<AICandidate> sent)
    {
        var items = new List<string>(); foreach (var c in sent) if (Gather(c)) items.Add(c.itemId.ToString());
        Sync().Pacer.Sent(items);
    }
    public static void LowerAnswered(AICandidate chosen, float now)
    {
        var c = chosen != null && chosen.kind == "expedition_resume" ? chosen.resume : chosen;
        Sync().Pacer.Answered(now, c != null && Gather(c) ? c.itemId.ToString() : null);
    }
    public static void Sent(int id)
    {
        var s = Sync(); s.Ledger.Sent(id, s.Opportunities);
    }
    public static void Accepted(int id, string guidance = null)
    {
        var s = Sync(); s.Ledger.Accepted(id);
        if (guidance != null) { s.UpperGuidance = guidance; s.UpperGuidanceAt = Time.realtimeSinceStartup; s.UpperGuidanceRev = AIGoals.GoalRevision; s.UpperGuidanceStep = AIGoals.Goal?.Text ?? ""; }
    }
    public static void ReportLost(int reportId)
    {
        var s = Sync();
        s.Ledger.Lost(reportId);
    }
    private static string PlanText()
    {
        var p = AIPlanner.Cur.Plan;
        return p.Active ? string.Join(" → ", p.Rest().ConvertAll(x => x.Text)) : "후속 계획 미지정: 현장 단계 완료 후 상위 판단";
    }
    public static string Report() => ReportText().TrimEnd();   // PrepareReport runs before this read.
    internal static ResumeTarget TargetOf(AICandidate c, float chosenAt)
    {
        if (c == null) return null;
        string item = c.itemId != ObjectID.None ? c.itemId.ToString() : "";
        string label = item != "" ? item
            : c.kind == "dig" ? (c.digWall ? "벽 파기 이동" : "이동")
            : c.kind == "explore" ? "탐험"
            : c.kind == "store" ? "상자 넣기"
            : c.kind == "take" ? "상자 꺼내기"
            : c.kind == "pickup" ? "줍기"
            : !string.IsNullOrEmpty(c.kind) ? c.kind : (c.key ?? "");
        return new ResumeTarget
        {
            Kind = c.kind ?? "",
            Key = c.key ?? "",
            Label = label,
            Item = item,
            HasTile = c.hasTile,
            X = c.tile.x,
            Y = c.tile.y,
            DigWall = c.digWall,
            Count = c.itemCount,
            ChosenAt = chosenAt,
        };
    }

    internal static bool TrySuspendedTile(World server, Entity player, Unity.Mathematics.float3 pos, out Unity.Mathematics.int2 tile)
    {
        tile = default;
        var s = Sync();
        if (s.Suspended == null || !s.Suspended.hasTile) return false;
        if (ExpeditionResumeText.WalkArrived(s.Suspended.kind, s.Suspended.digWall, s.Suspended.tile.x, s.Suspended.tile.y, pos.x, pos.z)) return false;
        if (AIActions.Stale(server, player, s.Suspended) != null) return false;
        tile = s.Suspended.tile;
        return true;
    }

    public static void PrepareReport()
    {
        var s = Sync();
        if (s.Server != null) s.LimitFacts = AIGathering.LimitNote(s.Server,s.Player);
        if (s.Suspended != null) AIWayLayer.Facts.RefreshResume(s.Server, s.Player, TargetOf(s.Suspended, s.SuspendedAt), s.Suspended, Time.realtimeSinceStartup);
        else AIWayLayer.Facts.ClearResume();
        ActiveLimits();
    }

    // Copies the currently active explicit limits into fresh immutable records for report gathering.
    internal static List<ExpeditionLimitFact> CopyActiveLimits()
    {
        var active = ActiveLimits();
        var result = new List<ExpeditionLimitFact>(active.Count);
        for (int i = 0; i < active.Count; i++)
        {
            var lim = active[i];
            if (lim != null) result.Add(new ExpeditionLimitFact(lim.OrderId, lim.Item ?? "", lim.Acquired, lim.Maximum));
        }
        return result;
    }

    // Reads expedition observation facts without creating or mutating per-character state.
    internal static ExpeditionObsFact PeekUpperObs(HashSet<string> planItems, IReadOnlyList<ExpeditionLimitFact> preparedLimits, int ownedMiningToolLevel = 0)
    {
        var cur = AIAgent.Cur;
        var s = cur != null && cur.Slots != null && AISlot.Expedition < cur.Slots.Length ? cur.Slots[AISlot.Expedition] as State : null;
        if (s == null) return ExpeditionObsFact.Empty;

        var near = new List<ExpeditionNearEntry>(s.ObservedEntries.Count);
        for (int i = 0; i < s.ObservedEntries.Count; i++)
        {
            var e = s.ObservedEntries[i];
            if (e == null || string.IsNullOrEmpty(e.Item) || string.Equals(e.Item, "None", StringComparison.Ordinal)) continue;
            bool priority = AIReportRelevance.Why(e.Item, planItems, s.Valuable, ownedMiningToolLevel) != null
                || AnyYieldPriority(e.Yields, planItems, s.Valuable, ownedMiningToolLevel);
            bool wall = AIReportObs.IsTerrainWallItem(e.Item, e.SourceKind);
            near.Add(new ExpeditionNearEntry(e.Item, e.SourceKind, e.X, e.Y, e.Dist, priority, wall));
        }

        var limits = new List<ExpeditionLimitFact>();
        if (preparedLimits != null)
        {
            for (int i = 0; i < preparedLimits.Count; i++)
            {
                var lim = preparedLimits[i];
                if (lim != null) limits.Add(new ExpeditionLimitFact(lim.OrderId, lim.Item, lim.Acquired, lim.Max));
            }
        }

        return new ExpeditionObsFact(s.LastLocation ?? "", s.LastObservedUnix, near, limits, s.LimitOwnerErrorKind, s.LimitOwnerOrderId);
    }

    private static bool MatchesExtra(AICandidate c, HashSet<string> extraItems)
    {
        if (extraItems.Count == 0) return false;
        if (c.itemId != ObjectID.None && extraItems.Contains(c.itemId.ToString())) return true;
        if (c.gives != null)
            foreach (var id in c.gives) if (id != ObjectID.None && extraItems.Contains(id.ToString())) return true;
        return false;
    }

    private static bool IsRelevantCandidate(AICandidate c, HashSet<string> planItems, IDictionary<string, bool> valuable,
        int ownedMiningToolLevel, HashSet<string> extraItems)
    {
        if (MatchesExtra(c, extraItems)) return true;
        if (AIReportRelevance.Why(c.itemId.ToString(), planItems, valuable, ownedMiningToolLevel) != null) return true;
        if (c.gives != null)
        {
            for (int i = 0; i < c.gives.Count; i++)
                if (c.gives[i] != ObjectID.None && AIReportRelevance.Why(c.gives[i].ToString(), planItems, valuable, ownedMiningToolLevel) != null) return true;
        }
        return false;
    }

    private static bool AnyYieldPriority(IReadOnlyList<string> yields, HashSet<string> planItems, IDictionary<string, bool> valuable, int ownedMiningToolLevel)
    {
        if (yields == null) return false;
        for (int i = 0; i < yields.Count; i++)
            if (AIReportRelevance.Why(yields[i], planItems, valuable, ownedMiningToolLevel) != null) return true;
        return false;
    }
    // review 고칠 것-1: how many of the nearest visible goal targets stay direct choices, and the label of the deferred
    // walk / dig to a visible target (AIBrain.Candidates DigOreSteps)
    public const int DirectGoalTargets = 3;
    public const int DirectExtraTargets = 3;   // re-review f: nearest visible secondary-goal targets kept direct
    // re-review f: the unfilled secondary-goal items (ObjectID names) of this build; set by AIBrain before Compose
    public static readonly HashSet<string> ExtraGoalItems = new HashSet<string>(StringComparer.Ordinal);
    public const string VisibleTargetLabel = "보이는 채집 대상 ";
    public static IEnumerable<string> HiddenVisibleItems => Sync().HiddenVisible;
    private static string ReportText()
    {
        var s = Sync(); float side = s.SideSeconds + (s.SideStarted < 0 ? 0 : Time.realtimeSinceStartup - s.SideStarted);
        // ③: the current step's record first ("지금:"), the finished ones only by their count (they mixed with the current one)
        string currentWork = ""; var earlier = new List<(string, long, int)>();
        foreach (var record in s.Work.Values) { if (ReferenceEquals(record.Goal, s.Goal)) currentWork = record.Text; else earlier.Add((record.Goal.Text + (record.Goal.countIs == AIGoalCount.Total ? " 합계 기준" : ""), AIGoalCount.Progress(record.Goal.countIs, record.HaveTotal, record.Acquired), record.Goal.count)); }   // 목표 수 규칙 5-2: by the step's count_is
        var limits = new List<string>(); foreach (var limit in Limits(s, out _)) limits.Add("원부탁#"+limit.OrderId+" "+limit.Item+" 최대 "+limit.Maximum+" / 실제확보 "+limit.Acquired);
        string resumeText;
        if (s.Suspended == null) resumeText = ExpeditionReportText.Resume(null, null, 0f);
        else
        {
            bool snapOk = AIWayLayer.Facts.ReadResume(out var snap) && snap.Target != null && snap.Target.Key == (s.Suspended.key ?? "");
            resumeText = ExpeditionReportText.Resume(snapOk ? snap.Target : TargetOf(s.Suspended, s.SuspendedAt), snapOk ? snap.Way : null, Time.realtimeSinceStartup - s.SuspendedAt);
        }
        return "원정: 원래 부탁 " + string.Join(" / ", AIPlanner.Cur.Orders.OpenAll().ConvertAll(x => x.Text))
            + "; 현재 작업 " + s.Goal.Text + "; 곁일 누적 " + side.ToString("F0") + "초; 재개 대상 " + resumeText
            + "; 이번 접속 관측 채집 확보 " + s.Goal.item + " " + s.Ledger.Acquired(s.Goal.item.ToString()) + "; 마지막 결과 " + s.LastResult
            + "; 귀환 맥락 " + s.ReturnContext + "; 다음 작업 " + PlanText()
            + "; 상위 판단·재량 조건 " + ExpeditionReportText.Guidance(s.UpperGuidance, Time.realtimeSinceStartup - s.UpperGuidanceAt, s.UpperGuidanceRev == AIGoals.GoalRevision, s.UpperGuidanceStep)   // ②
            + "; 원정 채집 작업 기록 " + ExpeditionReportText.Work(currentWork, earlier)
            + "; 명시 수량 조건 " + string.Join(" / ",limits) + "; 실행 경계 " + s.LimitFacts + "; 조건 소유 확인 " + s.LimitOwnerError;
    }
}
