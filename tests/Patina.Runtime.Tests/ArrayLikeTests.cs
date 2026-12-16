using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

namespace Patina.Runtime.Tests;

/// <summary>
/// The array-like surface of <see cref="RentedArray{T}"/>, from <c>pool.New(n)</c>.
/// </summary>
public class ArrayLikeTests
{
    [Fact]
    public void New_Gives_A_GC_Array_Of_Zeroed_Elements_Of_The_Requested_Length()
    {
        using var array = ArrayPool<int>.Shared.NewZeroed(10);   // New, like Rent, leaves plain data as the pool held it
        Assert.True(array.IsAllocated);
        Assert.Equal(10, array.Length);
        Assert.Equal(10, array.Span.Length);
        Assert.Equal(10, array.Memory.Length);
        Assert.All(array.Span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void Reads_Like_An_Array()
    {
        using var array = ArrayPool<int>.Shared.New(5);
        for (var i = 0; i < array.Length; i++)
        {
            array[i] = i * 10;
        }

        array[4]++;
        Assert.Equal(41, array[^1]);
        Assert.Equal([10, 20], array[1..3].ToArray());
        Assert.Equal([20, 30], array.AsSpan(2, 2).ToArray());
        Assert.Equal([30, 41], array.AsSpan(3).ToArray());

        var sum = 0;
        foreach (var value in array)
        {
            sum += value;
        }

        Assert.Equal(101, sum);
        foreach (ref var value in array)
        {
            value = 1;
        }

        Assert.Equal(5, array.Span.ToArray().Length);
        Assert.All(array.Span.ToArray(), value => Assert.Equal(1, value));
    }

    [Fact]
    public void Indexing_Past_The_Length_Throws_Even_When_The_Pool_Buffer_Is_Longer()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(1);
        var array = pool.New(3); // the rented array holds 16
        try
        {
            var threw = false;
            try
            {
                array[3] = 1;
            }
            catch (IndexOutOfRangeException)
            {
                threw = true;
            }

            Assert.True(threw);
        }
        finally
        {
            array.Dispose();
        }
    }

    [Fact]
    public void Dispose_Empties_The_Array_And_Is_Safe_Twice()
    {
        var array = ArrayPool<int>.Shared.New(4);
        array.Dispose();
        Assert.False(array.IsAllocated);
        Assert.Equal(0, array.Length);
        array.Dispose();
        Assert.False(default(RentedArray<int>).IsAllocated);
    }

    [Fact]
    public void Is_An_IMemoryOwner()
    {
        IMemoryOwner<char> owner = ArrayPool<char>.Shared.New(3);
        using (owner)
        {
            owner.Memory.Span[0] = 'k';
            Assert.Equal(3, owner.Memory.Length);
            Assert.Equal('k', owner.Memory.Span[0]);
        }
    }

    [Fact]
    public void Rent_From_A_Pool_Hands_Out_That_Many_Elements()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(2);
        using var lease = pool.New(5);
        Assert.Equal(5, lease.Length);
        Assert.Equal(5, lease.Span.Length);
        Assert.Equal(1, Limits.Rented(pool));

        Assert.Throws<ArgumentOutOfRangeException>(() => pool.New(-1));
        Assert.Equal(1, Limits.Rented(pool));
    }

    [Fact]
    public void A_Pool_Backed_Array_Returns_Its_Buffer_To_The_Pool()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(1);
        var array = pool.New(6);
        Assert.Equal(1, Limits.Rented(pool));
        Assert.Equal(6, array.Length);
        array.Span.Fill(3);
        array.Dispose();
        Assert.Equal(0, Limits.Rented(pool));

