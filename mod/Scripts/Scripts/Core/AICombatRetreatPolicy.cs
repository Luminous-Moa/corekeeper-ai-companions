// AICombatRetreatPolicy — combat/non-combat retreat & potion parameter policy, per-agent 2-layer store, and ally-down tracker.
// Unity-free (C# 8.0).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public struct CombatRetreatPatch : IEquatable<CombatRetreatPatch>
{
    public int? HpPct;
    public int? Hits;
    public int? PotionPct;
    public int? MinPotions;
    public int? AllyDown;

    public bool IsEmpty
        => !HpPct.HasValue && !Hits.HasValue && !PotionPct.HasValue && !MinPotions.HasValue && !AllyDown.HasValue;

    public CombatRetreatPatch MergeWith(in CombatRetreatPatch over)
    {
        return new CombatRetreatPatch
        {
            HpPct = over.HpPct ?? HpPct,
            Hits = over.Hits ?? Hits,
            PotionPct = over.PotionPct ?? PotionPct,
            MinPotions = over.MinPotions ?? MinPotions,
            AllyDown = over.AllyDown ?? AllyDown,
        };
    }

    // Clears only flee-disabling zero keys (hp_pct == 0, hits == 0); keeps potion_pct == 0 and all non-zero keys.
    public bool ClearZeroFleeKeys(out List<string> clearedKeys)
    {
        clearedKeys = null;
        if (HpPct.HasValue && HpPct.Value == 0)
        {
            HpPct = null;
            if (clearedKeys == null) clearedKeys = new List<string>(2);
            clearedKeys.Add("hp_pct");
        }
        if (Hits.HasValue && Hits.Value == 0)
        {
            Hits = null;
            if (clearedKeys == null) clearedKeys = new List<string>(2);
            clearedKeys.Add("hits");
        }
        return clearedKeys != null && clearedKeys.Count > 0;
    }

    public string FormatKeys()
    {
        if (IsEmpty) return "";
        var sb = new StringBuilder(64);
        void Add(string name, int? val)
        {
            if (!val.HasValue) return;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(name).Append('=').Append(val.Value.ToString(CultureInfo.InvariantCulture));
        }
        Add("hp_pct", HpPct);
        Add("hits", Hits);
        Add("potion_pct", PotionPct);
        Add("min_potions", MinPotions);
        Add("ally_down", AllyDown);
        return sb.ToString();
    }

    public bool Equals(CombatRetreatPatch other)
        => HpPct == other.HpPct && Hits == other.Hits && PotionPct == other.PotionPct
           && MinPotions == other.MinPotions && AllyDown == other.AllyDown;

    public override bool Equals(object obj) => obj is CombatRetreatPatch o && Equals(o);

    public override int GetHashCode()
    {
        unchecked
        {
            int h = HpPct.GetHashCode();
            h = (h * 397) ^ Hits.GetHashCode();
            h = (h * 397) ^ PotionPct.GetHashCode();
            h = (h * 397) ^ MinPotions.GetHashCode();
            h = (h * 397) ^ AllyDown.GetHashCode();
            return h;
        }
    }

    public static bool operator ==(CombatRetreatPatch a, CombatRetreatPatch b) => a.Equals(b);
    public static bool operator !=(CombatRetreatPatch a, CombatRetreatPatch b) => !a.Equals(b);
}

