using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;
using Patina.Analyzers.Rules;

namespace Patina.Analyzers;

/// <summary>Patina's single analyzer: one shared ownership analysis, with each rule as a thin reporter.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnershipAnalyzer : DiagnosticAnalyzer
{
    /// <summary>The <c>.editorconfig</c> key that tracks every <c>IDisposable</c>, not just opted-in types.</summary>
    public const string TrackAllDisposablesOption = "patina.track_all_disposables";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        Descriptors.PAT001_MayLeak,
        Descriptors.PAT002_UseAfterMoveOrRelease,
        Descriptors.PAT003_PossibleUseAfterMoveOrRelease,
        Descriptors.PAT004_DoubleRelease,
        Descriptors.PAT005_EscapesToUnownedStorage,
        Descriptors.PAT009_MoveOutOfUsing,
        Descriptors.PAT010_ImplicitCopy,
        Descriptors.PAT012_MoveInLoop,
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

        context.RegisterOperationBlockAction(blockContext => AnalyzeBody(blockContext, model));
        context.RegisterOperationAction(
            operationContext => StorageRules.AnalyzeProducer(operationContext, model, IsTrackAllEnabled(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree)),
            OperationKind.ObjectCreation,
            OperationKind.Invocation,
            OperationKind.Await);
    }

    private static void AnalyzeBody(OperationBlockAnalysisContext context, OwnershipModel model)
    {
        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        var trackAll = !context.OperationBlocks.IsEmpty && IsTrackAllEnabled(context.Options, context.OperationBlocks[0].Syntax.SyntaxTree);
        IOperation? analyzedRoot = null;
        foreach (var block in context.OperationBlocks)
        {
            // C# reports the body block; the graph is built for its root (the method or constructor body).
            var root = block;
            while (root.Parent is not null)
            {
                root = root.Parent;
            }

            if (root is not (IMethodBodyOperation or IConstructorBodyOperation) || root == analyzedRoot)
            {
                continue;
            }

            analyzedRoot = root;

            // Cheap gate before building a control-flow graph: anything owned in this body at all?
            if (!HasOwnsParameter(method) && !MayTrackOwnership(root, model, trackAll))
            {
                continue;
            }

            var graph = context.GetControlFlowGraph(block);
            var captured = CaptureAnalysis.Analyze(root);
            var events = OwnershipDataflow.Analyze(graph, method, model, trackAll, captured, context.CancellationToken);
            FlowRules.Report(events, context.ReportDiagnostic);
        }
    }

    private static bool IsTrackAllEnabled(AnalyzerOptions options, SyntaxTree tree)
    {
        var treeOptions = options.AnalyzerConfigOptionsProvider.GetOptions(tree);
        return treeOptions.TryGetValue(TrackAllDisposablesOption, out var value)
               && string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Does the body create, receive, or take ownership of anything? Skips the CFG for the vast majority of methods.</summary>
    private static bool MayTrackOwnership(IOperation body, OwnershipModel model, bool trackAll)
    {
        foreach (var operation in OperationHelpers.DescendantsAndSelf(body))
        {
            switch (operation)
            {
                case IObjectCreationOperation creation when model.IsTracked(creation.Type, trackAll):
                    return true;

                case IInvocationOperation invocation:
                    if (OwnershipModel.GetOwnHelper(invocation.TargetMethod) != OwnHelper.None
                        || model.GetMethodOwnership(invocation.TargetMethod, trackAll).Returns != ReturnOwnership.Borrowed)
                    {
                        return true;
                    }

                    break;

                case IAnonymousFunctionOperation lambda when HasOwnsParameter(lambda.Symbol):
                case ILocalFunctionOperation localFunction when HasOwnsParameter(localFunction.Symbol):
                    return true;
            }
        }

        return false;
    }

    private static bool HasOwnsParameter(IMethodSymbol method)
    {
        foreach (var parameter in method.Parameters)
        {
            if (OwnershipModel.IsOwnsParameter(parameter))
            {
                return true;
            }
        }

        return false;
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
