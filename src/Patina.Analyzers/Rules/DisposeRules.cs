using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Patina.Analyzers.Flow;
using Patina.Analyzers.Model;

namespace Patina.Analyzers.Rules;

/// <summary>PAT047: <c>[Owns]</c> members of a type that lives only in an arena, which never disposes it.</summary>
internal static class DisposeRules
{
    /// <summary>
    /// Reports PAT047 on each <c>[Owns]</c> member of an <c>[ArenaObject]</c> or <c>[Recyclable]</c> type that isn't
    /// IDisposable/IAsyncDisposable, and returns whether it did (PAT006 then doesn't apply).
    /// </summary>
    public static bool ReportArenaOnlyOwner(SymbolStartAnalysisContext context, INamedTypeSymbol type)
    {
        string what;
        if (Patina.Generation.RecyclableModelBuilder.IsRecyclable(type))
        {
            what = "[Recyclable]";
        }
        else if (OwnershipModel.HasPatinaAttribute(type.GetAttributes(), PatinaNames.ArenaObject))
        {
            what = "an [ArenaObject]";
        }
        else
        {
            return false;
        }

        if (type.AllInterfaces.Any(i => i is { Name: "IDisposable" or "IAsyncDisposable", Arity: 0, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }))
        {
            return false;
        }

        var reported = false;
        foreach (var member in type.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } or IPropertySymbol { IsStatic: false, IsIndexer: false }
                && OwnershipModel.IsOwnsMember(member))
            {
                var location = member.Locations[0];
                var name = member.Name;
                context.RegisterSymbolEndAction(end => end.ReportDiagnostic(Diagnostic.Create(
                    Descriptors.PAT047_OwnsOnArenaOnlyType, location, name, type.Name, what)));
                reported = true;
            }
        }

        return reported;
    }
}

/// <summary>
/// PAT006 for one type with <c>[Owns]</c> members. Each Dispose entry point (<c>Dispose()</c>,
/// <c>DisposeAsync()</c>, <c>[Releases]</c> methods, or, without those, a <c>Dispose(bool)</c> /
/// <c>DisposeAsyncCore()</c> override) must release every <c>[Owns]</c> member on every path. The dataflow
/// tracks the members through each entry; a member it leaves Live still counts as released if the entry
/// calls another method of the type that releases it (<c>Dispose()</c> calling <c>Dispose(true)</c>).
/// </summary>
internal sealed class DisposeTracker
{
    private readonly OwnershipModel _model;
    private readonly INamedTypeSymbol _type;
    private readonly HashSet<ISymbol> _memberSet;
    private readonly ImmutableHashSet<IMethodSymbol> _entries;
    private readonly ConcurrentDictionary<IMethodSymbol, MethodFacts> _facts = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, List<ISymbol>> _unreleased = new(SymbolEqualityComparer.Default);

    private DisposeTracker(OwnershipModel model, INamedTypeSymbol type, ImmutableArray<ISymbol> members)
    {
        _model = model;
        _type = type;
        Members = members;
        _memberSet = new HashSet<ISymbol>(members, SymbolEqualityComparer.Default);
        _entries = FindEntries(model, type);
    }

    /// <summary>The type's own instance <c>[Owns]</c> fields and properties, as original definitions.</summary>
    public ImmutableArray<ISymbol> Members { get; }

    public static DisposeTracker? Create(OwnershipModel model, INamedTypeSymbol type)
    {
        var members = ImmutableArray.CreateBuilder<ISymbol>();
        foreach (var member in type.GetMembers())
        {
            switch (member)
            {
                case IFieldSymbol { IsStatic: false, IsImplicitlyDeclared: false } field when OwnershipModel.IsOwnsMember(field):
                case IPropertySymbol { IsStatic: false, IsIndexer: false } property when OwnershipModel.IsOwnsMember(property):
                    members.Add(member.OriginalDefinition);
                    break;
            }
        }

        return members.Count == 0 ? null : new DisposeTracker(model, type, members.ToImmutable());
    }

    /// <summary>Whether the dataflow should track the members through this method.</summary>
    public bool IsEntry(IMethodSymbol method) => _entries.Contains(Key(method));

    /// <summary>
    /// A method as the tracker knows it: its original definition, and for a partial method its declaration, which is what
    /// the type's members list. The body being analyzed belongs to the implementation part.
    /// </summary>
    private static IMethodSymbol Key(IMethodSymbol method) => (method.PartialDefinitionPart ?? method).OriginalDefinition;

    /// <summary>For <c>Dispose(bool disposing)</c>, the parameter to assume true.</summary>
    public static IParameterSymbol? GetDisposingParameter(IMethodSymbol method)
        => method is { Name: "Dispose", Parameters.Length: 1 } && method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean
            ? method.Parameters[0]
            : null;

    /// <summary>Records which members a method releases or hands off anywhere, and which methods of the type it calls.</summary>
    public void RecordFacts(IMethodSymbol method, IOperation body, DisposableTracking tracking)
    {
        var facts = new MethodFacts();
        foreach (var (_, member) in ElementReleases.Find(body, _model, tracking))
        {
            if (_memberSet.Contains(member.OriginalDefinition))
            {
                facts.Handled.Add(member.OriginalDefinition); // foreach (var x in _items) x.Dispose();
            }
        }

        foreach (var operation in OperationHelpers.DescendantsAndSelf(body))
        {
            if (operation is not IInvocationOperation invocation)
            {
                continue;
            }

            var target = invocation.TargetMethod;
            if (OwnershipModel.GetOwnHelper(target) != OwnHelper.None)
            {
                foreach (var argument in invocation.Arguments)
                {
                    AddMember(facts.Handled, argument.Value);
                }

                continue;
            }

            var ownership = _model.GetMethodOwnership(target, tracking);
            if (ownership.ReleasesReceiver)
            {
                AddMember(facts.Handled, invocation.Instance);
            }

            foreach (var argument in invocation.Arguments)
            {
                if (argument.Parameter is { } parameter && ownership.GetParameter(parameter.Ordinal).Kind != ParameterOwnershipKind.Borrows)
                {
                    AddMember(facts.Handled, argument.Value);
                }
            }

            if (SymbolEqualityComparer.Default.Equals(target.ContainingType?.OriginalDefinition, _type.OriginalDefinition)
                && (invocation.Instance is null or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }))
            {
                facts.Calls.Add(Key(target));
            }
        }

