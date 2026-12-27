// AIDownLoss — what a down took from the bag and where it went (실기 D9, 2026-11-09). Unity-free: AIVitals (AICombat.cs)
// fills it, AIPlanReport puts it in every report as "lost_on_down" while it lasts; facts only, the upper LLM decides.
//
// Game rule (SpawnGraveForDeadPlayerSystem, Pug.Other, installed 2026-11-03 build): when a player's health reaches 0 a
// PlayerGrave entity is made at the player's position (rounded to 1/16), claimed by that player (ClaimedByPlayerGuidCD);
// outside casual mode the inventory from slot 10 (hardcore: slot 0) to the end is moved into it, so the hotbar 0-9
// stays. Only the owner gets it back: a swing that hits its own grave moves everything into the bag from slot 10 and
// destroys the grave (EntityUtility.PickupGrave). The grave never unloads (DontUnloadCD); no code that removes it with
// time was found.
using System;
using System.Collections.Generic;
using System.Text;

public sealed class DownLoss
{
    public int Down;                 // AIVitals.Downs of that down
    public string Key;               // the down event's key in the experience record, "<session>.<event id>" (null: not written)
    public float At;                 // when it happened (realtime seconds)
    public long Unix;                // wall-clock UTC seconds shared with BuildDown
    public int X, Z;                 // where the member fell (tile)
    public Dictionary<string, int> Items = new Dictionary<string, int>();   // the bag before minus the bag after standing up
    public bool BagUnknown;          // gravegone2: no bag sample alive before the down (Items {} says nothing) — HoldsSomething
    public bool GraveFound;          // a grave of this member was found for this down
    public int GraveX, GraveZ;       // its tile
    public float GraveSeen = -1f;    // the last time it was in view (-1: not seen since the down)
    public bool Gone;                // it was in view range and no longer there (picked up, or gone)
    public float GoneAt = -1f;
    // 무덤 회수 되풀이 (2026-11-16 user decision via dev-1b): downs while the goal was recover_grave for this grave (on the
    // way or swinging), whatever the enemy, across goal changes; the host's "무덤" sets it back to 0. Lives with the record
    // (the records are this connection's; nothing of lost_on_down is saved).
    public int RecoverDowns;
    public List<string> RecoverBy = new List<string>();
    // 무덤 회수 착각 ③ (사용자 결정 2026-11-23): what this member's opening of the grave brought back of Items and what did not
    // (AIGraveRules.Recovered / Missing, after the grave skill's pickup wait); null while not opened by it.
    public Dictionary<string, int> Recovered, Missing;
    // 가방 꽉 참 (2026-11-23): the grave's tile when missing items could not come in for a full bag (one sort done) — they lie
    // on the ground near it (dropped at the opening); null otherwise
    public string MissingFullNear;
    public string MissingWhy;
    public Dictionary<string, Dictionary<string, int>> PickedBy;
}

public static class AIDownLossRules
{
    public const int Keep = 5;               // entries kept (the oldest goes)
    public const float GoneShownFor = 120f;  // a gone grave is still reported this long, then dropped
    // 사용자 결정 (2026-11-23): the code does not go back for what a full bag left on the ground — the upper LLM decides, so a
    // gone grave whose missing items lie on the ground (missing_on_ground_near) stays in the report this long instead. Live
    // c4787e5b: the items lay unchanged near the grave at 152 s and 297 s (no despawn seen); the 120 s rule dropped the
    // record after 3 reports (#11–#13, the answers storing / salvaging to free the bag) before any decision about the ground.
    // 600 s = about twice the time seen on the ground, a bound so a stale fact goes in the end.
    public const float GroundShownFor = 600f;
    public const float PickedShownFor = 300f;

    public static bool HasPickedBy(DownLoss l) => l != null && l.PickedBy != null && l.PickedBy.Count > 0;

