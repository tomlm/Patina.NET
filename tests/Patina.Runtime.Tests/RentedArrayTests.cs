using System;
using System.Buffers;
using System.IO;
using System.Threading.Tasks;

namespace Patina.Runtime.Tests;

public class RentedArrayTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(1 << 20)]
    public void Has_Exactly_Length_Usable_Elements(int length)
    {
        using var buffer = ArrayPool<byte>.Shared.New(length);
        Assert.Equal(length, buffer.Length);
        Assert.Equal(length, buffer.Span.Length);
        Assert.Equal(length, buffer.Memory.Length);
        Assert.Equal(length, buffer.Segment.Count);
        Assert.True(buffer.Segment.Array!.Length >= length);
    }

    [Fact]
    public void Zero_Length_Rents_Nothing()
    {
        using var buffer = ArrayPool<int>.Shared.New(0);
        Assert.True(buffer.IsEmpty);
        Assert.True(buffer.Span.IsEmpty);
        Assert.Equal(0, buffer.Segment.Count);
    }

    [Fact]
    public void Default_Is_An_Empty_Buffer_That_Disposes_Safely()
    {
        var buffer = default(RentedArray<int>);
        Assert.True(buffer.IsEmpty);
        buffer.Dispose();
    }

    [Fact]
    public void Dispose_Empties_The_Buffer()
    {
        var buffer = ArrayPool<int>.Shared.New(10);
        buffer.Dispose();
        Assert.True(buffer.IsEmpty);
        Assert.True(buffer.Span.IsEmpty);
        buffer.Dispose(); // same variable: emptied, nothing returned twice
    }

    [Fact]
    public void Elements_Are_Writable_Through_Every_View()
    {
        using var buffer = ArrayPool<int>.Shared.New(3);
        buffer[0] = 1;
        buffer.Span[1] = 2;
        buffer.Memory.Span[2] = 3;
        var sum = 0;
        foreach (var value in buffer)
        {
            sum += value;
        }

        Assert.Equal(6, sum);
        Assert.Equal(new[] { 1, 2, 3 }, buffer.Segment.ToArray());
    }

    [Fact]
    public void Clear_On_Return_Clears_The_Used_Elements()
    {
        var buffer = ArrayPool<int>.Shared.New(3003, clearOnReturn: true);
        var array = buffer.Segment.Array!;
        buffer.Span.Fill(42);
        buffer.Dispose();
        Assert.All(array.AsSpan(0, 3003).ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void References_Are_Always_Cleared()
    {
        var buffer = ArrayPool<string>.Shared.New(3);
        var array = buffer.Segment.Array!;
        buffer.Span.Fill("x");
        buffer.Dispose();
        Assert.All(array.AsSpan(0, 3).ToArray(), value => Assert.Null(value));
    }

    [Fact]
    public async Task Crosses_Await()
    {
        using var buffer = ArrayPool<byte>.Shared.New(4);
        using var stream = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        var read = await stream.ReadAsync(buffer.Memory);
        Assert.Equal(4, read);
        Assert.Equal(10, buffer[0] + buffer[1] + buffer[2] + buffer[3]);
    }

    [Fact]
    public void An_Owning_Field_Is_Released_In_Place_By_Generated_Dispose()
    {
        var parser = new Parser(16);
        Assert.Equal(16, parser.Scratch.Length);
        parser.Dispose();
        Assert.True(parser.Scratch.IsEmpty); // the field itself was disposed, not a copy of it
    }
}

[Owned]
public sealed partial class Parser : IDisposable
{
    [Owns]
    private RentedArray<byte> _scratch;

    public Parser(int size) => _scratch = ArrayPool<byte>.Shared.New(size);

    public Span<byte> Scratch => _scratch.Span;
}

public class TakeTests
{
    private RentedArray<byte> _field = ArrayPool<byte>.Shared.New(8);

    [Fact]
    public void Own_Take_Moves_A_Struct_Out_Of_A_Field_And_Resets_It()
    {
        var taken = Own.Take(ref _field);
        Assert.Equal(8, taken.Length);
        Assert.True(_field.IsEmpty);
        taken.Dispose();
    }
}
