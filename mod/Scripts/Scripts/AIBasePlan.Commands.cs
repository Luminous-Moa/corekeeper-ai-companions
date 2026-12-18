using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Unity.Entities;
using UnityEngine;

public static partial class AIBasePlan
{
    // ------------------------------------------------------------------ /ai base 설계 (HostCommand)

    public const string HostHelp = "/ai base 설계 · /ai base 설계 다시 · /ai base 설계 메모";
    public const string PrefHelp = "/ai base 설계 메모 [보기 | 추가 <내용> | 수정 <id> <내용> | 삭제 <id> | 비우기]";

    /// <summary>'/ai base 설계 [다시 | 메모 ...]' (AIBase.Command, only with the switch on — off: the list below, as before).</summary>
    public static void HostCommand(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 4 ? parts[3].ToLowerInvariant() : "";
        if (_load == AIBasePlanStore.Load.Future && _world == AIPlayerSpikeMod.WorldId)
        {
            AIPlayerSpikeMod.Reply("기지 설계: base-plan.json이 새 버전이라 읽거나 고치지 않음");
            return;
        }
        if (!CurrentWorldLoaded) { AIPlayerSpikeMod.Reply("기지 설계: 아직 읽지 못함(조금 뒤 다시)"); return; }
        bool basesLoaded = AIBase.BasesLoaded(_world);
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        if (sub == "" || sub == "보기")
        {
            if (basesLoaded) SyncPrefsForPoint(l.X, l.Y);
            AIPlayerSpikeMod.Reply(Summary(rec, l) + " · " + HostHelp);
            return;
        }
        if (sub == "다시")
        {
            long now = NowMs;
            var tr = _brain.Host(rec, l, now);
            Log($"P5 host again: {tr}");
            AIPlayerSpikeMod.Reply(HostWords(tr, l, now));
            if (rec != null) Save(null);   // stuck keys released
            return;
        }
        if (sub == "메모")
        {
            PrefHostCommand(basesLoaded, l, parts);
            return;
        }
        AIPlayerSpikeMod.Reply("기지 설계: " + HostHelp);
    }

    static void PrefHostCommand(bool basesLoaded, BasePlanLook l, string[] parts)
    {
        string act = parts.Length >= 5 ? parts[4].ToLowerInvariant() : "보기";
        if (act == "보기")
        {
            if (basesLoaded) SyncPrefsForPoint(l.X, l.Y);
            AIPlayerSpikeMod.Reply($"기지 설계 메모({_set.Prefs.Count}/{AIBasePlanPrefs.MaxItems}): {AIBasePlanPrefs.FormatList(_set.Prefs)} · {PrefHelp}");
            return;
        }
        PlanPrefInput input;
        if (act == "추가")
        {
            if (parts.Length < 6) { AIPlayerSpikeMod.Reply("기지 설계 메모: " + PrefHelp); return; }
            input = new PlanPrefInput { Add = new List<string> { string.Join(" ", parts, 5, parts.Length - 5) } };
        }
        else if (act == "수정")
        {
            if (parts.Length < 7) { AIPlayerSpikeMod.Reply("기지 설계 메모: " + PrefHelp); return; }
            input = new PlanPrefInput { Set = new List<(string, string)> { (parts[5], string.Join(" ", parts, 6, parts.Length - 6)) } };
        }
        else if (act == "삭제")
        {
            if (parts.Length < 6) { AIPlayerSpikeMod.Reply("기지 설계 메모: " + PrefHelp); return; }
            input = new PlanPrefInput { Remove = new List<string> { parts[5] } };
        }
        else if (act == "비우기")
        {
            input = new PlanPrefInput { Clear = true };
        }
        else
        {
            AIPlayerSpikeMod.Reply("기지 설계 메모: " + PrefHelp);
            return;
        }
        if (!basesLoaded)
        {
            AIPlayerSpikeMod.Reply("기지 설계: 아직 읽지 못함(조금 뒤 다시)");
            return;
        }
        SyncPrefsForPoint(l.X, l.Y);
        var res = AIBasePlanPrefs.Apply(_set, input, l.X, l.Y);
        if (res.Changed) Save(null);
        if (res.Errors.Count > 0 && !res.Changed && !res.Tried)
            AIPlayerSpikeMod.Reply("기지 설계 메모: " + string.Join("; ", res.Errors));
        else if (res.Errors.Count > 0)
            AIPlayerSpikeMod.Reply($"기지 설계 메모: {AIBasePlanPrefs.FormatSummary(res, null)} (오류: {string.Join("; ", res.Errors)})");
        else
            AIPlayerSpikeMod.Reply($"기지 설계 메모: {AIBasePlanPrefs.FormatSummary(res, null)} (현재 {_set.Prefs.Count}/{AIBasePlanPrefs.MaxItems})");
    }

