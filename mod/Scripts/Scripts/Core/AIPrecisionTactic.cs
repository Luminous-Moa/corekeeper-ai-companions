using System;
using System.Collections.Generic;
using System.Text;
using Unity.Mathematics;

public enum PrecisionCode
{
    None, MoveSpot, HoldSpot, SlipPast, SpreadAlly, HoeHazard,
    PokeLure, EngageMelee, EngageRanged, MarkApart, FocusSummon, Done
}

public static class PrecisionCodesMask
{
    private static readonly string[] Names = { "", "move_spot", "hold_spot", "slip_past", "spread_ally",
        "hoe_hazard", "poke_lure", "engage_melee", "engage_ranged", "mark_apart", "focus_summon", "done" };
    public static string Wire(PrecisionCode code) => Names[(int)code];
    public static List<string> Available(bool melee, bool ranged, bool hoe)
    {
        var result = new List<string>(10);
        for (int i = 1; i <= (int)PrecisionCode.SpreadAlly; i++) result.Add(Names[i]);
        if (hoe) result.Add(Wire(PrecisionCode.HoeHazard));
        if (ranged) result.Add(Wire(PrecisionCode.PokeLure));
        if (melee) result.Add(Wire(PrecisionCode.EngageMelee));
        if (ranged) result.Add(Wire(PrecisionCode.EngageRanged));
        if (melee || ranged) { result.Add(Wire(PrecisionCode.MarkApart)); result.Add(Wire(PrecisionCode.FocusSummon)); }
        return result;
    }
}

public sealed class SurfacePrecisionTactic
{
    public string Source, Intent;
    public bool Waiting => Source.StartsWith("llm:hold#", StringComparison.Ordinal);
    public bool HasAnchor;
    public int2 AnchorTile;
}

public sealed class PrecisionTacticStore
{
    public SurfacePrecisionTactic Active { get; private set; }
    public string OwnerSource => Active?.Source;
    public int TacticSeq { get; private set; }
    public bool LeftBaseSinceSet { get; private set; }
    public ReportTacticFact CachedReportFact { get; private set; }
    public float LastBaseLatchAt;
    public Action Changed;

    public void Apply(PlanAnswer answer, bool replace, string source, bool inBase, int downSeq, int gatheredDownSeq)
    {
        if (downSeq != gatheredDownSeq) return;
        if (answer == null || !answer.HasTactic)
        {
            if (replace) Clear();
            return;
        }
        if (answer.TacticClear) { Clear(); return; }
        Active = answer.Tactic;
        Active.Source = source;
        LeftBaseSinceSet = !inBase;
        CachedReportFact = new ReportTacticFact(Active);
        TacticSeq++;
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (Active == null) return;
        Active = null;
        CachedReportFact = null;
        LeftBaseSinceSet = false;
        TacticSeq++;
        Changed?.Invoke();
    }

    public void OnGoalChanged(string source, bool cleared, bool ownedByPlan, string planSource)
    {
        if (Active == null || (ownedByPlan && OwnerSource == planSource)) return;
        if (cleared ? OwnerSource == source : OwnerSource != source) Clear();
    }

    public void OnPlanEnded(string source = null)
    {
        if (source == null || OwnerSource == source) Clear();
    }

    public void TickBaseLatch(bool inBase)
    {
        if (Active == null) return;
        if (!inBase) LeftBaseSinceSet = true;
        else if (LeftBaseSinceSet) Clear();
    }
}

public enum PrecisionTargetKind { None, Foe, TileCluster, SpotTile, Step }

public readonly struct PrecisionTargetKey : IEquatable<PrecisionTargetKey>
{
    public readonly PrecisionTargetKind Kind;
    public readonly CombatEntityKey Foe;
    public readonly int2 Tile;
    public PrecisionTargetKey(CombatEntityKey foe) { Foe = foe; Kind = PrecisionTargetKind.Foe; Tile = default; }
    public PrecisionTargetKey(PrecisionTargetKind kind, int2 tile) { Kind = kind; Tile = tile; Foe = CombatEntityKey.Null; }
    public bool Equals(PrecisionTargetKey other) => Kind == other.Kind && Foe == other.Foe && Tile.Equals(other.Tile);
    public bool Overlaps(PrecisionTargetKey other, float? radiusSquared = null)
    {
        if (Kind != other.Kind) return false;
        if (Kind == PrecisionTargetKind.Foe) return Foe == other.Foe;
        float dx = (float)Tile.x - other.Tile.x, dy = (float)Tile.y - other.Tile.y;
        return dx * dx + dy * dy <= (radiusSquared ?? (Kind == PrecisionTargetKind.TileCluster ? 4f : 1f));
    }
}

