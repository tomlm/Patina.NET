using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Patina.Analyzers.Model;

namespace Patina.Analyzers;

/// <summary>Patina's single analyzer: one shared ownership analysis, with each rule as a thin reporter.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnershipAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        Descriptors.PAT001_MayLeak,
        Descriptors.PAT002_UseAfterMoveOrRelease,
        Descriptors.PAT003_PossibleUseAfterMoveOrRelease,
        Descriptors.PAT004_DoubleRelease,
        Descriptors.PAT900_InvalidManifestEntry);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var model = OwnershipModel.Create(context.Compilation, context.Options.AdditionalFiles, context.CancellationToken);

        if (!model.ManifestErrors.IsEmpty)
        {
            context.RegisterAdditionalFileAction(fileContext => ReportManifestErrors(fileContext, model));
        }
    }

    private static void ReportManifestErrors(AdditionalFileAnalysisContext context, OwnershipModel model)
    {
        var path = context.AdditionalFile.Path;
        SourceText? text = null;
        foreach (var error in model.ManifestErrors)
        {
            if (!string.Equals(error.Path, path, StringComparison.Ordinal))
            {
                continue;
            }

            text ??= context.AdditionalFile.GetText(context.CancellationToken);
            if (text is null)
            {
                return;
            }

            var location = Location.Create(path, error.Span, text.Lines.GetLinePositionSpan(error.Span));
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT900_InvalidManifestEntry, location, error.Message));
        }
    }
}
