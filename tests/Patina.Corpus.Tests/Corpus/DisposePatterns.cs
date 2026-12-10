// The standard dispose patterns: the Visual Studio Dispose(bool) template, DisposeAsync/DisposeAsyncCore,
// guarded Dispose, and an unannotated legacy class (which Patina does not judge).
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Patina;

namespace Corpus.Dispose;

[Owned]
public class Connection : IDisposable, IAsyncDisposable
{
    [Owns] private Stream? _stream;
    [Owns] private readonly SemaphoreSlim _gate = new(1);
    private bool disposedValue;

    public Connection([Owns] Stream stream)
    {
        _stream = stream;
    }

    public async Task WriteAsync(byte[] data)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _stream!.WriteAsync(data).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposedValue)
        {
            if (disposing)
            {
                _stream?.Dispose();
                _gate.Dispose();
            }

            disposedValue = true;
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        Dispose(disposing: false);
        GC.SuppressFinalize(this);
    }

    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (_stream is not null)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        _stream = null;
    }
}

public sealed class GuardedReader : IDisposable
{
    [Owns] private readonly StreamReader _reader;
    private int _disposed;

    public GuardedReader(string path)
    {
        _reader = new StreamReader(path);
    }

    public string? ReadLine() => _reader.ReadLine();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _reader.Dispose();
    }
}

public class LegacyResource : IDisposable
{
    private readonly FileStream _file;
    private readonly Timer _timer;
    private bool _disposed;

    public LegacyResource(string path)
    {
        _file = new FileStream(path, FileMode.OpenOrCreate);
        _timer = new Timer(_ => _file.Flush(), null, 1000, 1000);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _timer.Dispose();
            _file.Dispose();
        }

        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
