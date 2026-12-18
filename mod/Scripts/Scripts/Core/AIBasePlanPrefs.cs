using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

public sealed class BasePlanPref
{
    public string Id = "", Text = "";
    public Dictionary<string, object> Extra;
}

public sealed class BasePlanPrefView
{
    public string Id { get; }
    public string Text { get; }

    public BasePlanPrefView(string id, string text)
    {
        Id = id ?? "";
        Text = text ?? "";
    }
}

public sealed class PlanPrefInput
{
    public bool Clear;
    public List<string> Remove;
    public List<(string Id, string Text)> Set;
    public List<string> Add;
    public string Redesign;
}

public enum PlanPrefGateKind { NotFollowing, AppliedOnce }

public sealed class PlanPrefGate
{
    public PlanPrefGateKind Kind { get; }
    public int OrderId { get; }
    public string OrderText { get; }

    public PlanPrefGate(PlanPrefGateKind kind, int orderId, string orderText)
    {
        Kind = kind;
        OrderId = orderId;
        OrderText = orderText ?? "";
    }
}

public sealed class PlanPrefApplyResult
{
    public bool Changed;
    public bool Tried;
    public int ClearedCount;
    public readonly List<string> RemovedIds = new List<string>();
    public readonly List<(string Id, string Text)> Updated = new List<(string Id, string Text)>();
    public readonly List<(string Id, string Text)> Added = new List<(string Id, string Text)>();
    public readonly List<string> Notes = new List<string>();
    public readonly List<string> Errors = new List<string>();
}

public static class AIBasePlanPrefs
{
    public const int MaxItems = 6;
    public const int MaxTextLen = 100;
    public const int MaxSeq = 999_999_999;

    public static string NormalizeText(string raw) => NormalizeText(raw, out _);

