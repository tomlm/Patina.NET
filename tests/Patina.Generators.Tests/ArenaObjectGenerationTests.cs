using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>
/// <c>[ArenaObject]</c> on a class implies <c>[Recyclable]</c>: the same generated plumbing, and the same PAT036-PAT038,
/// naming the attribute the class carries. An <c>[ArenaObject]</c> struct gets none of it.
/// </summary>
public class ArenaObjectGenerationTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using Patina;
        using Patina.Runtime;

        """;

    private const string Node = """
        namespace Demo;

        ATTRIBUTES
        public sealed partial class Node
        {
            public readonly int Key;
            public Node? Next;
            public List<int> Tags = new();

            public Node(int key, [StoredIn] Node? next = null) { Key = key; Next = next; }
        }

        """;

    private static string[] Generated(string attributes)
    {
        var driver = GeneratorHarness.GenerateAndCompile(Usings + Node.Replace("ATTRIBUTES", attributes));
        return driver.GetRunResult().GeneratedTrees
            .OrderBy(t => t.FilePath, System.StringComparer.Ordinal)
            .Select(t => System.IO.Path.GetFileName(t.FilePath) + " => " + t.GetText())
            .ToArray();
    }

    private static async Task<string[]> MessagesAsync(string source)
        => (await GeneratorHarness.AnalyzeAsync(Usings + source)).Select(d => d.Id + ": " + d.GetMessage()).ToArray();

    [Fact]
    public void ArenaObject_Alone_Generates_What_Both_Attributes_Did()
    {
        var both = Generated("[ArenaObject, Recyclable]");
        var alone = Generated("[ArenaObject]");
        Assert.NotEmpty(alone);
        Assert.Equal(both, alone);
    }

    [Fact]
    public void The_Factories_Run_The_Constructor_On_A_Recycled_Object()
        => Assert.Equal("1 2 1 True", GeneratorHarness.Execute(Usings + """
            [ArenaObject]
            public sealed partial class Node
            {
                public readonly int Key;
                public Node? Next;
                public List<int> Tags = new();

                public Node(int key, [StoredIn] Node? next = null) { Key = key; Next = next; Tags.Add(key); }
            }

            public static class Program
            {
                public static string Run()
                {
                    using var arena = new Arena();
                    var first = arena.New<Node>(1);
                    var second = arena.New<Node>(2, first);
                    var reused = first;
                    arena.Reset();
                    var again = arena.New<Node>(1);
                    return $"{first.Key} {second.Key} {again.Tags.Count} {ReferenceEquals(again, reused)}";
                }
            }
            """));

    [Fact]
    public async Task PAT036_And_PAT038_Name_ArenaObject()
    {
        var notPartial = await MessagesAsync("""
            [ArenaObject]
            public sealed class Node { }
            """);
        Assert.Contains("PAT036: [ArenaObject] type 'Node' is not partial; declare it 'partial' so the generator can add the factories", notPartial);

        var noConstructor = await MessagesAsync("""
            [ArenaObject]
            public sealed partial class Node { private Node() { } }
            """);
        Assert.Contains("PAT038: [ArenaObject] type 'Node' has no public or internal constructor for the generated factories to run", noConstructor);
    }

    [Fact]
    public async Task PAT037_An_ArenaObject_Base_Counts_As_Recyclable()
        => Assert.DoesNotContain(await MessagesAsync("""
            [ArenaObject]
            public partial class Shape
            {
                public string Name = "";
                public Shape(string name) => Name = name;
            }

            [ArenaObject]
            public sealed partial class Circle : Shape
            {
                public double Radius;
                public Circle(string name, double radius) : base(name) => Radius = radius;
            }

            [Recyclable]
            public sealed partial class Square : Shape, IDisposable
            {
                public Square(string name) : base(name) { }
            }
            """), m => m.StartsWith("PAT037"));

    [Fact]
    public async Task PAT037_Names_ArenaObject_For_A_Base_With_Fields()
        => Assert.Contains(
            "PAT037: [ArenaObject] type 'Node' derives from 'Base', which declares instance fields and isn't [Recyclable] or [ArenaObject]; mark 'Base' [ArenaObject] (and partial) too, or derive from a class without fields",
            await MessagesAsync("""
                public class Base { public int Count; }

                [ArenaObject]
                public sealed partial class Node : Base { }
                """));

    [Fact]
    public async Task PAT049_An_ArenaObject_Class_In_An_ObjectPool()
    {
        var messages = await MessagesAsync("""
            [ArenaObject]
            public sealed partial class Node
            {
                public int Key;
                public Node(int key) => Key = key;
            }

            public static class Use
            {
                public static int Run()
                {
                    using var pool = new ObjectPool<Node>();
                    var shared = ObjectPool<Node>.Shared.New(2);
                    return pool.New(1).Key + shared.Key;
                }
            }
            """);
        var pat049 = messages.Where(m => m.StartsWith("PAT049")).ToArray();
        Assert.Equal(2, pat049.Length);
        Assert.All(pat049, m => Assert.Equal(
            "PAT049: 'Node' is an [ArenaObject] class, but ObjectPool<Node> hands out objects that no arena owns; use separate types for arena and pool use",
            m));
    }

    [Fact]
    public async Task PAT049_Not_For_A_Recyclable_Class_Or_An_Arena()
        => Assert.DoesNotContain(await MessagesAsync("""
            [ArenaObject]
            public sealed partial class Node
            {
                public int Key;
                public Node(int key) => Key = key;
            }

            [Recyclable]
            public sealed partial class Message : IDisposable
            {
                public int Id;
                public Message(int id) => Id = id;
            }

            public static class Use
            {
                public static int Run()
                {
                    using var arena = new Arena();
                    using var message = ObjectPool<Message>.Shared.New(2);
                    return arena.New<Node>(1).Key + message.Id;
                }
            }
            """), m => m.StartsWith("PAT049"));

    [Fact]
    public void An_ArenaObject_Struct_Gets_No_Recycling()
    {
        var driver = GeneratorHarness.GenerateAndCompile(Usings + """
            [ArenaObject]
            public struct Cell
            {
                public int Value;
            }
            """);
        Assert.Empty(driver.GetRunResult().GeneratedTrees);
    }
}
