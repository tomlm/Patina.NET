using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Patina.Runtime;

/// <summary>
/// Owned arrays from any <see cref="ArrayPool{T}"/>: <see cref="New{T}"/> and <see cref="TryNew{T}"/> hand out a
/// <see cref="RentedArray{T}"/> that goes back to the pool when disposed. <see cref="WithLimit{T}"/> wraps a pool so that at most a given number
/// of its arrays are out at once; <see cref="RentedCount{T}"/> says how many are.
/// </summary>
public static class ArrayPoolExtensions
{
    /// <summary>
    /// Rents <paramref name="length"/> elements from <paramref name="pool"/> as an owned
    /// <see cref="RentedArray{T}"/>, which returns them to <paramref name="pool"/> when disposed:
    /// <c>using var a = ArrayPool&lt;byte&gt;.Shared.New(4096);</c>. <see cref="RentedArray{T}.Length"/> is exactly
    /// <paramref name="length"/>, though the rented array may be longer. Zero rents nothing. Like
    /// <see cref="ArrayPool{T}.Rent"/>, plain data isn't cleared: write before you read, or use <see cref="NewZeroed{T}"/>.
    /// Elements that hold references, or that the array owns (a disposable <typeparamref name="T"/>), start <c>default</c>.
    /// </summary>
    /// <param name="pool">The pool to rent from and return to: <see cref="ArrayPool{T}.Shared"/>, a pool of your own
    /// (<see cref="ArrayPool{T}.Create()"/>), or one with a limit (<see cref="WithLimit{T}"/>).</param>
    /// <param name="length">The number of elements.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="RentedArray{T}.Dispose"/> (for secrets). Types with references are always cleared.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pool"/> has a limit and that many arrays are out; use <see cref="TryNew{T}"/> to handle that.</exception>
    // AllocatedFrom(pool): Patina reports the array outliving a pool this method created (PAT025). The shared pool lives forever.
    [return: AllocatedFrom(nameof(pool))]
    public static RentedArray<T> New<[NoCopy] T>(this ArrayPool<T> pool, int length, bool clearOnReturn = false)
        => RentedArray<T>.Rent(pool, length, clearOnReturn, clear: false);

    /// <summary>
    /// Rents <paramref name="length"/> elements from <paramref name="pool"/> as <see cref="New{T}"/> does, every one of them
    /// cleared to <c>default</c>: for code that reads before it writes, or needs zeros. Clearing costs time in proportion
    /// to <paramref name="length"/>.
    /// </summary>
    /// <param name="pool">The pool to rent from and return to.</param>
    /// <param name="length">The number of elements.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="RentedArray{T}.Dispose"/> (for secrets). Types with references are always cleared.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="pool"/> has a limit and that many arrays are out; use <see cref="TryNewZeroed{T}"/> to handle that.</exception>
    [return: AllocatedFrom(nameof(pool))]
    public static RentedArray<T> NewZeroed<[NoCopy] T>(this ArrayPool<T> pool, int length, bool clearOnReturn = false)
        => RentedArray<T>.Rent(pool, length, clearOnReturn, clear: true);

    /// <summary>
    /// Rents <paramref name="length"/> elements from <paramref name="pool"/> as <see cref="New{T}"/> does, or returns
    /// false when <paramref name="pool"/> came from <see cref="WithLimit{T}"/> and is at its limit. Any other pool always
    /// succeeds.
    /// </summary>
    /// <param name="pool">The pool to rent from and return to.</param>
    /// <param name="length">The number of elements.</param>
    /// <param name="array">The rented array, which the caller owns when this returns true.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="RentedArray{T}.Dispose"/> (for secrets).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static bool TryNew<[NoCopy] T>(this ArrayPool<T> pool, int length, [OwnsWhen(true)] out RentedArray<T> array, bool clearOnReturn = false)
        => RentedArray<T>.TryRent(pool, length, out array, clearOnReturn, clear: false);

    /// <summary>
    /// Rents <paramref name="length"/> elements, every one cleared to <c>default</c>, as <see cref="NewZeroed{T}"/> does,
    /// or returns false when <paramref name="pool"/> came from <see cref="WithLimit{T}"/> and is at its limit.
    /// </summary>
    /// <param name="pool">The pool to rent from and return to.</param>
    /// <param name="length">The number of elements.</param>
    /// <param name="array">The rented array, which the caller owns when this returns true.</param>
    /// <param name="clearOnReturn">Clear the elements on <see cref="RentedArray{T}.Dispose"/> (for secrets).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public static bool TryNewZeroed<[NoCopy] T>(this ArrayPool<T> pool, int length, [OwnsWhen(true)] out RentedArray<T> array, bool clearOnReturn = false)
        => RentedArray<T>.TryRent(pool, length, out array, clearOnReturn, clear: true);

