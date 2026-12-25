// How many of the bag's slots of one item a chest takes, put in slot by slot in the bag's order: the one rule of a chest's room.
using System;
using System.Collections.Generic;

// Two slots with the same key stack in one slot (AIInventory.Identity's three values).
public readonly struct StackKey : IEquatable<StackKey>
{
    public readonly int Id, Variation, Aux;
    public StackKey(int id, int variation = 0, int aux = 0) { Id = id; Variation = variation; Aux = aux; }
    public bool Equals(StackKey other) => Id == other.Id && Variation == other.Variation && Aux == other.Aux;
    public override bool Equals(object obj) => obj is StackKey k && Equals(k);
    public override int GetHashCode() { unchecked { return (Id * 397 ^ Variation) * 397 ^ Aux; } }
    public override string ToString() => $"{Id}#v{Variation}/{Aux}";
}

// one bag slot
public sealed class StackPart
{
    public StackKey Key;
    public int N;
}

public static class AIChestRoom
{
    // The most of parts that goes in when they are put in order; it stops at the first part that does not go in whole. When all of
    // them go in, what the chest still takes of tail is counted too. free: the empty slots; stacks: what the chest's stacks of each
    // key still take; stack: the item's stack size (1: it does not stack). RoomUnknown at most.
    public static int Fits(int free, IReadOnlyDictionary<StackKey, int> stacks, IReadOnlyList<StackPart> parts, StackKey tail, int stack)
    {
        free = Math.Max(0, free);
        stack = Math.Max(1, stack);
        var now = Copy(stacks);
        long total = 0;
        if (parts != null)
            foreach (var p in parts)
            {
                if (p == null || p.N <= 0) continue;
                int n = Add(ref free, now, p.Key, p.N, stack);
                total += n;
                if (n < p.N || total >= AIShareClaims.RoomUnknown) return (int)Math.Min(AIShareClaims.RoomUnknown, total);
            }
        total += OnStacks(now, tail, stack) + (long)free * stack;
        return (int)Math.Min(AIShareClaims.RoomUnknown, total);
    }

    // The empty slots and the room on stacks after n of parts (then of tail) went in; returns the empty slots used.
    public static int Put(ref int free, Dictionary<StackKey, int> stacks, IReadOnlyList<StackPart> parts, StackKey tail, int n, int stack)
    {
        free = Math.Max(0, free);
        stack = Math.Max(1, stack);
        int before = free;
        if (parts != null)
            foreach (var p in parts)
            {
                if (n <= 0) break;
                if (p == null || p.N <= 0) continue;
                int take = Math.Min(n, p.N);
                Add(ref free, stacks, p.Key, take, stack);
                n -= take;
            }
        if (n > 0) Add(ref free, stacks, tail, n, stack);
        return before - free;
    }

    // parts without their first n
    public static List<StackPart> Skip(IReadOnlyList<StackPart> parts, int n)
    {
        var l = new List<StackPart>();
        if (parts == null) return l;
        n = Math.Max(0, n);
        foreach (var p in parts)
        {
            if (p == null || p.N <= 0) continue;
            int cut = Math.Min(n, p.N);
            n -= cut;
            if (p.N > cut) l.Add(new StackPart { Key = p.Key, N = p.N - cut });
        }
        return l;
    }

    // a then b; null (not known) when either is
    public static List<StackPart> Join(IReadOnlyList<StackPart> a, IReadOnlyList<StackPart> b)
    {
        if (a == null || b == null) return null;
        var l = Skip(a, 0);
        l.AddRange(Skip(b, 0));
        return l;
    }

    // the plain stack (variation 0, aux 0) of the parts' item
    public static StackKey TailOf(IReadOnlyList<StackPart> parts) => parts == null || parts.Count == 0 ? default : new StackKey(parts[0].Key.Id);

    public static Dictionary<StackKey, int> Copy(IReadOnlyDictionary<StackKey, int> stacks)
    {
        var d = new Dictionary<StackKey, int>();
        if (stacks != null) foreach (var kv in stacks) d[kv.Key] = kv.Value;
        return d;
    }

    static int OnStacks(Dictionary<StackKey, int> stacks, StackKey key, int stack) => stack > 1 && stacks.TryGetValue(key, out int on) ? Math.Max(0, on) : 0;

    // one bag slot of n: onto the key's stacks, then into empty slots; returns how many went in
    static int Add(ref int free, Dictionary<StackKey, int> stacks, StackKey key, int n, int stack)
    {
        int on = OnStacks(stacks, key, stack);
        if (n <= on) { stacks[key] = on - n; return n; }
        int rest = n - on;
        int used = (int)Math.Min(free, (rest + (long)stack - 1) / stack);
        free -= used;
        long opened = (long)used * stack;
        int into = (int)Math.Min(rest, opened);
        if (stack > 1) stacks[key] = (int)(opened - into);
        return on + into;
    }
}
