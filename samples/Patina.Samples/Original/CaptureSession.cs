using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Patina.Samples.Original;

/// <summary>
/// CaptureSession as C# is written today, without Patina: Dispose and DisposeAsync are written by hand. Each has to
/// release every owned field, in reverse declaration order, exactly once, with a flag guarding a second call, and
/// they must stay in step with each other and with the fields. Adding a field and forgetting one of the two methods
/// compiles fine. Compare Patina/CaptureSession.cs, where Patina writes both from the [Owns] fields.
/// </summary>
public sealed class CaptureSession : IDisposable, IAsyncDisposable
{
    private readonly FileStream _output;
    private byte[]? _buffer = ArrayPool<byte>.Shared.Rent(4096);
    private readonly CancellationTokenSource _stop = new();
    private readonly TextWriter _log; // not ours to dispose
    private bool _disposed;

    public CaptureSession(string path, TextWriter log)
    {
        _output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
        _log = log;
    }

    public CancellationToken Token => _stop.Token;

    public async Task<int> CaptureAsync(Stream source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var buffer = _buffer!;
        int total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), _stop.Token).ConfigureAwait(false)) > 0)
        {
            await _output.WriteAsync(buffer.AsMemory(0, read), _stop.Token).ConfigureAwait(false);
            total += read;
        }

        return total;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _log.WriteLine("capture session closing");
        _stop.Dispose();                                // reverse declaration order
        ReturnBuffer();
        _output.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _log.WriteLine("capture session closing");
        _stop.Dispose();                                // the same order as Dispose, kept in step by hand
        ReturnBuffer();
        await _output.DisposeAsync().ConfigureAwait(false);
    }

    private void ReturnBuffer()
    {
        if (_buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = null;                             // or a second Dispose returns it twice
        }
    }
}
