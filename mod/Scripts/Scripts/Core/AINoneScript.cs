// AINoneScript — non-combat reflex rules for GoalKind.None and idle/tidy waiting. Unity-free.
using System;
using System.Collections.Generic;

public sealed class NoneScriptParams : StepScriptParams
{
    public int MaxRepeatDone = 2;
    public float RepeatWindowSeconds = 30f;
    public int MaxDeferReobserves = 2;
    public static readonly NoneScriptParams Default = new NoneScriptParams();
    public static NoneScriptParams For(string memberId) => CombatRetreatStepHook.Apply(memberId, Default);
    public static NoneScriptParams For(StepScriptParams step)
    {
        if (step == null || ReferenceEquals(step, RetreatPolicyStore.DefaultStepParamsShared)) return Default;
        var copy = (NoneScriptParams)Default.CloneStepBase();
        copy.FleeHpStart = step.FleeHpStart;
        copy.FleeHpEnd = step.FleeHpEnd;
        copy.PotionPct = step.PotionPct;
        copy.HitsFleeOff = step.HitsFleeOff;
        return copy;
    }
}

public sealed class NoneRow : StepRow
{
    public bool EdgeRepair;
    public bool EdgeOutside;
    public bool OwnGrave;
}

public sealed class NoneFacts : StepFacts { }

public sealed class NonePick : StepPick
{
    public bool ClearIssue;
    public float DeferSeconds;
}

public sealed class NoneIssueState : StepScriptState
{
    public const string CatEdge = "edge", CatGrave = "grave";

    private readonly Dictionary<string, (int count, float lastAt)> _doneCounts =
        new Dictionary<string, (int, float)>(StringComparer.Ordinal);
    private int _retreatDoneCount;
    private float _retreatDoneAt = -999f;
    private float _retreatCooldownUntil = -999f;
    private int _deferCount;

    public NoneIssueState(uint seed = 1) : base(seed) { }

    public void NoteEnd(string runKey, int status, bool isDown, float now, StepScriptParams P)
    {
        if (string.IsNullOrEmpty(runKey) || runKey != CommitRunKey) return;
        string key = CommitKey;
        string cat = CommitCat;
        ClearCommit();
        P = P ?? NoneScriptParams.Default;
        var np = P as NoneScriptParams ?? NoneScriptParams.Default;
        if (status == 1 && !isDown)
        {
            Defer(key, now + P.FailExcludeSeconds, DeferKind.FailRest, "실패", "실패");
            _doneCounts.Remove(key);
            if (cat == CatRetreat) _retreatDoneCount = 0;
            return;
        }
        if (status == 0 && !isDown)
        {
            if (cat != CatEat)
            {
                int prev = _doneCounts.TryGetValue(key, out var rec) && now - rec.lastAt <= np.RepeatWindowSeconds ? rec.count : 0;
                int next = prev + 1;
                _doneCounts[key] = (next, now);
                if (next >= np.MaxRepeatDone)
                {
                    Defer(key, now + P.FailExcludeSeconds, DeferKind.RepeatDoneLimit, "연속 완료 제한");
                    _doneCounts.Remove(key);
                }
                if (_doneCounts.Count > 64)
                {
                    var old = new List<string>();
                    foreach (var kv in _doneCounts) if (now - kv.Value.lastAt > np.RepeatWindowSeconds) old.Add(kv.Key);
                    foreach (var k in old) _doneCounts.Remove(k);
                }
            }
            if (cat == CatRetreat)
            {
                _retreatDoneCount = now - _retreatDoneAt <= np.RepeatWindowSeconds ? _retreatDoneCount + 1 : 1;
                _retreatDoneAt = now;
                if (_retreatDoneCount >= np.MaxRepeatDone)
                {
                    _retreatCooldownUntil = now + P.FailExcludeSeconds;
                    _retreatDoneCount = 0;
                    Fleeing = false;
                }
            }
            else
            {
                _retreatDoneCount = 0;
            }
        }
    }

