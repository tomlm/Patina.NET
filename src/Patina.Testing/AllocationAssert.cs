using System;

namespace Patina.Testing;

/// <summary>
/// Run-time checks that code makes no GC heap allocations: the test-time partner of <c>[NoGC]</c>, which the analyzer
/// checks at build time. Works with any test framework: a failure throws <see cref="AllocationAssertException"/>.
/// </summary>
public static class AllocationAssert
{
    /// <summary>
    /// Runs <paramref name="warmUp"/> once, then <paramref name="measured"/>, and fails if <paramref name="measured"/>
    /// allocated anything on the GC heap, reporting how many bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Warm-up matters. The first run of code compiles and loads types, and pools allocate while they grow to their
    /// working size: the first <c>ArrayPool&lt;T&gt;.Shared</c> return on a thread allocates its per-thread storage, and
    /// the first time two arrays of one size come back, its per-core stacks. Let <paramref name="warmUp"/> do the same
    /// work (often it is the same action), so that <paramref name="measured"/> sees the steady state.
    /// </para>
    /// <para>
    /// Both run on the calling thread, and only that thread's allocations are counted
    /// (<see cref="GC.GetAllocatedBytesForCurrentThread"/>). Create the delegates before calling: a lambda that
    /// captures locals allocates its closure where it is created, not when it runs.
    /// </para>
    /// </remarks>
    /// <param name="warmUp">Run once first, unmeasured: the same work as <paramref name="measured"/>, or a part of it.</param>
    /// <param name="measured">The code that must not allocate.</param>
    /// <exception cref="AllocationAssertException"><paramref name="measured"/> allocated.</exception>
    public static void None(Action warmUp, Action measured)
    {
        if (warmUp is null)
        {
            throw new ArgumentNullException(nameof(warmUp));
        }

        if (measured is null)
        {
            throw new ArgumentNullException(nameof(measured));
        }

        warmUp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        measured();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated != 0)
        {
            throw new AllocationAssertException(allocated);
        }
    }
}

/// <summary>Code checked with <see cref="AllocationAssert.None"/> allocated on the GC heap.</summary>
public sealed class AllocationAssertException : Exception
{
    /// <summary>Creates the exception for <paramref name="bytes"/> allocated bytes.</summary>
    /// <param name="bytes">How many bytes the measured code allocated.</param>
    public AllocationAssertException(long bytes)
        : base($"Expected no GC heap allocations after warm-up, but the measured code allocated {bytes} bytes.")
    {
        Bytes = bytes;
    }

    /// <summary>How many bytes the measured code allocated.</summary>
    public long Bytes { get; }
}
