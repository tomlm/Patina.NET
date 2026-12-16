using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Deconstruction (#42): <c>var (a, b) = (x, y)</c> assigns each target its element, as <c>a = x; b = y;</c> would. A
/// <c>Deconstruct</c> call's outputs aren't known, so those stay untracked.
/// </summary>
public class DeconstructionTests
{
    [Fact]
    public Task Each_Target_Owns_Its_Element() => VerifyAnalyzerAsync(Code.Members("""
        void Both(string p)
        {
            var (a, b) = (File.OpenRead(p), File.OpenRead(p + "x"));
            a.Dispose();
            b.Dispose();
        }

        void OneLeaks(string p)
        {
            var (a, {|PAT001:b|}) = (File.OpenRead(p), File.OpenRead(p + "x"));
            a.Dispose();
        }

        void UsedAfterRelease(string p)
        {
            var (a, b) = (File.OpenRead(p), File.OpenRead(p + "x"));
            a.Dispose();
            b.Dispose();
            {|PAT002:a|}.ReadByte();
        }

        void Given(string p)
        {
            var (a, b) = (File.OpenRead(p), 1);
            Sink(a);
        }

        void Nested(string p)
        {
            var (a, (b, n)) = (File.OpenRead(p), (File.OpenRead(p + "x"), 1));
            a.Dispose();
            b.Dispose();
        }
        """));

    [Fact]
    public Task A_Discarded_Element_Is_PAT008() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var (a, _) = (File.OpenRead(p), {|PAT008:File.OpenRead(p + "x")|});
            a.Dispose();
        }
        """));

    [Fact]
    public Task Deconstructing_Into_A_Live_Variable_Overwrites_It() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream a = File.OpenRead(p);
            Stream b;
            ({|PAT001:a|}, b) = (File.OpenRead(p + "x"), File.OpenRead(p + "y"));
            a.Dispose();
            b.Dispose();
        }
        """));

    [Fact]
    public Task A_Deconstruct_Call_Stays_Untracked() => VerifyAnalyzerAsync(Code.Members("""
        static (Stream, Stream) Pair(string p) => (File.OpenRead(p), File.OpenRead(p + "x"));

        void M(string p)
        {
            var (a, b) = Pair(p);
            a.ReadByte();
        }
        """));
}
