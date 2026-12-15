// AIApproachEnd — the end of a walk-past (Pass) or a pre-strike (PreStrike) state, judged every frame for every enemy that has
// one, also while the combat mode is on. Unity-free (Tools/core-tests ApproachTests). The states themselves are kept per
// character by S/AIApproachRules.cs; IsPassing / IsPreStrike count a state only while it was updated within FreshSeconds.
public enum ApproachKind { Pass, PreStrike }

public sealed class ApproachEntry
{
    public ApproachKind Kind;
    public int Id;                      // the enemy's entity index (for the lines)
    public string Name = "";
    public float StartAt, UpdatedAt;
    public float LastTargetAt;          // Pass: when it last targeted me
    public float NotMovingSince = -1f;  // Pass: since when the destination walk is not running (-1: it runs)
    public float NotHeldSince = -1f;    // PreStrike: since when the mode is on with it and the combat script does not hold the fight
    public float StartGap;              // Pass: the gap at the start
    public bool Taken;                  // PreStrike: the mode is on with it (the gather rules are not in charge)
    public bool Loop;                   // PreStrike: started by the retreat loop (Core/AIRetreatLoop.cs) — kept out of gathering too, LoopFightTiles before the take
}

public enum ApproachEndStep
{
    Keep,
    PassEndOutOfSight,   // gone from the sense
    PassBreakMode,       // the combat mode came on: every pass ends, the enemies count as usual threats again
    PassArriveFight,     // the walk ended and it still targets me: the usual fight
    PassEndArrived,      // the walk ended and it does not target me
    PassEndShaken,       // not targeted for PassAggroOffSeconds
    PreDropOutOfSight,
    PreToThreat,         // it targets me now: the usual threat
    PreDropFar,          // before the take beyond PreStrikeTiles, after it beyond PreStrikeKeepTiles
    PreDropNoWay,
    PreDropNotHeld,      // the mode is on with it but the combat script does not hold the fight (PreStrikeHoldSeconds)
    PreDropModeEnd,      // taken, and the combat mode is off again
    PreDropNotGathering, // not taken yet, and the gather rules are no longer in charge
}

public struct ApproachEndIn
{
    public float Now;
    public bool InSense, TargetsMe, ModeOn;
    public bool Moving;                 // Pass: the move rules' destination walk runs
    public float Dist;
    public bool Comes;                  // PreStrike: a way to me
    public bool ScriptHolds;            // PreStrike: the combat script holds the fight
    public bool Gathering;              // PreStrike: the gather rules are in charge
}

public static class AIApproachEnd
{
    public static ApproachEndStep Step(ApproachEntry e, in ApproachEndIn i, ApproachParams A)
    {
        if (e.Kind == ApproachKind.Pass)
        {
            if (!i.InSense) return ApproachEndStep.PassEndOutOfSight;
            if (i.ModeOn) return ApproachEndStep.PassBreakMode;
            if (i.TargetsMe) e.LastTargetAt = i.Now;
            if (!i.Moving) { if (e.NotMovingSince < 0f) e.NotMovingSince = i.Now; } else e.NotMovingSince = -1f;
            if (e.NotMovingSince >= 0f && i.Now - e.NotMovingSince >= A.ArriveGraceSeconds)
                return i.TargetsMe ? ApproachEndStep.PassArriveFight : ApproachEndStep.PassEndArrived;
            if (i.Now - e.LastTargetAt >= A.PassAggroOffSeconds) return ApproachEndStep.PassEndShaken;
            return ApproachEndStep.Keep;
        }
        if (!i.InSense) return ApproachEndStep.PreDropOutOfSight;
        if (i.TargetsMe) return ApproachEndStep.PreToThreat;
        if (i.ModeOn) e.Taken = true;
        else if (e.Taken) return ApproachEndStep.PreDropModeEnd;              // the fight with it is over: a next pre-strike is judged afresh
        else if (!i.Gathering && !e.Loop) return ApproachEndStep.PreDropNotGathering;
        if (i.ModeOn && !i.ScriptHolds) { if (e.NotHeldSince < 0f) e.NotHeldSince = i.Now; } else e.NotHeldSince = -1f;
        if (e.NotHeldSince >= 0f && i.Now - e.NotHeldSince >= A.PreStrikeHoldSeconds) return ApproachEndStep.PreDropNotHeld;
        if (i.Dist > (e.Taken ? A.PreStrikeKeepTiles : e.Loop ? A.LoopFightTiles : A.PreStrikeTiles)) return ApproachEndStep.PreDropFar;
        if (!i.Comes) return ApproachEndStep.PreDropNoWay;
        e.UpdatedAt = i.Now;   // the pre-strike stays fresh while it is kept
        return ApproachEndStep.Keep;
    }

    public static bool Fresh(ApproachEntry e, float now, ApproachParams A) => e != null && now - e.UpdatedAt <= A.FreshSeconds;

    public static string Word(ApproachEndStep s)
    {
        switch (s)
        {
            case ApproachEndStep.PassEndOutOfSight: return "PASS end: 시야 밖";
            case ApproachEndStep.PassBreakMode: return "PASS break: 모드";
            case ApproachEndStep.PassArriveFight: return "PASS arrive: 아직 쫓김 → 전투";
            case ApproachEndStep.PassEndArrived: return "PASS end: 도착 전 따돌림";
            case ApproachEndStep.PassEndShaken: return "PASS end: 따돌림";
            case ApproachEndStep.PreDropOutOfSight: return "PRESTRIKE drop: 시야 밖";
            case ApproachEndStep.PreToThreat: return "PRESTRIKE end: 나를 노림 → 보통 위협";
            case ApproachEndStep.PreDropFar: return "PRESTRIKE drop: 멀어짐";
            case ApproachEndStep.PreDropNoWay: return "PRESTRIKE drop: 길 끊김";
            case ApproachEndStep.PreDropNotHeld: return "PRESTRIKE drop: 전투 스크립트가 맡지 않음";
            case ApproachEndStep.PreDropModeEnd: return "PRESTRIKE drop: 모드 끝";
            case ApproachEndStep.PreDropNotGathering: return "PRESTRIKE drop: 채집 중 아님";
            default: return "";
        }
    }
}

// The enemies let go because the combat script did not take the fight: not pre-struck again for BanSeconds, or until they are
// out of the sense (the caller forgets them then). Bounded; cleared with the character's state.
public sealed class AIApproachBans<T>
{
    readonly System.Collections.Generic.Dictionary<T, float> _until = new System.Collections.Generic.Dictionary<T, float>();
    public int Count => _until.Count;
    public System.Collections.Generic.IEnumerable<T> Keys => _until.Keys;
    public void Ban(T k, float now, float seconds, int cap)
    {
        if (_until.Count >= cap && !_until.ContainsKey(k)) _until.Clear();
        _until[k] = now + seconds;
    }
    public bool Banned(T k, float now) => _until.TryGetValue(k, out float u) && now < u;
    public void Forget(T k) => _until.Remove(k);
    public void Clear() => _until.Clear();
}
