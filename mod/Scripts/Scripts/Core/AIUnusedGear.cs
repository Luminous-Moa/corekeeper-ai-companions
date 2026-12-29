// AIUnusedGear — 안 쓰는 물건 정리 X4 (2026-11-17-안쓰는물건정리 design.md 개정 3.4, 2-7 · 4-2 · 6장; 묶음 ②): the comparison facts the LLM
// judges gear by — Unity-free (core-tests UNUSED-X4). The code gives facts only and never judges (결정 '앞서'): which piece is best is said,
// never refused (Q3 (a)). The game side reads the pieces (AIUnusedGearFacts.cs, X5) and puts the lines into tidy_ask.gear (X6).
//
// One line per kind (objectType) that has a piece to ask about: every piece of that kind in the main base's chests ([안 씀] left out), the AI
// members' bags and worn slots, by the kind's main value (largest first; a kind with none — accessories, shields, lanterns — by its effects),
// "u<n>" on the pieces asked about (this member's own bag pieces; the chest pieces only for the asking member, Q6), "(이 종류에서 값 가장 큼)"
// on the best, "(남은 단계가 씀)" on a piece a plan uses (M4: keep only), then "쓸 수 있는 <kind> n개 / AI 멤버 m명", the members' best (N3:
// the host left out, a member not read 모름) and "효과 없음" when no piece has one. At most LinesMax lines (kinds); every piece of a kind
// in its line (unusedfix-8b, 사용자 결정 2026-11-20), only a line past LineChars (10,000, a safety cap) cut, with '(비교 조각 n개 줄임)'.
// The signature (4-2 조건 4, 4-4) is made of the pieces and their durability words, never the numbers (H4: using a pick does not change it).
using System;
using System.Collections.Generic;
using System.Text;

public enum GearAt { Bag, Worn, Chest }

public enum GearPlanUseKind { None = 0, Step = 1, Taken = 2 }

// What of a plan uses a gear piece: a step left (its verb and item) or this plan's take that took it out. None: no plan uses it.
public sealed class GearPlanUse
{
    public static readonly GearPlanUse None = new GearPlanUse(GearPlanUseKind.None, "", "");

    public GearPlanUseKind Kind { get; }
    public string Do { get; }
    public string Item { get; }

    private GearPlanUse(GearPlanUseKind kind, string doVerb, string item)
    {
        Kind = kind;
        Do = doVerb ?? "";
        Item = item ?? "";
    }

    public static GearPlanUse Step(string doVerb, string item) => new GearPlanUse(GearPlanUseKind.Step, doVerb, item);
    public static GearPlanUse Taken(string item) => new GearPlanUse(GearPlanUseKind.Taken, "", item);

    public bool Any => Kind != GearPlanUseKind.None;
    // "남은 단계 give CopperSword" / "이번 계획 take가 꺼낸 WoodMiningPick"; "" none
    public string Text => Kind == GearPlanUseKind.Step ? $"남은 단계 {Do} {Item}" : Kind == GearPlanUseKind.Taken ? $"이번 계획 take가 꺼낸 {Item}" : "";
}

// one gear piece as the facts reader saw it (X5)
public sealed class GearPiece
{
    public string Item = ""; public int Variation;
    public string Kind = "";                 // the objectType name (MiningPick, MeleeWeapon, HelmArmor, Ring …)
    public int Value = -1;                   // the kind's main value (6장): -1 none (effects only)
    public string ValueWord = "";            // "캐기" · "피해" · "방어"
    public int Level;                        // 0 not known
    public int Amount, Max;                  // durability (Max 0: none)
    public List<string> Effects = new List<string>();
    public string Set = "";                  // unusedfix-8b: the set tag from the knowledge graph ("[철제 세트]", "[우주 세트 2벌: 화상에 면역]"; "" none)
    public string Use = "";                  // unusedfix-8b: what it is for when it has no equip effect (KG: "말루가즈 소환 우상 재료", else its description cut; "" none)
    public string Repair = "";               // unusedfix-8c: a broken one's repair facts for the asking member (AIRepairFacts.Words; "" none)
    public GearAt At; public string Owner = "";   // the member (bag / worn); "" for a chest piece
    public string Chest = ""; public int X, Y;    // a chest piece: its key and tile
    public bool InUnused;                    // a chest piece in an [안 씀] chest (GearFacts.UnusedPieces)
    public int Slot = -1;
    public bool Guard;                       // 2-7 검수 A5: never asked, any value refused (the hand, the chosen hand, the only usable pick / melee)
    public GearPlanUse PlanUse = GearPlanUse.None;   // 2-7 M4: what of a plan uses it (the step's verb and item, or this plan's take): asked, keep only
    public bool Usable => Max <= 0 || Amount > 0;
    public int Percent => Max <= 0 ? 100 : (int)Math.Max(0L, (long)Amount * 100 / Max);
    public string Key => At == GearAt.Chest ? GearJudged.ChestKey(Chest, Slot, Item, Variation) : GearJudged.BagKey(Owner, Slot, Item, Variation);
}

