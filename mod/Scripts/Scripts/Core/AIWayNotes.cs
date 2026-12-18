// The memory's words and the readings of a walk's stop into records (the entrance: AIWayLayer.Ended).
using System;
using System.Collections.Generic;

public static partial class WayNotes
{
    // the activities that note (WayFail.Acts)
    public const int ActExplore = 1, ActDest = 2, ActOther = 4;
    // the halt the entrance notes: a dead end (ground or something that may move) and a loop; nothing else
    public static WayReason OfHalt(MoveHalt h, byte[] endWhy) => h == MoveHalt.DeadEnd ? (WayRing.ByThing(endWhy) ? WayReason.DeadEndByThing : WayReason.DeadEnd) : h == MoveHalt.Loop ? WayReason.Loop : WayReason.None;
    // a dead end or a loop halt noted: at the exit's mouth cells (each with its way out; none known — the halt's place, else the
    // key's gate), the corridor's ring and the reasons beside it; the record's id put on the halt. A gate whose way out is not known
    // takes it from the corridor cell beside it; still not known (or a loop without corridor cells to watch), the record is
    // time-capped (DeadEndByThing) so an unwatched loop or directionless gate never locks the exit permanently. null: not such a halt or no exit
    public static WayFail NoteHalt(AIWayMemory mem, WalkEnd e, IWayNow me, int act, string key = null)
    {
        if (mem == null || e == null || e.Halt != MoveHalt.DeadEnd && e.Halt != MoveHalt.Loop) return null;
        var place = e.Mouth != null && e.Mouth.Length > 0 ? WayPlace.Exit(e.Mouth, e.ChoiceKey)
            : e.Place.Kind == WalkPlaceKind.Exit ? WayPlace.Gate(e.Place.X, e.Place.Y, e.Place.Dir, e.ChoiceKey) : PlaceOfKey(key);
        if (place.Kind != WayPlaceKind.Exit) return null;
        bool known = true;
        for (int i = 0; i < place.Mouth.Length; i++)
        {
            if (place.Mouth[i].dir >= 0) continue;
            int d = DirInto(place.Mouth[i].x, place.Mouth[i].y, e.Corridor);
            if (d >= 0) place.Mouth[i].dir = d; else known = false;
        }
        var ev = Corridor(me, e.Corridor, mem.P);
        bool hasCorridor = e.Corridor != null && e.Corridor.Length > 0;
        bool loopFallback = e.Halt == MoveHalt.Loop && (!known || !hasCorridor);
        var why = known && (e.Halt != MoveHalt.Loop || hasCorridor) ? OfHalt(e.Halt, ev.EndWhy) : WayReason.DeadEndByThing;
        string sub = loopFallback ? "loop" : "";
        var r = mem.Note(place, why, sub, ev, act, MoveRunState.HaltWords(e.Halt), me.Now, me.Unix);
        e.WayId = r?.Id ?? -1;
        return r;
    }
    // the way out of a gate into a corridor: the step (AITravelRules.Directions: 0 E, 1 W, 2 N, 3 S) to a corridor cell beside it; -1 none
    public static int DirInto(int gx, int gy, (int x, int y)[] corridor)
    {
        if (corridor == null) return -1;
        var steps = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
        for (int d = 0; d < 4; d++) if (Array.IndexOf(corridor, (gx + steps[d].Item1, gy + steps[d].Item2)) >= 0) return d;
        return -1;
    }
    // Wait keys ("wait" and "wait:host:<id>") are excluded from failure recording and completion release.
    public static bool IsWaitKey(string key) => !string.IsNullOrEmpty(key) && (key == "wait" || key.StartsWith("wait:", StringComparison.Ordinal));

