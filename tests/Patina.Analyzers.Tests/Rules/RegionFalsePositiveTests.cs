using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Region rules reporting code that is fine (#29): PAT035 reachability, top-level arenas, initializer forms.</summary>
public class RegionFalsePositiveTests
{
    // ---------------------------------------------------------------------------------------------
    // PAT035: only a use the reset can reach, holding a value from before it
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Use_In_The_Other_Branch_Of_The_Reset_Is_Fine() => VerifyAnalyzerAsync(Regions.Members("""
        static int M(bool done)
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            if (done)
            {
                arena.Reset();
            }
            else
            {
                return node.Check();
            }

            return 0;
        }
        """));

    [Fact]
    public Task A_Use_In_Another_Switch_Section_Is_Fine() => VerifyAnalyzerAsync(Regions.Members("""
        static int M(int kind)
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            switch (kind)
            {
                case 0:
                    arena.Reset();
                    break;
                case 1:
                    return node.Check();
            }

            return 0;
        }
        """));

    [Fact]
    public Task Reassigning_Through_Out_After_The_Reset_Is_Fine() => VerifyAnalyzerAsync(Regions.Members("""
        static bool TryMake(Arena arena, out Node node)
        {
            node = Node.New(arena, null, null);
            return true;
        }

        static int M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            arena.Reset();
            if (TryMake(arena, out node))
            {
                return node.Check();
            }

            return 0;
        }
        """));

    [Fact]
    public Task Reassigning_By_Deconstruction_After_The_Reset_Is_Fine() => VerifyAnalyzerAsync(Regions.Members("""
        static int M()
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            var count = 0;
            arena.Reset();
            (node, count) = (Node.New(arena, null, null), 1);
            return node.Check() + count;
        }
        """));

    [Fact]
    public Task A_Reset_On_Only_One_Path_Is_Still_Reported_After_The_Paths_Meet() => VerifyAnalyzerAsync(Regions.Members("""
        static int M(bool done)
        {
            using var arena = new Arena();
            var node = Node.New(arena, null, null);
            if (done)
            {
                arena.Reset();
            }

            return {|PAT035:node|}.Check();
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // Top-level statements share one scope, as a method's block does
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Two_Top_Level_Arenas_Are_Nested_Like_Two_In_A_Method() => VerifyAnalyzerAsync(
        TopLevel("""
            using var a = new Arena();
            using var b = new Arena();
            var x = Node.New(a, null, null);
            var y = Node.New(b, null, null);
            y.Left = x;
            y.Check();

            """),
        test => test.TestState.OutputKind = OutputKind.ConsoleApplication);

    /// <summary>The region stand-ins with top-level statements: after the usings, before the types.</summary>
    private static string TopLevel(string statements)
    {
        var source = Regions.Members("");
        var types = source.IndexOf("partial class C", System.StringComparison.Ordinal);
        return source[..types] + statements + source[types..];
    }

    // ---------------------------------------------------------------------------------------------
    // An initializer stores into the object being initialized, as statements after it would
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Collection_Initializer_Is_Like_Add() => VerifyAnalyzerAsync(Regions.Members("""
        static int Statement()
        {
            using var arena = new Arena();
            var n = Node.New(arena, null, null);
            var list = new List<Node>();
            list.Add(n);
            return list.Count;
        }

        static int Initializer()
        {
            using var arena = new Arena();
            var n = Node.New(arena, null, null);
            var list = new List<Node> { n };
            return list.Count;
        }
        """));

    [Fact]
    public Task An_Object_Initializer_On_A_Local_Struct_Is_Like_Assigning_Its_Field() => VerifyAnalyzerAsync(Regions.Members("""
        struct Pair { public Node? A; }

        static int Statement()
        {
            using var arena = new Arena();
            var n = Node.New(arena, null, null);
            var p = new Pair();
            p.A = n;
            return p.A.Check();
        }

        static int Initializer()
        {
            using var arena = new Arena();
            var n = Node.New(arena, null, null);
            var p = new Pair { A = n };
            return p.A!.Check();
        }
        """));
}
