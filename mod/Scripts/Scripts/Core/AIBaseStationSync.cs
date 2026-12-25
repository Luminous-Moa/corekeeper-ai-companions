// Synchronizes base-area stations from server presence scans into ShareBoard.Stations.
using System;
using System.Collections.Generic;

public sealed class BaseStationBase
{
    public string Id = "";
    public bool Read;
    public bool Stale;
    public int ZeroReads;
    public bool Forced;
    public long ReadMs;
    public long CheckedMs;
}

public sealed class BaseStationRow
{
    public string Key = "";
    public string BaseId = "";
    public int X, Y;
    public int Missed;
    public long LastSeenMs;
    public bool GoneSeen;
    public BoardStation ReportState;
}

public sealed class BaseStationState
{
    public readonly Dictionary<string, BaseStationBase> Bases = new Dictionary<string, BaseStationBase>(StringComparer.Ordinal);
    public readonly Dictionary<string, BaseStationRow> Rows = new Dictionary<string, BaseStationRow>(StringComparer.Ordinal);
    public readonly HashSet<string> LastReportFreshKeys = new HashSet<string>(StringComparer.Ordinal);

    public BaseStationBase Of(string id)
    {
        id = id ?? "";
        if (!Bases.TryGetValue(id, out var b)) Bases[id] = b = new BaseStationBase { Id = id };
        return b;
    }

    public BaseStationBase Get(string id) => id != null && Bases.TryGetValue(id, out var b) ? b : null;

    public BaseStationRow Row(string key) => key != null && Rows.TryGetValue(key, out var r) ? r : null;

    public void Clear()
    {
        Bases.Clear();
        Rows.Clear();
        LastReportFreshKeys.Clear();
    }
}

public sealed class BaseStationResult
{
    public string Base = "";
    public bool Unloaded;
    public bool NoneFound;
    public bool Deferred;
    public int ScannedN;
    public readonly List<string> Added = new List<string>();
    public readonly List<string> Missed = new List<string>();
    public readonly List<string> Removed = new List<string>();
}

public static class AIBaseStationSync
{
    private static int CountBaseStations(ShareBoard board, string baseId, Func<int, int, string> baseOf)
    {
        int n = 0;
        foreach (var s in board.Stations.Values)
            if (s != null && baseOf(s.X, s.Y) == baseId) n++;
        return n;
    }

    public static bool IsForced(BaseStationState st, string baseId)
    {
        var b = st?.Get(baseId);
        return b != null && b.Forced;
    }

    private static BoardStation CopyReportState(BoardStation s)
    {
        if (s == null) return null;
        var c = s.Copy();
        c.Key = c.Key ?? "";
        c.Kind = c.Kind ?? "";
        c.SeenBy = "";
        c.PlacedBy = "";
        c.InputItem = c.InputItem ?? "";
        c.OutputItem = c.OutputItem ?? "";
        c.ComingItem = c.ComingItem ?? "";
        c.BlockedWhy = c.BlockedWhy ?? "";
        return c;
    }

    private static BoardStation InheritReportState(ShareBoard board, BaseStationState st, string key, string baseId, int x, int y)
    {
        if (st == null || string.IsNullOrEmpty(key) || !st.Rows.TryGetValue(key, out var prev) || prev?.ReportState == null)
            return null;
        var rs = prev.ReportState;
        if (prev.Key != key || prev.BaseId != baseId || prev.X != x || prev.Y != y) return null;
        if (!rs.StateKnown || rs.StateMs <= 0 || !rs.Process || rs.Pot || rs.Key != key) return null;
        if (board != null && board.IsGoneAfter(key, rs.StateMs)) return null;
        return rs;
    }

