using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Patina.Runtime;

/// <summary>
/// An owned array of owned values: an <see cref="OwnedBuffer{T}"/> whose elements it owns too, so disposing it disposes
/// every element first, in index order, then gives the memory back. What a Keen# <c>T[]</c> lowers to when
/// <typeparamref name="T"/> is owned (Keen# lowering rule 6).
/// </summary>
/// <remarks>
/// <para>
/// Elements are dropped through a constrained <see cref="IDisposable.Dispose"/> call, so an owned struct element is not
/// boxed, and an empty element (<see langword="null"/>, or a <see langword="default"/> struct) drops nothing. Overwriting an
/// element should drop the old value: <c>Own.Replace(ref a[i], value)</c> (what Keen# lowers <c>a[i] = value</c> to).
/// </para>
/// <para>
/// Unlike <see cref="OwnedBuffer{T}"/> it is not an <see cref="IMemoryOwner{T}"/>: a <see cref="Memory{T}"/> of owned
/// values would let them be copied. <typeparamref name="T"/> is <see cref="MoveSafeAttribute"/>: elements are only moved.
/// </para>
/// </remarks>
/// <typeparam name="T">The element type: owned, so disposable.</typeparam>
[Owned]
public struct DisposingArray<[MoveSafe] T> : IDisposable
    where T : IDisposable?
{
    // OwnedBuffer<T> holds the array; it never copies an element, so it is safe for move-only T even though its type
    // parameter isn't marked [MoveSafe] (it exposes Memory<T>, which is for copyable T).
#pragma warning disable PAT026
    [Owns]
    private OwnedBuffer<T> _items;

    /// <summary>
    /// Takes over a buffer and owns its elements from now on: one from <see cref="Pool{T}.New(int)"/> (what
    /// <c>new(pool) T[n]</c> lowers to with a <see cref="Pool{T}"/> serving <c>T[]</c>), or from
    /// <see cref="OwnedBuffer{T}.Rent"/>.
    /// </summary>
    /// <param name="items">The buffer, moved in.</param>
    public DisposingArray([Owns] OwnedBuffer<T> items)
    {
        _items = items;
    }
#pragma warning restore PAT026

    /// <summary>
    /// A new GC array of <paramref name="length"/> empty elements: what <c>new T[n]</c> lowers to when no allocator in
    /// scope serves <c>T[]</c>. Disposing it drops the elements and lets go of the array.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
#pragma warning disable PAT026 // see _items
    public static DisposingArray<T> Allocate(int length) => new(OwnedBuffer<T>.Allocate(length));
#pragma warning restore PAT026

    /// <summary>Whether the array holds memory (false for a default or disposed array).</summary>
    public readonly bool IsAllocated => _items.IsAllocated;

    /// <summary>The number of elements.</summary>
    public readonly int Length => _items.Length;

    /// <summary>The elements, borrowed for as long as the array is held.</summary>
    public readonly Span<T> Span => _items.Span;

    /// <summary>An element, by reference.</summary>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> is outside the array.</exception>
    public readonly ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _items[index];
    }

    /// <summary>The elements, as a span.</summary>
    public readonly Span<T> AsSpan() => _items.Span;

    /// <summary>The elements from <paramref name="start"/> on.</summary>
    public readonly Span<T> AsSpan(int start) => _items.AsSpan(start);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>.</summary>
    public readonly Span<T> AsSpan(int start, int length) => _items.AsSpan(start, length);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>; what a range (<c>a[1..3]</c>) calls.</summary>
    public readonly Span<T> Slice(int start, int length) => _items.AsSpan(start, length);

    /// <summary>Enumerates the elements, by reference, with no allocation.</summary>
    public readonly Span<T>.Enumerator GetEnumerator() => _items.Span.GetEnumerator();

    /// <summary>Drops every element, in index order, then gives the array back (or lets go of a GC array). Safe to call twice on the same value.</summary>
    public void Dispose()
    {
        var items = _items.Span;
        for (var i = 0; i < items.Length; i++)
        {
            Own.Replace(ref items[i], default!);
        }

        _items.Dispose();
    }
}