public readonly struct CombatRetreatPolicy : IEquatable<CombatRetreatPolicy>
{
    public const int DefaultBossHpPct = 35;
    public const int DefaultHits = 2;

    public readonly bool HasExplicitHpPct;
    public readonly int HpPct;
    public readonly int Hits;
    public readonly int? PotionPct;
    public readonly int MinPotions;
    public readonly int AllyDown;

    public static readonly CombatRetreatPolicy Default = new CombatRetreatPolicy(false, DefaultBossHpPct, DefaultHits, null, 0, 0);

    public CombatRetreatPolicy(bool hasExplicitHpPct, int hpPct, int hits, int? potionPct, int minPotions, int allyDown)
    {
        HasExplicitHpPct = hasExplicitHpPct;
        HpPct = Clamp(hpPct, 0, 95);
        Hits = Clamp(hits, 0, 4);
        PotionPct = potionPct.HasValue ? Clamp(potionPct.Value, 0, 95) : (int?)null;
        MinPotions = Math.Max(0, minPotions);
        AllyDown = Math.Max(0, allyDown);
    }

    public bool IsEffectivelyDefault
        => !HasExplicitHpPct && Hits == DefaultHits && !PotionPct.HasValue && MinPotions == 0 && AllyDown == 0;

    public bool HpFleeOff => HasExplicitHpPct && HpPct == 0;
    public bool HitsFleeOff => Hits == 0;
    public bool PotionOff => PotionPct.HasValue && PotionPct.Value == 0;
    public float HpFracThreshold => HpPct / 100f;

    public static CombatRetreatPolicy Resolve(in CombatRetreatPatch deep, in CombatRetreatPatch surface)
    {
        int? hpOpt = surface.HpPct ?? deep.HpPct;
        bool hasExplicitHp = hpOpt.HasValue;
        int hp = hpOpt.HasValue ? Clamp(hpOpt.Value, 0, 95) : DefaultBossHpPct;
        int hits = Clamp(surface.Hits ?? deep.Hits ?? DefaultHits, 0, 4);
        int? pot = surface.PotionPct ?? deep.PotionPct;
        if (pot.HasValue) pot = Clamp(pot.Value, 0, 95);
        int minPot = Math.Max(0, surface.MinPotions ?? deep.MinPotions ?? 0);
        int ally = Math.Max(0, surface.AllyDown ?? deep.AllyDown ?? 0);
        return new CombatRetreatPolicy(hasExplicitHp, hp, hits, pot, minPot, ally);
    }

    public void ApplyToCombatParams(CombatScriptParams p)
    {
        if (p == null) return;
        p.Retreat = this;
        ApplyToStepParams(p);
        if (Hits == 1)
        {
            p.EscapeMaxHitsToLeave = 1;
            p.UnavoidableLeaveMaxHitsICanTake = 1;
            p.MinEngageSeconds = 10.0f;
            p.RecoveryMinHitsICanTake = 4;
            p.GuardMinHitsICanTake = 3;
        }
        else if (Hits >= 3)
        {
            p.EscapeMaxHitsToLeave = Hits;
            p.MinEngageSeconds = 3.0f;
            p.RecoveryMinHitsICanTake = Math.Max(4, Hits + 1);
            p.GuardMinHitsICanTake = Math.Max(3, Hits + 1);
            p.UnavoidableLeaveMaxHitsICanTake = Hits + 1;
        }
        else
        {
            p.EscapeMaxHitsToLeave = 2;
            p.MinEngageSeconds = 10.0f;
            p.RecoveryMinHitsICanTake = 4;
            p.GuardMinHitsICanTake = 3;
            p.UnavoidableLeaveMaxHitsICanTake = 3;
        }
    }

    public void ApplyToStepParams(StepScriptParams p)
    {
        if (p == null) return;
        p.PotionPct = PotionPct;
        p.HitsFleeOff = HitsFleeOff;
        if (HpFleeOff)
        {
            p.FleeHpStart = -1f;
            p.FleeHpEnd = 0f;
        }
        else if (HasExplicitHpPct)
        {
            p.FleeHpStart = HpPct / 100f;
            p.FleeHpEnd = Math.Min(0.99f, p.FleeHpStart + 0.15f);
        }
        else
        {
            p.FleeHpStart = 0.35f;
            p.FleeHpEnd = 0.50f;
        }
    }

    public void ApplyToFightSpotParams(FightSpotParams fp)
    {
        if (fp == null) return;
        if (HpFleeOff || !HasExplicitHpPct)
        {
            fp.GateHpLow = 0.50f;
            fp.GateHp = 0.80f;
            return;
        }
        float fleeEnd = Math.Min(0.99f, (HpPct / 100f) + 0.15f);
        fp.GateHpLow = Math.Max(0.50f, fleeEnd);
        fp.GateHp = Math.Max(0.80f, fleeEnd);
    }

    public bool Equals(CombatRetreatPolicy other)
        => HasExplicitHpPct == other.HasExplicitHpPct && HpPct == other.HpPct && Hits == other.Hits
           && PotionPct == other.PotionPct && MinPotions == other.MinPotions && AllyDown == other.AllyDown;

    public override bool Equals(object obj) => obj is CombatRetreatPolicy o && Equals(o);

    public override int GetHashCode()
    {
        unchecked
        {
            int h = HasExplicitHpPct.GetHashCode();
            h = (h * 397) ^ HpPct;
            h = (h * 397) ^ Hits;
            h = (h * 397) ^ PotionPct.GetHashCode();
            h = (h * 397) ^ MinPotions;
            h = (h * 397) ^ AllyDown;
            return h;
        }
    }

    public static bool operator ==(CombatRetreatPolicy a, CombatRetreatPolicy b) => a.Equals(b);
    public static bool operator !=(CombatRetreatPolicy a, CombatRetreatPolicy b) => !a.Equals(b);

    private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
}

