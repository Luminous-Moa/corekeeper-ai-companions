// AIYesNoCore — the Unity-free part of the yes/no question to the fast decision model (공통 예/아니오 호출부, 2026-11-13).
// A script asks "do it or not" and reads the probability of "yes" instead of letting the model pick among many options
// (simulation: work/2026-11/2026-11-13-전투-celeris-시뮬/yn). Usage: work/2026-11/2026-11-13-전투스크립트-설계/yesno-api.md.
//
//   AIYesNoBody    the request body. Byte for byte the body of the simulation's yn-harness.mjs buildBody (JSON.stringify):
//                  the wording is tried in the simulation first and then used in the game, so both must send the same
//                  text (Tools/core-tests YesNoTests compares against bodies made by the simulation's own code).
//   AIYesNoMath    mean per order, spread, threshold, middle band, source.
//   AIYesNoEngine  the questions in flight: samples (half yes-first, half no-first) sent at once through a transport
//                  interface — a first batch, more batches while the mean is not settled, or a fixed number —, a global cap on calls in flight with a queue, the time limit, late answers, one question per
//                  member+key at a time, reuse of an answer for some seconds, questions per minute per member, the log
//                  line and the decision record line. Time comes in as an argument; nothing runs unless Ask / TryGet is
//                  called (no frame cost and no log while nobody asks).
//   AIYesNoRecorder  appends the record lines to a file on a background thread (never a file write on the caller's thread).
//   AIYesNoPersona   reads "<member id>: <one line>" lines (the user's persona file).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

// The words of one question. A null or empty optional part is left out.
public sealed class AIYesNoText
{
    public string Situation;   // the whole situation text (the request's input); the caller makes it
    public string Question;    // "…할 것인가?" — the instructions are "<Question> 아래 둘 가운데 지금 더 알맞은 것 하나를 고르시오."
    public string Yes, No;     // what "yes" / "no" means, one sentence each (the choice texts)
    public string YesFact, NoFact;   // optional: the fact sentence(s) of each side, appended after one space (P1)
    public string Criterion;   // optional: the judgement line after the instructions (P6) — the whole line, "판단 기준: …"
    public string CriterionJoin = "\n";   // what stands between the instructions and the criterion: a new line (the combat
                               // simulation's lib.mjs instrCrit) or " " (the craft simulation's k1/yn-harness.mjs P6 / P7b)
    public string Instructions;   // optional: the whole instructions as they are sent, instead of Question + tail + Criterion
    public string Summary;     // optional: the summary line, a new last line of the situation (P7) — the whole line, "코드가 셈한 요약: …"
    public string Persona;     // optional: the persona line, the situation's second line (P4/P5) — the whole line, "캐릭터 성격: …"

    // a wording that leaves a part null says that part as `main` does (AIYesNoOptions.Wordings)
    public AIYesNoText Over(AIYesNoText main)
    {
        if (main == null || ReferenceEquals(main, this)) return this;   // (a wording never changes the main text itself)
        return new AIYesNoText
        {
            Situation = Situation ?? main.Situation, Question = Question ?? main.Question, Yes = Yes ?? main.Yes, No = No ?? main.No,
            YesFact = YesFact ?? main.YesFact, NoFact = NoFact ?? main.NoFact, Criterion = Criterion ?? main.Criterion,
            Summary = Summary ?? main.Summary, Persona = Persona ?? main.Persona,
            Instructions = Instructions ?? main.Instructions, CriterionJoin = CriterionJoin ?? main.CriterionJoin,
        };
    }
}

public static class AIYesNoBody
{
    public const string InstructionsTail = " 아래 둘 가운데 지금 더 알맞은 것 하나를 고르시오.";   // yn-harness.mjs defaultInstructions

    // the situation with the persona line as its second line (lib.mjs withPersona) and the summary line last (withSummary)
    public static string Input(AIYesNoText t)
    {
        string s = t.Situation ?? "";
        if (!string.IsNullOrEmpty(t.Persona))
        {
            int i = s.IndexOf('\n');
            s = i < 0 ? s + "\n" + t.Persona : s.Substring(0, i) + "\n" + t.Persona + s.Substring(i);
        }
        if (!string.IsNullOrEmpty(t.Summary)) s = s + "\n" + t.Summary;
        return s;
    }

    public static string Instructions(AIYesNoText t) => !string.IsNullOrEmpty(t.Instructions) ? t.Instructions
        : (t.Question ?? "") + InstructionsTail + (string.IsNullOrEmpty(t.Criterion) ? "" : (t.CriterionJoin ?? "\n") + t.Criterion);
    public static string YesChoice(AIYesNoText t) => string.IsNullOrEmpty(t.YesFact) ? (t.Yes ?? "") : (t.Yes ?? "") + " " + t.YesFact;
    public static string NoChoice(AIYesNoText t) => string.IsNullOrEmpty(t.NoFact) ? (t.No ?? "") : (t.No ?? "") + " " + t.NoFact;

    // null when the text can be sent; otherwise what is missing
    public static string Problem(AIYesNoText t)
    {
        if (t == null) return "no text";
        if (string.IsNullOrWhiteSpace(t.Situation)) return "empty situation";
        if (string.IsNullOrWhiteSpace(t.Question) && string.IsNullOrWhiteSpace(t.Instructions)) return "empty question";
        if (string.IsNullOrWhiteSpace(t.Yes) || string.IsNullOrWhiteSpace(t.No)) return "empty yes/no text";
        return null;
    }

    // yesFirst: c1 = yes, c2 = no; otherwise c1 = no, c2 = yes
    public static string Build(string model, AIYesNoText t, bool yesFirst)
    {
        string yes = YesChoice(t), no = NoChoice(t);
        var sb = new StringBuilder(1024);
        sb.Append("{\"model\":"); Q(sb, model);
        sb.Append(",\"input\":"); Q(sb, Input(t));
        sb.Append(",\"questions\":[{\"type\":\"choice\",\"name\":\"action\",\"instructions\":"); Q(sb, Instructions(t));
        sb.Append(",\"choices\":[{\"value\":\"c1\",\"description\":"); Q(sb, yesFirst ? yes : no);
        sb.Append("},{\"value\":\"c2\",\"description\":"); Q(sb, yesFirst ? no : yes);
        sb.Append("}]}]}");
        return sb.ToString();
    }

    public static string YesValue(bool yesFirst) => yesFirst ? "c1" : "c2";
    public static string NoValue(bool yesFirst) => yesFirst ? "c2" : "c1";

    // a JSON string exactly as JavaScript's JSON.stringify writes it
    public static void Q(StringBuilder sb, string s)
    {
        sb.Append('"');
        s = s ?? "";
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20) U(sb, ch);
                    else if (char.IsHighSurrogate(ch))
                    {
                        if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { sb.Append(ch).Append(s[i + 1]); i++; }
                        else U(sb, ch);
                    }
                    else if (char.IsLowSurrogate(ch)) U(sb, ch);
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }
    public static string Q(string s) { var sb = new StringBuilder(); Q(sb, s); return sb.ToString(); }
    private static void U(StringBuilder sb, char ch) => sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
}

public enum AIYesNoAnswer { No = 0, Yes = 1, Undecided = 2 }

// Where the answer came from.
//   Model     the model's samples, both orders (Received of Sent says how many; fewer than MinPerOrder per order: the default)
//   OneOrder  samples of one order only arrived — the order bias is not averaged out (the default unless MinPerOrder = 0)
//   Timeout   nothing arrived within the limit                 → the default
//   Error     nothing arrived, a call failed (HTTP, network, exception, no key, bad text) → the default
//   Off       the switch file is there: nothing was sent       → the default
//   Limit     the monthly cost cap or the per-minute runaway guard: nothing was sent → the default
public enum AIYesNoSource { Model, OneOrder, Timeout, Error, Off, Limit }

// Why the sampling ended.
//   Early     enough samples of both orders are back and their mean is clearly on one side: answered without waiting for the rest
//   Far       adaptive, first batch: the two orders agree (gap <= CloseGap) and the mean is far from the threshold (>= FarFromThreshold)
//   StdError  adaptive, later batches: the mean is at least SeFactor standard errors from the threshold
//   Max       adaptive: MaxSamples were asked
//   Limit     the time limit came first (what arrived is averaged)
//   Fixed     a fixed number was asked and all came back
//   Failed    a whole batch came back without one usable answer (errors): no more are sent
//   None      nothing was sent (Off, Limit, an error before sending)
public enum AIYesNoStop { None, Far, StdError, Max, Limit, Fixed, Failed, Early }