public static class AIPrecisionClaimLedger
{
    private static readonly List<(string id, string name, PrecisionTargetKey key, float until)> Claims =
        new List<(string, string, PrecisionTargetKey, float)>(4);
    public static void ReleaseMember(string id)
    {
        for (int i = Claims.Count - 1; i >= 0; i--) if (Claims[i].id == id) Claims.RemoveAt(i);
    }
    public static void Claim(string id, string name, PrecisionTargetKey target, float now)
    {
        ReleaseMember(id);
        if (target.Kind != PrecisionTargetKind.None && target.Kind != PrecisionTargetKind.Step)
            Claims.Add((id, name, target, now + 3.5f));
    }
    public static string Suffix(string id, PrecisionTargetKey target, float now)
    {
        for (int i = Claims.Count - 1; i >= 0; i--)
        {
            var claim = Claims[i];
            if (claim.until <= now) Claims.RemoveAt(i);
            else if (claim.id != id && claim.key.Overlaps(target)) return " [전담 아군: " + claim.name + "]";
        }
        return "";
    }
}

public static class AIPrecisionTacticRuntime
{
    public static Action<string, string> Abort;
    public static Action<bool> CombatModeChanged;
    public static Action OnPlanSuccess;
    public static Func<bool> SlipPast;
    public static Func<CombatEntityKey, bool> IsLure;
    public static Func<bool, int> PrepareMany;
    public static bool HoeInProgress;
    public static bool SuppressThreat => SlipPast != null && SlipPast();
    public static void AbortForAgent(string id, string why = "abort")
    {
        AIPrecisionClaimLedger.ReleaseMember(id);
        Abort?.Invoke(id, why);
    }
}

public readonly struct PrecisionChoice
{
    public readonly PrecisionCode Code;
    public readonly PrecisionTargetKey Target;
    public readonly string Text;
    public PrecisionChoice(PrecisionCode code, PrecisionTargetKey target, string text)
    { Code = code; Target = target; Text = text; }
    public bool Same(PrecisionChoice other) => Code == other.Code && Target.Equals(other.Target);
}

public static class PrecisionSpread
{
    public const float OnDist = 3.8f, OffDist = 5.2f, CooldownSeconds = 4f;
    public const float ArriveDist = 0.6f, MinMoveDist = 2f, MinGainDist = 1.8f;

    public static bool UpdateActive(bool active, float allyDist, float now, float cooldownUntil, bool holdingSpread)
        => allyDist < OffDist && (holdingSpread || (now >= cooldownUntil && (active || allyDist <= OnDist)));

    public static bool QualifiesTarget(float distMe, float distAlly, float allyDist)
        => distMe >= MinMoveDist && (distAlly >= OffDist || distAlly >= allyDist + MinGainDist);

    public static bool IsBetterTarget(float distMe, float distAlly, float bestMe, float bestAlly)
    {
        if (distAlly >= OffDist) return bestAlly < OffDist || distMe < bestMe;
        return distAlly > bestAlly;
    }
}

public static class PrecisionChoicePacker
{
    private static readonly PrecisionCode[] Order = {
        PrecisionCode.FocusSummon, PrecisionCode.HoeHazard, PrecisionCode.EngageRanged, PrecisionCode.EngageMelee,
        PrecisionCode.MarkApart, PrecisionCode.SpreadAlly, PrecisionCode.MoveSpot, PrecisionCode.HoldSpot,
        PrecisionCode.SlipPast, PrecisionCode.PokeLure
    };

    public static bool IsMovementCode(PrecisionCode code)
        => code == PrecisionCode.MoveSpot || code == PrecisionCode.HoldSpot
            || code == PrecisionCode.SlipPast || code == PrecisionCode.SpreadAlly;

    public static bool HasMoveTile(List<PrecisionChoice> choices, int2 tile)
    {
        foreach (var c in choices)
            if (IsMovementCode(c.Code) && c.Target.Tile.Equals(tile)) return true;
        return false;
    }

