using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Milestone 6: rentals remember their pool; ArrayPool, MemoryPool, and custom [Releases] pools.</summary>
public class PAT011_PoolTests
{
    [Fact]
    public Task ArrayPool_Returned_To_Its_Own_Pool_Is_Clean() => VerifyAnalyzerAsync(Code.Members("""
        readonly ArrayPool<byte> _private = ArrayPool<byte>.Create();

        void Shared()
        {
            var buffer = ArrayPool<byte>.Shared.Rent(16);
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void Private()
        {
            var buffer = _private.Rent(16);
            _private.Return(buffer, clearArray: true);
        }

        void LocalAliasOfShared()
        {
            var pool = ArrayPool<byte>.Shared;
            var buffer = pool.Rent(16);
            ArrayPool<byte>.Shared.Return(buffer);
        }
        """));

    [Fact]
    public Task ArrayPool_Returned_To_A_Different_Pool_Reports() => VerifyAnalyzerAsync(Code.Members("""
        readonly ArrayPool<byte> _private = ArrayPool<byte>.Create();
        readonly ArrayPool<byte> _other = ArrayPool<byte>.Create();

        void SharedToPrivate()
        {
            var buffer = ArrayPool<byte>.Shared.Rent(16);
            _private.Return({|PAT011:buffer|});
        }

        void PrivateToShared()
        {
            var buffer = _private.Rent(16);
            ArrayPool<byte>.Shared.Return({|PAT011:buffer|});
        }

        void PrivateToOther()
        {
            var buffer = _private.Rent(16);
            _other.Return({|PAT011:buffer|});
        }

        void LocalPools()
        {
            var first = ArrayPool<int>.Create();
            var second = ArrayPool<int>.Create();
            var buffer = first.Rent(4);
            second.Return({|PAT011:buffer|});
        }
        """));

    [Fact]
    public Task The_Pool_Follows_Moves_And_Branches() => VerifyAnalyzerAsync(Code.Members("""
        readonly ArrayPool<byte> _private = ArrayPool<byte>.Create();

        void Moved()
        {
            var rented = _private.Rent(16);
            var moved = Own.Move(rented);
            ArrayPool<byte>.Shared.Return({|PAT011:moved|});
        }

        void BothBranchesFromTheSamePool(bool big)
        {
            byte[] buffer;
            if (big) buffer = _private.Rent(1024);
            else buffer = _private.Rent(16);
            ArrayPool<byte>.Shared.Return({|PAT011:buffer|});
        }

        void BranchesFromDifferentPools(bool big)
        {
            byte[] buffer;
            if (big) buffer = _private.Rent(1024);
            else buffer = ArrayPool<byte>.Shared.Rent(16);
            ArrayPool<byte>.Shared.Return(buffer); // unknown on one path: not reported
        }
        """));

    [Fact]
    public Task Unknown_Pools_Are_Never_Reported() => VerifyAnalyzerAsync(Code.Members("""
        ArrayPool<byte>? _assignedLater;

        static ArrayPool<byte> GetPool() => ArrayPool<byte>.Shared;

        void Parameters(ArrayPool<byte> pool)
        {
            var buffer = pool.Rent(16);
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void MethodResults()
        {
            var buffer = GetPool().Rent(16);
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void FieldsWithoutInitializer()
        {
            _assignedLater = ArrayPool<byte>.Create();
            var buffer = _assignedLater.Rent(16);
            ArrayPool<byte>.Shared.Return(buffer);
        }
        """));

    [Fact]
    public Task Rentals_Are_Tracked_Like_Other_Owned_Values() => VerifyAnalyzerAsync(Code.Members("""
        void Leak()
        {
            var {|PAT001:buffer|} = ArrayPool<char>.Shared.Rent(8);
            buffer[0] = 'x';
        }

        void UseAfterReturn()
        {
            var buffer = ArrayPool<char>.Shared.Rent(8);
            ArrayPool<char>.Shared.Return(buffer);
            {|PAT002:buffer|}[0] = 'x';
        }

        void DoubleReturn()
        {
            var buffer = ArrayPool<char>.Shared.Rent(8);
            ArrayPool<char>.Shared.Return(buffer);
            ArrayPool<char>.Shared.Return({|PAT004:buffer|});
        }
        """));

    [Fact]
    public Task MemoryPool_Owners() => VerifyAnalyzerAsync(Code.Members("""
        void Clean()
        {
            using var owner = MemoryPool<byte>.Shared.Rent(16);
            owner.Memory.Span[0] = 1;
        }

        void Leak()
        {
            var {|PAT001:owner|} = MemoryPool<byte>.Shared.Rent(16);
            owner.Memory.Span[0] = 1;
        }

        void UseAfterDispose()
        {
            var owner = MemoryPool<byte>.Shared.Rent(16);
            owner.Dispose();
            {|PAT002:owner|}.Memory.Span[0] = 1;
        }

        void DoubleDispose()
        {
            var owner = MemoryPool<byte>.Shared.Rent(16);
            owner.Dispose();
            {|PAT004:owner|}.Dispose();
        }
        """));

    [Fact]
    public Task Custom_Pool_With_Releases_Attribute() => VerifyAnalyzerAsync(Code.Members("""
        sealed class BufferPool
        {
            [return: Owned] public byte[] Get() => new byte[16];
            [Releases(nameof(buffer))] public void Put(byte[] buffer) { }
        }

        readonly BufferPool _pool = new();
        readonly BufferPool _other = new();

        void Clean()
        {
            var buffer = _pool.Get();
            _pool.Put(buffer);
        }

        void WrongPool()
        {
            var buffer = _pool.Get();
            _other.Put({|PAT011:buffer|});
        }

        void Leak()
        {
            var {|PAT001:buffer|} = _pool.Get();
            buffer[0] = 1;
        }

        void DoublePut()
        {
            var buffer = _pool.Get();
            _pool.Put(buffer);
            _pool.Put({|PAT004:buffer|});
        }
        """));
}