public sealed class CombatRetreatDeepFacts
{
    public long Applied;
    public long ZeroClearedAt;
    public string[] ClearedKeys = Array.Empty<string>();

    public bool HasAny => Applied > 0 || ZeroClearedAt > 0;

    private static string[] CopyKeys(string[] src)
    {
        if (src == null || src.Length == 0) return Array.Empty<string>();
        var copy = new string[src.Length];
        for (int i = 0; i < copy.Length; i++) copy[i] = src[i];
        return copy;
    }

    public static CombatRetreatDeepFacts CopyOf(CombatRetreatDeepFacts src)
    {
        if (src == null) return null;
        return new CombatRetreatDeepFacts
        {
            Applied = src.Applied,
            ZeroClearedAt = src.ZeroClearedAt,
            ClearedKeys = CopyKeys(src.ClearedKeys),
        };
    }

    public static CombatRetreatDeepFacts SnapshotOf(RetreatPolicyStore store)
    {
        if (store == null || (store.DeepAt <= 0 && store.DeathClearedZeroAt <= 0)) return null;
        return new CombatRetreatDeepFacts
        {
            Applied = store.DeepAt,
            ZeroClearedAt = store.DeathClearedZeroAt,
            ClearedKeys = CopyKeys(store.DeathClearedKeys),
        };
    }
}

public sealed class RetreatPolicyStore
{
    public static readonly StepScriptParams DefaultStepParamsShared = new StepScriptParams();

    public string LoadedWorld;
    public float LastBaseLatchAt = -99f;
    public CombatRetreatPatch Deep { get; private set; }
    public long DeepAt { get; private set; }
    public long ClearedDeepAt { get; private set; }
    public long DeathClearedZeroAt { get; private set; }
    public string[] DeathClearedKeys { get; private set; } = Array.Empty<string>();
    public int DownSeq { get; private set; }
    public CombatRetreatPatch Surface { get; private set; }
    public bool SurfaceLeftBase { get; private set; }
    public string SurfaceOwnerSource { get; private set; }
    public CombatRetreatPolicy Effective { get; private set; } = CombatRetreatPolicy.Default;

    private CombatScriptParams _combatCached = CombatScriptParams.Default;
    private CombatScriptParams _orbitCached = CombatScriptParams.Orbit;
    private StepScriptParams _stepCached = DefaultStepParamsShared;
    private FightSpotParams _fightSpotCached = FightSpotParams.Default;
    private string _reportLineCached = "";

    public string ReportLine => _reportLineCached;
    public CombatScriptParams CombatParams => Effective.IsEffectivelyDefault ? CombatScriptParams.Default : _combatCached;
    public StepScriptParams StepParams => Effective.IsEffectivelyDefault ? DefaultStepParamsShared : _stepCached;
    public FightSpotParams FightSpotParams => Effective.IsEffectivelyDefault ? FightSpotParams.Default : _fightSpotCached;