    // Computes items still lying on the ground after subtracting items picked up by others.
    public static Dictionary<string, int> RemainingOnGround(DownLoss l)
    {
        var rem = new Dictionary<string, int>(StringComparer.Ordinal);
        if (l == null || l.MissingFullNear == null || l.Missing == null || l.Missing.Count == 0) return rem;
        Dictionary<string, int> pickedAll = null;
        if (l.PickedBy != null)
        {
            foreach (var by in l.PickedBy.Values)
            {
                if (by == null) continue;
                foreach (var pkv in by)
                {
                    if (pkv.Value <= 0) continue;
                    if (pickedAll == null) pickedAll = new Dictionary<string, int>(StringComparer.Ordinal);
                    pickedAll[pkv.Key] = (pickedAll.ContainsKey(pkv.Key) ? pickedAll[pkv.Key] : 0) + pkv.Value;
                }
            }
        }
        foreach (var kv in l.Missing)
        {
            if (kv.Value <= 0) continue;
            int picked = pickedAll != null && pickedAll.ContainsKey(kv.Key) ? pickedAll[kv.Key] : 0;
            int left = kv.Value - picked;
            if (left > 0) rem[kv.Key] = left;
        }
        return rem;
    }

    public static bool GroundLeft(DownLoss l) => l != null && l.MissingFullNear != null && RemainingOnGround(l).Count > 0;

    public static void NotePickedBy(DownLoss l, string pickerName, IDictionary<string, int> items)
    {
        if (l == null || string.IsNullOrEmpty(pickerName) || items == null) return;
        foreach (var kv in items)
        {
            if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
            if (l.PickedBy == null) l.PickedBy = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            if (!l.PickedBy.TryGetValue(pickerName, out var map))
                l.PickedBy[pickerName] = map = new Dictionary<string, int>(StringComparer.Ordinal);
            map.TryGetValue(kv.Key, out int prev);
            map[kv.Key] = prev + kv.Value;
        }
    }

    // Settles items returned from a picker across down records (oldest first).
    public static Dictionary<string, int> ReturnFromPicker(IList<DownLoss> list, string pickerName, string itemId, int count)
    {
        var settled = new Dictionary<string, int>(StringComparer.Ordinal);
        if (list == null || string.IsNullOrEmpty(pickerName) || string.IsNullOrEmpty(itemId) || count <= 0) return settled;
        int left = count;
        for (int i = 0; i < list.Count && left > 0; i++)
        {
            var l = list[i];
            if (l?.PickedBy == null || !l.PickedBy.TryGetValue(pickerName, out var by) || !by.TryGetValue(itemId, out int held) || held <= 0)
                continue;
            int take = Math.Min(left, held);
            left -= take;
            int remHeld = held - take;
            if (remHeld <= 0) by.Remove(itemId);
            else by[itemId] = remHeld;
            if (by.Count == 0) l.PickedBy.Remove(pickerName);
            if (l.PickedBy.Count == 0) l.PickedBy = null;
            if (l.Missing != null && l.Missing.TryGetValue(itemId, out int miss) && miss > 0)
            {
                int rm = Math.Min(take, miss);
                l.Missing[itemId] = miss - rm;
                if (l.Missing[itemId] <= 0) l.Missing.Remove(itemId);
                if (l.Recovered != null)
                    l.Recovered[itemId] = (l.Recovered.TryGetValue(itemId, out int r) ? r : 0) + rm;
                if (l.Missing.Count == 0) { l.MissingFullNear = null; l.MissingWhy = null; }
            }
            settled.TryGetValue(itemId, out int cur);
            settled[itemId] = cur + take;
        }
        return settled;
    }

    // What the bag lost: every item whose count went down (before - after > 0).
    public static Dictionary<string, int> Lost(IDictionary<string, int> before, IDictionary<string, int> after)
    {
        var d = new Dictionary<string, int>();
        if (before == null) return d;
        foreach (var kv in before)
        {
            int now = after != null && after.TryGetValue(kv.Key, out int a) ? a : 0;
            if (kv.Value > now) d[kv.Key] = kv.Value - now;
        }
        return d;
    }

