using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Patina.Generators.Tests;

/// <summary>
/// [Recyclable]: PAT036-PAT040, reported by the analyzer over code the generators have already run on; the region and
/// ownership rules over the generated factories' results; and how C# resolves <c>arena.New&lt;T&gt;(...)</c>.
/// </summary>
public class RecyclableDiagnosticTests
{
    private const string Usings = """
        using System;
        using System.IO;
        using Patina;
        using Patina.Runtime;

        """;

    private static async Task<string[]> IdsAsync(string source)
        => (await GeneratorHarness.AnalyzeAsync(Usings + source))
            .Select(d => d.Id)
            .ToArray();

    /// <summary>The compiler's own errors after generation (the analyzer's aside).</summary>
    private static string[] CompilerErrors(string source)
    {
        GeneratorHarness.Drive(GeneratorHarness.CreateCompilation(Usings + source), out var output);
        return output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).ToArray();
    }

    // ---------------------------------------------------------------------------------------------
    // PAT036-PAT038: what the generator can't take
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("[Recyclable] public sealed class Node { public Node() { } }", "is not partial")]
    [InlineData("public static class Outer { [Recyclable] public sealed partial class Node { } }", "which is not partial")]
    [InlineData("[Recyclable] public abstract partial class Node { }", "is abstract")]
    [InlineData("[Recyclable] public partial struct Node { }", "is a struct")]
    [InlineData("[Recyclable] public ref partial struct Node { }", "is a ref struct")]
    [InlineData("public static partial class Outer { [Recyclable] private sealed partial class Node { } }", "is private or protected")]
    public async Task PAT036_Invalid_Type(string source, string reason)
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + source);
        var diagnostic = Assert.Single(diagnostics, d => d.Id == "PAT036");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(reason, diagnostic.GetMessage());
    }

    [Fact]
    public async Task PAT037_Base_With_Fields_That_Is_Not_Recyclable()
        => Assert.Equal(new[] { "PAT037" }, await IdsAsync("""
            public class Base { public int Count; }

            [Recyclable]
            public sealed partial class Node : Base { }
            """));

    [Fact]
    public async Task PAT037_Not_Reported_For_A_Recyclable_Base_Or_One_Without_Fields()
        => Assert.Empty(await IdsAsync("""
            public abstract class Shape { public abstract double Area { get; } }

            [Recyclable]
            public partial class Square : Shape
            {
                public double Side;
                public override double Area => Side * Side;
            }

            [Recyclable]
            public sealed partial class Labeled : Square
            {
                public string Label = "";
            }
            """));

    [Fact]
    public async Task PAT038_No_Accessible_Constructor()
        => Assert.Equal(new[] { "PAT038" }, await IdsAsync("""
            [Recyclable]
            public sealed partial class Node
            {
                private Node() { }
            }
            """));

    // ---------------------------------------------------------------------------------------------
    // PAT039: NewObject skips the constructor
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task PAT039_NewObject_From_An_Arena_A_Pool_And_Generic_Code()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + """
            [Recyclable]
            public sealed partial class Node
            {
                public readonly int Key;
                public Node(int key) => Key = key;
            }

            public static class Use
            {
                public static void Run(ref Arena arena, InstancePool<Node> pool)
                {
                    var a = arena.NewObject<Node>();
                    var b = pool.NewObject();
                }

                public static Node Generic<TArena>(ref TArena arena) where TArena : struct, IArena
                    => arena.NewObject<Node>();
            }
            """);

        var messages = diagnostics.Where(d => d.Id == "PAT039").Select(d => d.GetMessage()).ToArray();
        Assert.Equal(3, messages.Length);
        Assert.Equal("'arena.NewObject<Node>()' hands out a Node as its last user left it and skips the constructor; use 'arena.New<Node>(...)'", messages[0]);
        Assert.Equal("'pool.NewObject()' hands out a Node as its last user left it and skips the constructor; use 'pool.New(...)'", messages[1]);
        Assert.Equal("'arena.NewObject<Node>()' hands out a Node as its last user left it and skips the constructor; use 'NodeRecycling.Construct(ref arena, ...)'", messages[2]);
        Assert.All(diagnostics.Where(d => d.Id == "PAT039"), d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    [Fact]
    public async Task PAT039_Not_Reported_For_A_Hand_Written_Recyclable_Or_The_Generated_Code()
        => Assert.DoesNotContain("PAT039", await IdsAsync("""
            public sealed class Manual : IRecyclable<Manual>
            {
                static Manual IRecyclable<Manual>.CreateBlank() => new();
                object? IRecyclable<Manual>.Home { get; set; }
            }

            [Recyclable]
            public sealed partial class Node { }

            public static class Use
            {
                public static void Run(ref Arena arena)
                {
                    var manual = arena.NewObject<Manual>();
                    var node = arena.New<Node>();
                }
            }
            """));

    // ---------------------------------------------------------------------------------------------
    // arena.New<T>(...): overload resolution and PAT040
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Parameterless_New_Binds_To_The_Generated_Extension_Not_Arena_New_Of_An_Unmanaged_Value()
    {
        var compilation = GeneratorHarness.CreateCompilation(Usings + """
            [Recyclable]
            public sealed partial class Node { }

            public static class Use
            {
                public static Node Run(ref Arena arena) => arena.New<Node>();
            }
            """);
        GeneratorHarness.Drive(compilation, out var output);
        GeneratorHarness.AssertClean(output);

        var tree = output.SyntaxTrees.First();
        var call = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        var method = (IMethodSymbol)output.GetSemanticModel(tree).GetSymbolInfo(call).Symbol!;
        Assert.Equal("NodeRecyclingExtensions", method.ContainingType.Name);
        Assert.Equal("Node", method.TypeArguments[0].Name);
    }

    private const string TwoUnrelatedTypes = """
        [Recyclable]
        public sealed partial class Node
        {
            public readonly string Made;
            public Node(int key) => Made = "Node(" + key + ")";
            public Node() => Made = "Node()";
        }

        [Recyclable]
        public sealed partial class Message
        {
            public readonly string Made;
            public Message(int id) => Made = "Message(" + id + ")";
            public Message() => Made = "Message()";
        }

        public static class Program
        {
            public static string Run()
            {
                var arena = new Arena();
                try
                {
                    using var nodePool = new InstancePool<Node>();
                    using var messagePool = new InstancePool<Message>();
                    return string.Join(" ",
                        arena.New<Node>(1).Made, arena.New<Message>(2).Made,
                        arena.New<Node>().Made, arena.New<Message>().Made,
                        nodePool.New(3).Made, messagePool.New(4).Made,
                        InstancePool<Node>.Shared.New(5).Made, InstancePool<Message>.Shared.New(6).Made,
                        nodePool.New().Made, messagePool.New().Made);
                }
                finally
                {
                    arena.Dispose();
                }
            }
        }
        """;

    [Fact]
    public void Unrelated_Types_With_The_Same_Constructor_Parameters_Bind_To_Their_Own_Factories()
    {
        // Every factory has the same parameter list (in Arena, int) or (in Arena); each one's IRecyclable<Node> or
        // IRecyclable<Message> constraint removes the other type's from overload resolution, so nothing is ambiguous.
        GeneratorHarness.Drive(GeneratorHarness.CreateCompilation(Usings + TwoUnrelatedTypes), out var output);
        GeneratorHarness.AssertClean(output);

        var tree = output.SyntaxTrees.First();
        var model = output.GetSemanticModel(tree);
        var factories = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(call => model.GetSymbolInfo(call).Symbol as IMethodSymbol)
            .Where(method => method is { Name: "New" })
            .Select(method => method!.ContainingType.Name + ":" + method.ReturnType.Name)
            .ToArray();
        Assert.Equal(
            new[]
            {
                "NodeRecyclingExtensions:Node", "MessageRecyclingExtensions:Message",
                "NodeRecyclingExtensions:Node", "MessageRecyclingExtensions:Message",
                "NodeRecyclingExtensions:Node", "MessageRecyclingExtensions:Message",
                "NodeRecyclingExtensions:Node", "MessageRecyclingExtensions:Message",
                "NodeRecyclingExtensions:Node", "MessageRecyclingExtensions:Message",
            },
            factories);

        Assert.Equal(
            "Node(1) Message(2) Node() Message() Node(3) Message(4) Node(5) Message(6) Node() Message()",
            GeneratorHarness.Execute(Usings + TwoUnrelatedTypes));
    }

    [Fact]
    public void New_For_A_Subclass_That_Is_Not_Recyclable_Does_Not_Compile()
        => Assert.Contains("CS1501", CompilerErrors("""
            [Recyclable]
            public partial class Node
            {
                public Node(int key) { }
            }

            public sealed class Sub : Node
            {
                public Sub(int key) : base(key) { }
            }

            public static class Use
            {
                public static Sub Run(ref Arena arena) => arena.New<Sub>(1);
            }
            """));

    [Fact]
    public async Task PAT040_New_For_A_Recyclable_Subclass_Without_A_Matching_Constructor()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + """
            [Recyclable]
            public partial class Node
            {
                public Node(int key) { }
            }

            [Recyclable]
            public sealed partial class Leaf : Node
            {
                public Leaf(int key, string name) : base(key) { }
            }

            public static class Use
            {
                public static Leaf Right(ref Arena arena) => arena.New<Leaf>(1, "a");

                public static Leaf Wrong(ref Arena arena) => arena.New<Leaf>(1);
            }
            """);

        var diagnostic = Assert.Single(diagnostics, d => d.Id == "PAT040");
        Assert.Equal("'New<Leaf>' resolves to Node's factory, which builds a Node with Node's constructor; 'Leaf' has no constructor taking these arguments", diagnostic.GetMessage());
    }

    // ---------------------------------------------------------------------------------------------
    // The region and ownership rules see the factories' results as they see NewObject's
    // ---------------------------------------------------------------------------------------------

    private const string ArenaNode = """
        [ArenaObject]
        [Recyclable]
        public sealed partial class Node
        {
            public readonly int Key;
            public Node? Next;
            public Node(int key, [StoredIn] Node? next = null) { Key = key; Next = next; }   // a public constructor declares it (PAT042)
        }

        """;

    [Fact]
    public async Task PAT035_Arena_Object_Used_After_Reset()
        => Assert.Equal(new[] { "PAT035" }, await IdsAsync(ArenaNode + """
            public static class Use
            {
                public static int Run()
                {
                    var arena = new Arena();
                    try
                    {
                        var node = arena.New<Node>(1);
                        arena.Reset();
                        return node.Key;
                    }
                    finally
                    {
                        arena.Dispose();
                    }
                }
            }
            """));

    [Fact]
    public async Task PAT032_Arena_Object_Escapes_To_A_Static()
        => Assert.Equal(new[] { "PAT032" }, await IdsAsync(ArenaNode + """
            public static class Use
            {
                private static Node? s_kept;

                public static void Run()
                {
                    using var arena = new Arena();
                    var node = arena.New<Node>(1);
                    s_kept = node;
                }
            }
            """));

    [Fact]
    public async Task Arena_Objects_Link_Inside_Their_Arena_And_A_Using_Arena_Works()
        => Assert.Empty(await IdsAsync(ArenaNode + """
            public static class Use
            {
                public static int Run()
                {
                    using var arena = new Arena();
                    var first = arena.New<Node>(1);
                    var second = arena.New<Node>(2, first);
                    return second.Next!.Key;
                }

                [return: RegionOf(nameof(arena))]
                public static Node Build<TArena>(ref TArena arena, int key) where TArena : struct, IArena
                    => NodeRecycling.Construct(ref arena, key);
            }
            """));

    private const string PooledMessage = """
        [Owned]
        [Recyclable]
        public sealed partial class Message : IDisposable, IAsyncDisposable
        {
            [Owns] private Stream _body;
            public Message(int length) => _body = new MemoryStream(new byte[length]);
        }

        """;

    [Fact]
    public async Task PAT001_Pool_Object_That_Is_Never_Disposed()
        => Assert.Equal(new[] { "PAT001" }, await IdsAsync(PooledMessage + """
            public static class Use
            {
                public static void Run()
                {
                    var message = InstancePool<Message>.Shared.New(16);
                }
            }
            """));

    [Fact]
    public async Task Pool_Objects_Are_Owned_Values_And_The_Pool_Is_Not_Copied()
        => Assert.Empty(await IdsAsync(PooledMessage + """
            public static class Use
            {
                public static void Run()
                {
                    using var pool = new InstancePool<Message>();
                    using var first = pool.New(16);
                    using var second = InstancePool<Message>.Shared.New(16);
                    Keep(pool.New(8));
                }

                private static void Keep([Owns] Message message) => message.Dispose();
            }
            """));
}
