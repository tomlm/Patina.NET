using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Patina.Runtime;

/// <summary>
/// An owned array of exactly <see cref="Length"/> elements, rented from an <see cref="ArrayPool{T}"/>, that goes back to
/// that pool when disposed, wherever it has been given. Get one from the pool:
/// <c>using var array = ArrayPool&lt;byte&gt;.Shared.New(size);</c> (<see cref="ArrayPoolExtensions.New{T}"/>), the one-line
/// form of rent/try/finally/return. A pool with a limit (<see cref="ArrayPoolExtensions.WithLimit{T}"/>) bounds how many
/// are out; <see cref="ArrayPoolExtensions.TryNew{T}"/> handles reaching it.
/// It reads like an array: <see cref="Length"/>, a <c>ref</c> indexer, <see cref="Span"/>, <see cref="AsSpan()"/>,
/// ranges (<c>b[1..3]</c>, through <see cref="Slice"/>) and <c>foreach</c> (by <c>ref</c> too). From
/// <see cref="ArrayPoolExtensions.New{T}"/>, like <see cref="ArrayPool{T}.Rent"/>, plain data isn't cleared: the elements of
/// a <c>byte</c> or <c>int</c> array are whatever the pool held, so write before you read, or rent with
/// <see cref="ArrayPoolExtensions.NewZeroed{T}"/>. Elements that hold references always start <c>default</c>.
/// When <typeparamref name="T"/> is disposable the array owns its elements too: disposing it disposes each one first, and
/// they start <c>default</c> too.
/// </summary>
/// <remarks>
/// <para>
/// Unlike a <c>stackalloc</c> span it can cross <c>await</c>, hand out <see cref="Memory"/>, and live in an
/// <c>[Owns]</c> field (the <c>Dispose</c> Patina generates for a type declaring <c>IDisposable</c> releases it). It implements <see cref="IMemoryOwner{T}"/>,
/// so <see cref="Memory{T}"/>-based APIs can borrow it and code that takes an <see cref="IMemoryOwner{T}"/> can own it.
/// </para>
/// <para>
/// A struct: copying one shares the memory. Patina treats a copy as giving the array away (PAT010), so only one copy is ever disposed;
/// to hand an array over, pass it to an <c>[Owns]</c> parameter or give it with <c>Own.Give</c>. <see cref="Span"/>,
/// <see cref="Memory"/> and <see cref="Segment"/> are views: using one after <see cref="Dispose"/> is PAT002, and letting
/// one escape an array that is disposed here is PAT021. An array from a pool must not outlive the pool (PAT025).
/// </para>
/// <para>
/// <b>Owned elements.</b> When <typeparamref name="T"/> implements <see cref="IDisposable"/>, <see cref="Dispose"/> drops
/// every element, in index order, before giving the memory back.
/// Elements are taken out of their slots and disposed without boxing in optimized code (a Release build of this library,
/// NativeAOT; a Debug build boxes a struct element); an empty element (<see langword="null"/>, or a
/// <see langword="default"/> struct) drops nothing. Overwriting an element should drop the old value:
/// <c>Own.Replace(ref b[i], value)</c>. The choice is made once per <typeparamref name="T"/>, so an array of plain data
/// pays nothing for it. Such an array lends its elements only as a <see cref="Span"/> (which can't outlive the call that
/// borrows it): <see cref="Memory"/> and <see cref="Segment"/> throw, since a <see cref="Memory{T}"/> or an array kept
/// past <see cref="Dispose"/> would let owned values be copied out after they are dropped.
/// </para>
/// <para>
/// <b>Double returns.</b> A copy returning the array again is caught when <see cref="DebugGuards"/> are on. Patina
/// reports the copy itself (PAT010), and an array from a local pool outliving it (PAT025).
/// </para>
/// </remarks>
/// <typeparam name="T">
/// The element type. <see cref="NoCopyAttribute"/>: the array never copies its elements, so it may hold owned ones.
/// </typeparam>
[Owned]
public struct RentedArray<[NoCopy] T> : IMemoryOwner<T>
{
    // Whether the buffer owns its elements: decided once per T, and a constant the JIT folds for a struct T.
    private static readonly bool s_ownsElements = typeof(IDisposable).IsAssignableFrom(typeof(T));

    // Whether a rented array is cleared before it is handed out. Not for plain data, as ArrayPool<T>.Rent doesn't: the
    // elements are whatever the pool held. But stale references (another user of the pool may have returned the array
    // without clearing it) would keep objects alive, and an array that owns its elements would dispose the leftovers.
    private static readonly bool s_clearOnRent = RuntimeHelpers.IsReferenceOrContainsReferences<T>() || s_ownsElements;

    [Owns]
    private T[]? _array;

    // The pool the array goes back to; null for an empty one (length 0 rents nothing).
    private ArrayPool<T>? _pool;

    private int _length;
    private bool _clearOnReturn;

    private RentedArray([Owns] T[] array, int length, ArrayPool<T>? pool, bool clearOnReturn)
    {
        _array = array;
        _length = length;
        _pool = pool;
        _clearOnReturn = clearOnReturn;
    }

