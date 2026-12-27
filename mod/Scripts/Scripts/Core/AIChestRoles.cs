// 기지 공용 상자 분류 정리 K4 (2026-11-15, work/2026-11/2026-11-15-상자분류정리/design.md 2-1 ~ 2-4 · 3-1 · 7-2 K4): the chest roles kept —
// pure rules on Core/AIChestSort.cs's ChestRoleTable. The game side (AIShare.ChestSort.cs) loads / saves the file and calls these only
// behind chestsort.on (AITestSwitches.ChestSortActive) and only for the main base (SortScope Full; an outpost has no roles: 2-4).
//   ChestRoleStore   2-1: one world's roles, by base id — AIPlayers/<world>/chest-roles.json (Write / Parse, ExpJson)
//   Sync             2-2 · 2-3: the base's table rows → the roles — only on a fresh table whose rows are all Live: the first roles once
//                    (Assign), then a new row (OnAdded, with the placing member's g when it was placed through the check) and a gone row
//                    (OnRemoved); a change of contents alone changes no role (2-3 '바뀌지 않는 때') but one: a chest that got its role as an
//                    overflow (넘침) or was made [안 씀] by the code is a spare again once empty (FreeEmpty). With the facility ledger (stands · kept): a
//                    gone row the ledger still has keeps its roles, a new row counts only once the ledger has it standing
//   Rename           a chest moved to another tile: its roles go with it
//   SetKeep / HostSet / Again   the host's /ai 상자 용도 뺌 · 정함 · 다시 (U2)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class ChestRoleStore
{
    public const string FileName = "chest-roles.json";
    public readonly Dictionary<string, ChestRoleTable> Bases = new Dictionary<string, ChestRoleTable>(StringComparer.Ordinal);
    public ChestRoleTable Get(string baseId) => baseId != null && Bases.TryGetValue(baseId, out var t) ? t : null;

    // {"v":1,"bases":{"<id>":{"assigned":true,"seen":["key",…],"chests":{"<key>":{"roles":{"1":1,"2":1},"keep":false,"by":"code","unix":0}}}}}
    // roles: group number → rank (1 = first, 2 … = the overflow chests); more than one group = a bundle (k < 6). No roles = spare.
    public string Write()
    {
        var sb = new StringBuilder("{\"v\":1,\"bases\":{");
        var ids = new List<string>(Bases.Keys); ids.Sort(StringComparer.Ordinal);
        for (int i = 0; i < ids.Count; i++)
        {
            var t = Bases[ids[i]]; if (t == null) continue;
            if (sb[sb.Length - 1] != '{') sb.Append(',');
            sb.Append(ExpJson.S(ids[i])).Append(":{\"assigned\":").Append(t.Assigned ? "true" : "false").Append(",\"seen\":[");
            var seen = new List<string>(t.Seen); seen.Sort(StringComparer.Ordinal);
            for (int j = 0; j < seen.Count; j++) { if (j > 0) sb.Append(','); sb.Append(ExpJson.S(seen[j])); }
            sb.Append("],\"chests\":{");
            var keys = new List<string>(t.Map.Keys); keys.Sort(StringComparer.Ordinal); bool first = true;
            foreach (var k in keys)
            {
                var r = t.Map[k]; if (r == null || r.Spare && !r.Keep) continue;   // a spare is the absence of roles
                if (!first) sb.Append(','); first = false;
                sb.Append(ExpJson.S(k)).Append(":{\"roles\":{"); bool fr = true;
                for (int g = 1; g <= ChestGroup.Count; g++) if (r.R[g] > 0) { if (!fr) sb.Append(','); fr = false; sb.Append('"').Append(g.ToString(CultureInfo.InvariantCulture)).Append("\":").Append(r.R[g].ToString(CultureInfo.InvariantCulture)); }
                sb.Append("},\"keep\":").Append(r.Keep ? "true" : "false").Append(r.Keep && r.Unused ? ",\"unused\":true" : "").Append(",\"by\":").Append(ExpJson.S(r.By ?? "")).Append(",\"unix\":").Append(r.Unix.ToString(CultureInfo.InvariantCulture)).Append('}');   // 안 쓰는 물건 정리 X3 (3-2 저장): "unused" only when marked
            }
            sb.Append("}}");
        }
        return sb.Append("}}").ToString();
    }
    // null: not this file's form (the caller keeps the file and does not save over it)
    public static ChestRoleStore Parse(string text)
    {
        var s = new ChestRoleStore();
        if (string.IsNullOrWhiteSpace(text)) return s;
        var d = ExpJson.Parse(text) as Dictionary<string, object>;
        if (d == null || ExpJson.GetI(d, "v") != 1) return null;
        // review-k34 B4: "bases" missing or not an object — another form: null (left unread, never saved over)
        var bases = ExpJson.GetO(d, "bases"); if (bases == null) return null;
        foreach (var kv in bases)
        {
            if (!(kv.Value is Dictionary<string, object> b)) return null;
            var t = new ChestRoleTable { Assigned = b.TryGetValue("assigned", out var a) && a is bool ab && ab };
            foreach (var k in ExpJson.GetSA(b, "seen")) t.Seen.Add(k);
            var chests = ExpJson.GetO(b, "chests");
            if (chests != null) foreach (var ckv in chests)
                {
                    if (!(ckv.Value is Dictionary<string, object> c)) return null;
                    var r = t.Of(ckv.Key);
                    var roles = ExpJson.GetO(c, "roles");
                    if (roles != null) foreach (var rk in roles)
                            if (int.TryParse(rk.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int g) && g >= 1 && g <= ChestGroup.Count && rk.Value is double rank && rank >= 1) r.R[g] = (int)rank;
                    r.Keep = c.TryGetValue("keep", out var kp) && kp is bool kb && kb;
                    r.Unused = r.Keep && c.TryGetValue("unused", out var un) && un is bool ub && ub;   // X3 (검수 B3): read whatever the switch — kept and written again
                    r.By = ExpJson.GetS(c, "by"); r.Unix = ExpJson.GetL(c, "unix");
                    t.Seen.Add(ckv.Key);
                }
            s.Bases[kv.Key] = t;
        }
        return s;
    }
}

