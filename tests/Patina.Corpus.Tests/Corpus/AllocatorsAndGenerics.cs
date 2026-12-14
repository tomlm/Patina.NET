// Native-style allocators (a slot pool and a bump arena, shaped like KeenSharp's) used correctly, and generics over
// copyable, merely disposable, and move-only types used the way PAT025 and PAT026 allow.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Patina;

namespace Corpus.Allocators;

[Owned]
public struct SlotPool<T> : IDisposable
{
    public SlotPool(int capacity) { }

    [return: AllocatedFrom]
    public readonly Slot<T> New() => new Slot<T>();

    public void Dispose() { }
}

[Owned]
public struct Slot<T> : IDisposable
{
    public T Value;

    public readonly void Touch() { }

    public void Dispose() { }
}

[Owned]
public struct BumpArena : IDisposable
{
    public BumpArena(int chunkSize) { }

    public readonly Span<T> NewArray<T>(int count) where T : unmanaged => default;

    [InvalidatesBorrows]
    public readonly void Reset() { }

    public void Dispose() { }
}

/// <summary>A collection that moves its elements; move-only types are welcome.</summary>
public sealed class MoveQueue<[MoveSafe] T>
{
    private T _head = default!;

    public void Enqueue([Owns] T item) => _head = Own.Escape(item);
}

public delegate void RefAction<T>(ref T state);

internal static class ByRef
{
    public static void With<TState>(ref TState state, RefAction<TState> body) => body(ref state);
}

[Owned]
public sealed class Session : IDisposable
{
    public void Dispose() { }
}

internal sealed class Workloads
{
    private readonly Dictionary<string, Stream> _openFiles = new();
    private readonly List<int> _sizes = new();
    private readonly List<string> _names = new();
    private SlotPool<int> _shared = new(16);

    public int Slots(int n)
    {
        using var pool = new SlotPool<int>(n);
        var total = 0;
        for (var i = 0; i < n; i++)
        {
            using var slot = pool.New();
            slot.Touch();
            total += i;
        }

        return total;
    }

    public void Explicit()
    {
        var pool = new SlotPool<long>(4);
        var first = pool.New();
        var second = pool.New();
        first.Dispose();
        second.Dispose();
        pool.Dispose();
    }

    public Slot<int> FromTheSharedPool() => _shared.New();

    public Slot<int> FromAPoolTheCallerOwns(SlotPool<int> pool)
    {
        var slot = pool.New();
        slot.Touch();
        return slot;
    }

    public int Frames(int frames)
    {
        using var arena = new BumpArena(4096);
        var sum = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            var values = arena.NewArray<int>(64);
            values.Fill(frame);
            sum += values[0];
            arena.Reset();
        }

        return sum;
    }

    public void Zero()
    {
        var slot = new Slot<int>();
        ByRef.With(ref slot, static (ref Slot<int> s) => s.Value = 0);
        slot.Dispose();
    }

    public void Fill(Span<Slot<int>> slots, ReadOnlySpan<Session> sessions)
    {
        for (var i = 0; i < slots.Length && i < sessions.Length; i++)
        {
            slots[i].Value = i;
        }
    }

    public async Task<Session> OpenAsync()
    {
        await Task.Yield();
        return new Session();
    }

    public void Queue()
    {
        var queue = new MoveQueue<Session>();
        queue.Enqueue(new Session());
    }

    public int Totals()
    {
        _sizes.Add(_names.Count + _openFiles.Count);
        var lookup = new Dictionary<string, List<int>>();
        var memories = new List<Memory<byte>>();
        return _sizes.Where(s => s > 0).Sum() + lookup.Count + memories.Count;
    }
}
