// AIPlayerSpike — throwaway experiment.
// Question: can a mod spawn a second, connection-backed player (for an AI) inside the host's
// own process, name it "Claude", and make it walk — without a second game window?
//
// Route: Netcode thin-client world (the game's own unused ThinClientConnectSystem does the
// connect / PlayerConnectRequestRPC / StartGameRPC handshake). The game's driver constructor
// cannot be reused for a second client world (it re-initialises the host client's shared
// PugNetworkInterface and both would share 127.0.0.1:7777), so this mod gives the thin world its
// own PugNetworkInterface on 127.0.0.1:7778 and pumps its packets to/from the server interface
// in a Harmony prefix on NetworkingManager.ServerNetworkUpdate.
//
// Every step logs with the prefix [AIPlayerSpike] to Player.log.
//
// AI character data: the AI does NOT reuse the host's character. It has its own CharacterData per world
// (appearance, inventory, skills, ...) in <persistentDataPath>/AIPlayers/<world ServerGuid>/<name>.json, created
// like a brand-new character on first use, swapped in server-side when the thin client's StartGameRPC is
// deserialised, and written back from the server player entity periodically and on leave.
//
// Body skills (AIBody.cs): one input executor; idle = stand still. Test commands (host only): /ai look, inv,
// goto me|x z, mine [x z|ore], stop, walktest (old STEP3 pattern), route a|b (diagnostic input route).
//
// Scripts choose an action from what the AI sees and run the matching body skill.
//
// Several AI characters (AIAgents.cs, 2026-11-04): one per chatroom member (claude, gpt, gemini, grok), each its own thin
// world on 127.0.0.1:7778+i, character file, playerGuid, memory and brain. Commands take a member: "/ai gemini goal 탐험",
// "/ai on gemini", "/ai all stop"; without one they go to the default character (Claude when it is in the world).
// settings.json: {"members": ["claude", "gemini"]} (an old {"aiEnabled": true} reads as ["claude"]).
//
// Participation is per world and OFF by default: the host types "/ai on", "/ai off" or "/ai" (status) in chat.
// The setting is kept in <persistentDataPath>/AIPlayers/<world ServerGuid>/settings.json. The command is caught
// in the host's own process before it is sent, so only the host can use it and other players never see it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Pug.Properties;
using PugMod;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.NetCode;
using Unity.Networking.Transport;
using Unity.Networking.Transport.Utilities;
using Unity.Transforms;
using UnityEngine;

public partial class AIPlayerSpikeMod : IMod
{
    // ---- per-character state (multi-AI): every field below lives in one State per AI character (AIAgent.Cur).
    internal sealed class State
    {
        public Stage _stage = Stage.WaitingForHostedGame;
        public float _stageSince;
        public float _readsWaitedFrom = -1f;   // since when the join waits only for its reads (-1: it does not)
        public float _countdownStart;
        public float _countdownDelay = StartDelaySeconds;
        public World _thinWorld;
        public PugNetworkInterface ThinIf;
        public bool PumpEnabled;
        public long PacketsServerToThin;
        public long PacketsThinToServer;
        public long PacketsDropped;
        public bool RenameWindowOpen;
        public bool SwapDone;
        public int RenamePatchHits;
        public UnityEngine.Hash128 AiPlayerGuid;
        public StartGameRPC AiGuidHolder;
        public bool AiGuidSet;
        public float _lastAiSave;
        public Entity _thinConnection = Entity.Null;
        public int _thinNetworkId = -1;
        public Entity _serverPlayer = Entity.Null;
        public Entity _thinInputEntity = Entity.Null;
        public float _walkStart;
        public float3 _walkStartPos;
        public bool _serverSideInputFallback;
        public bool _fallbackChecked;
    }
    internal static State StateOf(AIAgent a) => a.Get<State>(AISlot.Mod);
    private static State S => StateOf(AIAgent.Cur);

    // The character being ticked / addressed (multi-AI: AIAgents.cs). Claude outside a character scope.
    private static string AiName => AIAgent.Cur.Name;
    private static string AiCharacterGuid => AIAgent.Cur.CharacterGuid;
    private const float StartDelaySeconds = 10f;   // after entering a world where the AI is on
    private const float ToggleDelaySeconds = 3f;   // after "/ai on"
    private const float JoinStaggerSeconds = 4f;   // between characters joining at the same time
    private const float StageTimeoutSeconds = 30f;

    internal static NetworkEndpoint ThinEndpoint => AIAgent.Cur.Endpoint;   // 127.0.0.1:7778 + member index
    internal static State St => S;   // for the driver constructor (needs the interface by ref)

    internal enum Stage
    {
        WaitingForHostedGame,
        Disabled,           // in a hosted world where the AI is off; waiting for "/ai on"
        CountingDown,
        ThinWorldCreated,
        Connected,
        Accepted,
        StartGameSent,
        PlayerSpawned,
        Walking,
        Stopped,
    }

    private static Stage _stage { get => S._stage; set => S._stage = value; }
    private static float _stageSince { get => S._stageSince; set => S._stageSince = value; }
    private static float _countdownStart { get => S._countdownStart; set => S._countdownStart = value; }
    private static float _countdownDelay { get => S._countdownDelay; set => S._countdownDelay = value; }
    private static bool _worldIdWaitLogged;
    private static readonly Queue<string> _pendingReplies = new Queue<string>();
    private static MethodInfo _renderChatText;
    private static bool _chatDirectTried;
    private static MethodInfo _allocChatText;
    private static MethodInfo _addChatText;
    private static FieldInfo _chatInputActive;
    private static bool _chatDirectFallbackLogged;
    internal static bool ChatPatched;
    private static World _thinWorld { get => S._thinWorld; set => S._thinWorld = value; }
    private static Harmony _harmony;
    private static bool _patched;

    // Thin client transport state (shared with the Harmony pump).
    internal static PugNetworkInterface ThinIf { get => S.ThinIf; set => S.ThinIf = value; }
    internal static bool PumpEnabled { get => S.PumpEnabled; set => S.PumpEnabled = value; }
    internal static long PacketsServerToThin { get => S.PacketsServerToThin; set => S.PacketsServerToThin = value; }
    internal static long PacketsThinToServer { get => S.PacketsThinToServer; set => S.PacketsThinToServer = value; }
    internal static long PacketsDropped { get => S.PacketsDropped; set => S.PacketsDropped = value; }
    private static FieldInfo _serverNetIfField;
    private static bool _pumpErrorLogged;

    // Character-data swap window (open from thin world creation until the AI player spawns).
    internal static bool RenameWindowOpen { get => S.RenameWindowOpen; set => S.RenameWindowOpen = value; }
    internal static bool SwapDone { get => S.SwapDone; set => S.SwapDone = value; }
    internal static int RenamePatchHits { get => S.RenamePatchHits; set => S.RenamePatchHits = value; }

    // Per-world AI identity. The thin client's playerGuid is Hash128.Parse(thinWorld.Name) (ThinClientConnectSystem),
    // so the thin world is named after a guid derived from (world ServerGuid, AI name): the same AI rejoins a given
    // world as the same server player entity. The server swaps character data only for this guid.
    internal static string WorldId;
    // the world id read again for the hosted world now (Update, before the base area's frame): false out of the hosted game, and
    // when the server world changed, until ServerGuidCD reads — WorldId itself keeps the last world's (leaving saves under it)
    static bool _worldIdFresh; static World _worldIdServer;
    /// <summary>The hosted world's id once read for it (null before: the first frames of a world, ServerGuidCD not readable yet).</summary>
    internal static string WorldIdNow => _worldIdFresh ? WorldId : null;
    internal static int HostCommandSeq;   // 제작쪽 검수 2 N1: +1 per host /ai command (AIPlanner.OnHostGoal keys a host goal by it)
    internal static UnityEngine.Hash128 AiPlayerGuid { get => S.AiPlayerGuid; set => S.AiPlayerGuid = value; }
    internal static StartGameRPC AiGuidHolder { get => S.AiGuidHolder; set => S.AiGuidHolder = value; } // AiPlayerGuid converted exactly as the game stores it in StartGameRPC
    internal static bool AiGuidSet { get => S.AiGuidSet; set => S.AiGuidSet = value; }

    // AI character persistence.
    private const float SaveIntervalSeconds = 60f;
    private static float _lastAiSave { get => S._lastAiSave; set => S._lastAiSave = value; }

    // Spawn / walk state.
    private static Entity _thinConnection { get => S._thinConnection; set => S._thinConnection = value; }
    private static int _thinNetworkId { get => S._thinNetworkId; set => S._thinNetworkId = value; }
    private static Entity _serverPlayer { get => S._serverPlayer; set => S._serverPlayer = value; }
    private static Entity _thinInputEntity { get => S._thinInputEntity; set => S._thinInputEntity = value; }
    private static float _walkStart { get => S._walkStart; set => S._walkStart = value; }
    private static float3 _walkStartPos { get => S._walkStartPos; set => S._walkStartPos = value; }
    private static bool _serverSideInputFallback { get => S._serverSideInputFallback; set => S._serverSideInputFallback = value; }
    private static bool _fallbackChecked { get => S._fallbackChecked; set => S._fallbackChecked = value; }

    // Inside a character scope every line carries "@<Name>" (several AIs write to the same Player.log).
    private static string Who => AIAgent.InScope != null ? "@" + AIAgent.InScope.Name + " " : "";