    // TPC R1 (live-2-result-r1 결함 후보 1): the runner's hourly cap (8 calls of every kind) holds a queued judgement — said, not silent
    static string HourNote() { try { long w = _brain?.Flow.HourWaitMs(NowMs) ?? 0; return w > 0 ? $" — 이번 한 시간 판단 호출 {JudgeFlow.HourCalls}번을 다 써서 약 {(w + 59_999) / 60_000}분 뒤에 보냄" : ""; } catch { return ""; } }

    // 검수 G-f: within the host gap (60 s after the last host judgement, an S-slot P3 too) the job waits — the seconds left are told
    static string HostWords(JudgeTrig? tr, BasePlanLook l, long now)
    {
        long left = Math.Max(1, (_brain.Flow.NextAllowed(AIBasePlanFlow.BasePlan, l.BaseId, JudgeWhy.HostAgain, now) - now + 999) / 1000);
        switch (tr)
        {
            case JudgeTrig.Later: return $"기지 설계: 방금 판단했음 — {left}초 뒤 다시 설계할게";
            case JudgeTrig.Merged: return "기지 설계: 이미 설계하는 중 — 그 판단에 이어서 할게";
            case JudgeTrig.Limited: return $"기지 설계: 이번 한 시간 판단 {AIBasePlanFlow.HourJudges}번을 다 써서 지금은 못 함";
            case JudgeTrig.Refused: case null: return "기지 설계: 판단을 받지 못함";
            default: return "기지 설계: 다시 설계할게";
        }
    }

    static string Summary(BasePlanRecord rec, BasePlanLook l)
    {
        string area = l.AreaOn ? $"범위 {l.AreaSource ?? "없음"} rev {l.AreaRev}" : "범위 꺼짐(S1 지도)";
        string prefs = _set != null && _set.Prefs.Count > 0 ? $" · 선호 {_set.Prefs.Count}건" : "";
        if (rec == null) return $"기지 설계: 기지 ({l.X},{l.Y}) 설계 없음 · {area}{prefs}{(_brain.Pending(AIBasePlanFlow.BasePlan, l.BaseId) ? " · 판단 중" : "")}";
        int placed = rec.Slots.FindAll(s => s.State == BasePlanSlot.Placed).Count, stuck = rec.Signals.FindAll(s => s.Stuck).Count;
        long age = Math.Max(0, UnixSec - rec.Unix);
        return $"기지 설계: 기지 ({rec.BaseX},{rec.BaseY}){(!rec.AtPoint(l.X, l.Y) ? $"(지금 지점 ({l.X},{l.Y})와 다름)" : "")} · 구역 {string.Join(",", rec.Zones.ConvertAll(z => z.Id + "(" + z.Kind + ")"))} · 자리 {rec.Slots.Count}(놓임 {placed}) · 캐기 일감 {rec.Digs.Count}{WidenShow(rec)} · 신호 {rec.Signals.Count}(막힘 {stuck}) · {age / 60}분 전 · {area}{prefs}{(_brain.Pending(AIBasePlanFlow.BasePlan, l.BaseId) ? " · 판단 중" : "")}{(DigOn ? "" : " · 벽 캐기 꺼짐")}{(rec.Farm != null ? " · " + AIFarmPlanFacts.Report(rec.Farm) : "")}";
    }

    // ------------------------------------------------------------------ test commands (/ai baseplan …, behind testcmds.on)

    public const string Usage = "[시험용] 사용법: /ai baseplan judge [멤버] | show | clear | reload | clock +25h | ore <x> <y> [품목] [수] | move <x> <y> [구역] | dig <x1> <y1> <x2> <y2> | widen seal <일감 id> | groundpit <x> <y> <바닥>";

