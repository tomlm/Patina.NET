using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// PAT056 (#12): <c>RentedArray&lt;T&gt;.Memory</c> and <c>.Segment</c> always throw when <c>T</c> is disposable, since
/// the array owns its elements and lends them only as a span. Reported at build time instead.
/// </summary>
public class OwnedElementsMemoryTests
{
    [Fact]
    public Task Memory_And_Segment_Of_Disposable_Elements_Are_PAT056() => VerifyAnalyzerAsync(Code.Members("""
        void M()
        {
            using var streams = ArrayPool<Stream>.Shared.New(4);
            var m = {|#0:streams.Memory|};
            var array = {|#1:streams.Segment|}.Array;

            using var owned = ArrayPool<Res>.Shared.New(4);
            var span = owned.Span;
            var n = {|#2:owned.Memory|};

            using var numbers = ArrayPool<int>.Shared.New(4);
            var fine = numbers.Memory;
            var alsoFine = numbers.Segment;
        }
        """) + """

        [Owned]
        public struct Res : IDisposable
        {
            public void Dispose() { }
        }
        """,
        Error(0, "Memory", "Stream"), Error(1, "Segment", "Stream"), Error(2, "Memory", "Res"));

    private static DiagnosticResult Error(int location, string member, string element)
        => new DiagnosticResult("PAT056", DiagnosticSeverity.Error).WithLocation(location).WithArguments(member, element);
}
