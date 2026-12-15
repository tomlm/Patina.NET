using System;
using System.Runtime.InteropServices;

namespace Patina.Runtime.Native.Tests;

public unsafe class AllocatorTests
{
    [Fact]
    public void NativeHeap_Allocates_Zeroed_Aligned_Blocks_And_Frees_Them()
    {
        var heap = new NativeHeap();
        Assert.True(heap.FreesIndividually);
        foreach (var alignment in new nuint[] { 1, 8, 16, 64, 4096 })
        {
            var block = (byte*)heap.Allocate(100, alignment);
            Assert.True(block != null);
            Assert.Equal(0u, (nuint)block % alignment);
            Assert.All(new Span<byte>(block, 100).ToArray(), b => Assert.Equal(0, b));
            new Span<byte>(block, 100).Fill(0xAB);
            heap.Free(block);
        }

        heap.Free(null);
    }

    [Fact]
    public void NativeHeap_Zero_Byte_Allocation_Is_A_Valid_Block()
    {
        var heap = new NativeHeap();
        var a = heap.Allocate(0, 16);
        var b = heap.Allocate(0, 16);
        Assert.True(a != null && b != null && a != b);
        heap.Free(a);
        heap.Free(b);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(24)]
    public void Alignment_Must_Be_A_Power_Of_Two(int alignment)
    {
        Assert.Throws<ArgumentException>(() => { var heap = new NativeHeap(); heap.Allocate(8, (nuint)alignment); });
        Assert.Throws<ArgumentException>(() => { using var arena = new NativeArena(); arena.Allocate(8, (nuint)alignment); });
        Assert.Throws<ArgumentException>(() => { using var pool = new NativeArrayPool<long>(1); pool.Allocate(8, (nuint)alignment); });
    }

    [Fact]
    public void AlignOf_Matches_The_Runtime_Layout()
    {
        Assert.Equal(1u, NativeAllocator.AlignOf<byte>());
        Assert.Equal(2u, NativeAllocator.AlignOf<short>());
        Assert.Equal(4u, NativeAllocator.AlignOf<int>());
        Assert.Equal(8u, NativeAllocator.AlignOf<long>());
        Assert.Equal(4u, NativeAllocator.AlignOf<Point>());
        Assert.Equal((nuint)sizeof(nint), NativeAllocator.AlignOf<Mixed>());
    }

    [Fact]
    public void New_And_Drop_Through_NativeHeap()
    {
        var heap = new NativeHeap();
        var p = NativeAllocator.New<Point, NativeHeap>(ref heap);
        Assert.Equal(default, *p);
        p->X = 3;
        p->Y = 4;
        Assert.Equal(7, p->X + p->Y);
        NativeAllocator.Free(ref heap, p);
        NativeAllocator.Free(ref heap, (Point*)null);
    }

