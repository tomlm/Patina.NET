// Processes, sockets handed to background work, async streams, and native memory.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Patina;

namespace Corpus.Systems;

internal static class Processes
{
    public static async Task<string> RunAsync(string fileName, string arguments)
    {
        var info = new ProcessStartInfo(fileName, arguments) { RedirectStandardOutput = true };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("not started");
        string output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        return output;
    }

    public static int CurrentId()
    {
        using var self = Process.GetCurrentProcess();
        return self.Id;
    }
}

internal sealed class EchoServer
{
    public async Task RunAsync(int port, CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                Own.Escape(client); // Patina: added; the background handler disposes it (PAT005)
                _ = Task.Run(() => HandleAsync(client), cancellationToken);
            }
        }
        finally
        {
            listener.Stop();
            listener.Dispose();
        }
    }

    private static async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            await stream.CopyToAsync(stream).ConfigureAwait(false);
        }
    }
}

internal static class Lines
{
    public static async IAsyncEnumerable<string> ReadAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(path);
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            yield return line;
        }
    }

    public static IEnumerable<string> Read(string path)
    {
        using var reader = File.OpenText(path);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    public static async Task<int> CountAsync(string path)
    {
        int count = 0;
        await foreach (var _ in ReadAsync(path).ConfigureAwait(false))
        {
            count++;
        }

        return count;
    }
}

internal static unsafe class Native
{
    public static void WithUnicode(string text, Action<IntPtr> use)
    {
        IntPtr p = Marshal.StringToHGlobalUni(text);
        try
        {
            use(p);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    public static int SumGrowing(int count)
    {
        int capacity = 4;
        int* items = (int*)NativeMemory.Alloc((nuint)capacity, sizeof(int));
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (i == capacity)
                {
                    capacity *= 2;
                    items = (int*)NativeMemory.Realloc(items, (nuint)(capacity * sizeof(int)));
                }

                items[i] = i;
            }

            int sum = 0;
            for (int i = 0; i < count; i++)
            {
                sum += items[i];
            }

            return sum;
        }
        finally
        {
            NativeMemory.Free(items);
        }
    }
}
