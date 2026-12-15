using System;
using System.Buffers;
using System.Threading.Tasks;

namespace Patina.Runtime.Tests;

/// <summary>
/// <c>Own.Give(x)</c> hands out the value and leaves the variable <c>default</c> (null for a class), whatever the
/// variable is: a <c>using</c> local, an ordinary local, a parameter, a field. A <c>using</c> then disposes nothing on the
/// given path and releases the value on the kept path, exactly once either way. Debug guards are on in this project,
/// so a second return would throw. CI runs these in Debug and Release.
/// </summary>
public partial class GiveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Using_Struct_Releases_Its_Buffer_Exactly_Once(bool give)
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(2);
        var kept = default(RentedArray<byte>);
        {
            using var buffer = pool.New(16);
            buffer[0] = 7;
            if (give)
            {
                kept = Own.Give(buffer);
                Assert.False(buffer.IsAllocated);
            }

            Assert.Equal(1, Limits.Rented(pool));
        }

        Assert.Equal(give ? 1 : 0, Limits.Rented(pool));
        if (give)
        {
            Assert.Equal(7, kept[0]);
        }

        kept.Dispose();
        Assert.Equal(0, Limits.Rented(pool));
        kept.Dispose();                     // empty after its first Dispose: nothing to return twice
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_Rented_Buffer_Is_Given()
    {
        using var buffer = ArrayPool<int>.Shared.New(4);
        buffer[3] = 42;
        using var given = Own.Give(buffer);
        Assert.False(buffer.IsAllocated);
        Assert.Equal(0, buffer.Length);
        Assert.Equal(42, given[3]);
    }

    [Fact]
    public void A_RentedArray_Of_Disposables_Drops_Its_Elements_Once()
    {
        var drops = 0;
        {
            using var outer = ArrayPool<Counter>.Shared.New(2);
            outer[0] = new Counter(() => drops++);
            outer[1] = new Counter(() => drops++);
            using var given = Own.Give(outer);
        }

        Assert.Equal(2, drops);
    }

    [Fact]
    public void Arenas_And_Pools_Are_Given()
    {
        using var arena = new Arena();
        arena.New<int>() = 3;
        using var givenArena = Own.Give(arena);
        Assert.False(arena.IsAllocated);
        Assert.True(givenArena.IsAllocated);

        using var instances = new ObjectPool<Counter>();
        using var givenInstances = Own.Give(instances);
        Assert.False(instances.IsAllocated);
        Assert.True(givenInstances.IsAllocated);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Generated_Struct_Is_Given_And_Disposes_Once(bool give)
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(2);
        var kept = default(Frame);
        {
            using var frame = new Frame(pool.New(8));
            if (give)
            {
                kept = Own.Give(frame);
            }
        }

        Assert.Equal(give ? 1 : 0, Limits.Rented(pool));
        kept.Dispose();
        kept.Dispose();                     // the generated Dispose cleared the field: no second return
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Using_Class_Is_Disposed_Once_When_Kept_And_Never_When_Given(bool give)
    {
        var drops = 0;
        Counter? kept = null;
        {
            using var counter = new Counter(() => drops++);
            if (give)
            {
                kept = Own.Give(counter);
                Assert.Null(counter);
            }
        }

        Assert.Equal(give ? 0 : 1, drops);
        Assert.Equal(give, kept is not null);
        kept?.Dispose();
        Assert.Equal(1, drops);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_Ordinary_Local_Dropped_In_A_Finally(bool give)
    {
        var drops = 0;
        Counter? kept = null;
        var counter = new Counter(() => drops++);
        try
        {
            if (give)
            {
                kept = Own.Give(counter);
            }
        }
        finally
        {
            counter?.Dispose();
        }

        Assert.Equal(give ? 0 : 1, drops);
        kept?.Dispose();
        Assert.Equal(1, drops);
    }

    [Fact]
    public void A_Parameter_Is_Emptied()
    {
        var drops = 0;
        var kept = Pass(new Counter(() => drops++));
        Assert.Equal(0, drops);
        kept.Dispose();
        Assert.Equal(1, drops);

        static Counter Pass([Owns] Counter counter)
        {
            var given = Own.Give(counter);
            Assert.Null(counter);
            return given;
        }
    }

    [Fact]
    public void An_Owns_Field_Is_Emptied()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(2);
        using var holder = new Holder(pool.New(8));
        var taken = holder.Take();
        Assert.False(holder.HasBuffer);
        Assert.True(taken.IsAllocated);
        taken.Dispose();
        holder.Dispose();                   // the field is empty: nothing returned twice
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void A_Value_That_Is_Not_A_Variable_Is_Handed_On()
    {
        using var buffer = Own.Give(ArrayPool<int>.Shared.New(4));
        Assert.Equal(4, buffer.Length);
    }

    [Fact]
    public void A_Readonly_Field_Is_Cleared_Too()
    {
        var drops = 0;
        var holder = new ReadonlyHolder(new Counter(() => drops++));
        var taken = holder.Take();
        Assert.True(holder.IsEmpty);
        taken.Dispose();
        Assert.Equal(1, drops);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Local_In_An_Async_Method_Is_Given_Before_And_After_An_Await(bool beforeAwait)
    {
        var drops = 0;
        Counter? kept = null;
        {
            using var counter = new Counter(() => drops++);
            if (beforeAwait)
            {
                kept = Own.Give(counter);
            }

            await Task.Yield();
            if (!beforeAwait)
            {
                kept = Own.Give(counter);
            }

            Assert.Null(counter);
        }

        Assert.Equal(0, drops);
        kept!.Dispose();
        Assert.Equal(1, drops);
    }

    private sealed class Holder([Owns] RentedArray<byte> buffer) : IDisposable
    {
        [Owns] private RentedArray<byte> _buffer = buffer;

        public bool HasBuffer => _buffer.IsAllocated;

        public RentedArray<byte> Take() => Own.Give(_buffer);

        public void Dispose() => _buffer.Dispose();
    }

    private sealed class ReadonlyHolder([Owns] Counter counter)
    {
#pragma warning disable PAT048 // the surprise is the point of the test
        [Owns] private readonly Counter? _counter = counter;

        public bool IsEmpty => _counter is null;

        public Counter Take() => Own.Give(_counter)!;
#pragma warning restore PAT048
    }

    [Owned]
    private partial struct Frame : IDisposable
    {
        [Owns] private RentedArray<byte> _data;

        public Frame([Owns] RentedArray<byte> data) => _data = data;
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
