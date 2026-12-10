// Idiomatic span and memory code over pooled and native buffers: views used while their owner is alive.
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Corpus.Spans;

internal static class Readers
{
    public static async Task<int> ReadIntoRentedAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            Memory<byte> memory = buffer.AsMemory(0, 4096);
            int read = await stream.ReadAsync(memory, cancellationToken).ConfigureAwait(false);
            return memory.Span.Slice(0, read).IndexOf((byte)'\n');
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static string Decode(ReadOnlySpan<byte> utf8)
    {
        byte[]? rented = null;
        Span<byte> scratch = utf8.Length <= 128 ? stackalloc byte[128] : (rented = ArrayPool<byte>.Shared.Rent(utf8.Length));
        try
        {
            utf8.CopyTo(scratch);
            return Encoding.UTF8.GetString(scratch.Slice(0, utf8.Length));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public static void Write(IBufferWriter<byte> writer, string text)
    {
        Span<byte> span = writer.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length));
        int written = Encoding.UTF8.GetBytes(text, span);
        writer.Advance(written);
    }

    public static int Sum(int count)
    {
        using IMemoryOwner<int> owner = MemoryPool<int>.Shared.Rent(count);
        Span<int> values = owner.Memory.Span.Slice(0, count);
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = i;
        }

        int sum = 0;
        foreach (var value in values)
        {
            sum += value;
        }

        return sum;
    }

    public static unsafe long NativeChecksum(int length)
    {
        byte* block = (byte*)NativeMemory.AllocZeroed((nuint)length);
        try
        {
            var span = new Span<byte>(block, length);
            span.Fill(7);
            long total = 0;
            foreach (var b in span)
            {
                total += b;
            }

            return total;
        }
        finally
        {
            NativeMemory.Free(block);
        }
    }
}

/// <summary>An owner that hands out views of what it owns, for as long as it lives.</summary>
internal sealed class Frame : IDisposable
{
    private readonly IMemoryOwner<byte> _owner;

    public Frame(int size) => _owner = MemoryPool<byte>.Shared.Rent(size);

    public Memory<byte> Payload => _owner.Memory;

    public void Dispose() => _owner.Dispose();
}
