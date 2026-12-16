using Microsoft.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>
/// <c>[NativeObject]</c>: a struct in native memory, used like a class through its generated handle. What the
/// generated code does at run time, what Patina reports about it (PAT032, PAT035, PAT043-PAT046), and its snapshot.
/// </summary>
public class NativeObjectTests
{
    private const string Usings = """
        using System;
        using Patina;
        using Patina.Runtime;
        using Patina.Runtime.Native;

        """;

    private const string TreeNode = """
        [NativeObject]
        public partial struct TreeNode
        {
            public TreeNodeRef Left, Right;
            public int Depth { get; set; }
            public readonly int Id;

            public TreeNode(TreeNodeRef left, TreeNodeRef right, int id = 0)
            {
                Left = left;
                Right = right;
                Id = id;
                Depth = left.IsNull ? 0 : left.Depth + 1;
            }

            public int Check() => 1 + (Left.IsNull ? 0 : Left.Check() + Right.Check());

            public void Swap()
            {
                var left = Left;
                Left = Right;
                Right = left;
            }

            public bool IsSelf([Borrowed] TreeNodeRef other) => Self == other;   // public: declared, and the handle forwards it
        }

        """;

    private static async Task<string[]> IdsAsync(string source)
        => (await GeneratorHarness.AnalyzeAsync(Usings + source)).Select(d => d.Id).ToArray();

    [Fact]
    public void A_Tree_Built_In_A_Native_Arena_Reads_Like_Class_Code()
    {
        var result = GeneratorHarness.Execute(Usings + TreeNode + """
            public static class Program
            {
                public static string Run()
                {
                    using var arena = new NativeArena();
                    var leaf = arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null, 7);
                    var other = arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null);
                    var root = arena.New<TreeNode>(leaf, other, 1);

                    var check = root.Check();                 // forwarded method, recursing through handles
                    var id = root.Left.Id;                    // a field, read through two handles
                    root.Depth = 42;                          // a property, written through the handle
                    root.Left = other;                        // a field, written through the handle (a ref property)
                    var written = root.Value.Left == other;   // the write landed in native memory
                    root.Swap();                              // a void method runs on the object itself
                    var swapped = root.Right == other && root.Left == other;
                    var self = root.IsSelf(root) && !root.IsSelf(leaf);
                    return $"{check} {id} {root.Depth} {written} {swapped} {self} {TreeNodeRef.Null.IsNull} {root.IsNull} {leaf.Depth}";
                }
            }
            """);

        Assert.Equal("3 7 42 True True True True False 0", result);
    }

    [Fact]
    public void The_Constructor_Runs_In_Place_From_Any_Native_Arena()
    {
        var result = GeneratorHarness.Execute(Usings + TreeNode + """
            public static class Program
            {
                public static string Run()
                {
                    var arena = new NativeArena();
                    try
                    {
                        var node = Build(ref arena, 3);
                        return $"{node.Check()} {node.Depth}";
                    }
                    finally
                    {
                        arena.Dispose();
                    }
                }

                static TreeNodeRef Build<TArena>(ref TArena arena, int depth)
                    where TArena : struct, IArena, INativeAllocator
                    => depth == 0
                        ? TreeNodeRef.Construct(ref arena, TreeNodeRef.Null, TreeNodeRef.Null)
                        : TreeNodeRef.Construct(ref arena, Build(ref arena, depth - 1), Build(ref arena, depth - 1));
            }
            """);

        Assert.Equal("15 3", result);
    }

    [Fact]
    public void A_Debug_Build_Throws_On_A_Handle_Used_After_Reset()
    {
        var result = GeneratorHarness.Execute(new[] { ("Test.cs", Usings + TreeNode + """
            public static class Program
            {
                public static string Run()
                {
                    using var arena = new NativeArena();
                    var node = arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null, 5);
                    var before = node.Id;
                    Reset(arena);
                    try
                    {
                        _ = node.Id;
                        return "no throw";
                    }
                    catch (StaleArenaObjectException)
                    {
                        return $"stale after {before}";
                    }
                }

                // Through a helper, so the analyzer's PAT035 doesn't see the reset; the run-time check still does.
                static void Reset(in NativeArena arena) => arena.Reset();
            }
            """) }, debug: true);

        Assert.Equal("stale after 5", result);
    }

