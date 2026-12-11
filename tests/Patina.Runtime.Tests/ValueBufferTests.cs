using System;

namespace Patina.Runtime.Tests;

public class ValueBufferTests
{
    [Fact]
    public void Inline_Capacity_Is_512_Bytes_Of_Elements_Without_References()
    {
        Assert.Equal(512, ValueBuffer<byte>.InlineCapacity);
        Assert.Equal(256, ValueBuffer<char>.InlineCapacity);
        Assert.Equal(64, ValueBuffer<long>.InlineCapacity);
        Assert.Equal(0, ValueBuffer<string>.InlineCapacity);
        Assert.Equal(0, ValueBuffer<(int, string)>.InlineCapacity);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(256)]
    public void Small_Buffers_Live_Inline(int length)
    {
        using var buffer = new ValueBuffer<char>(length);
        Assert.True(buffer.IsInline);
        Assert.Equal(length, buffer.Length);
        Assert.Equal(length, buffer.Span.Length);
    }

    [Theory]
    [InlineData(257)]
    [InlineData(100_000)]
    public void Large_Buffers_Are_Rented_With_Exactly_Length_Elements(int length)
    {
        using var buffer = new ValueBuffer<char>(length);
        Assert.False(buffer.IsInline);
        Assert.Equal(length, buffer.Span.Length);
    }

    [Fact]
    public void Types_With_References_Are_Always_Rented()
    {
        using var buffer = new ValueBuffer<string>(1);
        Assert.False(buffer.IsInline);
        buffer[0] = "x";
        Assert.Equal("x", buffer.Span[0]);
    }

    [Fact]
    public void Inline_Elements_Are_Aligned_And_Writable()
    {
        using var buffer = new ValueBuffer<long>(64);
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
        using var buffer = new ValueBuffer<int>(4);
        buffer.Span.Fill(7);
        Assert.Equal(new[] { 7, 7, 7, 7 }, buffer.Span.ToArray());
    }

    [Fact]
    public void Dispose_Empties_The_Buffer_And_Is_Idempotent_On_The_Same_Variable()
    {
        var buffer = new ValueBuffer<byte>(10_000);
        buffer.Dispose();
        Assert.Equal(0, buffer.Length);
        Assert.True(buffer.Span.IsEmpty);
        buffer.Dispose(); // the variable was emptied: nothing is returned twice
    }

    [Fact]
    public void Clear_On_Return_Clears_Inline_Storage()
    {
        var buffer = new ValueBuffer<int>(8, clearOnReturn: true);
        var span = buffer.Span;
        span.Fill(42);
        buffer.Dispose();
        Assert.All(span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void Without_Clear_On_Return_Inline_Storage_Is_Left_Alone()
    {
        var buffer = new ValueBuffer<int>(8);
        var span = buffer.Span;
        span.Fill(42);
        buffer.Dispose();
        Assert.All(span.ToArray(), value => Assert.Equal(42, value));
    }

    [Fact]
    public void Clear_On_Return_Clears_The_Rental()
    {
        var buffer = new ValueBuffer<int>(3001, clearOnReturn: true);
        var span = buffer.Span;
        span.Fill(42);
        buffer.Dispose();
        Assert.All(span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void Negative_Length_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new ValueBuffer<int>(-1));
}