    public static string NormalizeText(string raw, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        bool needSpace = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) needSpace = true;
                continue;
            }
            if (needSpace)
            {
                sb.Append(' ');
                needSpace = false;
            }
            sb.Append(c);
        }
        if (sb.Length == 0) return "";
        string norm = sb.ToString();
        int cp = 0;
        int cut = norm.Length;
        for (int i = 0; i < norm.Length; i++)
        {
            if (cp == MaxTextLen)
            {
                cut = i;
                truncated = true;
                break;
            }
            cp++;
            if (char.IsHighSurrogate(norm[i]) && i + 1 < norm.Length && char.IsLowSurrogate(norm[i + 1]))
                i++;
        }
        return truncated ? norm.Substring(0, cut).TrimEnd() : norm;
    }

    public static bool SameText(string a, string b)
        => string.Equals(NormalizeText(a), NormalizeText(b), StringComparison.OrdinalIgnoreCase);

    public static string NormalizeId(string raw)
        => TryParseIdNum(raw, out int n) ? "p" + n.ToString(CultureInfo.InvariantCulture) : null;

    public static bool TryParseIdNum(string id, out int num)
    {
        num = 0;
        if (string.IsNullOrWhiteSpace(id)) return false;
        string s = id.Trim();
        if (s.Length < 2 || s.Length > 10) return false;
        if (s[0] != 'p' && s[0] != 'P') return false;
        if (s[1] < '1' || s[1] > '9') return false;
        int val = 0;
        for (int i = 1; i < s.Length; i++)
        {
            char c = s[i];
            if (c < '0' || c > '9') return false;
            val = val * 10 + (c - '0');
        }
        if (val < 1 || val > MaxSeq) return false;
        num = val;
        return true;
    }

    public static string NormalizeRedesign(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().ToLowerInvariant();
        return s == "base" || s == "farm" || s == "both" ? s : null;
    }

    public static HostOrder OrderFor(string order, IDictionary<int, string> orders, AIHostOrders list, int reqOrderSeq, out List<HostOrder> directCands, ICollection<string> applied = null)
        => AIWorldBaseRules.OrderForCore(order, orders, list, reqOrderSeq, applied, requireBaseWord: false, acceptAnswered: true, out directCands);

    public static PlanPrefGate Gate(IList<HostOrder> directCands, HostOrder chosen, ICollection<string> applied)
    {
        if (chosen == null) return new PlanPrefGate(PlanPrefGateKind.NotFollowing, 0, "");
        if (applied != null)
        {
            if (directCands != null)
            {
                for (int i = 0; i < directCands.Count; i++)
                {
                    var o = directCands[i];
                    if (o != null && applied.Contains(AIWorldBaseRules.OrderKey(o)))
                        return new PlanPrefGate(PlanPrefGateKind.AppliedOnce, o.Id, o.Text);
                }
            }
            if (applied.Contains(AIWorldBaseRules.OrderKey(chosen)))
                return new PlanPrefGate(PlanPrefGateKind.AppliedOnce, chosen.Id, chosen.Text);
        }
        return null;
    }

    public static string GateText(PlanPrefGate g)
    {
        if (g == null) return null;
        string t = g.OrderText ?? "";
        if (t.Length > 60) t = t.Substring(0, 60) + "…";
        switch (g.Kind)
        {
            case PlanPrefGateKind.NotFollowing:
                return "plan_pref(기지·밭 설계 선호)는 호스트가 말한 지시를 이 답의 order·orders로 follow·done·answered로 둘 때만 적용 — 이번 답은 그렇지 않아 설계 선호를 바꾸지 않음";
            default:
                return $"호스트 지시 #{g.OrderId} '{t}'로 이미 설계 선호를 반영함 — 한 지시에 한 번만 적용";
        }
    }

    public static PlanPrefApplyResult Apply(AIBasePlanSet set, PlanPrefInput input, int baseX, int baseY)
    {
        var r = new PlanPrefApplyResult();
        if (set == null || input == null) return r;

        if (input.Clear)
        {
            if (set.Prefs.Count > 0)
            {
                r.ClearedCount = set.Prefs.Count;
                set.Prefs.Clear();
                set.HasPrefBase = false;
                r.Changed = true;
                r.Tried = true;
            }
            else
            {
                r.Tried = true;
                r.Notes.Add("이미 비어 있음");
            }
        }

        if (input.Remove != null)
        {
            for (int i = 0; i < input.Remove.Count; i++)
            {
                string rawId = input.Remove[i];
                string id = NormalizeId(rawId);
                if (id == null)
                {
                    r.Errors.Add($"삭제할 ID 형식 오류: '{rawId ?? ""}'");
                    continue;
                }
                int idx = set.Prefs.FindIndex(p => p.Id == id);
                if (idx >= 0)
                {
                    set.Prefs.RemoveAt(idx);
                    r.RemovedIds.Add(id);
                    r.Changed = true;
                    r.Tried = true;
                }
                else if (!input.Clear)
                {
                    r.Errors.Add($"삭제할 선호 ID '{id}'가 없음");
                }
            }
        }

        if (input.Set != null)
        {
            for (int i = 0; i < input.Set.Count; i++)
            {
                var entry = input.Set[i];
                string id = NormalizeId(entry.Id);
                if (id == null)
                {
                    r.Errors.Add($"수정할 ID 형식 오류: '{entry.Id ?? ""}'");
                    continue;
                }
                int idx = set.Prefs.FindIndex(p => p.Id == id);
                if (idx < 0)
                {
                    r.Errors.Add($"수정할 선호 ID '{id}'가 없음");
                    continue;
                }
                string text = NormalizeText(entry.Text, out bool trunc);
                if (text.Length == 0)
                {
                    r.Errors.Add($"수정할 선호 '{id}' 내용이 비어 있음");
                    continue;
                }
                if (SameText(set.Prefs[idx].Text, text))
                {
                    r.Tried = true;
                    r.Notes.Add($"{id} 내용이 이미 같음");
                    continue;
                }
                var dup = set.Prefs.Find(p => p.Id != id && SameText(p.Text, text));
                if (dup != null)
                {
                    r.Errors.Add($"수정할 선호 '{id}' 내용이 기존 {dup.Id}와 중복됨");
                    continue;
                }
                set.Prefs[idx].Text = text;
                r.Updated.Add((id, text));
                r.Changed = true;
                r.Tried = true;
                if (trunc) r.Notes.Add($"{id} 내용이 {MaxTextLen}자를 넘어 앞 {MaxTextLen}자만 저장함");
            }
        }

        if (input.Add != null)
        {
            if (set.PrefSeq < 0) set.PrefSeq = 0;
            for (int i = 0; i < input.Add.Count; i++)
            {
                string text = NormalizeText(input.Add[i], out bool trunc);
                if (text.Length == 0)
                {
                    r.Errors.Add("추가할 선호 내용이 비어 있음");
                    continue;
                }
                var dup = set.Prefs.Find(p => SameText(p.Text, text));
                if (dup != null)
                {
                    r.Tried = true;
                    r.Notes.Add($"이미 같은 선호가 있음({dup.Id})");
                    continue;
                }
                if (set.Prefs.Count >= MaxItems)
                {
                    r.Errors.Add($"선호는 최대 {MaxItems}개까지 저장 가능(기존 항목을 수정하거나 삭제한 뒤 추가)");
                    continue;
                }
                string newId = NextId(set);
                if (newId == null)
                {
                    r.Errors.Add($"선호 ID 번호가 최대치({MaxSeq})에 도달함");
                    continue;
                }
                set.Prefs.Add(new BasePlanPref { Id = newId, Text = text });
                r.Added.Add((newId, text));
                r.Changed = true;
                r.Tried = true;
                if (trunc) r.Notes.Add($"{newId} 내용이 {MaxTextLen}자를 넘어 앞 {MaxTextLen}자만 저장함");
            }
        }

        if (set.Prefs.Count == 0)
        {
            set.HasPrefBase = false;
        }
        else if (!set.HasPrefBase)
        {
            set.SetPrefBase(baseX, baseY);
        }
        return r;
    }

    private static string NextId(AIBasePlanSet set)
    {
        while (set.PrefSeq < MaxSeq)
        {
            set.PrefSeq++;
            string cand = "p" + set.PrefSeq.ToString(CultureInfo.InvariantCulture);
            if (!set.Prefs.Exists(p => p.Id == cand)) return cand;
        }
        return null;
    }

    public static void SyncPrefBase(AIBasePlanSet set, int curX, int curY, out int cleared, out bool baseStamped)
    {
        cleared = 0;
        baseStamped = false;
        if (set == null) return;
        if (set.Prefs.Count == 0)
        {
            if (set.HasPrefBase) set.HasPrefBase = false;
            return;
        }
        if (!set.HasPrefBase)
        {
            set.SetPrefBase(curX, curY);
            baseStamped = true;
            return;
        }
        if (set.PrefBaseX != curX || set.PrefBaseY != curY)
        {
            cleared = set.Prefs.Count;
            set.Prefs.Clear();
            set.HasPrefBase = false;
        }
    }

    public static bool MovedSinceReport(
        bool reportHasMainBase, int reportBaseX, int reportBaseY, int reportMoveVer,
        bool currentBasesLoaded, int currentBaseX, int currentBaseY, int currentMoveVer,
        bool movedByThisAnswer)
    {
        if (movedByThisAnswer || !reportHasMainBase || !currentBasesLoaded) return false;
        return currentBaseX != reportBaseX || currentBaseY != reportBaseY || currentMoveVer != reportMoveVer;
    }

    public static string ResolveRedesignResults(
        bool wantBase, bool baseTried, string baseNote,
        bool wantFarm, bool farmTried, string farmNote,
        bool farmDeferredToBase, bool hasOtherSuccess,
        ICollection<string> errors)
    {
        var notes = new List<string>();
        bool anySuccess = hasOtherSuccess || baseTried || farmTried;
        if (wantBase && !string.IsNullOrEmpty(baseNote))
        {
            if (baseTried) notes.Add(baseNote);
            else
            {
                if (anySuccess) notes.Add(baseNote);
                errors?.Add(baseNote);
            }
        }
        if (wantFarm && !string.IsNullOrEmpty(farmNote))
        {
            if (farmTried || farmDeferredToBase) notes.Add(farmNote);
            else
            {
                if (anySuccess) notes.Add(farmNote);
                errors?.Add(farmNote);
            }
        }
        return string.Join(" · ", notes);
    }

    public static string FormatSummary(PlanPrefApplyResult r, string redesignNote)
    {
        var parts = new List<string>();
        if (r != null)
        {
            if (r.ClearedCount > 0) parts.Add($"전체 비움({r.ClearedCount}건)");
            if (r.RemovedIds.Count > 0) parts.Add("삭제 " + string.Join(", ", r.RemovedIds));
            if (r.Updated.Count > 0) parts.Add("수정 " + string.Join(", ", r.Updated.ConvertAll(u => $"{u.Id}({u.Text})")));
            if (r.Added.Count > 0) parts.Add("추가 " + string.Join(", ", r.Added.ConvertAll(a => $"{a.Id}({a.Text})")));
            if (r.Notes.Count > 0) parts.Add(string.Join("; ", r.Notes));
        }
        if (!string.IsNullOrEmpty(redesignNote)) parts.Add(redesignNote);
        return parts.Count > 0 ? string.Join(" · ", parts) : "변경 없음";
    }

    public static string FormatList(IList<BasePlanPref> prefs)
    {
        if (prefs == null || prefs.Count == 0) return "없음";
        var parts = new List<string>(prefs.Count);
        for (int i = 0; i < prefs.Count; i++)
        {
            var p = prefs[i];
            if (p != null) parts.Add($"{p.Id}: {p.Text}");
        }
        return parts.Count > 0 ? string.Join(" / ", parts) : "없음";
    }
}
