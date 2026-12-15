using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// <c>Own.Give(x)</c> clears <c>x</c>: the variable is given away (a read is PAT002) until it is assigned again, and a
/// drop of what is left (<c>x?.Dispose()</c>, or <c>x.Dispose()</c> on a struct), as a scope-end <c>finally</c> does, is
/// quiet and discharges the paths where it is still owned. <c>Own.Take(ref x)</c> clears it too. An implicit give
/// (passing <c>x</c> to an <c>[Owns]</c> parameter) leaves <c>x</c> as it was, so dropping it afterwards is reported.
/// </summary>
public class ClearingGiveTests
{
    /// <summary>Runs with the default tracking and with strict mode's <c>patina.track_all_disposables = true</c>.</summary>
    private static async Task VerifyBothAsync(string source, params DiagnosticResult[] expected)
    {
        await VerifyAnalyzerAsync(source, expected);
        await VerifyAnalyzerAsync(
            source,
            test => test.TestState.AnalyzerConfigFiles.Add(("/.editorconfig", """
                root = true

                [*.cs]
                patina.track_all_disposables = true
                """)),
            expected);
    }

    [Fact]
    public Task Use_After_Give_Is_Reported() => VerifyBothAsync(
        Allocators.Members("""
            void Read()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(s));
                {|#0:s|}.ReadByte();
            }

            void Alias()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(s));
                var t = {|PAT002:s|};
            }

            void Pass()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(s));
                Borrow({|PAT002:s|});
            }

            void StructUse()
            {
                var lease = new Handle<int>();
                Keeper.Keep(Own.Give(lease));
                {|PAT002:lease|}.Touch();
            }

            void ClassDropWithoutNullCheck()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(s));
                {|PAT002:s|}.Dispose(); // would throw: s is null now
            }
            """),
        new DiagnosticResult("PAT002", DiagnosticSeverity.Error).WithLocation(0).WithArguments("s", "given away"));

    [Fact]
    public Task Reassigned_Variable_Is_Usable_Again() => VerifyBothAsync(Allocators.Members("""
        void Class()
        {
            var s = File.OpenRead("p");
            Sink(Own.Give(s));
            s = File.OpenRead("q");
            s.ReadByte();
            s.Dispose();
        }

        void Struct()
        {
            var lease = new Handle<int>();
            Keeper.Keep(Own.Give(lease));
            lease = new Handle<int>();
            lease.Touch();
            lease.Dispose();
        }
        """));

    [Fact]
    public Task Drop_Of_A_Given_Variable_Is_Quiet() => VerifyBothAsync(Allocators.Members("""
        void Class()
        {
            var s = File.OpenRead("p");
            try
            {
                Sink(Own.Give(s));
            }
            finally
            {
                s?.Dispose();
            }
        }

        void Struct()
        {
            var lease = new Handle<int>();
            try
            {
                Keeper.Keep(Own.Give(lease));
            }
            finally
            {
                lease.Dispose();
            }
        }

        void ParameterGiven([Owns] Stream s)
        {
            try
            {
                Sink(Own.Give(s));
            }
            finally
            {
                s?.Dispose();
            }
        }

        void WithoutFinally()
        {
            var s = File.OpenRead("p");
            Sink(Own.Give(s));
            s?.Dispose();
        }
        """));

    [Fact]
    public Task Drop_Of_A_Live_Variable_Releases_It() => VerifyBothAsync(Allocators.Members("""
        void Class()
        {
            var s = File.OpenRead("p");
            try
            {
                s.ReadByte();
            }
            finally
            {
                s?.Dispose();
            }
        }

        void Struct()
        {
            var lease = new Handle<int>();
            try
            {
                lease.Touch();
            }
            finally
            {
                lease.Dispose();
            }
        }
        """));

    [Fact]
    public Task Drop_On_A_Maybe_Given_Path_Is_Quiet_And_Discharges() => VerifyBothAsync(Allocators.Members("""
        void Class(bool flag)
        {
            var s = File.OpenRead("p");
            try
            {
                if (flag)
                {
                    Sink(Own.Give(s));
                }
            }
            finally
            {
                s?.Dispose();
            }
        }

        void Struct(bool flag)
        {
            var lease = new Handle<int>();
            try
            {
                if (flag)
                {
                    Keeper.Keep(Own.Give(lease));
                }
            }
            finally
            {
                lease.Dispose();
            }
        }

        void Branches(bool flag)
        {
            var s = File.OpenRead("p");
            if (flag) Sink(Own.Give(s));
            else s.ReadByte();
            s?.Dispose();
        }
        """));

    [Fact]
    public Task Implicit_Give_Still_Reports_A_Drop() => VerifyAnalyzerAsync(Allocators.Members("""
        void M()
        {
            var s = File.OpenRead("p");
            Sink(s); // s still holds the stream: disposing it again is a real bug
            {|PAT002:s|}?.Dispose();
        }
        """));

    [Fact]
    public Task Give_In_A_Loop_Without_Reassignment() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(int n)
        {
            var s = File.OpenRead("p");
            for (var i = 0; i < n; i++)
            {
                Sink(Own.Give({|PAT012:s|}));
            }

            s?.Dispose();
        }
        """));

    [Fact]
    public Task Take_Still_Leaves_An_Empty_Variable() => VerifyBothAsync(Allocators.Members("""
        void M()
        {
            var s = File.OpenRead("p");
            Sink(Own.Take(ref s));
            if (s is null)
            {
                s = File.OpenRead("q");
            }

            s.Dispose();
        }
        """));
}
