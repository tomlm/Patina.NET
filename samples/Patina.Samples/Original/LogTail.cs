using System;
using System.Buffers;
using System.IO;

namespace Patina.Samples.Original;

/// <summary>
/// LogTail as C# is written today, without Patina: the same code, minus [Owned], [Owns] and Own.Move. It still works,
/// but nothing says the tail owns the stream and only borrows the writer, nothing checks that Dispose releases the
/// stream, and a caller that forgets 'using' on the result of Open leaks a file handle without a warning.
/// Compare Patina/LogTail.cs.
/// </summary>
public sealed class LogTail : IDisposable
{
    private readonly Stream _stream;     // ours to dispose (only this comment says so)
    private readonly TextWriter _output; // not ours to dispose (only this comment says so)

    public LogTail(Stream stream, TextWriter output)
    {
        _stream = stream;
        _output = output;
    }

    /// <summary>Factory: the caller must dispose the returned tail.</summary>
    public static LogTail Open(string path, TextWriter output)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(0, SeekOrigin.End);
        return new LogTail(stream, output);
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