    // Stores the latest successful report-only slot snapshot for a base process station without mutating ShareBoard.Stations or Missed.
    public static bool RecordReportState(
        ShareBoard board,
        BaseStationState st,
        BoardStation state,
        Func<int, int, string> baseOf)
    {
        if (st == null || baseOf == null || state == null || string.IsNullOrEmpty(state.Key)) return false;
        if (!state.Process || state.Pot) return false;
        if (!state.StateKnown || state.StateMs <= 0) return false;
        string baseId = baseOf(state.X, state.Y);
        if (baseId == null) return false;
        if (board != null && board.IsGoneAfter(state.Key, state.StateMs)) return false;
        if (!st.Rows.TryGetValue(state.Key, out var row) || row == null)
        {
            row = new BaseStationRow
            {
                Key = state.Key,
                BaseId = baseId,
                X = state.X,
                Y = state.Y,
                Missed = 0,
                LastSeenMs = 0,
                GoneSeen = false,
            };
            st.Rows[state.Key] = row;
        }
        else
        {
            if (row.BaseId == baseId && row.X == state.X && row.Y == state.Y
                && row.ReportState != null && row.ReportState.StateKnown && row.ReportState.StateMs > state.StateMs)
                return false;
            row.BaseId = baseId;
            row.X = state.X;
            row.Y = state.Y;
        }
        row.ReportState = CopyReportState(state);
        return true;
    }

    // Clears the per-report fresh-read key set at the start of a report ReadDue pass.
    public static void BeginReportRead(BaseStationState st) => st?.LastReportFreshKeys.Clear();

    // Selects due bases for regular sync and loaded base targets for process-station slot reads.
    public static void SelectReadTargets(
        IList<ShareBase> bases,
        BaseStockState stockState,
        BaseStationState stationState,
        bool isReport,
        bool force,
        long now,
        Func<ShareBase, bool> isLoaded,
        out List<ShareBase> due,
        out HashSet<string> dueIds,
        out HashSet<string> loadedIds,
        out HashSet<string> slotIds)
    {
        due = new List<ShareBase>();
        dueIds = new HashSet<string>(StringComparer.Ordinal);
        loadedIds = new HashSet<string>(StringComparer.Ordinal);
        slotIds = new HashSet<string>(StringComparer.Ordinal);
        if (bases == null || bases.Count == 0) return;
        for (int i = 0; i < bases.Count; i++)
        {
            var b = bases[i];
            if (string.IsNullOrEmpty(b.Id)) continue;
            if (force || AIBaseStock.Due(stockState, b.Id, now) || IsForced(stationState, b.Id))
            {
                due.Add(b);
                dueIds.Add(b.Id);
            }
        }
        if (due.Count == 0 && !isReport) return;
        for (int i = 0; i < bases.Count; i++)
        {
            var b = bases[i];
            if (string.IsNullOrEmpty(b.Id)) continue;
            if (!isReport && !dueIds.Contains(b.Id)) continue;
            if (isLoaded != null && isLoaded(b))
            {
                loadedIds.Add(b.Id);
                slotIds.Add(b.Id);
            }
        }
    }

    // Applies a batch of successful base process-station slot reads without mutating ShareBoard.Stations or Missed.
    public static int ApplyReportStates(
        ShareBoard board,
        BaseStationState st,
        string baseId,
        IList<BoardStation> states,
        Func<int, int, string> baseOf,
        bool markFresh,
        bool existingOnly = false)
    {
        if (st == null || baseOf == null || states == null || states.Count == 0) return 0;
        int recorded = 0;
        for (int i = 0; i < states.Count; i++)
        {
            var s = states[i];
            if (s == null || string.IsNullOrEmpty(s.Key)) continue;
            if (!string.IsNullOrEmpty(baseId) && baseOf(s.X, s.Y) != baseId) continue;
            if (existingOnly && (board == null || !board.Stations.ContainsKey(s.Key))) continue;
            if (RecordReportState(board, st, s, baseOf))
            {
                recorded++;
                if (markFresh) st.LastReportFreshKeys.Add(s.Key);
            }
        }
        return recorded;
    }

    // Returns a copy of the latest successful report-only slot snapshot when valid for the current base and not demolished.
    public static bool TryGetReportState(
        ShareBoard board,
        BaseStationState st,
        string key,
        Func<int, int, string> baseOf,
        out BoardStation state)
        => TryGetReportState(board, st, key, baseOf, out state, out _);

