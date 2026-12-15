// AIBasePlanAsk — 기지 설계 ②단계 N7 (설계 2026-11-16-기지설계-2단계 design.md 3.3 · 3.3-2, 6장 N7): asking the host before a person's
// (or not known) object is moved, and reading the answer. Unity-free: core-tests BASEPLANASK. The base area's asking
// (Core/AIBaseAreaAsk.cs) is the model; nothing of it is changed.
//   CanOpen   one open question a base (확인2, with the base area's: an open base area question → none now), the move switch on, the
//             host in the game (고침 4: a question the host cannot see is not asked — it would count as asked)
//   Open      up to three planned moves of a person's / not known object → asked (its times + 1), one question (q1 …)
//   Lines     what is said, 80 chars a line, no coordinates (a direction and tiles from the base point / core)
//   Classify  (꼭2 · 고침 2 확인6 · review-C 꼭2) read conservatively: only a number points (①, 1번, 첫째, a list "1번, 2번" ·
//             "1번이랑 2번", or '다 · 모두 · 전부 · 둘 다' first in the line) — an object's name or '거기' is asked again by number. Each
//             number owns the words after it to the next number: a no · leave-out word there (안 · 못 · 말고 · 빼고 · 마 · 그대로 · 싫 …)
//             is never a yes. A no word before the first number or one number given both ("다 돼, 1번은 빼고"): Mixed — no yes, asked
//             again. A question ('?', 돼냐 · 되나 …) is no answer (asked to confirm). A yes / no with no pointer: asked which number (10 min
//             a question). 어디 · 어느 · 왜 with a number: an ask-back. Anything else goes on as before
//   Apply     the answer: each pointed move yes → ok / no → kept; '1번만 돼' → the rest of the question asked once with no answer
//             (none); every move decided → the question closed (answered). Received says only what Apply really set (review-C 확인4)
//   ReleaseOf '@멤버 화로 옮겨도 돼' outside a question: that one asked object released (3.3-2 풀림; review-C 확인7: one object of the
//             name, no no-word in the line)
//   Expire    a day open → stale, the asking member gone → session_end (3.3 닫힘)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

public enum MoveHeardKind { Other, Answer, NoPoint, Question, AskBack, Mixed }   // Mixed (review-C 꼭2): yes and no meet so that which number is meant is not clear — no yes, asked again

public sealed class MoveHeard
{
    public MoveHeardKind Kind = MoveHeardKind.Other;
    public readonly Dictionary<string, bool> Verdicts = new Dictionary<string, bool>(StringComparer.Ordinal);   // move id → yes
    public readonly List<string> Refs = new List<string>();   // the move ids pointed at (an answer, a question, an ask-back)
    public bool Only;                                         // '1번만 돼': the rest of the question are no-answers
}

public static class AIBasePlanAsk
{
    public const int LineChars = 80, MaxMoves = 3;
    public const string FirstLine = "기지 정리: 쓰기 편하게 옮기고 싶은 게 있어요(사람이 놓았거나 처음부터 있던 것).";
    public const string LastLine = "그대로 두실 거면 '다 그대로'. 한 번만 여쭙고 다시 묻지 않을게요.";
    public const string WhichLine = "몇 번 말씀이세요? '1번 돼'처럼 번호로 답해 주세요.";
    public const string YieldLine = "기지 범위부터 여쭐게요 — 옮기기 질문은 나중에 다시 할게요.";
    public const string MixedLine = "어느 번호를 옮길지 헷갈려요 — '1번 돼', '2번 안 돼'처럼 번호마다 답해 주세요.";

    // ------------------------------------------------------------------ names (the words the host uses for the objects)