    [Fact]
    public async Task A_Clean_Program_Has_No_Diagnostics()
        => Assert.Empty(await IdsAsync(TreeNode + """
            public static class Use
            {
                public static int Run()
                {
                    using var arena = new NativeArena();
                    var root = arena.New<TreeNode>(arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null), arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null));
                    return root.Check();
                }
            }
            """));

    [Fact]
    public async Task PAT032_A_Handle_Escapes_Its_Arena()
        => Assert.Equal(new[] { "PAT032" }, await IdsAsync(TreeNode + """
            public static class Use
            {
                static TreeNodeRef s_kept;

                public static void Run()
                {
                    using var arena = new NativeArena();
                    s_kept = arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null);
                }
            }
            """));

    [Fact]
    public async Task PAT035_A_Handle_Used_After_Reset()
        => Assert.Equal(new[] { "PAT035" }, await IdsAsync(TreeNode + """
            public static class Use
            {
                public static int Run()
                {
                    using var arena = new NativeArena();
                    var node = arena.New<TreeNode>(TreeNodeRef.Null, TreeNodeRef.Null);
                    arena.Reset();
                    return node.Check();
                }
            }
            """));

    [Theory]
    [InlineData("[NativeObject] public partial class Node { }", "it isn't a struct")]
    [InlineData("[NativeObject] public struct Node { }", "it isn't partial")]
    [InlineData("public partial class Outer { [NativeObject] public partial struct Node { } }", "it is nested")]
    [InlineData("[NativeObject] public partial struct Node<T> where T : unmanaged { }", "it is generic")]
    [InlineData("[NativeObject] public ref partial struct Node { }", "ref struct")]
    [InlineData("public struct NodeRef { } [NativeObject] public partial struct Node { }", "'NodeRef', the name of its handle, is already declared")]
    public async Task PAT043_Types_The_Generator_Cannot_Take(string source, string reason)
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + source);
        var pat043 = Assert.Single(diagnostics, d => d.Id == "PAT043");
        Assert.Contains(reason, pat043.GetMessage());
    }

    [Fact]
    public async Task PAT043_Without_Unsafe_Code()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + "[NativeObject] public partial struct Node { public int X; }", allowUnsafe: false);
        Assert.Contains("AllowUnsafeBlocks", Assert.Single(diagnostics, d => d.Id == "PAT043").GetMessage());
    }

    [Fact]
    public async Task PAT044_A_Managed_Field()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + "[NativeObject] public partial struct Node { public string Name; public int X; }");
        Assert.Contains("field 'Name' is a 'string'", Assert.Single(diagnostics, d => d.Id == "PAT044").GetMessage());
    }

    [Fact]
    public async Task PAT045_Another_Native_Object_By_Value()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + """
            [NativeObject] public partial struct Leaf { public int X; public Leaf(int x) => X = x; }
            [NativeObject] public partial struct Pair { public Leaf First; public LeafRef Second; public Pair(LeafRef second) { Second = second; } }
            """);
        Assert.Contains("use its handle 'LeafRef'", Assert.Single(diagnostics, d => d.Id == "PAT045").GetMessage());
    }

    [Fact]
    public async Task PAT046_From_A_Managed_Arena()
        => Assert.Equal(new[] { "PAT046", "PAT046" }, await IdsAsync(TreeNode + """
            public static class Use
            {
                public static int Run()
                {
                    using var arena = new Arena();
                    ref var node = ref arena.New<TreeNode>();
                    var nodes = arena.NewArray<TreeNode>(4);
                    return node.Check() + nodes.Length;
                }
            }
            """));

    [Fact]
    public Task Snapshot() => VerifyXunit.Verifier.Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Trees;

        [NativeObject]
        public partial struct Node
        {
            public NodeRef Next;
            public readonly int Key;
            internal int Count { get; private set; }

            public Node(int key, NodeRef next)
            {
                Key = key;
                Next = next;
            }

            public int Sum() => Key + (Next.IsNull ? 0 : Next.Sum());

            public void Bump(ref int total, int by = 1) => total += Key * by;
        }
        """));

    [Fact]
    public void A_Struct_With_Only_A_Parameterless_Constructor_Gets_Factories()
    {
        // #34: the implicit constructor (fields only) and an explicit parameterless one get Construct and the pool's New.
        var result = GeneratorHarness.Execute(Usings + """
            [NativeObject]
            public partial struct Counter
            {
                public int Count;
            }

            [NativeObject]
            public partial struct Started
            {
                public int Count;
                public Started() => Count = 7;
            }

            [NativeObject]
            public partial struct Slot : IDisposable
            {
                public int Count;
            }

            public static class Program
            {
                public static string Run()
                {
                    var arena = new NativeArena();
                    try
                    {
                        var counter = CounterRef.Construct(ref arena);
                        counter.Count = 3;
                        var started = StartedRef.Construct(ref arena);

                        using var pool = new NativeObjectPool<Slot>(capacity: 1);
                        var first = pool.New();
                        first.Count = 5;
                        first.Dispose();
                        var again = pool.New();         // the same slot, built again: cleared, not 5
                        var result = $"{counter.Count} {started.Count} {again.Count}";
                        again.Dispose();
                        return result;
                    }
                    finally
                    {
                        arena.Dispose();
                    }
                }
            }
            """);

        Assert.Equal("3 7 0", result);
    }

    [Fact]
    public void A_Forwarder_Carries_The_Methods_Attributes()
    {
        // #34: a consumer in another assembly sees the handle's methods, so they need the struct method's attributes.
        GeneratorHarness.Drive(GeneratorHarness.CreateCompilation(Usings + """
            [NativeObject]
            public partial struct Maker
            {
                public int Seed;

                [NoGC]
                public int Peek() => Seed;

                [return: Owned]
                public System.IO.MemoryStream Make() => new System.IO.MemoryStream();
            }
            """), out var output);
        GeneratorHarness.AssertClean(output);

        var handle = output.GetTypeByMetadataName("MakerRef")!;
        Assert.Contains(handle.GetMembers("Peek").Single().GetAttributes(), a => a.AttributeClass!.Name == "NoGCAttribute");
        Assert.Contains(((IMethodSymbol)handle.GetMembers("Make").Single()).GetReturnTypeAttributes(), a => a.AttributeClass!.Name == "OwnedAttribute");
    }

    [Fact]
    public void A_Handle_Made_From_Some_Other_Pointer_Throws_Instead_Of_Reading_A_Header_That_Isnt_There()
    {
        // #34: the handle's pointer constructor is internal, so code in the same assembly can wrap any pointer.
        var result = GeneratorHarness.Execute(new[] { ("Test.cs", Usings + """
            [NativeObject]
            public partial struct Counter
            {
                public int Count;
            }

            [NativeObject]
            public partial struct Slot : IDisposable
            {
                public int Count;
            }

            public static unsafe class Program
            {
                public static string Run()
                {
                    var counters = stackalloc Counter[2];
                    var slots = stackalloc Slot[2];
                    var counter = new CounterRef(&counters[1]);   // not from an arena: no generation after it
                    var slot = new SlotRef(&slots[1]);            // not from a pool: no header before it
                    return Try(() => _ = counter.Count) + " " + Try(() => slot.Dispose());
                }

                static string Try(Action action)
                {
                    try
                    {
                        action();
                        return "no throw";
                    }
                    catch (InvalidOperationException e) when (e.Message.Contains("didn't come from a pool or a native arena"))
                    {
                        return "refused";
                    }
                }
            }
            """) }, debug: true);

        Assert.Equal("refused refused", result);
    }
}
