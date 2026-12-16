using System;
using System.Text;

namespace Patina.Samples.Original;

/// <summary>
/// The same hot path as C# is written today: decode into a new string, split it, and log an interpolated string. Every
/// call allocates the text, an array of words, a string per word, and the log line, and nothing says so. Compare
/// Patina/WordStats.cs.
/// </summary>
internal static class WordStats
{
    public static int Count(byte[] utf8, StringBuilder log)
    {
        var words = Encoding.UTF8.GetString(utf8).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var longest = 0;
        foreach (var word in words)
        {
            longest = Math.Max(longest, word.Length);
        }

        log.Append($"{words.Length} words, the longest {longest} characters");
        return words.Length;
    }
}
