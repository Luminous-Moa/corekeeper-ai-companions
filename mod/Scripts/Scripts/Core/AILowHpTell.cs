// AILowHpTell — the low_hp report (④ 낮은 체력 보고). Unity-free (Tools/core-tests ApproachTests).
// Health at or below HpLine with no healing food the step rules eat (Heal, not Hurts, not a medicine — a potion does not
// count) calls the upper LLM once, out of a fight; it is armed again only after health went over ReArmLine. A fight's end
// is fight_end's: while the combat mode is on, or for ModeOffSeconds after it went off, low_hp waits (unless that end's
// fight_end handling came first); a fight_end sent disarms it. The plan after it (go home, take food, go on) is the upper
// LLM's — nothing here walks.
public enum LowHpStep { None, Wait, Tell }

public sealed class AILowHpTell
{
    public float HpLine = 0.35f, ReArmLine = 0.5f, ModeOffSeconds = 6f;
    public bool Armed = true;
    public bool FightOwed;              // the mode was on: this fight's end decides (fight_end or, after ModeOffSeconds, low_hp)
    public bool FightEndDone;           // the fight's end was handled (OnFightEnded) since the mode went off
    public float ModeOffAt = -999f;
    bool _modeWas;
    public bool ReArmed;                // the last Step armed it again (for the line)
    public bool LeftToFight;            // the last Step left it to the fight's end (for the line, once a fight)

    // canTell: the upper LLM can be called now (watched); otherwise a Tell is not spent (it comes when it can)
    public LowHpStep Step(float now, int hp, int maxHp, int foods, bool modeOn, bool down, bool canTell = true)
    {
        ReArmed = false; LeftToFight = false;
        float frac = maxHp > 0 ? (float)hp / maxHp : 1f;
        if (_modeWas && !modeOn) { ModeOffAt = now; FightEndDone = false; }
        if (modeOn && !_modeWas) FightOwed = false;
        _modeWas = modeOn;
        if (!Armed && frac > ReArmLine) { Armed = true; ReArmed = true; }
        if (!Armed || down || hp <= 0 || frac > HpLine || foods > 0) return LowHpStep.None;
        if (modeOn || (now - ModeOffAt < ModeOffSeconds && !FightEndDone))
        {
            if (!FightOwed) { FightOwed = true; LeftToFight = true; }
            return LowHpStep.Wait;
        }
        FightOwed = false;
        if (!canTell) return LowHpStep.Wait;
        Armed = false;
        return LowHpStep.Tell;
    }

    // OnFightEnded: a fight_end sent while low_hp's condition holds did low_hp's part (disarmed); otherwise the next Step judges
    // again at once. lowNow: health at or below HpLine with no healing food now.
    public void FightEnded(bool reported, bool lowNow)
    {
        FightEndDone = true;
        if (reported && lowNow && Armed) { Armed = false; FightOwed = false; }
    }
}

public static class LowHpFoods
{
    // the healing foods the step rules eat and the medicines (a potion, a salve, a drink that heals and fills no hunger —
    // CombatFood.Medicine, the same judgement as R3 and hp_note)
    public static int Count(System.Collections.Generic.IEnumerable<CombatFood> foods, out int medicines)
    {
        int n = 0; medicines = 0;
        foreach (var x in foods) if (x.Medicine) medicines++; else n++;
        return n;
    }
}

// Hunger at or below HungerLine with no hunger food the step rules eat calls the upper LLM once, out of a fight;
// re-arms only after hunger rises above ReArmLine. In combat or during ModeOffSeconds after combat ends, it waits for
// fight_end; a reported fight_end or another covering report disarms it. While already seeking food or going home,
// it waits without disarming.
public sealed class AILowHungerTell
{
    public int HungerLine = 25, ReArmLine = 35;
    public float ModeOffSeconds = 6f;
    public bool Armed = true;
    public bool FightOwed;
    public bool FightEndDone;
    public float ModeOffAt = -999f;
    bool _modeWas;
    public bool ReArmed;
    public bool LeftToFight;

    public LowHpStep Step(float now, int hunger, int foods, bool modeOn, bool down, bool canTell = true, bool seekingFood = false)
    {
        ReArmed = false; LeftToFight = false;
        if (_modeWas && !modeOn) { ModeOffAt = now; FightEndDone = false; }
        if (modeOn && !_modeWas) FightOwed = false;
        _modeWas = modeOn;
        if (hunger < 0) return LowHpStep.None;
        if (!Armed && hunger > ReArmLine) { Armed = true; ReArmed = true; }
        if (!Armed || down || hunger > HungerLine || foods > 0) return LowHpStep.None;
        if (modeOn || (now - ModeOffAt < ModeOffSeconds && !FightEndDone))
        {
            if (!FightOwed) { FightOwed = true; LeftToFight = true; }
            return LowHpStep.Wait;
        }
        FightOwed = false;
        if (seekingFood || !canTell) return LowHpStep.Wait;
        Armed = false;
        return LowHpStep.Tell;
    }

    public void FightEnded(bool reported, bool lowNow)
    {
        FightEndDone = true;
        if (reported && lowNow && Armed) { Armed = false; FightOwed = false; }
    }

    public void CoverByOther(bool lowNow)
    {
        if (lowNow && Armed) { Armed = false; FightOwed = false; }
    }
}
