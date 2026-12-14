using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Patina.Runtime's pooled buffers are ordinary [Owned] types: every existing rule applies to them, with no special
/// cases in the analyzer.
/// </summary>
public class RuntimeTypesTests
{
    [Fact]
    public Task ValueBuffer_Used_Correctly_Is_Quiet() => VerifyAnalyzerAsync(Code.Members("""
        static string Decode(ReadOnlySpan<byte> utf8)
        {
            using var chars = new ValueBuffer<char>(utf8.Length);
            int written = Encoding.UTF8.GetChars(utf8, chars.Span);
            return new string(chars.Span[..written]);
        }

        static int Explicit(int n)
        {
            var buffer = new ValueBuffer<int>(n);
            try
            {
                buffer.Span.Fill(1);
                return buffer.Length;
            }
            finally
            {
                buffer.Dispose();
            }
        }

        static int Statement(int n)
        {
            using (var buffer = new ValueBuffer<int>(n))
            {
                var sum = 0;
                foreach (var x in buffer) sum += x;
                return sum;
            }
        }

        static int ViewInScope(int n)
        {
            using var buffer = new ValueBuffer<byte>(n);
            Span<byte> span = buffer.Span;
            span.Fill(3);
            return span[0];
        }

        static void Branches(int n, bool flag)
        {
            var buffer = new ValueBuffer<byte>(n);
            if (flag)
            {
                buffer.Span[0] = 1;
                buffer.Dispose();
                return;
            }

            switch (n)
            {
                case 1: buffer.Span[0] = 2; break;
                default: break;
            }

            buffer.Dispose();
        }

        static void InLoop(int n)
        {
            for (var i = 0; i < n; i++)
            {
                using var buffer = new ValueBuffer<char>(i);
                if (i == 3) continue;
                if (i == 5) break;
                buffer.Span.Fill('x');
            }
        }
        """));

    [Fact]
    public Task ValueBuffer_Leaks_Are_Reported() => VerifyAnalyzerAsync(Code.Members("""
        static void Forgotten(int n)
        {
            var {|PAT001:buffer|} = new ValueBuffer<byte>(n);
            buffer.Span.Fill(0);
        }

        static void EarlyReturn(int n, bool flag)
        {
            var {|PAT001:buffer|} = new ValueBuffer<byte>(n);
            if (flag) return;
            buffer.Dispose();
        }

        static void SkippedInLoop(int n)
        {
            for (var i = 0; i < n; i++)
            {
                var {|PAT001:buffer|} = new ValueBuffer<char>(i);
                if (i == 3) continue;
                buffer.Dispose();
            }
        }

        static int Discarded(int n) => {|PAT008:new ValueBuffer<int>(n)|}.Length;
        """));

    [Fact]
    public Task ValueBuffer_Use_After_Dispose_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        static void After(int n)
        {
            var buffer = new ValueBuffer<byte>(n);
            buffer.Dispose();
            {|PAT002:buffer|}.Span[0] = 1;
        }

        static void SpanAfter(int n)
        {
            var buffer = new ValueBuffer<byte>(n);
            Span<byte> span = buffer.Span;
            buffer.Dispose();
            {|PAT002:span|}[0] = 1;
        }