    public static void Pack(List<PrecisionChoice> raw, List<PrecisionChoice> output, PrecisionChoice active, int maxCount = 8)
    {
        output.Clear();
        if (maxCount <= 0) return;
        if (active.Code != PrecisionCode.None && active.Code != PrecisionCode.Done)
        {
            var held = PrecisionTacticBook.RevalidateChoice(active, raw);
            if (held.Code != PrecisionCode.None) output.Add(held);
        }
        while (output.Count < maxCount)
        {
            int before = output.Count;
            foreach (var code in Order)
            {
                if (output.Count == maxCount) return;
                foreach (var candidate in raw)
                {
                    if (candidate.Code != code) continue;
                    bool used = false;
                    foreach (var assigned in output)
                        if (assigned.Same(candidate)) { used = true; break; }
                    if (used) continue;
                    output.Add(candidate);
                    break;
                }
            }
            if (output.Count == before) break;
        }
    }
}

public sealed class PrecisionTacticBook
{
    public enum ReplyOutcome { Applied, IgnoredStale, Failed, NotReady }
    public PrecisionChoice Current { get; private set; }
    public float NextAskAllowedAt { get; private set; }
    public float Until { get; private set; }
    public float SentAt { get; private set; }
    public int AskId { get; private set; }
    public bool HasPending { get; private set; }
    public string LastActionNote = "";
    private string _world;
    private bool _pendingCombat, _currentFromModel, _justApplied;
    public bool PendingCombat => _pendingCombat;
    private int _rev, _seq, _down, _failures, _threats;
    private float _backoff, _clearSince = -1;
    private readonly List<PrecisionChoice> _sent = new List<PrecisionChoice>(8);

    public bool HasActiveLatch(float now) => Current.Code != PrecisionCode.None && now < Until;
    public bool IsModelApproved(PrecisionCode code, float now)
        => _currentFromModel && Current.Code == code
            && (HasActiveLatch(now) || (HasPending && now - SentAt < 2.5f) || now - Until <= 0.1f);

    public bool MatchesPending(string world, int rev, int seq, int down, bool inCombat)
        => HasPending && world == _world && rev == _rev && seq == _seq && down == _down && inCombat == _pendingCombat;

    public void CancelPending() => HasPending = false;
    public bool InBackoff(float now) => now < _backoff;
    public void PlanSuccess() { _failures = 0; _backoff = 0; }
    public void Expire(float now, bool targetGone = false)
    {
        Current = default;
        _currentFromModel = false;
        if (targetGone) NextAskAllowedAt = Math.Min(NextAskAllowedAt, now + 0.2f);
    }

    public bool Done(bool clear, float now)
    {
        if (!clear || LastActionNote.Length == 0) _clearSince = -1;
        else if (_clearSince < 0) _clearSince = now;
        return _clearSince >= 0 && now - _clearSince >= 1.5f;
    }

    public static PrecisionChoice RevalidateChoice(PrecisionChoice selected, List<PrecisionChoice> choices)
    {
        foreach (var c in choices) if (c.Same(selected)) return c;
        if (selected.Code == PrecisionCode.SlipPast)
            foreach (var c in choices) if (c.Code == PrecisionCode.SlipPast) return c;
        if (selected.Target.Kind == PrecisionTargetKind.Foe || selected.Target.Kind == PrecisionTargetKind.None) return default;
        foreach (var c in choices)
            if (c.Code == selected.Code && selected.Target.Overlaps(c.Target, 6.25f)) return c;
        return default;
    }

    private void Select(PrecisionChoice choice, float now, float seconds, bool fromModel)
    {
        Current = choice;
        _currentFromModel = fromModel;
        Until = now + seconds;
    }

    // Returns true only when a new request is needed. Keep a still valid action while waiting.
    public bool Evaluate(List<PrecisionChoice> rawChoices, List<PrecisionChoice> packedChoices, int threats, float now)
    {
        bool increased = !_justApplied && threats > _threats;
        _threats = threats;
        _justApplied = false;
        if (Current.Code != PrecisionCode.None)
        {
            var valid = RevalidateChoice(Current, rawChoices);
            if (valid.Code == PrecisionCode.None) Expire(now, Current.Target.Kind == PrecisionTargetKind.Foe);
            else Current = valid;
        }
        if (packedChoices.Count == 1 && packedChoices[0].Code == PrecisionCode.Done)
        {
            CancelPending();
            Select(packedChoices[0], now, 1.5f, fromModel: false);
            return false;
        }
        if (HasPending)
        {
            if (increased) Until = now;
            return false;
        }
        if (packedChoices.Count < 2)
        {
            if (packedChoices.Count == 1 && _currentFromModel && HasActiveLatch(now)) return false;
            if (packedChoices.Count == 1 && packedChoices[0].Code != PrecisionCode.SlipPast)
                Select(packedChoices[0], now, 1.5f, fromModel: false);
            else if (packedChoices.Count == 0 || !IsModelApproved(PrecisionCode.SlipPast, now))
                Expire(now, Current.Target.Kind == PrecisionTargetKind.Foe);
            return false;
        }
        if (increased) Until = now;
        if (HasActiveLatch(now)) return false;
        if (InBackoff(now) || now < NextAskAllowedAt) { Expire(now); return false; }
        return true;
    }

