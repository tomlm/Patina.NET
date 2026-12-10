using System;
using System.IO;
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

        return 0;
    }
}
