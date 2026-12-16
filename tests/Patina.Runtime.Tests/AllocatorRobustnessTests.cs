using System;
using System.Buffers;
using System.Collections.Generic;

namespace Patina.Runtime.Tests;

/// <summary>Managed allocators when things go wrong (#37): a throwing element, an array the pool never handed out.</summary>
public class AllocatorRobustnessTests
{
    private sealed class Element : IDisposable
    {
        private readonly List<string> _log;
        private readonly string _name;
        private readonly bool _throws;

        public Element(List<string> log, string name, bool throws = false)
        {
            _log = log;
            _name = name;
            _throws = throws;
        }

        public void Dispose()
        {
            _log.Add(_name);
            if (_throws)
            {
                throw new InvalidOperationException(_name);
            }
        }
    }

    [Fact]
    public void Every_Element_Is_Disposed_When_One_Throws_And_The_First_Exception_Comes_Out()
    {
        var log = new List<string>();
        var array = ArrayPool<Element>.Shared.New(4);
        array[0] = new Element(log, "a");
        array[1] = new Element(log, "b", throws: true);
        array[2] = new Element(log, "c", throws: true);
        array[3] = new Element(log, "d");

        var error = Assert.Throws<InvalidOperationException>(() => array.Dispose());
        Assert.Equal("b", error.Message);
        Assert.Equal(new[] { "a", "b", "c", "d" }, log);
    }

    [Fact]
    public void Returning_An_Array_The_Limited_Pool_Never_Handed_Out_Doesnt_Raise_Its_Limit()
    {
        var pool = ArrayPool<int>.Shared.WithLimit(1);
        var rented = pool.Rent(16);
        Assert.Equal(1, Limits.Rented(pool));

        pool.Return(new int[16]);               // not from this pool: goes to the inner pool, uncounted
        Assert.Equal(1, Limits.Rented(pool));
        Assert.False(pool.TryNew(16, out _));   // still at its limit

        pool.Return(rented);
        Assert.Equal(0, Limits.Rented(pool));
    }

    [Fact]
    public void The_Limit_Message_Names_The_Public_Method()
    {
        var pool = ArrayPool<byte>.Shared.WithLimit(1);
        var rented = pool.Rent(16);
        var error = Assert.Throws<InvalidOperationException>(() => pool.Rent(16));
        Assert.Contains("TryNew", error.Message);
        pool.Return(rented);
    }
}