public sealed class AIYesNoOptions
{
    // How many calls. Default (all 0): AIYesNoConfig.FixedSamples (10) at once, half yes-first and half no-first
    // (사용자 확정 2026-11-13). Naming MinSamples / MaxSamples / BatchSize asks adaptively instead: a first batch, then
    // more batches only while the samples do not settle which side of the threshold the mean is on (AIYesNoMath.StopWhy).
    public int Samples;             // > 0: exactly this many at once (even; half yes-first, half no-first)
    public bool NoEarly;            // true: never answer before every sample is back (AIYesNoMath.Early)
    public int MinSamples;          // adaptive: the first batch. 0 = AIYesNoConfig.FirstBatch (2)
    public int MaxSamples;          // adaptive: never more than this. 0 = AIYesNoConfig.MaxSamples (10)
    public int BatchSize;           // adaptive: each later batch. 0 = AIYesNoConfig.BatchSize (4)
    public double LimitSeconds;     // from Ask, over all batches; answers after this are dropped. 0 = AIYesNoConfig.LimitSeconds (0.8)
    public double Threshold = 0.5;  // p >= Threshold + Band → yes; p <= Threshold - Band (Band 0: p < Threshold) → no
    public double Band;             // half width of the middle band; inside it the answer is Undecided …
    public bool BandUsesDefault;    // … or, when true, the default the caller gave (the rule's value)
    public double ReuseSeconds = -1; // a model answer of the same member + key this young (from when it was asked) is given again
                                    // without asking. < 0 (default): the least gap between two questions of a key
                                    // (AIYesNoConfig.MinReaskSeconds / ReaskSpread); 0 = never, every Ask after a read asks anew
    public int MinPerOrder = 1;     // fewer samples of either order than this → the default. 0 = one order alone is used too
    public string QuestionId = "";  // a short name of the question for the log and the record ("fight.engage")
    public string FactsJson;        // optional structured facts for the record, a JSON value as text
    public AIYesNoText[] Wordings;  // optional (off when null): other wordings of the same question, rotated over the sample
                                    // pairs together with the main text (index 0); a null part = as the main text
}

public sealed class AIYesNoSample
{
    public bool YesFirst;
    public int Wording;        // 0 = the main text, k = Wordings[k - 1]
    public int Batch;          // 1 = the first batch
    public bool Sent, Arrived; // Arrived: an answer with a probability came within the limit
    public bool Late;          // it came after the limit (P is kept, not used)
    public bool AfterAnswer;   // it came within the limit but after the answer was given early (in the record's final values only)
    public double P = double.NaN;   // the probability of "yes" of this sample
    public bool FromPick;      // the answer had no probabilities: P is 1 / 0 from the picked choice
    public int Ms = -1;        // from Ask to the answer (waiting in the queue included)
    public int Tokens;
    public string Error;       // null when fine
    internal IAIYesNoCall Call;
    internal bool Closed;
    internal double QueuedAt; internal bool Waited;   // it could not go out at once (the calls-in-flight cap)
    internal AIYesNoQuestion Owner;
}

public sealed class AIYesNoResult
{
    public long Id;
    public string MemberId = "", Key = "", QuestionId = "";
    public double P = double.NaN;                 // mean of the two orders' means (one order only: that order's mean); NaN: none
    public double PYesFirst = double.NaN, PNoFirst = double.NaN;
    public double Std = double.NaN;               // standard deviation of the received samples' p (sample, n - 1; one sample: 0)
    public int Requested, Sent, Received, ReceivedYesFirst, ReceivedNoFirst;   // Requested: samples made (all batches)
    public int Batches;
    public AIYesNoStop Stop;   // why no more samples were asked
    public AIYesNoAnswer Answer;
    public bool Default;       // the default the caller gave
    public bool UsedDefault;   // Answer is the default (not decided from p)
    public bool InBand;        // p was inside the middle band
    public bool Reused;        // an earlier answer of this key, given again (ReuseSeconds)
    public bool Held;          // an earlier failure of this key (timeout, error, one order, too few), given again without
                               // asking while AIYesNoConfig.FailHoldSeconds run: the default
    public AIYesNoSource Source;
    public string Detail = ""; // why, for Error / Limit / too few samples
    public int Ms;             // from Ask to the answer
    public int Tokens; public double Usd;   // of the answers that arrived within the limit
    public double Threshold, Band;
    public AIYesNoSample[] Samples = new AIYesNoSample[0];
    public double At;          // the engine's time when it was decided
    public double AskedAt;     // the engine's time when it was asked (an answer's age is counted from here)
    internal double DeadlineAt;
    internal AIYesNoHandle Handle, HeldHandle;
    internal bool BandDefault;   // the BandUsesDefault it was decided with

    public bool HasP => !double.IsNaN(P);
    public bool Yes => Answer == AIYesNoAnswer.Yes;
    public bool Decided => Answer != AIYesNoAnswer.Undecided;
    // "model 10/10(yf5 nf5)", "oneorder 3/10(yf3 nf0)", "timeout 0/10", "off", "limit:per-minute", "model 10/10(yf5 nf5)+reused"
    public string SourceText
    {
        get
        {
            string s = Source.ToString().ToLowerInvariant();
            if (Source == AIYesNoSource.Model || Source == AIYesNoSource.OneOrder) s += $" {Received}/{Sent}(yf{ReceivedYesFirst} nf{ReceivedNoFirst})";
            else if (Source == AIYesNoSource.Timeout || (Source == AIYesNoSource.Error && Sent > 0)) s += $" 0/{Sent}";
            if (!string.IsNullOrEmpty(Detail)) s += ":" + Detail;
            return Reused ? s + "+reused" : Held ? s + "+held" : s;
        }
    }
}

// What Ask gives back. Read it with TryGet (cheap: a field read after the engine's pump).
public sealed class AIYesNoHandle
{
    public string MemberId = "", Key = "";
    public AIYesNoResult Result;        // null while the question is in flight
    public bool Read;                   // TryGet gave the result out. A decided question nobody has read yet is what the next
                                        // Ask of the same member + key gets (for a short while), instead of a new question
    public bool Done => Result != null;
}

public sealed class AIYesNoGroup
{
    public string Key = "";
    public string[] ItemKeys = new string[0];
    public AIYesNoHandle[] Handles = new AIYesNoHandle[0];
}

public static class AIYesNoMath
{
    public static double Round4(double v) => double.IsNaN(v) ? v : Math.Round(v, 4, MidpointRounding.AwayFromZero);

    // the answer for p: yes at or above Threshold + Band, no at or below Threshold - Band (no band: below Threshold),
    // otherwise inside the band: Undecided, or the default when bandUsesDefault
    public static AIYesNoAnswer Decide(double p, double threshold, double band, bool bandUsesDefault, bool defaultYes, out bool inBand, out bool usedDefault)
    {
        inBand = false; usedDefault = false;
        if (double.IsNaN(p)) { usedDefault = true; return defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No; }
        const double eps = 1e-9;
        if (band < 0) band = 0;
        if (p >= threshold + band - eps) return AIYesNoAnswer.Yes;
        if (band <= eps || p <= threshold - band + eps) return AIYesNoAnswer.No;
        inBand = true;
        if (!bandUsesDefault) return AIYesNoAnswer.Undecided;
        usedDefault = true;
        return defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No;
    }

    // the probability of "yes" in one answer: the "yes" choice's probability; without probabilities 1 / 0 from the pick
    // (yn-harness.mjs askOnce). false: the answer says nothing usable.
    public static bool PYes(AIYesNoReply r, bool yesFirst, out double p, out bool fromPick)
    {
        p = double.NaN; fromPick = false;
        if (r == null || !r.Ok) return false;
        string yv = AIYesNoBody.YesValue(yesFirst), nv = AIYesNoBody.NoValue(yesFirst);
        if (r.Values != null && r.Probs != null)
            for (int i = 0; i < r.Values.Length && i < r.Probs.Length; i++)
                if (r.Values[i] == yv) { p = Round4(r.Probs[i]); return true; }
        if (r.Choice == yv) { p = 1; fromPick = true; return true; }
        if (r.Choice == nv) { p = 0; fromPick = true; return true; }
        return false;
    }

    public struct Stats
    {
        public int N, Yf, Nf; public double PYf, PNf, P, Std, Se; public int Tokens; public string FirstError;
        public bool Both => Yf > 0 && Nf > 0;
    }

    // the samples that arrived within the limit: counts and means per order, P = mean of the two orders' means (one
    // order only: that order's mean), Std = the sample standard deviation of all of them. Se = the standard error of P:
    // with both orders, from the spread inside each order (pooled), sqrt(v × (1/nYf + 1/nNf)) / 2 — the gap between the
    // two orders is the order bias, not noise, and unequal counts are weighed as P weighs them; with one of each, or one
    // order only, Std / sqrt(N).
    public static Stats Of(IList<AIYesNoSample> samples)
    {
        var st = new Stats { PYf = double.NaN, PNf = double.NaN, P = double.NaN, Std = double.NaN, Se = double.NaN };
        double sy = 0, sn = 0, sum = 0;
        foreach (var s in samples)
        {
            if (s.Error != null && st.FirstError == null) st.FirstError = s.Error;
            if (!s.Arrived || double.IsNaN(s.P)) continue;
            if (s.YesFirst) { sy += s.P; st.Yf++; } else { sn += s.P; st.Nf++; }
            sum += s.P; st.Tokens += s.Tokens;
        }
        st.N = st.Yf + st.Nf;
        if (st.N == 0) return st;
        if (st.Yf > 0) st.PYf = sy / st.Yf;
        if (st.Nf > 0) st.PNf = sn / st.Nf;
        st.P = st.Both ? (st.PYf + st.PNf) / 2 : st.Yf > 0 ? st.PYf : st.PNf;
        double m = sum / st.N, sq = 0, within = 0;
        foreach (var s in samples)
        {
            if (!s.Arrived || double.IsNaN(s.P)) continue;
            sq += (s.P - m) * (s.P - m);
            double om = s.YesFirst ? st.PYf : st.PNf;
            within += (s.P - om) * (s.P - om);
        }
        st.Std = st.N > 1 ? Math.Sqrt(sq / (st.N - 1)) : 0;
        st.Se = st.Both && st.N > 2 ? Math.Sqrt(within / (st.N - 2) * (1.0 / st.Yf + 1.0 / st.Nf)) / 2 : st.Std / Math.Sqrt(st.N);
        return st;
    }

