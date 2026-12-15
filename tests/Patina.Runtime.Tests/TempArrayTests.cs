using System;
using System.Buffers;

namespace Patina.Runtime.Tests;

public class TempArrayTests
{
    [Fact]
    public void Inline_Capacity_Is_512_Bytes_Of_Elements_Without_References()
    {
        Assert.Equal(512, TempArray<byte>.InlineCapacity);
        Assert.Equal(256, TempArray<char>.InlineCapacity);
        Assert.Equal(64, TempArray<long>.InlineCapacity);
        Assert.Equal(0, TempArray<string>.InlineCapacity);
        Assert.Equal(0, TempArray<(int, string)>.InlineCapacity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(256)]
    public void Small_Buffers_Live_Inline(int length)
    {
        using var buffer = new TempArray<char>(length);
        Assert.True(buffer.IsInline);
        Assert.Equal(length, buffer.Length);
        Assert.Equal(length, buffer.Span.Length);
    }

    [Theory]
    [InlineData(257)]
    [InlineData(100_000)]
    public void Large_Buffers_Are_Rented_With_Exactly_Length_Elements(int length)
    {
        using var buffer = new TempArray<char>(length);
        Assert.False(buffer.IsInline);
        Assert.Equal(length, buffer.Span.Length);
    }

    [Fact]
    public void Types_With_References_Are_Always_Rented()
    {
        using var buffer = new TempArray<string>(1);
        Assert.False(buffer.IsInline);
        buffer[0] = "x";
        Assert.Equal("x", buffer.Span[0]);
    }

    [Fact]
    public void Inline_Elements_Are_Aligned_And_Writable()
    {
        using var buffer = new TempArray<long>(64);
        for (var i = 0; i < buffer.Length; i++)
        {
            buffer[i] = long.MaxValue - i;
        }

        var sum = 0L;
        foreach (var value in buffer)
        {
            sum += value - long.MaxValue;
        }

        Assert.Equal(-(63 * 64 / 2), sum);
    }

    [Fact]
    public void Each_Span_Access_Sees_The_Same_Storage()
    {
        using var buffer = new TempArray<int>(4);
        buffer.Span.Fill(7);
        Assert.Equal(new[] { 7, 7, 7, 7 }, buffer.Span.ToArray());
    }

    [Fact]
    public void Dispose_Empties_The_Buffer_And_Is_Idempotent_On_The_Same_Variable()
    {
        var buffer = new TempArray<byte>(10_000);
        buffer.Dispose();
        Assert.Equal(0, buffer.Length);
        Assert.True(buffer.Span.IsEmpty);
        buffer.Dispose(); // the variable was emptied: nothing is returned twice
    }

    [Fact]
    public void Clear_On_Return_Clears_Inline_Storage()
    {
        var buffer = new TempArray<int>(8, clearOnReturn: true);
        var span = buffer.Span;
        span.Fill(42);
        buffer.Dispose();
        Assert.All(span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void Without_Clear_On_Return_Inline_Storage_Is_Left_Alone()
    {
        var buffer = new TempArray<int>(8);
        var span = buffer.Span;
        span.Fill(42);
        buffer.Dispose();
        Assert.All(span.ToArray(), value => Assert.Equal(42, value));
    }

    [Fact]
    public void Clear_On_Return_Clears_The_Rental()
    {
        var buffer = new TempArray<int>(3001, clearOnReturn: true);
        var span = buffer.Span;
        span.Fill(42);
        buffer.Dispose();
        Assert.All(span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void A_Rental_Comes_From_The_Given_Pool_And_Goes_Back_To_It()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(1);
        using (var small = new TempArray<byte>(16, pool))
        {
            Assert.True(small.IsInline);
            Assert.Equal(0, pool.RentedCount());   // inline: the pool isn't touched
        }

        using (var large = new TempArray<byte>(4096, pool))
        {
            Assert.False(large.IsInline);
            Assert.Equal(1, pool.RentedCount());
        }

        Assert.Equal(0, pool.RentedCount());
    }

    [Fact]
    public void Negative_Length_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new TempArray<int>(-1));
}
