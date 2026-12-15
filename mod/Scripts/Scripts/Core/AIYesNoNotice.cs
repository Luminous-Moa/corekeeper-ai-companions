// AIYesNoNotice — decides when the yes/no path's call trouble is told in chat (Unity-free; AIYesNo.cs says the line).
// One notice for all members: the decision model is shared, so a dead server is one fact, not one per member.
//   fail      a question was sent and nothing usable came back because the calls failed (HTTP, network, exception),
//             or TimeoutsInRow questions one after another got nothing back within their limit (a server that hangs;
//             questions out at the same moment count once, and one held back by the calls-in-flight cap not at all)
//   cost-cap  the month's cost cap is reached: nothing is sent
// A kind is told when it first happens and again only after RepeatSeconds while it goes on. When a call works again
// after a failure line was shown, one "works again" line. A default given again while a failure is held, a reused
// answer, the switch file, the per-minute guard and a bad question text are not call trouble and say nothing.
using System;
using System.Collections.Generic;

public sealed class AIYesNoNotice
{
    public double RepeatSeconds = 300;
    public int TimeoutsInRow = 3;
    public Func<double> CapUsd = () => 0;

    private readonly Dictionary<string, double> _said = new Dictionary<string, double>();   // kind → when last told
    private bool _shown;        // a trouble line was told and no "works again" line since
    private int _timeouts;      // questions in a row that got nothing back within their limit (overlapping ones count once)
    private double _countedUntil = double.NegativeInfinity;   // the limit of the last counted one: a question asked before it overlapped it

    public const string Fail = "fail", Cap = "cost-cap";
    private const int CauseMax = 40;

    // A decided result of the engine (a question sent and decided, or an answer given without sending). The line to say, or null.
    public string Observe(AIYesNoResult r, double now)
    {
        if (r == null || r.Reused || r.Held) return null;
        if (r.Requested == 0)
        {
            if (r.Source == AIYesNoSource.Error && r.Detail == "no-key") return null;
            if (r.Source == AIYesNoSource.Limit && r.Detail == "cost-cap") return Trouble(Cap, "", now);
            return null;
        }
        if (r.Received > 0)
        {
            _timeouts = 0;
            if (!_shown) return null;
            _shown = false;
            return "AI: Celeris 예/아니오 판단이 다시 됩니다.";
        }
        if (r.Source == AIYesNoSource.Error) { _timeouts = 0; return Trouble(Fail, r.Detail, now); }
        if (r.Source == AIYesNoSource.Timeout && CountsAsTimeout(r) && ++_timeouts >= TimeoutsInRow) return Trouble(Fail, "응답 없음", now);
        return null;
    }

    // A timeout counts when its calls went out at once (not held back by the calls-in-flight cap: the engine's guard, not
    // the server) and it was asked after the last counted one's limit: questions out at the same moment (a group, several
    // members) are one slow moment, not several.
    private bool CountsAsTimeout(AIYesNoResult r)
    {
        if (r.Sent == 0) return false;
        foreach (var s in r.Samples) if (s.Waited) return false;
        if (r.AskedAt < _countedUntil - 1e-6) return false;
        _countedUntil = r.DeadlineAt;
        return true;
    }

    // An exception around the engine itself (the caller gave the default): a failure of the call.
    public string Exception(string cause, double now) => Trouble(Fail, cause, now);

    private string Trouble(string kind, string cause, double now)
    {
        if (_said.TryGetValue(kind, out double at) && now - at < RepeatSeconds) return null;
        _said[kind] = now; _shown = true;
        switch (kind)
        {
            case Cap: return $"AI: 이달 Celeris 비용 상한(${CapUsd():F0})에 닿아 예/아니오 판단을 쉬고 기본값으로 진행합니다.";
            default: return $"AI: Celeris 예/아니오 판단 호출이 실패해({Short(cause)}) 기본값으로 진행합니다.";
        }
    }

    private static string Short(string s)
    {
        s = string.IsNullOrWhiteSpace(s) ? "원인 모름" : s.Trim();
        return s.Length <= CauseMax ? s : s.Substring(0, CauseMax) + "...";
    }
}
