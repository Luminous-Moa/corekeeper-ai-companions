// Stable row order and target keys for script choices. The caller maps each AsmCand
// to one AICandidate and owns the body checks, failure notes and tool-short rebuild.
using System;
using System.Collections.Generic;
using System.Text;


// A candidate as the assembler sees it: the fields of AICandidate it reads or writes. One object per AICandidate.
public enum EdgeCandidateRole { None, DoorPlace, DoorRepair, TorchPlace }
public enum WalkTargetKind { None = 0, Chest = 1, Maintenance = 2, CookPot = 3, CraftStation = 4 }

public sealed class AsmCand
{
    public int id;
    public string kind, key, value;
    public string mode, item, label;
    public EdgeCandidateRole edgeRole;
    public bool progress, comesByItself;
    public bool edge;   // review F4 (2026-11-06): a base-edge option (fill, repair, door, materials, torch, pick-up; `:out` too) — set by Select from lEdge
    public bool keep;   // Historical priority metadata for continue/combat/door-close options; no count cut uses it.
    public bool hasTile; public int tx, ty;   // D5: the target tile (a moved target is not the target that failed)
    public bool noSkip;                        // Goal-designated target: keep in candidate list with failure facts only
}

// Candidate lists and current observation consumed by Select.
public sealed class AsmInput
{
    public GoalKind goal;
    public bool free, closeFight, closeFightOff;
    public bool curCombat;   // A retreat that fills gaps keeps its running dig row, too.
    public string curKey = "";
    public List<AsmCand> lCont, lFollow, lCombat, lCraft, lLife, lMine, lDig, lRemember, lItem, lDigExplore, lOther;
    // review F1 (2026-11-06): closing an own door that stands open (the last step of open -> through -> close): in every
    // set — no goal (self-defence), close fight, all — right after the combat options
    public List<AsmCand> lDoor = new List<AsmCand>();
    // review F4: the base-edge options (no goal progress). Out of a close fight they come after the goal's own options
    // without displacing any other option. edgeGoal: a goal whose work is the edge (none yet, 단계 4): then
    // they keep the craft place (before the goal lists).
    public List<AsmCand> lEdge = new List<AsmCand>();
    public bool edgeGoal;
    // recheck N4: a call for the "기지 둘레 부서짐" trigger: the repairs and door re-hangs go first among the edge options
    public bool breachCall;
    public HashSet<AsmCand> foodPicks;
}

public static class AICandidateAssembler
{
    public const int Limit = 0; // compatibility: 0 means no candidate count cut