    static readonly (string item, string[] names)[] Names =
    {
        ("Furnace", new[] { "화로" }), ("CookingPot", new[] { "요리 솥", "솥" }), ("WoodenWorkBench", new[] { "작업대" }), ("Workbench", new[] { "작업대" }),
        ("Anvil", new[] { "모루" }), ("InventoryChest", new[] { "상자" }), ("WoodenChest", new[] { "상자" }), ("SalvageAndRepairStation", new[] { "분해 작업대", "분해대" }),
    };
    public static string NameOf(string item)
    {
        foreach (var n in Names) if (string.Equals(n.item, item, StringComparison.OrdinalIgnoreCase)) return n.names[0];
        if ((item ?? "").IndexOf("Chest", StringComparison.OrdinalIgnoreCase) >= 0) return "상자";
        return item ?? "";
    }
    /// <summary>TPC R2 (결함 후보 7): word + the particle its last syllable takes — 은/는 · 이/가 · 을/를 · 과/와 · 으로/로 (ㄹ 받침: 로).
    /// josa: either form ("는", "를", "로" …).</summary>
    public static string With(string word, string josa)
    {
        word = word ?? "";
        char c = word.Length > 0 ? word[word.Length - 1] : ' ';
        bool hangul = c >= '가' && c <= '힣';
        int fin = hangul ? (c - '가') % 28 : 0;   // 0: no final consonant; 8: ㄹ
        bool has = fin != 0;
        switch (josa)
        {
            case "은": case "는": return word + (has ? "은" : "는");
            case "이": case "가": return word + (has ? "이" : "가");
            case "을": case "를": return word + (has ? "을" : "를");
            case "과": case "와": return word + (has ? "과" : "와");
            case "으로": case "로": return word + (has && fin != 8 ? "으로" : "로");
            default: return word + josa;
        }
    }
    /// <summary>An object's name with its particle ("요리 솥은", "화로는").</summary>
    public static string NameWith(string item, string josa) => With(NameOf(item), josa);
    /// <summary>
    /// A moving object not found (its move ended lost): upper (the member's upper LLM usable) — asked to say where it is seen; else
    /// no LLM takes words now, so the host is asked to put it where wanted.
    /// </summary>
    public static string LostText(string item, bool upper) => upper
        ? $"{NameWith(item, "가")} 사라졌어요(원래 자리 근처) — 줍거나 상자에서 보이면 말해 주세요."
        : $"{NameWith(item, "가")} 사라졌어요(원래 자리 근처) — 지금은 받아 줄 LLM이 없어 말로 알려 주셔도 받을 수 없어요. 보이면 원하는 자리에 직접 놓아 주세요(이 옮기기는 그만둠).";
    /// <summary>A member picked up the moving object (it rose in that bag): that member places it (restore: the put back's words).</summary>
    public static string HandText(string item, bool restore = false) => restore ? HandBackText(item) : $"아까 주운 {NameWith(item, "를")} 기지 설계 자리에 놓을게요.";
    /// <summary>The same for an object being put back on its own tile.</summary>
    public static string HandBackText(string item) => $"아까 주운 {NameWith(item, "를")} 원래 자리에 다시 놓을게요.";
    /// <summary>A member took the moving object out of the chest it waited in.</summary>
    public static string TakenText(string item) => $"상자에서 꺼낸 {NameWith(item, "를")} 기지 설계 자리에 놓을게요.";
    /// <summary>The moving object is in a main base chest: taken out once the current task finishes and placed on its design slot.</summary>
    public static string ChestWaitText(string item, int x, int y) => $"{NameWith(item, "가")} 기지 상자({x},{y})에 들어가 있어요 — 하던 일 끝나면 꺼내서 기지 설계 자리에 놓을게요.";
    /// <summary>An object being put back found in a chest: the move ends.</summary>
    public static string ChestLostText(string item, int x, int y) => $"{NameWith(item, "가")} 상자({x},{y})에 들어가 있어요 — 옮기기는 그만둘게요.";
    /// <summary>The host picked up the moving object: the move ends.</summary>
    public static string HostText(string item) => $"{NameWith(item, "를")} 주우셨네요 — 옮기기는 그만둘게요.";
    /// <summary>Another object stands on the moving object's tile: the move ends.</summary>
    public static string OtherText(string item, int x, int y, string other) => $"{NameWith(item, "가")} 있던 자리({x},{y})에 다른 물건({NameOf(other)})이 있어서 옮기기는 그만둘게요.";
    /// <summary>The carrier went down with the object: where it is, and where it goes once it is back in the bag (restore: its own tile).</summary>
    public static string GraveText(string item, int x, int y, bool restore)
        => $"{NameWith(item, "를")} 들고 있다가 쓰러졌어요 — 무덤({x},{y})에 있을 거예요. 되찾으면 {(restore ? "원래 자리에" : "기지 설계 자리에")} 놓을게요.";
    /// <summary>The ask-back line: "화로는 제작 구역, 상자 자리 곁으로 옮기려고 해요."</summary>
    public static string AskBackLine(BasePlanRecord r, BasePlanMove m) => $"{NameWith(m.Item, "는")} {With(Target(r, m), "로")} 옮기려고 해요.";