    private static readonly System.Collections.Generic.Dictionary<string, int> _profIds = new System.Collections.Generic.Dictionary<string, int>();   // 3-지연.md
    // logbg (2026-11-14, log-stall.md 6절 1b, report logbg-impl-1.md): Unity writes Player.log synchronously on the thread
    // that calls Debug.Log, and on this PC every C: file write stalls 30–250 ms on a 0.68 / 1.36 s grid while that stall is
    // on (no stack traces are involved: this build logs none). So the main thread only makes the line — the game time and
    // the member are main-thread state, the text is exactly what was printed before — and posts it; one writer thread
    // (Core/AILogQueue.cs) calls Debug.Log / Debug.LogError with it, in the order posted. Debug.Log is thread safe in Unity
    // 6000.0 (DebugLogHandler.Internal_Log is [ThreadAndSerializationSafe]); a line logged off the main thread reaches only
    // Application.logMessageReceivedThreaded, which is what every handler in this game uses (Sentry, PlayFab, Quantum
    // Console; nothing subscribes to logMessageReceived). Errors go the same way (the mod's order stays; see the report).
    // Flushed with a time limit at world leave (DisposeThinWorld) and at quit; Shutdown's Stop runs only at a mod reload /
    // unload (the game's loader calls IMod.Shutdown from Loader.Reset only, never when the game quits).
    // 구현 2 (review 1): the quit handler is the first Application.quitting handler (hooked at the first line, EarlyInit),
    // so the handlers after it (AIRecords "RECWRITE: flush (quit)", AISceneLog "SCENE-STATS") log later: from the quit on,
    // every line is flushed right after its post (1 s at most; the game is closing, no frame to keep). After one flush
    // that did not finish, the lines are only posted (a stuck writer must not cost a second per line).
    internal static readonly AILogQueue LogQ = new AILogQueue((kind, line) => { if (kind == AILogQueue.KError) Debug.LogError(line); else Debug.Log(line); });
    private static bool _logQuitHooked, _quitting, _quitFlushGaveUp;
    private static void Emit(int kind, string line)
    {
        string notice = LogQ.Post(kind, line);   // a lock and an enqueue
        if (notice != null) LogQ.Post(AILogQueue.KLog, $"[AIPlayerSpike] t={Time.realtimeSinceStartup:F1} {notice}");   // rare: dropped lines, a long queue, a writer given up
        if (!_logQuitHooked) { _logQuitHooked = true; try { Application.quitting += OnQuitLog; } catch { } }
        if (_quitting && !_quitFlushGaveUp && !FlushLog("quit", 1000)) _quitFlushGaveUp = true;
    }
    private static void OnQuitLog()
    {
        _quitting = true;
        if (!FlushLog("quit", 1000)) _quitFlushGaveUp = true;
    }
    // the lines posted so far are in Player.log (at most timeoutMs). When they are not, one line says so — written at once
    // on this thread past the queue (구현 2, review 2: behind a stuck writer it would never show)
    internal static bool FlushLog(string why, int timeoutMs)
    {
        try
        {
            if (LogQ.Flush(timeoutMs)) return true;
            LogQ.WriteDirect(AILogQueue.KLog, $"[AIPlayerSpike] t={Time.realtimeSinceStartup:F1} LOGQ: flush ({why}) NOT finished in {timeoutMs} ms ({LogQ.Queued} lines still queued; this line is written past them)");
        }
        catch { }
        return false;
    }
    // 기억 SQLite B0b (2026-11-23, AIMemSql): one line written at once on the calling thread past the queue (LogQ.WriteDirect),
    // after a short wait for what is queued so it keeps its place while the log writer is well — the memory database's stop
    // and close lines, which must show at the game's exit and behind a stuck log writer too. Any thread: t is the caller's
    // (no Unity call here but the sink's Debug.Log, thread safe)
    internal static void LogDirect(float t, string msg)
    {
        // review S1: from the quit on every posted line is flushed already (Emit) — no second wait at the exit
        try { if (!_quitting) LogQ.Flush(200); LogQ.WriteDirect(AILogQueue.KLog, $"[AIPlayerSpike] t={t:F1} {msg}"); } catch { }
    }
    // 구현 2 (review 6): AIPlayers/logsync.on (AITestSwitches) — every line written on the main thread at once, as before
    // logbg, for crash hunting (the frame waits for the disk again). What is queued is written first (by the writer
    // thread, which then ends: 구현 3). It is read at AITestSwitches.Refresh (a brain tick): lines before the first Refresh
    // (EarlyInit, joining) go through the writer thread even when logsync.on is there from the start.
    internal static void SetLogSync(bool on)
    {
        if (on) FlushLog("logsync.on", 1000);
        LogQ.Inline = on;
    }

    private static volatile bool _verboseLog;
    public static bool VerboseLog => _verboseLog;
    internal static void SetVerboseLog(bool on) => _verboseLog = on;

    public static void Log(string msg)
    {
        if (!_verboseLog) return;
        LogInfo(msg);
    }

    public static void LogInfo(string msg)
    {
        // 3-지연.md: their time and count go to the frame profiler ("log" is now the main thread's part: making the line
        // and the post; the write itself is the writer thread's, in the LOGQ 30 s line)
        using (AIFrameProf.S("log")) Emit(AILogQueue.KLog, $"[AIPlayerSpike] t={Time.realtimeSinceStartup:F1} {Who}{msg}");
        AIFrameProf.Logged(msg.Length);
    }

    public static void LogError(string msg, Exception e = null)
    {
        using (AIFrameProf.S("log")) Emit(AILogQueue.KError, $"[AIPlayerSpike] t={Time.realtimeSinceStartup:F1} {Who}ERROR {msg}" + (e != null ? "\n" + e : ""));
        AIFrameProf.Logged(msg.Length);
    }

    // Is this server entity one of the AI characters' players (any member)? Used to find the human host.
    internal static bool IsAiPlayer(Entity e) => AiAgentOf(e) != null;

    internal static bool IsKnownAiPlayer(Entity e)
    {
        if (e == Entity.Null) return false;
        foreach (var a in AIAgent.All)
            if (a.Peek<State>(AISlot.Mod)?._serverPlayer == e) return true;
        return false;
    }
    // 폭발 벽 2차: the AI character whose player this server entity is (null: a person or nothing)
    internal static AIAgent AiAgentOf(Entity e)
    {
        if (e == Entity.Null) return null;
        foreach (var a in AIAgent.All) if (StateOf(a)._serverPlayer == e) return a;
        return null;
    }

    // Members whose character is in the world now (joined and driven).
    internal static List<AIAgent> Joined()
    {
        var l = new List<AIAgent>();
        foreach (var a in AIAgent.All) if (StateOf(a)._stage == Stage.Walking) l.Add(a);
        return l;
    }

    internal static bool IsJoined(AIAgent a) => StateOf(a)._stage == Stage.Walking && StateOf(a)._serverPlayer != Entity.Null;
    internal static Entity ServerPlayerOf(AIAgent a) => StateOf(a)._serverPlayer;

    public void EarlyInit()
    {
        try { _verboseLog = File.Exists(Path.Combine(Application.persistentDataPath, "AIPlayers", "log.on")); } catch { _verboseLog = false; }
        LogInfo("EarlyInit: mod loaded. In a world this process hosts, the AI joins only if it is turned on for that world " +
            $"(chat: /ai on | /ai off | /ai). Default is off. Verbose log: {(_verboseLog ? "ON (AIPlayers/log.on)" : "OFF (create AIPlayers/log.on for full logs)")}.");
        AIReportRelevance.Info = ReportItemFacts;
        AIHandCapabilities.RegisterMiningWeaponCheck(AIMiningData.TryCheckMiningWeapon);
        AITunnel.ExtraDataMiningBonus = AIMiningData.DataMiningBonus;
        AITunnel.PlanBatch.FrameClock = () => Time.frameCount;
        AITileReader.DamageFloorPredicate = AIHazardStep.IsDamageFloor;
        AIGoals.HostKoreanItemLookup = AIKoreanItems.Lookup;
        // the judge members (base_area · base_plan · farm_plan): this world's members on, in the members' table order
        AIBaseAreaFlow.WorldMembers = () => { var on = AIWorldSettings.Members(AIPlayerSpikeMod.WorldId); var l = new List<(string, string)>(); foreach (var a in AIAgent.All) if (on.Contains(a.Id)) l.Add((a.Id, a.Name)); return l; };
        AIExpedition.ValuablePath = () => string.IsNullOrEmpty(WorldId) ? null : Path.Combine(AIMemory.CharDir(WorldId), ValuableStore.FileName);
        AIPlanner.AvoidPath = () => string.IsNullOrEmpty(WorldId) ? null : Path.Combine(AIMemory.CharDir(WorldId), AvoidStore.FileName);   // 실기 D7
        AIPlanner.LockPath = () => string.IsNullOrEmpty(WorldId) ? null : Path.Combine(AIMemory.CharDir(WorldId), BagLockStore.FileName);
        AIPlanner.HotbarPinPath = () => string.IsNullOrEmpty(WorldId) ? null : Path.Combine(AIMemory.CharDir(WorldId), HotbarPinStore.FileName);
        AIGearSets.SetPath = () => string.IsNullOrEmpty(WorldId) ? null : Path.Combine(AIMemory.CharDir(WorldId), GearSetBook.FileName);
        // 기록 쪽 엮기 M2 L9 (2026-11-15): the world talk also on disk, AIPlayers/<world>/chat.jsonl (Core/AIChatLog AIChatFile),
        // only while this process hosts the world, through the shared record writer (its thread; never the main thread's IO)
        var chatFile = new AIChatFile
        {
            WorldDir = () => !InHostedGame(out _) || string.IsNullOrEmpty(WorldId) ? null : Path.Combine(Application.persistentDataPath, "AIPlayers", WorldId),
            WorldId = () => WorldId ?? "",
            NameOf = id => AIAgent.ById(id)?.Name ?? id,
            Log = m => Log(m),
        };
        chatFile.Append = (path, text) => AIRecords.Writer.Append(path, text, AIRecordWriter.Utf8, 0, null, null, chatFile.Failed);
        chatFile.Wrote = AIMemSql.Utter;   // 기억 SQLite B5 W9: each line to the memory database too (nothing with memsql.off: AIMemSql.WorldOn)
        AIPlanner.Chat.File = chatFile;
        // 기억고침묶음 2 (사용자 결정 2026-11-25): each talk line keeps who was in the world as it was said (IsJoined: walking with a
        // server player — not a member turned off by /ai off, nor one still joining); a report shows a member only those lines.
        // 검수 반영 (HEAD 2026-11-25): a member held by /ai hold does not hear either — as the memory's audience (AIExperience.ChatExtra:
        // AIChatReplay.ClockRuns(in the world, AITestControl.HoldsBody))
        AIPlanner.Chat.PresentNow = () =>
        {
            var l = new List<string>();
            foreach (var a in AIAgent.All)
            {
                if (!IsJoined(a)) continue;
                bool held; using (AIAgent.Enter(a)) held = AITestControl.HoldsBody;
                if (AIChatReplay.ClockRuns(true, held)) l.Add(a.Id);
            }
            return l;
        };
    }