    /// <summary>
    /// Wraps <paramref name="pool"/> in a pool that counts the arrays rented through it and not yet returned. At
    /// <paramref name="maxRented"/>, <see cref="ArrayPool{T}.Rent"/> and <see cref="New{T}"/> throw (they can't return
    /// null) and <see cref="TryNew{T}"/> returns false. Thread-safe, as <see cref="ArrayPool{T}"/>'s contract requires.
    /// </summary>
    /// <remarks>
    /// The arrays still come from (and go back to) <paramref name="pool"/>; the wrapper only counts. Return every array to
    /// the wrapper it was rented from: an array returned to the inner pool directly is never counted back (Patina reports
    /// a return to the wrong pool, PAT011).
    /// </remarks>
    /// <param name="pool">The pool to rent from: <see cref="ArrayPool{T}.Shared"/>, or one from <see cref="ArrayPool{T}.Create()"/>.</param>
    /// <param name="maxRented">The most arrays out at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRented"/> is negative or zero.</exception>
    public static ArrayPool<T> WithLimit<[NoCopy] T>(this ArrayPool<T> pool, int maxRented)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRented);
        return new LimitedArrayPool<T>(pool, maxRented);
    }

    /// <summary>
    /// The arrays rented from <paramref name="pool"/> and not yet returned, for a pool from <see cref="WithLimit{T}"/>
    /// (which counts them). For diagnostics and tests: by the time it returns, other threads may have rented or returned more.
    /// </summary>
    /// <param name="pool">A pool from <see cref="WithLimit{T}"/>.</param>
    /// <exception cref="NotSupportedException"><paramref name="pool"/> has no limit, so it doesn't count.</exception>
    public static int RentedCount<[NoCopy] T>(this ArrayPool<T> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return pool is LimitedArrayPool<T> limited
            ? limited.Rented
            : throw new NotSupportedException("Only a pool from WithLimit counts the arrays it has out.");
    }

    /// <summary>A raw rental, or false at a limited pool's limit: what <see cref="TryNew{T}"/> wraps.</summary>
    internal static bool TryRentArray<[NoCopy] T>(this ArrayPool<T> pool, int minimumLength, [OwnsWhen(true)][NotNullWhen(true)] out T[]? array)
    {
        if (pool is LimitedArrayPool<T> limited)
        {
            return limited.TryRent(minimumLength, out array);
        }

        array = pool.Rent(minimumLength);
        return true;
    }
}

/// <summary>A pool that counts what it has out, for <see cref="ArrayPoolExtensions.WithLimit{T}"/>.</summary>
internal sealed class LimitedArrayPool<[NoCopy] T> : ArrayPool<T>
{
    private readonly ArrayPool<T> _inner;
    private readonly int _maxRented;
    private int _rented;

    // The arrays out now, by reference: only those count back on Return. An array the pool didn't hand out still goes to
    // the inner pool, but doesn't free a place (it would raise the limit). Grows to the limit once, then allocates nothing.
    private readonly HashSet<T[]> _out = new(ReferenceEqualityComparer.Instance);

    public LimitedArrayPool(ArrayPool<T> inner, int maxRented)
    {
        _inner = inner;
        _maxRented = maxRented;
    }

    /// <summary>The arrays out now.</summary>
    public int Rented => Volatile.Read(ref _rented);

    public override T[] Rent(int minimumLength)
    {
        if (!TryRent(minimumLength, out var array))
        {
            ThrowAtLimit(_maxRented);
        }

        return array;
    }

    public bool TryRent(int minimumLength, [OwnsWhen(true)][NotNullWhen(true)] out T[]? array)
    {
        // Claim a place first, so the limit holds however many threads rent at once.
        var rented = Interlocked.Increment(ref _rented);
        if (rented > _maxRented)
        {
            Interlocked.Decrement(ref _rented);
            array = null;
            return false;
        }

        try
        {
            array = _inner.Rent(minimumLength);
        }
        catch
        {
            Interlocked.Decrement(ref _rented);
            throw;
        }

        lock (_out)
        {
            _out.Add(array);
        }

        return true;
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        ArgumentNullException.ThrowIfNull(array);
        bool counted;
        lock (_out)
        {
            counted = _out.Remove(array);
        }

        _inner.Return(array, clearArray);
        if (counted)
        {
            Interlocked.Decrement(ref _rented);
        }
    }

    [DoesNotReturn]
    private static void ThrowAtLimit(int maxRented)
        => throw new InvalidOperationException(
            $"This ArrayPool<{typeof(T).Name}> has its limit of {maxRented} arrays out. Return one first, or use TryNew to handle the limit.");
}
