// Canonical text of state and memory journal values. One JSON text
// per value, the same every time for the same value: numbers as AIFmt.Raw, enums by name (the names are in the data
// table), Unity.Mathematics vectors as arrays, an Entity as "e:index.version", a dictionary as [[key, value], …] and a
// set as [element, …] in ordinal order of their text, a list in its order, any other struct or class as {field: value}
// in ordinal field order (depth ≤ 5, a reference seen twice is "<cycle>"). Handles (a World, a request, a task, a
// delegate, a Unity object) are "<handle:Type>". A choice keeps its kind, key, value and short line.
// A running action keeps its name, key, tag, run and start.
// Used by AIWState (the S and M fields), the journals (entries) and the hooks.
// S0 live run (중단판 분석): the text is made on the scene writer's thread, not at the observation. The main thread
// only freezes a value (Freeze: a copy that cannot change any more — plain values as they are, a collection of values
// as an array copy, any other collection or object field by field, a choice / an action / a handle / a cycle / a too
// deep value already as its text) and Of(frozen) writes the same text Of(value) would have written at the freeze. The
// type caches publish without a lock (S0 formal run), the cycle path is per thread, so Of runs on both threads. A
// choice is frozen as its words (FChoice), its text made on the writer.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using Unity.Entities;
using Unity.Mathematics;

public static class AIWText
{
    public const int MaxDepth = 5;
    // the type caches: read without a lock (a published map is never changed) and published as a new map with a
    // compare-and-swap. S0 formal run: no lock at all — a below-normal scene writer holding the old lock while it was
    // preempted made the main thread wait for it at a type it had not seen. An answer is a function of the type only, so
    // two threads that compute it at once publish the same value (the second one is dropped).
    sealed class Map<K, V>
    {
        Dictionary<K, V> _d = new Dictionary<K, V>();
        public bool TryGetValue(K t, out V v) => Volatile.Read(ref _d).TryGetValue(t, out v);
        public V this[K t]
        {
            set
            {
                while (true)
                {
                    var cur = Volatile.Read(ref _d);
                    if (cur.ContainsKey(t)) return;
                    var n = new Dictionary<K, V>(cur); n[t] = value;
                    if (Interlocked.CompareExchange(ref _d, n, cur) == cur) return;
                }
            }
        }
    }
    sealed class TypeMap<V> { readonly Map<Type, V> _m = new Map<Type, V>(); public bool TryGetValue(Type t, out V v) => _m.TryGetValue(t, out v); public V this[Type t] { set => _m[t] = value; } }
    static readonly TypeMap<FieldInfo[]> _fields = new TypeMap<FieldInfo[]>();
    static readonly TypeMap<bool> _handle = new TypeMap<bool>();
    static readonly TypeMap<bool> _valueOnly = new TypeMap<bool>();
    static readonly TypeMap<FieldInfo> _version = new TypeMap<FieldInfo>();

