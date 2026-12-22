// AIPotUse — whether a member may use a base cooking pot now (Unity-free; core-tests POTUSE).
// Pots are shared base facilities: any member may use any pot it knows. A member that put ingredients in keeps a put record on
// its own memory of that pot; the judgement reads what the pot holds now and the records of every member on that pot:
//   inputs empty (no other member sending)      → Use   (anyone may take a finished dish or put)
//   my active-batch record matches the pot      → Mine  (joint Mine for same-pair co-cookers; put · fill · clear · take · wait)
//   anything else                               → Avoid (both inputs full: cooking — different recipe avoided, same pair may
//                                                  co-cook via AllowsPut; one input left with nobody sending: stalled — clearout)
using System;
using System.Collections.Generic;

// What a member put into a pot: the two inputs it meant, the dish they make, when it sent them, whether the move is still
// unconfirmed (Putting), and the start timestamp of the active batch (BatchStartMs, 0 when unknown/legacy).
public sealed class PotRecord
{
    public string Member = "";
    public int InA, VarA, InB, VarB, Dish, DishVar;
    public long AtMs;
    public bool Putting;
    public long BatchStartMs;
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
    public bool Cooking, Stalled, Putting, HasMine;
    public string By = "";     // the member whose record matches ("" not known: the host or nobody's record)

    // the words for an avoided pot ("" for one in use)
    public string Why => Kind != PotUseKind.Avoid ? ""
        : Putting ? $"{By}가 넣는 중"
        : Cooking ? (By == "" ? "누가 넣었는지 모르는 요리 중" : $"{By}가 요리 중")
        : Stalled ? "한쪽 입력만 남아 멈춤" + (By == "" ? "" : $"({By}가 넣음)")
        : "";

    // a copy of an avoid judgement; null when the pot may be used
    public static PotUse AvoidCopy(PotUse u) => u == null || u.Kind != PotUseKind.Avoid ? null
        : new PotUse { Kind = u.Kind, Cooking = u.Cooking, Stalled = u.Stalled, Putting = u.Putting, HasMine = u.HasMine, By = u.By };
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

    // Latest fresh-batch start timestamp among live matching confirmed records (0 when none).
    public static long ActiveBatchStart(IList<PotRecord> records, PotState st, long nowMs)
    {
        long start = 0;
        if (records == null) return 0;
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (r != null && !r.Putting && r.BatchStartMs > start && Matches(r, st, nowMs))
                start = r.BatchStartMs;
        }
        return start;
    }

    private static bool InActiveBatch(PotRecord r, long batchStart)
        => r.Putting || batchStart <= 0 || (r.BatchStartMs > 0 ? r.BatchStartMs >= batchStart : r.AtMs >= batchStart);

    public static PotUse Decide(PotState st, string me, IList<PotRecord> records, long nowMs)
    {
        long batchStart = ActiveBatchStart(records, st, nowMs);
        var myMatch = Latest(records, r => r.Member == me && Matches(r, st, nowMs) && InActiveBatch(r, batchStart));
        var myPutting = Latest(records, r => r.Member == me && r.Putting && Live(r, nowMs));
        if (myPutting != null) return new PotUse { Kind = PotUseKind.Mine, By = me };
        var otherPutting = Latest(records, r => r.Member != me && r.Putting && Live(r, nowMs));
        if (otherPutting != null)
            return new PotUse { Kind = PotUseKind.Avoid, Putting = true, By = otherPutting.Member, HasMine = myMatch != null };

        var top = Latest(records, r => Matches(r, st, nowMs) && InActiveBatch(r, batchStart));
        if (st.InputsEmpty)
        {
            if (myMatch != null) return new PotUse { Kind = PotUseKind.Mine, By = me };
            return new PotUse { Kind = PotUseKind.Use, By = top?.Member ?? "" };
        }
        if (st.Cooking)
        {
            if (myMatch != null) return new PotUse { Kind = PotUseKind.Mine, By = me };
            return new PotUse { Kind = PotUseKind.Avoid, Cooking = true, By = top?.Member ?? "" };
        }
        if (top != null && top.Member == me) return new PotUse { Kind = PotUseKind.Mine, By = me };
        return new PotUse { Kind = PotUseKind.Avoid, Stalled = true, By = top?.Member ?? "" };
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

    // Whether a cooking pot's two input slots hold the exact same ingredient pair (direct or swapped slot order).
    public static bool MatchesCookingPair(PotState st, int a, int varA, int b, int varB, out bool swapped)
    {
        swapped = false;
        if (!st.Cooking) return false;
        if (st.InA == a && st.VarA == varA && st.InB == b && st.VarB == varB) return true;
        if (st.InA == b && st.VarA == varB && st.InB == a && st.VarB == varA) { swapped = true; return true; }
        return false;
    }

    // Whether a put of (a, varA) + (b, varB) is allowed: empty usable pot, or cooking pot (own/other/host) with matching pair.
    public static bool AllowsPut(PotUse u, PotState st, int a, int varA, int b, int varB, out bool swapped)
    {
        swapped = false;
        if (u == null) return false;
        if (st.InputsEmpty) return Allows(u, "put");
        if (u.Putting || !st.Cooking) return false;
        if (u.Kind != PotUseKind.Mine && !(u.Kind == PotUseKind.Avoid && u.Cooking)) return false;
        return MatchesCookingPair(st, a, varA, b, varB, out swapped);
    }

    // My dish is no longer in the pot: the inputs are not mine (empty or another's) and the output holds none of my dish. A record
    // still sending is not gone.
    public static bool MineGone(PotRecord mine, PotState st)
    {
        if (mine == null || mine.Putting) return false;
        return !InputsAre(mine, st) && !OutputIs(mine, st);
    }

    // Batch-aware MineGone: also gone when a newer fresh batch started on this pot after my confirmed record.
    public static bool MineGone(PotRecord mine, PotState st, IList<PotRecord> records, long nowMs)
    {
        if (mine == null || mine.Putting) return false;
        if (MineGone(mine, st)) return true;
        long batchStart = ActiveBatchStart(records, st, nowMs);
        return !InActiveBatch(mine, batchStart);
    }

    // The output is my dish: my live record matches the output and belongs to the active batch.
    public static bool OutputMine(string me, PotState st, IList<PotRecord> records, long nowMs)
    {
        if (st.OutN <= 0) return false;
        long batchStart = ActiveBatchStart(records, st, nowMs);
        return Latest(records, r => r.Member == me && Live(r, nowMs) && OutputIs(r, st) && InActiveBatch(r, batchStart)) != null;
    }

    // Whether another member holds a confirmed live record matching this output in the active batch.
    public static bool HasOtherOutputOwner(string me, PotState st, IList<PotRecord> records, long nowMs)
    {
        if (st.OutN <= 0 || records == null) return false;
        long batchStart = ActiveBatchStart(records, st, nowMs);
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (r != null && r.Member != me && !r.Putting && Live(r, nowMs) && OutputIs(r, st) && InActiveBatch(r, batchStart))
                return true;
        }
        return false;
    }
}
