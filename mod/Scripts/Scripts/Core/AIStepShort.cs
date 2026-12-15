// AIStepShort — the 'short' mark of a step check (실행층 정비 ① 설계 5-1, 개정 5 G2, 커밋 5). Unity-free.
// A step check (AIInventory.CheckGoal give / drop, AIPlaces.CheckPlace, AISmelt.CheckGoal put) marks its refusal as short —
// the item the step needs is lacking in the bag / the station's chests — only when every other check of that step passed
// (지킬 것 7). The planner reads the mark, not the sentence: a short first step is not cut when a plan is received (P1 · P2
// then check again), and a step that cannot start because it is short gets the C5 recheck first. equip / hold and a give /
// drop naming its slot are never short; a give only while its recipient is in view.
public static class AIStepShort
{
    public static bool Marked { get; private set; }
    public static void Clear() => Marked = false;
    public static void Mark() => Marked = true;
}
