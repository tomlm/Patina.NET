using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers;

namespace Patina.Generators.Tests;

/// <summary>
/// <see cref="AnnotationsGenerator"/>: the attributes and <c>Own</c> come with Patina.NET as internal, <c>[Embedded]</c>
/// types. What depends on the project arrives as the PATINA_* symbols Patina.NET.Annotations.targets defines; these
/// tests define them the way the targets would.
/// </summary>
public class AnnotationsGeneratorTests
{
    private const string NoAnnotations = "PATINA_NO_GENERATED_ANNOTATIONS";
    private const string NoUnsafe = "PATINA_NO_UNSAFE";
    private const string GiveNeedsCSharp12 = "PATINA_GIVE_NEEDS_CSHARP12";
    private const string CanGive = "PATINA_CAN_GIVE";
    private const string Nullable = "PATINA_NULLABLE";
    private const string NullableAttributes = "PATINA_NULLABLE_ATTRIBUTES";

    private static readonly ReferenceAssemblies NetStandard20WithUnsafe = ReferenceAssemblies.NetStandard.NetStandard20
        .AddPackages(ImmutableArray.Create(new PackageIdentity("System.Runtime.CompilerServices.Unsafe", "6.1.2")));

    /// <summary>Uses every attribute and every <c>Own</c> method, in C# 7.3 so it compiles against every target.</summary>
    private const string UsesEverything = """
        using System;
        using System.Collections.Generic;
        using Patina;

        namespace App
        {
            public sealed class Res : IDisposable { public void Dispose() { } }

            [ArenaObject]
            public struct Node { }

            public sealed class Holder : IDisposable
            {
                [Owns] private Res NULLABLE _res = new Res();

                [Borrowed] public Res NULLABLE Peek { get { return _res; } }

                [Releases] public void Dispose() { var res = Own.Take(ref _res); if (res != null) res.Dispose(); }

                [InvalidatesBorrows] public void Reset() { Own.Replace(ref _res, new Res()); }

                [Consuming] public void Close() { }

                [return: This] public Holder Self() { return this; }

                [NoGC] public int Add(int a, int b) { return a + b; }
            }

            public static class Api
            {
                [return: Owned] public static Res Make() { return new Res(); }

                [return: AllocatedFrom("pool")] public static byte[] Rent(object pool) { return new byte[1]; }

                [return: RegionOf("arena")] public static object Region(object arena) { return arena; }

                public static void Store([StoredIn("list")] Res r, List<Res> list) { list.Add(r); }

                public static bool TryMake([OwnsWhen(true)] out Res r) { r = new Res(); return true; }

                public static void Keep([Owns(Release = "Dispose")] Res r) { r.Dispose(); }

                public static void Generic<[NoCopy] T>(T value) { }

                [Releases("r")] public static void Drop(Res r) { r.Dispose(); }

                public static Res Flow(Res r) { var a = Own.Escape(r); var b = Own.Claim(a); Own.Forget(b); return b; }
                GIVE
            }
        }
        """;

    private const string GiveCall = "public static Res Hand(Res r) { return Own.Give(r); }";

    private static string Source(LanguageVersion language, bool give)
        => UsesEverything.Replace("GIVE", give ? GiveCall : "").Replace(" NULLABLE", language >= LanguageVersion.CSharp8 ? "?" : "");

