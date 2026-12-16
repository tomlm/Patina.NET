using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Patina.Cli.Tests;

/// <summary>Compiles a small library, drafts its manifest from the IL, and checks the facts.</summary>
public class ManifestGeneratorTests
{
    [Fact]
    public void Owning_Constructors_Follow_LeaveOpen_And_Chaining()
    {
        var facts = Draft("""
            public sealed class Reader : IDisposable
            {
                private readonly Stream _stream;
                private readonly bool _closable;

                public Reader(Stream stream) : this(stream, leaveOpen: false) { }

                public Reader(Stream stream, bool leaveOpen)
                {
                    _stream = stream ?? throw new ArgumentNullException(nameof(stream));
                    _closable = !leaveOpen;
                }

                public Reader(Stream stream, string name) : this(stream, leaveOpen: true) { }

                private bool LeaveOpen => !_closable;

                public void Dispose()
                {
                    if (!LeaveOpen) _stream.Dispose();
                }
            }

            public sealed class Keeper : IDisposable
            {
                private readonly Stream _stream;
                private readonly bool _leaveOpen;

                public Keeper(Stream stream, bool leaveOpen) { _stream = stream; _leaveOpen = leaveOpen; }

                public void Dispose()
                {
                    if (_leaveOpen) _stream.Flush();
                    else _stream.Dispose();
                }
            }

            public sealed class Borrower
            {
                private readonly Stream _stream;
                public Borrower(Stream stream) => _stream = stream;
            }
            """);

        Assert.Equal("arg0=owns", facts["M:Lib.Reader.#ctor(System.IO.Stream)"]);
        Assert.Equal("arg0=owns-unless:leaveOpen", facts["M:Lib.Reader.#ctor(System.IO.Stream,System.Boolean)"]);
        Assert.False(facts.ContainsKey("M:Lib.Reader.#ctor(System.IO.Stream,System.String)"));
        Assert.Equal("arg0=owns-unless:leaveOpen", facts["M:Lib.Keeper.#ctor(System.IO.Stream,System.Boolean)"]);
        Assert.False(facts.ContainsKey("M:Lib.Borrower.#ctor(System.IO.Stream)"));
    }

    [Fact]
    public void Ownership_Through_Helpers_And_Inner_Objects()
    {
        var facts = Draft("""
            public sealed class Inner : IDisposable
            {
                private readonly Stream _stream;
                private readonly bool _leaveOpen;
                public Inner(Stream stream, bool leaveOpen) { _stream = stream; _leaveOpen = leaveOpen; }
                public void Dispose() { if (!_leaveOpen) _stream.Dispose(); }
            }

            public sealed class Outer : IDisposable
            {
                private readonly Inner _inner;
                public Outer(Stream stream, bool leaveOpen) => _inner = new Inner(stream, leaveOpen);
                public Outer(Stream stream) => _inner = new Inner(stream, false);
                public void Dispose() => _inner.Dispose();
            }

            public sealed class Initialized : IDisposable
            {
                private Stream? _stream;
                private bool _owns;
                public Initialized(Stream stream, bool owns) => Init(stream, owns);
                private void Init(Stream stream, bool owns) { _stream = stream; _owns = owns; }
                public void Dispose() { if (_owns) _stream?.Dispose(); }
            }
            """);

        Assert.Equal("arg0=owns-unless:leaveOpen", facts["M:Lib.Outer.#ctor(System.IO.Stream,System.Boolean)"]);
        Assert.Equal("arg0=owns", facts["M:Lib.Outer.#ctor(System.IO.Stream)"]);
        Assert.Equal("arg0=owns-if:owns", facts["M:Lib.Initialized.#ctor(System.IO.Stream,System.Boolean)"]);
    }

    [Fact]
    public void Returns_Are_Owned_Borrowed_Or_Cached()
    {
        var facts = Draft("""
            public sealed class Store : IDisposable
            {
                private readonly Stream _current = Stream.Null;
                private Stream? _cached;

                public Stream Fetch(string path) => new FileStream(path, FileMode.Open);
                public Stream FetchViaFile(string path) => File.OpenRead(path);
                public Stream Current() => _current;
                public static Stream Make(string path) => Through(new FileStream(path, FileMode.Open));
                private static Stream Through(Stream s) => s;
                public Stream Cached(string path) => _cached ??= new FileStream(path, FileMode.Open);
                public System.Threading.Tasks.Task Work() => System.Threading.Tasks.Task.CompletedTask;
                public void Dispose() => _current.Dispose();
            }
            """);

        Assert.Equal("returns=owned", facts["M:Lib.Store.Fetch(System.String)"]);
        Assert.Equal("returns=owned", facts["M:Lib.Store.FetchViaFile(System.String)"]);
        Assert.Equal("returns=borrowed", facts["M:Lib.Store.Current()"]);
        Assert.Equal("returns=owned", facts["M:Lib.Store.Make(System.String)"]);
        Assert.Equal("returns=borrowed", facts["M:Lib.Store.Cached(System.String)"]);
        Assert.False(facts.ContainsKey("M:Lib.Store.Work()"));
    }

