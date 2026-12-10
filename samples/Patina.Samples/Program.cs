using System;
using System.IO;

namespace Patina.Samples;

internal static class Program
{
    private static int Main(string[] args)
    {
        var path = args.Length > 0 ? args[0] : Path.GetTempFileName();
        using var tail = LogTail.Open(path, Console.Out);
        File.AppendAllText(path, "hello from Patina" + Environment.NewLine);
        var copied = tail.Pump();
        Console.WriteLine();
        Console.WriteLine($"copied {copied} bytes");
        return 0;
    }
}
