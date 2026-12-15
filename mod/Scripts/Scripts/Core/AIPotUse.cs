// AIPotUse — whether a member may use a base cooking pot now (Unity-free; core-tests POTUSE).
// Pots are shared base facilities: any member may use any pot it knows. A member that put ingredients in keeps a put record on
// its own memory of that pot; the judgement reads what the pot holds now and the records of every member on that pot:
//   inputs empty (no other member sending)      → Use   (anyone may take a finished dish or put)
//   the latest record matching the pot is mine  → Mine  (put · fill · clear · take · wait)
//   anything else                               → Avoid (both inputs full: cooking, nothing comes out; one input left with
//                                                  nobody sending: stalled — a member that needs the pot may clear it out)
using System;
using System.Collections.Generic;

// What a member put into a pot: the two inputs it meant, the dish they make, when it sent them, and whether the move is still
// unconfirmed (Putting).
public sealed class PotRecord
{
    public string Member = "";
    public int InA, VarA, InB, VarB, Dish, DishVar;
    public long AtMs;
    public bool Putting;
}

// What a pot holds now (ids as ints).
public struct PotState
{
    public int InA, VarA, NA, InB, VarB, NB, OutId, OutVar, OutN;
    public bool InputsEmpty => NA <= 0 && NB <= 0;
    public bool Cooking => NA > 0 && NB > 0;
}

public enum PotUseKind { Use, Mine, Avoid }

public sealed class PotUse
{
    public PotUseKind Kind;
    public bool Cooking, Stalled, Putting;
    public string By = "";     // the member whose record matches ("" not known: the host or nobody's record)

    // the words for an avoided pot ("" for one in use)
    public string Why => Kind != PotUseKind.Avoid ? ""
        : Putting ? $"{By}가 넣는 중"
        : Cooking ? (By == "" ? "누가 넣었는지 모르는 요리 중" : $"{By}가 요리 중")
        : Stalled ? "한쪽 입력만 남아 멈춤" + (By == "" ? "" : $"({By}가 넣음)")
        : "";

    // a copy of an avoid judgement; null when the pot may be used
    public static PotUse AvoidCopy(PotUse u) => u == null || u.Kind != PotUseKind.Avoid ? null
        : new PotUse { Kind = u.Kind, Cooking = u.Cooking, Stalled = u.Stalled, Putting = u.Putting, By = u.By };
}

// One look at a pot: its id and tile, how far it was, what its two inputs and its output held and how long the dish had left
// (-1 not read). Text is the pot as the cook facts and the life lines show it.
public sealed class PotLook
{
    public string Id = "", InA = "", InB = "", OutId = "";
    public int X, Y, NA, NB, OutN;
    public float Dist, TimeLeft = -1f;
    public bool Cooking => NA > 0 && NB > 0;
    public PotLook Copy() => new PotLook { Id = Id, InA = InA, InB = InB, OutId = OutId, X = X, Y = Y, NA = NA, NB = NB, OutN = OutN, Dist = Dist, TimeLeft = TimeLeft };
    public string Text => $"{Id} ({X},{Y}) {Dist:F1}칸: 입력 [{(NA > 0 ? $"{InA} {NA}" : "빈 칸")}, {(NB > 0 ? $"{InB} {NB}" : "빈 칸")}], 출력 {(OutN > 0 ? $"{OutId} {OutN}" : "빈 칸")}{(Cooking ? $", 요리 중{(TimeLeft >= 0f ? $"(이번 접시 {TimeLeft:F0}초 남음)" : "")}" : "")}";
}

public static class AIPotUse
{
    // a Putting record older than this is no longer read (the settle on every end of the put skill is the normal way out)
    public const long PuttingMaxMs = 10000;

    public static bool Live(PotRecord r, long nowMs) => r != null && (!r.Putting || nowMs - r.AtMs < PuttingMaxMs);

    // The record's ingredients are what the filled inputs hold. With both inputs empty, only a record still sending, or one whose
    // dish is in the output, matches.
    public static bool Matches(PotRecord r, PotState st, long nowMs)
    {
        if (!Live(r, nowMs)) return false;
        if (st.InputsEmpty) return r.Putting || OutputIs(r, st);
        return InputsAre(r, st);
    }

    private static bool InputsAre(PotRecord r, PotState st)
    {
        if (st.InputsEmpty) return false;
        if (st.NA > 0 && (st.InA != r.InA || st.VarA != r.VarA)) return false;
        if (st.NB > 0 && (st.InB != r.InB || st.VarB != r.VarB)) return false;
        return true;
    }

    private static bool OutputIs(PotRecord r, PotState st) => st.OutN > 0 && st.OutId == r.Dish && st.OutVar == r.DishVar;

    private static PotRecord Latest(IList<PotRecord> records, Func<PotRecord, bool> ok)
    {
        PotRecord best = null;
        if (records != null) foreach (var r in records) if (r != null && ok(r) && (best == null || r.AtMs > best.AtMs)) best = r;
        return best;
    }

    public static PotUse Decide(PotState st, string me, IList<PotRecord> records, long nowMs)
    {
        var top = Latest(records, r => Matches(r, st, nowMs));
        var otherPutting = Latest(records, r => r.Putting && r.Member != me && Live(r, nowMs));
        if (top != null && top.Member == me) return new PotUse { Kind = PotUseKind.Mine, By = me };
        if (st.InputsEmpty)
        {
            if (otherPutting != null) return new PotUse { Kind = PotUseKind.Avoid, Putting = true, By = otherPutting.Member };
            return new PotUse { Kind = PotUseKind.Use, By = top?.Member ?? "" };
        }
        string by = top?.Member ?? "";
        if (st.Cooking) return new PotUse { Kind = PotUseKind.Avoid, Cooking = true, By = by };
        if (top != null && top.Putting || otherPutting != null)
        {
            string who = top != null && top.Putting ? top.Member : otherPutting.Member;
            return new PotUse { Kind = PotUseKind.Avoid, Putting = true, By = who };
        }
        return new PotUse { Kind = PotUseKind.Avoid, Stalled = true, By = by };
    }

    // put · fill · clear · take · wait · clearout
    public static bool Allows(PotUse u, string mode)
    {
        if (u == null) return false;
        switch (u.Kind)
        {
            case PotUseKind.Mine: return true;
            case PotUseKind.Use: return mode == "put" || mode == "take" || mode == "wait" || mode == "clearout";
            default: return u.Stalled && mode == "clearout";
        }
    }

    // My dish is no longer in the pot: the inputs are not mine (empty or another's) and the output holds none of my dish. A record
    // still sending is not gone.
    public static bool MineGone(PotRecord mine, PotState st)
    {
        if (mine == null || mine.Putting) return false;
        return !InputsAre(mine, st) && !OutputIs(mine, st);
    }

    // The output is my dish: my latest record names it and no other member has a later record matching the pot.
    public static bool OutputMine(string me, PotState st, IList<PotRecord> records, long nowMs)
    {
        if (st.OutN <= 0) return false;
        var mine = Latest(records, r => r.Member == me && Live(r, nowMs) && OutputIs(r, st));
        if (mine == null) return false;
        return Latest(records, r => r.Member != me && r.AtMs > mine.AtMs && Matches(r, st, nowMs)) == null;
    }
}
