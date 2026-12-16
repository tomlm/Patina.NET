using System;
using System.Threading;

namespace Patina.Analyzers.Model;

/// <summary>
/// The cancellation token of the analyzer callback running on this thread. The ownership model and its inference
/// engines are shared by every callback of a compilation, each with its own token, so the token can't be passed in
/// when they are created: each callback enters a scope, and the long-running work (each step of a solve, each operation
/// the allocation scanner visits) checks it.
/// </summary>
internal static class Cancellation
{
    [ThreadStatic]
    private static CancellationToken t_current;

    /// <summary>The token of the innermost scope on this thread; <see cref="CancellationToken.None"/> outside any.</summary>
    public static CancellationToken Current => t_current;

    /// <summary>Makes <paramref name="token"/> current until the returned scope is disposed.</summary>
    public static Scope Enter(CancellationToken token)
    {
        var previous = t_current;
        t_current = token;
        return new Scope(previous);
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> if the current callback was cancelled.</summary>
    public static void ThrowIfRequested() => t_current.ThrowIfCancellationRequested();

    public readonly struct Scope : IDisposable
    {
        private readonly CancellationToken _previous;

        internal Scope(CancellationToken previous) => _previous = previous;

        public void Dispose() => t_current = _previous;
    }
}
