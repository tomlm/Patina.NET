using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>The [Recyclable] factories (#33): ownership attributes, names that can't collide, required members.</summary>
public class RecyclableFactoryTests
{
    private const string Usings = """
        using System;
        using System.Diagnostics.CodeAnalysis;
        using System.IO;
        using Patina;
        using Patina.Runtime;

        """;

    // ---------------------------------------------------------------------------------------------
    // A factory takes ownership where its constructor does
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Pool_Factory_Takes_Ownership_Where_The_Constructor_Does()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + """
            [Recyclable]
            public sealed partial class Holder : IDisposable
            {
                [Owns] private Stream? _s;
                public Holder([Owns] Stream s) { _s = s; }
            }

            public static class Use
            {
                public static void Direct(string p)
                {
                    var fs = File.OpenRead(p);
                    using var h = new Holder(fs);
                }

                public static void Pooled(string p)
                {
                    var fs = File.OpenRead(p);
                    using var h = ObjectPool<Holder>.Shared.New(fs);
                }
            }
            """);

        Assert.DoesNotContain(diagnostics, d => d.Id is "PAT001" or "PAT002" or "PAT004");
    }

    [Fact]
    public void A_Factory_Keeps_A_Borrowed_Parameter_Borrowed()
        => GeneratorHarness.GenerateAndCompile(Usings + """
            [ArenaObject]
            public sealed partial class Node
            {
                public int Length;
                public Node([Borrowed] Node? other) { Length = other is null ? 0 : other.Length; }
            }
            """);

    // ---------------------------------------------------------------------------------------------
    // Names the factories add don't collide with the type's
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Type_Parameters_Named_Like_The_Factories_Own_Compile()
        => GeneratorHarness.GenerateAndCompile(Usings + """
            [Recyclable]
            public sealed partial class Cell<TSelf, TArena> : IDisposable
            {
                public TSelf? Self;
                public TArena? Arena;
                public Cell(TSelf self, TArena arena) { Self = self; Arena = arena; }
            }
            """);

    [Fact]
    public void A_Nested_Type_And_A_Top_Level_Type_With_The_Joined_Name_Compile()
        => GeneratorHarness.GenerateAndCompile(Usings + """
            public static partial class Outer
            {
                [Recyclable]
                public sealed partial class Node { public int Value; public Node(int value) { Value = value; } }
            }

            [Recyclable]
            public sealed partial class Outer_Node { public int Value; public Outer_Node(int value) { Value = value; } }
            """);

    [Fact]
    public void A_Generic_And_A_Plain_Type_Of_One_Name_Compile()
        => GeneratorHarness.GenerateAndCompile(Usings + """
            [Recyclable]
            public sealed partial class Box { public int Value; public Box(int value) { Value = value; } }

            [Recyclable]
            public sealed partial class Box<T> { public T? Value; public Box(T value) { Value = value; } }
            """);

    // ---------------------------------------------------------------------------------------------
    // Required members: a factory runs the constructor, never an object initializer
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Required_Members_Need_SetsRequiredMembers_On_The_Constructor()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Usings + """
            [Recyclable]
            public sealed partial class M1
            {
                public required int X { get; set; }
                public M1() { }
            }

            [Recyclable]
            public sealed partial class M2
            {
                public required int X { get; set; }

                [SetsRequiredMembers]
                public M2(int x) { X = x; }
            }
            """);

        var diagnostic = Assert.Single(diagnostics, d => d.Id == "PAT036");
        Assert.Contains("'X' is required", diagnostic.GetMessage());
        Assert.Contains("M1", diagnostic.GetMessage());
    }
}
