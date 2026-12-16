using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Rule gaps from #30: partial Dispose, Own.Claim in a lambda, producer forms, receiver contracts, messages.</summary>
public class RuleGapTests
{
    // ---------------------------------------------------------------------------------------------
    // PAT006 with a partial Dispose that has a body
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Partial_Dispose_With_A_Body_Is_Checked() => VerifyAnalyzerAsync(Code.Members("") + """

        sealed partial class Holder : IDisposable
        {
            [Owns] private Stream? _a;
            [Owns] private Stream? {|PAT006:_b|};

            public partial void Dispose();

            public partial void Dispose() { _a?.Dispose(); }
        }
        """);

    // ---------------------------------------------------------------------------------------------
    // Own.Claim on a lambda's parameter: the lambda's invoker decides, as for s.Dispose() there (no PAT007)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Claiming_A_Lambda_Parameter_Is_Not_PAT018() => VerifyAnalyzerAsync(Code.Members("""
        static void Each(Action<Stream> action) { }

        void M()
        {
            Each(s =>
            {
                using var owned = {|PAT019:Own.Claim(s)|};   // PAT019, the Info inventory of claims; not PAT018
                owned.ReadByte();
            });

            Each(s => s.Dispose());
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // PAT008 / PAT005: producer forms that weren't judged
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Conditional_Access_On_A_Temporary_Discards_It() => VerifyAnalyzerAsync(Code.Members("""
        long M(string p) => {|PAT008:File.OpenRead(p)|}?.Length ?? 0;
        """));

    [Fact]
    public Task A_Conditional_Release_Of_A_Temporary_Is_Fine() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p) => File.OpenRead(p)?.Dispose();
        """));

    [Fact]
    public Task A_Collection_Expression_Element_Escapes() => VerifyAnalyzerAsync(Code.Members("""
        int M(string p)
        {
            Stream[] xs = [{|PAT005:File.OpenRead(p)|}];
            return xs.Length;
        }
        """));

    [Fact]
    public Task A_Tuple_Element_Kept_In_A_Local_Escapes() => VerifyAnalyzerAsync(Code.Members("""
        int M(string p)
        {
            var t = ({|PAT005:File.OpenRead(p)|}, 1);
            return t.Item2;
        }

        (Stream, int) Returned(string p) => (File.OpenRead(p), 1);
        """));

    [Fact]
    public Task A_Switch_Expression_Arm_Goes_Where_The_Switch_Goes() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, int kind)
        {
            _ = kind switch { 0 => {|PAT008:File.OpenRead(p)|}, _ => null };
            using var kept = kind switch { 0 => File.OpenRead(p), _ => File.OpenRead(p + "x") };
            kept.ReadByte();
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // [return: This] on an accessor, and PAT006's advice for a disposable base without Dispose(bool)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Returns_Receiver_On_A_Getter_Is_Reported() => VerifyAnalyzerAsync(Code.Members("") + """

        [Owned]
        sealed class Builder : IDisposable
        {
            public Builder Self { [return: This] {|#0:get|} => this; }

            public void Dispose() { }
        }
        """,
        new DiagnosticResult("PAT029", DiagnosticSeverity.Error).WithLocation(0)
            .WithArguments("get_Self", "is not an ordinary method; only a method call carries its receiver through"));

    [Fact]
    public Task A_Disposable_Base_Without_Dispose_Bool_Gets_Advice_That_Works() => VerifyAnalyzerAsync(Code.Members("") + """

        class Base : IDisposable { public void Dispose() { } }

        sealed class Derived : Base
        {
            [Owns] private Stream? {|#0:_s|};
        }
        """,
        new DiagnosticResult("PAT006", DiagnosticSeverity.Warning).WithLocation(0)
            .WithArguments("_s", "its base 'Base' is disposable but has no virtual Dispose(bool) to override; re-implement IDisposable on 'Derived' and release it there"));
}
