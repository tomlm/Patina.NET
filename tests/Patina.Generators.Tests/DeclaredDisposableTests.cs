using System.Linq;
using System.Threading.Tasks;

namespace Patina.Generators.Tests;

/// <summary>
/// The signal for generated disposal: a type that lists IDisposable / IAsyncDisposable in its own declaration and writes no
/// Dispose of its own gets one generated; Patina never adds the interface by itself.
/// </summary>
public class DeclaredDisposableTests
{
    private const string Recorder = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;
        using Patina;
        using Patina.Runtime;

        public static class Log
        {
            public static readonly List<string> Entries = new();
            public static string Text => string.Join(",", Entries);
        }

        public sealed class Recorder : IDisposable, IAsyncDisposable
        {
            private readonly string _name;
            public Recorder(string name) => _name = name;
            public void Dispose() => Log.Entries.Add(_name);
            public ValueTask DisposeAsync() { Log.Entries.Add("async:" + _name); return default; }
        }

        """;

    private static async Task<string[]> IdsAsync(string source)
        => (await GeneratorHarness.AnalyzeAsync(Recorder + source))
            .Select(d => d.Id)
            .Where(id => id.StartsWith("PAT", System.StringComparison.Ordinal))
            .ToArray();

    [Fact]
    public void IDisposable_Without_Dispose_Generates_It()
        => Assert.Equal("b,a", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                [Owns] readonly Recorder _b = new("b");
            }

            public static class Program
            {
                public static string Run()
                {
                    new Owner().Dispose();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void IAsyncDisposable_Without_DisposeAsync_Generates_It()
        => Assert.Equal("async:b,async:a", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IAsyncDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                [Owns] readonly Recorder _b = new("b");
            }

            public static class Program
            {
                public static async Task<string> Run()
                {
                    await new Owner().DisposeAsync();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Both_Interfaces_Generate_Both()
        => Assert.Equal("a|async:a", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable, IAsyncDisposable
            {
                [Owns] readonly Recorder _a = new("a");
            }

            public static class Program
            {
                public static async Task<string> Run()
                {
                    new Owner().Dispose();
                    var sync = Log.Text;
                    Log.Entries.Clear();
                    await new Owner().DisposeAsync();
                    return sync + "|" + Log.Text;
                }
            }
            """));

    [Fact]
    public void A_Class_Disposes_Once()
        => Assert.Equal("a", GeneratorHarness.Execute(Recorder + """
            [Owned]
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
            }

            public static class Program
            {
                public static string Run()
                {
                    var owner = new Owner();
                    owner.Dispose();
                    owner.Dispose();               // the Interlocked flag: nothing released twice
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void A_Struct_Dispose_Clears_So_A_Second_Dispose_Releases_Nothing()
        => Assert.Equal("a|a", GeneratorHarness.Execute(Recorder + """
            [Owned]
            public partial struct Frame : IDisposable
            {
                [Owns] Recorder? _a;
                public Frame([Owns] Recorder a) => _a = a;
            }

            public static class Program
            {
                public static string Run()
                {
                    var frame = new Frame(new Recorder("a"));
                    frame.Dispose();
                    frame.Dispose();
                    var once = Log.Text;

                    Log.Entries.Clear();
                    var given = new Frame(new Recorder("a"));
                    var taken = Own.Give(given);      // clears 'given'
                    given.Dispose();                  // empty: releases nothing
                    taken.Dispose();
                    return once + "|" + Log.Text;
                }
            }
            """));

    [Fact]
    public void A_Partial_Declaration_Still_Asks()
        => Assert.Equal("a", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner
            {
                [Owns] readonly Recorder _a = new("a");
                public partial void Dispose();
            }

            public static class Program
            {
                public static string Run()
                {
                    ((IDisposable)new Owner()).Dispose();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Owns_On_A_Disposable_Base_Overrides_Dispose_Bool()
        => Assert.Equal("d,b", GeneratorHarness.Execute(Recorder + """
            public partial class Base : IDisposable
            {
                [Owns] readonly Recorder _b = new("b");
            }

            public sealed partial class Derived : Base
            {
                [Owns] readonly Recorder _d = new("d");
            }

            public static class Program
            {
                public static string Run()
                {
                    new Derived().Dispose();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public async Task A_User_Dispose_Is_The_Users()
    {
        var output = GeneratorHarness.Drive(GeneratorHarness.CreateCompilation(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                public void Dispose() => _a.Dispose();
            }
            """), out _).GetRunResult();
        Assert.Empty(output.GeneratedTrees);
        Assert.Empty(await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                public void Dispose() => _a.Dispose();
            }
            """));
    }

    [Fact]
    public async Task A_Generated_Dispose_Releases_A_RentedArray_Field()
        => Assert.Empty(await IdsAsync("""
            [Owned]
            public sealed partial class Generated : IDisposable
            {
                [Owns] private RentedArray<byte> _scratch = ArrayPool<byte>.Shared.New(4096);
            }
            """));

    [Fact]
    public async Task An_Empty_User_Dispose_Is_Not_A_Request()
        => Assert.Equal(new[] { "PAT006" }, await IdsAsync("""
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                public void Dispose() { }
            }
            """));

    [Fact]
    public async Task Owns_Without_IDisposable_Is_PAT006()
        => Assert.Equal(new[] { "PAT006" }, await IdsAsync("""
            public sealed partial class Owner
            {
                [Owns] readonly Recorder _a = new("a");
            }
            """));

    [Fact]
    public async Task Owned_IDisposable_With_Nothing_To_Release_Is_PAT014()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Recorder + """
            [Owned]
            public sealed partial class Owner : IDisposable
            {
            }
            """);
        var pat014 = Assert.Single(diagnostics, d => d.Id == "PAT014");
        Assert.Contains("nothing to generate", pat014.GetMessage());
    }

    [Fact]
    public async Task Not_Partial_Is_PAT014()
        => Assert.Equal(new[] { "PAT014" }, await IdsAsync("""
            public sealed class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
            }
            """));

    [Fact]
    public void Recyclable_With_No_Owns_Returns_To_Its_Pool()
        => Assert.Equal("True", GeneratorHarness.Execute(Recorder + """
            [Recyclable]
            public sealed partial class Message : IDisposable
            {
                public int Id;
                public Message(int id) => Id = id;
            }

            public static class Program
            {
                public static string Run()
                {
                    var pool = new ObjectPool<Message>(4);
                    var first = pool.New(1);
                    first.Dispose();               // back to the pool
                    var second = pool.New(2);
                    return (ReferenceEquals(first, second) && second.Id == 2).ToString();
                }
            }
            """));

    [Fact]
    public void Recyclable_With_Owns_Releases_Them_Then_Returns_To_Its_Pool()
        => Assert.Equal("a,True", GeneratorHarness.Execute(Recorder + """
            [Recyclable]
            public sealed partial class Message : IDisposable
            {
                [Owns] Recorder? _body;
                public Message([Owns] Recorder body) => _body = body;
            }

            public static class Program
            {
                public static string Run()
                {
                    var pool = new ObjectPool<Message>(4);
                    var first = pool.New(new Recorder("a"));
                    first.Dispose();
                    var second = pool.New(new Recorder("b"));
                    return Log.Text + "," + ReferenceEquals(first, second);
                }
            }
            """));

    [Fact]
    public async Task Recyclable_Without_IDisposable_In_An_Arena_Is_Clean()
        => Assert.Empty(await IdsAsync("""
            [Recyclable]
            public sealed partial class Node
            {
                public Node? Next;
                public Node(Node? next) => Next = next;
            }

            public static class Program
            {
                public static int Run()
                {
                    using var arena = new Arena();
                    var node = arena.New<Node>(arena.New<Node>((Node?)null));
                    return node.Next is null ? 0 : 1;
                }
            }
            """));

    [Fact]
    public async Task PAT047_Owns_On_An_Arena_Only_Recyclable()
    {
        var diagnostics = await GeneratorHarness.AnalyzeAsync(Recorder + """
            [Recyclable]
            public sealed partial class Node
            {
                [Owns] Recorder? _body;
                public Node([Owns] Recorder body) => _body = body;
            }
            """);
        var pat047 = Assert.Single(diagnostics, d => d.Id == "PAT047");
        Assert.Contains("'_body' is [Owns], but 'Node' is [Recyclable] and not IDisposable", pat047.GetMessage());
        Assert.DoesNotContain(diagnostics, d => d.Id == "PAT006");
    }

    [Fact]
    public async Task PAT047_Owns_On_An_ArenaObject()
        => Assert.Equal(new[] { "PAT047" }, await IdsAsync("""
            [ArenaObject]
            public sealed partial class Cell
            {
                [Owns] Recorder? _body;
            }
            """));

    [Fact]
    public async Task PAT014_Says_In_A_Property_When_The_Fix_Is_Partial()
    {
        // The make-partial fix reads the property, not the message (#23).
        var diagnostic = Assert.Single(await GeneratorHarness.AnalyzeAsync(Recorder + """
            public sealed class NotPartial : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
            }
            """), d => d.Id == "PAT014");

        Assert.Equal("NotPartial", diagnostic.Properties["Patina.Reason"]);
    }
}
