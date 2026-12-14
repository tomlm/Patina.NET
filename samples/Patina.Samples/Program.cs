using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Patina.Samples;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var path = args.Length > 0 ? args[0] : Path.GetTempFileName();
        using var tail = LogTail.Open(path, Console.Out);
        File.AppendAllText(path, "hello from Patina" + Environment.NewLine);
        var copied = tail.Pump();
        Console.WriteLine();
        Console.WriteLine($"copied {copied} bytes");

        await using (var capture = new CaptureSession(path + ".copy", Console.Out))
        {
            await using var source = File.OpenRead(path);
            Console.WriteLine($"captured {await capture.CaptureAsync(source)} bytes");
        }

        foreach (var text in new[] { "pooled buffers, checked", string.Join(' ', Enumerable.Repeat("ownership", 500)) })
        {
            var utf8 = Encoding.UTF8.GetBytes(text);
            var before = WordLengths.WithArrayPool(utf8);
            var after = WordLengths.WithPatinaRuntime(utf8);
            Console.WriteLine($"{before.Length} words; both versions agree: {before.AsSpan().SequenceEqual(after)}");
        }

        Console.WriteLine($"recycled trees: {RecycledTree.BuildTrees(depth: 6, rounds: 10)} nodes built from one arena");
        Console.WriteLine($"recycled box: the pool's object came back, constructed again: {RecycledTree.BoxTwice("patina")}");

        return 0;
    }
}
