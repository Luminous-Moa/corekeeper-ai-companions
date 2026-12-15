using System;
using System.Collections.Generic;

public delegate TPlan TryApproach<TTile, TPlan>(TTile tile, out string why) where TPlan : class;
public delegate TPlan TryApproachCapped<TTile, TPlan>(TTile tile, out string why, out bool capped) where TPlan : class;

public static class AIApproachSearch
{
    public static TPlan FirstOfThree<TTile, TPlan>(IList<TTile> stands, TryApproach<TTile, TPlan> attempt, out TTile stand, out string why,
        Func<TPlan, bool> accept = null, Func<TPlan, string, string> rejectWhy = null) where TPlan : class
    {
        TPlan plan = null; stand = default; why = "설 수 있는 아는 칸이 없음";
        for (int i = 0; i < stands.Count && i < 3 && plan == null; i++)
        {
            var cand = attempt(stands[i], out string candWhy);
            stand = stands[i];
            if (cand != null && (accept == null || accept(cand)))
            {
                plan = cand;
                why = candWhy;
            }
            else
            {
                why = cand != null && rejectWhy != null ? rejectWhy(cand, candWhy) : candWhy;
            }
        }
        return plan;
    }

    public static TPlan FirstOfThreeCapped<TTile, TPlan>(IList<TTile> stands, TryApproachCapped<TTile, TPlan> attempt, out TTile stand, out string why, out bool anyCapped,
        Func<TPlan, bool> accept = null, Func<TPlan, string, string> rejectWhy = null, Func<TPlan, bool> rejectedCapped = null) where TPlan : class
    {
        TPlan plan = null; stand = default; why = "설 수 있는 아는 칸이 없음"; anyCapped = false;
        for (int i = 0; i < stands.Count && i < 3 && plan == null; i++)
        {
            var cand = attempt(stands[i], out string candWhy, out bool capped);
            stand = stands[i];
            if (cand != null && (accept == null || accept(cand)))
            {
                plan = cand;
                why = candWhy;
            }
            else
            {
                if (capped || (cand != null && rejectedCapped != null && rejectedCapped(cand))) anyCapped = true;
                why = cand != null && rejectWhy != null ? rejectWhy(cand, candWhy) : candWhy;
            }
        }
        return plan;
    }
}