    static IEnumerable<string> NamesOf(string item)
    {
        foreach (var n in Names) if (string.Equals(n.item, item, StringComparison.OrdinalIgnoreCase)) foreach (var s in n.names) yield return s;
        if ((item ?? "").IndexOf("Chest", StringComparison.OrdinalIgnoreCase) >= 0) yield return "상자";
    }

    // ------------------------------------------------------------------ open

    /// <summary>"" a move question may open now, else why: the switch off, the host not in the game, a question open (the base area's too),
    /// no planned move of a person's object.</summary>
    public static string CanOpen(BasePlanRecord r, bool moveOn, bool hostIn, bool areaAskOpen)
    {
        if (!moveOn) return "switch off";
        if (r == null) return "no design";
        if (!r.Moves.Exists(m => m.State == BasePlanMove.Planned && m.Owner == BasePlanMove.OwnerUnknown)) return "nothing to ask";
        if (r.Asks.Exists(q => q.State == BasePlanMoveAsk.Open)) return "a move question open";
        if (areaAskOpen) return "basearea q open";
        if (!hostIn) return "host not in the game";
        return "";
    }

    /// <summary>A question of up to three planned moves of a person's / not known object (their state asked, times + 1); shown: the host saw
    /// it (the chat went out with the host in the game). null: nothing to ask.</summary>
    public static BasePlanMoveAsk Open(BasePlanRecord r, string by, long unix, bool shown)
    {
        var ms = r.Moves.FindAll(m => m.State == BasePlanMove.Planned && m.Owner == BasePlanMove.OwnerUnknown);
        if (ms.Count == 0) return null;
        if (ms.Count > MaxMoves) ms.RemoveRange(MaxMoves, ms.Count - MaxMoves);
        int n = 0;
        foreach (var a in r.Asks) if (a.Id.StartsWith("q", StringComparison.Ordinal) && int.TryParse(a.Id.Substring(1), out int k) && k > n) n = k;
        var q = new BasePlanMoveAsk { Id = "q" + (n + 1).ToString(CultureInfo.InvariantCulture), By = by ?? "", Unix = unix, Shown = shown };
        foreach (var m in ms) { m.State = BasePlanMove.Asked; m.Ask = q.Id; m.Times++; q.Moves.Add(m.Id); }
        r.Asks.Add(q);
        return q;
    }

    // ------------------------------------------------------------------ the words

    /// <summary>A tile's place in words from the base point (or the core): "코어 동쪽 4칸" — no coordinates.</summary>
    public static string Where(int x, int y, int bx, int by, bool core)
    {
        int dx = x - bx, dy = y - by, d = Math.Max(Math.Abs(dx), Math.Abs(dy));
        string from = core ? "코어" : "기지 지점";
        if (d == 0) return from + " 자리";
        string ns = Math.Abs(dy) * 2 >= Math.Abs(dx) && dy != 0 ? (dy > 0 ? "북" : "남") : "";
        string ew = Math.Abs(dx) * 2 >= Math.Abs(dy) && dx != 0 ? (dx > 0 ? "동" : "서") : "";
        return $"{from} {ns}{ew}쪽 {d}칸";
    }

    /// <summary>The move's target in words: the zone and the chest it goes beside ("제작 구역, 광물 상자 곁").</summary>
    public static string Target(BasePlanRecord r, BasePlanMove m)
    {
        var z = r.Zones.Find(q => q.Id == m.ToZone);
        string zone = z == null ? m.ToZone : z.Kind == "craft" ? "제작 구역" : z.Kind == "store" ? "창고 구역" : z.Kind == "farm" ? "밭" : z.Id;
        var t = r.Slots.Find(s => s.Id == m.To);
        var chest = t == null ? null : r.Slots.Find(s => s.Pair == t.Id && s.Use != "" && s.Use != "?");   // 3판: an older record's '?' is no group
        // TPC R1 (결함 후보 4): a chest slot whose group waits for the station ('?') is said in words
        return chest == null ? zone : $"{zone}, {chest.Use} 상자 곁";
    }

