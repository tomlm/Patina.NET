using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Patina.Runtime;

namespace Patina.Samples;

/// <summary>
/// [NoGC]: a zero-GC island. The hot path decodes UTF-8 into a rented array, measures every word, and logs a line, and
/// Patina proves at build time that none of it allocates on the GC heap: the rentals come from ArrayPool, and the log
/// line is formatted into a pooled buffer through a DefaultInterpolatedStringHandler overload, with no string. The rest
/// of the app (setup, Program) allocates as usual. Patina.Testing.Tests runs it under AllocationAssert.None. Compare
/// Original/WordStats.cs.
/// </summary>
internal static class WordStats
{
    [NoGC]
    public static int Count(ReadOnlySpan<byte> utf8, StatsLog log)
    {
        using var chars = ArrayPool<char>.Shared.New(utf8.Length);
        var text = chars.Span[..Encoding.UTF8.GetChars(utf8, chars.Span)];
        int count = 0, longest = 0, start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var boundary = i == text.Length || char.IsWhiteSpace(text[i]);
            if (!boundary && start < 0)
            {
                start = i;
            }
            else if (boundary && start >= 0)
            {
                count++;
                longest = Math.Max(longest, i - start);
                start = -1;
            }
        }

        log.Write($"{count} words, the longest {longest} characters");
        return count;
    }
}

/// <summary>
/// A fixed-size log a hot path writes to. Its buffer is allocated once, in setup; writing never allocates. Write($"...")
/// picks the DefaultInterpolatedStringHandler overload, which formats into a pooled buffer and hands over the text.
/// </summary>
internal sealed class StatsLog(int capacity)
{
    private readonly char[] _buffer = new char[capacity];
    private int _length;

    public ReadOnlySpan<char> Text => _buffer.AsSpan(0, _length);

    public void Clear() => _length = 0;

    [NoGC]
    public void Write(ReadOnlySpan<char> text)
    {
        var count = Math.Min(text.Length, _buffer.Length - _length);
        text[..count].CopyTo(_buffer.AsSpan(_length));
        _length += count;
    }

    [NoGC]
    public void Write(ref DefaultInterpolatedStringHandler text)
    {
        try
        {
            Write(text.Text);
        }
        finally
        {
            text.Clear();
        }
    }
}