    public CombatScriptParams ApplyToParams(CombatScriptParams baseParams)
    {
        var src = baseParams ?? CombatScriptParams.Default;
        if (Effective.IsEffectivelyDefault) return src;
        if (ReferenceEquals(src, CombatScriptParams.Default)) return _combatCached;
        if (ReferenceEquals(src, CombatScriptParams.Orbit)) return _orbitCached;
        var eff = Effective;
        return src.CloneWithRetreat(in eff);
    }

    public void Reset()
    {
        LoadedWorld = null;
        LastBaseLatchAt = -99f;
        Deep = default(CombatRetreatPatch);
        DeepAt = 0;
        ClearedDeepAt = 0;
        DeathClearedZeroAt = 0;
        DeathClearedKeys = Array.Empty<string>();
        DownSeq = 0;
        Surface = default(CombatRetreatPatch);
        SurfaceLeftBase = false;
        SurfaceOwnerSource = null;
        RebuildCache();
    }

    public void RestorePersistedZeroClear(long clearedDeepAt, long zeroClearedAt, string[] clearedKeys)
    {
        if (clearedDeepAt > ClearedDeepAt) ClearedDeepAt = clearedDeepAt;
        if (zeroClearedAt > DeathClearedZeroAt)
        {
            DeathClearedZeroAt = zeroClearedAt;
            DeathClearedKeys = FilterZeroKeys(clearedKeys);
        }
    }

    public bool TakeDeep(long at, bool clear, in CombatRetreatPatch patch, out bool clearedPersistedZero)
        => TakeDeep(at, 0L, clear, in patch, out clearedPersistedZero);

    public bool TakeDeep(long at, long sceneAt, bool clear, in CombatRetreatPatch patch, out bool clearedPersistedZero)
    {
        clearedPersistedZero = false;
        if (at <= 0 || at <= DeepAt) return false;
        bool staleZero = (ClearedDeepAt > 0 && at <= ClearedDeepAt)
            || (DeathClearedZeroAt > 0 && ((sceneAt > 0 && sceneAt <= DeathClearedZeroAt) || (sceneAt <= 0 && at <= DeathClearedZeroAt)));
        var nextPatch = clear ? default(CombatRetreatPatch) : patch;
        if (!clear && staleZero)
            nextPatch.ClearZeroFleeKeys(out _);
        DeepAt = at;
        Deep = nextPatch;
        if (!staleZero && DeathClearedZeroAt > 0
            && ((sceneAt > 0 && sceneAt > DeathClearedZeroAt) || (sceneAt <= 0 && at > DeathClearedZeroAt)))
        {
            DeathClearedZeroAt = 0;
            DeathClearedKeys = Array.Empty<string>();
            ClearedDeepAt = 0;
            clearedPersistedZero = true;
        }
        RebuildCache();
        return true;
    }

    public void SetSurface(in CombatRetreatPatch patch, string ownerSource, bool inBase)
    {
        if (patch.IsEmpty)
        {
            ClearSurface();
            return;
        }
        Surface = patch;
        SurfaceOwnerSource = ownerSource;
        SurfaceLeftBase = !inBase;
        RebuildCache();
    }

    public void MergeSurface(in CombatRetreatPatch patch, string ownerSource, bool inBase)
    {
        if (patch.IsEmpty) return;
        bool wasEmpty = Surface.IsEmpty;
        Surface = Surface.MergeWith(in patch);
        if (wasEmpty || string.IsNullOrEmpty(SurfaceOwnerSource))
        {
            SurfaceOwnerSource = ownerSource;
            SurfaceLeftBase = !inBase;
        }
        else if (!inBase)
        {
            SurfaceLeftBase = true;
        }
        RebuildCache();
    }

    public bool ClearSurface()
    {
        if (Surface.IsEmpty && SurfaceOwnerSource == null && !SurfaceLeftBase) return false;
        Surface = default(CombatRetreatPatch);
        SurfaceOwnerSource = null;
        SurfaceLeftBase = false;
        RebuildCache();
        return true;
    }

