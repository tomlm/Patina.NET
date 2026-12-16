using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;
using Patina.Analyzers.Rules;
using Patina.Generation;

namespace Patina.Analyzers;

/// <summary>Patina's single analyzer: one shared ownership analysis, with each rule as a thin reporter.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnershipAnalyzer : DiagnosticAnalyzer
{
    /// <summary>The <c>.editorconfig</c> key that tracks every <c>IDisposable</c>, not just opted-in types.</summary>
    public const string TrackAllDisposablesOption = "patina.track_all_disposables";

    /// <summary>The <c>.editorconfig</c> key that turns off tracking of disposable types declared in source (on by default).</summary>
    public const string TrackSourceDisposablesOption = "patina.track_source_disposables";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(
        Descriptors.PAT001_MayLeak,
        Descriptors.PAT002_UseAfterGiveOrRelease,
        Descriptors.PAT003_PossibleUseAfterGiveOrRelease,
        Descriptors.PAT004_DoubleRelease,
        Descriptors.PAT005_EscapesToUnownedStorage,
        Descriptors.PAT006_OwnedMemberNotReleased,
        Descriptors.PAT007_BorrowedValueReleased,
        Descriptors.PAT008_OwnershipDiscarded,
        Descriptors.PAT009_GiveAwayUsing,
        Descriptors.PAT010_ImplicitCopy,
        Descriptors.PAT011_WrongPool,
        Descriptors.PAT012_GiveInLoop,
        Descriptors.PAT013_AsyncReleasedSynchronously,
        Descriptors.PAT014_CannotGenerateDispose,
        Descriptors.PAT015_InvalidReleaseMember,
        Descriptors.PAT016_NoReleaseMethod,
        Descriptors.PAT017_ForgottenReleased,
        Descriptors.PAT018_ContradictoryClaim,
        Descriptors.PAT019_UnverifiedAssertion,
        Descriptors.PAT021_ViewOutlivesOwner,
        Descriptors.PAT023_StoredValueGivenAway,
        Descriptors.PAT024_OwnedStructCopiedToBorrower,
        Descriptors.PAT025_AllocationOutlivesAllocator,
        Descriptors.PAT026_OwnedTypeInCopyingGeneric,
        Descriptors.PAT027_InvalidConsuming,
        Descriptors.PAT028_ConsumedReceiverIsBorrowed,
        Descriptors.PAT029_ReturnsReceiverViolated,
        Descriptors.PAT030_ReturnsReceiverNotSatisfied,
        Descriptors.PAT031_ConsumingAndReturnsReceiver,
        Descriptors.PAT042_UndeclaredOwnership,
        Descriptors.PAT043_InvalidNativeObject,
        Descriptors.PAT044_NativeObjectHasManagedField,
        Descriptors.PAT045_NativeObjectFieldByValue,
        Descriptors.PAT046_NativeObjectFromManagedArena,
        Descriptors.PAT047_OwnsOnArenaOnlyType,
        Descriptors.PAT048_GiveClearsReadonlyField,
        Descriptors.PAT049_ArenaObjectInObjectPool,
        Descriptors.PAT050_RedundantRecyclable,
        Descriptors.PAT051_AllocationInNoGC,
        Descriptors.PAT052_CallNotKnownAllocationFree,
        Descriptors.PAT053_NoGCAlwaysAllocates,
        Descriptors.PAT054_NoGCOverrideAllocates,
        Descriptors.PAT055_MisplacedParameterOwnership,
        Descriptors.PAT032_ArenaObjectEscapes,
        Descriptors.PAT033_ArenaObjectUsedAfterAwait,
        Descriptors.PAT034_InvalidRegionAnnotation,
        Descriptors.PAT035_ArenaObjectUsedAfterReset,
        Descriptors.PAT036_InvalidRecyclable,
        Descriptors.PAT037_RecyclableBaseHasFields,
        Descriptors.PAT038_RecyclableHasNoConstructor,
        Descriptors.PAT039_NewObjectSkipsConstructor,
        Descriptors.PAT040_RecyclableFactoryTypeMismatch,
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
            context.RegisterAdditionalFileAction(Scoped("manifest errors (PAT900)", fileContext => ReportManifestErrors(fileContext, model)));
        }

        context.RegisterSymbolStartAction(Scoped("type start (PAT013-016, PAT036-045, PAT047)", typeContext => OnTypeStart(typeContext, model)), SymbolKind.NamedType);

        // [NoGC] (PAT051-PAT054): only where the attribute exists at all.
        if (context.Compilation.GetTypeByMetadataName("Patina.NoGCAttribute") is not null)
        {
            context.RegisterOperationBlockAction(Scoped("[NoGC] bodies (PAT051-052, PAT054)", blockContext => NoGCRules.AnalyzeBlock(blockContext, model.Allocations)));
            context.RegisterSymbolAction(Scoped("[NoGC] declarations (PAT053)", symbolContext => NoGCRules.AnalyzeMethod(symbolContext, model.Allocations)), SymbolKind.Method);
            context.RegisterOperationAction(Scoped("[NoGC] declarations (PAT053)", operationContext => NoGCRules.AnalyzeLocalFunction(operationContext, model.Allocations)), OperationKind.LocalFunction);
        }

        // Arena regions (PAT032-PAT035): only where [ArenaObject] exists at all.
        var regions = new RegionFacts(model);
        if (regions.Enabled)
        {
            context.RegisterOperationBlockAction(Scoped("arena regions (PAT032-035)", blockContext => RegionRules.Analyze(blockContext, regions, model)));
            context.RegisterOperationAction(Scoped("arena regions (PAT032-035)", operationContext => RegionRules.AnalyzeLocalFunction(operationContext, regions)), OperationKind.LocalFunction);
        }

        context.RegisterOperationAction(
            Scoped("producers (PAT005, PAT008)", operationContext => ProducerRules.AnalyzeProducer(operationContext, model, GetTracking(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree))),
            OperationKind.ObjectCreation,
            OperationKind.Invocation,
            OperationKind.Await);
        context.RegisterSyntaxNodeAction(
            Scoped("producers (PAT005, PAT008)", syntaxContext => ProducerRules.AnalyzeCollectionExpression(syntaxContext, model, GetTracking(syntaxContext.Options, syntaxContext.Node.SyntaxTree))),
            Microsoft.CodeAnalysis.CSharp.SyntaxKind.CollectionExpression);
        context.RegisterOperationAction(
            Scoped("borrows (PAT007)", operationContext => BorrowRules.AnalyzeInvocation(operationContext, model, GetTracking(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree))),
            OperationKind.Invocation);
        context.RegisterOperationAction(
            Scoped("struct copies (PAT024)", operationContext => StructCopyRules.AnalyzeArgument(operationContext, model, GetTracking(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree))),
            OperationKind.Argument);
        context.RegisterOperationAction(
            Scoped("claims (PAT018-019)", operationContext => ClaimRules.AnalyzeInvocation(operationContext, model, GetTracking(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree))),
            OperationKind.Invocation);
        context.RegisterSyntaxNodeAction(
            Scoped("no-copy generics (PAT026)", syntaxContext => NoCopyRules.AnalyzeGenericName(syntaxContext, model)),
            Microsoft.CodeAnalysis.CSharp.SyntaxKind.GenericName);
        context.RegisterOperationAction(
            Scoped("no-copy generics (PAT026)", operationContext => NoCopyRules.AnalyzeInvocation(operationContext, model)),
            OperationKind.Invocation);
        context.RegisterSymbolAction(
            Scoped("receiver contracts (PAT027-031)", symbolContext => ReceiverContractRules.AnalyzeMethod(symbolContext, model, GetTracking(symbolContext.Options, symbolContext.Symbol.Locations))),
            SymbolKind.Method);
        context.RegisterOperationAction(
            Scoped("receiver contracts (PAT027-031)", operationContext => ReceiverContractRules.AnalyzeLocalFunction(operationContext, model, GetTracking(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree))),
            OperationKind.LocalFunction);
        context.RegisterOperationAction(Scoped("receiver contracts (PAT027-031)", ReceiverContractRules.AnalyzeReturn), OperationKind.Return);
        context.RegisterSymbolAction(Scoped("parameter attributes (PAT055)", OwnedParameterRules.AnalyzeMethod), SymbolKind.Method);
        context.RegisterOperationAction(Scoped("parameter attributes (PAT055)", OwnedParameterRules.AnalyzeLocalFunction), OperationKind.LocalFunction);

        // [Recyclable] and [ArenaObject] classes (PAT039, PAT040, PAT049, PAT050): only where Patina.Runtime's attribute exists at all.
        if (context.Compilation.GetTypeByMetadataName(RecyclableModelBuilder.AttributeMetadataName) is not null)
        {
            context.RegisterOperationAction(Scoped("recyclable and arena objects (PAT039-040, PAT049-050)", RecyclableRules.AnalyzeInvocation), OperationKind.Invocation);
            context.RegisterSyntaxNodeAction(Scoped("recyclable and arena objects (PAT039-040, PAT049-050)", ArenaObjectRules.AnalyzeGenericName), Microsoft.CodeAnalysis.CSharp.SyntaxKind.GenericName);
            context.RegisterSymbolAction(Scoped("recyclable and arena objects (PAT039-040, PAT049-050)", ArenaObjectRules.AnalyzeType), SymbolKind.NamedType);
        }
        // [NativeObject] (PAT046): only where Patina.Runtime.Native's attribute exists at all.
        if (context.Compilation.GetTypeByMetadataName(NativeObjectModelBuilder.AttributeMetadataName) is not null)
        {
            context.RegisterOperationAction(Scoped("native objects (PAT046)", NativeObjectRules.AnalyzeInvocation), OperationKind.Invocation);
        }

        context.RegisterOperationAction(
            Scoped("receiver contracts (PAT027-031)", operationContext => ReceiverContractRules.AnalyzeInvocation(operationContext, model, GetTracking(operationContext.Options, operationContext.Operation.Syntax.SyntaxTree))),
            OperationKind.Invocation);
    }

    /// <summary>
    /// Method bodies are analyzed per containing type, so a type with <c>[Owns]</c> members can check its
    /// Dispose methods (PAT006) once all of its members have been analyzed.
    /// </summary>
    private static void OnTypeStart(SymbolStartAnalysisContext context, OwnershipModel model)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        GenerationRules.Analyze(context, type);

        // A generated Dispose releases every [Owns] member by construction, so PAT006 does not apply. Neither does it to an
        // arena-only type, whose arena never disposes it: PAT047 reports its [Owns] members instead.
        var tracker = DisposeModelBuilder.IsGenerationTarget(type) || DisposeRules.ReportArenaOnlyOwner(context, type)
            ? null
            : DisposeTracker.Create(model, type);
        context.RegisterOperationBlockAction(Scoped("dataflow (PAT001-012, PAT017, PAT021, PAT023, PAT025)", blockContext => AnalyzeBody(blockContext, model, type, tracker)));
        if (tracker is not null)
        {
            context.RegisterSymbolEndAction(Scoped("dataflow (PAT001-012, PAT017, PAT021, PAT023, PAT025)", tracker.Report));
        }
    }

    // Each callback runs in a cancellation scope (the shared model's solvers and the allocation scanner check its token),
    // timed under its name when the perf harness asks (CallbackTiming).
    private static Action<OperationAnalysisContext> Scoped(string name, Action<OperationAnalysisContext> action)
        => context => { using (Cancellation.Enter(context.CancellationToken)) using (CallbackTiming.Measure(name)) action(context); };

    private static Action<OperationBlockAnalysisContext> Scoped(string name, Action<OperationBlockAnalysisContext> action)
        => context => { using (Cancellation.Enter(context.CancellationToken)) using (CallbackTiming.Measure(name)) action(context); };

    private static Action<SymbolAnalysisContext> Scoped(string name, Action<SymbolAnalysisContext> action)
        => context => { using (Cancellation.Enter(context.CancellationToken)) using (CallbackTiming.Measure(name)) action(context); };

    private static Action<SymbolStartAnalysisContext> Scoped(string name, Action<SymbolStartAnalysisContext> action)
        => context => { using (Cancellation.Enter(context.CancellationToken)) using (CallbackTiming.Measure(name)) action(context); };

    private static Action<SyntaxNodeAnalysisContext> Scoped(string name, Action<SyntaxNodeAnalysisContext> action)
        => context => { using (Cancellation.Enter(context.CancellationToken)) using (CallbackTiming.Measure(name)) action(context); };

    private static Action<AdditionalFileAnalysisContext> Scoped(string name, Action<AdditionalFileAnalysisContext> action)
        => context => { using (Cancellation.Enter(context.CancellationToken)) using (CallbackTiming.Measure(name)) action(context); };

    private static void AnalyzeBody(OperationBlockAnalysisContext context, OwnershipModel model, INamedTypeSymbol type, DisposeTracker? tracker)
    {
        // Members of nested types are analyzed under their own type.
        if (context.OwningSymbol is not IMethodSymbol method
            || !SymbolEqualityComparer.Default.Equals(method.ContainingType, type))
        {
            return;
        }

        var tracking = context.OperationBlocks.IsEmpty
            ? DisposableTracking.Source
            : GetTracking(context.Options, context.OperationBlocks[0].Syntax.SyntaxTree);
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

            // Inference reads bodies; hand it this one, already bound, and judge a public member's signature (PAT042).
            var inference = model.GetInference(tracking);
            if (inference.SeedBody(method, root))
            {
                using (CallbackTiming.Measure("undeclared ownership (PAT042)"))
                {
                    InferenceRules.AnalyzeMethod(context.ReportDiagnostic, method, model, tracking);
                }
            }

            tracker?.RecordFacts(method, root, tracking);
            var isEntry = tracker is not null && tracker.IsEntry(method);

            // A [Consuming] method owns its receiver, and with it the receiver's [Owns] members.
            var consumesReceiver = OwnershipModel.IsConsuming(method) && !OwnershipModel.IsReturnsReceiver(method) && model.IsTracked(type, tracking);

            // Cheap gate before building a control-flow graph: anything owned in this body at all?
            if (!isEntry && !consumesReceiver && !HasOwnsParameter(method) && !MayTrackOwnership(root, model, tracking))
            {
                continue;
            }

            IReadOnlyList<ISymbol>? members = isEntry ? tracker!.Members
                : consumesReceiver && OwnershipModel.OwnsMembers(type) is { IsEmpty: false } owned ? owned
                : null;

            ControlFlowGraph graph;
            using (CallbackTiming.Measure("control-flow graphs (Roslyn)"))
            {
                graph = context.GetControlFlowGraph(block);
            }
            var captured = CaptureAnalysis.Analyze(root, model, tracking);
            var events = OwnershipDataflow.Analyze(
                graph,
                method,
                model,
                tracking,
                captured,
                context.CancellationToken,
                members,
                isEntry ? DisposeTracker.GetDisposingParameter(method) : null);
            FlowRules.Report(events, context.ReportDiagnostic);
            if (isEntry)
            {
                tracker!.RecordUnreleased(method, events);
            }
        }
    }

    /// <summary>The tracking level of the tree a symbol is declared in (the default when it has no source location).</summary>
    private static DisposableTracking GetTracking(AnalyzerOptions options, ImmutableArray<Location> locations)
    {
        foreach (var location in locations)
        {
            if (location.SourceTree is { } tree)
            {
                return GetTracking(options, tree);
            }
        }

        return DisposableTracking.Source;
    }

    /// <summary>
    /// Opt-in ([Owned] and manifest types only) when <c>patina.track_source_disposables = false</c>; every
    /// IDisposable when <c>patina.track_all_disposables = true</c>; otherwise also disposables declared in source.
    /// </summary>
    private static DisposableTracking GetTracking(AnalyzerOptions options, SyntaxTree tree)
    {
        var treeOptions = options.AnalyzerConfigOptionsProvider.GetOptions(tree);
        if (IsSet(TrackAllDisposablesOption, "true"))
        {
            return DisposableTracking.All;
        }

        return IsSet(TrackSourceDisposablesOption, "false") ? DisposableTracking.OptIn : DisposableTracking.Source;

        bool IsSet(string key, string expected)
            => treeOptions.TryGetValue(key, out var value) && string.Equals(value.Trim(), expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Does the body create, receive, or take ownership of anything? Skips the CFG for the vast majority of methods.</summary>
    private static bool MayTrackOwnership(IOperation body, OwnershipModel model, DisposableTracking tracking)
    {
        foreach (var operation in body.DescendantsAndSelf())
        {
            switch (operation)
            {
                case IObjectCreationOperation creation when model.IsTracked(creation.Type, tracking):
                    return true;

                case var expression when Producers.IsTrackedCollectionExpression(model, tracking, expression):
                    return true;

                case IInvocationOperation invocation:
                    if (OwnershipModel.GetOwnHelper(invocation.TargetMethod) != OwnHelper.None
                        || model.GetMethodOwnership(invocation.TargetMethod, tracking).Returns != ReturnOwnership.Borrowed
                        || Storage.ReturnsOwnedElement(invocation)
                        || Storage.HasOwnedOut(invocation, model, tracking))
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