// what the reader saw at one look: this member, the AI members (host left out) and the pieces
public sealed class GearFacts
{
    public string Me = "";
    public List<string> Members = new List<string>();
    public HashSet<string> Unread = new HashSet<string>(StringComparer.Ordinal);   // members whose slots could not be read (모름)
    public HashSet<string> ChestsRead = new HashSet<string>(StringComparer.Ordinal);   // the main base's chests whose slots were read (an empty one too) with its roles known
    // may p be asked about and judged: a chest piece only when its chest counts as read
    public bool Judgeable(GearPiece p) => p.At != GearAt.Chest || ChestsRead.Contains(p.Chest);
    public HashSet<string> LeftOut = new HashSet<string>(StringComparer.Ordinal);   // the chests the host left out of the sorting
    // a piece in a general chest of the base that is sorted
    public bool Sorted(GearPiece p) => p.At == GearAt.Chest && ChestsRead.Contains(p.Chest) && !LeftOut.Contains(p.Chest);
    public List<GearPiece> Pieces = new List<GearPiece>();
    public List<GearPiece> UnusedPieces = new List<GearPiece>();   // the gear in the [안 씀] chests: never compared nor asked about, only the ledger's
    public List<GearPiece> LedgerPieces() { var l = new List<GearPiece>(Pieces); l.AddRange(UnusedPieces); return l; }
}

public sealed class GearLines
{
    public List<string> Lines = new List<string>();
    public List<GearPiece> Asked = new List<GearPiece>();   // u1 … in order
    public string Sig = "";
    public bool Short;   // nothing compared (AIReportGear.SelectShortGear)
    public int Chars { get { int n = 0; foreach (var l in Lines) n += l.Length; return n; } }
}

public static class AIUnusedGear
{
    // unusedfix-8b (사용자 결정 2026-11-20 '900자는 너무 작음', then '안전 상한 1만 자'): every piece of a kind is in its line; only a line past
    // LineChars (a safety cap a normal line never reaches — a late base's chests full of one kind) is cut from the end (not asked pieces first,
    // then asked ones — a cut piece is not asked this time) and says '(비교 조각 n개 줄임)'. At most LinesMax kinds. A kind with neither a value nor
    // an effect on any piece says its use (the knowledge graph's '… 재료', GearPiece.Use) or, with none known, that it has no use facts
    // (ShamanBossCrystalShard: keep, unused and share were mixed for it)
    public const int LinesMax = 6, LineChars = 10000;
    public static string CutWords(int n) => $" (비교 조각 {n}개 줄임)";
    public const string NoUseWords = "용도 정보 없음 — 모르면 keep";
    // code-review-8b 하-3: a broken piece's effects and set apply again once it is repaired (r:gear-broken) — said beside 부서짐
    // unusedfix-8c: then its repair facts after '; ' (sim-repair V1: "부서짐(수리하면 효과 돌아옴; 수리: 폐품 조각 1(가진 6) · …)")
    public static string BrokenWords(GearPiece p, bool hasRepairOverride = false, string repairOverride = null)
    {
        string repair = hasRepairOverride ? (repairOverride ?? "") : p.Repair;
        return "부서짐" + AIRepairFacts.Bracket(p.Effects.Count > 0 || p.Set != "" ? $"수리하면 {(p.Effects.Count > 0 && p.Set != "" ? "효과·세트" : p.Set != "" ? "세트" : "효과")} 돌아옴" : "", repair);
    }
    public const string Best = "(이 종류에서 값 가장 큼)", PlanUses = "(남은 단계가 씀)";

