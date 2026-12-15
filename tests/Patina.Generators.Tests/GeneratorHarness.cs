using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Patina.Analyzers;

namespace Patina.Generators.Tests;

/// <summary>Runs <see cref="DisposeGenerator"/> and <see cref="RecyclableGenerator"/> (and optionally the Patina analyzer) over in-memory source.</summary>
internal static class GeneratorHarness
{
    private static readonly ImmutableArray<MetadataReference> s_references = LoadReferences();

    private static ImmutableArray<MetadataReference> LoadReferences()
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        return platform
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(path) is "mscorlib.dll" or "netstandard.dll")
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(Patina.Own).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Patina.Runtime.Arena).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(Patina.Runtime.Native.NativeArena).Assembly.Location))
            .ToImmutableArray();
    }

    public static CSharpCompilation CreateCompilation(string source, bool allowUnsafe = true)
        => CreateCompilation(new[] { ("Test.cs", source) }, allowUnsafe);

    public static CSharpCompilation CreateCompilation((string Path, string Source)[] files, bool allowUnsafe = true, bool debug = false)
        => CSharpCompilation.Create(
            "GeneratorTest",
            files.Select(f => CSharpSyntaxTree.ParseText(f.Source, new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: debug ? new[] { "DEBUG" } : null), path: f.Path)),
            s_references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, nullableContextOptions: NullableContextOptions.Enable));

    public static GeneratorDriver Drive(CSharpCompilation compilation, out Compilation output)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new DisposeGenerator().AsSourceGenerator(), new RecyclableGenerator().AsSourceGenerator(), new NativeObjectGenerator().AsSourceGenerator() },
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.First().Options,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out _);
        return driver;
    }

    /// <summary>Generates, then asserts the result compiles with no warnings or errors.</summary>
    public static GeneratorDriver GenerateAndCompile(string source, bool allowUnsafe = true)
    {
        var driver = Drive(CreateCompilation(source, allowUnsafe), out var output);
        AssertClean(output);
        return driver;
    }

    public static void AssertClean(Compilation output)
    {
        var problems = output.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning).ToArray();
        Assert.True(problems.Length == 0, "Generated code does not compile cleanly:\n" + string.Join("\n", problems.Select(p => p.ToString())));
    }

    /// <summary>Generates, then runs the Patina analyzer over the result and returns its diagnostics.</summary>
    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, bool allowUnsafe = true)
    {
        Drive(CreateCompilation(source, allowUnsafe), out var output);
        var withAnalyzers = output.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new OwnershipAnalyzer()));
        var diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
        return diagnostics.OrderBy(d => d.Location.SourceSpan.Start).ToImmutableArray();
    }

    /// <summary>Generates, compiles, loads, and invokes <c>static string Program.Run()</c>.</summary>
    public static string Execute(string source, bool debug = false) => Execute(new[] { ("Test.cs", source) }, debug);

    /// <summary>Like <see cref="Execute(string)"/>, over several files.</summary>
    public static string Execute((string Path, string Source)[] files, bool debug = false)
    {
        Drive(CreateCompilation(files, debug: debug), out var output);
        AssertClean(output);
        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("patina-generator-test", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            var run = assembly.GetType("Program")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
            var result = run.Invoke(null, null);
            return result is Task<string> task ? task.GetAwaiter().GetResult() : (string)result!;
        }
        finally
        {
            context.Unload();
        }
    }
}
