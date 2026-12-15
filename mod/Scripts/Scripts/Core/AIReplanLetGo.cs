// AIReplanLetGo — the replan asked while a report is on the way (AIPlanner.RequestReplan keeps it in the slot as the waiting trigger
// "action_replan"): what the slot remembers about it, and whether an applied answer lets it go. Unity-free: core-tests FARMPLAN LetGo.
//   ReplanWait.Put  the replan put in the slot: what it went over there (a smelt_overlap, or nothing), and whether a request behind it
//                   is free — a fact not about the goal of that time (a maintenance tool lost, resources left unchecked on leaving a site)
//   Effect          what an answer does to the goal the replan was about: a set with a step taken replaces it, a hold that stops puts it
//                   down; talk-only, a set with no step taken, keep, ask and a declining hold leave it. A set kept as a keep (every step
//                   a put done already) or asked again (the limit's owner not known) never reaches the let-go: AIPlanner lets go only
//                   where the plan is set
//   LetGo           the replan goes when the answer replaced or put down its goal and no request behind it was free; the slot then
//                   holds what the replan went over
public enum ReplanAnswer { Leaves, Replaces, PutsDown }

public struct ReplanWait
{
    public const string Trigger = "action_replan";
    public bool Free;        // a request behind the waiting replan is not about the goal of the time
    public string Before;    // what the replan went over in the slot (a smelt_overlap); null: nothing

    /// <summary>The slot gets the replan. pending: what the slot held before; bound: the request is about the goal of the time. A replan
    /// already waiting keeps what it went over and stays free once a free request came.</summary>
    public static ReplanWait Put(ReplanWait w, string pending, bool bound) =>
        pending == Trigger ? new ReplanWait { Free = w.Free || !bound, Before = w.Before } : new ReplanWait { Free = !bound, Before = pending };
}

public static class ReplanLetGo
{
    /// <summary>What an applied answer does to the goal of the time.</summary>
    public static ReplanAnswer Effect(string decision, bool talkOnly, bool noStepTaken, bool holdStops) =>
        talkOnly ? ReplanAnswer.Leaves
        : decision == "set" ? (noStepTaken ? ReplanAnswer.Leaves : ReplanAnswer.Replaces)
        : decision == "hold" && holdStops ? ReplanAnswer.PutsDown : ReplanAnswer.Leaves;

    /// <summary>Whether the waiting replan is let go (pending: the slot now; w: what the slot remembers about the replan).</summary>
    public static bool LetGo(ReplanAnswer effect, string pending, ReplanWait w) => effect != ReplanAnswer.Leaves && pending == ReplanWait.Trigger && !w.Free;
}