    /// <summary>3.3 묻는 말: the first line, one line a move, the answer line naming the speaker, the last line — each 80 chars at most.</summary>
    public static List<string> Lines(BasePlanRecord r, BasePlanMoveAsk q, string speaker, int bx, int by, bool core)
    {
        var l = new List<string> { FirstLine };
        for (int i = 0; i < q.Moves.Count; i++)
        {
            var m = r.Moves.Find(x => x.Id == q.Moves[i]);
            if (m == null) continue;
            l.Add(Cut($"{i + 1}번 {NameOf(m.Item)}({Where(m.EntX, m.EntY, bx, by, core)}) → {Target(r, m)}"));   // "1번": the chat font has no ①… (Classify reads ① too)
        }
        l.Add(Cut(q.Moves.Count > 1 ? $"번호로 답해 주세요: '1번 돼', '1번 2번 돼', '다 돼', '2번 안 돼' (@{speaker})" : $"번호로 답해 주세요: '1번 돼', '1번 안 돼' (@{speaker})"));
        l.Add(LastLine);
        return l;
    }
    static string Cut(string s) => s.Length <= LineChars ? s : s.Substring(0, LineChars - 1) + "…";

    /// <summary>'did you mean yes?' for a line ending in '?' with numbers in it (꼭2 확인6).</summary>
    public static string ConfirmLine(IList<int> nos) => $"{string.Join(" ", ToList(nos).ConvertAll(n => n + "번"))} 옮겨도 된다는 뜻이면 '{string.Join(" ", ToList(nos).ConvertAll(n => n + "번"))} 돼'라고 해 주세요.";
    static List<int> ToList(IList<int> l) => new List<int>(l);

    /// <summary>The words said after an answer (review-C 확인4): only the moves the answer really set — yes and now ok — are 'to be moved';
    /// a number whose move is no longer asked (a new design took it away, or answered before) is said as such. done: Apply's.</summary>
    public static string Received(BasePlanMoveAsk q, MoveHeard h, BasePlanRecord r, IList<string> done)
    {
        var yes = new List<string>(); var no = new List<string>(); var gone = new List<string>();
        for (int i = 0; i < q.Moves.Count; i++)
        {
            if (!h.Verdicts.TryGetValue(q.Moves[i], out bool y)) continue;
            var m = r?.Moves.Find(x => x.Id == q.Moves[i]);
            bool set = done != null && done.Contains(q.Moves[i]) && m != null;
            if (!set) gone.Add((i + 1) + "번");
            else if (y && (m.State == BasePlanMove.Ok || m.State == BasePlanMove.OkKept)) yes.Add((i + 1) + "번");
            else if (!y) no.Add((i + 1) + "번");
        }
        string s = "알겠어요";
        if (yes.Count > 0) s += $" — {string.Join(" ", yes)} 옮길게요";
        if (no.Count > 0) s += $"{(yes.Count > 0 ? "," : " —")} {string.Join(" ", no)}은 그대로 둘게요";
        if (h.Only && yes.Count > 0) s += " (나머지는 그대로)";
        if (gone.Count > 0) s += $"{(yes.Count + no.Count > 0 ? "," : " —")} {string.Join(" ", gone)}은 설계가 바뀌어 지금은 옮기지 않아요";
        return Cut(s + ".");
    }

    // ------------------------------------------------------------------ Classify (꼭2 · 고침 2 확인6 · review-C 꼭2)