    public static void Add(List<DownLoss> list, DownLoss l)
    {
        if (l == null || (l.Items.Count == 0 && !l.GraveFound)) return;
        list.Add(l);
        // gravegone2: an empty record (nothing lost: !HoldsSomething) without recovery downs goes first — empty downs after
        // the host's 무덤 (Lift: recovery downs 0) pushed an unopened record out, and its help request closed as grave_gone.
        // An empty record with recovery downs is left to the loop below (L8 keeps the place's count; re-review 2).
        // (HoldsSomething: the same rule as the recovery, AIGraveRules.LostKnown; the loop below also keeps GroundLeft records.)
        while (list.Count > Keep)
        {
            int empty = list.FindIndex(x => x != l && !HoldsSomething(x) && x.RecoverDowns == 0);
            if (empty < 0) break;
            list.RemoveAt(empty);
        }
        // 무덤 회수 되풀이: the oldest goes, but a grave with recovery downs stays while another can go (L8: 9 downs near one
        // grave pushed the grave's own record out after five)
        while (list.Count > Keep)
        {
            int drop = list.FindIndex(x => x != l && x.RecoverDowns == 0 && !GroundLeft(x));   // 2026-11-23: items left on the ground stay too
            if (drop < 0) drop = list.FindIndex(x => x != l && x.RecoverDowns == 0);
            list.RemoveAt(drop >= 0 ? drop : 0);
        }
    }

    // gravegone2: what a grave holds by its record. The game's grave item (the grave object picked up from the ground and
    // lost again at a down) is no belonging: a record of it alone is empty. One rule with the recovery (merge 2026-11-23):
    // AIGraveRules.LostKnown judges the items; a record without a bag sample (BagUnknown) holds something (not known —
    // keeps a request, never pushed out as empty) and its items are "not known" to the recovery (KnownItems null).
    public const string GraveItem = AIGraveRules.GraveItem;
    public static bool HoldsSomething(DownLoss l) => l != null && (l.BagUnknown || AIGraveRules.LostKnown(l.Items));
    public static Dictionary<string, int> KnownItems(DownLoss l) => l == null || l.BagUnknown ? null : l.Items;

    // ------------------------------------------------------------------ 무덤 회수 되풀이 (2026-11-16)
    public const int RecoverWarn = 2;    // from this many the report says it (사용자 결정 '가')
    public const int RecoverHelp = 3;    // from this many the brief says: not back as it is (gear up, other work, or ask the host: AIGraveAsk) — (라) 2026-11-16
    public const float SameGrave = 3f;   // = AIGraveRules.SameGraveTiles (a grave within this of a tile is that tile's grave)

    // 무덤 짝짓기 (무덤회수실기 c4787e5b 결함 4, 2026-11-23): the grave of a down. The game makes a grave at every down (an
    // empty one too) and graves left from earlier downs lie on the same tile; the nearest one within DownGraveNear took an
    // earlier grave at distance 0 (805: the record of down #1 went "gone" when an earlier empty grave was opened, its own
    // grave was opened later with "no down record"). A grave of this member appears only at its own down, so this down's
    // grave is one that was not there at the last sample alive (before: the own graves then, null when never read: the
    // nearest as before), not bound to another record (tracked), the nearest to where it fell. own: every own grave in the
    // order read (id, distance from where it fell); testEarlier: the TEST ONLY arena return's graves from before the down
    // (AITestControl.EarlierGrave; null without the test). Returns the index in own, -1: none. earlier: own graves within
    // DownGraveNear that were there alive (skipped, for the log).
    public const float DownGraveNear = 3f;
    public static int DownGrave(IList<(long id, float dist)> own, ICollection<long> before, ICollection<long> tracked, ICollection<long> testEarlier, out int earlier)
    {
        int best = -1; float bd = DownGraveNear; earlier = 0;
        for (int i = 0; own != null && i < own.Count; i++)
        {
            if (testEarlier != null && testEarlier.Contains(own[i].id)) continue;
            if (before != null && before.Contains(own[i].id)) { if (own[i].dist < DownGraveNear) earlier++; continue; }
            if (tracked != null && tracked.Contains(own[i].id)) continue;
            if (!(own[i].dist < bd)) continue;
            bd = own[i].dist; best = i;
        }
        return best;
    }

    // The grave entity's id as DownGrave takes it (index and version: an index used again is another grave).
    public static long GraveId(int index, int version) => ((long)index << 32) | (uint)version;

    static bool Near(DownLoss l, int x, int z) => l.GraveFound && !l.Gone
        && Math.Sqrt((double)(l.GraveX - x) * (l.GraveX - x) + (double)(l.GraveZ - z) * (l.GraveZ - z)) <= SameGrave;

