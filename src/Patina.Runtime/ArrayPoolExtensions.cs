using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Patina.Runtime;

/// <summary>
/// A limit for any <see cref="ArrayPool{T}"/>: <see cref="WithLimit{T}"/> wraps a pool so that at most a given number of
/// its arrays are out at once, and <see cref="TryRent{T}"/> rents unless that limit is reached.
/// </summary>
public static class ArrayPoolExtensions
{
    /// <summary>
    /// Wraps <paramref name="pool"/> in a pool that counts the arrays rented through it and not yet returned. At
    /// <paramref name="maxRented"/>, <see cref="ArrayPool{T}.Rent"/> throws (it can't return null) and
    /// <see cref="TryRent{T}"/> returns false. Thread-safe, as <see cref="ArrayPool{T}"/>'s contract requires.
    /// </summary>
    /// <remarks>
    /// The arrays still come from (and go back to) <paramref name="pool"/>; the wrapper only counts. Return every array to
    /// the wrapper it was rented from: an array returned to the inner pool directly is never counted back (Patina reports
    /// a return to the wrong pool, PAT011).
    /// </remarks>
    /// <param name="pool">The pool to rent from: <see cref="ArrayPool{T}.Shared"/>, or one from <see cref="ArrayPool{T}.Create()"/>.</param>
    /// <param name="maxRented">The most arrays out at once.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRented"/> is negative or zero.</exception>
    public static ArrayPool<T> WithLimit<[MoveSafe] T>(this ArrayPool<T> pool, int maxRented)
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
    public static int RentedCount<[MoveSafe] T>(this ArrayPool<T> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return pool is LimitedArrayPool<T> limited
            ? limited.Rented
            : throw new NotSupportedException("Only a pool from WithLimit counts the arrays it has out.");
    }

    /// <summary>
    /// Rents an array of at least <paramref name="minimumLength"/> elements from <paramref name="pool"/>, or returns false
    /// when <paramref name="pool"/> came from <see cref="WithLimit{T}"/> and is at its limit. Any other pool always
    /// succeeds. Return the array to <paramref name="pool"/>.
    /// </summary>
    /// <param name="pool">The pool to rent from.</param>
    /// <param name="minimumLength">The fewest elements the array must have.</param>
    /// <param name="array">The array, which the caller owns when this returns true.</param>
    public static bool TryRent<[MoveSafe] T>(this ArrayPool<T> pool, int minimumLength, [OwnsWhen(true)][NotNullWhen(true)] out T[]? array)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (pool is LimitedArrayPool<T> limited)
        {
            return limited.TryRent(minimumLength, out array);
        }

        array = pool.Rent(minimumLength);
        return true;
    }
}

/// <summary>A pool that counts what it has out, for <see cref="ArrayPoolExtensions.WithLimit{T}"/>.</summary>
internal sealed class LimitedArrayPool<[MoveSafe] T> : ArrayPool<T>
{
    private readonly ArrayPool<T> _inner;
    private readonly int _maxRented;
    private int _rented;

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

        return true;
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        ArgumentNullException.ThrowIfNull(array);
        _inner.Return(array, clearArray);
        Interlocked.Decrement(ref _rented);
    }

    [DoesNotReturn]
    private static void ThrowAtLimit(int maxRented)
        => throw new InvalidOperationException(
            $"This ArrayPool<{typeof(T).Name}> has its limit of {maxRented} arrays out. Return one first, or use TryRent to handle the limit.");
}