        using var again = pool.NewZeroed(8);
        Assert.All(again.Span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void New_Leaves_Plain_Data_As_The_Pool_Held_It_And_NewZeroed_Clears_It()
    {
        var pool = ArrayPool<int>.Create();             // a private pool: the next Rent of this size gets the same array
        var raw = pool.Rent(8);
        raw.AsSpan().Fill(7);
        pool.Return(raw);
        using (var stale = pool.New(8))
        {
            Assert.All(stale.Span.ToArray(), value => Assert.Equal(7, value));   // as ArrayPool<T>.Rent would give it
        }

        raw = pool.Rent(8);
        raw.AsSpan().Fill(7);
        pool.Return(raw);
        using var cleared = pool.NewZeroed(8);
        Assert.All(cleared.Span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void New_Still_Clears_References()
    {
        var pool = ArrayPool<string?>.Create();
        var raw = pool.Rent(4);
        raw.AsSpan().Fill("stale");
        pool.Return(raw, clearArray: false);            // someone else's return, without clearing
        using var array = pool.New(4);
        Assert.All(array.Span.ToArray(), Assert.Null);
    }

    [Fact]
    public void New_Still_Clears_Elements_The_Array_Owns()
    {
        var pool = ArrayPool<Plain>.Create();
        var raw = pool.Rent(2);
        raw[0] = new Plain(1);
        raw[1] = new Plain(2);
        pool.Return(raw);                               // reference-free, so nothing clears it on the way back
        var array = pool.New(2);
        Assert.All(array.Span.ToArray(), value => Assert.Equal(0, value.Value));
        array.Dispose();
        Assert.Equal(0, Plain.Disposed);                // another user's leftovers weren't disposed
    }

    private struct Plain(int value) : IDisposable
    {
        public static int Disposed;

        public int Value = value;

        public readonly void Dispose()
        {
            if (Value != 0)
            {
                Disposed++;
            }
        }
    }

    [Fact]
    public void A_RentedArray_Of_Disposables_Drops_Every_Element_Then_Returns_Its_Memory()
    {
        var log = new List<string>();
        var array = ArrayPool<Probe>.Shared.New(3);
        array[0] = new Probe(log, "a");
        array[2] = new Probe(log, "c");
        array.Dispose();
        Assert.Equal(["drop a", "drop c"], log);
        Assert.False(array.IsAllocated);

        array.Dispose();
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public void A_RentedArray_Of_Owned_Structs_Drops_Them_Without_Boxing()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(3);

        // Round 0 isn't measured. ArrayPool<T>.Shared allocates once per thread on its first Return (584 bytes), and
        // again the first time two arrays of one size come back together (5200 bytes on 16 cores, for its per-core
        // stacks). Neither is a box, and neither happens again.
        for (var round = 0; round < 4; round++)
        {
            var array = ArrayPool<RentedArray<byte>>.Shared.New(2);
            array[0] = pool.New(4);
            array[1] = pool.New(4);
            Assert.Equal(2, Limits.Rented(pool));
            var before = GC.GetAllocatedBytesForCurrentThread();
            array.Dispose();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, Limits.Rented(pool));

            // The JIT removes the box when it optimizes Patina.Runtime, as in a Release build; a Debug build boxes.
            if (round > 0 && RuntimeIsOptimized)
            {
                Assert.Equal(0, allocated);
            }
        }
    }

    [Fact]
    public void A_RentedArray_Of_Disposables_Lends_Its_Elements_Only_As_A_Span()
    {
        using var array = ArrayPool<Probe>.Shared.New(2);
        Assert.Equal(2, array.Span.Length);
        Assert.Throws<NotSupportedException>(() => array.Memory);
        Assert.Throws<NotSupportedException>(() => array.Segment);
        Assert.Throws<NotSupportedException>(() => ((IMemoryOwner<Probe>)array).Memory);
    }

    [Fact]
    public void A_RentedArray_Of_Disposables_Can_Come_From_A_Pool()
    {
        var log = new List<string>();
        var pool = ArrayPool<Probe>.Shared.WithLimit(1);
        var array = pool.New(2);
        array[1] = new Probe(log, "b");
        Assert.Equal(2, array.Length);
        Assert.Equal(1, Limits.Rented(pool));
        array.Dispose();
        Assert.Equal(["drop b"], log);
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_RentedArray_Gives_Its_Memory_Back_Even_When_An_Element_Throws()
    {
        var pool = ArrayPool<Thrower>.Shared.WithLimit(1);
        var array = pool.New(2);
        array[0] = new Thrower();
        Assert.Throws<InvalidOperationException>(() => array.Dispose());
        Assert.Equal(0, Limits.Rented(pool));
    }

    private static bool RuntimeIsOptimized
        => typeof(RentedArray<>).Assembly.GetCustomAttribute<DebuggableAttribute>() is not { IsJITOptimizerDisabled: true };

    private sealed class Thrower : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("drop failed");
    }

    private sealed class Probe(List<string> log, string name) : IDisposable
    {
        public void Dispose() => log.Add("drop " + name);
    }
}