    // A down while the recover_grave step was going to the grave at (tx,tz): counted on the nearest record still there
    // within SameGrave of it. The record counted, or null (no such record).
    public static DownLoss CountRecoverDown(IList<DownLoss> list, int tx, int tz, string by)
    {
        DownLoss best = null; double bd = double.MaxValue;
        for (int i = 0; list != null && i < list.Count; i++)
        {
            var l = list[i]; if (!Near(l, tx, tz)) continue;
            double d = Math.Sqrt((double)(l.GraveX - tx) * (l.GraveX - tx) + (double)(l.GraveZ - tz) * (l.GraveZ - tz));
            if (d < bd) { bd = d; best = l; }
        }
        if (best == null) return null;
        best.RecoverDowns++;
        best.RecoverBy.Add(string.IsNullOrEmpty(by) ? "원인 모름" : by);
        while (best.RecoverBy.Count > 8) best.RecoverBy.RemoveAt(0);
        return best;
    }

    // The recovery downs at a grave tile (review-grave must-1, 2026-11-16 HEAD): the SUM over the records still there within
    // SameGrave (downs beside the grave leave new graves next to it, and a re-plan without where goes to the newest one, so
    // the count can split between them; the place is the same). by: their causes together.
    public static int RecoverSum(IList<DownLoss> list, int x, int z, List<string> by = null)
    {
        int n = 0;
        for (int i = 0; list != null && i < list.Count; i++)
            if (Near(list[i], x, z)) { n += list[i].RecoverDowns; by?.AddRange(list[i].RecoverBy); }
        return n;
    }

    // The host's "무덤" without where (review-grave check, 2026-11-16 HEAD): the latest grave still there whose place has
    // RecoverHelp recovery downs or more ((라) review fix: was RecoverBlock — a 3–5 grave the member asked help for was
    // skipped), as a where (tile:x,y), or null (none: the latest grave, as before).
    public static string LatestBlockedWhere(IList<DownLoss> list)
    {
        for (int i = list == null ? -1 : list.Count - 1; i >= 0; i--)
        {
            var l = list[i];
            if (l.GraveFound && !l.Gone && RecoverSum(list, l.GraveX, l.GraveZ) >= RecoverHelp) return AIPlaces.TileId(l.GraveX, l.GraveZ);
        }
        return null;
    }

    // The causes as said: "MushroomBrute 3, Caveling 1" (most first, then by name).
    public static string CausesText(IEnumerable<string> by)
    {
        var n = new Dictionary<string, int>();
        if (by != null) foreach (var b in by) n[b] = n.TryGetValue(b, out int c) ? c + 1 : 1;
        var keys = new List<string>(n.Keys);
        keys.Sort((a, b) => n[b] != n[a] ? n[b].CompareTo(n[a]) : string.CompareOrdinal(a, b));
        return string.Join(", ", keys.ConvertAll(k => $"{k} {n[k]}"));
    }

    // The fact line ("" under RecoverWarn): count and causes only. n: the place's sum.
    public static string RecoverNote(int n, IEnumerable<string> by)
    {
        if (n < RecoverWarn) return "";
        return $"이 무덤을 열려다 {n}번 쓰러짐({CausesText(by)})";
    }

    // (라): the latest grave still there whose place has RecoverHelp recovery downs or more (the grave a help request is
    // about), or null.
    public static DownLoss LatestHelpGrave(IList<DownLoss> list)
    {
        for (int i = list == null ? -1 : list.Count - 1; i >= 0; i--)
        {
            var l = list[i];
            if (l.GraveFound && !l.Gone && RecoverSum(list, l.GraveX, l.GraveZ) >= RecoverHelp) return l;
        }
        return null;
    }

    // One record alone (a gone grave says nothing: review-grave nice, 2026-11-16 HEAD).
    public static string RecoverNote(DownLoss l) => l == null || l.Gone ? "" : RecoverNote(l.RecoverDowns, l.RecoverBy);

