using System;
using System.Linq;

namespace Patina.Runtime.Tests;

public class PooledListTests
{
    [Fact]
    public void Collection_Expressions_Build_A_List()
    {
        using PooledList<int> xs = [1, 2, 3];
        Assert.Equal(3, xs.Count);
        Assert.Equal(new[] { 1, 2, 3 }, xs.ToArray());
    }

    [Fact]
    public void Empty_Collection_Expression_Rents_Nothing()
    {
        using PooledList<int> xs = [];
        Assert.Equal(0, xs.Count);
        Assert.Equal(0, xs.Capacity);
    }

    [Fact]
    public void Spreads_Work()
    {
        int[] tail = [4, 5];
        using PooledList<int> xs = [1, .. tail, 6];
        Assert.Equal(new[] { 1, 4, 5, 6 }, xs.ToArray());
    }

    [Fact]
    public void Add_Grows_And_Keeps_Every_Element()
    {
        using var xs = new PooledList<int>();
        for (var i = 0; i < 10_000; i++)
        {
            xs.Add(i);
        }

        Assert.Equal(10_000, xs.Count);
        Assert.True(xs.Capacity >= 10_000);
        Assert.Equal(Enumerable.Range(0, 10_000), xs.ToArray());
    }

    [Fact]
    public void Growth_Returns_The_Old_Array_Cleared_When_Asked()
    {
        var xs = new PooledList<string>(4);
        while (xs.Count < xs.Capacity) // the pool may hand out more than 4
        {
            xs.Add("x" + xs.Count);
        }

        var before = xs.Span.ToArray();
        ref var first = ref xs[0];
        xs.Add("e"); // grows: the old array goes back to the pool, cleared because string is a reference
        Assert.Null(first);
        Assert.Equal(before.Append("e"), xs.ToArray());
        xs.Dispose();
    }

    [Fact]
    public void Growth_Leaves_Unmanaged_Elements_Unless_Clear_On_Return()
    {
        var kept = new PooledList<int>(4);
        var cleared = new PooledList<int>(4, clearOnReturn: true);
        while (kept.Count < kept.Capacity)
        {
            kept.Add(kept.Count + 1);
        }

        while (cleared.Count < cleared.Capacity)
        {
            cleared.Add(cleared.Count + 1);
        }

        ref var keptFirst = ref kept[0];
        ref var clearedFirst = ref cleared[0];
        kept.Add(5);
        cleared.Add(5);
        Assert.Equal(1, keptFirst);
        Assert.Equal(0, clearedFirst);
        kept.Dispose();
        cleared.Dispose();
    }

    [Fact]
    public void AddRange_RemoveAt_Clear()
    {
        using var xs = new PooledList<int>();
        xs.AddRange([1, 2, 3, 4]);
        xs.RemoveAt(1);
        Assert.Equal(new[] { 1, 3, 4 }, xs.ToArray());
        var capacity = xs.Capacity;
        xs.Clear();
        Assert.Equal(0, xs.Count);
        Assert.Equal(capacity, xs.Capacity);
    }

    [Fact]
    public void Indexer_Is_Bounds_Checked_Against_Count()
    {
        using var xs = new PooledList<int>(16);
        xs.Add(1);
        xs[0] = 2;
        Assert.Equal(2, xs[0]);
        try
        {
            _ = xs[1];
            Assert.Fail("expected an exception");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }

    [Fact]
    public void Dispose_Empties_The_List()
    {
        PooledList<int> xs = [1, 2];
        xs.Dispose();
        Assert.Equal(0, xs.Count);
        Assert.Equal(0, xs.Capacity);
        xs.Dispose();
    }

    [Fact]
    public void Passed_By_Ref_A_Callee_Can_Grow_It()
    {
        PooledList<int> xs = [];
        try
        {
            Fill(ref xs, 100);
            Assert.Equal(100, xs.Count);
        }
        finally
        {
            xs.Dispose();
        }

        static void Fill(ref PooledList<int> list, int n)
        {
            for (var i = 0; i < n; i++)
            {
                list.Add(i);
            }
        }
    }
}
