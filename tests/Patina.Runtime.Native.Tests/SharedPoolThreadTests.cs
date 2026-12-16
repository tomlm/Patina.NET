using System;
using System.Threading;

namespace Patina.Runtime.Native.Tests;

/// <summary>NativeObjectPool&lt;T&gt;.Shared when a thread that cached slots exits (#37).</summary>
public class SharedPoolThreadTests
{
    /// <summary>A type no other test pools, so its slot count is this test's alone.</summary>
    private struct ThreadExitProbe
    {
#pragma warning disable CS0649 // never written: only its size matters
        public long Value;
#pragma warning restore CS0649
    }

    [Fact]
    public unsafe void Slots_Cached_By_A_Thread_That_Exits_Come_Back_To_The_Pool()
    {
        var before = SharedSlots<ThreadExitProbe>.Live;
        var thread = new Thread(() =>
        {
            // Take and return a few: the returns land in this thread's cache.
            var taken = new ThreadExitProbe*[4];
            for (var i = 0; i < taken.Length; i++)
            {
                taken[i] = NativeObjectPool<ThreadExitProbe>.Shared.Take();
            }

            foreach (var value in taken)
            {
                NativeObjectPool.Return(value);
            }
        });
        thread.Start();
        thread.Join();
        Assert.Equal(before + 4, SharedSlots<ThreadExitProbe>.Live);

        // The thread is gone and its cache with it: the cache's finalizer hands its slots to the shared store.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // So this thread gets them back instead of allocating new ones.
        var again = new ThreadExitProbe*[4];
        for (var i = 0; i < again.Length; i++)
        {
            again[i] = NativeObjectPool<ThreadExitProbe>.Shared.Take();
        }

        Assert.Equal(before + 4, SharedSlots<ThreadExitProbe>.Live);
        foreach (var value in again)
        {
            NativeObjectPool.Return(value);
        }
    }
}