    public bool ApplySurfaceOnSet(bool hasRetreat, bool clear, in CombatRetreatPatch patch, string src, bool inBase, int downSeqAtGather)
    {
        if (downSeqAtGather >= 0 && DownSeq != downSeqAtGather) return false;
        if (hasRetreat && !clear && !patch.IsEmpty)
        {
            SetSurface(in patch, src, inBase);
            return true;
        }
        ClearSurface();
        return true;
    }

    public bool ApplySurfaceOnKeep(bool hasRetreat, bool clear, in CombatRetreatPatch patch, string bindSrc, bool inBase, int downSeqAtGather)
    {
        if (downSeqAtGather >= 0 && DownSeq != downSeqAtGather) return false;
        if (string.IsNullOrEmpty(bindSrc)) return false;
        if (!hasRetreat) return false;
        if (clear) return ClearSurface();
        if (!patch.IsEmpty)
        {
            MergeSurface(in patch, bindSrc, inBase);
            return true;
        }
        return false;
    }

    public bool OnGoalCleared(string clearedSource, bool ownedByPlan)
    {
        if (Surface.IsEmpty || ownedByPlan) return false;
        if (!string.IsNullOrEmpty(SurfaceOwnerSource) && string.Equals(clearedSource, SurfaceOwnerSource, StringComparison.Ordinal))
            return ClearSurface();
        return false;
    }

    public bool OnGoalSet(string newSource, bool ownedByPlan)
    {
        if (Surface.IsEmpty || ownedByPlan) return false;
        if (!string.IsNullOrEmpty(SurfaceOwnerSource) && string.Equals(newSource, SurfaceOwnerSource, StringComparison.Ordinal))
            return false;
        return ClearSurface();
    }

    public bool OnPlanEnded(string endedSource = null)
    {
        if (Surface.IsEmpty) return false;
        if (string.IsNullOrEmpty(endedSource) || string.IsNullOrEmpty(SurfaceOwnerSource)
            || string.Equals(endedSource, SurfaceOwnerSource, StringComparison.Ordinal))
            return ClearSurface();
        return false;
    }

    public bool TickBaseLatch(bool inBase)
    {
        if (Surface.IsEmpty) return false;
        if (!inBase)
        {
            SurfaceLeftBase = true;
            return false;
        }
        if (SurfaceLeftBase)
            return ClearSurface();
        return false;
    }

    public bool OnPlayerDown(long downUnixMs, out string[] clearedZeroKeys)
    {
        DownSeq++;
        ClearSurface();
        var deepCopy = Deep;
        if (deepCopy.ClearZeroFleeKeys(out var list))
        {
            Deep = deepCopy;
            clearedZeroKeys = list.ToArray();
            if (DeepAt > ClearedDeepAt) ClearedDeepAt = DeepAt;
            DeathClearedZeroAt = downUnixMs > 0 ? downUnixMs : 1L;
            DeathClearedKeys = (string[])clearedZeroKeys.Clone();
            RebuildCache();
            return true;
        }
        clearedZeroKeys = Array.Empty<string>();
        RebuildCache();
        return false;
    }

    private void RebuildCache()
    {
        var deep = Deep;
        var surf = Surface;
        var eff = CombatRetreatPolicy.Resolve(in deep, in surf);
        Effective = eff;
        if (eff.IsEffectivelyDefault)
        {
            _combatCached = CombatScriptParams.Default;
            _orbitCached = CombatScriptParams.Orbit;
            _stepCached = DefaultStepParamsShared;
            _fightSpotCached = FightSpotParams.Default;
            _reportLineCached = "";
            return;
        }
        _combatCached = CombatScriptParams.Default.CloneWithRetreat(in eff);
        _orbitCached = CombatScriptParams.Orbit.CloneWithRetreat(in eff);
        var step = new StepScriptParams();
        eff.ApplyToStepParams(step);
        _stepCached = step;
        var fp = new FightSpotParams();
        eff.ApplyToFightSpotParams(fp);
        _fightSpotCached = fp;
        _reportLineCached = AICombatRetreatPolicy.FormatReportLine(in deep, in surf, in eff);
    }

