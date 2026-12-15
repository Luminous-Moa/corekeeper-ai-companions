using System.Collections.Generic;

// Which visible bed a sleep goes to. The beds come in AIBed.BedsInView's order (nearest first).
public static class AIBedChoice
{
    public const string NoneInView = "보이는 침대가 없음";
    public const string AllTaken = "보이는 침대를 모두 다른 플레이어가 차지함";

    // the index of the first bed that is free or mine; -1 and why (no bed in view, or every one claimed by another) when none is
    public static int First(IReadOnlyList<(bool claimed, bool mine)> beds, out string why)
    {
        why = null;
        int n = beds?.Count ?? 0;
        for (int i = 0; i < n; i++) if (!beds[i].claimed || beds[i].mine) return i;
        why = n == 0 ? NoneInView : AllTaken;
        return -1;
    }
}
