using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Patina.Analyzers;

/// <summary>Patina's single analyzer: one shared ownership analysis, with each rule as a thin reporter.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnershipAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        Descriptors.PAT001_MayLeak,
        Descriptors.PAT002_UseAfterMoveOrRelease,
        Descriptors.PAT003_PossibleUseAfterMoveOrRelease,
        Descriptors.PAT004_DoubleRelease);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    }
}
