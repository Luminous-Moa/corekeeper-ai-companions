// AITestScript — TEST ONLY command scripts (치트모드-전투보완 6, 2026-11-10; session 코어키퍼-AI-캐릭터,
// work/2026-11/2026-11-10-치트모드-전투보완). Behind AIPlayers/testcmds.on like the other test commands.
//   /ai run <name>     runs AIPlayers/scripts/<name>.txt (line forms: Core/AITestScriptRules.cs)
//   /ai run stop       stops the running script
//   /ai run            says what runs
// Each "/ai …" line goes to the same entry as the host's chat (AIPlayerSpikeMod.TryHandleChatCommand), so the member
// words and the test-command gate work as in the chat. The run steps once per mod frame before the members' ticks
// (AITestControl.Frame); lines without a wait run in the same frame. It stops when a wait's limit passes (line number
// in the log and the chat), on /ai run stop, when testcmds.on is gone (also at the next "/ai" line, before the
// once-a-second switch check) and when the world is left; a "/ai all …" line with no member in the world stops it too
// (the chat entry would take the line and do nothing). One script at a time.
using System;
using System.Collections.Generic;
using System.IO;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

public static class AITestScript
{
    private static AITestScriptRun _run;
    private static bool _inLine;   // a script line is being executed (a run started from it is refused)
    private static readonly Host _host = new Host();

    public static bool Running => _run != null;
    private static string ScriptDir => Path.Combine(Application.persistentDataPath, "AIPlayers", "scripts");

