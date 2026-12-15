// The text cache of the W layer's collection fields (scene replay S0 code review M1). AIWState keeps a field's text
// while the collection is unchanged, so it does not write a big list again at every observation. "Unchanged" is the
// same object AND the same mutation counter: a field that gets a new collection (S._wantedNow = new List<…>(wanted))
// has a new object whose counter can be the same as the old one's — a list made by the copy constructor starts at 0 on
// Mono and .NET alike, whatever it holds — so the counter alone kept the first text for the whole play.
using System.Collections.Generic;

public sealed class AIWTextCache<TOwner> where TOwner : class
{
    struct Entry { public object Ref; public int Ver; public string Text; }
    readonly Dictionary<TOwner, Entry> _d = new Dictionary<TOwner, Entry>();

    /// <summary>The cached text of an owner's value when it is the same object at the same version.</summary>
    public bool TryGet(TOwner owner, object value, int version, out string text)
    {
        if (owner != null && _d.TryGetValue(owner, out var e) && ReferenceEquals(e.Ref, value) && e.Ver == version) { text = e.Text; return true; }
        text = null;
        return false;
    }

    public void Put(TOwner owner, object value, int version, string text)
    {
        if (owner == null) return;
        _d[owner] = new Entry { Ref = value, Ver = version, Text = text };
    }

    public void Clear() => _d.Clear();
    public void Remove(TOwner owner) { if (owner != null) _d.Remove(owner); }
    public int Count => _d.Count;
}