    // how far p is on the yes or the no side of where the answer changes: |p - Threshold| - Band. Negative inside the
    // middle band — a mean inside the band is never "clear" (no early answer, no adaptive stop before the most).
    public static double Distance(double p, double threshold, double band)
    {
        if (band < 0) band = 0;
        return Math.Abs(p - threshold) - band;
    }

    // While samples are still out: is what arrived clear enough to answer now? At least EarlyMinPerOrder of each order
    // (and not fewer than the caller's MinPerOrder — otherwise the early answer would be the "too few" default), and the
    // mean at least EarlyFar and at least EarlySeFactor standard errors on one side of where the answer changes.
    public static bool Early(IList<AIYesNoSample> samples, double threshold, double band, int minPerOrder, AIYesNoConfig c)
    {
        if (c.EarlyMinPerOrder <= 0) return false;
        int min = Math.Max(c.EarlyMinPerOrder, minPerOrder);
        var st = Of(samples);
        if (st.Yf < min || st.Nf < min) return false;
        double dist = Distance(st.P, threshold, band);
        const double eps = 1e-9;
        return dist >= c.EarlyFar - eps && dist >= c.EarlySeFactor * st.Se - eps;
    }

    // After a batch came back whole (every sample answered or failed): stop, or None = ask another batch.
    // made: samples made so far; batch: the number of the batch that just came back (1 = first).
    public static AIYesNoStop StopWhy(IList<AIYesNoSample> samples, int made, int batch, bool fixedCount, int max, double threshold, double band, AIYesNoConfig c)
    {
        if (fixedCount) return AIYesNoStop.Fixed;
        var st = Of(samples);
        const double eps = 1e-9;
        if (st.N == 0 && st.FirstError != null) return AIYesNoStop.Failed;
        if (st.Both)
        {
            double dist = Distance(st.P, threshold, band);
            if (batch <= 1)
            {
                if (Math.Abs(st.PYf - st.PNf) <= c.CloseGap + eps && dist >= c.FarFromThreshold - eps) return AIYesNoStop.Far;
            }
            else if (dist >= c.SeFactor * st.Se - eps) return AIYesNoStop.StdError;
        }
        return made >= max ? AIYesNoStop.Max : AIYesNoStop.None;
    }

    // fills the result's numbers, source and answer from its samples (the ones that arrived within the limit)
    public static void Settle(AIYesNoResult r, AIYesNoOptions o, bool defaultYes)
    {
        var st = Of(r.Samples);
        int sent = 0;
        foreach (var s in r.Samples) if (s.Sent) sent++;
        int n = st.N, cy = st.Yf, cn = st.Nf;
        r.Tokens = st.Tokens;
        r.Sent = sent; r.Received = n; r.ReceivedYesFirst = cy; r.ReceivedNoFirst = cn;
        r.PYesFirst = Round4(st.PYf); r.PNoFirst = Round4(st.PNf); r.P = Round4(st.P); r.Std = Round4(st.Std);
        r.Default = defaultYes; r.Threshold = o.Threshold; r.Band = Math.Max(0, o.Band);
        if (n == 0)
        {
            r.Source = st.FirstError != null ? AIYesNoSource.Error : AIYesNoSource.Timeout;
            if (st.FirstError != null) r.Detail = st.FirstError;
            r.Answer = defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No; r.UsedDefault = true;
            return;
        }
        r.Source = cy > 0 && cn > 0 ? AIYesNoSource.Model : AIYesNoSource.OneOrder;
        int min = Math.Max(0, o.MinPerOrder);
        if (cy < min || cn < min)
        {
            r.Detail = r.Source == AIYesNoSource.Model ? "few" : "";
            r.Answer = defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No; r.UsedDefault = true;
            return;
        }
        r.Answer = Decide(r.P, r.Threshold, r.Band, o.BandUsesDefault, defaultYes, out r.InBand, out r.UsedDefault);
    }
}

// ---------------------------------------------------------------- transport (the real one: AIYesNo.cs, UnityWebRequest)

public sealed class AIYesNoReply
{
    public bool Ok;            // HTTP 200 with a body that was read
    public long Http;
    public string Error;       // a short cause when not Ok (never the key)
    public string Choice;      // the picked value
    public string[] Values;    // the probabilities' values …
    public double[] Probs;     // … and numbers
    public int Tokens;
}

// What a caller's code decided by itself, for the same record file (AIYesNoEngine.NoteCode).
public static class AIYesNoCodeSource { public const string Name = "code"; }

public interface IAIYesNoCall
{
    bool Done { get; }
    double DoneAt { get; }     // the engine clock's time when it completed (NaN: not known — then the time it is read counts)
    AIYesNoReply Take();       // once, when Done: reads and releases the request
    void Abort();              // releases a request that is not read
}

public interface IAIYesNoTransport
{
    IAIYesNoCall Send(string json, double timeoutSeconds);
}

// The defaults, in one place (the game reads AIPlayers/yesno-settings.json over them, AIYesNo.cs).
public sealed class AIYesNoConfig
{
    // 사용자 확정 2026-11-13: ten calls per question, fixed, all at once (five yes-first, five no-first).
    public int FixedSamples = 10;          // > 0: a question that names no count asks exactly this many; 0: adaptive by default
    // Answering early when the first answers are clear (the numbers are HEAD's first setting, NOT yet confirmed by the user):
    public int EarlyMinPerOrder = 2;       // at least this many of each order are back (0 = never answer early) …
    public double EarlyFar = 0.15;         // … and the mean is at least this far from the threshold …
    public double EarlySeFactor = 3;       // … and at least this many standard errors of the mean
    // Adaptive sampling (optional, off by default; numbers NOT yet confirmed by the user):
    public int FirstBatch = 2;             // one yes-first + one no-first
    public int BatchSize = 4;              // each later batch, half and half
    public int MaxSamples = 10;
    public double CloseGap = 0.10;         // first batch: the two orders' p differ by at most this …
    public double FarFromThreshold = 0.15; // … and the mean is at least this far from the threshold → stop at two
    public double SeFactor = 2;            // later: stop when |mean - threshold| >= SeFactor × the mean's standard error
    public double LimitSeconds = 0.8;
    // Runaway guards (사용자 결정 2026-11-13: a safety net is needed, but generous — "정상호출되다가도 막히겠는데"). These
    // are set so that normal use never meets them; only a bug or an outage does. If normal play is blocked by one, the
    // number is wrong: the log says so in a YESNO BLOCKED line, and yesno-settings.json changes it.
    public int QuestionsPerMinute = 300;   // per member, questions (not calls). Normal use is a few to a few dozen a minute; a caller
                                           // asking a new thing every frame reaches it in five seconds. 0 = no limit
    public int MaxConcurrentCalls = 64;    // calls in flight, all members — to protect the connections: four members asking one question
                                           // each (40 calls) go out at once with room to spare. More wait in a queue (a sample still
                                           // queued at the limit is not sent)
    public double LateSeconds = 3;         // a call still out this long after the limit is aborted
    public double UnreadSeconds = 5;       // a decided question nobody read is handed to the next Ask of its key up to this long after its limit
    // The least gap between two questions of the same member + key when the caller names no ReuseSeconds: inside it the
    // last model answer comes back as reused. A caller that asks again every time it has read the answer would otherwise
    // send a new question every time one came back (five a second).
    public double MinReaskSeconds = 1;     // (NOT yet confirmed by the user)
    public bool ReaskSpread = false;       // true: … and not less than 60 / QuestionsPerMinute (for a small per-minute limit: one key asked
                                           // all the time is then answered evenly over the minute; at 300 it would be 0.2s, so it is off)
    public double CodeRepeatSeconds = 30;  // NoteCode: the same member + key + answer again within this is not written again
    public double FailHoldSeconds = 2;     // after a timeout / error / one-order / too-few answer the same key is not asked again for this
                                           // long (the default comes back at once); also the least gap between two "not asked" record lines of a key
}

internal sealed class AIYesNoQuestion
{
    public long Id; public string MemberId, Key, Mk; public AIYesNoHandle Handle;
    public AIYesNoText[] Texts; public AIYesNoOptions Opt; public bool DefaultYes;
    public double Start, Deadline; public List<AIYesNoSample> Samples = new List<AIYesNoSample>();
    public bool Fixed; public int Max, BatchSize, Batch; public bool Recorded;
    public AIYesNoResult Result;   // set when decided (Final)
    public int LateArrived, LateMs, LateTokens;
    public bool AnyLate;           // a sample completed after the limit before the question was decided
    public bool Final => Result != null;
}

public sealed class AIYesNoEngine
{
    public AIYesNoConfig Config = new AIYesNoConfig();
    public IAIYesNoTransport Transport;
    public Func<string> Model = () => "";
    public Func<bool> KeyMissing, OverBudget;           // null = no such check
    public Action<string, string> Log;                  // member id, line
    public Action<string, int> Usage;                   // member id, tokens — once per answer that arrives (late ones too: they are billed)
    public Func<int, double> Cost;                      // tokens → USD
    public Action<string> Record;                       // one JSON line per decided question / note (null or RecordOn false: none)
    public Action<AIYesNoResult> Decided;               // every new decision: a question decided, or an answer given without sending (not a reused or held one)
    public Func<string> Code = () => "";                // the installed code (commit) for the record line
    public Func<string> Clock = () => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
    public bool On = true, RecordOn = true;

