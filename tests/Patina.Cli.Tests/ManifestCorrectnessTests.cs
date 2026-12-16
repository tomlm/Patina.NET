using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Patina.Cli.Tests;

/// <summary>patina manifest (#36): IDs of nested generics, guards through helpers, releases on failure paths, bad input.</summary>
public class ManifestCorrectnessTests
{
    // ---------------------------------------------------------------------------------------------
    // Documentation IDs match Roslyn's, so the analyzer finds the line
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Type_Nested_In_A_Generic_Type_Has_Roslyns_ID()
    {
        const string source = """
            public static class Use
            {
                public static FileStream Open(Dictionary<string, int>.Enumerator e, Outer<int>.Inner<string> i, string path) => new FileStream(path, FileMode.Open);
            }

            public sealed class Outer<T> { public sealed class Inner<U> { } }
            """;
        var (facts, compilation) = Draft(source);

        var method = (IMethodSymbol)compilation.GetTypeByMetadataName("Lib.Use")!.GetMembers("Open").Single();
        var roslyn = method.GetDocumentationCommentId()!;
        Assert.Contains("Dictionary{System.String,System.Int32}.Enumerator", roslyn);
        Assert.True(facts.ContainsKey(roslyn), $"Expected a line for {roslyn}; got:\n{string.Join("\n", facts.Keys)}");
    }

    // ---------------------------------------------------------------------------------------------
    // A guard in the caller applies to the helper it calls
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Release_In_A_Helper_Keeps_The_Callers_Guard()
    {
        var (facts, _) = Draft("""
            public sealed class Wrapper : IDisposable
            {
                private readonly Stream _stream;
                private readonly bool _leaveOpen;

                public Wrapper(Stream stream, bool leaveOpen) { _stream = stream; _leaveOpen = leaveOpen; }

                public void Dispose() { if (!_leaveOpen) DisposeInner(); }

                private void DisposeInner() => _stream.Dispose();
            }
            """);

        Assert.Equal("arg0=owns-unless:leaveOpen", facts["M:Lib.Wrapper.#ctor(System.IO.Stream,System.Boolean)"]);
    }

    // ---------------------------------------------------------------------------------------------
    // Cleanup in a catch isn't what the method does
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Release_Only_In_A_Catch_Is_Not_A_Release()
    {
        var (facts, _) = Draft("""
            public static class Reading
            {
                public static int First(Stream s)
                {
                    try { return s.ReadByte(); }
                    catch { s.Dispose(); throw; }
                }

                public static void Done(Stream s) => s.Dispose();
            }

            public sealed class Conn : IDisposable
            {
                public void Connect()
                {
                    try { Console.WriteLine(); }
                    catch { Dispose(); throw; }
                }

                public void Dispose() { }
            }
            """);

        Assert.False(facts.ContainsKey("M:Lib.Reading.First(System.IO.Stream)"));
        Assert.Equal("arg0=releases", facts["M:Lib.Reading.Done(System.IO.Stream)"]);
        Assert.False(facts.ContainsKey("M:Lib.Conn.Connect()"));
    }

    // ---------------------------------------------------------------------------------------------
    // Protected static members are part of the API too
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Protected_Static_Method_Gets_A_Line()
    {
        var (facts, _) = Draft("""
            public class Factory
            {
                protected static FileStream Make(string path) => new FileStream(path, FileMode.Open);
            }
            """);

        Assert.Equal("returns=owned", facts["M:Lib.Factory.Make(System.String)"]);
    }

    // ---------------------------------------------------------------------------------------------
    // Bad input: a message and exit code 1, not a stack trace
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Bad_Input_Exits_With_1()
    {
        var library = Emit("public sealed class Empty { }").Path;
        var directory = Path.GetDirectoryName(library)!;
        var text = Path.Combine(directory, "notes.txt");
        File.WriteAllText(text, "not an assembly");

        Assert.Equal(1, Program.Main(new[] { "manifest", "-compare:" + Path.Combine(directory, "missing.patina.txt"), library }));
        Assert.Equal(1, Program.Main(new[] { "manifest", directory }));
        Assert.Equal(1, Program.Main(new[] { "manifest", text }));
    }

    // ---------------------------------------------------------------------------------------------

    private static (Dictionary<string, string> Facts, CSharpCompilation Compilation) Draft(string source)
    {
        var (path, compilation) = Emit(source);
        var text = Program.Generate(new[] { path }, Array.Empty<string>(), out _);
        var facts = text.Split('\n')
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split("    #")[0].Trim())
            .ToDictionary(line => line.Split(' ')[0], line => string.Join(" ", line.Split(' ').Skip(1)));
        return (facts, compilation);
    }

    private static (string Path, CSharpCompilation Compilation) Emit(string source)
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
        return (path, compilation);
    }
}
