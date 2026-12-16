using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Patina.Generation;

namespace Patina.Analyzers.Rules;

/// <summary>
/// PAT013-PAT016 for generated destruction, PAT036-PAT038 for [Recyclable] and PAT043-PAT045 for [NativeObject]. Runs the generators' own model builders
/// over each type that asks for generated code, so the diagnostics describe exactly what the generators do.
/// </summary>
internal static class GenerationRules
{
    public static void Analyze(SymbolStartAnalysisContext context, INamedTypeSymbol type)
    {
        var problems = new List<GenerationProblem>();
        DisposeModelBuilder.Build(type, context.Compilation, problems, context.CancellationToken);
        RecyclableModelBuilder.Build(type, context.Compilation, problems, context.CancellationToken);
        NativeObjectModelBuilder.Build(type, context.Compilation, problems, context.CancellationToken);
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
                    GenerationProblemKind.RecyclableInvalidType => Descriptors.PAT036_InvalidRecyclable,
                    GenerationProblemKind.RecyclableBaseHasFields => Descriptors.PAT037_RecyclableBaseHasFields,
                    GenerationProblemKind.RecyclableNoConstructor => Descriptors.PAT038_RecyclableHasNoConstructor,
                    GenerationProblemKind.NativeObjectInvalidType => Descriptors.PAT043_InvalidNativeObject,
                    GenerationProblemKind.NativeObjectManagedField => Descriptors.PAT044_NativeObjectHasManagedField,
                    GenerationProblemKind.NativeObjectFieldByValue => Descriptors.PAT045_NativeObjectFieldByValue,
                    _ => Descriptors.PAT016_NoReleaseMethod,
                };

                var properties = problem.Reason is { } reason
                    ? ImmutableDictionary<string, string?>.Empty.Add(GenerationProblem.ReasonProperty, reason)
                    : null;
                endContext.ReportDiagnostic(Diagnostic.Create(descriptor, problem.Location, properties, problem.Arguments));
            }
        });
    }
}
