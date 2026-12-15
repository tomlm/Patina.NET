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
///   <item><see cref="Rent"/>: rented from an <see cref="ArrayPool{T}"/> (<see cref="ArrayPool{T}.Shared"/> unless you pass
///   one), the one-line form of rent/try/finally/return (<c>using var array = PooledArray&lt;byte&gt;.Rent(size);</c>), and
///   returned to that pool. A pool with a limit (<see cref="ArrayPoolExtensions.WithLimit{T}"/>) bounds how many are out;
///   <see cref="TryRent"/> handles reaching it;</item>
///   <item><see cref="Allocate"/>: an ordinary GC array, which disposing simply lets go of: the one case that isn't pooled.</item>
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
/// <b>Double returns.</b> A copy returning the array again is caught when <see cref="DebugGuards"/> are on. Patina
/// reports the copy itself (PAT010), and an array from a local pool outliving it (PAT025).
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

    // The pool the array goes back to; null for a GC array (Allocate, or an empty rental).
    private ArrayPool<T>? _pool;

    private int _length;
    private bool _clearOnReturn;

    private PooledArray([Owns] T[] array, int length, ArrayPool<T>? pool, bool clearOnReturn)
    {
        _array = array;
        _length = length;
        _pool = pool;
        _clearOnReturn = clearOnReturn;
    }

    /// <summary>
    /// Rents <paramref name="length"/> zeroed elements from <paramref name="pool"/> (<see cref="ArrayPool{T}.Shared"/>
    /// when null), remembers the pool, and returns the array to it on <see cref="Dispose"/>. <see cref="Length"/> is
    /// exactly <paramref name="length"/>, though the rented array may be longer. Zero rents nothing.
    /// </summary>
    /// <param name="length">The number of elements.</param>
    /// <param name="pool">The pool to rent from and return to: a pool of your own (<c>ArrayPool&lt;T&gt;.Create(...)</c>,
    /// or one with a limit, <c>ArrayPool&lt;T&gt;.Shared.WithLimit(n)</c>), or null for the shared pool.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="Dispose"/> (for secrets). Types with references are always cleared.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pool"/> has a limit and that many arrays are out; use <see cref="TryRent"/> to handle that.</exception>
    // AllocatedFrom(pool): Patina reports the array outliving a pool this method created (PAT025). The shared pool lives forever.
    [return: AllocatedFrom(nameof(pool))]
    public static PooledArray<T> Rent(int length, ArrayPool<T>? pool = null, bool clearOnReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return new PooledArray<T>([], 0, pool: null, clearOnReturn: false);
        }

        pool ??= ArrayPool<T>.Shared;
        var array = Rental<T>.Rent(length, pool);
        array.AsSpan(0, length).Clear();
        return new PooledArray<T>(array, length, pool, clearOnReturn);
    }

    /// <summary>
    /// Rents <paramref name="length"/> zeroed elements from <paramref name="pool"/> as <see cref="Rent"/> does, or returns
    /// false when the pool is at its limit (<see cref="ArrayPoolExtensions.WithLimit{T}"/>). A pool without a limit always
    /// succeeds.
    /// </summary>
    /// <param name="length">The number of elements.</param>
    /// <param name="pool">The pool to rent from and return to.</param>
    /// <param name="array">The rented array, which the caller owns when this returns true.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="Dispose"/> (for secrets).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static bool TryRent(int length, ArrayPool<T> pool, [OwnsWhen(true)] out PooledArray<T> array, bool clearOnReturn = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(pool);
        if (length == 0)
        {
            array = new PooledArray<T>([], 0, pool: null, clearOnReturn: false);
            return true;
        }

        if (!pool.TryRent(length, out var rented))
        {
            array = default;
            return false;
        }

        if (DebugGuards.IsEnabled)
        {
            DebugGuards.OnRent(rented);
        }

        rented.AsSpan(0, length).Clear();
        array = new PooledArray<T>(rented, length, pool, clearOnReturn);
        return true;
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
        return new PooledArray<T>(length == 0 ? [] : new T[length], length, pool: null, clearOnReturn: false);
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
    /// rental to the pool it came from, and a GC array to the GC. Empties this array; safe to call twice on the same value.
    /// </summary>
    /// <exception cref="InvalidOperationException">Debug guards are on, and the array was already returned through a copy of this one.</exception>
    public void Dispose()
    {
        var array = _array;
        var length = _length;
        var pool = _pool;
        _array = null;
        _pool = null;
        _length = 0;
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
            if (pool is not null)
            {
                Rental<T>.Return(array, length, _clearOnReturn, pool);
            }
            else
            {
                Own.Forget(array); // a GC array: the GC reclaims it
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
}