    // Returns a copy of the latest successful report-only slot snapshot and whether it was read during the current report pass.
    public static bool TryGetReportState(
        ShareBoard board,
        BaseStationState st,
        string key,
        Func<int, int, string> baseOf,
        out BoardStation state,
        out bool freshRead)
    {
        state = null;
        freshRead = false;
        if (st == null || string.IsNullOrEmpty(key)) return false;
        if (!st.Rows.TryGetValue(key, out var row) || row?.ReportState == null) return false;
        var rs = row.ReportState;
        if (!rs.StateKnown || rs.StateMs <= 0 || !rs.Process || rs.Pot || rs.Key != key) return false;
        if (baseOf != null)
        {
            string curBase = baseOf(rs.X, rs.Y);
            if (curBase == null || curBase != row.BaseId) return false;
        }
        if (board != null && board.IsGoneAfter(key, rs.StateMs)) return false;
        state = CopyReportState(rs);
        freshRead = st.LastReportFreshKeys.Contains(key);
        return true;
    }

    public static BaseStationResult Apply(
        ShareBoard board,
        BaseStationState st,
        string baseId,
        List<BoardStation> scanned,
        bool loaded,
        Func<int, int, bool> tileMiss,
        Func<int, int, string> baseOf,
        long now,
        bool settled,
        bool classificationDeferred = false,
        int ledgerRows = 0)   // the base's stations the facility ledger has standing: with none found they keep the safety on as the board's rows do
    {
        var res = new BaseStationResult { Base = baseId ?? "" };
        if (board == null || st == null || baseOf == null) return res;
        var s = st.Of(baseId);

        if (!loaded)
        {
            res.Unloaded = true;
            s.Stale = true;
            s.CheckedMs = now;
            s.Forced = false;
            s.ZeroReads = 0;
            return res;
        }

        if (classificationDeferred)
        {
            res.Deferred = true;
            s.ZeroReads = 0;
            s.CheckedMs = now;
            s.Forced = false;
            if (scanned != null)
            {
                var seenDeferred = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < scanned.Count; i++)
                {
                    var row = scanned[i];
                    if (row == null || string.IsNullOrEmpty(row.Key) || baseOf(row.X, row.Y) != s.Id) continue;
                    if (!seenDeferred.Add(row.Key)) continue;
                    res.ScannedN++;
                    bool existed = board.Stations.ContainsKey(row.Key);
                    var entry = row.Copy();
                    if (entry.SeenMs <= 0) entry.SeenMs = now;
                    board.PutBaseStationPresence(entry);
                    if (board.Stations.ContainsKey(row.Key))
                    {
                        if (!existed) res.Added.Add(row.Key);
                        var inherited = InheritReportState(board, st, row.Key, s.Id, row.X, row.Y);
                        st.Rows[row.Key] = new BaseStationRow
                        {
                            Key = row.Key,
                            BaseId = s.Id,
                            X = row.X,
                            Y = row.Y,
                            Missed = 0,
                            LastSeenMs = now,
                            GoneSeen = false,
                            ReportState = inherited,
                        };
                    }
                }
            }
            return res;
        }

        int found = 0;
        if (scanned != null)
        {
            for (int i = 0; i < scanned.Count; i++)
            {
                var row = scanned[i];
                if (row != null && !string.IsNullOrEmpty(row.Key) && baseOf(row.X, row.Y) == s.Id) found++;
            }
        }

        bool rowsThere = ledgerRows > 0 || CountBaseStations(board, s.Id, baseOf) > 0;
        if (found == 0 && rowsThere && settled) s.ZeroReads++;
        else s.ZeroReads = 0;

