using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>[Owned] out</c> (#42): the caller owns what comes out, as it owns a <c>[return: Owned]</c> result. A bool method's
/// out value is the caller's when it returns true; on the false side there is nothing to release.
/// </summary>
public class OwnedOutTests
{
    private const string Opener = """

        public static class Opener
        {
            public static bool TryOpen(string p, [Owned] out Stream? s)
            {
                s = File.Exists(p) ? File.OpenRead(p) : null;
                return s is not null;
            }

            public static void Open(string p, [Owned] out Stream s) => s = File.OpenRead(p);
        }
        """;

    [Fact]
    public Task The_Caller_Owns_The_Out_Value() => VerifyAnalyzerAsync(Code.Members("""
        void Released(string p)
        {
            if (Opener.TryOpen(p, out var s))
            {
                s.Dispose();
            }
        }

        void Kept(string p)
        {
            if (Opener.TryOpen(p, out var {|PAT001:s|}))
            {
                s.ReadByte();
            }
        }

        void EarlyReturn(string p)
        {
            if (!Opener.TryOpen(p, out var s)) return;
            s.Dispose();
        }

        void Unconditional(string p)
        {
            Opener.Open(p, out var {|PAT001:s|});
            s.ReadByte();
        }

        void Given(string p)
        {
            Opener.Open(p, out var s);
            Sink(s);
        }

        void Dropped(string p) => Opener.Open(p, {|PAT008:out _|});

        void Overwritten(string p)
        {
            Opener.Open(p, out var s);
            Opener.Open(p, out {|PAT001:s|});
            s.Dispose();
        }
        """) + Opener);

    [Fact]
    public Task Assigning_The_Out_Parameter_Gives_The_Value_To_The_Caller() => VerifyAnalyzerAsync(Code.Members("""
        public static bool Make(string p, [Owned] out Stream? s)
        {
            var t = File.OpenRead(p);
            s = t;
            return true;
        }

        public static bool MakeAndClose(string p, [Owned] out Stream? s)
        {
            var t = File.OpenRead(p);
            s = t;
            {|PAT002:t|}.Dispose();
            return true;
        }
        """));

    [Fact]
    public Task Owned_On_A_Parameter_That_Is_Not_Out_Is_PAT055() => VerifyAnalyzerAsync(Code.Members("""
        public static void Take([{|#0:Owned|}] Stream s) => s.Dispose();
        """),
        new DiagnosticResult("PAT055", DiagnosticSeverity.Error).WithLocation(0).WithArguments(
            "Owned", "s", "Take", "only an out parameter hands its value to the caller; for a value the method takes, write [Owns]"));

    [Fact]
    public Task OwnsWhen_On_An_Out_Parameter_Is_PAT055() => VerifyAnalyzerAsync(Code.Members("""
        public static bool TryOpen(string p, [{|#0:OwnsWhen(true)|}] out Stream? s)
        {
            s = null;
            return false;
        }
        """),
        new DiagnosticResult("PAT055", DiagnosticSeverity.Error).WithLocation(0).WithArguments(
            "OwnsWhen", "s", "TryOpen", "it says when the method takes an argument, and an out parameter takes nothing; for a value the caller receives, write [Owned] out"));

    [Fact]
    public Task A_Private_Methods_Owned_Out_Is_Inferred() => VerifyAnalyzerAsync(Code.Members("""
        private static bool TryOpen(string p, out Stream? s)
        {
            s = File.Exists(p) ? File.OpenRead(p) : null;
            return s is not null;
        }

        private static void Borrowing(Stream source, out Stream s) => s = source;

        private static void Forwarding(string p, out Stream? s) => TryOpen(p, out s);

        void Kept(string p)
        {
            if (TryOpen(p, out var {|PAT001:s|}))
            {
                s.ReadByte();
            }
        }

        void Released(string p)
        {
            if (TryOpen(p, out var s))
            {
                s.Dispose();
            }
        }

        void NotOwned(string p)
        {
            using var a = File.OpenRead(p);
            Borrowing(a, out var b);
            b.ReadByte();
        }

        void Forwarded(string p)
        {
            Forwarding(p, out var {|PAT001:s|});
            s?.ReadByte();
        }
        """));

    [Fact]
    public Task A_Public_Methods_Owned_Out_Is_Suggested() => VerifyAnalyzerAsync("""
        using System.IO;

        public static class Files
        {
            public static bool {|#0:TryOpen|}(string p, out Stream? s)
            {
                s = File.OpenRead(p);
                return true;
            }
        }
        """,
        new DiagnosticResult("PAT042", DiagnosticSeverity.Info).WithLocation(0).WithArguments("TryOpen", "[Owned] on 's'"));

    [Fact]
    public Task A_Manifest_Says_It_With_ArgN_Owned() => VerifyAnalyzerAsync("""
        using System.IO;

        public static class Lib
        {
            public static bool TryOpen(string p, out Stream? s)
            {
                s = null;
                return false;
            }
        }

        public static class Use
        {
            public static void Kept(string p)
            {
                if (Lib.TryOpen(p, out var {|PAT001:s|}))
                {
                    s.ReadByte();
                }
            }
        }
        """,
        test => test.TestState.AdditionalFiles.Add(("/0/app.patina.txt", "M:Lib.TryOpen arg1=owned")));
}
