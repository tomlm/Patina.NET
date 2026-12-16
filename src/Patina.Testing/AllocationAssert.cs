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
    public static void None(Action warmUp, Action measured) => None(warmUp, measured, warmUpRuns: 1);

    /// <summary>
    /// Runs <paramref name="warmUp"/> <paramref name="warmUpRuns"/> times, then <paramref name="measured"/>, and fails if
    /// <paramref name="measured"/> allocated anything on the GC heap.
    /// </summary>
    /// <remarks>
    /// More than one warm-up run is for code that reaches its steady state gradually: a cache that fills over several calls,
    /// or a pool that grows one item per call. It also gives the JIT's tiered compilation more calls to count, but
    /// recompiling a method at full optimization happens in the background, so an allocation only optimized code avoids
    /// (a box the JIT removes) can still show. To test such code deterministically, run the tests with
    /// <c>DOTNET_TieredCompilation=0</c>, where every method is fully optimized from its first call.
    /// </remarks>
    /// <param name="warmUp">Run first, unmeasured: the same work as <paramref name="measured"/>, or a part of it.</param>
    /// <param name="measured">The code that must not allocate.</param>
    /// <param name="warmUpRuns">How many times to run <paramref name="warmUp"/>: at least 1.</param>
    /// <exception cref="AllocationAssertException"><paramref name="measured"/> allocated.</exception>
    public static void None(Action warmUp, Action measured, int warmUpRuns)
    {
        if (warmUp is null)
        {
            throw new ArgumentNullException(nameof(warmUp));
        }

        if (measured is null)
        {
            throw new ArgumentNullException(nameof(measured));
        }

        ThrowIfNoWarmUp(warmUpRuns);
        for (var run = 0; run < warmUpRuns; run++)
        {
            warmUp();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        measured();
        ThrowIfAllocated(GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// <see cref="None(Action, Action)"/> with the code's input passed in, so both can be <c>static</c> lambdas that
    /// capture nothing: <c>AllocationAssert.None(values, static v => Sum(v), static v => Sum(v))</c>. A lambda that captures
    /// a local allocates its closure where it is created; this needs none.
    /// </summary>
    /// <param name="state">What <paramref name="warmUp"/> and <paramref name="measured"/> work on.</param>
    /// <param name="warmUp">Run once first, unmeasured.</param>
    /// <param name="measured">The code that must not allocate.</param>
    /// <exception cref="AllocationAssertException"><paramref name="measured"/> allocated.</exception>
    public static void None<TState>(TState state, Action<TState> warmUp, Action<TState> measured)
        => None(state, warmUp, measured, warmUpRuns: 1);

    /// <summary>
    /// <see cref="None(Action, Action, int)"/> with the code's input passed in, so both can be <c>static</c> lambdas that
    /// capture nothing.
    /// </summary>
    /// <param name="state">What <paramref name="warmUp"/> and <paramref name="measured"/> work on.</param>
    /// <param name="warmUp">Run first, unmeasured.</param>
    /// <param name="measured">The code that must not allocate.</param>
    /// <param name="warmUpRuns">How many times to run <paramref name="warmUp"/>: at least 1.</param>
    /// <exception cref="AllocationAssertException"><paramref name="measured"/> allocated.</exception>
    public static void None<TState>(TState state, Action<TState> warmUp, Action<TState> measured, int warmUpRuns)
    {
        if (warmUp is null)
        {
            throw new ArgumentNullException(nameof(warmUp));
        }

        if (measured is null)
        {
            throw new ArgumentNullException(nameof(measured));
        }

        ThrowIfNoWarmUp(warmUpRuns);
        for (var run = 0; run < warmUpRuns; run++)
        {
            warmUp(state);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        measured(state);
        ThrowIfAllocated(GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static void ThrowIfNoWarmUp(int warmUpRuns)
    {
        if (warmUpRuns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(warmUpRuns), warmUpRuns, "Run the warm-up at least once.");
        }
    }

    private static void ThrowIfAllocated(long allocated)
    {
        if (allocated != 0)
        {
            throw new AllocationAssertException(allocated);
        }
    }
}

/// <summary>Code checked with <c>AllocationAssert.None</c> allocated on the GC heap.</summary>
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