    // /ai run … (not a member's command)
    public static void Command(World server, string[] parts)
    {
        const string usage = "[시험용] 사용법: /ai run <이름> (AIPlayers\\scripts\\<이름>.txt) · /ai run stop";
        if (_inLine) { AIPlayerSpikeMod.Reply("[시험용] 묶음 안의 run 줄은 실행하지 않음"); return; }
        if (parts.Length == 2) { AIPlayerSpikeMod.Reply(_run != null ? $"[시험용] 묶음 '{_run.Name}' 실행 중: {_run.Line}번 줄 '{_run.LineText}'. 멈추기: /ai run stop" : "[시험용] 실행 중인 묶음 없음. " + usage.Substring("[시험용] ".Length)); return; }
        if (parts.Length != 3) { AIPlayerSpikeMod.Reply(usage); return; }
        string name = parts[2];
        if (name.Equals("stop", StringComparison.OrdinalIgnoreCase) || name == "멈춤")
        {
            if (_run == null) { AIPlayerSpikeMod.Reply("[시험용] 실행 중인 묶음 없음"); return; }
            string n = _run.Name; int line = _run.Line;
            Stop("/ai run stop");
            AIPlayerSpikeMod.Reply($"[시험용] 묶음 '{n}' 멈춤({line}번 줄에서)");
            return;
        }
        if (_run != null) { AIPlayerSpikeMod.Reply($"[시험용] 묶음 '{_run.Name}'이(가) 실행 중({_run.Line}번 줄). 먼저 /ai run stop"); return; }
        if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        if (!AITestScriptRules.ValidName(name)) { AIPlayerSpikeMod.Reply("[시험용] 묶음 이름은 글자·숫자·_-. 한 낱말(폴더 경로 없이). " + usage.Substring("[시험용] ".Length)); return; }
        string path = Path.Combine(ScriptDir, name + ".txt");
        string text;
        try
        {
            if (!File.Exists(path)) { AIPlayerSpikeMod.Reply($"[시험용] 묶음 파일 없음: {path}"); return; }
            text = File.ReadAllText(path);
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"script {name}: read failed", e); AIPlayerSpikeMod.Reply($"[시험용] 묶음 파일을 읽지 못함: {e.GetType().Name}"); return; }
        if (!AITestScriptRules.Parse(text, out var lines, out string err))
        {
            using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY run refused name={name} why='{err}'");
            AIPlayerSpikeMod.Reply($"[시험용] 묶음 '{name}' 실행 안 함: {err}");
            return;
        }
        _run = new AITestScriptRun(name, lines, Time.realtimeSinceStartup);
        using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log($"TEST-ONLY run start name={name} lines={lines.Count} file='{path}'");
        AIPlayerSpikeMod.Reply($"[시험용] 묶음 '{name}' 시작({lines.Count}줄). 멈추기: /ai run stop");
    }

    // Once per mod frame, outside every character scope, before the members' ticks (AITestControl.Frame).
    public static void Frame(World server, float now)
    {
        if (_run == null) return;
        _host.Server = server;
        var run = _run;
        try { run.Tick(now, _host); }
        catch (Exception e) { AIPlayerSpikeMod.LogError($"script {run.Name}: tick failed at line {run.Line}", e); run.Stop("오류: " + e.GetType().Name, _host); }
        if (run.Done)
        {
            _run = null;
            AIPlayerSpikeMod.Reply($"[시험용] 묶음 '{run.Name}' 끝({run.Count}줄)");
        }
        else if (run.Failed != null)
        {
            _run = null;
            AIPlayerSpikeMod.Reply($"[시험용] 묶음 '{run.Name}' 멈춤: {run.Failed}");
        }
    }

    // Also when testcmds.on is gone or the world is left (AITestControl.Reset).
    public static void Stop(string why)
    {
        if (_run == null) return;
        _run.Stop(why, _host);
        _run = null;
    }

    private sealed class Host : ITestScriptHost
    {
        public World Server;

        public bool Command(string text)
        {
            // 검수 반영 7: lines the chat entry would take without doing anything stop the run here (false = not taken)
            if (!AIBody.TestCommandsOn)
            {
                AIPlayerSpikeMod.Reply("[시험용] 묶음: testcmds.on이 없어 줄을 실행하지 않음");
                return false;
            }
            if (AITestScriptRules.AllMembersLine(text) && AIPlayerSpikeMod.Joined().Count == 0)
            {
                AIPlayerSpikeMod.Reply($"[시험용] 묶음: '{text}' — 월드에 들어와 있는 멤버가 없어 아무에게도 가지 않는 줄");
                return false;
            }
            _inLine = true;
            try { return AIPlayerSpikeMod.TryHandleChatCommand(text); }
            finally { _inLine = false; }
        }

        public void Mark(bool begin, string name) => AITestControl.Mark(Server, begin, name);

        public void Log(string line) { using (AIAgent.Enter(null)) AIPlayerSpikeMod.Log(line); }

        public int Enemies() => AIArena.LiveMade(Server);

        // The member's player while it is in the world. Error: no such member. NotYet: not in the world (yet).
        private TestWait Player(string member, out AIAgent a, out Entity player, out string why)
        {
            why = null; player = Entity.Null;
            a = AIAgent.Find(member);
            if (a == null) { why = $"멤버 '{member}'을(를) 모름"; return TestWait.Error; }
            if (!AIPlayerSpikeMod.IsJoined(a)) return TestWait.NotYet;
            player = AIPlayerSpikeMod.ServerPlayerOf(a);
            return player != Entity.Null && Server.EntityManager.Exists(player) ? TestWait.Met : TestWait.NotYet;
        }

        public TestWait TpArrived(string member, out string why)
        {
            var r = Player(member, out var a, out Entity p, out why);
            if (r != TestWait.Met) return r;
            var em = Server.EntityManager;
            bool teleporting = false;
            if (em.HasComponent<PlayerState.PlayerStateCD>(p))
            {
                var ps = em.GetComponentData<PlayerState.PlayerStateCD>(p);
                teleporting = ps.HasAnyState(PlayerState.PlayerStateEnum.Teleporting) || ps.IsNextState(PlayerState.PlayerStateEnum.Teleporting);
            }
            float d = math.distance(em.GetComponentData<LocalTransform>(p).Position.xz, new float2(a.TestTpX, a.TestTpZ));
            return AITestScriptRules.TpArrived(teleporting, a.TestTpSet, d) ? TestWait.Met : TestWait.NotYet;
        }

        public TestWait HpFull(string member, out string why)
        {
            var r = Player(member, out _, out Entity p, out why);
            if (r != TestWait.Met) return r;
            var em = Server.EntityManager;
            if (!em.HasComponent<HealthCD>(p)) return TestWait.NotYet;
            var h = em.GetComponentData<HealthCD>(p);
            int max = em.HasBuffer<SummarizedConditionEffectsBuffer>(p) ? h.GetMaxHealthWithConditions(em.GetBuffer<SummarizedConditionEffectsBuffer>(p, true)) : h.maxHealth;
            return AITestScriptRules.HpFull(h.health, max) ? TestWait.Met : TestWait.NotYet;
        }

        // wait onehit (2d-1a 재실기 4): the health is lowered to the kind's one hit read at the armour of the health it has now,
        // again after each change, until the two agree (AITestScriptRules.OneHitSettle)
        private float _ohChangeAt; private int _ohLowers;
        public TestWait OneHit(string member, string kind, bool first, float now, out string why)
        {
            // review-2d1a-4 사-3: it sets the health — a test command, so refused at once when testcmds.on is gone
            if (!AIBody.TestCommandsOn) { why = "testcmds.on 없음(시험 명령 꺼짐)"; return TestWait.Error; }
            var r = Player(member, out var a, out Entity p, out why);
            if (r != TestWait.Met) return r;
            if (!Enum.TryParse(kind, true, out ObjectID k) || k == ObjectID.None) { why = $"모르는 적 '{kind}'"; return TestWait.Error; }
            if (first) { _ohChangeAt = now; _ohLowers = 0; }
            using (AIAgent.Enter(a))
            {
                if (!AIBody.TestOneHitNow(Server, p, k, now, out int hp, out int target, out string note, out string owhy)) { why = $"{k}의 한 대를 셈하지 못함: {owhy}"; return TestWait.Error; }
                switch (AITestScriptRules.OneHitSettle(hp, target, now - _ohChangeAt, _ohLowers))
                {
                    case AITestScriptRules.OneHitStep.Met:
                        AIPlayerSpikeMod.Log($"TEST-ONLY wait onehit settled: AI health {hp} ({note} hitsICanTake={AICombatFacts.HitsICanTake(hp, target)}) lowered {_ohLowers} time(s) after the command");
                        return TestWait.Met;
                    case AITestScriptRules.OneHitStep.Lower:
                        AIBody.TestSetHp(Server, p, target);
                        _ohLowers++; _ohChangeAt = now;
                        AIPlayerSpikeMod.Log($"TEST-ONLY wait onehit lower #{_ohLowers}: AI health {hp} -> {target} ({note}) — the armour read at {hp} gives a smaller hit");
                        return TestWait.NotYet;
                    case AITestScriptRules.OneHitStep.Wait:
                        return TestWait.NotYet;
                    default:
                        why = hp <= 0 ? "체력 0" : $"{AITestScriptRules.OneHitMaxLowers}번 낮춰도 체력 {hp} > 한 대 {target} ({note})";
                        return TestWait.Error;
                }
            }
        }
    }
}