        _facts[Key(method)] = facts;
    }

    /// <summary>Records the members the dataflow found not released on every path of an entry.</summary>
    public void RecordUnreleased(IMethodSymbol entry, FlowEvents events)
    {
        var unreleased = new List<ISymbol>();
        foreach (var flowEvent in events.All)
        {
            if (flowEvent.Kind == FlowEventKind.MemberExit && (flowEvent.State & OwnState.Live) != 0 && _memberSet.Contains(flowEvent.Variable))
            {
                unreleased.Add(flowEvent.Variable);
            }
        }

        _unreleased[Key(entry)] = unreleased;
    }

    public void Report(SymbolAnalysisContext context)
    {
        if (_entries.IsEmpty)
        {
            var advice = NoDisposeAdvice();
            foreach (var member in Members)
            {
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.PAT006_OwnedMemberNotReleased, member.Locations[0], member.Name, advice));
            }

            return;
        }

        var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var entry in _entries)
        {
            if (!_unreleased.TryGetValue(entry, out var unreleased))
            {
                continue;
            }

            foreach (var member in unreleased)
            {
                if (!reported.Contains(member) && !ReleasedByCallee(entry, member) && reported.Add(member))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        Descriptors.PAT006_OwnedMemberNotReleased,
                        member.Locations[0],
                        ImmutableDictionary<string, string?>.Empty.Add(Descriptors.EntryProperty, entry.Name),
                        member.Name,
                        $"'{entry.Name}' does not release it on every path"));
                }
            }
        }
    }

    /// <summary>
    /// What a type with [Owns] members and no Dispose of its own can do: declare <c>IDisposable</c> (Patina generates
    /// Dispose); with a disposable base, be <c>partial</c> so Patina overrides its <c>Dispose(bool)</c>; with a disposable
    /// base that has none to override, re-implement <c>IDisposable</c>.
    /// </summary>
    private string NoDisposeAdvice()
    {
        if (!_type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable) || _type.BaseType is not { } baseType)
        {
            return $"'{_type.Name}' has no Dispose method to release it; declare ': IDisposable' and Patina generates one";
        }

        for (var current = baseType; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers("Dispose"))
            {
                if (member is IMethodSymbol { Parameters.Length: 1, IsStatic: false } method
                    && method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean
                    && (method.IsVirtual || method.IsAbstract || method.IsOverride) && !method.IsSealed
                    && method.DeclaredAccessibility != Accessibility.Private)
                {
                    return $"'{_type.Name}' has no Dispose(bool) override to release it; make it partial and Patina overrides '{current.Name}.Dispose(bool)'";
                }
            }
        }

        return $"its base '{baseType.Name}' is disposable but has no virtual Dispose(bool) to override; re-implement IDisposable on '{_type.Name}' and release it there";
    }

    /// <summary>Whether any method of the type that <paramref name="entry"/> (transitively) calls releases the member.</summary>
    private bool ReleasedByCallee(IMethodSymbol entry, ISymbol member)
    {
        if (!_facts.TryGetValue(entry, out var entryFacts))
        {
            return false;
        }

        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { entry };
        var pending = new Stack<IMethodSymbol>(entryFacts.Calls);
        while (pending.Count > 0)
        {
            var callee = pending.Pop();
            if (!visited.Add(callee) || !_facts.TryGetValue(callee, out var facts))
            {
                continue;
            }

            if (facts.Handled.Contains(member))
            {
                return true;
            }

            foreach (var next in facts.Calls)
            {
                pending.Push(next);
            }
        }

        return false;
    }

    private void AddMember(HashSet<ISymbol> set, IOperation? operation)
    {
        var member = FunctionContext.GetThisMember(OperationHelpers.ResolveConditionalInstance(operation));
        if (member is not null && _memberSet.Contains(member))
        {
            set.Add(member);
        }
    }

    private static ImmutableHashSet<IMethodSymbol> FindEntries(OwnershipModel model, INamedTypeSymbol type)
    {
        var primary = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
        var secondary = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var member in type.GetMembers())
        {
            if (member is not IMethodSymbol { IsStatic: false, IsImplicitlyDeclared: false, MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation } method)
            {
                continue;
            }

            if (model.GetMethodOwnership(method).ReleasesReceiver)
            {
                primary.Add(Key(method));
            }
            else if (GetDisposingParameter(method) is not null || method is { Name: "DisposeAsyncCore", Parameters.Length: 0 })
            {
                secondary.Add(Key(method));
            }
        }

        return primary.Count > 0 ? primary.ToImmutable() : secondary.ToImmutable();
    }

    private sealed class MethodFacts
    {
        public HashSet<ISymbol> Handled { get; } = new(SymbolEqualityComparer.Default);

        public HashSet<IMethodSymbol> Calls { get; } = new(SymbolEqualityComparer.Default);
    }
}