        static void MaybeAfter(int n, bool flag)
        {
            var buffer = new ValueBuffer<byte>(n);
            if (flag) buffer.Dispose();
            {|PAT003:buffer|}.Span[0] = 1;
            {|PAT004:buffer|}.Dispose();
        }
        """));

    [Fact]
    public Task ValueBuffer_Double_Dispose_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        static void Twice(int n)
        {
            var buffer = new ValueBuffer<byte>(n);
            buffer.Dispose();
            {|PAT004:buffer|}.Dispose();
        }

        static void MaybeTwice(int n, bool flag)
        {
            var buffer = new ValueBuffer<byte>(n);
            if (flag) buffer.Dispose();
            {|PAT004:buffer|}.Dispose();
        }

        // An explicit Dispose inside a using is the usual early release; Dispose empties the buffer, so the using's
        // second call does nothing.
        static void UsingAndExplicit(int n)
        {
            using var buffer = new ValueBuffer<byte>(n);
            buffer.Dispose();
        }
        """));

    [Fact]
    public Task ValueBuffer_Copies_Are_Moves() => VerifyAnalyzerAsync(Code.Members("""
        static void ImplicitCopy(int n)
        {
            var buffer = new ValueBuffer<byte>(n);
            var copy = {|PAT010:buffer|};
            copy.Dispose();
            {|PAT002:buffer|}.Dispose();
        }

        // A ref struct cannot be a type argument on .NET 8, so ValueBuffer<T> moves only into an [Owns] parameter,
        // and the compiler already refuses Own.Move out of a using.
        static void Consume([Owns] ValueBuffer<byte> buffer) => buffer.Dispose();

        static void HandOff(int n)
        {
            var buffer = new ValueBuffer<byte>(n);
            buffer.Span.Fill(1);
            Consume(buffer);
        }
        """));

    [Fact]
    public Task PooledBuffer_Used_Correctly_Is_Quiet() => VerifyAnalyzerAsync(Code.Members("""
        static int Count(Stream stream)
        {
            using var buffer = new PooledBuffer<byte>(81920);
            int count = 0, read;
            while ((read = stream.Read(buffer.Span)) > 0)
            {
                count += buffer.Span[..read].Count((byte)10);
            }

            return count;
        }

        static async Task<int> CountAsync(Stream stream)
        {
            using var buffer = new PooledBuffer<byte>(81920);
            int total = 0, read;
            while ((read = await stream.ReadAsync(buffer.Memory)) > 0)
            {
                total += read;
            }

            return total;
        }

        static void Consume([Owns] PooledBuffer<byte> chunk) => chunk.Dispose();

        static void HandOff(int n)
        {
            var chunk = new PooledBuffer<byte>(n);
            chunk.Span.Fill(1);
            Consume(chunk);
        }

        static void HandOffWithCleanup(Stream stream, int n)
        {
            var chunk = new PooledBuffer<byte>(n);
            try
            {
                stream.ReadExactly(chunk.Span);
            }
            catch
            {
                chunk.Dispose();
                throw;
            }

            Consume(chunk);
        }

        [return: Owned]
        static PooledBuffer<byte> Make(int n)
        {
            var buffer = new PooledBuffer<byte>(n);
            buffer.Span.Clear();
            return buffer;
        }

        static void Caller() { using var b = Make(10); b.Span[0] = 1; }

        static void Move(int n)
        {
            var a = new PooledBuffer<byte>(n);
            var b = Own.Move(a);
            b.Dispose();
        }
        """));

    [Fact]
    public Task PooledBuffer_Misuse_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        static void Consume([Owns] PooledBuffer<byte> chunk) => chunk.Dispose();

        static void Leak(int n)
        {
            var {|PAT001:buffer|} = new PooledBuffer<byte>(n);
            buffer.Span.Fill(0);
        }

        static async Task LeakAcrossAwait(Stream s)
        {
            var {|PAT001:buffer|} = new PooledBuffer<byte>(16);
            await s.ReadAsync(buffer.Memory);
        }

        static void UseAfterHandOff(int n)
        {
            var chunk = new PooledBuffer<byte>(n);
            Consume(chunk);
            {|PAT002:chunk|}.Span[0] = 1;
        }

        static void MemoryAfterDispose(int n)
        {
            var buffer = new PooledBuffer<byte>(n);
            Memory<byte> memory = buffer.Memory;
            buffer.Dispose();
            {|PAT002:memory|}.Span[0] = 1;
        }

        static void Twice(int n)
        {
            var buffer = new PooledBuffer<byte>(n);
            buffer.Dispose();
            {|PAT004:buffer|}.Dispose();
        }

        static void Copy(int n)
        {
            var buffer = new PooledBuffer<byte>(n);
            var copy = {|PAT010:buffer|};
            copy.Dispose();
        }

        static void OutOfUsing(int n)
        {
            using var buffer = new PooledBuffer<byte>(n);
            Consume(Own.Move({|PAT009:buffer|}));
        }

        static Memory<byte> ReturnsView(int n)
        {
            using var {|PAT021:buffer|} = new PooledBuffer<byte>(n);
            return buffer.Memory;
        }

        static ArraySegment<byte> s_last;

        static void StoresView(int n)
        {
            var buffer = new PooledBuffer<byte>(n);
            s_last = buffer.Segment;
            {|PAT021:buffer|}.Dispose();
        }

        static void RunsLater(int n)
        {
            var buffer = new PooledBuffer<byte>(n);
            Task.Run(() => buffer.Span.Fill(1));
            {|PAT021:buffer|}.Dispose();
        }
        """));

    [Fact]
    public Task PooledBuffer_Fields() => VerifyAnalyzerAsync(Code.Members("""
        }

        [Owned(AutoDispose = true)]
        sealed partial class Generated
        {
            [Owns] private PooledBuffer<byte> _scratch = new(4096);
        }

        sealed class HandWritten : IDisposable
        {
            [Owns] private PooledBuffer<byte> _scratch = new(4096);
            public void Dispose() => _scratch.Dispose();
        }

        sealed class Forgotten : IDisposable
        {
            [Owns] private PooledBuffer<byte> {|PAT006:_scratch|} = new(4096);
            public void Dispose() { }
        }

        sealed class Swapping : IDisposable
        {
            [Owns] private PooledBuffer<byte> _current = new(4096);

            [return: Owned]
            public PooledBuffer<byte> Detach() => Own.Take(ref _current);

            public void Replace(int n)
            {
                var old = Own.Take(ref _current);
                old.Dispose();
                _current = new PooledBuffer<byte>(n);
            }

            public void Dispose() => _current.Dispose();
        }

        sealed class Storing
        {
            private static PooledBuffer<byte> s_cache;
            public void Keep(int n) => s_cache = {|PAT005:new PooledBuffer<byte>(n)|};
        """));

    [Fact]
    public Task PooledList_Used_Correctly_Is_Quiet() => VerifyAnalyzerAsync(Code.Members("""
        static int Sum()
        {
            using PooledList<int> xs = [1, 2, 3];
            xs.Add(4);
            var sum = 0;
            foreach (var x in xs) sum += x;
            return sum;
        }

        static int[] Filter(int[] all)
        {
            using var kept = new PooledList<int>();
            foreach (var x in all)
            {
                if (x > 0) kept.Add(x);
            }

            return kept.ToArray();
        }

        static void Fill(ref PooledList<int> xs) => xs.Add(1);

        // A using variable cannot be passed by ref (CS1657): a list a callee grows is released in finally.
        static int ByRef()
        {
            PooledList<int> xs = [];
            try
            {
                Fill(ref xs);
                return xs.Count;
            }
            finally
            {
                xs.Dispose();
            }
        }

        static void Consume([Owns] PooledList<int> xs) => xs.Dispose();

        static void HandOff()
        {
            PooledList<int> xs = [1, 2];
            Consume(xs);
        }

        [return: Owned]
        static PooledList<string> Names() => ["a", "b"];

        static int Caller()
        {
            using var names = Names();
            return names.Count;
        }
        """));

    [Fact]
    public Task PooledList_Misuse_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        static void Leak()
        {
            PooledList<int> {|PAT001:xs|} = [1, 2, 3];
            xs.Add(4);
        }

        static void LeakFromNew()
        {
            var {|PAT001:xs|} = new PooledList<int>(16);
            xs.Add(4);
        }

        static void LeakOnOnePath(bool flag)
        {
            PooledList<int> {|PAT001:xs|} = [1];
            if (flag) return;
            xs.Dispose();
        }

        static void AfterDispose()
        {
            PooledList<int> xs = [1];
            xs.Dispose();
            {|PAT002:xs|}.Add(2);
        }

        static void SpanAfterDispose()
        {
            using PooledList<int> xs = [1];
            Span<int> span = xs.Span;
            xs.Dispose();
            {|PAT002:span|}[0] = 2;
        }

        static void Twice()
        {
            PooledList<int> xs = [1];
            xs.Dispose();
            {|PAT004:xs|}.Dispose();
        }

        static void Copy()
        {
            PooledList<int> xs = [1];
            var copy = {|PAT010:xs|};
            copy.Dispose();
        }

        static void Consume([Owns] PooledList<int> xs) => xs.Dispose();

        static void OutOfUsing()
        {
            using PooledList<int> xs = [1];
            Consume(Own.Move({|PAT009:xs|}));
        }
        """));

    [Fact]
    public Task PAT024_A_Mutable_Owned_Struct_Copied_Into_A_Borrower() => VerifyAnalyzerAsync(Code.Members("""
        static void Grow(PooledList<int> copy) => copy.Add(1);
        static void GrowIn(in PooledList<int> copy) { }
        static void GrowRef(ref PooledList<int> list) => list.Add(1);
        static int Read(PooledBuffer<byte> copy) => copy.Length;
        static void Take([Owns] PooledList<int> list) => list.Dispose();
        static int Count(object any) => any.GetHashCode();

        static PooledList<int> s_field;

        static void Copies()
        {
            using PooledList<int> xs = [1];
            Grow({|PAT024:xs|});
            GrowIn({|PAT024:xs|});
            Grow({|PAT024:s_field|});
        }

        static void Fine()
        {
            PooledList<int> xs = [1];
            try
            {
                GrowRef(ref xs);           // by ref: the callee changes the caller's list
                Grow({|PAT008:[1, 2]|});   // not a copy (nobody else holds it), but nobody releases it either
                Count(xs.Count);           // not the struct itself
            }
            finally
            {
                xs.Dispose();
            }

            PooledList<int> ys = [2];
            Take(ys);                      // a hand-off, not a copy

            using var buffer = new PooledBuffer<byte>(4);
            Read(buffer);                  // only readonly members besides Dispose
        }

        static void Forward(PooledList<int> borrowed) => Grow({|PAT024:borrowed|});
        """));
    [Fact]
    public Task Pool_And_Lease_Used_Correctly_Are_Quiet() => VerifyAnalyzerAsync(Code.Members("""
        static int Sum(ReadOnlySpan<int> values)
        {
            var sum = 0;
            foreach (var v in values) sum += v;
            return sum;
        }

        static int Scoped()
        {
            using var pool = new Pool<int>(capacity: 4, slotLength: 16);
            using var lease = pool.Rent();
            lease.Span.Fill(2);
            return Sum(lease.Span);
        }

        static int Try(Pool<int> pool)
        {
            if (!pool.TryRent(out var lease))
                return 0;

            using (lease)
                return lease.Length;
        }

        static void HandOff(Pool<int> pool) => Keep(pool.Rent());
        static void Keep([Owns] Lease<int> lease) => lease.Dispose();

        static int Arena()
        {
            using var arena = new Arena();
            var values = arena.NewArray<int>(8);
            values.Fill(1);
            arena.New<long>() = 2;
            return Sum(values);
        }
        """));

    [Fact]
    public Task Lease_Misuse_Reports() => VerifyAnalyzerAsync(Code.Members("""
        static void Leak(Pool<int> pool)
        {
            var {|PAT001:lease|} = pool.Rent();
            lease.Span.Fill(1);
        }

        static int Discarded(Pool<int> pool) => {|PAT008:pool.Rent()|}.Length;

        static void UseAfterReturn(Pool<int> pool)
        {
            var lease = pool.Rent();
            lease.Dispose();
            {|PAT002:lease|}.Span.Fill(1);
        }

        static void ReturnedTwice(Pool<int> pool)
        {
            var lease = pool.Rent();
            lease.Dispose();
            {|PAT004:lease|}.Dispose();
        }

        static void Copied(Pool<int> pool)
        {
            using var lease = pool.Rent();
            var copy = {|PAT009:{|PAT010:lease|}|};
        }

        static void PoolLeak()
        {
            var {|PAT001:pool|} = new Pool<int>(4);
            pool.Rent().Dispose();
        }
        """));
}