    // Regroup, choose the set, drop what the body cannot do. The lists in a are changed as the build changed them.
    // Doable / BodyCan are the build's predicates (called exactly where and as often as the build called them).
    public static List<AsmCand> Select(AsmInput a, Func<AsmCand, bool> Doable, Func<AsmCand, bool> BodyCan, out int noBody)
    {
        var runningChoice = a.lCont.Find(c => c.kind == "continue");
        var lCont = a.lCont; var lFollow = a.lFollow; var lCombat = a.lCombat; var lCraft = a.lCraft; var lLife = a.lLife;
        var lMine = a.lMine; var lDig = a.lDig; var lRemember = a.lRemember; var lItem = a.lItem; var lDigExplore = a.lDigExplore; var lOther = a.lOther;
        string curKey = a.curKey;
        var lDoor = a.lDoor ?? new List<AsmCand>(); var lEdge = a.lEdge ?? new List<AsmCand>();
        foreach (var c in lEdge) c.edge = !a.edgeGoal;
        // recheck N2: what the edge share never takes the place of
        foreach (var l in new[] { lCont, lCombat, lLife, lDoor }) if (l != null) foreach (var c in l) c.keep = true;
        // recheck N4: a breach call puts the repairs and door re-hangs first (in the order and in the share)
        if (a.breachCall && lEdge.Count > 1)
        {
            var rep = lEdge.FindAll(IsRepair); var rest = lEdge.FindAll(c => !IsRepair(c));
            lEdge.Clear(); lEdge.AddRange(rep); lEdge.AddRange(rest);
        }
        // Retain the position of a running retreat, meal or follow among the matching rows.
        if (lCont.Count == 1)
        {
            var cc = lCont[0];
            if (curKey.StartsWith("away:", StringComparison.Ordinal)
                || curKey.StartsWith("retreat:", StringComparison.Ordinal)
                || curKey.StartsWith("eat:", StringComparison.Ordinal))
            {
                lCombat.Add(cc);
                lCombat.Sort((a1, b) => CombatOrder(a1).CompareTo(CombatOrder(b)));
                lCont.Clear();
            }
            else if (curKey.StartsWith("follow:", StringComparison.Ordinal)) { lFollow.Insert(0, cc); lCont.Clear(); }
        }
        var list = new List<AsmCand>();
        bool closeSet = false;
        if (a.goal == GoalKind.None)
        {
            if (a.curCombat) list.AddRange(lCont);
            list.AddRange(lCombat); list.AddRange(lDoor);
        }
        else if (a.closeFight && a.closeFightOff) { list.AddRange(lCont); list.AddRange(lFollow); list.AddRange(lCombat); list.AddRange(lDoor); list.AddRange(lCraft); list.AddRange(lEdge); }
        else if (a.closeFight)
        {
            // Close fight still puts combat first. Every executable goal-progress alternative follows, so the
            // AI can choose whether and where to resume the goal; no one-goal candidate quota remains.
            var goalSide = new List<AsmCand>();
            if (a.goal == GoalKind.Follow) goalSide.AddRange(lFollow);
            goalSide.AddRange(lCont); goalSide.AddRange(lCraft); goalSide.AddRange(lMine); goalSide.AddRange(lDig); goalSide.AddRange(lRemember);
            // U.breakoff-pickup (2026-11-04): a pickup the game already does by itself (item flying in / inside the
            // auto-pickup radius) is not "continuing the goal" — offered as the one goal-side option it told the model
            // that leaving the fight for an item that arrives anyway was goal work (combat polish 2, ab3 #1579 #2196).
            // Such pickups are left out of the goal side; walking to a farther item stays (that is real goal work).
            goalSide.AddRange(lItem.FindAll(c => !c.comesByItself)); goalSide.AddRange(lDigExplore);
            if (a.goal != GoalKind.Follow) goalSide.AddRange(lFollow);
            goalSide.AddRange(lOther);
            // U.breakoff-nongoal-pickup (2026-11-04 막힘-멈춤-정리): "break off and continue the goal" is only a real goal
            // step — a candidate marked progress (goal item, goal ore, explore target of an explore goal, the host for a
            // follow goal, a craft/store step of the goal) that the body can do and that is not about to be left out. A
            // walk to a non-goal item 11 tiles away (HeartBerrySeed under an explore goal) was this option 163 + 146 times
            // in the four-player runs; filler mining and a dig toward an enemy are not goal work either. No such step:
            // no break-off option (the combat options stay).
            goalSide.RemoveAll(c => !Doable(c));
            // Keep the running goal action first, then every other qualified goal-side action. The old one-option
            // quota hid valid targets even after the final count cut was removed.
            var continuingGoal = goalSide.Find(c => c.kind == "continue");
            if (continuingGoal != null) { goalSide.Remove(continuingGoal); goalSide.Insert(0, continuingGoal); }
            list.AddRange(lCombat); list.AddRange(lDoor);
            if (a.goal != GoalKind.Follow && lFollow.Exists(c => c.kind == "continue")) list.AddRange(lFollow.FindAll(c => c.kind == "continue"));   // a running teammate follow stays as "continue"
            foreach (var keep in goalSide) if (!list.Contains(keep)) list.Add(keep);
            closeSet = true;
        }
        else { list.AddRange(lCont); list.AddRange(lFollow); list.AddRange(lCombat); list.AddRange(lDoor); list.AddRange(lCraft); if (a.edgeGoal) list.AddRange(lEdge); list.AddRange(lLife); }
        if (!closeSet)
        {
            list.AddRange(lMine); list.AddRange(lDig);
            // free time: no pickups except hunger food while the bag has none (먹거리 자급 1; breaking a ripe plant for
            // hunger comes in lMine the same way)
            list.AddRange(lRemember); list.AddRange(lItem); list.AddRange(lDigExplore); list.AddRange(lOther);
            if (!a.edgeGoal) list.AddRange(lEdge);   // edge options follow the goal's own choices without displacing them
        }
        // Selection policy does not hide other executable actions in None or combat states.
        foreach (var group in new[] { a.lCont, a.lFollow, a.lMine, a.lDig, a.lRemember, a.lItem, a.lDigExplore, a.lOther, a.lCraft, a.lLife, a.lEdge })
            if (group != null) foreach (var c in group) if (!list.Contains(c)) list.Add(c);
        // what the body cannot do (no pick / weapon and no hand slot that can be made empty): not offered, said once
        noBody = list.RemoveAll(c => !BodyCan(c));
        if (runningChoice != null && !list.Contains(runningChoice) && BodyCan(runningChoice)) list.Add(runningChoice);
        return list;
    }

    // a text with its numbers replaced (AIInputTrim.LogChanged reads it): the failure memory's shape
    public static string FailShape(string reason) => WayNotes.Shape(reason);