    /// <summary>/ai baseplan judge · show · clear · reload — test commands (AIBody.TestCommands), with or without the switch (HEAD 결정 6).</summary>
    public static void Command(World server, Entity player, string[] parts)
    {
        string sub = parts.Length >= 3 ? parts[2].ToLowerInvariant() : "";
        if (Array.IndexOf(new[] { "judge", "show", "clear", "reload", "clock", "ore", "move", "dig", "widen", "groundpit" }, sub) < 0) { AIPlayerSpikeMod.Reply(Usage); return; }
        string w = AIPlayerSpikeMod.WorldId;
        if (string.IsNullOrEmpty(w)) { AIPlayerSpikeMod.Reply("[시험용] 월드 정보를 아직 읽지 못함"); return; }
        _used = true;
        if (sub == "judge")
        {
            string member = null;
            if (parts.Length >= 4)
            {
                var a = Array.Find(AIAgent.All, x => string.Equals(x.Id, parts[3], StringComparison.OrdinalIgnoreCase));
                if (a == null) { AIPlayerSpikeMod.Reply($"[시험용] 모르는 멤버 '{parts[3]}' — 보내지 않음(claude, gpt, gemini, grok)"); return; }
                member = a.Id;
            }
            if (_brain == null || _set == null || _world != w) { _pendingJudge = member ?? ""; AIPlayerSpikeMod.Reply("[시험용] 기지 설계 판단: 세계 실행기를 준비하는 중 — 다음 프레임에 시작"); return; }
            TestJudge(member);
            return;
        }
        if (_brain == null || _set == null || _world != w) { AIPlayerSpikeMod.Reply("[시험용] 기지 설계: 아직 읽지 못함(조금 뒤 다시)"); return; }
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        switch (sub)
        {
            case "show":
            {
                AIPlayerSpikeMod.Reply("[시험용] " + Summary(rec, l) + (_clockAdd != 0 ? $" · 시험 시계 +{_clockAdd / 60}분" : ""));
                AIPlayerSpikeMod.Reply($"[시험용] 스위치 {(On ? "켜짐" : "꺼짐(baseplan.off)")} · 캐기 {(DigOn ? "켜짐" : "꺼짐")} · 바닥 고르기 {(GroundOn ? "켜짐" : "꺼짐")} · 파일 {_load} · 줄 {_brain.Flow.Jobs.Count} · 가는 요청 {(_brain.Flow.InFlight != null ? "#" + _brain.Flow.InFlight.Seq + " " + _brain.Flow.InFlight.Kind : "없음")} · 한 시간 base_plan {_brain.StartsInHour(AIBasePlanFlow.BasePlan.Name, NowMs)}/{AIBasePlanFlow.HourJudges} · 한 시간 호출(모든 판단) {_brain.Flow.CallsInHour(NowMs)}/{JudgeFlow.HourCalls}{HourNote()}");
                if (_lastText != "")
                {
                    string path = Path.Combine(Dir(_world), "base-plan-map-" + l.BaseId + ".txt"), text = _lastText;
                    Task.Run(() => { try { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, text, new UTF8Encoding(false)); } catch (Exception e) { AIPlayerSpikeMod.LogError("baseplan: map text not written", e); } });
                    AIPlayerSpikeMod.Reply($"[시험용] 마지막 지시문을 {path}에 적음");
                }
                return;
            }
            // ②단계 N9 test commands (testcmds.on — this command is one of AIBody.TestCommands):
            //   clock +25h | +30m | 0   the base design's clock moved on (a day-old question, a 60 min yes) — 0: back to now
            //   ore <x> <y> [item] [n]  ore put into the furnace's input slot at (x, y) on the server (M7: a furnace smelting)
            //   move <x> <y> [zone]     a move put in by hand as if the judge chose it (M3 · M4 …: the scene does not wait on claude)
            case "clock":
            {
                string a = parts.Length >= 4 ? parts[3] : "";
                long add = 0;
                if (a != "0" && (a.Length < 3 || !long.TryParse(a.Substring(1, a.Length - 2), out add) || a[0] != '+' || (a[a.Length - 1] != 'h' && a[a.Length - 1] != 'm'))) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai baseplan clock +25h | +30m | 0"); return; }
                _clockAdd = a == "0" ? 0 : _clockAdd + add * (a[a.Length - 1] == 'h' ? 3600 : 60);
                Log($"test clock +{_clockAdd}s"); AIPlayerSpikeMod.Reply($"[시험용] 기지 설계 시계 +{_clockAdd / 60}분");
                return;
            }
            case "ore":
            {
                if (parts.Length < 5 || !int.TryParse(parts[3], out int ox) || !int.TryParse(parts[4], out int oy)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai baseplan ore <x> <y> [품목] [수]"); return; }
                string itemName = parts.Length >= 6 ? parts[5] : "CopperOre"; int n = parts.Length >= 7 && int.TryParse(parts[6], out int nn) ? nn : 4;
                var e = AIEdge.PlacedAt(server, new Unity.Mathematics.int2(ox, oy), out ObjectID there);
                if (e == Entity.Null || !Enum.TryParse(itemName, out ObjectID ore)) { AIPlayerSpikeMod.Reply($"[시험용] ({ox},{oy})에 물체가 없거나 모르는 품목 {itemName}"); return; }
                var em = server.EntityManager;
                if (!em.HasBuffer<ContainedObjectsBuffer>(e)) { AIPlayerSpikeMod.Reply($"[시험용] {there}에는 칸이 없음"); return; }
                var buf = em.GetBuffer<ContainedObjectsBuffer>(e);
                if (buf.Length == 0) { AIPlayerSpikeMod.Reply($"[시험용] {there}의 칸 0개"); return; }
                // review-D 확인10: only into an empty input slot (what was there is never written over)
                if (buf[0].objectID != ObjectID.None) { AIPlayerSpikeMod.Reply($"[시험용] {there} ({ox},{oy}) 입력 칸이 비어 있지 않음({buf[0].objectID} {buf[0].amount}) — 넣지 않음"); return; }
                buf[0] = new ContainedObjectsBuffer { objectData = new ObjectDataCD { objectID = ore, amount = n } };
                Log($"test ore {ore} x{n} into {there} ({ox},{oy}) slot 0");
                AIPlayerSpikeMod.Reply($"[시험용] {there} ({ox},{oy}) 입력 칸에 {ore} {n}개");
                return;
            }
            case "move":
            {
                if (rec == null || parts.Length < 5 || !int.TryParse(parts[3], out int mx) || !int.TryParse(parts[4], out int my)) { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai baseplan move <x> <y> [구역] (기지 설계가 먼저)"); return; }
                var e = AIEdge.PlacedAt(server, new Unity.Mathematics.int2(mx, my), out ObjectID there);
                if (e == Entity.Null) { AIPlayerSpikeMod.Reply($"[시험용] ({mx},{my})에 놓은 물체가 없음"); return; }
                var sz = AIPlaceSpot.SizeOf(there);
                var m = AIBasePlanMove.Inject(rec, there.ToString(), mx, my, sz.x, sz.y, parts.Length >= 6 ? parts[5] : null, AIPlacedObjectBook.Ledger(_world), UnixSec, out string why);
                if (m == null) { AIPlayerSpikeMod.Reply($"[시험용] 옮기기 못 넣음: {why}"); return; }
                Log($"move plan {m.Id} {m.Item} ent({m.EntX},{m.EntY}) → {m.To} owner={m.Owner} origin={m.Origin} state={m.State} (test)");
                Save(null);
                AIPlayerSpikeMod.Reply($"[시험용] 옮기기 {m.Id}: {there} ({mx},{my}) → {m.To} 주인 {m.Owner} 상태 {m.State}");
                return;
            }
            // 기지 넓히기 W2 (H8, testcmds.on only): dig <x1> <y1> <x2> <y2> — a dig job of the rect's tiles that pass Check on the last judged
            // map, no LLM (D2~D7 again and again); the start line said as a judged one's
            case "dig":
            {
                if (rec == null || !rec.AtPoint(l.X, l.Y) || parts.Length < 7 || !int.TryParse(parts[3], out int dx1) || !int.TryParse(parts[4], out int dy1) || !int.TryParse(parts[5], out int dx2) || !int.TryParse(parts[6], out int dy2))
                { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai baseplan dig <x1> <y1> <x2> <y2> (이 기지 지점의 기지 설계가 먼저)"); return; }
                if (!DigOn) { AIPlayerSpikeMod.Reply("[시험용] 캐기 꺼짐(baseplan-dig.off) — 일감을 만들지 않음"); return; }
                string no = AIBaseWidenRun.TestJob(server, player, rec, dx1, dy1, dx2, dy2, out var dj);
                if (dj == null) { AIPlayerSpikeMod.Reply("[시험용] 캐기 일감 못 만듦: " + no); return; }
                var pg = AIBaseWiden.Progress(dj);
                Log($"dig {dj.Id} made by the test command: {pg.all} tile(s) of ({dx1},{dy1})-({dx2},{dy2})");
                Save(null);
                _brain.Notices.Add(new BasePlanNotice { Key = "dig:" + dj.Id, Text = AIBaseWiden.StartText("", AIBaseWiden.Dir(rec.BaseX, rec.BaseY, AIBaseWiden.Tiles(dj.Todo)), pg.all, AIBaseWiden.StartMore(dj)) });
                AIPlayerSpikeMod.Reply($"[시험용] 캐기 일감 {dj.Id}: {pg.all}칸");
                return;
            }
            // 기지 넓히기 1차 X3 (plan-6 4.2 X3, testcmds.on only): widen seal <job id> — an open job still digging goes on to seal now (its put_back
            // tiles to opened), whatever SealFlow; only in a TPC copy world (never laid back under an older build — 4.2 하4)
            case "widen":
            {
                if (rec == null || parts.Length < 5 || parts[3].ToLowerInvariant() != "seal") { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai baseplan widen seal <일감 id> (이 기지 지점의 기지 설계가 먼저)"); return; }
                var wj = rec.Dig(parts[4]);
                string no = AIBaseWiden.TestSeal(wj, _widen, UnixSec);
                if (no != "") { AIPlayerSpikeMod.Reply("[시험용] 막기로 못 넘김: " + no); return; }
                Log($"dig {wj.Id} sent to seal by the test command (opened {new List<(int x, int y)>(AIBaseWiden.Tiles(wj.Opened)).Count} tile(s))");
                Save(null);
                AIPlayerSpikeMod.Reply($"[시험용] 캐기 일감 {wj.Id}: 막기 단계로 넘김");
                return;
            }
            // testcmds.on only: groundpit <x> <y> <tileset> — a grounds row (pit, was the tile's read, to, no owner, now) on a tile that is a pit
            // already, so the pit fill (AIFarmGroundFixRun.Owns) takes it; refused on a tile not a pit or with an open row in the base
            case "groundpit":
            {
                if (rec == null || !rec.AtPoint(l.X, l.Y) || parts.Length < 6 || !int.TryParse(parts[3], out int gx) || !int.TryParse(parts[4], out int gy))
                { AIPlayerSpikeMod.Reply("[시험용] 사용법: /ai baseplan groundpit <x> <y> <바닥> (이 기지 지점의 기지 설계가 먼저, 이미 pit인 칸)"); return; }
                string no = AIFarmGroundFixRun.TestPit(server, rec, gx, gy, parts[5], UnixSec);
                if (no != "") { AIPlayerSpikeMod.Reply("[시험용] 구덩이 기록 안 함: " + no); return; }
                Log($"grounds row made by the test command: pit ({gx},{gy}) to {parts[5]}");
                Save(null);
                AIPlayerSpikeMod.Reply($"[시험용] 구덩이 기록 ({gx},{gy}) → {parts[5]}: 남은 구덩이 메우기가 맡음");
                return;
            }
            case "clear":
                _set.Bases.RemoveAll(b => b.BaseId == l.BaseId);
                _brain.Flow.Bump(AIBasePlanFlow.BasePlan.Name, l.BaseId, "clear"); _brain.Flow.Bump(AIBasePlanFlow.FarmPlan.Name, l.BaseId, "clear");
                AIBasePlanPlace.ResetSession();
                Save(null);
                AIPlayerSpikeMod.Reply("[시험용] 본 기지 설계 기록을 지움");
                return;
            case "reload":
                Writes.BeforeReload();
                _loaded = false;
                AIBasePlanPlace.ResetSession();
                _brain.Flow.Bump(AIBasePlanFlow.BasePlan.Name, null, "reload"); _brain.Flow.Bump(AIBasePlanFlow.FarmPlan.Name, null, "reload");
                if (EnsureLoaded(Time.realtimeSinceStartup)) AIPlayerSpikeMod.Reply($"[시험용] base-plan.json 다시 읽음: 기지 {_set?.Bases.Count ?? 0}개");
                else AIPlayerSpikeMod.Reply("[시험용] base-plan.json을 지금 읽지 못함(5초 뒤 다시)");
                return;
        }
    }

    // P5 test: no gap, not counted in the hour, the member given (no passing on)
    static void TestJudge(string member)
    {
        var l = LookNow(); var rec = _set.Find(l.BaseId);
        var tr = _brain.Host(rec, l, NowMs, true, member);
        AIPlayerSpikeMod.Reply($"[시험용] 기지 설계 판단 {tr}: 기지 ({l.X},{l.Y}){(member != null ? " 멤버 " + member : "")}");
    }
}