        if (found == 0 && rowsThere && !(settled && s.ZeroReads >= AIBaseStock.ZeroReadsToTrust))
        {
            res.Unloaded = true;
            res.NoneFound = true;
            s.Stale = true;
            s.CheckedMs = now;
            s.Forced = false;
            var gk = new List<string>(board.Stations.Keys);
            gk.Sort(StringComparer.Ordinal);
            for (int i = 0; i < gk.Count; i++)
            {
                string k = gk[i];
                var bs = board.Stations[k];
                if (bs == null || baseOf(bs.X, bs.Y) != s.Id || !st.Rows.TryGetValue(k, out var m) || !m.GoneSeen) continue;
                if (tileMiss != null && !tileMiss(bs.X, bs.Y)) continue;
                if (++m.Missed >= AIBaseStock.MissedToRemove)
                {
                    board.MarkGone(k, now);
                    if (!board.Stations.ContainsKey(k)) { st.Rows.Remove(k); st.LastReportFreshKeys.Remove(k); res.Removed.Add(k); }
                }
                else res.Missed.Add(k);
            }
            return res;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (scanned != null)
        {
            for (int i = 0; i < scanned.Count; i++)
            {
                var row = scanned[i];
                if (row == null || string.IsNullOrEmpty(row.Key) || baseOf(row.X, row.Y) != s.Id) continue;
                if (!seen.Add(row.Key)) continue;
                res.ScannedN++;
                bool existed = board.Stations.ContainsKey(row.Key);
                var entry = row.Copy();
                if (entry.SeenMs <= 0) entry.SeenMs = now;
                board.PutBaseStationPresence(entry);
                if (board.Stations.ContainsKey(row.Key))
                {
                    if (!existed) res.Added.Add(row.Key);
                    var inherited = InheritReportState(board, st, row.Key, s.Id, row.X, row.Y);
                    st.Rows[row.Key] = new BaseStationRow
                    {
                        Key = row.Key,
                        BaseId = s.Id,
                        X = row.X,
                        Y = row.Y,
                        Missed = 0,
                        LastSeenMs = now,
                        GoneSeen = false,
                        ReportState = inherited,
                    };
                }
            }
        }

        var keys = new List<string>(board.Stations.Keys);
        keys.Sort(StringComparer.Ordinal);
        for (int i = 0; i < keys.Count; i++)
        {
            string k = keys[i];
            if (seen.Contains(k)) continue;
            var existing = board.Stations[k];
            if (existing == null || baseOf(existing.X, existing.Y) != s.Id) continue;
            if (tileMiss != null && !tileMiss(existing.X, existing.Y)) continue;
            if (!st.Rows.TryGetValue(k, out var m))
                st.Rows[k] = m = new BaseStationRow { Key = k, BaseId = s.Id, X = existing.X, Y = existing.Y, LastSeenMs = existing.SeenMs };
            m.BaseId = s.Id;
            m.X = existing.X;
            m.Y = existing.Y;
            if (++m.Missed >= AIBaseStock.MissedToRemove)
            {
                board.MarkGone(k, now);
                if (!board.Stations.ContainsKey(k)) { st.Rows.Remove(k); st.LastReportFreshKeys.Remove(k); res.Removed.Add(k); }
            }
            else res.Missed.Add(k);
        }

        var orphan = new List<string>();
        foreach (var kv in st.Rows)
            if (kv.Value.BaseId == s.Id && !board.Stations.ContainsKey(kv.Key)) orphan.Add(kv.Key);
        for (int i = 0; i < orphan.Count; i++) { st.Rows.Remove(orphan[i]); st.LastReportFreshKeys.Remove(orphan[i]); }

        s.Read = true;
        s.ReadMs = now;
        s.CheckedMs = now;
        s.Stale = false;
        s.Forced = false;
        return res;
    }

