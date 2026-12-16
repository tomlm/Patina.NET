using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Patina.Analyzers;

namespace Patina.CodeFixes.Tests;

/// <summary>
/// Runs a Patina fix: the markup diagnostics must appear in the source, applying the fix (one at a time and with
/// Fix All in document, project, and solution scope) must produce <c>fixedSource</c>, and the fixed code must have
/// no Patina diagnostics left. Patina's generators run too, so a fix that relies on a generated Dispose compiles.
/// </summary>
internal static class VerifyFix<TFixer>
    where TFixer : CodeFixProvider, new()
{
    public static async Task RunAsync(string source, string fixedSource, string equivalenceKey)
    {
        var test = new Test
        {
            TestCode = source,
            FixedCode = fixedSource,
            CodeActionEquivalenceKey = equivalenceKey,
        };
        await test.RunAsync(CancellationToken.None);
    }

    /// <summary>Like <see cref="RunAsync(string, string, string)"/>, with additional setup (additional files, references).</summary>
    public static async Task RunAsync(string source, string fixedSource, string equivalenceKey, System.Action<CSharpCodeFixTest<OwnershipAnalyzer, TFixer, DefaultVerifier>> configure)
    {
        var test = new Test
        {
            TestCode = source,
            FixedCode = fixedSource,
            CodeActionEquivalenceKey = equivalenceKey,
        };
        configure(test);
        await test.RunAsync(CancellationToken.None);
    }

    /// <summary>Asserts the fix with <paramref name="equivalenceKey"/> is not offered.</summary>
    public static Task NotOfferedAsync(string source, string equivalenceKey)
        => NotOfferedAsync(source, equivalenceKey, _ => { });

    /// <summary>Like <see cref="NotOfferedAsync(string, string)"/>, with additional setup (output kind, references).</summary>
    public static async Task NotOfferedAsync(string source, string equivalenceKey, System.Action<CSharpCodeFixTest<OwnershipAnalyzer, TFixer, DefaultVerifier>> configure)
    {
        var test = new Test
        {
            TestCode = source,
            FixedCode = source,
            CodeActionEquivalenceKey = equivalenceKey,
        };
        configure(test);
        await test.RunAsync(CancellationToken.None);
    }

    private sealed class Test : CSharpCodeFixTest<OwnershipAnalyzer, TFixer, DefaultVerifier>
    {
        public Test()
        {
            ReferenceAssemblies = ReferenceAssemblies.Net.Net80;
            TestBehaviors |= TestBehaviors.SkipGeneratedSourcesCheck;
            TestState.AdditionalReferences.Add(MetadataReference.CreateFromFile(typeof(Patina.Own).Assembly.Location));
            TestState.AdditionalReferences.Add(MetadataReference.CreateFromFile(typeof(Patina.Runtime.Arena).Assembly.Location));
        }

        protected override System.Collections.Generic.IEnumerable<System.Type> GetSourceGenerators()
            => new[] { typeof(Patina.Generators.DisposeGenerator) };

        protected override CompilationOptions CreateCompilationOptions()
            => ((CSharpCompilationOptions)base.CreateCompilationOptions())
                .WithAllowUnsafe(true)
                .WithNullableContextOptions(NullableContextOptions.Enable);

        protected override ParseOptions CreateParseOptions()
            => ((CSharpParseOptions)base.CreateParseOptions()).WithLanguageVersion(LanguageVersion.Latest);
    }
}