    public NonePick DecideReflex(IList<NoneRow> rows, NoneFacts f, StepScriptParams P)
    {
        if (rows == null || f == null) return null;
        P = P ?? NoneScriptParams.Default;
        float now = f.Now;
        if (_away || now - LastDecisionAt > P.AwaySeconds)
        {
            if (f.RunningKey != CommitRunKey) ClearCommit();
        }
        _away = false;
        LastDecisionAt = now;

        int cont = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] != null && rows[i].Kind == "continue") { cont = i; break; }
        }
        bool running = !string.IsNullOrEmpty(f.RunningKey);
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        if (hpFrac <= P.FleeHpStart) Careful = true;
        else if (hpFrac >= P.FleeHpEnd) Careful = false;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r == null || (!r.EdgeRepair && !r.OwnGrave)) continue;
            if (RowNearEnemy(r, P))
            {
                LeaveOutNearEnemy(r, now, P.AvoidSeconds);
                if (r.ExKey == CommitKey) ClearCommit();
            }
        }

        bool own = running && !string.IsNullOrEmpty(CommitRunKey) && f.RunningKey == CommitRunKey && cont >= 0;
        bool retreatBlocked = now < _retreatCooldownUntil;
        bool Usable(NoneRow r) => r != null && !Excluded(r.ExKey, now)
            && !(running && r.Key == f.RunningKey)
            && !(retreatBlocked && (r.Kind == "retreat" || r.Kind == "away"))
            && (!r.InHotZone || r.Kind == "retreat");
        LastDangerSpotId = -1;
        bool contHot = cont >= 0 && rows[cont] != null && rows[cont].InHotZone;
        if (contHot && own && CommitCat != CatRetreat && CommitCat != CatEat) { ClearCommit(); own = false; }

        NonePick Take(int index, string rule, string why, string cat, string tier)
        {
            if (cat != null && index >= 0 && index < rows.Count)
            {
                var r = rows[index];
                bool same = r.ExKey == CommitKey;
                CommitKey = r.ExKey;
                CommitRunKey = r.Key;
                CommitCat = cat;
                CommitTier = tier ?? "";
                if (!same) CommitAt = now;
            }
            _deferCount = 0;
            Count(rule);
            return new NonePick { Index = index, Rule = rule, Why = why ?? "", Tier = tier ?? "", Seed = Seed };
        }

        var interrupt = Interrupts(rows, f, P, hpFrac, own, cont, Usable, Take, out _, out _);
        if (interrupt != null) return interrupt;

        if (own && (CommitCat == CatEdge || CommitCat == CatGrave) && cont >= 0 && !contHot)
            return Take(cont, "N-하던일계속", CommitCat == CatGrave ? "내 무덤 열기를 끝까지" : "둘레 보수를 끝까지", null, "continue");

        if (!Careful && !f.OneHitNear)
        {
            int bestGrave = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r == null || !r.OwnGrave || !Usable(r)) continue;
                if (bestGrave < 0 || r.Dist < rows[bestGrave].Dist) bestGrave = i;
            }
            if (bestGrave >= 0)
                return Take(bestGrave, "N-내무덤열기", $"보이는 내 무덤({AIFmt.F(rows[bestGrave].Dist, 1)}칸)을 연다", CatGrave, "grave");

            int bestEdge = -1;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r == null || !r.EdgeRepair || !Usable(r)) continue;
                if (bestEdge < 0) { bestEdge = i; continue; }
                var b = rows[bestEdge];
                if (!r.EdgeOutside && b.EdgeOutside) { bestEdge = i; continue; }
                if (r.EdgeOutside == b.EdgeOutside && r.Dist < b.Dist) bestEdge = i;
            }
            if (bestEdge >= 0)
                return Take(bestEdge, "N-둘레보수", rows[bestEdge].EdgeOutside ? "바깥에서 둘레를 보수한다" : "안쪽에서 둘레를 보수한다", CatEdge, "edge");
        }

        int hotNoneSpotId = contHot ? rows[cont].HotZoneSpotId : -1;
        string hotNoneWhy = contHot ? DangerWhy(rows[cont].HotZoneWhy) : "";
        if (hotNoneWhy == "")
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r != null && r.InHotZone && (r.OwnGrave || r.EdgeRepair))
                { hotNoneWhy = DangerWhy(r.HotZoneWhy); hotNoneSpotId = r.HotZoneSpotId; break; }
            }
        if (hotNoneWhy != "")
        {
            LastDangerSpotId = hotNoneSpotId;
            ClearCommit();
            Count(RuleDangerWait);
            return new NonePick
            {
                Index = -1,
                Rule = RuleDangerWait,
                Why = $"활성 위험 구역 대기({hotNoneWhy})",
                DeferSeconds = 2f,
                ClearIssue = false,
                Seed = Seed,
            };
        }
        return null;
    }

    private float NextDeferredWait(IList<NoneRow> rows, NoneFacts f, StepScriptParams P, out string why)
    {
        why = "";
        var np = P as NoneScriptParams ?? NoneScriptParams.Default;
        if (rows == null || f == null || _deferCount >= np.MaxDeferReobserves) return 0f;
        float now = f.Now;
        bool running = !string.IsNullOrEmpty(f.RunningKey);
        float hpFrac = f.MaxHp > 0 ? f.Hp / (float)f.MaxHp : 1f;
        bool carefulNow = P.FleeHpStart > 0f && Careful;
        float ed = carefulNow && !float.IsNaN(f.EnemyDistWay) ? f.EnemyDistWay : f.EnemyDist;
        bool enemyNear = ed >= 0f && ed <= (Fleeing ? P.DangerEndTiles : P.DangerTiles);
        bool danger = enemyNear && (carefulNow || f.OneHitNear || Fleeing);
        bool awareNear = float.IsNaN(f.EnemyDistAware) ? enemyNear : f.EnemyDistAware >= 0f && f.EnemyDistAware <= P.DangerTiles;
        bool retreatBlocked = now < _retreatCooldownUntil;
        bool Usable(NoneRow r) => r != null && !Excluded(r.ExKey, now)
            && !(running && r.Key == f.RunningKey)
            && !(retreatBlocked && (r.Kind == "retreat" || r.Kind == "away"))
            && (!r.InHotZone || r.Kind == "retreat");

        float best = float.PositiveInfinity;
        string bestWhy = "";
        void Offer(float wait, string reason)
        {
            if (wait > 0f && wait < best) { best = wait; bestWhy = reason; }
        }

        float settleFoodWait = f.LastAteAgo >= 0f ? P.RecentEatSettleSeconds - f.LastAteAgo : 0f;
        float settlePotWait = f.LastInstantPotionAteAgo >= 0f ? P.RecentEatSettleSeconds - f.LastInstantPotionAteAgo : 0f;
        if (!awareNear)
        {
            float gapWait = Math.Max(settleFoodWait, Math.Max(P.HealEatGapSeconds - (now - LastHealEatAt), P.EatGapSeconds - (now - LastEatAt)));
            var healFoods = HealFoods(rows, Usable);
            if (healFoods.Count > 0)
            {
                if (gapWait > 0f && StepHealRule.Pick(healFoods, f.Hp, f.MaxHp, hpFrac, f.HotPending, f.HotLeft, P.EatHpStart, P.EatFitShare, P.HotWaitSeconds, out _, out _) >= 0)
                    Offer(gapWait, "회복 먹기 간격이 끝난 뒤 다시 관측한다");
                if (f.HotLeft > P.HotWaitSeconds)
                {
                    int hpAfter = f.MaxHp > 0 ? Math.Min(f.MaxHp, f.Hp + Math.Max(0, f.HotPending)) : f.Hp;
                    float fracAfter = f.MaxHp > 0 ? hpAfter / (float)f.MaxHp : 1f;
                    if (StepHealRule.Pick(healFoods, hpAfter, f.MaxHp, fracAfter, 0, 0f, P.EatHpStart, P.EatFitShare, P.HotWaitSeconds, out _, out _) >= 0)
                        Offer(Math.Max(f.HotLeft - P.HotWaitSeconds, Math.Max(0f, gapWait)), "진행 중인 회복이 끝난 뒤 다시 관측한다");
                }
            }
            Func<NoneRow, bool> potionUsable = f.PotionCooldownLeft > 0f
                ? (Func<NoneRow, bool>)(r => r != null && !(running && r.Key == f.RunningKey) && (!r.InHotZone || r.Kind == "retreat"))
                : Usable;
            if (StepHealRule.PickEmergencyPotion(rows, potionUsable, f.Hp, f.MaxHp, hpFrac, f.DotPending, f.HurtRecent, 0f, P.EatHpStart, out _, out _, P.PotionPct) >= 0)
            {
                float potGapWait = Math.Max(settlePotWait, P.EmergencyPotionGapSeconds - (now - LastEmergencyPotionAt));
                float pWait = Math.Max(potGapWait, f.PotionCooldownLeft);
                if (pWait > 0f)
                    Offer(pWait, "비상 치유 물약 쿨다운·간격이 끝난 뒤 다시 관측한다");
            }
        }

        if (Feeding && !danger)
        {
            var feedFoods = new List<(int row, bool heal, int healHp, int effSec, int effSum, int hunger)>();
            for (int i = 0; i < rows.Count; i++)
                if (rows[i] != null && rows[i].Kind == "eat" && rows[i].HungerAdd != 0 && !rows[i].Hurts && Usable(rows[i]))
                    feedFoods.Add((i, rows[i].Heal, rows[i].HealHp, rows[i].EffectSeconds, rows[i].EffectSum, rows[i].HungerAdd));
            int k = StepFeedRule.Pick(feedFoods);
            if (k >= 0)
            {
                int e = feedFoods[k].row;
                float eatWait = Math.Max(settleFoodWait, P.EatGapSeconds - (now - LastEatAt));
                float healWait = rows[e].Heal ? P.HealEatGapSeconds - (now - LastHealEatAt) : 0f;
                float w = Math.Max(eatWait, healWait);
                if (w > 0f) Offer(w, "배고픔 먹기 간격이 끝난 뒤 다시 관측한다");
            }
        }

        if (Careful && !f.OneHitNear && f.HotLeft > 0f && f.MaxHp > 0)
        {
            int hpAfter = Math.Min(f.MaxHp, f.Hp + Math.Max(0, f.HotPending));
            if (hpAfter / (float)f.MaxHp >= P.FleeHpEnd)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    if (r != null && (r.OwnGrave || r.EdgeRepair) && Usable(r))
                    {
                        Offer(f.HotLeft, "체력이 회복된 뒤 남은 무덤·보수를 다시 관측한다");
                        break;
                    }
                }
            }
        }

        if (float.IsInfinity(best) || best <= 0f) return 0f;
        why = bestWhy;
        return Math.Max(0.5f, Math.Min(20f, best + 0.1f));
    }

    public NonePick Decide(IList<NoneRow> rows, NoneFacts f, StepScriptParams P)
    {
        P = P ?? NoneScriptParams.Default;
        var reflex = DecideReflex(rows, f, P);
        if (reflex != null) return reflex;
        ClearCommit();
        float deferSec = NextDeferredWait(rows, f, P, out string deferWhy);
        if (deferSec > 0f)
        {
            _deferCount++;
            var deferred = new NonePick
            {
                Index = -1,
                Rule = "N-간격대기재관측",
                Why = deferWhy,
                ClearIssue = false,
                DeferSeconds = deferSec,
                Seed = Seed,
            };
            Count(deferred.Rule);
            return deferred;
        }
        _deferCount = 0;
        var settle = new NonePick
        {
            Index = -1,
            Rule = "N-이슈정리대기",
            Why = "지금 할 비전투 반응이 없어 이슈를 정리하고 대기한다",
            ClearIssue = true,
            Seed = Seed,
        };
        Count(settle.Rule);
        return settle;
    }
}

