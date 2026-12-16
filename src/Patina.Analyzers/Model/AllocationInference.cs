using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;

namespace Patina.Analyzers.Model;

/// <summary>
/// Whether a method in this compilation makes no GC allocations, read from its body: none of the allocations
/// <see cref="AllocationScanner"/> finds, and every call it makes allocation-free in turn. A <c>[NoGC]</c> method calls
/// unmarked code in its own assembly freely when that code is inferred allocation-free; to other assemblies only an
/// explicit <c>[NoGC]</c> says so.
/// </summary>
/// <remarks>
/// Solved like <see cref="OwnershipInference"/>, under the same lock: a method and every method it reaches in this
/// compilation are computed together, starting from allocation-free and only getting worse (allocation-free, then not
/// known, then allocates) until nothing changes, so recursion and mutual recursion settle at the best answer the bodies
/// allow. Results are cached per compilation; on the solving thread, a request for a method being solved gets its
/// current, provisional verdict.
/// </remarks>
internal sealed class AllocationInference
{
    private const int MaxRounds = 30;

    private readonly AllocationModel _model;
    private readonly object _gate;
    private readonly ConcurrentDictionary<IMethodSymbol, CallJudgement> _final = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<SyntaxTree, SemanticModel> _semanticModels = new();

    // Solve state, only touched under _gate.
    private readonly Dictionary<IMethodSymbol, CallJudgement> _provisional = new(SymbolEqualityComparer.Default);
    private readonly List<IMethodSymbol> _solving = new();

    [System.ThreadStatic]
    private static AllocationInference? t_solving;

    public AllocationInference(AllocationModel model)
    {
        _model = model;
        _gate = model.Ownership.InferenceGate;
    }

    /// <summary>The verdict for a call to <paramref name="method"/>, a method of this compilation called without dispatch.</summary>
    public CallJudgement Judge(IMethodSymbol method)
    {
        method = AllocationModel.Normalize(method);
        if (_final.TryGetValue(method, out var known))
        {
            return known;
        }

        lock (_gate)
        {
            if (_final.TryGetValue(method, out known))
            {
                return known;
            }

            if (t_solving == this)
            {
                // Reached again while solving: the current verdict, joining the solve if new.
                if (!_provisional.TryGetValue(method, out var provisional))
                {
                    provisional = CallJudgement.Free;
                    _provisional[method] = provisional;
                    _solving.Add(method);
                }

                return provisional;
            }

            var previous = t_solving;
            t_solving = this;
            try
            {
                _provisional[method] = CallJudgement.Free;
                _solving.Add(method);
                for (var round = 0; round < MaxRounds; round++)
                {
                    var changed = false;
                    for (var i = 0; i < _solving.Count; i++)
                    {
                        var current = _solving[i];
                        var next = Compute(current);

                        // Only a new verdict replaces the old one: a reason found again through the cycle would embed the
                        // last round's reason and grow ('NG2 allocates: NG3 allocates: NG2 allocates: ...').
                        if (next.Verdict != _provisional[current].Verdict)
                        {
                            changed = true;
                            _provisional[current] = next;
                        }
                    }

                    if (!changed)
                    {
                        break;
                    }
                }

                foreach (var solved in _solving)
                {
                    _final.TryAdd(solved, _provisional[solved]);
                }

                return _final[method];
            }
            finally
            {
                _provisional.Clear();
                _solving.Clear();
                t_solving = previous;
            }
        }
    }

