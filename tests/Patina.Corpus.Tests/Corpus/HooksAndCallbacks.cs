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