    private static string[] FilterZeroKeys(string[] keys)
    {
        if (keys == null || keys.Length == 0) return Array.Empty<string>();
        var list = new List<string>(2);
        for (int i = 0; i < keys.Length; i++)
        {
            string k = keys[i];
            if ((string.Equals(k, "hp_pct", StringComparison.Ordinal) || string.Equals(k, "hits", StringComparison.Ordinal))
                && !list.Contains(k))
                list.Add(k);
        }
        return list.Count > 0 ? list.ToArray() : Array.Empty<string>();
    }
}

public sealed class CombatAllyDownTracker
{
    private int _fightId = int.MinValue;
    private float _lastSampleAt = -999f;
    private readonly HashSet<int> _preDeadKeys = new HashSet<int>();
    private readonly HashSet<int> _downedInFight = new HashSet<int>();

    public int DownedCount => _downedInFight.Count;

    public void Reset()
    {
        _fightId = int.MinValue;
        _lastSampleAt = -999f;
        _preDeadKeys.Clear();
        _downedInFight.Clear();
    }

    public bool ShouldSample(int fightId, float now, float intervalSeconds = 0.25f)
        => _fightId != fightId || now - _lastSampleAt >= intervalSeconds;

    public void BeginFight(int fightId, IReadOnlyList<(int key, bool alive)> initialOthers)
    {
        _fightId = fightId;
        _lastSampleAt = -999f;
        _preDeadKeys.Clear();
        _downedInFight.Clear();
        if (initialOthers == null) return;
        for (int i = 0; i < initialOthers.Count; i++)
        {
            if (!initialOthers[i].alive)
                _preDeadKeys.Add(initialOthers[i].key);
        }
    }

    public int Observe(int fightId, float now, IReadOnlyList<(int key, bool alive)> othersInRange, IReadOnlyList<(int key, bool alive)> allInitialIfNewFight = null)
    {
        if (_fightId != fightId)
            BeginFight(fightId, allInitialIfNewFight ?? othersInRange);
        _lastSampleAt = now;
        if (othersInRange != null)
        {
            for (int i = 0; i < othersInRange.Count; i++)
            {
                var item = othersInRange[i];
                if (!item.alive && !_preDeadKeys.Contains(item.key))
                    _downedInFight.Add(item.key);
            }
        }
        return _downedInFight.Count;
    }
}

public static class AICombatRetreatPolicy
{
    public static int DefaultPotionLine(int heal, int maxHp, CombatScriptParams P)
    {
        var cp = P ?? CombatScriptParams.Default;
        return (int)Math.Floor(cp.PotionAfterHpShare * maxHp - heal + 1e-6);
    }

    public static int PotionLineFor(int heal, int maxHp, CombatScriptParams P)
    {
        var cp = P ?? CombatScriptParams.Default;
        if (cp.Retreat.PotionPct.HasValue)
        {
            int pct = cp.Retreat.PotionPct.Value;
            if (pct <= 0) return -1;
            return (int)Math.Floor(maxHp * (pct / 100.0) + 1e-6);
        }
        return DefaultPotionLine(heal, maxHp, cp);
    }

    public static int PickInstantPotionByPct(IReadOnlyList<CombatFood> foods, int hp, int maxHp, int effMissing, int potionPct, out int chosenLine)
    {
        chosenLine = -1;
        if (foods == null || foods.Count == 0 || maxHp <= 0 || effMissing <= 0 || potionPct <= 0) return -1;
        int line = (int)Math.Floor(maxHp * (potionPct / 100.0) + 1e-6);
        chosenLine = line;
        if (hp > line) return -1;
        int best = -1;
        int bestWaste = int.MaxValue;
        int bestUse = int.MinValue;
        int bestSlot = int.MaxValue;
        for (int i = 0; i < foods.Count; i++)
        {
            var f = foods[i];
            if (!f.Medicine || f.HealsOverTime || f.Heal <= 0) continue;
            int waste = Math.Max(0, f.Heal - effMissing);
            int use = Math.Min(f.Heal, effMissing);
            if (best < 0
                || waste < bestWaste
                || (waste == bestWaste && use > bestUse)
                || (waste == bestWaste && use == bestUse && f.Slot < bestSlot))
            {
                best = i;
                bestWaste = waste;
                bestUse = use;
                bestSlot = f.Slot;
            }
        }
        return best;
    }