    private CallJudgement Compute(IMethodSymbol method)
    {
        var name = AllocationModel.Display(method);
        if (method.IsAsync)
        {
            return new(CallVerdict.Allocates, $"'{name}' is an async method, which allocates");
        }

        if (AllocationModel.IsIterator(method))
        {
            return new(CallVerdict.Allocates, $"'{name}' is an iterator, which allocates its enumerator");
        }

        if (!TryGetBody(method, out var body))
        {
            return new(CallVerdict.Unknown, $"'{name}' has no body to read");
        }

        // What runs: the body; for an instance constructor, also the field and property initializers (unless it chains
        // to this(...)), and the base constructor an implicit or primary constructor calls.
        var parts = new List<(IOperation Operation, string? Label)>();
        if (body is not null)
        {
            parts.Add((body, null));
        }

        IMethodSymbol? implicitBase = null;
        if (method.MethodKind == MethodKind.Constructor && !method.IsStatic && method.ContainingType is { } type)
        {
            if (AllocationModel.RunsInitializers(method))
            {
                parts.AddRange(Initializers(type));
            }

            // A primary constructor's ': Base(args)': the base constructor it names, with its arguments.
            if (AllocationModel.PrimaryConstructorBaseCall(method) is { } baseCall)
            {
                var baseOperation = SemanticModelFor(baseCall.SyntaxTree).GetOperation(baseCall);
                if (baseOperation is not null)
                {
                    parts.Add((baseOperation, null));
                }
                else if (SemanticModelFor(baseCall.SyntaxTree).GetSymbolInfo(baseCall).Symbol is IMethodSymbol named)
                {
                    implicitBase = named;
                }
            }
            else if (AllocationModel.CallsBaseImplicitly(method))
            {
                implicitBase = AllocationModel.ImplicitBaseConstructor(type);
            }
        }

        CallJudgement? unknown = null;
        if (implicitBase is not null)
        {
            var judgement = _model.JudgeCall(implicitBase, virtualDispatch: false);
            switch (judgement.Verdict)
            {
                case CallVerdict.Allocates:
                    return new(CallVerdict.Allocates, $"'{name}' allocates: {judgement.Reason ?? AllocationModel.Display(implicitBase)}");
                case CallVerdict.Unknown:
                    unknown = new(CallVerdict.Unknown, $"'{name}' calls '{AllocationModel.Display(implicitBase)}', which isn't known to be allocation-free");
                    break;
            }
        }

        foreach (var (part, label) in parts)
        {
            foreach (var finding in AllocationScanner.Scan(part, _model, scanLocalFunction: static _ => false, scanLambdas: false))
            {
                if (finding.Kind == AllocationFindingKind.Allocation)
                {
                    return new(CallVerdict.Allocates, $"'{name}' allocates: {Labeled(label, finding.Text)}");
                }

                var judgement = finding.Callee is null
                    ? new CallJudgement(CallVerdict.Unknown, null)
                    : _model.JudgeCall(finding.Callee, finding.Virtual);
                switch (judgement.Verdict)
                {
                    case CallVerdict.Allocates:
                        return new(CallVerdict.Allocates, $"'{name}' allocates: {Labeled(label, judgement.Reason ?? finding.Text)}");
                    case CallVerdict.Unknown:
                        unknown ??= new(CallVerdict.Unknown, $"'{name}' calls '{(finding.Callee is null ? finding.Text : AllocationModel.Display(finding.Callee))}', which isn't known to be allocation-free");
                        break;
                }
            }
        }

        return unknown ?? CallJudgement.Free;
    }

    private static string Labeled(string? label, string text) => label is null ? text : $"{label}: {text}";

    /// <summary>The body of <paramref name="method"/>, if it has one to read (for the model, which looks inside generated factories).</summary>
    public IOperation? BodyOf(IMethodSymbol method) => TryGetBody(method, out var body) ? body : null;

    /// <summary>
    /// The instance field and property initializers of <paramref name="type"/>, which run in each of its constructors that
    /// doesn't chain to another, labelled for messages ("field initializer 'Tags'").
    /// </summary>
    public IEnumerable<(IOperation Operation, string? Label)> Initializers(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers())
        {
            if (member.IsStatic || member.IsImplicitlyDeclared || member is not (IFieldSymbol or IPropertySymbol))
            {
                continue;
            }

            foreach (var reference in member.DeclaringSyntaxReferences)
            {
                var initializer = reference.GetSyntax() switch
                {
                    VariableDeclaratorSyntax { Initializer: { } value } => value,
                    PropertyDeclarationSyntax { Initializer: { } value } => value,
                    _ => null,
                };

                if (initializer is not null && SemanticModelFor(initializer.SyntaxTree).GetOperation(initializer) is { } operation)
                {
                    yield return (operation, $"{(member is IFieldSymbol ? "field" : "property")} initializer '{member.Name}'");
                }
            }
        }
    }

    private SemanticModel SemanticModelFor(SyntaxTree tree)
        => _semanticModels.GetOrAdd(tree, t =>
#pragma warning disable RS1030 // Inference reads the bodies of other methods in the compilation, which no analyzer callback hands over.
            _model.Compilation.GetSemanticModel(t));
#pragma warning restore RS1030

    /// <summary>
    /// The body to read: false when there is none (abstract, extern, a partial method without an implementation); true
    /// with null when there is nothing to run (an auto-property accessor, an implicit or primary constructor).
    /// </summary>
    private bool TryGetBody(IMethodSymbol method, out IOperation? body)
    {
        body = null;
        if (method.DeclaringSyntaxReferences.Length != 1)
        {
            return method.IsImplicitlyDeclared && method.MethodKind == MethodKind.Constructor;
        }

        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax();
        switch (syntax)
        {
            case AccessorDeclarationSyntax { Body: null, ExpressionBody: null }:
                return !method.IsAbstract && !method.IsExtern; // an auto-property: reads or writes its field
            case TypeDeclarationSyntax:
                return true; // a primary constructor: stores its parameters
            case ParameterSyntax when method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet:
                return true; // a positional record property: an auto-property
            case MethodDeclarationSyntax { Body: null, ExpressionBody: null }:
                return false;
        }

        var semanticModel = _semanticModels.GetOrAdd(syntax.SyntaxTree, tree =>
#pragma warning disable RS1030 // Inference reads the bodies of other methods in the compilation, which no analyzer callback hands over.
            _model.Compilation.GetSemanticModel(tree));
#pragma warning restore RS1030
        body = semanticModel.GetOperation(syntax) switch
        {
            ILocalFunctionOperation local => (IOperation?)local.Body ?? local.IgnoredBody,
            { } operation => operation,
            null => null,
        };

        return body is not null;
    }
}