public sealed class ChestRoleSyncResult
{
    public ChestRoleTable Table;                  // the roles now (may be a new object: Assign / OnAdded — always use this one, review-k12 C9)
    public bool Changed;                          // to be saved
    public bool Skipped;                          // the table was not fresh / not all Live: nothing done (17a · 검수 B5)
    public List<string> Log = new List<string>(); // "first k=18", "added chest:…@1,2 → [광물2]", "gone chest:…"
}

public static class AIChestRoles
{
    public const long PendingMs = 5L * 60 * 1000;   // a placed chest's g waits this long for its row (the table reads it within seconds)

    // 2-2 · 2-3: rows = the base's table rows; fresh = read and not stale; placedG(x, y) = the g a member's checked place left for that tile
    // (-1 none). Roles change only here, by host commands and by the check's spare take — never by contents, but for an emptied overflow or
    // code-made [안 씀] chest (FreeEmpty).
    // stands(key): the facility ledger has that chest standing; kept(key): it has it, standing or gone and not settled. Null: no ledger —
    // the rows alone decide
    public static ChestRoleSyncResult Sync(ChestRoleTable t, IList<SortChest> rows, bool fresh, Func<int, int, int> placedG, Func<string, int> groupOf, Func<string, int> stackOf, long unix, Func<string, bool> stands = null, Func<string, bool> kept = null)
    {
        var res = new ChestRoleSyncResult { Table = t };
        bool live = fresh && rows != null;
        if (live) foreach (var c in rows) if (c == null || !c.Live) { live = false; break; }
        if (!live) { res.Skipped = true; return res; }
        if (t == null || !t.Assigned)
        {
            var a = AIChestSort.Assign(rows, true, t, groupOf, stackOf, unix);
            if (a == null) { res.Skipped = true; return res; }
            Seen(a, rows); res.Table = a; res.Changed = true;
            res.Log.Add($"first k={rows.Count}: {Text(a, rows)}");
            return res;
        }
        var now = new HashSet<string>(StringComparer.Ordinal); foreach (var c in rows) now.Add(c.Key);
        var gone = new List<string>(); foreach (var k in t.Seen) if (!now.Contains(k)) gone.Add(k);
        foreach (var k in new List<string>(t.Map.Keys)) if (!now.Contains(k) && !gone.Contains(k)) gone.Add(k);
        gone.Sort(StringComparer.Ordinal);
        var held = new List<(string key, ChestRole role)>();   // gone from the table, still the ledger's: their roles stay
        if (kept != null) foreach (var k in gone) if (kept(k)) held.Add((k, t.Get(k)));
        gone.RemoveAll(k => held.Exists(h => h.key == k));
        if (stands != null) { var known = new List<SortChest>(); foreach (var c in rows) if (t.Seen.Contains(c.Key) || stands(c.Key)) known.Add(c); rows = known; }
        var ranks = held.Count > 0 && gone.Count > 0 ? RanksOf(t) : null;
        foreach (var k in gone) { string was = t.Label(k); t = AIChestSort.OnRemoved(t, rows, k, unix) ?? t; t.Seen.Remove(k); res.Changed = true; res.Log.Add($"gone {k} (was {was})"); }
        if (ranks != null) KeepOrder(t, ranks);
        var added = new List<SortChest>(); foreach (var c in rows) if (!t.Seen.Contains(c.Key)) added.Add(c);
        added.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        foreach (var c in added)
        {
            int g = placedG?.Invoke(c.X, c.Y) ?? -1;
            t = AIChestSort.OnAdded(t, rows, c.Key, g, groupOf, stackOf, unix) ?? t;
            t.Seen.Add(c.Key); res.Changed = true;
            res.Log.Add($"added {c.Key} → {t.Label(c.Key)}{(g >= 1 ? " (placed for " + ChestGroup.Short(g) + ")" : "")}");
        }
        Seen(t, rows);
        foreach (var h in held) { t.Seen.Add(h.key); if (h.role != null) t.Map[h.key] = h.role; }
        FreeEmpty(t, rows, unix, res);
        res.Table = t;
        return res;
    }
    // a chest that got its role because the others were full (넘침), or was made [안 씀] by the code, and holds nothing: a spare again. Only the chests
    // the latest read saw are looked at and counted. Never the last chest of a group (or of [안 씀]), nor one given its role within PendingMs (what it was given for may still be on its way). The later ones go first
    static void FreeEmpty(ChestRoleTable t, IList<SortChest> rows, long unix, ChestRoleSyncResult res)
    {
        var empty = new List<SortChest>();
        foreach (var c in rows)
        {
            var r = t.Get(c.Key);
            if (r == null || !c.Fresh || !c.Empty || unix - r.Unix < PendingMs / 1000) continue;
            if (t.IsUnused(c.Key) ? r.By == "code" : !r.Keep && !r.Spare && r.By == "넘침") empty.Add(c);
        }
        int Rank(SortChest c) { var r = t.Get(c.Key); return r.Keep ? 0 : r.R[r.First]; }
        empty.Sort((a, b) => { int d = Rank(b).CompareTo(Rank(a)); return d != 0 ? d : string.CompareOrdinal(b.Key, a.Key); });
        bool Another(string key, Func<string, bool> same) { foreach (var o in rows) if (o.Fresh && o.Key != key && same(o.Key)) return true; return false; }
        foreach (var c in empty)
        {
            var r = t.Get(c.Key); string was = t.Label(c.Key); bool stays = false;
            if (r.Keep) stays = !Another(c.Key, t.IsUnused);
            else for (int g = 1; g <= ChestGroup.Count; g++) { int gg = g; if (r.R[g] > 0 && !Another(c.Key, k => !t.Keep(k) && t.Rank(k, gg) > 0)) stays = true; }
            if (stays) continue;
            t.Map.Remove(c.Key);
            for (int g = 1; g <= ChestGroup.Count; g++) if (r.R[g] > 0) Pack(t, g);
            res.Changed = true; res.Log.Add($"emptied {c.Key} (was {was}) → 여분");
        }
    }
    /// <summary>The chest of key from stands on another tile now (key to): its roles and its being seen go with it. False: nothing to
    /// change, or a chest with roles of its own is there already.</summary>
    public static bool Rename(ChestRoleTable t, string from, string to)
    {
        if (t == null || !t.Assigned || string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || from == to) return false;
        var role = t.Get(from); var there = t.Get(to);
        if (role == null && !t.Seen.Contains(from) || there != null && (there.Keep || !there.Spare)) return false;
        t.Map.Remove(from); t.Seen.Remove(from);
        if (role != null) t.Map[to] = role;
        t.Seen.Add(to);
        return true;
    }
    static Dictionary<string, int[]> RanksOf(ChestRoleTable t)
    {
        var d = new Dictionary<string, int[]>(StringComparer.Ordinal);
        foreach (var kv in t.Map) d[kv.Key] = (int[])kv.Value.R.Clone();
        return d;
    }
    // each group's ranks 1, 2 … in the order they had before (was), a chest new to the group last: OnRemoved ranks the table's rows alone,
    // the chests held for the ledger are ranked with them
    static void KeepOrder(ChestRoleTable t, Dictionary<string, int[]> was)
    {
        for (int g = 1; g <= ChestGroup.Count; g++)
        {
            int Was(string key) => was.TryGetValue(key, out var r) && r[g] > 0 ? r[g] : int.MaxValue;
            var same = new List<string>();
            foreach (var kv in t.Map) if (!kv.Value.Keep && kv.Value.R[g] > 0) same.Add(kv.Key);
            same.Sort((a, b) => { int d = Was(a).CompareTo(Was(b)); return d != 0 ? d : string.CompareOrdinal(a, b); });
            for (int i = 0; i < same.Count; i++) t.Map[same[i]].R[g] = i + 1;
        }
    }
    static void Seen(ChestRoleTable t, IList<SortChest> rows) { t.Seen.Clear(); foreach (var c in rows) if (c != null) t.Seen.Add(c.Key); }

