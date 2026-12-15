using System;
using System.Text;
using Patina.Runtime;

namespace Patina.Samples;

/// <summary>
/// The hot path with Patina.Runtime: decode UTF-8 into scratch space and collect the length of every word. Two 'using'
/// lines; stack-or-rent, growth and returns are the types' job, and Patina checks the rest. Allocates only the result
/// array. Compare Original/WordLengths.cs.
/// </summary>
internal static class WordLengths
{
    public static int[] Collect(ReadOnlySpan<byte> utf8)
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
