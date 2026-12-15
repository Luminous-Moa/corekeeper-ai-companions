// AIYesNo — asks the fast decision model "do it or not" and gives the probability of "yes" (공통 예/아니오 호출부,
// 2026-11-13). The game side of Core/AIYesNoCore.cs: the real transport (the same address, key, settings and usage count
// as the brain's decision request — AIDecisionsApi — but outside the brain's one request slot), the switch files, the
// settings file, the persona file and the record file.
// Usage with examples: work/2026-11/2026-11-13-전투스크립트-설계/yesno-api.md (session 코어키퍼-AI-캐릭터).
//
//   var h = AIYesNo.Ask(AIAgent.Cur, "engage:" + enemyRef, text, defaultYes: ruleSays, opt);   // sends (or gives the handle in flight)
//   if (AIYesNo.TryGet(h, out var r)) { if (r.Decided) use(r.Yes); … }                          // every frame / tick: cheap
//
// Nothing here runs unless a caller calls it: no frame hook, no file read, no log line while nobody asks. (A request in
// flight notes the time it completed in its own completion callback; that is all that happens between calls.)
// Files in AIPlayers/ (read at most once a second, and only while someone asks):
//   yesno.off             no call is made; every Ask gives the default at once (source Off). Read with or without testcmds.on.
//   yesno-record.on       enable decision records in AIPlayers/yesno/yesno-<time>.jsonl (off by default).
//   yesno-record.off      disable recording even when yesno-record.on exists.
//   yesno-settings.json   optional: {"fixedSamples":10,"earlyMinPerOrder":2,"earlyFar":0.15,"earlySeFactor":3,
//                         "limitSeconds":0.8,"questionsPerMinute":300,"maxConcurrentCalls":64,"failHoldSeconds":2,"unreadSeconds":5,
//                         "minReaskSeconds":1,"reaskSpread":false,"codeRepeatSeconds":30,
//                         "firstBatch":2,"batchSize":4,"maxSamples":10,"closeGap":0.1,"farFromThreshold":0.15,"seFactor":2}
//   persona.txt           optional: "<member id>: <one persona line>" per line (AIYesNo.Persona reads it; the caller passes it on)
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

[Serializable]
public class AIYesNoSettingsFile
{
    public int fixedSamples = 10;         // calls per question, all at once (사용자 확정: 10). 0 = adaptive by default
    public int earlyMinPerOrder = 2;      // answer early once this many of each order are back and the mean is clear (0 = never early)
    public float earlyFar = 0.15f, earlySeFactor = 3f;
    public int firstBatch = 2, batchSize = 4, maxSamples = 10;                 // adaptive (only when fixedSamples is 0 or the caller asks for it)
    public float closeGap = 0.10f, farFromThreshold = 0.15f, seFactor = 2f;
    public float limitSeconds = 0.8f;
    // runaway guards, generous on purpose: normal use never meets them (a YESNO BLOCKED log line says when one did)
    public int questionsPerMinute = 300;  // per member, questions; 0 = no limit
    public int maxConcurrentCalls = 64;   // calls in flight, all members (connection protection; more wait in a queue)
    public float failHoldSeconds = 2f;    // after a failed question the same key gets the default for this long without a call
    public float unreadSeconds = 5f;      // a decided question nobody read is handed to the next Ask of its key this long after its limit
    public float minReaskSeconds = 1f;    // the least gap between two questions of a key when the caller names no ReuseSeconds …
    public bool reaskSpread = false;      // … and not less than 60 / questionsPerMinute (one key asked all the time is answered evenly over the minute)
    public float codeRepeatSeconds = 30f; // NoteCode: the same key and answer again within this is not written again
}

public static class AIYesNo
{
    public const string OffFile = "yesno.off", RecordOnFile = "yesno-record.on", RecordOffFile = "yesno-record.off", SettingsFile = "yesno-settings.json", PersonaFile = "persona.txt", RecordFolder = "yesno";

    // everything this class keeps, in one object made at the first use
    private sealed class Wiring
    {
        public AIYesNoEngine E;
        public AIYesNoRecorder Rec;
        public readonly AIYesNoNotice Notice = new AIYesNoNotice { CapUsd = () => AIDecisionsApi.Settings().monthlyCapUsd };
        public double LastRefresh = -10, LastPersonaCheck = -10, RecErrAt = -1000;
        public int RecErrs;
        public bool SwitchLogged, RecordLogged, KeyMissing;
        public bool CodeCheckStarted;
        public DateTime SettingsStamp, PersonaStamp;
        public Dictionary<string, string> Persona;
        // the installed code, read once on a background thread (it hashes the installed scripts); a record line made
        // before it is there gets it when the line is written (AIYesNoCodeMark)
        public readonly AIYesNoCodeMark Code = new AIYesNoCodeMark();
    }
    private static readonly Wiring W = new Wiring();

