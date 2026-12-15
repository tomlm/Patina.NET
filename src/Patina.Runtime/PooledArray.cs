using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Patina.Runtime;

/// <summary>
/// An owned buffer of exactly <see cref="Length"/> elements that gives its memory back when disposed, wherever it came
/// from and wherever it has been moved to:
/// <list type="bullet">
///   <item><see cref="Rent"/>: rented from <see cref="ArrayPool{T}.Shared"/>, the one-line form of rent/try/finally/return
///   (<c>using var buffer = PooledArray&lt;byte&gt;.Rent(size);</c>);</item>
///   <item><see cref="BufferPool{T}.New(int)"/>: a slot of a bounded <see cref="BufferPool{T}"/>, returned to that pool;</item>
///   <item><see cref="Allocate"/>: an ordinary GC array, which disposing simply lets go of.</item>
/// </list>
/// It reads like an array: <see cref="Length"/>, a <c>ref</c> indexer, <see cref="Span"/>, <see cref="AsSpan()"/>,
/// ranges (<c>b[1..3]</c>, through <see cref="Slice"/>) and <c>foreach</c> (by <c>ref</c> too). The elements start zeroed.
/// When <typeparamref name="T"/> is disposable the buffer owns its elements too: disposing it disposes each one first.
/// </summary>
/// <remarks>
/// <para>
/// Unlike <see cref="TempArray{T}"/> it can cross <c>await</c>, hand out <see cref="Memory"/>, and live in an
/// <c>[Owns]</c> field (the <c>Dispose</c> Patina generates for a type declaring <c>IDisposable</c> releases it). It implements <see cref="IMemoryOwner{T}"/>,
/// so <see cref="Memory{T}"/>-based APIs can borrow it and code that takes an <see cref="IMemoryOwner{T}"/> can own it.
/// </para>
/// <para>
/// A struct: copying one shares the memory. Patina treats a copy as a move (PAT010), so only one copy is ever disposed;
/// to hand a buffer over, pass it to an <c>[Owns]</c> parameter or move it with <c>Own.Move</c>. <see cref="Span"/>,
/// <see cref="Memory"/> and <see cref="Segment"/> are views: using one after <see cref="Dispose"/> is PAT002, and letting
/// one escape a buffer that is disposed here is PAT021. A buffer from a pool must not outlive the pool (PAT025).
/// </para>
/// <para>
/// <b>Owned elements.</b> When <typeparamref name="T"/> implements <see cref="IDisposable"/>, <see cref="Dispose"/> drops
/// every element, in index order, before giving the memory back: what Keen# lowers a <c>T[]</c> of owned values to.
/// Elements are taken out of their slots and disposed without boxing in optimized code (a Release build of this library,
/// NativeAOT; a Debug build boxes a struct element); an empty element (<see langword="null"/>, or a
/// <see langword="default"/> struct) drops nothing. Overwriting an element should drop the old value:
/// <c>Own.Replace(ref b[i], value)</c>. The choice is made once per <typeparamref name="T"/>, so a buffer of plain data
/// pays nothing for it. Such a buffer lends its elements only as a <see cref="Span"/> (which can't outlive the call that
/// borrows it): <see cref="Memory"/> and <see cref="Segment"/> throw, since a <see cref="Memory{T}"/> or an array kept
/// past <see cref="Dispose"/> would let owned values be copied out after they are dropped.
/// </para>
/// <para>
/// <b>Double returns.</b> A pool's buffer carries its slot and the slot's return count, so a copy returning it again
/// throws, always, at the cost of two integer reads and a write. A rented buffer is checked when
/// <see cref="DebugGuards"/> are on.
/// </para>
/// </remarks>
/// <typeparam name="T">
/// The element type. <see cref="MoveSafeAttribute"/>: the buffer only moves its elements, so it may hold owned ones.
/// </typeparam>
[Owned]
public struct PooledArray<[MoveSafe] T> : IMemoryOwner<T>
{
    // Whether the buffer owns its elements: decided once per T, and a constant the JIT folds for a struct T.
    private static readonly bool s_ownsElements = typeof(IDisposable).IsAssignableFrom(typeof(T));

