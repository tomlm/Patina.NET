using System;

namespace Patina.Runtime.Native.Tests;

public class NativeArrayPoolTests
{
    [Fact]
    public void A_Native_Array_Slices_Ranges_And_Enumerates_Like_A_Rented_Array()
    {
        using var pool = new NativeArrayPool<int>(capacity: 1, slotLength: 5);
        using var array = pool.NewZeroed();
        for (var i = 0; i < array.Length; i++)
        {
            array[i] = i * 10;
        }

        Assert.False(array.IsEmpty);
        Assert.Equal(new[] { 0, 10, 20, 30, 40 }, array.AsSpan().ToArray());
        Assert.Equal(new[] { 20, 30, 40 }, array.AsSpan(2).ToArray());
        Assert.Equal(new[] { 10, 20 }, array.AsSpan(1, 2).ToArray());
        Assert.Equal(new[] { 10, 20 }, array.Slice(1, 2).ToArray());
        Assert.Equal(new[] { 10, 20, 30 }, array[1..4].ToArray());
        Assert.Equal(new[] { 30, 40 }, array[^2..].ToArray());

        var total = 0;
        foreach (ref var value in array)
        {
            total += value;
            value++;
        }

        Assert.Equal(100, total);
        Assert.Equal(1, array[0]);
    }

    [Fact]
    public void A_Default_Or_Returned_Native_Array_Is_Empty()
    {
        Assert.True(default(NativeArray<int>).IsEmpty);
        Assert.Equal(0, default(NativeArray<int>).AsSpan().Length);

        using var pool = new NativeArrayPool<int>(capacity: 1, slotLength: 3);
        var array = pool.New();
        array.Dispose();
        Assert.True(array.IsEmpty);
        foreach (var _ in array)
        {
            Assert.Fail("a returned array has no elements");
        }
    }

    [Fact]
    public void NewZeroed_Hands_Out_Zeroed_Slots_Of_The_Slot_Length()
    {
        using var pool = new NativeArrayPool<int>(capacity: 2, slotLength: 8);
        using var lease = pool.NewZeroed();
        Assert.True(lease.IsAllocated);
        Assert.Equal(8, lease.Length);
        Assert.All(lease.Span.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(1, pool.RentedCount());
        Assert.Equal(1, (pool.Limit - pool.RentedCount()));
    }

    [Fact]
    public void NewZeroed_Clears_What_The_Last_Renter_Left_And_New_Does_Not()
    {
        using var pool = new NativeArrayPool<long>(capacity: 1, slotLength: 4);
        var first = pool.New();
        first.Span.Fill(7);
        first.Dispose();
        Assert.Equal(0, pool.RentedCount());

        // New hands the slot back as it is: the last renter's 7s, or the debug guards' poison.
        var second = pool.New();
        Assert.All(second.Span.ToArray(), value => Assert.NotEqual(0L, value));
        second.Dispose();

        using var third = pool.NewZeroed();
        Assert.All(third.Span.ToArray(), value => Assert.Equal(0L, value));
        Assert.False(pool.TryNewZeroed(out _));
    }

    [Fact]
    public void Single_Value_Pool_Exposes_Value_By_Reference()
    {
        using var pool = new NativeArrayPool<Point>(capacity: 4);
        using var lease = pool.New();
        lease.Value.X = 3;
        lease.Value.Y = 4;
        Assert.Equal(3, lease.Span[0].X);
        Assert.Equal(4, lease[0].Y);
    }

    [Fact]
    public void Slots_Do_Not_Overlap()
    {
        using var pool = new NativeArrayPool<byte>(capacity: 3, slotLength: 5);
        using var a = pool.New();
        using var b = pool.New();
        using var c = pool.New();
        a.Span.Fill(1);
        b.Span.Fill(2);
        c.Span.Fill(3);
        Assert.All(a.Span.ToArray(), value => Assert.Equal(1, value));
        Assert.All(b.Span.ToArray(), value => Assert.Equal(2, value));
        Assert.All(c.Span.ToArray(), value => Assert.Equal(3, value));
    }

    [Fact]
    public void Exhausted_Pool_Throws_From_New_And_Fails_TryNew()
    {
        using var pool = new NativeArrayPool<int>(capacity: 1);
        using var held = pool.New();
        Assert.False(pool.TryNew(out var none));
        Assert.False(none.IsAllocated);
        var ex = Assert.Throws<InvalidOperationException>(() => NewFrom(pool));
        Assert.Contains("limit of 1 arrays", ex.Message);
    }

    [Fact]
    public void Returning_A_Slot_Twice_Through_A_Copy_Throws()
    {
        using var pool = new NativeArrayPool<int>(capacity: 2);
        var lease = pool.New();
        var copy = lease;
        lease.Dispose();
        lease.Dispose(); // the same lease: a no-op
        Assert.Throws<InvalidOperationException>(() => copy.Dispose());
        Assert.Equal(0, pool.RentedCount());
    }

    [Fact]
    public void Default_And_Disposed_Pools_Report_Nothing_And_Refuse_New()
    {
        var pool = new NativeArrayPool<int>(capacity: 2);
        pool.Dispose();
        pool.Dispose();
        Assert.False(pool.IsAllocated);
        Assert.Equal(0, pool.Capacity);
        Assert.Throws<ObjectDisposedException>(() => pool.TryNew(out _));

        var lease = default(NativeArray<int>);
        Assert.False(lease.IsAllocated);
        Assert.True(lease.Span.IsEmpty);
        Assert.Throws<InvalidOperationException>(() => lease.Value);
        lease.Dispose();
    }

    [Fact]
    public void Invalid_Sizes_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeArrayPool<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeArrayPool<int>(1, slotLength: 0));
    }

    [Fact]
    public void Renting_And_Returning_Makes_No_GC_Allocations()
    {
        using var pool = new NativeArrayPool<int>(capacity: 16, slotLength: 64);
        Cycle(pool);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Cycle(pool);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        static void Cycle(NativeArrayPool<int> pool)
        {
            using var a = pool.New();
            using var b = pool.New();
            a.Span.Fill(1);
            b[3] = a[2];
        }
    }

    [Fact]
    public void NewZeroed_Lends_A_Zeroed_Prefix_Of_A_Slot()
    {
        var pool = new NativeArrayPool<int>(capacity: 1, slotLength: 8);
        try
        {
            var lease = pool.NewZeroed(3);
            Assert.Equal(3, lease.Length);
            Assert.All(lease.Span.ToArray(), x => Assert.Equal(0, x));
            lease.Span.Fill(7);
            Assert.Equal(1, pool.RentedCount());
            Assert.False(pool.TryNew(1, out _));
            Assert.Throws<InvalidOperationException>(() => pool.New(1));
            lease.Dispose();
            Assert.Equal(0, pool.RentedCount());
            Assert.Throws<ArgumentOutOfRangeException>(() => pool.New(9));
        }
        finally
        {
            pool.Dispose();
        }
    }

    private static NativeArray<int> NewFrom(NativeArrayPool<int> pool) => pool.New();

    private struct Point
    {
        public int X;
        public int Y;
    }
}