    private long _id;
    private int _inFlight;
    private readonly List<AIYesNoQuestion> _live = new List<AIYesNoQuestion>();          // sent or queued, not yet closed
    private readonly Queue<AIYesNoSample> _queue = new Queue<AIYesNoSample>();
    private readonly Dictionary<string, AIYesNoQuestion> _open = new Dictionary<string, AIYesNoQuestion>();     // member|key → in flight
    private readonly Dictionary<string, AIYesNoResult> _last = new Dictionary<string, AIYesNoResult>();   // member|key → last decided
    private readonly Dictionary<string, Queue<double>> _asked = new Dictionary<string, Queue<double>>();  // member → question times
    private readonly Dictionary<string, double> _quietLog = new Dictionary<string, double>();
    private readonly Dictionary<string, double> _skipRec = new Dictionary<string, double>();      // member|key|source → last "not asked" record line
    private readonly Dictionary<string, long> _lastId = new Dictionary<string, long>();            // member|key → the last record line's id (Note)
    private readonly Dictionary<string, double> _codeAt = new Dictionary<string, double>();        // member|key|question|answer → last NoteCode line
    private readonly Dictionary<string, bool> _codeAns = new Dictionary<string, bool>();           // member|key|question → its last answer
    private const double LastKeepSeconds = 300;
    private const int QuietLogSeconds = 10;
    private const double TimeEps = 1e-6;

    public int InFlight => _inFlight;
    public int Queued => _queue.Count;
    public int Live => _live.Count;

    // ---------------------------------------------------------------- ask

    public AIYesNoHandle Ask(string memberId, string key, AIYesNoText text, bool defaultYes, AIYesNoOptions opt, double now) =>
        Ask(memberId, key, text, defaultYes, opt, now, true, out _);

    // created: a new question went out (it used a place of the per-minute limit when countsAsQuestion)
    private AIYesNoHandle Ask(string memberId, string key, AIYesNoText text, bool defaultYes, AIYesNoOptions opt, double now, bool countsAsQuestion, out bool created)
    {
        created = false;
        memberId = memberId ?? ""; key = key ?? "";
        opt = opt ?? new AIYesNoOptions();
        Pump(now);   // also while switched off: what was in flight is read and released
        string mk = memberId + "|" + key;
        if (!On) return Now(memberId, key, mk, text, opt, defaultYes, AIYesNoSource.Off, "", now, false);
        if (_open.TryGetValue(mk, out var flying)) return flying.Handle;   // one question per member + key at a time
        if (_last.TryGetValue(mk, out var prev))
        {
            // decided, but nobody has read it: a caller that asks every tick and reads the handle it just got would
            // otherwise never see a result (each Ask a new question, the answers left on handles it dropped)
            // — with this call's default, threshold and band (as a reused answer is judged)
            if (prev.Handle != null && !prev.Handle.Read && now - prev.DeadlineAt <= Config.UnreadSeconds) return Refit(prev, mk, opt, defaultYes);
            // an answer's age runs from when it was asked, not from when someone got round to reading it
            double reuse = opt.ReuseSeconds >= 0 ? opt.ReuseSeconds : ReaskGap();
            if (reuse > 0 && prev.Source == AIYesNoSource.Model && prev.HasP && prev.Detail != "few" && now - prev.AskedAt <= reuse)
                return Reuse(prev, opt, defaultYes, now);
            // a failure is not asked again at once: the default comes back while the hold runs
            if (Failed(prev) && now - prev.At <= Config.FailHoldSeconds) return Hold(prev, opt, defaultYes);
        }
        var texts = Texts(text, opt);
        foreach (var t in texts) { string bad = AIYesNoBody.Problem(t); if (bad != null) return Now(memberId, key, mk, text, opt, defaultYes, AIYesNoSource.Error, bad, now, true); }
        if (Transport == null) return Now(memberId, key, mk, text, opt, defaultYes, AIYesNoSource.Error, "no transport", now, true);
        if (KeyMissing != null && KeyMissing()) return Now(memberId, key, mk, text, opt, defaultYes, AIYesNoSource.Error, "no-key", now, true);
        if (OverBudget != null && OverBudget()) return Now(memberId, key, mk, text, opt, defaultYes, AIYesNoSource.Limit, "cost-cap", now, true);
        if (countsAsQuestion)
        {
            if (OverPerMinute(memberId, now)) return Now(memberId, key, mk, text, opt, defaultYes, AIYesNoSource.Limit, "per-minute", now, true);
            _asked[memberId].Enqueue(now);
        }

        int fixedN = opt.Samples > 0 ? opt.Samples : opt.MinSamples > 0 || opt.MaxSamples > 0 || opt.BatchSize > 0 ? 0 : Config.FixedSamples;
        int first = fixedN > 0 ? fixedN : opt.MinSamples > 0 ? opt.MinSamples : Config.FirstBatch;
        int max = fixedN > 0 ? fixedN : opt.MaxSamples > 0 ? opt.MaxSamples : Config.MaxSamples;
        first = Even(first); max = Math.Max(first, Even(max));
        double limit = opt.LimitSeconds > 0 ? opt.LimitSeconds : Config.LimitSeconds;
        var q = new AIYesNoQuestion
        {
            Id = ++_id, MemberId = memberId, Key = key, Mk = mk, Texts = texts, Opt = opt, DefaultYes = defaultYes,
            Start = now, Deadline = now + limit, Fixed = fixedN > 0, Max = max, BatchSize = Even(opt.BatchSize > 0 ? opt.BatchSize : Config.BatchSize),
            Handle = new AIYesNoHandle { MemberId = memberId, Key = key },
        };
        created = true;
        AddBatch(q, first);
        _open[mk] = q; _live.Add(q);
        StartQueued(now);
        if (AllClosed(q)) { Decide(q, now, AIYesNoStop.Failed); WriteRecord(q, now); _live.Remove(q); }   // every send threw
        return q.Handle;
    }

    // the least gap between two questions of a key when the caller names none
    public double ReaskGap()
    {
        double gap = Math.Max(0, Config.MinReaskSeconds);
        if (Config.ReaskSpread && Config.QuestionsPerMinute > 0) gap = Math.Max(gap, 60.0 / Config.QuestionsPerMinute);
        return gap;
    }

    // The decided handle nobody has read, for a caller whose default, threshold or band differ from the ones it was
    // decided with: the same handle, its result judged again with this call's (the numbers stay).
    private AIYesNoHandle Refit(AIYesNoResult prev, string mk, AIYesNoOptions opt, bool defaultYes)
    {
        double band = Math.Max(0, opt.Band);
        if (prev.Default == defaultYes && prev.Threshold == opt.Threshold && prev.Band == band && prev.BandDefault == opt.BandUsesDefault) return prev.Handle;
        var r = Copy(prev, opt, defaultYes);
        r.Ms = prev.Ms; r.Tokens = prev.Tokens; r.Usd = prev.Usd; r.Handle = prev.Handle; r.BandDefault = opt.BandUsesDefault;
        if (prev.UsedDefault && !prev.InBand) { r.UsedDefault = true; r.Answer = defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No; }   // it was the default (failure, too few): this call's default
        else r.Answer = AIYesNoMath.Decide(r.P, r.Threshold, r.Band, opt.BandUsesDefault, defaultYes, out r.InBand, out r.UsedDefault);
        prev.Handle.Result = r; _last[mk] = r;
        return r.Handle;
    }

    private bool OverPerMinute(string memberId, double now)
    {
        if (!_asked.TryGetValue(memberId, out var times)) _asked[memberId] = times = new Queue<double>();
        while (times.Count > 0 && now - times.Peek() >= 60) times.Dequeue();
        return Config.QuestionsPerMinute > 0 && times.Count >= Config.QuestionsPerMinute;   // 0: no limit
    }

    // the answer was the default because the model's answer could not be used (not: the caller's band, a limit, the switch)
    private static bool Failed(AIYesNoResult r) =>
        r.UsedDefault && !r.InBand && (r.Source == AIYesNoSource.Timeout || r.Source == AIYesNoSource.Error || r.Source == AIYesNoSource.OneOrder || r.Source == AIYesNoSource.Model && r.Detail == "few");

    private static int Even(int n) => n < 2 ? 2 : n % 2 != 0 ? n + 1 : n;

    // sample k of the question: yes-first when k is even; the wording changes every pair, so each wording gets both orders
    private void AddBatch(AIYesNoQuestion q, int count) => AddBatch(q, count, q.Start);
    private void AddBatch(AIYesNoQuestion q, int count, double now)
    {
        q.Batch++;
        for (int i = 0; i < count; i++)
        {
            int k = q.Samples.Count;
            var s = new AIYesNoSample { YesFirst = k % 2 == 0, Wording = (k / 2) % q.Texts.Length, Batch = q.Batch, Owner = q, QueuedAt = now };
            q.Samples.Add(s); _queue.Enqueue(s);
        }
    }

