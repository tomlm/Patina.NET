using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Derived borrows: spans, memory, segments, and pointers into an owned buffer.</summary>
public class ViewUseAfterReleaseTests
{
    [Fact]
    public Task Span_Used_After_Its_Rental_Is_Returned() => VerifyAnalyzerAsync(Code.Members("""
        void AsSpan()
        {
            var buf = ArrayPool<byte>.Shared.Rent(256);
            var span = buf.AsSpan(0, 16);
            ArrayPool<byte>.Shared.Return(buf);
            {|PAT002:span|}[0] = 1;
        }

        void ImplicitConversion()
        {
            var buf = ArrayPool<byte>.Shared.Rent(256);
            Span<byte> span = buf;
            ArrayPool<byte>.Shared.Return(buf);
            {|PAT002:span|}.Fill(0);
        }

        void ViewOfAView()
        {
            var buf = ArrayPool<byte>.Shared.Rent(256);
            var all = buf.AsSpan();
            var part = all.Slice(4, 8);
            var tail = part[2..];
            ArrayPool<byte>.Shared.Return(buf);
            {|PAT002:tail|}[0] = 1;
        }

        void Segment()
        {
            var buf = ArrayPool<int>.Shared.Rent(8);
            var segment = new ArraySegment<int>(buf, 0, 4);
            ArrayPool<int>.Shared.Return(buf);
            Console.WriteLine({|PAT002:segment|}.Count);
        }
        """));

    [Fact]
    public Task Memory_Used_After_Its_Owner_Is_Disposed() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            var owner = MemoryPool<byte>.Shared.Rent(64);
            var memory = owner.Memory;
            var span = owner.Memory.Span;
            owner.Dispose();
            {|PAT002:memory|}.Span[0] = 1;
            {|PAT002:span|}[0] = 2;
        }
        """));

    [Fact]
    public Task Pointer_Views_Of_Native_Memory() => VerifyAnalyzerAsync(Code.Members("""
        unsafe void M()
        {
            byte* block = (byte*)NativeMemory.Alloc(64);
            var span = new Span<byte>(block, 64);
            byte* field = block + 8;
            NativeMemory.Free(block);
            {|PAT002:span|}[0] = 1;
            *{|PAT002:field|} = 2;
        }
        """));

    [Fact]
    public Task Possibly_Invalidated_View_Reports_PAT003() => VerifyAnalyzerAsync(Code.Members("""
        void M(bool done)
        {
            var buf = ArrayPool<byte>.Shared.Rent(64);
            var span = buf.AsSpan();
            if (done) ArrayPool<byte>.Shared.Return(buf);
            {|PAT003:span|}[0] = 1;
        }
        """).Replace("var buf = ArrayPool", "var {|PAT001:buf|} = ArrayPool"));

    [Fact]
    public Task Views_Used_While_The_Owner_Is_Alive_Are_Clean() => VerifyAnalyzerAsync(Code.Members("""
        int Clean()
        {
            var buf = ArrayPool<byte>.Shared.Rent(64);
            try
            {
                var span = buf.AsSpan(0, 8);
                span.Fill(1);
                var copy = span.ToArray();
                return copy.Length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        void Rebound()
        {
            var first = ArrayPool<byte>.Shared.Rent(16);
            var second = ArrayPool<byte>.Shared.Rent(16);
            var span = first.AsSpan();
            ArrayPool<byte>.Shared.Return(first);
            span = second.AsSpan();
            span[0] = 1;
            ArrayPool<byte>.Shared.Return(second);
        }

        void PlainArrays()
        {
            var data = new byte[16];
            var span = data.AsSpan();
            span[0] = 1;
        }
        """));
}

public class PAT021_ViewOutlivesOwnerTests
{
    [Fact]
    public Task Returning_A_View_Of_A_Buffer_Released_In_Finally() => VerifyAnalyzerAsync(Code.Members("""
        Memory<byte> ViaVariable()
        {
            var buf = ArrayPool<byte>.Shared.Rent(16);
            try
            {
                var memory = buf.AsMemory(0, 4);
                return memory;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return({|PAT021:buf|});
            }
        }

        Memory<byte> Direct()
        {
            var buf = ArrayPool<byte>.Shared.Rent(16);
            try
            {
                return buf.AsMemory(0, 4);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return({|PAT021:buf|});
            }
        }
        """));

    [Fact]
    public Task Returning_The_Memory_Of_A_Using_Owner() => VerifyAnalyzerAsync(Code.Members("""
        Memory<byte> M()
        {
            using var {|PAT021:owner|} = MemoryPool<byte>.Shared.Rent(16);
            return owner.Memory;
        }
        """));

    [Fact]
    public Task Storing_A_View_Then_Releasing_The_Owner() => VerifyAnalyzerAsync(Code.Members("""
        static Memory<byte> s_last;

        void M(List<Memory<byte>> pending)
        {
            var owner = MemoryPool<byte>.Shared.Rent(16);
            var memory = owner.Memory;
            s_last = memory;
            pending.Add(owner.Memory);
            {|PAT021:owner|}.Dispose();
        }
        """));

    [Fact]
    public Task Escaped_Views_Are_Fine_When_The_Owner_Goes_With_Them() => VerifyAnalyzerAsync(Code.Members("""
        (IMemoryOwner<byte> Owner, Memory<byte> Slice) M()
        {
            var owner = MemoryPool<byte>.Shared.Rent(16);
            var slice = owner.Memory.Slice(0, 4);
            return (Own.Escape(owner), slice);
        }
        """));

    [Fact]
    public Task A_View_Reassigned_Through_A_Conditional_Stays_Local() => VerifyAnalyzerAsync(Code.Members("""
        static void Cursor(int n)
        {
            var arr = ArrayPool<byte>.Shared.Rent(n);
            ReadOnlySpan<byte> rest = arr.AsSpan(0, n);
            while (!rest.IsEmpty)
            {
                int comma = rest.IndexOf((byte)',');
                rest = comma < 0 ? default : rest[(comma + 1)..];
            }

            ArrayPool<byte>.Shared.Return(arr);
        }

        static void Either(int n, bool flag)
        {
            var arr = ArrayPool<byte>.Shared.Rent(n);
            ReadOnlySpan<byte> view = arr.AsSpan(0, n);
            view = flag ? view[1..] : view;
            ArrayPool<byte>.Shared.Return(arr);
        }
        """));

    [Fact]
    public Task A_Conditional_View_Is_Followed_To_Its_Owner() => VerifyAnalyzerAsync(Code.Members("""
        static Memory<byte> Either(int n, bool flag)
        {
            var arr = ArrayPool<byte>.Shared.Rent(n);
            var memory = flag ? arr.AsMemory(1) : default;
            ArrayPool<byte>.Shared.Return(arr);
            return {|PAT002:memory|};
        }

        static int Field(int n, int comma)
        {
            var arr = ArrayPool<byte>.Shared.Rent(n);
            ReadOnlySpan<byte> rest = arr.AsSpan(0, n);
            var field = comma < 0 ? rest : rest[..comma];
            ArrayPool<byte>.Shared.Return(arr);
            return {|PAT002:field|}.Length;
        }
        """));
}
