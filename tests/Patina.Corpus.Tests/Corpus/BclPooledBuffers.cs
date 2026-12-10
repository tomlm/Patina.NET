// Pooled-buffer idioms in the style of the BCL's own code: rent, grow, return in finally.
using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace Corpus.Bcl;

internal static class PooledBuffers
{
    public static int CountNewlines(Stream stream)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int count = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                count += buffer.AsSpan(0, read).Count((byte)'\n');
            }

            return count;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static string Decode(ReadOnlySpan<byte> utf8)
    {
        char[]? rented = null;
        Span<char> chars = utf8.Length <= 256
            ? stackalloc char[256]
            : (rented = ArrayPool<char>.Shared.Rent(utf8.Length));
        try
        {
            int written = Encoding.UTF8.GetChars(utf8, chars);
            return new string(chars.Slice(0, written));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    public static byte[] Grow(byte[] current, int used, int minimum)
    {
        byte[] next = ArrayPool<byte>.Shared.Rent(Math.Max(minimum, current.Length * 2));
        current.AsSpan(0, used).CopyTo(next);
        ArrayPool<byte>.Shared.Return(current);
        return next;
    }

    public static void CopyChunks(Stream source, Stream destination, int chunks)
    {
        var pool = ArrayPool<byte>.Shared;
        byte[] buffer = pool.Rent(4096);
        try
        {
            for (int i = 0; i < chunks; i++)
            {
                int read = source.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                destination.Write(buffer, 0, read);
            }
        }
        finally
        {
            pool.Return(buffer, clearArray: true);
        }
    }

    public static string ReadAllText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        return reader.ReadToEnd();
    }
}