    [Fact]
    public void Arena_Through_The_Interface_Bumps_And_Ignores_Free()
    {
        // Not `using var`: a using local is read-only and can't be passed by ref.
        var arena = new NativeArena(chunkSize: 256);
        try
        {
            Assert.False(arena.FreesIndividually);

            var a = (byte*)UseAllocator(ref arena, 40, 16);
            var b = (byte*)UseAllocator(ref arena, 8, 64);
            Assert.Equal(0u, (nuint)a % 16);
            Assert.Equal(0u, (nuint)b % 64);
            Assert.True(b >= a + 40);

            var allocated = arena.Allocated;
            arena.Free(a); // a no-op: nothing is given back until Reset
            Assert.Equal(allocated, arena.Allocated);

            var x = NativeAllocator.New<long, NativeArena>(ref arena);
            *x = 42;
            NativeAllocator.Free(ref arena, x);
            Assert.Equal(42, *x); // still arena memory until Reset

            arena.Reset();
            Assert.Equal(0, arena.Allocated);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Arena_Honors_Large_Alignments_Across_Chunks()
    {
        using var arena = new NativeArena(chunkSize: 128);
        for (var i = 0; i < 20; i++)
        {
            var block = (byte*)arena.Allocate((nuint)(10 + i * 7), 256);
            Assert.Equal(0u, (nuint)block % 256);
            Assert.All(new Span<byte>(block, 10 + i * 7).ToArray(), v => Assert.Equal(0, v));
            new Span<byte>(block, 10 + i * 7).Fill(0xFF);
        }

        var page = (byte*)arena.Allocate(1000, 4096);
        Assert.Equal(0u, (nuint)page % 4096);
    }

    [Fact]
    public void Arena_Allocations_Are_Zeroed_After_Reset()
    {
        using var arena = new NativeArena(chunkSize: 256);
        var first = (byte*)arena.Allocate(64, 16);
        new Span<byte>(first, 64).Fill(0xEE);
        arena.Reset();
        var again = (byte*)arena.Allocate(64, 16);
        Assert.True(first == again);
        Assert.All(new Span<byte>(again, 64).ToArray(), v => Assert.Equal(0, v));
    }

    [Fact]
    public void Pool_Through_The_Interface_Hands_Out_Whole_Zeroed_Slots()
    {
        var pool = new NativeArrayPool<int>(capacity: 2, slotLength: 5);
        try
        {
            Assert.True(pool.FreesIndividually);
            Assert.Equal(32, pool.SlotBytes); // 5 * 4 bytes, rounded up to 16

            var a = (byte*)pool.Allocate(32, 16);
            new Span<byte>(a, 32).Fill(0xCC);
            Assert.Equal(1, pool.RentedCount());
            pool.Free(a);
            Assert.Equal(0, pool.RentedCount());

            var p = NativeAllocator.New<Point, NativeArrayPool<int>>(ref pool);
            Assert.True((byte*)p == a); // the same slot, zeroed again
            Assert.Equal(default, *p);
            Assert.All(new Span<byte>(p, 32).ToArray(), v => Assert.Equal(0, v));
            NativeAllocator.Free(ref pool, p);
            Assert.Equal(0, pool.RentedCount());
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void Pool_Rejects_Requests_That_Do_Not_Fit_A_Slot()
    {
        using var pool = new NativeArrayPool<int>(capacity: 2, slotLength: 4);
        Assert.Throws<ArgumentException>(() => pool.Allocate(17, 16));
        Assert.Throws<ArgumentException>(() => pool.Allocate(16, 32));
        Assert.Equal(0, pool.RentedCount());
    }

    [Fact]
    public void Pool_Free_Checks_The_Block_And_Catches_Double_Free()
    {
        using var pool = new NativeArrayPool<long>(capacity: 2, slotLength: 2);
        var a = (byte*)pool.Allocate(16, 8);
        Assert.Throws<ArgumentException>(() => pool.Free(a + 8));
        Assert.Throws<ArgumentException>(() => { long local = 0; pool.Free(&local); });
        pool.Free(a);
        Assert.Throws<InvalidOperationException>(() => pool.Free(a));
        pool.Free(null);
    }

    [Fact]
    public void Pool_Raw_Blocks_And_Leases_Share_Slots()
    {
        using var pool = new NativeArrayPool<int>(capacity: 2);
        var block = pool.Allocate(4, 4);
        using var lease = pool.New();
        Assert.Equal(2, pool.RentedCount());
        Assert.False(pool.TryNew(out _));
        Assert.Throws<InvalidOperationException>(() => pool.Allocate(4, 4));
        pool.Free(block);
        Assert.Equal(1, pool.RentedCount());
    }

    [Fact]
    public void Generic_Allocation_Makes_No_GC_Allocations()
    {
        var heap = new NativeHeap();
        var arena = new NativeArena(chunkSize: 4096);
        var pool = new NativeArrayPool<Point>(capacity: 4);
        try
        {
            Cycle(ref heap, ref arena, ref pool);

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                Cycle(ref heap, ref arena, ref pool);
            }

            Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        }
        finally
        {
            pool.Dispose();
            arena.Dispose();
        }

        static void Cycle(ref NativeHeap heap, ref NativeArena arena, ref NativeArrayPool<Point> pool)
        {
            Churn(ref heap);
            Churn(ref arena);
            Churn(ref pool);
            arena.Reset();
        }
    }

    // What the compiler emits for code generic over its allocator: specialized per struct, no boxing.
    private static void Churn<TAlloc>(ref TAlloc allocator)
        where TAlloc : INativeAllocator
    {
        var p = NativeAllocator.New<Point, TAlloc>(ref allocator);
        p->X = 1;
        var q = NativeAllocator.New<Point, TAlloc>(ref allocator);
        q->Y = p->X;
        NativeAllocator.Free(ref allocator, q);
        NativeAllocator.Free(ref allocator, p);
    }

    private static void* UseAllocator<TAlloc>(ref TAlloc allocator, nuint size, nuint alignment)
        where TAlloc : INativeAllocator
        => allocator.Allocate(size, alignment);

    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mixed
    {
        public byte B;
        public nint P;
    }
}
