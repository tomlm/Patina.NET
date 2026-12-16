using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// PAT010 for an owned struct copied out of an element (#11): a ref-returning indexer or method, a span element, or an
/// array element hands out the value in place, and copying it into a variable makes a second owner of one value. Reading
/// through the reference, or moving the value out with Own.Take, stays quiet.
/// </summary>
public class ElementCopyTests
{
    private const string Copied =
        "is copied out of its element, so two variables own one value; take a reference to it (ref var x = ref ...), or move it out with Own.Take(ref ...)";

    private const string Types = """

        [Owned]
        public struct Res : IDisposable
        {
            public int Length;

            public void Dispose() { }
        }

        public sealed class Holder
        {
            private Res[] _items = new Res[4];

            public ref Res At(int i) => ref _items[i];

            public ref Res this[int i] => ref _items[i];
        }
        """;

    [Fact]
    public Task Copies_Out_Of_An_Element_Are_Reported() => VerifyAnalyzerAsync(Code.Members("""
        void M(Holder holder, Span<Res> span, ReadOnlySpan<Res> readOnly, Res[] array)
        {
            var a = {|#0:holder[0]|};
            var b = {|#1:holder.At(1)|};
            var c = {|#2:span[2]|};
            var d = {|#3:readOnly[3]|};
            Res e;
            e = {|#4:array[0]|};
        }

        Res Returned(Span<Res> span) => {|#5:span[0]|};
        """) + Types,
        Copy(0, "holder[0]"), Copy(1, "holder.At(1)"), Copy(2, "span[2]"), Copy(3, "readOnly[3]"), Copy(4, "array[0]"), Copy(5, "span[0]"));

    [Fact]
    public Task Reading_Through_The_Reference_Or_Moving_Out_Is_Quiet() => VerifyAnalyzerAsync(Code.Members("""
        int M(Holder holder, Span<Res> span, Res[] array)
        {
            ref var a = ref holder[0];
            ref readonly var b = ref span[1];
            var length = holder.At(2).Length + span[3].Length + array[0].Length;
            span[0].Dispose();
            var taken = Own.Take(ref span[1]);
            taken.Dispose();
            _ = span[2];
            return a.Length + b.Length + length;
        }

        ref Res Lent(Span<Res> span) => ref span[0];

        int Plain(Span<int> numbers)
        {
            var n = numbers[0];
            return n;
        }

        Stream Classes(Span<Stream> streams)
        {
            var s = streams[0];   // a reference to a class: a borrow, not a second owner
            return s;
        }
        """) + Types);

    private static DiagnosticResult Copy(int location, string text)
        => new DiagnosticResult("PAT010", DiagnosticSeverity.Warning).WithLocation(location).WithArguments(text, Copied);
}
