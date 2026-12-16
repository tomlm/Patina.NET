using System.Linq;

namespace Patina.Generators.Tests;

/// <summary>
/// The generated Dispose when things go wrong or get reused (#32): a throwing release, a pooled object's finalizer, a
/// record's equality.
/// </summary>
public class DisposeRobustnessTests
{
    private const string Recorder = """
        using System;
        using System.Collections.Generic;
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
            private readonly bool _throws;
            public Recorder(string name, bool throws = false) { _name = name; _throws = throws; }
            public void Dispose() { Log.Entries.Add(_name); if (_throws) throw new InvalidOperationException(_name); }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }

        """;

    // ---------------------------------------------------------------------------------------------
    // One throwing release doesn't strand the rest; the first exception comes out at the end
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Every_Member_Is_Released_When_One_Throws()
        => Assert.Equal("c,b,a,threw b", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                [Owns] readonly Recorder _b = new("b", throws: true);
                [Owns] readonly Recorder _c = new("c");
            }

            public static class Program
            {
                public static string Run()
                {
                    try { new Owner().Dispose(); }
                    catch (InvalidOperationException e) { Log.Entries.Add("threw " + e.Message); }
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void The_Base_Is_Disposed_When_A_Member_Throws()
        => Assert.Equal("d,base,threw d", GeneratorHarness.Execute(Recorder + """
            public class Base : IDisposable
            {
                public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
                protected virtual void Dispose(bool disposing) => Log.Entries.Add("base");
            }

            public partial class Derived : Base
            {
                [Owns] readonly Recorder _d = new("d", throws: true);
            }

            public static class Program
            {
                public static string Run()
                {
                    try { new Derived().Dispose(); }
                    catch (InvalidOperationException e) { Log.Entries.Add("threw " + e.Message); }
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void The_First_Exception_Is_The_One_Rethrown_And_Async_Disposal_Does_The_Same()
        => Assert.Equal("c,b,a,threw c", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IAsyncDisposable
            {
                [Owns] readonly Recorder _a = new("a", throws: true);
                [Owns] readonly Recorder _b = new("b");
                [Owns] readonly Recorder _c = new("c", throws: true);
            }

            public static class Program
            {
                public static string Run()
                {
                    try { new Owner().DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    catch (InvalidOperationException e) { Log.Entries.Add("threw " + e.Message); }
                    return Log.Text;
                }
            }
            """));

    // ---------------------------------------------------------------------------------------------
    // A pooled class with a finalizer: suppressed before it goes back, registered again when reused
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Pooled_Class_With_Native_Memory_Gets_Its_Finalizer_Back()
    {
        var driver = GeneratorHarness.GenerateAndCompile(Recorder + """
            [Recyclable]
            public sealed partial class Block : IDisposable
            {
                [Owns] private nint _memory;
                public Block(nint memory) { _memory = memory; }
            }
            """);

        var sources = driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()).ToArray();
        var dispose = sources.Single(s => s.Contains("public void Dispose()"));
        Assert.True(dispose.IndexOf("SuppressFinalize", System.StringComparison.Ordinal) < dispose.IndexOf("ReturnToPool", System.StringComparison.Ordinal),
            "SuppressFinalize must come before the object goes back to its pool:\n" + dispose);
        Assert.Contains(sources, s => s.Contains("if (self._patinaDisposed != 0) global::System.GC.ReRegisterForFinalize(self);"));
    }

    // ---------------------------------------------------------------------------------------------
    // A record's disposed flag isn't part of its equality
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Disposed_Record_Still_Equals_A_Live_One_And_A_Copy_Shares_The_Release()
        => Assert.Equal("equal before,r,equal after,copy released nothing", GeneratorHarness.Execute(Recorder + """
            public sealed partial record Pair(string Name) : IDisposable
            {
                [Owns] public Recorder? Resource { get; init; }
            }

            public static class Program
            {
                public static string Run()
                {
                    var recorder = new Recorder("r");
                    var a = new Pair("x") { Resource = recorder };
                    var b = new Pair("x") { Resource = recorder };
                    if (a == b) Log.Entries.Add("equal before");
                    var copy = a with { };
                    a.Dispose();
                    if (a == b) Log.Entries.Add("equal after");
                    var count = Log.Entries.Count;
                    copy.Dispose();
                    Log.Entries.Add(Log.Entries.Count == count ? "copy released nothing" : "copy released again");
                    return Log.Text;
                }
            }
            """));
}