    private static AIYesNoText[] Texts(AIYesNoText main, AIYesNoOptions opt)
    {
        int w = opt.Wordings != null ? opt.Wordings.Length : 0;
        var texts = new AIYesNoText[1 + w];
        texts[0] = main;
        for (int i = 0; i < w; i++) texts[1 + i] = opt.Wordings[i] == null ? main : opt.Wordings[i].Over(main);
        return texts;   // (a null main stays null: AIYesNoBody.Problem says so)
    }

    // Several candidates asked at once under one group key (item key = "<group>/<item>"); the group counts as one question
    // of the per-minute limit, and a group over that limit is not sent at all (every item gets the default).
    // texts[i] belongs to itemKeys[i].
    public AIYesNoGroup AskGroup(string memberId, string groupKey, string[] itemKeys, AIYesNoText[] texts, bool defaultYes, AIYesNoOptions opt, double now)
    {
        memberId = memberId ?? "";
        int n = itemKeys == null || texts == null ? 0 : Math.Min(itemKeys.Length, texts.Length);
        var g = new AIYesNoGroup { Key = groupKey ?? "", ItemKeys = new string[n], Handles = new AIYesNoHandle[n] };
        Pump(now);
        bool over = On && OverPerMinute(memberId, now), counted = false;
        for (int i = 0; i < n; i++)
        {
            g.ItemKeys[i] = itemKeys[i];
            string key = g.Key + "/" + itemKeys[i];
            if (over) { g.Handles[i] = Now(memberId, key, memberId + "|" + key, texts[i], opt ?? new AIYesNoOptions(), defaultYes, AIYesNoSource.Limit, "per-minute", now, true); continue; }
            g.Handles[i] = Ask(memberId, key, texts[i], defaultYes, opt, now, false, out bool created);
            if (created && !counted) { counted = true; _asked[memberId].Enqueue(now); }
        }
        return g;
    }

    // true once every item is decided (each by its own limit at the latest); results[i] belongs to ItemKeys[i]
    public bool TryGetGroup(AIYesNoGroup g, double now, out AIYesNoResult[] results)
    {
        results = null;
        if (g == null) return false;
        Pump(now);
        foreach (var h in g.Handles) if (h == null || !h.Done) return false;
        results = new AIYesNoResult[g.Handles.Length];
        for (int i = 0; i < results.Length; i++) { results[i] = g.Handles[i].Result; g.Handles[i].Read = true; }
        return true;
    }

    public bool TryGet(AIYesNoHandle h, double now, out AIYesNoResult result)
    {
        result = null;
        if (h == null) return false;
        if (h.Result == null) Pump(now);
        result = h.Result;
        if (result != null) h.Read = true;
        return result != null;
    }

    // The caller's later outcome of the question it asked under this key, one more record line (outcomeJson: a JSON value).
    // Only the record switch decides whether it is written (not the yes/no switch, and not whether anything was asked).
    public void Note(string memberId, string key, string outcomeJson, double now)
    {
        if (!RecordOn || Record == null) return;
        string mk = (memberId ?? "") + "|" + (key ?? "");
        _lastId.TryGetValue(mk, out long id);
        var sb = new StringBuilder(160);
        sb.Append("{\"ev\":\"note\",\"id\":").Append(id).Append(",\"at\":"); AIYesNoBody.Q(sb, Clock());
        sb.Append(",\"t\":").Append(Num(now, 2)).Append(",\"member\":"); AIYesNoBody.Q(sb, memberId);
        sb.Append(",\"key\":"); AIYesNoBody.Q(sb, key);
        sb.Append(",\"outcome\":").Append(RawJson(outcomeJson)).Append('}');
        Record(sb.ToString());
        ClearCodeRepeat(mk + "|");
    }

    private void ClearCodeRepeat(string prefix)
    {
        if (_codeAt.Count == 0) return;
        List<string> drop = null;
        foreach (var k in _codeAt.Keys)
            if (k.StartsWith(prefix, StringComparison.Ordinal)) (drop ?? (drop = new List<string>())).Add(k);
        if (drop != null) foreach (var k in drop) { _codeAt.Remove(k); _codeAns.Remove(k); }
    }

    // A decision the caller's own code made without asking (a rule that was clear), as a line of the same record file, so
    // the record holds every decision of that kind and not only the ones the model was asked about. A later Note with
    // the same key carries this line's id. A caller may call it every tick while its rule holds: the same member + key +
    // question + answer is written once — again only when the answer changes or CodeRepeatSeconds have passed.
    public void NoteCode(string memberId, string key, string questionId, string factsJson, bool answer, double now)
    {
        if (!RecordOn || Record == null) return;
        string ck = (memberId ?? "") + "|" + (key ?? "") + "|" + (questionId ?? "");
        if (_codeAns.TryGetValue(ck, out bool lastAns) && lastAns == answer && _codeAt.TryGetValue(ck, out double at) && now - at < Config.CodeRepeatSeconds) return;
        _codeAns[ck] = answer; _codeAt[ck] = now;
        if (_codeAt.Count > 1024) Sweep(now);
        long id = ++_id;
        _lastId[(memberId ?? "") + "|" + (key ?? "")] = id;
        var sb = new StringBuilder(200);
        sb.Append("{\"ev\":\"code\",\"id\":").Append(id).Append(",\"at\":"); AIYesNoBody.Q(sb, Clock());
        sb.Append(",\"t\":").Append(Num(now, 2)).Append(",\"member\":"); AIYesNoBody.Q(sb, memberId);
        sb.Append(",\"key\":"); AIYesNoBody.Q(sb, key);
        sb.Append(",\"q\":"); AIYesNoBody.Q(sb, questionId);
        sb.Append(",\"code\":"); AIYesNoBody.Q(sb, Code != null ? Code() : "");
        sb.Append(",\"facts\":").Append(RawJson(factsJson));
        sb.Append(",\"answer\":\"").Append(answer ? "yes" : "no").Append("\",\"source\":\"").Append(AIYesNoCodeSource.Name).Append("\"}");
        Record(sb.ToString());
    }

    // ---------------------------------------------------------------- answers without a call

    private AIYesNoHandle Now(string memberId, string key, string mk, AIYesNoText text, AIYesNoOptions opt, bool defaultYes, AIYesNoSource src, string detail, double now, bool log)
    {
        var r = new AIYesNoResult
        {
            MemberId = memberId, Key = key, QuestionId = opt.QuestionId ?? "", Default = defaultYes, UsedDefault = true,
            Answer = defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No, Source = src, Detail = detail ?? "", Threshold = opt.Threshold, Band = Math.Max(0, opt.Band), At = now, AskedAt = now,
        };
        // a caller may ask every frame: one log line per member and cause in ten seconds; a runaway guard (Limit) says so
        // loudly, once a minute per member and cause
        if (log && Log != null)
        {
            if (src == AIYesNoSource.Limit)
                Blocked(memberId, key, detail, detail == "per-minute"
                    ? $"the per-minute guard ({Config.QuestionsPerMinute} questions a minute per member; questionsPerMinute in yesno-settings.json)"
                    : "the month's cost cap (monthlyCapUsd in decisions-settings.json)", now);
            else
            {
                string lk = memberId + "|" + src + "|" + detail;
                if (!_quietLog.TryGetValue(lk, out double at) || now - at >= QuietLogSeconds)
                {
                    _quietLog[lk] = now;
                    Log(memberId, $"YESNO key={KeyText(key)} q={r.QuestionId} not asked: ans={AnsText(r)} src={r.SourceText} (the default; at most one such line per {QuietLogSeconds}s)");
                }
            }
        }
        // … and one record line per key and cause in FailHoldSeconds: the decision was made (by the default), so it
        // belongs to the record's population
        if (RecordOn && Record != null)
        {
            string sk = mk + "|" + src + "|" + detail;
            if (!_skipRec.TryGetValue(sk, out double at) || now - at >= Config.FailHoldSeconds)
            {
                _skipRec[sk] = now;
                if (_skipRec.Count > 1024) Sweep(now);
                r.Id = ++_id; _lastId[mk] = r.Id;
                AIYesNoText[] texts = text == null ? new AIYesNoText[0] : Texts(text, opt);
                try { Record(RecordLine(r, texts, opt, 0, r.Samples)); } catch { }
            }
        }
        Tell(r);
        return new AIYesNoHandle { MemberId = memberId, Key = key, Result = r };
    }

    // A runaway guard gave the default: one line that stands out, at most once a minute per member and cause. In normal
    // play this line means the guard's number is too small (or a caller asks in a loop).
    private const double BlockedLogSeconds = 60;
    private void Blocked(string memberId, string key, string cause, string what, double now)
    {
        if (Log == null) return;
        string lk = "blocked|" + memberId + "|" + cause;
        if (_quietLog.TryGetValue(lk, out double at) && now - at < BlockedLogSeconds) return;
        _quietLog[lk] = now;
        Log(memberId, $"YESNO BLOCKED member={memberId} key={KeyText(key)} by {what}: the default was given. A guard against runaway asking — if this is normal play, the number is too small (at most one such line a minute per member and cause)");
    }

    private AIYesNoHandle Reuse(AIYesNoResult prev, AIYesNoOptions opt, bool defaultYes, double now)
    {
        var r = Copy(prev, opt, defaultYes);
        r.Reused = true;
        r.Answer = AIYesNoMath.Decide(r.P, r.Threshold, r.Band, opt.BandUsesDefault, defaultYes, out r.InBand, out r.UsedDefault);
        return new AIYesNoHandle { MemberId = r.MemberId, Key = r.Key, Result = r };
    }

