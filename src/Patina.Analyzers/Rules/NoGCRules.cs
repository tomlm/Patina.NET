using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>
/// <c>[NoGC]</c>. PAT051: an allocation in <c>[NoGC]</c> code, or a call to a member that allocates. PAT052: a call to a
/// member not known to be allocation-free. PAT053: <c>[NoGC]</c> on an async method or an iterator. PAT054: an override
/// or implementation of a <c>[NoGC]</c> member that allocates.
/// </summary>
internal static class NoGCRules
{
    /// <summary>On PAT052, the callee's documentation comment ID, for the fix that adds it to the project manifest.</summary>
    public const string ManifestIdProperty = "Patina.NoGCManifestId";

    public static void AnalyzeBlock(OperationBlockAnalysisContext context, AllocationModel model)
    {
        IMethodSymbol? method;
        IMethodSymbol? noGCBase = null;
        string? label = null;
        switch (context.OwningSymbol)
        {
            // A field or property initializer runs in the constructors that don't chain to this(...): checked when one of
            // them is [NoGC], and reported on the initializer.
            case IFieldSymbol or IPropertySymbol when !context.OwningSymbol.IsStatic && context.OwningSymbol.ContainingType is { } type:
                method = null;
                foreach (var constructor in type.InstanceConstructors)
                {
                    if (model.IsNoGC(constructor) && AllocationModel.RunsInitializers(constructor))
                    {
                        method = constructor;
                        break;
                    }
                }

                if (method is null)
                {
                    return;
                }

                label = $"{(context.OwningSymbol is IFieldSymbol ? "field" : "property")} initializer '{context.OwningSymbol.Name}'";
                break;

            case IMethodSymbol owner:
                method = owner;
                var noGC = model.IsNoGC(method);
                noGCBase = noGC ? null : model.NoGCBase(method);
                if (!noGC && noGCBase is null || method.IsAsync || AllocationModel.IsIterator(method))
                {
                    return; // unmarked, or an async method or iterator: PAT053 (or PAT054), on the declaration
                }

                break;

            default:
                return;
        }

        var name = AllocationModel.Display(method);

        // A constructor with no ': base(...)' calls its base class's parameterless constructor, initializers and all.
        if (label is null && method.MethodKind == MethodKind.Constructor && !method.IsStatic && !method.Locations.IsEmpty
            && AllocationModel.CallsBaseImplicitly(method)
            && method.ContainingType is { } constructedType && AllocationModel.ImplicitBaseConstructor(constructedType) is { } implicitBase)
        {
            var baseJudgement = model.JudgeCall(implicitBase, virtualDispatch: false);
            if (baseJudgement.Verdict == CallVerdict.Allocates)
            {
                ReportAllocation(context.ReportDiagnostic, method.Locations[0], name, noGCBase, baseJudgement.Reason ?? $"'{AllocationModel.Display(implicitBase)}' allocates");
            }
            else if (baseJudgement.Verdict == CallVerdict.Unknown)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Descriptors.PAT052_CallNotKnownAllocationFree,
                    method.Locations[0],
                    name,
                    noGCBase is null ? "is [NoGC]" : $"overrides or implements [NoGC] '{AllocationModel.Display(noGCBase)}'",
                    AllocationModel.Display(implicitBase),
                    baseJudgement.Reason is null ? string.Empty : ": " + baseJudgement.Reason));
            }
        }

        foreach (var block in context.OperationBlocks)
        {
            if (block.Syntax.FirstAncestorOrSelf<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax>() is not null)
            {
                continue; // an attribute's arguments are metadata, not code that runs
            }

            var findings = AllocationScanner.Scan(block, model, model.IsNoGC, scanLambdas: true);
            var judgements = new CallJudgement[findings.Count];

            // Calls at one location (a foreach's GetEnumerator, MoveNext, Current and Dispose) are reported once: the
            // first that allocates, or else the first not known to be allocation-free.
            var chosen = new Dictionary<Location, int>();
            for (var i = 0; i < findings.Count; i++)
            {
                var finding = findings[i];
                if (finding.Kind == AllocationFindingKind.Allocation)
                {
                    continue;
                }

                judgements[i] = finding.Callee is null
                    ? new CallJudgement(CallVerdict.Unknown, "it calls through a function pointer, whose target isn't known")
                    : model.JudgeCall(finding.Callee, finding.Virtual);
                if (judgements[i].Verdict != CallVerdict.Free
                    && (!chosen.TryGetValue(finding.Location, out var earlier)
                        || judgements[i].Verdict == CallVerdict.Allocates && judgements[earlier].Verdict != CallVerdict.Allocates))
                {
                    chosen[finding.Location] = i;
                }
            }

            for (var i = 0; i < findings.Count; i++)
            {
                var finding = findings[i];
                if (finding.Kind == AllocationFindingKind.Allocation)
                {
                    ReportAllocation(context.ReportDiagnostic, finding.Location, name, noGCBase, Labeled(label, finding.Text));
                    continue;
                }

                if (!chosen.TryGetValue(finding.Location, out var report) || report != i)
                {
                    continue;
                }

                var judgement = judgements[i];
                switch (judgement.Verdict)
                {
                    case CallVerdict.Allocates:
                        ReportAllocation(context.ReportDiagnostic, finding.Location, name, noGCBase, Labeled(label, judgement.Reason ?? $"'{finding.Text}' allocates"));
                        break;

                    case CallVerdict.Unknown:
                        var callee = finding.Callee is null ? finding.Text : AllocationModel.Display(finding.Callee);
                        var properties = ImmutableDictionary<string, string?>.Empty;
                        if (finding.Callee is { } target && target.MethodKind != MethodKind.DelegateInvoke
                            && !SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, model.Compilation.Assembly)
                            && OwnershipModel.Normalize(target).GetDocumentationCommentId() is { } id)
                        {
                            properties = properties.Add(ManifestIdProperty, id);
                        }

                        context.ReportDiagnostic(Diagnostic.Create(
                            Descriptors.PAT052_CallNotKnownAllocationFree,
                            finding.Location,
                            properties,
                            name,
                            noGCBase is null ? "is [NoGC]" : $"overrides or implements [NoGC] '{AllocationModel.Display(noGCBase)}'",
                            callee,
                            judgement.Reason is null ? string.Empty : ": " + judgement.Reason));
                        break;
                }
            }
        }
    }

    private static string Labeled(string? label, string text) => label is null ? text : $"{label}: {text}";

    private static void ReportAllocation(System.Action<Diagnostic> report, Location location, string name, IMethodSymbol? noGCBase, string text)
        => report(noGCBase is null
            ? Diagnostic.Create(Descriptors.PAT051_AllocationInNoGC, location, name, text)
            : Diagnostic.Create(Descriptors.PAT054_NoGCOverrideAllocates, location, name, AllocationModel.Display(noGCBase), text));

    /// <summary>PAT053 (or PAT054): <c>[NoGC]</c> on an async method or an iterator, which always allocate.</summary>
    public static void AnalyzeMethod(SymbolAnalysisContext context, AllocationModel model)
        => CheckAlwaysAllocates((IMethodSymbol)context.Symbol, model, context.ReportDiagnostic);

    /// <summary>PAT053 for a local function, which no symbol action sees.</summary>
    public static void AnalyzeLocalFunction(OperationAnalysisContext context, AllocationModel model)
        => CheckAlwaysAllocates(((ILocalFunctionOperation)context.Operation).Symbol, model, context.ReportDiagnostic);

    private static void CheckAlwaysAllocates(IMethodSymbol method, AllocationModel model, System.Action<Diagnostic> report)
    {
        var noGC = model.IsNoGC(method);
        var noGCBase = noGC ? null : model.NoGCBase(method);
        if (!noGC && noGCBase is null || method.Locations.IsEmpty || !method.IsAsync && !AllocationModel.IsIterator(method))
        {
            return;
        }

        var what = method.IsAsync ? "an async method" : "an iterator";
        var name = AllocationModel.Display(method);
        if (noGCBase is null)
        {
            report(Diagnostic.Create(Descriptors.PAT053_NoGCAlwaysAllocates, method.Locations[0], name, what));
        }
        else
        {
            report(Diagnostic.Create(
                Descriptors.PAT054_NoGCOverrideAllocates, method.Locations[0], name, AllocationModel.Display(noGCBase), $"it is {what}, which always allocates"));
        }
    }
}
