using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>
/// The clearing move <c>Own.Give(ref x)</c>: the variable is moved (a read is PAT002) until it is assigned again, and a
/// drop of what is left (<c>x?.Dispose()</c>, or <c>x.Dispose()</c> on a struct), as a scope-end <c>finally</c> does, is
/// quiet and discharges the paths where it is still owned. <c>Own.Take(ref x)</c> keeps clearing to an empty variable.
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
    public Task Use_After_Clearing_Move_Is_Reported() => VerifyBothAsync(
        Allocators.Members("""
            void Read()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(ref s));
                {|#0:s|}.ReadByte();
            }

            void Alias()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(ref s));
                var t = {|PAT002:s|};
            }

            void Pass()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(ref s));
                Borrow({|PAT002:s|});
            }

            void StructUse()
            {
                var lease = new Lease<int>();
                Keeper.Keep(Own.Give(ref lease));
                {|PAT002:lease|}.Touch();
            }

            void ClassDropWithoutNullCheck()
            {
                var s = File.OpenRead("p");
                Sink(Own.Give(ref s));
                {|PAT002:s|}.Dispose(); // would throw: s is null now
            }
            """),
        new DiagnosticResult("PAT002", DiagnosticSeverity.Error).WithLocation(0).WithArguments("s", "given away"));

    [Fact]
    public Task Reassigned_Variable_Is_Usable_Again() => VerifyBothAsync(Allocators.Members("""
        void Class()
        {
            var s = File.OpenRead("p");
            Sink(Own.Give(ref s));
            s = File.OpenRead("q");
            s.ReadByte();
            s.Dispose();
        }

        void Struct()
        {
            var lease = new Lease<int>();
            Keeper.Keep(Own.Give(ref lease));
            lease = new Lease<int>();
            lease.Touch();
            lease.Dispose();
        }
        """));

    [Fact]
    public Task Drop_Of_A_Moved_Variable_Is_Quiet() => VerifyBothAsync(Allocators.Members("""
        void Class()
        {
            var s = File.OpenRead("p");
            try
            {
                Sink(Own.Give(ref s));
            }
            finally
            {
                s?.Dispose();
            }
        }

        void Struct()
        {
            var lease = new Lease<int>();
            try
            {
                Keeper.Keep(Own.Give(ref lease));
            }
            finally
            {
                lease.Dispose();
            }
        }

        void ParameterMoved([Owns] Stream s)
        {
            try
            {
                Sink(Own.Give(ref s));
            }
            finally
            {
                s?.Dispose();
            }
        }

        void WithoutFinally()
        {
            var s = File.OpenRead("p");
            Sink(Own.Give(ref s));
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
            var lease = new Lease<int>();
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
    public Task Drop_On_A_Maybe_Moved_Path_Is_Quiet_And_Discharges() => VerifyBothAsync(Allocators.Members("""
        void Class(bool flag)
        {
            var s = File.OpenRead("p");
            try
            {
                if (flag)
                {
                    Sink(Own.Give(ref s));
                }
            }
            finally
            {
                s?.Dispose();
            }
        }

        void Struct(bool flag)
        {
            var lease = new Lease<int>();
            try
            {
                if (flag)
                {
                    Keeper.Keep(Own.Give(ref lease));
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
            if (flag) Sink(Own.Give(ref s));
            else s.ReadByte();
            s?.Dispose();
        }
        """));

    [Fact]
    public Task Plain_Move_Still_Reports_A_Drop() => VerifyAnalyzerAsync(Allocators.Members("""
        void M()
        {
            var s = File.OpenRead("p");
            Sink(Own.Give(s)); // s still holds the stream: disposing it again is a real bug
            {|PAT002:s|}?.Dispose();
        }
        """));

    [Fact]
    public Task Clearing_Move_In_A_Loop_Without_Reassignment() => VerifyAnalyzerAsync(Allocators.Members("""
        void M(int n)
        {
            var s = File.OpenRead("p");
            for (var i = 0; i < n; i++)
            {
                Sink(Own.Give(ref {|PAT012:s|}));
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
