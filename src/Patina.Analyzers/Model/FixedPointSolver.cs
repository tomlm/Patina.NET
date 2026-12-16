using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Patina.Analyzers.Model;

/// <summary>
/// The solve loop the inference engines share. A method and every method its facts reach are computed together, each
/// starting from <c>initial</c> and recomputed until no fact changes, so recursion and mutual recursion settle at the best
/// answer the bodies allow. One solve runs at a time, under a lock every engine of a compilation shares; on the solving
/// thread, a request for a method being solved gets its current, provisional facts and joins the solve if it is new.
/// Each step checks the current callback's <see cref="Cancellation"/>: a cancelled solve throws before it caches
/// anything, and its state is cleared for the next one.
/// </summary>
internal sealed class FixedPointSolver<T>
{
    private const int MaxRounds = 30;

    private readonly object _gate;
    private readonly Func<IMethodSymbol, T> _initial;
    private readonly Func<IMethodSymbol, T> _compute;
    private readonly Func<T, T, bool> _same;
    private readonly Action<IMethodSymbol>? _prepare;
    private readonly string _name;

    // Solve state, only touched under _gate.
    private readonly Dictionary<IMethodSymbol, T> _provisional = new(SymbolEqualityComparer.Default);
    private readonly List<IMethodSymbol> _solving = new();

    /// <summary>The solver running on this thread, if any.</summary>
    [ThreadStatic]
    private static FixedPointSolver<T>? t_solving;

    /// <param name="gate">The lock, shared by every engine of the compilation.</param>
    /// <param name="initial">Where a method's facts start.</param>
    /// <param name="compute">A method's facts from its body, reading its callees' current facts.</param>
    /// <param name="same">Whether new facts are no change from the old: only a change replaces them.</param>
    /// <param name="prepare">
    /// Work a solve needs that doesn't touch solve state, run before taking the lock (binding the bodies it will read):
    /// the lock is shared by every engine of the compilation, so what runs inside it holds up every other thread.
    /// </param>
    /// <param name="name">What the solve is called in <see cref="CallbackTiming"/>.</param>
    public FixedPointSolver(string name, object gate, Func<IMethodSymbol, T> initial, Func<IMethodSymbol, T> compute, Func<T, T, bool> same, Action<IMethodSymbol>? prepare = null)
    {
        _name = name;
        _gate = gate;
        _initial = initial;
        _compute = compute;
        _same = same;
        _prepare = prepare;
    }

    /// <summary>Whether this thread is in the middle of a solve: facts computed now are provisional.</summary>
    public bool IsSolvingOnCurrentThread => t_solving == this;

    /// <summary>
    /// The facts of <paramref name="method"/>, from <paramref name="cache"/> or solved and added to it. The other
    /// methods solved with it are handed to <paramref name="keep"/>, which caches those it should.
    /// </summary>
    public T Solve(IMethodSymbol method, ConcurrentDictionary<IMethodSymbol, T> cache, Action<IMethodSymbol, T> keep)
    {
        if (cache.TryGetValue(method, out var known))
        {
            return known;
        }

        if (t_solving != this && _prepare is not null)
        {
            using (CallbackTiming.Measure(_name + ": binding bodies"))
            {
                _prepare(method);
            }
        }

        using var timing = CallbackTiming.Measure(_name);

        lock (_gate)
        {
            if (cache.TryGetValue(method, out known))
            {
                return known;
            }

            if (t_solving == this)
            {
                if (!_provisional.TryGetValue(method, out var provisional))
                {
                    provisional = _initial(method);
                    _provisional[method] = provisional;
                    _solving.Add(method);
                }

                return provisional;
            }

            var previous = t_solving;
            t_solving = this;
            try
            {
                _provisional[method] = _initial(method);
                _solving.Add(method);
                for (var round = 0; round < MaxRounds; round++)
                {
                    var changed = false;
                    for (var i = 0; i < _solving.Count; i++)
                    {
                        Cancellation.ThrowIfRequested();
                        var current = _solving[i];
                        var next = _compute(current);
                        if (!_same(next, _provisional[current]))
                        {
                            _provisional[current] = next;
                            changed = true;
                        }
                    }

                    if (!changed)
                    {
                        break;
                    }
                }

                foreach (var solved in _solving)
                {
                    if (!SymbolEqualityComparer.Default.Equals(solved, method))
                    {
                        keep(solved, _provisional[solved]);
                    }
                }

                return cache.GetOrAdd(method, _provisional[method]);
            }
            finally
            {
                _provisional.Clear();
                _solving.Clear();
                t_solving = previous;
            }
        }
    }
}
