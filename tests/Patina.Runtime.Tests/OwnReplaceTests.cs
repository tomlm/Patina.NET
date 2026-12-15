using System;
using System.Buffers;
using System.Collections.Generic;

namespace Patina.Runtime.Tests;

/// <summary><see cref="Own.Replace{T}"/>: assignment that disposes what it overwrites.</summary>
public class OwnReplaceTests
{
    [Fact]
    public void Replacing_Disposes_The_Old_Value_After_Storing_The_New_One()
    {
        var log = new List<string>();
        Probe? heldWhenDropped = null;
        Probe? slot = null;
        slot = new Probe(log, "a", () => heldWhenDropped = slot);
        var next = new Probe(log, "b", null);
        Own.Replace(ref slot, next);
        Assert.Same(next, slot);
        Assert.Same(next, heldWhenDropped);
        Assert.Equal(["drop a"], log);
    }

    [Fact]
    public void An_Empty_Slot_Drops_Nothing()
    {
        var log = new List<string>();
        Probe? slot = null;
        Own.Replace(ref slot, new Probe(log, "a", null));
        Assert.Empty(log);
        Own.Replace(ref slot, null);
        Assert.Null(slot);
        Assert.Equal(["drop a"], log);
    }

    [Fact]
    public void The_Slot_Holds_The_New_Value_Even_When_Disposing_The_Old_One_Throws()
    {
        var slot = new Throwing();
        var next = new Throwing();
        Assert.Throws<InvalidOperationException>(() => Own.Replace(ref slot, next));
        Assert.Same(next, slot);
    }

    [Fact]
    public void An_Owned_Struct_Is_Disposed_In_Place_And_A_Default_One_Drops_Nothing()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(2);
        var slot = default(PooledArray<int>);
        Own.Replace(ref slot, PooledArray<int>.Rent(1, pool));
        Assert.Equal(1, Limits.Rented(pool));
        Own.Replace(ref slot, PooledArray<int>.Rent(1, pool));
        Assert.Equal(1, Limits.Rented(pool)); // the first buffer went back
        Own.Replace(ref slot, default);
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void Array_Elements_Can_Be_Replaced()
    {
        var log = new List<string>();
        using var items = PooledArray<Probe>.Allocate(2);
        Own.Replace(ref items[0], new Probe(log, "a", null));
        Own.Replace(ref items[0], new Probe(log, "b", null));
        Assert.Equal(["drop a"], log);
    }

    private sealed class Probe(List<string> log, string name, Action? onDrop) : IDisposable
    {
        public void Dispose()
        {
            onDrop?.Invoke();
            log.Add("drop " + name);
        }
    }

    private sealed class Throwing : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("drop failed");
    }
}