    public static readonly string[] NoWords = { "안 돼", "안돼", "안 됨", "싫", "그대로", "놔둬", "두어", "두자", "하지 마", "지 마", "말아", "말고", "빼고", "제외", "안 옮", "못 옮", "ㄴㄴ", "아니" };
    public static readonly string[] YesWords = { "돼", "된다", "좋아", "옮겨", "응", "그래", "ㅇㅇ" };
    // a no answer: the no words and the leave-out words (review-C 꼭2: 빼고 · 말고 · 제외 · ~지 마)
    const string No = @"(안\s*돼|안\s*됨|안\s*되|싫|그대로|놔둬|두어|두자|하지\s*마|지\s*마|마세요|말아|말고|빼고|빼(?![가-힣])|빼줘|제외|안\s*옮|못\s*옮|ㄴㄴ|아니)";
    // review-C 꼭2 (HEAD): any no or leave-out word near a number keeps it from being a yes — 안 · 못 · 마 besides the no words ("1번 된다고
    // 안 했어": no yes, and no 'no' either: the line goes on)
    const string Neg = No + @"|(?<![가-힣])안|못|(?<![가-힣])마(?![가-힣])";
    const string Yes = @"(돼|된다|좋아|옮겨|응|그래|ㅇㅇ)";
    const string Back = @"(어디|어느|왜|뭐|무슨|언제|어떻게|어째)";
    // review-CD2 꼭1: the narrow yes — after the number only a particle (은 · 는 · 도 · 만), the yes word, then an ending (요 · 줘 · 도 돼 · ! · ~ …)
    static readonly Regex YesOnly = new Regex(@"^\s*(?:만)?(?:(?:은|는|도)(?![가-힣]))?\s*(?:돼|된다|좋아|옮겨|응|그래|ㅇㅇ)(?:\s*(?:요|줘|줘요|주세요|주라|도\s*(?:돼|된다|좋아)(?:요)?|[!.,~ㅋㅎ^]))*\s*$");
    // a question in its words, not only its '?' (review-C 꼭2: "1번 돼냐")
    static readonly Regex AskForm = new Regex(@"(돼|되)\s*(냐|나|니)|될까|되는지|좋냐|괜찮냐|맞아\s*$|[?？]\s*$");
    // review-CD2 확인1: '1, 2번' · '1랑 2번' — a bare number in a list ending in 번 points too
    static readonly Regex NumOne = new Regex(@"[①-⑩]|(?<!\d)(\d{1,2})\s*번|(?<!\d)\d{1,2}(?=\s*(?:,|와|과|이랑|랑|하고)\s*\d{1,2}\s*번)|첫\s*번째|첫째|두\s*번째|둘째|세\s*번째|셋째");
    static readonly Regex AllHead = new Regex(@"^\s*(둘\s*다|모두|전부|다)(?:(?:은|는|도)(?![가-힣]))?(?=\s|$|[,.!~]|돼|된|좋|옮|그대로|안|싫|ㅇㅇ|ㄴㄴ)");
    static readonly Regex JoinOnly = new Regex(@"^\s*(?:(?:은|는|이|가|을|를|도)(?![가-힣]))?\s*(?:,|와|과|이랑|랑|하고|및)?\s*$");
    static readonly Regex OnlyHead = new Regex(@"^\s*만(?![가-힣])");

    static int NoOf(string s)
    {
        s = s.Trim();
        if (s.Length >= 1 && s[0] >= '①' && s[0] <= '⑩') return s[0] - '①' + 1;
        var m = Regex.Match(s, @"(\d{1,2})"); if (m.Success) return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return s.StartsWith("첫", StringComparison.Ordinal) ? 1 : s.StartsWith("두", StringComparison.Ordinal) || s.StartsWith("둘", StringComparison.Ordinal) ? 2 : 3;
    }

