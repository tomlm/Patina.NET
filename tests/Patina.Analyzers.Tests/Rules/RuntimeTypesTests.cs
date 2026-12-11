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
}
