// AIBrain.Window provides the running action, clock, motion and goal state for the current preparation.
public static partial class AIWorldKeys
{
    public static class Common
    {
        public const string
            TimeObs = "time.obs",                // float: Time.realtimeSinceStartup at the observation
            SkillOn = "skill.on",                // bool: an action is running (AIBody.Current, Status Running)
            SkillRun = "skill.run",              // int: its run number
            SkillKey = "skill.key",              // text: its key
            SkillName = "skill.name",            // text: the running action name
            SkillTag = "skill.tag",              // text: its candidate group tag ("explore:동", …)
            SkillStart = "skill.start",          // float: its start time
            SkillProgress = "skill.progress",    // text: its Progress() sentence (prose: made by the skill, S4 moves it)
            SkillTravelWaitExit = "skill.travel.waitExit", // bool: a travel run standing for its exit answer
            SkillTravelHalted = "skill.travel.halted",     // bool: a halted travel run
            MotionAtBoundary = "motion.atBoundary", // bool: the body is at a motion boundary
            MotionMid = "motion.mid",            // text: the motion in progress (AIMotion.Mid)
            DoorStepNote = "door.stepNote",      // text: the door step note (prose: AIBody)
            RunKey = "run.key",                  // text: S._runKey (the key the running action was chosen for)
            RunProgress = "run.progress",        // bool: S._runProgress (it was a goal step)
            GoalReal = "goal.real";              // bool: Goal.IsReal

        public static readonly string[] All =
        {
            TimeObs, SkillOn, SkillRun, SkillKey, SkillName, SkillTag, SkillStart, SkillProgress, SkillTravelWaitExit,
            SkillTravelHalted, MotionAtBoundary, MotionMid, DoorStepNote, RunKey, RunProgress, GoalReal,
        };
    }

    static void RegisterCommon()
    {
        foreach (var k in Common.All) Add(k, AIWorldKeyKind.Snapshot);
        // Progress can start a path search. Read it only when the running action can continue.
        Add(Common.SkillProgress, AIWorldKeyKind.Ecs);
    }
}
