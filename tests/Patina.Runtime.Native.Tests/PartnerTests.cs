using System;
using System.Buffers;
using Patina.Runtime;
using Patina.Runtime.Native;

namespace Patina.Runtime.Native.Tests;

/// <summary>
/// Each native type behaves like its managed partner: the same tests, run over both. <c>NativeArrayPool&lt;T&gt;</c> like
/// <c>ArrayPool&lt;T&gt;</c> with Patina's extensions, and <see cref="NativeArena"/> like <see cref="Arena"/> (through
/// <see cref="IArena"/>).
/// </summary>
public class PartnerTests
{
    /// <summary>What the pool tests need: New, TryNew and RentedCount on a pool limited to two arrays of 8 ints.</summary>
    public interface IPoolUnderTest : IDisposable
    {
        IDisposable New(int length, out int actualLength);

        bool TryNew(int length, out IDisposable? array);

        int RentedCount();
    }

    private sealed class Managed : IPoolUnderTest
    {
        private readonly ArrayPool<int> _pool = ArrayPool<int>.Shared.WithLimit(2);

        public IDisposable New(int length, out int actualLength)
        {
            var array = _pool.New(length);
            actualLength = array.Length;
            return array;
        }

        public bool TryNew(int length, out IDisposable? array)
        {
            var ok = _pool.TryNew(length, out var rented);
            array = ok ? rented : null;
            return ok;
        }

        public int RentedCount() => _pool.RentedCount();

        public void Dispose()
        {
        }
    }

    private sealed class Native : IPoolUnderTest
    {
        private NativeArrayPool<int> _pool = new NativeArrayPool<int>(capacity: 4, slotLength: 8).WithLimit(2);

        public IDisposable New(int length, out int actualLength)
        {
            var array = _pool.New(length);
            actualLength = array.Length;
            return array;
        }

        public bool TryNew(int length, out IDisposable? array)
        {
            var ok = _pool.TryNew(length, out var rented);
            array = ok ? rented : null;
            return ok;
        }

        public int RentedCount() => _pool.RentedCount();

        public void Dispose() => _pool.Dispose();
    }

    public static TheoryData<string> Backings => new() { "managed", "native" };

    private static IPoolUnderTest Pool(string backing) => backing == "managed" ? new Managed() : new Native();

    [Theory]
    [MemberData(nameof(Backings))]
    public void New_Gives_Exactly_The_Length_Asked_For(string backing)
    {
        using var pool = Pool(backing);
        var array = pool.New(5, out var length);
        Assert.Equal(5, length);
        Assert.Equal(1, pool.RentedCount());
        array.Dispose();
        Assert.Equal(0, pool.RentedCount());
    }

    [Theory]
    [MemberData(nameof(Backings))]
    public void At_The_Limit_New_Throws_And_TryNew_Returns_False(string backing)
    {
        using var pool = Pool(backing);
        var a = pool.New(8, out _);
        var b = pool.New(8, out _);
        Assert.Equal(2, pool.RentedCount());
        Assert.Throws<InvalidOperationException>(() => pool.New(8, out _));
        Assert.False(pool.TryNew(8, out var none));
        Assert.Null(none);

        a.Dispose();
        Assert.True(pool.TryNew(8, out var again));
        again!.Dispose();
        b.Dispose();
        Assert.Equal(0, pool.RentedCount());
    }

    [Fact]
    public void Arena_And_NativeArena_Allocate_Reset_And_Dispose_Alike()
    {
        var managed = new Arena();
        var native = new NativeArena();
        try
        {
            Assert.Equal(Exercise(ref managed), Exercise(ref native));
        }
        finally
        {
            native.Dispose();
            managed.Dispose();
        }

        Assert.False(managed.IsAllocated);
        Assert.False(native.IsAllocated);
    }

    private static string Exercise<TArena>(ref TArena arena)
        where TArena : struct, IArena
    {
        ref var value = ref arena.New<long>();
        value = 7;
        var values = arena.NewArray<int>(4);
        values.Fill(3);
        var before = arena.Generation;
        var sum = value + values[0] + values[3];
        arena.Reset();
        var fresh = arena.NewArray<int>(4);
        return $"{sum},{fresh[0]},{before != arena.Generation}";
    }
}