    // U2 · /ai 상자 용도 뺌 x,y: left out of the sorting — its roles go as when the chest goes (OnRemoved's moves), then it stays a keep
    // chest (never chosen, not counted). keep false: back as a spare.
    public static ChestRoleTable SetKeep(ChestRoleTable t, IList<SortChest> rows, string key, bool keep, long unix)
    {
        if (t == null || key == null) return t;
        if (keep)
        {
            if (t.Keep(key))
            {
                var k = t.Get(key);
                if (k.Unused) { k.Unused = false; k.By = "호스트"; k.Unix = unix; }   // the host takes a [안 씀] chest out of the sorting: a plain [뺌]
                return t;
            }
            t = AIChestSort.OnRemoved(t, rows, key, unix) ?? t;
            var r = t.Of(key); for (int g = 1; g <= ChestGroup.Count; g++) r.R[g] = 0; r.Keep = true; r.By = "호스트"; r.Unix = unix;
        }
        else { var r = t.Get(key); if (r == null || !r.Keep) return t; r.Keep = false; r.Unused = false; r.By = "호스트"; r.Unix = unix; }   // X3 (검수 B2): 뺌 풀기 on [안 씀] lifts Unused too
        t.Seen.Add(key);
        return t;
    }
    // 안 쓰는 물건 정리 X3 (design 3-2 · 3-3): /ai 상자 용도 안씀 x,y [풀기] — a [안 씀] chest (a keep chest marked Unused: its roles go as 뺌's;
    // a [뺌] chest becomes [안 씀]); 풀기: back as a spare. By "호스트" (X7a's code pick: by "code")
    public static ChestRoleTable SetUnused(ChestRoleTable t, IList<SortChest> rows, string key, bool on, long unix, string by = "호스트")
    {
        if (t == null || key == null) return t;
        if (!on) { var g = t.Get(key); return g == null || !g.Unused ? t : SetKeep(t, rows, key, false, unix); }
        if (!t.Keep(key)) t = SetKeep(t, rows, key, true, unix);
        var r = t.Of(key); r.Keep = true; r.Unused = true; r.By = by; r.Unix = unix;
        t.Seen.Add(key);
        return t;
    }
    // 실기 live-result C3 (2026-11-16; 2-3 says where a gone chest's roles go, not what a base with none left does when a chest comes back):
    // the table is made but has no role, and at least 2 chests are not left out → 2-2 again on them (the keep marks kept). Else t as it is
    public static ChestRoleTable Revive(ChestRoleTable t, IList<SortChest> rows, bool fresh, Func<string, int> groupOf, Func<string, int> stackOf, long unix)
    {
        if (t == null || !t.Assigned || t.Roled || rows == null) return t;
        int n = 0; foreach (var c in rows) if (c != null && !t.Keep(c.Key)) n++;
        if (n < 2) return t;
        var a = AIChestSort.Assign(rows, fresh, t, groupOf, stackOf, unix);
        if (a == null || !a.Roled) return t;
        Seen(a, rows);
        return a;
    }
    // /ai 상자 용도 정함 x,y <용도>: this chest is g's first chest (the others of g move one down), its other roles and keep go
    public static ChestRoleTable HostSet(ChestRoleTable t, string key, int g, long unix)
    {
        if (t == null || key == null || g < 1 || g > ChestGroup.Count) return t;
        foreach (var kv in t.Map) if (kv.Key != key && kv.Value.R[g] > 0) kv.Value.R[g]++;
        var r = t.Of(key);
        var was = new List<int>(); for (int i = 1; i <= ChestGroup.Count; i++) if (i != g && r.R[i] > 0) was.Add(i);   // review-k34 M3: the roles it leaves
        for (int i = 1; i <= ChestGroup.Count; i++) r.R[i] = 0;
        r.R[g] = 1; r.Keep = false; r.Unused = false; r.By = "호스트"; r.Unix = unix;   // X3: a role set lifts [안 씀] too
        // ranks of g packed again from 1 (no hole where the chest was before); review-k34 M3 (K6, the report shows the ranks): the groups
        // this chest left are packed too — its [광물] gone, [광물2] becomes [광물]
        Pack(t, g); foreach (int h in was) Pack(t, h);
        t.Seen.Add(key);
        t.Assigned = true;
        return t;
    }
    static void Pack(ChestRoleTable t, int g)
    {
        var same = new List<KeyValuePair<string, ChestRole>>(); foreach (var kv in t.Map) if (kv.Value.R[g] > 0) same.Add(kv);
        same.Sort((a, b) => { int d = a.Value.R[g].CompareTo(b.Value.R[g]); return d != 0 ? d : string.CompareOrdinal(a.Key, b.Key); });
        for (int i = 0; i < same.Count; i++) same[i].Value.R[g] = i + 1;
    }
    // /ai 상자 용도 다시: the first roles again from the contents now (2-2), the keep marks kept; null: the table is not fresh / Live
    public static ChestRoleTable Again(ChestRoleTable t, IList<SortChest> rows, bool fresh, Func<string, int> groupOf, Func<string, int> stackOf, long unix)
    {
        var a = AIChestSort.Assign(rows, fresh, t, groupOf, stackOf, unix);
        if (a == null) return null;
        Seen(a, rows);
        return a;
    }