    // A record in its list: the place's sum (the grave and the new graves beside it), nothing for a gone grave.
    public static string RecoverNote(IList<DownLoss> list, DownLoss l, out int n)
    {
        n = 0;
        if (l == null || !l.GraveFound || l.Gone) return "";
        var by = new List<string>();
        n = RecoverSum(list, l.GraveX, l.GraveZ, by);
        return RecoverNote(n, by);
    }

    // The host's "무덤": every record still there within SameGrave of (x,z) back to 0. How many were set back.
    public static int Lift(IList<DownLoss> list, int x, int z)
    {
        int n = 0;
        for (int i = 0; list != null && i < list.Count; i++)
            if (Near(list[i], x, z) && list[i].RecoverDowns > 0) { list[i].RecoverDowns = 0; list[i].RecoverBy.Clear(); n++; }
        return n;
    }

    // Drops the gone graves reported long enough.
    public static void Prune(List<DownLoss> list, float now)
        => list.RemoveAll(l => l.Gone && now - l.GoneAt > (GroundLeft(l) ? GroundShownFor : HasPickedBy(l) ? PickedShownFor : GoneShownFor));

    static string PickedByJson(Dictionary<string, Dictionary<string, int>> pickedBy, Func<string, string> esc)
    {
        var sb = new StringBuilder("[");
        var names = new List<string>(pickedBy.Keys); names.Sort(StringComparer.Ordinal);
        bool any = false;
        for (int i = 0; i < names.Count; i++)
        {
            var who = names[i];
            var map = pickedBy[who];
            if (map == null || map.Count == 0) continue;
            if (any) sb.Append(',');
            any = true;
            sb.Append($"{{\"who\":\"{esc(who)}\",\"items\":{Counts(map, esc)}}}");
        }
        return sb.Append(']').ToString();
    }

    static string PickedByJson(IReadOnlyList<(string Who, IReadOnlyDictionary<string, int> Items)> pickedBy, Func<string, string> esc)
    {
        var sb = new StringBuilder("[");
        bool any = false;
        for (int i = 0; i < pickedBy.Count; i++)
        {
            var entry = pickedBy[i];
            if (entry.Items == null || entry.Items.Count == 0) continue;
            if (any) sb.Append(',');
            any = true;
            sb.Append($"{{\"who\":\"{esc(entry.Who)}\",\"items\":{CountsReadOnly(entry.Items, esc)}}}");
        }
        return sb.Append(']').ToString();
    }