    // where each offered key's target is now (a skill's end carries it to the failure memory: a Choice record's cell, a take's chest):
    // only a candidate given a place writes its key's tile — one with none (continue, wait, a bag errand) leaves the key's last tile as it was
    public const int OfferTilesMax = 4000;
    public static void OfferTiles(List<AsmCand> list, IDictionary<string, (int x, int y)> offer)
    {
        if (offer.Count > OfferTilesMax) offer.Clear();
        foreach (var c in list) if (c.hasTile && !string.IsNullOrEmpty(c.key)) offer[c.key] = (c.tx, c.ty);
    }

    // Registers candidate target tiles into the offer map; checkCap=false adds incrementally within the same build.
    public static void OfferTiles(IList<(string key, int x, int y)> items, IDictionary<string, (int x, int y)> offer, bool checkCap = true)
    {
        if (checkCap && offer.Count > OfferTilesMax) offer.Clear();
        if (items == null) return;
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (!string.IsNullOrEmpty(it.key)) offer[it.key] = (it.x, it.y);
        }
    }

    // Keep all viable candidates, add "wait" (the coordinator's object), give each a choice value from its target key (the same
    // action keeps its value between calls).
    public static void Finish(List<AsmCand> list, AsmCand wait) => Finish(list, wait, Limit);

    // Historical field retained for source compatibility. No separate edge quota or reallocation remains.
    public const int EdgeShare = 0; // compatibility only: all edge options are retained

    // The legacy limit parameter is ignored: every viable choice and wait are retained.
    public static void Finish(List<AsmCand> list, AsmCand wait, int limit) => Finish(list, wait, limit, out _);

    // edgeCut remains empty for caller compatibility; no candidate is omitted by a numeric limit.
    public static void Finish(List<AsmCand> list, AsmCand wait, int limit, out List<AsmCand> edgeCut)
    {
        edgeCut = new List<AsmCand>();
        var runningChoice = list.Find(c => c.kind == "continue");
        if (runningChoice != null && !list.Contains(runningChoice)) list.Add(runningChoice);
        list.Add(wait);
        // choice values from the target key (the same action keeps its value between calls)
        var used = new HashSet<string>();
        foreach (var c in list)
        {
            string v = KeyLabel(c.key);
            string u = v; int n = 2;
            while (!used.Add(u)) u = v + "_" + n++;
            c.value = u;
        }
    }

    // recheck N4: a repair of the edge or a door hung again (the breach trigger's own options)
    public static bool IsRepair(AsmCand c) => c.kind == "edgerepair" || c.kind == "place" && c.edgeRole == EdgeCandidateRole.DoorRepair;

    // recheck N4: what an edge option is, in a word
    public static string EdgeKindWord(AsmCand c)
    {
        switch (c.kind)
        {
            case "edgefill": return "메우기";
            case "edgerepair": return "보수";
            case "edgemat": return "보수 재료";
            case "edgepickup": return "회수";
            case "basemove": return "기지 정리";   // 기지 설계 ②단계 N9
            case "basedig": return "기지 넓히기";   // 기지 넓히기 W2
            case "groundfix": return "밭 바닥 고르기";
            case "place": return c.edgeRole == EdgeCandidateRole.DoorRepair ? "문 다시 달기" : c.edgeRole == EdgeCandidateRole.DoorPlace ? "문 달기" : c.edgeRole == EdgeCandidateRole.TorchPlace ? "횃불" : "놓기";
            default: return c.kind;
        }
    }

    // recheck N4: one line for the edge options the cut left out ("" when none): "둘레 후보 N개 더 있음(보수 2, 메우기 1)"
    public static string EdgeCutNote(List<AsmCand> cut)
    {
        if (cut == null || cut.Count == 0) return "";
        var order = new List<string>(); var n = new Dictionary<string, int>();
        foreach (var c in cut) { string w = EdgeKindWord(c); if (!n.ContainsKey(w)) { n[w] = 0; order.Add(w); } n[w]++; }
        return $"둘레 후보 {cut.Count}개 더 있음({string.Join(", ", order.ConvertAll(w => $"{w} {n[w]}"))}) — 후보 수 상한으로 이번 목록에서 빠짐";
    }

    public static string KeyLabel(string key)
    {
        if (string.IsNullOrEmpty(key)) return "x";
        var sb = new StringBuilder();
        foreach (char ch in key) sb.Append(char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_');
        return sb.ToString();
    }

    public static int CombatOrder(AsmCand c)
    {
        string k = c.key;
        return k.StartsWith("away:") ? 0 : k.StartsWith("retreat:") ? 1 : k.StartsWith("eat:") ? 2 : 3;
    }
}
