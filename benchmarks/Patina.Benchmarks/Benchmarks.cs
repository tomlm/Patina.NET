using System;
using System.Buffers;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Patina.Runtime;

namespace Patina.Benchmarks;

/// <summary>Stackalloc-or-rent scratch space against <see cref="TempArray{T}"/>.</summary>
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
    public int TempArray()
    {
        using var buffer = new TempArray<byte>(Length);
        var span = buffer.Span;
        span.Fill(1);
        return span[^1];
    }
}

/// <summary>Rent/try/finally/return against <see cref="RentedArray{T}"/>, and against a plain allocation.</summary>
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
    public int RentedArray()
    {
        using var buffer = ArrayPool<byte>.Shared.New(Length);
        var span = buffer.Span;
        span.Fill(1);
        return span[^1];
    }
}
