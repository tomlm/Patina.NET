using System;
using System.Buffers;
using System.IO;
using Patina;
using Patina.Runtime;

namespace Patina.Samples;

/// <summary>
/// Frames from a pool, some moved into a queue and the rest dropped where they are. A frame is an owned struct whose
/// Dispose and clearing Move() are generated, so Pump keeps its 'using' and hands an urgent frame on with
/// frame.Move(): the variable is left empty and the using releases nothing on that path. No try/finally, no flag.
/// Patina rejects 'var copy = frame;' (PAT010), the copy that makes two structs return one buffer in plain C#.
/// Compare Original/Router.cs.
/// </summary>
[Owned]
public partial struct Frame : IDisposable
{
    [Owns] private PooledArray<byte> _data;   // goes back to the pool that served it when the frame is disposed

    public Frame([Owns] PooledArray<byte> data) => _data = data;

    public readonly Span<byte> Data => _data.AsSpan();

    public readonly int Priority => _data[0];
}

/// <summary>A FIFO that owns every frame moved into it. Disposing it disposes the frames still in it.</summary>
[Owned]
public sealed partial class FrameQueue : IDisposable
{
    [Owns] private PooledArray<Frame> _items;
    private int _head;
    private int _count;

    public FrameQueue(int capacity) => _items = PooledArray<Frame>.Allocate(capacity);

    public int Count => _count;

    public void Enqueue([Owns] Frame frame)
    {
        Own.Replace(ref _items[(_head + _count) % _items.Length], frame);
        _count++;
    }

    public Frame Dequeue()
    {
        var frame = _items[_head].Move();      // the slot is empty afterwards
        _head = (_head + 1) % _items.Length;
        _count--;
        return frame;
    }
}

/// <summary>
/// Frames rent from a pool limited to 8 arrays out at once. Disposing the router disposes the queue, whose frames return
/// their arrays to that pool.
/// </summary>
[Owned]
public sealed partial class Router : IDisposable
{
    public const int FrameSize = 16;

    private readonly ArrayPool<byte> _pool = ArrayPool<byte>.Shared.WithLimit(8);
    [Owns] private FrameQueue _urgent = new(capacity: 8);
    private int _logged;

    public int Urgent => _urgent.Count;

    public int Logged => _logged;

    /// <summary>Reads frames until the source ends. 'source' is borrowed: Pump doesn't dispose it.</summary>
    public void Pump(Stream source, int threshold)
    {
        while (true)
        {
            using var frame = new Frame(PooledArray<byte>.Rent(FrameSize, _pool));
            if (source.Read(frame.Data) == 0)
            {
                break;
            }

            if (frame.Priority >= threshold)
            {
                _urgent.Enqueue(frame.Move());  // the queue owns it now; 'frame' is empty, so the using releases nothing
                continue;
            }

            _logged += CountAtLeast(frame.Data, threshold);
        }                                       // the using returns every frame that wasn't moved
    }

    /// <summary>Handles the urgent frames; each is disposed after its turn, returning its buffer.</summary>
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
}

internal static class RouterSample
{
    public static void Run(TextWriter output)
    {
        using var router = new Router();
        using var source = new MemoryStream(Input());
        router.Pump(source, threshold: 5);
        output.WriteLine($"router: urgent {router.Urgent}, logged bytes {router.Logged}");
        output.WriteLine($"router: drained urgent priorities {router.DrainUrgent()}, urgent left {router.Urgent}");
    }

    /// <summary>Five frames with priorities 1, 9, 3, 7 and 5: three are urgent at threshold 5.</summary>
    public static byte[] Input()
    {
        var input = new byte[Router.FrameSize * 5];
        byte[] priorities = [1, 9, 3, 7, 5];
        for (var i = 0; i < priorities.Length; i++)
        {
            input[i * Router.FrameSize] = priorities[i];
        }

        return input;
    }
}
