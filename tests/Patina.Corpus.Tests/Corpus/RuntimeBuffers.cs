// Patina.Runtime's pooled buffers used the way the docs recommend: scratch space, rentals across await, owned
// fields with generated Dispose, hand-offs to [Owns] parameters, and lists built from collection expressions.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Patina;
using Patina.Runtime;

namespace Corpus.Runtime;

internal static class Scratch
{
    public static string Hex(ReadOnlySpan<byte> bytes)
    {
        using var chars = new TempArray<char>(bytes.Length * 2);
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i].TryFormat(chars.Span.Slice(i * 2, 2), out _, "x2");
        }

        return new string(chars.Span);
    }

    public static bool TryParseAll(string csv, out int sum)
    {
        sum = 0;
        using var utf8 = new TempArray<byte>(Encoding.UTF8.GetMaxByteCount(csv.Length));
        int length = Encoding.UTF8.GetBytes(csv, utf8.Span);
        ReadOnlySpan<byte> rest = utf8.Span[..length];
        while (!rest.IsEmpty)
        {
            int comma = rest.IndexOf((byte)',');
            var field = comma < 0 ? rest : rest[..comma];
            if (!int.TryParse(field, out var value))
            {
                return false;
            }

            sum += value;
            rest = comma < 0 ? default : rest[(comma + 1)..];
        }

        return true;
    }

    public static int Checksum(Stream stream, bool secret)
    {
        var buffer = new TempArray<byte>(4096, clearOnReturn: secret);
        try
        {
            int read, sum = 0;
            while ((read = stream.Read(buffer.Span)) > 0)
            {
                foreach (var b in buffer.Span[..read])
                {
                    sum += b;
                }
            }

            return sum;
        }
        finally
        {
            buffer.Dispose();
        }
    }
}

internal static class Rentals
{
    public static async Task<long> CopyAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        using var buffer = ArrayPool<byte>.Shared.New(81920);
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.Memory, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.Memory[..read], cancellationToken).ConfigureAwait(false);
            total += read;
        }

        return total;
    }

    [return: Owned]
    public static RentedArray<byte> ReadChunk(Stream stream, int size)
    {
        var chunk = ArrayPool<byte>.Shared.New(size);
        try
        {
            stream.ReadExactly(chunk.Span);
        }
        catch
        {
            chunk.Dispose();
            throw;
        }

        return chunk;
    }
}

/// <summary>A producer hands chunks to a consumer that owns them from then on.</summary>
internal sealed class ChunkPipeline
{
    private readonly Channel<RentedArray<byte>> _channel = Channel.CreateUnbounded<RentedArray<byte>>();

    public void Produce(Stream stream, int size)
    {
        var chunk = Rentals.ReadChunk(stream, size);
        Enqueue(chunk);
    }

    private void Enqueue([Owns] RentedArray<byte> chunk)
    {
        if (!_channel.Writer.TryWrite(Own.Escape(chunk)))
        {
            throw new InvalidOperationException("closed");
        }
    }

    public async Task<int> ConsumeAsync()
    {
        int total = 0;
        await foreach (var chunk in _channel.Reader.ReadAllAsync())
        {
            using var owned = Own.Claim(chunk);
            total += owned.Length;
        }

        return total;
    }
}

[Owned]
internal sealed partial class LineReader : IDisposable
{
    [Owns] private RentedArray<char> _line;
    [Owns] private PooledList<int> _breaks;
    private readonly TextReader _reader;

    public LineReader(TextReader reader, int maxLine)
    {
        _reader = reader;
        _line = ArrayPool<char>.Shared.New(maxLine);
        _breaks = new PooledList<int>(16);
    }

    public int ReadBlock()
    {
        int read = _reader.ReadBlock(_line.Span);
        _breaks.Clear();
        for (int i = 0; i < read; i++)
        {
            if (_line.Span[i] == '\n')
            {
                _breaks.Add(i);
            }
        }

        return _breaks.Count;
    }
}

internal static class Lists
{
    public static int[] Evens(IEnumerable<int> source)
    {
        using PooledList<int> evens = [];
        foreach (var x in source)
        {
            if (x % 2 == 0)
            {
                evens.Add(x);
            }
        }

        return evens.ToArray();
    }

    public static int Total()
    {
        using PooledList<int> xs = [1, 2, 3];
        xs.AddRange([4, 5]);
        int sum = 0;
        foreach (var x in xs)
        {
            sum += x;
        }

        return sum;
    }

    public static int GrownByCallee(int n)
    {
        PooledList<int> xs = [];
        try
        {
            Collect(ref xs, n);
            return xs.Count;
        }
        finally
        {
            xs.Dispose();
        }
    }

    private static void Collect(ref PooledList<int> list, int n)
    {
        for (int i = 0; i < n; i++)
        {
            list.Add(i);
        }
    }

    public static void Consume([Owns] PooledList<string> names)
    {
        try
        {
            Console.WriteLine(string.Join(",", names.ToArray()));
        }
        finally
        {
            names.Dispose();
        }
    }

    public static void HandOff()
    {
        PooledList<string> names = ["a", "b"];
        Consume(names);
    }
}