    /// <summary>
    /// A host's line while the base's move question q is open (꼭2 · review-C 꼭2, HEAD): read conservatively.
    /// - Only a number points (①, 1번, 첫째, a list "1번, 2번" · "1번이랑 2번", or '다 · 모두 · 전부 · 둘 다' first in the line, every number). An
    ///   object's name or '거기' alone is no answer (asked which number).
    /// - Each number (or list) owns the words after it up to the next number: a no · leave-out word there (안 · 못 · 말고 · 빼고 · 마 ·
    ///   그대로 · 싫 …) → no, else a yes word → yes, else 어디 · 왜 → an ask-back.
    /// - A no word before the first number, or a number given both yes and no ("다 돼, 1번은 빼고"): which is meant is not clear — no yes at
    ///   all (Mixed: asked again by number).
    /// - A question ('?' or 돼냐 · 되나 · 될까 …) is no answer (asked to confirm).
    /// </summary>
    public static MoveHeard Classify(string text, BasePlanMoveAsk q, IList<BasePlanMove> moves)
    {
        var h = new MoveHeard();
        if (q == null || string.IsNullOrWhiteSpace(text)) return h;
        string t = Regex.Replace(text, @"@\S+", " ").Trim();
        bool question = AskForm.IsMatch(t);
        string IdOf(int n) => n >= 1 && n <= q.Moves.Count ? q.Moves[n - 1] : null;
        // the pointers in order: (start, end, the move ids)
        var ptr = new List<(int at, int end, List<string> ids)>();
        var all = AllHead.Match(t);
        if (all.Success) ptr.Add((all.Index, all.Index + all.Length, new List<string>(q.Moves)));
        foreach (Match one in NumOne.Matches(t))
        {
            if (all.Success && one.Index < all.Index + all.Length) continue;
            string id = IdOf(NoOf(one.Value));
            ptr.Add((one.Index, one.Index + one.Length, id == null ? new List<string>() : new List<string> { id }));
        }
        if (ptr.Count == 0)
        {
            bool any = Regex.IsMatch(t, No) || Regex.IsMatch(t, Yes);
            h.Kind = any && !question ? MoveHeardKind.NoPoint : MoveHeardKind.Other;
            return h;
        }
        bool mixed = Regex.IsMatch(t.Substring(0, ptr[0].at), Neg);   // "안 돼 1번": the no not after a number
        var group = new List<string>();
        var yesIds = new HashSet<string>(StringComparer.Ordinal); var noIds = new HashSet<string>(StringComparer.Ordinal);
        bool back = false, askWord = false;
        for (int i = 0; i < ptr.Count; i++)
        {
            foreach (var id in ptr[i].ids) { group.Add(id); if (!h.Refs.Contains(id)) h.Refs.Add(id); }
            string seg = t.Substring(ptr[i].end, (i + 1 < ptr.Count ? ptr[i + 1].at : t.Length) - ptr[i].end);
            if (i + 1 < ptr.Count && JoinOnly.IsMatch(seg)) continue;   // a list: "1번, 2번 돼" · "①② 좋아" — the verdict after the last
            // review-CD2 꼭1 (HEAD): a question word asks back first; a yes only in the narrow shape (a particle, the yes word, an ending);
            // a yes word among other words ("1번 옮겨서 뭐 하게", "1번은 내가 좋아하는 자리야") asks back too
            bool ask = Regex.IsMatch(seg, Back), no = !ask && Regex.IsMatch(seg, No), neg = no || Regex.IsMatch(seg, Neg);
            if (ask) back = askWord = true;
            else if (no) foreach (var id in group) noIds.Add(id);
            else if (neg) { }   // a no word that is no answer: not a yes, nothing set
            else if (YesOnly.IsMatch(seg)) { foreach (var id in group) yesIds.Add(id); if (OnlyHead.IsMatch(seg)) h.Only = true; }
            else if (Regex.IsMatch(seg, Yes)) back = true;
            group.Clear();
        }
        foreach (var id in yesIds) if (noIds.Contains(id)) mixed = true;   // "다 돼, 1번은 빼고"
        if (question)
        {
            h.Kind = yesIds.Count + noIds.Count == 0 && askWord ? MoveHeardKind.AskBack : MoveHeardKind.Question;
            return h;
        }
        if (mixed) { h.Kind = MoveHeardKind.Mixed; h.Only = false; return h; }
        foreach (var id in noIds) h.Verdicts[id] = false;
        foreach (var id in yesIds) h.Verdicts[id] = true;
        if (h.Verdicts.Count > 0) h.Kind = MoveHeardKind.Answer;
        else if (back) h.Kind = MoveHeardKind.AskBack;
        else h.Kind = MoveHeardKind.Other;
        if (h.Kind != MoveHeardKind.Answer) h.Only = false;
        return h;
    }
    static BasePlanMove Find(IList<BasePlanMove> l, string id) { if (l != null) foreach (var m in l) if (m.Id == id) return m; return null; }

    /// <summary>The numbers (1…) of the moves h points at, in the question's order.</summary>
    public static List<int> Nos(BasePlanMoveAsk q, MoveHeard h)
    {
        var l = new List<int>();
        for (int i = 0; i < q.Moves.Count; i++) if (h.Refs.Contains(q.Moves[i])) l.Add(i + 1);
        return l;
    }

    // ------------------------------------------------------------------ the answer · release · expiry

    /// <summary>An answer applied: each pointed move yes → ok · no → kept (AIBasePlanMove.Answered); '1번만' → the rest no-answers (none, not
    /// asked again); the question closed when no move of it is still asked. Returns the move ids decided.</summary>
    public static List<string> Apply(BasePlanRecord r, BasePlanMoveAsk q, MoveHeard h, long unix)
    {
        var done = new List<string>();
        if (r == null || q == null || h.Kind != MoveHeardKind.Answer) return done;
        foreach (var kv in h.Verdicts)
        {
            var m = r.Moves.Find(x => x.Id == kv.Key);
            if (m == null || m.State != BasePlanMove.Asked) continue;
            AIBasePlanMove.Answered(r, m, kv.Value, unix); done.Add(m.Id);
        }
        q.Answer = (q.Answer == "" ? "" : q.Answer + " / ") + string.Join(" ", done);
        if (h.Only || !q.Moves.Exists(id => r.Moves.Exists(m => m.Id == id && m.State == BasePlanMove.Asked)))
        {
            if (q.Moves.Exists(id => r.Moves.Exists(m => m.Id == id && m.State == BasePlanMove.Asked))) AIBasePlanMove.Close(r, q, "answered", unix);   // the rest: none
            else { q.State = BasePlanMoveAsk.Closed; q.Why = "answered"; }
        }
        return done;
    }