    // Game object data for the automatic report filter (Core/AIExpeditionRules.cs AIReportRelevance).
    private static AIReportRelevance.ItemFacts ReportItemFacts(string item)
    {
        try
        {
            if (!Enum.TryParse(item, out ObjectID id) || id == ObjectID.None) return null;
            ObjectInfo info = PugDatabase.GetObjectInfo(id);
            if (info == null) return null;
            var requires = new List<string>();
            if (info.requiredObjectsToCraft != null) foreach (var r in info.requiredObjectsToCraft) requires.Add(r.objectID.ToString());
            bool isOre = info.tileType == PugTilemap.TileType.ore;
            var world = isOre && Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            return new AIReportRelevance.ItemFacts
            {
                Type = info.objectType.ToString(), Rarity = (int)info.rarity, Requires = requires.ToArray(),
                IsOre = isOre,
                OreToolLevel = isOre && (int)info.rarity < AIReportRelevance.ValuableRarity
                    ? AIMiningData.TryGetCachedOreToolTierLevel(world, id) : 0,
            };
        }
        catch { return null; }
    }

    public void Init()
    {
    }

    public void ModObjectLoaded(UnityEngine.Object obj)
    {
    }

    public bool CanBeUnloaded()
    {
        return true;
    }

    public void Shutdown()
    {
        LogInfo("Shutdown: unloading mod");
        AIHandCapabilities.RegisterMiningWeaponCheck(null);
        AITunnel.ExtraDataMiningBonus = null;
        AITunnel.PlanBatch.FrameClock = null;
        AIGoals.HostKoreanItemLookup = null;
        AIBaseAreaFlow.WorldMembers = null;
        try { AIDecisionsApi.FlushUsage(); } catch (Exception e) { LogError("usage flush failed", e); }   // 7-실기2분석 A1: the last usage stays
        AIChatScreenLayer.Shutdown();
        AIInfoPanel.Shutdown();
        AIPerf.Shutdown();
        DisposeAll("mod shutdown");
        AIRecords.Stop("mod shutdown");   // 기록쓰기분리 condition 4: the records queued by the leaving (each DisposeThinWorld flushed too) are on disk
        AISceneLog.Close("mod shutdown", 1000);   // scene replay S0: SCENE-STATS and the play file's end
        if (_harmony != null)
        {
            try { _harmony.UnpatchSelf(); } catch (Exception e) { LogError("unpatch failed", e); }
            _harmony = null;
            _patched = false;
        }
        AIChatWindow.RestoreColorTags();   // before the game font comes back: lines lose their colour tags (채팅-멤버색)
        AICompactFont.Shutdown();
        AIFileFlags.Stop();   // logbg: the switch poll thread
        LogQ.Stop(1000);   // logbg: last, after every line of the shutdown: what is queued is in Player.log (1 s at most + 1 s join; a mod reload / unload only — at quit OnQuitLog flushes)
    }