    // the roles in one line for the log and /ai 상자 용도: "[광물] 2,-2 · [광물2] 5,1 · [뺌] 0,3 · 여분 7"
    public static string Text(ChestRoleTable t, IList<SortChest> rows)
    {
        if (t == null) return "용도 없음";
        var parts = new List<string>(); int spare = 0;
        var l = new List<SortChest>(rows ?? new List<SortChest>()); l.Sort((a, b) => string.CompareOrdinal(t.Label(a.Key), t.Label(b.Key)) != 0 ? string.CompareOrdinal(t.Label(a.Key), t.Label(b.Key)) : string.CompareOrdinal(a.Key, b.Key));
        foreach (var c in l) { string lab = t.Label(c.Key); if (lab == "여분") { spare++; continue; } parts.Add($"{lab} {c.X},{c.Y}"); }
        if (!t.Roled && parts.Count == 0) return spare > 0 ? $"용도 없음(상자 {spare}개, 정리 안 함)" : "상자 없음";
        if (spare > 0) parts.Add($"여분 {spare}");
        return string.Join(" · ", parts);
    }
    // the group a host word names: 광물 / 블록 / 재료 / 음식 / 장비 / 설치물 (설치) or the group number; 0: none
    public static int GroupOfWord(string w)
    {
        if (string.IsNullOrEmpty(w)) return 0;
        w = w.Trim('[', ']', ' ');
        for (int g = 1; g <= ChestGroup.Count; g++) if (w == ChestGroup.Name(g) || w == ChestGroup.Short(g)) return g;
        return int.TryParse(w, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= ChestGroup.Count ? n : 0;
    }
}