    /// <summary>
    /// Target, language, and the symbols Patina.NET.Annotations.targets defines for them (AnnotationsTargetsTests checks
    /// the targets compute these). The last two are builds where the targets don't run: no symbols at all.
    /// </summary>
    public static TheoryData<string, LanguageVersion, string[]> Targets() => new()
    {
        { "net8.0", LanguageVersion.Latest, new[] { CanGive, Nullable, NullableAttributes } },
        { "net8.0", LanguageVersion.CSharp12, new[] { CanGive, Nullable, NullableAttributes } },
        { "net8.0", LanguageVersion.CSharp9, new[] { GiveNeedsCSharp12, Nullable, NullableAttributes } },
        { "net8.0", LanguageVersion.CSharp8, new[] { GiveNeedsCSharp12, NullableAttributes } },
        { "net8.0", LanguageVersion.CSharp7_3, new[] { GiveNeedsCSharp12, NullableAttributes } },
        { "netstandard2.1", LanguageVersion.CSharp8, new[] { NoUnsafe, NullableAttributes } },
        { "netstandard2.1", LanguageVersion.Latest, new[] { NoUnsafe, Nullable, NullableAttributes } },
        { "netstandard2.0", LanguageVersion.CSharp7_3, new[] { NoUnsafe } },
        { "netstandard2.0", LanguageVersion.Latest, new[] { NoUnsafe, Nullable } },
        { "netstandard2.0+unsafe", LanguageVersion.CSharp7_3, new[] { CanGive } },
        { "netstandard2.0+unsafe", LanguageVersion.Latest, new[] { CanGive, Nullable } },
        { "netstandard2.0", LanguageVersion.CSharp7_3, Array.Empty<string>() },
        { "net8.0", LanguageVersion.Latest, Array.Empty<string>() },
    };

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Generated_annotations_compile_cleanly(string target, LanguageVersion language, string[] symbols)
    {
        var compilation = Create(Source(language, give: symbols.Contains(CanGive)), await ReferencesAsync(target), language, symbols);

        var result = Run(compilation, out var output);

        Assert.Equal(AnnotationsEmitter.Types.Length + 1, result.GeneratedSources.Length);
        AssertClean(output);
    }

