using System;
using System.Buffers;

namespace Patina.Runtime.Tests;

/// <summary>
/// <c>x.Move()</c> ([return: Moved]) on every owned struct: it hands out the value and leaves the variable
/// <c>default</c>, so a <c>using</c> disposes nothing on the moved path and releases the value on the kept path,
/// exactly once either way. Debug guards are on in this project, so a second return would throw.
/// </summary>
public partial class MoveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Using_Variable_Releases_Its_Buffer_Exactly_Once(bool move)
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(2);
        var kept = default(PooledArray<byte>);
        {
            using var buffer = PooledArray<byte>.Rent(16, pool);
            buffer[0] = 7;
            if (move)
            {
                kept = buffer.Move();
                Assert.False(buffer.IsAllocated);
            }

            Assert.Equal(1, Limits.Rented(pool));
        }

        Assert.Equal(move ? 1 : 0, Limits.Rented(pool));
        if (move)
        {
            Assert.Equal(7, kept[0]);
        }

        kept.Dispose();
        Assert.Equal(0, Limits.Rented(pool));
        kept.Dispose();                     // empty after its first Dispose: nothing to return twice
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_Rented_Buffer_Moves()
    {
        using var buffer = PooledArray<int>.Rent(4);
        buffer[3] = 42;
        using var moved = buffer.Move();
        Assert.False(buffer.IsAllocated);
        Assert.Equal(0, buffer.Length);
        Assert.Equal(42, moved[3]);
    }

    [Fact]
    public void A_PooledArray_Of_Disposables_Drops_Its_Elements_Once()
    {
        var drops = 0;
        {
            using var outer = PooledArray<Counter>.Allocate(2);
            outer[0] = new Counter(() => drops++);
            outer[1] = new Counter(() => drops++);
            using var moved = outer.Move();
        }

        Assert.Equal(2, drops);
    }

    [Fact]
    public void A_PooledList_Moves()
    {
        using var list = new PooledList<int>(4);
        list.Add(1);
        list.Add(2);
        list.Add(3);
        using var moved = list.Move();
        Assert.Equal(0, list.Count);
        Assert.Equal([1, 2, 3], moved.ToArray());
    }

    [Fact]
    public void A_TempArray_Moves()
    {
        using var buffer = new TempArray<int>(1000);   // rented, not inline
        buffer.Span[999] = 5;
        using var moved = buffer.Move();
        Assert.Equal(0, buffer.Length);
        Assert.Equal(5, moved.Span[999]);
    }

    [Fact]
    public void Arenas_And_Pools_Move()
    {
        using var arena = new Arena();
        arena.New<int>() = 3;
        using var movedArena = arena.Move();
        Assert.False(arena.IsAllocated);
        Assert.True(movedArena.IsAllocated);

        using var instances = new RecyclePool<Counter>();
        using var movedInstances = instances.Move();
        Assert.False(instances.IsAllocated);
        Assert.True(movedInstances.IsAllocated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Generated_Struct_Moves_And_Disposes_Once(bool move)
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(2);
        var kept = default(Frame);
        {
            using var frame = new Frame(PooledArray<byte>.Rent(8, pool));
            if (move)
            {
                kept = frame.Move();
            }
        }

        Assert.Equal(move ? 1 : 0, Limits.Rented(pool));
        kept.Dispose();
        kept.Dispose();                     // the generated Dispose cleared the field: no second return
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Owned]
    private partial struct Frame : IDisposable
    {
        [Owns] private PooledArray<byte> _data;

        public Frame([Owns] PooledArray<byte> data) => _data = data;
    }

    private sealed class Counter(Action? onDispose) : IDisposable, IRecyclable<Counter>
    {
        public Counter()
            : this(null)
        {
        }

        public object? Home { get; set; }

        public static Counter CreateBlank() => new();

        public void Dispose() => onDispose?.Invoke();
    }
}
