// AITestScriptRules — TEST ONLY command scripts (치트모드-전투보완 6, 2026-11-10; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-10-치트모드-전투보완/2-설계.md): the lines of a script file and the run that steps through them.
// Unity-free (Tools/core-tests, group TC); AITestScript.cs reads the file and the game.
//
// A script is AIPlayers/scripts/<name>.txt, started by "/ai run <name>". Its lines:
//   /ai …                             given as it is to the chat command handler (AIPlayerSpikeMod.TryHandleChatCommand)
//   wait <seconds>
//   wait tp <member> <limit s>        until that member's teleport (tp, arena go) has arrived
//   wait enemies>=<N> <limit s>       until at least N enemies made by the test (spawn, arena spawn) are alive
//   wait hp <member> full <limit s>   until that member's health is at its max (with conditions)
//   wait onehit <member> <kind> <limit s>  (2d-1a 재실기 4) until that member's health is at most that kind's one hit as
//                                     the combat script reckons it with the armour of THAT health: lowered again while
//                                     the armour read after the last change says less (OneHitSettle)
//   mark begin|end <name>             a scene mark (as /ai mark)
//   # comment, blank lines
// Lines without a wait run in the same frame, one after the other. A wait whose limit passes stops the script with its
// line number. A "run" line inside a script is refused. The whole file is checked before the first line runs.
using System;
using System.Collections.Generic;
using System.Globalization;

public enum TestLineKind { Command, WaitSeconds, WaitTp, WaitEnemies, WaitHp, Mark, WaitOneHit }

// Number = the line's number in the file (from 1); Text = the line, trimmed.
public struct TestLine { public int Number; public TestLineKind Kind; public string Text; public float Seconds; public string Member; public int Count; public bool Begin; public string Name; }

public enum TestWait { Met, NotYet, Error }

// What a run needs from the game (AITestScript); the checks use a fake.
public interface ITestScriptHost
{
    bool Command(string text);                           // false = the command handler did not take the line
    void Mark(bool begin, string name);
    TestWait TpArrived(string member, out string why);   // Error = can never be met (why)
    int Enemies();
    TestWait HpFull(string member, out string why);
    // wait onehit: first = the wait's first look (its lowering count and clock start over). The host reads the health and the
    // kind's one hit now, asks OneHitSettle and lowers the health itself when told to.
    TestWait OneHit(string member, string kind, bool first, float now, out string why);
    void Log(string line);
}

public static class AITestScriptRules
{
    public const int MaxLines = 500;
    public const float MaxWait = 600f;