    // the same handle while the hold runs (a caller may ask every frame), unless the default differs
    private AIYesNoHandle Hold(AIYesNoResult prev, AIYesNoOptions opt, bool defaultYes)
    {
        if (prev.HeldHandle != null && prev.HeldHandle.Result.Default == defaultYes) return prev.HeldHandle;
        var r = Copy(prev, opt, defaultYes);
        r.Held = true; r.UsedDefault = true; r.Answer = defaultYes ? AIYesNoAnswer.Yes : AIYesNoAnswer.No;
        return prev.HeldHandle = new AIYesNoHandle { MemberId = r.MemberId, Key = r.Key, Result = r };
    }

    private static AIYesNoResult Copy(AIYesNoResult prev, AIYesNoOptions opt, bool defaultYes) => new AIYesNoResult
    {
        Id = prev.Id, MemberId = prev.MemberId, Key = prev.Key, QuestionId = prev.QuestionId, P = prev.P, PYesFirst = prev.PYesFirst, PNoFirst = prev.PNoFirst, Std = prev.Std,
        Requested = prev.Requested, Batches = prev.Batches, Stop = prev.Stop, Sent = prev.Sent, Received = prev.Received, ReceivedYesFirst = prev.ReceivedYesFirst, ReceivedNoFirst = prev.ReceivedNoFirst,
        Default = defaultYes, Source = prev.Source, Detail = prev.Detail, Ms = 0, Threshold = opt.Threshold, Band = Math.Max(0, opt.Band), Samples = prev.Samples, At = prev.At, AskedAt = prev.AskedAt, DeadlineAt = prev.DeadlineAt,
    };

    private void Tell(AIYesNoResult r) { try { Decided?.Invoke(r); } catch { } }

    // ---------------------------------------------------------------- pump

    // Reads what arrived, decides the questions that are complete or past their limit, starts queued calls. Called by
    // Ask / TryGet only; with nothing in flight it is one comparison.
    public void Pump(double now)
    {
        if (_live.Count == 0) return;
        for (int i = _live.Count - 1; i >= 0; i--)
        {
            var q = _live[i];
            bool out_ = false;
            foreach (var s in q.Samples)
            {
                if (s.Closed || s.Call == null) continue;
                bool done;
                try { done = s.Call.Done; } catch (Exception e) { done = true; s.Error = "poll " + e.GetType().Name; }
                if (done) Take(q, s, now); else out_ = true;
            }
            if (!q.Final)
            {
                // what is back is read before the limit is looked at: a caller that reads only every two seconds still
                // gets the answers that came within the limit (each answer's own completion time decides that)
                if (AllClosed(q))
                {
                    var stop = q.AnyLate ? AIYesNoStop.Limit : AIYesNoMath.StopWhy(q.Samples, q.Samples.Count, q.Batch, q.Fixed, q.Max, q.Opt.Threshold, q.Opt.Band, Config);
                    if (stop != AIYesNoStop.None) Decide(q, now, stop);
                    else if (now >= q.Deadline - TimeEps) Decide(q, now, AIYesNoStop.Limit);
                    else { AddBatch(q, Math.Min(q.BatchSize, q.Max - q.Samples.Count), now); out_ = true; }   // started below (StartQueued)
                }
                else if (now >= q.Deadline - TimeEps) Decide(q, now, AIYesNoStop.Limit);
                else if (!q.Opt.NoEarly && AIYesNoMath.Early(q.Samples, q.Opt.Threshold, q.Opt.Band, q.Opt.MinPerOrder, Config)) Decide(q, now, AIYesNoStop.Early);
            }
            if (q.Final) WriteRecord(q, now);
            if (!q.Final) continue;
            if (out_ && now >= q.Deadline + Config.LateSeconds - TimeEps)
            {
                int aborted = 0;
                foreach (var s in q.Samples)
                {
                    if (s.Closed || s.Call == null) continue;
                    try { s.Call.Abort(); } catch { }
                    s.Call = null; s.Closed = true; s.Error = "aborted"; _inFlight--; aborted++;
                }
                Close(q, i, aborted);
            }
            else if (!out_) Close(q, i, 0);
        }
        StartQueued(now);
    }

    private void Take(AIYesNoQuestion q, AIYesNoSample s, double now)
    {
        AIYesNoReply r = null;
        try { r = s.Call.Take(); } catch (Exception e) { s.Error = "read " + e.GetType().Name; }
        // when it completed: the transport's own time when it has one (the pump may come much later — a caller that
        // reads every two seconds, or nobody at all after an early answer), else the time it is read
        double t = now;
        try { double d = s.Call.DoneAt; if (!double.IsNaN(d) && d <= now) t = Math.Max(d, q.Start); } catch { }
        s.Call = null; s.Closed = true; _inFlight--;
        s.Ms = (int)Math.Round((t - q.Start) * 1000);
        bool inTime = t <= q.Deadline + TimeEps;
        if (r != null)
        {
            s.Tokens = r.Tokens;
            if (r.Tokens > 0) { try { Usage?.Invoke(q.MemberId, r.Tokens); } catch { } }   // every answer is billed, used or not
            if (AIYesNoMath.PYes(r, s.YesFirst, out double p, out bool pick)) { s.P = p; s.FromPick = pick; }
            else if (s.Error == null) s.Error = r.Ok ? "no answer" : (string.IsNullOrEmpty(r.Error) ? "HTTP " + r.Http : r.Error);
        }
        if (inTime && !q.Final) s.Arrived = !double.IsNaN(s.P);
        else if (inTime && q.Result.Stop == AIYesNoStop.Early) { s.Arrived = !double.IsNaN(s.P); s.AfterAnswer = true; }   // in time, but the answer is out
        else { s.Late = true; q.AnyLate = true; q.LateArrived++; q.LateMs = Math.Max(q.LateMs, s.Ms); q.LateTokens += s.Tokens; }
    }

    private static bool AllClosed(AIYesNoQuestion q)
    {
        foreach (var s in q.Samples) if (!s.Closed) return false;
        return true;
    }

    private void StartQueued(double now)
    {
        int cap = Math.Max(1, Config.MaxConcurrentCalls);
        while (_queue.Count > 0 && _inFlight < cap)
        {
            var s = _queue.Dequeue();
            var q = s.Owner;
            if (q.Final) { s.Closed = true; continue; }   // still queued at the limit: never sent
            if (now - s.QueuedAt > TimeEps) s.Waited = true;
            double limit = q.Deadline - q.Start;
            try
            {
                string json = AIYesNoBody.Build(Model(), q.Texts[s.Wording], s.YesFirst);
                s.Call = Transport.Send(json, limit + Config.LateSeconds);
                s.Sent = true; _inFlight++;
            }
            catch (Exception e) { s.Error = "send " + e.GetType().Name; s.Closed = true; }
        }
    }

    private void Decide(AIYesNoQuestion q, double now, AIYesNoStop stop)
    {
        var o = q.Opt;
        var r = new AIYesNoResult { Id = q.Id, MemberId = q.MemberId, Key = q.Key, QuestionId = o.QuestionId ?? "", Requested = q.Samples.Count, Samples = q.Samples.ToArray(), At = now, AskedAt = q.Start, DeadlineAt = q.Deadline, Handle = q.Handle, BandDefault = o.BandUsesDefault, Stop = stop, Batches = q.Batch };
        AIYesNoMath.Settle(r, o, q.DefaultYes);
        r.Ms = (int)Math.Round((now - q.Start) * 1000);
        r.Usd = Cost != null ? Cost(r.Tokens) : 0;
        q.Result = r; q.Handle.Result = r;
        _open.Remove(q.Mk);
        _last[q.Mk] = r; _lastId[q.Mk] = r.Id;
        if (_last.Count > 256) Sweep(now);
        Log?.Invoke(q.MemberId, LogLine(r));
        Tell(r);
        // the limit came while samples were waiting for a place among the calls in flight
        if (stop == AIYesNoStop.Limit)
        {
            int waited = 0;
            foreach (var s in q.Samples) if (s.Waited || !s.Sent && s.Error == null) waited++;
            if (waited > 0)
                Blocked(q.MemberId, q.Key, "queue", $"the calls-in-flight guard ({Config.MaxConcurrentCalls} at a time, all members; maxConcurrentCalls in yesno-settings.json) — {waited} of {q.Samples.Count} samples had to wait and the time limit came with {r.Received} back", now);
        }
    }

    // The record line of a decided question, once: when every sample is back or the limit has passed — an answer given
    // early is recorded with the values it was given from and the values of everything that came within the limit.
    private void WriteRecord(AIYesNoQuestion q, double now)
    {
        if (q.Recorded || !(AllClosed(q) || now >= q.Deadline - TimeEps)) return;
        q.Recorded = true;
        if (RecordOn && Record != null) { try { Record(RecordLine(q.Result, q.Texts, q.Opt, q.Deadline - q.Start, q.Samples)); } catch { } }
    }

    private void Close(AIYesNoQuestion q, int index, int aborted)
    {
        _live.RemoveAt(index);
        if (q.LateArrived > 0 || aborted > 0)
            Log?.Invoke(q.MemberId, $"YESNO #{q.Id} key={KeyText(q.Key)} late: {q.LateArrived} answer(s) after the limit, dropped (slowest {q.LateMs}ms, tok={q.LateTokens} counted){(aborted > 0 ? $"; {aborted} call(s) still out {AIFmt.F(Config.LateSeconds, 1)}s after the limit, aborted" : "")}");
    }

