using System.Threading.Tasks;
using Patina.Analyzers.Tests.Infrastructure;
using static Patina.Analyzers.Tests.Infrastructure.Verify;

namespace Patina.Analyzers.Tests.Rules;

/// <summary>Region rules missing what they should report (#29): PAT033 await forms, PAT032 sinks and flows, PAT034.</summary>
public class RegionMissedTests
{
    // ---------------------------------------------------------------------------------------------
    // PAT033: every kind of await, and a use the await finishes
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Await_Foreach_Is_An_Await() => VerifyAnalyzerAsync(Regions.Members("""
        static async Task<int> M([Borrowed] Node node, IAsyncEnumerable<int> xs)
        {
            var total = 0;
            await foreach (var x in xs)
            {
                total += x;
            }

            return total + {|PAT033:node|}.Check();
        }
        """));

    [Fact]
    public Task Await_Using_Is_An_Await_When_It_Disposes() => VerifyAnalyzerAsync(Regions.Members("""
        sealed class Res : IAsyncDisposable { public ValueTask DisposeAsync() => default; }

        static async Task<int> Statement([Borrowed] Node node)
        {
            await using (new Res())
            {
                node.Check();
            }

            return {|PAT033:node|}.Check();
        }

        static async Task<int> Declaration([Borrowed] Node node)
        {
            {
                await using var res = new Res();
                node.Check();
            }

            return {|PAT033:node|}.Check();
        }
        """));

    [Fact]
    public Task A_Value_Read_Before_An_Await_In_The_Same_Expression_Is_Used_After_It() => VerifyAnalyzerAsync(Regions.Members("""
        static async Task<Node?> F() { await Task.Yield(); return null; }

        static async Task Store([Borrowed] Node node)
        {
            {|PAT033:node|}.Left = await F();
        }
        """));

    [Fact]
    public Task The_First_Use_After_The_Await_Is_Reported() => VerifyAnalyzerAsync(Regions.Members("""
        static async Task<int> M([Borrowed] Node node)
        {
            await Task.Yield();
            var a = {|PAT033:node|}.Check();
            var b = node.Check();
            return a + b;
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // PAT032: stores that aren't '='
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Coalescing_And_Compound_Assignments_Are_Stores() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var arena = new Arena();
            var n = Node.New(arena, null, null);
            s_node ??= {|PAT032:n|};
            s_action += () => Look({|PAT032:n|});
        }
        """));

    [Fact]
    public Task A_Deconstruction_Into_A_Static_Is_A_Store() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var arena = new Arena();
            var n = Node.New(arena, null, null);
            int i;
            (s_node, i) = ({|PAT032:n|}, 1);
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // PAT032: the region follows a value into pattern variables and deconstructed locals
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task A_Recursive_Pattern_Variable_Keeps_The_Region() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var arena = new Arena();
            object boxed = Node.New(arena, null, null);
            if (boxed is Node { } n)
            {
                s_node = {|PAT032:n|};
            }
        }
        """));

    [Fact]
    public Task A_Switch_Case_Pattern_Variable_Keeps_The_Region() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var arena = new Arena();
            object boxed = Node.New(arena, null, null);
            switch (boxed)
            {
                case Node n:
                    s_node = {|PAT032:n|};
                    break;
            }
        }
        """));

    [Fact]
    public Task A_Deconstructed_Local_Keeps_The_Region() => VerifyAnalyzerAsync(Regions.Members("""
        static void M()
        {
            using var arena = new Arena();
            var (a, b) = (Node.New(arena, null, null), 1);
            s_node = {|PAT032:a|};
        }
        """));

    // ---------------------------------------------------------------------------------------------
    // PAT034 on every kind of method
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public Task Annotations_Are_Checked_On_Explicit_Implementations_And_Local_Functions() => VerifyAnalyzerAsync(Regions.Members("""
        interface IMake { Node Make(Arena arena); }

        sealed class Maker : IMake
        {
            [return: RegionOf("nope")]
            Node IMake.{|PAT034:Make|}(Arena arena) => null!;
        }

        static void M()
        {
            [return: RegionOf("nope")]
            static Node {|PAT034:Local|}(Arena arena) => null!;

            using var arena = new Arena();
            Local(arena).Check();
        }
        """));
}
