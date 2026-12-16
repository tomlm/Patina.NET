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

    /// <summary>Allocates on its first three calls (a cache filling up), then never again.</summary>
    private sealed class FillsUp
    {
        private readonly object?[] _cache = new object?[3];
        private int _calls;

        public void Run()
        {
            if (_calls < _cache.Length)
            {
                _cache[_calls] = new byte[8];
            }

            _calls++;
        }
    }

    [Fact]
    public void Several_Warm_Up_Runs_Reach_The_Steady_State()
    {
        var once = new FillsUp();
        Assert.Throws<AllocationAssertException>(() => AllocationAssert.None(once.Run, once.Run));

        var thrice = new FillsUp();
        var run = thrice.Run;
        AllocationAssert.None(run, run, warmUpRuns: 3);
    }

    [Fact]
    public void State_Is_Passed_To_Static_Lambdas_So_Nothing_Captures()
    {
        var values = new[] { 1, 2, 3, 4 };
        AllocationAssert.None(values, static v => SumOfSquares(v), static v => SumOfSquares(v));
        AllocationAssert.None(values, static v => SumOfSquares(v), static v => SumOfSquares(v), warmUpRuns: 2);

        var error = Assert.Throws<AllocationAssertException>(() => AllocationAssert.None(
            16, static n => GC.KeepAlive(new int[n]), static n => GC.KeepAlive(new int[n])));
        Assert.True(error.Bytes >= 16 * sizeof(int), $"reported {error.Bytes} bytes");
    }

    [Fact]
    public void At_Least_One_Warm_Up_Run_Is_Required()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AllocationAssert.None(static () => { }, static () => { }, warmUpRuns: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AllocationAssert.None(0, static _ => { }, static _ => { }, warmUpRuns: 0));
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