    [Owns]
    private T[]? _array;

    // The pool the array came from, with its slot bookkeeping; null for a rented or GC array.
    private PoolState<T>? _pool;

    private int _length;
    private int _slot;
    private int _generation;
    private Source _source;
    private bool _clearOnReturn;

    internal PooledArray(PoolState<T> pool, [Owns] T[] array, int length, int slot, int generation)
    {
        _pool = pool;
        _array = array;
        _length = length;
        _slot = slot;
        _generation = generation;
        _source = Source.Pool;
    }

    private PooledArray([Owns] T[] array, int length, Source source, bool clearOnReturn)
    {
        _array = array;
        _length = length;
        _source = source;
        _clearOnReturn = clearOnReturn;
    }

    /// <summary>
    /// Rents <paramref name="length"/> zeroed elements from <see cref="ArrayPool{T}.Shared"/>, for a buffer whose size
    /// varies (a request body, a line of text) where a <see cref="BufferPool{T}"/>'s fixed slot length doesn't fit.
    /// <see cref="Length"/> is exactly <paramref name="length"/>, though the rented array may be longer; disposing the
    /// buffer returns the array to the shared pool. Zero rents nothing.
    /// </summary>
    /// <param name="length">The number of elements.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="Dispose"/> (for secrets). Types with references are always cleared.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static PooledArray<T> Rent(int length, bool clearOnReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return new PooledArray<T>([], 0, Source.Heap, clearOnReturn: false);
        }

        var array = Rental<T>.Rent(length);
        array.AsSpan(0, length).Clear();
        return new PooledArray<T>(array, length, Source.Shared, clearOnReturn);
    }

    /// <summary>
    /// A new GC array of <paramref name="length"/> zeroed elements, exactly like <c>new T[length]</c>: what Keen#'s
    /// <c>new T[n]</c> lowers to when no allocator serves <c>T[]</c>. Disposing it lets go of the array and the GC
    /// reclaims it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static PooledArray<T> Allocate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new PooledArray<T>(length == 0 ? [] : new T[length], length, Source.Heap, clearOnReturn: false);
    }

    /// <summary>Whether the buffer holds memory (false for a default or disposed buffer).</summary>
    public readonly bool IsAllocated => _array is not null;

    /// <summary>The number of usable elements; 0 after <see cref="Dispose"/>.</summary>
    public readonly int Length => _length;

    /// <summary>Whether the buffer has no elements (including a default or disposed buffer).</summary>
    public readonly bool IsEmpty => _length == 0;

    /// <summary>The elements, borrowed for as long as the buffer is held.</summary>
    public readonly Span<T> Span => new(_array, 0, _length);

    // Memory<T> and ArraySegment<T> may copy their T (PAT026). They are only handed out for a T the buffer doesn't
    // own: for a disposable T both throw (ThrowIfOwnsElements), so an owned element is never lent beyond a Span.
#pragma warning disable PAT026

    /// <summary>
    /// The elements as <see cref="Memory{T}"/>, for <see cref="Memory{T}"/>-based APIs (<c>Stream.ReadAsync</c>, sockets,
    /// pipelines) with no wrapper. Borrowed like <see cref="Span"/>: await the operation, then dispose the buffer.
    /// </summary>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is disposable, so the buffer owns its elements: use <see cref="Span"/>.</exception>
    public readonly Memory<T> Memory
    {
        get
        {
            ThrowIfOwnsElements();
            return new(_array, 0, _length);
        }
    }

    /// <summary>The elements, for APIs that take an array, offset and count. Valid until <see cref="Dispose"/>.</summary>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is disposable, so the buffer owns its elements: use <see cref="Span"/>.</exception>
    public readonly ArraySegment<T> Segment
    {
        get
        {
            ThrowIfOwnsElements();
            return _array is null ? ArraySegment<T>.Empty : new(_array, 0, _length);
        }
    }