    public void Update()
    {
        // scene replay S0 formal run: the writer's messages (the play's SCENE-STATS at its close) reach the Player.log
        // every frame, also after the last AI left (the brain loop that pumped them no longer runs then)
        try { using (AIFrameProf.Top("scenes.pump")) AISceneLog.Pump(); } catch (Exception e) { LogError("scenes: log pump failed", e); }
        try { using (AIFrameProf.Top("records.pump")) AIRecords.Pump(); } catch (Exception e) { LogError("records: pump failed", e); }   // 기록쓰기분리: the writer thread's notes (rotations, slow writes, failures)
        try { string fw = AIFileFlags.Watch.TakeNotice(); if (fw != null) Log(fw); } catch { }   // logbg 구현 2: the switch poll thread restarted / given up (once)
        bool hosted = false;
        World server = null;
        try { hosted = InHostedGame(out server); } catch (Exception e) { LogError("hosted-game check failed", e); }
        // the world id before the base area's frame (the members' ticks set it only after it): a new world is not entered by the last one's id
        try { FreshWorldId(hosted, server); } catch (Exception e) { LogError("world id read failed", e); }
        // TEST ONLY (치트모드-전투보완): the test states that stay on, once per frame before the members' ticks
        try { AITestControl.Frame(hosted, server); } catch (Exception e) { LogError("test control frame failed", e); }
        // 기지범위LLM S4 C5: the base area state (AIBaseArea.Frame: a started area read goes on first, as since C4; the rest only with
        // the switch on — on unless AIPlayers/basearea.off is there; off, nothing is read, nothing is asked)
        using (AIFrameProf.Top("basearea.frame"))
            try { AIBaseArea.Frame(hosted, server); } catch (Exception e) { LogError("basearea frame failed", e); }
        // 모드성능 S3 (설계 4-2 3, 5-1): the shared path worker before the members' ticks — the home distance maps in lanes (the combat lane
        // first, borrowing the preparations' share it takes this frame), within Path(T) of the frame
        if (hosted)
        {
            _wasHostedForDebt = true;
            if (!string.IsNullOrEmpty(WorldIdNow)) AIDigFillDebtBook.EnsureWorld(WorldIdNow, Time.realtimeSinceStartup);
            try { using (AIFrameProf.Top("path")) AIPathWorker.Frame(server); } catch (Exception e) { LogError("path worker frame failed", e); }
            if (!string.IsNullOrEmpty(WorldIdNow)) try { AIFarmPlotBook.ObserveHostHoe(server); } catch (Exception e) { LogError("farm: host hoe observe failed", e); }
            if (!string.IsNullOrEmpty(WorldIdNow)) try { AIFacilityDeath.Frame(server); } catch (Exception e) { LogError("facility death frame failed", e); }
            if (!string.IsNullOrEmpty(WorldIdNow)) try { AIBagLedger.Frame(server); } catch (Exception e) { LogError("bag ledger frame failed", e); }
            if (!string.IsNullOrEmpty(WorldIdNow)) try { AIHubPolicyGame.Frame(server); } catch (Exception e) { LogError("hub policy frame failed", e); }
            if (!string.IsNullOrEmpty(WorldIdNow)) try { AIFacilityPickup.Frame(server, Manager.ecs != null ? Manager.ecs.ClientWorld : null); } catch (Exception e) { LogError("facility pickup frame failed", e); }
        }
        else
        {
            AIHubPolicyGame.Reset();
        }
        // Every member has its own state machine; members that are off just sit in Stage.Disabled.
        // charsave 구현 3 (review G2): out of the hosted game every member leaves this frame — one records flush after the last
        if (!hosted) LeaveGroupBegin();
        try {
        foreach (var a in AIAgent.All)
        {
            using (AIAgent.Enter(a))
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // 3-지연.md: each character's whole tick is a top section of the frame profiler (any stage), with its state
                if (!_profIds.TryGetValue(a.Name, out int pid)) _profIds[a.Name] = pid = AIFrameProf.Id("ai:" + a.Name, true);
                AIFrameProf.EcsFirstOpen(true);   // waitdiag: this tick's first position read is timed as ecs.first
                using (new AIFrameProf.Scope(pid))
                try
                {
                    Tick(hosted, server);
                }
                catch (Exception e)
                {
                    LogError($"exception in stage {_stage}; stopping this character", e);
                    SetStage(Stage.Stopped);
                }
                AIFrameProf.EcsFirstOpen(false);
                double tickMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (_stage == Stage.Walking)
                {
                    a.TickMsSum += tickMs; a.TickN++; if (tickMs > a.TickMsMax) a.TickMsMax = tickMs;
                    AIFrameProf.AgentState(a.Name, AIBrain.Preparing, AIPlanner.OnTheWay);
                }
            }
        }
        } finally { if (!hosted) LeaveGroupEnd("left the hosted game"); }
        if (!hosted && (_wasHostedForDebt || AIDigFillDebtBook.HasPendingFlush || PendingBaseWallBook.Count > 0))
        {
            bool flushed = AIDigFillDebtBook.FlushForLeaving("left the hosted game", clearAfter: true);
            PendingBaseWallBook.ClearAll("left the hosted game");
            if (flushed) DigFillDebt.ClearAll();
            _wasHostedForDebt = false;
        }
        try { using (AIFrameProf.Top("ui.hint")) AIChatHint.Frame(hosted); } catch (Exception e) { LogError("chat hint failed", e); }   // hint only in our own world (검수 작은 지적 5)
        try { using (AIFrameProf.Top("ui.chat")) AIChatScreenLayer.Frame(hosted); } catch (Exception e) { LogError("chat screen layer failed", e); }
        try { using (AIFrameProf.Top("ui.panel")) AIInfoPanel.Frame(hosted, server); } catch (Exception e) { LogError("AI info UI failed", e); }
        try { AIPlanner.BridgeProbeFrame(Time.realtimeSinceStartup); } catch (Exception e) { LogError("bridge probe failed", e); }
        if (hosted)
        {
            using (AIFrameProf.Top("replies.flush")) FlushReplies();
            try { AIPerf.Frame(server); } catch (Exception e) { LogError("perf sample failed", e); }
        }
    }

    // charsave 구현 3 (review G2): members leaving together (DisposeAll, the host out of the hosted game) post their leave
    // saves and the records are flushed once after the last of them (one full wait, 5 s at most, not 5 s per member on a
    // stuck disk); a member leaving alone (/ai off, a restart) flushes in its own DisposeThinWorld as before.
    private static bool _wasHostedForDebt;
    private static int _leaveGroup;
    private static bool _leaveGroupPosted;
    private static void LeaveGroupBegin() { _leaveGroup++; }
    private static void LeaveGroupEnd(string reason)
    {
        if (--_leaveGroup > 0) return;
        _leaveGroup = 0;
        if (!_leaveGroupPosted) return;
        _leaveGroupPosted = false;
        AIRecords.Flush("leaving (" + reason + ", every member)");
        FlushLog("leaving", 500);
    }

    // Leave with every character (save + dispose each thin world).
    internal static void DisposeAll(string reason)
    {
        LeaveGroupBegin();   // charsave 구현 3 (review G2): every leave save posted first, then one records flush
        try
        {
            foreach (var a in AIAgent.All)
            {
                using (AIAgent.Enter(a))
                {
                    try { DisposeThinWorld(reason); } catch (Exception e) { LogError("dispose failed", e); }
                }
            }
            AIShare.Clear();
            AIShare.ChestSortClear();
            if (AIRecords.Writer.Done < AIRecords.Writer.Posted) _leaveGroupPosted = true;
        }
        finally { LeaveGroupEnd(reason); }
        AIWallData.ClearHostPlacementQuery();
        AIPlaceSpot.ClearRefused();
        AITunnel.ClearPools();
        AITravelSave.ClearSpare();
        AIPlanner.DropReadAhead();
        AIPlanner.StationBoard.Clear();   // 시설 계획 겹침: the rows of base stations taken go with the world (whatever the switch)
        // the world's talk goes with the world (검수 F5); the line numbers keep counting, so "new" stays right
        AIPlanner.Chat.Clear();
        AIPlanner.ResetCoop();
        AIWarpRuntime.ResetWorld();
        AIHubPolicyGame.Reset();
        AIBaseTidyRun.ForgetUntold();
        AIMemory.ForgetWords();
        AITeammates.ResetHostStill();
        bool flushed = AIDigFillDebtBook.FlushForLeaving(reason, clearAfter: true);
        PendingBaseWallBook.ClearAll(reason);
        if (flushed) DigFillDebt.ClearAll();
        _wasHostedForDebt = false;
    }

    private static void SetStage(Stage s)
    {
        if (_stage != s)
        {
            Log($"stage {_stage} -> {s}");
        }
        _stage = s;
        _stageSince = Time.realtimeSinceStartup;
        S._readsWaitedFrom = -1f;
        if (s == Stage.Stopped) DropJoinReads();
        if (s == Stage.Stopped) try { AIPlanner.DropRequestForStopped(); } catch (Exception e) { LogError("dropping the stopped character's report failed", e); }
    }

    // Whether everything this member reads at its join (started in Step1) is there: it acts only then, so no first use waits for a file.
    private static bool JoinReadsReady(float now)
    {
        var l = new List<string>();
        void Look(string name, bool ok, string again)
        {
            if (again != null) Log($"JOIN-READ {AiName}: {name} read again ({again})");
            if (!ok) l.Add(name);
        }
        Look("travel memory", AITravel.ReadAheadSettled(out string t), t);
        Look("experience", AIExperience.ReadAheadSettled(out string e), e);
        Look("world bases", AIBase.BasesSettled(WorldId), null);
        Look("finds told and unused gear", AIPlanner.ReadAheadSettled(out string p), p);
        var s = S;
        if (l.Count > 0)
        {
            if (s._readsWaitedFrom < 0f) { s._readsWaitedFrom = now; Log($"JOIN-READ {AiName}: stands until its memory is read ({string.Join(", ", l)})"); }
            return false;
        }
        if (s._readsWaitedFrom >= 0f) Log($"JOIN-READ {AiName}: its memory is read, {now - s._readsWaitedFrom:F1} s later");
        s._readsWaitedFrom = -1f;
        return true;
    }

    // What this join read ahead and nobody took goes (a join again starts its own).
    private static void DropJoinReads() { AITravel.DropReadAhead(); AIExperience.DropReadAhead(); }

    private static bool InHostedGame(out World server)
    {
        server = null;
        if (Manager.main == null || Manager.ecs == null) return false;
        server = Manager.ecs.ServerWorld;
        return server != null && server.IsCreated
            && Manager.ecs.ClientWorld != null
            && Manager.sceneHandler != null && Manager.sceneHandler.isInGame
            && Manager.main.player != null;
    }

    private static void Tick(bool hosted, World server)
    {
        if (!hosted)
        {
            if (_thinWorld != null)
            {
                DisposeThinWorld("left the hosted game");
            }
            if (_stage != Stage.WaitingForHostedGame)
            {
                ResetState("left the hosted game");
                SetStage(Stage.WaitingForHostedGame);
            }
            return;
        }

        float now = Time.realtimeSinceStartup;
        switch (_stage)
        {
            case Stage.WaitingForHostedGame:
            {
                // Patch once per game session as soon as a hosted world is up, so the chat command works right away.
                InstallPatches();
                if (!TryGetWorldId(server, out string wid))
                {
                    if (!_worldIdWaitLogged)
                    {
                        _worldIdWaitLogged = true;
                        Log("hosted world is up but its ServerGuidCD is not readable yet; waiting");
                    }
                    break;
                }
                _worldIdWaitLogged = false;
                WorldId = wid;
                var members = AIWorldSettings.Members(wid);
                bool on = members.Contains(AIAgent.Cur.Id);
                LogInfo($"local player is in a hosted world (server world '{server.Name}', client world '{Manager.ecs.ClientWorld.Name}', world id={wid}). " +
                    $"AI '{AiName}' ({AIAgent.Cur.Id}) in this world: {(on ? "ON" : "OFF")} (members [{string.Join(",", members)}], setting {AIWorldSettings.PathFor(wid)}{(AIWorldSettings.Exists(wid) ? "" : ", absent = default off")}). " +
                    $"Chat command patch {(ChatPatched ? "installed" : "NOT installed")}.");
                if (on)
                {
                    // members join one after another (not in the same frame)
                    StartCountdown(StartDelaySeconds + JoinStaggerSeconds * members.IndexOf(AIAgent.Cur.Id));
                }
                else
                {
                    SetStage(Stage.Disabled);
                }
                break;
            }

            case Stage.Disabled:
                break;

            case Stage.CountingDown:
                if (now - _countdownStart >= _countdownDelay)
                {
                    Step1_CreateThinWorld(server);
                }
                break;

            case Stage.ThinWorldCreated:
            case Stage.Connected:
            case Stage.Accepted:
            case Stage.StartGameSent:
                Step1b_TrackHandshake(server);
                break;

            case Stage.PlayerSpawned:
                // Let the spawn-from-core animation finish before judging movement.
                if (now - _stageSince >= 5f && JoinReadsReady(now))
                {
                    // The server applies the inventory one frame after spawning; by now it is in place.
                    AICharacterStore.LogInventories(server, _serverPlayer);
                    AICharacterStore.EnsureWeaponOnce(server, _serverPlayer);
                    Step2_NameAndPrepareInput(server);
                }
                break;

            case Stage.Walking:
                Step3_Drive(server);
                if (now - _lastAiSave >= SaveIntervalSeconds)
                {
                    _lastAiSave = now;
                    AICharacterStore.SaveFromServer(server, _serverPlayer, "periodic");
                }
                break;

            case Stage.Stopped:
                break;
        }
    }

    // why: why this join ended (접속 끝 지시 처리, 2026-11-15): AIPlanner.Reset closes the open host instructions with it and
    // writes it as session_end's reason
    private static void ResetState(string why = "reset")
    {
        _thinConnection = Entity.Null;
        _thinNetworkId = -1;
        _serverPlayer = Entity.Null;
        _thinInputEntity = Entity.Null;
        _serverSideInputFallback = false;
        _fallbackChecked = false;
        RenameWindowOpen = false;
        AIBrain.Reset();
        AIBody.Reset();
        AICharacterStore.ResetWeaponCheck();
        AIVitals.Reset();
        AIPlanner.Reset(why);
        PacketsServerToThin = PacketsThinToServer = PacketsDropped = 0;
    }

    private static void StartCountdown(float delay)
    {
        _countdownStart = Time.realtimeSinceStartup;
        _countdownDelay = delay;
        LogInfo($"AI '{AiName}' will join in {delay}s");
        SetStage(Stage.CountingDown);
        // scene replay S0 formal run: the W field table before the first observation, its type caches in the background
        try { if (AISceneLog.On) AIWState.Prewarm(); } catch (Exception e) { LogError("scenes: prewarm failed", e); }
    }

    // The member names a mention can use (AIMention; in-game names, ids, Korean names) and 모두.
    private static List<MentionName> _mentionNames;

    private static void SetRoute(bool routeB)
    {
        _serverSideInputFallback = routeB;
        if (_thinWorld != null && _thinWorld.IsCreated)
        {
            var em = _thinWorld.EntityManager;
            if (em.Exists(_thinConnection) && em.HasComponent<CommandTarget>(_thinConnection))
            {
                em.SetComponentData(_thinConnection, new CommandTarget { targetEntity = routeB ? Entity.Null : _thinInputEntity });
            }
        }
        Log($"input route set to {(routeB ? "B (server-side input buffer)" : "A (thin-client commands)")}");
        Reply($"AI 입력 경로: {(routeB ? "B(서버 입력 버퍼, 진단용)" : "A(정상)")}");
    }

    private static void TurnOn(int order = 0)
    {
        if (WorldIdNow == null) { Reply($"AI {AiName}: 월드 정보를 아직 읽지 못함(조금 뒤 다시)."); return; }   // not the last world's setting
        AIWorldSettings.SetMember(WorldIdNow, AIAgent.Cur.Id, true);
        if (_stage == Stage.Disabled || _stage == Stage.Stopped)
        {
            if (_thinWorld != null)
            {
                DisposeThinWorld("restart after /ai on");
                AIDigFillDebtBook.FlushForLeaving("restart after /ai on", clearAfter: false);
            }
            ResetState("restart after /ai on");
            float delay = ToggleDelaySeconds + JoinStaggerSeconds * order;
            StartCountdown(delay);
            Reply($"AI {AiName} 켜짐: {delay:F0}초 뒤 들어옵니다. 이 월드에 저장됨.");
        }
        else
        {
            Reply($"AI {AiName}는 이미 켜져 있습니다. ({StageText()})");
        }
    }

    private static void TurnOff(World server)
    {
        if (WorldIdNow == null) { Reply($"AI {AiName}: 월드 정보를 아직 읽지 못함(조금 뒤 다시)."); return; }   // not the last world's setting
        bool wasOn = AIWorldSettings.Members(WorldIdNow).Contains(AIAgent.Cur.Id);
        AIWorldSettings.SetMember(WorldIdNow, AIAgent.Cur.Id, false);
        bool wasIn = _thinWorld != null;
        if (!wasOn && !wasIn && (_stage == Stage.Disabled || _stage == Stage.WaitingForHostedGame)) return;   // "/ai off" for all: quiet for members that were off
        if (wasIn)
        {
            // Kick the AI's connection on the server (the game then disables its player entity as for any player
            // who leaves), and save + dispose the thin world. DisposeThinWorld saves before tearing anything down.
            RequestServerDisconnect(server);
            DisposeThinWorld("turned off by host (/ai off)");
            AIDigFillDebtBook.FlushForLeaving("turned off by host (/ai off)", clearAfter: false);
        }
        ResetState("turned off by host (/ai off)");
        SetStage(Stage.Disabled);
        Reply(wasIn ? $"AI {AiName} 꺼짐: 저장하고 나갔습니다. 이 월드에 저장됨." : $"AI {AiName} 꺼짐. 이 월드에 저장됨.");
    }

    private static void RequestServerDisconnect(World server)
    {
        try
        {
            if (server == null || !server.IsCreated || _serverPlayer == Entity.Null) return;
            var sem = server.EntityManager;
            if (!sem.Exists(_serverPlayer) || !sem.HasComponent<PlayerGhost>(_serverPlayer)) return;
            Entity conn = sem.GetComponentData<PlayerGhost>(_serverPlayer).connection;
            if (conn != Entity.Null && sem.Exists(conn) && !sem.HasComponent<NetworkStreamRequestDisconnect>(conn))
            {
                sem.AddComponentData(conn, new NetworkStreamRequestDisconnect { Reason = NetworkStreamDisconnectReason.ConnectionClose });
                LogInfo($"AI leave: requested server-side disconnect of the AI connection {conn}");
            }
        }
        catch (Exception e)
        {
            LogError("AI leave: server-side disconnect request failed", e);
        }
    }

    // Replies are shown on the host's chat on the next frame (after the game has echoed the typed command).
    // With several characters, a character's own messages start with "[Name] ".
    // kind (자연어 명령 합의 4, ChatPolicy): Status lines (the program's own progress: skill ended, goal set/done/stopped,
    // down, self-defence, "thinking", free time) go to the log only unless verbose is on; say, errors and answers to the
    // host's commands are shown. The default is Command (an answer to something the host typed).
    // repeatKey (실게임2 N6): an error notice that can come again and again (a retry) names its kind; the same kind is
    // shown once per character in five minutes, the rest go to the log only.
    private static readonly ChatRepeatGate _repeatGate = new ChatRepeatGate();

    // ---------------------------------------------------------------- Step 1: thin client world

    private static bool InstallPatches()
    {
        if (_harmony != null) return _patched; // patch at most once per game session
        _harmony = new Harmony("AIPlayerSpike");
        bool ok = true;

        _serverNetIfField = AccessTools.Field(typeof(NetworkingManager), "serverNetIf");
        Log($"patch: NetworkingManager.serverNetIf field {(_serverNetIfField != null ? "found" : "NOT FOUND")}");
        ok &= _serverNetIfField != null;

        ok &= TryPatch(AccessTools.Method(typeof(NetworkingManager), "ServerNetworkUpdate"),
            prefix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.ServerNetworkUpdatePrefix)));
        ok &= TryPatch(AccessTools.Method(typeof(ECSManager), "UnloadWorldsInternal"),
            prefix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.UnloadWorldsPrefix)));
        // Required: know which playerGuid the server is spawning (StartGameRPCSystem's spawn lambda), then swap the
        // deserialised character data only for the AI's guid.
        MethodInfo spawnLambda = FindStartGameSpawnLambda();
        Log($"patch: StartGameRPCSystem spawn lambda {(spawnLambda != null ? spawnLambda.DeclaringType.Name + "." + spawnLambda.Name : "NOT FOUND")}");
        ok &= TryPatch(spawnLambda,
            prefix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.SpawnLambdaPrefix)),
            postfix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.SpawnLambdaPostfix)));
        ok &= TryPatch(AccessTools.Method(typeof(SaveManager), nameof(SaveManager.GetCharacterDataFromSerialized)),
            postfix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.CharacterDataPostfix)));
        // Host chat command (/ai on|off|status). Not required for joining; without it the AI can only be switched by the file.
        ChatPatched = TryPatch(AccessTools.Method(typeof(NetworkCommSystem), nameof(NetworkCommSystem.SendChatMessage)),
            prefix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.ChatSendPrefix)));
        // @mention completion is Space in AIChatHint.Frame (채팅-멤버색, 2026-11-12); Tab closes the box as the game has it.
        // Closing the chat box empties the IME buffers the game leaves after Enter mid-composition (이전 말 남음 fix).
        // Not required: without it the game's own leftover stays.
        TryPatch(AccessTools.Method(typeof(ChatWindow), nameof(ChatWindow.Deactivate)),
            postfix: AccessTools.Method(typeof(AIChatHint), nameof(AIChatHint.DeactivatePostfix)));
        // The game's own chat notices also go to the world chat file (기록 쪽 엮기 M2 (나), Core/AIChatLog AIChatFile). Not
        // required: without it those notices are not in the file (the rest of it is).
        TryPatch(AccessTools.Method(typeof(ChatWindow), nameof(ChatWindow.AddInfoText), new[] { typeof(string[]), typeof(Rarity), typeof(ChatWindow.MessageTextType), typeof(bool) }),
            postfix: AccessTools.Method(typeof(AIPlayerSpikePatches), nameof(AIPlayerSpikePatches.InfoTextPostfix)));
        // Chat lines stay clear 7 s, then vanish over 1 s (채팅창 개선, AIChatWindow.cs). Not required: without it the
        // lines fade as the game has it.
        AIChatWindow.Patched(TryPatch(AccessTools.Method(typeof(ChatWindow), "LateUpdate"),
            postfix: AccessTools.Method(typeof(AIChatWindow), nameof(AIChatWindow.LateUpdatePostfix))));
        // Member colours in the chat window (채팅-멤버색, AIChatWindow.cs): the shown line gets colour tags, the chat
        // lines read them, coloured letters fade with the line. Not required: all three in, or no colour at all.
        bool colorRender = TryPatch(AccessTools.Method(typeof(PugText), nameof(PugText.Render), new[] { typeof(string), typeof(bool), typeof(bool), typeof(bool) }),
            prefix: AccessTools.Method(typeof(AIChatWindow), nameof(AIChatWindow.RenderPrefix)));
        bool colorTags = TryPatch(AccessTools.Method(typeof(PugText), "SetPugFont"),
            prefix: AccessTools.Method(typeof(AIChatWindow), nameof(AIChatWindow.SetPugFontPrefix)));
        bool colorFade = TryPatch(AccessTools.Method(typeof(PugTextEffectMaxFade), nameof(PugTextEffectMaxFade.PugTextEffectLateUpdate)),
            postfix: AccessTools.Method(typeof(AIChatWindow), nameof(AIChatWindow.FadePostfix)));
        AIChatWindow.ColorPatched(colorRender, colorTags, colorFade);

        TryPatch(AccessTools.Method(typeof(PugText), "SetPugFont"),
            prefix: AccessTools.Method(typeof(AICompactFont), nameof(AICompactFont.SetPugFontPrefix)));
        bool chatScreen = TryPatch(AccessTools.Method(typeof(PugText), "OnProfanityChecked"),
            postfix: AccessTools.Method(typeof(AIChatScreenLayer), nameof(AIChatScreenLayer.AfterRender)));
        chatScreen &= TryPatch(AccessTools.Method(typeof(PugText), "Clear"),
            prefix: AccessTools.Method(typeof(AIChatScreenLayer), nameof(AIChatScreenLayer.BeforeRelease)));
        chatScreen &= TryPatch(AccessTools.Method(typeof(PugText), "OnDisable"),
            prefix: AccessTools.Method(typeof(AIChatScreenLayer), nameof(AIChatScreenLayer.BeforeRelease)));
        AIChatScreenLayer.Patched(chatScreen);
        // Gate actual local player queries, including the first mouse-down frame and release outside the UI.
        // Fail closed: if any input hook cannot install, no interactive panel is created.
        bool uiInput = true;
        foreach (string name in new[] { "IsButtonCurrentlyDown", "WasButtonPressedDownThisFrame", "WasButtonReleasedThisFrame" })
            uiInput &= TryPatch(AccessTools.Method(typeof(PlayerInput), name),
                prefix: AccessTools.Method(typeof(AIInfoPanel), nameof(AIInfoPanel.ButtonPrefix)));
        uiInput &= TryPatch(AccessTools.Method(typeof(PlayerInput), "GetRawAxisInput"),
            prefix: AccessTools.Method(typeof(AIInfoPanel), nameof(AIInfoPanel.VectorPrefix)));
        uiInput &= TryPatch(AccessTools.Method(typeof(PlayerInput), "GetInputAxisValue", new[] { typeof(PlayerInput.InputAxisType), typeof(PlayerInput.InputAxisType) }),
            prefix: AccessTools.Method(typeof(AIInfoPanel), nameof(AIInfoPanel.VectorPrefix)));
        uiInput &= TryPatch(AccessTools.Method(typeof(PlayerInput), "GetInputAxisValue", new[] { typeof(PlayerInput.InputAxisType) }),
            prefix: AccessTools.Method(typeof(AIInfoPanel), nameof(AIInfoPanel.AxisPrefix)));
        uiInput &= TryPatch(AccessTools.Method(typeof(PlayerInput), "GetYAxisInput"),
            prefix: AccessTools.Method(typeof(AIInfoPanel), nameof(AIInfoPanel.AxisPrefix)));
        AIInfoPanel.Patched(uiInput);

        _patched = ok;
        return ok;
    }

    // The generated job in StartGameRPCSystem whose body is (in StartGameRPC req, in ReceiveRpcCommandRequest reqSrc)
    // and which calls SaveManager.GetCharacterDataFromSerialized. Found by signature, not by its generated name.
    private static MethodInfo FindStartGameSpawnLambda()
    {
        foreach (var t in typeof(StartGameRPCSystem).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
        {
            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (m.Name != "OriginalLambdaBody") continue;
                var ps = m.GetParameters();
                if (ps.Length == 2
                    && ps[0].ParameterType.IsByRef && ps[0].ParameterType.GetElementType() == typeof(StartGameRPC)
                    && ps[1].ParameterType.IsByRef && ps[1].ParameterType.GetElementType() == typeof(ReceiveRpcCommandRequest))
                {
                    return m;
                }
            }
        }
        return null;
    }

    private static bool TryPatch(MethodInfo target, MethodInfo prefix = null, MethodInfo postfix = null)
    {
        if (target == null)
        {
            LogError("patch target not found (prefix=" + prefix?.Name + " postfix=" + postfix?.Name + ")");
            return false;
        }
        try
        {
            _harmony.Patch(target,
                prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                postfix: postfix != null ? new HarmonyMethod(postfix) : null);
            Log($"patch: {target.DeclaringType?.Name}.{target.Name} patched");
            return true;
        }
        catch (Exception e)
        {
            LogError($"patch: {target.DeclaringType?.Name}.{target.Name} failed", e);
            return false;
        }
    }

    private static void Step1_CreateThinWorld(World server)
    {
        Log("STEP 1: create thin client world");
        if (!InstallPatches())
        {
            LogError("STEP 1 FAILED: required Harmony patches could not be installed");
            SetStage(Stage.Stopped);
            return;
        }

        Log($"STEP 1: DefaultGameObjectInjectionWorld='{World.DefaultGameObjectInjectionWorld?.Name}' existing thin worlds={ClientServerBootstrap.ThinClientWorlds.Count}");

        // Per-world identity: the world's own ServerGuidCD (generated once per world, saved inside the world).
        if (!TryGetWorldId(server, out string worldId))
        {
            LogError("STEP 1 FAILED: the server world has no ServerGuidCD; cannot tell which world this is, not joining");
            SetStage(Stage.Stopped);
            return;
        }
        WorldId = worldId;
        AiPlayerGuid = UnityEngine.Hash128.Compute("AIPlayerSpike:" + worldId + ":" + AiName);
        StartGameRPC holder = default;
        holder.playerGuid = AiPlayerGuid; // same conversion as ThinClientConnectSystem
        AiGuidHolder = holder;
        AiGuidSet = true;
        WorldInfo wi = null;
        try { wi = Manager.saves.GetWorldInfo(); } catch { }
        Log($"AI identity: world id (ServerGuidCD)={worldId} world name='{wi?.name}' worldInfo.guid={wi?.guid} world slot={Manager.saves.GetWorldId()} " +
            $"AI '{AiName}' playerGuid={AiPlayerGuid} (as StartGameRPC: {AiGuidHolder.playerGuid})");

        // The AI must join with its own (per-world) character, never with a copy of the host's.
        if (!AICharacterStore.Prepare(AiName, AiCharacterGuid, worldId))
        {
            LogError("STEP 1 FAILED: AI character data could not be loaded or created; not joining (would copy the host's character)");
            SetStage(Stage.Stopped);
            return;
        }
        // travelload (2026-11-16, prep368.md A1): this member's travel-memory.json of the world is read and parsed on a pool
        // thread from here; its first use (AITravel.Ensure, often inside a decision preparation) takes it
        AITravel.ReadAhead();
        AIExperience.ReadAhead();   // the experience files likewise (AIExperience.Rec takes them)
        AIBase.ReadAhead();   // mainfile A5: the world's bases (bases.json, else the first fill from the members' memory) likewise

        LogAllServerPlayers(server, "before the AI joins");

        var previous = NetworkStreamReceiveSystem.DriverConstructor;
        RenameWindowOpen = true;
        SwapDone = false;
        try
        {
            NetworkStreamReceiveSystem.DriverConstructor = new ThinClientDriverConstructor();
            _thinWorld = CreateNamedThinClientWorld(AiPlayerGuid.ToString());
        }
        catch (Exception e)
        {
            LogError("STEP 1 FAILED: ClientServerBootstrap.CreateThinClientWorld threw", e);
            SetStage(Stage.Stopped);
            return;
        }
        finally
        {
            NetworkStreamReceiveSystem.DriverConstructor = previous;
        }

        if (_thinWorld == null || !PumpEnabled)
        {
            LogError($"STEP 1 FAILED: thin world={_thinWorld?.Name ?? "null"} pumpEnabled={PumpEnabled} (driver constructor not called?)");
            SetStage(Stage.Stopped);
            return;
        }

        bool hasConnectSystem = _thinWorld.GetExistingSystem(typeof(ThinClientConnectSystem)) != SystemHandle.Null;
        bool hasSendCmd = _thinWorld.GetExistingSystem(typeof(CommandSendSystemGroup)) != SystemHandle.Null;
        var guid = UnityEngine.Hash128.Parse(_thinWorld.ToString());
        Log($"STEP 1 OK: created '{_thinWorld.Name}' flags={_thinWorld.Flags} systems={_thinWorld.Systems.Count} " +
            $"ThinClientConnectSystem={(hasConnectSystem ? "present" : "MISSING")} CommandSendSystemGroup={(hasSendCmd ? "present" : "MISSING")} " +
            $"thinEndpoint={ThinEndpoint} playerGuid(from world name)={guid} expected={AiPlayerGuid} hostGuid={Manager.saves.GetCharacterGuid()}");
        if (guid != AiPlayerGuid)
        {
            LogError($"STEP 1 FAILED: thin world name does not parse to the AI playerGuid ({guid} != {AiPlayerGuid}); not joining");
            DisposeThinWorld("playerGuid mismatch");
            AIDigFillDebtBook.FlushForLeaving("playerGuid mismatch", clearAfter: false);
            return;
        }
        AIPlanner.ReadAhead();
        SetStage(Stage.ThinWorldCreated);
    }

    // Same as ClientServerBootstrap.CreateThinClientWorld, but with our own name: the game derives the thin
    // client's playerGuid from the world name, so a fixed name gives a fixed playerGuid.
    private static World CreateNamedThinClientWorld(string name)
    {
        var world = new World(name, WorldFlags.GameThinClient);
        var systems = DefaultWorldInitialization.GetAllSystems(WorldSystemFilterFlags.ThinClientSimulation);
        DefaultWorldInitialization.AddSystemsToRootLevelSystemGroups(world, systems);
        ScriptBehaviourUpdateOrder.AppendWorldToCurrentPlayerLoop(world);
        ClientServerBootstrap.ThinClientWorlds.Add(world);
        return world;
    }

    // WorldIdNow: read once a hosted world (again when the server world is another object: a world changed with no frame out of it)
    private static void FreshWorldId(bool hosted, World server)
    {
        if (!hosted || server == null || !server.IsCreated) { _worldIdFresh = false; _worldIdServer = null; return; }
        if (!ReferenceEquals(server, _worldIdServer)) { _worldIdFresh = false; _worldIdServer = server; }
        if (_worldIdFresh) return;
        if (TryGetWorldId(server, out string wid)) { WorldId = wid; _worldIdFresh = true; }
    }

    private static bool TryGetWorldId(World server, out string worldId)
    {
        worldId = null;
        using (var q = server.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<ServerGuidCD>()))
        {
            if (q.CalculateEntityCount() != 1) return false;
            worldId = q.GetSingleton<ServerGuidCD>().Value.ToString();
        }
        return !string.IsNullOrEmpty(worldId);
    }

    // All player entities on the server, including disabled ones (players who left), for pile-up checks.
    internal static void LogAllServerPlayers(World server, string label)
    {
        try
        {
            var em = server.EntityManager;
            var desc = new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PlayerGhost>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            };
            using (var q = em.CreateEntityQuery(desc))
            using (var ents = q.ToEntityArray(Allocator.Temp))
            {
                var parts = new List<string>();
                int aiLike = 0;
                foreach (var e in ents)
                {
                    var pg = em.GetComponentData<PlayerGhost>(e);
                    string name = em.HasComponent<PlayerCustomizationCD>(e) ? em.GetComponentData<PlayerCustomizationCD>(e).customization.name.ToString() : "?";
                    bool disabled = em.HasComponent<Disabled>(e);
                    var pos = em.HasComponent<LocalTransform>(e) ? em.GetComponentData<LocalTransform>(e).Position : float3.zero;
                    if (name == AiName) aiLike++;
                    parts.Add($"{e} '{name}' guid={pg.playerGuid} {(disabled ? "disabled" : "enabled")} pos=({pos.x:F2},{pos.z:F2})");
                }
                Log($"server players ({label}): total={ents.Length} named '{AiName}'={aiLike}: " + string.Join(" | ", parts));
            }
        }
        catch (Exception e)
        {
            LogError("listing server players failed", e);
        }
    }

    private static void Step1b_TrackHandshake(World server)
    {
        if (_thinWorld == null || !_thinWorld.IsCreated)
        {
            LogError("thin world vanished");
            SetStage(Stage.Stopped);
            return;
        }
        var em = _thinWorld.EntityManager;

        if (_stage == Stage.ThinWorldCreated)
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkStreamConnection>()))
            {
                if (q.CalculateEntityCount() > 0)
                {
                    _thinConnection = q.GetSingletonEntity();
                    var c = em.GetComponentData<NetworkStreamConnection>(_thinConnection);
                    Log($"STEP 1: thin world issued Connect to {Manager.networking.GetLocalEndpoint()} (connection state {c.CurrentState})");
                    SetStage(Stage.Connected);
                }
            }
        }
        else if (_stage == Stage.Connected)
        {
            if (em.Exists(_thinConnection) && em.HasComponent<NetworkId>(_thinConnection))
            {
                _thinNetworkId = em.GetComponentData<NetworkId>(_thinConnection).Value;
                Log($"STEP 1: Netcode connection established, NetworkId={_thinNetworkId} (packets s->t={PacketsServerToThin} t->s={PacketsThinToServer})");
                SetStage(Stage.Accepted);
            }
        }
        else if (_stage == Stage.Accepted)
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ServerSeedCD>()))
            {
                bool accepted = q.CalculateEntityCount() > 0;
                bool inGame = em.Exists(_thinConnection) && em.HasComponent<NetworkStreamInGame>(_thinConnection);
                if (inGame)
                {
                    Log($"STEP 1: server accepted PlayerConnectRequestRPC (ServerSeedCD={accepted}); thin client sent StartGameRPC and is NetworkStreamInGame");
                    SetStage(Stage.StartGameSent);
                }
            }
        }
        else if (_stage == Stage.StartGameSent)
        {
            Entity player = FindServerPlayerFor(server, _thinNetworkId);
            if (player != Entity.Null)
            {
                _serverPlayer = player;
                var sem = server.EntityManager;
                var pos = sem.GetComponentData<LocalTransform>(player).Position;
                var pg = sem.GetComponentData<PlayerGhost>(player);
                var cust = sem.GetComponentData<PlayerCustomizationCD>(player);
                LogInfo($"STEP 1 OK: SECOND PLAYER SPAWNED on server: entity={player} pos={pos} playerIndex={pg.playerIndex} " +
                    $"playerGuid={pg.playerGuid} name='{cust.customization.name}' onlineName='{pg.onlineName}' renamePatchHits={RenamePatchHits}");
                RenameWindowOpen = false;
                bool guidOk = pg.playerGuid.Equals(AiGuidHolder.playerGuid);
                Log($"AI identity: spawned AI player guid={pg.playerGuid} expected={AiGuidHolder.playerGuid} match={guidOk} world={WorldId}");
                if (!SwapDone)
                {
                    LogError("AI character: the server did NOT receive the AI's own character data (swap patch did not run); this player is a copy of the host");
                }
                LogAllServerPlayers(server, "AI spawned");
                _lastAiSave = Time.realtimeSinceStartup;
                        Log("waiting 5s for the spawn animation before naming check and walking");
                SetStage(Stage.PlayerSpawned);
                return;
            }
        }

        if (Time.realtimeSinceStartup - _stageSince > StageTimeoutSeconds)
        {
            LogError($"STEP 1 STALLED in stage {_stage} for {StageTimeoutSeconds}s. Diagnostics follow.");
            LogDiagnostics(server);
            RenameWindowOpen = false;
            SetStage(Stage.Stopped);
        }
    }

    private static Entity FindServerPlayerFor(World server, int networkId)
    {
        if (networkId < 0) return Entity.Null;
        var sem = server.EntityManager;
        using (var q = sem.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>(), ComponentType.ReadOnly<GhostOwner>(), ComponentType.ReadOnly<LocalTransform>()))
        using (var ents = q.ToEntityArray(Allocator.Temp))
        {
            foreach (var e in ents)
            {
                if (sem.GetComponentData<GhostOwner>(e).NetworkId == networkId)
                {
                    return e;
                }
            }
        }
        return Entity.Null;
    }

    private static void LogDiagnostics(World server)
    {
        try
        {
            Log($"diag: packets server->thin={PacketsServerToThin} thin->server={PacketsThinToServer} dropped={PacketsDropped} pumpEnabled={PumpEnabled}");
            if (_thinWorld != null && _thinWorld.IsCreated)
            {
                var em = _thinWorld.EntityManager;
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkStreamConnection>()))
                {
                    Log($"diag: thin connections={q.CalculateEntityCount()}");
                    if (q.CalculateEntityCount() == 1)
                    {
                        var e = q.GetSingletonEntity();
                        var c = em.GetComponentData<NetworkStreamConnection>(e);
                        Log($"diag: thin connection state={c.CurrentState} protocolVersionReceived={c.ProtocolVersionReceived} " +
                            $"hasNetworkId={em.HasComponent<NetworkId>(e)} inGame={em.HasComponent<NetworkStreamInGame>(e)}");
                    }
                }
                LogProtocol("thin", _thinWorld);
                using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ServerSeedCD>()))
                {
                    Log($"diag: thin got PlayerConnectResponse accept (ServerSeedCD)={q.CalculateEntityCount() > 0}");
                }
            }
            LogProtocol("server", server);
            var sem = server.EntityManager;
            using (var q = sem.CreateEntityQuery(ComponentType.ReadOnly<NetworkStreamConnection>()))
            {
                Log($"diag: server connections={q.CalculateEntityCount()}");
            }
            using (var q = sem.CreateEntityQuery(ComponentType.ReadOnly<PlayerGhost>()))
            {
                Log($"diag: server PlayerGhost entities={q.CalculateEntityCount()}");
            }
        }
        catch (Exception e)
        {
            LogError("diagnostics failed", e);
        }
    }

    private static void LogProtocol(string label, World w)
    {
        using (var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<NetworkProtocolVersion>()))
        {
            if (q.CalculateEntityCount() == 1)
            {
                var v = q.GetSingleton<NetworkProtocolVersion>();
                Log($"diag: {label} protocol netcode={v.NetCodeVersion} game={v.GameVersion} rpc={v.RpcCollectionVersion} components={v.ComponentCollectionVersion}");
            }
            else
            {
                Log($"diag: {label} has {q.CalculateEntityCount()} NetworkProtocolVersion singletons");
            }
        }
    }

    // ---------------------------------------------------------------- Step 2: name + input target

    private static void Step2_NameAndPrepareInput(World server)
    {
        Log("STEP 2: name the second player");
        var sem = server.EntityManager;
        if (!sem.Exists(_serverPlayer))
        {
            LogError("STEP 2 FAILED: server player entity no longer exists");
            SetStage(Stage.Stopped);
            return;
        }

        var cust = sem.GetComponentData<PlayerCustomizationCD>(_serverPlayer);
        if (cust.customization.name.ToString() != AiName)
        {
            cust.customization.name = new FixedString32Bytes(AiName);
            cust.triggerCount++;
            sem.SetComponentData(_serverPlayer, cust);
            Log($"STEP 2: name was not '{AiName}' at spawn (character-data patch hits={RenamePatchHits}); set PlayerCustomizationCD.name server-side");
        }
        var pg = sem.GetComponentData<PlayerGhost>(_serverPlayer);
        if (pg.onlineName.ToString() != AiName)
        {
            pg.onlineName = new FixedString32Bytes(AiName);
            sem.SetComponentData(_serverPlayer, pg);
        }
        Log($"STEP 2 OK: server player name='{sem.GetComponentData<PlayerCustomizationCD>(_serverPlayer).customization.name}' onlineName='{sem.GetComponentData<PlayerGhost>(_serverPlayer).onlineName}'");

        Log("STEP 3: prepare thin-client input (InputBufferData<ClientInputData> + CommandTarget)");
        var em = _thinWorld.EntityManager;
        _thinInputEntity = em.CreateEntity();
        em.AddBuffer<InputBufferData<ClientInputData>>(_thinInputEntity);
        if (em.HasComponent<CommandTarget>(_thinConnection))
        {
            em.SetComponentData(_thinConnection, new CommandTarget { targetEntity = _thinInputEntity });
        }
        else
        {
            em.AddComponentData(_thinConnection, new CommandTarget { targetEntity = _thinInputEntity });
        }
        _walkStart = Time.realtimeSinceStartup;
        _walkStartPos = sem.GetComponentData<LocalTransform>(_serverPlayer).Position;
        AIBody.Reset();
        LogInfo($"STEP 3: input executor ready at {_walkStartPos}");
        Log("STEP 3: idle = stand still; skills via /ai look|inv|goto|mine|attack|stop; old walking pattern via /ai walktest");
        AIPlanner.MarkJoined();   // 접속 끝 지시 처리 (2026-11-15): this join reached Walking; its Reset writes session_end
        AIPlanner.JoinStartOwed();   // the member starts on its own once the join has settled (AIPlanner.JoinStart.cs)
        SetStage(Stage.Walking);
    }

    // ---------------------------------------------------------------- Step 3: the single input executor

    // Fills in the network fields of the one ClientInput the body executor (AIBody.Tick) produced for this tick.
    private static ClientInputData MakeInput(NetworkTick tick, NetworkTick interpolationTick, ClientInput ci)
    {
        ci.Tick = tick;
        ci.prefersKeyboardAndMouse = false;
        ci.deterministicInterpolationDelay = 0;
        if (interpolationTick.IsValid)
        {
            ci.deterministicInterpolationDelay = (byte)math.clamp(tick.TicksSince(interpolationTick), 0, 255);
        }
        return UnsafeUtility.As<ClientInput, ClientInputData>(ref ci);
    }

    // Every tick: ask the executor for the one input (idle = stand still) and send it via route A (thin-client
    // commands over Netcode). Route B (write the server's input buffer) is only a diagnostic fallback that the
    // walking test can switch on when route A does not move the player.
    private static void Step3_Drive(World server)
    {
        var sem = server.EntityManager;
        if (!sem.Exists(_serverPlayer) || _thinWorld == null || !_thinWorld.IsCreated)
        {
            AIWarpRuntime.ClearAgent(AIAgent.Cur.Id);
            AIBrain.CancelPendingChoices("server player or thin world gone");
            LogError("STEP 3: server player or thin world gone; stopping");
            SetStage(Stage.Stopped);
            return;
        }

        float now = Time.realtimeSinceStartup;
        if (now - _lastAiSave >= SaveIntervalSeconds || AICharacterStore.SaveAgainDue())   // charsave: the last write failed for good: again in 10 s
        {
            _lastAiSave = now;
            using (AIFrameProf.S("save")) AICharacterStore.SaveFromServer(server, _serverPlayer, "periodic");
        }

        try { AIInventory.WatchSlots(server, _serverPlayer); }
        catch (Exception e) { LogError("slot watch failed", e); }
        try { using (AIFrameProf.S("brain")) AIBrain.Tick(server, _serverPlayer, now); }
        catch (Exception e) { LogError("brain tick failed", e); }
        ClientInput ci;
        using (AIFrameProf.S("body")) ci = AIBody.Tick(server, _serverPlayer, now);
        AIBody.ApplySecondaryRelease(server, _serverPlayer, ref ci);
        uint traceTick = 0;
        uint sentTick = 0;

        if (!_serverSideInputFallback)
        {
            var em = _thinWorld.EntityManager;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
            {
                if (q.CalculateEntityCount() == 1 && em.Exists(_thinInputEntity))
                {
                    var nt = q.GetSingleton<NetworkTime>();
                    if (nt.ServerTick.IsValid)
                    {
                        // 코어-안전지대 단계 2: an interact-with-object press (a door) for this whole server tick
                        bool press = AIBody.UseBitFor(nt.ServerTick.TickIndexForValidTick);
                        // farmflow C3 (farmrange-design-34.md 2.1): a rotate press (a farm tool's size) for this whole server tick
                        bool rot = AIBody.RotateBitFor(nt.ServerTick.TickIndexForValidTick);
                        // 검수 M1 (25-문단계멈춰서기): a settle correction moves the body this one tick only
                        AIBody.NudgeFor(nt.ServerTick.TickIndexForValidTick, ref ci, out bool nudgeAhead);
                        var ciOff = ci;
                        if (nudgeAhead) ciOff.movementDirection = Unity.Mathematics.float2.zero;
                        if (press) ci.SetButtonState(CommandInputButtonStateNames.InteractWithObject_Pressed, true);
                        if (rot) ci.SetButtonState(CommandInputButtonStateNames.Rotate_Pressed, true);   // C3: after ciOff's copy (the ticks ahead go without it)
                        var buf = em.GetBuffer<InputBufferData<ClientInputData>>(_thinInputEntity);
                        // review G4: the next two ticks get the same input with the bit off now, so a tick without a
                        // new frame does not reuse the pressed input (GetDataAtTick takes the latest older one);
                        // 검수 M1: the same for a correction's move (the next two ticks without it); farmflow C3: and a rotate
                        if (press || nudgeAhead || rot)
                            for (uint k = 1; k <= 2; k++)
                            {
                                var nextTick = nt.ServerTick; nextTick.Add(k);
                                buf.AddCommandData(new InputBufferData<ClientInputData> { Tick = nextTick, InternalInput = MakeInput(nextTick, nt.InterpolationTick, ciOff) });
                            }
                        buf.AddCommandData(new InputBufferData<ClientInputData>
                        {
                            Tick = nt.ServerTick,
                            InternalInput = MakeInput(nt.ServerTick, nt.InterpolationTick, ci),
                        });
                        traceTick = nt.ServerTick.TickIndexForValidTick;
                        sentTick = traceTick;
                    }
                }
            }
        }
        else
        {
            if (!sem.HasBuffer<InputBufferData<ClientInputData>>(_serverPlayer))
            {
                LogError("STEP 3 FAILED: server player has no InputBufferData<ClientInputData> buffer; route B impossible");
                SetStage(Stage.Stopped);
                return;
            }
            using (var q = sem.CreateEntityQuery(ComponentType.ReadOnly<NetworkTime>()))
            {
                if (q.CalculateEntityCount() == 1)
                {
                    var nt = q.GetSingleton<NetworkTime>();
                    if (nt.ServerTick.IsValid)
                    {
                        sentTick = nt.ServerTick.TickIndexForValidTick;
                        var buf = sem.GetBuffer<InputBufferData<ClientInputData>>(_serverPlayer);
                        // review G12: the press on route B too (this tick only; the two ticks ahead without it)
                        bool pressB = AIBody.UseBitFor(nt.ServerTick.TickIndexForValidTick);
                        bool rotB = AIBody.RotateBitFor(nt.ServerTick.TickIndexForValidTick);   // farmflow C3: the rotate, this tick only
                        AIBody.NudgeFor(nt.ServerTick.TickIndexForValidTick, ref ci, out bool nudgeAheadB);   // 검수 M1
                        for (uint i = 0; i < 3; i++)
                        {
                            var tick = nt.ServerTick;
                            tick.Add(i);
                            var ciB = ci;
                            if (nudgeAheadB && i > 0) ciB.movementDirection = Unity.Mathematics.float2.zero;
                            if (pressB && i == 0) ciB.SetButtonState(CommandInputButtonStateNames.InteractWithObject_Pressed, true);
                            if (rotB && i == 0) ciB.SetButtonState(CommandInputButtonStateNames.Rotate_Pressed, true);
                            buf.AddCommandData(new InputBufferData<ClientInputData>
                            {
                                Tick = tick,
                                InternalInput = MakeInput(tick, NetworkTick.Invalid, ciB),
                            });
                        }
                    }
                }
            }
        }
        if (AIAgent.Cur.Index == 0) AIMoveTrace.Frame(server, _serverPlayer, ci, traceTick, now);   // test-only (Claude only); off unless AIPlayers/movetrace.on exists
        if (sentTick != 0) AIBody.NoteEmittedPrimary(ci, sentTick, now);

        // Route check only during the walking test (idle standing still is not a movement failure).
        if (AIBody.WalkTestActive)
        {
            float t = now - AIBody.Current.StartTime;
            var pos = sem.GetComponentData<LocalTransform>(_serverPlayer).Position;
            if (t < 0.5f) _fallbackChecked = false;
            if (!_fallbackChecked && t >= 2.8f)
            {
                _fallbackChecked = true;
                float moved = math.distance(pos.xz, AIBody.Current.StartPos.xz);
                if (moved > 0.3f)
                {
                    Log($"STEP 3 OK (walktest): player moved {moved:F2} units after {t:F1}s via route " +
                        (_serverSideInputFallback ? "B (server-side input buffer write)" : "A (thin-client input commands over Netcode)"));
                }
                else
                {
                    Log($"STEP 3 (walktest): moved only {moved:F2} units in {t:F1}s via route {(_serverSideInputFallback ? "B" : "A")} " +
                        "(the first phase walks right; a wall on the right also gives this). Route unchanged; see the later phases in the log.");
                }
            }
        }
    }
    // ---------------------------------------------------------------- cleanup

    /// <summary>Another AI than the current one still has its thin world (it is still playing in this world).</summary>
    static bool OtherAgentInWorld()
    {
        var me = AIAgent.Cur;
        foreach (var a in AIAgent.All)
            if (a != me && StateOf(a)._thinWorld != null) return true;
        return false;
    }

    internal static void DisposeThinWorld(string reason)
    {
        AIWarpRuntime.ClearAgent(AIAgent.Cur.Id);
        if (_thinWorld == null) return;
        // Save the AI character before anything is torn down (the server player entity still exists here).
        try
        {
            var server = Manager.ecs != null ? Manager.ecs.ServerWorld : null;
            if (server != null && server.IsCreated && _serverPlayer != Entity.Null && server.EntityManager.Exists(_serverPlayer))
            {
                AIBody.Stop(server, _serverPlayer, Time.realtimeSinceStartup, "AI leaving (" + reason + ")", hard: true);   // review F2: leaving cuts the closing tail
            }
            AICharacterStore.SaveFromServer(server, _serverPlayer, "leaving (" + reason + ")");
        }
        catch (Exception e)
        {
            LogError("AI character: save on leave failed", e);
        }
        // scene replay S0: the play ends with the world. After the stop and the save (re-check N2: the last skill_end
        // belongs to this play's file), and only when no other AI is still in the world (re-check N3: one AI leaving —
        // /ai off, a restart, a guid mismatch — must not cut the other AIs' play in two).
        try { if (!OtherAgentInWorld()) AISceneLog.Close("leaving (" + reason + ")"); AIWState.Forget(AIAgent.Cur); }   // S-e: the old State's collections go
        catch (Exception e) { LogError("scene log close failed", e); }
        try { AIShare.Withdraw(AIAgent.Cur.Name); } catch (Exception e) { LogError("share: withdraw failed", e); }   // 공용생활 (design.md 1-4): the member leaves, its claims go at once
        try { if (AIAgent.Cur != null) AIPlanner.CoopMemberLeft(AIAgent.Cur.Id, Time.realtimeSinceStartup); } catch (Exception e) { LogError("coop: member left failed", e); }
        DropJoinReads();
        if (!OtherAgentInWorld()) AIPlanner.DropReadAhead();
        LogInfo($"disposing thin world ({reason})");
        PumpEnabled = false; // the driver disposes ThinIf's queues on world disposal
        var w = _thinWorld;
        _thinWorld = null;
        try
        {
            if (w.IsCreated)
            {
                if (ScriptBehaviourUpdateOrder.IsWorldInCurrentPlayerLoop(w))
                {
                    ScriptBehaviourUpdateOrder.RemoveWorldFromCurrentPlayerLoop(w);
                }
                ClientServerBootstrap.ThinClientWorlds.Remove(w);
                w.Dispose();
            }
            LogInfo("thin world disposed");
        }
        catch (Exception e)
        {
            LogError("disposing thin world failed", e);
        }
        ThinIf = default;
        ResetState(reason);
        // 기록쓰기분리 condition 4: the leaving's records (the character file of the save above — charsave —, the open goal run's end, exp_state, memory.json from ResetState) are
        // on disk before the world is gone (a crash later loses nothing of it; a join again reads them)
        if (_leaveGroup > 0) _leaveGroupPosted = true;   // charsave 구현 3 (G2): the group's one flush after its last member (LeaveGroupEnd)
        else AIRecords.Flush("leaving (" + reason + ")");
        FlushLog("leaving", 500);   // logbg: the leaving's lines are in Player.log (normally at once; 0.5 s at most)
        if (_stage != Stage.WaitingForHostedGame)
        {
            SetStage(Stage.Stopped);
        }
    }

    // ---------------------------------------------------------------- packet pump

    // One pass per server network update for every character's thin interface: server packets are handed to the
    // interface whose endpoint (127.0.0.1:7778+i) they are addressed to, and each thin interface's packets go to the
    // server. Runs outside any character scope (Harmony prefix), so it reads each character's state directly.
    private static readonly List<State> _pumpList = new List<State>();
    internal static void Pump()
    {
        if (_serverNetIfField == null || Manager.networking == null) return;
        _pumpList.Clear();
        foreach (var a in AIAgent.All) { var st = StateOf(a); if (st.PumpEnabled && st.ThinIf.IsCreated) _pumpList.Add(st); }
        if (_pumpList.Count == 0) return;
        try
        {
            var serverIf = (PugNetworkInterface)_serverNetIfField.GetValue(Manager.networking);
            if (!serverIf.IsCreated) return;

            serverIf.CompleteSend();
            serverIf.CompleteReceive();
            foreach (var st in _pumpList) { st.ThinIf.CompleteSend(); st.ThinIf.CompleteReceive(); }

            // server -> thin: replies addressed to a thin endpoint would otherwise go to Steam/PlayFab and be lost.
            int n = serverIf.sendQueue.Count;
            for (int i = 0; i < n; i++)
            {
                QueuedSendMessage m = serverIf.sendQueue.Dequeue();
                State to = null;
                foreach (var st in _pumpList) if (m.Dest == st.ThinIf.LocalEndpoint) { to = st; break; }
                if (to != null)
                {
                    to.ThinIf.receiveQueue.Enqueue(m);
                    to.PacketsServerToThin++;
                }
                else
                {
                    serverIf.sendQueue.Enqueue(m);
                }
            }

            // thin -> server
            foreach (var st in _pumpList)
            {
                while (st.ThinIf.sendQueue.TryDequeue(out QueuedSendMessage m))
                {
                    if (m.Dest == serverIf.LocalEndpoint)
                    {
                        serverIf.receiveQueue.Enqueue(m);
                        st.PacketsThinToServer++;
                    }
                    else
                    {
                        st.PacketsDropped++;
                    }
                }
                while (st.ThinIf.localQueue.TryDequeue(out QueuedSendMessage _))
                {
                    st.PacketsDropped++;
                }
            }
        }
        catch (Exception e)
        {
            if (!_pumpErrorLogged)
            {
                _pumpErrorLogged = true;
                LogError("packet pump failed", e);
            }
        }
    }
}