    // ---- S0 formal run: field reads without reflection's per-call cost (FieldInfo.GetValue was most of the main thread's
    // ~1 µs per field over ~435 fields). A compiled getter (DynamicMethod, as Harmony uses) is checked against
    // FieldInfo.GetValue at its first read; a getter that cannot be made or reads a different value is not used, so a
    // read gives what GetValue gives, exception included.
    public sealed class Getter
    {
        readonly FieldInfo _f; readonly Func<object, object> _fast; volatile int _state;   // 0 unchecked, 1 fast, 2 GetValue
        internal Getter(FieldInfo f, Func<object, object> fast) { _f = f; _fast = fast; _state = fast == null ? 2 : 0; }
        public object Get(object o)
        {
            int s = _state;
            if (s == 1) return _fast(o);
            if (s == 2) return _f.GetValue(o);
            object slow = _f.GetValue(o);
            try { object fast = _fast(o); _state = SameRead(fast, slow) ? 1 : 2; } catch { _state = 2; }
            return slow;
        }
        static bool SameRead(object a, object b) => ReferenceEquals(a, b) || a != null && b != null && a.GetType() == b.GetType() && a.GetType().IsValueType && a.Equals(b);
        public bool Fast => _state == 1;
    }
    static readonly Map<FieldInfo, Getter> _getters = new Map<FieldInfo, Getter>();
    /// <summary>The (compiled) getter of a field; static fields ignore the argument.</summary>
    public static Getter GetterOf(FieldInfo f)
    {
        if (_getters.TryGetValue(f, out var g)) return g;
        g = new Getter(f, MakeGetter(f));
        _getters[f] = g;
        return _getters.TryGetValue(f, out var won) ? won : g;
    }
    static Func<object, object> MakeGetter(FieldInfo f)
    {
        try
        {
            var ft = f.FieldType; var dt = f.DeclaringType;
            if (dt == null || ft.IsPointer || ft.IsByRef || dt.ContainsGenericParameters || f.IsLiteral) return null;
            var dm = new System.Reflection.Emit.DynamicMethod("w_get_" + f.Name, typeof(object), new[] { typeof(object) }, dt.Module, true);
            var il = dm.GetILGenerator();
            if (f.IsStatic) il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, f);
            else
            {
                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                il.Emit(dt.IsValueType ? System.Reflection.Emit.OpCodes.Unbox : System.Reflection.Emit.OpCodes.Castclass, dt);
                il.Emit(System.Reflection.Emit.OpCodes.Ldfld, f);
            }
            if (ft.IsValueType) il.Emit(System.Reflection.Emit.OpCodes.Box, ft);
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
        }
        catch { return null; }
    }

    /// <summary>
    /// S0 formal run: the type answers and getters of a type and the types of its fields (depth ≤ MaxDepth), made ahead
    /// on a background thread so the first observation does not make them (they are the same whoever makes them).
    /// </summary>
    public static void Warm(Type t, int depth = 0, HashSet<Type> seen = null)
    {
        if (t == null || depth > MaxDepth) return;
        seen = seen ?? new HashSet<Type>();
        if (!seen.Add(t)) return;
        if (t.IsPrimitive || t == typeof(string) || t.IsEnum || t.IsPointer || t.ContainsGenericParameters) return;
        IsHandle(t);
        if (IsHandle(t)) return;
        ValueOnly(t); IsSet(t); FastCopy(t);
        if (t.IsGenericType) { foreach (var a in t.GetGenericArguments()) Warm(a, depth + 1, seen); VersionField(t); return; }
        if (t.IsArray) { Warm(t.GetElementType(), depth + 1, seen); return; }
        foreach (var f in FieldsOf(t)) { GetterOf(f); Warm(f.FieldType, depth + 1, seen); }
    }
    [ThreadStatic] static HashSet<object> _seenT;
    static HashSet<object> _seen => _seenT ?? (_seenT = new HashSet<object>(RefEq.I));
    /// <summary>Marks added by Of() and Freeze() on this thread.</summary>
    public static List<string> Marks => _marksT ?? (_marksT = new List<string>());
    [ThreadStatic] static List<string> _marksT;

    sealed class RefEq : IEqualityComparer<object>
    {
        public static readonly RefEq I = new RefEq();
        public new bool Equals(object a, object b) => ReferenceEquals(a, b);
        public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }

    public static string Of(object v)
    {
        var sb = new StringBuilder();
        _seen.Clear();
        Write(sb, v, 0);
        return sb.ToString();
    }

    public static void Write(StringBuilder sb, object v, int depth)
    {
        if (v == null) { sb.Append("null"); return; }
        if (v is Frozen fz) { fz.Write(sb, depth); return; }
        var t = v.GetType();
        switch (v)
        {
            case string s: AISceneJson.Str(sb, s); return;
            case bool b: sb.Append(b ? "true" : "false"); return;
            case int i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); return;
            case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); return;
            case float f: AISceneJson.Num(sb, f); return;
            case double d: AISceneJson.Num(sb, d); return;
            case uint u: sb.Append(u.ToString(CultureInfo.InvariantCulture)); return;
            case short h: sb.Append(h.ToString(CultureInfo.InvariantCulture)); return;
            case byte y: sb.Append(y.ToString(CultureInfo.InvariantCulture)); return;
            case ulong ul: sb.Append(ul.ToString(CultureInfo.InvariantCulture)); return;
            case ushort us: sb.Append(us.ToString(CultureInfo.InvariantCulture)); return;
            case sbyte sy: sb.Append(sy.ToString(CultureInfo.InvariantCulture)); return;
            case char c: AISceneJson.Str(sb, c.ToString()); return;
            case int2 a: sb.Append('[').Append(a.x.ToString(CultureInfo.InvariantCulture)).Append(',').Append(a.y.ToString(CultureInfo.InvariantCulture)).Append(']'); return;
            case int3 a: sb.Append('[').Append(a.x.ToString(CultureInfo.InvariantCulture)).Append(',').Append(a.y.ToString(CultureInfo.InvariantCulture)).Append(',').Append(a.z.ToString(CultureInfo.InvariantCulture)).Append(']'); return;
            case float2 a: sb.Append('['); AISceneJson.Num(sb, a.x); sb.Append(','); AISceneJson.Num(sb, a.y); sb.Append(']'); return;
            case float3 a: sb.Append('['); AISceneJson.Num(sb, a.x); sb.Append(','); AISceneJson.Num(sb, a.y); sb.Append(','); AISceneJson.Num(sb, a.z); sb.Append(']'); return;
            case float4 a: sb.Append('['); AISceneJson.Num(sb, a.x); sb.Append(','); AISceneJson.Num(sb, a.y); sb.Append(','); AISceneJson.Num(sb, a.z); sb.Append(','); AISceneJson.Num(sb, a.w); sb.Append(']'); return;
            case Entity e: AISceneJson.Str(sb, "e:" + e.Index.ToString(CultureInfo.InvariantCulture) + "." + e.Version.ToString(CultureInfo.InvariantCulture)); return;
            case AICandidate ch: Choice(sb, ch); return;
            case AISkill sk:
                sb.Append("{\"skill\":"); AISceneJson.Str(sb, sk.Name ?? "");
                sb.Append(",\"key\":"); AISceneJson.Str(sb, sk.Key ?? "");
                sb.Append(",\"tag\":"); AISceneJson.Str(sb, sk.Tag ?? "");
                sb.Append(",\"run\":").Append(sk.Run.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"start\":"); AISceneJson.Num(sb, sk.StartTime);
                sb.Append(",\"status\":"); AISceneJson.Str(sb, sk.Status.ToString());
                sb.Append('}');
                return;
        }
        if (t.IsEnum) { AISceneJson.Str(sb, v.ToString()); return; }
        if (IsHandle(t)) { AISceneJson.Str(sb, "<handle:" + t.Name + ">"); return; }
        if (depth >= MaxDepth) { AISceneJson.Str(sb, "<deep>"); return; }
        if (!t.IsValueType)
        {
            if (!_seen.Add(v)) { AISceneJson.Str(sb, "<cycle>"); return; }
        }
        try
        {
            if (v is IDictionary dict)
            {
                var rows = new List<KeyValuePair<string, string>>(dict.Count);
                foreach (DictionaryEntry de in dict) rows.Add(new KeyValuePair<string, string>(Sub(de.Key, depth + 1), Sub(de.Value, depth + 1)));
                rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                sb.Append('[');
                for (int i = 0; i < rows.Count; i++) { if (i > 0) sb.Append(','); sb.Append('[').Append(rows[i].Key).Append(',').Append(rows[i].Value).Append(']'); }
                sb.Append(']');
                return;
            }
            if (v is IEnumerable en)
            {
                bool set = IsSet(t);
                if (!set)
                {
                    // S0 code review F1: a list in its order is written straight into the builder (no text per element)
                    sb.Append('[');
                    bool firstItem = true;
                    foreach (var x in en) { if (!firstItem) sb.Append(','); firstItem = false; Write(sb, x, depth + 1); }
                    sb.Append(']');
                    return;
                }
                var items = new List<string>();
                foreach (var x in en) items.Add(Sub(x, depth + 1));
                if (set) items.Sort(string.CompareOrdinal);
                sb.Append('[');
                for (int i = 0; i < items.Count; i++) { if (i > 0) sb.Append(','); sb.Append(items[i]); }
                sb.Append(']');
                return;
            }
            sb.Append('{');
            bool first = true;
            foreach (var f in FieldsOf(t))
            {
                object fv;
                try { fv = GetterOf(f).Get(v); } catch { continue; }
                if (!first) sb.Append(','); first = false;
                AISceneJson.Str(sb, f.Name); sb.Append(':');
                Write(sb, fv, depth + 1);
            }
            sb.Append('}');
        }
        finally { if (!t.IsValueType) _seen.Remove(v); }
    }

    static string Sub(object v, int depth) { var sb = new StringBuilder(); Write(sb, v, depth); return sb.ToString(); }

    static void Choice(StringBuilder sb, AICandidate c)
    {
        if (!Marks.Contains("prev-text")) Marks.Add("prev-text");
        sb.Append("{\"kind\":"); AISceneJson.Str(sb, c.kind ?? "");
        sb.Append(",\"key\":"); AISceneJson.Str(sb, c.key ?? "");
        sb.Append(",\"value\":"); AISceneJson.Str(sb, c.value ?? "");
        sb.Append(",\"desc\":"); AISceneJson.Str(sb, ChoiceText(c));
        sb.Append('}');
    }

    // a choice's "desc": its short structural line, the same for a choice written now and one frozen
    static string ChoiceText(AICandidate c) =>
        AIChoiceHead.Summary(c.kind, c.key, c.HeadMode, c.HeadItem, c.targetLabel, c.hasTile, c.tile.x, c.tile.y);

    static readonly TypeMap<bool> _isSet = new TypeMap<bool>();
    static bool IsSet(Type t)
    {
        if (_isSet.TryGetValue(t, out bool known)) return known;
        {
            if (_isSet.TryGetValue(t, out bool r)) return r;
            r = false;
            foreach (var i in t.GetInterfaces()) if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ISet<>)) { r = true; break; }
            return _isSet[t] = r;
        }
    }

    static FieldInfo[] FieldsOf(Type t)
    {
        if (_fields.TryGetValue(t, out var known)) return known;
        return FieldsOfLocked(t);
    }

    static FieldInfo[] FieldsOfLocked(Type t)
    {
        if (_fields.TryGetValue(t, out var f)) return f;
        var l = new List<FieldInfo>();
        for (var x = t; x != null && x != typeof(object) && x != typeof(ValueType); x = x.BaseType)
            foreach (var fi in x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!fi.Name.Contains("<") && !(fi.DeclaringType == typeof(AIGoal) && fi.Name == nameof(AIGoal.ordersBeforeTransfer)))
                    l.Add(fi);   // auto-property backing fields keep their property's name below
        foreach (var x in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (x.Name.Contains("k__BackingField") && !l.Contains(x)) l.Add(x);
        l.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return _fields[t] = l.ToArray();
    }

    /// <summary>A handle, not a fact: worlds, entity managers, requests, tasks, delegates, Unity objects, native containers.</summary>
    public static bool IsHandle(Type t)
    {
        if (_handle.TryGetValue(t, out bool known)) return known;
        return IsHandleLocked(t);
    }

    static bool IsHandleLocked(Type t)
    {
        if (_handle.TryGetValue(t, out bool h)) return h;
        string n = t.FullName ?? t.Name;
        h = typeof(Delegate).IsAssignableFrom(t) || typeof(UnityEngine.Object).IsAssignableFrom(t) || t == typeof(World) || t == typeof(EntityManager)
            || typeof(System.Threading.Tasks.Task).IsAssignableFrom(t) || t == typeof(System.Diagnostics.Stopwatch) || typeof(System.Threading.Thread).IsAssignableFrom(t)
            || typeof(Type).IsAssignableFrom(t) || typeof(IEnumerator).IsAssignableFrom(t) && !typeof(IEnumerable).IsAssignableFrom(t)
            || n.StartsWith("UnityEngine.Networking.", StringComparison.Ordinal) || n.StartsWith("Unity.Collections.Native", StringComparison.Ordinal)
            || n.StartsWith("Unity.Collections.LowLevel", StringComparison.Ordinal) || t == typeof(AITileReader) || n.Contains("BlobAssetReference")
            || t.IsPointer || t == typeof(IntPtr);
        _handle[t] = h;
        return h;
    }

    /// <summary>
    /// True when the text of a value of this type can only change through the collection's own version (its elements
    /// are values or strings): then an unchanged version means an unchanged text (AIWState caches by version).
    /// </summary>
    public static bool ValueOnly(Type t)
    {
        if (_valueOnly.TryGetValue(t, out bool known)) return known;
        {
            var pending = new Dictionary<Type, bool>();
            bool r = ValueOnlyLocked(t, pending);
            foreach (var kv in pending) _valueOnly[kv.Key] = kv.Value;   // published when known (no half answer for other threads)
            return r;
        }
    }

    static bool ValueOnlyLocked(Type t, Dictionary<Type, bool> pending)
    {
        if (_valueOnly.TryGetValue(t, out bool ok)) return ok;
        if (pending.TryGetValue(t, out ok)) return ok;
        pending[t] = false;   // a recursive type is not value-only
        if (t == typeof(string) || t.IsPrimitive || t.IsEnum) ok = true;
        else if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(List<>) || t.GetGenericTypeDefinition() == typeof(HashSet<>) || t.GetGenericTypeDefinition() == typeof(Dictionary<,>)))
        {
            ok = true;
            foreach (var a in t.GetGenericArguments()) ok &= a == typeof(string) || a.IsValueType && ValueOnlyLocked(a, pending);
        }
        else if (t.IsValueType)
        {
            ok = true;
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) ok &= f.FieldType == typeof(string) || f.FieldType.IsValueType && ValueOnlyLocked(f.FieldType, pending);
        }
        else ok = false;
        return pending[t] = ok;
    }

    /// <summary>A collection's mutation counter (List / Dictionary / HashSet), or null when the runtime has none to read.</summary>
    public static int? VersionOf(object c)
    {
        if (c == null) return null;
        var f = VersionField(c.GetType());
        return f == null ? (int?)null : (int)GetterOf(f).Get(c);
    }

    static FieldInfo VersionField(Type t)
    {
        if (_version.TryGetValue(t, out var f)) return f;
        f = null;
        foreach (var n in new[] { "_version", "version", "m_version" })
        {
            f = t.GetField(n, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null && f.FieldType == typeof(int)) break;
            f = null;
        }
        _version[t] = f;
        return f;
    }

    /// <summary>
    /// S0 code review F1: entries [offset, offset + n) of a dictionary or a set in its enumeration order (the skipped ones
    /// are not written); returns how many it wrote. Another value: its one entry when offset is 0.
    /// </summary>
    public static int EntriesRange(object v, int offset, int n, List<KeyValuePair<string, string>> into)
    {
        into.Clear();
        int i = 0;
        if (v is IDictionary d) { foreach (DictionaryEntry de in d) { if (i++ < offset) continue; into.Add(new KeyValuePair<string, string>(Of(de.Key), Of(de.Value))); if (into.Count >= n) break; } }
        else if (v != null && !(v is string) && v is IEnumerable e && IsSet(v.GetType())) { foreach (var x in e) { if (i++ < offset) continue; into.Add(new KeyValuePair<string, string>(Of(x), "1")); if (into.Count >= n) break; } }
        else if (offset == 0) into.Add(new KeyValuePair<string, string>("", Of(v)));
        return into.Count;
    }

    /// <summary>The entries of a collection as (entry text, value text): a dictionary by key, a set by element ("1"), a list by index; another value as one entry "".</summary>
    public static void Entries(object v, List<KeyValuePair<string, string>> into)
    {
        into.Clear();
        // S0 live run: the entries of a value frozen by FreezeEntries (the same entries, in the same order)
        if (v is FDict fd)
        {
            int n = fd.Keys != null ? fd.Keys.Length : fd.KeyArr.Length;
            for (int i = 0; i < n; i++) into.Add(new KeyValuePair<string, string>(Of(fd.Keys != null ? fd.Keys[i] : fd.KeyArr.GetValue(i)), Of(fd.Vals != null ? fd.Vals[i] : fd.ValArr.GetValue(i))));
            return;
        }
        if (v is FSet fs)
        {
            int n = fs.Items != null ? fs.Items.Length : fs.Arr.Length;
            for (int i = 0; i < n; i++) into.Add(new KeyValuePair<string, string>(Of(fs.Items != null ? fs.Items[i] : fs.Arr.GetValue(i)), "1"));
            return;
        }
        if (v is EntriesOne one) { into.Add(new KeyValuePair<string, string>("", Of(one.Value))); return; }
        if (v is IDictionary d) { foreach (DictionaryEntry de in d) into.Add(new KeyValuePair<string, string>(Of(de.Key), Of(de.Value))); }
        else if (v != null && !(v is string) && v is IEnumerable e && IsSet(v.GetType())) { foreach (var x in e) into.Add(new KeyValuePair<string, string>(Of(x), "1")); }
        else into.Add(new KeyValuePair<string, string>("", Of(v)));
    }

    // ---- an S field for the state journal (S0 실기 중단판 2차 수정): whole, or split into entries (AIWStateParts)

    /// <summary>
    /// The canonical text of a frozen S field and, when it is split, its entries (key without the "s:&lt;field&gt;|"
    /// prefix) and the shape marker (null: whole). The decision depends only on the value, so the game's window and the
    /// writer split the same way: a dictionary or a set of AIWStateParts.SplitAt entries or more, or any value (a
    /// list, an object) whose whole text is longer than AIWStateParts.BigText. (A list is split only when it is that long:
    /// a list that shifts, a ring of samples, would change every index entry each time.) The text of a split value is
    /// AIWStateParts.Compose of its entries, which is the text Of writes for it. truncated: an entry or a whole value was
    /// longer than AIWStateParts.HardCap and was cut.
    /// </summary>
    public static string StateParts(object frozen, List<KeyValuePair<string, string>> entries, out string marker, out bool truncated)
    {
        entries.Clear(); marker = null; truncated = false;
        int n = ShapeCount(frozen, out string shape);
        string text = null;
        if (shape == null || shape == AIWStateParts.List || n < AIWStateParts.SplitAt)
        {
            text = Of(frozen);
            if (text.Length <= AIWStateParts.BigText || shape == null && !(frozen is FObj))
            {
                if (text.Length > AIWStateParts.HardCap) { text = text.Substring(0, AIWStateParts.HardCap); truncated = true; }
                return text;
            }
            if (shape == null) shape = AIWStateParts.Obj;
        }
        marker = shape;
        StateEntries(frozen, shape, entries);
        for (int i = 0; i < entries.Count; i++)
            if (entries[i].Value.Length > AIWStateParts.HardCap)
            {
                entries[i] = new KeyValuePair<string, string>(entries[i].Key, entries[i].Value.Substring(0, AIWStateParts.HardCap));
                truncated = true;
            }
        return AIWStateParts.Compose(marker, entries);
    }

    // the entry count and shape of a frozen value that can be split (null shape: not a dictionary, set or list)
    static int ShapeCount(object v, out string shape)
    {
        shape = null;
        switch (v)
        {
            case FDict d: shape = AIWStateParts.Dict; return d.Keys != null ? d.Keys.Length : d.KeyArr.Length;
            case FSet s: shape = AIWStateParts.Set; return s.Items != null ? s.Items.Length : s.Arr.Length;
            case FList l: shape = AIWStateParts.List; return l.Items != null ? l.Items.Length : l.Arr.Length;
        }
        return 0;
    }

    // the entries as Of writes their parts inside the value (depth 1)
    static void StateEntries(object v, string shape, List<KeyValuePair<string, string>> into)
    {
        switch (v)
        {
            case FDict d:
            {
                int n = d.Keys != null ? d.Keys.Length : d.KeyArr.Length;
                var seen = new Dictionary<string, int>(n, StringComparer.Ordinal);
                for (int i = 0; i < n; i++)
                {
                    string k = Part(d.Keys != null ? d.Keys[i] : d.KeyArr.GetValue(i));
                    seen.TryGetValue(k, out int c); seen[k] = ++c;
                    into.Add(new KeyValuePair<string, string>(AIWStateParts.DupEntry(k, c), Part(d.Vals != null ? d.Vals[i] : d.ValArr.GetValue(i))));
                }
                return;
            }
            case FSet s:
            {
                int n = s.Items != null ? s.Items.Length : s.Arr.Length;
                var counts = new Dictionary<string, int>(n, StringComparer.Ordinal);
                var order = new List<string>(n);
                for (int i = 0; i < n; i++)
                {
                    string x = Part(s.Items != null ? s.Items[i] : s.Arr.GetValue(i));
                    if (counts.TryGetValue(x, out int c)) counts[x] = c + 1; else { counts[x] = 1; order.Add(x); }
                }
                foreach (var x in order) into.Add(new KeyValuePair<string, string>(x, counts[x].ToString(CultureInfo.InvariantCulture)));
                return;
            }
            case FList l:
            {
                int n = l.Items != null ? l.Items.Length : l.Arr.Length;
                for (int i = 0; i < n; i++) into.Add(new KeyValuePair<string, string>(AIWStateParts.ListEntry(i), Part(l.Items != null ? l.Items[i] : l.Arr.GetValue(i))));
                return;
            }
            case FObj o:
            {
                var seen = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < o.Fields.Length; i++)
                {
                    if (o.Skip[i]) continue;
                    string name = o.Fields[i].Name;
                    seen.TryGetValue(name, out int c); seen[name] = ++c;
                    into.Add(new KeyValuePair<string, string>(AIWStateParts.DupEntry(name, c), Part(o.Vals[i])));
                }
                return;
            }
        }
        // (StateParts splits only the four shapes above; a long string or a plain struct stays whole)
    }

    // a part's text at depth 1 (its own cycle path: a frozen value has its cycles as text already)
    static string Part(object v) { _seen.Clear(); return Sub(v, 1); }

    // ---- frozen values (S0 live run): the main thread freezes, the scene writer writes the text

    /// <summary>A part of a frozen value: Of() writes it as the value it was frozen from would have been written.</summary>
    public abstract class Frozen { internal abstract void Write(StringBuilder sb, int depth); }

    sealed class FRaw : Frozen
    {
        public string Json;
        internal override void Write(StringBuilder sb, int depth) => sb.Append(Json);
    }

    // Keep the choice strings as they were at the observation.
    sealed class FChoice : Frozen
    {
        public string Kind, Key, Value, Desc;
        internal override void Write(StringBuilder sb, int depth)
        {
            sb.Append("{\"kind\":"); AISceneJson.Str(sb, Kind ?? "");
            sb.Append(",\"key\":"); AISceneJson.Str(sb, Key ?? "");
            sb.Append(",\"value\":"); AISceneJson.Str(sb, Value ?? "");
            sb.Append(",\"desc\":"); AISceneJson.Str(sb, Desc ?? "");
            sb.Append('}');
        }
    }

    // a list in its order (items frozen; or a typed array of plain values, written as they are)
    sealed class FList : Frozen
    {
        public object[] Items; public Array Arr;
        internal override void Write(StringBuilder sb, int depth)
        {
            sb.Append('[');
            int n = Items != null ? Items.Length : Arr.Length;
            for (int i = 0; i < n; i++) { if (i > 0) sb.Append(','); AIWText.Write(sb, Items != null ? Items[i] : Arr.GetValue(i), depth + 1); }
            sb.Append(']');
        }
    }

    // a set: its elements' texts in ordinal order
    sealed class FSet : Frozen
    {
        public object[] Items; public Array Arr;
        internal override void Write(StringBuilder sb, int depth)
        {
            int n = Items != null ? Items.Length : Arr.Length;
            var items = new List<string>(n);
            for (int i = 0; i < n; i++) items.Add(Sub(Items != null ? Items[i] : Arr.GetValue(i), depth + 1));
            items.Sort(string.CompareOrdinal);
            sb.Append('[');
            for (int i = 0; i < items.Count; i++) { if (i > 0) sb.Append(','); sb.Append(items[i]); }
            sb.Append(']');
        }
    }

    // a dictionary: [[key, value], …] in ordinal order of the key texts (the entries in the dictionary's own order before
    // the sort, as Write enumerates it, so equal key texts come out in the same order)
    sealed class FDict : Frozen
    {
        public object[] Keys, Vals; public Array KeyArr, ValArr;
        internal override void Write(StringBuilder sb, int depth)
        {
            int n = Keys != null ? Keys.Length : KeyArr.Length;
            var rows = new List<KeyValuePair<string, string>>(n);
            for (int i = 0; i < n; i++)
                rows.Add(new KeyValuePair<string, string>(Sub(Keys != null ? Keys[i] : KeyArr.GetValue(i), depth + 1), Sub(Vals != null ? Vals[i] : ValArr.GetValue(i), depth + 1)));
            rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            sb.Append('[');
            for (int i = 0; i < rows.Count; i++) { if (i > 0) sb.Append(','); sb.Append('[').Append(rows[i].Key).Append(',').Append(rows[i].Value).Append(']'); }
            sb.Append(']');
        }
    }

    // any other object or struct: its fields in ordinal order (a field whose read threw is left out, as Write does)
    sealed class FObj : Frozen
    {
        public FieldInfo[] Fields; public object[] Vals; public bool[] Skip;
        internal override void Write(StringBuilder sb, int depth)
        {
            sb.Append('{');
            bool first = true;
            for (int i = 0; i < Fields.Length; i++)
            {
                if (Skip[i]) continue;
                if (!first) sb.Append(','); first = false;
                AISceneJson.Str(sb, Fields[i].Name); sb.Append(':');
                AIWText.Write(sb, Vals[i], depth + 1);
            }
            sb.Append('}');
        }
    }

    /// <summary>
    /// A copy of v that does not change any more, for Of() on any thread later (main thread: it reads the game's
    /// objects). Plain values are kept as they are (a boxed struct is already a copy); a List / HashSet / Dictionary of
    /// plain values is copied into arrays (no hashing, no text); any other collection or object is frozen part by part;
    /// a choice, a running action, a handle, a reference seen again on the path and a value too deep are their text now.
    /// Marks (prev-text) go into Marks as Of() would have added them.
    /// </summary>
    public static object Freeze(object v)
    {
        _seen.Clear();
        return FreezeAt(v, 0);
    }

    // a value that is one entry for Entries (not a dictionary or a set): its text is Of(value)
    sealed class EntriesOne : Frozen
    {
        public object Value;
        internal override void Write(StringBuilder sb, int depth) => AIWText.Write(sb, Value, depth);
    }

    /// <summary>
    /// A frozen copy for Entries (the memory journal): a dictionary's keys and values and a set's elements are frozen
    /// each on its own as Entries writes each with its own Of() (depth 0, its own cycle path); a dictionary or set of plain
    /// values is copied into arrays; any other value is one entry. Entries(FreezeEntries(v)) == Entries(v) at the freeze.
    /// </summary>
    public static object FreezeEntries(object v)
    {
        if (v == null || v is Frozen) return v;
        var t = v.GetType();
        if (v is IDictionary d)
        {
            var fast = FastCopy(t);
            if (fast != null) return fast(v);
            var keys = new List<object>(d.Count); var vals = new List<object>(d.Count);
            foreach (DictionaryEntry de in d) { keys.Add(Freeze(de.Key)); vals.Add(Freeze(de.Value)); }
            return new FDict { Keys = keys.ToArray(), Vals = vals.ToArray() };
        }
        if (!(v is string) && v is IEnumerable e && IsSet(t))
        {
            var fast = FastCopy(t);
            if (fast != null) return fast(v);
            var items = new List<object>();
            foreach (var x in e) items.Add(Freeze(x));
            return new FSet { Items = items.ToArray() };
        }
        return new EntriesOne { Value = Freeze(v) };
    }

    /// <summary>Freeze at a depth (a value Of() would write inside another one at that depth).</summary>
    public static object FreezeAt(object v, int depth)
    {
        if (v == null) return null;
        if (v is Frozen) return v;
        var t = v.GetType();
        switch (v)
        {
            case string _: case bool _: case int _: case long _: case float _: case double _: case uint _: case short _:
            case byte _: case ulong _: case ushort _: case sbyte _: case char _: case int2 _: case int3 _: case float2 _:
            case float3 _: case float4 _: case Entity _:
                return v;
            case AICandidate c:
            {
                if (!Marks.Contains("prev-text")) Marks.Add("prev-text");
                return new FChoice { Kind = c.kind, Key = c.key, Value = c.value, Desc = ChoiceText(c) };
            }
            case AISkill _:
                { var sb = new StringBuilder(); Write(sb, v, depth); return new FRaw { Json = sb.ToString() }; }
        }
        if (t.IsEnum) return v;
        if (IsHandle(t)) return new FRaw { Json = AISceneJson.Str("<handle:" + t.Name + ">") };
        if (depth >= MaxDepth) return new FRaw { Json = AISceneJson.Str("<deep>") };
        if (t.IsValueType && !(v is IEnumerable) && ValueOnly(t)) return v;   // a boxed copy of plain values
        if (!t.IsValueType && !_seen.Add(v)) return new FRaw { Json = AISceneJson.Str("<cycle>") };
        try
        {
            var fast = FastCopy(t);
            if (fast != null) return fast(v);
            if (v is IDictionary dict)
            {
                var keys = new List<object>(dict.Count); var vals = new List<object>(dict.Count);
                foreach (DictionaryEntry de in dict) { keys.Add(FreezeAt(de.Key, depth + 1)); vals.Add(FreezeAt(de.Value, depth + 1)); }
                return new FDict { Keys = keys.ToArray(), Vals = vals.ToArray() };
            }
            if (v is IEnumerable en)
            {
                var items = new List<object>();
                foreach (var x in en) items.Add(FreezeAt(x, depth + 1));
                return IsSet(t) ? (Frozen)new FSet { Items = items.ToArray() } : new FList { Items = items.ToArray() };
            }
            var fs = FieldsOf(t);
            var o = new FObj { Fields = fs, Vals = new object[fs.Length], Skip = new bool[fs.Length] };
            for (int i = 0; i < fs.Length; i++)
            {
                object fv;
                try { fv = GetterOf(fs[i]).Get(v); } catch { o.Skip[i] = true; continue; }
                o.Vals[i] = FreezeAt(fv, depth + 1);
            }
            return o;
        }
        finally { if (!t.IsValueType) _seen.Remove(v); }
    }

    // a List / HashSet / Dictionary of plain values: copied into arrays by the collection itself (its enumeration order)
    static readonly TypeMap<Func<object, Frozen>> _fast = new TypeMap<Func<object, Frozen>>();
    static Func<object, Frozen> FastCopy(Type t)
    {
        if (_fast.TryGetValue(t, out var known)) return known;
        bool vo = t.IsGenericType && ValueOnly(t);
        {
            if (_fast.TryGetValue(t, out var f)) return f;
            f = null;
            if (vo)
            {
                var g = t.GetGenericTypeDefinition();
                string name = g == typeof(List<>) ? nameof(CopyList) : g == typeof(HashSet<>) ? nameof(CopySet) : g == typeof(Dictionary<,>) ? nameof(CopyDict) : null;
                if (name != null)
                {
                    var m = typeof(AIWText).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(t.GetGenericArguments());
                    f = (Func<object, Frozen>)Delegate.CreateDelegate(typeof(Func<object, Frozen>), m);
                }
            }
            _fast[t] = f;
            return f;
        }
    }
    static Frozen CopyList<T>(object o) => new FList { Arr = ((List<T>)o).ToArray() };
    static Frozen CopySet<T>(object o) { var s = (HashSet<T>)o; var a = new T[s.Count]; s.CopyTo(a); return new FSet { Arr = a }; }
    static Frozen CopyDict<K, V>(object o)
    {
        var d = (Dictionary<K, V>)o;
        var k = new K[d.Count]; d.Keys.CopyTo(k, 0);
        var v = new V[d.Count]; d.Values.CopyTo(v, 0);
        return new FDict { KeyArr = k, ValArr = v };
    }

    /// <summary>A collection's entry count (ICollection, ICollection&lt;T&gt; such as a HashSet, or 1 for another value).</summary>
    public static int CountOf(object v)
    {
        if (v is ICollection c) return c.Count;
        if (v == null) return 1;
        var t = v.GetType();
        PropertyInfo p;
        if (!_count.TryGetValue(t, out p))
            if (!_count.TryGetValue(t, out p))
            {
                p = null;
                foreach (var i in t.GetInterfaces())
                    if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICollection<>)) { p = i.GetProperty("Count"); break; }
                _count[t] = p;
            }
        return p != null ? (int)p.GetValue(v) : 1;
    }
    static readonly TypeMap<PropertyInfo> _count = new TypeMap<PropertyInfo>();
}
