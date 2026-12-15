using System;
using System.Collections.Generic;

// The short-lived deposit requests for one member. The owed ledger itself lives in ShareRegistry.
public sealed class ShareDepositState
{
    public const long StepOwedMs = 5000, DepositFirstMs = 10000;
    public readonly ShareDepositWatch Watch = new ShareDepositWatch();
    private Dictionary<string, int> _step;
    private long _stepAt, _firstAt;
    public string FirstItem { get; private set; }
    public string Station { get; private set; }

    public void MarkStep(IList<(string item, int n)> items, string station, long now)
    {
        if (_step == null) _step = new Dictionary<string, int>(StringComparer.Ordinal);
        else _step.Clear();
        Station = station;
        _stepAt = now;
        if (items != null) foreach (var (item, n) in items)
            if (n > 0) _step[item] = (_step.TryGetValue(item, out int old) ? old : 0) + n;
    }

    public Dictionary<string, int> TakeStep(long now)
    {
        var step = _step;
        _step = null;
        return step != null && step.Count > 0 && now - _stepAt <= StepOwedMs ? step : null;
    }

    public void DepositFirst(string item, long now) { FirstItem = item; _firstAt = now; }

    public bool FirstActive(long now) => FirstItem != null && now - _firstAt <= DepositFirstMs;
}