    // 4-4: the durability in words only (the signature: using a pick never changes it, H4)
    public static string DurWord(int amount, int max) { switch (AIGearWear.Level(amount, max)) { case WearLevel.Broken: return "부서짐"; case WearLevel.Worn: return "닳음"; case WearLevel.Usable: return "쓸 만함"; case WearLevel.Full: return "새것"; case WearLevel.Reinforced: return "강화됨"; default: return ""; } }
    // the kind's best main value among the usable pieces (every place); -1: the kind has no value (or no usable piece)
    public static int KindBest(IList<GearPiece> pieces, string kind)
    {
        int b = -1; if (pieces == null) return b;
        foreach (var p in pieces) if (p != null && p.Kind == kind && p.Usable && p.Value > b) b = p.Value;
        return b;
    }
    // Steps that use a bag gear piece directly (give, equip, hold, place, store, drop, use); maintain is checked separately for slot/slots/all/mode.
    static readonly string[] UseDos = { "give", "equip", "hold", "place", "store", "drop", "use" };
    static bool SameItem(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    // Removes code-inserted tidy steps so an automatic gear move does not treat itself as plan use.
    public static List<PlanStep> FilterPlanStepsForUse(IEnumerable<PlanStep> steps, Func<PlanStep, string> kindOf)
    {
        var res = new List<PlanStep>();
        if (steps == null) return res;
        foreach (var st in steps)
        {
            if (st == null) continue;
            if (kindOf != null && kindOf(st) == AIPlanCode.Tidy) continue;
            res.Add(st);
        }
        return res;
    }
    static bool HasNamedItem(PlanStep st) => st != null && !string.IsNullOrEmpty(st.Item) && !SameItem(st.Item, "null");
    static bool IsMaintainBagUse(PlanStep st) => st != null && st.Do == "maintain" && !string.Equals(st.Mode ?? "", "recover", StringComparison.OrdinalIgnoreCase);
    static bool MaintainUsesPiece(PlanStep st, GearPiece p)
    {
        if (!IsMaintainBagUse(st) || p == null) return false;
        if (string.Equals(st.From ?? "", "unused", StringComparison.Ordinal)) return false;
        bool hasItem = HasNamedItem(st);
        if (st.Slots != null && st.Slots.Length > 0) return AISlotPins.Names(st, p.Slot);
        if (st.Slot >= 0) return AISlotPins.Names(st, p.Slot) && (!hasItem || SameItem(st.Item, p.Item));
        if (string.Equals(st.Mode ?? "", "repair", StringComparison.OrdinalIgnoreCase))
        {
            if (st.All || !hasItem) return (!hasItem || SameItem(st.Item, p.Item)) && AIMaintenanceScript.NeedsAutoRepair(p.Amount, p.Max);
            return SameItem(st.Item, p.Item) && AIMaintenanceScript.NeedsExplicitRepair(p.Amount, p.Max);
        }
        return hasItem && SameItem(st.Item, p.Item);
    }
    public static GearPlanUse PlanUseOf(string item, IEnumerable<PlanStep> left, IDictionary<string, int> taken)
    {
        if (string.IsNullOrEmpty(item)) return GearPlanUse.None;
        if (left != null)
            foreach (var st in left)
            {
                if (st == null) continue;
                if (SameItem(st.Item, item) && (Array.IndexOf(UseDos, st.Do) >= 0 || (IsMaintainBagUse(st) && !string.Equals(st.From ?? "", "unused", StringComparison.Ordinal)))) return GearPlanUse.Step(st.Do, item);
            }
        if (taken != null)
            foreach (var kv in taken)
                if (kv.Value > 0 && SameItem(kv.Key, item)) return GearPlanUse.Taken(item);
        return GearPlanUse.None;
    }
    // Matches a specific bag gear piece against remaining plan steps and this plan's takes.
    public static GearPlanUse PlanUseOf(GearPiece p, IEnumerable<PlanStep> left, IDictionary<string, int> taken, bool otherUsable)
    {
        if (p == null || string.IsNullOrEmpty(p.Item)) return GearPlanUse.None;
        var steps = left == null ? new List<PlanStep>() : new List<PlanStep>(left);
        bool crafted = steps.Exists(s => s != null && (s.Do == "craft" || s.Do == "take") && SameItem(s.Item, p.Item));
        foreach (var st in steps)
        {
            if (st == null) continue;
            if (st.Do == "maintain")
            {
                if (MaintainUsesPiece(st, p)) return GearPlanUse.Step(st.Do, p.Item);
                continue;
            }
            if (!SameItem(st.Item, p.Item) || Array.IndexOf(UseDos, st.Do) < 0) continue;
            if (st.Slot >= 0) { if (AISlotPins.Names(st, p.Slot)) return GearPlanUse.Step(st.Do, p.Item); continue; }
            if (!p.Usable && (st.Do == "equip" || st.Do == "hold") && (otherUsable || crafted)) continue;
            return GearPlanUse.Step(st.Do, p.Item);
        }
        return p.Usable ? PlanUseOf(p.Item, null, taken) : GearPlanUse.None;
    }
    // the main value of a kind (6장): weapons their damage, mining tools their mining bonus, armor its armor bonus; the rest none (effects)
    public static string ValueWordOf(string kind)
    {
        switch (kind)
        {
            case "MeleeWeapon": case "RangeWeapon": case "SummoningWeapon": case "ThrowingWeapon": case "BeamWeapon": return "피해";
            case "MiningPick": case "DrillTool": case "Sledge": case "Shovel": return "캐기";
            case "Helm": case "BreastArmor": case "PantsArmor": return "방어";
            default: return "";
        }
    }
    // the order within a kind: the main value (or the effects' count), the level, the durability, then the key
    static int Order(GearPiece a, GearPiece b)
    {
        int d = b.Value.CompareTo(a.Value); if (d != 0) return d;
        d = b.Effects.Count.CompareTo(a.Effects.Count); if (d != 0) return d;
        d = b.Level.CompareTo(a.Level); if (d != 0) return d;
        d = b.Percent.CompareTo(a.Percent); if (d != 0) return d;
        return string.CompareOrdinal(a.Key, b.Key);
    }
    public readonly struct CompareDisplayEntry
    {
        public readonly GearPiece Piece;
        public readonly int Count;
        public CompareDisplayEntry(GearPiece piece, int count) { Piece = piece; Count = count; }
    }

    private static bool IsCompareOnlyChest(GearPiece p, bool isAsked)
        => p != null && p.At == GearAt.Chest && !isAsked && (p.PlanUse == null || !p.PlanUse.Any);

    private static string CompareGroupKey(GearPiece p, Func<GearPiece, string> repairOf)
    {
        var sb = new StringBuilder();
        sb.Append(p.Item ?? "").Append('\u001f')
          .Append(p.Variation).Append('\u001f')
          .Append(p.Usable ? '1' : '0').Append('\u001f')
          .Append(p.Level).Append('\u001f')
          .Append(p.Value).Append('\u001f')
          .Append(p.ValueWord ?? "").Append('\u001f')
          .Append(p.Set ?? "").Append('\u001f')
          .Append(p.Use ?? "").Append('\u001f');
        if (!p.Usable)
        {
            string repair = repairOf != null && p.Max > 0 && p.Amount <= 0 ? (repairOf(p) ?? "") : (p.Repair ?? "");
            sb.Append(repair).Append('\u001f');
        }
        if (p.Effects != null)
            for (int i = 0; i < p.Effects.Count; i++)
                sb.Append(p.Effects[i] ?? "").Append('\u001e');
        return sb.ToString();
    }

    private static bool IsBetterCompareRep(GearPiece cand, GearPiece cur)
    {
        if (cur == null) return true;
        if (cand.Usable != cur.Usable) return cand.Usable;
        if (cand.Percent != cur.Percent) return cand.Percent > cur.Percent;
        if (cand.Amount != cur.Amount) return cand.Amount > cur.Amount;
        return string.CompareOrdinal(cand.Key, cur.Key) < 0;
    }

    // Groups identical comparison-only chest pieces (unasked, not plan-used) by Item, Variation, Usable, Level, Value,
    // Effects, Set, Use, and broken Repair info, keeping only the highest-durability representative with its group count.
    public static List<CompareDisplayEntry> CompactComparePieces(IList<GearPiece> keep, IList<bool> isAsked, Func<GearPiece, string> repairOf = null)
    {
        var res = new List<CompareDisplayEntry>();
        if (keep == null || keep.Count == 0) return res;
        var groups = new Dictionary<string, (GearPiece rep, int count)>(StringComparer.Ordinal);
        for (int i = 0; i < keep.Count; i++)
        {
            var p = keep[i];
            bool asked = isAsked != null && i < isAsked.Count && isAsked[i];
            if (!IsCompareOnlyChest(p, asked)) continue;
            string key = CompareGroupKey(p, repairOf);
            if (!groups.TryGetValue(key, out var g))
                groups[key] = (p, 1);
            else
                groups[key] = (IsBetterCompareRep(p, g.rep) ? p : g.rep, g.count + 1);
        }
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < keep.Count; i++)
        {
            var p = keep[i];
            if (p == null) continue;
            bool asked = isAsked != null && i < isAsked.Count && isAsked[i];
            if (!IsCompareOnlyChest(p, asked))
            {
                res.Add(new CompareDisplayEntry(p, 1));
                continue;
            }
            string key = CompareGroupKey(p, repairOf);
            var g = groups[key];
            if (ReferenceEquals(p, g.rep) && emitted.Add(key))
                res.Add(new CompareDisplayEntry(p, g.count));
        }
        return res;
    }

