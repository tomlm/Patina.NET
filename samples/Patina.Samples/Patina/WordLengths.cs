using System;
using System.Buffers;
using System.Text;
using Patina.Runtime;

namespace Patina.Samples;

/// <summary>
/// The hot path with Patina.Runtime: decode UTF-8 into a rented array and collect the length of every word. Two 'using'
/// lines; the returns are the types' job, and Patina checks the rest. The lengths array is rented at
/// its worst case (a word every other character), so nothing grows. Allocates only the result array. Compare
/// Original/WordLengths.cs.
/// </summary>
internal static class WordLengths
{
    public static int[] Collect(ReadOnlySpan<byte> utf8)
    {
        using var chars = ArrayPool<char>.Shared.New(utf8.Length);   // exactly utf8.Length chars
        int written = Encoding.UTF8.GetChars(utf8, chars.Span);
        using var lengths = ArrayPool<int>.Shared.New(written / 2 + 1);   // at most one word per two characters
        int count = 0;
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
                lengths[count++] = i - start;
                start = -1;
            }
        }

        return lengths.Span[..count].ToArray();
    }
}
