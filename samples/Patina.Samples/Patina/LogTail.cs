using System;
using System.Buffers;
using System.IO;
using Patina;

namespace Patina.Samples;

/// <summary>
/// An owner type: holds a stream it must release, and borrows a writer it must not. Patina checks both, and that
/// Dispose releases the stream. Compare Original/LogTail.cs.
/// </summary>
[Owned]
public sealed class LogTail : IDisposable
{
    [Owns] private readonly Stream _stream;
    private readonly TextWriter _output; // borrowed: not ours to dispose

    public LogTail([Owns] Stream stream, TextWriter output)
    {
        _stream = stream;
        _output = output;
    }

    /// <summary>Factory: the caller receives ownership of the returned tail.</summary>
    public static LogTail Open(string path, TextWriter output)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(0, SeekOrigin.End);
        return new LogTail(Own.Move(stream), output);
    }

    /// <summary>Copies any new bytes to the output, through a pooled buffer.</summary>
    public int Pump()
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int total = 0;
            int read;
            while ((read = _stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                _output.Write(System.Text.Encoding.UTF8.GetString(buffer, 0, read));
                total += read;
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose() => _stream.Dispose();
}