    static readonly Regex ReleaseWords = new Regex(@"옮겨도\s*(돼|된다|좋아)");

    const string Particle = @"(?:(?:은|는|이|가|을|를|도|만)(?![가-힣]))?";

    /// <summary>3.3-2 풀림 (review-C 확인7, HEAD): '@멤버 화로 옮겨도 돼' — the one asked object (its row: tile and item; not one released
    /// already) whose name is right before '옮겨도 돼', or null: no name, the name of two or more asked objects (a longer name — '분해
    /// 작업대' — wins over the shorter inside it, '작업대'), a question, or a no · leave-out word anywhere in the line ("화로 옮겨도 된다고
    /// 안 했어", "솥 옮겨도 돼, 화로는 말고").</summary>
    public static AskedObject ReleaseOf(string text, BasePlanRecord r)
    {
        if (string.IsNullOrWhiteSpace(text) || r == null || !ReleaseWords.IsMatch(text)) return null;
        string t = Regex.Replace(text, @"@\S+", " ").Trim();
        if (AskForm.IsMatch(t) || Regex.IsMatch(t, Neg)) return null;
        var hits = new List<(AskedObject row, int at, int len)>();
        foreach (var o in r.AskedObjects)
        {
            if (o.Answer == AskedObject.Free) continue;
            foreach (var name in NamesOf(o.Item))
                foreach (Match mm in Regex.Matches(t, Regex.Escape(name) + Particle + @"\s*옮겨도\s*(돼|된다|좋아)"))
                    hits.Add((o, mm.Index, name.Length));
        }
        // a name inside a longer one's span is not that object ('작업대' in '분해 작업대')
        hits.RemoveAll(a => hits.Exists(b => b.len > a.len && b.at <= a.at && a.at + a.len <= b.at + b.len));
        var rows = new List<AskedObject>();
        foreach (var hh in hits) if (!rows.Contains(hh.row)) rows.Add(hh.row);
        return rows.Count == 1 ? rows[0] : null;
    }

    /// <summary>3.3 닫힘: a question open a day → stale; its asking member not in the world → session_end. Returns the questions closed.</summary>
    public static List<BasePlanMoveAsk> Expire(BasePlanRecord r, long unix, Func<string, bool> memberIn)
    {
        var l = new List<BasePlanMoveAsk>();
        if (r == null) return l;
        foreach (var q in r.Asks)
        {
            if (q.State != BasePlanMoveAsk.Open) continue;
            if (unix - q.Unix >= AIBasePlanMove.AskOpenSeconds) { AIBasePlanMove.Close(r, q, AIBasePlanMove.Stale, unix); l.Add(q); }
            else if (memberIn != null && !memberIn(q.By)) { AIBasePlanMove.Close(r, q, AIBasePlanMove.SessionEnd, unix); l.Add(q); }
        }
        return l;
    }

    /// <summary>One 'which number?' / 'did you mean yes?' a question per 10 min (꼭2 · 확인6): true and marked when it may be said now.</summary>
    public static bool Reask(BasePlanMoveAsk q, long unix)
    {
        if (q == null || q.Reasked > 0 && unix - q.Reasked < AIBasePlanMove.ReaskSeconds) return false;
        q.Reasked = unix; return true;
    }

    /// <summary>확인2 · 꼭 N1: the base area question is about to open — every open move question of the base yielded (not asked:
    /// AIBasePlanMove.Close yielded). Returns those closed.</summary>
    public static List<BasePlanMoveAsk> Yield(BasePlanRecord r, long unix)
    {
        var l = new List<BasePlanMoveAsk>();
        if (r == null) return l;
        foreach (var q in r.Asks) if (q.State == BasePlanMoveAsk.Open) { AIBasePlanMove.Close(r, q, AIBasePlanMove.Yielded, unix); l.Add(q); }
        return l;
    }
}
