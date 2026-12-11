using System;
using System.Buffers;
using System.Text;
using Patina.Runtime;

namespace Patina.Samples;

/// <summary>
/// A hot path written twice: decode UTF-8 into scratch space and collect the length of every word. The first
/// version is the BCL's own idiom (stackalloc-or-rent, a hand-grown pooled array, try/finally returns); the second
/// is the same work with Patina.Runtime. Both allocate only the result array.
/// </summary>
internal static class WordLengths
{
    private const int StackChars = 256;

    /// <summary>Before: raw ArrayPool. Three rentals to track, a growth step to get right, two returns in finally.</summary>
    public static int[] WithArrayPool(ReadOnlySpan<byte> utf8)
    {
        char[]? rentedChars = null;
        Span<char> chars = utf8.Length <= StackChars
            ? stackalloc char[StackChars]
            : (rentedChars = ArrayPool<char>.Shared.Rent(utf8.Length));
        int[] lengths = ArrayPool<int>.Shared.Rent(16);
        try
        {
            int written = Encoding.UTF8.GetChars(utf8, chars);
            int count = 0;
            int start = -1;
            for (int i = 0; i <= written; i++)
            {
                bool boundary = i == written || char.IsWhiteSpace(chars[i]);
                if (!boundary && start < 0)
                {
                    start = i;
                }
                else if (boundary && start >= 0)
                {
                    if (count == lengths.Length)
                    {
                        int[] larger = ArrayPool<int>.Shared.Rent(lengths.Length * 2);
                        lengths.AsSpan(0, count).CopyTo(larger);
                        ArrayPool<int>.Shared.Return(lengths);
                        lengths = Own.Move(larger); // Patina asks for the move to be explicit (PAT010)
                    }

                    lengths[count++] = i - start;
                    start = -1;
                }
            }

            return lengths.AsSpan(0, count).ToArray();
        }
        finally
        {
            ArrayPool<int>.Shared.Return(lengths);
            if (rentedChars is not null)
            {
                ArrayPool<char>.Shared.Return(rentedChars);
            }
        }
    }

    /// <summary>After: Patina.Runtime. Two 'using' lines; growth and returns are the types' job, and Patina checks the rest.</summary>
    public static int[] WithPatinaRuntime(ReadOnlySpan<byte> utf8)
    {
        using var chars = new ValueBuffer<char>(utf8.Length);   // inline up to 256 chars, rented above
        using var lengths = new PooledList<int>(16);
        int written = Encoding.UTF8.GetChars(utf8, chars.Span);
        Span<char> text = chars.Span[..written];
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool boundary = i == text.Length || char.IsWhiteSpace(text[i]);
            if (!boundary && start < 0)
            {
                start = i;
            }
            else if (boundary && start >= 0)
            {
                lengths.Add(i - start);
                start = -1;
            }
        }

        return lengths.ToArray();
    }
}