    public static string Where(GearPiece p, string me, int chestGroupCount = 1) =>
        p.At == GearAt.Chest
            ? (chestGroupCount > 1 ? $"[상자 {p.X},{p.Y} 칸 {p.Slot} 등 ×{chestGroupCount}]" : $"[상자 {p.X},{p.Y} 칸 {p.Slot}]")
            : p.Owner == me ? (p.At == GearAt.Worn ? "[내 착용]" : $"[내 가방 칸 {p.Slot}]") : $"[{p.Owner} {(p.At == GearAt.Worn ? "착용" : "가방")}]";
    // one piece: "u1 CopperMiningPick 캐기 +40 내구 12% [상자 -5,-1 칸 2]" (+ Lv when the same item comes at other levels, effects, the marks); where false: without the place
    public static string PieceText(GearPiece p, int u, string me, bool showLevel, int best, bool hasRepairOverride = false, string repairOverride = null, int chestGroupCount = 1, bool where = true)
    {
        var sb = new StringBuilder();
        if (u > 0) sb.Append('u').Append(u).Append(' ');
        sb.Append(p.Item);
        if (showLevel && p.Level > 0) sb.Append(" Lv").Append(p.Level);
        if (p.Value >= 0) sb.Append(' ').Append(p.ValueWord == "" ? "값" : p.ValueWord).Append(" +").Append(p.Value);
        if (p.Max > 0) sb.Append(p.Amount <= 0 ? " " + BrokenWords(p, hasRepairOverride, repairOverride) : $" 내구 {p.Percent}%");
        if (p.Effects.Count > 0) sb.Append(" {").Append(string.Join(AIGearWords.Join, p.Effects)).Append('}');
        if (p.Set != "") sb.Append(' ').Append(p.Set);
        if (p.Value < 0 && p.Effects.Count == 0 && p.Use != "") sb.Append(" (용도: ").Append(p.Use).Append(')');   // unusedfix-8b (KG): no value, no effect — its use
        if (where) sb.Append(' ').Append(Where(p, me, chestGroupCount));
        if (best >= 0 && p.Value == best && p.Usable) sb.Append(' ').Append(Best);
        if (p.PlanUse.Any) sb.Append(' ').Append(PlanUses);
        return sb.ToString();
    }
    // 'the members' best' (N3): each AI member's best usable piece of the kind (worn or bag), "모름" when not read, "없음" when none; me "(나)"
    public static string MembersBest(GearFacts f, string kind)
    {
        var parts = new List<string>();
        foreach (var m in f.Members)
        {
            string who = m + (m == f.Me ? "(나)" : "");
            if (f.Unread.Contains(m)) { parts.Add(who + " 모름"); continue; }
            GearPiece b = null;
            foreach (var p in f.Pieces) if (p.Kind == kind && p.At != GearAt.Chest && p.Owner == m && p.Usable && (b == null || Order(p, b) < 0)) b = p;
            parts.Add(b == null ? who + " 없음" : $"{who} {b.Item}{(b.Value >= 0 ? " +" + b.Value : b.Effects.Count > 0 ? " {" + string.Join(AIGearWords.Join, b.Effects) + "}" : "")}");
        }
        return "멤버별 가장 좋은 것: " + string.Join(" · ", parts);
    }
}
