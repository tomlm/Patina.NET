using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;

namespace Patina.Analyzers;

/// <summary>
/// Where the analyzer's time goes, for benchmarks/Patina.AnalyzerPerf: the time spent in each named part (a callback,
/// the control-flow graph, an inference solve), exclusive of the named parts nested inside it, so a solve a callback
/// triggers is charged to the solve. Off unless the harness turns it on; when off, a part costs one check.
/// </summary>
internal static class CallbackTiming
{
    private static readonly ConcurrentDictionary<string, Totals> s_totals = new(StringComparer.Ordinal);

    [ThreadStatic]
    private static Frame? t_current;

    /// <summary>Whether parts are timed. Set by the harness before a run.</summary>
    public static volatile bool Enabled;

    /// <summary>Times the part until the returned scope is disposed.</summary>
    public static Scope Measure(string name)
    {
        if (!Enabled)
        {
            return default;
        }

        var now = Stopwatch.GetTimestamp();
        if (t_current is { } outer)
        {
            Add(outer.Name, now - outer.Start, calls: 0); // the outer part pauses while this one runs
        }

        t_current = new Frame(name, now, t_current);
        return new Scope(active: true);
    }

    /// <summary>The totals so far, in milliseconds, and clears them for the next run.</summary>
    public static List<(string Name, double Milliseconds, long Calls)> TakeTotals()
    {
        var result = new List<(string, double, long)>();
        foreach (var pair in s_totals)
        {
            result.Add((pair.Key, pair.Value.Ticks * 1000.0 / Stopwatch.Frequency, pair.Value.Calls));
        }

        s_totals.Clear();
        return result;
    }

    private static void Add(string name, long ticks, long calls)
    {
        var totals = s_totals.GetOrAdd(name, _ => new Totals());
        System.Threading.Interlocked.Add(ref totals.Ticks, ticks);
        System.Threading.Interlocked.Add(ref totals.Calls, calls);
    }

    private sealed class Totals
    {
        public long Ticks;
        public long Calls;
    }

    private sealed class Frame
    {
        public Frame(string name, long start, Frame? outer)
        {
            Name = name;
            Start = start;
            Outer = outer;
        }

        public string Name { get; }

        public long Start { get; set; }

        public Frame? Outer { get; }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly bool _active;

        internal Scope(bool active) => _active = active;

        public void Dispose()
        {
            if (!_active || t_current is not { } frame)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            Add(frame.Name, now - frame.Start, calls: 1);
            t_current = frame.Outer;
            if (t_current is { } outer)
            {
                outer.Start = now; // the outer part resumes
            }
        }
    }
}
