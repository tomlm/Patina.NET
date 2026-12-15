using System;
using System.Buffers;
using System.Text;

namespace Patina.Samples.Original;

/// <summary>
/// A hot path as C# is written today, without Patina: decode UTF-8 into scratch space and collect the length of every
/// word, with the BCL's own idiom. Stackalloc-or-rent, a hand-grown pooled array, and returns in a finally: three
/// rentals to track and a growth step to get right, and nothing checks any of it. Allocates only the result array.
/// Compare Patina/WordLengths.cs.
/// </summary>
internal static class WordLengths
{
    private const int StackChars = 256;

    public static int[] Collect(ReadOnlySpan<byte> utf8)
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
                        lengths = larger;   // forget this line and the finally returns the old array twice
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
}