#pragma warning restore PAT026

    /// <summary>The first element: the value, for a pool of single values.</summary>
    /// <exception cref="InvalidOperationException">The buffer holds no memory.</exception>
    public readonly ref T Value
    {
        get
        {
            if (_array is null || _array.Length == 0)
            {
                ThrowNotAllocated();
            }

            return ref MemoryMarshal.GetArrayDataReference(_array);
        }
    }

    /// <summary>An element, by reference.</summary>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> is outside the buffer.</exception>
    public readonly ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_length)
            {
                ThrowIndexOutOfRange();
            }

            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_array!), index);
        }
    }

    /// <summary>The elements, as a span.</summary>
    public readonly Span<T> AsSpan() => Span;

    /// <summary>The elements from <paramref name="start"/> on.</summary>
    public readonly Span<T> AsSpan(int start) => Span[start..];

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>.</summary>
    public readonly Span<T> AsSpan(int start, int length) => Span.Slice(start, length);

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>; what a range (<c>b[1..3]</c>) calls.</summary>
    public readonly Span<T> Slice(int start, int length) => Span.Slice(start, length);

    /// <summary>Enumerates the elements, by reference, with no allocation.</summary>
    public readonly Span<T>.Enumerator GetEnumerator() => Span.GetEnumerator();

    /// <summary>
    /// Moves this Buffer out and leaves this variable empty (<c>default</c>), whose <see cref="Dispose"/> then does
    /// nothing. It works on a <c>using</c> variable, which C# won't pass to <c>Own.Move(ref x)</c>:
    /// <c>using var x = ...; if (keep) Keep(x.Move());</c> hands it on, and otherwise the <c>using</c> releases it.
    /// </summary>
    /// <returns>The value this variable held; its new owner releases it.</returns>
    [return: Moved]
    public PooledArray<T> Move()
    {
        var moved = this;
        this = default;
        return moved;
    }

    /// <summary>
    /// Drops the elements when <typeparamref name="T"/> is disposable, in index order, then gives the memory back: a
    /// pool's slot to its pool, a rental to <see cref="ArrayPool{T}.Shared"/>, and a GC array to the GC. Empties this
    /// buffer; safe to call twice on the same value.
    /// </summary>
    /// <exception cref="InvalidOperationException">A pool's buffer was already returned through a copy of this one.</exception>
    public void Dispose()
    {
        var array = _array;
        var length = _length;
        var pool = _pool;
        var source = _source;
        _array = null;
        _pool = null;
        _length = 0;
        _source = Source.Heap;
        if (array is null)
        {
            return;
        }

        try
        {
            if (s_ownsElements)
            {
                DisposeElements(array.AsSpan(0, length));
            }
        }
        finally
        {
            // The memory goes back even when an element's Dispose threw.
            switch (source)
            {
                case Source.Pool:
                    pool!.Return(_slot, _generation, array);
                    break;
                case Source.Shared:
                    Rental<T>.Return(array, length, _clearOnReturn);
                    break;
                default:
                    break; // a GC array: the GC reclaims it
            }
        }
    }

    /// <summary>
    /// Takes each element out of its slot and disposes it. Always optimized (unless this library is a Debug build): for a
    /// struct <typeparamref name="T"/> the JIT knows the exact type, so the interface call is devirtualized and the box
    /// removed, from the first call on.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DisposeElements(Span<T> items)
    {
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            items[i] = default!;
            if (typeof(T).IsValueType)
            {
                ((IDisposable)item!).Dispose();
            }
            else
            {
                ((IDisposable?)(object?)item)?.Dispose();
            }
        }
    }

    private static void ThrowIfOwnsElements()
    {
        if (s_ownsElements)
        {
            ThrowOwnsElements();
        }
    }

    [DoesNotReturn]
    private static void ThrowOwnsElements()
        => throw new NotSupportedException(
            $"A PooledArray<{typeof(T).Name}> owns its elements, so it lends them only as a Span: a Memory<T> or an array kept past Dispose would let them be copied.");

    [DoesNotReturn]
    private static void ThrowIndexOutOfRange() => throw new IndexOutOfRangeException();

    [DoesNotReturn]
    private static void ThrowNotAllocated() => throw new InvalidOperationException("The buffer holds no memory.");

    private enum Source : byte
    {
        Heap,
        Shared,
        Pool,
    }
}
