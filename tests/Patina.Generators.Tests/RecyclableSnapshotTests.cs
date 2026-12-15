using System.Threading.Tasks;
using static VerifyXunit.Verifier;

namespace Patina.Generators.Tests;

/// <summary>Snapshots of the code generated for <c>[Recyclable]</c> classes. Every case must also compile with no warnings.</summary>
public class RecyclableSnapshotTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using Patina;
        using Patina.Runtime;

        """;

    [Fact]
    public Task Node() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Demo;

        [Recyclable]
        public partial class Node
        {
            public readonly int Key;
            public Node? Next;
            public List<int> Tags = new();

            public Node(int key, Node? next = null) { Key = key; Next = next; }
        }

        public static class Use
        {
            public static int Run()
            {
                using var arena = new Arena();
                var n = arena.New<Node>(1);
                var p = arena.New<Node>(2, n);
                using var pool = new InstancePool<Node>();
                var m = pool.New(3);
                return n.Key + p.Key + m.Key;
            }
        }
        """));

    [Fact]
    public Task Base_And_Derived() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Demo;

        [Recyclable]
        public partial class Shape
        {
            public string Name { get; }
            public Shape(string name) => Name = name;
        }

        [Recyclable]
        public sealed partial class Circle : Shape
        {
            public double Radius { get; init; }
            public Circle(double radius) : base("circle") => Radius = radius;
        }
        """));

    [Fact]
    public Task Generic_And_Nested() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Demo;

        public static partial class Outer
        {
            [Recyclable]
            internal sealed partial class Cell<T>
                where T : notnull
            {
                public T Value;
                public event EventHandler? Changed;
                internal Cell(T value, int @class = -1, string name = "a\"b", DayOfWeek day = DayOfWeek.Monday) { Value = value; Changed?.Invoke(this, EventArgs.Empty); }
            }
        }
        """));

    [Fact]
    public Task Declared_Disposable() => Verify(GeneratorHarness.GenerateAndCompile(Usings + """
        namespace Demo;

        [Owned]
        [Recyclable]
        public sealed partial class Message : IDisposable, IAsyncDisposable
        {
            [Owns] private Stream _body;
            public int Id { get; }

            public Message(int id) { Id = id; _body = new MemoryStream(); }
        }

        [Owned]
        [Recyclable]
        public sealed partial class Empty : IDisposable
        {
        }
        """));
}