    public static List<string> Prune(ShareBoard board, BaseStationState st, Func<int, int, string> baseOf)
    {
        var dropped = new List<string>();
        if (board == null || st == null || baseOf == null) return dropped;
        var seenDropped = new HashSet<string>(StringComparer.Ordinal);

        var rowKeys = new List<string>(st.Rows.Keys);
        rowKeys.Sort(StringComparer.Ordinal);
        for (int i = 0; i < rowKeys.Count; i++)
        {
            string k = rowKeys[i];
            var m = st.Rows[k];
            if (!board.Stations.TryGetValue(k, out var bs) || bs == null)
            {
                st.Rows.Remove(k);
                st.LastReportFreshKeys.Remove(k);
                continue;
            }
            string id = baseOf(bs.X, bs.Y);
            if (id == null)
            {
                st.Rows.Remove(k);
                st.LastReportFreshKeys.Remove(k);
                if (string.IsNullOrEmpty(bs.SeenBy)) board.Stations.Remove(k);
                if (seenDropped.Add(k)) dropped.Add(k);
                continue;
            }
            if (id != m.BaseId)
            {
                m.BaseId = id;
                m.Missed = 0;
                st.Of(id);
            }
        }

        var boardKeys = new List<string>(board.Stations.Keys);
        boardKeys.Sort(StringComparer.Ordinal);
        for (int i = 0; i < boardKeys.Count; i++)
        {
            string k = boardKeys[i];
            var bs = board.Stations[k];
            if (bs == null || !string.IsNullOrEmpty(bs.SeenBy)) continue;
            if (baseOf(bs.X, bs.Y) == null)
            {
                board.Stations.Remove(k);
                st.Rows.Remove(k);
                st.LastReportFreshKeys.Remove(k);
                if (seenDropped.Add(k)) dropped.Add(k);
            }
        }

        foreach (var b in st.Bases.Values) b.Forced = true;
        dropped.Sort(StringComparer.Ordinal);
        return dropped;
    }

    public static bool GoneReread(BaseStationState st, string key, Func<int, int, string> baseOf)
        => GoneReread(st, key, baseOf, out _);

    public static bool GoneReread(BaseStationState st, string key, Func<int, int, string> baseOf, out string baseId)
    {
        baseId = null;
        if (st == null || baseOf == null || string.IsNullOrEmpty(key) || !key.StartsWith("station:", StringComparison.Ordinal) || !AIPlanCode.TileOf(key, out int x, out int y))
            return false;
        baseId = baseOf(x, y);
        if (baseId == null) return false;
        st.Of(baseId).Forced = true;
        if (!st.Rows.TryGetValue(key, out var row))
            st.Rows[key] = row = new BaseStationRow { Key = key, BaseId = baseId, X = x, Y = y };
        row.GoneSeen = true;
        return true;
    }

    public static List<string> BaseStationKeys(ShareBoard board, Func<int, int, string> baseOf)
    {
        var keys = new List<string>();
        if (board == null || baseOf == null) return keys;
        foreach (var s in board.Stations.Values)
            if (s != null && !s.Pot && baseOf(s.X, s.Y) != null) keys.Add(s.Key);
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    // Filters personal station memories by excluding base-gone records and builds the plan-lookup union with base board stations.
    public static void BuildReportStationViews(
        IReadOnlyList<(string Key, string Kind, int X, int Y, long SeenUnix)> personal,
        ShareBoard board,
        Func<int, int, string> baseOf,
        out List<(string Key, string Kind, int X, int Y, long SeenUnix)> livePersonal,
        out List<(string Key, string Kind, int X, int Y, long SeenUnix)> planUnion)
    {
        livePersonal = new List<(string, string, int, int, long)>();
        planUnion = new List<(string, string, int, int, long)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (personal != null)
        {
            for (int i = 0; i < personal.Count; i++)
            {
                var m = personal[i];
                if (board != null && baseOf != null && baseOf(m.X, m.Y) != null && board.IsGoneAfter(m.Key, m.SeenUnix * 1000L))
                    continue;
                livePersonal.Add(m);
                if (seen.Add(m.Key)) planUnion.Add(m);
            }
        }
        if (board != null && baseOf != null)
        {
            var boardList = new List<BoardStation>();
            foreach (var b in board.Stations.Values)
                if (b != null && !b.Pot && baseOf(b.X, b.Y) != null) boardList.Add(b);
            boardList.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            for (int i = 0; i < boardList.Count; i++)
            {
                var b = boardList[i];
                if (seen.Add(b.Key))
                    planUnion.Add((b.Key, b.Kind ?? "", b.X, b.Y, b.SeenMs / 1000L));
            }
        }
    }
}
