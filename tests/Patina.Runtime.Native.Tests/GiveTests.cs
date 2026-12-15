namespace Patina.Runtime.Native.Tests;

/// <summary><c>Own.Give(x)</c> on the native owned structs: the variable is left empty, and the value is released once.</summary>
public class GiveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Using_Lease_Returns_Its_Slot_Exactly_Once(bool move)
    {
        using var pool = new NativeArrayPool<int>(capacity: 2, slotLength: 8);
        var kept = default(NativeArray<int>);
        {
            using var lease = pool.New();
            if (move)
            {
                kept = Own.Give(lease);
                Assert.False(lease.IsAllocated);
            }
        }

        Assert.Equal(move ? 1 : 0, pool.RentedCount());
        kept.Dispose();
        Assert.Equal(0, pool.RentedCount());
        kept.Dispose();
        Assert.Equal(0, pool.RentedCount());
    }

    [Fact]
    public void Pools_And_Arenas_Are_Given()
    {
        using var pool = new NativeArrayPool<int>(capacity: 1, slotLength: 8);
        using var movedPool = Own.Give(pool);
        Assert.False(pool.IsAllocated);
        Assert.True(movedPool.IsAllocated);

        using var arena = new NativeArena();
        using var movedArena = Own.Give(arena);
        Assert.False(arena.IsAllocated);
        Assert.True(movedArena.IsAllocated);
    }
}
