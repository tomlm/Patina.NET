using System;
using System.Buffers;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Patina.Runtime;

namespace Patina.Benchmarks;

/// <summary>Stackalloc-or-rent scratch space against <see cref="ValueBuffer{T}"/>.</summary>
[MemoryDiagnoser]
public class ScratchBenchmarks
{
    [Params(64, 4096)]
    public int Length { get; set; }

    [Benchmark(Baseline = true)]
    public int StackallocOrRent()
    {
        byte[]? rented = null;
        Span<byte> span = Length <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(Length));
        try
        {
            span = span[..Length];
            span.Fill(1);
            return span[^1];
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    [Benchmark]
    public int ValueBuffer()
    {
        using var buffer = new ValueBuffer<byte>(Length);
        var span = buffer.Span;
        span.Fill(1);
        return span[^1];
    }
}

/// <summary>Rent/try/finally/return against <see cref="PooledBuffer{T}"/>, and against a plain allocation.</summary>
[MemoryDiagnoser]
public class RentalBenchmarks
{
    [Params(4096, 81920)]
    public int Length { get; set; }

    [Benchmark]
    public int NewArray()
    {
        var array = new byte[Length];
        array.AsSpan().Fill(1);
        return array[^1];
    }

    [Benchmark(Baseline = true)]
    public int RentTryFinallyReturn()
    {
        byte[] array = ArrayPool<byte>.Shared.Rent(Length);
        try
        {
            var span = array.AsSpan(0, Length);
            span.Fill(1);
            return span[^1];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    [Benchmark]
    public int PooledBuffer()
    {
        using var buffer = new PooledBuffer<byte>(Length);
        var span = buffer.Span;
        span.Fill(1);
        return span[^1];
    }
}

/// <summary>Collecting an unknown number of items: List, a hand-grown rented array, and <see cref="PooledList{T}"/>.</summary>
[MemoryDiagnoser]
public class ListBenchmarks
{
    [Params(16, 1000)]
    public int Count { get; set; }

    [Benchmark]
    public int List()
    {
        var list = new List<int>();
        for (var i = 0; i < Count; i++)
        {
            list.Add(i);
        }

        return list[^1];
    }

    [Benchmark(Baseline = true)]
    public int HandGrownRental()
    {
        int[] items = ArrayPool<int>.Shared.Rent(4);
        try
        {
            var count = 0;
            for (var i = 0; i < Count; i++)
            {
                if (count == items.Length)
                {
                    int[] larger = ArrayPool<int>.Shared.Rent(items.Length * 2);
                    items.AsSpan(0, count).CopyTo(larger);
                    ArrayPool<int>.Shared.Return(items);
                    items = Own.Move(larger);
                }

                items[count++] = i;
            }

            return items[count - 1];
        }
        finally
        {
            ArrayPool<int>.Shared.Return(items);
        }
    }

    [Benchmark]
    public int PooledList()
    {
        using var list = new PooledList<int>();
        for (var i = 0; i < Count; i++)
        {
            list.Add(i);
        }

        return list[^1];
    }
}
