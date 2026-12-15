using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Patina.Samples;

/// <summary>
/// Runs every sample twice: as C# is written today (Original/, no Patina) and with Patina (Patina/). Both print the
/// same lines; the difference is the code. Original carries its correctness in bookkeeping nothing checks; the Patina
/// version states ownership with attributes and 'using', and Patina checks it.
/// </summary>
internal static class Program
{
    private static readonly string[] Texts = ["pooled buffers, checked", string.Join(' ', Enumerable.Repeat("ownership", 500))];

    private static async Task<int> Main(string[] args)
    {
        var path = args.Length > 0 ? args[0] : Path.GetTempFileName();

        using var today = new StringWriter();
        await RunOriginal(path + ".original", today);
        using var patina = new StringWriter();
        await RunPatina(path + ".patina", patina);

        Console.WriteLine("== C# today (Original/)");
        Console.Write(today);
        Console.WriteLine("== C# with Patina (Patina/)");
        Console.Write(patina);
        var same = today.ToString() == patina.ToString();
        Console.WriteLine($"both versions print the same: {same}");
        return same ? 0 : 1;
    }

    private static async Task RunOriginal(string path, TextWriter output)
    {
        File.WriteAllText(path, "");
        using (var tail = Original.LogTail.Open(path, output))
        {
            File.AppendAllText(path, "hello from Patina" + Environment.NewLine);
            var copied = tail.Pump();
            output.WriteLine();
            output.WriteLine($"copied {copied} bytes");
        }

        await using (var capture = new Original.CaptureSession(path + ".copy", output))
        {
            await using var source = File.OpenRead(path);
            output.WriteLine($"captured {await capture.CaptureAsync(source)} bytes");
        }

        foreach (var text in Texts)
        {
            output.WriteLine($"{Original.WordLengths.Collect(Encoding.UTF8.GetBytes(text)).Length} words");
        }

        foreach (var text in Texts)
        {
            var log = new StringBuilder();
            Original.WordStats.Count(Encoding.UTF8.GetBytes(text), log);
            output.WriteLine($"word stats: {log}");
        }

        output.WriteLine($"recycled trees: {Original.RecycledTree.BuildTrees(depth: 6, rounds: 10)} nodes built from one allocator");
        output.WriteLine($"recycled box: the pool's object came back, constructed again: {Original.RecycledTree.BoxTwice("patina")}");
        Original.RouterSample.Run(output);
        Original.Particles.Run(output);
    }

    private static async Task RunPatina(string path, TextWriter output)
    {
        File.WriteAllText(path, "");
        using (var tail = LogTail.Open(path, output))
        {
            File.AppendAllText(path, "hello from Patina" + Environment.NewLine);
            var copied = tail.Pump();
            output.WriteLine();
            output.WriteLine($"copied {copied} bytes");
        }

        await using (var capture = new CaptureSession(path + ".copy", output))
        {
            await using var source = File.OpenRead(path);
            output.WriteLine($"captured {await capture.CaptureAsync(source)} bytes");
        }

        foreach (var text in Texts)
        {
            output.WriteLine($"{WordLengths.Collect(Encoding.UTF8.GetBytes(text)).Length} words");
        }

        var statsLog = new StatsLog(capacity: 128);
        foreach (var text in Texts)
        {
            statsLog.Clear();
            WordStats.Count(Encoding.UTF8.GetBytes(text), statsLog);
            output.WriteLine($"word stats: {statsLog.Text}");
        }

        output.WriteLine($"recycled trees: {RecycledTree.BuildTrees(depth: 6, rounds: 10)} nodes built from one allocator");
        output.WriteLine($"recycled box: the pool's object came back, constructed again: {RecycledTree.BoxTwice("patina")}");
        RouterSample.Run(output);
        Particles.Run(output);
    }
}
