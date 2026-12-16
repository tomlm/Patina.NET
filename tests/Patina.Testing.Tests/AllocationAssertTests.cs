using System;
using System.Buffers;
using Patina.Runtime;

namespace Patina.Testing.Tests;

/// <summary>
/// <see cref="AllocationAssert.None"/> passes on a <c>[NoGC]</c> loop (which the analyzer also checks at build time) and
/// fails, naming the bytes, on code that allocates.
/// </summary>
public class AllocationAssertTests
{
    [NoGC]
    private static int SumOfSquares(ReadOnlySpan<int> values)
    {
        using var squares = ArrayPool<int>.Shared.New(values.Length);
        var total = 0;
        for (var i = 0; i < values.Length; i++)
        {
            squares[i] = values[i] * values[i];
            total += squares[i];
        }

        return total;
    }

    [Fact]
    public void Passes_On_A_NoGC_Loop()
    {
        var values = new[] { 1, 2, 3, 4 };
        var total = 0;
        AllocationAssert.None(
            warmUp: () => total = SumOfSquares(values),
            measured: () => total = SumOfSquares(values));
        Assert.Equal(30, total);
    }

    [Fact]
    public void Fails_On_Code_That_Allocates_And_Says_How_Much()
    {
        object? kept = null;
        var error = Assert.Throws<AllocationAssertException>(() => AllocationAssert.None(
            warmUp: () => kept = new int[16],
            measured: () => kept = new int[16]));
        Assert.True(error.Bytes >= 16 * sizeof(int), $"reported {error.Bytes} bytes");
        Assert.Contains($"allocated {error.Bytes} bytes", error.Message);
        GC.KeepAlive(kept);
    }

    [Fact]
    public void Warm_Up_Absorbs_The_Pools_First_Use()
    {
        // The first return of two same-size arrays on a thread sets up ArrayPool<T>.Shared's per-core stacks (PR #14).
        static void TwoAtOnce()
        {
            using var a = ArrayPool<long>.Shared.New(32);
            using var b = ArrayPool<long>.Shared.New(32);
        }

        AllocationAssert.None(warmUp: TwoAtOnce, measured: TwoAtOnce);
    }
}