public static class NoneReflexFlow
{
    public static bool RunIdlePickSealed(float now, Action runPick, Action clearPending,
        Action<float> setRetry, Action requestNeedCall, Action<Exception> onError)
    {
        try
        {
            runPick();
            return true;
        }
        catch (Exception e)
        {
            clearPending?.Invoke();
            onError?.Invoke(e);
            setRetry?.Invoke(now + 2f);
            requestNeedCall?.Invoke();
            return true;
        }
    }

    public static bool RunNonePickSealed(ref int consecutiveErrors, float now, Action runPick, Action clearPending,
        Action<float> scheduleRetry, Action settleAfterLimit, Action<int, Exception> onError)
    {
        try
        {
            runPick();
            consecutiveErrors = 0;
            return true;
        }
        catch (Exception e)
        {
            clearPending?.Invoke();
            consecutiveErrors++;
            onError?.Invoke(consecutiveErrors, e);
            if (consecutiveErrors <= 2)
            {
                scheduleRetry?.Invoke(now + 2f);
            }
            else
            {
                settleAfterLimit?.Invoke();
                consecutiveErrors = 0;
            }
            return true;
        }
    }

    public static bool TryYieldIdleDeposit(bool reflexYield, IdleWorkState idle, Action onYield)
    {
        if (!reflexYield) return false;
        if (idle != null) idle.DepositRunning = false;
        onYield?.Invoke();
        return true;
    }

