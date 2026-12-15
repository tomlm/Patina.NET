using System;
using System.Buffers;
using System.IO;

namespace Patina.Samples.Original;

/// <summary>
/// Router as C# is written today, without Patina: a frame rents its buffer from ArrayPool and returns it in Dispose.
/// Nothing stops 'var copy = frame;', after which two frames return one array. Pump can't use 'using' for a frame it
/// may hand to the queue, so it tracks a 'moved' flag and returns the buffer in a finally on the paths that kept it.
/// Forget the flag and the queue holds a returned buffer; set it on the wrong path and the buffer leaks.
/// Compare Patina/Router.cs.
/// </summary>
public struct Frame : IDisposable
{
    private byte[]? _data;
    private readonly int _length;

    public Frame(int length)
    {
        _data = ArrayPool<byte>.Shared.Rent(length);
        _length = length;
        Array.Clear(_data, 0, length);
    }

    public readonly Span<byte> Data => _data.AsSpan(0, _length);

    public readonly int Priority => _data![0];

    public void Dispose()
    {
        if (_data is { } data)
        {
            _data = null;
            ArrayPool<byte>.Shared.Return(data);
        }
    }
}

/// <summary>A FIFO of frames; whoever dequeues a frame has to dispose it, and Dispose disposes the rest.</summary>
public sealed class FrameQueue : IDisposable
{
    private readonly Frame[] _items;
    private int _head;
    private int _count;

    public FrameQueue(int capacity) => _items = new Frame[capacity];

    public int Count => _count;

    public void Enqueue(Frame frame)
    {
        _items[(_head + _count) % _items.Length] = frame;
        _count++;
    }

    public Frame Dequeue()
    {
        var frame = _items[_head];
        _items[_head] = default;   // forget this and Dispose returns the frame's buffer a second time
        _head = (_head + 1) % _items.Length;
        _count--;
        return frame;
    }

    public void Dispose()
    {
        for (var i = 0; i < _items.Length; i++)
        {
            _items[i].Dispose();
        }
    }
}

public sealed class Router : IDisposable
{
    public const int FrameSize = 16;

    private readonly FrameQueue _urgent = new(capacity: 8);
    private int _logged;

    public int Urgent => _urgent.Count;

    public int Logged => _logged;

    public void Pump(Stream source, int threshold)
    {
        while (true)
        {
            var frame = new Frame(FrameSize);
            var moved = false;
            try
            {
                if (source.Read(frame.Data) == 0)
                {
                    break;
                }

                if (frame.Priority >= threshold)
                {
                    _urgent.Enqueue(frame);
                    moved = true;           // the queue owns it now: the finally must not return its buffer
                    continue;
                }

                _logged += CountAtLeast(frame.Data, threshold);
            }
            finally
            {
                if (!moved)
                {
                    frame.Dispose();
                }
            }
        }
    }

    public int DrainUrgent()
    {
        var total = 0;
        while (_urgent.Count > 0)
        {
            using var frame = _urgent.Dequeue();
            total += frame.Priority;
        }

        return total;
    }

    private static int CountAtLeast(ReadOnlySpan<byte> data, int threshold)
    {
        var count = 0;
        foreach (var b in data)
        {
            if (b >= threshold)
            {
                count++;
            }
        }

        return count;
    }

    public void Dispose() => _urgent.Dispose();
}

internal static class RouterSample
{
    public static void Run(TextWriter output)
    {
        using var router = new Router();
        using var source = new MemoryStream(Patina.Samples.RouterSample.Input());
        router.Pump(source, threshold: 5);
        output.WriteLine($"router: urgent {router.Urgent}, logged bytes {router.Logged}");
        output.WriteLine($"router: drained urgent priorities {router.DrainUrgent()}, urgent left {router.Urgent}");
    }
}
