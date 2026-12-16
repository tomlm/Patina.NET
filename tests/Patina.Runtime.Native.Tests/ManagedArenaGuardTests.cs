using System;
using Patina.Runtime;

namespace Patina.Runtime.Native.Tests;

/// <summary>
/// A native object can't live in a managed <see cref="Arena"/> (#40): its chunks are GC arrays the collector may move, so
/// a pointer into one would go stale. PAT046 reports it at compile time; at run time the factories refuse it.
/// </summary>
public unsafe class ManagedArenaGuardTests
{
    private struct Point
    {
#pragma warning disable CS0649 // only its size matters
        public int X;
        public int Y;
#pragma warning restore CS0649
    }

    [Fact]
    public void NewObject_Refuses_A_Managed_Arena()
    {
        var arena = new Arena();
        try
        {
            var thrown = Assert.Throws<NotSupportedException>(() => NativeAllocator.NewObject<Point, Arena>(ref arena));
            Assert.Contains("NativeArena", thrown.Message);
            Assert.Throws<NotSupportedException>(() => NativeAllocator.NewObjectWithGeneration<Point, Arena>(ref arena));
            Assert.Throws<NotSupportedException>(() => NativeObjectPool.NewInArena<Point, Arena>(ref arena));
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void NewObject_Serves_A_Native_Arena()
    {
        using var arena = new NativeArena();
        var a = arena;
        var point = NativeAllocator.NewObject<Point, NativeArena>(ref a);
        Assert.True(point != null);
        Assert.Equal(0, point->X);
    }
}