    [Theory]
    [InlineData("netstandard2.0", LanguageVersion.Latest, NoUnsafe, "add the System.Runtime.CompilerServices.Unsafe package")]
    [InlineData("netstandard2.0", LanguageVersion.CSharp7_3, NoUnsafe, "add the System.Runtime.CompilerServices.Unsafe package")]
    [InlineData("netstandard2.1", LanguageVersion.CSharp8, NoUnsafe, "add the System.Runtime.CompilerServices.Unsafe package")]
    [InlineData("net8.0", LanguageVersion.CSharp8, GiveNeedsCSharp12, "raise LangVersion")]
    [InlineData("net8.0", LanguageVersion.CSharp11, GiveNeedsCSharp12, "raise LangVersion")]
    [InlineData("net8.0", LanguageVersion.Latest, null, "build targets didn't run")]
    [InlineData("netstandard2.0", LanguageVersion.CSharp7_3, null, "build targets didn't run")]
    public async Task Where_Give_cant_be_written_calling_it_is_an_error_that_says_why(string target, LanguageVersion language, string? symbol, string advice)
    {
        var compilation = Create(Source(language, give: true), await ReferencesAsync(target), language, symbol is null ? null : new[] { symbol });

        Run(compilation, out var output);

        var error = Assert.Single(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("CS0619", error.Id);
        Assert.Contains(advice, error.GetMessage());
        Assert.Equal("Test.cs", error.Location.SourceTree!.FilePath);
    }

    [Fact]
    public async Task Generated_Give_clears_the_callers_variable()
    {
        const string source = """
            using Patina;

            public static class Program
            {
                public static string Run()
                {
                    var box = new object();
                    var given = Own.Give(box);
                    return (box == null) + " " + (given != null);
                }
            }
            """;
        var compilation = Create(source, await ReferencesAsync("net8.0"), LanguageVersion.Latest, new[] { CanGive, Nullable, NullableAttributes });
        Run(compilation, out var output);
        AssertClean(output);

        using var stream = new MemoryStream();
        Assert.True(output.Emit(stream).Success);
        var context = new System.Runtime.Loader.AssemblyLoadContext("patina-annotations-test", isCollectible: true);
        try
        {
            stream.Position = 0;
            var run = context.LoadFromStream(stream).GetType("Program")!.GetMethod("Run")!;
            Assert.Equal("True True", run.Invoke(null, null));
        }
        finally
        {
            context.Unload();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_PATINA_NULLABLE_the_generated_code_carries_the_packages_nullable_annotations(bool nullable)
    {
        var symbols = nullable ? new[] { Nullable, NullableAttributes } : Array.Empty<string>();
        var compilation = Create("class C { }", await ReferencesAsync("net8.0"), LanguageVersion.Latest, symbols);

        Run(compilation, out var output);

        var own = output.GetTypeByMetadataName("Patina.Own")!;
        var take = own.GetMembers("Take").OfType<IMethodSymbol>().Single();
        var replace = own.GetMembers("Replace").OfType<IMethodSymbol>().Single();
        var pool = output.GetTypeByMetadataName("Patina.OwnsAttribute")!.GetMembers("Pool").OfType<IPropertySymbol>().Single();
        var expected = nullable ? NullableAnnotation.Annotated : NullableAnnotation.None;
        Assert.Equal(expected, take.Parameters[0].NullableAnnotation);
        Assert.Equal(expected, pool.NullableAnnotation);
        Assert.Equal(nullable, replace.Parameters[0].GetAttributes().Any(a => a.AttributeClass?.Name == "AllowNullAttribute"));
    }

    [Fact]
    public async Task Generated_types_are_internal_and_embedded()
    {
        var compilation = Create("class C { }", await ReferencesAsync("net8.0"), LanguageVersion.Latest);

        Run(compilation, out var output);

        foreach (var name in AnnotationsEmitter.Types)
        {
            var type = output.GetTypeByMetadataName("Patina." + name);
            Assert.NotNull(type);
            Assert.Equal(Accessibility.Internal, type!.DeclaredAccessibility);
            Assert.Contains(type.GetAttributes(), a => a.AttributeClass?.ToDisplayString() == "Microsoft.CodeAnalysis.EmbeddedAttribute");
        }
    }

    [Fact]
    public async Task Patina_generators_see_the_generated_attributes()
    {
        // The reason for post-initialization output: DisposeGenerator finds owner types by [Owned]/[Owns], and a generator
        // sees no other generator's regular output. No Patina.Annotations reference here.
        const string source = """
            using System;
            using Patina;

            public sealed class Res : IDisposable { public void Dispose() { } }

            [Owned]
            public sealed partial class Holder : IDisposable
            {
                [Owns] private readonly Res _res = new Res();
            }
            """;
        var compilation = Create(source, await ReferencesAsync("net8.0"), LanguageVersion.Latest);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new AnnotationsGenerator().AsSourceGenerator(), new DisposeGenerator().AsSourceGenerator() },
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.First().Options);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        AssertClean(output);
        var dispose = output.GetTypeByMetadataName("Holder")!.GetMembers("Dispose").OfType<IMethodSymbol>().Single();
        Assert.Contains(dispose.DeclaringSyntaxReferences, r => r.SyntaxTree.FilePath.Contains("DisposeGenerator"));
    }

    [Fact]
    public async Task With_Patina_Annotations_referenced_and_the_symbol_defined_its_public_types_are_used()
    {
        var references = (await ReferencesAsync("net8.0")).Add(MetadataReference.CreateFromFile(typeof(Patina.Own).Assembly.Location));
        var compilation = Create(Source(LanguageVersion.Latest, give: true), references, LanguageVersion.Latest, new[] { NoAnnotations });

        Run(compilation, out var output);

        AssertClean(output);
        Assert.Equal("Patina.Annotations", output.GetTypeByMetadataName("Patina.OwnsAttribute")!.ContainingAssembly.Name);
    }

    [Fact]
    public async Task Without_the_symbol_the_generated_types_conflict_with_Patina_Annotations()
    {
        // Why Patina.NET.Annotations.targets defines PATINA_NO_GENERATED_ANNOTATIONS when it sees Patina.Annotations.
        var references = (await ReferencesAsync("net8.0")).Add(MetadataReference.CreateFromFile(typeof(Patina.Own).Assembly.Location));
        var compilation = Create(Source(LanguageVersion.Latest, give: true), references, LanguageVersion.Latest);

        Run(compilation, out var output);

        Assert.Contains(output.GetDiagnostics(), d => d.Id == "CS0436");
    }

    [Fact]
    public async Task A_librarys_generated_attributes_are_still_seen_by_its_consumers()
    {
        var net = await ReferencesAsync("net8.0");
        var library = EmitGenerated("Lib", Library, net);

        var diagnostics = await AnalyzeConsumerAsync(Consumer, net.Add(library));

        Assert.Contains(diagnostics, d => d.Id == "PAT001" && d.GetMessage().Contains("'r'"));
    }

    [Fact]
    public async Task InternalsVisibleTo_between_two_projects_with_generated_attributes_is_clean()
    {
        var net = await ReferencesAsync("net8.0");
        var library = EmitGenerated("Lib", "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Consumer\")]\n" + Library, net);

        var consumer = Consumer + """

            class Keeper
            {
                void Takes([Patina.Owns] Lib.Res kept) { }
            }
            """;
        Run(Create(consumer, net.Add(library), LanguageVersion.Latest, name: "Consumer"), out var output);

        AssertClean(output);
        var diagnostics = await AnalyzeConsumerAsync(consumer, net.Add(library));
        Assert.Contains(diagnostics, d => d.Id == "PAT001" && d.GetMessage().Contains("'r'"));
        Assert.Contains(diagnostics, d => d.Id == "PAT001" && d.GetMessage().Contains("'kept'"));
    }

    [Fact]
    public void Each_annotation_source_has_the_shape_the_emitter_rewrites()
    {
        var sources = AnnotationSources().ToArray();
        foreach (var (name, source) in sources)
        {
            Assert.Equal(1, Count(source, "namespace Patina;"));
            Assert.Equal(1, Count(source, "public sealed class ") + Count(source, "public static class "));
            Assert.Contains(name, AnnotationsEmitter.Types);
        }

        Assert.Equal(AnnotationsEmitter.Types.Length, sources.Length);
    }

    private const string Library = """
        namespace Lib
        {
            public sealed class Res : System.IDisposable { public void Dispose() { } }

            public static class Factory
            {
                [return: Patina.Owned] public static Res Make() => new Res();
            }
        }
        """;

    private const string Consumer = """
        class Caller
        {
            void Leaks() { var r = Lib.Factory.Make(); }
        }
        """;

    private static void AssertClean(Compilation output)
    {
        // Documentation is diagnosed, so the generated doc comments are checked (crefs, as GenerateDocumentationFile
        // does); the test sources themselves have none (CS1591).
        var problems = output.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Id != "CS1591").ToArray();
        Assert.True(problems.Length == 0, string.Join("\n", problems.Select(p => p.ToString())));
    }

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string AnnotationsDirectory([System.Runtime.CompilerServices.CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "src", "Patina.Annotations"));

