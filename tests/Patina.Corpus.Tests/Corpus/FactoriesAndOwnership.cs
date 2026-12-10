// Ownership handed through factories, wrappers, try-patterns, and fields.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Patina;

namespace Corpus.Factories;

[Owned]
internal sealed class Session : IDisposable
{
    [Owns] private readonly Stream _stream;

    public Session([Owns] Stream stream)
    {
        _stream = stream;
    }

    public int Read() => _stream.ReadByte();

    public void Dispose() => _stream.Dispose();
}

internal static class Sessions
{
    public static Session Open(string path)
    {
        var stream = File.OpenRead(path);
        try
        {
            return new Session(Own.Move(stream));
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static FileStream CreateTemp(string directory)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(Path.Combine(directory, Path.GetRandomFileName()), FileMode.CreateNew);
            stream.WriteByte(0);
            var result = Own.Take(ref stream); // Patina: was 'var result = stream; stream = null;' (PAT010)
            return result;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    public static Stream OpenOrFallback(string path)
    {
        if (File.Exists(path))
        {
            return File.OpenRead(path);
        }

        var fallback = new FileStream(path + ".bak", FileMode.Open);
        return fallback;
    }

    public static int UseSession(string path)
    {
        using var session = Open(path);
        return session.Read();
    }

    public static bool TryOpen(string path, out Stream? stream)
    {
        try
        {
            stream = File.OpenRead(path);
            return true;
        }
        catch (IOException)
        {
            stream = null;
            return false;
        }
    }

    public static int ReadFirst(string path)
    {
        if (!TryOpen(path, out var stream) || stream is null)
        {
            return -1;
        }

        using (stream)
        {
            return stream.ReadByte();
        }
    }
}

internal sealed class Cache : IDisposable
{
    private readonly List<Stream> _streams = new();
    [Owns] private CancellationTokenSource _cts = new(); // Patina: [Owns] added (PAT005)
    [Owns] private Timer? _timer;                        // Patina: [Owns] added (PAT005)

    public void Add(string path)
    {
        var stream = File.OpenRead(path);
        Own.Escape(stream); // Patina: added; Dispose releases the list's streams (PAT005)
        _streams.Add(stream);
    }

    public void Restart()
    {
        var old = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
        old.Cancel();
        old.Dispose();
        _timer?.Dispose();
        _timer = new Timer(_ => { }, null, 1000, 1000);
    }

    public void Dispose()
    {
        foreach (var stream in _streams)
        {
            stream.Dispose();
        }

        _cts.Dispose();
        _timer?.Dispose();
    }
}
