// Memory-owner and segment idioms in the style of System.IO.Pipelines.
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Corpus.Pipelines;

internal sealed class Segment
{
    public Segment(IMemoryOwner<byte> owner)
    {
        Owner = owner;
    }

    public IMemoryOwner<byte> Owner { get; }

    public Segment? Next { get; set; }
}

internal sealed class SegmentReader
{
    private Segment? _head;
    private Segment? _tail;

    public async Task<long> FillAsync(Stream stream, CancellationToken cancellationToken)
    {
        long total = 0;
        while (true)
        {
            IMemoryOwner<byte> owner = MemoryPool<byte>.Shared.Rent(4096);
            int read;
            try
            {
                read = await stream.ReadAsync(owner.Memory, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                owner.Dispose();
                throw;
            }

            if (read == 0)
            {
                owner.Dispose();
                return total;
            }

            Append(new Segment(Patina.Own.Move(owner)));
            total += read;
        }
    }

    private void Append(Segment segment)
    {
        if (_tail is null)
        {
            _head = _tail = segment;
        }
        else
        {
            _tail.Next = segment;
            _tail = segment;
        }
    }

    public void Reset()
    {
        for (var segment = _head; segment is not null; segment = segment.Next)
        {
            segment.Owner.Dispose();
        }

        _head = _tail = null;
    }

    public static async Task<int> PeekAsync(Stream stream)
    {
        using IMemoryOwner<byte> owner = MemoryPool<byte>.Shared.Rent(1);
        int read = await stream.ReadAsync(owner.Memory.Slice(0, 1)).ConfigureAwait(false);
        return read == 0 ? -1 : owner.Memory.Span[0];
    }
}