    public static bool ParsePatch(Dictionary<string, object> obj, out CombatRetreatPatch patch, out bool clear)
    {
        patch = default(CombatRetreatPatch);
        clear = false;
        if (obj == null) return false;
        if (obj.Count == 0)
        {
            clear = true;
            return true;
        }
        int valid = 0;
        foreach (var kv in obj)
        {
            if (kv.Value == null) continue;
            string k = kv.Key;
            bool isInt = ExpJson.TryInt32(kv.Value, out int v);
            if (string.Equals(k, "hp_pct", StringComparison.Ordinal))
            {
                if (isInt && v >= 0 && v <= 95) { patch.HpPct = v; valid++; }
            }
            else if (string.Equals(k, "hits", StringComparison.Ordinal))
            {
                if (isInt && v >= 0 && v <= 4) { patch.Hits = v; valid++; }
            }
            else if (string.Equals(k, "potion_pct", StringComparison.Ordinal))
            {
                if (isInt && v >= 0 && v <= 95) { patch.PotionPct = v; valid++; }
            }
            else if (string.Equals(k, "min_potions", StringComparison.Ordinal))
            {
                if (isInt && v >= 0) { patch.MinPotions = v; valid++; }
            }
            else if (string.Equals(k, "ally_down", StringComparison.Ordinal))
            {
                if (isInt && v >= 0) { patch.AllyDown = v; valid++; }
            }
        }
        return valid > 0;
    }

    public static string FormatReportLine(in CombatRetreatPatch deep, in CombatRetreatPatch surface, in CombatRetreatPolicy effective)
    {
        if (effective.IsEffectivelyDefault) return "";
        var sb = new StringBuilder(96);
        void Add(string name, bool show, int val)
        {
            if (!show) return;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(name).Append('=').Append(val.ToString(CultureInfo.InvariantCulture));
        }
        Add("hp_pct", deep.HpPct.HasValue || surface.HpPct.HasValue, effective.HpPct);
        Add("hits", deep.Hits.HasValue || surface.Hits.HasValue, effective.Hits);
        Add("potion_pct", (deep.PotionPct.HasValue || surface.PotionPct.HasValue) && effective.PotionPct.HasValue, effective.PotionPct ?? 0);
        Add("min_potions", deep.MinPotions.HasValue || surface.MinPotions.HasValue, effective.MinPotions);
        Add("ally_down", deep.AllyDown.HasValue || surface.AllyDown.HasValue, effective.AllyDown);
        string effText = sb.ToString();
        bool hasDeep = !deep.IsEmpty;
        bool hasSurf = !surface.IsEmpty;
        if (hasDeep && !hasSurf)
            return effText + " (심층 고정 — 새 목표에도 이어지며, 이번 목표만 바꿀 키만 답의 retreat에 부분 기재 가능)";
        if (!hasDeep && hasSurf)
            return effText + " (목표 임시 — 목표 종료·기지 복귀·쓰러짐 시 자동 해제)";
        if (hasDeep && hasSurf)
            return effText + $" (심층 고정 {deep.FormatKeys()} / 목표 임시 {surface.FormatKeys()})";
        return effText;
    }
}

public static class CombatRetreatStepHook
{
    public static Func<string, CombatRetreatPolicy?> PolicyOf;

    public static T Apply<T>(string memberId, T defaultParams) where T : StepScriptParams
    {
        if (defaultParams == null) return null;
        var fn = PolicyOf;
        if (fn == null || string.IsNullOrEmpty(memberId)) return defaultParams;
        var pol = fn(memberId);
        if (!pol.HasValue || pol.Value.IsEffectivelyDefault) return defaultParams;
        var copy = (T)defaultParams.CloneStepBase();
        pol.Value.ApplyToStepParams(copy);
        return copy;
    }
}
