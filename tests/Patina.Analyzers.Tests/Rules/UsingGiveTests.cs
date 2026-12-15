using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>Own.Give(x)</c> on a <c>using</c> variable, a field, or a value that isn't a variable. It clears the variable it
/// is given, so a <c>using</c> later disposes an empty value: giving a <c>using</c> variable away is not PAT009.
/// </summary>
public class UsingGiveTests
{
    [Fact]
    public Task Give_Out_Of_A_Using_Variable_Is_Quiet() => VerifyAnalyzerAsync(Allocators.Members("""
        void Conditional(TestPool<int> pool, bool urgent)
        {
            using var lease = pool.New();
            if (urgent)
            {
                Keeper.Keep(Own.Give(lease));   // given away; the using disposes an empty lease
            }
        }

        void Always(TestPool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(Own.Give(lease));
        }

        Handle<int> Returned(TestPool<int> pool)
        {
            using var lease = pool.New();
            lease.Touch();
            return Own.Give(lease);
        }

        void InALoop(TestPool<int> pool, int n)
        {
            for (var i = 0; i < n; i++)
            {
                using var lease = pool.New();
                if (i % 2 == 0)
                {
                    Keeper.Keep(Own.Give(lease));
                    continue;
                }

                lease.Touch();
            }
        }

        Stream Class(string p)
        {
            using var s = File.OpenRead(p);
            return Own.Give(s);
        }
        """));

    [Fact]
    public Task A_Using_Variable_Handed_Off_Without_Own_Give_Is_PAT009() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(TestPool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep({|PAT009:lease|});
        }
        """));

    [Fact]
    public Task Use_After_Give_Is_PAT002() => VerifyAnalyzerAsync(Allocators.Members("""
        void Local(TestPool<int> pool)
        {
            var lease = pool.New();
            Keeper.Keep(Own.Give(lease));
            {|PAT002:lease|}.Touch();
        }

        void Using(TestPool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(Own.Give(lease));
            {|PAT002:lease|}.Touch();
        }

        void Twice(TestPool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(Own.Give(lease));
            Keeper.Keep(Own.Give({|PAT002:lease|}));
        }
        """));

    [Fact]
    public Task Use_After_A_Conditional_Give_Is_PAT003() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(TestPool<int> pool, bool urgent)
        {
            using var lease = pool.New();
            if (urgent)
            {
                Keeper.Keep(Own.Give(lease));
            }

            {|PAT003:lease|}.Touch();
        }
        """));

    [Fact]
    public Task The_Result_Is_Owned() => VerifyAnalyzerAsync(Allocators.Members("""
        void Leaked(TestPool<int> pool)
        {
            using var lease = pool.New();
            var {|PAT001:given|} = Own.Give(lease);
        }

        void Released(TestPool<int> pool)
        {
            using var lease = pool.New();
            var given = Own.Give(lease);
            given.Touch();
            given.Dispose();
        }

        void Dropped(TestPool<int> pool)
        {
            using var lease = pool.New();
            {|PAT008:Own.Give(lease)|};
        }
        """));

    [Fact]
    public Task Disposing_Or_Reassigning_What_Is_Left_Is_Quiet() => VerifyAnalyzerAsync(Allocators.Members("""
        void Disposed(TestPool<int> pool, bool urgent)
        {
            var lease = pool.New();
            if (urgent)
            {
                Keeper.Keep(Own.Give(lease));
            }

            lease.Dispose();                 // empty on the given path
        }

        void ConditionalDispose(string p, bool urgent)
        {
            var s = File.OpenRead(p);
            try
            {
                if (urgent)
                {
                    Sink(Own.Give(s));
                }
            }
            finally
            {
                s?.Dispose();
            }
        }

        void Reassigned(TestPool<int> pool)
        {
            var lease = pool.New();
            Keeper.Keep(Own.Give(lease));
            lease = pool.New();
            lease.Dispose();
        }
        """));

    [Fact]
    public Task A_Parameter_Is_Given_Away_And_Emptied() => VerifyAnalyzerAsync(Allocators.Members("""
        void Owned([Owns] Handle<int> lease) => Keeper.Keep(Own.Give(lease));

        void OwnedThenUsed([Owns] Stream s)
        {
            Sink(Own.Give(s));
            {|PAT002:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task An_Owns_Field_Is_Emptied() => VerifyAnalyzerAsync(Allocators.Members("") + """

        sealed class Holder : IDisposable
        {
            [Owns] private Handle<int> _lease;
            [Owns] private Stream? _stream;

            public Handle<int> TakeLease() => Own.Give(_lease);

            public Stream? TakeStream() => Own.Give(_stream);

            public void Dispose()
            {
                _lease.Dispose();
                _stream?.Dispose();
            }
        }
        """);

    [Fact]
    public Task A_Value_That_Is_Not_A_Variable_Is_Simply_Handed_On() => VerifyAnalyzerAsync(Allocators.Members("""
        Handle<int> FromMethod(TestPool<int> pool) => Own.Give(pool.New());

        Stream FromProducer(string p) => Own.Give(File.OpenRead(p));
        """));

    [Fact]
    public Task A_Readonly_Field_Is_Cleared_With_An_Info() => VerifyAnalyzerAsync(Allocators.Members("") + """

        sealed class Holder : IDisposable
        {
            [Owns] private readonly Handle<int> _frozen;

            public Handle<int> TakeFrozen() => Own.Give({|#0:_frozen|});

            public void Dispose() => _frozen.Dispose();
        }
        """,
        new DiagnosticResult("PAT048", DiagnosticSeverity.Info).WithLocation(0).WithArguments("_frozen"));
}
