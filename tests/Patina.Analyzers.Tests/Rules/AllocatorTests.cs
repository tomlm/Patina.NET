using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Allocators: a pool whose <c>[AllocatedFrom]</c> <c>New()</c> hands out leases that must not outlive it (PAT025), and an
/// arena whose <c>[InvalidatesBorrows]</c> <c>Reset()</c> invalidates every span into it (PAT002/PAT003).
/// </summary>
internal static class Allocators
{
    /// <summary>Test members plus small stand-in allocators: a TestPool&lt;T&gt; handing out Handle&lt;T&gt;, and an Arena.</summary>
    public static string Members(string members) => Code.Members(members) + """

        [Owned]
        public struct TestPool<T> : IDisposable
        {
            public TestPool(int capacity) { }

            [return: AllocatedFrom]
            public readonly Handle<T> New() => new Handle<T>();

            public void Dispose() { }
        }

        [Owned]
        public struct Handle<T> : IDisposable
        {
            public T Value;

            public readonly void Touch() { }

            public void Dispose() { }
        }

        [Owned]
        public struct Arena : IDisposable
        {
            public Arena(int chunkSize) { }

            public readonly Span<T> NewArray<T>(int count) where T : unmanaged => default;

            [InvalidatesBorrows]
            public readonly void Reset() { }

            public void Dispose() { }
        }

        static class Keeper
        {
            public static void Keep([Owns] Handle<int> lease) => lease.Dispose();

            public static void KeepPool([Owns] TestPool<int> pool) => pool.Dispose();
        }
        """;
}

public class PAT025_AllocationOutlivesAllocatorTests
{
    [Fact]
    public Task Allocator_Released_While_An_Allocation_Is_Live() => VerifyAnalyzerAsync(Allocators.Members("""
        void Explicit()
        {
            var pool = new TestPool<int>(4);
            var lease = pool.New();
            {|PAT025:pool|}.Dispose();
            lease.Dispose();
        }

        void UsingLease()
        {
            var pool = new TestPool<int>(4);
            using var lease = pool.New();
            lease.Touch();
            {|PAT025:pool|}.Dispose();
        }

        void MovedToAnotherLocal()
        {
            var pool = new TestPool<int>(4);
            var first = pool.New();
            var second = Own.Give(first);
            {|PAT025:pool|}.Dispose();
            second.Dispose();
        }

        void OwnsParameterAllocator([Owns] TestPool<int> pool)
        {
            var lease = pool.New();
            {|PAT025:pool|}.Dispose();
            lease.Dispose();
        }
        """));

    [Fact]
    public Task Message_Names_The_Allocation() => VerifyAnalyzerAsync(
        Allocators.Members("""
            void M()
            {
                var pool = new TestPool<int>(4);
                var lease = pool.New();
                {|#0:pool|}.Dispose();
                lease.Dispose();
            }
            """),
        Diagnostic("PAT025").WithLocation(0).WithArguments("pool", "'lease', allocated from it, is still live"));

    [Fact]
    public Task Allocation_Live_On_Some_Path() => VerifyAnalyzerAsync(
        Allocators.Members("""
            void M(bool flag)
            {
                var pool = new TestPool<int>(4);
                var {|PAT001:lease|} = pool.New();
                if (flag) lease.Dispose();
                {|#0:pool|}.Dispose();
            }
            """),
        Diagnostic("PAT025").WithLocation(0).WithArguments("pool", "'lease', allocated from it, may still be live"));

    [Fact]
    public Task Allocation_Returned_From_A_Using_Allocator() => VerifyAnalyzerAsync(Allocators.Members("""
        Handle<int> Direct()
        {
            using var pool = new TestPool<int>(4);
            return {|PAT025:pool.New()|};
        }

        Handle<int> ThroughALocal()
        {
            var pool = new TestPool<int>(4);
            try
            {
                var lease = pool.New();
                lease.Touch();
                return {|PAT025:lease|};
            }
            finally
            {
                pool.Dispose();
            }
        }

        Handle<int> ThroughOwnMove()
        {
            using var pool = new TestPool<int>(4);
            var lease = pool.New();
            return Own.Give({|PAT025:lease|});
        }
        """));

    [Fact]
    public Task Allocation_Handed_To_An_Owner_That_Outlives_The_Allocator() => VerifyAnalyzerAsync(Allocators.Members("""
        static Handle<int> s_kept;

        void OwnsParameter()
        {
            using var pool = new TestPool<int>(4);
            var lease = pool.New();
            Keeper.Keep({|PAT025:lease|});
        }

        void Escape()
        {
            using var pool = new TestPool<int>(4);
            var lease = pool.New();
            Keeper.Keep(Own.Escape({|PAT025:lease|}));
        }

        void Static()
        {
            using var pool = new TestPool<int>(4);
            var lease = pool.New();
            s_kept = {|PAT005:{|PAT025:lease|}|};
        }

        void LambdaRunLater()
        {
            var pool = new TestPool<int>(4);
            var lease = pool.New();
            _ = Task.Run({|PAT025:() => lease.Dispose()|});
            pool.Dispose();
        }
        """));

