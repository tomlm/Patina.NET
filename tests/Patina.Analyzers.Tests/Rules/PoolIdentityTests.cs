using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>PAT011 pool identity from initializers and reassignments (#26).</summary>
public class PoolIdentityTests
{
    private const string Pools = """

        sealed class BufPool
        {
            [return: Owned] public byte[] Rent() => new byte[16];
            [Releases(nameof(buffer))] public void Return(byte[] buffer) { }
        }

        static class Pools
        {
            public static readonly BufPool Shared = new();
            public static readonly BufPool Other = new();
        }

        static class X { public static readonly BufPool Shared = new(); }

        static class Y { public static readonly BufPool Shared = new(); }

        """;

    // ---------------------------------------------------------------------------------------------
    // '= Something.Shared' is the member it names, not a static on the field's own type
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Field_Initialized_From_A_Static_Is_That_Static() => VerifyAnalyzerAsync(Code.Members("""
        private readonly BufPool _pool = Pools.Shared;

        void M()
        {
            var b = Pools.Shared.Rent();
            _pool.Return(b);
        }
        """) + Pools);

    [Fact]
    public Task Fields_Initialized_From_Different_Statics_Are_Different_Pools() => VerifyAnalyzerAsync(Code.Members("""
        private readonly BufPool _x = X.Shared;
        private readonly BufPool _y = Y.Shared;

        void M()
        {
            var b = _x.Rent();
            _y.Return({|PAT011:b|});
        }
        """) + Pools);

    [Fact]
    public Task A_Local_Initialized_From_A_Static_Not_Named_Shared_Is_That_Static() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var pool = Pools.Other;
            var b = pool.Rent();
            Pools.Shared.Return({|PAT011:b|});
        }

        void N()
        {
            var pool = Pools.Other;
            var b = pool.Rent();
            Pools.Other.Return(b);
        }
        """) + Pools);

    // ---------------------------------------------------------------------------------------------
    // A pool variable assigned again is no longer known by its initializer
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Reassigned_Local_Pool_Is_Unknown() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var b = ArrayPool<byte>.Shared.Rent(16);
            var pool = ArrayPool<byte>.Create();
            pool = ArrayPool<byte>.Shared;
            pool.Return(b);
        }
        """));

    [Fact]
    public Task A_Reassigned_Field_Pool_Is_Unknown() => VerifyAnalyzerAsync(Code.Members("""
        private ArrayPool<byte> _pool = ArrayPool<byte>.Create();

        void UseShared() => _pool = ArrayPool<byte>.Shared;

        void M()
        {
            var b = ArrayPool<byte>.Shared.Rent(16);
            _pool.Return(b);
        }
        """));

    [Fact]
    public Task A_Field_Never_Assigned_Again_Keeps_Its_Pool() => VerifyAnalyzerAsync(Code.Members("""
        private ArrayPool<byte> _pool = ArrayPool<byte>.Create();

        void M()
        {
            var b = ArrayPool<byte>.Shared.Rent(16);
            _pool.Return({|PAT011:b|});
        }
        """));
}
