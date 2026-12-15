using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// The Own helper at the edges of what Patina can see: Claim brings ownership in from an unannotated API,
/// Move/Escape send it out, Forget keeps it without ever releasing it.
/// </summary>
public class OwnHelperTests
{
    private const string Repo = """
        sealed class Repo
        {
            public Stream GetStream() => Stream.Null; // unannotated instance method: a borrow by default
        }

        """;

    [Fact]
    public Task Claim_Takes_Ownership_From_An_Unannotated_Api() => VerifyAnalyzerAsync(Code.Members(Repo + """
        void Leak(Repo r)
        {
            var {|PAT001:s|} = {|PAT019:Own.Claim(r.GetStream())|};
            s.ReadByte();
        }

        void Clean(Repo r)
        {
            using var s = {|PAT019:Own.Claim(r.GetStream())|};
            s.ReadByte();
        }

        void UseAfterDispose(Repo r)
        {
            var s = {|PAT019:Own.Claim(r.GetStream())|};
            s.Dispose();
            {|PAT002:s|}.ReadByte();
        }

        void Discarded(Repo r)
        {
            {|PAT008:{|PAT019:Own.Claim(r.GetStream())|}|};
        }

        void Unclaimed(Repo r)
        {
            var s = r.GetStream(); // still a borrow: not tracked
            s.ReadByte();
        }
        """));

    [Fact]
    public Task Claiming_A_Value_You_Own_Is_A_Give() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            var a = File.OpenRead(p);
            var b = Own.Claim(a);
            {|PAT002:a|}.ReadByte();
            b.Dispose();
        }
        """));

    [Fact]
    public Task Give_Hands_Off_To_A_Parameter_That_Does_Not_Declare_Ownership() => VerifyAnalyzerAsync(Code.Members("""
        void HandOff(string p)
        {
            Borrow({|PAT019:Own.Give(File.OpenRead(p))|});
        }

        void WithoutGive(string p)
        {
            Borrow({|PAT008:File.OpenRead(p)|});
        }

        void HandOffLocal(string p)
        {
            var s = File.OpenRead(p);
            Borrow({|PAT019:Own.Give(s)|});
            {|PAT002:s|}.ReadByte();
        }
        """));

    [Fact]
    public Task Escape_Is_A_Give_To_An_Invisible_Owner() => VerifyAnalyzerAsync(Code.Members("""
        void UseAfterEscape(string p, List<Stream> list)
        {
            var s = File.OpenRead(p);
            list.Add(Own.Escape(s));
            {|PAT002:s|}.ReadByte();
        }

        void TheResultIsNotOwnedHere(string p)
        {
            var s = File.OpenRead(p);
            var t = Own.Escape(s);
            t.ReadByte();
        }

        void CapturedAfterEscape(string p)
        {
            var s = File.OpenRead(p);
            Own.Escape(s);
            Task.Run(() => s.Dispose());
        }

        void EscapingAUsingLocal(string p)
        {
            using var s = File.OpenRead(p);
            Own.Escape({|PAT009:s|});
        }
        """));

    [Fact]
    public Task Forget_Keeps_The_Value_Usable_But_Never_Released() => VerifyAnalyzerAsync(Code.Members("""
        void Singleton(string p)
        {
            var s = File.OpenRead(p);
            Own.Forget(s);
            s.ReadByte();
        }

        void ForgetThenDispose(string p)
        {
            var s = File.OpenRead(p);
            Own.Forget(s);
            {|PAT017:s|}.Dispose();
        }

        void MaybeForgotten(string p, bool c)
        {
            var s = File.OpenRead(p);
            if (c) Own.Forget(s);
            {|PAT017:s|}.Dispose();
        }
        """));
}

public class PAT018_ContradictoryClaimTests
{
    [Fact]
    public Task Claims_That_Contradict_A_Declaration_Report() => VerifyAnalyzerAsync(Code.Members("""
        sealed class Repo : IDisposable
        {
            [Owns] private Stream _owned = Stream.Null;
            private Stream _shared = Stream.Null;

            [return: Borrowed] public Stream Shared() => _shared;
            [Borrowed] public Stream Current => _shared;
            public Stream Get() => Stream.Null; // a borrow only by convention: claiming it is allowed

            public void Claims([Borrowed] Stream borrowed, [Owns] Stream owned)
            {
                using var a = Own.Claim({|PAT018:Shared()|});
                using var b = Own.Claim({|PAT018:Current|});
                using var c = Own.Claim({|PAT018:borrowed|});
                using var d = Own.Claim({|PAT018:_shared|});
                using var e = Own.Claim({|PAT018:_owned|});
                using var f = {|PAT019:Own.Claim(Get())|};
                using var g = Own.Claim(owned);
            }

            public void Dispose() => _owned.Dispose();
        }
        """));

    [Fact]
    public Task Manifest_Borrowed_Returns_Cannot_Be_Claimed() => VerifyAnalyzerAsync(Code.Members("""
        async Task<int> M(HttpResponseMessage response)
        {
            using var body = Own.Claim({|PAT018:await response.Content.ReadAsStreamAsync()|});
            return body.ReadByte();
        }
        """));
}

public class PAT019_UnverifiedAssertionTests
{
    [Fact]
    public Task Verified_Gives_And_Claims_Of_Owned_Values_Are_Not_Listed() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p, [Owns] Stream owned)
        {
            var a = File.OpenRead(p);
            Sink(Own.Give(a));                      // [Owns] parameter: checked, not an assertion

            var b = File.OpenRead(p);
            var c = Own.Give(b);                    // to a local: checked
            c.Dispose();

            var d = File.OpenRead(p);
            using var e = Own.Claim(d);             // a value you own: a plain move

            using var f = Own.Claim(owned);
        }
        """));

    [Fact]
    public Task Severity_Can_Be_Raised_To_Forbid_Assertions()
        => VerifyAnalyzerAsync(
            Code.Members("""
                void M(string p)
                {
                    Borrow({|#0:Own.Give(File.OpenRead(p))|});
                }
                """),
            test =>
            {
                test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", """
                    root = true

                    [*.cs]
                    dotnet_diagnostic.PAT019.severity = error
                    """));
                test.ExpectedDiagnostics.Add(new Microsoft.CodeAnalysis.Testing.DiagnosticResult("PAT019", Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                    .WithLocation(0)
                    .WithArguments("Own.Give hands ownership to 'Borrow', which does not declare [Owns] on 's'"));
            });
}