    [Fact]
    public Task Allocations_Released_First_Are_Quiet() => VerifyAnalyzerAsync(Allocators.Members("""
        int UsingScopes()
        {
            using var pool = new TestPool<int>(4);
            using var lease = pool.New();
            lease.Touch();
            return 3;
        }

        void Explicit()
        {
            var pool = new TestPool<int>(4);
            var lease = pool.New();
            lease.Touch();
            lease.Dispose();
            pool.Dispose();
        }

        void InLoop(int n)
        {
            using var pool = new TestPool<int>(4);
            for (var i = 0; i < n; i++)
            {
                using var lease = pool.New();
                lease.Touch();
            }
        }

        void TryFinally()
        {
            var pool = new TestPool<int>(4);
            try
            {
                var lease = pool.New();
                try
                {
                    lease.Touch();
                }
                finally
                {
                    lease.Dispose();
                }
            }
            finally
            {
                pool.Dispose();
            }
        }

        void HandedOffBeforeTheAllocatorIsReleased()
        {
            using var pool = new TestPool<int>(4);
            var lease = pool.New();
            var kept = Own.Give(lease);
            kept.Dispose();
        }
        """));

    [Fact]
    public Task Allocators_This_Method_Does_Not_Own_Are_Not_Judged() => VerifyAnalyzerAsync(Allocators.Members("""
        private TestPool<int> _pool = new TestPool<int>(4);

        void Parameter(TestPool<int> pool)
        {
            var lease = pool.New();
            Keeper.Keep(lease);
        }

        Handle<int> Field() => _pool.New();

        Handle<int> FieldThroughALocal()
        {
            var lease = _pool.New();
            return lease;
        }
        """));

    [Fact]
    public Task Moving_The_Allocator_Stops_Judging_Its_Allocations() => VerifyAnalyzerAsync(Allocators.Members("""
        void HandedOff()
        {
            var pool = new TestPool<int>(4);
            var lease = pool.New();
            Keeper.KeepPool(Own.Give(pool));
            lease.Dispose();
        }

        (TestPool<int> Pool, Handle<int> Handle) Together()
        {
            var pool = new TestPool<int>(4);
            var lease = pool.New();
            return (Own.Escape(pool), Own.Escape(lease));
        }
        """));

    [Fact]
    public Task A_Reassigned_Allocator_Does_Not_Judge_Earlier_Allocations() => VerifyAnalyzerAsync(Allocators.Members("""
        void M()
        {
            var pool = new TestPool<int>(4);
            var lease = pool.New();
            Keeper.KeepPool(Own.Give(pool));
            pool = new TestPool<int>(8);
            pool.Dispose();
            lease.Dispose();
        }
        """));
}

public class InvalidatesBorrowsTests
{
    [Fact]
    public Task Span_Used_After_The_Arena_Is_Reset() => VerifyAnalyzerAsync(
        Allocators.Members("""
            void M()
            {
                using var arena = new Arena(1024);
                var values = arena.NewArray<int>(8);
                arena.Reset();
                {|#0:values|}[0] = 1;
            }
            """),
        new DiagnosticResult("PAT002", DiagnosticSeverity.Error).WithLocation(0)
            .WithArguments("values", "invalidated: it points into 'arena', which was reset"));

    [Fact]
    public Task Views_Of_Views_Are_Invalidated_Too() => VerifyAnalyzerAsync(Allocators.Members("""
        void Slices()
        {
            using var arena = new Arena(1024);
            var values = arena.NewArray<int>(8);
            var part = values.Slice(2, 4);
            ReadOnlySpan<int> read = part;
            arena.Reset();
            {|PAT002:part|}[0] = 1;
            Console.WriteLine({|PAT002:read|}.Length);
        }
        """));

    [Fact]
    public Task Reset_On_Some_Path_Reports_PAT003() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(bool flag)
        {
            using var arena = new Arena(1024);
            var values = arena.NewArray<int>(8);
            if (flag) arena.Reset();
            {|PAT003:values|}[0] = 1;
        }
        """));

    [Fact]
    public Task The_Arena_Stays_Usable_After_Reset() => VerifyAnalyzerAsync(Allocators.Members("""
        int Frames(int n)
        {
            using var arena = new Arena(1024);
            var total = 0;
            for (var frame = 0; frame < n; frame++)
            {
                var values = arena.NewArray<int>(8);
                values[0] = frame;
                total += values[0];
                arena.Reset();
            }

            return total;
        }

        void Reallocated()
        {
            using var arena = new Arena(1024);
            var values = arena.NewArray<int>(8);
            values[0] = 1;
            arena.Reset();
            values = arena.NewArray<int>(8);
            values[0] = 2;
        }

        void OtherArenasAreUntouched()
        {
            using var first = new Arena(1024);
            using var second = new Arena(1024);
            var a = first.NewArray<int>(8);
            var b = second.NewArray<int>(8);
            first.Reset();
            b[0] = 1;
            a = first.NewArray<int>(4);
            a[0] = 2;
        }
        """));

    [Fact]
    public Task Released_Or_Reset_On_Different_Paths() => VerifyAnalyzerAsync(
        Allocators.Members("""
            void M(bool flag)
            {
                var arena = new Arena(1024);
                var values = arena.NewArray<int>(8);
                if (flag)
                {
                    arena.Reset();
                }
                else
                {
                    arena.Dispose();
                    arena = new Arena(16);
                }

                {|#0:values|}[0] = 1;
                arena.Dispose();
            }
            """),
        new DiagnosticResult("PAT002", DiagnosticSeverity.Error).WithLocation(0)
            .WithArguments("values", "invalidated: it points into 'arena', which was released or reset"));
}