    // The report's "lost_on_down": [] when nothing is owed. fell_at and grave.at are place identifiers (tile:x,y,
    // AIPlaces.TileId; 검수 작은 것 7), so they can be given as recover_grave's / goto's where as they are.
    public static string Json(IList<DownLoss> list, float now, Func<string, string> esc)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; list != null && i < list.Count; i++)
        {
            var l = list[i];
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"down\":{l.Down},\"ago_s\":{(int)(now - l.At)},\"fell_at\":\"{AIPlaces.TileId(l.X, l.Z)}\",\"items\":{{");
            var keys = new List<string>(l.Items.Keys); keys.Sort(StringComparer.Ordinal);
            for (int k = 0; k < keys.Count; k++) { if (k > 0) sb.Append(','); sb.Append($"\"{esc(keys[k])}\":{l.Items[keys[k]]}"); }
            sb.Append("},");
            if (l.Recovered != null) sb.Append($"\"recovered\":{Counts(l.Recovered, esc)},\"missing\":{Counts(l.Missing, esc)},");
            if (l.Recovered != null) sb.Append($"\"recovery\":\"{esc(RecoveryText(l))}\",");
            if (l.Recovered != null && GroundLeft(l)) sb.Append($"\"missing_why\":\"{esc(l.MissingWhy ?? AIGraveRules.BagFullWhy)}\",\"missing_on_ground_near\":\"{esc(l.MissingFullNear)}\",");
            if (HasPickedBy(l)) sb.Append($"\"picked_by\":{PickedByJson(l.PickedBy, esc)},");
            if (!l.GraveFound) sb.Append("\"grave\":null");
            else
            {
                string seen = l.GraveSeen < 0f ? "null" : ((int)(now - l.GraveSeen)).ToString();
                string state = l.Gone ? "없어짐(그 자리에서 더는 보이지 않음)" : "남아 있음(마지막으로 본 때 기준)";
                string note = RecoverNote(list, l, out int rn);
                string rec = note == "" ? "" : $",\"recover_downs\":{rn},\"recover_note\":\"{esc(note)}\"";
                sb.Append($"\"grave\":{{\"at\":\"{AIPlaces.TileId(l.GraveX, l.GraveZ)}\",\"seen_ago_s\":{seen},\"state\":\"{esc(state)}\"{rec}}}");
            }
            sb.Append('}');
        }
        return sb.Append(']').ToString();
    }

    public static string Json(IReadOnlyList<DownLossFact> list, float now, Func<string, string> esc)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; list != null && i < list.Count; i++)
        {
            var l = list[i];
            if (l == null) continue;
            if (sb.Length > 1) sb.Append(',');
            sb.Append($"{{\"down\":{l.Down},\"ago_s\":{l.AgoSeconds},\"fell_at\":\"{AIPlaces.TileId(l.FellX, l.FellZ)}\",\"items\":{CountsReadOnly(l.Items, esc)},");
            if (l.HasRecovery)
            {
                sb.Append($"\"recovered\":{CountsReadOnly(l.Recovered, esc)},\"missing\":{CountsReadOnly(l.Missing, esc)},");
                sb.Append($"\"recovery\":\"{esc(RecoveryText(l))}\",");
                if (l.HasMissingFullNear)
                    sb.Append($"\"missing_why\":\"{esc(l.MissingWhy ?? AIGraveRules.BagFullWhy)}\",\"missing_on_ground_near\":\"{esc(l.MissingFullNear)}\",");
            }
            if (l.PickedBy != null && l.PickedBy.Count > 0)
                sb.Append($"\"picked_by\":{PickedByJson(l.PickedBy, esc)},");
            if (!l.GraveFound) sb.Append("\"grave\":null");
            else
            {
                string seen = l.GraveSeen < 0f ? "null" : ((int)(now - l.GraveSeen)).ToString();
                string state = l.GraveGone ? "없어짐(그 자리에서 더는 보이지 않음)" : "남아 있음(마지막으로 본 때 기준)";
                string note = l.GraveGone ? "" : RecoverNote(l.RecoverDowns, l.RecoverBy);
                string rec = note == "" ? "" : $",\"recover_downs\":{l.RecoverDowns},\"recover_note\":\"{esc(note)}\"";
                sb.Append($"\"grave\":{{\"at\":\"{AIPlaces.TileId(l.GraveX, l.GraveZ)}\",\"seen_ago_s\":{seen},\"state\":\"{esc(state)}\"{rec}}}");
            }
            sb.Append('}');
        }
        return sb.Append(']').ToString();
    }

    static string CountsReadOnly(IReadOnlyDictionary<string, int> d, Func<string, string> esc)
    {
        var sb = new StringBuilder("{");
        if (d != null)
        {
            var keys = new List<string>(d.Keys); keys.Sort(StringComparer.Ordinal);
            for (int k = 0; k < keys.Count; k++) { if (k > 0) sb.Append(','); sb.Append($"\"{esc(keys[k])}\":{d[keys[k]]}"); }
        }
        return sb.Append('}').ToString();
    }

    static string CountTextReadOnly(IReadOnlyDictionary<string, int> d)
    {
        if (d == null || d.Count == 0) return "없음";
        var keys = new List<string>(d.Keys); keys.Sort(StringComparer.Ordinal);
        return string.Join(", ", keys.ConvertAll(k => $"{k} {d[k]}"));
    }

    public static string RecoveryText(DownLossFact l)
    {
        if (l == null || !l.HasRecovery) return "";
        if (l.Missing == null || l.Missing.Count == 0) return "다 돌아옴";
        string tail = l.HasMissingFullNear ? $"(바닥 {l.MissingFullNear} 근처)" : "";
        if (l.Recovered == null || l.Recovered.Count == 0) return $"하나도 못 들어옴 — 못 들어온 것: {CountTextReadOnly(l.Missing)}{tail}";
        return $"일부만 돌아옴 — 다 회수 아님, 못 들어온 것: {CountTextReadOnly(l.Missing)}{tail}";
    }

    static string Counts(IDictionary<string, int> d, Func<string, string> esc)
    {
        var sb = new StringBuilder("{");
        if (d != null)
        {
            var keys = new List<string>(d.Keys); keys.Sort(StringComparer.Ordinal);
            for (int k = 0; k < keys.Count; k++) { if (k > 0) sb.Append(','); sb.Append($"\"{esc(keys[k])}\":{d[keys[k]]}"); }
        }
        return sb.Append('}').ToString();
    }

    // ③: the record of the grave just opened takes what came back and what did not.
    public static void NoteOpened(DownLoss l, IDictionary<string, int> recovered, IDictionary<string, int> missing, string fullNear = null, string why = null)
    {
        if (l == null) return;
        l.Recovered = new Dictionary<string, int>(recovered ?? new Dictionary<string, int>());
        l.Missing = new Dictionary<string, int>(missing ?? new Dictionary<string, int>());
        l.MissingFullNear = l.Missing.Count > 0 ? fullNear : null;   // 가방 꽉 참: only while something is missing
        l.MissingWhy = l.MissingFullNear != null ? why : null;
    }

    public static string RecoveryText(DownLoss l)
    {
        if (l == null || l.Recovered == null) return "";
        if (l.Missing == null || l.Missing.Count == 0) return "다 돌아옴";
        string tail = GroundLeft(l) ? $"(바닥 {l.MissingFullNear} 근처)" : "";
        if (l.Recovered.Count == 0) return $"하나도 못 들어옴 — 못 들어온 것: {AIGraveRules.CountText(l.Missing)}{tail}";
        return $"일부만 돌아옴 — 다 회수 아님, 못 들어온 것: {AIGraveRules.CountText(l.Missing)}{tail}";
    }

    // Credits ground pickup gains up to the actual remaining ground balance (Missing minus PickedBy).
    public static Dictionary<string, int> GroundPickup(DownLoss l, Dictionary<string, int> gain)
    {
        var moved = new Dictionary<string, int>();
        if (!GroundLeft(l) || gain == null) return moved;
        var rem = RemainingOnGround(l);
        foreach (var kv in rem)
        {
            string k = kv.Key;
            if (!gain.TryGetValue(k, out int g) || g <= 0) continue;
            int m = Math.Min(g, kv.Value);
            if (m <= 0) continue;
            gain[k] = g - m;
            l.Missing[k] -= m; if (l.Missing[k] <= 0) l.Missing.Remove(k);
            l.Recovered[k] = (l.Recovered.TryGetValue(k, out int r) ? r : 0) + m;
            moved[k] = m;
        }
        if (l.Missing.Count == 0) { l.MissingFullNear = null; l.MissingWhy = null; l.PickedBy = null; }
        return moved;
    }
}