    // Classifies a skill end for failure memory: a failed walk skill's own failure (Failed),
    // any other failure of a key other than wait (ActFailed), or None for short actions, looks, bag, and down.
    public static WayReason OfEnd(WalkEnd e, bool walkSkill, bool notWalk, bool blastHeld)
    {
        if (e == null || e.Status != WalkEndStatus.Failed || notWalk || e.End == SkillEnd.Down) return WayReason.None;
        if (walkSkill && !blastHeld) return WayReason.Failed;
        string key = EndKey(e);
        return key == "" || IsWaitKey(key) ? WayReason.None : WayReason.ActFailed;
    }
    // Computes the failure-memory record fields for a finished skill; returns false when nothing should be recorded.
    public static bool PlanEndRecord(
        WalkEnd e, bool walk, bool notWalk, bool blastHeld,
        (int x, int y, string key)? dest,
        out WayReason why, out WayPlace place, out WayEvidence ev)
    {
        why = OfEnd(e, walk, notWalk, blastHeld);
        place = default;
        ev = null;
        if (why == WayReason.None) return false;
        place = why == WayReason.Failed && dest.HasValue
            ? WayPlace.Tile(dest.Value.x, dest.Value.y, 0f, false, dest.Value.key)
            : PlaceOfEnd(e, why == WayReason.ActFailed);
        if (!place.Some) return false;
        ev = EndEvidence(e);
        return true;
    }
    static string EndKey(WalkEnd e) => !string.IsNullOrEmpty(e.ChoiceKey) ? e.ChoiceKey : e.RunKey ?? "";
    // a failed end's evidence as the entrance notes it: where the body stood, what blocked (the end's head words, whole) and whether
    // its end said no way
    public static WayEvidence EndEvidence(WalkEnd e) => new WayEvidence { From = e.At, FromKnown = e.AtKnown, Blocks = e.FailHead ?? "", NoWayEnd = AIOutcomes.NoPath(e.End) || (e.Stop == WalkStop.None && e.NavFail != NavFail.None) };
    // the place of a choice's key: an exit ("exit:x,y" — its gate, the way out not known), else the cell its key ends in
    public static WayPlace PlaceOfKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return default;
        if (key.StartsWith("exit:", StringComparison.Ordinal) && Cell(key.Substring(5), out int ex, out int ey)) return WayPlace.Gate(ex, ey, -1, key);
        int c = key.LastIndexOf(':');
        if (c >= 0 && Cell(key.Substring(c + 1), out int x, out int y)) return WayPlace.Tile(x, y, 0f, false, key);
        return default;
    }
    // the place a key's walk is noted at: an exit, the cell the key ends in, a chest errand's chest, a take's chest (the cell it was
    // offered at); default: none of these (the key alone: its Choice place)
    public static WayPlace KeyPlace(string key, (int x, int y)? offered)
    {
        var p = PlaceOfKey(key);
        if (p.Kind != WayPlaceKind.None) return p;
        if (ErrandChestTile(key, out int x, out int y)) return WayPlace.Tile(x, y, 0f, false, key);
        if (offered.HasValue && key != null && key.StartsWith("take:", StringComparison.Ordinal)) return WayPlace.Tile(offered.Value.x, offered.Value.y, 0f, false, key);
        return default;
    }
    // a chest errand's key ("inventory:errand_<what>:x,y:<item>:<variation>:<from>:<count>", AIInventory.ErrandMove): its chest
    public static bool ErrandChestTile(string key, out int x, out int y)
    {
        x = y = 0;
        if (key == null || !key.StartsWith("inventory:errand_", StringComparison.Ordinal)) return false;
        var sp = key.Split(':');
        return sp.Length >= 3 && Cell(sp[2], out x, out y);
    }
    // the key a Choice record is kept by: a chest errand's what, chest and item only (the count, the variation and the slot it came
    // from differ between two goals of the same errand); any other key as it is
    public static string ChoiceKey(string key)
    {
        if (!ErrandChestTile(key, out _, out _)) return key ?? "";
        var sp = key.Split(':');
        return sp.Length >= 4 ? string.Join(":", sp, 0, 4) : key;
    }
    // a failure's words with their numbers replaced, so "0.0초" and "0.1초" are the same reason
    public static string Shape(string reason)
    {
        var sb = new System.Text.StringBuilder();
        bool inNum = false;
        foreach (char ch in reason ?? "")
        {
            bool d = char.IsDigit(ch) || inNum && ch == '.';
            if (d) { if (!inNum) sb.Append('#'); inNum = true; }
            else { inNum = false; sb.Append(ch); }
        }
        return sb.ToString();
    }
    // the place of an end: the place of its key's walk (KeyPlace — the choice's key, else the run's key), else an exit the end
    // carries, else its key's Choice place (with the tile it was offered at); an act that is not a walk (act) always its key's
    // Choice place (the cell of the walk's place when known), so the move rules', the gather script's and the chest facts' tile and
    // exit asks never meet it; no key: default (not noted)
    public static WayPlace PlaceOfEnd(WalkEnd e, bool act = false)
    {
        if (e == null) return default;
        (int x, int y)? offered = e.Place.Kind == WalkPlaceKind.Tile ? (e.Place.X, e.Place.Y) : ((int x, int y)?)null;
        var p = KeyPlace(e.ChoiceKey, offered);
        if (p.Kind == WayPlaceKind.None) p = KeyPlace(e.RunKey, offered);
        if (p.Kind == WayPlaceKind.None && e.Place.Kind == WalkPlaceKind.Exit) p = WayPlace.Gate(e.Place.X, e.Place.Y, e.Place.Dir, e.RunKey);
        if (!act && p.Kind != WayPlaceKind.None) return p;
        string key = EndKey(e);
        if (key == "") return default;
        return WayPlace.Choice(ChoiceKey(key), p.Kind != WayPlaceKind.None ? (p.X, p.Y) : offered);
    }
    public static bool Cell(string s, out int x, out int y)
    {
        x = y = 0; if (string.IsNullOrEmpty(s)) return false;
        var sp = s.Trim('(', ')').Split(',');
        return sp.Length == 2 && int.TryParse(sp[0], out x) && int.TryParse(sp[1], out y);
    }
    // an exit record's key of the travel memory ("g:x,y:E"): its gate and way out
    public static bool ExitKey(string key, out int x, out int y, out int dir)
    {
        x = y = 0; dir = -1;
        if (string.IsNullOrEmpty(key) || !key.StartsWith("g:", StringComparison.Ordinal)) return false;
        int c = key.IndexOf(':', 2); if (c < 0 || c + 1 >= key.Length) return false;
        dir = "EWNS".IndexOf(key[c + 1]);
        return dir >= 0 && Cell(key.Substring(2, c - 2), out x, out y);
    }
    // the dead ends and loops of the member's exit records, put in a memory that has no file yet: the corridor found again
    // (corridorOf: its cells from the gate and the way out; null: not found; NotLooked: not analysed this round — kept for the next)
    // and judged as a halt is — a blocked cell beside it with no reason kept read as ground (WayRing.SeedByThing). A dead end whose
    // corridor is not found reads as one held by something (time-capped); a loop not
    // found is not put in. Returns (put in, of them by a thing, the records not looked at yet)
    public static readonly (int x, int y)[] NotLooked = new (int x, int y)[0];
    public static (int n, int thing, List<(string key, ExitOutcome kind, string words)> left) Seed(AIWayMemory mem, IEnumerable<(string key, ExitOutcome kind, string words)> exits, Func<int, int, int, (int x, int y)[]> corridorOf, IWayNow me)
    {
        int n = 0, thing = 0; var left = new List<(string key, ExitOutcome kind, string words)>();
        if (mem == null || exits == null) return (0, 0, left);
        foreach (var x in exits)
        {
            if (x.kind != ExitOutcome.DeadEnd && x.kind != ExitOutcome.Loop) continue;
            if (!ExitKey(x.key, out int gx, out int gy, out int dir)) continue;
            var corridor = corridorOf?.Invoke(gx, gy, dir);
            if (ReferenceEquals(corridor, NotLooked)) { left.Add(x); continue; }
            if ((corridor == null || corridor.Length == 0) && x.kind == ExitOutcome.Loop) continue;
            var ev = Corridor(me, corridor, mem.P);
            var why = x.kind == ExitOutcome.Loop ? WayReason.Loop : WayRing.SeedByThing(ev.EndWhy) ? WayReason.DeadEndByThing : WayReason.DeadEnd;
            mem.Note(WayPlace.Gate(gx, gy, dir, x.key), why, "", ev, 0, string.IsNullOrEmpty(x.words) ? (x.kind == ExitOutcome.Loop ? WalkHaltWords.LoopShort : WalkHaltWords.DeadEndShort) : x.words, me.Now, me.Unix);
            n++; if (why == WayReason.DeadEndByThing) thing++;
        }
        return (n, thing, left);
    }
    // a dead end's or a loop's evidence: the corridor cells (the farthest CorridorCells from the body), the ring beside them, the blocked cells' reasons
    public static WayEvidence Corridor(IWayNow me, (int x, int y)[] corridor, WayMemoryParams P)
    {
        var cells = Farthest(corridor, me.Body, P.CorridorCells);
        var ev = WayRing.Of(me, cells, P.CorridorRing, false);
        ev.EndWhy = WayRing.EndWhy(me, corridor);
        ev.From = me.Body; ev.FromKnown = WayNowAt.BodyKnown(me); ev.FromRoom = me.Room;
        return ev;
    }
    public static (int x, int y)[] Farthest((int x, int y)[] cells, (int x, int y) body, int max)
    {
        if (cells == null) return null;
        if (cells.Length <= max) return cells;
        var l = new List<(int x, int y)>(cells);
        l.Sort((a, b) => { int da = Math.Abs(a.x - body.x) + Math.Abs(a.y - body.y), db = Math.Abs(b.x - body.x) + Math.Abs(b.y - body.y); return da != db ? db.CompareTo(da) : a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x); });
        return l.GetRange(0, max).ToArray();
    }
    // the reason in the words the upward facts use
    public static string Say(WayReason w)
    {
        switch (w)
        {
            case WayReason.DeadEnd: return WalkHaltWords.DeadEndShort;
            case WayReason.Loop: return WalkHaltWords.LoopShort;
            case WayReason.DeadEndByThing: return "막다른 길(생물·물체 막힘)";
            case WayReason.SideNone: return WalkHaltWords.SideNoneShort;
            case WayReason.DarkEnd: return "못 본 쪽 끝·통로 앞이 안 보임";
            case WayReason.BlindDigFail: return "못 본 곳 파기 거듭 실패";
            case WayReason.NoPath: return "아는 길 없음";
            case WayReason.ExitGone: return WalkHaltWords.GoneShort;
            case WayReason.Relost: return WalkHaltWords.RelostShort;
            case WayReason.ArrivedNothing: return WalkHaltWords.ArrivedNothingShort;
            case WayReason.NavFailed: return WalkHaltWords.NavFailShort;
            case WayReason.Failed: return "걸음 실패";
            case WayReason.Stall: return "진척 없음";
            case WayReason.ZeroStep: return "출발 자리에서 멈춤";
            case WayReason.HeadLost: return "갈래 끝을 포기함";
            case WayReason.BlindDigNear: return "못 본 곳 파기 실패";
            case WayReason.Fled: return "싸움에서 물러남";
            case WayReason.PlanNone: return "길을 못 찾음";
            case WayReason.TripStop: return "먼 길 구간 이동이 멈춤";
            case WayReason.FillFailed: return "메우지 못함";
            case WayReason.FillKindOff: return "그 종류 메우기를 그만둠";
            case WayReason.GroundMismatch: return "땅이 씨앗과 안 맞음";
            case WayReason.NoStand: return "옆에 설 칸 없음";
            case WayReason.FarmNoChange: return "눌러도 칸 상태가 바뀌지 않음";
            case WayReason.FarmHarm: return "누름이 밭·작물을 상하게 함";
            case WayReason.FarmSize: return "도구 범위 누름이 막힘";
            case WayReason.FarmHold: return "밭 작업을 잠시 보류함";
            case WayReason.ActFailed: return "행동 실패";
        }
        return w.ToString();
    }
    public static string ChangedSay(string by)
    {
        switch (by)
        {
            case "map": return "둘레 지도가 바뀜"; case "tool": return "도구가 나아짐"; case "plan": return "기지 설계가 바뀜"; case "arrived": return "그 길을 지나감";
            case "time": return "시간이 지남"; case "body": return "다른 칸에 섬"; case "round": return "도는 길을 찾음"; case "layer": return "칸 층이 바뀜"; case "ground": return "땅이 바뀜";
            case "other": return "같은 관문의 다른 결과"; case "over": return "기록이 넘쳐 밀림"; case "farm": return "밭 칸이 바뀜"; case "clear": return "지움";
            case "found": return "길을 찾음"; case "recheck": return "다시 재 보니 길이 있음"; case "done": return "그 대상을 해냄";
        }
        return by ?? "";
    }
    static string Ago(long unix, long nowUnix) { long s = Math.Max(0, nowUnix - unix); return s < 60 ? $"{s}초 전" : s < 3600 ? $"{s / 60}분 전" : $"{s / 3600}시간 전"; }
    // the one line of a named place's past failures ("" none): the latest first, at most two
    public static string FactLine(IList<WayFail> facts, long nowUnix)
    {
        if (facts == null || facts.Count == 0) return "";
        var l = new List<string>();
        for (int i = 0; i < facts.Count && l.Count < 2; i++)
        {
            var r = facts[i];
            string what = Plain(r.Words != "" ? r.Words : Say(r.Reason));
            l.Add($"{Ago(r.LastUnix, nowUnix)} {what}{(r.Count > 1 ? $"({r.Count}번)" : "")}{(r.Live ? ", 그 뒤 바뀐 것 없음" : $", 그 뒤 {ChangedSay(r.ReleasedBy)}")}");
        }
        return string.Join("; ", l);
    }
    // a chest's way as the chest facts read it (AIChestWay.Of): a way not found, a walk failure, or a tool-short wall seal
    public static ChestWay ChestWayOf(WayFail r) => r == null ? default(ChestWay)
        : new ChestWay(true, r.LastUnix, r.Ev.FromKnown, r.Ev.From.x, r.Ev.From.y, r.Ev.Blocks,
            r.Reason == WayReason.NoPath && r.Ev.ChestToolSeal, r.Ev.NeedDamage, r.Ev.Tool);
    // a far walk's stop as a fact of the target's option: when, where it stopped and why, the ring that has not changed since
    public static string TripLine(WayFail r, float now)
    {
        float ago = Math.Max(0f, now - r.At);
        string when = ago < 60f ? $"{(int)ago}초 전" : $"{(int)(ago / 60f)}분 전";
        var c = r.Ev.RingAt != null && r.Ev.RingAt.Length > 0 ? r.Ev.RingAt[0] : r.Ev.From;
        return $" 지난 구간 이동 기록: {when} ({r.Ev.From.x},{r.Ev.From.y})에서 멈춤 — {r.Ev.Blocks}. 그 뒤 막힌 둘레(가장 가까웠던 ({c.x},{c.y})와 멈춘 자리 {r.Ev.RingTiles}칸 안)의 본 지도는 바뀌지 않았음.";
    }
    // a record's line in '잠시 뺀 것' (the policy's form: what blocked, where, what lets it go — game words, no inner key):
    // "출구 (12,3): 막다른 길 — 그 통로 둘레가 바뀌면(파거나 새로 보면) 다시 고름"
    public static string LeftOut(string key, WayFail r, float releaseIn, string label = null)
        => $"{PlaceSay(key, label)}: {Plain(r.Words != "" ? r.Words : Say(r.Reason))} — {UntilSay(r.Reason, releaseIn, r.Sub)}";
    // a candidate's key as the memory is asked about it and as its left-out line names it: an exploration through an exit (explore ·
    // travel_turn with a cell) its exit's key "exit:x,y" (MoveRunState.ExKeyOf), any other its own key
    public static string ChoiceSayKey(string kind, string key, bool hasTile, int x, int y) => hasTile ? MoveRunState.ExKeyOf(kind, key, x, y) : key ?? "";
    // where a choice's key is, in game words: an exit, a dig or mine cell, a chest errand's chest, a label with its cell, else a target
    // (with its cell when the key ends in one)
    public static string PlaceSay(string key, string label = null)
    {
        key = key ?? "";
        var p = PlaceOfKey(key);
        bool cell = p.Kind != WayPlaceKind.None;
        string at = cell ? $"({p.X},{p.Y})" : "";
        if (key.StartsWith("exit:", StringComparison.Ordinal) && cell) return $"출구 {at}";
        if (ErrandChestTile(key, out int cx, out int cy)) return $"상자 ({cx},{cy})";
        if (!string.IsNullOrEmpty(label)) return cell ? $"{label} {at}" : label;
        if (!cell) return AIChoiceHead.Short("", key, "", "", "", false, 0, 0);
        string head = key.Split(':')[0];
        string word = head == "dig" ? "파기 칸" : head == "mine" ? "캐기 칸" : head == "cell" ? "칸" : head == "follow" ? "따라가기 대상" : head == "travel" ? "탐험 출구"
            : head == "craft" ? "제작" : head == "place" ? "놓기" : head == "eat" ? "먹기" : head == "station" ? "시설" : head == "break" ? "부수기" : head == "take" ? "꺼내기"
            : head == "store" ? "넣기" : head == "smelt" ? "가공" : head == "attack" ? "공격" : head == "inventory" ? "가방 조작" : head == "root" ? "뿌리 캐기" : "대상";
        return $"{word} {at}";
    }
    // what lets a record go, in game words (no advice): by its reason, the seconds left when time lets it go
    public static string UntilSay(WayReason w, float releaseIn, string sub = "")
    {
        string n = float.IsPositiveInfinity(releaseIn) || float.IsNaN(releaseIn) ? "" : $"{Math.Max(0f, releaseIn):F0}초";
        switch (w)
        {
            case WayReason.DeadEnd: case WayReason.Loop: return "그 통로 둘레가 바뀌면(파거나 새로 보면) 다시 고름";
            case WayReason.DeadEndByThing: return sub == "loop" ? $"{n} 뒤 다시 고름" : $"{n} 뒤 다시 고름(막은 생물·물체가 비킬 수 있음)";
            case WayReason.SideNone: case WayReason.DarkEnd: return n != "" ? $"{n} 뒤, 그 뒤로는 그쪽 끝 둘레가 새로 보이면 다시 고름" : "그쪽 끝 둘레가 새로 보이면 다시 고름";
            case WayReason.PlanNone: return $"지도가 바뀌거나(파기·놓기·새로 봄) 더 센 캐는 도구를 쥐면 다시 재 보고 길이 나오면 다시 고름{(n != "" ? $", 늦어도 {n} 뒤" : "")}";
            case WayReason.TripStop: return $"막힌 둘레가 바뀌거나 더 센 캐는 도구를 쥐거나 그 대상에 닿으면 다시 고름{(n != "" ? $", 늦어도 {n} 뒤" : "")}";
            case WayReason.NoPath: case WayReason.BlindDigFail: return "그 둘레가 바뀌거나 더 센 캐는 도구를 쥐면 다시 고름";
            case WayReason.Failed: case WayReason.ActFailed: return $"그 대상을 해내면 바로, 아니면 {n} 뒤 다시 고름";
            case WayReason.ZeroStep: return $"다른 칸에 서면, 아니면 {n} 뒤 다시 고름";
            case WayReason.GroundMismatch: return "그 칸의 땅이 바뀌면 다시 고름";
            case WayReason.NoStand: return "둘레 지도가 바뀌면(막힌 칸이 비면) 다시 고름";
            case WayReason.FarmNoChange: case WayReason.FarmHarm: case WayReason.FarmSize: case WayReason.FarmHold: return n != "" ? $"그 밭 칸 상태가 바뀌거나 {n} 뒤 다시 고름" : "그 밭 칸 상태가 바뀌면 다시 고름";
        }
        return n != "" ? $"{n} 뒤 다시 고름" : "근거가 바뀌면 다시 고름";
    }
    // words cut short end without a dangling space or mark before the next part ("… 본 것이며 , 그 뒤" → "… 본 것이며, 그 뒤")
    static string Plain(string s) => (s ?? "").TrimEnd(' ', ',', ';', '·', '(', ':');
    // the log line of a record (WAY-FAIL / WAY-FAIL-REL)
    public static string Line(string member, WayFail r, bool fresh)
        => $"WAY-FAIL {member} id={r.Id} {(fresh ? "new" : $"again({r.Count})")} reason={r.Reason} sub={(r.Sub == "" ? "-" : Cut(r.Sub, 40))} place={r.Place.Text} act={r.Acts}"
           + $" ev=<map={(r.Ev.MapRingKnown ? "1" : "0")},seen={r.Ev.SeenAt},why={WayRing.WhyText(r.Ev.EndWhy)},from={(r.Ev.FromKnown ? $"({r.Ev.From.x},{r.Ev.From.y})" : "-")},room={r.Ev.FromRoom},place-room={r.Ev.PlaceRoom},inrange={(r.Ev.InRange ? 1 : 0)}> words={r.Words}";
    public static string ReleaseLine(string member, WayFail r) => $"WAY-FAIL-REL {member} id={r.Id} reason={r.Reason} place={r.Place.Text} by={r.ReleasedBy}";
    static string Cut(string s, int n) => string.IsNullOrEmpty(s) ? "" : s.Length <= n ? s : s.Substring(0, n);
}