    // A script name is one plain word (it becomes a file name under AIPlayers/scripts): no path parts.
    public static bool ValidName(string name)
    {
        if (!AITestRules.ValidSceneName(name)) return false;
        if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal)) return false;
        return !name.Equals("stop", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Num(string s, float min, out float v) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= min && v <= MaxWait;

    // 검수 반영 7: a "/ai all <command>" line (all | 모두 | 다) other than on / off goes only to the members in the
    // world — with none there the chat entry does nothing and still takes the line, so the run stops there itself.
    public static bool AllMembersLine(string text)
    {
        if (text == null) return false;
        string[] w = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (w.Length < 3 || w[0].ToLowerInvariant() != "/ai") return false;
        string m = w[1].ToLowerInvariant(), c = w[2].ToLowerInvariant();
        if (m != "all" && m != "모두" && m != "다") return false;
        return c != "on" && c != "켜기" && c != "off" && c != "끄기";
    }

    // The whole file. False with the first bad line ("N번 줄 '…': why") or when nothing is left to run.
    public static bool Parse(string text, out List<TestLine> lines, out string error)
    {
        lines = new List<TestLine>(); error = null;
        string[] raw = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < raw.Length; i++)
        {
            string t = raw[i].Trim();
            if (t.Length == 0 || t[0] == '#') continue;
            if (!ParseLine(t, i + 1, out TestLine line, out string why)) { error = $"{i + 1}번 줄 '{t}': {why}"; lines.Clear(); return false; }
            lines.Add(line);
            if (lines.Count > MaxLines) { error = $"줄이 너무 많음(최대 {MaxLines}줄)"; lines.Clear(); return false; }
        }
        if (lines.Count == 0) { error = "실행할 줄이 없음"; return false; }
        return true;
    }

    private static bool ParseLine(string t, int number, out TestLine line, out string why)
    {
        line = new TestLine { Number = number, Text = t }; why = null;
        string[] w = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        string head = w[0].ToLowerInvariant();
        if (head == "/ai")
        {
            // a script does not start a script (also "/ai <member> run", "/ai all run")
            if (w.Length > 1 && w[1].Equals("run", StringComparison.OrdinalIgnoreCase) || w.Length > 2 && w[2].Equals("run", StringComparison.OrdinalIgnoreCase)) { why = "묶음 안에서는 run을 쓸 수 없음"; return false; }
            line.Kind = TestLineKind.Command;
            return true;
        }
        if (head == "mark")
        {
            var rest = new List<string>(); for (int i = 1; i < w.Length; i++) rest.Add(w[i]);
            if (!AITestRules.ParseMark(rest, out line.Begin, out line.Name)) { why = "mark begin|end <이름>"; return false; }
            line.Kind = TestLineKind.Mark;
            return true;
        }
        if (head != "wait") { why = "모르는 줄(/ai …, wait …, mark …, # 주석만 됨)"; return false; }
        if (w.Length == 2)
        {
            if (!Num(w[1], 0f, out line.Seconds)) { why = $"wait <초>(0~{MaxWait:F0})"; return false; }
            line.Kind = TestLineKind.WaitSeconds;
            return true;
        }
        string what = w.Length > 1 ? w[1].ToLowerInvariant() : "";
        const float minLimit = 0.1f;
        if (what == "tp")
        {
            if (w.Length != 4 || !Num(w[3], minLimit, out line.Seconds)) { why = $"wait tp <멤버> <제한초 0.1~{MaxWait:F0}>"; return false; }
            line.Kind = TestLineKind.WaitTp; line.Member = w[2];
            return true;
        }
        if (what.StartsWith("enemies", StringComparison.Ordinal))
        {
            if (w.Length != 3 || !what.StartsWith("enemies>=", StringComparison.Ordinal) || !int.TryParse(what.Substring("enemies>=".Length), out line.Count) || line.Count < 0 || !Num(w[2], minLimit, out line.Seconds))
            { why = $"wait enemies>=<N> <제한초 0.1~{MaxWait:F0}>"; return false; }
            line.Kind = TestLineKind.WaitEnemies;
            return true;
        }
        if (what == "hp")
        {
            if (w.Length != 5 || !w[3].Equals("full", StringComparison.OrdinalIgnoreCase) || !Num(w[4], minLimit, out line.Seconds)) { why = $"wait hp <멤버> full <제한초 0.1~{MaxWait:F0}>"; return false; }
            line.Kind = TestLineKind.WaitHp; line.Member = w[2];
            return true;
        }
        if (what == "onehit")
        {
            if (w.Length != 5 || !Num(w[4], minLimit, out line.Seconds)) { why = $"wait onehit <멤버> <적 ObjectID> <제한초 0.1~{MaxWait:F0}>"; return false; }
            line.Kind = TestLineKind.WaitOneHit; line.Member = w[2]; line.Name = w[3];
            return true;
        }
        why = "wait <초> · wait tp <멤버> <제한초> · wait enemies>=<N> <제한초> · wait hp <멤버> full <제한초> · wait onehit <멤버> <적> <제한초>";
        return false;
    }

    // wait tp: the teleport is over (the player's state is no longer Teleporting, nor about to be) and the body is
    // within 2 tiles of the tile the last test teleport aimed at (no teleport asked yet: only the state).
    public static bool TpArrived(bool teleporting, bool hasTarget, float distance) => !teleporting && (!hasTarget || distance <= 2f);

    // wait hp full: the health has reached the max with conditions.
    public static bool HpFull(int health, int max) => health > 0 && health >= max;

    // wait onehit (2d-1a 재실기 4, live-2d1a-4: "hp onehit" reckoned at full health with armour 34 → hp 35; at hp 35 the armour
    // read 41 → one hit 29, two hits to take, no health leave in 8 fights). The armour moves with the health (the game's
    // low-health armour), so the health is set again from the armour read at the new health until they agree:
    //   health > the one hit now  → Lower (to it), at most OneHitMaxLowers times (more = the two never agree: GiveUp)
    //   health ≤ the one hit now  → Met once OneHitSettleSeconds have passed since the last change (the game's condition sums
    //                               and the rules' 0.5 s effects cache are read again after it), else Wait
    //   no one hit / no health    → GiveUp
    // Met ⇒ hitsICanTake = 1 at the armour of that health (AICombatFacts.HitsICanTake(health, oneHit) with health ≤ oneHit).
    public const float OneHitSettleSeconds = 1.5f;
    public const int OneHitMaxLowers = 4;
    public enum OneHitStep { Met, Wait, Lower, GiveUp }
    public static OneHitStep OneHitSettle(int health, int oneHitHp, float sinceChange, int lowers)
    {
        if (oneHitHp <= 0 || health <= 0) return OneHitStep.GiveUp;
        if (health > oneHitHp) return lowers >= OneHitMaxLowers ? OneHitStep.GiveUp : OneHitStep.Lower;
        return sinceChange >= OneHitSettleSeconds ? OneHitStep.Met : OneHitStep.Wait;
    }
}

