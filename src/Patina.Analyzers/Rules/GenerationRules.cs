using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Patina.Generation;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT013-PAT016 for generated destruction. Runs the generator's own model builder over each type that asks
/// for a generated Dispose, so the diagnostics describe exactly what the generator does.
/// </summary>
internal static class GenerationRules
{
    public static void Analyze(SymbolStartAnalysisContext context, INamedTypeSymbol type)
    {
        var problems = new List<GenerationProblem>();
        DisposeModelBuilder.Build(type, context.Compilation, problems, context.CancellationToken);
        if (problems.Count == 0)
        {
            return;
        }

        context.RegisterSymbolEndAction(endContext =>
        {
            foreach (var problem in problems)
            {
                var descriptor = problem.Kind switch
                {
                    GenerationProblemKind.AsyncReleasedSynchronously => Descriptors.PAT013_AsyncReleasedSynchronously,
                    GenerationProblemKind.CannotGenerate => Descriptors.PAT014_CannotGenerateDispose,
                    GenerationProblemKind.InvalidReleaseMember => Descriptors.PAT015_InvalidReleaseMember,
                    _ => Descriptors.PAT016_NoReleaseMethod,
                };

                endContext.ReportDiagnostic(Diagnostic.Create(descriptor, problem.Location, problem.Arguments));
            }
        });
    }
}
