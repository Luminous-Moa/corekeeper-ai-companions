// AICombatSwitch — combat diagnostic switch files and game-facts warmup. Called once a second from AITestSwitches.Refresh.
//   AIPlayers/combatorbit.on    - enables the orbit kite walk in multi-target ranged combat (default off).
//   AIPlayers/combatmeasure.on  - TEST ONLY (honoured only with testcmds.on): runs a CombatMeasurePlan program instead of fighting.
//                                 Read from the AIFileFlags snapshot; file text is re-read only when length or write time changes.
using System;
using System.IO;

public static class AICombatSwitch
{
    public static bool Measure;                                   // combatmeasure.on is honoured now
    public static bool Orbit;                                     // combatorbit.on: orbit kite walk in multi-target ranged fights (default off)
    private static bool _orbitLogged;
    public static CombatMeasurePlan Plan = new CombatMeasurePlan();
    public static int PlanVersion;                                // increments when combatmeasure.on content changes
    private static string _raw;                                   // last read text of combatmeasure.on (null when absent or inactive)
    private static volatile int _warmed;                          // 0=idle, 1=queued, 2=warmed, 3=logged
    private static AIFileWatch.Stat _rawStat;                     // last seen length and write time of combatmeasure.on

    public static void Refresh(string dir, bool test)
    {
        if (_warmed == 0)
        {
            _warmed = 1;
            System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { AIGameFacts.Warm(); _warmed = 2; } catch { } });
        }
        if (_warmed == 2)
        {
            _warmed = 3;
            string warmErr = AIGameFacts.LoadError;
            AIPlayerSpikeMod.Log(warmErr == null ? "COMBAT-FACTS warmed" : $"COMBAT-FACTS warm failed: {warmErr}");
        }
        bool orbit = false;
        try { orbit = AIFileFlags.Exists(Path.Combine(dir, "combatorbit.on")); } catch { }
        if (orbit != Orbit || !_orbitLogged)
        {
            Orbit = orbit; _orbitLogged = true;
            AIPlayerSpikeMod.Log($"SWITCH-FILE combat orbit: {(orbit ? "ON (combatorbit.on: in a many ranged fight the walk away is the orbit — it picks among 16 ways by the open run, the room at its end and a side bonus tied to the near threats' speed; narrow places walk straight away as before)" : "OFF (default; AIPlayers/combatorbit.on turns it on: in a many ranged fight the walk away is straight away from the threats, the first way open enough)")}");
        }
        string raw = null;
        if (test)
        {
            try
            {
                string p = Path.Combine(dir, "combatmeasure.on");
                var st = AIFileFlags.Get(p);
                if (!st.Exists) _rawStat = default;
                else if (_rawStat.Exists && st.Length == _rawStat.Length && st.WriteUtc == _rawStat.WriteUtc) raw = _raw;
                else { raw = File.ReadAllText(p); if (raw.Length > 200) raw = raw.Substring(0, 200); _rawStat = st; }
            }
            catch { raw = null; _rawStat = default; }
        }
        else _rawStat = default;
        if (raw != _raw)
        {
            _raw = raw; Measure = raw != null; Plan = CombatMeasurePlan.Parse(raw ?? ""); PlanVersion++;
            AIPlayerSpikeMod.Log($"TEST-ONLY combat measure: {(Measure ? $"ON (combatmeasure.on: '{Plan.Text}' — the body only does this instead of fighting)" : "OFF")}");
        }
    }
}