    private void Sweep(double now)
    {
        var old = new List<string>();
        foreach (var kv in _last) if (now - kv.Value.At > LastKeepSeconds) old.Add(kv.Key);
        foreach (var k in old) _last.Remove(k);
        old.Clear();
        foreach (var kv in _quietLog) if (now - kv.Value > LastKeepSeconds) old.Add(kv.Key);
        foreach (var k in old) _quietLog.Remove(k);
        old.Clear();
        foreach (var kv in _skipRec) if (now - kv.Value > LastKeepSeconds) old.Add(kv.Key);
        foreach (var k in old) _skipRec.Remove(k);
        if (_lastId.Count > 4096) _lastId.Clear();   // (a Note for a key this old carries id 0)
        old.Clear();
        foreach (var kv in _codeAt) if (now - kv.Value > LastKeepSeconds) old.Add(kv.Key);
        foreach (var k in old) { _codeAt.Remove(k); _codeAns.Remove(k); }
    }

    // ---------------------------------------------------------------- the log line and the record line

    private static string Num(double v, int d) => double.IsNaN(v) ? "-" : AIFmt.F(v, d);
    private static string JNum(double v, int d) => double.IsNaN(v) ? "null" : AIFmt.F(v, d);
    private static string AnsText(AIYesNoResult r) => (r.Answer == AIYesNoAnswer.Yes ? "yes" : r.Answer == AIYesNoAnswer.No ? "no" : "undecided") + (r.UsedDefault ? "(default)" : "");

    // YESNO #7 key=engage:e12 q=fight.engage p=0.62 yf=0.60 nf=0.64 sd=0.03 n=10/10 batches=3 stop=max thr=0.50 band=0.00 ans=yes src=model 10/10(yf5 nf5) ms=212 tok=12340 usd=0.000049
    public static string LogLine(AIYesNoResult r) =>
        $"YESNO #{r.Id} key={KeyText(r.Key)} q={KeyText(r.QuestionId)} p={Num(r.P, 2)} yf={Num(r.PYesFirst, 2)} nf={Num(r.PNoFirst, 2)} sd={Num(r.Std, 2)} n={r.Received}/{r.Requested} batches={r.Batches} stop={r.Stop.ToString().ToLowerInvariant()} thr={Num(r.Threshold, 2)} band={Num(r.Band, 2)} ans={AnsText(r)} src={r.SourceText} ms={r.Ms} tok={r.Tokens} usd={AIFmt.F(r.Usd, 6)}";

    // a key in a log line: blanks become '_' so the line still splits on blanks (the record file has the key as it is)
    public static string KeyText(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        StringBuilder sb = null;
        for (int i = 0; i < key.Length; i++)
            if (char.IsWhiteSpace(key[i]) || char.IsControl(key[i])) { if (sb == null) sb = new StringBuilder(key); sb[i] = '_'; }
        return sb == null ? key : sb.ToString();
    }

    private static void TextJson(StringBuilder sb, AIYesNoText t)
    {
        sb.Append("{\"situation\":"); AIYesNoBody.Q(sb, t.Situation);
        sb.Append(",\"question\":"); AIYesNoBody.Q(sb, t.Question);
        sb.Append(",\"yes\":"); AIYesNoBody.Q(sb, t.Yes);
        sb.Append(",\"no\":"); AIYesNoBody.Q(sb, t.No);
        sb.Append(",\"yesFact\":"); AIYesNoBody.Q(sb, t.YesFact);
        sb.Append(",\"noFact\":"); AIYesNoBody.Q(sb, t.NoFact);
        sb.Append(",\"criterion\":"); AIYesNoBody.Q(sb, t.Criterion);
        sb.Append(",\"summary\":"); AIYesNoBody.Q(sb, t.Summary);
        sb.Append(",\"persona\":"); AIYesNoBody.Q(sb, t.Persona);
        // as sent: the request's input, instructions and the two choice texts
        sb.Append(",\"sent\":{\"input\":"); AIYesNoBody.Q(sb, AIYesNoBody.Input(t));
        sb.Append(",\"instructions\":"); AIYesNoBody.Q(sb, AIYesNoBody.Instructions(t));
        sb.Append(",\"yes\":"); AIYesNoBody.Q(sb, AIYesNoBody.YesChoice(t));
        sb.Append(",\"no\":"); AIYesNoBody.Q(sb, AIYesNoBody.NoChoice(t));
        sb.Append("}}");
    }

    // a JSON value given as text goes in as it is; anything that does not look like one goes in as a string
    internal static string RawJson(string json)
    {
        string t = (json ?? "").Trim();
        if (t.Length == 0) return "null";
        bool looks = t.IndexOf('\n') < 0 && t.IndexOf('\r') < 0 && (t[0] == '{' && t[t.Length - 1] == '}' || t[0] == '[' && t[t.Length - 1] == ']');
        if (looks) { try { if (ExpJsonCheck(t)) return t; } catch { } }
        return AIYesNoBody.Q(t);
    }
    // brackets and quotes balance (a light check: the record line must stay one valid line)
    private static bool ExpJsonCheck(string t)
    {
        int depth = 0; bool str = false;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (str) { if (c == '\\') i++; else if (c == '"') str = false; continue; }
            if (c == '"') str = true;
            else if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']') { depth--; if (depth < 0) return false; if (depth == 0 && i != t.Length - 1) return false; }
        }
        return depth == 0 && !str;
    }

    private string RecordLine(AIYesNoResult r, AIYesNoText[] texts, AIYesNoOptions o, double limitS, IList<AIYesNoSample> all)
    {
        var sb = new StringBuilder(2048);
        sb.Append("{\"ev\":\"ask\",\"id\":").Append(r.Id).Append(",\"at\":"); AIYesNoBody.Q(sb, Clock());
        sb.Append(",\"t\":").Append(Num(r.At, 2)).Append(",\"member\":"); AIYesNoBody.Q(sb, r.MemberId);
        sb.Append(",\"key\":"); AIYesNoBody.Q(sb, r.Key);
        sb.Append(",\"q\":"); AIYesNoBody.Q(sb, r.QuestionId);
        sb.Append(",\"model\":"); AIYesNoBody.Q(sb, Model());
        sb.Append(",\"code\":"); AIYesNoBody.Q(sb, Code != null ? Code() : "");
        sb.Append(",\"texts\":[");
        for (int i = 0; i < texts.Length; i++) { if (i > 0) sb.Append(','); TextJson(sb, texts[i]); }
        sb.Append("],\"facts\":").Append(RawJson(o.FactsJson));
        sb.Append(",\"p\":").Append(JNum(r.P, 4)).Append(",\"pYf\":").Append(JNum(r.PYesFirst, 4)).Append(",\"pNf\":").Append(JNum(r.PNoFirst, 4)).Append(",\"sd\":").Append(JNum(r.Std, 4));
        sb.Append(",\"n\":").Append(r.Requested).Append(",\"sent\":").Append(r.Sent).Append(",\"got\":").Append(r.Received).Append(",\"gotYf\":").Append(r.ReceivedYesFirst).Append(",\"gotNf\":").Append(r.ReceivedNoFirst);
        var fin = AIYesNoMath.Of(all);   // everything that came within the limit (more than the answer's own when it was early)
        var finAns = fin.N == r.Received ? r.Answer : AIYesNoMath.Decide(fin.P, r.Threshold, r.Band, o.BandUsesDefault, r.Default, out _, out _);
        sb.Append(",\"final\":{\"p\":").Append(JNum(AIYesNoMath.Round4(fin.P), 4)).Append(",\"pYf\":").Append(JNum(AIYesNoMath.Round4(fin.PYf), 4)).Append(",\"pNf\":").Append(JNum(AIYesNoMath.Round4(fin.PNf), 4))
          .Append(",\"sd\":").Append(JNum(AIYesNoMath.Round4(fin.Std), 4)).Append(",\"got\":").Append(fin.N).Append(",\"gotYf\":").Append(fin.Yf).Append(",\"gotNf\":").Append(fin.Nf)
          .Append(",\"answer\":\"").Append(finAns == AIYesNoAnswer.Yes ? "yes" : finAns == AIYesNoAnswer.No ? "no" : "undecided").Append("\"}");
        sb.Append(",\"batches\":").Append(r.Batches).Append(",\"stop\":\"").Append(r.Stop.ToString().ToLowerInvariant()).Append('"');
        sb.Append(",\"samples\":[");
        for (int i = 0; i < r.Samples.Length; i++)
        {
            var s = r.Samples[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"o\":\"").Append(s.YesFirst ? "yf" : "nf").Append("\",\"b\":").Append(s.Batch).Append(",\"w\":").Append(s.Wording).Append(",\"p\":").Append(double.IsNaN(s.P) ? "null" : JNum(s.P, 4))
              .Append(",\"sent\":").Append(s.Sent ? "true" : "false").Append(",\"ms\":").Append(s.Ms >= 0 ? s.Ms.ToString(CultureInfo.InvariantCulture) : "null");
            if (s.AfterAnswer) sb.Append(",\"after\":true");   // within the limit, after the early answer: in "final" only
            if (s.Late) sb.Append(",\"late\":true");
            if (s.FromPick) sb.Append(",\"pick\":true");
            if (s.Tokens > 0) sb.Append(",\"tok\":").Append(s.Tokens);
            if (s.Error != null) { sb.Append(",\"err\":"); AIYesNoBody.Q(sb, s.Error); }
            sb.Append('}');
        }
        sb.Append("],\"thr\":").Append(JNum(r.Threshold, 4)).Append(",\"band\":").Append(JNum(r.Band, 4)).Append(",\"bandDefault\":").Append(o.BandUsesDefault ? "true" : "false")
          .Append(",\"minPerOrder\":").Append(o.MinPerOrder).Append(",\"limitS\":").Append(JNum(limitS, 2))
          .Append(",\"default\":").Append(r.Default ? "true" : "false")
          .Append(",\"answer\":\"").Append(r.Answer == AIYesNoAnswer.Yes ? "yes" : r.Answer == AIYesNoAnswer.No ? "no" : "undecided").Append('"')
          .Append(",\"usedDefault\":").Append(r.UsedDefault ? "true" : "false").Append(",\"inBand\":").Append(r.InBand ? "true" : "false")
          .Append(",\"source\":\"").Append(r.Source.ToString().ToLowerInvariant()).Append("\",\"detail\":"); AIYesNoBody.Q(sb, r.Detail);
        sb.Append(",\"ms\":").Append(r.Ms).Append(",\"tokens\":").Append(r.Tokens).Append(",\"usd\":").Append(JNum(r.Usd, 8)).Append('}');
        return sb.ToString();
    }
}

