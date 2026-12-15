using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// The clearing move written as a struct method, <c>x.Give()</c> (<c>[return: Given]</c>): it moves <c>x</c> exactly as
/// <c>Own.Give(ref x)</c> does, and, unlike it, works on a <c>using</c> variable, whose <c>Dispose</c> then has nothing
/// left to release.
/// </summary>
public class ReceiverGiveTests
{
    [Fact]
    public Task Move_Out_Of_A_Using_Variable_Is_Quiet() => VerifyAnalyzerAsync(Allocators.Members("""
        void Conditional(Pool<int> pool, bool urgent)
        {
            using var lease = pool.New();
            if (urgent)
            {
                Keeper.Keep(lease.Give());   // moved; the using disposes an empty lease
            }
        }

        void Always(Pool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(lease.Give());
        }

        Lease<int> Returned(Pool<int> pool)
        {
            using var lease = pool.New();
            lease.Touch();
            return lease.Give();
        }

        void InALoop(Pool<int> pool, int n)
        {
            for (var i = 0; i < n; i++)
            {
                using var lease = pool.New();
                if (i % 2 == 0)
                {
                    Keeper.Keep(lease.Give());
                    continue;
                }

                lease.Touch();
            }
        }
        """));

    [Fact]
    public Task Own_Move_Out_Of_A_Using_Variable_Is_Still_PAT009() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(Pool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(Own.Give({|PAT009:lease|}));
        }
        """));

    [Fact]
    public Task Use_After_Move_Is_PAT002() => VerifyAnalyzerAsync(Allocators.Members("""
        void Local(Pool<int> pool)
        {
            var lease = pool.New();
            Keeper.Keep(lease.Give());
            {|PAT002:lease|}.Touch();
        }

        void Using(Pool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(lease.Give());
            {|PAT002:lease|}.Touch();
        }

        void Twice(Pool<int> pool)
        {
            using var lease = pool.New();
            Keeper.Keep(lease.Give());
            Keeper.Keep({|PAT002:lease|}.Give());
        }
        """));

    [Fact]
    public Task Use_After_A_Conditional_Move_Is_PAT003() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(Pool<int> pool, bool urgent)
        {
            using var lease = pool.New();
            if (urgent)
            {
                Keeper.Keep(lease.Give());
            }

            {|PAT003:lease|}.Touch();
        }
        """));

    [Fact]
    public Task The_Result_Is_Owned() => VerifyAnalyzerAsync(Allocators.Members("""
        void Leaked(Pool<int> pool)
        {
            using var lease = pool.New();
            var {|PAT001:moved|} = lease.Give();
        }

        void Released(Pool<int> pool)
        {
            using var lease = pool.New();
            var moved = lease.Give();
            moved.Touch();
            moved.Dispose();
        }

        void Dropped(Pool<int> pool)
        {
            using var lease = pool.New();
            {|PAT008:lease.Give()|};
        }
        """));

    [Fact]
    public Task A_Plain_Local_Moved_Is_Not_Released_Again() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(Pool<int> pool, bool urgent)
        {
            var lease = pool.New();
            if (urgent)
            {
                Keeper.Keep(lease.Give());
            }

            lease.Dispose();                 // empty on the moved path: quiet, as after Own.Give(ref lease)
        }
        """));

    [Fact]
    public Task Moving_Out_Of_A_Borrow_Or_A_Copy_Is_PAT028() => VerifyAnalyzerAsync(Allocators.Members("""
        void Borrowed(Lease<int> lease) => Keeper.Keep({|PAT028:lease|}.Give());

        void In(in Lease<int> lease) => Keeper.Keep({|PAT028:lease|}.Give());

        void Ref(ref Lease<int> lease) => Keeper.Keep(lease.Give());

        void Owned([Owns] Lease<int> lease) => Keeper.Keep(lease.Give());
        """ + """

        sealed class Holder : IDisposable
        {
            [Owns] private Lease<int> _lease;
            [Owns] private readonly Lease<int> _frozen;

            public Lease<int> Prop => default;

            public Lease<int> TakeIt() => _lease.Give();

            public Lease<int> TakeElement(Lease<int>[] leases) => leases[0].Give();

            public Lease<int> TakeFrozen() => {|PAT028:_frozen|}.Give();

            public Lease<int> TakeProp() => {|PAT028:Prop|}.Give();

            public void Dispose()
            {
                _lease.Dispose();
                _frozen.Dispose();
            }
        }
        """));

    [Fact]
    public Task Valid_Moved_Methods_Are_Quiet() => VerifyAnalyzerAsync(Code.Members("") + """

        [Owned]
        public struct A : IDisposable
        {
            private object? _value;

            [return: Given]
            public A Give() { var moved = this; this = default; return moved; }

            public void Dispose() => _value = null;
        }

        [Owned]
        public struct B : IDisposable
        {
            private object? _value;

            [return: Given]
            public B Give() => Own.Take(ref this);

            public void Dispose() => _value = null;
        }

        [Owned]
        public struct Guarded : IDisposable
        {
            private object? _value;

            [return: Given]
            public Guarded Give()
            {
                if (_value is null)
                {
                    throw new InvalidOperationException("empty");   // throwing paths don't return
                }

                var moved = this;
                this = default;
                return moved;
            }

            public void Dispose() => _value = null;
        }
        """);

    [Fact]
    public Task Invalid_Moved_Methods_Are_PAT041() => VerifyAnalyzerAsync(Code.Members("") + """

        [Owned]
        public struct NotCleared : IDisposable
        {
            private object? _value;

            [return: Given]
            public NotCleared {|#0:Move|}() => this;

            public void Dispose() => _value = null;
        }

        [Owned]
        public struct SomePaths : IDisposable
        {
            private object? _value;

            [return: Given]
            public SomePaths {|#1:Move|}(bool clear)
            {
                var moved = this;
                if (clear)
                {
                    this = default;
                }

                return moved;
            }

            public void Dispose() => _value = null;
        }

        [Owned]
        public struct WrongType : IDisposable
        {
            private object? _value;

            [return: Given]
            public object {|#2:Move|}() { var moved = this; this = default; return moved; }

            public void Dispose() => _value = null;
        }

        public struct Untracked
        {
            [return: Given]
            public Untracked {|#3:Move|}() { var moved = this; this = default; return moved; }
        }

        [Owned]
        public sealed class Klass : IDisposable
        {
            [return: Given]
            public Klass {|#4:Move|}() => this;

            public void Dispose() { }
        }
        """,
        new DiagnosticResult("PAT041", DiagnosticSeverity.Error).WithLocation(0).WithArguments("Move", "does not assign 'this = default' on every path, so the caller's variable may keep the value it handed out"),
        new DiagnosticResult("PAT041", DiagnosticSeverity.Error).WithLocation(1).WithArguments("Move", "does not assign 'this = default' on every path, so the caller's variable may keep the value it handed out"),
        new DiagnosticResult("PAT041", DiagnosticSeverity.Error).WithLocation(2).WithArguments("Move", "returns 'object'; it must return 'WrongType', the value it gives away"),
        new DiagnosticResult("PAT041", DiagnosticSeverity.Error).WithLocation(3).WithArguments("Move", "belongs to 'Untracked', which Patina doesn't track; mark it [Owned]"),
        new DiagnosticResult("PAT041", DiagnosticSeverity.Error).WithLocation(4).WithArguments("Move", "belongs to 'Klass', which is not a struct: a class method can't empty the caller's variable; use Own.Give(ref x)"));
}
