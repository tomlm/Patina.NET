// Callbacks that capture an owned value and are stored where they can't outlive it. Correct as written.
using System;
using System.Threading;

namespace Corpus.HooksAndCallbacks;

public sealed class WaitRecord
{
    public Action<int>? AfterCollect { get; set; }

    public void Collected(int signal) => AfterCollect?.Invoke(signal);
}

public sealed class Probe : IDisposable
{
    public Action<int>? Hook { get; set; }

    public WaitRecord Waits { get; } = new WaitRecord();

    public void Signal(int signal) { }

    public void Dispose() { }
}

public static class SelfStoredCallbacks
{
    /// <summary>The callback lives in the probe it captures, and goes with it (issue #109).</summary>
    public static void Run()
    {
        using var probe = new Probe();
        probe.Hook = signal => probe.Signal(signal);
        probe.Waits.AfterCollect = signal => probe.Signal(signal);
        probe.Hook?.Invoke(0);
        probe.Waits.Collected(0);
    }
}

public static class Seams
{
    public static Action? Current { get; set; }

    public static event Action? Changed;
}

public sealed class Reaper
{
    public static Reaper Instance { get; } = new();

    public Func<int, int>? Watch { get; set; }
}

public static class RestoredHooks
{
    /// <summary>A test swaps a static seam and puts the old one back before the token source is released (issue #108).</summary>
    public static void SwapStatic()
    {
        var previous = Seams.Current;
        using var cts = new CancellationTokenSource();
        Seams.Current = () => cts.Cancel();
        try
        {
            Seams.Current?.Invoke();
        }
        finally
        {
            Seams.Current = previous;
        }
    }

    public static void SwapInstanceHook()
    {
        var reaper = Reaper.Instance;
        var watch = reaper.Watch;
        using var cts = new CancellationTokenSource();
        reaper.Watch = pid =>
        {
            cts.Cancel();
            return watch?.Invoke(pid) ?? 0;
        };
        try
        {
            reaper.Watch?.Invoke(1);
        }
        finally
        {
            reaper.Watch = watch;
        }
    }

    public static void Subscribe()
    {
        using var cts = new CancellationTokenSource();
        Action handler = () => cts.Cancel();
        Seams.Changed += handler;
        try
        {
            cts.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            Seams.Changed -= handler;
        }
    }
}