    public static void HandleIdleDepositEnd(bool reflexYield, IdleWorkState idle, Action onYield, Action onNormalEnd)
    {
        if (TryYieldIdleDeposit(reflexYield, idle, onYield)) return;
        onNormalEnd?.Invoke();
    }

    public static void HandleIdleUnusedEnd(bool reflexYield, Action onYield, Action onNormalEnd)
    {
        if (reflexYield)
        {
            onYield?.Invoke();
            return;
        }
        onNormalEnd?.Invoke();
    }

    public static void HandleIdleReflexEnded(bool reflexStart, bool inCharge, Action onResume)
    {
        if (!reflexStart && inCharge) onResume?.Invoke();
    }

    public static void ApplyNoneDefer(float now, float deferSeconds, int obsIssueSeq, int pickRev, int curIssueSeq, int curRev,
        ref float deferReobserveAt, Action consumeIssue, Action clearNeedCall, Action requestNeedCall)
    {
        deferReobserveAt = now + deferSeconds;
        consumeIssue?.Invoke();
        if (pickRev == curRev && curIssueSeq == obsIssueSeq) clearNeedCall?.Invoke();
        else requestNeedCall?.Invoke();
    }

    public static bool TickNoneDeferFrame(float now, bool inCharge, bool running, ref float deferReobserveAt, Action rearmIssue)
    {
        if (deferReobserveAt > 0f && now >= deferReobserveAt && inCharge && !running)
        {
            deferReobserveAt = -1f;
            rearmIssue?.Invoke();
            return true;
        }
        return false;
    }
}