// 검수4 (2026-11-23): the ground-left items of one place (records within SameGrave of a tile) are one pool — a gain picked
// up there goes to the records nearest the body first (then the oldest), an opening's gain left after its own share and the
// co-broken graves' shares goes to that place's records (oldest first), and a visit is judged on the whole pool.
public static class AIGroundPool
{
    static double Dist(DownLoss l, float x, float z) => Math.Sqrt((l.GraveX - x) * (double)(l.GraveX - x) + (l.GraveZ - z) * (double)(l.GraveZ - z));

    // the place's ground-left records, oldest first
    public static List<DownLoss> At(IList<DownLoss> list, int x, int z)
    {
        var r = new List<DownLoss>();
        for (int i = 0; list != null && i < list.Count; i++) if (AIDownLossRules.GroundLeft(list[i]) && Dist(list[i], x, z) <= AIDownLossRules.SameGrave) r.Add(list[i]);
        r.Sort((a, b) => a.At.CompareTo(b.At));
        return r;
    }
    public static Dictionary<string, int> Missing(IEnumerable<DownLoss> pool)
    {
        var d = new Dictionary<string, int>();
        if (pool != null)
            foreach (var l in pool)
                if (l?.Missing != null)
                    foreach (var kv in l.Missing) d[kv.Key] = (d.TryGetValue(kv.Key, out int c) ? c : 0) + kv.Value;
        return d;
    }
    public static Dictionary<string, int> RemainingOnGround(IEnumerable<DownLoss> pool)
    {
        var d = new Dictionary<string, int>();
        if (pool != null)
            foreach (var l in pool)
                foreach (var kv in AIDownLossRules.RemainingOnGround(l))
                    d[kv.Key] = (d.TryGetValue(kv.Key, out int c) ? c : 0) + kv.Value;
        return d;
    }
    // 중요1: a gain with the body at (mx,mz): the ground-left records within range, nearest first, then the oldest
    public static List<(DownLoss l, Dictionary<string, int> moved, double d)> Credit(IList<DownLoss> list, float mx, float mz, Dictionary<string, int> gain, float range)
    {
        var near = new List<(DownLoss l, double d)>();
        for (int i = 0; list != null && i < list.Count; i++) { var l = list[i]; double d = Dist(l, mx, mz); if (AIDownLossRules.GroundLeft(l) && d <= range) near.Add((l, d)); }
        near.Sort((a, b) => a.d != b.d ? a.d.CompareTo(b.d) : a.l.At.CompareTo(b.l.At));
        var res = new List<(DownLoss, Dictionary<string, int>, double)>();
        foreach (var (l, d) in near) { var m = AIDownLossRules.GroundPickup(l, gain); if (m.Count > 0) res.Add((l, m, d)); }
        return res;
    }
    // 중요2: what an opening's gain left (after its own and the co-broken shares) goes to that place's ground-left records
    // (not the ones the opening just noted), oldest first
    public static List<(DownLoss l, Dictionary<string, int> moved)> CreditLeftover(IList<DownLoss> list, int x, int z, Dictionary<string, int> leftover, ICollection<DownLoss> skip)
    {
        var res = new List<(DownLoss, Dictionary<string, int>)>();
        foreach (var l in At(list, x, z)) { if (skip != null && skip.Contains(l)) continue; var m = AIDownLossRules.GroundPickup(l, leftover); if (m.Count > 0) res.Add((l, m)); }
        return res;
    }
    // 중요2 B: a gain is held back (the opening's) only while a grave skill waits, or the grave step's handed-over wait runs
    public static bool CreditHeld(bool graveSkillWaits, bool goalIsGrave, bool openingPending) => graveSkillWaits || goalIsGrave && openingPending;
    // 중요3: a record broken by the same swing — another grave, gone now, not noted yet (or noted provisionally by this
    // opening), at the place, and seen gone from shortly before to CoSeconds after the step's grave went (goneAt)
    public const float CoBefore = 2f, CoSeconds = 15f;
    public static bool CoBroken(DownLoss l, DownLoss own, bool otherGrave, bool alive, int x, int z, float goneAt, bool notedByThis)
        => l != null && l != own && otherGrave && !alive && (l.Recovered == null || notedByThis) && Dist(l, x, z) <= AIDownLossRules.SameGrave
           && (!l.Gone || l.GoneAt >= goneAt - CoBefore && l.GoneAt <= goneAt + CoSeconds);
    // 확인실기 9377b6a7 (사용자 결정): a visit that had room and picked up nothing means nothing lies there any more — the
    // place's records lose the ground note, their missing stays as what did not come; a full-bag visit
    // keeps them. Returns how many records were cleared.
    public static int VisitEmpty(IList<DownLoss> pool, int visitUnits, bool full)
    {
        if (full || visitUnits > 0 || pool == null) return 0;
        int n = 0;
        foreach (var l in pool) if (AIDownLossRules.GroundLeft(l)) { l.MissingFullNear = null; l.MissingWhy = null; n++; }
        return n;
    }

    // 중요3 (나): a co-broken record's share that did not come lies on the ground near its tile (the bag took the step's first)
    public const string CoMissingWhy = "같은 휘두름에 같이 열린 무덤 몫 — 가방에 못 들어옴(바닥)";
}

// 가방상자 실기4 결함 8 (live4 t143.6): the brain's down watch. At the connect the player's health reads 0 for a moment before the
// game sets it; that is no down. A down counts once this body's health was read above 0.
public static class AIDownWatch
{
    public static bool Down(int health, bool aliveSeen) => health <= 0 && aliveSeen;
}