// One run of a script: Tick once per mod frame until Done or Failed.
public sealed class AITestScriptRun
{
    public readonly string Name;
    public bool Done { get; private set; }
    public string Failed { get; private set; }          // why it stopped (a wait's limit, an error, /ai run stop)
    public int Line => _index < _lines.Count ? _lines[_index].Number : _lines.Count > 0 ? _lines[_lines.Count - 1].Number : 0;
    public string LineText => _index < _lines.Count ? _lines[_index].Text : "";
    public int Count => _lines.Count;

    private readonly List<TestLine> _lines;
    private readonly float _start;
    private int _index;
    private float _waitSince = -1f;

    public AITestScriptRun(string name, List<TestLine> lines, float now) { Name = name; _lines = lines ?? new List<TestLine>(); _start = now; }

    private static string F(float v) => v.ToString("F1", CultureInfo.InvariantCulture);

    public void Tick(float now, ITestScriptHost host)
    {
        if (Done || Failed != null) return;
        while (_index < _lines.Count)
        {
            TestLine l = _lines[_index];
            if (l.Kind == TestLineKind.Command)
            {
                host.Log($"TEST-ONLY run line={l.Number} text='{l.Text}'");
                bool taken;
                try { taken = host.Command(l.Text); }
                catch (Exception e) { Fail(host, l, "명령 실행 오류: " + e.GetType().Name); return; }
                if (!taken) { Fail(host, l, "명령으로 받아들여지지 않음"); return; }
                _index++;
                continue;
            }
            if (l.Kind == TestLineKind.Mark)
            {
                host.Log($"TEST-ONLY run line={l.Number} text='{l.Text}'");
                host.Mark(l.Begin, l.Name);
                _index++;
                continue;
            }
            // a wait
            bool first = _waitSince < 0f;
            if (first) { _waitSince = now; host.Log($"TEST-ONLY run wait line={l.Number} text='{l.Text}'"); }
            float waited = now - _waitSince;
            TestWait r; string why = null;
            switch (l.Kind)
            {
                case TestLineKind.WaitSeconds: r = waited >= l.Seconds ? TestWait.Met : TestWait.NotYet; break;
                case TestLineKind.WaitTp: r = host.TpArrived(l.Member, out why); break;
                case TestLineKind.WaitEnemies: r = host.Enemies() >= l.Count ? TestWait.Met : TestWait.NotYet; break;
                case TestLineKind.WaitOneHit: r = host.OneHit(l.Member, l.Name, first, now, out why); break;
                default: r = host.HpFull(l.Member, out why); break;
            }
            if (r == TestWait.Error) { Fail(host, l, why ?? "조건을 읽을 수 없음"); return; }
            if (r == TestWait.NotYet)
            {
                if (l.Kind != TestLineKind.WaitSeconds && waited > l.Seconds) Fail(host, l, $"제한 {F(l.Seconds)}초 안에 조건이 되지 않음");
                return;
            }
            host.Log($"TEST-ONLY run waited line={l.Number} seconds={F(waited)}");
            _waitSince = -1f;
            _index++;
        }
        Done = true;
        host.Log($"TEST-ONLY run done name={Name} lines={_lines.Count} seconds={F(now - _start)}");
    }

    private void Fail(ITestScriptHost host, TestLine l, string why)
    {
        Failed = $"{l.Number}번 줄 '{l.Text}': {why}";
        host.Log($"TEST-ONLY run failed name={Name} line={l.Number} why='{why}' text='{l.Text}'");
    }

    // /ai run stop, testcmds.on gone, the world left.
    public void Stop(string why, ITestScriptHost host)
    {
        if (Done || Failed != null) return;
        Failed = $"{Line}번 줄에서 멈춤: {why}";
        host?.Log($"TEST-ONLY run stop name={Name} line={Line} why='{why}'");
    }
}