    public void BeginRequest(string world, int rev, int seq, int down, List<PrecisionChoice> choices, float now, bool inCombat)
    {
        _world = world; _rev = rev; _seq = seq; _down = down; _pendingCombat = inCombat;
        _sent.Clear(); _sent.AddRange(choices);
        AskId++; HasPending = true; SentAt = now; NextAskAllowedAt = now + 0.65f;
    }

    public ReplyOutcome CompleteReply(string world, int ask, int rev, int seq, int down,
        int index, string code, string error, List<PrecisionChoice> rawChoices, float now)
    {
        bool stale = !HasPending || world != _world || ask != AskId || rev != _rev || seq != _seq || down != _down;
        HasPending = false;
        Expire(now);
        if (stale || error == "busy") return ReplyOutcome.IgnoredStale;
        if (error == "not_ready") return ReplyOutcome.NotReady;
        if (!string.IsNullOrEmpty(error) || index < 0 || index >= _sent.Count || PrecisionCodesMask.Wire(_sent[index].Code) != code)
        {
            if (++_failures >= 3) { _backoff = now + 15f; _failures = 0; }
            return ReplyOutcome.Failed;
        }
        var current = RevalidateChoice(_sent[index], rawChoices);
        if (current.Code == PrecisionCode.None) return ReplyOutcome.IgnoredStale;
        Select(current, now, 2.8f, fromModel: true);
        _justApplied = true;
        PlanSuccess();
        return ReplyOutcome.Applied;
    }
}

public static class PrecisionTacticJson
{
    public static bool TryReadSurfaceTactic(object value, out SurfacePrecisionTactic tactic)
    {
        tactic = null;
        if (!(value is Dictionary<string, object> d)) return false;
        string intent = ExpJson.GetS(d, "intent");
        if (string.IsNullOrWhiteSpace(intent)) return false;
        tactic = new SurfacePrecisionTactic { Intent = intent };
        if (AIWorldKeys.Wide.ParseTile(ExpJson.GetS(d, "anchor"), out int x, out int y))
        {
            tactic.HasAnchor = true;
            tactic.AnchorTile = new int2(x, y);
        }
        return true;
    }

    public static string CodeArray(IReadOnlyList<string> codes)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < codes.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(ExpJson.S(codes[i]));
        }
        return sb.Append(']').ToString();
    }

    public static string Surface(ReportTacticFact fact)
        => "{\"intent\":" + ExpJson.S(fact.Intent)
             + (fact.Anchor == null ? "" : ",\"anchor\":" + ExpJson.S(fact.Anchor)) + "}";

    public static string SerializeRequest(string world, string member, int ask, int rev, int seq,
        ReportTacticFact tactic, string situation, List<PrecisionChoice> choices)
    {
        var sb = new StringBuilder("{\"v\":1,\"world\":").Append(ExpJson.S(world)).Append(",\"member\":").Append(ExpJson.S(member))
            .Append(",\"ask_id\":").Append(ask).Append(",\"goal_rev\":").Append(rev).Append(",\"tactic_seq\":").Append(seq)
            .Append(",\"limit_ms\":2200,\"tactic\":").Append(Surface(tactic)).Append(",\"situation\":").Append(ExpJson.S(situation))
            .Append(",\"choices\":[");
        for (int i = 0; i < choices.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":\"c").Append(i + 1).Append("\",\"code\":").Append(ExpJson.S(PrecisionCodesMask.Wire(choices[i].Code)))
              .Append(",\"text\":").Append(ExpJson.S(choices[i].Text)).Append('}');
        }
        return sb.Append("]}").ToString();
    }
}
