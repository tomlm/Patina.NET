using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Patina;

namespace Patina.Samples;

/// <summary>
/// Generated destruction: Patina writes Dispose and DisposeAsync from the [Owns] fields, releasing them
/// in reverse declaration order, exactly once. Compare Original/CaptureSession.cs, where both are written by hand.
/// </summary>
[Owned]
public sealed partial class CaptureSession : IDisposable, IAsyncDisposable
{
    [Owns] private readonly FileStream _output;
    [Owns] private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
    [Owns] private readonly CancellationTokenSource _stop = new();
    private readonly TextWriter _log; // borrowed: never disposed

    public CaptureSession(string path, TextWriter log)
    {
        _output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
        _log = log;
    }

    public CancellationToken Token => _stop.Token;

    public async Task<int> CaptureAsync(Stream source)
    {
        ThrowIfDisposed();
        int total = 0;
        int read;
        while ((read = await source.ReadAsync(_buffer.AsMemory(), _stop.Token).ConfigureAwait(false)) > 0)
        {
            await _output.WriteAsync(_buffer.AsMemory(0, read), _stop.Token).ConfigureAwait(false);
            total += read;
        }

        return total;
    }

    public partial void Dispose();

    public partial ValueTask DisposeAsync();

    partial void OnDisposing() => _log.WriteLine("capture session closing");
}
