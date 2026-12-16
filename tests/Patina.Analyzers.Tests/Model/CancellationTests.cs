using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Model;
using Patina.Analyzers.Tests.Infrastructure;

namespace Patina.Analyzers.Tests.Model;

/// <summary>
/// Cancellation (#42): the inference solvers and the allocation scanner stop when the analyzer callback that asked is
/// cancelled, and a cancelled solve leaves nothing cached, so a later request solves afresh.
/// </summary>
public class CancellationTests
{
    private const string Source = """
        using System.IO;

        internal static class Helpers
        {
            private static Stream Open(string p) => Wrap(File.OpenRead(p));

            private static Stream Wrap(Stream s) => s;

            private static int Count(int n) => n <= 0 ? 0 : Count(n - 1) + 1;
        }
        """;

    private static async Task<(OwnershipModel Model, Compilation Compilation)> CreateAsync()
    {
        var compilation = await TestCompilation.CreateAsync(Source);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return (OwnershipModel.Create(compilation, default, default), compilation);
    }

    private static IMethodSymbol Method(Compilation compilation, string name)
        => (IMethodSymbol)compilation.GetTypeByMetadataName("Helpers")!.GetMembers(name).Single();

    [Fact]
    public async Task A_Cancelled_Ownership_Solve_Throws_And_Caches_Nothing()
    {
        var (model, compilation) = await CreateAsync();
        var open = Method(compilation, "Open");
        var inference = model.GetInference(DisposableTracking.Source);

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            using (Cancellation.Enter(cancelled.Token))
            {
                Assert.ThrowsAny<OperationCanceledException>(() => inference.Get(open));
            }
        }

        // Outside the cancelled callback, the same request solves.
        Assert.NotNull(inference.Get(open));
    }

    [Fact]
    public async Task A_Cancelled_Allocation_Solve_Throws_And_Caches_Nothing()
    {
        var (model, compilation) = await CreateAsync();
        var count = Method(compilation, "Count");

        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            using (Cancellation.Enter(cancelled.Token))
            {
                Assert.ThrowsAny<OperationCanceledException>(() => model.Allocations.JudgeCall(count, virtualDispatch: false));
            }
        }

        Assert.Equal(CallVerdict.Free, model.Allocations.JudgeCall(count, virtualDispatch: false).Verdict);
    }

    [Fact]
    public void A_Scope_Restores_The_Token_Around_It()
    {
        using var outer = new CancellationTokenSource();
        using var inner = new CancellationTokenSource();
        using (Cancellation.Enter(outer.Token))
        {
            using (Cancellation.Enter(inner.Token))
            {
                Assert.Equal(inner.Token, Cancellation.Current);
            }

            Assert.Equal(outer.Token, Cancellation.Current);
        }

        Assert.Equal(CancellationToken.None, Cancellation.Current);
    }
}
