using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Patina.Runtime.Tests;

/// <summary>What a test can see of a limited pool: the arrays it has out.</summary>
internal static class Limits
{
    public static int Rented<T>(ArrayPool<T> pool) => ((LimitedArrayPool<T>)pool).Rented;
}

/// <summary><see cref="ArrayPoolExtensions.WithLimit{T}"/> and <see cref="ArrayPoolExtensions.TryRent{T}"/>, and the arrays and lists that rent through them.</summary>
public class ArrayPoolLimitTests
{
    [Fact]
    public void Rent_At_The_Limit_Throws()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(2);
        var a = pool.Rent(16);
        var b = pool.Rent(16);
        var error = Assert.Throws<InvalidOperationException>(() => pool.Rent(16));
        Assert.Contains("limit of 2", error.Message);

        pool.Return(a);
        var c = pool.Rent(16);                  // a place came free
        pool.Return(b);
        pool.Return(c);
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void TryNew_At_The_Limit_Returns_False()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(1);
        Assert.True(pool.TryNew(8, out var first));
        Assert.Equal(8, first.Length);
        Assert.False(pool.TryNew(8, out var none));
        Assert.False(none.IsAllocated);

        first.Dispose();
        Assert.True(pool.TryNew(8, out var again));
        again.Dispose();
    }

    [Fact]
    public void TryNew_On_A_Pool_Without_A_Limit_Always_Succeeds()
    {
        using var arrays = ArrayPool<RentedArray<int>>.Shared.New(100);
        for (var i = 0; i < arrays.Length; i++)
        {
            Assert.True(ArrayPool<int>.Shared.TryNew(4, out var array));
            Own.Replace(ref arrays[i], array);
        }
    }

    [Fact]
    public async Task The_Limit_Holds_Under_Eight_Threads()
    {
        const int Limit = 3;
        var pool = ArrayPool<long>.Create(maxArrayLength: 64, maxArraysPerBucket: 16).WithLimit(Limit);
        var inUse = 0;
        var peak = 0;
        var refused = 0;
        var go = new Barrier(8);
        var threads = new Task[8];
        for (var t = 0; t < threads.Length; t++)
        {
            threads[t] = Task.Factory.StartNew(() =>
            {
                go.SignalAndWait();
                for (var i = 0; i < 20_000; i++)
                {
                    if (!pool.TryNew(32, out var array))
                    {
                        Interlocked.Increment(ref refused);
                        continue;
                    }

                    var now = Interlocked.Increment(ref inUse);
                    int seen;
                    while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen)
                    {
                    }

                    Interlocked.Decrement(ref inUse);
                    array.Dispose();
                }
            }, TaskCreationOptions.LongRunning);
        }

        await Task.WhenAll(threads);
        Assert.InRange(peak, 1, Limit);
        Assert.True(refused > 0, "eight threads against a limit of three never hit it");
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_RentedArray_Goes_Back_To_The_Pool_It_Came_From()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(1);
        var array = pool.New(10);
        Assert.Equal(10, array.Length);
        Assert.Equal(1, Limits.Rented(pool));
        Assert.False(pool.TryNew(10, out _));
        Assert.Throws<InvalidOperationException>(() => pool.New(10));

        array.Dispose();
        Assert.Equal(0, Limits.Rented(pool));
        Assert.True(pool.TryNew(10, out var again));
        Assert.All(again.Span.ToArray(), value => Assert.Equal(0, value));
        again.Dispose();
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_PooledList_Grows_Through_Its_Pool()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(2);
        var list = new PooledList<int>(4, pool);
        Assert.Equal(1, Limits.Rented(pool));
        for (var i = 0; i < 100; i++)
        {
            list.Add(i);                        // each growth rents the larger array, then returns the old one
        }

        Assert.Equal(1, Limits.Rented(pool));
        Assert.Equal(4950, Sum(list.Span));
        list.Dispose();
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_Limited_Pool_Counts_What_It_Has_Out()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(4);
        Assert.Equal(0, pool.RentedCount());
        using var a = pool.New(8);
        using var b = pool.New(8);
        Assert.Equal(2, pool.RentedCount());
        Assert.Throws<NotSupportedException>(() => ArrayPool<int>.Shared.RentedCount());
    }

    [Fact]
    public void Invalid_Limits_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ArrayPool<int>.Shared.WithLimit(0));
        Assert.Throws<ArgumentNullException>(() => ((ArrayPool<int>)null!).WithLimit(1));
    }

    private static int Sum(ReadOnlySpan<int> values)
    {
        var sum = 0;
        foreach (var value in values)
        {
            sum += value;
        }

        return sum;
    }
}