// Appends record lines to <dir>/yesno-<stamp>.jsonl off the caller's thread (the mod's experience records written on
// the main thread were the main cause of frame stalls: 기록쓰기분리). Post only queues; one thread-pool worker appends
// what is queued (open, append, close per batch — nothing stays buffered when the game ends). One recorder = one file:
// every line of a game run goes to the file its first line made (only a file past MaxFileBytes is followed by a new
// one, and a change of folder starts one there); the folder is kept under MaxFolderBytes by deleting the oldest files.
// The worker never calls back: a failure is kept and given to the next Post / Flush on the caller's thread (as AILatestWriter).
// Lines reach the file in the order they were posted: the worker and Flush each take queued lines, seal and write them
// all under _io, so lines taken first are written first (a batch whose Seal waits holds back the batch after it).
// 2026-11-14: Seal used to wait outside _io, and Flush's later 'ask' line could reach the file before the worker's first line.
// Post takes only _gate (never _io), so the caller of Post — the game's main thread — never waits for a Seal or a write.
public sealed class AIYesNoRecorder
{
    public long MaxFileBytes = 16L << 20, MaxFolderBytes = 256L << 20;
    private readonly object _gate = new object(), _io = new object();
    private readonly Action<Exception> _onError;
    private readonly List<string> _pending = new List<string>();
    private string _dir, _fileDir;   // _fileDir: the folder _file was made in, as the caller wrote it
    private volatile string _file;   // set under _io; read without it, so CurrentFile does not wait for a Seal
    private bool _running;
    private Exception _error;
    public int Lines { get; private set; }
    public int Failures { get; private set; }
    public string CurrentFile => _file;

    // Optional: each line passes through this just before it is written — on the writing thread, under _io, so it may
    // wait (AIYesNoCodeMark.Seal: the installed code that was still being read when the line was made); Post never does.
    public Func<string, string> Seal;

    public AIYesNoRecorder(Action<Exception> onError = null) { _onError = onError; }

    private string[] Sealed(string[] lines)
    {
        var seal = Seal;
        if (seal == null) return lines;
        for (int i = 0; i < lines.Length; i++) { try { lines[i] = seal(lines[i]) ?? lines[i]; } catch { } }
        return lines;
    }

    private void ReportPending()
    {
        Exception e;
        lock (_gate) { e = _error; _error = null; }
        if (e != null) _onError?.Invoke(e);
    }

    public void Post(string dir, string line)
    {
        ReportPending();
        lock (_gate)
        {
            _dir = dir; _pending.Add(line);
            if (_pending.Count > 4096) _pending.RemoveAt(0);   // a writer that cannot write does not grow without bound
            if (_running) return;
            _running = true;
        }
        ThreadPool.QueueUserWorkItem(_ => Run());
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                lock (_io)   // take, seal and write as one: the order taken is the order written
                {
                    string[] lines; string dir;
                    lock (_gate)
                    {
                        if (_pending.Count == 0) { _running = false; return; }
                        lines = _pending.ToArray(); _pending.Clear(); dir = _dir;
                    }
                    Write(dir, Sealed(lines));
                }
            }
        }
        catch (Exception e) { lock (_gate) { _error = e; _running = false; } }
    }

    private void Write(string dir, string[] lines)
    {
        lock (_io)
        {
            try
            {
                Directory.CreateDirectory(dir);
                // the folder is compared as the caller wrote it: Path.GetDirectoryName(_file) gives the separators back
                // changed (Unity's persistentDataPath has '/', so in the game it never equalled dir: a new file per write)
                bool fresh = _file == null || !string.Equals(_fileDir, dir, StringComparison.Ordinal);
                if (!fresh) { var fi = new FileInfo(_file); fresh = fi.Exists && fi.Length >= MaxFileBytes; }
                if (fresh)
                {
                    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                    string f = Path.Combine(dir, $"yesno-{stamp}.jsonl");
                    for (int k = 2; File.Exists(f); k++) f = Path.Combine(dir, $"yesno-{stamp}-{k}.jsonl");
                    _file = f; _fileDir = dir;
                    Retain(dir);
                }
                var sb = new StringBuilder();
                foreach (var l in lines) sb.Append(l).Append('\n');
                File.AppendAllText(_file, sb.ToString(), new UTF8Encoding(false));
                Lines += lines.Length;
            }
            catch (Exception e) { Failures++; lock (_gate) _error = e; }
        }
    }

    private void Retain(string dir)
    {
        try
        {
            var files = new List<FileInfo>(new DirectoryInfo(dir).GetFiles("yesno-*.jsonl"));
            files.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));   // the stamp in the name: oldest first
            long total = 0;
            foreach (var f in files) total += f.Length;
            for (int i = 0; i < files.Count && total > MaxFolderBytes; i++) { total -= files[i].Length; files[i].Delete(); }
        }
        catch { }
    }

    // writes what is queued on the calling thread, after a write in progress (tests; a shutdown hook if one is added).
    // It may wait as long as a Seal does (AIYesNoCodeMark: at most WaitMs, once per run), so it is not for the game's
    // frames: the game only Posts.
    public void Flush()
    {
        lock (_io)   // as Run: take, seal and write as one
        {
            string[] lines; string dir;
            lock (_gate) { lines = _pending.ToArray(); _pending.Clear(); dir = _dir; }
            if (lines.Length > 0) Write(dir, Sealed(lines));
        }
        ReportPending();
    }
}

// The installed code ("<commit>[+dirty]@<branch>", AIInstallMark) for the record's "code" field. Reading it hashes the
// installed scripts, so it is read once on a background thread, started by the first use — and the first record lines
// are made before it is there. Until then Current is a token only this object writes; the recorder's writing thread
// passes each line through Seal, which waits for the value (it is a background thread: nothing waits on the caller's)
// and puts it where the token stands. So the first line carries the real value too. Only when the value does not come
// within WaitMs is a line written without it, and then the field says why ("pending: …").
public sealed class AIYesNoCodeMark
{
    public readonly string Token = "pending:" + Guid.NewGuid().ToString("N");
    public int WaitMs = 10000;
    private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
    private volatile string _value;
    private volatile bool _gaveUp;   // waited once in vain: later lines do not wait again (each would hold the writer WaitMs)

    public bool Ready => _value != null;
    public string Current => _value ?? Token;
    public void Set(string value) { _value = string.IsNullOrEmpty(value) ? "unmarked" : value; _ready.Set(); }

    public string Seal(string line)
    {
        if (line == null || line.IndexOf(Token, StringComparison.Ordinal) < 0) return line;
        string v = _value;
        if (v == null && !_gaveUp)
        {
            try { _ready.Wait(Math.Max(0, WaitMs)); } catch { }
            v = _value;
            if (v == null) _gaveUp = true;
        }
        if (v == null) v = "pending: the install mark was not read within " + AIFmt.F(Math.Max(0, WaitMs) / 1000.0, 1) + "s of the record's first line";
        string q = AIYesNoBody.Q(v);
        return line.Replace(Token, q.Substring(1, q.Length - 2));   // inside a JSON string: escaped as one
    }
}

// The persona file: one line per member, "<member id>: <the line>" ("*" = every member without a line of its own; "#"
// starts a comment line). The line goes into the situation text as it is (AIYesNoText.Persona).
public static class AIYesNoPersona
{
    public static Dictionary<string, string> Parse(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(text)) return d;
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line[0] == '#') continue;
            int i = line.IndexOf(':');
            if (i <= 0) continue;
            string id = line.Substring(0, i).Trim(), val = line.Substring(i + 1).Trim();
            if (id.Length > 0 && val.Length > 0) d[id] = val;
        }
        return d;
    }

    public static string Of(Dictionary<string, string> d, string memberId)
    {
        if (d == null) return "";
        if (!string.IsNullOrEmpty(memberId) && d.TryGetValue(memberId, out var v)) return v;
        return d.TryGetValue("*", out var all) ? all : "";
    }
}
