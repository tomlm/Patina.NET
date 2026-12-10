namespace Patina.Generators.Tests;

/// <summary>Compiles generated code, runs it, and checks what was released, in what order, and how often.</summary>
public class BehaviorTests
{
    private const string Recorder = """
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using Patina;

        public static class Log
        {
            public static readonly List<string> Entries = new();
            public static string Text => string.Join(",", Entries);
        }

        public sealed class Recorder : IDisposable
        {
            private readonly string _name;
            public Recorder(string name) => _name = name;
            public void Dispose() => Log.Entries.Add(_name);
        }

        public sealed class AsyncRecorder : IDisposable, IAsyncDisposable
        {
            private readonly string _name;
            public AsyncRecorder(string name) => _name = name;
            public void Dispose() => Log.Entries.Add("sync:" + _name);
            public ValueTask DisposeAsync() { Log.Entries.Add("async:" + _name); return default; }
        }

        """;

    [Fact]
    public void Releases_In_Reverse_Declaration_Order_After_The_Hook()
        => Assert.Equal("hook,c,b,a", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                [Owns] readonly Recorder _b = new("b");
                readonly Recorder _borrowed = new("borrowed");
                [Owns] readonly Recorder _c = new("c");
                public partial void Dispose();
                partial void OnDisposing() => Log.Entries.Add("hook");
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
    public void Partial_Files_Order_By_Path_Then_Position()
        => Assert.Equal("b2,b1,a2,a1", GeneratorHarness.Execute(new[]
        {
            ("B.cs", """
                using Patina;
                public sealed partial class Owner
                {
                    [Owns] readonly Recorder _b1 = new("b1");
                    [Owns] readonly Recorder _b2 = new("b2");
                }
                """),
            ("A.cs", Recorder + """
                public sealed partial class Owner : IDisposable
                {
                    [Owns] readonly Recorder _a1 = new("a1");
                    [Owns] readonly Recorder _a2 = new("a2");
                    public partial void Dispose();
                }

                public static class Program
                {
                    public static string Run()
                    {
                        new Owner().Dispose();
                        return Log.Text;
                    }
                }
                """),
        }));

    [Fact]
    public void Dispose_Is_Idempotent()
        => Assert.Equal("b,a|True", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                [Owns] readonly Recorder _b = new("b");
                public partial void Dispose();
                public bool Disposed => IsDisposed;
            }

            public static class Program
            {
                public static string Run()
                {
                    var owner = new Owner();
                    owner.Dispose();
                    owner.Dispose();
                    owner.Dispose();
                    return Log.Text + "|" + owner.Disposed;
                }
            }
            """));

    [Fact]
    public void ThrowIfDisposed_Throws_After_Dispose()
        => Assert.Equal("ok,ObjectDisposedException", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] readonly Recorder _a = new("a");
                public partial void Dispose();
                public string Use() { ThrowIfDisposed(); return "ok"; }
            }

            public static class Program
            {
                public static string Run()
                {
                    var owner = new Owner();
                    var first = owner.Use();
                    owner.Dispose();
                    try { owner.Use(); return "no exception"; }
                    catch (ObjectDisposedException e) { return first + "," + e.GetType().Name; }
                }
            }
            """));

    [Fact]
    public void Derived_Releases_Its_Fields_Then_The_Base()
        => Assert.Equal("d2,d1,b2,b1", GeneratorHarness.Execute(Recorder + """
            public partial class Base : IDisposable
            {
                [Owns] readonly Recorder _b1 = new("b1");
                [Owns] readonly Recorder _b2 = new("b2");
                public partial void Dispose();
            }

            [Owned(AutoDispose = true)]
            public sealed partial class Derived : Base
            {
                [Owns] readonly Recorder _d1 = new("d1");
                [Owns] readonly Recorder _d2 = new("d2");
            }

            public static class Program
            {
                public static string Run()
                {
                    var derived = new Derived();
                    derived.Dispose();
                    derived.Dispose();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Async_Awaits_Async_Fields_And_Disposes_The_Rest()
        => Assert.Equal("async:y,x,async:w", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IAsyncDisposable
            {
                [Owns] readonly AsyncRecorder _w = new("w");
                [Owns] readonly Recorder _x = new("x");
                [Owns] readonly AsyncRecorder _y = new("y");
                public partial ValueTask DisposeAsync();
            }

            public static class Program
            {
                public static async Task<string> Run()
                {
                    var owner = new Owner();
                    await owner.DisposeAsync();
                    await owner.DisposeAsync();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Owned_Collections_Release_Every_Element()
        => Assert.Equal("a,b,k1,k2,s0,sync:q,async:q", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable
            {
                [Owns] public readonly Recorder?[] Slots = new Recorder?[2];
                [Owns] public readonly Dictionary<string, Recorder> ByKey = new();
                [Owns] public readonly List<Recorder> Items = new();
                public partial void Dispose();
            }

            public sealed partial class AsyncOwner : IDisposable, IAsyncDisposable
            {
                [Owns] public readonly List<AsyncRecorder> Items = new();
                public partial void Dispose();
                public partial ValueTask DisposeAsync();
            }

            public static class Program
            {
                public static async Task<string> Run()
                {
                    var owner = new Owner();
                    owner.Items.Add(new Recorder("a"));
                    owner.Items.Add(new Recorder("b"));
                    owner.ByKey["one"] = new Recorder("k1");
                    owner.ByKey["two"] = new Recorder("k2");
                    owner.Slots[0] = new Recorder("s0");
                    owner.Dispose();
                    owner.Dispose();

                    var sync = new AsyncOwner();
                    sync.Items.Add(new AsyncRecorder("q"));
                    sync.Dispose();

                    var async = new AsyncOwner();
                    async.Items.Add(new AsyncRecorder("q"));
                    await async.DisposeAsync();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Sync_And_Async_Share_The_Flag()
        => Assert.Equal("sync:y,x", GeneratorHarness.Execute(Recorder + """
            public sealed partial class Owner : IDisposable, IAsyncDisposable
            {
                [Owns] readonly Recorder _x = new("x");
                [Owns] readonly AsyncRecorder _y = new("y");
                public partial void Dispose();
                public partial ValueTask DisposeAsync();
            }

            public static class Program
            {
                public static async Task<string> Run()
                {
                    var owner = new Owner();
                    owner.Dispose();
                    await owner.DisposeAsync();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Pooled_Arrays_Go_Back_To_Their_Pool()
        => Assert.Equal("returned:16", GeneratorHarness.Execute(Recorder + """
            public sealed class RecordingPool : ArrayPool<byte>
            {
                public override byte[] Rent(int minimumLength) => new byte[minimumLength];
                public override void Return(byte[] array, bool clearArray = false) => Log.Entries.Add("returned:" + array.Length);
            }

            public sealed partial class Owner : IDisposable
            {
                readonly RecordingPool _pool = new();
                [Owns(Pool = nameof(_pool))] readonly byte[] _buffer;
                public Owner() { _buffer = _pool.Rent(16); }
                public partial void Dispose();
            }

            public static class Program
            {
                public static string Run()
                {
                    var owner = new Owner();
                    owner.Dispose();
                    owner.Dispose();
                    return Log.Text;
                }
            }
            """));

    [Fact]
    public void Custom_Release_Methods_Are_Called()
        => Assert.Equal("free:7,close", GeneratorHarness.Execute(Recorder + """
            public sealed class Channel { public void Close() => Log.Entries.Add("close"); }

            public sealed partial class Owner : IDisposable
            {
                [Owns(Release = nameof(Channel.Close))] readonly Channel _channel = new();
                [Owns(Release = nameof(Free))] readonly int _handle = 7;
                static void Free(int handle) => Log.Entries.Add("free:" + handle);
                public partial void Dispose();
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
    public void Native_Memory_Is_Freed()
        => Assert.Equal("freed", GeneratorHarness.Execute(Recorder + """
            public sealed unsafe partial class Owner : IDisposable
            {
                [Owns] void* _block = System.Runtime.InteropServices.NativeMemory.Alloc(64);
                public partial void Dispose();
            }

            public static class Program
            {
                public static string Run()
                {
                    var owner = new Owner();
                    owner.Dispose();
                    owner.Dispose(); // a double free would crash the test host
                    return "freed";
                }
            }
            """));
}
