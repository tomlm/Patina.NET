using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Text;
using Patina.Analyzers.Model;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>The manifest format (#35): the parameterless overload, taking facts back, and member IDs that name nothing.</summary>
public class ManifestFormatTests
{
    private const string Connection = """
        using System;
        using Patina;

        [Owned]
        public sealed class Conn : IDisposable
        {
            public void Close() { }
            public void Close(int code) { }
            public void Dispose() { }
        }

        """;

    // ---------------------------------------------------------------------------------------------
    // 'M:T.Close()' is the parameterless overload alone; 'M:T.Close' is every overload
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task An_Empty_Parameter_List_Names_Only_The_Parameterless_Overload() => VerifyAnalyzerAsync(Connection + """
        public static class Use
        {
            public static void Coded()
            {
                var c = new Conn();
                c.Close(5);            // not a release: only Close() is
                c.Dispose();
            }

            public static void Plain()
            {
                var d = new Conn();
                d.Close();
                {|PAT004:d|}.Dispose();
            }
        }
        """,
        test => test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "M:Conn.Close() this=releases")));

    [Fact]
    public Task A_Name_Without_A_Parameter_List_Still_Covers_Every_Overload() => VerifyAnalyzerAsync(Connection + """
        public static class Use
        {
            public static void Coded()
            {
                var c = new Conn();
                c.Close(5);
                {|PAT004:c|}.Dispose();
            }
        }
        """,
        test => test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "M:Conn.Close this=releases")));

    // ---------------------------------------------------------------------------------------------
    // A user's line takes back what the built-in manifest says
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task This_Borrows_Takes_Back_A_BuiltIn_Release() => VerifyAnalyzerAsync("""
        using System.IO;

        public static class Use
        {
            public static void M(string p)
            {
                var s = File.OpenRead(p);
                s.Close();              // built in: this=releases; taken back below
                s.Dispose();
            }
        }
        """,
        test => test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "M:System.IO.Stream.Close this=borrows")));

    [Fact]
    public void An_Argument_Fact_Takes_Back_A_Borrowed_One()
    {
        var builtIn = OwnershipManifest.Parse(SourceText.From("M:Lib.T.Run(System.Object) arg0=borrows\nM:Lib.T.Go(System.Object) borrowed=item"), "bcl", null);
        var user = OwnershipManifest.Parse(SourceText.From("M:Lib.T.Run(System.Object) arg0=owns\nM:Lib.T.Go(System.Object) arg0=owns"), "app.patina.txt", null);
        var merged = OwnershipManifest.BuiltIn.With(builtIn).With(user);

        Assert.True(merged.TryGetMethod("M:Lib.T.Run(System.Object)", out var run));
        Assert.False(run.IsBorrowed(0, "item"));
        Assert.Equal(ParameterOwnershipKind.Owns, run.Arguments[0].Kind);

        Assert.True(merged.TryGetMethod("M:Lib.T.Go(System.Object)", out var go));
        Assert.False(go.IsBorrowed(0, "item"));
    }

    // ---------------------------------------------------------------------------------------------
    // PAT900: a member ID whose type is there but the member isn't
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Member_That_Isnt_There_Is_PAT900() => VerifyAnalyzerAsync(Connection,
        test => test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", """
            {|#0:M:Conn.Clsoe|} this=releases
            {|#1:M:Conn.Close(System.String)|} this=releases
            M:Conn.Dispose() this=releases
            M:Some.Library.NotReferenced.Close this=releases
            M:Conn.Close(System.Int32) this=releases
            """)),
        new DiagnosticResult("PAT900", DiagnosticSeverity.Warning).WithLocation(0).WithArguments("'M:Conn.Clsoe' names no member of 'Conn': 'Clsoe' isn't one"),
        new DiagnosticResult("PAT900", DiagnosticSeverity.Warning).WithLocation(1).WithArguments("'M:Conn.Close(System.String)' matches no overload of 'Conn.Close'; check the parameter types"));
}
