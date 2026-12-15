using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;

namespace Patina.Analyzers.Tests.Infrastructure;

/// <summary>Runs <see cref="OwnershipAnalyzer"/> over test source with diagnostics expressed as markup.</summary>
internal static class Verify
{
    public static Task VerifyAnalyzerAsync(string source, params DiagnosticResult[] expected)
        => VerifyAnalyzerAsync(source, configure: null, expected);

    public static async Task VerifyAnalyzerAsync(string source, System.Action<Test>? configure, params DiagnosticResult[] expected)
    {
        var test = new Test { TestCode = source };
        test.ExpectedDiagnostics.AddRange(expected);
        configure?.Invoke(test);
        await test.RunAsync(CancellationToken.None);
    }

    public static DiagnosticResult Diagnostic(string id) => new DiagnosticResult(id, DiagnosticSeverity.Warning);

    public sealed class Test : CSharpAnalyzerTest<OwnershipAnalyzer, DefaultVerifier>
    {
        public Test()
        {
            ReferenceAssemblies = TestCompilation.ReferenceAssemblies;
            TestState.AdditionalReferences.Add(TestCompilation.AnnotationsReference);
            TestState.AdditionalReferences.Add(TestCompilation.RuntimeReference);
        }

        /// <summary>The C# version to compile the test source with (the latest by default).</summary>
        public LanguageVersion LanguageVersion { get; set; } = LanguageVersion.Latest;

        /// <summary>Source generators to run before the analyzer (none by default); their output isn't compared.</summary>
        public System.Collections.Generic.List<System.Type> Generators { get; } = new();

        protected override System.Collections.Generic.IEnumerable<System.Type> GetSourceGenerators() => Generators;

        protected override CompilationOptions CreateCompilationOptions()
            => ((CSharpCompilationOptions)base.CreateCompilationOptions())
                .WithAllowUnsafe(true)
                .WithNullableContextOptions(NullableContextOptions.Enable);

        protected override ParseOptions CreateParseOptions()
            => ((CSharpParseOptions)base.CreateParseOptions()).WithLanguageVersion(LanguageVersion);
    }
}