    private static IEnumerable<(string Name, string Source)> AnnotationSources()
        => Directory.GetFiles(AnnotationsDirectory(), "*.cs")
            .Select(path => (Name: Path.GetFileNameWithoutExtension(path), Source: File.ReadAllText(path)))
            .Where(file => file.Name != "NullableAttributes");

    private static async Task<ImmutableArray<MetadataReference>> ReferencesAsync(string target)
    {
        var assemblies = target switch
        {
            "net8.0" => ReferenceAssemblies.Net.Net80,
            "netstandard2.1" => ReferenceAssemblies.NetStandard.NetStandard21,
            "netstandard2.0" => ReferenceAssemblies.NetStandard.NetStandard20,
            "netstandard2.0+unsafe" => NetStandard20WithUnsafe,
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        return await assemblies.ResolveAsync(LanguageNames.CSharp, CancellationToken.None);
    }

    private static CSharpCompilation Create(
        string source,
        ImmutableArray<MetadataReference> references,
        LanguageVersion language,
        string[]? symbols = null,
        string name = "GeneratedAnnotationsTest")
        => CSharpCompilation.Create(
            name,
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(language, DocumentationMode.Diagnose, preprocessorSymbols: symbols), path: "Test.cs") },
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: language >= LanguageVersion.CSharp8 ? NullableContextOptions.Enable : NullableContextOptions.Disable));

    private static GeneratorRunResult Run(CSharpCompilation compilation, out Compilation output)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new AnnotationsGenerator().AsSourceGenerator() },
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.First().Options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out var generatorDiagnostics);
        Assert.Empty(generatorDiagnostics);
        return driver.GetRunResult().Results.Single();
    }

    /// <summary>Compiles a library with the generator, as a project referencing only Patina.NET would be.</summary>
    private static MetadataReference EmitGenerated(string name, string source, ImmutableArray<MetadataReference> references)
    {
        Run(Create(source, references, LanguageVersion.Latest, name: name), out var output);
        using var stream = new MemoryStream();
        var result = output.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeConsumerAsync(string source, ImmutableArray<MetadataReference> references)
    {
        Run(Create(source, references, LanguageVersion.Latest, name: "Consumer"), out var output);
        var analyzed = output.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new OwnershipAnalyzer()));
        return await analyzed.GetAnalyzerDiagnosticsAsync(CancellationToken.None);
    }
}