    [Fact]
    public void Release_Methods()
    {
        var facts = Draft("""
            public class Connection : IDisposable
            {
                private readonly Stream _stream = Stream.Null;
                public void Close() => Dispose();
                public void Open() { Close(); }
                public static void Discard(Stream s) => s.Dispose();
                public void Dispose() => _stream.Dispose();
            }
            """);

        Assert.Equal("this=releases", facts["M:Lib.Connection.Close()"]);   // "()": the parameterless overload alone
        Assert.False(facts.ContainsKey("M:Lib.Connection.Open"));
        Assert.Equal("arg0=releases", facts["M:Lib.Connection.Discard(System.IO.Stream)"]);
    }

    [Fact]
    public void Type_Facts()
    {
        var facts = Draft("""
            public sealed class Holder : IDisposable
            {
                private readonly Stream _stream = Stream.Null;
                public void Dispose() => _stream.Dispose();
            }

            public class Nothing : IDisposable
            {
                private bool _disposed;
                public void Dispose() { _disposed = true; GC.SuppressFinalize(this); }
            }

            public abstract class Base : IDisposable
            {
                public void Dispose() => Dispose(true);
                protected virtual void Dispose(bool disposing) { }
            }

            public sealed class LineReader : IDisposable
            {
                private readonly Stream _stream;
                public LineReader(Stream stream) => _stream = stream;
                public void Dispose() => _stream.Dispose();
            }

            public sealed class LineWriter : IDisposable
            {
                private readonly Stream _stream;
                public LineWriter(Stream stream) => _stream = stream;
                public void Dispose() { _stream.Flush(); _stream.Dispose(); }
            }

            public sealed class Items : IEnumerator<int>
            {
                public int Current => 0;
                object System.Collections.IEnumerator.Current => 0;
                public bool MoveNext() => false;
                public void Reset() { }
                public void Dispose() { }
            }
            """);

        Assert.Equal("tracked=true", facts["T:Lib.Holder"]);
        Assert.Equal("tracked=false", facts["T:Lib.Nothing"]);
        Assert.Equal("tracked=true", facts["T:Lib.Base"]);
        Assert.Equal("tracked=true wrapper=true", facts["T:Lib.LineReader"]);
        Assert.Equal("tracked=true", facts["T:Lib.LineWriter"]);
        Assert.False(facts.ContainsKey("T:Lib.Items"));
    }

    [Fact]
    public void Comparison_Reports_Matches_Misses_And_Disagreements()
    {
        var draft = ManifestFacts.Parse("T:Lib.A tracked=true\nM:Lib.A.Open returns=owned\nM:Lib.A.Extra returns=owned\n");
        var reference = ManifestFacts.Parse("T:Lib.A tracked=true\nM:Lib.A.Open returns=borrowed\nM:Lib.A.Close this=releases\nT:Other.B tracked=true\n");
        var report = ManifestComparer.Compare(draft, reference, new HashSet<string> { "Lib.A" });

        Assert.Contains("Reference facts for the analyzed types: 3", report);
        Assert.Contains("matched: 1", report);
        Assert.Contains("wrong:   1", report);
        Assert.Contains("missed:  1", report);
        Assert.Contains("Draft facts beyond the reference: 1", report);
    }

    /// <summary>ID → the facts on its line, without the evidence comment.</summary>
    private static Dictionary<string, string> Draft(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "Lib",
            new[] { CSharpSyntaxTree.ParseText("using System; using System.Collections.Generic; using System.IO;\nnamespace Lib;\n" + source) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var directory = Path.Combine(Path.GetTempPath(), "patina-cli-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Lib.dll");
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        var text = Program.Generate(new[] { path }, Array.Empty<string>(), out _);
        return text.Split('\n')
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split("    #")[0].Trim())
            .ToDictionary(line => line.Split(' ')[0], line => string.Join(" ", line.Split(' ').Skip(1)));
    }
}