    private static string Dir => Path.Combine(Application.persistentDataPath, "AIPlayers");
    private static double Now => Time.realtimeSinceStartupAsDouble;

    // false while AIPlayers/yesno.off exists (as of the last Ask)
    public static bool On => W.E == null || W.E.On;

    /// <summary>
    /// Asks whether to do something. Sends the first calls at once (half with "yes" first, half with "no" first) unless a
    /// question of this member and key is already in flight or decided and not read yet (then that one's handle comes
    /// back), the answer is reused, a failure is being held, the switch is off or a limit is reached (then the handle is
    /// already decided). Safe to call every frame or tick: it never sends twice for the same member and key at a time.
    /// </summary>
    /// <param name="member">who asks (usage and the per-minute runaway guard are counted per member)</param>
    /// <param name="key">what is asked about, stable while the same thing is in question ("engage:e12")</param>
    /// <param name="text">the words: situation, question, yes / no and the optional fact, criterion, summary and persona lines</param>
    /// <param name="defaultYes">the answer when the model gives none in time (the rule's value)</param>
    public static AIYesNoHandle Ask(AIAgent member, string key, AIYesNoText text, bool defaultYes, AIYesNoOptions opt = null)
    {
        string id = member != null ? member.Id : "";
        try
        {
            double now = Now;
            return Engine(now).Ask(id, key, text, defaultYes, opt, now);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"YESNO key={AIYesNoEngine.KeyText(key)} ask failed; the default is used", e);
            TellChat(W.Notice.Exception(e.GetType().Name, Now));
            return Failed(id, key, defaultYes, e);
        }
    }

    /// <summary>The decided result of a handle; false while its question is in flight. Cheap enough for every frame.</summary>
    public static bool TryGet(AIYesNoHandle h, out AIYesNoResult result)
    {
        result = null;
        if (h == null) return false;
        if (h.Result == null && W.E != null)
        {
            try { W.E.Pump(Now); }
            catch (Exception e) { AIPlayerSpikeMod.LogError("YESNO pump failed", e); }
        }
        result = h.Result;
        if (result != null) h.Read = true;
        return result != null;
    }

    /// <summary>Several candidates under one group key, asked at once (texts[i] for itemKeys[i]); one question of the per-minute limit.</summary>
    public static AIYesNoGroup AskGroup(AIAgent member, string groupKey, string[] itemKeys, AIYesNoText[] texts, bool defaultYes, AIYesNoOptions opt = null)
    {
        string id = member != null ? member.Id : "";
        try
        {
            double now = Now;
            return Engine(now).AskGroup(id, groupKey, itemKeys, texts, defaultYes, opt, now);
        }
        catch (Exception e)
        {
            AIPlayerSpikeMod.LogError($"YESNO group={AIYesNoEngine.KeyText(groupKey)} ask failed; the default is used", e);
            TellChat(W.Notice.Exception(e.GetType().Name, Now));
            int n = itemKeys == null || texts == null ? 0 : Math.Min(itemKeys.Length, texts.Length);
            var g = new AIYesNoGroup { Key = groupKey ?? "", ItemKeys = new string[n], Handles = new AIYesNoHandle[n] };
            for (int i = 0; i < n; i++) { g.ItemKeys[i] = itemKeys[i]; g.Handles[i] = Failed(id, g.Key + "/" + itemKeys[i], defaultYes, e); }
            return g;
        }
    }

    /// <summary>True once every item of the group is decided (by the limit at the latest); results[i] belongs to ItemKeys[i].</summary>
    public static bool TryGetGroup(AIYesNoGroup g, out AIYesNoResult[] results)
    {
        results = null;
        if (g == null) return false;
        try
        {
            if (W.E != null) return W.E.TryGetGroup(g, Now, out results);
            // no engine yet: the group can only hold handles that were decided when it was made
            foreach (var h in g.Handles) if (h == null || !h.Done) return false;
            results = new AIYesNoResult[g.Handles.Length];
            for (int i = 0; i < results.Length; i++) { results[i] = g.Handles[i].Result; g.Handles[i].Read = true; }
            return true;
        }
        catch (Exception e) { AIPlayerSpikeMod.LogError("YESNO pump failed", e); return false; }
    }

    /// <summary>
    /// What came of the answer, as one more line of the decision record under the same key (outcomeJson: a JSON value).
    /// Written whenever the record is on — also before anything was asked and while yesno.off is there.
    /// </summary>
    public static void Note(AIAgent member, string key, string outcomeJson)
    {
        try { double now = Now; Engine(now).Note(member != null ? member.Id : "", key, outcomeJson, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("YESNO note failed", e); }
    }
    public static void Note(string key, string outcomeJson) => Note(AIAgent.Cur, key, outcomeJson);

    /// <summary>
    /// A decision the caller's own code made without asking (the rule was clear), as a line of the same record file
    /// (ev "code", source "code"), so the record holds every decision of that kind. A later Note with the same key
    /// belongs to it. factsJson: the structured facts the code decided from, a JSON value (or null).
    /// </summary>
    public static void NoteCode(AIAgent member, string key, string questionId, string factsJson, bool answer)
    {
        try { double now = Now; Engine(now).NoteCode(member != null ? member.Id : "", key, questionId, factsJson, answer, now); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("YESNO note failed", e); }
    }

    /// <summary>
    /// The member's persona line from AIPlayers/persona.txt ("<member id>: <line>", "*" for everyone else), "" when there
    /// is none. The caller puts it into AIYesNoText.Persona; the line goes into the situation text as it is.
    /// </summary>
    public static string Persona(AIAgent member)
    {
        double now = Now;
        if (W.Persona == null || now - W.LastPersonaCheck >= 1)
        {
            W.LastPersonaCheck = now;
            try
            {
                // logbg (log-stall.md 6절 1c): there or not and its time from the switch poll thread (Core/AIFileWatch.cs,
                // at most ~0.5 s old); the file itself is read only when its time changed
                string pf = Path.Combine(Dir, PersonaFile);
                var fs = AIFileFlags.Get(pf);
                DateTime stamp = fs.Exists ? fs.WriteUtc : DateTime.MinValue;
                if (W.Persona == null || stamp != W.PersonaStamp)
                {
                    W.PersonaStamp = stamp;
                    W.Persona = AIYesNoPersona.Parse(stamp == DateTime.MinValue ? "" : File.ReadAllText(pf));
                }
            }
            catch (Exception e) { AIPlayerSpikeMod.LogError("YESNO persona file read failed; no persona line", e); if (W.Persona == null) W.Persona = new Dictionary<string, string>(); }
        }
        return AIYesNoPersona.Of(W.Persona, member != null ? member.Id : "");
    }

    // ---------------------------------------------------------------- wiring

    private static AIYesNoHandle Failed(string id, string key, bool defaultYes, Exception e) => new AIYesNoHandle
    {
        MemberId = id, Key = key ?? "",
        Result = new AIYesNoResult { MemberId = id, Key = key ?? "", Default = defaultYes, UsedDefault = true, Answer = defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No, Source = AIYesNoSource.Error, Detail = e.GetType().Name },
    };

    private static AIYesNoEngine Engine(double now)
    {
        if (W.E == null)
        {
            W.Rec = new AIYesNoRecorder(RecordFailed) { Seal = W.Code.Seal };
            W.E = new AIYesNoEngine
            {
                RecordOn = false,
                Transport = new UnityTransport(),
                Model = () => AIDecisionsApi.Settings().model,
                KeyMissing = () => W.KeyMissing,
                OverBudget = () => AIDecisionsApi.Usage().usd >= AIDecisionsApi.Settings().monthlyCapUsd,
                Cost = tokens => tokens * AIDecisionsApi.Settings().usdPerMillionInputTokens / 1e6,
                Log = LogAs,
                Usage = CountUsage,
                Decided = r => TellChat(W.Notice.Observe(r, Now)),
                Record = line => W.Rec.Post(Path.Combine(Dir, RecordFolder), line),
                Code = () => W.Code.Current,
            };
        }
        if (now - W.LastRefresh >= 1) { W.LastRefresh = now; Refresh(); }
        return W.E;
    }

    // a write failure reaches here on the main thread at the next record line: one log line, then at most one a minute
    private static void RecordFailed(Exception e)
    {
        W.RecErrs++;
        double now = Now;
        if (now - W.RecErrAt < 60) return;
        W.RecErrAt = now;
        AIPlayerSpikeMod.LogError($"YESNO record write failed ({W.RecErrs} so far; at most one such line a minute)", e);
    }

    // logbg (log-stall.md 6절 1c): the switch snapshot of Core/AIFileWatch.cs (at most ~0.5 s old), no file look here
    private static bool Has(string file) => AIFileFlags.Exists(Path.Combine(Dir, file));

    // the switch files, the settings file and whether there is a key: at most once a second, and only from Ask / Note
    private static void Refresh()
    {
        var e = W.E;
        bool on = true;
        bool rec = false;
        try { on = !Has(OffFile); } catch { }
        try { rec = Has(RecordOnFile) && !Has(RecordOffFile); } catch { rec = false; }
        if (rec && !W.CodeCheckStarted)
        {
            W.CodeCheckStarted = true;
            string modDir = Path.Combine(Application.streamingAssetsPath, "Mods", "AIPlayerSpike");
            System.Threading.ThreadPool.QueueUserWorkItem(_ => { try { W.Code.Set(AIInstallMark.Check(modDir)); } catch { W.Code.Set("unmarked"); } });
        }
        if (on != e.On || !W.SwitchLogged)
        {
            e.On = on; W.SwitchLogged = true;
            AIPlayerSpikeMod.Log($"SWITCH-FILE yesno: {(on ? "ON (yes/no questions go to the decision model; AIPlayers/yesno.off turns them off)" : "OFF (yesno.off: no call, every question gets its default)")}");
        }
        if (rec != e.RecordOn || !W.RecordLogged)
        {
            e.RecordOn = rec; W.RecordLogged = true;
            AIPlayerSpikeMod.Log($"SWITCH-FILE yesno record: {(rec ? "ON (yesno-record.on: AIPlayers/yesno/yesno-<time>.jsonl)" : "OFF (default; yesno-record.on turns it on)")}");
        }
        // with no key AIDecisionsApi reads the user environment again on every call: asked here once a second, not per Ask
        try { W.KeyMissing = on && AIDecisionsApi.KeyMissing(); } catch { W.KeyMissing = true; }
        try
        {
            string sf = Path.Combine(Dir, SettingsFile);
            var ss = AIFileFlags.Get(sf);   // logbg: the snapshot's time; the file is read only when it changed
            DateTime stamp = ss.Exists ? ss.WriteUtc : DateTime.MinValue;
            if (stamp != W.SettingsStamp)
            {
                W.SettingsStamp = stamp;
                var f = stamp == DateTime.MinValue ? new AIYesNoSettingsFile() : JsonUtility.FromJson<AIYesNoSettingsFile>(File.ReadAllText(sf)) ?? new AIYesNoSettingsFile();
                var c = e.Config;
                c.FixedSamples = Mathf.Clamp(f.fixedSamples, 0, 64);
                c.EarlyMinPerOrder = Mathf.Clamp(f.earlyMinPerOrder, 0, 32); c.EarlyFar = D(Mathf.Clamp01(f.earlyFar)); c.EarlySeFactor = D(Mathf.Max(0f, f.earlySeFactor));
                c.FirstBatch = Mathf.Clamp(f.firstBatch, 2, 64); c.BatchSize = Mathf.Clamp(f.batchSize, 2, 64); c.MaxSamples = Mathf.Clamp(f.maxSamples, 2, 64);
                c.CloseGap = D(Mathf.Clamp01(f.closeGap)); c.FarFromThreshold = D(Mathf.Clamp01(f.farFromThreshold)); c.SeFactor = D(Mathf.Max(0f, f.seFactor));
                c.LimitSeconds = D(Mathf.Clamp(f.limitSeconds, 0.1f, 10f));
                c.QuestionsPerMinute = Mathf.Max(0, f.questionsPerMinute);
                c.MaxConcurrentCalls = Mathf.Clamp(f.maxConcurrentCalls, 1, 256);
                c.FailHoldSeconds = D(Mathf.Clamp(f.failHoldSeconds, 0f, 300f)); c.UnreadSeconds = D(Mathf.Clamp(f.unreadSeconds, 0f, 300f));
                c.MinReaskSeconds = D(Mathf.Clamp(f.minReaskSeconds, 0f, 300f)); c.ReaskSpread = f.reaskSpread; c.CodeRepeatSeconds = D(Mathf.Clamp(f.codeRepeatSeconds, 0f, 3600f));
                AIPlayerSpikeMod.Log($"YESNO settings{(stamp == DateTime.MinValue ? " (defaults)" : " (yesno-settings.json)")}: early answer {(c.EarlyMinPerOrder > 0 ? $"from {c.EarlyMinPerOrder} per order (far {AIFmt.F(c.EarlyFar, 2)}, se x{AIFmt.F(c.EarlySeFactor, 1)})" : "off")}, samples {(c.FixedSamples > 0 ? "fixed " + c.FixedSamples : $"adaptive first {c.FirstBatch} then +{c.BatchSize} up to {c.MaxSamples} (gap {AIFmt.F(c.CloseGap, 2)}, far {AIFmt.F(c.FarFromThreshold, 2)}, se x{AIFmt.F(c.SeFactor, 1)})")}, limit {AIFmt.F(c.LimitSeconds, 2)}s, questions per minute per member {(c.QuestionsPerMinute > 0 ? c.QuestionsPerMinute.ToString() : "no limit")}, calls in flight at most {c.MaxConcurrentCalls}, failure hold {AIFmt.F(c.FailHoldSeconds, 1)}s, unread kept {AIFmt.F(c.UnreadSeconds, 1)}s, least gap between questions of a key {AIFmt.F(e.ReaskGap(), 1)}s, code note repeat {AIFmt.F(c.CodeRepeatSeconds, 0)}s");
            }
        }
        catch (Exception ex) { AIPlayerSpikeMod.LogError("YESNO settings file read failed; the values stay as they were", ex); }
    }

    // the yes/no path's call trouble in chat, one line for all members (no member name); the engine decides on the main thread
    private static void TellChat(string line)
    {
        if (line == null) return;
        try { using (AIAgent.Enter(null)) AIPlayerSpikeMod.Reply(line, ChatKind.Error); }
        catch (Exception e) { AIPlayerSpikeMod.LogError("YESNO chat notice failed", e); }
    }

    // a float read from the settings file as the decimal number that was written (0.15f is 0.15000000596…)
    private static double D(float v) => Math.Round((double)v, 4);

    private static void LogAs(string memberId, string line)
    {
        var a = AIAgent.ById(memberId);
        if (a == null || AIAgent.InScope == a) { AIPlayerSpikeMod.Log(line); return; }
        using (AIAgent.Enter(a)) AIPlayerSpikeMod.Log(line);
    }

    // the month's usage file counts one call per answer, under the member who asked (AIDecisionsApi.AddUsage reads AIAgent.Cur)
    private static void CountUsage(string memberId, int tokens)
    {
        double usd = tokens * AIDecisionsApi.Settings().usdPerMillionInputTokens / 1e6;
        var a = AIAgent.ById(memberId) ?? AIAgent.InScope ?? AIAgent.All[0];
        using (AIAgent.Enter(a)) AIDecisionsApi.AddUsage(tokens, usd);
    }

    private sealed class UnityTransport : IAIYesNoTransport
    {
        public IAIYesNoCall Send(string json, double timeoutSeconds) => new Call(json, Math.Max(1, (int)Math.Ceiling(timeoutSeconds)));
    }

    private sealed class Call : IAIYesNoCall
    {
        private UnityWebRequest _req;
        private double _doneAt = double.NaN;

        // The request is made as AIDecisionsApi.Post makes it (copied from there: Post gives back the request without
        // its operation, and the completion time has to come from the operation's own callback — the pump may come
        // long after the answer). Address and key come from AIDecisionsApi.
        public Call(string json, int timeout)
        {
            var req = new UnityWebRequest(AIDecisionsApi.Settings().Url, "POST");
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Authorization", "Bearer " + AIDecisionsApi.ApiKey());
            req.timeout = timeout;
            _req = req;
            var op = req.SendWebRequest();
            op.completed += _ => { if (double.IsNaN(_doneAt)) _doneAt = Time.realtimeSinceStartupAsDouble; };
        }

        public bool Done => _req == null || _req.isDone;
        public double DoneAt => _doneAt;

        public AIYesNoReply Take()
        {
            var req = _req; _req = null;
            if (req == null) return new AIYesNoReply { Error = "no request" };
            var d = AIDecisionsApi.Read(req);   // reads and disposes; its error text has the key and tokens redacted
            var r = new AIYesNoReply { Http = d.Code, Tokens = d.Tokens };
            if (!d.Ok)
            {
                string why = string.IsNullOrEmpty(d.ErrorMessage) ? d.NetErr ?? "" : d.ErrorMessage;
                if (why.Length > 80) why = why.Substring(0, 80) + "…";
                r.Error = ("HTTP " + d.Code + " " + why.Replace('\n', ' ').Replace('\r', ' ')).Trim();
                return r;
            }
            var a = d.Answer;
            if (a == null) { r.Error = "no answer"; return r; }
            r.Ok = true; r.Choice = a.choice;
            int n = a.probabilities != null ? a.probabilities.Length : 0;
            r.Values = new string[n]; r.Probs = new double[n];
            for (int i = 0; i < n; i++) { r.Values[i] = a.probabilities[i].value; r.Probs[i] = a.probabilities[i].probability; }
            return r;
        }

        public void Abort()
        {
            var req = _req; _req = null;
            if (req == null) return;
            try { req.Abort(); } finally { req.Dispose(); }
        }
    }
}
