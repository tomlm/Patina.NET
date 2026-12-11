using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Testing;

namespace Patina.Analyzers.Tests.Infrastructure;

/// <summary>Builds compilations against the .NET 8 reference assemblies plus Patina.Annotations.</summary>
internal static class TestCompilation
{
    public static ReferenceAssemblies ReferenceAssemblies { get; } = ReferenceAssemblies.Net.Net80;

    public static MetadataReference AnnotationsReference { get; } = MetadataReference.CreateFromFile(typeof(Patina.Own).Assembly.Location);

    /// <summary>Patina.Runtime, so tests can check the analyzer over its pooled buffer types.</summary>
    public static MetadataReference RuntimeReference { get; } = MetadataReference.CreateFromFile(typeof(Patina.Runtime.ValueBuffer<>).Assembly.Location);

    private static ImmutableArray<MetadataReference>? s_references;

    public static async Task<ImmutableArray<MetadataReference>> GetReferencesAsync()
    {
        if (s_references is { } cached)
        {
            return cached;
        }

        var resolved = await ReferenceAssemblies.ResolveAsync(LanguageNames.CSharp, CancellationToken.None);
        var references = resolved.Add(AnnotationsReference);
        s_references = references;
        return references;
    }

    public static async Task<CSharpCompilation> CreateAsync(string source = "")
    {
        var references = await GetReferencesAsync();
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
        return CSharpCompilation.Create(
            "TestAssembly",
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
    }
}
