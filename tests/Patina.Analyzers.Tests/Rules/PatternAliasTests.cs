using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// Pattern aliases (#42): in <c>s is FileStream f</c>, <c>f</c> is another name for <c>s</c>'s value, so releasing or
/// giving away either is releasing or giving away both. When the alias could go stale (either is written again, or
/// <c>f</c> is captured by a lambda), Patina stays silent, as it did before.
/// </summary>
public class PatternAliasTests
{
    [Fact]
    public Task A_Leak_Through_A_Type_Test_Is_Reported() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream {|PAT001:s|} = File.OpenRead(p);
            if (s is FileStream f)
            {
                f.Flush(true);
            }
        }
        """));

    [Fact]
    public Task Releasing_Through_The_Alias_Releases_The_Value() => VerifyAnalyzerAsync(Code.Members("""
        void Either(string p)
        {
            Stream s = File.OpenRead(p);
            if (s is FileStream f)
            {
                f.Dispose();
            }
            else
            {
                s.Dispose();
            }
        }

        void Borrowed(string p)
        {
            using Stream s = File.OpenRead(p);
            if (s is FileStream f)
            {
                f.Flush(true);
            }
        }

        void Switched(string p)
        {
            Stream s = File.OpenRead(p);
            switch (s)
            {
                case FileStream f:
                    f.Dispose();
                    break;
                default:
                    s.Dispose();
                    break;
            }
        }
        """));

    [Fact]
    public Task Releasing_Both_Is_A_Double_Release() => VerifyAnalyzerAsync(Code.Members("""
        void M(string p)
        {
            Stream s = File.OpenRead(p);
            if (s is FileStream f)
            {
                f.Dispose();
            }

            {|#0:s|}.Dispose();
        }

        void UsedAfter(string p)
        {
            Stream s = File.OpenRead(p);
            if (s is FileStream f)
            {
                s.Dispose();
                {|#1:f|}.Flush(true);
            }
            else
            {
                s.Dispose();
            }
        }
        """),
        new Microsoft.CodeAnalysis.Testing.DiagnosticResult("PAT004", Microsoft.CodeAnalysis.DiagnosticSeverity.Error).WithLocation(0).WithArguments("s"),
        new Microsoft.CodeAnalysis.Testing.DiagnosticResult("PAT002", Microsoft.CodeAnalysis.DiagnosticSeverity.Error).WithLocation(1).WithArguments("f", "released"));

    [Fact]
    public Task An_Alias_That_Could_Go_Stale_Stays_Silent() => VerifyAnalyzerAsync(Code.Members("""
        void Captured(string p)
        {
            Stream s = File.OpenRead(p);
            if (s is FileStream f)
            {
                System.Threading.Tasks.Task.Run(() => f.Dispose());
            }
        }

        void Reassigned(string p)
        {
            Stream s = File.OpenRead(p);
            if (s is FileStream f)
            {
                s = File.OpenRead(p + "x");
                f.Dispose();
            }

            s.Dispose();
        }
        """));
}