    /// <summary>
    /// What <see cref="ArrayPoolExtensions.New{T}"/> and <see cref="ArrayPoolExtensions.NewZeroed{T}"/> call:
    /// <paramref name="length"/> elements from <paramref name="pool"/>, cleared when <paramref name="clear"/> is true or
    /// the elements hold references or are owned.
    /// </summary>
    internal static RentedArray<T> Rent(ArrayPool<T> pool, int length, bool clearOnReturn, bool clear)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return new RentedArray<T>([], 0, pool: null, clearOnReturn: false);
        }

        var array = Rental<T>.Rent(length, pool);
        if (clear || s_clearOnRent)
        {
            array.AsSpan(0, length).Clear();
        }

        return new RentedArray<T>(array, length, pool, clearOnReturn);
    }

    /// <summary>What <see cref="ArrayPoolExtensions.TryNew{T}"/> and <see cref="ArrayPoolExtensions.TryNewZeroed{T}"/> call: <see cref="Rent"/>, or false at a limited pool's limit.</summary>
    internal static bool TryRent(ArrayPool<T> pool, int length, [Owned] out RentedArray<T> array, bool clearOnReturn, bool clear)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            array = new RentedArray<T>([], 0, pool: null, clearOnReturn: false);
            return true;
        }

        if (!pool.TryRentArray(length, out var rented))
        {
            array = default;
            return false;
        }

        if (DebugGuards.IsEnabled)
        {
            DebugGuards.OnRent(rented);
        }

        if (clear || s_clearOnRent)
        {
            rented.AsSpan(0, length).Clear();
        }

        array = new RentedArray<T>(rented, length, pool, clearOnReturn);
        return true;
    }

    /// <summary>Whether the array holds memory (false for a default or disposed array).</summary>
    public readonly bool IsAllocated => _array is not null;

    /// <summary>The number of usable elements; 0 after <see cref="Dispose"/>.</summary>
    public readonly int Length => _length;

    /// <summary>Whether the array has no elements (including a default or disposed array).</summary>
    public readonly bool IsEmpty => _length == 0;

    /// <summary>The elements, borrowed for as long as the array is held.</summary>
    public readonly Span<T> Span => new(_array, 0, _length);

    // Memory and Segment are only handed out for a T the buffer doesn't own: for a disposable T both throw
    // (ThrowIfOwnsElements, and PAT056 at build time), so an owned element is never lent beyond a Span. Memory<T> never
    // copies an element (the built-in manifest marks it nocopy); ArraySegment<T>'s indexer returns one by value, a copy,
    // so Segment needs the PAT026 suppression.

    /// <summary>
    /// The elements as <see cref="Memory{T}"/>, for <see cref="Memory{T}"/>-based APIs (<c>Stream.ReadAsync</c>, sockets,
    /// pipelines) with no wrapper. Borrowed like <see cref="Span"/>: await the operation, then dispose the array.
    /// </summary>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is disposable, so the array owns its elements: use <see cref="Span"/> (Patina reports it at build time, PAT056).</exception>
    public readonly Memory<T> Memory
    {
        get
        {
            ThrowIfOwnsElements();
            return new(_array, 0, _length);
        }
    }

#pragma warning disable PAT026
    /// <summary>The elements, for APIs that take an array, offset and count. Valid until <see cref="Dispose"/>.</summary>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is disposable, so the array owns its elements: use <see cref="Span"/> (Patina reports it at build time, PAT056).</exception>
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
    /// <exception cref="InvalidOperationException">The array holds no memory.</exception>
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
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> is outside the array.</exception>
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
    /// Drops the elements when <typeparamref name="T"/> is disposable, in index order, then gives the memory back: a
    /// rental to the pool it came from. Empties this array; safe to call twice on the same value.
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
                Own.Forget(array); // the empty array of a zero-length rental: nothing to return
            }
        }
    }

    /// <summary>
    /// Takes each element out of its slot and disposes it. Always optimized (unless this library is a Debug build): for a
    /// struct <typeparamref name="T"/> the JIT knows the exact type, so the interface call is devirtualized and the box
    /// removed, from the first call on.
    /// </summary>
    /// <remarks>
    /// Every element is disposed even when one throws: the first exception is rethrown (with its stack) once all have been.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DisposeElements(Span<T> items)
    {
        Exception? first = null;
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            items[i] = default!;
            try
            {
                if (typeof(T).IsValueType)
                {
                    ((IDisposable)item!).Dispose();
                }
                else
                {
                    ((IDisposable?)(object?)item)?.Dispose();
                }
            }
            catch (Exception e)
            {
                first ??= e;
            }
        }

        if (first is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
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
            $"A RentedArray<{typeof(T).Name}> owns its elements, so it lends them only as a Span: a Memory<T> or an array kept past Dispose would let them be copied.");

    [DoesNotReturn]
    private static void ThrowIndexOutOfRange() => throw new IndexOutOfRangeException();

    [DoesNotReturn]
    private static void ThrowNotAllocated() => throw new InvalidOperationException("The array holds no memory.");
}
