// AIPlanLockGate — a plan step waits while the detonate time lock holds (채집 쪽 합의 2026-11-12, AIDetonate.LockedFor). Unity-free
// (core-tests PLG). While a wall is lit and the character keeps its distance (폭발 벽 터뜨리기·피하기 중: its own DetonateSkill or the dodge, which any lit wall starts), no plan step starts:
// the next step after one that ended (StartNextStep) and step 1 of a received set wait for a later tick and start once the lock
// is gone. A received set under the lock is taken ('받음, 1단계는 다음 틱에 시작'): no recheck now, never the fail branch (P3).
public static class AIPlanLockGate
{
    public enum Go { None, Wait, NextStep, CurrentStep }

    // one tick: planNext — a step ended well and the next one is due; startCurrent — a received set's step 1 is due
    public static Go Tick(bool locked, bool planNext, bool startCurrent)
        => !planNext && !startCurrent ? Go.None : locked ? Go.Wait : startCurrent ? Go.CurrentStep : Go.NextStep;

    // receiving a set: step 1 is not checked or started now under the lock (it waits for Tick)
    public static bool DeferFirstStep(bool locked) => locked;
}
